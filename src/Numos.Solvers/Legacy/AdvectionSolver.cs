using System.Buffers;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Legacy;

/// <summary>
///     Runs the <c>advection</c> stage: intra-chunk pressure advection and per-species diffusion in parallel phases
///     that run in a fixed order.
/// </summary>
/// <remarks>
///     <para>
///         The stage calculates and applies bulk advection before diffusion, so no pass reads partly applied work of
///         the other pass. Thus, a gas can move one time through bulk flow and one time through diffusion in the same
///         tick. The diffusion phases come from <see cref="SpeciesDiffusionKernel" />.
///     </para>
///     <para>
///         The stage reads the pressure cache as it finds it. Every commit keeps the pressure and heat capacity caches
///         current.
///     </para>
///     <para>
///         A blocked face moves no gas. In a chunk with <see cref="AtmosSolverChunk.HasRestrictedFaces" />, the bulk
///         flow and diffusion of each gas across a face scale by <see cref="TransportPhysics.EffectiveFaceFactor" /> of
///         the face factor and the <see cref="TransportPhysics.GrahamFactor" /> of the gas. Thus, a light gas leaks
///         through a partly open face faster than a heavy gas. The sleep score counts a partly open face like an open
///         one.
///     </para>
///     <para>
///         Each awake chunk writes its face voxels into <see cref="ChunkBoundaryEvents" />, and <c>boundary-flow</c>
///         reads them in the same tick.
///     </para>
/// </remarks>
[AtmosSolver(
    NumosStages.Advection,
    RunsPerSecond = NumosStages.GasRunsPerSecond,
    Configurations = [GasTransportConfig.ConfigurationKey],
    Description = "Legacy pressure-relaxation gas advection inside each chunk.")]
internal sealed partial class AdvectionSolver : IAtmosWorldSolver
{
    // GatherBulkDeltas handles this many active-air entries in each gas loop.
    private const int GatherBlock = 32;

    // Up to this many columns, a gather keeps its table of molar heat capacities on the stack.
    private const int StackGasLimit = 64;
    // The most terms that one voxel can have: an outflow in each of its six directions and an inflow from each of its
    // six neighbors.
    private const int MaximumTerms = FaceDirections.Count * 2;

    [NumosIgnore]
    private readonly LegacyStageChunks _chunks = new();

    [NumosIgnore]
    private TransportConfig? _config;
    [NumosIgnore]
    private int[] _heatedIndices = [];
    [NumosIgnore]
    private int[] _awakeIndices = [];

    // This field holds the sleep revision at the last heat check of the sleeping chunks. A restore increases the
    // revision, so the stage examines the sleeping chunks again after a restore.
    [NumosIgnore]
    private long _sleepRevisionChecked;

    public void Solve(AtmosWorldSolverContext context)
    {
        TransportConfig config = TransportConfig.Get(ref _config, context.Config);
        var run = new RunInputs(
            config,
            context.DeltaTime,
            context.Interval,
            TransportSchedule.SecondsToTicks(config.SleepDelay, context.World.TickRate));

        IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
        _chunks.DropRemoved(simulations);

        // HeatWake wakes each chunk at once, so a chunk that this call wakes is part of the awake loop of this run.
        long sleepRevision = context.SleepRevision;
        if (sleepRevision != _sleepRevisionChecked)
        {
            var test = new HeatWakeTest(config.SleepEpsilon);
            for (int index = 0; index < simulations.Count; index++)
                HeatWake.WakeHeatedChunks(context.Chunks(simulations[index]), test, ref _heatedIndices);

            _sleepRevisionChecked = sleepRevision;
        }

        for (int index = 0; index < simulations.Count; index++)
            SolveSimulation(context, simulations[index], run);
    }

    public void OnRestored()
    {
        _chunks.ForgetAll();
    }

