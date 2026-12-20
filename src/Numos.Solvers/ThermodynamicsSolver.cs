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
/// </remarks>
[AtmosSolver(
    NumosStages.Thermodynamics,
    RunsPerSecond = NumosStages.ThermalRunsPerSecond,
    Configurations = [ThermalConfig.ConfigurationKey],
    Description = "Thermal diffusion and phase changes inside each chunk.")]
internal sealed partial class ThermodynamicsSolver : IAtmosWorldSolver
{
    [NumosIgnore]
    private TransportConfig? _gases;
    [NumosIgnore]
    private int[] _awakeIndices = [];
    [NumosIgnore]
    private ChunkBoundaryEvents.Batch[] _batches = [];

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

    private void SolveSimulation(
        AtmosWorldSolverContext context, AtmosSimulation simulation, TransportConfig gases, Scalar stepScale)
    {
        AtmosSolverChunks chunks = context.Chunks(simulation);
        int awakeCount = chunks.AwakeCount;
        if (awakeCount == 0)
            return;

        if (awakeCount > _awakeIndices.Length)
        {
            int capacity = Math.Max(awakeCount, Math.Max(4, _awakeIndices.Length * 2));
            Array.Resize(ref _batches, capacity);
            Array.Resize(ref _awakeIndices, capacity);
        }

        int awakeIndexCount = chunks.CopyAwakeIndices(_awakeIndices);
        int maximumBoundaryEvents = GetBoundaryVoxelCount(simulation.ChunkDimensions);
        int workCount = 0;
        ChunkBoundaryEvents? events = null;

        try
        {
            for (int index = 0; index < awakeIndexCount; index++)
            {
                int gridIndex = _awakeIndices[index];
                AtmosSolverChunk chunk = chunks[gridIndex];
                if (chunk.ColumnCount == 0)
                    continue;

                // thermal-boundary reads only events from its own tick. A restore discards the storage.
                if (events is null)
                {
                    events = simulation.GetSolverData(ChunkBoundaryEvents.ThermalKey);
                    events.BeginTick(context.TickCount);
                }

                _awakeIndices[workCount] = gridIndex;
                _batches[workCount] =
                    events.AddBatch(chunk.Position, Math.Min(chunk.ActiveAirIndices.Length, maximumBoundaryEvents));
                workCount++;
            }

            if (workCount > 0)
                AtmosParallel.Run(workCount, new SolveChunkAction(chunks, gases, _awakeIndices, _batches, workCount, stepScale));
        }
        finally
        {
            Array.Clear(_batches, 0, workCount);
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
        private readonly int[] _gridIndices;
        private readonly ChunkBoundaryEvents.Batch[] _batches;
        private readonly int _workCount;
        private readonly Scalar _stepScale;

        internal SolveChunkAction(
            AtmosSolverChunks chunks, TransportConfig gases, int[] gridIndices, ChunkBoundaryEvents.Batch[] batches,
            int workCount, Scalar stepScale)
        {
            _chunks = chunks;
            _gases = gases;
            _gridIndices = gridIndices;
            _batches = batches;
            _workCount = workCount;
            _stepScale = stepScale;
        }

        public void Invoke(int index)
        {
            ChunkBoundaryEvents.Batch batch = _batches[index];
            AtmosSolverChunk chunk = _chunks[_gridIndices[index]];
            int boundaryCount = ThermalDiffusionSolver.Solve(chunk, _gases, batch.Voxels, _workCount, _stepScale);
            PhaseChangeSolver.Solve(new GridPhaseChangeCells(chunk), _gases, _workCount, _stepScale);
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