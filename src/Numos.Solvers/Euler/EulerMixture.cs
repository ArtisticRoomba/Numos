using Numos.CoreSim;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     Primitive description of one voxel's gas mixture, derived from its conserved variables by
///     <see
///         cref="EulerMixture.ToPrimitive(Kilogram, Mole, JoulePerKelvin64, KilogramMetrePerSecond,
///     KilogramMetrePerSecond, KilogramMetrePerSecond, Joule64, CubicMetre, PascalPerMoleKelvin,
///     out EulerCellState)" />
///     .
/// </summary>
/// <remarks>
///     Velocities are along the grid axes. <see cref="EulerFaceState.FromCell(EulerChunkState, int, int)" />
///     selects the normal and the tangential components for one face. In a vacuum cell, all fields are zero. This
///     includes <see cref="InverseMass" />, so a caller must not divide by <see cref="Density" />.
/// </remarks>
internal struct EulerCellState
{
    public KilogramPerCubicMetre Density;
    public MetrePerSecond VelocityX;
    public MetrePerSecond VelocityY;
    public MetrePerSecond VelocityZ;
    public Pascal Pressure;

    /// <summary>
    ///     Total (internal plus kinetic) energy per unit volume, <c>E / V</c>.
    /// </summary>
    public JoulePerCubicMetre EnergyDensity;

    public MetrePerSecond SoundSpeed;
    public PerKilogram InverseMass;
    public Kelvin Temperature;

    /// <summary>
    ///     Fastest wave the cell can emit along any axis, <c>max(|u|, |v|, |w|) + c</c>. The sweep's time-step
    ///     bound is the maximum of this over every cell.
    /// </summary>
    public MetrePerSecond SignalSpeed;
}

/// <summary>
///     What
///     <see
///         cref="EulerMixture.ToPrimitive(Kilogram, Mole, JoulePerKelvin64, KilogramMetrePerSecond,
///     KilogramMetrePerSecond, KilogramMetrePerSecond, Joule64, CubicMetre, PascalPerMoleKelvin,
///     out EulerCellState)" />
///     made of a voxel.
/// </summary>
internal enum EulerCellKind : byte
{
    /// <summary>
    ///     No gas: mass, moles, or heat capacity is not positive. The state is all zeros.
    /// </summary>
    Empty,

    /// <summary>
    ///     A finite primitive state the flux can use.
    /// </summary>
    Gas,

    /// <summary>
    ///     Gas whose primitive state does not fit in <see langword="float" />: the energy density, temperature,
    ///     pressure, or sound speed came out infinite or NaN. The state is all zeros, so the voxel transports like a
    ///     vacuum. Its conserved variables are left to the caller.
    /// </summary>
    NonFinite
}

