using System.Buffers;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Legacy;

/// <summary>
///     Runs the <c>advection</c> stage: intra-chunk pressure advection and per-species diffusion in ordered parallel
///     phases.
/// </summary>
/// <remarks>
///     <para>
///         Bulk advection is calculated and applied before diffusion. The separation stops either pass from observing
///         partially applied work from the other. A gas can therefore move once through bulk flow and once through
///         diffusion in the same tick. The diffusion phases come from <see cref="SpeciesDiffusionKernel" />.
///     </para>
///     <para>
///         The stage reads the pressure and heat capacity caches as it finds them. Every commit leaves them current.
///     </para>
///     <para>
///         A blocked face moves nothing. In a chunk with <see cref="AtmosSolverChunk.HasRestrictedFaces" />, each
///         gas's bulk flow and diffusion across a face scale by <see cref="TransportPhysics.EffectiveFaceFactor" /> of
///         the face factor and the gas's <see cref="TransportPhysics.GrahamFactor" />, so a light gas leaks through a
///         partly open face faster than a heavy one. The sleep score counts a partly open face like an open one.
///     </para>
///     <para>
///         Each awake chunk publishes its face voxels into <see cref="ChunkBoundaryEvents" />, and
///         <c>boundary-flow</c> reads them in the same tick. The two stages therefore share their rate.
///     </para>
/// </remarks>
[AtmosSolver(
    NumosStages.Advection,
    RunsPerSecond = NumosStages.GasRunsPerSecond,
    Configurations = [GasTransportConfig.ConfigurationKey],
    Description = "Legacy pressure-relaxation gas advection inside each chunk.")]
internal sealed partial class AdvectionSolver : IAtmosWorldSolver
{
    // The active-air entries GatherBulkDeltas handles per gas loop, and the most terms one voxel can have: an outflow
    // in each of its six directions and an inflow from each of its six neighbors.
    private const int GatherBlock = 32;

    // Up to this many columns, a gather keeps its table of molar heat capacities on the stack.
    private const int StackGasLimit = 64;
    private const int MaximumTerms = FaceDirections.Count * 2;

    [NumosIgnore] private TransportConfig? _config;

    // Kept across restores, which drop only the chunk views (see OnRestored).
    [NumosIgnore] private readonly Dictionary<AtmosSimulation, LegacyChunks> _chunks = new();

    // The sleep revision when the stage last checked the sleeping chunks for heat. A restore advances the revision, so
    // the stage checks again after one.
    [NumosIgnore] private long _sleepRevisionChecked;
    [NumosIgnore] private int[] _heatedIndices = [];

    public void Solve(AtmosWorldSolverContext context)
    {
        TransportConfig config = TransportConfig.Get(ref _config, context.Config);
        var run = new RunInputs(
            config,
            context.DeltaTime,
            context.Interval,
            TransportSchedule.SecondsToTicks(config.SleepDelay, context.World.TickRate));

        IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
        LegacyChunks.DropRemoved(_chunks, simulations);

        // On the tick thread a wake applies at once, so a chunk woken here joins this run's awake loop.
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
        LegacyChunks.ForgetAll(_chunks);
    }

