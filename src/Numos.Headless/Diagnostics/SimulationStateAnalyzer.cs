using System.Numerics;
using System.Text.Json;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Headless.Protocol;
using Numos.Maths;
using Numos.SimDrawer;
using Numos.Workbench;

namespace Numos.Headless.Diagnostics;

/// <summary>
///     Builds JSON-friendly reports of chunk and voxel state from detached snapshots.
/// </summary>
public static class SimulationStateAnalyzer
{
    private static readonly SolverConfigurationTypes ConfigurationTypes = new();

    /// <summary>
    ///     Makes a snapshot of each selected chunk and builds a report. The report sorts the chunks by X, then Y, then
    ///     Z.
    /// </summary>
    /// <param name="simulation">
    ///     The simulation to read. The analyzer reads detached snapshots from it, and the molar masses for the
    ///     velocity from its <see cref="AtmosSimulation.Config" />.
    /// </param>
    /// <param name="config">The live configuration, used for gas names, heat capacities, and the config section.</param>
    /// <param name="options">The options for scope and detail, or <see langword="null" /> for the defaults.</param>
    /// <returns>A detached report that does not refer to live simulation storage.</returns>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="simulation" /> or <paramref name="config" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="KeyNotFoundException">A requested chunk or voxel-selection chunk is not registered.</exception>
    /// <exception cref="ArgumentException">A voxel selection falls outside the requested chunk scope.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A voxel selection is outside its chunk's dimensions.</exception>
    public static SimulationStateReport Analyze(
        AtmosSimulation simulation,
        AtmosConfig config,
        SimulationObservationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        ArgumentNullException.ThrowIfNull(config);
        options ??= new SimulationObservationOptions();

        int issueLimit = Math.Clamp(
            options.MaxIssueLocations,
            0,
            SimulationObservationOptions.MaximumMaxIssueLocations);

        AtmosChunkHandle[] handles = SelectHandles(simulation.GetChunkHandles(), options.Chunk);
        AtmosChunkSnapshotRequest[] requests = handles
            .Select(static handle => new AtmosChunkSnapshotRequest(
                handle.Position,
                default,
                AtmosChunkSnapshotFields.All))
            .ToArray();

        var batch = simulation.GetChangedChunkSnapshots(requests);
        AtmosConfigSnapshot capturedConfig = simulation.Config;
        AtmosChunkSnapshot[] snapshots = batch.ChangedChunks
            .OrderBy(static snapshot => snapshot.GridPosition.X)
            .ThenBy(static snapshot => snapshot.GridPosition.Y)
            .ThenBy(static snapshot => snapshot.GridPosition.Z)
            .ToArray();

        Dictionary<Int3, HashSet<int>> selectedVoxels = ResolveVoxelSelections(snapshots, options);
        var issues = new IssueCollector(issueLimit);
        var global = new SummaryAccumulator(config);
        var chunkReports = new ChunkStateReport[snapshots.Length];

        for (int chunkIndex = 0; chunkIndex < snapshots.Length; chunkIndex++)
        {
            var snapshot = snapshots[chunkIndex];
            var chunkSummary = new SummaryAccumulator(config);
            var voxelReports = new List<VoxelStateReport>();
            selectedVoxels.TryGetValue(snapshot.GridPosition, out HashSet<int>? selectedIndices);

            int voxelCount = GetVoxelCount(snapshot.Dimensions);
            var velocity = new Velocity(new float[voxelCount], new float[voxelCount], new float[voxelCount]);
            NumosToolDefaults.TryGetVelocity(in snapshot, capturedConfig, velocity.X, velocity.Y, velocity.Z);
            float[] heatCapacities = snapshot.Gases
                .Select(gas => config.GetMolarHeatCapacityAtConstantVolume(gas.GasId))
                .ToArray();
            for (int localIndex = 0; localIndex < voxelCount; localIndex++)
            {
                var localPosition = GetCoordinates(localIndex, snapshot.Dimensions);
                var voxel = AnalyzeVoxel(in snapshot, velocity, localIndex, localPosition, config, heatCapacities,
                    chunkSummary, global, issues);

                bool explicitlySelected = selectedIndices?.Contains(localIndex) == true;
                bool includeFromFullScan = options.IncludeVoxels &&
                                           (!options.OnlyGasBearingVoxels || voxel.IsGasBearing);

                if (explicitlySelected || includeFromFullScan)
                {
                    voxelReports.Add(CreateVoxelReport(simulation, in snapshot, capturedConfig, localIndex,
                        localPosition, voxel, config));
                }
            }

            chunkReports[chunkIndex] = new ChunkStateReport(
                Coordinate.From(snapshot.GridPosition),
                Coordinate.From(snapshot.Dimensions),
                snapshot.Version.Generation,
                snapshot.Version.Revision,
                snapshot.IsAwake,
                snapshot.ActiveAirCount,
                snapshot.ActiveGasCount,
                chunkSummary.ToChunkReport(),
                voxelReports.ToArray());

            global.AddChunk(snapshot);
        }

        return new SimulationStateReport(
            batch.TickCount,
            simulation.World.TickRate,
            simulation.World.TickRate,
            simulation.World.SimulatedTime,
            simulation.ChunkCount,
            CreateConfigurationReport(config),
            simulation.World.Solvers.Steps.Select(CreateSolverReport).ToArray(),
            CreateFlowReport(NumosToolDefaults.GetStageDiagnostics(simulation)),
            global.ToGlobalReport(),
            chunkReports,
            issues.Items.ToArray(),
            issues.Truncated);
    }