/// <summary>
///     Converts a voxel's conserved mixture variables (mass, moles, heat capacity, momentum, total energy) into the
///     primitive state the HLLC flux works with, and back from temperature to total energy.
/// </summary>
/// <remarks>
///     <para>
///         The mixture is an ideal gas with constant per-species heat capacities, so its internal energy is
///         <c>U = C·T</c> with <c>C = Σ n_k·Cv_k</c>, its pressure is <c>p = N·R·T / V</c>, and its adiabatic index is
///         <c>γ = Cp / Cv = (C + N·R) / C</c>. The sound speed follows from <c>c² = γ·p / ρ</c>.
///         Substituting <c>pV = NRT</c> and <c>ρ = m / V</c> gives <c>c² = γ·N·R·T / m</c>, the form used here because it
///         reuses the
///         <c>1/m</c> already computed for the velocities and never needs the volume.
///     </para>
///     <para>
///         For scale, air at 293 K (Cv = 5R/2 per mole, M = 0.02897 kg/mol) has γ = 1.4 and c ≈ 343 m/s.
///     </para>
///     <para>
///         The heat capacity, the kinetic energy, and the internal-energy subtraction are double. Total energy
///         is dominated by <c>C·T</c> (about 250 kJ for a cubic metre of room air, against 60 J of kinetic
///         energy at 10 m/s), so a float subtraction would lose the thermal part's low bits every tick. <c>C</c>
///         itself is a sum of <c>n·Cv</c> products that a host heat capacity near the float maximum would push
///         out of float range while the temperature it implies is ordinary. Everything else is scalar float with
///         only multiplies, adds, divides, <see cref="MathF.Sqrt" />, and min/max, so results are reproducible
///         across platforms.
///     </para>
/// </remarks>
internal static class EulerMixture
{
    /// <summary>
    ///     Derives the primitive state of a voxel from its conserved variables.
    /// </summary>
    /// <param name="mass">The total gas mass in the voxel.</param>
    /// <param name="moles">The total moles in the voxel.</param>
    /// <param name="heatCapacity">The total heat capacity at constant volume, <c>Σ n_k·Cv_k</c>.</param>
    /// <param name="momentumX">Momentum along X.</param>
    /// <param name="momentumY">Momentum along Y.</param>
    /// <param name="momentumZ">Momentum along Z.</param>
    /// <param name="totalEnergy">The internal energy plus the kinetic energy.</param>
    /// <param name="volume">
    ///     The gas volume of the voxel, which occupied volume makes smaller than the voxel volume.
    /// </param>
    /// <param name="pressurePerMoleKelvin">
    ///     <c>R / V</c> for this voxel. This method multiplies in the same order as
    ///     <see cref="VoxelPressure.Calculate(TransportConfig, Mole, Kelvin, PascalPerMoleKelvin)" />. The results have
    ///     the same bits for the same operands. The temperature from the energy can be different from the stored
    ///     temperature.
    /// </param>
    /// <param name="state">
    ///     The primitive state, or all zeros unless the result is <see cref="EulerCellKind.Gas" />.
    /// </param>
    /// <returns>
    ///     <see cref="EulerCellKind.Empty" /> when the voxel holds no gas (<paramref name="mass" />,
    ///     <paramref name="moles" />, or <paramref name="heatCapacity" /> is not positive),
    ///     <see cref="EulerCellKind.NonFinite" /> when it holds gas but its primitive state is out of the float range.
    ///     The caller must set the momentum of the voxel to zero in the two cases. This method does not do it.
    /// </returns>
    /// <remarks>
    ///     Before the method divides by the heat capacity, it sets a negative internal energy to zero. Thus, if a
    ///     rounding error makes the kinetic energy of a voxel more than its total energy, the voxel gets 0 K and zero
    ///     pressure, not a negative temperature.
    /// </remarks>
    internal static EulerCellKind ToPrimitive(
        Kilogram mass, Mole moles, JoulePerKelvin64 heatCapacity,
        KilogramMetrePerSecond momentumX, KilogramMetrePerSecond momentumY, KilogramMetrePerSecond momentumZ,
        Joule64 totalEnergy, CubicMetre volume, PascalPerMoleKelvin pressurePerMoleKelvin,
        out EulerCellState state)
    {
        if (mass <= 0f || moles <= 0f || heatCapacity <= 0d)
        {
            state = default;
            return EulerCellKind.Empty;
        }

        PerKilogram inverseMass = 1f / mass;
        MetrePerSecond velocityX = momentumX * inverseMass;
        MetrePerSecond velocityY = momentumY * inverseMass;
        MetrePerSecond velocityZ = momentumZ * inverseMass;

        Joule64 kineticEnergy = KineticEnergy(momentumX, momentumY, momentumZ, velocityX, velocityY, velocityZ);
        Joule64 internalEnergy = Math.Max(0d, totalEnergy - kineticEnergy);
        Kelvin temperature = (float)(internalEnergy / heatCapacity);

        Pascal pressure = moles * temperature * pressurePerMoleKelvin;

        // N·R is the Cp − Cv gap of the whole mixture, so γ = (C + NR)/C, and c² = γ·NRT/m = γ·pV/m = γ·p/ρ.
        JoulePerKelvin molarGasTerm = moles * AtmosPhysicalConstants.MolarGasConstant;
        Scalar gamma = (float)((heatCapacity + molarGasTerm) / heatCapacity);
        MetrePerSecond soundSpeed = MathF.Sqrt(gamma * molarGasTerm * temperature * inverseMass);
        JoulePerCubicMetre energyDensity = (float)(totalEnergy / volume);

        // The energy density is the usual casualty: C·T/V overflows float long before C does, and a single
        // infinity in a face state turns the whole pencil to NaN within a sweep.
        if (!float.IsFinite(temperature) ||
            !float.IsFinite(pressure) ||
            !float.IsFinite(soundSpeed) ||
            !float.IsFinite(energyDensity) ||
            !float.IsFinite(inverseMass))
        {
            state = default;
            return EulerCellKind.NonFinite;
        }

        state.Density = mass / volume;
        state.VelocityX = velocityX;
        state.VelocityY = velocityY;
        state.VelocityZ = velocityZ;
        state.Pressure = pressure;
        state.EnergyDensity = energyDensity;
        state.SoundSpeed = soundSpeed;
        state.InverseMass = inverseMass;
        state.Temperature = temperature;
        state.SignalSpeed =
            MathF.Max(MathF.Max(MathF.Abs(velocityX), MathF.Abs(velocityY)), MathF.Abs(velocityZ)) + soundSpeed;

        return EulerCellKind.Gas;
    }

    /// <summary>
    ///     Same as the other overload, computing <c>R / V</c> from <paramref name="volume" />. Inside a sweep, use
    ///     the overload that takes the config snapshot's precomputed coefficient.
    /// </summary>
    internal static EulerCellKind ToPrimitive(
        Kilogram mass, Mole moles, JoulePerKelvin64 heatCapacity,
        KilogramMetrePerSecond momentumX, KilogramMetrePerSecond momentumY, KilogramMetrePerSecond momentumZ,
        Joule64 totalEnergy, CubicMetre volume,
        out EulerCellState state)
    {
        PascalPerMoleKelvin pressurePerMoleKelvin = AtmosPhysicalConstants.MolarGasConstant / volume;
        return ToPrimitive(
            mass,
            moles,
            heatCapacity,
            momentumX,
            momentumY,
            momentumZ,
            totalEnergy,
            volume,
            pressurePerMoleKelvin,
            out state);
    }

