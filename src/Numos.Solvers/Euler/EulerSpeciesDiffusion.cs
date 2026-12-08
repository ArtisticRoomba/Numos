using Numos.API;
using Numos.CoreSim;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     The species diffusion pass of the <c>euler-flow</c> stage: the legacy intra-chunk kernel over every active
///     chunk's written-back fields, then the same exchange across the faces between active chunks.
/// </summary>
/// <remarks>
///     <para>
///         The sweeps move species only with the bulk flow, so two gases at equal pressure on either side of a
///         doorway would never mix without this pass. Inside a chunk it is <see cref="SpeciesDiffusionKernel" />
///         run on the chunk fields after the write-back, so a chunk at rest diffuses bit for bit what the
///         <c>advection</c> stage would. Diffusion swaps species at equal pressure and carries no bulk momentum, so
///         the momentum arrays are left alone. <see cref="SpeciesDiffusionKernel.ApplyDeltas" /> rebuilds
///         temperature, heat capacity, and pressure.
///     </para>
///     <para>
///         Faces between chunks are handled the way the sweeps handle them: for every open face between two
///         active chunks, both sides evaluate the per-source amount of both cells from the same live fields, and
///         each applies the net to its own cell. The two evaluations are the same bits and
///         <c>fl(x − y) = −fl(y − x)</c>, so the mole exchange is exactly antisymmetric without a reserve-and-merge
///         pass. The energy is not one shared face term. Cell A adds <c>q_B · Cv · (T_B − T_A)</c> and cell B adds
///         <c>q_A · Cv · (T_A − T_B)</c>, so the energy balance holds through each cell's new heat capacity, up to
///         the float rounding of its new temperature. A face into a chunk that is not active exchanges nothing and
///         does not wake it. A void voxel across a chunk face is a sink, as it is inside a chunk.
///     </para>
///     <para>
///         The face amounts are computed for every chunk before any chunk applies them, because the cells a chunk
///         writes are the cells its neighbour reads. Each phase runs in parallel over the active chunks: compute
///         writes only its own chunk's record buffer and apply only its own chunk's cells, so neither depends on
///         which worker runs what. Boundary work is a surface, so it is not tiled below one item per chunk.
///     </para>
/// </remarks>
internal static class EulerSpeciesDiffusion
{
    /// <summary>
    ///     The largest channel map, in ints, that <see cref="ComputeBoundary" /> keeps on the stack.
    ///     A chunk with more than 85 gas channels takes an array instead.
    /// </summary>
    private const int MaximumStackChannelMapLength = 1024;

    /// <summary>
    ///     Runs the whole pass over the active set. Tick thread only, after every chunk has been written back.
    /// </summary>
    /// <param name="active">The active workspaces, in canonical order.</param>
    /// <param name="activeCount">How many of <paramref name="active" /> are bound this tick.</param>
    /// <param name="workerCount">The worker count the schedule arithmetic uses.</param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <param name="deltaTime">The gas time the diffusion covers.</param>
    /// <remarks>
    ///     Two schedules, as in the sweeps. With at least as many active chunks as workers, one item per chunk runs
    ///     the kernel's three phases back to back. Otherwise the active voxels are tiled and each phase runs over
    ///     every tile behind a barrier, because the gather reads neighbouring voxels' transfer amounts. Both
    ///     schedules call the same kernel methods over the same ranges in the same phase order, so they produce
    ///     the same bits.
    /// </remarks>
    internal static void Run(
        EulerChunkWorkspace[] active, int activeCount, int workerCount, TransportConfig config,
        Second deltaTime)
    {
        if (activeCount == 0)
            return;

        VoxelWorkItem[]? workItems = null;
        try
        {
            workItems = VoxelTiling.Plan(new ActiveAirCounts(active), activeCount, workerCount, out int workItemCount);
            if (workItems == null)
            {
                AtmosParallel.Run(activeCount, new DiffuseChunkAction(active, config, deltaTime));
            }
            else
            {
                AtmosParallel.Run(activeCount, new InitializeAction(active));
                AtmosParallel.Run(workItemCount, new ResolveAndPrepareAction(active, workItems, config, deltaTime));
                AtmosParallel.Run(workItemCount, new GatherAction(active, workItems, config));
                AtmosParallel.Run(workItemCount, new ApplyAction(active, workItems));
            }

            for (int index = 0; index < activeCount; index++)
                active[index].Diffusion.Writer.Complete();

            AtmosParallel.Run(activeCount, new ComputeBoundaryAction(active, config, deltaTime));
            AtmosParallel.Run(activeCount, new ApplyBoundaryAction(active));
        }
        finally
        {
            if (workItems != null)
                VoxelTiling.Return(workItems);
        }
    }

