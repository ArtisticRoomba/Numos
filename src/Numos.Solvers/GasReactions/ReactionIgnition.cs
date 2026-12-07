using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Holds the per-voxel flame state of the <c>gas-reactions</c> stage.
/// </summary>
/// <remarks>
///     <para>
///         A voxel can burn in part. <see cref="Percent" /> is the fraction of the voxel inside the flame, and
///         <see cref="IgnitedVolumeTemperature" /> is the temperature of that fraction. Ignition reactions run inside
///         the flame at that temperature, so a small, hot flame can burn a mixture that is too cold to react on
///         average.
///     </para>
///     <para>
///         <see cref="SourceTemperature" /> and <see cref="SourceVolume" /> hold an ignition source for the next pass.
///         The pass folds the source into the flame and clears both fields. Use
///         <see cref="ReactionIgnitionExtensions.IgniteVoxel(AtmosSimulation, AtmosChunkHandle, ushort, float, float)" />
///         to add a source from host code, because it also wakes the chunk and records the change.
///     </para>
///     <para>
///         The stage creates the storage in each chunk and mixture page that it reacts. A chunk that goes to sleep
///         loses its flames and its waiting sources, and so does a voxel that turns to vacuum.
///     </para>
/// </remarks>
[ChunkComponent("numos/gas-reactions/ignition", ClearOnSleep = true, ClearOnVacuum = true)]
public partial struct ReactionIgnition
{
    /// <summary>
    ///     The fraction of the voxel inside the flame, from 0 to 1. Zero means no flame.
    /// </summary>
    [NumosSerialize] public Scalar Percent;

    /// <summary>
    ///     The temperature of the burning fraction, in kelvins. It is zero when <see cref="Percent" /> is zero.
    /// </summary>
    [NumosSerialize] public Kelvin IgnitedVolumeTemperature;

    /// <summary>
    ///     The temperature of the ignition source for the next pass, in kelvins. Zero means no source.
    /// </summary>
    [NumosSerialize] public Kelvin SourceTemperature;

    /// <summary>
    ///     The volume that the ignition source for the next pass ignites, in cubic metres. The pass clamps it to the
    ///     voxel volume.
    /// </summary>
    [NumosSerialize] public CubicMetre SourceVolume;
}
