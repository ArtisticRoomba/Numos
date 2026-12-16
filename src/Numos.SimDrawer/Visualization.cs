using System.Collections.ObjectModel;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;

namespace Numos.SimDrawer;

/// <summary>
///     Describes how a visualization legend is presented.
/// </summary>
public enum VisualizationLegendKind
{
    /// <summary>
    ///     Uses a continuous color gradient.
    /// </summary>
    Gradient,
    /// <summary>
    ///     Uses discrete categories.
    /// </summary>
    Categories
}

/// <summary>
///     Defines one entry in a visualization legend.
/// </summary>
/// <param name="Label">Display label.</param>
/// <param name="Color">Associated color.</param>
/// <param name="Value">Optional represented value.</param>
public readonly record struct VisualizationLegendEntry(
    string Label,
    ColorRgba Color,
    float? Value = null);

/// <summary>
///     Defines the numeric range used by a visualization.
/// </summary>
/// <param name="Minimum">Minimum mapped value.</param>
/// <param name="Maximum">Maximum mapped value.</param>
/// <param name="Resolution">Number of color levels mapped values are snapped to.</param>
public readonly record struct VisualizationRange(float Minimum, float Maximum, int Resolution = 32)
{
    /// <summary>
    ///     Gets the default normalized range.
    /// </summary>
    public static VisualizationRange Default => new(0f, 1f);
}

/// <summary>
///     Describes the legend for a visualization.
/// </summary>
public sealed class VisualizationLegend
{
    /// <summary>
    ///     Creates a visualization legend.
    /// </summary>
    /// <param name="title">Legend title.</param>
    /// <param name="units">Units displayed by the legend.</param>
    /// <param name="kind">Legend presentation kind.</param>
    /// <param name="entries">Legend entries.</param>
    public VisualizationLegend(
        string title,
        string units,
        VisualizationLegendKind kind,
        IEnumerable<VisualizationLegendEntry> entries)
    {
        Title = title;
        Units = units;
        Kind = kind;
        Entries = new ReadOnlyCollection<VisualizationLegendEntry>(entries.ToArray());
    }

    /// <summary>
    ///     Gets the legend title.
    /// </summary>
    public string Title { get; }

    /// <summary>
    ///     Gets the displayed units.
    /// </summary>
    public string Units { get; }

    /// <summary>
    ///     Gets the legend presentation kind.
    /// </summary>
    public VisualizationLegendKind Kind { get; }

    /// <summary>
    ///     Gets the legend entries.
    /// </summary>
    public IReadOnlyList<VisualizationLegendEntry> Entries { get; }

    /// <summary>
    ///     Gets the numeric range represented by the legend.
    /// </summary>
    public VisualizationRange Range { get; internal set; } = VisualizationRange.Default;
}

/// <summary>
///     Describes a selected visualization and its legend.
/// </summary>
/// <param name="Id">Stable visualization ID.</param>
/// <param name="DisplayName">Display name.</param>
/// <param name="Legend">Visualization legend.</param>
public sealed record VisualizationDescriptor(
    string Id,
    string DisplayName,
    VisualizationLegend Legend)
{
    /// <summary>
    ///     Gets the numeric range used by the visualization.
    /// </summary>
    public VisualizationRange Range { get; init; } = VisualizationRange.Default;
}

/// <summary>
///     Provides IDs for built-in visualization methods.
/// </summary>
public static class BuiltInVisualizationIds
{
    /// <summary>
    ///     Gets the temperature visualization ID.
    /// </summary>
    public const string Temperature = "temperature";
    /// <summary>
    ///     Gets the pressure visualization ID.
    /// </summary>
    public const string Pressure = "pressure";
    /// <summary>
    ///     Gets the gas-composition visualization ID.
    /// </summary>
    public const string GasComposition = "gas-composition";
    /// <summary>
    ///     Gets the active-air visualization ID.
    /// </summary>
    public const string ActiveOnly = "active-only";
    /// <summary>
    ///     Gets the voxel-classification visualization ID.
    /// </summary>
    public const string VoxelClassification = "voxel-classification";
    /// <summary>
    ///     Gets the speed visualization ID.
    /// </summary>
    public const string Speed = "speed";
    /// <summary>
    ///     Gets the mass-density visualization ID.
    /// </summary>
    public const string Density = "density";
    /// <summary>
    ///     Gets the x-velocity visualization ID.
    /// </summary>
    public const string VelocityX = "velocity-x";
    /// <summary>
    ///     Gets the y-velocity visualization ID.
    /// </summary>
    public const string VelocityY = "velocity-y";
    /// <summary>
    ///     Gets the z-velocity visualization ID.
    /// </summary>
    public const string VelocityZ = "velocity-z";
    /// <summary>
    ///     Gets the numerical-schlieren visualization ID.
    /// </summary>
    public const string Schlieren = "schlieren";
    /// <summary>
    ///     Gets the permeability visualization ID.
    /// </summary>
    public const string Permeability = "permeability";

