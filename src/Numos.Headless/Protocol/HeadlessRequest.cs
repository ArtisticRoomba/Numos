using System.Text.Json;
using Numos.CoreSim;
using Numos.Workbench;

namespace Numos.Headless.Protocol;

/// <summary>
///     One versioned JSONL request accepted by the headless simulation host.
/// </summary>
internal sealed class HeadlessRequest
{
    public int? ProtocolVersion { get; init; }
    public string? Id { get; init; }
    public string? Op { get; init; }

    /// <summary>
    ///     A simulation name (string) or numeric id. Missing means the active simulation.
    /// </summary>
    public JsonElement? Simulation { get; init; }

    // Project and simulation construction.
    public string? Name { get; init; }
    public Coordinate? ChunkDimensions { get; init; }
    public bool? IncludeDefaultGases { get; init; }

    public string? GasCatalogPath { get; init; }
    public bool? Activate { get; init; }

    /// <summary>
    ///     <c>AtmosConfig</c> member values by declared member name, for `createProject` and `updateConfig`.
    /// </summary>
    public Dictionary<string, JsonElement>? Config { get; init; }

    /// <summary>
    ///     Solver configuration member values for `createProject` and `updateConfig`. The outer key is the solver
    ///     configuration key, and the inner key is the declared member name.
    /// </summary>
    public Dictionary<string, Dictionary<string, JsonElement>?>? SolverConfig { get; init; }

    public GasDefinition[]? Gases { get; init; }

    /// <summary>
    ///     The name of an <c>AtmosSolverLayoutCatalog</c> layout, compared ordinally. `createProject`, `resetSolvers`
    ///     and `applyTransportPreset` read it.
    /// </summary>
    public string? Layout { get; init; }

    /// <summary>
    ///     Ticks per second of atmospheric time. `createProject` reads it.
    /// </summary>
    public int? TickRate { get; init; }

    // Chunk and voxel addressing.
    public Coordinate? Position { get; init; }
    public Coordinate? Voxel { get; init; }
    public int? Classification { get; init; }

    /// <summary>
    ///     A face mask for `setVoxelBlockedFaces` and `editRegion`: an integer from 0 to 63, or an array of face names
    ///     such as <c>["NegX", "PosY"]</c>.
    /// </summary>
    public JsonElement? BlockedFaces { get; init; }

    /// <summary>
    ///     A permeability in (0, 1] for `setVoxelPermeability` and `editRegion`.
    /// </summary>
    public float? Permeability { get; init; }

    /// <summary>
    ///     The gas volume in m³ that `setGasVolume` sets.
    /// </summary>
    public float? GasVolumeM3 { get; init; }

    /// <summary>
    ///     The signed change in m³ that `changeGasVolume` applies. A negative change takes room from the gas.
    /// </summary>
    public float? GasVolumeChangeM3 { get; init; }

    /// <summary>
    ///     The voxel that `moveOccupiedVolume` moves occupied volume from.
    /// </summary>
    public VoxelReference? From { get; init; }

    /// <summary>
    ///     The voxel that `moveOccupiedVolume` moves occupied volume to.
    /// </summary>
    public VoxelReference? To { get; init; }

    /// <summary>
    ///     Gets the occupied volume in m³ for <c>moveOccupiedVolume</c>. This volume can be zero or positive.
    ///     This property also gives the volume in m³ of a standalone mixture or an ignition source.
    /// </summary>
    public float? VolumeM3 { get; init; }

    /// <summary>
    ///     What a gas volume change does with the voxel's gas: <c>"compress"</c>, <c>"displace"</c> or <c>"delete"</c>.
    /// </summary>
    public string? Mode { get; init; }

    /// <summary>
    ///     What occurs to the gas of air voxels that change to solid, for `setVoxelClassification`, `fillChunk`,
    ///     `sealChunk` and `editRegion`: <c>"delete"</c> (the default) or <c>"displace"</c>.
    /// </summary>
    public string? Displacement { get; init; }

    /// <summary>
    ///     A <see cref="GasDefinition" /> object for addGas, or an array of <see cref="RegionGasRequest" /> for editRegion.
    /// </summary>
    public JsonElement? Gas { get; init; }

