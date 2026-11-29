using System.Buffers;
using System.Diagnostics;
using CommunityToolkit.HighPerformance.Helpers;
using Numos.CoreSim.Datatypes.Events;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Solves simultaneous, conservative thermal diffusion inside one chunk.
/// </summary>
internal sealed class ThermalDiffusionSolver
{
    /// <summary>
    ///     Solves one chunk's thermal diffusion for this tick.
    /// </summary>
    /// <param name="chunk">The chunk to diffuse heat within.</param>
    /// <param name="config">The solver settings captured for this tick.</param>
    /// <param name="boundaryBuffer">Receives one event per geometrically distinct boundary voxel.</param>
    /// <param name="awakeChunkCount">
    ///     How many awake, gas-bearing chunks <see cref="ThermodynamicsSolver" /> is dispatching this tick.
    ///     At or above worker count, the outer per-chunk dispatch already saturates the pool, so this runs
    ///     the sequential scatter form.
    ///     Below worker count (most often a single dense chunk), too few chunks fill the idle workers.
    ///     This then runs a per-voxel gather form with the same floating-point summation order and no cross-voxel
    ///     write to race on.
    ///     This is the same gate as <see cref="PhaseChangeSolver" /> and <see cref="ReactionSolver" />.
    /// </param>
    /// <param name="stepScale">
    ///     The number of default thermal intervals in this run. The solver scales the configured conductance by this
    ///     number.
    /// </param>
    /// <returns>The number of events written to <paramref name="boundaryBuffer" />.</returns>
    internal int Solve(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config,
        ThermalBoundaryEvent[] boundaryBuffer, int awakeChunkCount, Scalar stepScale = 1f)
    {
        JoulePerKelvin thermalConductance =
            AtmosSolverMath.ScaleThermalConductance(config.ThermalConductance, stepScale);
        if (thermalConductance <= 0f)
            return 0;

        // Every edge transfer is scale * conductance * (T - T), which is zero for equal temperatures, so the
        // conductance and delta passes would change nothing. The boundary events still go out.
        if (IsThermallyUniform(chunk, config))
            return DetectBoundaries(chunk, config, boundaryBuffer);

        JoulePerKelvin64[] incidentConductances = ArrayPool<JoulePerKelvin64>.Shared.Rent(chunk.VoxelCount);
        Joule64[] energyDeltas = ArrayPool<Joule64>.Shared.Rent(chunk.VoxelCount);
        Array.Clear(incidentConductances, 0, chunk.VoxelCount);
        Array.Clear(energyDeltas, 0, chunk.VoxelCount);

        try
        {
            int boundaryCount;
            var applyEnergyDeltas = new ApplyEnergyDeltaAction(chunk, config, energyDeltas);
            if (awakeChunkCount < ParallelPhase.WorkerCount)
            {
                boundaryCount = DetectBoundaries(chunk, config, boundaryBuffer);
                ParallelPhase.Run(chunk.ActiveAirCount, new GatherIncidentConductanceAction(chunk, config, thermalConductance, incidentConductances));
                ParallelPhase.Run(chunk.ActiveAirCount, new GatherEnergyDeltaAction(chunk, config, thermalConductance, incidentConductances, energyDeltas));
                ParallelPhase.Run(chunk.ActiveAirCount, applyEnergyDeltas);
            }
            else
            {
                boundaryCount = AccumulateConductancesAndBoundaries(chunk, config, thermalConductance, incidentConductances, boundaryBuffer);
                AccumulateEnergyDeltas(chunk, config, thermalConductance, incidentConductances, energyDeltas);
                for (int activeIndex = 0; activeIndex < chunk.ActiveAirCount; activeIndex++)
                    applyEnergyDeltas.Invoke(activeIndex);
            }

            return boundaryCount;
        }
        finally
        {
            ArrayPool<Joule64>.Shared.Return(energyDeltas);
            ArrayPool<JoulePerKelvin64>.Shared.Return(incidentConductances);
        }
    }