    /// <summary>
    ///     Prepares the kernel's retained scratch for one chunk, sized for the channel count after the write-back,
    ///     and opens the chunk's writer.
    /// </summary>
    private static void Initialize(EulerChunkWorkspace workspace)
    {
        workspace.Diffusion.InitializeRetained(workspace.Chunk, workspace.RestrictedFaces);
        workspace.Diffusion.Writer = workspace.Chunk.Solver.BeginWrite([]);
    }

    /// <summary>
    ///     Classifies the in-chunk neighbours of one tile of voxels and fixes their transfer amounts.
    /// </summary>
    private static void ResolveAndPrepare(
        EulerChunkWorkspace workspace, int start, int length, TransportConfig config, Second deltaTime)
    {
        ref DiffusionWorkspace diffusion = ref workspace.Diffusion;
        ClassifyNeighbors(workspace.Chunk, workspace.OpenMask, workspace.VoidMask, ref diffusion, start, length);
        if (diffusion.RestrictedFaces)
            CopyFaceFactors(workspace.FaceFactors, ref diffusion, start, length);

        SpeciesDiffusionKernel.PrepareDiffusion(ref diffusion, start, length, config, deltaTime);
    }

    /// <summary>
    ///     Fills the neighbour kinds, indices, and counts of one tile of voxels from the face masks.
    /// </summary>
    /// <param name="chunk">The chunk that owns the tile.</param>
    /// <param name="openMask">The open-face bits that <see cref="EulerFaceTopology.Build" /> filled for the tick.</param>
    /// <param name="voidMask">The void-face bits that <see cref="EulerFaceTopology.Build" /> filled for the tick.</param>
    /// <param name="diffusion">The workspace that receives the kinds, indices, and counts.</param>
    /// <param name="start">The first active-air index of the tile.</param>
    /// <param name="length">The number of active-air indices in the tile.</param>
    /// <remarks>
    ///     <para>
    ///         An open bit is an air neighbour and a void bit is a void neighbour. Any other face is blocked. This
    ///         gives the kinds that <see cref="AtmosSolverChunk.ResolveNeighbors" /> gives from the room map,
    ///         except that a face <see cref="EulerFaceTopology.IsFaceOpen" /> declined is blocked. Diffusion then
    ///         follows the same topology as the flow.
    ///     </para>
    ///     <para>
    ///         Faces that leave the chunk are blocked here, and the boundary exchange handles them.
    ///         The masks also hold bits for those faces, so the chunk edge decides.
    ///     </para>
    ///     <para>
    ///         A blocked slot keeps its old index, because nothing reads the index of a blocked slot.
    ///     </para>
    /// </remarks>
    internal static void ClassifyNeighbors(
        TransportChunk chunk, byte[] openMask, byte[] voidMask, ref DiffusionWorkspace diffusion, int start, int length)
    {
        Int3 last = chunk.Dimensions - new Int3(1, 1, 1);
        int rowStride = chunk.Width;
        int slabStride = chunk.Width * chunk.Height;
        Span<int> offsets = [-1, 1, -rowStride, rowStride, -slabStride, slabStride];
        ReadOnlySpan<ushort> activeAir = chunk.Solver.ActiveAirIndices;

        int end = start + length;
        for (int activeIndex = start; activeIndex < end; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int slotBase = activeIndex * FaceDirections.Count;
            Int3 position = chunk.GetXyzInt3(voxelIndex);
            byte open = openMask[voxelIndex];
            byte sink = voidMask[voxelIndex];

            int count = 0;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                AtmosVoxelNeighborKind kind = AtmosVoxelNeighborKind.Blocked;
                if (!EulerFaceTopology.IsOnEdge(position, last, direction))
                {
                    if (EulerFaceTopology.IsOpen(open, direction))
                        kind = AtmosVoxelNeighborKind.Air;
                    else if (EulerFaceTopology.IsVoid(sink, direction))
                        kind = AtmosVoxelNeighborKind.Void;
                }

                diffusion.NeighborKinds[slotBase + direction] = kind;
                if (kind == AtmosVoxelNeighborKind.Blocked)
                    continue;

                diffusion.NeighborIndices[slotBase + direction] = (ushort)(voxelIndex + offsets[direction]);
                count++;
            }

            diffusion.NeighborCounts[voxelIndex] = count;
        }
    }

    /// <summary>
    ///     Copies the face factors of one tile of voxels from the workspace's per-voxel layout into the kernel's
    ///     per-active-index layout.
    /// </summary>
    /// <remarks>
    ///     All six slots are copied. The kernel reads only the air and void slots, and
    ///     <see cref="EulerChunkWorkspace.FaceFactors" /> holds their factors whatever <see cref="ClassifyNeighbors" />
    ///     made of a chunk-edge face.
    /// </remarks>
    private static void CopyFaceFactors(
        Scalar[] faceFactors, ref DiffusionWorkspace diffusion, int start, int length)
    {
        ReadOnlySpan<ushort> activeAir = diffusion.Chunk.Solver.ActiveAirIndices;
        int end = start + length;
        for (int activeIndex = start; activeIndex < end; activeIndex++)
        {
            Array.Copy(
                faceFactors, activeAir[activeIndex] * FaceDirections.Count, diffusion.FaceFactors,
                activeIndex * FaceDirections.Count, FaceDirections.Count);
        }
    }

    /// <summary>
    ///     Records the net exchange of every boundary voxel of one chunk with its active neighbours.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Reads live fields of this chunk and its neighbours and writes only this chunk's
    ///         <see cref="EulerBoundaryExchange" />. Neighbour fields are stable because no apply phase has started.
    ///     </para>
    ///     <para>
    ///         Only the faces toward a registered chunk are walked, because <see cref="EulerFaceTopology.Build" />
    ///         sets edge bits only there. The walk visits voxels in ascending flat index, the order of the active-air
    ///         list. <see cref="ApplyBoundary" /> creates missing gas channels in record order, so the order decides
    ///         the channel layout. An edge or corner voxel is visited once and records all its faces together.
    ///     </para>
    /// </remarks>
    private static void ComputeBoundary(
        EulerChunkWorkspace workspace, TransportConfig config, Second deltaTime)
    {
        TransportChunk chunk = workspace.Chunk;
        EulerBoundaryExchange exchange = workspace.Boundary;
        exchange.Clear();

        bool negX = workspace.NeighborChunks[0] != null;
        bool posX = workspace.NeighborChunks[1] != null;
        bool negY = workspace.NeighborChunks[2] != null;
        bool posY = workspace.NeighborChunks[3] != null;
        bool negZ = workspace.NeighborChunks[4] != null;
        bool posZ = workspace.NeighborChunks[5] != null;
        if (!(negX || posX || negY || posY || negZ || posZ))
            return;

        Int3 last = chunk.Dimensions - new Int3(1, 1, 1);
        Metre voxelEdge = SpeciesDiffusionKernel.GetVoxelEdge(config.VoxelVolume);

        AtmosSolverChunk view = chunk.Solver;
        var neighbors = new NeighborViews(workspace.NeighborWorkspaces);
        int stride = view.ColumnCount;
        for (int direction = 0; direction < FaceDirections.Count; direction++)
        {
            if (workspace.NeighborWorkspaces[direction] != null)
                stride = Math.Max(stride, neighbors[direction].ColumnCount);
        }

        int scratchLength = FaceGasChannels.GetScratchLength(stride);
        Span<int> scratch = scratchLength <= MaximumStackChannelMapLength
            ? stackalloc int[scratchLength]
            : new int[scratchLength];

        var channels = new FaceGasChannels(view, stride, scratch);

        int width = chunk.Width;
        for (int z = 0; z <= last.Z; z++)
        {
            for (int y = 0; y <= last.Y; y++)
            {
                int rowStart = (z * chunk.Height + y) * width;

                // A row on a walked Y or Z face lies wholly on it.
                // Any other row touches the walked faces only at its ends.
                if ((z == 0 && negZ) || (z == last.Z && posZ) || (y == 0 && negY) || (y == last.Y && posY))
                {
                    for (int x = 0; x < width; x++)
                    {
                        ComputeBoundaryVoxel(
                            workspace, in view, in neighbors, (ushort)(rowStart + x), new Int3(x, y, z), last,
                            ref channels, config, voxelEdge, deltaTime);
                    }
                }
                else if (negX || posX)
                {
                    // Visiting an end whose face is not walked is harmless, because it has no edge bit to record.
                    ComputeBoundaryVoxel(
                        workspace, in view, in neighbors, (ushort)rowStart, new Int3(0, y, z), last, ref channels,
                        config, voxelEdge, deltaTime);
                    if (last.X > 0)
                    {
                        ComputeBoundaryVoxel(
                            workspace, in view, in neighbors, (ushort)(rowStart + last.X), new Int3(last.X, y, z),
                            last, ref channels, config, voxelEdge, deltaTime);
                    }
                }
            }
        }
    }

    /// <summary>
    ///     Records one boundary voxel's exchange across every chunk face it sits on, in direction order, as one
    ///     record with one energy delta. A voxel with no open or void face out of the chunk records nothing.
    /// </summary>
    private static void ComputeBoundaryVoxel(
        EulerChunkWorkspace workspace, scoped in AtmosSolverChunk view, scoped in NeighborViews neighbors,
        ushort voxelIndex, Int3 position, Int3 last, scoped ref FaceGasChannels channels, TransportConfig config,
        Metre voxelEdge, Second deltaTime)
    {
        // Masks are zero off the active-air list, so this also skips solid and void voxels.
        byte open = workspace.OpenMask[voxelIndex];
        byte sink = workspace.VoidMask[voxelIndex];
        if ((open | sink) == 0)
            return;

        TransportChunk chunk = workspace.Chunk;
        EulerBoundaryExchange exchange = workspace.Boundary;
        bool begun = false;
        Joule64 energyDelta = 0d;
        for (int direction = 0; direction < FaceDirections.Count; direction++)
        {
            if (!EulerFaceTopology.IsOnEdge(position, last, direction))
                continue;

            bool toNeighbor;
            if (EulerFaceTopology.IsOpen(open, direction))
            {
                if (workspace.NeighborWorkspaces[direction] == null)
                    continue;

                toNeighbor = true;
            }
            else if (EulerFaceTopology.IsVoid(sink, direction))
            {
                toNeighbor = false;
            }
            else
            {
                continue;
            }

            if (!begun)
            {
                exchange.BeginVoxel(voxelIndex);
                begun = true;
            }

            AtmosSolverChunk neighborView = toNeighbor ? neighbors[direction] : default;
            Scalar faceFactor = workspace.RestrictedFaces
                ? workspace.FaceFactors[voxelIndex * FaceDirections.Count + direction]
                : 1f;

            ExchangeFace(
                in view, voxelIndex, toNeighbor, in neighborView,
                EulerFaceTopology.NeighborIndexAcrossFace(chunk, voxelIndex, direction),
                toNeighbor ? channels.OwnToNeighbor(direction, in neighborView) : default,
                toNeighbor ? channels.NeighborToOwn(direction, in neighborView) : default,
                workspace.RestrictedFaces, faceFactor, config, voxelEdge, deltaTime, exchange, ref energyDelta);
        }

        if (begun)
            exchange.EndVoxel(energyDelta);
    }

    /// <summary>
    ///     Records one face of one cell: a deposit of each of the neighbour's gases and a debit of each of the
    ///     cell's own. The energy is each deposit's <c>n · Cv · (T_neighbour − T_cell)</c>.
    /// </summary>
    /// <param name="chunk">The chunk owning the cell.</param>
    /// <param name="voxelIndex">The cell.</param>
    /// <param name="toNeighbor">Whether the face meets an active chunk. Otherwise it is a void face.</param>
    /// <param name="neighborChunk">The active chunk across the face. Not read for a void face.</param>
    /// <param name="neighborIndex">The cell across the face, in <paramref name="neighborChunk" />.</param>
    /// <param name="ownToNeighbor">
    ///     The channel of <paramref name="neighborChunk" /> for each channel of <paramref name="chunk" />, or -1.
    ///     Empty for a void face.
    /// </param>
    /// <param name="neighborToOwn">
    ///     The channel of <paramref name="chunk" /> for each channel of <paramref name="neighborChunk" />, or -1.
    ///     Empty for a void face.
    /// </param>
    /// <param name="restricted">
    ///     Whether to scale each gas's amounts by <see cref="TransportPhysics.EffectiveFaceFactor" />.
    /// </param>
    /// <param name="faceFactor">The face factor <c>k</c>. Read only when <paramref name="restricted" /> is set.</param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <param name="voxelEdge">The voxel edge from <see cref="SpeciesDiffusionKernel.GetVoxelEdge" />.</param>
    /// <param name="deltaTime">The gas time the amounts cover.</param>
    /// <param name="exchange">The record buffer of <paramref name="chunk" />.</param>
    /// <param name="energyDelta">The cell's running energy delta.</param>
    /// <remarks>
    ///     <para>
    ///         Each amount is <see cref="TransportPhysics.DiffusedMoles" /> of one cell alone. Suppression
    ///         follows the gather: a deposit below <see cref="TransportSchedule.MinimumTrackedMoles" /> into a
    ///         cell that would stay below it is dropped and the payer keeps it. Both sides test the same two cells,
    ///         so the neighbour drops exactly the deposits this cell refunds, and the net for a gas is
    ///         <c>q_neighbour − q_own</c> here and <c>q_own − q_neighbour</c> there, exact negatives.
    ///     </para>
    ///     <para>
    ///         The cell's own channels come first, in channel order, then the neighbour's gases this chunk has no
    ///         channel for. The neighbour walks its channels in a different order, which changes nothing because
    ///         each gas's amount depends on one cell only.
    ///     </para>
    ///     <para>
    ///         A void face pays the cell's amount of every gas into the sink without the suppression test, since
    ///         nothing receives it.
    ///     </para>
    ///     <para>
    ///         A restricted face scales each amount by the gas's effective factor before the suppression test, as the
    ///         in-chunk gather does. Both sides read the same <c>k</c> and the same gas factor, so the net stays an
    ///         exact negative of the neighbour's.
    ///     </para>
    /// </remarks>
    private static void ExchangeFace(
        scoped in AtmosSolverChunk chunk, ushort voxelIndex, bool toNeighbor,
        scoped in AtmosSolverChunk neighborChunk, ushort neighborIndex,
        ReadOnlySpan<int> ownToNeighbor, ReadOnlySpan<int> neighborToOwn, bool restricted, Scalar faceFactor,
        TransportConfig config, Metre voxelEdge, Second deltaTime, EulerBoundaryExchange exchange,
        ref Joule64 energyDelta)
    {
        Kelvin temperature = config.GetValidatedTemp(chunk.Temperature[voxelIndex]);
        Pascal pressure = chunk.Pressure[voxelIndex];
        PerSquareMetre factor = pressure > 0f
            ? SpeciesDiffusionKernel.EnvironmentFactor(config, pressure, temperature, voxelEdge)
            : 0f;

        if (!toNeighbor)
        {
            int ownColumns = chunk.ColumnCount;
            for (int gas = 0; gas < ownColumns; gas++)
            {
                Mole moles = chunk.ColumnMoles(gas)[voxelIndex];
                if (moles <= 0f)
                    continue;

                int gasId = chunk.GetColumnGasId(gas);
                Mole debit = TransportPhysics.DiffusedMoles(config.GetDiffusionCoefficient(gasId), factor, moles, deltaTime);
                if (restricted)
                    debit *= GasFaceFactor(faceFactor, gasId, config);

                if (debit == 0f)
                    continue;

                exchange.Add(gasId, -debit);
            }

            return;
        }

        Kelvin neighborTemperature = config.GetValidatedTemp(neighborChunk.Temperature[neighborIndex]);
        Pascal neighborPressure = neighborChunk.Pressure[neighborIndex];
        PerSquareMetre neighborFactor = neighborPressure > 0f
            ? SpeciesDiffusionKernel.EnvironmentFactor(config, neighborPressure, neighborTemperature, voxelEdge)
            : 0f;

        Kelvin64 temperatureDifference = (Kelvin64)neighborTemperature - temperature;

        int columnCount = chunk.ColumnCount;
        for (int gas = 0; gas < columnCount; gas++)
        {
            int gasId = chunk.GetColumnGasId(gas);
            Mole moles = chunk.ColumnMoles(gas)[voxelIndex];
            int neighborChannel = ownToNeighbor[gas];
            Mole neighborMoles = neighborChannel >= 0 ? neighborChunk.ColumnMoles(neighborChannel)[neighborIndex] : 0f;
            SquareMetrePerSecond diffusivity = config.GetDiffusionCoefficient(gasId);
            Scalar gasFaceFactor = restricted ? GasFaceFactor(faceFactor, gasId, config) : 1f;
            Mole debit = Amount(diffusivity, factor, moles, neighborMoles, gasFaceFactor, deltaTime);
            Mole deposit = Amount(diffusivity, neighborFactor, neighborMoles, moles, gasFaceFactor, deltaTime);
            Record(gasId, deposit, debit, temperatureDifference, config, exchange, ref energyDelta);
        }

        int neighborColumns = neighborChunk.ColumnCount;
        for (int gas = 0; gas < neighborColumns; gas++)
        {
            if (neighborToOwn[gas] >= 0)
                continue;

            int gasId = neighborChunk.GetColumnGasId(gas);
            Mole deposit = Amount(
                config.GetDiffusionCoefficient(gasId), neighborFactor, neighborChunk.ColumnMoles(gas)[neighborIndex], 0f,
                restricted ? GasFaceFactor(faceFactor, gasId, config) : 1f, deltaTime);

            Record(gasId, deposit, 0f, temperatureDifference, config, exchange, ref energyDelta);
        }
    }

    /// <summary>
    ///     The amount a source cell sends across one face, zero when the source has none of the gas or the
    ///     suppression rule drops the deposit.
    /// </summary>
    /// <remarks>
    ///     An open face passes <paramref name="gasFaceFactor" /> as exactly 1, and the product keeps the bits of the
    ///     unscaled amount.
    /// </remarks>
    private static Mole Amount(
        SquareMetrePerSecond diffusivity, PerSquareMetre sourceFactor, Mole sourceMoles, Mole destinationMoles,
        Scalar gasFaceFactor, Second deltaTime)
    {
        if (sourceMoles <= 0f || sourceFactor == 0f)
            return 0f;

        Mole molesDiffused =
            TransportPhysics.DiffusedMoles(diffusivity, sourceFactor, sourceMoles, deltaTime) * gasFaceFactor;
        return SpeciesDiffusionKernel.IsSuppressed(molesDiffused, destinationMoles) ? 0f : molesDiffused;
    }

    /// <summary>
    ///     The fraction of an open face's diffusion that one gas gets through a face with factor
    ///     <paramref name="faceFactor" />.
    /// </summary>
    private static Scalar GasFaceFactor(Scalar faceFactor, int gasId, TransportConfig config)
    {
        return TransportPhysics.EffectiveFaceFactor(faceFactor, config.GetGrahamFactor(gasId));
    }

    /// <summary>
    ///     Appends the net of one gas on one face, and adds the energy of the deposit relative to the cell's own
    ///     temperature. An exactly zero net is skipped, and the neighbour skips it by the same test.
    /// </summary>
    /// <remarks>
    ///     The debit leaves at the cell's own temperature, so it adds no energy.
    /// </remarks>
    private static void Record(
        int gasId, Mole deposit, Mole debit, Kelvin64 temperatureDifference,
        TransportConfig config, EulerBoundaryExchange exchange, ref Joule64 energyDelta)
    {
        Mole net = deposit - debit;
        if (net == 0f)
            return;

        exchange.Add(gasId, net);
        JoulePerMoleKelvin molarHeatCapacity = config.GetMolarHeatCapacityAtConstantVolume(gasId);
        energyDelta += (Mole64)deposit * molarHeatCapacity * temperatureDifference;
    }

    /// <summary>
    ///     Commits one chunk's recorded exchange to its own cells through a writer, which rebuilds their temperature,
    ///     heat capacity, and pressure the way <see cref="SpeciesDiffusionKernel.ApplyDeltas" /> does.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A deposit of a gas the chunk has no channel for creates one, in record order. Suppression guarantees
    ///         such a deposit is a tracked amount, so diffusion never grows a channel for a trace.
    ///     </para>
    ///     <para>
    ///         Each voxel's records are summed per gas in float, in record order, and the voxel is then committed
    ///         once, so a voxel on an edge or a corner rounds its faces' nets together before they reach its moles.
    ///     </para>
    /// </remarks>
    private static void ApplyBoundary(EulerChunkWorkspace workspace)
    {
        EulerBoundaryExchange exchange = workspace.Boundary;
        if (exchange.VoxelCount == 0)
            return;

        AtmosChunkWriter writer = workspace.Chunk.Solver.BeginWrite(exchange.GasIds.AsSpan(0, exchange.RecordCount));
        AtmosSolverChunk chunk = workspace.Chunk.Solver;
        ReadOnlySpan<int> columnOfGas = exchange.MapColumns(in chunk);
        Span<Mole> voxelDeltas = exchange.VoxelDeltas(chunk.ColumnCount);
        int next = 0;
        for (int entry = 0; entry < exchange.VoxelCount; entry++)
        {
            int end = exchange.RecordEnds[entry];
            voxelDeltas.Clear();
            for (; next < end; next++)
                voxelDeltas[columnOfGas[exchange.GasIds[next]]] += exchange.MoleDeltas[next];

            writer.ApplyVoxel(exchange.Voxels[entry], voxelDeltas, exchange.EnergyDeltas[entry]);
        }

        writer.Complete();
    }

    private readonly struct ActiveAirCounts(EulerChunkWorkspace[] active) : IActiveAirCounts
    {
        public int GetActiveAirCount(int index)
        {
            return active[index].Chunk.ActiveAirCount;
        }
    }

    private readonly struct DiffuseChunkAction(
        EulerChunkWorkspace[] active, TransportConfig config, Second deltaTime) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            EulerChunkWorkspace workspace = active[index];
            int activeAirCount = workspace.Chunk.ActiveAirCount;
            Initialize(workspace);
            ResolveAndPrepare(workspace, 0, activeAirCount, config, deltaTime);
            SpeciesDiffusionKernel.GatherDiffusionDeltas(ref workspace.Diffusion, 0, activeAirCount, config);
            SpeciesDiffusionKernel.ApplyDeltas(ref workspace.Diffusion, 0, activeAirCount);
        }
    }

    private readonly struct InitializeAction(EulerChunkWorkspace[] active) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            Initialize(active[index]);
        }
    }

    private readonly struct ResolveAndPrepareAction(
        EulerChunkWorkspace[] active, VoxelWorkItem[] items, TransportConfig config,
        Second deltaTime) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem item = items[index];
            ResolveAndPrepare(active[item.WorkspaceIndex], item.Start, item.Length, config, deltaTime);
        }
    }

    private readonly struct GatherAction(
        EulerChunkWorkspace[] active, VoxelWorkItem[] items, TransportConfig config) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem item = items[index];
            SpeciesDiffusionKernel.GatherDiffusionDeltas(
                ref active[item.WorkspaceIndex].Diffusion, item.Start, item.Length, config);
        }
    }

    private readonly struct ApplyAction(EulerChunkWorkspace[] active, VoxelWorkItem[] items) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem item = items[index];
            SpeciesDiffusionKernel.ApplyDeltas(ref active[item.WorkspaceIndex].Diffusion, item.Start, item.Length);
        }
    }

    private readonly struct ComputeBoundaryAction(
        EulerChunkWorkspace[] active, TransportConfig config, Second deltaTime) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            ComputeBoundary(active[index], config, deltaTime);
        }
    }

    private readonly struct ApplyBoundaryAction(EulerChunkWorkspace[] active) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            ApplyBoundary(active[index]);
        }
    }
}