    /// <summary>
    ///     Advances advection for each awake chunk of one simulation and publishes its boundary voxels.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         With sufficient chunks to use all of the worker pool, each worker owns a full chunk solve. For smaller
    ///         workloads, the stage divides the active voxels into tiles and moves them through the same phases behind
    ///         barriers. Each phase is tile-major. The tile that owns a voxel makes and consumes its scratch state.
    ///         This includes the bulk-delta and diffusion-delta gathers.
    ///     </para>
    ///     <para>
    ///         Each barrier from the conductance phase onward guards a necessary cross-tile read-after-write. The
    ///         incident reduction reads the edge conductance of the neighbor. Bulk flow reads the incident conductance
    ///         of the neighbor. The bulk gather reads the outgoing fractions of the neighbor. The diffusion gather
    ///         reads the post-bulk moles and temperature of the neighbor. The two schedules call the same phase methods
    ///         in the same order, so a chunk solved whole and a chunk solved in tiles give the same state.
    ///     </para>
    /// </remarks>
    private void SolveSimulation(AtmosWorldSolverContext context, AtmosSimulation simulation, RunInputs run)
    {
        AtmosSolverChunks chunks = context.Chunks(simulation);
        int awakeCount = chunks.AwakeCount;
        if (awakeCount == 0)
            return;

        if (awakeCount > _awakeIndices.Length)
            Array.Resize(ref _awakeIndices, Math.Max(awakeCount, Math.Max(4, _awakeIndices.Length * 2)));

        int awakeIndexCount = chunks.CopyAwakeIndices(_awakeIndices);
        LegacyChunks legacyChunks = _chunks.For(simulation);
        ChunkWorkspace[]? workspaces = null;
        ChunkBoundaryEvents? events = null;
        int maximumBoundaryEvents = 0;
        int workspaceCount = 0;
        long tick = context.TickCount;
        VoxelWorkItem[]? voxelWorkItems = null;
        bool workspacesReleased = false;

        try
        {
            for (int index = 0; index < awakeIndexCount; index++)
            {
                AtmosSolverChunk solver = chunks[_awakeIndices[index]];
                if (solver.ColumnCount == 0)
                {
                    // An awake chunk with no gas has no gas to move. Its sleep timer must advance for each run, as
                    // after a usual bulk-flow pass.
                    SleepPolicy.UpdateSleepState(legacyChunks.Get(solver), run.Config, 0f, run.Interval, run.SleepDelayTicks);

                    continue;
                }

                // boundary-flow reads only the events of its own tick, and a restore discards the storage. Thus, a run
                // with no chunk to solve does not change the storage and does not do the lookup.
                if (events is null)
                {
                    events = simulation.GetSolverData(ChunkBoundaryEvents.FlowKey);
                    events.BeginTick(tick);
                    maximumBoundaryEvents = ThermodynamicsSolver.GetBoundaryVoxelCount(simulation.ChunkDimensions);
                    workspaces = ArrayPool<ChunkWorkspace>.Shared.Rent(awakeIndexCount);
                }

                ref ChunkWorkspace workspace = ref workspaces![workspaceCount++];
                workspace = default;
                workspace.Chunk = legacyChunks.Get(solver);
                workspace.BoundaryBatch =
                    events.AddBatch(solver.Position, Math.Min(solver.ActiveAirIndices.Length, maximumBoundaryEvents));
            }

            if (workspaceCount == 0)
                return;

            // When there are sufficient chunks to fill the worker pool, each chunk stays on one worker. This prevents
            // global barriers and decreases the life of the scratch buffers. The operation order in each chunk stays
            // the same as in the tiled schedule.
            voxelWorkItems = VoxelTiling.Plan(
                new WorkspaceActiveAirCounts(workspaces!),
                workspaceCount,
                AtmosParallel.WorkerCount,
                out int voxelWorkItemCount);

            if (voxelWorkItems == null)
            {
                workspacesReleased = true;
                AtmosParallel.Run(workspaceCount, new SolveChunkWorkspaceAction(workspaces!, run));
                return;
            }

            AtmosParallel.Run(workspaceCount, new InitializeWorkspaceAction(workspaces!));
            AtmosParallel.Run(voxelWorkItemCount, new ResolveWorkspaceAction(workspaces!, voxelWorkItems));
            AtmosParallel.Run(voxelWorkItemCount, new ComputeConductanceAction(workspaces!, voxelWorkItems, run.Config));
            AtmosParallel.Run(voxelWorkItemCount, new ReduceConductanceAction(workspaces!, voxelWorkItems, run.Config));
            AtmosParallel.Run(voxelWorkItemCount, new ComputeBulkFlowAction(workspaces!, voxelWorkItems, run.Config));
            AtmosParallel.Run(voxelWorkItemCount, new GatherBulkDeltasAction(workspaces!, voxelWorkItems, run.Config));
            AtmosParallel.Run(voxelWorkItemCount, new ApplyBulkDeltasAction(workspaces!, voxelWorkItems, run));

            for (int workspaceIndex = 0; workspaceIndex < workspaceCount; workspaceIndex++)
                DecideSleepBetweenCommits(ref workspaces![workspaceIndex], run);

            AtmosParallel.Run(voxelWorkItemCount, new GatherDiffusionDeltasAction(workspaces!, voxelWorkItems, run.Config));
            AtmosParallel.Run(voxelWorkItemCount, new ApplyDiffusionDeltasAction(workspaces!, voxelWorkItems));
            for (int workspaceIndex = 0; workspaceIndex < workspaceCount; workspaceIndex++)
                workspaces![workspaceIndex].Diffusion.Writer.Complete();

            AtmosParallel.Run(workspaceCount, new PublishBoundaryEventsAction(workspaces!));
        }
        finally
        {
            if (voxelWorkItems != null)
                VoxelTiling.Return(voxelWorkItems);

            if (workspaces != null)
            {
                if (!workspacesReleased)
                    AtmosParallel.Run(workspaceCount, new ReleaseWorkspaceAction(workspaces));

                Array.Clear(workspaces, 0, workspaceCount);
                ArrayPool<ChunkWorkspace>.Shared.Return(workspaces);
            }
        }
    }

    /// <summary>
    ///     Runs all phases, in their order, for one chunk while the calling worker owns its workspace.
    /// </summary>
    /// <param name="workspace">The initialized scratch storage for the chunk.</param>
    /// <param name="workspaceIndex">The workspace index that the work items made in this method contain.</param>
    /// <param name="run">The inputs of the run.</param>
    private static void SolveChunkWorkspace(ref ChunkWorkspace workspace, int workspaceIndex, RunInputs run)
    {
        TransportConfig config = run.Config;
        var workItem = new VoxelWorkItem(workspaceIndex, 0, workspace.Chunk.ActiveAirCount);
        ResolveWorkspace(ref workspace, workItem);
        ComputeConductance(ref workspace, workItem, config);
        ReduceIncidentConductance(ref workspace, workItem, config);
        ComputeBulkFlow(ref workspace, workItem, config);
        GatherBulkDeltas(ref workspace, workItem, config);
        SpeciesDiffusionKernel.ApplyDeltas(ref workspace.Diffusion, workItem.Start, workItem.Length);
        SpeciesDiffusionKernel.PrepareDiffusion(ref workspace.Diffusion, workItem.Start, workItem.Length, config, run.DeltaTime);

        DecideSleepBetweenCommits(ref workspace, run);

        SpeciesDiffusionKernel.GatherDiffusionDeltas(ref workspace.Diffusion, workItem.Start, workItem.Length, config);
        SpeciesDiffusionKernel.ApplyDeltas(ref workspace.Diffusion, workItem.Start, workItem.Length);
        workspace.Diffusion.Writer.Complete();

        PublishBoundaryEvents(ref workspace);
    }

