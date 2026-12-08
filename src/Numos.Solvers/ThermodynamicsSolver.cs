using System.Buffers;
using Numos.API;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Runs the <c>thermodynamics</c> stage: thermal diffusion and phase change in each awake chunk, then phase
///     change in each standalone gas mixture.
/// </summary>
/// <remarks>
///     <para>
///         The stage writes the chunk-face voxels that it finds into <see cref="ChunkBoundaryEvents" />, and
///         <c>thermal-boundary</c> reads them in the same tick. Thus, the two stages share their rate. Mixture
///         cells have no neighbors, so they get phase change only. A host that replaces this stage must do the phase
///         change of the standalone mixtures in its own stage.
///     </para>
///     <para>
///         The configured conductance and condensation rate factor apply to one run at the default thermal rate. A run
///         that comes after more or less time scales them by the number of default intervals in that time.
///     </para>
///     <para>
///         Each simulation runs one parallel phase on its chunks, in the order of
///         <see cref="AtmosWorldSolverContext.Simulations" />. One more phase includes the mixture pages. A chunk adds
///         per-voxel parallelism only when its phase has less awake chunks than workers.
///     </para>
/// </remarks>
[AtmosSolver(
    NumosStages.Thermodynamics,
    RunsPerSecond = NumosStages.ThermalRunsPerSecond,
    Configurations = [ThermalConfig.ConfigurationKey],
    Description = "Thermal diffusion and phase changes inside each chunk.")]
internal sealed partial class ThermodynamicsSolver : IAtmosWorldSolver
{
    [NumosIgnore] private TransportConfig? _gases;

    public void Solve(AtmosWorldSolverContext context)
    {
        TransportConfig gases = TransportConfig.Get(ref _gases, context.Config);
        Scalar stepScale = ThermalConduction.GetStepScale(context.ElapsedTicks, context.World.TickRate);
        IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
        for (int index = 0; index < simulations.Count; index++)
            SolveSimulation(context, simulations[index], gases, stepScale);

        AtmosSolverGasMixtures mixtures = context.GasMixtures;
        int pageCount = mixtures.PageCount;
        AtmosParallel.Run(pageCount, new SolvePageAction(mixtures, gases, pageCount, stepScale));
    }

    private static void SolveSimulation(
        AtmosWorldSolverContext context, AtmosSimulation simulation, TransportConfig gases, Scalar stepScale)
    {
        AtmosSolverChunks chunks = context.Chunks(simulation);
        int chunkCount = chunks.Count;
        int maximumBoundaryEvents = GetBoundaryVoxelCount(simulation.ChunkDimensions);

        // This loop reserves the batches here, on the tick thread, before a worker starts. Each worker writes only its
        // own chunk's batch, so no two workers write boundary voxels to the same queue.
        ChunkBoundaryEvents.Batch?[] batches =
            ArrayPool<ChunkBoundaryEvents.Batch?>.Shared.Rent(Math.Max(1, chunkCount));

        try
        {
            // This count tells the per-chunk passes if this dispatch fills the workers. If it does, they do not use
            // their own per-voxel parallelism.
            int awakeChunkCount = 0;
            int index = 0;
            ChunkBoundaryEvents? events = null;
            foreach (AtmosSolverChunk chunk in chunks)
            {
                ChunkBoundaryEvents.Batch? batch = null;
                if (chunk.IsAwake)
                {
                    if (chunk.ColumnCount > 0)
                    {
                        // thermal-boundary reads only events with the number of its own tick, and a restore discards
                        // the storage. A tick with no batch can keep the storage unchanged and not do the lookup.
                        if (events is null)
                        {
                            events = simulation.GetSolverData(ChunkBoundaryEvents.ThermalKey);
                            events.BeginTick(context.TickCount);
                        }

                        awakeChunkCount++;
                        batch = events.AddBatch(chunk.Position, Math.Min(chunk.ActiveAirIndices.Length, maximumBoundaryEvents));
                    }
                }

                batches[index++] = batch;
            }

            // A chunk without a batch has no work, so a simulation with no batch does not do the dispatch.
            if (awakeChunkCount > 0)
                AtmosParallel.Run(chunkCount, new SolveChunkAction(chunks, gases, batches, awakeChunkCount, stepScale));
        }
        finally
        {
            ArrayPool<ChunkBoundaryEvents.Batch?>.Shared.Return(batches, true);
        }
    }

    /// <summary>
    ///     Returns the number of voxels on the faces of a chunk, the maximum number that can have a neighbor in a
    ///     different chunk.
    /// </summary>
    internal static int GetBoundaryVoxelCount(Int3 dimensions)
    {
        int voxelCount = checked(dimensions.X * dimensions.Y * dimensions.Z);
        int interiorWidth = Math.Max(0, dimensions.X - 2);
        int interiorHeight = Math.Max(0, dimensions.Y - 2);
        int interiorDepth = Math.Max(0, dimensions.Z - 2);
        int interiorVoxelCount = checked(interiorWidth * interiorHeight * interiorDepth);
        return voxelCount - interiorVoxelCount;
    }

    private readonly struct SolveChunkAction : IAtmosParallelAction
    {
        // The action exists for one phase in Solve, so the views do not stay after the tick.
        private readonly AtmosSolverChunks _chunks;
        private readonly TransportConfig _gases;
        private readonly ChunkBoundaryEvents.Batch?[] _batches;
        private readonly int _awakeChunkCount;
        private readonly Scalar _stepScale;

        internal SolveChunkAction(
            AtmosSolverChunks chunks, TransportConfig gases, ChunkBoundaryEvents.Batch?[] batches,
            int awakeChunkCount, Scalar stepScale)
        {
            _chunks = chunks;
            _gases = gases;
            _batches = batches;
            _awakeChunkCount = awakeChunkCount;
            _stepScale = stepScale;
        }

        public void Invoke(int index)
        {
            // A chunk gets a batch only when it is awake and holds a gas channel.
            ChunkBoundaryEvents.Batch? batch = _batches[index];
            if (batch is null)
                return;

            AtmosSolverChunk chunk = _chunks[index];
            int boundaryCount = ThermalDiffusionSolver.Solve(chunk, _gases, batch.Voxels, _awakeChunkCount, _stepScale);
            PhaseChangeSolver.Solve(new GridPhaseChangeCells(chunk), _gases, _awakeChunkCount, _stepScale);
            batch.Count = boundaryCount;
        }
    }

    /// <summary>
    ///     Condenses in one mixture page.
    /// </summary>
    private readonly struct SolvePageAction : IAtmosParallelAction
    {
        private readonly AtmosSolverGasMixtures _mixtures;
        private readonly TransportConfig _gases;
        private readonly int _pageCount;
        private readonly Scalar _stepScale;

        internal SolvePageAction(AtmosSolverGasMixtures mixtures, TransportConfig gases, int pageCount, Scalar stepScale)
        {
            _mixtures = mixtures;
            _gases = gases;
            _pageCount = pageCount;
            _stepScale = stepScale;
        }

        public void Invoke(int index)
        {
            AtmosSolverGasMixturePage page = _mixtures.GetPage(index);
            PhaseChangeSolver.Solve(new PagePhaseChangeCells(page), _gases, _pageCount, _stepScale);
        }
    }
}