/// <summary>
///     One chunk's recorded cross-chunk diffusion for the tick: per touched voxel, its energy delta and a run of
///     (gas id, mole delta) records, in the order they are applied.
/// </summary>
/// <remarks>
///     Records rather than per-voxel-per-gas arrays because the exchange touches a surface, not a volume, and a
///     deposit can be of a gas the chunk has no channel for yet. The arrays grow on demand and stay with the
///     pooled workspace.
/// </remarks>
internal sealed class EulerBoundaryExchange
{
    public Joule64[] EnergyDeltas = [];
    public int[] GasIds = [];
    public Mole[] MoleDeltas = [];
    public int RecordCount;
    public int[] RecordEnds = [];
    public int VoxelCount;
    public ushort[] Voxels = [];
    private int[] _columnOfGas = [];
    private int _recordStart;
    private Mole[] _voxelDeltas = [];

    public void Clear()
    {
        VoxelCount = 0;
        RecordCount = 0;
    }

    public void BeginVoxel(ushort voxelIndex)
    {
        if (VoxelCount == Voxels.Length)
        {
            int capacity = Math.Max(16, VoxelCount * 2);
            Array.Resize(ref Voxels, capacity);
            Array.Resize(ref EnergyDeltas, capacity);
            Array.Resize(ref RecordEnds, capacity);
        }

        Voxels[VoxelCount] = voxelIndex;
        _recordStart = RecordCount;
    }

