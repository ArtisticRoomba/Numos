using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.State;
using Numos.Maths;
using Magnitudo;

namespace Numos.CoreSim;

/// <summary>
///     Editable simulation configuration.
/// </summary>
/// <remarks>
///     <para>
///         Nothing here is validated on assignment. <see cref="CreateSnapshot" /> normalizes out-of-range values and
///         produces the immutable <see cref="AtmosConfigSnapshot" /> a simulation actually runs with.
///     </para>
///     <para>
///         The <see cref="NumosSerializeAttribute" /> members are the configuration's state schema. A snapshot keeps
///         its normalized values in one of these, so the generated equality, hash, and wire code cover both types. A
///         new setting needs <see cref="NumosSerializeAttribute" /> here, its normalization in the snapshot
///         constructor, and a snapshot property of the same name and type.
///     </para>
/// </remarks>
public partial class AtmosConfig
{
    /// <summary>
    ///     Creates a configuration with no registered gases and every setting at its <see cref="AtmosConfigDefaults" />
    ///     value.
    /// </summary>
    public AtmosConfig()
    {
    }

    /// <summary>
    ///     Creates an editable copy of an immutable simulation configuration.
    /// </summary>
    /// <param name="source">The configuration to copy. Its values are already normalized.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source" /> is <see langword="null" />.</exception>
    public AtmosConfig(AtmosConfigSnapshot source)
    {
        ArgumentNullException.ThrowIfNull(source);
        GasRegistry = new GasRegistry(source.GasRegistry);

        SolverConfigurations = source.SolverConfigurations.ToList();
        GlobalTemperature = source.GlobalTemperature;
        DefaultTemperatureFallback = source.DefaultTemperatureFallback;
        DefaultMolarHeatCapacityAtConstantVolume = source.DefaultMolarHeatCapacityAtConstantVolume;
        VoxelVolume = source.VoxelVolume;
        SaturationReferencePressure = source.SaturationReferencePressure;
        ReferenceMolarMass = source.ReferenceMolarMass;
        MinimumGasVolumeFraction = source.MinimumGasVolumeFraction;
        RandomSeed = source.RandomSeed;
    }

    /// <summary>
    ///     Gases registered to the simulation. A gas's index in this registry is its gas ID.
    /// </summary>
    [NumosSerialize]
    public GasRegistry GasRegistry { get; set; } = [];

    /// <summary>
    ///     Gets or sets solver-owned settings, captured through each implementation's immutable snapshot contract.
    /// </summary>
    /// <remarks>
    ///     Each key must be unique and must contain a character that is not white space. Add an
    ///     <see cref="IAtmosSolverConfiguration" /> here for each solver that reads settings from the config. A stage
    ///     reads its entry by key from the config snapshot.
    /// </remarks>
    // Saved and hashed after the schema fields, as keyed sections: entries are polymorphic, so the codec needs the key
    // to find each one's type (see AtmosConfigSnapshotCodec).
    [NumosIgnore]
    public List<IAtmosSolverConfiguration> SolverConfigurations { get; set; } = [];

