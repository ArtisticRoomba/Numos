using System.Diagnostics.CodeAnalysis;
using Magnitudo;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.CoreSim;

/// <summary>
///     Immutable, detached configuration used by an atmospheric simulation.
/// </summary>
/// <remarks>
///     Create an editable <see cref="AtmosConfig" />, then apply it with
///     <c>AtmosSimulation.SetAtmosConfig</c>. Retaining or changing the editable object cannot mutate this snapshot.
///     Every value has already been normalized by the rules documented on the matching <see cref="AtmosConfig" />
///     member.
/// </remarks>
public sealed class AtmosConfigSnapshot
{
    // This dictionary holds one boxed GasComponentColumn<T> for each component key that a gas holds.
    private readonly Dictionary<string, object> _gasComponentColumns;
    private readonly JoulePerMoleKelvin[] _molarHeatCapacitiesAtConstantVolume;

    // Stage workers read this in parallel. Each publish replaces the arrays with longer ones, so a span that a worker
    // already holds stays valid and correct.
    private UniformGasVolumes? _uniformGasVolumes;

    // The [NumosSerialize] members of AtmosConfig are the state schema of the two types, so the generated equality,
    // hash and wire code apply to the two types. A new configuration value must have [NumosSerialize] on AtmosConfig, a
    // normalization here, and a snapshot property of the same name and type.
    internal AtmosConfigSnapshot(AtmosConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.ValidateGasRegistry();

        // The normalized values live in a private AtmosConfig that nothing else references. The snapshot therefore gets
        // the generated equality, hash, and wire code of the config without a second field list.
        var fields = new AtmosConfig
        {
            GlobalTemperature = FloatMath.IsFinitePositive(source.GlobalTemperature)
                ? source.GlobalTemperature
                : AtmosConfigDefaults.GlobalTemperature,
            DefaultTemperatureFallback = FloatMath.IsFinitePositive(source.DefaultTemperatureFallback)
                ? source.DefaultTemperatureFallback
                : AtmosConfigDefaults.DefaultTemperatureFallback,
            DefaultMolarHeatCapacityAtConstantVolume =
                FloatMath.IsFinitePositive(source.DefaultMolarHeatCapacityAtConstantVolume)
                    ? source.DefaultMolarHeatCapacityAtConstantVolume
                    : AtmosConfigDefaults.DefaultMolarHeatCapacityAtConstantVolume,
            VoxelVolume = FloatMath.IsFinitePositive(source.VoxelVolume)
                ? source.VoxelVolume
                : AtmosConfigDefaults.VoxelVolume,
            SaturationReferencePressure = FloatMath.IsFinitePositive(source.SaturationReferencePressure)
                ? source.SaturationReferencePressure
                : AtmosConfigDefaults.SaturationReferencePressure,
            ReferenceMolarMass = FloatMath.IsFinitePositive(source.ReferenceMolarMass)
                ? source.ReferenceMolarMass
                : AtmosConfigDefaults.ReferenceMolarMass,
            MinimumGasVolumeFraction = ValidateMinimumGasVolumeFraction(source.MinimumGasVolumeFraction),
            // Every seed is valid.
            RandomSeed = source.RandomSeed
        };

        var gasRegistry = new GasRegistry(source.GasRegistry);
        for (int gasId = 0; gasId < gasRegistry.Count; gasId++)
        {
            var properties = gasRegistry[gasId];
            if (!FloatMath.IsFinitePositive(properties.MolarHeatCapacityAtConstantVolume))
            {
                properties.MolarHeatCapacityAtConstantVolume =
                    fields.DefaultMolarHeatCapacityAtConstantVolume;
            }

            // Every invalid molar mass already means "unknown", so store the one canonical spelling of it.
            if (!FloatMath.IsFinitePositive(properties.MolarMass))
                properties.MolarMass = 0f;

            gasRegistry.Replace(gasId, properties);
        }

        fields.GasRegistry = gasRegistry;
        Fields = fields;
        GasRegistry = new GasRegistrySnapshot(gasRegistry);
        PressurePerMoleKelvin = AtmosPhysicalConstants.MolarGasConstant / VoxelVolume;
        MinimumGasVolume = VoxelVolume * MinimumGasVolumeFraction;
        _molarHeatCapacitiesAtConstantVolume = new JoulePerMoleKelvin[GasRegistry.Count];
        for (int gasId = 0; gasId < _molarHeatCapacitiesAtConstantVolume.Length; gasId++)
            _molarHeatCapacitiesAtConstantVolume[gasId] = GasRegistry[gasId].MolarHeatCapacityAtConstantVolume;

        _gasComponentColumns = BuildGasComponentColumns(GasRegistry);

        var settings = new List<IAtmosSolverConfiguration>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var configuration in source.SolverConfigurations)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            if (string.IsNullOrWhiteSpace(configuration.Key) || !keys.Add(configuration.Key))
                throw new ArgumentException("Solver configuration keys must be nonempty and unique.", nameof(source));

