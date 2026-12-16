using System.Numerics;
using System.Runtime.CompilerServices;
using Numos.CoreSim;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     The arrays and constants of the cell update of one bundle, for <see cref="EulerCellKernel" />.
/// </summary>
/// <remarks>
///     <see cref="EulerSweep" /> fills the struct once per bundle. The vector update and the scalar update both
///     read it.
/// </remarks>
internal readonly struct EulerCellRun
{
    public EulerCellRun(
        int axis, Second timeStep, MetrePerSecond maxVelocity, CubicMetre volume,
        PascalPerMoleKelvin pressurePerMoleKelvin, CubicMetre[]? gasVolumes,
        PascalPerMoleKelvin[]? voxelPressurePerMoleKelvin,
        KilogramMetrePerSecond[] readNormal, KilogramMetrePerSecond[] readTangential1,
        KilogramMetrePerSecond[] readTangential2, Joule64[] readEnergy,
        KilogramMetrePerSecond[] writeNormal, KilogramMetrePerSecond[] writeTangential1,
        KilogramMetrePerSecond[] writeTangential2, Joule64[] writeEnergy,
        Kilogram[] writeMass, Mole[] writeTotalMoles, JoulePerKelvin64[] writeHeatCapacity, EulerChunkState cells,
        Newton[] faceNormal, Newton[] faceNormalUpper, Newton[] faceTangential1, Newton[] faceTangential2,
        Watt[] faceEnergy, Kilogram[] mass, Mole[] totalMoles, JoulePerKelvin64[] heatCapacity, bool[] nonFiniteSpecies)
    {
        Axis = axis;
        TimeStep = timeStep;
        MaxVelocity = maxVelocity;
        Volume = volume;
        PressurePerMoleKelvin = pressurePerMoleKelvin;
        GasVolumes = gasVolumes;
        VoxelPressurePerMoleKelvin = voxelPressurePerMoleKelvin;
        ReadNormal = readNormal;
        ReadTangential1 = readTangential1;
        ReadTangential2 = readTangential2;
        ReadEnergy = readEnergy;
        WriteNormal = writeNormal;
        WriteTangential1 = writeTangential1;
        WriteTangential2 = writeTangential2;
        WriteEnergy = writeEnergy;
        WriteMass = writeMass;
        WriteTotalMoles = writeTotalMoles;
        WriteHeatCapacity = writeHeatCapacity;
        Cells = cells;
        FaceNormal = faceNormal;
        FaceNormalUpper = faceNormalUpper;
        FaceTangential1 = faceTangential1;
        FaceTangential2 = faceTangential2;
        FaceEnergy = faceEnergy;
        Mass = mass;
        TotalMoles = totalMoles;
        HeatCapacity = heatCapacity;
        NonFiniteSpecies = nonFiniteSpecies;
    }

    public readonly int Axis;
    public readonly Second TimeStep;
    public readonly MetrePerSecond MaxVelocity;
    public readonly CubicMetre Volume;
    public readonly PascalPerMoleKelvin PressurePerMoleKelvin;

    /// <summary>
    ///     The gas volume of each voxel, from <see cref="EulerChunkWorkspace.GasVolumes" />, or
    ///     <see langword="null" /> when every voxel has <see cref="Volume" />.
    /// </summary>
    public readonly CubicMetre[]? GasVolumes;

    /// <summary>
    ///     <c>R / V_i</c> of each voxel, set exactly when <see cref="GasVolumes" /> is.
    /// </summary>
    public readonly PascalPerMoleKelvin[]? VoxelPressurePerMoleKelvin;

    /// <summary>
    ///     Read-buffer momentum along the sweep axis and along the two axes after it in cyclic order.
    /// </summary>
    public readonly KilogramMetrePerSecond[] ReadNormal;
    public readonly KilogramMetrePerSecond[] ReadTangential1;
    public readonly KilogramMetrePerSecond[] ReadTangential2;
    public readonly Joule64[] ReadEnergy;

    /// <summary>
    ///     Write-buffer momentum arrays, picked the same way as the read ones.
    /// </summary>
    public readonly KilogramMetrePerSecond[] WriteNormal;
    public readonly KilogramMetrePerSecond[] WriteTangential1;
    public readonly KilogramMetrePerSecond[] WriteTangential2;
    public readonly Joule64[] WriteEnergy;
    public readonly Kilogram[] WriteMass;
    public readonly Mole[] WriteTotalMoles;
    public readonly JoulePerKelvin64[] WriteHeatCapacity;
    public readonly EulerChunkState Cells;

    /// <summary>
    ///     The normal momentum rate of each face, as the lower cell of the face gets it.
    /// </summary>
    public readonly Newton[] FaceNormal;

    /// <summary>
    ///     The normal momentum rate of each face, as the upper cell of the face gets it.
    /// </summary>
    /// <remarks>
    ///     It is the same array as <see cref="FaceNormal" /> unless
    ///     <see cref="EulerSweep.RunPencils(EulerChunkWorkspace, int, int, int, Second, SquareMetre, TransportConfig)" />
    ///     gives the chunk a policy other than <see cref="Transport.OpenFaces" />. In that chunk, a face that is not
    ///     fully open gives each side its own wall and cell pressure, so the two sides of one face get different rates.
    /// </remarks>
    public readonly Newton[] FaceNormalUpper;

    public readonly Newton[] FaceTangential1;
    public readonly Newton[] FaceTangential2;
    public readonly Watt[] FaceEnergy;
    public readonly Kilogram[] Mass;
    public readonly Mole[] TotalMoles;
    public readonly JoulePerKelvin64[] HeatCapacity;
    public readonly bool[] NonFiniteSpecies;
}