    /// <summary>
    ///     Whether every thermally valid voxel has the same validated temperature, bit for bit.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Every edge partner is a non-solid, non-void voxel, so it is in <see cref="AtmosChunk.ActiveAirIndices" />.
    ///         An edge needs both ends to pass <see cref="AtmosChunk.TryGetThermalState" />, so equal temperatures over
    ///         the valid voxels make every edge difference exactly <c>+0</c>.
    ///     </para>
    ///     <para>
    ///         A zero difference gives a zero transfer, because the conductance and the scale are finite and not
    ///         negative. The solver config normalizes <see cref="AtmosSolverConfigSnapshot.ThermalConductance" /> to a
    ///         finite positive value. The heat capacities are finite and positive. A zero incident conductance gives a
    ///         scale of 1, not NaN. A zero transfer adds nothing to the energy deltas. The solver therefore writes no
    ///         field, and the conductance passes write none either.
    ///     </para>
    ///     <para>
    ///         When every voxel is air, the active list is the identity, so the scan reads the columns directly.
    ///     </para>
    /// </remarks>
    private static bool IsThermallyUniform(AtmosChunk chunk, AtmosSolverConfigSnapshot config)
    {
        bool hasReference = false;
        int referenceBits = 0;

        if (chunk.ActiveAirCount == chunk.VoxelCount)
        {
            int count = chunk.VoxelCount;
            ReadOnlySpan<JoulePerKelvin> heatCapacities = chunk.TotalHeatCapacity.AsSpan()[..count];
            ReadOnlySpan<bool> vacuum = chunk.IsVacuum.AsSpan()[..count];
            ReadOnlySpan<Kelvin> temperatures = chunk.Temperature.AsSpan()[..count];
            for (int voxelIndex = 0; voxelIndex < count; voxelIndex++)
            {
                JoulePerKelvin heatCapacity = heatCapacities[voxelIndex];
                if (!float.IsFinite(heatCapacity) || heatCapacity <= 0f || vacuum[voxelIndex])
                    continue;

                int bits = BitConverter.SingleToInt32Bits(config.GetValidatedTemp(temperatures[voxelIndex]));
                if (!hasReference)
                {
                    hasReference = true;
                    referenceBits = bits;
                }
                else if (bits != referenceBits)
                {
                    return false;
                }
            }

            return true;
        }

        for (int activeIndex = 0; activeIndex < chunk.ActiveAirCount; activeIndex++)
        {
            ushort voxelIndex = chunk.ActiveAirIndices[activeIndex];
            if (!chunk.TryGetThermalState(config, voxelIndex, out Kelvin temperature, out _))
                continue;

            int bits = BitConverter.SingleToInt32Bits(temperature);
            if (!hasReference)
            {
                hasReference = true;
                referenceBits = bits;
            }
            else if (bits != referenceBits)
            {
                return false;
            }
        }

        return true;
    }

    // ----- Sequential scatter form: used once enough chunks already fill the pool. -----

    private static int AccumulateConductancesAndBoundaries(
        AtmosChunk chunk,
        AtmosSolverConfigSnapshot config, JoulePerKelvin thermalConductance,
        JoulePerKelvin64[] incidentConductances, ThermalBoundaryEvent[] boundaryBuffer)
    {
        int boundaryCount = 0;
        for (int activeIndex = 0; activeIndex < chunk.ActiveAirCount; activeIndex++)
        {
            ushort voxelIndex = chunk.ActiveAirIndices[activeIndex];
            if (!chunk.TryGetThermalState(config, voxelIndex, out _, out JoulePerKelvin heatCapacity))
                continue;

            var position = chunk.GetXyzInt3(voxelIndex);
            AccumulateConductanceScatter(
                chunk,
                config,
                thermalConductance,
                position + Int3.PosX,
                voxelIndex,
                heatCapacity,
                incidentConductances);

            AccumulateConductanceScatter(
                chunk,
                config,
                thermalConductance,
                position + Int3.PosY,
                voxelIndex,
                heatCapacity,
                incidentConductances);

            if (chunk.Depth > 1)
            {
                AccumulateConductanceScatter(
                    chunk,
                    config,
                    thermalConductance,
                    position + Int3.PosZ,
                    voxelIndex,
                    heatCapacity,
                    incidentConductances);
            }

            if (IsBoundary(chunk, position))
                AppendBoundaryEvent(boundaryBuffer, ref boundaryCount, voxelIndex);
        }

        return boundaryCount;
    }