    /// <summary>
    ///     Total energy <c>E = C·T + K</c> of a voxel from its temperature and momentum, the inverse of the
    ///     temperature computed by
    ///     <see
    ///         cref="ToPrimitive(Kilogram, Mole, JoulePerKelvin64, KilogramMetrePerSecond, KilogramMetrePerSecond,
    ///     KilogramMetrePerSecond, Joule64, CubicMetre, PascalPerMoleKelvin, out EulerCellState)" />
    ///     .
    /// </summary>
    /// <remarks>
    ///     The kinetic energy is formed from the same <c>1/m</c> and the same operand order as the forward
    ///     conversion, so <c>E − K</c> there recovers <c>C·T</c> to double precision and the temperature round-trips
    ///     to within a float ulp. A massless voxel is assumed to carry no momentum and contributes only <c>C·T</c>.
    /// </remarks>
    internal static Joule64 TotalEnergy(
        JoulePerKelvin64 heatCapacity, Kelvin temperature, Kilogram mass,
        KilogramMetrePerSecond momentumX, KilogramMetrePerSecond momentumY, KilogramMetrePerSecond momentumZ)
    {
        Joule64 internalEnergy = heatCapacity * temperature;
        return mass <= 0f
            ? internalEnergy
            : internalEnergy + KineticEnergy(mass, momentumX, momentumY, momentumZ);
    }

    /// <summary>
    ///     Kinetic energy of a voxel of mass <paramref name="mass" /> with the given momentum, formed from the same
    ///     <c>1/m</c> and operand order as the forward conversion so that <c>E − K</c> recovers <c>C·T</c> exactly
    ///     as <see cref="TotalEnergy" /> built it. <paramref name="mass" /> must be positive.
    /// </summary>
    internal static Joule64 KineticEnergy(
        Kilogram mass,
        KilogramMetrePerSecond momentumX, KilogramMetrePerSecond momentumY, KilogramMetrePerSecond momentumZ)
    {
        PerKilogram inverseMass = 1f / mass;
        return KineticEnergy(
            momentumX,
            momentumY,
            momentumZ,
            momentumX * inverseMass,
            momentumY * inverseMass,
            momentumZ * inverseMass);
    }

    /// <summary>
    ///     Whether the momentum floor brings a voxel to rest: it holds only trace gas, or it moves slower than
    ///     <paramref name="velocityFloor" />. A floor of zero or less turns the speed test off.
    /// </summary>
    /// <remarks>
    ///     The speed test compares the squared speed, formed from the same <c>1/m</c> as
    ///     <see cref="KineticEnergy(Kilogram, KilogramMetrePerSecond, KilogramMetrePerSecond, KilogramMetrePerSecond)" />.
    ///     It skips the square root.
    /// </remarks>
    internal static bool ShouldStop(
        Kilogram mass, Mole totalMoles,
        KilogramMetrePerSecond momentumX, KilogramMetrePerSecond momentumY, KilogramMetrePerSecond momentumZ,
        MetrePerSecond velocityFloor)
    {
        if (EulerChunkWorkspace.IsTrace(mass, totalMoles))
            return true;

        if (velocityFloor > 0f)
        {
            PerKilogram inverseMass = 1f / mass;
            MetrePerSecond velocityX = momentumX * inverseMass;
            MetrePerSecond velocityY = momentumY * inverseMass;
            MetrePerSecond velocityZ = momentumZ * inverseMass;
            return velocityX * velocityX + velocityY * velocityY + velocityZ * velocityZ <
                   velocityFloor * velocityFloor;
        }

        return false;
    }

    /// <summary>
    ///     The speed <c>|P|/m</c> of a voxel, formed from the same <c>1/m</c> as <see cref="ShouldStop" />.
    /// </summary>
    internal static MetrePerSecond Speed(
        Kilogram mass,
        KilogramMetrePerSecond momentumX, KilogramMetrePerSecond momentumY, KilogramMetrePerSecond momentumZ)
    {
        PerKilogram inverseMass = 1f / mass;
        MetrePerSecond velocityX = momentumX * inverseMass;
        MetrePerSecond velocityY = momentumY * inverseMass;
        MetrePerSecond velocityZ = momentumZ * inverseMass;
        return MathF.Sqrt(velocityX * velocityX + velocityY * velocityY + velocityZ * velocityZ);
    }

    /// <summary>
    ///     Kinetic energy <c>½·(Px·u + Py·v + Pz·w)</c>, with the velocities already divided out of the momentum.
    ///     Written as momentum times velocity rather than <c>|P|²/(2m)</c> so it costs no second divide, and summed
    ///     in double so the subtraction from the total energy does not lose the thermal part.
    /// </summary>
    private static Joule64 KineticEnergy(
        KilogramMetrePerSecond momentumX, KilogramMetrePerSecond momentumY, KilogramMetrePerSecond momentumZ,
        MetrePerSecond velocityX, MetrePerSecond velocityY, MetrePerSecond velocityZ)
    {
        return 0.5d * ((double)momentumX * velocityX + (double)momentumY * velocityY + (double)momentumZ * velocityZ);
    }
}