/// <summary>
///     The primitive state of one vector of cells, from the vector <c>EulerCellKernel.ToPrimitive</c>. Each lane holds
///     what <see cref="EulerMixture.ToPrimitive(Kilogram, Mole, JoulePerKelvin64, KilogramMetrePerSecond,
///     KilogramMetrePerSecond, KilogramMetrePerSecond, Joule64, CubicMetre, PascalPerMoleKelvin,
///     out EulerCellState)" /> computes for that cell before it checks the result.
/// </summary>
/// <remarks>
///     The fields are not masked. A lane outside <see cref="Gas" /> holds whatever the arithmetic gave, so the
///     caller masks every field before it stores it.
/// </remarks>
internal struct EulerPrimitiveLanes
{
    public Vector<KilogramPerCubicMetre> Density;
    public Vector<MetrePerSecond> VelocityX;
    public Vector<MetrePerSecond> VelocityY;
    public Vector<MetrePerSecond> VelocityZ;
    public Vector<Pascal> Pressure;
    public Vector<JoulePerCubicMetre> EnergyDensity;
    public Vector<MetrePerSecond> SoundSpeed;
    public Vector<PerKilogram> InverseMass;
    public Vector<MetrePerSecond> SignalSpeed;

    /// <summary>
    ///     All bits set in the lanes the scalar conversion returns <see cref="EulerCellKind.Gas" /> for.
    /// </summary>
    public Vector<int> Gas;

    /// <summary>
    ///     All bits set in the lanes the scalar conversion returns <see cref="EulerCellKind.NonFinite" /> for.
    /// </summary>
    public Vector<int> NonFinite;

    /// <summary>
    ///     Writes the cell fields of the lanes to <paramref name="cells" /> at <paramref name="voxel" />, each ANDed
    ///     with <paramref name="keep" />, so a lane with no bits in <paramref name="keep" /> is written as the
    ///     vacuum.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void Store(EulerChunkState cells, int voxel, Vector<float> keep)
    {
        Vector.BitwiseAnd(Density, keep).CopyTo(cells.CellDensity, voxel);
        Vector.BitwiseAnd(VelocityX, keep).CopyTo(cells.CellVelocityX, voxel);
        Vector.BitwiseAnd(VelocityY, keep).CopyTo(cells.CellVelocityY, voxel);
        Vector.BitwiseAnd(VelocityZ, keep).CopyTo(cells.CellVelocityZ, voxel);
        Vector.BitwiseAnd(Pressure, keep).CopyTo(cells.CellPressure, voxel);
        Vector.BitwiseAnd(EnergyDensity, keep).CopyTo(cells.CellEnergyDensity, voxel);
        Vector.BitwiseAnd(SoundSpeed, keep).CopyTo(cells.CellSoundSpeed, voxel);
        Vector.BitwiseAnd(InverseMass, keep).CopyTo(cells.CellInverseMass, voxel);
    }
}