    // Gas operations.
    public int? GasId { get; init; }

    /// <summary>
    ///     The gas components that `updateGas` sets, by component key. Each holds member values by declared member
    ///     name.
    /// </summary>
    public Dictionary<string, Dictionary<string, JsonElement>?>? Components { get; init; }

    /// <summary>
    ///     The keys of the gas components that `updateGas` removes.
    /// </summary>
    public string[]? RemoveComponents { get; init; }
    public float? Moles { get; init; }
    public float? TemperatureK { get; init; }
    public float? GasTemperatureK { get; init; }

    /// <summary>
    ///     Makes `injectGas` use vent semantics, so the gas carries its enthalpy. Missing means false.
    /// </summary>
    public bool? Vent { get; init; }

    // Regions, sampling, and links. Region and sample coordinates are global voxels.
    public Coordinate? Min { get; init; }
    public Coordinate? Max { get; init; }
    public bool? CreateChunks { get; init; }
    public bool? ClearGas { get; init; }
    public Coordinate[]? Points { get; init; }
    public string[]? Fields { get; init; }
    public LinkEndpoint? First { get; init; }
    public LinkEndpoint? Second { get; init; }
    public string? Flags { get; init; }

    /// <summary>
    ///     The open area of each portal or dock link as a fraction of one voxel face, from 0 to 1. Missing follows the
    ///     configuration default.
    /// </summary>
    public float? AreaFraction { get; init; }
    public int? Rotation { get; init; }
    public bool? FlipU { get; init; }
    public bool? FlipV { get; init; }
    public LinkSetHandleRequest? LinkSet { get; init; }

    // Standalone mixtures and reactions.

    /// <summary>
    ///     The mixture that a mixture operation targets, as `createMixture` and `listMixtures` report it.
    /// </summary>
    public MixtureHandleRequest? Mixture { get; init; }

    /// <summary>
    ///     A position in the reaction list, as `listReactions` reports it.
    /// </summary>
    public int? ReactionId { get; init; }

    /// <summary>
    ///     The reaction that `addReaction` and `setReaction` write.
    /// </summary>
    public ReactionPayload? Reaction { get; init; }

    /// <summary>
    ///     The reaction extent in mol for `fillMixtureFromReaction`.
    /// </summary>
    public float? Extent { get; init; }

    // Stepping, solvers, and the timeline.
    public int? Count { get; init; }

    /// <summary>
    ///     Simulated seconds for `tick`, as an alternative to <see cref="Count" />.
    /// </summary>
    public double? Seconds { get; init; }

    /// <summary>
    ///     Ticks between runs of the stage that `setSolverInterval` names, or of the stage `addSolver` adds.
    /// </summary>
    public int? Interval { get; init; }
    public int? ProgressInterval { get; init; }
    public string? Solver { get; init; }
    public bool? Enabled { get; init; }

    /// <summary>
    ///     The stage that the stage `addSolver` adds runs directly before.
    /// </summary>
    public string? Before { get; init; }

    /// <summary>
    ///     The stage that the stage `addSolver` adds runs directly after.
    /// </summary>
    public string? After { get; init; }

    /// <summary>
    ///     The simulation component key for `setSimulationComponentState`, the chunk field key for `setChunkField`, or
    ///     the solver configuration key for `resetSolverConfig`.
    /// </summary>
    public string? Key { get; init; }

    /// <summary>
    ///     The state member that `setSolverState` and `setSimulationComponentState` write.
    /// </summary>
    public string? Member { get; init; }

    /// <summary>
    ///     The value that `setSolverState` and `setSimulationComponentState` write: a number, a boolean, a string, or
    ///     null. `setChunkField` accepts one number or boolean, or an array of them.
    /// </summary>
    /// <remarks>
    ///     An explicit JSON null is a <see cref="JsonValueKind.Null" /> element, and the state operations write null
    ///     for it. A missing property is <see cref="JsonValueKind.Undefined" />, and the operations reject it.
    /// </remarks>
    public JsonElement Value { get; init; }

    /// <summary>
    ///     The ordered stage list for setSolverLayout.
    /// </summary>
    public SolverLayoutEntryRequest[]? Stages { get; init; }
    public long? Tick { get; init; }
    public int? BranchId { get; init; }

