using System.Buffers;
using System.Runtime.CompilerServices;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Solvers.Transport;
using Numos.Maths;

namespace Numos.Solvers;

/// <summary>
///     Applies sparse cell-to-cell transport across explicit links from a snapshot of the cells at the start of the
///     run, with shared per-cell limits.
/// </summary>
/// <remarks>
///     <para>
///         The stage reads its links from the compiled topology, in canonical order. The world sorts that list, so the
///         result does not change with the order in which the host made the links. Numos calculates all requests
///         before it changes a cell. All outgoing requests for one cell and species share the same availability
///         limiter.
///     </para>
///     <para>
///         A link is a duct. It moves mass and the energy in that mass, but not momentum.
///         Gas requests scale with the link's area fraction, so a half-open hatch moves half of what a full face
///         moves at the same pressure difference.
///         They also scale by <see cref="VoxelPermeability.FaceFactor" /> of the two endpoints' permeabilities.
///         A mixture cell counts as open, and the endpoints' blocked faces do not apply to a link.
///     </para>
///     <para>
///         The stage does not scale conduction through <see cref="ExplicitLinkFlags.ThermalTransport" />.
///         The conductance law is a heat-capacity-bounded relaxation and not an area-based flux.
///         A decrease of the conductance with the opening is a different question of the model.
///     </para>
///     <para>
///         An endpoint can be a standalone mixture cell with its own volume.
///         Each endpoint calculates its pressure from its own <c>R / V</c>.
///         Bulk flow between unequal volumes moves <c>coeff · ΔP / (R · T) · V_h</c> moles, where
///         <c>V_h = 2 / (1 / V1 + 1 / V2)</c> is the harmonic mean of the two volumes.
///         That count makes the two pressures fully equal when <c>coeff</c> is 0.5.
///         A link between two grid voxels keeps the single-volume expression, because <c>2 / (2 / V)</c> does not
///         round to <c>V</c> in all conditions.
///     </para>
///     <para>
///         Species diffusion uses the configured distance between voxels.
///         For a mixture cell, its rate scales by the ratio of the voxel volume to the cell volume. Thus, cells of
///         unequal volume become stable at equal concentration, not at equal moles.
///         The two directions of such a link share one per-edge cap, so the cap cannot move that equilibrium.
///         A link between two grid voxels keeps a different cap for each side.
///         Thermal conductance has no volume term.
///     </para>
///     <para>
///         The pass runs on the callback thread and visits links and cells in a fixed order, so the sums round the
///         same way on every run.
///     </para>
/// </remarks>
internal sealed class ExplicitLinkTransport(ExplicitLinkFlags capability)
{
    private readonly Dictionary<AtmosCellRef, int> _cellIndices = [];

    // This map holds the slot of each grid chunk on a link, with the simulation index and chunk position as its key.
    // The two ends of a link usually are in two chunks, so the class keeps the last two keys in their own fields,
    // not in the map.
    private readonly Dictionary<(int Simulation, Int3 Position), int> _chunkIndices = [];
    private (int Simulation, Int3 Position) _lastChunkKey;
    private (int Simulation, Int3 Position) _previousChunkKey;
    private int _lastChunk = -1;
    private int _previousChunk = -1;

    private TransportConfig? _config;

    // Each run fills the first entries again from its own topology, so the stage keeps no topology between runs.
    // The run clears the cells before it returns, so no tick view stays after the tick.
    // The buffers only increase in size, so a run allocates memory only when its link count is more than the
    // largest count until then.
    private ResolvedLink[] _links = [];
    private Endpoint[] _cells = [];

    // This array holds the first cell of each grid chunk in the cell table.
    private int[] _chunkCells = [];

    // This array holds, for each grid cell, the next cell of the same chunk in the cell table, or -1. Each chunk's
    // list starts at its entry in _chunkCells and stops at its entry in _chunkTails.
    private int[] _nextChunkCell = [];
    private int[] _chunkTails = [];

    // This array holds the version of each grid chunk immediately before the batch applies, at the slot of the chunk.
    private AtmosChunkVersion[] _chunkVersions = [];

    /// <summary>
    ///     Solves each link that has the capability one time, and commits each cell on those links one time.
    /// </summary>
    /// <param name="context">The context of the stage's run.</param>
    /// <remarks>
    ///     A pass with <see cref="ExplicitLinkFlags.ThermalTransport" /> scales the configured conductance by the
    ///     number of default thermal intervals in the run.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Solve(AtmosWorldSolverContext context)
    {
        // A world without links runs the stage at each interval too. The empty case returns here, so it does not use
        // the large stack frame of the resolve loop. The JIT does not keep the probe after the test, so the frame
        // here holds only the stage, the context, and the edges.
        AtmosOwnedEdgeEnumerable edges = context.Topology.GetOwnedEdges();
        AtmosOwnedEdgeEnumerable.Enumerator probe = edges.GetEnumerator();
        if (probe.MoveNext())
            Solve(context, edges);
    }