    public void Add(int gasId, Mole moleDelta)
    {
        if (RecordCount == GasIds.Length)
        {
            int capacity = Math.Max(32, RecordCount * 2);
            Array.Resize(ref GasIds, capacity);
            Array.Resize(ref MoleDeltas, capacity);
        }

        GasIds[RecordCount] = gasId;
        MoleDeltas[RecordCount] = moleDelta;
        RecordCount++;
    }

    /// <summary>
    ///     Closes the voxel begun by <see cref="BeginVoxel" />. A voxel with no records is dropped.
    /// </summary>
    public void EndVoxel(Joule64 energyDelta)
    {
        if (RecordCount == _recordStart)
            return;

        EnergyDeltas[VoxelCount] = energyDelta;
        RecordEnds[VoxelCount] = RecordCount;
        VoxelCount++;
    }

    /// <summary>
    ///     Returns a table from gas ID to channel of <paramref name="chunk" />, indexed by gas ID.
    /// </summary>
    /// <remarks>
    ///     Only the IDs of the chunk's channels hold their channel. Every other entry is left from an earlier chunk,
    ///     so call this after every recorded gas has a channel.
    /// </remarks>
    public ReadOnlySpan<int> MapColumns(scoped in AtmosSolverChunk chunk)
    {
        int largestId = -1;
        int columnCount = chunk.ColumnCount;
        for (int channel = 0; channel < columnCount; channel++)
            largestId = Math.Max(largestId, chunk.GetColumnGasId(channel));

        if (largestId >= _columnOfGas.Length)
            Array.Resize(ref _columnOfGas, Math.Max(16, largestId + 1));

        for (int channel = 0; channel < columnCount; channel++)
            _columnOfGas[chunk.GetColumnGasId(channel)] = channel;

        return _columnOfGas;
    }