/// <summary>
///     The cell update of <see cref="EulerSweep" />: a vector version for runs of air cells and the scalar update
///     for the other cells.
/// </summary>
/// <remarks>
///     <para>
///         Each lane does what <see cref="UpdateCell" /> and <see cref="EulerMixture.ToPrimitive(Kilogram, Mole,
///         JoulePerKelvin64, KilogramMetrePerSecond, KilogramMetrePerSecond, KilogramMetrePerSecond, Joule64,
///         CubicMetre, PascalPerMoleKelvin, out EulerCellState)" /> do for one cell, with the same IEEE operations
///         on the same operands in the same order. The energy path runs in double on half vectors, widened and
///         narrowed with the same rounding as the scalar casts. Square roots are correctly rounded, so a vector
///         square root gives the scalar bits. The kernel uses no fused multiply-add and no reciprocal.
///     </para>
///     <para>
///         Every branch of the scalar code becomes a mask: trace cells, empty cells, cells that do not fit in float,
///         and cells over the speed limit. The kernel writes the same arrays as the scalar update. Each primitive
///         field of the cells goes to its own array with one vector store.
///     </para>
/// </remarks>
internal static class EulerCellKernel
{
    /// <summary>
    ///     Whether the kernel runs on vector hardware. Tests clear it to compare against the scalar update.
    /// </summary>
    internal static bool Enabled = Vector.IsHardwareAccelerated &&
                                   Vector<float>.Count >= 4 &&
                                   Vector<double>.Count * 2 == Vector<float>.Count;
    internal static int Width => Vector<float>.Count;