    /// <summary>
    ///     Solves the links of a topology that has at least one.
    /// </summary>
    /// <param name="context">The context of the stage's run.</param>
    /// <param name="edges">The owned edges of the stage's topology.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Solve(AtmosWorldSolverContext context, AtmosOwnedEdgeEnumerable edges)
    {
        Scalar thermalStepScale = (capability & ExplicitLinkFlags.ThermalTransport) != 0
            ? ThermalConduction.GetStepScale(context.ElapsedTicks, context.World.TickRate)
            : 1f;

        int edgeCount = 0;
        int cellCount = 0;
        int chunkCount = 0;
        _cellIndices.Clear();
        _chunkIndices.Clear();
        _lastChunk = -1;
        _previousChunk = -1;
        try
        {
            // A world with no simulation can have links between standalone mixtures.
            AtmosSolverGasMixtures mixtures = context.GasMixtures;
            foreach (AtmosNeighborEdge link in edges)
            {
                if ((link.Flags & capability) == 0)
                    continue;

                if (!TryResolve(context, mixtures, link.First, out Endpoint first) ||
                    !TryResolve(context, mixtures, link.Second, out Endpoint second))
                {
                    continue;
                }

                if (edgeCount == _links.Length)
                    Array.Resize(ref _links, Math.Max(4, edgeCount * 2));

                if (_cells.Length - cellCount < 2)
                    Array.Resize(ref _cells, Math.Max(8, _cells.Length * 2));

                _links[edgeCount++] = new ResolvedLink(
                    GetOrAddCell(link.First, first, ref cellCount, ref chunkCount),
                    GetOrAddCell(link.Second, second, ref cellCount, ref chunkCount),
                    link.Flags,
                    link.AreaFraction);
            }

            TransportConfig config = TransportConfig.Get(ref _config, context.Config);
            if (edgeCount == 0 || config.GasPropertyCount == 0)
                return;

            if (_chunkVersions.Length < chunkCount)
                _chunkVersions = new AtmosChunkVersion[Math.Max(4, chunkCount * 2)];

            Solve(
                context,
                _links.AsSpan(0, edgeCount),
                _cells,
                cellCount,
                _chunkCells.AsSpan(0, chunkCount),
                _nextChunkCell,
                _chunkVersions,
                config,
                // A link with no area fraction of its own uses the configured default on each run. Thus,
                // a configuration change resizes each such link with no change to the topology.
                config.DefaultLinkAreaFraction,
                context.DeltaTime,
                thermalStepScale,
                capability);
        }
        finally
        {
            _cellIndices.Clear();
            _chunkIndices.Clear();
            Array.Clear(_cells, 0, cellCount);
        }
    }

    private static void Solve(
        AtmosWorldSolverContext context,
        ReadOnlySpan<ResolvedLink> edges,
        Endpoint[] cells,
        int cellCount,
        ReadOnlySpan<int> chunkCells,
        int[] nextChunkCell,
        AtmosChunkVersion[] chunkVersions,
        TransportConfig config,
        Scalar defaultAreaFraction,
        Second deltaTime,
        Scalar thermalStepScale,
        ExplicitLinkFlags capability)
    {
        int gasCount = config.GasPropertyCount;
        int maximumCellGasCount = checked(cellCount * gasCount);
        int edgeGasCount = checked(edges.Length * gasCount);

        Mole[] available = ArrayPool<Mole>.Shared.Rent(maximumCellGasCount);
        Mole[] forwardRequests = ArrayPool<Mole>.Shared.Rent(edgeGasCount);
        Mole[] reverseRequests = ArrayPool<Mole>.Shared.Rent(edgeGasCount);
        JoulePerKelvin64[] incidentThermalConductance = ArrayPool<JoulePerKelvin64>.Shared.Rent(cellCount);
        JoulePerKelvin[] edgeThermalConductance = ArrayPool<JoulePerKelvin>.Shared.Rent(edges.Length);
        try
        {
            Array.Clear(forwardRequests, 0, edgeGasCount);
            Array.Clear(reverseRequests, 0, edgeGasCount);
            Array.Clear(incidentThermalConductance, 0, cellCount);
            Array.Clear(edgeThermalConductance, 0, edges.Length);

            CaptureCells(cells, cellCount, chunkCells, nextChunkCell, gasCount, available, config);
            CalculateRequests(
                edges,
                cells,
                gasCount,
                available,
                forwardRequests,
                reverseRequests,
                config,
                defaultAreaFraction,
                deltaTime,
                capability);

            CalculateThermalConductance(
                edges,
                cells,
                incidentThermalConductance,
                edgeThermalConductance,
                config,
                thermalStepScale,
                capability);

            AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
            AppendTransfers(
                edges,
                cells,
                gasCount,
                forwardRequests,
                reverseRequests,
                incidentThermalConductance,
                edgeThermalConductance,
                transfers,
                capability);

            for (int slot = 0; slot < chunkCells.Length; slot++)
                chunkVersions[slot] = cells[chunkCells[slot]].Chunk.Version;

            transfers.Apply();
            ResetSleepTimers(cells, chunkCells, chunkVersions);
        }
        finally
        {
            ArrayPool<JoulePerKelvin>.Shared.Return(edgeThermalConductance);
            ArrayPool<JoulePerKelvin64>.Shared.Return(incidentThermalConductance);
            ArrayPool<Mole>.Shared.Return(reverseRequests);
            ArrayPool<Mole>.Shared.Return(forwardRequests);
            ArrayPool<Mole>.Shared.Return(available);
        }
    }