    private static void AccumulateEnergyDeltas(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, JoulePerKelvin thermalConductance,
        JoulePerKelvin64[] incidentConductances, Joule64[] energyDeltas)
    {
        for (int activeIndex = 0; activeIndex < chunk.ActiveAirCount; activeIndex++)
        {
            ushort voxelIndex = chunk.ActiveAirIndices[activeIndex];
            if (!chunk.TryGetThermalState(
                    config,
                    voxelIndex,
                    out Kelvin temperature,
                    out JoulePerKelvin heatCapacity))
                continue;

            var position = chunk.GetXyzInt3(voxelIndex);
            AccumulateFluxScatter(
                chunk,
                config,
                thermalConductance,
                position + Int3.PosX,
                voxelIndex,
                temperature,
                heatCapacity,
                incidentConductances,
                energyDeltas);

            AccumulateFluxScatter(
                chunk,
                config,
                thermalConductance,
                position + Int3.PosY,
                voxelIndex,
                temperature,
                heatCapacity,
                incidentConductances,
                energyDeltas);

            if (chunk.Depth > 1)
            {
                AccumulateFluxScatter(
                    chunk,
                    config,
                    thermalConductance,
                    position + Int3.PosZ,
                    voxelIndex,
                    temperature,
                    heatCapacity,
                    incidentConductances,
                    energyDeltas);
            }
        }
    }

    private static void AccumulateConductanceScatter(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, JoulePerKelvin thermalConductance,
        Int3 neighborPosition, ushort voxelIndex, JoulePerKelvin currentHeatCapacity,
        JoulePerKelvin64[] incidentConductances)
    {
        if (!neighborPosition.IsWithin(default, chunk.Dimensions))
            return;

        ushort neighborIndex = chunk.GetIndex(neighborPosition);
        int neighborRoom = chunk.VoxelRoomMap[neighborIndex];
        if (neighborRoom == VoxelClassification.RoomSolid ||
            neighborRoom == VoxelClassification.RoomVoid)
            return;

        if (!chunk.TryGetThermalState(
                config,
                neighborIndex,
                out _,
                out JoulePerKelvin neighborHeatCapacity))
            return;

        JoulePerKelvin conductance = AtmosSolverMath.CalculateThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);

