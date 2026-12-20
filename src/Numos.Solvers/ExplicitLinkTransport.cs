using System.Buffers;
using System.Runtime.CompilerServices;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Transport;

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
///         A link is a duct. It moves mass and the energy in that mass, but not momentum. The technical documentation
///         (§11.1) gives the area, permeability, and unequal-volume rules.
///     </para>
/// </remarks>
internal sealed class ExplicitLinkTransport(ExplicitLinkFlags capability)
{
    private readonly Dictionary<AtmosCellRef, int> _cellIndices = [];

    // Cache two chunk lookups to avoid repeated dictionary probes for links between the same pair of chunks.
    private readonly Dictionary<(int Simulation, Int3 Position), int> _chunkIndices = [];
    private Endpoint[] _cells = [];

    // These arrays make a singly linked list of the cells of each grid chunk in the cell table. At the slot of the
    // chunk, _chunkCells contains the head and _chunkTails contains the tail. _nextChunkCell, indexed by cell, contains
    // the next cell or -1.
    private int[] _chunkCells = [];
    private int[] _chunkTails = [];

    // This array holds the version of each grid chunk immediately before the batch applies, at the slot of the chunk.
    private AtmosChunkVersion[] _chunkVersions = [];

    private TransportConfig? _config;
    private int _lastChunk = -1;
    private (int Simulation, Int3 Position) _lastChunkKey;