            var snapshot = configuration.CreateSnapshot(GasRegistry);
            if (snapshot == null || snapshot.Key != configuration.Key)
                throw new InvalidOperationException("Solver configuration snapshots must retain their key.");

            settings.Add(snapshot);
        }

        SolverConfigurations = Array.AsReadOnly(settings.OrderBy(static value => value.Key, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    ///     Gets the registered gases, with invalid heat capacities replaced by
    ///     <see cref="DefaultMolarHeatCapacityAtConstantVolume" /> and invalid molar masses set to zero.
    /// </summary>
    public GasRegistrySnapshot GasRegistry { get; }

    /// <summary>
    ///     Gets immutable solver-owned configurations ordered by their ordinal keys.
    /// </summary>
    public IReadOnlyList<IAtmosSolverConfiguration> SolverConfigurations { get; }

    /// <summary>
    ///     Gets the normalized schema fields. Never handed out or mutated after construction.
    /// </summary>
    internal AtmosConfig Fields { get; }

    /// <inheritdoc cref="AtmosConfig.GlobalTemperature" />
    [Quantity("temperature")]
    public Kelvin GlobalTemperature => Fields.GlobalTemperature;
    /// <inheritdoc cref="AtmosConfig.DefaultTemperatureFallback" />
    [Quantity("temperature")]
    public Kelvin DefaultTemperatureFallback => Fields.DefaultTemperatureFallback;
    /// <inheritdoc cref="AtmosConfig.DefaultMolarHeatCapacityAtConstantVolume" />
    [Quantity("molarHeatCapacity")]
    public JoulePerMoleKelvin DefaultMolarHeatCapacityAtConstantVolume => Fields.DefaultMolarHeatCapacityAtConstantVolume;
    /// <inheritdoc cref="AtmosConfig.VoxelVolume" />
    [Quantity("volume")]
    public CubicMetre VoxelVolume => Fields.VoxelVolume;
    /// <inheritdoc cref="AtmosConfig.SaturationReferencePressure" />
    [Quantity("pressure")]
    public Pascal SaturationReferencePressure => Fields.SaturationReferencePressure;
    /// <inheritdoc cref="AtmosConfig.ReferenceMolarMass" />
    [Quantity("molarMass")]
    public KilogramPerMole ReferenceMolarMass => Fields.ReferenceMolarMass;
    /// <inheritdoc cref="AtmosConfig.MinimumGasVolumeFraction" />
    [Quantity("dimensionless")]
    public Scalar MinimumGasVolumeFraction => Fields.MinimumGasVolumeFraction;
    /// <inheritdoc cref="AtmosConfig.RandomSeed" />
    public ulong RandomSeed => Fields.RandomSeed;

    /// <inheritdoc cref="AtmosConfig.PressurePerMoleKelvin" />
    [Quantity("pressurePerMoleKelvin")]
    public PascalPerMoleKelvin PressurePerMoleKelvin { get; }

    /// <summary>
    ///     Gets the smallest volume that gas fills in a voxel, in m³: <see cref="VoxelVolume" /> times
    ///     <see cref="MinimumGasVolumeFraction" />.
    /// </summary>
    [Quantity("volume")]
    internal CubicMetre MinimumGasVolume { get; }

    /// <summary>
    ///     Gets the molar heat capacity at constant volume of each registered gas, in joules per mole-kelvin
    ///     (J/(mol·K)), indexed by gas ID.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The span holds the values that <see cref="GetMolarHeatCapacityAtConstantVolume" /> returns, so a sum of
    ///         the span rounds the same as a sum of the method results.
    ///     </para>
    ///     <para>
    ///         Its length is <see cref="GasPropertyCount" />. An index at the end or after it is out of range. For a
    ///         gas ID that can be out of the registry range, use <see cref="GetMolarHeatCapacityAtConstantVolume" />,
    ///         because that method then returns <see cref="DefaultMolarHeatCapacityAtConstantVolume" />.
    ///     </para>
    /// </remarks>
    [ElementQuantity("molarHeatCapacity")]
    public ReadOnlySpan<JoulePerMoleKelvin> MolarHeatCapacitiesAtConstantVolume => _molarHeatCapacitiesAtConstantVolume;

    /// <inheritdoc cref="AtmosConfig.GasPropertyCount" />
    public int GasPropertyCount => GasRegistry.Count;

    /// <summary>
    ///     Gets <paramref name="voxelCount" /> copies of <see cref="VoxelVolume" />: the gas volumes of a chunk without
    ///     occupied volume.
    /// </summary>
    /// <param name="voxelCount">The number of voxels in the chunk.</param>
    internal ReadOnlySpan<CubicMetre> GetUniformGasVolumes(int voxelCount)
    {
        return GetUniformGasVolumeArrays(voxelCount).GasVolumes.AsSpan(0, voxelCount);
    }

    /// <summary>
    ///     Gets <paramref name="voxelCount" /> copies of <see cref="PressurePerMoleKelvin" />: the pressure coefficients
    ///     of a chunk without occupied volume.
    /// </summary>
    /// <param name="voxelCount">The number of voxels in the chunk.</param>
    internal ReadOnlySpan<PascalPerMoleKelvin> GetUniformPressurePerMoleKelvin(int voxelCount)
    {
        return GetUniformGasVolumeArrays(voxelCount).PressurePerMoleKelvin.AsSpan(0, voxelCount);
    }

    private UniformGasVolumes GetUniformGasVolumeArrays(int voxelCount)
    {
        while (true)
        {
            var current = Volatile.Read(ref _uniformGasVolumes);
            if (current != null && current.GasVolumes.Length >= voxelCount)
                return current;

            // The snapshot keeps the longest arrays, so simulations with different chunk sizes share them.
            int length = Math.Max(voxelCount, current?.GasVolumes.Length ?? 0);
            CubicMetre[] gasVolumes = new CubicMetre[length];
            PascalPerMoleKelvin[] pressurePerMoleKelvin = new PascalPerMoleKelvin[length];
            Array.Fill(gasVolumes, VoxelVolume);
            Array.Fill(pressurePerMoleKelvin, PressurePerMoleKelvin);
            var built = new UniformGasVolumes(gasVolumes, pressurePerMoleKelvin);
            if (Interlocked.CompareExchange(ref _uniformGasVolumes, built, current) == current)
                return built;
        }
    }

    /// <summary>
    ///     Returns the ideal-gas pressure, <c>P = nRT/V</c>, of an amount of gas in one voxel of
    ///     <see cref="VoxelVolume" />.
    /// </summary>
    /// <param name="moles">The amount of gas, in moles (mol).</param>
    /// <param name="temperature">
    ///     The stored temperature, in kelvins (K). The method validates it through <see cref="GetValidatedTemp" />.
    /// </param>
    /// <returns>The pressure, in pascals (Pa).</returns>
    /// <remarks>
    ///     <para>
    ///         Numos calculates the pressure of each voxel without occupied volume with this product, in the order
    ///         <c>moles · T · R/V</c>. A custom stage that writes the pressure cache of such a voxel through this method
    ///         thus agrees bit for bit with the Numos pressure cache.
    ///     </para>
    ///     <para>
    ///         A voxel with occupied volume uses the <c>R/V_i</c> of its gas volume. For that voxel, call
    ///         <see cref="CalculatePressure(Mole, Kelvin, PascalPerMoleKelvin)" /> with the voxel's entry of
    ///         <c>AtmosSolverChunk.PressurePerMoleKelvin</c>, or else the pressure does not match the Numos cache.
    ///     </para>
    /// </remarks>
    [return: Quantity("pressure")]
    public Pascal CalculatePressure([Quantity("amount")] Mole moles, [Quantity("temperature")] Kelvin temperature)
    {
        return GasLaw.Pressure(moles, GetValidatedTemp(temperature), PressurePerMoleKelvin);
    }

    /// <summary>
    ///     Returns the ideal-gas pressure, <c>P = nRT/V</c>, of an amount of gas in a cell with its own volume.
    /// </summary>
    /// <param name="moles">The amount of gas, in moles (mol).</param>
    /// <param name="temperature">
    ///     The stored temperature, in kelvins (K). The method validates it through <see cref="GetValidatedTemp" />.
    /// </param>
    /// <param name="pressurePerMoleKelvin">
    ///     The cell's own <c>R/V</c>, in pascals per mole-kelvin (Pa/(mol·K)). For a voxel of
    ///     <see cref="VoxelVolume" /> it is <see cref="PressurePerMoleKelvin" />.
    /// </param>
    /// <returns>The pressure, in pascals (Pa).</returns>
    /// <remarks>
    ///     A mixture cell has its own volume, so its <c>R/V</c> is different from <see cref="PressurePerMoleKelvin" />.
    ///     The product order is the same as in <see cref="CalculatePressure(Mole, Kelvin)" />.
    /// </remarks>
    [return: Quantity("pressure")]
    public Pascal CalculatePressure(
        [Quantity("amount")] Mole moles, [Quantity("temperature")] Kelvin temperature,
        [Quantity("pressurePerMoleKelvin")] PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        return GasLaw.Pressure(moles, GetValidatedTemp(temperature), pressurePerMoleKelvin);
    }

    /// <inheritdoc cref="AtmosConfig.GetValidatedTemp" />
    [return: Quantity("temperature")]
    public Kelvin GetValidatedTemp([Quantity("temperature")] Kelvin storedTemperature)
    {
        return ValidateTemperature(storedTemperature, DefaultTemperatureFallback);
    }

    /// <summary>
    ///     Returns <paramref name="storedTemperature" /> when it is finite and positive. If it is not, the method
    ///     returns <paramref name="fallback" />. <see cref="GetValidatedTemp" /> and
    ///     <see cref="AtmosConfig.GetValidatedTemp" /> use this rule.
    /// </summary>
    internal static Kelvin ValidateTemperature(Kelvin storedTemperature, Kelvin fallback)
    {
        return FloatMath.IsFinitePositive(storedTemperature) ? storedTemperature : fallback;
    }

    /// <inheritdoc cref="AtmosConfig.GetVoxelVolume" />
    [return: Quantity("volume")]
    public CubicMetre GetVoxelVolume()
    {
        return VoxelVolume;
    }

    /// <inheritdoc cref="AtmosConfig.GetGasVolume" />
    [return: Quantity("volume")]
    public CubicMetre GetGasVolume(in AtmosChunkSnapshot snapshot, int localIndex)
    {
        return GetGasVolume(VoxelVolume, MinimumGasVolume, in snapshot, localIndex);
    }

    internal static Scalar ValidateMinimumGasVolumeFraction(Scalar fraction)
    {
        return FloatMath.IsFinitePositive(fraction)
            ? MathF.Min(fraction, 1f)
            : AtmosConfigDefaults.MinimumGasVolumeFraction;
    }

    /// <summary>
    ///     Gets the volume that gas fills in one voxel of a chunk snapshot, in cubic metres (m³), from configuration
    ///     values that you have read once for many voxels.
    /// </summary>
    /// <param name="voxelVolume">
    ///     The voxel volume, in m³, from <see cref="GetVoxelVolume" /> or <see cref="AtmosConfig.GetVoxelVolume" />.
    /// </param>
    /// <param name="minimumGasVolume">
    ///     The smallest gas volume, in m³, from <see cref="AtmosConfig.GetMinimumGasVolume" /> of the same
    ///     configuration.
    /// </param>
    /// <param name="snapshot">The chunk snapshot, read as <see cref="AtmosConfig.GetGasVolume" /> reads it.</param>
    /// <param name="localIndex">The voxel index inside the chunk.</param>
    /// <returns>
    ///     The result of <see cref="AtmosConfig.GetGasVolume" />, with the same bits when the two values come from the
    ///     getters above. The method does not check them, so other values give other bits.
    /// </returns>
    /// <exception cref="IndexOutOfRangeException">
    ///     The snapshot has the voxel classification or the occupied volumes, and <paramref name="localIndex" /> is not
    ///     in the chunk.
    /// </exception>
    [return: Quantity("volume")]
    public static CubicMetre GetGasVolume(
        [Quantity("volume")] CubicMetre voxelVolume, [Quantity("volume")] CubicMetre minimumGasVolume,
        in AtmosChunkSnapshot snapshot, int localIndex)
    {
        if (snapshot.VoxelRoomMap is { Length: > 0 } rooms && rooms[localIndex] == VoxelClassification.RoomSolid)
            return 0f;

        if (snapshot.HostOccupiedVolume is not { Length: > 0 } || snapshot.StageOccupiedVolume is not { Length: > 0 })
            return voxelVolume;

        return ComputeGasVolume(
            voxelVolume,
            minimumGasVolume,
            snapshot.HostOccupiedVolume[localIndex],
            snapshot.StageOccupiedVolume[localIndex]);
    }

    /// <summary>
    ///     Computes the gas volume of a voxel, in m³. The chunk's cache and every snapshot reader call this, so they get
    ///     the same bits.
    /// </summary>
    internal static CubicMetre ComputeGasVolume(
        CubicMetre voxelVolume, CubicMetre minimumGasVolume, CubicMetre hostOccupied, CubicMetre stageOccupied)
    {
        return MathF.Max(voxelVolume - hostOccupied - stageOccupied, minimumGasVolume);
    }

    /// <inheritdoc cref="AtmosConfig.GetMolarHeatCapacityAtConstantVolume" />
    [return: Quantity("molarHeatCapacity")]
    public JoulePerMoleKelvin GetMolarHeatCapacityAtConstantVolume(int gasId)
    {
        JoulePerMoleKelvin[] heatCapacities = _molarHeatCapacitiesAtConstantVolume;
        return (uint)gasId < (uint)heatCapacities.Length
            ? heatCapacities[gasId]
            : DefaultMolarHeatCapacityAtConstantVolume;
    }

    /// <inheritdoc cref="AtmosConfig.GetMolarMass" />
    [return: Quantity("molarMass")]
    public KilogramPerMole GetMolarMass(int gasId)
    {
        // The constructor stores an unknown molar mass as zero.
        if ((uint)gasId < (uint)GasRegistry.Count)
        {
            KilogramPerMole configured = GasRegistry[gasId].MolarMass;
            if (configured > 0f)
                return configured;
        }

        return ReferenceMolarMass;
    }

    /// <inheritdoc cref="AtmosConfig.TryGetGasProperties" />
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
    ///     Gets the component of type <typeparamref name="T" /> of each registered gas, indexed by gas ID.
    /// </summary>
    /// <typeparam name="T">A <see cref="GasComponentAttribute" /> struct.</typeparam>
    /// <returns>The column. It is empty when no gas has a <typeparamref name="T" />.</returns>
    /// <remarks>
    ///     Each call does a dictionary lookup, so a solver that reads each gas keeps the column, or a table that it
    ///     builds from the column, for that snapshot. The snapshot stores the components as the host gave them, so the
    ///     solver must validate their values.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The gases hold a different type with the key of <typeparamref name="T" />.
    /// </exception>
    /// <example>
    ///     <code>
    ///     GasComponentColumn&lt;RadiationGas&gt; radiation = context.Config.GetGasComponents&lt;RadiationGas&gt;();
    ///     if (radiation.TryGet(gasId, out RadiationGas gas))
    ///         absorption += gas.AbsorptionCoefficient * moles;
    ///     </code>
    /// </example>
    public GasComponentColumn<T> GetGasComponents<T>() where T : struct, IGasComponent<T>
    {
        string key = GasComponentEntry<T>.KeyOf();
        if (!_gasComponentColumns.TryGetValue(key, out object? column))
            return default;

        return column as GasComponentColumn<T>? ??
               throw new InvalidOperationException($"The gases hold a different type than {typeof(T)} under key '{key}'.");
    }

    /// <exception cref="ArgumentException">Two gases hold different component types with one key.</exception>
    private static Dictionary<string, object> BuildGasComponentColumns(GasRegistrySnapshot gases)
    {
        var holders = new SortedDictionary<string, List<(int GasId, GasComponentEntry Entry)>>(StringComparer.Ordinal);
        for (int gasId = 0; gasId < gases.Count; gasId++)
        {
            foreach (var entry in gases.GetComponents(gasId))
            {
                if (!holders.TryGetValue(entry.Key, out List<(int GasId, GasComponentEntry Entry)>? list))
                    holders.Add(entry.Key, list = []);

                list.Add((gasId, entry));
            }
        }

        var columns = new Dictionary<string, object>(holders.Count, StringComparer.Ordinal);
        foreach ((string key, List<(int GasId, GasComponentEntry Entry)> list) in holders)
            columns.Add(key, list[0].Entry.BuildColumn(gases.Count, list));

        return columns;
    }

    /// <summary>
    ///     Finds the only solver configuration of type <typeparamref name="T" />.
    /// </summary>
    /// <typeparam name="T">
    ///     The captured configuration type: whatever <see cref="IAtmosSolverConfiguration.CreateSnapshot" /> returned,
    ///     which need not be the type added to <see cref="AtmosConfig.SolverConfigurations" />.
    /// </typeparam>
    /// <param name="configuration">The match, or <see langword="null" /> when there is none.</param>
    /// <returns><see langword="true" /> when exactly one configuration is a <typeparamref name="T" />.</returns>
    /// <remarks>
    ///     Use this when a configuration type is only ever registered once. Types that can appear under several keys
    ///     should use <see cref="TryGetSolverConfiguration{T}(string, out T)" /> instead.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     More than one configuration is a <typeparamref name="T" />.
    /// </exception>
    /// <example>
    ///     <code>
    ///     if (simulation.Config.TryGetSolverConfiguration(out HeaterSettings? heater))
    ///         rate = heater.Rate;
    ///     </code>
    /// </example>
    public bool TryGetSolverConfiguration<T>([NotNullWhen(true)] out T? configuration)
        where T : class, IAtmosSolverConfiguration
    {
        return SolverConfigurationLookup.TryGet(SolverConfigurations, out configuration);
    }

    /// <summary>
    ///     Finds the solver configuration registered under <paramref name="key" />.
    /// </summary>
    /// <typeparam name="T">The captured configuration type expected under <paramref name="key" />.</typeparam>
    /// <param name="key">The configuration's <see cref="IAtmosSolverConfiguration.Key" />, compared ordinally.</param>
    /// <param name="configuration">The match, or <see langword="null" /> when no configuration uses the key.</param>
    /// <returns><see langword="true" /> when a configuration uses <paramref name="key" />.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The configuration under <paramref name="key" /> is not a <typeparamref name="T" />.
    /// </exception>
    /// <example>
    ///     <code>
    ///     if (simulation.Config.TryGetSolverConfiguration("my-mod/heater", out HeaterSettings? heater))
    ///         rate = heater.Rate;
    ///     </code>
    /// </example>
    public bool TryGetSolverConfiguration<T>(string key, [NotNullWhen(true)] out T? configuration)
        where T : class, IAtmosSolverConfiguration
    {
        return SolverConfigurationLookup.TryGet(SolverConfigurations, key, out configuration);
    }

    /// <inheritdoc cref="AtmosConfig.ValidateGasRegistry" />
    public void ValidateGasRegistry()
    {
        GasRegistry.ValidateGasRegistry();
    }

    /// <summary>
    ///     Returns <see langword="true" /> if the configurations have the same gas volume and pressure inputs
    ///     and the same molar heat capacities for the gas IDs in either registry.
    /// </summary>
    /// <remarks>
    ///     The two must have the same bits for <see cref="VoxelVolume" />, <see cref="PressurePerMoleKelvin" />,
    ///     <see cref="DefaultTemperatureFallback" />, <see cref="MinimumGasVolume" />, and the molar heat capacity of
    ///     each gas ID that one of the two registries holds.
    /// </remarks>
    internal bool HasSameDerivedStateRule(AtmosConfigSnapshot other)
    {
        if (!SameBits(VoxelVolume, other.VoxelVolume) ||
            !SameBits(PressurePerMoleKelvin, other.PressurePerMoleKelvin) ||
            !SameBits(DefaultTemperatureFallback, other.DefaultTemperatureFallback) ||
            !SameBits(MinimumGasVolume, other.MinimumGasVolume))
        {
            return false;
        }

        int gasCount = Math.Max(GasPropertyCount, other.GasPropertyCount);
        for (int gasId = 0; gasId < gasCount; gasId++)
        {
            if (!SameBits(GetMolarHeatCapacityAtConstantVolume(gasId), other.GetMolarHeatCapacityAtConstantVolume(gasId)))
                return false;
        }

        return true;

        static bool SameBits(float first, float second)
        {
            return BitConverter.SingleToInt32Bits(first) == BitConverter.SingleToInt32Bits(second);
        }
    }

    // The schema fields compare bitwise on floats, matching the hash, so 0f and -0f differ.
    internal bool SemanticallyEquals(AtmosConfigSnapshot other)
    {
        return NumosState.StateEquals(Fields, other.Fields) &&
               SolverConfigurations.Count == other.SolverConfigurations.Count &&
               SolverConfigurations.Zip(other.SolverConfigurations).All(static pair =>
                   pair.First.Key == pair.Second.Key && pair.First.SemanticallyEquals(pair.Second));
    }

    private sealed record UniformGasVolumes(CubicMetre[] GasVolumes, PascalPerMoleKelvin[] PressurePerMoleKelvin);
}