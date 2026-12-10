using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Holds the per-voxel flame state of the <c>gas-reactions</c> stage.
/// </summary>
/// <remarks>
///     <para>
///         A voxel can burn in part. <see cref="Percent" /> is the fraction of the voxel in the flame, and
///         <see cref="IgnitedVolumeTemperature" /> is the temperature of that fraction. Ignition reactions run in the
///         flame at that temperature, so a small, hot flame can burn a mixture that is too cold to react on average.
///     </para>
///     <para>
///         <see cref="SourceTemperature" /> and <see cref="SourceVolume" /> hold an ignition source for the next pass.
///         The pass adds the source to the flame and sets the two fields to zero. Host code adds a source with
///         <see cref="ReactionIgnitionExtensions.IgniteVoxel(AtmosSimulation, AtmosChunkHandle, ushort, float, float)" />,
///         because that method also wakes the chunk and records the change.
///     </para>
///     <para>
///         The stage makes the storage in each chunk and mixture page that it reacts. Numos clears the flames and the
///         waiting sources of a chunk that goes to sleep, and of a voxel that becomes vacuum.
///     </para>
/// </remarks>
[ChunkComponent("numos/gas-reactions/ignition", ClearOnSleep = true, ClearOnVacuum = true)]
public partial struct ReactionIgnition
{
    /// <summary>
    ///     The fraction of the voxel's gas in the flame, from 0 to 1. A value of zero shows that there is no flame.
    /// </summary>
    [NumosSerialize] public Scalar Percent;

    /// <summary>
    ///     The temperature of the burning fraction, in kelvins. It is zero when <see cref="Percent" /> is zero.
    /// </summary>
    [NumosSerialize] public Kelvin IgnitedVolumeTemperature;

    /// <summary>
    ///     The temperature of the ignition source for the next pass, in kelvins. A value of zero shows that there is no
    ///     source.
    /// </summary>
    [NumosSerialize] public Kelvin SourceTemperature;

    /// <summary>
    ///     The volume of gas that the ignition source for the next pass ignites, in cubic metres. The pass divides it
    ///     by the voxel's gas volume to get the burning fraction, with a maximum of 1.
    /// </summary>
    [NumosSerialize] public CubicMetre SourceVolume;
}