    /// <summary>
    ///     Returns scratch for one voxel's mole deltas, one per channel.
    /// </summary>
    public Span<Mole> VoxelDeltas(int columnCount)
    {
        if (columnCount > _voxelDeltas.Length)
            _voxelDeltas = new Mole[Math.Max(8, columnCount)];

        return _voxelDeltas.AsSpan(0, columnCount);
    }
}

/// <summary>
///     The live views of the active neighbours of one workspace, indexed by direction slot. A slot without an active
///     neighbour holds a default view, which must not be read.
/// </summary>
internal readonly ref struct NeighborViews
{
    private readonly AtmosSolverChunk _negX;
    private readonly AtmosSolverChunk _posX;
    private readonly AtmosSolverChunk _negY;
    private readonly AtmosSolverChunk _posY;
    private readonly AtmosSolverChunk _negZ;
    private readonly AtmosSolverChunk _posZ;

    internal NeighborViews(EulerChunkWorkspace?[] neighbors)
    {
        _negX = ViewOf(neighbors[0]);
        _posX = ViewOf(neighbors[1]);
        _negY = ViewOf(neighbors[2]);
        _posY = ViewOf(neighbors[3]);
        _negZ = ViewOf(neighbors[4]);
        _posZ = ViewOf(neighbors[5]);
    }

    internal AtmosSolverChunk this[int direction] => direction switch
    {
        0 => _negX,
        1 => _posX,
        2 => _negY,
        3 => _posY,
        4 => _negZ,
        _ => _posZ
    };

    private static AtmosSolverChunk ViewOf(EulerChunkWorkspace? workspace)
    {
        return workspace == null ? default : workspace.Chunk.Solver;
    }
}