    private static bool TryResolve(
        AtmosWorldSolverContext context,
        AtmosSolverGasMixtures mixtures,
        AtmosCellRef cell,
        out Endpoint endpoint)
    {
        if (cell.IsGasMixture)
        {
            if (mixtures.TryGetPage(cell, out AtmosSolverGasMixturePage page))
            {
                endpoint = new Endpoint(page, cell.LocalVoxelIndex, page.GetVolume(cell.LocalVoxelIndex));
                return true;
            }
        }
        else if (context.TryGetChunk(cell, out AtmosSolverChunk chunk))
        {
            endpoint = new Endpoint(chunk, cell.LocalVoxelIndex);
            return true;
        }

        endpoint = default;
        return false;
    }

    private int GetOrAddCell(AtmosCellRef cell, Endpoint endpoint, ref int cellCount, ref int chunkCount)
    {
        if (_cellIndices.TryGetValue(cell, out int index))
            return index;

        index = cellCount++;
        _cells[index] = endpoint;
        _cellIndices.Add(cell, index);
        if (cell.IsGasMixture)
            return index;

        if (_nextChunkCell.Length < _cells.Length)
            Array.Resize(ref _nextChunkCell, _cells.Length);

        int chunk = AddChunk(cell, index, ref chunkCount);
        _nextChunkCell[index] = -1;
        if (_chunkCells[chunk] != index)
            _nextChunkCell[_chunkTails[chunk]] = index;

        _chunkTails[chunk] = index;
        return index;
    }

    /// <summary>
    ///     Adds the chunk of a new grid cell to <see cref="_chunkCells" /> when no previous cell is in it.
    /// </summary>
    /// <returns>The chunk's slot in <see cref="_chunkCells" />.</returns>
    private int AddChunk(AtmosCellRef cell, int cellIndex, ref int chunkCount)
    {
        var key = (cell.Simulation.Index, cell.Chunk.Position);
        if (_lastChunk >= 0 && key == _lastChunkKey)
            return _lastChunk;

        int chunk;
        if (_previousChunk >= 0 && key == _previousChunkKey)
        {
            chunk = _previousChunk;
        }
        else if (!_chunkIndices.TryGetValue(key, out chunk))
        {
            chunk = chunkCount++;
            if (chunk == _chunkCells.Length)
            {
                Array.Resize(ref _chunkCells, Math.Max(4, chunk * 2));
                Array.Resize(ref _chunkTails, _chunkCells.Length);
            }

            _chunkCells[chunk] = cellIndex;
            _chunkIndices.Add(key, chunk);
        }

        (_previousChunkKey, _previousChunk) = (_lastChunkKey, _lastChunk);
        (_lastChunkKey, _lastChunk) = (key, chunk);
        return chunk;
    }

