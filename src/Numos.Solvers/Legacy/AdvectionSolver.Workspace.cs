using System.Buffers;
using Numos.API;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Legacy;

internal sealed partial class AdvectionSolver
{
    private readonly struct WorkspaceActiveAirCounts(ChunkWorkspace[] workspaces) : IActiveAirCounts
    {
        public int GetActiveAirCount(int index)
        {
            return workspaces[index].Chunk.ActiveAirCount;
        }
    }

    private readonly struct SolveChunkWorkspaceAction(ChunkWorkspace[] workspaces, RunInputs run)
        : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            try
            {
                workspaces[index].Initialize();
                SolveChunkWorkspace(ref workspaces[index], index, run);
            }
            finally
            {
                workspaces[index].Release();
            }
        }
    }

    private readonly struct InitializeWorkspaceAction(ChunkWorkspace[] workspaces) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            workspaces[index].Initialize();
        }
    }

    private readonly struct ReleaseWorkspaceAction(ChunkWorkspace[] workspaces) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            workspaces[index].Release();
        }
    }

    /// <summary>
    ///     Holds one chunk's pooled scratch buffers for a run.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Each phase partitions the destination voxels, so no two workers write the same scratch element. The
    ///         workspace stays across phase barriers, so later phases use the resolved geometry and derived values
    ///         again.
    ///     </para>
    ///     <para>
    ///         Most buffers that a voxel reads only for itself stay active-indexed. Anything a gather reads about a
    ///         <em>neighboring</em> voxel is voxel-indexed, because a neighbor is known only by voxel index. Examples
    ///         are <see cref="BulkMoleFractions" />, <see cref="DiffusionWorkspace.NeighborCounts" />,
    ///         <see cref="DiffusionWorkspace.DiffusionTransfers" />, and the conductance buffers.
    ///     </para>
    ///     <para>
    ///         The resolved neighbors and the destination delta buffers are in <see cref="Diffusion" />, so
    ///         <see cref="SpeciesDiffusionKernel" /> can run on them directly. Bulk flow gathers into the same delta
    ///         buffers and applies them with <see cref="SpeciesDiffusionKernel.ApplyDeltas" />.
    ///     </para>
    ///     <para>
    ///         The buffers come from the shared pool for each run. With buffers kept across runs, the stage was
    ///         approximately 5% slower at 16 workers on one dense chunk.
    ///     </para>
    /// </remarks>
    private struct ChunkWorkspace
    {
        public TransportChunk Chunk;
        public ChunkBoundaryEvents.Batch BoundaryBatch;
        public bool[] BoundaryEligible;
        public Scalar[] BulkMoleFractions;
        public MolePerPascal[] Capacitance;
        public DiffusionWorkspace Diffusion;
        public MolePerPascal[] EdgeConductance;
        public MolePerPascal[] IncidentConductance;
        public Scalar[] MaximumRelativePressureDeltas;

        public Mole[] TotalMoles;

        /// <summary>
        ///     Rents and clears the scratch storage that is necessary to solve <see cref="Chunk" />, and opens the
        ///     chunk's writer.
        /// </summary>
        /// <remarks>
        ///     The caller must set <see cref="Chunk" /> and <see cref="BoundaryBatch" />. This method replaces the
        ///     other fields.
        /// </remarks>
        public void Initialize()
        {
            TransportChunk chunk = Chunk;
            ChunkBoundaryEvents.Batch boundaryBatch = BoundaryBatch;
            this = default;
            Chunk = chunk;
            BoundaryBatch = boundaryBatch;

            int voxelCount = chunk.VoxelCount;
            int activeAirCount = chunk.ActiveAirCount;
            int edgeSlotCount = checked(voxelCount * FaceDirections.Count);
            try
            {
                BoundaryEligible = ArrayPool<bool>.Shared.Rent(Math.Max(1, activeAirCount));
                BulkMoleFractions = ArrayPool<Scalar>.Shared.Rent(edgeSlotCount);
                Capacitance = ArrayPool<MolePerPascal>.Shared.Rent(voxelCount);
                Diffusion.Initialize(chunk, chunk.Solver.HasRestrictedFaces);
                EdgeConductance = ArrayPool<MolePerPascal>.Shared.Rent(edgeSlotCount);
                IncidentConductance = ArrayPool<MolePerPascal>.Shared.Rent(voxelCount);
                MaximumRelativePressureDeltas = ArrayPool<Scalar>.Shared.Rent(Math.Max(1, activeAirCount));
                TotalMoles = ArrayPool<Mole>.Shared.Rent(voxelCount);

                Array.Clear(Capacitance, 0, voxelCount);
                Array.Clear(IncidentConductance, 0, voxelCount);

                // Bulk flow commits through this writer. The sleep decision completes it and opens a new writer for
                // diffusion.
                Diffusion.Writer = chunk.Solver.BeginWrite([]);
            }
            catch
            {
                Release();
                throw;
            }
        }

        /// <summary>
        ///     Returns every rented buffer and clears references held by the workspace.
        /// </summary>
        public void Release()
        {
            PooledBuffer.Return(BoundaryEligible);
            PooledBuffer.Return(BulkMoleFractions);
            PooledBuffer.Return(Capacitance);
            Diffusion.Release();
            PooledBuffer.Return(EdgeConductance);
            PooledBuffer.Return(IncidentConductance);
            PooledBuffer.Return(MaximumRelativePressureDeltas);
            PooledBuffer.Return(TotalMoles);

            this = default;
        }
    }

    private readonly struct ResolveWorkspaceAction(ChunkWorkspace[] workspaces, VoxelWorkItem[] workItems)
        : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem workItem = workItems[index];
            ResolveWorkspace(ref workspaces[workItem.WorkspaceIndex], workItem);
        }
    }

    private readonly struct ComputeConductanceAction(
        ChunkWorkspace[] workspaces,
        VoxelWorkItem[] workItems,
        TransportConfig config) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem workItem = workItems[index];
            ComputeConductance(ref workspaces[workItem.WorkspaceIndex], workItem, config);
        }
    }

    private readonly struct ReduceConductanceAction(
        ChunkWorkspace[] workspaces,
        VoxelWorkItem[] workItems,
        TransportConfig config) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem workItem = workItems[index];
            ReduceIncidentConductance(ref workspaces[workItem.WorkspaceIndex], workItem, config);
        }
    }

    private readonly struct ComputeBulkFlowAction(
        ChunkWorkspace[] workspaces,
        VoxelWorkItem[] workItems,
        TransportConfig config) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem workItem = workItems[index];
            ComputeBulkFlow(ref workspaces[workItem.WorkspaceIndex], workItem, config);
        }
    }

    private readonly struct GatherBulkDeltasAction(
        ChunkWorkspace[] workspaces,
        VoxelWorkItem[] workItems,
        TransportConfig config) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem workItem = workItems[index];
            GatherBulkDeltas(ref workspaces[workItem.WorkspaceIndex], workItem, config);
        }
    }

    private readonly struct ApplyBulkDeltasAction(
        ChunkWorkspace[] workspaces,
        VoxelWorkItem[] workItems,
        RunInputs run) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem workItem = workItems[index];
            ref DiffusionWorkspace diffusion = ref workspaces[workItem.WorkspaceIndex].Diffusion;
            SpeciesDiffusionKernel.ApplyDeltas(ref diffusion, workItem.Start, workItem.Length);
            SpeciesDiffusionKernel.PrepareDiffusion(
                ref diffusion, workItem.Start, workItem.Length, run.Config, run.DeltaTime);
        }
    }

    private readonly struct GatherDiffusionDeltasAction(
        ChunkWorkspace[] workspaces,
        VoxelWorkItem[] workItems,
        TransportConfig config) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem workItem = workItems[index];
            SpeciesDiffusionKernel.GatherDiffusionDeltas(
                ref workspaces[workItem.WorkspaceIndex].Diffusion, workItem.Start, workItem.Length, config);
        }
    }

    private readonly struct ApplyDiffusionDeltasAction(
        ChunkWorkspace[] workspaces,
        VoxelWorkItem[] workItems) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem workItem = workItems[index];
            SpeciesDiffusionKernel.ApplyDeltas(
                ref workspaces[workItem.WorkspaceIndex].Diffusion, workItem.Start, workItem.Length);
        }
    }

    private readonly struct PublishBoundaryEventsAction(ChunkWorkspace[] workspaces) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            PublishBoundaryEvents(ref workspaces[index]);
        }
    }
}
