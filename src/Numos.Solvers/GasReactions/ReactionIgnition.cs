using Magnitudo;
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
///         You must add an ignition source with
///         <see cref="ReactionIgnitionExtensions.IgniteVoxel(AtmosSimulation, AtmosChunkHandle, ushort, float, float)" />,
///         because that method also wakes the chunk and records the change. Numos clears the flames and the waiting
///         sources of a chunk that goes to sleep, and of a voxel that becomes a vacuum.
///     </para>
/// </remarks>
[ChunkComponent("numos/gas-reactions/ignition", ClearOnSleep = true, ClearOnVacuum = true)]
public partial struct ReactionIgnition
{
    /// <summary>
    ///     The fraction of the voxel's gas in the flame, from 0 to 1. A value of zero shows that there is no flame.
    /// </summary>
    [NumosSerialize]
    [Quantity("dimensionless")]
    public Scalar Percent;

    /// <summary>
    ///     The temperature of the burning fraction, in kelvins. It is zero when <see cref="Percent" /> is zero.
    /// </summary>
    [NumosSerialize]
    [Quantity("temperature")]
    public Kelvin IgnitedVolumeTemperature;

    /// <summary>
    ///     The temperature of the pending ignition source, in kelvins. A value of zero shows that there is no
    ///     source.
    /// </summary>
    [NumosSerialize]
    [Quantity("temperature")]
    public Kelvin SourceTemperature;

    /// <summary>
    ///     The volume of the pending ignition source, in cubic meters. The pass divides it by the voxel's gas volume
    ///     to get the source fraction, with a maximum of 1. A source can only increase the flame fraction.
    /// </summary>
    [NumosSerialize]
    [Quantity("volume")]
    public CubicMetre SourceVolume;
}