    /// <summary>
    ///     Gets the gas volume visualization ID.
    /// </summary>
    public const string GasVolume = "gas-volume";
}

/// <summary>
///     Read-only gas-channel access for one voxel while a presentation frame is being built.
/// </summary>
public readonly struct VoxelGasData
{
    private readonly GasSnapshot[]? _channels;
    private readonly ushort _localIndex;

    internal VoxelGasData(GasSnapshot[] channels, ushort localIndex)
    {
        _channels = channels;
        _localIndex = localIndex;
    }

    /// <summary>
    ///     Gets the number of gas channels.
    /// </summary>
    public int Count => _channels?.Length ?? 0;

    /// <summary>
    ///     Gets a gas ID by channel index.
    /// </summary>
    /// <param name="channel">Gas-channel index.</param>
    /// <returns>The gas registry ID.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="channel" /> is outside [0, <see cref="Count" />).
    /// </exception>
    public int GetGasId(int channel)
    {
        if (_channels == null || (uint)channel >= (uint)_channels.Length)
            throw new ArgumentOutOfRangeException(nameof(channel));

        return _channels[channel].GasId;
    }

    /// <summary>
    ///     Gets the sampled moles for a gas channel.
    /// </summary>
    /// <param name="channel">Gas-channel index.</param>
    /// <returns>The sampled moles.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="channel" /> is outside [0, <see cref="Count" />).
    /// </exception>
    public float GetMoles(int channel)
    {
        if (_channels == null || (uint)channel >= (uint)_channels.Length)
            throw new ArgumentOutOfRangeException(nameof(channel));

        // The frame data is float with no quantity annotation, so the quantity check stops at the snapshot read.
#pragma warning disable QNT004
        return _channels[channel].Moles[_localIndex];
#pragma warning restore QNT004
    }
}

/// <summary>
///     Backend-independent values passed to a visualization method for one voxel.
/// </summary>
/// <param name="Temperature">Temperature in kelvins (K).</param>
/// <param name="Pressure">Pressure in pascals (Pa).</param>
/// <param name="VelocityX">Bulk x-velocity in metres per second (m/s), or NaN when the snapshot carried none.</param>
/// <param name="VelocityY">Bulk y-velocity in metres per second (m/s), or NaN when the snapshot carried none.</param>
/// <param name="VelocityZ">Bulk z-velocity in metres per second (m/s), or NaN when the snapshot carried none.</param>
/// <param name="TotalMoles">Total gas amount in moles (mol).</param>
/// <param name="LocalIndex">Local voxel index.</param>
/// <param name="RoomId">Voxel room ID.</param>
/// <param name="PrimaryGasId">Primary gas registry ID.</param>
/// <param name="Gases">Gas-channel access data.</param>
public readonly record struct VoxelSample(
    ushort LocalIndex,
    int RoomId,
    float Temperature,
    float Pressure,
    float VelocityX,
    float VelocityY,
    float VelocityZ,
    float TotalMoles,
    int PrimaryGasId,
    VoxelGasData Gases)
{
    /// <summary>
    ///     Gets the numeric range used for mapping this sample.
    /// </summary>
    public VisualizationRange Range { get; init; } = VisualizationRange.Default;

    /// <summary>
    ///     Gets the magnitude of the velocity, in metres per second (m/s). NaN when any component is NaN.
    /// </summary>
#pragma warning disable QNT003, QNT004
    public float Speed => FlowFieldMath.Speed(VelocityX, VelocityY, VelocityZ);
#pragma warning restore QNT003, QNT004

    /// <summary>
    ///     Gets the mass density in kilograms per cubic metre (kg/m³). NaN unless the visualization requires
    ///     <see cref="VisualizationDataRequirements.Density" /> or <see cref="VisualizationDataRequirements.DensityGradient" />.
    /// </summary>
    public float Density { get; init; } = float.NaN;

    /// <summary>
    ///     Gets the density gradient magnitude in kilograms per quartic metre (kg/m⁴). NaN unless the visualization
    ///     requires <see cref="VisualizationDataRequirements.DensityGradient" />, or when the voxel has no air.
    /// </summary>
    public float DensityGradient { get; init; } = float.NaN;

    /// <summary>
    ///     Gets the blocked faces in the voxel's own mask. The value is <see cref="VoxelFaces.None" /> if the frame
    ///     does not include <see cref="VisualizationDataRequirements.BlockedFaces" />.
    /// </summary>
    public VoxelFaces BlockedFaces { get; init; }

    /// <summary>
    ///     Gets the voxel's permeability, in (0, 1]. The value is NaN if the frame does not include
    ///     <see cref="VisualizationDataRequirements.Permeability" />.
    /// </summary>
    public float Permeability { get; init; } = float.NaN;

    /// <summary>
    ///     Gets the volume that the voxel's gas fills, in cubic metres (m³). The value is NaN for a solid or void voxel,
    ///     and when the visualization does not require <see cref="VisualizationDataRequirements.GasVolume" />.
    /// </summary>
    public float GasVolume { get; init; } = float.NaN;
}