    // Each run fills the first entries again from its own topology, so the stage keeps no topology between runs.
    // The run clears the cells before it returns, so no tick view stays after the tick.
    private ResolvedLink[] _links = [];
    private int[] _nextChunkCell = [];
    private int _previousChunk = -1;
    private (int Simulation, Int3 Position) _previousChunkKey;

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
                    link.AreaFraction);
            }

            AtmosConfigSnapshot config = context.Config;
            if (edgeCount == 0 || config.GasPropertyCount == 0)
                return;

            if (_chunkVersions.Length < chunkCount)
                _chunkVersions = new AtmosChunkVersion[Math.Max(4, chunkCount * 2)];

            ReadOnlySpan<ResolvedLink> links = _links.AsSpan(0, edgeCount);
            ReadOnlySpan<int> chunkCells = _chunkCells.AsSpan(0, chunkCount);
            if (capability == ExplicitLinkFlags.GasTransport)
                SolveGas(context, links, cellCount, chunkCells, TransportConfig.Get(ref _config, config));
            else
                SolveHeat(context, links, cellCount, chunkCells, config);
        }
        finally
        {
            _cellIndices.Clear();
            _chunkIndices.Clear();
            Array.Clear(_cells, 0, cellCount);
        }
    }

    private void SolveGas(
        AtmosWorldSolverContext context,
        ReadOnlySpan<ResolvedLink> edges,
        int cellCount,
        ReadOnlySpan<int> chunkCells,
        TransportConfig config)
    {
        int gasCount = config.GasPropertyCount;
        int maximumCellGasCount = checked(cellCount * gasCount);
        int edgeGasCount = checked(edges.Length * gasCount);

        Mole[] available = ArrayPool<Mole>.Shared.Rent(maximumCellGasCount);
        Mole[] forwardRequests = ArrayPool<Mole>.Shared.Rent(edgeGasCount);
        Mole[] reverseRequests = ArrayPool<Mole>.Shared.Rent(edgeGasCount);
        try
        {
            Array.Clear(available, 0, maximumCellGasCount);
            Array.Clear(forwardRequests, 0, edgeGasCount);
            Array.Clear(reverseRequests, 0, edgeGasCount);

            CaptureCells(cellCount, chunkCells, config.Source, available);
            CalculateRequests(
                edges,
                _cells,
                gasCount,
                available,
                forwardRequests,
                reverseRequests,
                config,
                context.DeltaTime);

            AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
            AppendGasTransfers(edges, _cells, gasCount, forwardRequests, reverseRequests, transfers);
            ApplyTransfers(chunkCells, transfers);
        }
        finally
        {
            ArrayPool<Mole>.Shared.Return(reverseRequests);
            ArrayPool<Mole>.Shared.Return(forwardRequests);
            ArrayPool<Mole>.Shared.Return(available);
        }
    }

    private void SolveHeat(
        AtmosWorldSolverContext context,
        ReadOnlySpan<ResolvedLink> edges,
        int cellCount,
        ReadOnlySpan<int> chunkCells,
        AtmosConfigSnapshot config)
    {
        Scalar stepScale = ThermalConduction.GetStepScale(context.ElapsedTicks, context.World.TickRate);
        JoulePerKelvin conductance =
            ThermalConduction.ScaleThermalConductance(ThermalConfig.Get(config).ThermalConductance, stepScale);

        if (conductance <= 0f)
        {
            ApplyTransfers(chunkCells, context.BeginTransfers(AtmosOverdraw.Share));
            return;
        }

        JoulePerKelvin64[] incidentConductance = ArrayPool<JoulePerKelvin64>.Shared.Rent(cellCount);
        JoulePerKelvin[] edgeConductance = ArrayPool<JoulePerKelvin>.Shared.Rent(edges.Length);
        try
        {
            Array.Clear(incidentConductance, 0, cellCount);
            Array.Clear(edgeConductance, 0, edges.Length);
            CaptureCells(cellCount, chunkCells, config, available: null);
            CalculateThermalConductance(edges, _cells, incidentConductance, edgeConductance, conductance);

            AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
            AppendHeatTransfers(edges, _cells, incidentConductance, edgeConductance, transfers);
            ApplyTransfers(chunkCells, transfers);
        }
        finally
        {
            ArrayPool<JoulePerKelvin>.Shared.Return(edgeConductance);
            ArrayPool<JoulePerKelvin64>.Shared.Return(incidentConductance);
        }
    }

    private void ApplyTransfers(ReadOnlySpan<int> chunkCells, AtmosTransferBatch transfers)
    {
        for (int slot = 0; slot < chunkCells.Length; slot++)
            _chunkVersions[slot] = _cells[chunkCells[slot]].Chunk.Version;

        transfers.Apply();
        ResetSleepTimers(_cells, chunkCells, _chunkVersions);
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
    ///     Captures gas availability or heat capacity along with the temperature and air flag of each cell.
    /// </summary>
    /// <remarks>
    ///     No code writes a cell before <see cref="AtmosTransferBatch.Apply" />, and each cell is in the table one
    ///     time, so the copies agree with the storage until the batch commits.
    /// </remarks>
    private void CaptureCells(
        int cellCount,
        ReadOnlySpan<int> chunkCells,
        AtmosConfigSnapshot config,
        Mole[]? available)
    {
        int gasCount = config.GasPropertyCount;

        // The cells of a grid chunk read each column one time, gas-major. Each cell adds its heat capacity in column
        // order.
        foreach (int first in chunkCells)
        {
            AtmosSolverChunk chunk = _cells[first].Chunk;

            int columnCount = chunk.ColumnCount;
            for (int gas = 0; gas < columnCount; gas++)
            {
                int gasId = chunk.GetColumnGasId(gas);
                ReadOnlySpan<Mole> moles = chunk.ColumnMoles(gas);
                if (available is null)
                {
                    JoulePerMoleKelvin molarHeatCapacity = config.GetMolarHeatCapacityAtConstantVolume(gasId);
                    for (int cellIndex = first; cellIndex >= 0; cellIndex = _nextChunkCell[cellIndex])
                    {
                        ref Endpoint endpoint = ref _cells[cellIndex];
                        endpoint.HeatCapacity =
                            GasPhysics.AddHeatCapacity(endpoint.HeatCapacity, moles[endpoint.Voxel], molarHeatCapacity);
                    }
                }
                else if ((uint)gasId < (uint)gasCount)
                {
                    for (int cellIndex = first; cellIndex >= 0; cellIndex = _nextChunkCell[cellIndex])
                        available[cellIndex * gasCount + gasId] = MathF.Max(0f, moles[_cells[cellIndex].Voxel]);
                }
            }

            ReadOnlySpan<Kelvin> temperatures = chunk.Temperature;
            ReadOnlySpan<int> rooms = chunk.Classification;
            bool restricted = available is not null && chunk.HasRestrictedFaces;
            ReadOnlySpan<float> permeability = restricted ? chunk.Permeability : default;
            bool occupied = available is not null && chunk.HasOccupiedVolume;
            ReadOnlySpan<CubicMetre> gasVolumes = occupied ? chunk.GasVolume : default;
            ReadOnlySpan<PascalPerMoleKelvin> pressurePerMoleKelvin = occupied ? chunk.PressurePerMoleKelvin : default;
            for (int cellIndex = first; cellIndex >= 0; cellIndex = _nextChunkCell[cellIndex])
            {
                ref Endpoint endpoint = ref _cells[cellIndex];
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
            ref Endpoint endpoint = ref _cells[cellIndex];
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
                if (available is null)
                    heatCapacity = GasPhysics.AddHeatCapacity(heatCapacity, moles, config.GetMolarHeatCapacityAtConstantVolume(gasId));
                else if ((uint)gasId < (uint)gasCount)
                    available[cellOffset + gasId] = MathF.Max(0f, moles);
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
        Second deltaTime)
    {
        Metre voxelEdge = SpeciesDiffusionKernel.GetVoxelEdge(config.VoxelVolume);
        ReadOnlySpan<SquareMetrePerSecond> diffusivities = config.DiffusionCoefficients;
        for (int edgeIndex = 0; edgeIndex < edges.Length; edgeIndex++)
        {
            ref readonly ResolvedLink edge = ref edges[edgeIndex];
            Scalar areaFraction = edge.AreaFraction ?? config.DefaultLinkAreaFraction;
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
            Pascal firstPressure = VoxelPressure.Calculate(config, firstTotal, firstTemperature, first.PressurePerMoleKelvin);

            Pascal secondPressure = VoxelPressure.Calculate(config, secondTotal, secondTemperature, second.PressurePerMoleKelvin);

            Pascal pressureDelta = firstPressure - secondPressure;
            PascalPerMoleKelvin bulkCoefficient = TransportPhysics.FacePressurePerMoleKelvin(
                first.PressurePerMoleKelvin,
                second.PressurePerMoleKelvin);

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
                        firstMoles,
                        firstPressure,
                        firstTemperature,
                        diffusivity,
                        voxelEdge,
                        config,
                        deltaTime);

                    reverse += CalculateDiffusionRequest(
                        secondMoles,
                        secondPressure,
                        secondTemperature,
                        diffusivity,
                        voxelEdge,
                        config,
                        deltaTime);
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
    ///         One factor scales the requests in the two directions, so the cap keeps their ratio. Each request uses
    ///         the source gas concentration and a diffusion rate from the source pressure and temperature.
    ///         Different caps can decrease the outflow of only the smaller cell. With those caps, a small canister
    ///         can have a higher equilibrium pressure than a voxel.
    ///     </para>
    ///     <para>
    ///         The limiter keeps each fraction at or below one seventh before area scaling. If the environment
    ///         factors agree before volume scaling, one diffusion step decreases the concentration difference by
    ///         at most two sevenths and prevents overshoot.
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
        JoulePerKelvin thermalConductance)
    {
        for (int edgeIndex = 0; edgeIndex < edges.Length; edgeIndex++)
        {
            ref readonly ResolvedLink edge = ref edges[edgeIndex];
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
    ///     Appends each link's moves to the batch in edge order.
    /// </summary>
    /// <remarks>
    ///     When requests for one cell and gas exceed its available gas, the batch scales them by the same factor,
    ///     so an edge does not get more gas because of its position in the order.
    /// </remarks>
    private static void AppendGasTransfers(
        ReadOnlySpan<ResolvedLink> edges,
        Endpoint[] cells,
        int gasCount,
        Mole[] forwardRequests,
        Mole[] reverseRequests,
        AtmosTransferBatch transfers)
    {
        for (int edgeIndex = 0; edgeIndex < edges.Length; edgeIndex++)
        {
            ref readonly ResolvedLink edge = ref edges[edgeIndex];
            ref readonly Endpoint first = ref cells[edge.First];
            ref readonly Endpoint second = ref cells[edge.Second];
            if (!first.CanTransport || !second.CanTransport)
                continue;

            AtmosTransferCell firstCell = first.CreateTransferCell();
            AtmosTransferCell secondCell = second.CreateTransferCell();
            int edgeOffset = edgeIndex * gasCount;
            transfers.Move(firstCell, secondCell, forwardRequests.AsSpan(edgeOffset, gasCount));
            transfers.Move(secondCell, firstCell, reverseRequests.AsSpan(edgeOffset, gasCount));
        }
    }

    private static void AppendHeatTransfers(
        ReadOnlySpan<ResolvedLink> edges,
        Endpoint[] cells,
        JoulePerKelvin64[] incidentThermalConductance,
        JoulePerKelvin[] edgeThermalConductance,
        AtmosTransferBatch transfers)
    {
        for (int edgeIndex = 0; edgeIndex < edges.Length; edgeIndex++)
        {
            JoulePerKelvin conductance = edgeThermalConductance[edgeIndex];
            if (conductance <= 0f)
                continue;

            ref readonly ResolvedLink edge = ref edges[edgeIndex];
            ref readonly Endpoint first = ref cells[edge.First];
            ref readonly Endpoint second = ref cells[edge.Second];

            // For each endpoint, C / sum(G) limits the total of its scaled incident conductances to the heat capacity
            // of that cell.
            // The smaller endpoint scale keeps each edge equal and opposite.
            Scalar64 scale = TransportPhysics.ConductionStepScale(
                first.HeatCapacity,
                incidentThermalConductance[edge.First],
                second.HeatCapacity,
                incidentThermalConductance[edge.Second]);

            transfers.Conduct(
                first.CreateTransferCell(),
                second.CreateTransferCell(),
                TransportPhysics.ConductedHeat(scale, conductance, first.Temperature, second.Temperature));
        }
    }

    /// <summary>
    ///     Resets the sleep timer of each awake grid chunk that the batch wrote. A changed
    ///     <see cref="AtmosSolverChunk.Version" /> shows such a chunk.
    /// </summary>
    /// <remarks>
    ///     The batch queues a wake for a sleeping chunk only when a cell that moves gas changed a stored value, so a
    ///     chunk that only conducts can stay asleep. A queued wake for an awake chunk keeps its timer, so this method
    ///     resets the timer directly. This avoids a forced wake that rebuilds the active-air index and increases the
    ///     air topology version. An increase can make <c>euler-flow</c> rebuild the chunk's face geometry.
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
    ///     concentration, so its rate scales by that ratio. With equal environment factors and diffusion alone,
    ///     equal moles give zero net diffusion if the volume factor is absent. With the same conditions, the volume
    ///     factor gives zero net diffusion at equal concentrations. For an endpoint without its own volume (see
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
    private readonly record struct ResolvedLink(int First, int Second, float? AreaFraction);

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