    /// <summary>
    ///     Reference ambient temperature, in kelvins (K).
    /// </summary>
    /// <remarks>Non-finite and nonpositive values are normalized to <see cref="AtmosConfigDefaults.GlobalTemperature" />.</remarks>
    [Quantity("temperature")]
    [NumosSerialize]
    [Description("Reference ambient temperature.")]
    [Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public Kelvin GlobalTemperature { get; set; } = AtmosConfigDefaults.GlobalTemperature;

    /// <summary>
    ///     Effective temperature used for pressure and sensible-energy calculations when a gas-bearing voxel
    ///     has a non-finite or nonpositive stored temperature.
    /// </summary>
    /// <remarks>
    ///     Non-finite and nonpositive values are normalized to
    ///     <see cref="AtmosPhysicalConstants.RoomTemperature" /> by the simulation.
    ///     Energy evolution uses this value as the voxel's starting temperature, then stores the resulting
    ///     blended or transferred temperature.
    /// </remarks>
    [Quantity("temperature")]
    [NumosSerialize]
    [Description("Temperature used for a gas-bearing voxel whose stored temperature is zero, negative, or not a number.")]
    [Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public Kelvin DefaultTemperatureFallback { get; set; } = AtmosConfigDefaults.DefaultTemperatureFallback;

    /// <summary>
    ///     Molar heat capacity at constant volume used when a gas is not registered or its configured
    ///     <see cref="GasProperties.MolarHeatCapacityAtConstantVolume" /> is non-finite or nonpositive, in joules per
    ///     mole-kelvin (J/(mol·K)).
    /// </summary>
    /// <remarks>
    ///     Non-finite and nonpositive fallback values are normalized to the ideal-diatomic value
    ///     <c>5R/2</c> by the simulation.
    /// </remarks>
    [Quantity("molarHeatCapacity")]
    [NumosSerialize]
    [Description("Molar heat capacity at constant volume used for unregistered gases or gases without a valid value.")]
    [Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public JoulePerMoleKelvin DefaultMolarHeatCapacityAtConstantVolume { get; set; } =
        AtmosConfigDefaults.DefaultMolarHeatCapacityAtConstantVolume;

    /// <summary>
    ///     Physical volume represented by one voxel, in cubic metres (m³).
    /// </summary>
    /// <remarks>
    ///     Numos calculates pressure in pascals from <c>P = nRT/V</c>. Non-finite and nonpositive values are
    ///     normalized to <c>1 m³</c> by the simulation.
    /// </remarks>
    [Quantity("volume")]
    [NumosSerialize]
    [Description("Volume of one voxel.")]
    [Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public CubicMetre VoxelVolume { get; set; } = AtmosConfigDefaults.VoxelVolume;

    /// <summary>
    ///     The reference pressure of per-gas data, in pascals (Pa).
    /// </summary>
    /// <remarks>
    ///     A gas component gives its pressure-dependent values, such as a boiling point, at this pressure. The default
    ///     is one standard atmosphere. <see cref="CreateSnapshot" /> replaces a non-finite or nonpositive value with
    ///     that default.
    /// </remarks>
    [Quantity("pressure")]
    [NumosSerialize]
    [Description("Pressure at which each gas's configured boiling point applies.")]
    [Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public Pascal SaturationReferencePressure { get; set; } =
        AtmosConfigDefaults.SaturationReferencePressure;

    /// <summary>
    ///     Molar mass assumed for gases whose <see cref="GasProperties.MolarMass" /> is unset, in kilograms per mole
    ///     (kg/mol).
    /// </summary>
    /// <remarks>
    ///     <see cref="GetMolarMass" /> returns this value for a gas with a <see cref="GasProperties.MolarMass" /> that
    ///     is not finite and positive. A non-finite or nonpositive value gives
    ///     <see cref="AtmosConfigDefaults.ReferenceMolarMass" />, dry air.
    /// </remarks>
    [Quantity("molarMass")]
    [NumosSerialize]
    [Description("Molar mass assumed for gases that don't declare one.")]
    [Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public KilogramPerMole ReferenceMolarMass { get; set; } = AtmosConfigDefaults.ReferenceMolarMass;

    /// <summary>
    ///     Smallest gas volume that an occupied-volume write can leave in a voxel, as a fraction of
    ///     <see cref="VoxelVolume" />.
    /// </summary>
    /// <remarks>
    ///     The floor keeps the pressure of a nearly full voxel finite. <see cref="CreateSnapshot" /> replaces a
    ///     non-finite or nonpositive value with <see cref="AtmosConfigDefaults.MinimumGasVolumeFraction" /> and a value
    ///     above 1 with 1.
    /// </remarks>
    [Quantity("dimensionless")]
    [NumosSerialize]
    [Description("Smallest share of a voxel's volume that occupied volume leaves to gas.")]
    [Range(0, 1, MinimumIsExclusive = true)]
    public Scalar MinimumGasVolumeFraction { get; set; } = AtmosConfigDefaults.MinimumGasVolumeFraction;

    /// <summary>
    ///     Ideal-gas pressure coefficient <c>R/V</c> for one voxel, in pascals per mole-kelvin (Pa/(mol·K)).
    /// </summary>
    public PascalPerMoleKelvin PressurePerMoleKelvin =>
        AtmosPhysicalConstants.MolarGasConstant / GetVoxelVolume();

    /// <summary>
    ///     Seed of the random numbers that stages draw with <c>AtmosWorldSolverContext.Random</c>.
    /// </summary>
    /// <remarks>
    ///     Every value is valid, so the snapshot keeps it as it is. Two worlds with the same seed and the same history
    ///     draw the same numbers. Changing the seed changes every draw from the next tick on. A recording stores the
    ///     change like any other setting.
    /// </remarks>
    [NumosSerialize]
    public ulong RandomSeed { get; set; } = AtmosConfigDefaults.RandomSeed;

    /// <summary>
    ///     Returns the temperature the solvers use for a stored voxel temperature.
    /// </summary>
    /// <param name="storedTemperature">A voxel's stored temperature, in kelvins (K).</param>
    /// <returns>
    ///     <paramref name="storedTemperature" /> when it is finite and positive; otherwise
    ///     <see cref="DefaultTemperatureFallback" />.
    /// </returns>
    public Kelvin GetValidatedTemp(Kelvin storedTemperature)
    {
        return AtmosConfigSnapshot.ValidateTemperature(storedTemperature, DefaultTemperatureFallback);
    }

    /// <summary>
    ///     Returns <see cref="VoxelVolume" />, or the default of <c>1 m³</c> when it is non-finite or nonpositive.
    /// </summary>
    public CubicMetre GetVoxelVolume()
    {
        return FloatMath.IsFinitePositive(VoxelVolume)
            ? VoxelVolume
            : AtmosConfigDefaults.VoxelVolume;
    }

    /// <summary>
    ///     Gets the volume that gas fills in one voxel of a chunk snapshot, in cubic metres (m³).
    /// </summary>
    /// <param name="snapshot">
    ///     The chunk snapshot. Without <see cref="AtmosChunkSnapshotFields.OccupiedVolume" />, every air voxel reads as
    ///     a voxel whose gas fills it. Without <see cref="AtmosChunkSnapshotFields.VoxelClassification" />, every voxel
    ///     reads as air.
    /// </param>
    /// <param name="localIndex">The voxel index inside the chunk.</param>
    /// <returns>
    ///     The voxel volume less the host's and the stages' occupied volume, and no less than the voxel volume times
    ///     <see cref="MinimumGasVolumeFraction" />. The configuration values go through the rules of
    ///     <see cref="CreateSnapshot" /> first, so the result has the bits of the simulation's own gas volume.
    /// </returns>
    /// <remarks>
    ///     A solid voxel reads 0, because it has no room for gas. A void voxel has no occupied volume, so it reads the
    ///     voxel volume.
    /// </remarks>
    /// <exception cref="IndexOutOfRangeException">
    ///     The snapshot has the voxel classification or the occupied volumes, and <paramref name="localIndex" /> is not
    ///     in the chunk.
    /// </exception>
    /// <seealso cref="AtmosConfigSnapshot.GetGasVolume(CubicMetre, CubicMetre, in AtmosChunkSnapshot, int)" />
    [return: Quantity("volume")]
    public CubicMetre GetGasVolume(in AtmosChunkSnapshot snapshot, int localIndex)
    {
        return AtmosConfigSnapshot.GetGasVolume(GetVoxelVolume(), GetMinimumGasVolume(), in snapshot, localIndex);
    }

    /// <summary>
    ///     Gets the smallest gas volume of a voxel, in cubic metres (m³).
    /// </summary>
    /// <returns>
    ///     <see cref="GetVoxelVolume" /> times <see cref="MinimumGasVolumeFraction" />. The fraction goes through the
    ///     rules of <see cref="CreateSnapshot" /> first.
    /// </returns>
    [return: Quantity("volume")]
    public CubicMetre GetMinimumGasVolume()
    {
        return GetVoxelVolume() * AtmosConfigSnapshot.ValidateMinimumGasVolumeFraction(MinimumGasVolumeFraction);
    }

    /// <summary>
    ///     Resolves the molar heat capacity at constant volume used for a gas, in J/(mol·K).
    /// </summary>
    /// <param name="gasId">The gas ID. Unregistered IDs are allowed.</param>
    /// <returns>
    ///     The gas's configured value when it is finite and positive; otherwise
    ///     <see cref="DefaultMolarHeatCapacityAtConstantVolume" />, or the ideal-diatomic value if that is invalid too.
    /// </returns>
    public JoulePerMoleKelvin GetMolarHeatCapacityAtConstantVolume(int gasId)
    {
        JoulePerMoleKelvin fallback = FloatMath.IsFinitePositive(DefaultMolarHeatCapacityAtConstantVolume)
            ? DefaultMolarHeatCapacityAtConstantVolume
            : AtmosConfigDefaults.DefaultMolarHeatCapacityAtConstantVolume;

        if ((uint)gasId < (uint)GasRegistry.Count)
        {
            JoulePerMoleKelvin configured = GasRegistry[gasId].MolarHeatCapacityAtConstantVolume;
            if (FloatMath.IsFinitePositive(configured))
                return configured;
        }

        return fallback;
    }

    /// <summary>
    ///     Resolves the molar mass used for a gas, in kg/mol.
    /// </summary>
    /// <param name="gasId">The gas ID. Unregistered IDs are allowed.</param>
    /// <returns>
    ///     The gas's configured value when it is finite and positive.
    ///     Otherwise <see cref="ReferenceMolarMass" />, or dry air if that is invalid too.
    /// </returns>
    public KilogramPerMole GetMolarMass(int gasId)
    {
        if ((uint)gasId < (uint)GasRegistry.Count)
        {
            KilogramPerMole configured = GasRegistry[gasId].MolarMass;
            if (FloatMath.IsFinitePositive(configured))
                return configured;
        }

        return FloatMath.IsFinitePositive(ReferenceMolarMass)
            ? ReferenceMolarMass
            : AtmosConfigDefaults.ReferenceMolarMass;
    }

    /// <summary>
    ///     Looks up a registered gas by ID.
    /// </summary>
    /// <param name="gasId">The gas ID.</param>
    /// <param name="properties">The registered properties, or <see langword="default" /> when not found.</param>
    /// <returns><see langword="true" /> if <paramref name="gasId" /> is registered.</returns>
    public bool TryGetGasProperties(int gasId, out GasProperties properties)
    {
        if ((uint)gasId < (uint)GasRegistry.Count)
        {
            properties = GasRegistry[gasId];
            return true;
        }

        properties = default;
        return false;
    }

    /// <summary>
    ///     Number of registered gases; valid gas IDs are <c>0</c> through <c>GasPropertyCount - 1</c>.
    /// </summary>
    public int GasPropertyCount => GasRegistry.Count;

    /// <summary>
    ///     Captures an immutable, detached, normalized copy of this configuration.
    /// </summary>
    /// <returns>A snapshot unaffected by later changes to this object.</returns>
    /// <exception cref="InvalidOperationException">
    ///     <see cref="GasRegistry" /> contains duplicate names, or a solver configuration snapshot changed its key.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     Solver configuration keys are empty, only white space, or not unique, or two gases hold different component
    ///     types with one key.
    /// </exception>
    public AtmosConfigSnapshot CreateSnapshot()
    {
        return new AtmosConfigSnapshot(this);
    }

    /// <summary>
    ///     Checks <see cref="GasRegistry" /> for duplicate gas names.
    /// </summary>
    /// <exception cref="InvalidOperationException">Two or more gases share a name.</exception>
    public void ValidateGasRegistry()
    {
        GasRegistry.ValidateGasRegistry();
    }
}