/// <summary>
///     Identifies source data required by a visualization.
/// </summary>
[Flags]
public enum VisualizationDataRequirements
{
    /// <summary>
    ///     Requires no additional source data.
    /// </summary>
    None = 0,
    /// <summary>
    ///     Requires temperature data.
    /// </summary>
    Temperature = 1 << 0,
    /// <summary>
    ///     Requires pressure data.
    /// </summary>
    Pressure = 1 << 1,
    /// <summary>
    ///     Requires gas data.
    /// </summary>
    Gases = 1 << 2,
    /// <summary>
    ///     Requires the derived velocity field.
    /// </summary>
    Velocity = 1 << 3,
    /// <summary>
    ///     Requires the mass density, which the builder derives from the gas channels.
    /// </summary>
    Density = 1 << 4,
    /// <summary>
    ///     Requires the density gradient magnitude. It reads the six neighboring voxels, so a neighbor chunk change
    ///     invalidates the chunk's mapping. This implies <see cref="Density" />.
    /// </summary>
    DensityGradient = 1 << 5,
    /// <summary>
    ///     Requires each voxel's blocked-face mask.
    /// </summary>
    BlockedFaces = 1 << 6,
    /// <summary>
    ///     Requires each voxel's permeability.
    /// </summary>
    Permeability = 1 << 7,
    /// <summary>
    ///     Requires each voxel's gas volume, which the builder derives from the occupied volumes.
    /// </summary>
    GasVolume = 1 << 8,
    /// <summary>
    ///     Requires all gas-state fields. It does not include <see cref="BlockedFaces" />, <see cref="Permeability" />
    ///     and <see cref="GasVolume" />, which a visualization or an overlay must add by name.
    /// </summary>
    All = Temperature | Pressure | Gases | Velocity | Density | DensityGradient
}

/// <summary>
///     Chooses how the builder picks the automatic range of a visualization.
/// </summary>
public enum VisualizationRangeSource
{
    /// <summary>
    ///     Spans the finite temperature, pressure, speed, density, and gas volume values the visualization requires.
    /// </summary>
    Default,
    /// <summary>
    ///     Spans the x-velocity from its negative to its positive extreme, so zero is the midpoint.
    /// </summary>
    SymmetricVelocityX,
    /// <summary>
    ///     Spans the y-velocity from its negative to its positive extreme, so zero is the midpoint.
    /// </summary>
    SymmetricVelocityY,
    /// <summary>
    ///     Spans the z-velocity from its negative to its positive extreme, so zero is the midpoint.
    /// </summary>
    SymmetricVelocityZ,
    /// <summary>
    ///     Spans zero to the largest density gradient magnitude.
    /// </summary>
    DensityGradientFromZero,
    /// <summary>
    ///     Uses the range 0 to 1, for a fraction such as the permeability.
    /// </summary>
    UnitInterval
}

/// <summary>
///     Defines the voxel domain considered by a visualization.
/// </summary>
public enum VisualizationCellDomain
{
    /// <summary>
    ///     Includes air cells only.
    /// </summary>
    AirCells,
    /// <summary>
    ///     Includes every cell.
    /// </summary>
    AllCells
}

/// <summary>
///     Describes how a mapped voxel value relates to the visualization range.
/// </summary>
public enum VisualizationValueState : byte
{
    /// <summary>
    ///     The value lies in the range, or the visualization does not report a state.
    /// </summary>
    Normal,
    /// <summary>
    ///     The value is NaN or infinite. The voxel has the <see cref="VisualizationRegistry.InvalidColor" />.
    /// </summary>
    Invalid,
    /// <summary>
    ///     The value is above the range maximum. The voxel has the color of the maximum.
    /// </summary>
    AboveRange,
    /// <summary>
    ///     The value is below the range minimum. The voxel has the color of the minimum.
    /// </summary>
    BelowRange
}

/// <summary>
///     Extensible policy that maps simulation values to visibility and color.
/// </summary>
public interface IVisualizationMethod
{
    /// <summary>
    ///     Gets the stable visualization ID.
    /// </summary>
    string Id { get; }

    /// <summary>
    ///     Gets the display name.
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    ///     Changes whenever settings that affect visibility or mapped colors change.
    /// </summary>
    ulong MappingRevision => 0;

    /// <summary>
    ///     The derived source fields that this method reads. The default is
    ///     <see cref="VisualizationDataRequirements.All" />.
    /// </summary>
    /// <remarks>
    ///     When a chunk has no velocity, density, density gradient or permeability for a field named here, the builder
    ///     hides the voxels of the chunk and sets <see cref="ChunkDrawData.HasMissingData" />. With the default
    ///     <see cref="VisualizationDataRequirements.All" /> the builder hides nothing, and a missing field reads NaN.
    /// </remarks>
    VisualizationDataRequirements RequiredData => VisualizationDataRequirements.All;

