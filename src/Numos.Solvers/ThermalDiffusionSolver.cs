using System.Buffers;
using System.Diagnostics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Solves simultaneous, conservative thermal diffusion inside one chunk.
/// </summary>
internal static class ThermalDiffusionSolver
{
    private const int NegXSlot = 0;
    private const int PosXSlot = 1;
    private const int NegYSlot = 2;
    private const int PosYSlot = 3;
    private const int NegZSlot = 4;
    private const int PosZSlot = 5;

    /// <summary>
    ///     Solves one chunk's thermal diffusion for this run.
    /// </summary>
    /// <param name="chunk">The chunk to diffuse heat within.</param>
    /// <param name="gases">The tables of the run's configuration.</param>
    /// <param name="boundaryEvents">
    ///     Receives the index of each voxel on a chunk face that has a thermal state. It must hold every such voxel.
    /// </param>
    /// <param name="awakeChunkCount">
    ///     How many awake chunks with gas <see cref="ThermodynamicsSolver" /> dispatches in this simulation. At or
    ///     above the worker count, the per-chunk dispatch already fills the workers, so this runs the sequential
    ///     scatter form.
    ///     Below it (most often a single dense chunk), this runs a per-voxel gather form. The gather sums in the same
    ///     floating-point order and writes no other voxel's slot, so both forms give the same bits.
    /// </param>
    /// <param name="stepScale">
    ///     The number of default thermal intervals in this run. The solver scales the configured conductance by this
    ///     number.
    /// </param>
    /// <returns>The number of events written to <paramref name="boundaryEvents" />.</returns>
    internal static int Solve(
        AtmosSolverChunk chunk, TransportConfig gases, Span<ushort> boundaryEvents, int awakeChunkCount,
        Scalar stepScale)
    {
        JoulePerKelvin thermalConductance =
            ThermalConduction.ScaleThermalConductance(gases.ThermalConductance, stepScale);
        if (thermalConductance <= 0f)
            return 0;

        var grid = new ThermalGrid(chunk, gases);

        // Every edge transfer is scale * conductance * (T - T), which is zero for equal temperatures, so the
        // conductance and delta passes would change nothing. The boundary events still go out.
        if (IsThermallyUniform(in grid))
            return DetectBoundaries(in grid, boundaryEvents);

        int voxelCount = grid.View.VoxelCount;
        JoulePerKelvin64[] incidentConductances = ArrayPool<JoulePerKelvin64>.Shared.Rent(voxelCount);
        Joule64[] energyDeltas = ArrayPool<Joule64>.Shared.Rent(voxelCount);
        Array.Clear(incidentConductances, 0, voxelCount);
        Array.Clear(energyDeltas, 0, voxelCount);

        try
        {
            int boundaryCount;
            int activeAirCount = grid.ActiveAirIndices.Length;
            AtmosChunkWriter writer = chunk.BeginWrite([]);
            if (awakeChunkCount < AtmosParallel.WorkerCount)
            {
                boundaryCount = DetectBoundaries(in grid, boundaryEvents);
                ParallelRanges.Run(
                    activeAirCount,
                    new GatherIncidentConductanceAction(chunk, gases, thermalConductance, incidentConductances));

                ParallelRanges.Run(
                    activeAirCount,
                    new GatherEnergyDeltaAction(chunk, gases, thermalConductance, incidentConductances, energyDeltas));

                ParallelRanges.Run(activeAirCount, new ApplyHeatAction(writer, energyDeltas));
            }
            else
            {
                boundaryCount = AccumulateConductancesAndBoundaries(
                    in grid, thermalConductance, incidentConductances, boundaryEvents);

                AccumulateEnergyDeltas(in grid, thermalConductance, incidentConductances, energyDeltas);
                writer.ApplyHeat(0, activeAirCount, energyDeltas);
            }

            writer.Complete();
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
    ///         Every edge partner is a non-solid, non-void voxel, so it is in the active-air index. An edge needs both
    ///         ends to pass <see cref="ThermalGrid.TryGetThermalState" />, so equal temperatures over the valid voxels
    ///         make every edge difference exactly <c>+0</c>.
    ///     </para>
    ///     <para>
    ///         A zero difference gives a zero transfer, because the conductance and the scale are finite and not
    ///         negative. The configuration normalizes <see cref="ThermalConfig.ThermalConductance" /> to a finite value
    ///         that is not negative, and zero turns conduction off. The heat capacities are finite and positive. A zero
    ///         incident conductance gives a scale of 1, not NaN. A zero transfer adds nothing to the energy deltas. The
    ///         solver therefore writes no field, and the conductance passes write none either.
    ///     </para>
    ///     <para>
    ///         When every voxel is air, the active list is the identity, so the scan reads the columns directly.
    ///     </para>
    /// </remarks>
    private static bool IsThermallyUniform(scoped in ThermalGrid grid)
    {
        bool hasReference = false;
        int referenceBits = 0;
        ReadOnlySpan<ushort> activeAir = grid.ActiveAirIndices;
        int count = grid.View.VoxelCount;
        if (activeAir.Length == count)
        {
            ReadOnlySpan<JoulePerKelvin> heatCapacities = grid.HeatCapacity[..count];
            ReadOnlySpan<bool> vacuum = grid.IsVacuum[..count];
            ReadOnlySpan<Kelvin> temperatures = grid.Temperature[..count];
            for (int voxelIndex = 0; voxelIndex < count; voxelIndex++)
            {
                JoulePerKelvin heatCapacity = heatCapacities[voxelIndex];
                if (!float.IsFinite(heatCapacity) || heatCapacity <= 0f || vacuum[voxelIndex])
                    continue;

                int bits = BitConverter.SingleToInt32Bits(grid.Gases.GetValidatedTemp(temperatures[voxelIndex]));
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

        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            if (!grid.TryGetThermalState(voxelIndex, out Kelvin temperature, out _))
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

    // ----- Sequential scatter form: used once enough chunks already fill the workers. -----

    private static int AccumulateConductancesAndBoundaries(
        scoped in ThermalGrid grid, JoulePerKelvin thermalConductance,
        JoulePerKelvin64[] incidentConductances, Span<ushort> boundaryEvents)
    {
        int boundaryCount = 0;
        ReadOnlySpan<ushort> activeAir = grid.ActiveAirIndices;
        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            if (!grid.TryGetThermalState(voxelIndex, out _, out JoulePerKelvin heatCapacity))
                continue;

            var position = grid.GetPosition(voxelIndex);
            AccumulateConductanceScatter(
                in grid, thermalConductance, position + Int3.PosX, PosXSlot, voxelIndex, heatCapacity,
                incidentConductances);

            AccumulateConductanceScatter(
                in grid, thermalConductance, position + Int3.PosY, PosYSlot, voxelIndex, heatCapacity,
                incidentConductances);

            if (grid.Dimensions.Z > 1)
            {
                AccumulateConductanceScatter(
                    in grid, thermalConductance, position + Int3.PosZ, PosZSlot, voxelIndex, heatCapacity,
                incidentConductances);
            }

            if (grid.IsBoundary(position))
                boundaryEvents[boundaryCount++] = voxelIndex;
        }

        return boundaryCount;
    }

    private static void AccumulateEnergyDeltas(
        scoped in ThermalGrid grid, JoulePerKelvin thermalConductance,
        JoulePerKelvin64[] incidentConductances, Joule64[] energyDeltas)
    {
        ReadOnlySpan<ushort> activeAir = grid.ActiveAirIndices;
        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            if (!grid.TryGetThermalState(voxelIndex, out Kelvin temperature, out JoulePerKelvin heatCapacity))
                continue;

            var position = grid.GetPosition(voxelIndex);
            AccumulateFluxScatter(
                in grid, thermalConductance, position + Int3.PosX, PosXSlot, voxelIndex, temperature, heatCapacity,
                incidentConductances, energyDeltas);

            AccumulateFluxScatter(
                in grid, thermalConductance, position + Int3.PosY, PosYSlot, voxelIndex, temperature, heatCapacity,
                incidentConductances, energyDeltas);

            if (grid.Dimensions.Z > 1)
            {
                AccumulateFluxScatter(
                    in grid, thermalConductance, position + Int3.PosZ, PosZSlot, voxelIndex, temperature, heatCapacity,
                    incidentConductances, energyDeltas);
            }
        }
    }

    private static void AccumulateConductanceScatter(
        scoped in ThermalGrid grid, JoulePerKelvin thermalConductance, Int3 neighborPosition, int slot,
        ushort voxelIndex, JoulePerKelvin currentHeatCapacity, JoulePerKelvin64[] incidentConductances)
    {
        if (!grid.TryGetAirNeighbor(neighborPosition, voxelIndex, slot, out ushort neighborIndex))
            return;

        if (!grid.TryGetThermalState(neighborIndex, out _, out JoulePerKelvin neighborHeatCapacity))
            return;

        JoulePerKelvin conductance = TransportPhysics.LimitThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);

        incidentConductances[voxelIndex] += conductance;
        incidentConductances[neighborIndex] += conductance;
    }

    private static void AccumulateFluxScatter(
        scoped in ThermalGrid grid, JoulePerKelvin thermalConductance, Int3 neighborPosition, int slot,
        ushort voxelIndex, Kelvin currentTemperature, JoulePerKelvin currentHeatCapacity,
        JoulePerKelvin64[] incidentConductances, Joule64[] energyDeltas)
    {
        if (!grid.TryGetAirNeighbor(neighborPosition, voxelIndex, slot, out ushort neighborIndex))
            return;

        if (!grid.TryGetThermalState(
                neighborIndex, out Kelvin neighborTemperature, out JoulePerKelvin neighborHeatCapacity))
            return;

        JoulePerKelvin conductance = TransportPhysics.LimitThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);

        JoulePerKelvin64 currentIncident = incidentConductances[voxelIndex];
        JoulePerKelvin64 neighborIncident = incidentConductances[neighborIndex];
        Debug.Assert(currentIncident > 0d && neighborIncident > 0d);

        Scalar64 scale = TransportPhysics.ConductionStepScale(
            currentHeatCapacity, currentIncident, neighborHeatCapacity, neighborIncident);

        Joule64 heatTransfer = TransportPhysics.ConductedHeat(scale, conductance, currentTemperature, neighborTemperature);

        if (heatTransfer == 0d)
            return;

        energyDeltas[voxelIndex] -= heatTransfer;
        energyDeltas[neighborIndex] += heatTransfer;
    }

    // ----- Parallel gather form: used when too few awake chunks fill the workers. -----

    /// <summary>
    ///     Writes one event per active voxel on a chunk face that has a thermal state.
    /// </summary>
    /// <remarks>
    ///     The gather form runs this as its own sequential pass. It is a cheap position check with no thermal-state
    ///     coupling between voxels. Splitting it out of the conductance gather avoids an atomic counter for the event
    ///     buffer.
    /// </remarks>
    private static int DetectBoundaries(scoped in ThermalGrid grid, Span<ushort> boundaryEvents)
    {
        int boundaryCount = 0;
        ReadOnlySpan<ushort> activeAir = grid.ActiveAirIndices;
        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            if (!grid.TryGetThermalState(voxelIndex, out _, out _))
                continue;

            if (grid.IsBoundary(grid.GetPosition(voxelIndex)))
                boundaryEvents[boundaryCount++] = voxelIndex;
        }

        return boundaryCount;
    }