    /// <summary>
    ///     Fills the tile's moles, capacitance, and neighbor buffers from the chunk's gas and pressure cache.
    /// </summary>
    /// <param name="workspace">The workspace that contains the chunk of the tile and the scratch buffers.</param>
    /// <param name="workItem">The active-air range owned by this invocation.</param>
    private static void ResolveWorkspace(ref ChunkWorkspace workspace, VoxelWorkItem workItem)
    {
        TransportChunk chunk = workspace.Chunk;
        AtmosSolverChunk view = chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        ReadOnlySpan<Pascal> pressures = view.Pressure;
        MolePerPascal[] capacitance = workspace.Capacitance;
        int gasCount = view.ColumnCount;
        int end = workItem.Start + workItem.Length;
        int activeIndex = workItem.Start;

        while (activeIndex < end)
        {
            int start = activeAir[activeIndex++];
            int length = 1;
            while (activeIndex < end && activeAir[activeIndex] == start + length)
            {
                activeIndex++;
                length++;
            }

            Span<Mole> totalMoles = workspace.TotalMoles.AsSpan(start, length);
            totalMoles.Clear();

            // Keep the gas-channel order and the addition order of each voxel. A horizontal reduction changes the
            // floating-point rounding and thus the deterministic replay state.
            for (int gas = 0; gas < gasCount; gas++)
                TensorPrimitives.Add<float>(totalMoles, view.ColumnMoles(gas).Slice(start, length), totalMoles);

            for (int index = 0; index < length; index++)
            {
                int voxelIndex = start + index;
                Pascal pressure = pressures[voxelIndex];
                if (pressure > 0f && totalMoles[index] > 0f)
                    capacitance[voxelIndex] = totalMoles[index] / pressure;
            }
        }

        ushort[] neighborIndices = workspace.Diffusion.NeighborIndices;
        AtmosVoxelNeighborKind[] neighborKinds = workspace.Diffusion.NeighborKinds;
        int[] neighborCounts = workspace.Diffusion.NeighborCounts;
        bool[] boundaryEligible = workspace.BoundaryEligible;
        bool restricted = workspace.Diffusion.RestrictedFaces;
        Scalar[] faceFactors = workspace.Diffusion.FaceFactors;
        for (activeIndex = workItem.Start; activeIndex < end; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            Int3 position = chunk.GetXyzInt3(voxelIndex);
            int slotBase = activeIndex * FaceDirections.Count;
            neighborCounts[voxelIndex] = view.ResolveNeighbors(
                position,
                neighborIndices.AsSpan(slotBase, FaceDirections.Count),
                neighborKinds.AsSpan(slotBase, FaceDirections.Count));

            boundaryEligible[activeIndex] = view.IsBoundary(position);
            if (!restricted)
                continue;

            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                if (neighborKinds[slotBase + direction] != AtmosVoxelNeighborKind.Blocked)
                    faceFactors[slotBase + direction] = view.GetFaceFactor(voxelIndex, direction);
            }
        }
    }

    /// <summary>
    ///     Converts the configured pressure transfer across one directed edge into mole conductance.
    /// </summary>
    /// <param name="config">The configuration table of the run.</param>
    /// <param name="pressures">The chunk's pressure cache.</param>
    /// <param name="temperatures">The chunk's temperatures.</param>
    /// <param name="pressurePerMoleKelvin">The chunk's <c>R/V</c> per voxel, or empty for the configured one.</param>
    /// <param name="voxelIndex">The source-side voxel index.</param>
    /// <param name="neighborIndex">The neighbor voxel index, ignored for pressure when the neighbor is void.</param>
    /// <param name="isVoid">
    ///     <see langword="true" /> if the neighbor is zero-pressure space out of the atmosphere.
    /// </param>
    /// <returns>The nonnegative mole conductance for the pressure difference.</returns>
    private static MolePerPascal CalculateBulkConductance(
        TransportConfig config,
        ReadOnlySpan<Pascal> pressures,
        ReadOnlySpan<Kelvin> temperatures,
        ReadOnlySpan<PascalPerMoleKelvin> pressurePerMoleKelvin,
        int voxelIndex,
        int neighborIndex,
        bool isVoid)
    {
        Pascal currentPressure = pressures[voxelIndex];
        Pascal neighborPressure = isVoid ? 0f : pressures[neighborIndex];
        Pascal pressureDelta = currentPressure - neighborPressure;
        if (pressureDelta == 0f)
            return 0f;

        int upstreamIndex = pressureDelta > 0f ? voxelIndex : neighborIndex;
        Pascal absolutePressureDelta = MathF.Abs(pressureDelta);
        Kelvin upstreamTemperature = config.GetValidatedTemp(temperatures[upstreamIndex]);
        Mole advectedMoles = TransportPhysics.BulkFlowMoles(
            config.BulkFlowCoefficient,
            absolutePressureDelta,
            upstreamTemperature,
            FacePressurePerMoleKelvin(config, pressurePerMoleKelvin, voxelIndex, neighborIndex, isVoid));

        return advectedMoles > 0f ? advectedMoles / absolutePressureDelta : 0f;
    }

    /// <summary>
    ///     Returns the <c>R/V</c> of the face between a voxel and an in-chunk neighbor, for
    ///     <see cref="TransportPhysics.BulkFlowMoles" />.
    /// </summary>
    /// <param name="config">The configuration table of the run.</param>
    /// <param name="pressurePerMoleKelvin">The chunk's <c>R/V</c> per voxel, or empty for the configured one.</param>
    /// <param name="voxelIndex">The voxel index.</param>
    /// <param name="neighborIndex">The neighbor voxel index, ignored when the neighbor is void.</param>
    /// <param name="isVoid"><see langword="true" /> if the neighbor is void.</param>
    /// <remarks>
    ///     <para>
    ///         An air face takes <c>R/V_f</c> with the face volume <c>V_f = o·V = min(V_a, V_b, V)</c>: the largest of
    ///         the two voxels' <c>R/V</c> and the configured one. One step then closes the pair's difference by
    ///         <c>k·V_f·(1/V_a + 1/V_b)</c>, the rate of an open area <c>o·A</c>, and <c>V_f ≤ min(V_a, V_b)</c>
    ///         keeps it at most <c>2k</c>. Two voxels of gas volume <c>V</c> or more get the configured <c>R/V</c>.
    ///     </para>
    ///     <para>
    ///         Void has no gas volume, so a face into void takes the voxel's own <c>R/V</c>.
    ///     </para>
    /// </remarks>
    private static PascalPerMoleKelvin FacePressurePerMoleKelvin(
        TransportConfig config,
        ReadOnlySpan<PascalPerMoleKelvin> pressurePerMoleKelvin,
        int voxelIndex,
        int neighborIndex,
        bool isVoid)
    {
        if (pressurePerMoleKelvin.IsEmpty)
            return config.PressurePerMoleKelvin;

        PascalPerMoleKelvin own = pressurePerMoleKelvin[voxelIndex];
        if (isVoid)
            return own;

        return MathF.Max(MathF.Max(own, pressurePerMoleKelvin[neighborIndex]), config.PressurePerMoleKelvin);
    }

    /// <summary>
    ///     Calculates the directed edge conductance for each source voxel in a tile.
    /// </summary>
    /// <param name="workspace">The workspace that contains the resolved geometry and the conductance output.</param>
    /// <param name="workItem">The active-air range owned by this invocation.</param>
    /// <param name="config">The configuration table of the run.</param>
    /// <remarks>
    ///     In a restricted chunk the conductance of a face scales by
    ///     <see cref="TransportPhysics.EffectiveFaceFactor" /> for the lightest gas in the chunk. No gas moves a larger
    ///     share of the bulk flow across the face, so the limiter in <see cref="ComputeBulkFlow" /> limits each gas.
    /// </remarks>
    private static void ComputeConductance(ref ChunkWorkspace workspace, VoxelWorkItem workItem, TransportConfig config)
    {
        if (workspace.Diffusion.RestrictedFaces)
            ComputeConductance<RestrictedFaces>(ref workspace, workItem, config);
        else
            ComputeConductance<OpenFaces>(ref workspace, workItem, config);
    }

    private static void ComputeConductance<TFaces>(
        ref ChunkWorkspace workspace, VoxelWorkItem workItem, TransportConfig config)
        where TFaces : struct, IFaceScaling
    {
        AtmosSolverChunk view = workspace.Chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        ReadOnlySpan<Pascal> pressures = view.Pressure;
        ReadOnlySpan<Kelvin> temperatures = view.Temperature;
        ReadOnlySpan<PascalPerMoleKelvin> pressurePerMoleKelvin =
            view.HasOccupiedVolume ? view.PressurePerMoleKelvin : default;

        MolePerPascal[] edgeConductance = workspace.EdgeConductance;
        MolePerPascal[] capacitance = workspace.Capacitance;
        ushort[] neighborIndices = workspace.Diffusion.NeighborIndices;
        AtmosVoxelNeighborKind[] neighborKinds = workspace.Diffusion.NeighborKinds;
        Scalar[] faceFactors = workspace.Diffusion.FaceFactors;
        Scalar maximumGrahamFactor = 0f;
        if (TFaces.IsRestricted)
        {
            for (int gas = 0; gas < view.ColumnCount; gas++)
                maximumGrahamFactor = MathF.Max(maximumGrahamFactor, config.GetGrahamFactor(view.GetColumnGasId(gas)));
        }

        int end = workItem.Start + workItem.Length;
        for (int activeIndex = workItem.Start; activeIndex < end; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int edgeBase = voxelIndex * FaceDirections.Count;
            Array.Clear(edgeConductance, edgeBase, FaceDirections.Count);
            if (capacitance[voxelIndex] == 0f)
                continue;

            int neighborBase = activeIndex * FaceDirections.Count;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                AtmosVoxelNeighborKind neighborKind = neighborKinds[neighborBase + direction];
                if (neighborKind == AtmosVoxelNeighborKind.Blocked)
                    continue;

                MolePerPascal conductance = CalculateBulkConductance(
                    config,
                    pressures,
                    temperatures,
                    pressurePerMoleKelvin,
                    voxelIndex,
                    neighborIndices[neighborBase + direction],
                    neighborKind == AtmosVoxelNeighborKind.Void);

                if (TFaces.IsRestricted)
                {
                    conductance *= TransportPhysics.EffectiveFaceFactor(faceFactors[neighborBase + direction], maximumGrahamFactor);
                }

                edgeConductance[edgeBase + direction] = conductance;
            }
        }
    }

    /// <summary>
    ///     Gathers directed edge conductance into the incident conductance of each destination voxel.
    /// </summary>
    /// <param name="workspace">The workspace that contains the completed edge conductance.</param>
    /// <param name="workItem">The destination active-air range owned by this invocation.</param>
    /// <param name="config">The configuration table of the run.</param>
    /// <remarks>
    ///     The self-conductance of the voxel is part of the scaling denominator, so outflows at the same time cannot
    ///     overshoot equilibrium. All edge writers must complete before this method runs.
    /// </remarks>
    private static void ReduceIncidentConductance(
        ref ChunkWorkspace workspace,
        VoxelWorkItem workItem,
        TransportConfig config)
    {
        AtmosSolverChunk view = workspace.Chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        ReadOnlySpan<Pascal> pressures = view.Pressure;
        ReadOnlySpan<Kelvin> temperatures = view.Temperature;
        ReadOnlySpan<PascalPerMoleKelvin> pressurePerMoleKelvin =
            view.HasOccupiedVolume ? view.PressurePerMoleKelvin : default;

        MolePerPascal[] edgeConductance = workspace.EdgeConductance;
        MolePerPascal[] incidentConductance = workspace.IncidentConductance;
        MolePerPascal[] capacitance = workspace.Capacitance;
        ushort[] neighborIndices = workspace.Diffusion.NeighborIndices;
        AtmosVoxelNeighborKind[] neighborKinds = workspace.Diffusion.NeighborKinds;
        int end = workItem.Start + workItem.Length;
        for (int activeIndex = workItem.Start; activeIndex < end; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int slotBase = activeIndex * FaceDirections.Count;
            MolePerPascal incident = 0f;

            if (capacitance[voxelIndex] != 0f)
            {
                Kelvin upstreamTemperature = config.GetValidatedTemp(temperatures[voxelIndex]);
                Mole advectedMoles = TransportPhysics.BulkFlowMoles(
                    config.BulkFlowCoefficient,
                    pressures[voxelIndex],
                    upstreamTemperature,
                    pressurePerMoleKelvin.IsEmpty ? config.PressurePerMoleKelvin : pressurePerMoleKelvin[voxelIndex]);

                incident = advectedMoles / pressures[voxelIndex];
            }

            // This tile owns the destination and gathers the two directed copies of each air edge after the
            // conductance phase is completed.
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                AtmosVoxelNeighborKind neighborKind = neighborKinds[slotBase + direction];
                if (neighborKind == AtmosVoxelNeighborKind.Blocked)
                    continue;

                ushort neighborIndex = neighborIndices[slotBase + direction];
                if (capacitance[voxelIndex] != 0f)
                    incident += edgeConductance[voxelIndex * FaceDirections.Count + direction];

                if (neighborKind == AtmosVoxelNeighborKind.Air && capacitance[neighborIndex] != 0f)
                    incident += edgeConductance[neighborIndex * FaceDirections.Count + (direction ^ 1)];
            }

            incidentConductance[voxelIndex] = incident;
        }
    }

    /// <summary>
    ///     Calculates stable outgoing bulk-flow fractions and pressure activity for a voxel tile.
    /// </summary>
    /// <param name="workspace">The workspace that contains the pressure, capacitance, and conductance data.</param>
    /// <param name="workItem">The active-air range owned by this invocation.</param>
    /// <param name="config">The configuration table of the run.</param>
    /// <remarks>
    ///     This phase reads the pressure snapshot of the tick and records fractions, and does not change gas channels.
    ///     Source and neighbor conductance scaling limits the transfers that occur at the same time. It also prevents
    ///     checkerboard instability at aggressive bulk-flow coefficients.
    /// </remarks>
    private static void ComputeBulkFlow(ref ChunkWorkspace workspace, VoxelWorkItem workItem, TransportConfig config)
    {
        AtmosSolverChunk view = workspace.Chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        ReadOnlySpan<Pascal> pressures = view.Pressure;
        ReadOnlySpan<Kelvin> temperatures = view.Temperature;
        ReadOnlySpan<PascalPerMoleKelvin> pressurePerMoleKelvin =
            view.HasOccupiedVolume ? view.PressurePerMoleKelvin : default;

        Scalar[] bulkMoleFractions = workspace.BulkMoleFractions;
        Scalar[] maximumRelativePressureDeltas = workspace.MaximumRelativePressureDeltas;
        bool[] boundaryEligible = workspace.BoundaryEligible;
        Mole[] totalMolesByVoxel = workspace.TotalMoles;
        MolePerPascal[] capacitance = workspace.Capacitance;
        MolePerPascal[] incidentConductance = workspace.IncidentConductance;
        ushort[] neighborIndices = workspace.Diffusion.NeighborIndices;
        AtmosVoxelNeighborKind[] neighborKinds = workspace.Diffusion.NeighborKinds;
        int end = workItem.Start + workItem.Length;
        for (int activeIndex = workItem.Start; activeIndex < end; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int slotBase = activeIndex * FaceDirections.Count;

            // Fractions are voxel-indexed. The bulk gather reads a neighbor's outgoing fraction toward this voxel and
            // knows that neighbor only by voxel index.
            int fractionBase = voxelIndex * FaceDirections.Count;
            bool isBoundary = boundaryEligible[activeIndex];
            Array.Clear(bulkMoleFractions, fractionBase, FaceDirections.Count);
            maximumRelativePressureDeltas[activeIndex] = 0f;
            boundaryEligible[activeIndex] = false;

            Pascal currentPressure = pressures[voxelIndex];
            if (currentPressure == 0f)
                continue;

            Mole totalMoles = totalMolesByVoxel[voxelIndex];
            if (totalMoles <= 0f)
                continue;

            Scalar maximumRelativePressureDelta = 0f;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                AtmosVoxelNeighborKind neighborKind = neighborKinds[slotBase + direction];
                if (neighborKind == AtmosVoxelNeighborKind.Blocked)
                    continue;

                ushort neighborIndex = neighborIndices[slotBase + direction];
                Pascal neighborPressure = neighborKind == AtmosVoxelNeighborKind.Void ? 0f : pressures[neighborIndex];
                Pascal pressureDelta = currentPressure - neighborPressure;
                Scalar relativePressureDelta = SleepPolicy.RelativePressureDelta(currentPressure, neighborPressure);
                maximumRelativePressureDelta = MathF.Max(maximumRelativePressureDelta, relativePressureDelta);

                if (pressureDelta <= 0f)
                    continue;

                Kelvin sourceTemperature = config.GetValidatedTemp(temperatures[voxelIndex]);
                Mole advectedMoles = TransportPhysics.BulkFlowMoles(
                    config.BulkFlowCoefficient,
                    pressureDelta,
                    sourceTemperature,
                    FacePressurePerMoleKelvin(
                        config,
                        pressurePerMoleKelvin,
                        voxelIndex,
                        neighborIndex,
                        neighborKind == AtmosVoxelNeighborKind.Void));

                if (advectedMoles <= 0f)
                    continue;

                MolePerPascal sourceIncident = incidentConductance[voxelIndex];
                Scalar sourceTerm = sourceIncident > 0f
                    ? capacitance[voxelIndex] / sourceIncident
                    : 1f;

                MolePerPascal neighborCapacity = capacitance[neighborIndex];
                MolePerPascal neighborIncident = incidentConductance[neighborIndex];
                Scalar neighborTerm =
                    neighborKind == AtmosVoxelNeighborKind.Void || neighborCapacity <= 0f || neighborIncident <= 0f
                        ? 1f
                        : neighborCapacity / neighborIncident;

                Scalar scale = MathF.Min(1f, MathF.Min(sourceTerm, neighborTerm));
                advectedMoles *= scale;
                if (advectedMoles > 0f)
                    bulkMoleFractions[fractionBase + direction] = advectedMoles / totalMoles;
            }

            maximumRelativePressureDeltas[activeIndex] = maximumRelativePressureDelta;
            boundaryEligible[activeIndex] = isBoundary;
        }
    }

    /// <summary>
    ///     Gathers all bulk-flow mole and thermal-energy deltas owed to the destination voxels in one tile.
    /// </summary>
    /// <param name="workspace">The workspace that contains the completed bulk fractions and the delta buffers.</param>
    /// <param name="workItem">The destination active-air range owned by this invocation.</param>
    /// <param name="config">The configuration table of the run.</param>
    /// <remarks>
    ///     <para>
    ///         Each air neighbor that flows to a destination credits it. The gather debits the destination one time for
    ///         each outgoing direction of its own, void directions included, because transfers into void remove gas. A
    ///         credit adds <c>n · Cv · (T_source − T_destination)</c> of energy. A debit leaves at the temperature of
    ///         the destination, so it adds no energy. The gather builds the gas-independent term list one time for each
    ///         voxel. The loop for each gas then reads only the mole channel of that gas.
    ///     </para>
    ///     <para>
    ///         The term list is in order of ascending source voxel index
    ///         (<see cref="FaceDirections.AscendingSourceSlots" />). The terms of each source stay in direction order.
    ///         A different order changes the floating-point rounding and thus the deterministic replay state.
    ///     </para>
    ///     <para>
    ///         In a restricted chunk each term's moles of a gas scale by
    ///         <see cref="TransportPhysics.EffectiveFaceFactor" /> of the term's face and the gas. The source's debit
    ///         and the neighbor's credit read the same moles, fraction, and face factor, so they move the same amount.
    ///     </para>
    /// </remarks>
    private static void GatherBulkDeltas(ref ChunkWorkspace workspace, VoxelWorkItem workItem, TransportConfig config)
    {
        if (workspace.Diffusion.RestrictedFaces)
            GatherBulkDeltas<RestrictedFaces>(ref workspace, workItem, config);
        else
            GatherBulkDeltas<OpenFaces>(ref workspace, workItem, config);
    }

    private static void GatherBulkDeltas<TFaces>(
        ref ChunkWorkspace workspace, VoxelWorkItem workItem, TransportConfig config)
        where TFaces : struct, IFaceScaling
    {
        AtmosSolverChunk view = workspace.Chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        ReadOnlySpan<Kelvin> temperatures = view.Temperature;
        ReadOnlySpan<int> ascendingSlots = FaceDirections.AscendingSourceSlots;
        Scalar[] bulkMoleFractions = workspace.BulkMoleFractions;
        ushort[] neighborIndices = workspace.Diffusion.NeighborIndices;
        AtmosVoxelNeighborKind[] neighborKinds = workspace.Diffusion.NeighborKinds;
        Mole[] moleDeltas = workspace.Diffusion.MoleDeltas;
        Joule64[] energyDeltas = workspace.Diffusion.EnergyDeltas;
        Scalar[] faceFactors = workspace.Diffusion.FaceFactors;
        int gasCount = view.ColumnCount;
        int end = workItem.Start + workItem.Length;
        JoulePerMoleKelvin[]? rentedHeatCapacities = null;
        Span<JoulePerMoleKelvin> heatCapacities = gasCount <= StackGasLimit
            ? stackalloc JoulePerMoleKelvin[StackGasLimit]
            : rentedHeatCapacities = ArrayPool<JoulePerMoleKelvin>.Shared.Rent(gasCount);

        for (int gas = 0; gas < gasCount; gas++)
            heatCapacities[gas] = config.GetMolarHeatCapacityAtConstantVolume(view.GetColumnGasId(gas));

        Scalar[]? rentedGrahamFactors = null;
        Span<Scalar> grahamFactors = TFaces.IsRestricted && gasCount > StackGasLimit
            ? rentedGrahamFactors = ArrayPool<Scalar>.Shared.Rent(gasCount)
            : stackalloc Scalar[TFaces.IsRestricted ? StackGasLimit : 0];

        if (TFaces.IsRestricted)
        {
            for (int gas = 0; gas < gasCount; gas++)
                grahamFactors[gas] = config.GetGrahamFactor(view.GetColumnGasId(gas));
        }

        Span<BulkTransferTerm> terms = stackalloc BulkTransferTerm[GatherBlock * MaximumTerms];
        Span<int> termCounts = stackalloc int[GatherBlock];
        Span<Joule64> energyTotals = stackalloc Joule64[GatherBlock];

        for (int blockStart = workItem.Start; blockStart < end; blockStart += GatherBlock)
        {
            int blockLength = Math.Min(GatherBlock, end - blockStart);
            for (int index = 0; index < blockLength; index++)
            {
                int activeIndex = blockStart + index;
                ushort voxelIndex = activeAir[activeIndex];
                int slotBase = activeIndex * FaceDirections.Count;
                int termBase = index * MaximumTerms;
                int termCount = 0;
                Kelvin destinationTemperature = config.GetValidatedTemp(temperatures[voxelIndex]);

                for (int order = 0; order < ascendingSlots.Length; order++)
                {
                    int direction = ascendingSlots[order];
                    if (direction == FaceDirections.SelfSourceSlot)
                    {
                        int fractionBase = voxelIndex * FaceDirections.Count;
                        for (int outgoing = 0; outgoing < FaceDirections.Count; outgoing++)
                        {
                            Scalar moleFraction = bulkMoleFractions[fractionBase + outgoing];
                            if (moleFraction <= 0f)
                                continue;

                            Scalar outgoingFactor = TFaces.IsRestricted ? faceFactors[slotBase + outgoing] : 1f;
                            terms[termBase + termCount++] =
                                new BulkTransferTerm(voxelIndex, moleFraction, 0d, true, outgoingFactor);
                        }

                        continue;
                    }

                    if (neighborKinds[slotBase + direction] != AtmosVoxelNeighborKind.Air)
                        continue;

                    // Neighbor relations are symmetric, so this voxel sits in the neighbor's opposite slot. A positive
                    // fraction there is gas the neighbor sends here.
                    ushort neighborIndex = neighborIndices[slotBase + direction];
                    Scalar inboundFraction = bulkMoleFractions[neighborIndex * FaceDirections.Count + (direction ^ 1)];
                    if (inboundFraction <= 0f)
                        continue;

                    terms[termBase + termCount++] = new BulkTransferTerm(
                        neighborIndex,
                        inboundFraction,
                        (Kelvin64)config.GetValidatedTemp(temperatures[neighborIndex]) - destinationTemperature,
                        false,
                        TFaces.IsRestricted ? faceFactors[slotBase + direction] : 1f);
                }

                termCounts[index] = termCount;
            }

            // The loop is gas-major over the block, so each gas resolves its channel one time for each block, not for
            // each voxel. Each voxel adds its terms in term order and its gases in channel order.
            for (int gas = 0; gas < gasCount; gas++)
            {
                ReadOnlySpan<Mole> gasMoles = ColumnReads.Moles(workspace.Chunk, gas);
                JoulePerMoleKelvin molarHeatCapacity = heatCapacities[gas];
                for (int index = 0; index < blockLength; index++)
                {
                    ReadOnlySpan<BulkTransferTerm> voxelTerms = terms.Slice(index * MaximumTerms, termCounts[index]);
                    Mole moleDelta = 0f;
                    Joule64 energyDelta = 0d;
                    for (int termIndex = 0; termIndex < voxelTerms.Length; termIndex++)
                    {
                        BulkTransferTerm term = voxelTerms[termIndex];
                        Mole sourceMoles = gasMoles[term.Source];
                        if (sourceMoles <= 0f)
                            continue;

                        Mole molesToMove = sourceMoles * term.Fraction;
                        if (molesToMove <= 0f)
                            continue;

                        if (TFaces.IsRestricted)
                            molesToMove *= TransportPhysics.EffectiveFaceFactor(term.FaceFactor, grahamFactors[gas]);

                        if (term.IsDebit)
                        {
                            moleDelta -= molesToMove;
                        }
                        else
                        {
                            moleDelta += molesToMove;
                            energyDelta += (Mole64)molesToMove * molarHeatCapacity * term.TemperatureDifference;
                        }
                    }

                    moleDeltas[(blockStart + index) * gasCount + gas] = moleDelta;
                    energyTotals[index] = gas == 0 ? energyDelta : energyTotals[index] + energyDelta;
                }
            }

            for (int index = 0; index < blockLength; index++)
                energyDeltas[blockStart + index] = gasCount == 0 ? 0d : energyTotals[index];
        }

        if (rentedHeatCapacities != null)
            ArrayPool<JoulePerMoleKelvin>.Shared.Return(rentedHeatCapacities);

        if (rentedGrahamFactors != null)
            ArrayPool<Scalar>.Shared.Return(rentedGrahamFactors);
    }

    /// <summary>
    ///     Completes the bulk-flow writer, makes the sleep decision, and opens the writer that diffusion commits
    ///     through.
    /// </summary>
    /// <remarks>
    ///     The score reads only pressure, so a chunk where two gases mix at one pressure scores as quiet. The
    ///     diffusion writer opens after the request, so a diffusion commit that changes the chunk cancels it (see
    ///     <see cref="AtmosChunkWriter.Complete" />). The chunk then sleeps only when diffusion does not change it.
    /// </remarks>
    private static void DecideSleepBetweenCommits(ref ChunkWorkspace workspace, RunInputs run)
    {
        workspace.Diffusion.Writer.Complete();
        UpdateWorkspaceSleepState(ref workspace, run);
        workspace.Diffusion.Writer = workspace.Chunk.Solver.BeginWrite([]);
    }

    /// <summary>
    ///     Reduces the relative pressure activity of each voxel and updates the chunk sleep state one time for each
    ///     run.
    /// </summary>
    /// <param name="workspace">The workspace that contains the relative pressure differences of the chunk.</param>
    /// <param name="run">The inputs of the run.</param>
    private static void UpdateWorkspaceSleepState(ref ChunkWorkspace workspace, RunInputs run)
    {
        Scalar maximumRelativePressureDelta = 0f;
        TransportChunk chunk = workspace.Chunk;
        Scalar[] deltas = workspace.MaximumRelativePressureDeltas;
        int activeAirCount = chunk.ActiveAirCount;
        for (int activeIndex = 0; activeIndex < activeAirCount; activeIndex++)
            maximumRelativePressureDelta = MathF.Max(maximumRelativePressureDelta, deltas[activeIndex]);

        SleepPolicy.UpdateSleepState(chunk, run.Config, maximumRelativePressureDelta, run.Interval, run.SleepDelayTicks);
    }

    /// <summary>
    ///     Writes the boundary voxels that have pressure and gas into the private boundary batch of the chunk, in
    ///     active-air order.
    /// </summary>
    /// <param name="workspace">The workspace that contains the boundary eligibility of the chunk.</param>
    private static void PublishBoundaryEvents(ref ChunkWorkspace workspace)
    {
        ReadOnlySpan<ushort> activeAir = workspace.Chunk.Solver.ActiveAirIndices;
        ChunkBoundaryEvents.Batch batch = workspace.BoundaryBatch;
        ushort[] voxels = batch.Voxels;
        bool[] boundaryEligible = workspace.BoundaryEligible;
        int count = 0;
        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            if (boundaryEligible[activeIndex])
                voxels[count++] = activeAir[activeIndex];
        }

        batch.Count = count;
    }

    /// <summary>
    ///     The inputs of a run that each phase reads.
    /// </summary>
    /// <param name="Config">The configuration table of the run.</param>
    /// <param name="DeltaTime">The gas time the diffusion transfers cover.</param>
    /// <param name="Interval">The ticks this run spans, added to the sleep timer.</param>
    /// <param name="SleepDelayTicks">The sleep delay in ticks.</param>
    private readonly record struct RunInputs(
        TransportConfig Config,
        Second DeltaTime,
        int Interval,
        int SleepDelayTicks);

    /// <summary>
    ///     The face test <see cref="HeatWake" /> runs for <c>advection</c>: the pair rule that keeps an awake chunk
    ///     awake in <see cref="ComputeBulkFlow" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="ComputeBulkFlow" /> scores each air voxel with a nonzero pressure and positive total moles
    ///         against each neighbor in the chunk that is not solid. The cached pressure is positive when the two
    ///         conditions are true, and only then. A void neighbor reads zero pressure, so its face scores 100%. A face
    ///         counts when one of the two sides is a source, and the score is the same from the two sides.
    ///     </para>
    ///     <para>
    ///         The threshold must be the sleep threshold of the stage. A lower threshold wakes a chunk that the next
    ///         runs send to sleep again after the sleep delay. The next heat then wakes the chunk again.
    ///     </para>
    /// </remarks>
    /// <param name="sleepEpsilon">The stage's <see cref="TransportConfig.SleepEpsilon" />, in percent.</param>
    internal readonly struct HeatWakeTest(Scalar sleepEpsilon) : IHeatWakeTest
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Wakes(int room, Pascal pressure, int otherRoom, Pascal otherPressure)
        {
            if (room == VoxelClassification.RoomSolid || otherRoom == VoxelClassification.RoomSolid)
                return false;

            bool source = TransportChunk.IsAirRoom(room) && pressure > 0f;
            bool otherSource = TransportChunk.IsAirRoom(otherRoom) && otherPressure > 0f;
            return (source || otherSource) &&
                   SleepPolicy.RelativePressureDelta(pressure, otherPressure) >= sleepEpsilon;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<int> Wakes(
            Vector<int> room, Vector<Pascal> pressure, Vector<int> otherRoom, Vector<Pascal> otherPressure)
        {
            var solid = new Vector<int>(VoxelClassification.RoomSolid);
            var vacuum = new Vector<int>(VoxelClassification.RoomVoid);
            Vector<int> solidFace = Vector.Equals(room, solid) | Vector.Equals(otherRoom, solid);
            Vector<int> source = Vector.AndNot(Vector.GreaterThan(pressure, Vector<Pascal>.Zero), Vector.Equals(room, vacuum));
            Vector<int> otherSource = Vector.AndNot(
                Vector.GreaterThan(otherPressure, Vector<Pascal>.Zero),
                Vector.Equals(otherRoom, vacuum));

            Vector<int> step = Vector.GreaterThanOrEqual(
                SleepPolicy.RelativePressureDelta(pressure, otherPressure),
                new Vector<Scalar>(sleepEpsilon));

            return Vector.AndNot((source | otherSource) & step, solidFace);
        }
    }

    /// <summary>
    ///     One gas-independent bulk-flow contribution to a destination voxel.
    /// </summary>
    /// <param name="Source">The voxel that the moles come from. For a debit, it is the destination.</param>
    /// <param name="Fraction">The source's outgoing mole fraction along this edge.</param>
    /// <param name="TemperatureDifference">
    ///     The source's validated temperature minus the destination's. It is zero for a debit, because the moles leave
    ///     at the destination's own temperature.
    /// </param>
    /// <param name="IsDebit">
    ///     <see langword="true" /> if the term leaves the destination, and <see langword="false" /> if it goes into it.
    /// </param>
    /// <param name="FaceFactor">The factor of the term's face. It is 1 in an open chunk.</param>
    private readonly record struct BulkTransferTerm(
        ushort Source,
        Scalar Fraction,
        Kelvin64 TemperatureDifference,
        bool IsDebit,
        Scalar FaceFactor);
}