    /// <summary>
    ///     Copies the available moles, validated temperature, heat capacity, and air flag of each cell, so the link
    ///     passes do not have to open a storage view.
    /// </summary>
    /// <remarks>
    ///     No code writes a cell before <see cref="AtmosTransferBatch.Apply" />, and each cell is in the table one
    ///     time, so the copies agree with the storage until the batch commits.
    /// </remarks>
    private static void CaptureCells(
        Endpoint[] cells,
        int cellCount,
        ReadOnlySpan<int> chunkCells,
        int[] nextChunkCell,
        int gasCount,
        Mole[] available,
        TransportConfig config)
    {
        Array.Clear(available, 0, checked(cellCount * gasCount));

        // The cells of a grid chunk read each column one time, gas-major. Each cell adds its heat capacity in column
        // order.
        foreach (int first in chunkCells)
        {
            AtmosSolverChunk chunk = cells[first].Chunk;
            for (int cellIndex = first; cellIndex >= 0; cellIndex = nextChunkCell[cellIndex])
                cells[cellIndex].HeatCapacity = 0f;

            int columnCount = chunk.ColumnCount;
            for (int gas = 0; gas < columnCount; gas++)
            {
                int gasId = chunk.GetColumnGasId(gas);
                ReadOnlySpan<Mole> moles = chunk.ColumnMoles(gas);
                JoulePerMoleKelvin molarHeatCapacity = config.GetMolarHeatCapacityAtConstantVolume(gasId);
                for (int cellIndex = first; cellIndex >= 0; cellIndex = nextChunkCell[cellIndex])
                {
                    ref Endpoint endpoint = ref cells[cellIndex];
                    Mole cellMoles = moles[endpoint.Voxel];
                    if ((uint)gasId < (uint)gasCount)
                        available[cellIndex * gasCount + gasId] = MathF.Max(0f, cellMoles);

                    endpoint.HeatCapacity = GasPhysics.AddHeatCapacity(
                        endpoint.HeatCapacity, cellMoles, molarHeatCapacity);
                }
            }

            ReadOnlySpan<Kelvin> temperatures = chunk.Temperature;
            ReadOnlySpan<int> rooms = chunk.Classification;
            bool restricted = chunk.HasRestrictedFaces;
            ReadOnlySpan<float> permeability = chunk.Permeability;
            bool occupied = chunk.HasOccupiedVolume;
            ReadOnlySpan<CubicMetre> gasVolumes = occupied ? chunk.GasVolume : default;
            ReadOnlySpan<PascalPerMoleKelvin> pressurePerMoleKelvin = occupied ? chunk.PressurePerMoleKelvin : default;
            for (int cellIndex = first; cellIndex >= 0; cellIndex = nextChunkCell[cellIndex])
            {
                ref Endpoint endpoint = ref cells[cellIndex];
                endpoint.Temperature = config.GetValidatedTemp(temperatures[endpoint.Voxel]);
                endpoint.CanTransport = TransportChunk.IsAirRoom(rooms[endpoint.Voxel]);
                endpoint.Permeability = restricted ? permeability[endpoint.Voxel] : VoxelPermeability.Open;
                endpoint.GasVolume = occupied ? gasVolumes[endpoint.Voxel] : config.VoxelVolume;
                endpoint.PressurePerMoleKelvin =
                    occupied ? pressurePerMoleKelvin[endpoint.Voxel] : config.PressurePerMoleKelvin;
            }
        }

        for (int cellIndex = 0; cellIndex < cellCount; cellIndex++)
        {
            ref Endpoint endpoint = ref cells[cellIndex];
            if (!endpoint.IsGasMixture)
                continue;

            CellStorage storage = endpoint.Storage;
            ushort voxel = endpoint.Voxel;
            int cellOffset = cellIndex * gasCount;
            JoulePerKelvin heatCapacity = 0f;
            int columnCount = storage.ColumnCount;
            for (int gas = 0; gas < columnCount; gas++)
            {
                int gasId = storage.GetColumnGasId(gas);
                Mole moles = storage.ColumnMoles(gas)[voxel];
                if ((uint)gasId < (uint)gasCount)
                    available[cellOffset + gasId] = MathF.Max(0f, moles);

                heatCapacity = GasPhysics.AddHeatCapacity(
                    heatCapacity, moles, config.GetMolarHeatCapacityAtConstantVolume(gasId));
            }

            endpoint.Temperature = config.GetValidatedTemp(storage.Temperature[voxel]);
            endpoint.HeatCapacity = heatCapacity;
            endpoint.CanTransport = storage.IsAir(voxel);
            endpoint.Permeability = VoxelPermeability.Open;
        }
    }