    /// <summary>
    ///     Ticks per run for `verifyDeterminism`.
    /// </summary>
    public int? Ticks { get; init; }

    // Data extraction. Boxes, slices, and probe points are global voxels.
    public BoxRequest? Region { get; init; }
    public SliceRequest? Slice { get; init; }
    public string? Format { get; init; }
    public string? Axis { get; init; }
    public int? Index { get; init; }
    public string? Visualization { get; init; }
    public int? Scale { get; init; }
    public int? Levels { get; init; }
    public RangeRequest? Range { get; init; }
    public ProbeRequest? Probes { get; init; }

    /// <summary>
    ///     The gradient in kg/m4 that the schlieren field and visualization map to black. Used by sampleVoxels,
    ///     exportField, and renderSlice.
    /// </summary>
    public float? SchlierenReference { get; init; }

    /// <summary>
    ///     The bulk velocity in m/s that editRegion gives the gas in every air voxel.
    /// </summary>
    public VelocityRequest? Velocity { get; init; }

    // Replay files.
    public string? Path { get; init; }
    public bool? ThroughCurrentPosition { get; init; }
    public bool? Overwrite { get; init; }
    public bool? AtHead { get; init; }

    // Log polling.
    public long? AfterSequence { get; init; }
    public int? MaxEntries { get; init; }
    public string? MinLevel { get; init; }

    // Observation detail. Summary data is always returned by observe.
    public bool? IncludeVoxels { get; init; }
    public bool? OnlyGasBearingVoxels { get; init; }
    public int? MaxIssueLocations { get; init; }
}

/// <summary>
///     One stage of a setSolverLayout request.
/// </summary>
internal sealed class SolverLayoutEntryRequest
{
    public string? Name { get; init; }
    public bool? Enabled { get; init; }

    /// <summary>
    ///     Ticks between runs. Missing or zero keeps the current interval of a registered stage.
    /// </summary>
    public int? Interval { get; init; }
}

/// <summary>
///     An inclusive box in global voxels.
/// </summary>
internal sealed class BoxRequest
{
    public Coordinate? Min { get; init; }
    public Coordinate? Max { get; init; }
}

/// <summary>
///     A slice perpendicular to one axis, at a global voxel index.
/// </summary>
internal sealed class SliceRequest
{
    public string? Axis { get; init; }
    public int? Index { get; init; }
}

/// <summary>
///     A fixed color range.
/// </summary>
internal sealed class VelocityRequest
{
    public float? X { get; init; }
    public float? Y { get; init; }
    public float? Z { get; init; }
}

/// <summary>
///     A fixed color range.
/// </summary>
internal sealed class RangeRequest
{
    public float? Min { get; init; }
    public float? Max { get; init; }
}

/// <summary>
///     Probe samples written to a CSV file during a tick request.
/// </summary>
internal sealed class ProbeRequest
{
    public ProbePointRequest[]? Points { get; init; }
    public string[]? Fields { get; init; }
    public string? Path { get; init; }
    public int? Every { get; init; }
    public float? SchlierenReference { get; init; }
}

/// <summary>
///     One named probe voxel.
/// </summary>
internal sealed class ProbePointRequest
{
    public string? Name { get; init; }
    public Coordinate? Voxel { get; init; }
}

/// <summary>
///     One gas that editRegion adds to every voxel. Set exactly one of moles and partialPressurePa.
/// </summary>
internal sealed class RegionGasRequest
{
    public int? GasId { get; init; }
    public float? Moles { get; init; }
    public float? PartialPressurePa { get; init; }
}

/// <summary>
///     One voxel of the request's simulation, by chunk position and local voxel coordinates.
/// </summary>
internal sealed class VoxelReference
{
    public Coordinate? Position { get; init; }
    public Coordinate? Voxel { get; init; }
}

/// <summary>
///     One end of a portal or dock.
/// </summary>
internal sealed class LinkEndpoint
{
    public JsonElement? Simulation { get; init; }
    public Coordinate? Position { get; init; }
    public Coordinate? Voxel { get; init; }
    public string? Face { get; init; }
}