    /// <summary>
    ///     Gathers the total incident conductance of each voxel by reading all six neighbors directly. The scatter form
    ///     instead visits each edge once and writes both endpoints.
    /// </summary>
    /// <remarks>
    ///     The scatter form visits voxels in ascending index. A voxel receives its -Z, -Y, -X neighbors' contributions
    ///     when <em>they</em> are processed. It then adds its own +X, +Y, +Z contributions when it is processed. This
    ///     action sums in the same NegZ, NegY, NegX, PosX, PosY, PosZ order, so floating-point rounding matches. Every
    ///     voxel writes only its own slot. <see cref="TransportPhysics.LimitThermalConductance" /> is symmetric in its
    ///     two heat capacities, so a conductance gathered from either endpoint has the same bits as the scatter form's
    ///     single shared computation.
    /// </remarks>
    private readonly struct GatherIncidentConductanceAction : IParallelRangeAction
    {
        // The action lives for one phase inside the stage's Solve call, so the view never outlives the tick.
        private readonly AtmosSolverChunk _chunk;
        private readonly TransportConfig _gases;
        private readonly JoulePerKelvin _thermalConductance;
        private readonly JoulePerKelvin64[] _incidentConductances;

        internal GatherIncidentConductanceAction(
            AtmosSolverChunk chunk, TransportConfig gases, JoulePerKelvin thermalConductance,
            JoulePerKelvin64[] incidentConductances)
        {
            _chunk = chunk;
            _gases = gases;
            _thermalConductance = thermalConductance;
            _incidentConductances = incidentConductances;
        }

        public void Invoke(int start, int end)
        {
            var grid = new ThermalGrid(_chunk, _gases);
            ReadOnlySpan<ushort> activeAir = grid.ActiveAirIndices;
            JoulePerKelvin thermalConductance = _thermalConductance;
            bool hasDepth = grid.Dimensions.Z > 1;
            for (int activeIndex = start; activeIndex < end; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                if (!grid.TryGetThermalState(voxelIndex, out _, out JoulePerKelvin heatCapacity))
                    continue;

                var position = grid.GetPosition(voxelIndex);
                JoulePerKelvin64 sum = 0d;

                if (hasDepth)
                {
                    AccumulateConductanceGather(
                        in grid, thermalConductance, position + Int3.NegZ, NegZSlot, voxelIndex, heatCapacity, ref sum);
                }

                AccumulateConductanceGather(
                    in grid, thermalConductance, position + Int3.NegY, NegYSlot, voxelIndex, heatCapacity, ref sum);

                AccumulateConductanceGather(
                    in grid, thermalConductance, position + Int3.NegX, NegXSlot, voxelIndex, heatCapacity, ref sum);

                AccumulateConductanceGather(
                    in grid, thermalConductance, position + Int3.PosX, PosXSlot, voxelIndex, heatCapacity, ref sum);

                AccumulateConductanceGather(
                    in grid, thermalConductance, position + Int3.PosY, PosYSlot, voxelIndex, heatCapacity, ref sum);

                if (hasDepth)
                {
                    AccumulateConductanceGather(
                        in grid, thermalConductance, position + Int3.PosZ, PosZSlot, voxelIndex, heatCapacity, ref sum);
                }

                _incidentConductances[voxelIndex] = sum;
            }
        }
    }

