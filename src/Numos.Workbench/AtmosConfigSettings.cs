using Numos.CoreSim;

namespace Numos.Workbench;

/// <summary>
///     Helpers for editing <see cref="AtmosConfig" /> scalar settings.
/// </summary>
public static class AtmosConfigSettings
{
    // This method copies each scalar state member of AtmosConfig. The session keeps its config instance for the life of
    // a project. AtmosConfig members have no in-place setter descriptor, so scalar edits go through this copy.
    // WorkbenchConfigValueTests sets each editable member to make sure that the list is complete.
    internal static void CopyAtmosScalars(AtmosConfig source, AtmosConfig destination)
    {
        destination.GlobalTemperature = source.GlobalTemperature;
        destination.DefaultTemperatureFallback = source.DefaultTemperatureFallback;
        destination.DefaultMolarHeatCapacityAtConstantVolume = source.DefaultMolarHeatCapacityAtConstantVolume;
        destination.VoxelVolume = source.VoxelVolume;
        destination.SaturationReferencePressure = source.SaturationReferencePressure;
        destination.ReferenceMolarMass = source.ReferenceMolarMass;
        destination.MinimumGasVolumeFraction = source.MinimumGasVolumeFraction;
        destination.RandomSeed = source.RandomSeed;
    }

    /// <summary>
    ///     Replaces every solver configuration of type <typeparamref name="T" /> with one value.
    /// </summary>
    /// <typeparam name="T">The solver configuration type. A derived type also matches.</typeparam>
    /// <param name="config">The configuration to edit.</param>
    /// <param name="value">The configuration to store. It goes last in the list.</param>
    public static void SetSolverConfiguration<T>(AtmosConfig config, T value)
        where T : class, IAtmosSolverConfiguration
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(value);
        config.SolverConfigurations.RemoveAll(static entry => entry is T);
        config.SolverConfigurations.Add(value);
    }
}