/// <summary>
///     The handle of a link set, as listLinkSets reports it.
/// </summary>
internal sealed class LinkSetHandleRequest
{
    public int? Index { get; init; }
    public uint? Generation { get; init; }
}

/// <summary>
///     The handle of a standalone mixture, as createMixture and listMixtures report it.
/// </summary>
internal sealed class MixtureHandleRequest
{
    public int? Slot { get; init; }
    public uint? Generation { get; init; }
}

/// <summary>
///     One gas amount of a reaction side, or one speed exponent when it names `exponent`.
/// </summary>
internal sealed class ReactionAmountPayload
{
    public int? GasId { get; init; }
    public float? Moles { get; init; }
    public float? Exponent { get; init; }
}

/// <summary>
///     One molarity-dependent speed factor of a linear reaction.
/// </summary>
internal sealed class ReactionSpeedFactorPayload
{
    public int? GasId { get; init; }
    public float? LowBound { get; init; }
    public float? HighBound { get; init; }
    public float? LowFactor { get; init; }
    public float? HighFactor { get; init; }
    public bool? LowStrict { get; init; }
    public bool? HighStrict { get; init; }
}

/// <summary>
///     A gas reaction in a request or a result. `kind` is `standard` or `linear`. Standard reactions use
///     the Arrhenius members and `exponents`. Linear reactions use the temperature members and `speedFactors`.
/// </summary>
internal sealed class ReactionPayload
{
    public string? Kind { get; init; }
    public ReactionAmountPayload[]? Inputs { get; init; }
    public ReactionAmountPayload[]? Outputs { get; init; }
    public float? EnergyJPerMol { get; init; }
    public bool? RequiresIgnition { get; init; }
    public float? ArrheniusFactor { get; init; }
    public float? ActivationEnergyJPerMol { get; init; }
    public ReactionAmountPayload[]? Exponents { get; init; }
    public float? LowTemperatureK { get; init; }
    public float? HighTemperatureK { get; init; }
    public float? LowSpeed { get; init; }
    public float? HighSpeed { get; init; }
    public bool? LowStrict { get; init; }
    public bool? HighStrict { get; init; }
    public ReactionSpeedFactorPayload[]? SpeedFactors { get; init; }

    internal ReactionDefinition ToDefinition()
    {
        string kind = Kind ?? throw new HeadlessRequestException("missingProperty", "The 'reaction.kind' property is required.");
        ReactionKind parsed;
        if (kind.Equals("linear", StringComparison.OrdinalIgnoreCase))
            parsed = ReactionKind.Linear;
        else if (kind.Equals("standard", StringComparison.OrdinalIgnoreCase))
            parsed = ReactionKind.Standard;
        else
            throw new HeadlessRequestException("invalidRequest", "reaction.kind must be standard or linear.");

        return new ReactionDefinition
        {
            Kind = parsed,
            Inputs = Amounts(Inputs, "reaction.inputs", false),
            Outputs = Amounts(Outputs, "reaction.outputs", false),
            EnergyBalance = EnergyJPerMol ?? 0f,
            RequiresIgnition = RequiresIgnition ?? false,
            ArrheniusFactor = ArrheniusFactor ?? 0f,
            ActivationEnergy = ActivationEnergyJPerMol ?? 0f,
            Exponents = Amounts(Exponents, "reaction.exponents", true),
            LowTemperature = LowTemperatureK ?? 0f,
            HighTemperature = HighTemperatureK ?? 0f,
            LowSpeed = LowSpeed ?? 0f,
            HighSpeed = HighSpeed ?? 0f,
            LowStrict = LowStrict ?? false,
            HighStrict = HighStrict ?? false,
            SpeedFactors = (SpeedFactors ?? [])
                .Select(static (factor, index) =>
                {
                    string at = $"reaction.speedFactors[{index}]";
                    if (factor == null)
                        throw new HeadlessRequestException("invalidRequest", $"{at} cannot be null.");

                    return new ReactionSpeedFactor(
                        Need(factor.GasId, at + ".gasId"),
                        Need(factor.LowBound, at + ".lowBound"),
                        Need(factor.HighBound, at + ".highBound"),
                        Need(factor.LowFactor, at + ".lowFactor"),
                        Need(factor.HighFactor, at + ".highFactor"),
                        factor.LowStrict ?? false,
                        factor.HighStrict ?? false);
                })
                .ToArray()
        };
    }

