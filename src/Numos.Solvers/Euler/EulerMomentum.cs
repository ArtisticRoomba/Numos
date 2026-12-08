using System.Numerics;
using Magnitudo;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.Solvers.Euler;

/// <summary>
///     Holds the per-voxel momentum of the gas, which the <c>euler-flow</c> stage moves.
/// </summary>
/// <remarks>
///     <para>
///         Each field is the momentum of all the gas in the voxel, in kilogram metres per second, not a velocity. When
///         gas at rest goes into the voxel, the implied velocity decreases, but the stored value does not change.
///         <see cref="GetVelocity(KilogramMetrePerSecond, KilogramMetrePerSecond, KilogramMetrePerSecond, Kilogram)" />
///         and its overloads give the velocity.
///     </para>
///     <para>
///         A chunk without storage for a field has zero momentum along that axis. The stage makes the storage in a
///         chunk when it first writes nonzero momentum there. When a voxel becomes a vacuum, its momentum becomes zero.
///         If a voxel has no gas, or has a momentum component that is not finite, the stage uses zero for its momentum
///         and writes zero back.
///     </para>
///     <para>
///         Host code writes momentum with the recorded chunk data calls, such as
///         <see cref="AtmosSimulation.SetChunkData{T}" /> on <see cref="Fields.X" />, so a replay does the same writes
///         again.
///     </para>
/// </remarks>
[ChunkComponent("numos/euler-flow/momentum", ClearOnVacuum = true)]
public partial struct EulerMomentum
{
    /// <summary>
    ///     The x-momentum of the voxel's gas, in kilogram metres per second.
    /// </summary>
    [NumosSerialize] public KilogramMetrePerSecond X;

    /// <summary>
    ///     The y-momentum of the voxel's gas, in kilogram metres per second.
    /// </summary>
    [NumosSerialize] public KilogramMetrePerSecond Y;

    /// <summary>
    ///     The z-momentum of the voxel's gas, in kilogram metres per second.
    /// </summary>
    [NumosSerialize] public KilogramMetrePerSecond Z;

    /// <summary>
    ///     Gets the bulk velocity of a voxel's gas from its momentum and mass.
    /// </summary>
    /// <param name="momentumX">The x-momentum, in kilogram metres per second.</param>
    /// <param name="momentumY">The y-momentum, in kilogram metres per second.</param>
    /// <param name="momentumZ">The z-momentum, in kilogram metres per second.</param>
    /// <param name="mass">The gas mass, in kilograms.</param>
    /// <returns>Momentum divided by mass, in metres per second, or zero when the mass is not positive.</returns>
    public static Vector3 GetVelocity(
        [Quantity("momentum")] KilogramMetrePerSecond momentumX,
        [Quantity("momentum")] KilogramMetrePerSecond momentumY,
        [Quantity("momentum")] KilogramMetrePerSecond momentumZ,
        [Quantity("mass")] Kilogram mass)
    {
        if (mass <= 0f)
            return Vector3.Zero;

        MetrePerSecond x = momentumX / mass;
        MetrePerSecond y = momentumY / mass;
        MetrePerSecond z = momentumZ / mass;
        return new Vector3(x, y, z);
    }

    /// <summary>
    ///     Gets the bulk velocity of one voxel of a simulation.
    /// </summary>
    /// <param name="simulation">The simulation that owns the chunk.</param>
    /// <param name="chunk">The chunk.</param>
    /// <param name="localVoxelIndex">The voxel's flat local index.</param>
    /// <returns>
    ///     The velocity in metres per second. The method calculates the mass as the sum of moles times molar mass for
    ///     each finite, positive gas quantity of the voxel, in channel order. It uses the molar masses of
    ///     <see cref="AtmosSimulation.Config" />. A voxel without gas gives zero.
    /// </returns>
    /// <remarks>
    ///     The call reads a voxel snapshot and the three momentum fields one after another, each under the
    ///     simulation's lock, so you must call it between ticks.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is outside the chunk.
    /// </exception>
    /// <exception cref="KeyNotFoundException">The simulation has no chunk at the position of the handle.</exception>
    /// <exception cref="ObjectDisposedException">The simulation is disposed.</exception>
    public static Vector3 GetVelocity(AtmosSimulation simulation, AtmosChunkHandle chunk, ushort localVoxelIndex)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        AtmosVoxelSnapshot voxel = simulation.GetVoxelSnapshot(chunk, localVoxelIndex);
        AtmosConfigSnapshot config = simulation.Config;
        Kilogram mass = 0f;
        foreach (VoxelGasSnapshot gas in voxel.Gases)
        {
            if (!(float.IsFinite(gas.Moles) && gas.Moles > 0f))
                continue;

            mass += gas.Moles * config.GetMolarMass(gas.GasId);
        }