    private static AtmosChunkHandle[] SelectHandles(
        AtmosChunkHandle[] handles,
        Coordinate? selectedChunk)
    {
        if (!selectedChunk.HasValue)
            return handles;

        var position = selectedChunk.Value.ToInt3();
        foreach (var handle in handles)
        {
            if (handle.Position == position)
                return [handle];
        }

        throw new KeyNotFoundException($"No chunk is registered at {position}.");
    }

    private static Dictionary<Int3, HashSet<int>> ResolveVoxelSelections(
        IReadOnlyList<AtmosChunkSnapshot> snapshots,
        SimulationObservationOptions options)
    {
        var result = new Dictionary<Int3, HashSet<int>>();
        if (options.Voxels == null || options.Voxels.Count == 0)
            return result;

        Dictionary<Int3, AtmosChunkSnapshot> snapshotsByPosition = snapshots.ToDictionary(static snapshot => snapshot.GridPosition);
        foreach (var selection in options.Voxels)
        {
            var chunkPosition = selection.Chunk.ToInt3();
            if (options.Chunk.HasValue && options.Chunk.Value.ToInt3() != chunkPosition)
            {
                throw new ArgumentException(
                    $"Voxel selection chunk {chunkPosition} is outside the requested chunk scope.",
                    nameof(options));
            }

            if (!snapshotsByPosition.TryGetValue(chunkPosition, out var snapshot))
                throw new KeyNotFoundException($"No chunk is registered at {chunkPosition}.");

            var voxel = selection.Voxel;
            if (voxel.X < 0 ||
                voxel.X >= snapshot.Dimensions.X ||
                voxel.Y < 0 ||
                voxel.Y >= snapshot.Dimensions.Y ||
                voxel.Z < 0 ||
                voxel.Z >= snapshot.Dimensions.Z)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    $"Voxel {voxel.X}, {voxel.Y}, {voxel.Z} is outside chunk {chunkPosition} with dimensions " +
                    $"{snapshot.Dimensions.X}, {snapshot.Dimensions.Y}, {snapshot.Dimensions.Z}.");
            }

            int localIndex = voxel.X +
                             snapshot.Dimensions.X *
                             (voxel.Y + snapshot.Dimensions.Y * voxel.Z);

            if (!result.TryGetValue(chunkPosition, out HashSet<int>? indices))
            {
                indices = [];
                result.Add(chunkPosition, indices);
            }