    /// <summary>
    ///     Gathers each voxel's net energy delta by reading all six neighbors directly. It reads the incident
    ///     conductances that <see cref="GatherIncidentConductanceAction" /> finished in the phase before.
    /// </summary>
    /// <remarks>
    ///     The per-voxel accumulation order matches the conductance gather above. The transfer term is antisymmetric
    ///     rather than symmetric. Subtracting the same current-to-neighbor transfer for every direction reproduces two
    ///     scatter-form updates. One is the voxel's own <c>-= heatTransfer</c> for the forward (+X/+Y/+Z) edges. The
    ///     other is its <c>+= heatTransfer</c> from a -X/-Y/-Z neighbor's forward edge. Both match because that
    ///     neighbor's transfer toward this voxel is exactly the bit-negation of this voxel's transfer toward it.
    /// </remarks>
    private readonly struct GatherEnergyDeltaAction : IParallelRangeAction
    {
        private readonly AtmosSolverChunk _chunk;
        private readonly TransportConfig _gases;
        private readonly JoulePerKelvin _thermalConductance;
        private readonly JoulePerKelvin64[] _incidentConductances;
        private readonly Joule64[] _energyDeltas;

        internal GatherEnergyDeltaAction(
            AtmosSolverChunk chunk, TransportConfig gases, JoulePerKelvin thermalConductance,
            JoulePerKelvin64[] incidentConductances, Joule64[] energyDeltas)
        {
            _chunk = chunk;
            _gases = gases;
            _thermalConductance = thermalConductance;
            _incidentConductances = incidentConductances;
            _energyDeltas = energyDeltas;
        }

        public void Invoke(int start, int end)
        {
            var grid = new ThermalGrid(_chunk, _gases);
            ReadOnlySpan<ushort> activeAir = grid.ActiveAirIndices;
            JoulePerKelvin thermalConductance = _thermalConductance;
            JoulePerKelvin64[] incident = _incidentConductances;
            bool hasDepth = grid.Dimensions.Z > 1;
            for (int activeIndex = start; activeIndex < end; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                if (!grid.TryGetThermalState(voxelIndex, out Kelvin temperature, out JoulePerKelvin heatCapacity))
                    continue;

                var position = grid.GetPosition(voxelIndex);
                Joule64 sum = 0d;

                if (hasDepth)
                {
                    AccumulateFluxGather(
                        in grid, thermalConductance, position + Int3.NegZ, NegZSlot, voxelIndex, temperature,
                        heatCapacity, incident, ref sum);
                }

                AccumulateFluxGather(
                    in grid, thermalConductance, position + Int3.NegY, NegYSlot, voxelIndex, temperature,
                    heatCapacity, incident, ref sum);

                AccumulateFluxGather(
                    in grid, thermalConductance, position + Int3.NegX, NegXSlot, voxelIndex, temperature,
                    heatCapacity, incident, ref sum);

                AccumulateFluxGather(
                    in grid, thermalConductance, position + Int3.PosX, PosXSlot, voxelIndex, temperature,
                    heatCapacity, incident, ref sum);

                AccumulateFluxGather(
                    in grid, thermalConductance, position + Int3.PosY, PosYSlot, voxelIndex, temperature,
                    heatCapacity, incident, ref sum);

                if (hasDepth)
                {
                    AccumulateFluxGather(
                        in grid, thermalConductance, position + Int3.PosZ, PosZSlot, voxelIndex, temperature,
                        heatCapacity, incident, ref sum);
                }

                _energyDeltas[voxelIndex] = sum;
            }
        }
    }