        return GetVelocity(
            ReadMomentum(simulation, chunk, Fields.X, localVoxelIndex),
            ReadMomentum(simulation, chunk, Fields.Y, localVoxelIndex),
            ReadMomentum(simulation, chunk, Fields.Z, localVoxelIndex),
            mass);
    }

    /// <summary>
    ///     Calculates the bulk velocity of each voxel of a chunk snapshot.
    /// </summary>
    /// <param name="snapshot">
    ///     A snapshot that has the <see cref="AtmosChunkSnapshotFields.Gases" /> and
    ///     <see cref="AtmosChunkSnapshotFields.SolverArrays" />.
    /// </param>
    /// <param name="config">
    ///     The configuration that supplies the molar masses. With the editable <see cref="AtmosConfig" />, the velocity
    ///     changes when you edit that configuration.
    /// </param>
    /// <param name="velocityX">Receives the x-velocity of each voxel, in metres per second.</param>
    /// <param name="velocityY">Receives the y-velocity of each voxel, in metres per second.</param>
    /// <param name="velocityZ">Receives the z-velocity of each voxel, in metres per second.</param>
    /// <returns>
    ///     <see langword="false" /> when the snapshot was taken without the gas or solver-array fields. The method does
    ///     not write the spans then.
    /// </returns>
    /// <remarks>
    ///     A momentum field the chunk has no storage for counts as zero. The method calculates the mass of each voxel
    ///     as <see cref="GetVelocity(AtmosSimulation, AtmosChunkHandle, ushort)" /> does. The call copies each momentum
    ///     array one time.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">A span is shorter than the snapshot's voxel count.</exception>
    public static bool TryGetVelocity(
        in AtmosChunkSnapshot snapshot, AtmosConfig config,
        [ElementQuantity("velocity")] Span<float> velocityX,
        [ElementQuantity("velocity")] Span<float> velocityY,
        [ElementQuantity("velocity")] Span<float> velocityZ)
    {
        ArgumentNullException.ThrowIfNull(config);
        return TryGetVelocityCore(in snapshot, new DraftMasses(config), velocityX, velocityY, velocityZ);
    }

    /// <summary>
    ///     Calculates the bulk velocity of each voxel of a chunk snapshot, with the molar masses of a captured
    ///     configuration. This overload is for the configuration of a simulation or world, such as
    ///     <see cref="AtmosSimulation.Config" />, which no later edit changes.
    /// </summary>
    /// <inheritdoc cref="TryGetVelocity(in AtmosChunkSnapshot, AtmosConfig, Span{float}, Span{float}, Span{float})" />
    public static bool TryGetVelocity(
        in AtmosChunkSnapshot snapshot, AtmosConfigSnapshot config,
        [ElementQuantity("velocity")] Span<float> velocityX,
        [ElementQuantity("velocity")] Span<float> velocityY,
        [ElementQuantity("velocity")] Span<float> velocityZ)
    {
        ArgumentNullException.ThrowIfNull(config);
        return TryGetVelocityCore(in snapshot, new CapturedMasses(config), velocityX, velocityY, velocityZ);
    }

    private static bool TryGetVelocityCore<TMasses>(
        in AtmosChunkSnapshot snapshot, TMasses masses,
        [ElementQuantity("velocity")] Span<float> velocityX,
        [ElementQuantity("velocity")] Span<float> velocityY,
        [ElementQuantity("velocity")] Span<float> velocityZ)
        where TMasses : struct, IMolarMassSource
    {
        GasSnapshot[]? gases = snapshot.Gases;
        if (!HasVelocityFields(in snapshot) || gases == null)
            return false;

        Span<KilogramPerMole> molarMasses = gases.Length <= 64
            ? stackalloc KilogramPerMole[gases.Length]
            : new KilogramPerMole[gases.Length];

        for (int gas = 0; gas < gases.Length; gas++)
            molarMasses[gas] = masses.GetMolarMass(gases[gas].GasId);

        ComputeVelocity(in snapshot, molarMasses, velocityX, velocityY, velocityZ);
        return true;
    }

    private interface IMolarMassSource
    {
        KilogramPerMole GetMolarMass(int gasId);
    }

    private readonly struct DraftMasses(AtmosConfig config) : IMolarMassSource
    {
        public KilogramPerMole GetMolarMass(int gasId)
        {
            return config.GetMolarMass(gasId);
        }
    }

    private readonly struct CapturedMasses(AtmosConfigSnapshot config) : IMolarMassSource
    {
        public KilogramPerMole GetMolarMass(int gasId)
        {
            return config.GetMolarMass(gasId);
        }
    }

    private static bool HasVelocityFields(in AtmosChunkSnapshot snapshot)
    {
        return snapshot.SolverArrays != null &&
               snapshot.HasFields(AtmosChunkSnapshotFields.Gases | AtmosChunkSnapshotFields.SolverArrays);
    }

    private static void ComputeVelocity(
        in AtmosChunkSnapshot snapshot, ReadOnlySpan<KilogramPerMole> molarMasses,
        [ElementQuantity("velocity")] Span<float> velocityX,
        [ElementQuantity("velocity")] Span<float> velocityY,
        [ElementQuantity("velocity")] Span<float> velocityZ)
    {
        GasSnapshot[] gases = snapshot.Gases;
        int voxelCount = snapshot.Dimensions.X * snapshot.Dimensions.Y * snapshot.Dimensions.Z;
        if (velocityX.Length < voxelCount || velocityY.Length < voxelCount || velocityZ.Length < voxelCount)
            throw new ArgumentException("A destination is shorter than the snapshot's voxel count.");

        KilogramMetrePerSecond[]? momentumX = FindMomentum(snapshot, Fields.X);
        KilogramMetrePerSecond[]? momentumY = FindMomentum(snapshot, Fields.Y);
        KilogramMetrePerSecond[]? momentumZ = FindMomentum(snapshot, Fields.Z);
        for (int voxel = 0; voxel < voxelCount; voxel++)
        {
            Kilogram mass = 0f;
            for (int gas = 0; gas < gases.Length; gas++)
            {
                Mole moles = gases[gas].Moles[voxel];
                if (!(float.IsFinite(moles) && moles > 0f))
                    continue;

                mass += moles * molarMasses[gas];
            }

            KilogramMetrePerSecond x = momentumX != null ? momentumX[voxel] : 0f;
            KilogramMetrePerSecond y = momentumY != null ? momentumY[voxel] : 0f;
            KilogramMetrePerSecond z = momentumZ != null ? momentumZ[voxel] : 0f;
            Vector3 velocity = GetVelocity(x, y, z, mass);
            velocityX[voxel] = velocity.X;
            velocityY[voxel] = velocity.Y;
            velocityZ[voxel] = velocity.Z;
        }
    }

    private static KilogramMetrePerSecond ReadMomentum(
        AtmosSimulation simulation, AtmosChunkHandle chunk, ChunkField<KilogramMetrePerSecond> field,
        ushort localVoxelIndex)
    {
        return simulation.TryGetChunkField(chunk, field, out var values) ? values[localVoxelIndex] : 0f;
    }

    private static KilogramMetrePerSecond[]? FindMomentum(
        in AtmosChunkSnapshot snapshot, ChunkField<KilogramMetrePerSecond> field)
    {
        foreach (AtmosSolverArraySnapshot array in snapshot.SolverArrays)
        {
            if (array.Key == field.Key)
                return array.CopyValues<float>();
        }

        return null;
    }
}