            indices.Add(localIndex);
        }

        return result;
    }

    internal static SimulationConfigurationReport CreateConfigurationReport(AtmosConfig config)
    {
        var gases = new GasConfigurationReport[config.GasRegistry.Count];
        for (int gasId = 0; gasId < gases.Length; gasId++)
        {
            var gas = config.GasRegistry[gasId];
            var components = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(StringComparer.Ordinal);
            foreach (var entry in config.GasRegistry.GetComponents(gasId))
                components[entry.Key] = StateValueJson.Scalars(entry.Value, entry.Members);

            gases[gasId] = new GasConfigurationReport(
                gasId,
                gas.Name,
                gas.MolarHeatCapacityAtConstantVolume,
                gas.LiquidId,
                gas.MolarMass,
                components);
        }

        var solverConfig = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(StringComparer.Ordinal);
        foreach (var entry in config.SolverConfigurations)
        {
            solverConfig[entry.Key] = ConfigurationTypes.TryGetMembers(entry.Key, out var members)
                ? StateValueJson.Scalars(entry, members)
                : new Dictionary<string, JsonElement>();
        }

        return new SimulationConfigurationReport(
            StateValueJson.Scalars(config, NumosState.StateMembers<AtmosConfig>()),
            solverConfig,
            gases);
    }

    private static IReadOnlyDictionary<string, JsonElement> CreateFlowReport(IReadOnlyList<WorkbenchStageDiagnostic> diagnostics)
    {
        var values = new Dictionary<string, JsonElement>(diagnostics.Count, StringComparer.Ordinal);
        foreach (var diagnostic in diagnostics)
            values[diagnostic.Key] = StateValueJson.From(diagnostic.Value);

        return values;
    }

    private static SolverStepReport CreateSolverReport(AtmosWorldSolverStep step)
    {
        string kind = step.Kind switch
        {
            AtmosWorldSolverKind.Catalog => "catalog",
            AtmosWorldSolverKind.Host => "host",
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };

        return new SolverStepReport(step.Name, step.IsEnabled, kind, step.Interval);
    }

    private static VoxelStateReport CreateVoxelReport(
        AtmosSimulation simulation,
        in AtmosChunkSnapshot snapshot,
        AtmosConfigSnapshot capturedConfig,
        int localIndex,
        Coordinate localPosition,
        VoxelAnalysis voxel,
        AtmosConfig config)
    {
        VoxelGasReport[] gases = snapshot.Gases
            .OrderBy(static gas => gas.GasId)
            .Select(gas => new VoxelGasReport(
                gas.GasId,
                GetGasName(config, gas.GasId),
                gas.Moles[localIndex]))
            .ToArray();

        var handle = new AtmosChunkHandle(snapshot.GridPosition);
        float[] faceFactors = new float[6];
        for (int slot = 0; slot < faceFactors.Length; slot++)
        {
            faceFactors[slot] = simulation.GetFaceFactor(
                handle,
                checked((ushort)localIndex),
                VoxelFaceDirections.FromSlot(slot));
        }

        return new VoxelStateReport(
            localIndex,
            localPosition,
            voxel.RoomId,
            VoxelFaceNames.Format(snapshot.BlockedFaces[localIndex]),
            snapshot.Permeability[localIndex],
            capturedConfig.GetGasVolume(in snapshot, localIndex),
            faceFactors,
            voxel.IsGasCapable,
            voxel.IsGasBearing,
            voxel.Pressure,
            voxel.Temperature,
            new FloatVector(voxel.Velocity.X, voxel.Velocity.Y, voxel.Velocity.Z),
            voxel.Speed,
            voxel.TotalMoles,
            voxel.SensibleEnergy,
            gases);
    }

    private static string? GetGasName(AtmosConfig config, int gasId)
    {
        return gasId >= 0 && gasId < config.GasRegistry.Count
            ? config.GasRegistry[gasId].Name
            : null;
    }

    private static int GetVoxelCount(Int3 dimensions)
    {
        return checked(dimensions.X * dimensions.Y * dimensions.Z);
    }

    private static Coordinate GetCoordinates(int localIndex, Int3 dimensions)
    {
        int x = localIndex % dimensions.X;
        int remainder = localIndex / dimensions.X;
        int y = remainder % dimensions.Y;
        int z = remainder / dimensions.Y;
        return new Coordinate(x, y, z);
    }

    private static VoxelAnalysis AnalyzeVoxel(
        in AtmosChunkSnapshot snapshot,
        Velocity velocity,
        int localIndex,
        Coordinate localPosition,
        AtmosConfig config,
        ReadOnlySpan<float> heatCapacities,
        SummaryAccumulator chunk,
        SummaryAccumulator global,
        IssueCollector issues)
    {
        int roomId = snapshot.VoxelRoomMap[localIndex];
        float pressure = snapshot.TotalPressure[localIndex];
        float temperature = snapshot.Temperature[localIndex];
        var vector = new Vector3(velocity.X[localIndex], velocity.Y[localIndex], velocity.Z[localIndex]);
        float speed = FlowFieldMath.Speed(vector.X, vector.Y, vector.Z);
        var chunkPosition = Coordinate.From(snapshot.GridPosition);
        InspectScalar(pressure, "Pressure", chunkPosition, localPosition, localIndex, null, chunk, global, issues);
        InspectScalar(temperature, "Temperature", chunkPosition, localPosition, localIndex, null, chunk, global, issues);
        InspectScalar(speed, "Velocity", chunkPosition, localPosition, localIndex, null, chunk, global, issues);

        double voxelMoles = 0d;
        double voxelEnergy = 0d;
        bool isGasBearing = false;
        float effectiveTemperature = config.GetValidatedTemp(temperature);
        if (!float.IsFinite(effectiveTemperature) || effectiveTemperature <= 0f)
            effectiveTemperature = AtmosPhysicalConstants.RoomTemperature;

        for (int channel = 0; channel < snapshot.Gases.Length; channel++)
        {
            var gas = snapshot.Gases[channel];
            float moles = gas.Moles[localIndex];
            voxelMoles += moles;
            // Negative and non-finite amounts are visible in gas-bearing selections.
            isGasBearing |= moles != 0f;
            chunk.AddGas(gas.GasId, moles);
            global.AddGas(gas.GasId, moles);
            voxelEnergy += (double)moles * heatCapacities[channel] * effectiveTemperature;
            InspectScalar(moles, "Moles", chunkPosition, localPosition, localIndex, gas.GasId, chunk, global, issues);
        }

        var voxel = new VoxelAnalysis(roomId, isGasBearing, voxelMoles, voxelEnergy, pressure, temperature, vector, speed);
        chunk.AddVoxel(in voxel);
        global.AddVoxel(in voxel);
        return voxel;
    }

    private static void InspectScalar(
        float value,
        string field,
        Coordinate chunkPosition,
        Coordinate localPosition,
        int localIndex,
        int? gasId,
        SummaryAccumulator chunk,
        SummaryAccumulator global,
        IssueCollector issues)
    {
        if (!float.IsFinite(value))
        {
            chunk.Anomalies.AddNonFinite(field);
            global.Anomalies.AddNonFinite(field);
            issues.Add(new AnomalyIssueReport($"nonFinite{field}", chunkPosition, localPosition, localIndex, gasId, value));
        }
        else if (value < 0f)
        {
            chunk.Anomalies.AddNegative(field);
            global.Anomalies.AddNegative(field);
            issues.Add(new AnomalyIssueReport($"negative{field}", chunkPosition, localPosition, localIndex, gasId, value));
        }
    }

    /// <summary>
    ///     The velocity of each voxel of one chunk, in metres per second, from
    ///     <see cref="NumosToolDefaults.TryGetVelocity(in AtmosChunkSnapshot, AtmosConfigSnapshot, Span{float},
    ///     Span{float}, Span{float})" />.
    /// </summary>
    private sealed record Velocity(float[] X, float[] Y, float[] Z);

    private sealed class SummaryAccumulator(AtmosConfig config)
    {
        internal AnomalyCountsAccumulator Anomalies { get; } = new();
        private readonly Dictionary<int, double> _gasMoles = [];
        private readonly FiniteStatisticsAccumulator _pressure = new();
        private readonly FiniteStatisticsAccumulator _speed = new();
        private readonly FiniteStatisticsAccumulator _temperature = new();
        private int _activeAirCount;
        private int _activeGasChannelCount;
        private int _awakeChunkCount;
        private int _chunkCount;
        private int _gasBearingVoxelCount;
        private int _gasCapableVoxelCount;
        private double _sensibleEnergy;
        private int _solidVoxelCount;
        private double _totalMoles;
        private int _voidVoxelCount;
        private int _voxelCount;

        internal void AddVoxel(in VoxelAnalysis voxel)
        {
            _voxelCount++;
            if (voxel.RoomId == VoxelClassification.RoomSolid)
                _solidVoxelCount++;
            else if (voxel.RoomId == VoxelClassification.RoomVoid)
                _voidVoxelCount++;
            else
                _gasCapableVoxelCount++;

            if (voxel.IsGasBearing)
                _gasBearingVoxelCount++;

            _pressure.Add(voxel.Pressure);
            _temperature.Add(voxel.Temperature);
            _speed.Add(voxel.Speed);
            _totalMoles += voxel.TotalMoles;
            _sensibleEnergy += voxel.SensibleEnergy;
        }

        internal void AddGas(int gasId, float moles)
        {
            _gasMoles.TryGetValue(gasId, out double currentMoles);
            _gasMoles[gasId] = currentMoles + moles;
        }

        internal void AddChunk(AtmosChunkSnapshot snapshot)
        {
            _chunkCount++;
            _activeAirCount += snapshot.ActiveAirCount;
            _activeGasChannelCount += snapshot.ActiveGasCount;
            if (snapshot.IsAwake)
                _awakeChunkCount++;
        }

        internal ChunkSummaryReport ToChunkReport()
        {
            return new ChunkSummaryReport(
                _voxelCount,
                _gasCapableVoxelCount,
                _solidVoxelCount,
                _voidVoxelCount,
                _gasBearingVoxelCount,
                _totalMoles,
                _sensibleEnergy,
                _pressure.ToReport(),
                _temperature.ToReport(),
                _speed.ToReport(),
                CreateGasTotals(),
                Anomalies.ToReport());
        }

        internal SimulationSummaryReport ToGlobalReport()
        {
            return new SimulationSummaryReport(
                _chunkCount,
                _voxelCount,
                _gasCapableVoxelCount,
                _solidVoxelCount,
                _voidVoxelCount,
                _gasBearingVoxelCount,
                _activeAirCount,
                _activeGasChannelCount,
                _awakeChunkCount,
                _chunkCount - _awakeChunkCount,
                _totalMoles,
                _sensibleEnergy,
                _pressure.ToReport(),
                _temperature.ToReport(),
                _speed.ToReport(),
                CreateGasTotals(),
                Anomalies.ToReport());
        }
        private GasTotalReport[] CreateGasTotals()
        {
            return _gasMoles
                .OrderBy(static pair => pair.Key)
                .Select(pair => new GasTotalReport(pair.Key, GetGasName(config, pair.Key), pair.Value))
                .ToArray();
        }

    }

    private sealed class FiniteStatisticsAccumulator
    {
        private int _finiteCount;
        private double _maximum = double.NegativeInfinity;
        private double _minimum = double.PositiveInfinity;
        private int _sampleCount;
        private double _sum;

        internal void Add(float value)
        {
            _sampleCount++;
            if (!float.IsFinite(value))
                return;

            _finiteCount++;
            _sum += value;
            _minimum = Math.Min(_minimum, value);
            _maximum = Math.Max(_maximum, value);
        }

        internal FiniteStatisticsReport ToReport()
        {
            return new FiniteStatisticsReport(
                _sampleCount,
                _finiteCount,
                _sampleCount - _finiteCount,
                _finiteCount == 0 ? null : _minimum,
                _finiteCount == 0 ? null : _maximum,
                _finiteCount == 0 ? null : _sum / _finiteCount);
        }
    }

    private sealed class AnomalyCountsAccumulator
    {
        private int _negativeMoles;
        private int _negativePressure;
        private int _negativeTemperature;
        private int _nonFiniteMoles;
        private int _nonFinitePressure;
        private int _nonFiniteTemperature;
        private int _nonFiniteVelocity;

        internal void AddNonFinite(string field)
        {
            switch (field)
            {
                case "Pressure": _nonFinitePressure++; break;
                case "Temperature": _nonFiniteTemperature++; break;
                case "Moles": _nonFiniteMoles++; break;
                case "Velocity": _nonFiniteVelocity++; break;
            }
        }

        internal void AddNegative(string field)
        {
            switch (field)
            {
                case "Pressure": _negativePressure++; break;
                case "Temperature": _negativeTemperature++; break;
                case "Moles": _negativeMoles++; break;
            }
        }

        internal AnomalyCountsReport ToReport()
        {
            return new AnomalyCountsReport(
                _nonFinitePressure,
                _negativePressure,
                _nonFiniteTemperature,
                _negativeTemperature,
                _nonFiniteMoles,
                _negativeMoles,
                _nonFiniteVelocity);
        }
    }

    private sealed class IssueCollector(int maximumCount)
    {
        internal List<AnomalyIssueReport> Items { get; } = [];
        internal bool Truncated { get; private set; }

        internal void Add(AnomalyIssueReport issue)
        {
            if (Items.Count < maximumCount)
                Items.Add(issue);
            else
                Truncated = true;
        }
    }

    private readonly record struct VoxelAnalysis(
        int RoomId,
        bool IsGasBearing,
        double TotalMoles,
        double SensibleEnergy,
        float Pressure,
        float Temperature,
        Vector3 Velocity,
        float Speed)
    {
        public bool IsGasCapable => RoomId is not (VoxelClassification.RoomSolid or VoxelClassification.RoomVoid);
    }
}