    /// <summary>
    ///     Cell classifications offered to this method. Topology visualizations can opt into
    ///     solids and void cells instead of inheriting the default air-only domain.
    /// </summary>
    VisualizationCellDomain CellDomain => VisualizationCellDomain.AirCells;

    /// <summary>
    ///     Chooses how the builder computes the automatic range. Defaults to the span of the required values.
    /// </summary>
    VisualizationRangeSource RangeSource => VisualizationRangeSource.Default;

    /// <summary>
    ///     Attempts to map a voxel sample to a display color.
    /// </summary>
    /// <param name="sample">Source voxel sample.</param>
    /// <param name="color">Mapped color.</param>
    /// <returns>Whether the voxel should be visible.</returns>
    /// <remarks>
    ///     <see cref="SimulationFrameBuilder.BuildSimulation" /> maps chunks on several threads, so this method can run
    ///     concurrently. Set <see cref="SimulationFrameBuilder.MaxDegreeOfParallelism" /> to 1 if an implementation keeps
    ///     mutable state.
    /// </remarks>
    bool TryGetColor(in VoxelSample sample, out ColorRgba color);

    /// <summary>
    ///     Attempts to map a voxel sample to a display color, and reports how the value relates to the range.
    /// </summary>
    /// <param name="sample">Source voxel sample.</param>
    /// <param name="color">Mapped color.</param>
    /// <param name="state">The state of the mapped value.</param>
    /// <returns>Whether the voxel should be visible.</returns>
    /// <remarks>
    ///     The default calls <see cref="TryGetColor(in VoxelSample, out ColorRgba)" /> and reports
    ///     <see cref="VisualizationValueState.Normal" />. The builder calls this overload, from several threads.
    /// </remarks>
    bool TryGetColor(in VoxelSample sample, out ColorRgba color, out VisualizationValueState state)
    {
        state = VisualizationValueState.Normal;
        return TryGetColor(in sample, out color);
    }

    /// <summary>
    ///     Creates a legend for the active gas IDs.
    /// </summary>
    /// <param name="activeGasIds">Active gas registry IDs.</param>
    /// <returns>The visualization legend.</returns>
    VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds);

    /// <summary>
    ///     Creates a legend for the active gas IDs and numeric range.
    /// </summary>
    /// <param name="activeGasIds">Active gas registry IDs.</param>
    /// <param name="range">Numeric visualization range.</param>
    /// <returns>The visualization legend.</returns>
    VisualizationLegend CreateLegend(
        IReadOnlyCollection<int> activeGasIds,
        VisualizationRange range)
    {
        return CreateLegend(activeGasIds);
    }
}

/// <summary>
///     Ordered registry used by the presentation builder and UI.
/// </summary>
public sealed class VisualizationRegistry
{
    private static readonly uint[] GasPalette = [0x3DABE6, 0x7C8CF0, 0x5FC4B0, 0xC26ED1, 0xE07FC4, 0xA3C858];
    private readonly Dictionary<string, IVisualizationMethod> _byId =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<IVisualizationMethod> _methods = [];
    private readonly ReadOnlyCollection<IVisualizationMethod> _readOnlyMethods;

    /// <summary>
    ///     Creates an empty visualization registry.
    /// </summary>
    public VisualizationRegistry()
    {
        _readOnlyMethods = _methods.AsReadOnly();
    }

    /// <summary>
    ///     Gets the color of a voxel whose value is NaN or infinite (<see cref="VisualizationValueState.Invalid" />),
    ///     #F28B82.
    /// </summary>
    public static ColorRgba InvalidColor { get; } = Hex(0xF28B82);

    /// <summary>
    ///     Gets registered visualization methods in registration order.
    /// </summary>
    public IReadOnlyList<IVisualizationMethod> Methods => _readOnlyMethods;

    /// <summary>
    ///     Appends a visualization method to the registry.
    /// </summary>
    /// <param name="method">Method to register.</param>
    /// <exception cref="ArgumentNullException"><paramref name="method" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="method" /> has an empty or whitespace ID.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A method with the same ID is already registered. IDs are compared case-insensitively.
    /// </exception>
    public void Register(IVisualizationMethod method)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (string.IsNullOrWhiteSpace(method.Id))
            throw new ArgumentException("A visualization method must have a non-empty ID.", nameof(method));

        if (!_byId.TryAdd(method.Id, method))
            throw new InvalidOperationException($"A visualization method with ID '{method.Id}' is already registered.");