    private static void CalculateRequests(
        ReadOnlySpan<ResolvedLink> edges,
        Endpoint[] cells,
        int gasCount,
        Mole[] available,
        Mole[] forwardRequests,
        Mole[] reverseRequests,
        TransportConfig config,
        Scalar defaultAreaFraction,
        Second deltaTime,
        ExplicitLinkFlags enabledCapabilities)
    {
        Metre voxelEdge = SpeciesDiffusionKernel.GetVoxelEdge(config.VoxelVolume);
        ReadOnlySpan<SquareMetrePerSecond> diffusivities = config.DiffusionCoefficients;
        for (int edgeIndex = 0; edgeIndex < edges.Length; edgeIndex++)
        {
            ref readonly ResolvedLink edge = ref edges[edgeIndex];
            if ((edge.Flags & enabledCapabilities & ExplicitLinkFlags.GasTransport) == 0)
                continue;

            Scalar areaFraction = edge.AreaFraction ?? defaultAreaFraction;
            if (areaFraction <= 0f)
                continue;

            ref readonly Endpoint first = ref cells[edge.First];
            ref readonly Endpoint second = ref cells[edge.Second];
            if (!first.CanTransport || !second.CanTransport)
                continue;

            areaFraction *= VoxelPermeability.FaceFactor(first.Permeability, second.Permeability);
            int firstOffset = edge.First * gasCount;
            int secondOffset = edge.Second * gasCount;
            int edgeOffset = edgeIndex * gasCount;
            Mole firstTotal = SumMoles(available, firstOffset, gasCount);
            Mole secondTotal = SumMoles(available, secondOffset, gasCount);
            Kelvin firstTemperature = first.Temperature;
            Kelvin secondTemperature = second.Temperature;
            Pascal firstPressure = VoxelPressure.Calculate(
                config, firstTotal, firstTemperature, first.PressurePerMoleKelvin);

            Pascal secondPressure = VoxelPressure.Calculate(
                config, secondTotal, secondTemperature, second.PressurePerMoleKelvin);

            Pascal pressureDelta = firstPressure - secondPressure;
            PascalPerMoleKelvin bulkCoefficient = TransportPhysics.FacePressurePerMoleKelvin(
                first.PressurePerMoleKelvin, second.PressurePerMoleKelvin);
            bool mixtureLink = HasOwnVolume(config, first) || HasOwnVolume(config, second);
            Scalar firstVolumeScale = DiffusionVolumeScale(config, first);
            Scalar secondVolumeScale = DiffusionVolumeScale(config, second);

            Mole firstBulkMoles = 0f;
            Mole secondBulkMoles = 0f;
            if (pressureDelta > 0f && firstTotal > 0f)
                firstBulkMoles = TransportPhysics.BulkFlowMoles(
                    config.BulkFlowCoefficient,
                    pressureDelta,
                    config.GetValidatedTemp(firstTemperature),
                    bulkCoefficient);
            else if (pressureDelta < 0f && secondTotal > 0f)
                secondBulkMoles = TransportPhysics.BulkFlowMoles(
                    config.BulkFlowCoefficient,
                    -pressureDelta,
                    config.GetValidatedTemp(secondTemperature),
                    bulkCoefficient);

            for (int gasId = 0; gasId < gasCount; gasId++)
            {
                Mole firstMoles = available[firstOffset + gasId];
                Mole secondMoles = available[secondOffset + gasId];
                Mole forward = firstTotal > 0f ? firstBulkMoles * (firstMoles / firstTotal) : 0f;
                Mole reverse = secondTotal > 0f ? secondBulkMoles * (secondMoles / secondTotal) : 0f;
                SquareMetrePerSecond diffusivity = diffusivities[gasId];

                if (mixtureLink)
                {
                    Scalar firstFraction = CalculateDiffusionFraction(
                        firstMoles,
                        firstPressure,
                        firstTemperature,
                        diffusivity,
                        voxelEdge,
                        firstVolumeScale,
                        config,
                        deltaTime);

                    Scalar secondFraction = CalculateDiffusionFraction(
                        secondMoles,
                        secondPressure,
                        secondTemperature,
                        diffusivity,
                        voxelEdge,
                        secondVolumeScale,
                        config,
                        deltaTime);

                    Scalar limiter = SharedDiffusionLimiter(firstFraction, secondFraction);
                    forward += firstFraction * limiter * firstMoles;
                    reverse += secondFraction * limiter * secondMoles;
                }
                else
                {
                    forward += CalculateDiffusionRequest(
                        firstMoles, firstPressure, firstTemperature, diffusivity, voxelEdge, config, deltaTime);

                    reverse += CalculateDiffusionRequest(
                        secondMoles, secondPressure, secondTemperature, diffusivity, voxelEdge, config, deltaTime);
                }

                // Scale after the per-edge diffusion cap, so a narrow link does not request more than a full face can.
                forward = MathF.Max(0f, forward) * areaFraction;
                reverse = MathF.Max(0f, reverse) * areaFraction;
                forwardRequests[edgeOffset + gasId] = forward;
                reverseRequests[edgeOffset + gasId] = reverse;
            }
        }
    }