    private static void AccumulateConductanceGather(
        scoped in ThermalGrid grid, JoulePerKelvin thermalConductance, Int3 neighborPosition, int slot,
        ushort voxelIndex, JoulePerKelvin currentHeatCapacity, ref JoulePerKelvin64 sum)
    {
        if (!grid.TryGetAirNeighbor(neighborPosition, voxelIndex, slot, out ushort neighborIndex))
            return;

        if (!grid.TryGetThermalState(neighborIndex, out _, out JoulePerKelvin neighborHeatCapacity))
            return;

        sum += TransportPhysics.LimitThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);
    }

    private static void AccumulateFluxGather(
        scoped in ThermalGrid grid, JoulePerKelvin thermalConductance, Int3 neighborPosition, int slot,
        ushort voxelIndex, Kelvin currentTemperature, JoulePerKelvin currentHeatCapacity,
        JoulePerKelvin64[] incidentConductances, ref Joule64 sum)
    {
        if (!grid.TryGetAirNeighbor(neighborPosition, voxelIndex, slot, out ushort neighborIndex))
            return;

        if (!grid.TryGetThermalState(
                neighborIndex, out Kelvin neighborTemperature, out JoulePerKelvin neighborHeatCapacity))
            return;

        JoulePerKelvin conductance = TransportPhysics.LimitThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);

        JoulePerKelvin64 currentIncident = incidentConductances[voxelIndex];
        JoulePerKelvin64 neighborIncident = incidentConductances[neighborIndex];
        Debug.Assert(currentIncident > 0d && neighborIncident > 0d);

        Scalar64 scale = TransportPhysics.ConductionStepScale(
            currentHeatCapacity, currentIncident, neighborHeatCapacity, neighborIncident);

        Joule64 heatTransfer = TransportPhysics.ConductedHeat(scale, conductance, currentTemperature, neighborTemperature);

        if (heatTransfer == 0d)
            return;

        sum -= heatTransfer;
    }

    private readonly struct ApplyHeatAction(AtmosChunkWriter writer, Joule64[] energyDeltas) : IParallelRangeAction
    {
        public void Invoke(int start, int end)
        {
            writer.ApplyHeat(start, end, energyDeltas);
        }
    }

    /// <summary>
    ///     Holds the spans of one chunk that the diffusion loops read, taken once per run of voxels.
    /// </summary>
    private readonly ref struct ThermalGrid
    {
        internal ThermalGrid(AtmosSolverChunk view, TransportConfig gases)
        {
            View = view;
            Gases = gases;
            Dimensions = view.Dimensions;
            ActiveAirIndices = view.ActiveAirIndices;
            Rooms = view.Classification;
            HasRestrictedFaces = view.HasRestrictedFaces;
            BlockedFaces = view.BlockedFaces;
            HeatCapacity = view.HeatCapacity;
            IsVacuum = view.IsVacuum;
            Temperature = view.Temperature;
        }

        internal readonly AtmosSolverChunk View;

        internal TransportConfig Gases { get; }

        internal Int3 Dimensions { get; }

        internal ReadOnlySpan<ushort> ActiveAirIndices { get; }

        internal ReadOnlySpan<int> Rooms { get; }

        internal bool HasRestrictedFaces { get; }

        internal ReadOnlySpan<VoxelFaces> BlockedFaces { get; }

        internal ReadOnlySpan<JoulePerKelvin> HeatCapacity { get; }

        internal ReadOnlySpan<bool> IsVacuum { get; }

        internal ReadOnlySpan<Kelvin> Temperature { get; }

        /// <summary>
        ///     Reads a voxel's validated temperature and cached heat capacity.
        /// </summary>
        /// <returns>
        ///     <see langword="false" /> for a vacuum voxel and for a heat capacity that is not finite and positive.
        ///     Both outputs are then zero.
        /// </returns>
        internal bool TryGetThermalState(ushort voxelIndex, out Kelvin temperature, out JoulePerKelvin heatCapacity)
        {
            heatCapacity = HeatCapacity[voxelIndex];
            if (!float.IsFinite(heatCapacity) || heatCapacity <= 0f || IsVacuum[voxelIndex])
            {
                temperature = 0f;
                heatCapacity = 0f;
                return false;
            }

            temperature = Gases.GetValidatedTemp(Temperature[voxelIndex]);
            return true;
        }

        /// <summary>
        ///     Finds the in-chunk voxel at <paramref name="position" /> when it is neither solid nor void and the face
        ///     toward it is not blocked.
        /// </summary>
        /// <param name="position">The neighbour's position.</param>
        /// <param name="voxelIndex">The voxel whose neighbour this is.</param>
        /// <param name="slot">The direction slot from <paramref name="voxelIndex" /> to the neighbour.</param>
        /// <param name="index">The neighbour's flat index.</param>
        /// <remarks>
        ///     A blocked face conducts no heat, like a face against a solid voxel. A face with a permeability below 1
        ///     conducts the full amount. The face rule is symmetric, so the scatter and gather forms skip the same
        ///     edges.
        /// </remarks>
        internal bool TryGetAirNeighbor(Int3 position, ushort voxelIndex, int slot, out ushort index)
        {
            if (!position.IsWithin(default, Dimensions))
            {
                index = 0;
                return false;
            }

            index = (ushort)(position.X + position.Y * Dimensions.X + position.Z * Dimensions.X * Dimensions.Y);
            int room = Rooms[index];
            if (room == VoxelClassification.RoomSolid || room == VoxelClassification.RoomVoid)
                return false;

            return !HasRestrictedFaces ||
                   !VoxelFaceDirections.IsFaceBlocked(BlockedFaces[voxelIndex], BlockedFaces[index], slot);
        }

        internal Int3 GetPosition(ushort index)
        {
            return new Int3(
                index % Dimensions.X,
                index / Dimensions.X % Dimensions.Y,
                index / (Dimensions.X * Dimensions.Y));
        }

        internal bool IsBoundary(Int3 position)
        {
            return position.X == 0 ||
                   position.X == Dimensions.X - 1 ||
                   position.Y == 0 ||
                   position.Y == Dimensions.Y - 1 ||
                   position.Z == 0 ||
                   position.Z == Dimensions.Z - 1;
        }
    }
}