        _methods.Add(method);
    }

    /// <summary>
    ///     Gets a registered visualization method by ID.
    /// </summary>
    /// <param name="id">Visualization ID, compared case-insensitively.</param>
    /// <returns>The registered method.</returns>
    /// <exception cref="ArgumentException"><paramref name="id" /> is null, empty, or whitespace.</exception>
    /// <exception cref="KeyNotFoundException">No method is registered under <paramref name="id" />.</exception>
    public IVisualizationMethod GetRequired(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (_byId.TryGetValue(id, out var method))
            return method;

        throw new KeyNotFoundException($"No visualization method with ID '{id}' is registered.");
    }

    /// <summary>
    ///     Creates a registry containing the built-in visualizations, in the order temperature, pressure, gas
    ///     composition, active air, voxel classification, speed, density, velocity x, velocity y, velocity z,
    ///     schlieren, permeability, gas volume.
    /// </summary>
    /// <param name="config">
    ///     Simulation configuration. The gas-composition visualization reads its gas registry. The density and
    ///     schlieren mappings depend on its molar masses, voxel volume and minimum gas volume fraction, and the gas
    ///     volume mapping on the last two.
    /// </param>
    /// <returns>The configured registry.</returns>
    public static VisualizationRegistry CreateDefault(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var registry = new VisualizationRegistry();
        registry.Register(
            new GradientVisualization(
                BuiltInVisualizationIds.Temperature,
                "Temperature",
                "K",
                VisualizationDataRequirements.Temperature,
                [Hex(0x000000), Hex(0x5C0B0B), Hex(0xC2410C), Hex(0xF2B43A), Hex(0xFFFFFF)],
                static (in VoxelSample sample) => sample.Temperature));

        registry.Register(new PressureVisualization());
        registry.Register(new GasCompositionVisualization(config));
        registry.Register(new ActiveOnlyVisualization());
        registry.Register(new VoxelClassificationVisualization());
        registry.Register(
            new GradientVisualization(
                BuiltInVisualizationIds.Speed,
                "Speed",
                "m/s",
                VisualizationDataRequirements.Velocity,
                [new ColorRgba(0.05f, 0.05f, 0.12f), new ColorRgba(0.2f, 0.6f, 1f), new ColorRgba(1f, 1f, 1f)],
                static (in VoxelSample sample) => sample.Speed));

        registry.Register(
            new GradientVisualization(
                BuiltInVisualizationIds.Density,
                "Density",
                "kg/m³",
                VisualizationDataRequirements.Density,
                [new ColorRgba(0.05f, 0.03f, 0.25f), new ColorRgba(0.1f, 0.65f, 0.55f), new ColorRgba(1f, 0.95f, 0.45f)],
                static (in VoxelSample sample) => sample.Density,
                mappingRevision: () => DensityMappingRevision(config)));

        // The automatic range is symmetric and the builder rounds an even level count up to an odd one, so zero
        // gets the white middle stop. A manual range can be lopsided, and then zero lands off the middle.
        registry.Register(
            CreateVelocityComponent(
                BuiltInVisualizationIds.VelocityX,
                "Velocity X",
                VisualizationRangeSource.SymmetricVelocityX,
                static (in VoxelSample sample) => sample.VelocityX));

        registry.Register(
            CreateVelocityComponent(
                BuiltInVisualizationIds.VelocityY,
                "Velocity Y",
                VisualizationRangeSource.SymmetricVelocityY,
                static (in VoxelSample sample) => sample.VelocityY));

        registry.Register(
            CreateVelocityComponent(
                BuiltInVisualizationIds.VelocityZ,
                "Velocity Z",
                VisualizationRangeSource.SymmetricVelocityZ,
                static (in VoxelSample sample) => sample.VelocityZ));

        registry.Register(new SchlierenVisualization(config));
        registry.Register(
            new GradientVisualization(
                BuiltInVisualizationIds.Permeability,
                "Permeability",
                "",
                VisualizationDataRequirements.Permeability,
                [Hex(0x2A2F36), Hex(0x6E7F91), Hex(0xD9E6F2)],
                static (in VoxelSample sample) => sample.Permeability,
                VisualizationRangeSource.UnitInterval,
                new VisualizationRange(0f, 1f)));

        registry.Register(
            new GradientVisualization(
                BuiltInVisualizationIds.GasVolume,
                "Gas volume",
                "m³",
                VisualizationDataRequirements.GasVolume,
                [new ColorRgba(0.3f, 0.05f, 0.35f), new ColorRgba(0.85f, 0.35f, 0.3f), new ColorRgba(0.95f, 0.9f, 0.75f)],
                static (in VoxelSample sample) => sample.GasVolume,
                mappingRevision: () => GasVolumeMappingRevision(config)));

        return registry;
    }

    // The value must be finite.
    private static float Normalize(float value, VisualizationRange range)
    {
        if (range.Maximum <= range.Minimum)
            return 0.5f;

        float normalized = Math.Clamp((value - range.Minimum) / (range.Maximum - range.Minimum), 0f, 1f);
        int resolution = Math.Max(range.Resolution, 1);
        return resolution == 1
            ? 0.5f
            : MathF.Round(normalized * (resolution - 1)) / (resolution - 1);
    }

    // The stops sit at even steps from 0 to 1, and each step lerps its two stops in sRGB.
    private static ColorRgba GradientColor(float normalized, ColorRgba[] stops)
    {
        if (float.IsNaN(normalized))
            return InvalidColor;

        int last = stops.Length - 1;
        float scaled = Math.Clamp(normalized, 0f, 1f) * last;
        int lower = Math.Min((int)scaled, last - 1);
        return ColorRgba.Lerp(stops[lower], stops[lower + 1], scaled - lower);
    }

    private static VisualizationValueState GetValueState(float value, VisualizationRange range)
    {
        if (!float.IsFinite(value))
            return VisualizationValueState.Invalid;

        if (value > range.Maximum)
            return VisualizationValueState.AboveRange;

        return value < range.Minimum ? VisualizationValueState.BelowRange : VisualizationValueState.Normal;
    }

    private static ColorRgba Hex(uint rgb)
    {
        return new ColorRgba(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f);
    }

    private static GradientVisualization CreateVelocityComponent(
        string id,
        string displayName,
        VisualizationRangeSource rangeSource,
        SampleSelector select)
    {
        return new GradientVisualization(
            id,
            displayName,
            "m/s",
            VisualizationDataRequirements.Velocity,
            [Hex(0x8C510A), Hex(0xF5F5F5), Hex(0x01665E)],
            select,
            rangeSource,
            new VisualizationRange(-1f, 1f));
    }

    /// <summary>
    ///     Gets the display color for a gas ID.
    /// </summary>
    /// <remarks>
    ///     IDs 0 to 5 take the six palette entries in order. IDs 6 to 11 take the same entries at 65 % brightness, and
    ///     IDs 12 to 17 mix them 35 % toward white. The pattern repeats every 18 IDs, so IDs 0 to 17 all get different
    ///     colors and ID <c>n</c> matches <c>n + 18</c>. A negative ID takes the color of the ID 18 above it.
    /// </remarks>
    /// <param name="gasId">Gas registry ID.</param>
    /// <returns>The assigned color.</returns>
    public static ColorRgba ColorForGasId(int gasId)
    {
        int slot = ((gasId % 18) + 18) % 18;
        uint rgb = GasPalette[slot % 6];
        int tier = slot / 6;
        return new ColorRgba(
            GasChannel(rgb >> 16, tier) / 255f,
            GasChannel(rgb >> 8, tier) / 255f,
            GasChannel(rgb, tier) / 255f);
    }

    // Integer math with round-half-up, so 0xE6 * 0.65 = 149.5 lands on 150 rather than on float noise.
    private static uint GasChannel(uint shifted, int tier)
    {
        uint value = shifted & 0xFF;
        return tier switch
        {
            0 => value,
            1 => (value * 65 + 50) / 100,
            _ => (value * 100 + (255 - value) * 35 + 50) / 100
        };
    }

    private static ulong GasVolumeMappingRevision(AtmosConfig config)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        hash ^= BitConverter.SingleToUInt32Bits(config.GetVoxelVolume());
        hash *= prime;
        hash ^= BitConverter.SingleToUInt32Bits(config.MinimumGasVolumeFraction);
        return hash * prime;
    }

    private static ulong DensityMappingRevision(AtmosConfig config)
    {
        const ulong prime = 1099511628211UL;
        ulong hash = GasVolumeMappingRevision(config);
        for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
        {
            hash ^= BitConverter.SingleToUInt32Bits(config.GetMolarMass(gasId));
            hash *= prime;
        }

        hash ^= unchecked((uint)config.GasRegistry.Count);
        return hash * prime;
    }

    private static VisualizationLegend CreateGradientLegend(
        string title,
        string units,
        VisualizationRange range,
        ColorRgba[] stops)
    {
        int last = stops.Length - 1;
        var entries = new VisualizationLegendEntry[stops.Length];
        for (int index = 0; index <= last; index++)
        {
            float value = index == last
                ? range.Maximum
                : range.Minimum + (range.Maximum - range.Minimum) * index / last;

            entries[index] = new VisualizationLegendEntry($"{value:G6} {units}", stops[index], value);
        }

        return new VisualizationLegend(title, units, VisualizationLegendKind.Gradient, entries);
    }

    /// <summary>
    ///     Reads the value a visualization colors from a voxel sample.
    /// </summary>
    private delegate float SampleSelector(in VoxelSample sample);

    /// <summary>
    ///     Colors one scalar value of a voxel sample with a gradient of two or more evenly spaced stops. The legend has
    ///     one entry per stop.
    /// </summary>
    private sealed class GradientVisualization(
        string id,
        string displayName,
        string units,
        VisualizationDataRequirements requiredData,
        ColorRgba[] colors,
        SampleSelector select,
        VisualizationRangeSource rangeSource = VisualizationRangeSource.Default,
        VisualizationRange? legendRange = null,
        Func<ulong>? mappingRevision = null) : IVisualizationMethod
    {
        public string Id => id;

        public string DisplayName => displayName;

        public ulong MappingRevision => mappingRevision?.Invoke() ?? 0;

        public VisualizationDataRequirements RequiredData => requiredData;

        public VisualizationRangeSource RangeSource => rangeSource;

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color)
        {
            return TryGetColor(in sample, out color, out _);
        }

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color, out VisualizationValueState state)
        {
            float value = select(in sample);
            state = GetValueState(value, sample.Range);
            color = state == VisualizationValueState.Invalid
                ? InvalidColor
                : GradientColor(Normalize(value, sample.Range), colors);

            return true;
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds)
        {
            return CreateLegend(activeGasIds, legendRange ?? VisualizationRange.Default);
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds, VisualizationRange range)
        {
            return CreateGradientLegend(displayName, units, range, colors);
        }
    }

    private sealed class SchlierenVisualization(AtmosConfig config, float steepness = FlowFieldMath.DefaultSchlierenSteepness)
        : IVisualizationMethod
    {
        public string Id => BuiltInVisualizationIds.Schlieren;

        public string DisplayName => "Schlieren";

        public ulong MappingRevision => DensityMappingRevision(config) ^ BitConverter.SingleToUInt32Bits(steepness);

        public VisualizationDataRequirements RequiredData => VisualizationDataRequirements.DensityGradient;

        public VisualizationRangeSource RangeSource => VisualizationRangeSource.DensityGradientFromZero;

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color)
        {
            return TryGetColor(in sample, out color, out _);
        }

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color, out VisualizationValueState state)
        {
            // The legend starts at 0 whatever the range minimum is, so the states use the same span.
            var range = sample.Range with { Minimum = 0f };
            float gradient = sample.DensityGradient;
            state = GetValueState(gradient, range);
            if (state == VisualizationValueState.Invalid)
            {
                color = InvalidColor;
                return true;
            }

            // The range maximum is the gradient that maps to the darkest value. A clipped gradient gets the color of
            // the nearer end.
#pragma warning disable QNT003
            float brightness = FlowFieldMath.Schlieren(
                Math.Clamp(gradient, 0f, Math.Max(range.Maximum, 0f)),
                range.Maximum,
                steepness);
#pragma warning restore QNT003
            color = new ColorRgba(brightness, brightness, brightness);
            return true;
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds)
        {
            return CreateLegend(activeGasIds, VisualizationRange.Default);
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds, VisualizationRange range)
        {
#pragma warning disable QNT003
            float middle = FlowFieldMath.Schlieren(range.Maximum * 0.5f, range.Maximum, steepness);
            float dark = FlowFieldMath.Schlieren(range.Maximum, range.Maximum, steepness);
#pragma warning restore QNT003
            return CreateGradientLegend(
                "Density gradient",
                "kg/m⁴",
                range with { Minimum = 0f },
                [new ColorRgba(1f, 1f, 1f), new ColorRgba(middle, middle, middle), new ColorRgba(dark, dark, dark)]);
        }
    }

    private sealed class VoxelClassificationVisualization : IVisualizationMethod
    {
        private readonly static ColorRgba UnassignedColor = new(0.35f, 0.35f, 0.38f);
        private readonly static ColorRgba SolidColor = new(0.18f, 0.18f, 0.2f);
        private readonly static ColorRgba VoidColor = new(0.04f, 0.04f, 0.05f);

        public string Id => BuiltInVisualizationIds.VoxelClassification;

        public string DisplayName => "Voxel Classification";

        public VisualizationDataRequirements RequiredData => VisualizationDataRequirements.None;

        public VisualizationCellDomain CellDomain => VisualizationCellDomain.AllCells;

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color)
        {
            color = sample.RoomId switch
            {
                VoxelClassification.RoomSolid => SolidColor,
                VoxelClassification.RoomVoid => VoidColor,
                VoxelClassification.RoomUnassigned => UnassignedColor,
                _ => ColorForRoom(sample.RoomId)
            };

            return true;
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds)
        {
            return new VisualizationLegend(
                "Voxel classification",
                "",
                VisualizationLegendKind.Categories,
                [
                    new VisualizationLegendEntry("Solid (-2)", SolidColor, VoxelClassification.RoomSolid),
                    new VisualizationLegendEntry("Void (-1)", VoidColor, VoxelClassification.RoomVoid),
                    new VisualizationLegendEntry("Unassigned (0)", UnassignedColor, VoxelClassification.RoomUnassigned),
                    new VisualizationLegendEntry("Room IDs (positive)", ColorForRoom(1))
                ]);
        }

        private static ColorRgba ColorForRoom(int roomId)
        {
            unchecked
            {
                uint hash = (uint)roomId * 2654435761u;
                hash ^= hash >> 16;
                float hue = hash % 360u / 360f;
                const float saturation = 0.72f;
                const float value = 0.9f;
                float scaled = hue * 6f;
                int sector = (int)scaled;
                float fraction = scaled - sector;
                float p = value * (1f - saturation);
                float q = value * (1f - saturation * fraction);
                float t = value * (1f - saturation * (1f - fraction));
                return (sector % 6) switch
                {
                    0 => new ColorRgba(value, t, p),
                    1 => new ColorRgba(q, value, p),
                    2 => new ColorRgba(p, value, t),
                    3 => new ColorRgba(p, q, value),
                    4 => new ColorRgba(t, p, value),
                    _ => new ColorRgba(value, p, q)
                };
            }
        }
    }

    private sealed class PressureVisualization : IVisualizationMethod
    {
        public string Id => BuiltInVisualizationIds.Pressure;

        public string DisplayName => "Pressure";

        public VisualizationDataRequirements RequiredData => VisualizationDataRequirements.Pressure;

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color)
        {
            return TryGetColor(in sample, out color, out _);
        }

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color, out VisualizationValueState state)
        {
            state = GetValueState(sample.Pressure, sample.Range);
            if (state == VisualizationValueState.Invalid)
            {
                color = InvalidColor;
                return true;
            }

            float normalized = Normalize(sample.Pressure, sample.Range);
            color = new ColorRgba(normalized, normalized, normalized);
            return true;
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds)
        {
            return CreateLegend(activeGasIds, VisualizationRange.Default);
        }

        public VisualizationLegend CreateLegend(
            IReadOnlyCollection<int> activeGasIds,
            VisualizationRange range)
        {
            float midpoint = range.Minimum + (range.Maximum - range.Minimum) * 0.5f;
            return new VisualizationLegend(
                "Pressure",
                "Pa",
                VisualizationLegendKind.Gradient,
                [
                    new VisualizationLegendEntry($"{range.Minimum:G6}", new ColorRgba(0f, 0f, 0f), range.Minimum),
                    new VisualizationLegendEntry($"{midpoint:G6}", new ColorRgba(0.5f, 0.5f, 0.5f), midpoint),
                    new VisualizationLegendEntry($"{range.Maximum:G6}", new ColorRgba(1f, 1f, 1f), range.Maximum)
                ]);
        }
    }

    private sealed class GasCompositionVisualization(AtmosConfig config) : IVisualizationMethod
    {
        public string Id => BuiltInVisualizationIds.GasComposition;

        public string DisplayName => "Gas Composition";

        public ulong MappingRevision
        {
            get
            {
                const ulong offsetBasis = 14695981039346656037UL;
                const ulong prime = 1099511628211UL;
                ulong hash = offsetBasis;
                for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
                {
                    hash ^= unchecked((uint)gasId);
                    hash *= prime;
                    string name = config.GasRegistry[gasId].Name ?? string.Empty;
                    foreach (char character in name)
                    {
                        hash ^= character;
                        hash *= prime;
                    }
                }

                hash ^= unchecked((uint)config.GasRegistry.Count);
                return hash * prime;
            }
        }

        public VisualizationDataRequirements RequiredData => VisualizationDataRequirements.Gases;

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color)
        {
            color = sample.PrimaryGasId < 0
                ? new ColorRgba(0.12f, 0.12f, 0.14f)
                : ColorForGasId(sample.PrimaryGasId);

            return true;
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds)
        {
            var ids = new SortedSet<int>(activeGasIds);
            for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
                ids.Add(gasId);

            var entries = new List<VisualizationLegendEntry>
            {
                new("No gas", new ColorRgba(0.12f, 0.12f, 0.14f))
            };

            foreach (int gasId in ids)
            {
                string label = gasId >= 0 && gasId < config.GasRegistry.Count
                    ? config.GasRegistry[gasId].Name
                    : $"Gas {gasId}";

                entries.Add(new VisualizationLegendEntry(label, ColorForGasId(gasId), gasId));
            }

            return new VisualizationLegend("Primary gas", "", VisualizationLegendKind.Categories, entries);
        }
    }

    private sealed class ActiveOnlyVisualization : IVisualizationMethod
    {
        private readonly static ColorRgba ActiveColor = new(0.3f, 0.7f, 1f);

        public string Id => BuiltInVisualizationIds.ActiveOnly;

        public string DisplayName => "Active Air";

        public ulong MappingRevision => 0;

        public VisualizationDataRequirements RequiredData => VisualizationDataRequirements.Pressure;

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color)
        {
            color = ActiveColor;
            return float.IsFinite(sample.Pressure) && sample.Pressure > 0f;
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds)
        {
            return new VisualizationLegend(
                "Active air",
                "> 0 pressure",
                VisualizationLegendKind.Categories,
                [new VisualizationLegendEntry("Visible", ActiveColor)]);
        }
    }
}