    /// <summary>
    ///     Updates the air cells <c>[0, count)</c> of a run, one vector at a time.
    /// </summary>
    /// <param name="run">The bundle's arrays and constants.</param>
    /// <param name="firstVoxel">Voxel index of the first cell. The cells are contiguous in voxel memory.</param>
    /// <param name="firstCell">Scratch index of the first cell.</param>
    /// <param name="behind">Scratch index of the face behind the first cell. Face distance between cells is one.</param>
    /// <param name="ahead">Scratch index of the face ahead of the first cell.</param>
    /// <param name="count">Number of cells, at least <see cref="Width" />. Every cell must be air.</param>
    /// <param name="clampedVelocity">The pencil's count of clamped velocities.</param>
    /// <param name="nonFiniteCells">The pencil's count of non-finite cells.</param>
    /// <param name="maxSignalSpeed">Raised to the fastest signal speed of the cells written.</param>
    /// <remarks>
    ///     When <paramref name="count" /> is not a whole number of vectors, the last vector ends at the last cell and
    ///     overlaps the vector before it. The update reads only the read buffer, the face arrays and the species
    ///     sums, so a cell done twice gets the same bits twice. The counters count each cell once.
    /// </remarks>
    internal static void UpdateRun(
        in EulerCellRun run, int firstVoxel, int firstCell, int behind, int ahead, int count,
        ref int clampedVelocity, ref int nonFiniteCells, ref MetrePerSecond maxSignalSpeed)
    {
        int width = Vector<float>.Count;
        int halfWidth = Vector<double>.Count;
        EulerChunkState cells = run.Cells;
        Span<MetrePerSecond> signal = stackalloc MetrePerSecond[width];
        Span<int> flags = stackalloc int[width];
        for (int done = 0; done < count; done += width)
        {
            // A last partial vector moves back to end at the last cell. Its lanes before firstNewLane are done.
            int start = Math.Min(done, count - width);
            int firstNewLane = done - start;
            int voxel = firstVoxel + start;
            int cell = firstCell + start;
            int back = behind + start;
            int front = ahead + start;

            Vector<Second> timeStep = new Vector<float>(run.TimeStep);
            Vector<KilogramMetrePerSecond> normal = new Vector<float>(run.ReadNormal, voxel) -
                                                    timeStep *
                                                    (new Vector<float>(run.FaceNormal, front) -
                                                     new Vector<float>(run.FaceNormalUpper, back));

            Vector<KilogramMetrePerSecond> tangential1 = new Vector<float>(run.ReadTangential1, voxel) -
                                                         timeStep *
                                                         (new Vector<float>(run.FaceTangential1, front) -
                                                          new Vector<float>(run.FaceTangential1, back));

            Vector<KilogramMetrePerSecond> tangential2 = new Vector<float>(run.ReadTangential2, voxel) -
                                                         timeStep *
                                                         (new Vector<float>(run.FaceTangential2, front) -
                                                          new Vector<float>(run.FaceTangential2, back));

            // Energy difference in double: (double)ahead - behind, scaled by (double)timeStep.
            Vector.Widen(new Vector<float>(run.FaceEnergy, front), out Vector<Watt64> frontLow, out Vector<Watt64> frontHigh);
            Vector.Widen(new Vector<float>(run.FaceEnergy, back), out Vector<Watt64> backLow, out Vector<Watt64> backHigh);
            Vector<Second64> timeStepDouble = new Vector<double>(run.TimeStep);
            Vector<Joule64> energyLow = new Vector<double>(run.ReadEnergy, voxel) -
                                        timeStepDouble * (frontLow - backLow);

            Vector<Joule64> energyHigh = new Vector<double>(run.ReadEnergy, voxel + halfWidth) -
                                         timeStepDouble * (frontHigh - backHigh);

            energyLow.CopyTo(run.WriteEnergy, voxel);
            energyHigh.CopyTo(run.WriteEnergy, voxel + halfWidth);

            Vector<Kilogram> mass = new Vector<float>(run.Mass, cell);
            Vector<Mole> moles = new Vector<float>(run.TotalMoles, cell);
            Vector<JoulePerKelvin64> heatLow = new Vector<double>(run.HeatCapacity, cell);
            Vector<JoulePerKelvin64> heatHigh = new Vector<double>(run.HeatCapacity, cell + halfWidth);
            mass.CopyTo(run.WriteMass, voxel);
            moles.CopyTo(run.WriteTotalMoles, voxel);
            heatLow.CopyTo(run.WriteHeatCapacity, voxel);
            heatHigh.CopyTo(run.WriteHeatCapacity, voxel + halfWidth);

            Vector<float> zero = Vector<float>.Zero;
            Vector<int> trace = Vector.LessThanOrEqual(mass, zero) |
                                Vector.LessThan(moles, new Vector<float>(TransportSchedule.MinimumTrackedMoles));

            Vector<KilogramMetrePerSecond> momentumX;
            Vector<KilogramMetrePerSecond> momentumY;
            Vector<KilogramMetrePerSecond> momentumZ;
            switch (run.Axis)
            {
                case 0:
                    momentumX = normal;
                    momentumY = tangential1;
                    momentumZ = tangential2;
                    break;
                case 1:
                    momentumY = normal;
                    momentumZ = tangential1;
                    momentumX = tangential2;
                    break;
                default:
                    momentumZ = normal;
                    momentumX = tangential1;
                    momentumY = tangential2;
                    break;
            }

            Vector<PerKilogram> inverseMass = Vector<float>.One / mass;
            Vector<MetrePerSecond> velocityX = momentumX * inverseMass;
            Vector<MetrePerSecond> velocityY = momentumY * inverseMass;
            Vector<MetrePerSecond> velocityZ = momentumZ * inverseMass;
            Vector<Scalar> speedRatio =
                (velocityX * velocityX + velocityY * velocityY + velocityZ * velocityZ) /
                new Vector<float>(run.MaxVelocity * run.MaxVelocity);

            Vector<int> clamp = Vector.AndNot(Vector.GreaterThan(speedRatio, Vector<float>.One), trace);
            Vector<Scalar> scale = Vector<float>.One / Vector.SquareRoot(speedRatio);
            momentumX = Vector.ConditionalSelect(clamp, momentumX * scale, momentumX);
            momentumY = Vector.ConditionalSelect(clamp, momentumY * scale, momentumY);
            momentumZ = Vector.ConditionalSelect(clamp, momentumZ * scale, momentumZ);

            EulerPrimitiveLanes primitive;
            if (run.GasVolumes == null)
            {
                ToPrimitive(
                    mass,
                    inverseMass,
                    moles,
                    heatLow,
                    heatHigh,
                    momentumX,
                    momentumY,
                    momentumZ,
                    energyLow,
                    energyHigh,
                    run.Volume,
                    run.PressurePerMoleKelvin,
                    out primitive);
            }
            else
            {
                ToPrimitive(
                    mass,
                    inverseMass,
                    moles,
                    heatLow,
                    heatHigh,
                    momentumX,
                    momentumY,
                    momentumZ,
                    energyLow,
                    energyHigh,
                    new Vector<float>(run.GasVolumes, voxel),
                    new Vector<float>(run.VoxelPressurePerMoleKelvin!, voxel),
                    out primitive);
            }

            Vector<int> gas = Vector.AndNot(primitive.Gas, trace);
            Vector<int> notFinite = Vector.AndNot(primitive.NonFinite, trace);
            Vector<float> gasBits = Vector.AsVectorSingle(gas);

            Vector.BitwiseAnd(momentumX, gasBits).CopyTo(PickMomentum(run, 0), voxel);
            Vector.BitwiseAnd(momentumY, gasBits).CopyTo(PickMomentum(run, 1), voxel);
            Vector.BitwiseAnd(momentumZ, gasBits).CopyTo(PickMomentum(run, 2), voxel);

            primitive.Store(cells, voxel, gasBits);
            Vector.BitwiseAnd(primitive.SignalSpeed, gasBits).CopyTo(signal);
            ((clamp & Vector<int>.One) | (notFinite & new Vector<int>(2))).CopyTo(flags);

            for (int lane = firstNewLane; lane < width; lane++)
            {
                maxSignalSpeed = MathF.Max(maxSignalSpeed, signal[lane]);

                bool speciesFault = run.NonFiniteSpecies[cell + lane];
                if (speciesFault)
                    nonFiniteCells++;

                if ((flags[lane] & 1) != 0)
                    clampedVelocity++;

                if ((flags[lane] & 2) != 0 && !speciesFault)
                    nonFiniteCells++;
            }
        }
    }