        incidentConductances[voxelIndex] += conductance;
        incidentConductances[neighborIndex] += conductance;
    }

    private static void AccumulateFluxScatter(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, JoulePerKelvin thermalConductance,
        Int3 neighborPosition, ushort voxelIndex, Kelvin currentTemperature,
        JoulePerKelvin currentHeatCapacity, JoulePerKelvin64[] incidentConductances,
        Joule64[] energyDeltas)
    {
        if (!neighborPosition.IsWithin(default, chunk.Dimensions))
            return;

        ushort neighborIndex = chunk.GetIndex(neighborPosition);
        int neighborRoom = chunk.VoxelRoomMap[neighborIndex];
        if (neighborRoom == VoxelClassification.RoomSolid ||
            neighborRoom == VoxelClassification.RoomVoid)
            return;

        if (!chunk.TryGetThermalState(
                config,
                neighborIndex,
                out Kelvin neighborTemperature,
                out JoulePerKelvin neighborHeatCapacity))
            return;

        JoulePerKelvin conductance = AtmosSolverMath.CalculateThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);

        JoulePerKelvin64 currentIncident = incidentConductances[voxelIndex];
        JoulePerKelvin64 neighborIncident = incidentConductances[neighborIndex];
        Debug.Assert(currentIncident > 0d && neighborIncident > 0d);

        Scalar64 scale = Math.Min(
            1d,
            Math.Min(
                currentHeatCapacity / currentIncident,
                neighborHeatCapacity / neighborIncident));

        Joule64 heatTransfer = scale *
                               conductance *
                               ((double)currentTemperature - neighborTemperature);

        if (heatTransfer == 0d)
            return;

        energyDeltas[voxelIndex] -= heatTransfer;
        energyDeltas[neighborIndex] += heatTransfer;
    }

    // ----- Parallel gather form: used when too few awake chunks fill the pool. -----

    /// <summary>
    ///     Emits one event per active, geometrically boundary voxel.
    ///     The gather form runs this as its own sequential pass. It is a cheap position check with no thermal-state
    ///     coupling between voxels.
    ///     Splitting it out of the conductance gather below avoids an atomic counter for the boundary buffer.
    /// </summary>
    private static int DetectBoundaries(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config,
        ThermalBoundaryEvent[] boundaryBuffer)
    {
        int boundaryCount = 0;
        for (int activeIndex = 0; activeIndex < chunk.ActiveAirCount; activeIndex++)
        {
            ushort voxelIndex = chunk.ActiveAirIndices[activeIndex];
            if (!chunk.TryGetThermalState(config, voxelIndex, out _, out _))
                continue;

            var position = chunk.GetXyzInt3(voxelIndex);
            if (IsBoundary(chunk, position))
                AppendBoundaryEvent(boundaryBuffer, ref boundaryCount, voxelIndex);
        }

        return boundaryCount;
    }

    /// <summary>
    ///     Gathers total incident conductance for one voxel by reading all six neighbors directly.
    ///     The scatter form instead visits each edge once and writes both endpoints.
    /// </summary>
    /// <remarks>
    ///     The scatter form visits voxels in ascending index.
    ///     A voxel receives its -Z, -Y, -X neighbors' contributions when <em>they</em> are processed.
    ///     It then adds its own +X, +Y, +Z contributions when it is processed.
    ///     This method sums in the same NegZ, NegY, NegX, PosX, PosY, PosZ order, so floating-point rounding matches.
    ///     Every voxel writes only its own slot.
    ///     <see cref="AtmosSolverMath.CalculateThermalConductance" /> is symmetric in its two heat-capacity arguments
    ///     (built from <see cref="MathF.Min" /> and <see cref="MathF.Max" />).
    ///     Gathering a conductance from either endpoint therefore produces the same bits as the scatter form's single
    ///     shared computation.
    /// </remarks>
    private readonly struct GatherIncidentConductanceAction(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, JoulePerKelvin thermalConductance,
        JoulePerKelvin64[] incidentConductances) : IAction
    {
        public void Invoke(int activeIndex)
        {
            ushort voxelIndex = chunk.ActiveAirIndices[activeIndex];
            if (!chunk.TryGetThermalState(config, voxelIndex, out _, out JoulePerKelvin heatCapacity))
                return;

            var position = chunk.GetXyzInt3(voxelIndex);
            JoulePerKelvin64 sum = 0d;

            if (chunk.Depth > 1)
                AccumulateConductanceGather(chunk, config, thermalConductance, position + Int3.NegZ, heatCapacity, ref sum);

            AccumulateConductanceGather(chunk, config, thermalConductance, position + Int3.NegY, heatCapacity, ref sum);
            AccumulateConductanceGather(chunk, config, thermalConductance, position + Int3.NegX, heatCapacity, ref sum);
            AccumulateConductanceGather(chunk, config, thermalConductance, position + Int3.PosX, heatCapacity, ref sum);
            AccumulateConductanceGather(chunk, config, thermalConductance, position + Int3.PosY, heatCapacity, ref sum);

            if (chunk.Depth > 1)
                AccumulateConductanceGather(chunk, config, thermalConductance, position + Int3.PosZ, heatCapacity, ref sum);

            incidentConductances[voxelIndex] = sum;
        }
    }

    /// <summary>
    ///     Gathers this voxel's net energy delta by reading all six neighbors directly.
    ///     It uses the fully accumulated <see cref="GatherIncidentConductanceAction" /> output from the prior phase.
    /// </summary>
    /// <remarks>
    ///     The per-voxel accumulation order matches the conductance gather above.
    ///     The transfer term itself is antisymmetric rather than symmetric.
    ///     Subtracting the same current-to-neighbor transfer for every direction reproduces two scatter-form updates.
    ///     One is its own <c>-= heatTransfer</c> for the forward (+X/+Y/+Z) edges.
    ///     The other is its <c>+= heatTransfer</c> from a -X/-Y/-Z neighbor's forward edge.
    ///     Both match because that neighbor's transfer toward this voxel is exactly the bit-negation of this voxel's
    ///     transfer toward it.
    /// </remarks>
    private readonly struct GatherEnergyDeltaAction(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, JoulePerKelvin thermalConductance,
        JoulePerKelvin64[] incidentConductances, Joule64[] energyDeltas) : IAction
    {
        public void Invoke(int activeIndex)
        {
            ushort voxelIndex = chunk.ActiveAirIndices[activeIndex];
            if (!chunk.TryGetThermalState(config, voxelIndex, out Kelvin temperature, out JoulePerKelvin heatCapacity))
                return;

            var position = chunk.GetXyzInt3(voxelIndex);
            Joule64 sum = 0d;

            if (chunk.Depth > 1)
                AccumulateFluxGather(chunk, config, thermalConductance, position + Int3.NegZ, voxelIndex, temperature, heatCapacity, incidentConductances, ref sum);

            AccumulateFluxGather(chunk, config, thermalConductance, position + Int3.NegY, voxelIndex, temperature, heatCapacity, incidentConductances, ref sum);
            AccumulateFluxGather(chunk, config, thermalConductance, position + Int3.NegX, voxelIndex, temperature, heatCapacity, incidentConductances, ref sum);
            AccumulateFluxGather(chunk, config, thermalConductance, position + Int3.PosX, voxelIndex, temperature, heatCapacity, incidentConductances, ref sum);
            AccumulateFluxGather(chunk, config, thermalConductance, position + Int3.PosY, voxelIndex, temperature, heatCapacity, incidentConductances, ref sum);

            if (chunk.Depth > 1)
                AccumulateFluxGather(chunk, config, thermalConductance, position + Int3.PosZ, voxelIndex, temperature, heatCapacity, incidentConductances, ref sum);

            energyDeltas[voxelIndex] = sum;
        }
    }

    private static void AccumulateConductanceGather(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, JoulePerKelvin thermalConductance,
        Int3 neighborPosition, JoulePerKelvin currentHeatCapacity,
        ref JoulePerKelvin64 sum)
    {
        if (!neighborPosition.IsWithin(default, chunk.Dimensions))
            return;

        ushort neighborIndex = chunk.GetIndex(neighborPosition);
        int neighborRoom = chunk.VoxelRoomMap[neighborIndex];
        if (neighborRoom == VoxelClassification.RoomSolid ||
            neighborRoom == VoxelClassification.RoomVoid)
            return;

        if (!chunk.TryGetThermalState(
                config,
                neighborIndex,
                out _,
                out JoulePerKelvin neighborHeatCapacity))
            return;

        sum += AtmosSolverMath.CalculateThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);
    }

    private static void AccumulateFluxGather(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, JoulePerKelvin thermalConductance,
        Int3 neighborPosition, ushort voxelIndex, Kelvin currentTemperature,
        JoulePerKelvin currentHeatCapacity, JoulePerKelvin64[] incidentConductances,
        ref Joule64 sum)
    {
        if (!neighborPosition.IsWithin(default, chunk.Dimensions))
            return;

        ushort neighborIndex = chunk.GetIndex(neighborPosition);
        int neighborRoom = chunk.VoxelRoomMap[neighborIndex];
        if (neighborRoom == VoxelClassification.RoomSolid ||
            neighborRoom == VoxelClassification.RoomVoid)
            return;

        if (!chunk.TryGetThermalState(
                config,
                neighborIndex,
                out Kelvin neighborTemperature,
                out JoulePerKelvin neighborHeatCapacity))
            return;

        JoulePerKelvin conductance = AtmosSolverMath.CalculateThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);

        JoulePerKelvin64 currentIncident = incidentConductances[voxelIndex];
        JoulePerKelvin64 neighborIncident = incidentConductances[neighborIndex];
        Debug.Assert(currentIncident > 0d && neighborIncident > 0d);

        Scalar64 scale = Math.Min(
            1d,
            Math.Min(
                currentHeatCapacity / currentIncident,
                neighborHeatCapacity / neighborIncident));

        Joule64 heatTransfer = scale *
                               conductance *
                               ((double)currentTemperature - neighborTemperature);

        if (heatTransfer == 0d)
            return;

        sum -= heatTransfer;
    }

    // ----- Shared by both forms. -----

    /// <summary>
    ///     Every voxel reads and writes only its own <see cref="AtmosChunk" /> columns, so this is safe to
    ///     run per voxel in parallel. The sequential branch invokes it in a plain loop.
    /// </summary>
    private readonly struct ApplyEnergyDeltaAction(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config,
        Joule64[] energyDeltas) : IAction
    {
        public void Invoke(int activeIndex)
        {
            ushort voxelIndex = chunk.ActiveAirIndices[activeIndex];
            if (energyDeltas[voxelIndex] == 0f ||
                !chunk.TryGetThermalState(
                    config,
                    voxelIndex,
                    out Kelvin oldTemperature,
                    out JoulePerKelvin heatCapacity))
                return;

            chunk.Temperature[voxelIndex] = MathF.Max(
                0f,
                oldTemperature + (float)(energyDeltas[voxelIndex] / heatCapacity));

            chunk.TotalPressure[voxelIndex] =
                AtmosSolverMath.CalculatePressureAtVoxel(config, chunk, voxelIndex);
        }
    }

    private static bool IsBoundary(AtmosChunk chunk, Int3 position)
    {
        return position.X == 0 ||
               position.X == chunk.Width - 1 ||
               position.Y == 0 ||
               position.Y == chunk.Height - 1 ||
               position.Z == 0 || position.Z == chunk.Depth - 1;
    }

    private static void AppendBoundaryEvent(
        ThermalBoundaryEvent[] buffer, ref int count,
        ushort voxelIndex)
    {
        // DefaultAtmosSolvers allocates one slot for every geometrically distinct boundary voxel.
        buffer[count++] = new ThermalBoundaryEvent { LocalVoxelIndex = voxelIndex };
    }
}
