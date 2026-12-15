using System.Buffers;
using System.Diagnostics;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Solves conservative thermal diffusion in one chunk, for all voxels at the same time.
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
    /// <param name="chunk">The chunk in which heat diffuses.</param>
    /// <param name="gases">The tables of the run's configuration.</param>
    /// <param name="boundaryEvents">
    ///     Receives the index of each voxel on a chunk face that has a thermal state. It must hold all such voxels.
    /// </param>
    /// <param name="awakeChunkCount">
    ///     How many awake chunks with gas <see cref="ThermodynamicsSolver" /> dispatches in this simulation. If the
    ///     count is equal to or more than the worker count, the per-chunk dispatch fills the workers, so this method
    ///     runs the sequential scatter form.
    ///     If the count is less than the worker count (frequently one dense chunk), this method runs a per-voxel
    ///     gather form. The gather adds in the same floating-point order and writes no slot of a different voxel, so
    ///     the two forms give the same bits.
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

        // Each edge heat movement is scale * conductance * (T - T), which is zero for equal temperatures, so the
        // conductance and delta passes cannot change the temperatures. With positive conductance, a uniform chunk can
        // also have boundary events.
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
                boundaryCount = AccumulateConductancesAndBoundaries(in grid, thermalConductance, incidentConductances, boundaryEvents);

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
    ///     Returns <see langword="true" /> if all voxels with a thermal state have the same validated temperature,
    ///     bit for bit.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An edge is active only if <see cref="ThermalGrid.TryGetThermalState" /> gives <see langword="true" />
    ///         for its two ends, so a grid with one temperature has zero edge differences. The conductance and the
    ///         scale are finite and not negative, so all transfers are zero and the passes do not write data.
    ///     </para>
    ///     <para>
    ///         When all voxels are air, the active list is the identity, so the scan reads the columns directly.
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

    // ----- Sequential scatter form: for when sufficient chunks fill the workers. -----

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
                in grid,
                thermalConductance,
                position + Int3.PosX,
                PosXSlot,
                voxelIndex,
                heatCapacity,
                incidentConductances);

            AccumulateConductanceScatter(
                in grid,
                thermalConductance,
                position + Int3.PosY,
                PosYSlot,
                voxelIndex,
                heatCapacity,
                incidentConductances);

            if (grid.Dimensions.Z > 1)
            {
                AccumulateConductanceScatter(
                    in grid,
                    thermalConductance,
                    position + Int3.PosZ,
                    PosZSlot,
                    voxelIndex,
                    heatCapacity,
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
                in grid,
                thermalConductance,
                position + Int3.PosX,
                PosXSlot,
                voxelIndex,
                temperature,
                heatCapacity,
                incidentConductances,
                energyDeltas);

            AccumulateFluxScatter(
                in grid,
                thermalConductance,
                position + Int3.PosY,
                PosYSlot,
                voxelIndex,
                temperature,
                heatCapacity,
                incidentConductances,
                energyDeltas);

            if (grid.Dimensions.Z > 1)
            {
                AccumulateFluxScatter(
                    in grid,
                    thermalConductance,
                    position + Int3.PosZ,
                    PosZSlot,
                    voxelIndex,
                    temperature,
                    heatCapacity,
                    incidentConductances,
                    energyDeltas);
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

        if (!grid.TryGetThermalState(neighborIndex, out Kelvin neighborTemperature, out JoulePerKelvin neighborHeatCapacity))
            return;

        JoulePerKelvin conductance = TransportPhysics.LimitThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);

        JoulePerKelvin64 currentIncident = incidentConductances[voxelIndex];
        JoulePerKelvin64 neighborIncident = incidentConductances[neighborIndex];
        Debug.Assert(currentIncident > 0d && neighborIncident > 0d);

        Scalar64 scale = TransportPhysics.ConductionStepScale(
            currentHeatCapacity,
            currentIncident,
            neighborHeatCapacity,
            neighborIncident);

        Joule64 heatTransfer = TransportPhysics.ConductedHeat(scale, conductance, currentTemperature, neighborTemperature);

        if (heatTransfer == 0d)
            return;

        energyDeltas[voxelIndex] -= heatTransfer;
        energyDeltas[neighborIndex] += heatTransfer;
    }

    // ----- Parallel gather form: for when the awake chunks do not fill the workers. -----

    /// <summary>
    ///     Writes one event for each active voxel on a chunk face that has a thermal state.
    /// </summary>
    /// <remarks>
    ///     The gather form runs this method as its own sequential pass. It is a small position check with no
    ///     thermal-state coupling between voxels. Because it is not part of the conductance gather, the event buffer
    ///     does not need an atomic counter.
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

        if (!grid.TryGetThermalState(neighborIndex, out Kelvin neighborTemperature, out JoulePerKelvin neighborHeatCapacity))
            return;

        JoulePerKelvin conductance = TransportPhysics.LimitThermalConductance(
            currentHeatCapacity,
            neighborHeatCapacity,
            thermalConductance);

        JoulePerKelvin64 currentIncident = incidentConductances[voxelIndex];
        JoulePerKelvin64 neighborIncident = incidentConductances[neighborIndex];
        Debug.Assert(currentIncident > 0d && neighborIncident > 0d);

        Scalar64 scale = TransportPhysics.ConductionStepScale(
            currentHeatCapacity,
            currentIncident,
            neighborHeatCapacity,
            neighborIncident);

        Joule64 heatTransfer = TransportPhysics.ConductedHeat(scale, conductance, currentTemperature, neighborTemperature);

        if (heatTransfer == 0d)
            return;

        sum -= heatTransfer;
    }

    /// <summary>
    ///     Gathers the total incident conductance of each voxel from all six neighbors directly. The scatter form
    ///     visits each edge one time and writes the two endpoints.
    /// </summary>
    /// <remarks>
    ///     The scatter form visits voxels in ascending index. A voxel gets the contributions of its -Z, -Y, -X
    ///     neighbors when the scatter loop processes <i>those neighbors</i>. Then it adds its own +X, +Y, +Z
    ///     contributions when the loop processes it. This action adds in the same NegZ, NegY, NegX, PosX, PosY,
    ///     PosZ order, so the floating-point rounding is the same. Each voxel writes only its own slot.
    ///     <see cref="TransportPhysics.LimitThermalConductance" /> is symmetric in its two heat capacities. Thus, a
    ///     conductance gathered from one endpoint or the other has the same bits as the single shared
    ///     calculation of the scatter form.
    /// </remarks>
    private readonly struct GatherIncidentConductanceAction : IParallelRangeAction
    {
        // The action exists for one phase in the stage's Solve call, so the view does not stay after the tick.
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
                        in grid,
                        thermalConductance,
                        position + Int3.NegZ,
                        NegZSlot,
                        voxelIndex,
                        heatCapacity,
                        ref sum);
                }

                AccumulateConductanceGather(
                    in grid,
                    thermalConductance,
                    position + Int3.NegY,
                    NegYSlot,
                    voxelIndex,
                    heatCapacity,
                    ref sum);

                AccumulateConductanceGather(
                    in grid,
                    thermalConductance,
                    position + Int3.NegX,
                    NegXSlot,
                    voxelIndex,
                    heatCapacity,
                    ref sum);

                AccumulateConductanceGather(
                    in grid,
                    thermalConductance,
                    position + Int3.PosX,
                    PosXSlot,
                    voxelIndex,
                    heatCapacity,
                    ref sum);

                AccumulateConductanceGather(
                    in grid,
                    thermalConductance,
                    position + Int3.PosY,
                    PosYSlot,
                    voxelIndex,
                    heatCapacity,
                    ref sum);

                if (hasDepth)
                {
                    AccumulateConductanceGather(
                        in grid,
                        thermalConductance,
                        position + Int3.PosZ,
                        PosZSlot,
                        voxelIndex,
                        heatCapacity,
                        ref sum);
                }

                _incidentConductances[voxelIndex] = sum;
            }
        }
    }

    /// <summary>
    ///     Gathers the net energy delta of each voxel from all six neighbors directly. It reads the incident
    ///     conductances that <see cref="GatherIncidentConductanceAction" /> completed in the previous phase.
    /// </summary>
    /// <remarks>
    ///     The order in which each voxel adds its terms is the same as in the conductance gather above. The transfer
    ///     term is antisymmetric, not symmetric. When the action subtracts the same current-to-neighbor transfer for
    ///     each direction, it gives the same result as two scatter-form updates. One is the voxel's own
    ///     <c>-= heatTransfer</c> for the forward (+X/+Y/+Z) edges. The other is its <c>+= heatTransfer</c> from a
    ///     -X/-Y/-Z neighbor's forward edge. The two updates agree because the transfer from that neighbor to this
    ///     voxel is the bit-negation of the transfer from this voxel to that neighbor.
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
                        in grid,
                        thermalConductance,
                        position + Int3.NegZ,
                        NegZSlot,
                        voxelIndex,
                        temperature,
                        heatCapacity,
                        incident,
                        ref sum);
                }

                AccumulateFluxGather(
                    in grid,
                    thermalConductance,
                    position + Int3.NegY,
                    NegYSlot,
                    voxelIndex,
                    temperature,
                    heatCapacity,
                    incident,
                    ref sum);

                AccumulateFluxGather(
                    in grid,
                    thermalConductance,
                    position + Int3.NegX,
                    NegXSlot,
                    voxelIndex,
                    temperature,
                    heatCapacity,
                    incident,
                    ref sum);

                AccumulateFluxGather(
                    in grid,
                    thermalConductance,
                    position + Int3.PosX,
                    PosXSlot,
                    voxelIndex,
                    temperature,
                    heatCapacity,
                    incident,
                    ref sum);

                AccumulateFluxGather(
                    in grid,
                    thermalConductance,
                    position + Int3.PosY,
                    PosYSlot,
                    voxelIndex,
                    temperature,
                    heatCapacity,
                    incident,
                    ref sum);

                if (hasDepth)
                {
                    AccumulateFluxGather(
                        in grid,
                        thermalConductance,
                        position + Int3.PosZ,
                        PosZSlot,
                        voxelIndex,
                        temperature,
                        heatCapacity,
                        incident,
                        ref sum);
                }

                _energyDeltas[voxelIndex] = sum;
            }
        }
    }

    private readonly struct ApplyHeatAction(AtmosChunkWriter writer, Joule64[] energyDeltas) : IParallelRangeAction
    {
        public void Invoke(int start, int end)
        {
            writer.ApplyHeat(start, end, energyDeltas);
        }
    }

    /// <summary>
    ///     Holds the spans of one chunk that the diffusion loops read. The loops get them one time for each run
    ///     of voxels.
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
        ///     Then the two outputs are zero.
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
        ///     Finds the in-chunk voxel at <paramref name="position" /> when it is not solid or void and the face
        ///     to it is not blocked.
        /// </summary>
        /// <param name="position">The neighbour's position.</param>
        /// <param name="voxelIndex">The voxel that has this neighbor.</param>
        /// <param name="slot">The direction slot from <paramref name="voxelIndex" /> to the neighbour.</param>
        /// <param name="index">The neighbour's flat index.</param>
        /// <remarks>
        ///     A blocked face conducts no heat, as a face against a solid voxel does not. A face with a permeability
        ///     less than 1 conducts the full quantity. The face rule is symmetric, so the scatter and gather forms
        ///     ignore the same edges.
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