    private static Mole CalculateDiffusionRequest(
        Mole sourceMoles,
        Pascal sourcePressure,
        Kelvin sourceTemperature,
        SquareMetrePerSecond referenceDiffusivity,
        Metre voxelEdge,
        TransportConfig config,
        Second deltaTime)
    {
        if (sourceMoles <= 0f || sourcePressure <= 0f || referenceDiffusivity <= 0f)
            return 0f;

        PerSquareMetre environmentFactor =
            SpeciesDiffusionKernel.EnvironmentFactor(config, sourcePressure, sourceTemperature, voxelEdge);

        // DiffusedMoles applies the Cartesian solver's per-edge stability cap.
        // A cell can have an unlimited number of explicit neighbors.
        // The shared availability limiter scales the sum of their requests again when that sum is more than the source.
        return TransportPhysics.DiffusedMoles(referenceDiffusivity, environmentFactor, sourceMoles, deltaTime);
    }

    /// <summary>
    ///     Returns the fraction of one gas that a link endpoint sends through the link in one stage run,
    ///     before the cap.
    /// </summary>
    /// <remarks>
    ///     The fraction is <see cref="TransportPhysics.DiffusedMoles" /> before its cap, divided by the source
    ///     moles.
    ///     <paramref name="volumeScale" /> converts the voxel rate into the rate of a cell with its own volume.
    /// </remarks>
    private static Scalar CalculateDiffusionFraction(
        Mole sourceMoles,
        Pascal sourcePressure,
        Kelvin sourceTemperature,
        SquareMetrePerSecond referenceDiffusivity,
        Metre voxelEdge,
        Scalar volumeScale,
        TransportConfig config,
        Second deltaTime)
    {
        if (sourceMoles <= 0f || sourcePressure <= 0f || referenceDiffusivity <= 0f)
            return 0f;

        PerSquareMetre environmentFactor =
            SpeciesDiffusionKernel.EnvironmentFactor(config, sourcePressure, sourceTemperature, voxelEdge) * volumeScale;

        PerSecond diffusionConstant = referenceDiffusivity * environmentFactor;
        return diffusionConstant * deltaTime;
    }

    /// <summary>
    ///     Returns the factor that keeps the two diffusion fractions of a link at or below the per-edge cap of
    ///     one seventh.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The two directions use the same factor, so the cap keeps their ratio. Then the net flow is zero only
    ///         when the two cells have equal concentration. With a different cap for each side, only the outflow of the
    ///         small cell decreases. Then a canister much smaller than a voxel becomes stable at a higher pressure than
    ///         the voxel.
    ///     </para>
    ///     <para>
    ///         With the factor applied, each fraction is at most one seventh. One run then closes at most two sevenths
    ///         of the concentration difference, so the pair relaxes without overshoot.
    ///     </para>
    /// </remarks>
    private static Scalar SharedDiffusionLimiter(Scalar firstFraction, Scalar secondFraction)
    {
        Scalar largest = MathF.Max(firstFraction, secondFraction);
        return largest * 7 > 1f ? 1f / (largest * 7) : 1f;
    }

    private static void CalculateThermalConductance(
        ReadOnlySpan<ResolvedLink> edges,
        Endpoint[] cells,
        JoulePerKelvin64[] incidentConductance,
        JoulePerKelvin[] edgeConductance,
        TransportConfig config,
        Scalar thermalStepScale,
        ExplicitLinkFlags enabledCapabilities)
    {
        JoulePerKelvin thermalConductance =
            ThermalConduction.ScaleThermalConductance(config.ThermalConductance, thermalStepScale);
        if (thermalConductance <= 0f)
            return;

        for (int edgeIndex = 0; edgeIndex < edges.Length; edgeIndex++)
        {
            ref readonly ResolvedLink edge = ref edges[edgeIndex];
            if ((edge.Flags & enabledCapabilities & ExplicitLinkFlags.ThermalTransport) == 0)
                continue;

            ref readonly Endpoint first = ref cells[edge.First];
            ref readonly Endpoint second = ref cells[edge.Second];
            if (!first.CanTransport || !second.CanTransport)
                continue;

            JoulePerKelvin firstCapacity = first.HeatCapacity;
            JoulePerKelvin secondCapacity = second.HeatCapacity;
            if (!FloatMath.IsFinitePositive(firstCapacity) ||
                !FloatMath.IsFinitePositive(secondCapacity))
                continue;

            JoulePerKelvin conductance =
                TransportPhysics.LimitThermalConductance(firstCapacity, secondCapacity, thermalConductance);
            edgeConductance[edgeIndex] = conductance;
            incidentConductance[edge.First] += conductance;
            incidentConductance[edge.Second] += conductance;
        }
    }