    internal static ReactionPayload FromDefinition(ReactionDefinition definition)
    {
        bool linear = definition.Kind == ReactionKind.Linear;
        return new ReactionPayload
        {
            Kind = linear ? "linear" : "standard",
            Inputs = ToPayload(definition.Inputs, false),
            Outputs = ToPayload(definition.Outputs, false),
            EnergyJPerMol = definition.EnergyBalance,
            RequiresIgnition = definition.RequiresIgnition,
            ArrheniusFactor = linear ? null : definition.ArrheniusFactor,
            ActivationEnergyJPerMol = linear ? null : definition.ActivationEnergy,
            Exponents = linear ? null : ToPayload(definition.Exponents, true),
            LowTemperatureK = linear ? definition.LowTemperature : null,
            HighTemperatureK = linear ? definition.HighTemperature : null,
            LowSpeed = linear ? definition.LowSpeed : null,
            HighSpeed = linear ? definition.HighSpeed : null,
            LowStrict = linear ? definition.LowStrict : null,
            HighStrict = linear ? definition.HighStrict : null,
            SpeedFactors = linear
                ? definition.SpeedFactors
                    .Select(static factor => new ReactionSpeedFactorPayload
                    {
                        GasId = factor.GasId,
                        LowBound = factor.LowBound,
                        HighBound = factor.HighBound,
                        LowFactor = factor.LowFactor,
                        HighFactor = factor.HighFactor,
                        LowStrict = factor.LowStrict,
                        HighStrict = factor.HighStrict
                    })
                    .ToArray()
                : null
        };
    }

    private static ReactionAmountPayload[] ToPayload(IReadOnlyList<ReactionGasAmount> amounts, bool exponent)
    {
        return amounts
            .Select(amount => new ReactionAmountPayload
            {
                GasId = amount.GasId,
                Moles = exponent ? null : amount.Value,
                Exponent = exponent ? amount.Value : null
            })
            .ToArray();
    }

    private static ReactionGasAmount[] Amounts(ReactionAmountPayload[]? amounts, string property, bool exponent)
    {
        if (amounts == null)
            return [];

        var result = new ReactionGasAmount[amounts.Length];
        for (int i = 0; i < amounts.Length; i++)
        {
            var amount = amounts[i] ?? throw new HeadlessRequestException(
                "invalidRequest", $"{property} cannot contain null entries.");

            string at = $"{property}[{i}]";
            result[i] = new ReactionGasAmount(
                Need(amount.GasId, at + ".gasId"),
                exponent ? Need(amount.Exponent, at + ".exponent") : Need(amount.Moles, at + ".moles"));
        }

        return result;
    }

    private static T Need<T>(T? value, string property) where T : struct
    {
        return value ?? throw new HeadlessRequestException("missingProperty", $"The '{property}' property is required.");
    }
}

/// <summary>
///     JSON representation of one gas registry entry.
/// </summary>
internal sealed class GasDefinition
{
    public string? Name { get; init; }
    public float? MolarHeatCapacityAtConstantVolume { get; init; }
    public int? LiquidId { get; init; }
    public float? MolarMassKgPerMol { get; init; }

    /// <summary>
    ///     The gas components to attach, by component key. Each holds member values by declared member name. A member
    ///     that the object does not include keeps the registered default of the component type.
    /// </summary>
    public Dictionary<string, Dictionary<string, JsonElement>?>? Components { get; init; }

    /// <exception cref="HeadlessRequestException">The name is missing or blank.</exception>
    internal GasProperties ToProperties()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new HeadlessRequestException("invalidGas", "Every gas requires a non-empty name.");

        return new GasProperties
        {
            Name = Name.Trim(),
            MolarHeatCapacityAtConstantVolume = MolarHeatCapacityAtConstantVolume ?? 0f,
            LiquidId = LiquidId ?? -1,
            MolarMass = MolarMassKgPerMol ?? 0f
        };
    }
}