    /// <summary>
    ///     The vector twin of <see cref="EulerMixture.ToPrimitive(Kilogram, Mole, JoulePerKelvin64,
    ///     KilogramMetrePerSecond, KilogramMetrePerSecond, KilogramMetrePerSecond, Joule64, CubicMetre,
    ///     PascalPerMoleKelvin, out EulerCellState)" />, one cell per lane with the same bits.
    /// </summary>
    /// <param name="mass">Total gas mass per lane.</param>
    /// <param name="inverseMass">
    ///     <c>1 / mass</c>, computed by the caller as <c>Vector&lt;float&gt;.One / mass</c>. It is a parameter so a
    ///     caller that already needed it does not divide twice.
    /// </param>
    /// <param name="moles">Total moles per lane.</param>
    /// <param name="heatLow">Heat capacity of the lower half of the lanes.</param>
    /// <param name="heatHigh">Heat capacity of the upper half of the lanes.</param>
    /// <param name="momentumX">Momentum along X.</param>
    /// <param name="momentumY">Momentum along Y.</param>
    /// <param name="momentumZ">Momentum along Z.</param>
    /// <param name="energyLow">Total energy of the lower half of the lanes.</param>
    /// <param name="energyHigh">Total energy of the upper half of the lanes.</param>
    /// <param name="volume">The gas volume of every lane.</param>
    /// <param name="pressurePerMoleKelvin"><c>R / V</c>, as for the scalar conversion.</param>
    /// <param name="lanes">The unmasked primitive state and the kind of each lane.</param>
    /// <remarks>
    ///     A lane in neither <see cref="EulerPrimitiveLanes.Gas" /> nor <see cref="EulerPrimitiveLanes.NonFinite" />
    ///     is <see cref="EulerCellKind.Empty" />. Trace cells are the caller's business, as in the scalar code.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ToPrimitive(
        Vector<Kilogram> mass, Vector<PerKilogram> inverseMass, Vector<Mole> moles,
        Vector<JoulePerKelvin64> heatLow, Vector<JoulePerKelvin64> heatHigh,
        Vector<KilogramMetrePerSecond> momentumX, Vector<KilogramMetrePerSecond> momentumY,
        Vector<KilogramMetrePerSecond> momentumZ, Vector<Joule64> energyLow, Vector<Joule64> energyHigh,
        CubicMetre volume, PascalPerMoleKelvin pressurePerMoleKelvin, out EulerPrimitiveLanes lanes)
    {
        Vector<CubicMetre64> volumeDouble = new Vector<double>(volume);
        ToPrimitive(
            mass,
            inverseMass,
            moles,
            heatLow,
            heatHigh,
            momentumX,
            momentumY,
            momentumZ,
            energyLow,
            energyHigh,
            new Vector<float>(volume),
            volumeDouble,
            volumeDouble,
            new Vector<float>(pressurePerMoleKelvin),
            out lanes);
    }

    /// <summary>
    ///     The form of the vector conversion with a gas volume and an <c>R / V_i</c> for each lane.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ToPrimitive(
        Vector<Kilogram> mass, Vector<PerKilogram> inverseMass, Vector<Mole> moles,
        Vector<JoulePerKelvin64> heatLow, Vector<JoulePerKelvin64> heatHigh,
        Vector<KilogramMetrePerSecond> momentumX, Vector<KilogramMetrePerSecond> momentumY,
        Vector<KilogramMetrePerSecond> momentumZ, Vector<Joule64> energyLow, Vector<Joule64> energyHigh,
        Vector<CubicMetre> volume, Vector<PascalPerMoleKelvin> pressurePerMoleKelvin, out EulerPrimitiveLanes lanes)
    {
        Vector.Widen(volume, out Vector<CubicMetre64> volumeLow, out Vector<CubicMetre64> volumeHigh);
        ToPrimitive(
            mass,
            inverseMass,
            moles,
            heatLow,
            heatHigh,
            momentumX,
            momentumY,
            momentumZ,
            energyLow,
            energyHigh,
            volume,
            volumeLow,
            volumeHigh,
            pressurePerMoleKelvin,
            out lanes);
    }

    // The energy density divides by the volume in double. A float widens to double exactly, so a broadcast double
    // and a widened float lane give the same bits.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ToPrimitive(
        Vector<Kilogram> mass, Vector<PerKilogram> inverseMass, Vector<Mole> moles,
        Vector<JoulePerKelvin64> heatLow, Vector<JoulePerKelvin64> heatHigh,
        Vector<KilogramMetrePerSecond> momentumX, Vector<KilogramMetrePerSecond> momentumY,
        Vector<KilogramMetrePerSecond> momentumZ, Vector<Joule64> energyLow, Vector<Joule64> energyHigh,
        Vector<CubicMetre> volume, Vector<CubicMetre64> volumeLow, Vector<CubicMetre64> volumeHigh,
        Vector<PascalPerMoleKelvin> pressurePerMoleKelvin, out EulerPrimitiveLanes lanes)
    {
        Vector<float> zero = Vector<float>.Zero;
        Vector<int> empty = Vector.LessThanOrEqual(mass, zero) |
                            Vector.LessThanOrEqual(moles, zero) |
                            Vector.Narrow(
                                Vector.LessThanOrEqual(heatLow, Vector<double>.Zero),
                                Vector.LessThanOrEqual(heatHigh, Vector<double>.Zero));

        Vector<MetrePerSecond> velocityX = momentumX * inverseMass;
        Vector<MetrePerSecond> velocityY = momentumY * inverseMass;
        Vector<MetrePerSecond> velocityZ = momentumZ * inverseMass;

        Vector.Widen(momentumX, out Vector<KilogramMetrePerSecond64> pxLow, out Vector<KilogramMetrePerSecond64> pxHigh);
        Vector.Widen(momentumY, out Vector<KilogramMetrePerSecond64> pyLow, out Vector<KilogramMetrePerSecond64> pyHigh);
        Vector.Widen(momentumZ, out Vector<KilogramMetrePerSecond64> pzLow, out Vector<KilogramMetrePerSecond64> pzHigh);
        Vector.Widen(velocityX, out Vector<MetrePerSecond64> vxLow, out Vector<MetrePerSecond64> vxHigh);
        Vector.Widen(velocityY, out Vector<MetrePerSecond64> vyLow, out Vector<MetrePerSecond64> vyHigh);
        Vector.Widen(velocityZ, out Vector<MetrePerSecond64> vzLow, out Vector<MetrePerSecond64> vzHigh);
        Vector<Scalar64> half = new Vector<double>(0.5d);
        Vector<Joule64> kineticLow = half * (pxLow * vxLow + pyLow * vyLow + pzLow * vzLow);
        Vector<Joule64> kineticHigh = half * (pxHigh * vxHigh + pyHigh * vyHigh + pzHigh * vzHigh);
        Vector<Joule64> internalLow = Vector.Max(Vector<double>.Zero, energyLow - kineticLow);
        Vector<Joule64> internalHigh = Vector.Max(Vector<double>.Zero, energyHigh - kineticHigh);
        Vector<Kelvin> temperature = Vector.Narrow(internalLow / heatLow, internalHigh / heatHigh);

        Vector<Pascal> pressure = moles * temperature * pressurePerMoleKelvin;
        Vector<JoulePerKelvin> molarGasTerm = moles * new Vector<float>(AtmosPhysicalConstants.MolarGasConstant);
        Vector.Widen(molarGasTerm, out Vector<JoulePerKelvin64> gasLow, out Vector<JoulePerKelvin64> gasHigh);
        Vector<Scalar> gamma = Vector.Narrow((heatLow + gasLow) / heatLow, (heatHigh + gasHigh) / heatHigh);
        Vector<MetrePerSecond> soundSpeed = Vector.SquareRoot(gamma * molarGasTerm * temperature * inverseMass);
        Vector<JoulePerCubicMetre> energyDensity = Vector.Narrow(energyLow / volumeLow, energyHigh / volumeHigh);

        Vector<float> infinity = new Vector<float>(float.PositiveInfinity);
        Vector<int> finite = Vector.LessThan(Vector.Abs(temperature), infinity) &
                             Vector.LessThan(Vector.Abs(pressure), infinity) &
                             Vector.LessThan(Vector.Abs(soundSpeed), infinity) &
                             Vector.LessThan(Vector.Abs(energyDensity), infinity) &
                             Vector.LessThan(Vector.Abs(inverseMass), infinity);

        lanes.Density = mass / volume;
        lanes.VelocityX = velocityX;
        lanes.VelocityY = velocityY;
        lanes.VelocityZ = velocityZ;
        lanes.Pressure = pressure;
        lanes.EnergyDensity = energyDensity;
        lanes.SoundSpeed = soundSpeed;
        lanes.InverseMass = inverseMass;
        lanes.SignalSpeed = Vector.Max(Vector.Max(Vector.Abs(velocityX), Vector.Abs(velocityY)), Vector.Abs(velocityZ)) +
                            soundSpeed;

        lanes.Gas = Vector.AndNot(finite, empty);
        lanes.NonFinite = ~(empty | finite);
    }

    /// <summary>
    ///     Advances one air cell by the difference of its two face rates and refreshes its derived state.
    /// </summary>
    /// <param name="run">The bundle's arrays and constants.</param>
    /// <param name="voxelIndex">The air cell.</param>
    /// <param name="cell">The scratch index of the cell, where the species pass put its new mixture sums.</param>
    /// <param name="behind">The scratch index of the face on the cell's lower side.</param>
    /// <param name="ahead">The scratch index of the face on the cell's upper side.</param>
    /// <param name="counters">The pencil's repair counts.</param>
    /// <returns>The cell's new signal speed, or zero for a trace cell.</returns>
    /// <remarks>
    ///     <para>
    ///         The sweep calls this method for air spans shorter than one vector. It also calls this method for each
    ///         air cell when <see cref="Enabled" /> is false. The method writes each field of the write buffer for each
    ///         air cell, so no stale value from a previous sweep stays in it.
    ///     </para>
    ///     <para>
    ///         The species pass writes the species rows before this method. The method updates the momentum in float.
    ///         The method calculates the energy difference in double, so the difference stays accurate when the method
    ///         subtracts it from the large thermal part. Before the method calculates the primitive state again, it
    ///         limits the speed to <see cref="EulerFlowConfig.MaxVelocity" /> and counts the limited cell. If the
    ///         primitive state of a cell is out of the float range, the cell keeps its conserved variables. The method
    ///         writes it as a vacuum with no momentum and counts it. The method writes a species update that is not
    ///         finite as zero and also counts the cell as non-finite. Thus, a NaN does not get into a gas channel,
    ///         where each later comparison with it is false, so no check stops it.
    ///     </para>
    /// </remarks>
    internal static MetrePerSecond UpdateCell(
        in EulerCellRun run, int voxelIndex, int cell, int behind, int ahead, ref EulerSweepCounters counters)
    {
        EulerChunkState write = run.Cells;
        Second timeStep = run.TimeStep;
        Kilogram mass = run.Mass[cell];
        Mole totalMoles = run.TotalMoles[cell];
        JoulePerKelvin64 heatCapacity = run.HeatCapacity[cell];
        bool nonFiniteSpecies = run.NonFiniteSpecies[cell];

        if (nonFiniteSpecies)
            counters.NonFiniteCells++;

        KilogramMetrePerSecond normal = run.ReadNormal[voxelIndex] -
                                        timeStep * (run.FaceNormal[ahead] - run.FaceNormalUpper[behind]);

        KilogramMetrePerSecond tangential1 = run.ReadTangential1[voxelIndex] -
                                             timeStep * (run.FaceTangential1[ahead] - run.FaceTangential1[behind]);

        KilogramMetrePerSecond tangential2 = run.ReadTangential2[voxelIndex] -
                                             timeStep * (run.FaceTangential2[ahead] - run.FaceTangential2[behind]);

        Joule64 energy = run.ReadEnergy[voxelIndex] -
                         (double)timeStep * ((double)run.FaceEnergy[ahead] - run.FaceEnergy[behind]);

        run.WriteEnergy[voxelIndex] = energy;

        run.WriteMass[voxelIndex] = mass;
        run.WriteTotalMoles[voxelIndex] = totalMoles;
        run.WriteHeatCapacity[voxelIndex] = heatCapacity;

        KilogramMetrePerSecond momentumX;
        KilogramMetrePerSecond momentumY;
        KilogramMetrePerSecond momentumZ;
        MetrePerSecond signalSpeed = 0f;
        if (EulerChunkWorkspace.IsTrace(mass, totalMoles))
        {
            momentumX = 0f;
            momentumY = 0f;
            momentumZ = 0f;
            write.SetCell(voxelIndex, default);
        }
        else
        {
            switch (run.Axis)
            {
                case 0:
                    momentumX = normal;
                    momentumY = tangential1;
                    momentumZ = tangential2;
                    break;
                case 1:
                    momentumY = normal;
                    momentumZ = tangential1;
                    momentumX = tangential2;
                    break;
                default:
                    momentumZ = normal;
                    momentumX = tangential1;
                    momentumY = tangential2;
                    break;
            }

            PerKilogram inverseMass = 1f / mass;
            MetrePerSecond velocityX = momentumX * inverseMass;
            MetrePerSecond velocityY = momentumY * inverseMass;
            MetrePerSecond velocityZ = momentumZ * inverseMass;
            Scalar speedRatio = (velocityX * velocityX + velocityY * velocityY + velocityZ * velocityZ) /
                                (run.MaxVelocity * run.MaxVelocity);

            if (speedRatio > 1f)
            {
                counters.ClampedVelocity++;
                Scalar scale = 1f / MathF.Sqrt(speedRatio);
                momentumX *= scale;
                momentumY *= scale;
                momentumZ *= scale;
            }

            CubicMetre volume = run.Volume;
            PascalPerMoleKelvin pressurePerMoleKelvin = run.PressurePerMoleKelvin;
            if (run.GasVolumes != null)
            {
                volume = run.GasVolumes[voxelIndex];
                pressurePerMoleKelvin = run.VoxelPressurePerMoleKelvin![voxelIndex];
            }

            EulerCellKind kind = EulerMixture.ToPrimitive(
                mass,
                totalMoles,
                heatCapacity,
                momentumX,
                momentumY,
                momentumZ,
                energy,
                volume,
                pressurePerMoleKelvin,
                out EulerCellState cellState);

            write.SetCell(voxelIndex, in cellState);
            if (kind == EulerCellKind.Gas)
            {
                signalSpeed = cellState.SignalSpeed;
            }
            else
            {
                if (kind == EulerCellKind.NonFinite && !nonFiniteSpecies)
                    counters.NonFiniteCells++;

                momentumX = 0f;
                momentumY = 0f;
                momentumZ = 0f;
            }
        }

        write.MomentumX[voxelIndex] = momentumX;
        write.MomentumY[voxelIndex] = momentumY;
        write.MomentumZ[voxelIndex] = momentumZ;
        return signalSpeed;
    }

    private static KilogramMetrePerSecond[] PickMomentum(in EulerCellRun run, int axisOfArray)
    {
        // The normal array belongs to the sweep axis. The next two follow in cyclic order.
        int offset = (axisOfArray - run.Axis + 3) % 3;
        return offset switch
        {
            0 => run.WriteNormal,
            1 => run.WriteTangential1,
            _ => run.WriteTangential2
        };
    }
}