    /// <summary>
    ///     Appends each link's moves and conducted heat to the batch, in edge order.
    /// </summary>
    /// <remarks>
    ///     Each edge moves its forward requests of each gas from the first cell to the second, then its reverse
    ///     requests to the first cell. Each request is the quantity that a cell tries to send. When the requests of
    ///     one cell and gas are more than the cell holds, the batch scales all of them by the same factor. Thus, the
    ///     position of an edge in the order does not give it more gas.
    /// </remarks>
    private static void AppendTransfers(
        ReadOnlySpan<ResolvedLink> edges,
        Endpoint[] cells,
        int gasCount,
        Mole[] forwardRequests,
        Mole[] reverseRequests,
        JoulePerKelvin64[] incidentThermalConductance,
        JoulePerKelvin[] edgeThermalConductance,
        AtmosTransferBatch transfers,
        ExplicitLinkFlags enabledCapabilities)
    {
        for (int edgeIndex = 0; edgeIndex < edges.Length; edgeIndex++)
        {
            ref readonly ResolvedLink edge = ref edges[edgeIndex];
            ref readonly Endpoint first = ref cells[edge.First];
            ref readonly Endpoint second = ref cells[edge.Second];
            if (!first.CanTransport || !second.CanTransport)
                continue;

            bool movesGas = (edge.Flags & enabledCapabilities & ExplicitLinkFlags.GasTransport) != 0;
            JoulePerKelvin conductance = edgeThermalConductance[edgeIndex];
            if (!movesGas && conductance <= 0f)
                continue;

            // The cells are on the stack. A copy in the cell table adds a GC write barrier for each reference.
            AtmosTransferCell firstCell = first.CreateTransferCell();
            AtmosTransferCell secondCell = second.CreateTransferCell();
            if (movesGas)
            {
                int edgeOffset = edgeIndex * gasCount;
                transfers.Move(firstCell, secondCell, forwardRequests.AsSpan(edgeOffset, gasCount));
                transfers.Move(secondCell, firstCell, reverseRequests.AsSpan(edgeOffset, gasCount));
            }

            if (conductance <= 0f)
                continue;

            // For each endpoint, C / sum(G) limits the total of its scaled incident conductances to the heat capacity
            // of that cell.
            // The smaller endpoint scale keeps each edge equal and opposite.
            // Thus, the edge order has no effect on the result.
            Scalar64 scale = TransportPhysics.ConductionStepScale(
                first.HeatCapacity,
                incidentThermalConductance[edge.First],
                second.HeatCapacity,
                incidentThermalConductance[edge.Second]);

            transfers.Conduct(
                firstCell, secondCell,
                TransportPhysics.ConductedHeat(scale, conductance, first.Temperature, second.Temperature));
        }
    }

    /// <summary>
    ///     Resets the sleep timer of each awake grid chunk that the batch wrote. A changed
    ///     <see cref="AtmosSolverChunk.Version" /> shows such a chunk.
    /// </summary>
    /// <remarks>
    ///     The batch queues a wake for a sleeping chunk only when a cell that moves gas changed a stored value, so a
    ///     chunk that only conducts can stay asleep. An awake chunk only resets its timer, because a wake also builds
    ///     the active-air index again and increases the air topology version. Then the euler-flow stage builds the face
    ///     geometry of that chunk again on its next run.
    /// </remarks>
    private static void ResetSleepTimers(
        Endpoint[] cells, ReadOnlySpan<int> chunkCells, AtmosChunkVersion[] versionsBefore)
    {
        for (int slot = 0; slot < chunkCells.Length; slot++)
        {
            ref readonly Endpoint endpoint = ref cells[chunkCells[slot]];
            if (!endpoint.IsAwakeChunk || endpoint.Chunk.Version == versionsBefore[slot])
                continue;

            SleepPolicy.ResetTimer(endpoint.Chunk);
        }
    }

    /// <summary>
    ///     Returns <see langword="true" /> if the endpoint is a mixture cell, or a grid voxel whose gas volume is not
    ///     the configured voxel volume.
    /// </summary>
    /// <remarks>
    ///     A link with such an endpoint scales its diffusion by <see cref="DiffusionVolumeScale" /> and caps both
    ///     directions with <see cref="SharedDiffusionLimiter" />. A voxel at the full voxel volume links as it does
    ///     in a chunk without occupied volume, so the other voxels of its chunk do not change its result.
    /// </remarks>
    private static bool HasOwnVolume(TransportConfig config, in Endpoint endpoint)
    {
        return endpoint.IsGasMixture || endpoint.GasVolume != config.VoxelVolume;
    }