    /// <summary>
    ///     Advances advection for every awake chunk of one simulation and publishes its boundary voxels.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         With enough chunks to occupy the worker pool, each worker owns a complete chunk solve. Smaller
    ///         workloads split the active voxels into tiles and step them through the same phases behind barriers.
    ///         Every phase is tile-major. The tile that owns a voxel produces and consumes its scratch state,
    ///         including the bulk and diffusion delta gathers.
    ///     </para>
    ///     <para>
    ///         Every barrier from the conductance phase on guards a real cross-tile read-after-write. The incident
    ///         reduction needs the neighbor's edge conductance. Bulk flow needs the neighbor's incident conductance.
    ///         The bulk gather needs the neighbor's outgoing fractions. The diffusion gather needs the neighbor's
    ///         post-bulk moles and temperature. Both schedules call the same phase methods in the same order, so a
    ///         chunk solved whole and a chunk solved in tiles produce identical state.
    ///     </para>
    /// </remarks>
    private void SolveSimulation(AtmosWorldSolverContext context, AtmosSimulation simulation, RunInputs run)
    {
        AtmosSolverChunks chunks = context.Chunks(simulation);
        int chunkCount = chunks.Count;
        ChunkWorkspace[]? workspaces = null;
        LegacyChunks? legacyChunks = null;
        ChunkBoundaryEvents? events = null;
        int maximumBoundaryEvents = 0;
        int workspaceCount = 0;
        long tick = context.TickCount;
        VoxelWorkItem[]? voxelWorkItems = null;
        bool workspacesReleased = false;

        try
        {
            foreach (AtmosSolverChunk solver in chunks)
            {
                if (!solver.IsAwake)
                    continue;

                legacyChunks ??= LegacyChunks.For(_chunks, simulation);
                if (solver.ColumnCount == 0)
                {
                    // An awake gasless chunk has no transfer work. Its sleep timer must still advance every run, as it
                    // does after a normal bulk-flow pass.
                    SleepPolicy.UpdateSleepState(
                        legacyChunks.Get(solver), run.Config, 0f, run.Interval, run.SleepDelayTicks);

                    continue;
                }

                // boundary-flow consumes only events stamped with its own tick, and a restore drops the storage. A run
                // with no chunk to solve can leave the storage alone and skip the lookup.
                if (events is null)
                {
                    events = simulation.GetSolverData(ChunkBoundaryEvents.FlowKey);
                    events.BeginTick(tick);
                    maximumBoundaryEvents = ThermodynamicsSolver.GetBoundaryVoxelCount(simulation.ChunkDimensions);
                    workspaces = ArrayPool<ChunkWorkspace>.Shared.Rent(chunkCount);
                }

                ref ChunkWorkspace workspace = ref workspaces![workspaceCount++];
                workspace = default;
                workspace.Chunk = legacyChunks.Get(solver);
                workspace.BoundaryBatch =
                    events.AddBatch(solver.Position, Math.Min(solver.ActiveAirIndices.Length, maximumBoundaryEvents));
            }

            if (workspaceCount == 0)
                return;

            // When whole chunks fill the worker pool, each chunk stays on one worker. That avoids global barriers and
            // shortens scratch-buffer lifetimes. The per-chunk operation order stays the same as in the tiled schedule.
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

                ArrayPool<ChunkWorkspace>.Shared.Return(workspaces, true);
            }
        }
    }

    /// <summary>
    ///     Runs all ordered phases for one chunk while the calling worker owns its workspace.
    /// </summary>
    /// <param name="workspace">The initialized scratch storage for the chunk.</param>
    /// <param name="workspaceIndex">The workspace index embedded in locally constructed work items.</param>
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
        SpeciesDiffusionKernel.PrepareDiffusion(
            ref workspace.Diffusion, workItem.Start, workItem.Length, config, run.DeltaTime);

        DecideSleepBetweenCommits(ref workspace, run);

        SpeciesDiffusionKernel.GatherDiffusionDeltas(ref workspace.Diffusion, workItem.Start, workItem.Length, config);
        SpeciesDiffusionKernel.ApplyDeltas(ref workspace.Diffusion, workItem.Start, workItem.Length);
        workspace.Diffusion.Writer.Complete();

        PublishBoundaryEvents(ref workspace);
    }

    /// <summary>
    ///     Fills the tile's moles, capacitance, and neighbor buffers from the chunk's gas and pressure cache.
    /// </summary>
    /// <param name="workspace">The workspace containing the tile's chunk and scratch buffers.</param>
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

            // Keep gas-channel order and each voxel's addition order. A horizontal reduction would change
            // floating-point rounding and therefore deterministic replay state.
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
    /// <param name="voxelIndex">The source-side voxel index.</param>
    /// <param name="neighborIndex">The neighbor voxel index, ignored for pressure when the neighbor is void.</param>
    /// <param name="isVoid">Whether the neighbor represents zero-pressure space outside the atmosphere.</param>
    /// <returns>The nonnegative mole conductance for the pressure difference.</returns>
    private static MolePerPascal CalculateBulkConductance(
        TransportConfig config,
        ReadOnlySpan<Pascal> pressures,
        ReadOnlySpan<Kelvin> temperatures,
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
            config.BulkFlowCoefficient, absolutePressureDelta, upstreamTemperature, config.PressurePerMoleKelvin);

        return advectedMoles > 0f ? advectedMoles / absolutePressureDelta : 0f;
    }

    /// <summary>
    ///     Calculates directed edge conductance for every source voxel in a tile.
    /// </summary>
    /// <param name="workspace">The workspace containing resolved geometry and conductance output.</param>
    /// <param name="workItem">The active-air range owned by this invocation.</param>
    /// <param name="config">The configuration table of the run.</param>
    /// <remarks>
    ///     In a restricted chunk the conductance of a face scales by
    ///     <see cref="TransportPhysics.EffectiveFaceFactor" /> for the lightest gas in the chunk. No gas moves a larger share of the bulk flow across the face, so the
    ///     limiter in <see cref="ComputeBulkFlow" /> still bounds every gas.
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
                    voxelIndex,
                    neighborIndices[neighborBase + direction],
                    neighborKind == AtmosVoxelNeighborKind.Void);

                if (TFaces.IsRestricted)
                {
                    conductance *= TransportPhysics.EffectiveFaceFactor(
                        faceFactors[neighborBase + direction], maximumGrahamFactor);
                }

                edgeConductance[edgeBase + direction] = conductance;
            }
        }
    }

    /// <summary>
    ///     Gathers directed edge conductance into the incident conductance of each destination voxel.
    /// </summary>
    /// <param name="workspace">The workspace containing completed edge conductance.</param>
    /// <param name="workItem">The destination active-air range owned by this invocation.</param>
    /// <param name="config">The configuration table of the run.</param>
    /// <remarks>
    ///     The voxel's self-conductance takes part in the scaling denominator, so simultaneous outflows cannot
    ///     overshoot equilibrium. Every edge writer must finish before this method runs.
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
                    config.PressurePerMoleKelvin);

                incident = advectedMoles / pressures[voxelIndex];
            }

            // This tile owns the destination and gathers the two directed copies of each air edge after the
            // conductance phase has finished.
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
    /// <param name="workspace">The workspace containing pressure, capacitance, and conductance data.</param>
    /// <param name="workItem">The active-air range owned by this invocation.</param>
    /// <param name="config">The configuration table of the run.</param>
    /// <remarks>
    ///     This phase reads the tick's pressure snapshot and records fractions without mutating gas channels. Source
    ///     and neighbor conductance scaling bounds simultaneous transfers. It also avoids checkerboard instability at
    ///     aggressive bulk-flow coefficients.
    /// </remarks>
    private static void ComputeBulkFlow(ref ChunkWorkspace workspace, VoxelWorkItem workItem, TransportConfig config)
    {
        AtmosSolverChunk view = workspace.Chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        ReadOnlySpan<Pascal> pressures = view.Pressure;
        ReadOnlySpan<Kelvin> temperatures = view.Temperature;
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
                    config.BulkFlowCoefficient, pressureDelta, sourceTemperature, config.PressurePerMoleKelvin);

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
    ///     Gathers every bulk-flow mole and thermal-energy delta owed to the destination voxels in one tile.
    /// </summary>
    /// <param name="workspace">The workspace containing completed bulk fractions and the delta buffers.</param>
    /// <param name="workItem">The destination active-air range owned by this invocation.</param>
    /// <param name="config">The configuration table of the run.</param>
    /// <remarks>
    ///     <para>
    ///         Each air neighbor that flows toward a destination credits it. The destination is debited once per
    ///         outgoing direction of its own, void directions included, because transfers into void remove gas. A
    ///         credit brings <c>n · Cv · (T_source − T_destination)</c> of energy. A debit leaves at the destination's
    ///         own temperature, so it brings none. The gas-independent term list is built once per voxel. The per-gas
    ///         loop then reads only that gas's mole channel.
    ///     </para>
    ///     <para>
    ///         Terms are ordered by ascending source voxel index (<see cref="FaceDirections.AscendingSourceSlots" />).
    ///         Each source's own terms stay in direction order. Reordering them changes floating-point rounding and
    ///         therefore deterministic replay state.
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

            // Gas-major over the block, so each gas resolves its channel once per block instead of once per voxel.
            // Each voxel still sums its terms in term order and its gases in channel order.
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
    ///     Completes the bulk-flow writer, decides sleep, and opens the writer that diffusion commits through.
    /// </summary>
    /// <remarks>
    ///     The score reads pressure only, so a chunk where two gases still mix at one pressure scores as quiet. The
    ///     diffusion writer opens after the request, so a diffusion commit that changes the chunk cancels it (see
    ///     <see cref="AtmosChunkWriter.Complete" />). The chunk then sleeps only once diffusion stops changing it.
    /// </remarks>
    private static void DecideSleepBetweenCommits(ref ChunkWorkspace workspace, RunInputs run)
    {
        workspace.Diffusion.Writer.Complete();
        UpdateWorkspaceSleepState(ref workspace, run);
        workspace.Diffusion.Writer = workspace.Chunk.Solver.BeginWrite([]);
    }

    /// <summary>
    ///     Reduces per-voxel relative pressure activity and advances the chunk sleep state once per run.
    /// </summary>
    /// <param name="workspace">The workspace containing relative pressure differences for the chunk.</param>
    /// <param name="run">The inputs of the run.</param>
    private static void UpdateWorkspaceSleepState(ref ChunkWorkspace workspace, RunInputs run)
    {
        Scalar maximumRelativePressureDelta = 0f;
        TransportChunk chunk = workspace.Chunk;
        Scalar[] deltas = workspace.MaximumRelativePressureDeltas;
        int activeAirCount = chunk.ActiveAirCount;
        for (int activeIndex = 0; activeIndex < activeAirCount; activeIndex++)
            maximumRelativePressureDelta = MathF.Max(maximumRelativePressureDelta, deltas[activeIndex]);

        SleepPolicy.UpdateSleepState(
            chunk, run.Config, maximumRelativePressureDelta, run.Interval, run.SleepDelayTicks);
    }

    /// <summary>
    ///     Writes the geometrically eligible voxels into the chunk's private boundary batch, in active-air order.
    /// </summary>
    /// <param name="workspace">The workspace containing boundary eligibility for the chunk.</param>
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
    ///     The per-run inputs that every phase reads.
    /// </summary>
    /// <param name="Config">The configuration table of the run.</param>
    /// <param name="DeltaTime">The gas time the diffusion transfers cover.</param>
    /// <param name="Interval">The ticks this run spans, added to the sleep timer.</param>
    /// <param name="SleepDelayTicks">The sleep delay in ticks.</param>
    private readonly record struct RunInputs(
        TransportConfig Config, Second DeltaTime, int Interval, int SleepDelayTicks);

    /// <summary>
    ///     The face test <see cref="HeatWake" /> runs for <c>advection</c>: the pair rule that keeps an awake chunk
    ///     awake in <see cref="ComputeBulkFlow" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="ComputeBulkFlow" /> scores each air voxel with a nonzero pressure and positive total moles
    ///         against every neighbour inside the chunk that is not solid. The cached pressure is positive exactly
    ///         when both hold. A void neighbour reads zero pressure, so its face scores 100%. A face counts when
    ///         either side passes as the source, and the score is the same from both sides.
    ///     </para>
    ///     <para>
    ///         The threshold must be the sleep threshold of the stage. A lower one wakes a chunk that the next runs
    ///         put back to sleep after the sleep delay, and then wakes it again at the next heat.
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
            Vector<int> source = Vector.AndNot(
                Vector.GreaterThan(pressure, Vector<Pascal>.Zero), Vector.Equals(room, vacuum));
            Vector<int> otherSource = Vector.AndNot(
                Vector.GreaterThan(otherPressure, Vector<Pascal>.Zero), Vector.Equals(otherRoom, vacuum));
            Vector<int> step = Vector.GreaterThanOrEqual(
                SleepPolicy.RelativePressureDelta(pressure, otherPressure), new Vector<Scalar>(sleepEpsilon));
            return Vector.AndNot((source | otherSource) & step, solidFace);
        }
    }

    /// <summary>
    ///     One gas-independent bulk-flow contribution to a destination voxel.
    /// </summary>
    /// <param name="Source">The voxel the moles come from, which is the destination itself for a debit.</param>
    /// <param name="Fraction">The source's outgoing mole fraction along this edge.</param>
    /// <param name="TemperatureDifference">
    ///     The source's validated temperature minus the destination's. It is zero for a debit, because the moles leave
    ///     at the destination's own temperature.
    /// </param>
    /// <param name="IsDebit">Whether the term leaves the destination rather than entering it.</param>
    /// <param name="FaceFactor">The factor of the term's face. It is 1 in an open chunk.</param>
    private readonly record struct BulkTransferTerm(
        ushort Source, Scalar Fraction, Kelvin64 TemperatureDifference, bool IsDebit, Scalar FaceFactor);
}
