using Numos.API;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     The species diffusion pass of the <c>euler-flow</c> stage: the legacy intra-chunk kernel on the written-back
///     fields of each active chunk, then the same exchange across the faces between active chunks.
/// </summary>
/// <remarks>
///     <para>
///         The sweeps move species only with the bulk flow. Without this pass, two gases at equal pressure on the two
///         sides of a doorway do not mix. In a chunk, the pass runs <see cref="SpeciesDiffusionKernel" /> on the chunk
///         fields after the write-back. Thus, a chunk at rest diffuses the same bits as the <c>advection</c> stage.
///         Diffusion interchanges species at equal pressure and moves no bulk momentum, so the pass does not change the
///         momentum arrays. <see cref="SpeciesDiffusionKernel.ApplyDeltas" /> calculates the temperature, heat
///         capacity, and pressure again.
///     </para>
///     <para>
///         The pass uses the procedure of the sweeps for faces between chunks. For each open face between two active
///         chunks, the two sides calculate the per-source quantity of the two cells from the same live fields. Each
///         side applies the net to its own cell. The two calculations give the same bits, and
///         <c>
///             fl(x − y) = −fl(y −
///             x)
///         </c>
///         , so the mole exchange is fully antisymmetric without a reserve-and-merge pass. The energy is not one
///         shared face term. Cell A adds <c>q_B · Cv · (T_B − T_A)</c>, and cell B adds <c>q_A · Cv · (T_A − T_B)</c>.
///         The energy balance stays correct through the new heat capacity of each cell, with a maximum error of the
///         float rounding of its new temperature. The pass does no exchange across a face into a chunk that is not
///         active, and does not wake that chunk. A void voxel across a chunk face is a sink, as it is in a chunk.
///     </para>
///     <para>
///         The pass calculates the face quantities for all chunks before a chunk applies them, because the cells that a
///         chunk writes are the cells that its neighbour reads. Each phase runs in parallel on the active chunks. The
///         compute phase writes only the record buffer of its own chunk, and the apply phase writes only the cells of
///         its own chunk. Thus, the result does not change with the worker that runs each item. The boundary work is on
///         a surface, so the pass does not divide it into tiles smaller than one item for each chunk.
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
    ///     Prepares the kept scratch data of the kernel for one chunk, with the size for the channel count after the
    ///     write-back, and opens the writer of the chunk.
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
        ref var diffusion = ref workspace.Diffusion;
        ClassifyNeighbors(workspace.Chunk, workspace.OpenMask, workspace.VoidMask, ref diffusion, start, length);
        if (diffusion.RestrictedFaces)
            CopyFaceFactors(workspace.FaceFactors, ref diffusion, start, length);

        SpeciesDiffusionKernel.PrepareDiffusion(ref diffusion, start, length, config, deltaTime);
    }

    /// <summary>
    ///     Fills the neighbour types, indices, and counts of one tile of voxels from the face masks.
    /// </summary>
    /// <param name="chunk">The chunk that owns the tile.</param>
    /// <param name="openMask">The open-face bits that <see cref="EulerFaceTopology.Build" /> filled for the tick.</param>
    /// <param name="voidMask">The void-face bits that <see cref="EulerFaceTopology.Build" /> filled for the tick.</param>
    /// <param name="diffusion">The workspace that receives the types, indices, and counts.</param>
    /// <param name="start">The first active-air index of the tile.</param>
    /// <param name="length">The number of active-air indices in the tile.</param>
    /// <remarks>
    ///     <para>
    ///         An open bit is an air neighbour and a void bit is a void neighbour. All other faces are blocked. This
    ///         gives the types that <see cref="AtmosSolverChunk.ResolveNeighbors" /> gives from the room map. The only
    ///         difference is that a face is blocked if <see cref="EulerFaceTopology.IsFaceOpen" /> is false for it.
    ///         Thus, diffusion uses the same topology as the flow.
    ///     </para>
    ///     <para>
    ///         This method blocks the faces that go out of the chunk, and the boundary exchange does the work for them.
    ///         The masks also hold bits for those faces, so the chunk edge, not the mask, sets the type.
    ///     </para>
    ///     <para>
    ///         This method does not write the index of a blocked slot, because no code reads it.
    ///     </para>
    /// </remarks>
    internal static void ClassifyNeighbors(
        TransportChunk chunk, byte[] openMask, byte[] voidMask, ref DiffusionWorkspace diffusion, int start, int length)
    {
        var last = chunk.Dimensions - new Int3(1, 1, 1);
        int rowStride = chunk.Width;
        int slabStride = chunk.Width * chunk.Height;
        Span<int> offsets = [-1, 1, -rowStride, rowStride, -slabStride, slabStride];
        ReadOnlySpan<ushort> activeAir = chunk.Solver.ActiveAirIndices;

        int end = start + length;
        for (int activeIndex = start; activeIndex < end; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int slotBase = activeIndex * FaceDirections.Count;
            var position = chunk.GetXyzInt3(voxelIndex);
            byte open = openMask[voxelIndex];
            byte sink = voidMask[voxelIndex];

            int count = 0;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                var kind = AtmosVoxelNeighborKind.Blocked;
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
    ///     The method copies all six slots. The kernel reads only the air and void slots, and
    ///     <see cref="EulerChunkWorkspace.FaceFactors" /> holds the factors of those slots, also for a chunk-edge face
    ///     that <see cref="ClassifyNeighbors" /> blocks.
    /// </remarks>
    private static void CopyFaceFactors(
        Scalar[] faceFactors, ref DiffusionWorkspace diffusion, int start, int length)
    {
        ReadOnlySpan<ushort> activeAir = diffusion.Chunk.Solver.ActiveAirIndices;
        int end = start + length;
        for (int activeIndex = start; activeIndex < end; activeIndex++)
        {
            Array.Copy(
                faceFactors,
                activeAir[activeIndex] * FaceDirections.Count,
                diffusion.FaceFactors,
                activeIndex * FaceDirections.Count,
                FaceDirections.Count);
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
        var chunk = workspace.Chunk;
        var exchange = workspace.Boundary;
        exchange.Clear();

        bool negX = workspace.NeighborChunks[0] != null;
        bool posX = workspace.NeighborChunks[1] != null;
        bool negY = workspace.NeighborChunks[2] != null;
        bool posY = workspace.NeighborChunks[3] != null;
        bool negZ = workspace.NeighborChunks[4] != null;
        bool posZ = workspace.NeighborChunks[5] != null;
        if (!(negX || posX || negY || posY || negZ || posZ))
            return;

        var last = chunk.Dimensions - new Int3(1, 1, 1);
        Metre voxelEdge = SpeciesDiffusionKernel.GetVoxelEdge(config.VoxelVolume);

        var view = chunk.Solver;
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
                if (z == 0 && negZ || z == last.Z && posZ || y == 0 && negY || y == last.Y && posY)
                {
                    for (int x = 0; x < width; x++)
                    {
                        ComputeBoundaryVoxel(
                            workspace,
                            in view,
                            in neighbors,
                            (ushort)(rowStart + x),
                            new Int3(x, y, z),
                            last,
                            ref channels,
                            config,
                            voxelEdge,
                            deltaTime);
                    }
                }
                else if (negX || posX)
                {
                    // Visiting an end whose face is not walked is harmless, because it has no edge bit to record.
                    ComputeBoundaryVoxel(
                        workspace,
                        in view,
                        in neighbors,
                        (ushort)rowStart,
                        new Int3(0, y, z),
                        last,
                        ref channels,
                        config,
                        voxelEdge,
                        deltaTime);

                    if (last.X > 0)
                    {
                        ComputeBoundaryVoxel(
                            workspace,
                            in view,
                            in neighbors,
                            (ushort)(rowStart + last.X),
                            new Int3(last.X, y, z),
                            last,
                            ref channels,
                            config,
                            voxelEdge,
                            deltaTime);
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

        var chunk = workspace.Chunk;
        var exchange = workspace.Boundary;
        bool ownOccupied = view.HasOccupiedVolume;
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

            var neighborView = toNeighbor ? neighbors[direction] : default;
            ushort neighborIndex = EulerFaceTopology.NeighborIndexAcrossFace(chunk, voxelIndex, direction);
            Scalar faceFactor = workspace.RestrictedFaces
                ? workspace.FaceFactors[voxelIndex * FaceDirections.Count + direction]
                : 1f;

            if (!ownOccupied && !(toNeighbor && neighborView.HasOccupiedVolume))
            {
                ExchangeFace<OpenFaces>(
                    in view,
                    voxelIndex,
                    toNeighbor,
                    in neighborView,
                    neighborIndex,
                    toNeighbor ? channels.OwnToNeighbor(direction, in neighborView) : default,
                    toNeighbor ? channels.NeighborToOwn(direction, in neighborView) : default,
                    workspace.RestrictedFaces,
                    faceFactor,
                    1f,
                    config,
                    voxelEdge,
                    deltaTime,
                    exchange,
                    ref energyDelta);

                continue;
            }

            // A void face takes the cell's own open fraction, as in the chunk.
            Scalar[]? scales = workspace.GasVolumeScales;
            Scalar openFraction = scales == null ? 1f : scales[voxelIndex];
            Scalar[]? neighborScales = toNeighbor ? workspace.NeighborWorkspaces[direction]!.GasVolumeScales : null;
            if (neighborScales != null)
                openFraction = MathF.Min(openFraction, neighborScales[neighborIndex]);

            ExchangeFace<OccupiedFaces>(
                in view,
                voxelIndex,
                toNeighbor,
                in neighborView,
                neighborIndex,
                toNeighbor ? channels.OwnToNeighbor(direction, in neighborView) : default,
                toNeighbor ? channels.NeighborToOwn(direction, in neighborView) : default,
                workspace.RestrictedFaces,
                faceFactor,
                openFraction,
                config,
                voxelEdge,
                deltaTime,
                exchange,
                ref energyDelta);
        }

        if (begun)
            exchange.EndVoxel(energyDelta);
    }

    /// <summary>
    ///     Records one face of one cell: a deposit of each of the neighbour's gases and a debit of each of the
    ///     cell's own. The energy is each deposit's <c>n · Cv · (T_neighbour − T_cell)</c>.
    /// </summary>
    /// <typeparam name="TFaces">
    ///     <see cref="OccupiedFaces" /> if the chunk of either cell has occupied volume, or else
    ///     <see cref="OpenFaces" />. The method reads only <see cref="IFaceScaling.IsOccupied" />, and
    ///     <paramref name="restricted" /> selects the face factor.
    /// </typeparam>
    /// <param name="chunk">The chunk that owns the cell.</param>
    /// <param name="voxelIndex">The cell.</param>
    /// <param name="toNeighbor">
    ///     <see langword="true" /> if the face touches an active chunk, or <see langword="false" /> for a void face.
    /// </param>
    /// <param name="neighborChunk">
    ///     The active chunk across the face. The method does not read it for a void face.
    /// </param>
    /// <param name="neighborIndex">The cell across the face, in <paramref name="neighborChunk" />.</param>
    /// <param name="ownToNeighbor">
    ///     The channel of <paramref name="neighborChunk" /> for each channel of <paramref name="chunk" />, or -1.
    ///     It is empty for a void face.
    /// </param>
    /// <param name="neighborToOwn">
    ///     The channel of <paramref name="chunk" /> for each channel of <paramref name="neighborChunk" />, or -1.
    ///     It is empty for a void face.
    /// </param>
    /// <param name="restricted">
    ///     <see langword="true" /> to scale the quantity of each gas by
    ///     <see cref="TransportPhysics.EffectiveFaceFactor" />.
    /// </param>
    /// <param name="faceFactor">
    ///     The face factor <c>k</c>. The method reads it only when <paramref name="restricted" /> is true.
    /// </param>
    /// <param name="openFraction">
    ///     The face's open fraction <c>o</c>: <c>min(s_cell, s_neighbour)</c>, or <c>s_cell</c> for a void face. The
    ///     method reads it only for <see cref="OccupiedFaces" />.
    /// </param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <param name="voxelEdge">The voxel edge from <see cref="SpeciesDiffusionKernel.GetVoxelEdge" />.</param>
    /// <param name="deltaTime">The gas time the quantities cover.</param>
    /// <param name="exchange">The record buffer of <paramref name="chunk" />.</param>
    /// <param name="energyDelta">The sum of the energy deltas of the cell.</param>
    /// <remarks>
    ///     <para>
    ///         Each quantity is <see cref="TransportPhysics.DiffusedMoles" /> of one cell only. The suppression rule is
    ///         the same as in the gather. If a deposit is less than
    ///         <see cref="TransportSchedule.MinimumTrackedMoles" /> and the destination cell stays less than it, the
    ///         method discards the deposit and the payer keeps it. The two sides do the test on the same two cells.
    ///         Thus, the neighbour discards the same deposits that this cell gives back, and the net for a gas is
    ///         <c>q_neighbour − q_own</c> here and <c>q_own − q_neighbour</c> there. The two nets are negatives of each
    ///         other, bit for bit.
    ///     </para>
    ///     <para>
    ///         The method records the channels of the cell first, in channel order, then the gases of the neighbour
    ///         that this chunk has no channel for. The neighbour reads its channels in a different order. This does not
    ///         change the result, because the quantity of each gas is a function of one cell only.
    ///     </para>
    ///     <para>
    ///         A void face sends the quantity of each gas of the cell into the sink without the suppression test,
    ///         because nothing receives it.
    ///     </para>
    ///     <para>
    ///         Each quantity is capped first, then multiplied by <c>V / V_i</c> of its source when the source's chunk
    ///         has occupied volume, then by the face scale <c>k_eff·o</c>. This is the order of the in-chunk gather.
    ///         The scale is <see cref="SpeciesDiffusionKernel.FaceScale" /> on a restricted face and <c>o</c> on any
    ///         other face. The suppression test reads the scaled quantity. The two sides read the same <c>k</c>,
    ///         <c>o</c>, and gas factor, so the net stays the negative of the net of the neighbour, bit for bit. The
    ///         <see cref="OpenFaces" /> copy leaves out the factors that are 1.
    ///     </para>
    /// </remarks>
    private static void ExchangeFace<TFaces>(
        scoped in AtmosSolverChunk chunk, ushort voxelIndex, bool toNeighbor,
        scoped in AtmosSolverChunk neighborChunk, ushort neighborIndex,
        ReadOnlySpan<int> ownToNeighbor, ReadOnlySpan<int> neighborToOwn, bool restricted, Scalar faceFactor,
        Scalar openFraction, TransportConfig config, Metre voxelEdge, Second deltaTime,
        EulerBoundaryExchange exchange, ref Joule64 energyDelta)
        where TFaces : struct, IFaceScaling
    {
        Kelvin temperature = config.GetValidatedTemp(chunk.Temperature[voxelIndex]);
        Pascal pressure = chunk.Pressure[voxelIndex];
        PerSquareMetre factor = SourceFactor(pressure, temperature, config, voxelEdge);
        Scalar volumeRatio = TFaces.IsOccupied ? VolumeRatio(chunk, voxelIndex, config) : 1f;

        if (!toNeighbor)
        {
            int ownColumns = chunk.ColumnCount;
            for (int gas = 0; gas < ownColumns; gas++)
            {
                Mole moles = chunk.ColumnMoles(gas)[voxelIndex];
                if (moles <= 0f)
                    continue;

                int gasId = chunk.GetColumnGasId(gas);
                Mole debit =
                    TransportPhysics.DiffusedMoles(config.GetDiffusionCoefficient(gasId), factor, moles, deltaTime);

                if (TFaces.IsOccupied)
                {
                    debit = debit *
                            volumeRatio *
                            FaceScale<TFaces>(restricted, faceFactor, openFraction, gasId, config);
                }
                else if (restricted)
                {
                    debit *= FaceScale<TFaces>(restricted, faceFactor, openFraction, gasId, config);
                }

                if (debit == 0f)
                    continue;

                exchange.Add(gasId, -debit);
            }

            return;
        }

        Kelvin neighborTemperature = config.GetValidatedTemp(neighborChunk.Temperature[neighborIndex]);
        Pascal neighborPressure = neighborChunk.Pressure[neighborIndex];
        PerSquareMetre neighborFactor = SourceFactor(neighborPressure, neighborTemperature, config, voxelEdge);
        Scalar neighborVolumeRatio = TFaces.IsOccupied ? VolumeRatio(neighborChunk, neighborIndex, config) : 1f;

        Kelvin64 temperatureDifference = (Kelvin64)neighborTemperature - temperature;

        int columnCount = chunk.ColumnCount;
        for (int gas = 0; gas < columnCount; gas++)
        {
            int gasId = chunk.GetColumnGasId(gas);
            Mole moles = chunk.ColumnMoles(gas)[voxelIndex];
            int neighborChannel = ownToNeighbor[gas];
            Mole neighborMoles = neighborChannel >= 0 ? neighborChunk.ColumnMoles(neighborChannel)[neighborIndex] : 0f;
            SquareMetrePerSecond diffusivity = config.GetDiffusionCoefficient(gasId);
            Scalar faceScale = FaceScale<TFaces>(restricted, faceFactor, openFraction, gasId, config);
            Mole debit = Amount<TFaces>(diffusivity, factor, volumeRatio, moles, neighborMoles, faceScale, deltaTime);
            Mole deposit = Amount<TFaces>(diffusivity, neighborFactor, neighborVolumeRatio, neighborMoles, moles, faceScale, deltaTime);
            Record(gasId, deposit, debit, temperatureDifference, config, exchange, ref energyDelta);
        }

        int neighborColumns = neighborChunk.ColumnCount;
        for (int gas = 0; gas < neighborColumns; gas++)
        {
            if (neighborToOwn[gas] >= 0)
                continue;

            int gasId = neighborChunk.GetColumnGasId(gas);
            Mole deposit = Amount<TFaces>(
                config.GetDiffusionCoefficient(gasId),
                neighborFactor,
                neighborVolumeRatio,
                neighborChunk.ColumnMoles(gas)[neighborIndex],
                0f,
                FaceScale<TFaces>(restricted, faceFactor, openFraction, gasId, config),
                deltaTime);

            Record(gasId, deposit, 0f, temperatureDifference, config, exchange, ref energyDelta);
        }
    }

    /// <summary>
    ///     Gets the environment factor of one cell of a face. It is zero for a cell with no pressure.
    /// </summary>
    private static PerSquareMetre SourceFactor(
        Pascal pressure, Kelvin temperature, TransportConfig config, Metre voxelEdge)
    {
        if (!(pressure > 0f))
            return 0f;

        return SpeciesDiffusionKernel.EnvironmentFactor(config, pressure, temperature, voxelEdge);
    }

    /// <summary>
    ///     Gets <c>V / V_i</c> of one cell of a face, which multiplies its capped quantity. It is 1 in a chunk
    ///     without occupied volume.
    /// </summary>
    private static Scalar VolumeRatio(scoped in AtmosSolverChunk chunk, ushort voxelIndex, TransportConfig config)
    {
        return chunk.HasOccupiedVolume ? config.VoxelVolume / chunk.GasVolume[voxelIndex] : 1f;
    }

    /// <summary>
    ///     Gets the quantity that a source cell sends across one face. It is zero when the source has none of the gas
    ///     or the suppression rule discards the deposit.
    /// </summary>
    /// <remarks>
    ///     Where <paramref name="volumeRatio" /> and <paramref name="faceScale" /> are 1, the products keep the bits
    ///     of the unscaled quantity. The <see cref="OpenFaces" /> copy does not read
    ///     <paramref name="volumeRatio" />.
    /// </remarks>
    private static Mole Amount<TFaces>(
        SquareMetrePerSecond diffusivity, PerSquareMetre sourceFactor, Scalar volumeRatio, Mole sourceMoles,
        Mole destinationMoles, Scalar faceScale, Second deltaTime)
        where TFaces : struct, IFaceScaling
    {
        if (sourceMoles <= 0f || sourceFactor == 0f)
            return 0f;

        Mole molesDiffused = TransportPhysics.DiffusedMoles(diffusivity, sourceFactor, sourceMoles, deltaTime);
        molesDiffused = TFaces.IsOccupied ? molesDiffused * volumeRatio * faceScale : molesDiffused * faceScale;
        return SpeciesDiffusionKernel.IsSuppressed(molesDiffused, destinationMoles) ? 0f : molesDiffused;
    }

    /// <summary>
    ///     Gets the scale <c>k_eff·o</c> of one gas's quantity across a face. When the face is not restricted, it is
    ///     <paramref name="openFraction" /> for <see cref="OccupiedFaces" /> and 1 for <see cref="OpenFaces" />.
    /// </summary>
    private static Scalar FaceScale<TFaces>(
        bool restricted, Scalar faceFactor, Scalar openFraction, int gasId, TransportConfig config)
        where TFaces : struct, IFaceScaling
    {
        if (!TFaces.IsOccupied)
            return restricted ? TransportPhysics.EffectiveFaceFactor(faceFactor, config.GetGrahamFactor(gasId)) : 1f;

        return restricted
            ? SpeciesDiffusionKernel.FaceScale(faceFactor, config.GetGrahamFactor(gasId), openFraction)
            : openFraction;
    }

    /// <summary>
    ///     Appends the net of one gas on one face, and adds the energy of the deposit relative to the cell's own
    ///     temperature. The method does not record a zero net, and the neighbour also does not record it, because it
    ///     does the same test.
    /// </summary>
    /// <remarks>
    ///     The debit goes out at the temperature of the cell, so it adds no energy.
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
    ///     Commits the recorded exchange of one chunk to its own cells through a writer, which calculates their
    ///     temperature, heat capacity, and pressure again, as <see cref="SpeciesDiffusionKernel.ApplyDeltas" /> does.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A deposit of a gas that the chunk has no channel for makes a channel, in record order. The suppression
    ///         rule makes sure that such a deposit is a tracked quantity, so diffusion does not make a channel for a
    ///         trace quantity.
    ///     </para>
    ///     <para>
    ///         The method adds the records of each voxel for each gas in float, in record order. Then it commits the
    ///         voxel one time, so a voxel on an edge or a corner rounds the nets of its faces together before they get
    ///         to its moles.
    ///     </para>
    /// </remarks>
    private static void ApplyBoundary(EulerChunkWorkspace workspace)
    {
        var exchange = workspace.Boundary;
        if (exchange.VoxelCount == 0)
            return;

        var writer = workspace.Chunk.Solver.BeginWrite(exchange.GasIds.AsSpan(0, exchange.RecordCount));
        var chunk = workspace.Chunk.Solver;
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
        EulerChunkWorkspace[] active,
        TransportConfig config,
        Second deltaTime) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            var workspace = active[index];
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
        EulerChunkWorkspace[] active,
        VoxelWorkItem[] items,
        TransportConfig config,
        Second deltaTime) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            var item = items[index];
            ResolveAndPrepare(active[item.WorkspaceIndex], item.Start, item.Length, config, deltaTime);
        }
    }

    private readonly struct GatherAction(
        EulerChunkWorkspace[] active,
        VoxelWorkItem[] items,
        TransportConfig config) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            var item = items[index];
            SpeciesDiffusionKernel.GatherDiffusionDeltas(ref active[item.WorkspaceIndex].Diffusion, item.Start, item.Length, config);
        }
    }

    private readonly struct ApplyAction(EulerChunkWorkspace[] active, VoxelWorkItem[] items) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            var item = items[index];
            SpeciesDiffusionKernel.ApplyDeltas(ref active[item.WorkspaceIndex].Diffusion, item.Start, item.Length);
        }
    }

    private readonly struct ComputeBoundaryAction(
        EulerChunkWorkspace[] active,
        TransportConfig config,
        Second deltaTime) : IAtmosParallelAction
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
    ///     Only the entries for the gas IDs of the chunk's channels hold their channel. All other entries keep values
    ///     from a previous chunk, so you must call this method after each recorded gas has a channel.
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
    ///     Returns scratch for the mole deltas of one voxel, one for each channel.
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
///     neighbour holds a default view. You must not read it.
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