    /// <summary>
    ///     Returns the factor that converts the voxel-based diffusion rate into the rate of a cell with a
    ///     different volume.
    /// </summary>
    /// <remarks>
    ///     The diffusion rate is from Fick's law on a voxel, where the source concentration is its moles divided by the
    ///     voxel volume. A cell of gas volume <c>V</c> holds the same moles at <c>V_voxel / V</c> times the
    ///     concentration, so its rate scales by that ratio. Without this factor, two cells of unequal volume become
    ///     stable at equal moles, not at equal concentration. For an endpoint without its own volume (see
    ///     <see cref="HasOwnVolume" />), the method returns one.
    /// </remarks>
    private static Scalar DiffusionVolumeScale(TransportConfig config, in Endpoint endpoint)
    {
        return HasOwnVolume(config, endpoint) ? config.VoxelVolume / endpoint.GasVolume : 1f;
    }

    private static Mole SumMoles(Mole[] available, int offset, int gasCount)
    {
        Mole result = 0f;
        for (int gasId = 0; gasId < gasCount; gasId++)
            result += available[offset + gasId];

        return result;
    }

    /// <summary>
    ///     One link with two endpoints that resolved in this run, with the index of each endpoint in the cell table.
    /// </summary>
    private readonly record struct ResolvedLink(int First, int Second, ExplicitLinkFlags Flags, float? AreaFraction);

    /// <summary>
    ///     One cell on a link: a grid voxel, or a standalone mixture cell in a pool page.
    /// </summary>
    /// <remarks>
    ///     The mixture constructor sets <see cref="GasVolume" /> and <see cref="PressurePerMoleKelvin" />.
    ///     <see cref="CaptureCells" /> sets them for a grid voxel, and fills the other fields at the start of the pass.
    /// </remarks>
    private struct Endpoint
    {
        // An endpoint is in a cell table that a run clears before it returns, so the views do not stay after
        // the tick.
        private readonly AtmosSolverChunk _chunk;
        private readonly AtmosSolverGasMixturePage _page;
        private readonly bool _isGasMixture;

        internal Endpoint(AtmosSolverChunk chunk, ushort voxel)
        {
            _chunk = chunk;
            Voxel = voxel;
        }

        internal Endpoint(AtmosSolverGasMixturePage page, ushort cell, CubicMetre cellVolume)
        {
            _page = page;
            _isGasMixture = true;
            Voxel = cell;
            GasVolume = cellVolume;
            PressurePerMoleKelvin = AtmosPhysicalConstants.MolarGasConstant / cellVolume;
        }

        internal ushort Voxel { get; }

        internal readonly AtmosSolverChunk Chunk => _chunk;

        internal readonly bool IsGasMixture => _isGasMixture;

        internal readonly bool IsAwakeChunk => !_isGasMixture && _chunk.IsAwake;


        /// <summary>
        ///     The validated temperature.
        /// </summary>
        internal Kelvin Temperature;

        /// <summary>
        ///     The volume that the gas fills: the mixture cell's volume, or the voxel's
        ///     <see cref="AtmosSolverChunk.GasVolume" />.
        /// </summary>
        internal CubicMetre GasVolume;

        /// <summary>
        ///     The <c>R / V</c> of <see cref="GasVolume" />. A grid voxel without occupied volume holds the configured
        ///     coefficient.
        /// </summary>
        internal PascalPerMoleKelvin PressurePerMoleKelvin;

        /// <summary>
        ///     The heat capacity, added in channel order with
        ///     <see cref="GasPhysics.AddHeatCapacity(float, float, float)" />.
        /// </summary>
        /// <remarks>
        ///     The pass calculates it from the moles and does not read the heat-capacity cache.
        /// </remarks>
        internal JoulePerKelvin HeatCapacity;

        /// <summary>
        ///     <see langword="true" /> if the cell is air, and not solid or void.
        /// </summary>
        internal bool CanTransport;

        /// <summary>
        ///     The voxel's <see cref="AtmosSolverChunk.Permeability" />, or <see cref="VoxelPermeability.Open" /> for a
        ///     mixture cell.
        /// </summary>
        internal float Permeability;

        internal readonly AtmosTransferCell CreateTransferCell()
        {
            return _isGasMixture ? new AtmosTransferCell(_page, Voxel) : new AtmosTransferCell(_chunk, Voxel);
        }

        // Each access opens a new view and examines the tick scope, so the link passes read the captured fields.
        internal readonly CellStorage Storage =>
            _isGasMixture ? new CellStorage(_page) : new CellStorage(_chunk);
    }
}
