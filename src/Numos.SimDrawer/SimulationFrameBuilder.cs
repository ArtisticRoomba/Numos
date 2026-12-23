using System.Runtime.ExceptionServices;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.SimDrawer;

/// <summary>
///     Converts detached simulation snapshots into immutable, backend-independent presentation frames.
/// </summary>
public sealed class SimulationFrameBuilder
{
    private const VisualizationDataRequirements FaceDataRequirements =
        VisualizationDataRequirements.BlockedFaces | VisualizationDataRequirements.Permeability;

    private const VisualizationDataRequirements FlowFieldRequirements =
        VisualizationDataRequirements.Density | VisualizationDataRequirements.DensityGradient;

    /// <summary>
    ///     The snapshot fields that the builder calculates the voxel velocities of a frame from: the gas channels and
    ///     the solver arrays, which contain the stored momentum.
    /// </summary>
    /// <remarks>
    ///     If other code, such as velocity arrows, reads <see cref="VoxelDrawData.VelocityX" /> and the other velocity
    ///     components, include these fields in the snapshots. Without these fields, those components are NaN for all
    ///     visualizations.
    /// </remarks>
    public const AtmosChunkSnapshotFields VelocitySnapshotFields = VelocityFieldSet.RequiredFields;

    private const uint VisibleTopologyFlag = 1u << 8;
    private const uint VisibleStyleFlag = 1u << 24;

    private readonly AtmosConfig _config;
    private readonly ChunkVelocityReader? _velocityReader;
    private int _maxDegreeOfParallelism = Environment.ProcessorCount;
    private long _nextFrameVersion;

    /// <summary>
    ///     Creates a presentation-frame builder.
    /// </summary>
    /// <param name="config">Simulation configuration used by default visualizations.</param>
    /// <param name="visualizations">
    ///     Registry to draw from, or <see langword="null" /> for <see cref="VisualizationRegistry.CreateDefault" />.
    /// </param>
    /// <param name="velocityReader">
    ///     Calculates the voxel velocities, or <see langword="null" /> when the host has no reader. In a chunk without
    ///     velocity, a visualization whose <see cref="IVisualizationMethod.RequiredData" /> names
    ///     <see cref="VisualizationDataRequirements.Velocity" /> hides the cells and the frame sets
    ///     <see cref="SimulationDrawData.HasMissingData" />. Other visualizations still draw those cells, and their
    ///     samples carry NaN velocity.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="visualizations" /> has no registered methods.</exception>
    public SimulationFrameBuilder(
        AtmosConfig config,
        VisualizationRegistry? visualizations = null,
        ChunkVelocityReader? velocityReader = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _velocityReader = velocityReader;
        Visualizations = visualizations ?? VisualizationRegistry.CreateDefault(config);
        if (Visualizations.Methods.Count == 0)
        {
            throw new ArgumentException(
                "At least one visualization method must be registered.",
                nameof(visualizations));
        }
    }

    /// <summary>
    ///     Gets the registered visualization methods.
    /// </summary>
    public VisualizationRegistry Visualizations { get; }

    /// <summary>
    ///     Gets the global slice used to scale a density gradient image. The default uses all mapped chunks.
    ///     If the slice has no positive finite gradient, the builder uses all mapped chunks.
    ///     An explicit range takes precedence.
    /// </summary>
    public (SliceAxis Axis, int Index)? GradientRangeSlice { get; init; }

    /// <summary>
    ///     Gets or sets how many chunks <see cref="BuildSimulation" /> maps at once. The default is the processor count.
    /// </summary>
    /// <remarks>
    ///     Chunks are independent, so a large frame maps them in parallel. The result does not depend on this value. If
    ///     a custom <see cref="IVisualizationMethod" /> is not thread-safe, set it to 1. With a value more than 1, the
    ///     builder calls
    ///     <see cref="IVisualizationMethod.TryGetColor(in VoxelSample, out ColorRgba, out VisualizationValueState)" />
    ///     from several threads.
    /// </remarks>
    public int MaxDegreeOfParallelism
    {
        get => _maxDegreeOfParallelism;
        set => _maxDegreeOfParallelism = Math.Max(value, 1);
    }

    /// <summary>
    ///     Returns the minimal detached snapshot fields needed to map one visualization.
    /// </summary>
    /// <param name="visualizationId">Registered visualization ID, compared case-insensitively.</param>
    /// <param name="additionalData">
    ///     The data that the frame has in addition to the data of the visualization, such as
    ///     <see cref="VisualizationDataRequirements.BlockedFaces" /> for a face overlay. Give the same value to
    ///     <see cref="BuildSimulation" />.
    /// </param>
    /// <returns>
    ///     Voxel classification, and each of temperature, pressure, gases, blocked faces and permeability that the
    ///     visualization declares in <see cref="IVisualizationMethod.RequiredData" /> or that
    ///     <paramref name="additionalData" /> adds. Density and density gradient use the gases and the occupied volumes.
    ///     Gas volume uses the occupied volumes. Velocity uses the gases and the solver arrays, because it is the stored
    ///     momentum divided by the gas mass.
    /// </returns>
    /// <exception cref="KeyNotFoundException">
    ///     No visualization is registered under <paramref name="visualizationId" />.
    /// </exception>
    public AtmosChunkSnapshotFields GetRequiredSnapshotFields(
        string visualizationId,
        VisualizationDataRequirements additionalData = VisualizationDataRequirements.None)
    {
        var requirements = Visualizations.GetRequired(visualizationId).RequiredData | additionalData;
        var fields = AtmosChunkSnapshotFields.VoxelClassification;
        if ((requirements & VisualizationDataRequirements.Temperature) != 0)
            fields |= AtmosChunkSnapshotFields.Temperature;

        if ((requirements & VisualizationDataRequirements.Pressure) != 0)
            fields |= AtmosChunkSnapshotFields.Pressure;

        if ((requirements & (VisualizationDataRequirements.Gases | FlowFieldRequirements)) != 0)
            fields |= AtmosChunkSnapshotFields.Gases;

        if ((requirements & (VisualizationDataRequirements.GasVolume | FlowFieldRequirements)) != 0)
            fields |= AtmosChunkSnapshotFields.OccupiedVolume;

        if ((requirements & VisualizationDataRequirements.Velocity) != 0)
            fields |= VelocityFieldSet.RequiredFields;

        if ((requirements & VisualizationDataRequirements.BlockedFaces) != 0)
            fields |= AtmosChunkSnapshotFields.BlockedFaces;

        if ((requirements & VisualizationDataRequirements.Permeability) != 0)
            fields |= AtmosChunkSnapshotFields.Permeability;

        return fields;
    }

    /// <summary>
    ///     Builds a complete presentation frame and uses again the chunks of a previous frame that did not change.
    ///     Chunks outside <paramref name="mappingScope" /> keep their previous mapping, and the builder does no mapping
    ///     work for them. The frame does not include an out-of-scope chunk with no previous mapping until that chunk is
    ///     in the scope.
    /// </summary>
    /// <param name="snapshots">
    ///     One snapshot per chunk, carrying at least <see cref="GetRequiredSnapshotFields" />.
    /// </param>
    /// <param name="visualizationId">Registered visualization ID, compared case-insensitively.</param>
    /// <param name="sourceVersion">
    ///     Caller-defined version stamped onto the frame as <see cref="SimulationDrawData.SourceVersion" />.
    /// </param>
    /// <param name="previousFrame">Frame whose chunks may be reused or retained.</param>
    /// <param name="mappingScope">Chunk positions to map, or <see langword="null" /> to map every chunk.</param>
    /// <param name="forceRemap">Rebuilds every in-scope chunk even when its previous mapping is still valid.</param>
    /// <param name="resolution">
    ///     Color quantization steps for the range; values below 1 are treated as 1. The symmetric velocity
    ///     visualizations round an even count up by one, so zero gets the middle color.
    /// </param>
    /// <param name="automaticRangeOffset">
    ///     Padding added to both ends of the automatic range. Negative or non-finite values are treated as zero.
    /// </param>
    /// <param name="rangeOverride">
    ///     Fixed range to use instead of the automatic one. Its resolution is replaced by
    ///     <paramref name="resolution" />.
    /// </param>
    /// <param name="additionalData">
    ///     The data that the frame has in addition to the data of the visualization. Only
    ///     <see cref="VisualizationDataRequirements.BlockedFaces" /> and
    ///     <see cref="VisualizationDataRequirements.Permeability" /> have an effect. Each in-scope snapshot must have
    ///     the related field, and each cell then has <see cref="VoxelDrawData.BlockedFaces" /> or
    ///     <see cref="VoxelDrawData.Permeability" />.
    /// </param>
    /// <returns>A new frame with a fresh <see cref="SimulationDrawData.FrameVersion" />.</returns>
    /// <exception cref="ArgumentException">
    ///     Two snapshots have the same grid position, <paramref name="rangeOverride" /> is not finite or its minimum is
    ///     not less than its maximum, or an in-scope snapshot does not have a field that the visualization or
    ///     <paramref name="additionalData" /> makes necessary.
    /// </exception>
    /// <exception cref="KeyNotFoundException">
    ///     No visualization is registered under <paramref name="visualizationId" />.
    /// </exception>
    /// <remarks>
    ///     The automatic range spans the finite temperature, pressure, or speed values in
    ///     <paramref name="snapshots" />, as the visualization needs. The builder uses a chunk again if its snapshot
    ///     and its settings did not change. But a range change remaps all in-scope chunks. A visualization that
    ///     requires <see cref="VisualizationDataRequirements.DensityGradient" /> also reads the six face neighbors of
    ///     each chunk. Such a chunk is reused only when its neighbors match the previous frame too. Include the
    ///     neighbor snapshots of the chunks in <paramref name="mappingScope" />, otherwise the voxels at the scope edge
    ///     use one-sided differences.
    /// </remarks>
    public SimulationDrawData BuildSimulation(
        IEnumerable<AtmosChunkSnapshot> snapshots,
        string visualizationId,
        long sourceVersion,
        SimulationDrawData? previousFrame = null,
        IReadOnlySet<Int3>? mappingScope = null,
        bool forceRemap = false,
        int resolution = 32,
        float automaticRangeOffset = 0f,
        VisualizationRange? rangeOverride = null,
        VisualizationDataRequirements additionalData = VisualizationDataRequirements.None)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        IReadOnlyCollection<AtmosChunkSnapshot> snapshotList =
            snapshots as IReadOnlyCollection<AtmosChunkSnapshot> ?? snapshots.ToArray();

        var visualization = Visualizations.GetRequired(visualizationId);
        ulong visualizationMappingRevision = visualization.MappingRevision;
        var faceData = (visualization.RequiredData | additionalData) & FaceDataRequirements;
        bool needsGradient = (visualization.RequiredData & VisualizationDataRequirements.DensityGradient) != 0;
        FlowFieldSet? flowFields = (visualization.RequiredData & FlowFieldRequirements) != 0
            ? FlowFieldSet.Build(snapshotList, mappingScope, _config, needsGradient)
            : null;

        // Snapshots for arrows contain the velocity fields with all visualizations. Only a velocity range uses the
        // chunks out of the scope.
        VelocityFieldSet? velocityFields = VelocityFieldSet.Build(
            snapshotList,
            (visualization.RequiredData & VisualizationDataRequirements.Velocity) != 0 ? null : mappingScope,
            _config,
            _velocityReader);

        Dictionary<Int3, AtmosChunkSnapshot>? snapshotsByPosition = null;
        if (needsGradient)
        {
            snapshotsByPosition = new Dictionary<Int3, AtmosChunkSnapshot>(snapshotList.Count);
            foreach (var snapshot in snapshotList)
                snapshotsByPosition[snapshot.GridPosition] = snapshot;
        }

        if (rangeOverride == null && GradientRangeSlice is { } slice && flowFields != null &&
            visualization.RangeSource == VisualizationRangeSource.DensityGradientFromZero)
        {
            float maximum = MaximumSliceGradient(snapshotList, flowFields, slice.Axis, slice.Index);
            if (maximum > 0f)
                rangeOverride = new VisualizationRange(0f, maximum);
        }

        var range = GetVisualizationRange(
            snapshotList,
            visualization,
            _config,
            resolution,
            automaticRangeOffset,
            rangeOverride,
            flowFields,
            velocityFields,
            mappingScope);

        bool rangeChanged = previousFrame == null || previousFrame.Visualization.Range != range;
        var chunks = new Dictionary<Int3, ChunkDrawData>();
        var seenPositions = new HashSet<Int3>();
        var activeGasIds = new HashSet<int>();
        var pending = new List<(AtmosChunkSnapshot Snapshot, ChunkIdentity Identity)>();
        // A retained chunk keeps the colors and counts of its last mapping, which can use another range, so the frame
        // counts only the chunks in the mapping scope.
        var valueCounts = default(ChunkValueCounts);

        foreach (var snapshot in snapshotList)
        {
            if (!seenPositions.Add(snapshot.GridPosition))
                throw new ArgumentException($"Duplicate chunk position {snapshot.GridPosition}.", nameof(snapshots));

            var identity = new ChunkIdentity(snapshot.GridPosition, snapshot.Version.Generation);
            bool shouldMap = mappingScope == null || mappingScope.Contains(snapshot.GridPosition);
            if (!shouldMap)
            {
                // Keep the last mapping for hidden chunks. Do not read their fields, because the snapshot may
                // not have copied them for the newly selected visualization.
                if (TryRetainChunk(previousFrame, snapshot.GridPosition, identity, out var retainedChunk))
                    chunks.Add(snapshot.GridPosition, retainedChunk);

                continue;
            }

            AddGasIds(snapshot, activeGasIds);
            if (!forceRemap &&
                !rangeChanged &&
                CanReuse(
                    previousFrame,
                    visualizationId,
                    visualizationMappingRevision,
                    faceData,
                    snapshot,
                    identity,
                    out var previousChunk) &&
                (snapshotsByPosition == null ||
                 NeighborsUnchanged(previousFrame!, snapshotsByPosition, snapshot.GridPosition)))
            {
                chunks[snapshot.GridPosition] = previousChunk;
                valueCounts = valueCounts.Add(previousChunk);
                continue;
            }

            pending.Add((snapshot, identity));
        }

        BuildPendingChunks(pending, chunks, visualization, faceData, visualizationMappingRevision, range, flowFields, velocityFields);

        foreach (var (snapshot, _) in pending)
            valueCounts = valueCounts.Add(chunks[snapshot.GridPosition]);

        var legend = visualization.CreateLegend(activeGasIds, range);
        legend.Range = range;
        var descriptor = new VisualizationDescriptor(
            visualization.Id,
            visualization.DisplayName,
            legend)
        {
            Range = range
        };

        return new SimulationDrawData(
            chunks,
            descriptor,
            visualizationMappingRevision,
            sourceVersion,
            Interlocked.Increment(ref _nextFrameVersion),
            valueCounts);
    }

    private void BuildPendingChunks(
        List<(AtmosChunkSnapshot Snapshot, ChunkIdentity Identity)> pending,
        Dictionary<Int3, ChunkDrawData> destination,
        IVisualizationMethod visualization,
        VisualizationDataRequirements faceData,
        ulong visualizationMappingRevision,
        VisualizationRange range,
        FlowFieldSet? flowFields,
        VelocityFieldSet? velocityFields)
    {
        var built = new ChunkDrawData[pending.Count];
        int parallelism = Math.Min(MaxDegreeOfParallelism, pending.Count);
        if (parallelism > 1)
        {
            try
            {
                Parallel.For(
                    0,
                    pending.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = parallelism },
                    index => built[index] = BuildChunk(
                        pending[index].Snapshot,
                        pending[index].Identity,
                        visualization,
                        faceData,
                        visualizationMappingRevision,
                        range,
                        flowFields,
                        velocityFields,
                        _config));
            }
            catch (AggregateException exception) when (exception.InnerExceptions.Count > 0)
            {
                // Callers see the same exception type as a sequential build.
                ExceptionDispatchInfo.Capture(exception.InnerExceptions[0]).Throw();
            }
        }
        else
        {
            for (int index = 0; index < pending.Count; index++)
            {
                built[index] = BuildChunk(
                    pending[index].Snapshot,
                    pending[index].Identity,
                    visualization,
                    faceData,
                    visualizationMappingRevision,
                    range,
                    flowFields,
                    velocityFields,
                    _config);
            }
        }

        for (int index = 0; index < pending.Count; index++)
            destination.Add(pending[index].Snapshot.GridPosition, built[index]);
    }

    private static VisualizationRange GetVisualizationRange(
        IEnumerable<AtmosChunkSnapshot> snapshots,
        IVisualizationMethod visualization,
        AtmosConfig config,
        int resolution,
        float automaticRangeOffset,
        VisualizationRange? rangeOverride,
        FlowFieldSet? flowFields,
        VelocityFieldSet? velocityFields,
        IReadOnlySet<Int3>? scope)
    {
        var requirements = visualization.RequiredData;
        int safeResolution = Math.Max(resolution, 1);

        // A diverging map needs an odd level count, so that zero gets the middle stop.
        if (visualization.RangeSource is VisualizationRangeSource.SymmetricVelocityX
                or VisualizationRangeSource.SymmetricVelocityY
                or VisualizationRangeSource.SymmetricVelocityZ &&
            safeResolution % 2 == 0)
            safeResolution++;

        if (rangeOverride is { } overrideRange)
        {
            if (!float.IsFinite(overrideRange.Minimum) ||
                !float.IsFinite(overrideRange.Maximum) ||
                overrideRange.Maximum <= overrideRange.Minimum)
            {
                throw new ArgumentException(
                    "A visualization range override must contain finite, increasing bounds.",
                    nameof(rangeOverride));
            }

            return overrideRange with
            {
                Resolution = safeResolution
            };
        }

        float offset = float.IsFinite(automaticRangeOffset)
            ? Math.Max(automaticRangeOffset, 0f)
            : 0f;

        switch (visualization.RangeSource)
        {
            case VisualizationRangeSource.UnitInterval:
                return new VisualizationRange(0f, 1f, safeResolution);
            case VisualizationRangeSource.DensityGradientFromZero:
                float gradient = flowFields?.GetMaximumGradient() ?? 0f;
                return gradient > 0f
                    ? new VisualizationRange(0f, gradient, safeResolution)
                    : new VisualizationRange(0f, 1f, safeResolution);
            case VisualizationRangeSource.SymmetricVelocityX:
            case VisualizationRangeSource.SymmetricVelocityY:
            case VisualizationRangeSource.SymmetricVelocityZ:
                float extreme = GetVelocityExtreme(velocityFields, visualization.RangeSource) + offset;
                return extreme > 0f
                    ? new VisualizationRange(-extreme, extreme, safeResolution)
                    : new VisualizationRange(-1f, 1f, safeResolution);
        }

        float minimum = float.PositiveInfinity;
        float maximum = float.NegativeInfinity;
        if ((requirements & FlowFieldRequirements) != 0)
            flowFields?.IncludeDensityRange(scope, ref minimum, ref maximum);

        if ((requirements & VisualizationDataRequirements.Velocity) != 0 && velocityFields != null)
        {
            foreach (VelocityField field in velocityFields.Fields)
                IncludeFiniteSpeedRange(field, ref minimum, ref maximum);
        }

        foreach (var snapshot in snapshots)
        {
            if ((requirements & VisualizationDataRequirements.Temperature) != 0)
                FiniteRange.Include(snapshot.Temperature, ref minimum, ref maximum);

            if ((requirements & VisualizationDataRequirements.Pressure) != 0)
                FiniteRange.Include(snapshot.TotalPressure, ref minimum, ref maximum);

            if ((requirements & VisualizationDataRequirements.GasVolume) != 0)
                IncludeGasVolumeRange(snapshot, config, ref minimum, ref maximum);
        }

        if (!float.IsFinite(minimum) || !float.IsFinite(maximum))
            return new VisualizationRange(0f, 1f, safeResolution);

        return new VisualizationRange(minimum - offset, maximum + offset, safeResolution);
    }

    private static float GetVelocityExtreme(VelocityFieldSet? velocityFields, VisualizationRangeSource source)
    {
        float extreme = 0f;
        if (velocityFields == null)
            return extreme;

        foreach (VelocityField field in velocityFields.Fields)
        {
            var component = source switch
            {
                VisualizationRangeSource.SymmetricVelocityX => field.X,
                VisualizationRangeSource.SymmetricVelocityY => field.Y,
                _ => field.Z
            };

            foreach (float value in component)
            {
                if (float.IsFinite(value))
                    extreme = Math.Max(extreme, Math.Abs(value));
            }
        }

        return extreme;
    }

    private static void IncludeFiniteSpeedRange(
        in VelocityField field,
        ref float minimum,
        ref float maximum)
    {
        for (int index = 0; index < field.X.Length; index++)
        {
            // The frame data is float with no quantity annotation, so the quantity check stops at the FlowFieldMath
            // call.
#pragma warning disable QNT002, QNT003
            float speed = FlowFieldMath.Speed(field.X[index], field.Y[index], field.Z[index]);
#pragma warning restore QNT002, QNT003
            FiniteRange.Include(speed, ref minimum, ref maximum);
        }
    }

    /// <summary>
    ///     Cuts one plane through every chunk of a frame at a global voxel coordinate.
    /// </summary>
    /// <param name="frame">Frame that holds the chunks' presentation data.</param>
    /// <param name="axis">Axis normal to the plane.</param>
    /// <param name="sliceIndex">
    ///     Global voxel coordinate along <paramref name="axis" />, clamped into <see cref="SimulationDrawData.Bounds" />.
    /// </param>
    /// <param name="previous">
    ///     The slice built last for the same frame lineage, or <see langword="null" />. The result shares its pixels
    ///     and index arrays when the plane and the chunk versions are unchanged, so the builder skips that work.
    /// </param>
    /// <returns>
    ///     A dense slice over the frame's bounds. Cells that no chunk covers are transparent and cannot be picked.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="frame" /> is <see langword="null" />.</exception>
    /// <remarks>
    ///     The plane assumes every chunk has the same dimensions. A chunk with other dimensions than the first one
    ///     in position order is left out.
    /// </remarks>
    public SimulationSliceDrawData BuildPlaneSlice(
        SimulationDrawData frame,
        SliceAxis axis,
        int sliceIndex,
        SimulationSliceDrawData? previous = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var bounds = frame.Bounds;
        int minimum = bounds.GetMinimum(axis);
        int maximum = Math.Max(bounds.GetMaximumExclusive(axis) - 1, minimum);
        return BuildSlice(frame.Chunks.Values, bounds, axis, Math.Clamp(sliceIndex, minimum, maximum), previous);
    }

    /// <summary>
    ///     Cuts one plane through a single chunk.
    /// </summary>
    /// <param name="frame">Frame that holds the chunk's presentation data.</param>
    /// <param name="chunkIdentity">Chunk to slice. Its generation must match the frame's chunk.</param>
    /// <param name="axis">Axis normal to the slice.</param>
    /// <param name="sliceIndex">Local index along <paramref name="axis" />, clamped into the chunk.</param>
    /// <returns>
    ///     A slice that covers only the chunk, including filtered cells for picking. Its coordinates start at the chunk's
    ///     corner.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="frame" /> is <see langword="null" />.</exception>
    /// <exception cref="KeyNotFoundException">
    ///     The frame has no chunk with <paramref name="chunkIdentity" />.
    /// </exception>
    public SimulationSliceDrawData BuildChunkSlice(
        SimulationDrawData frame,
        ChunkIdentity chunkIdentity,
        SliceAxis axis,
        int sliceIndex)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!frame.Chunks.TryGetValue(chunkIdentity.Position, out var chunk) || chunk.Identity != chunkIdentity)
            throw new KeyNotFoundException($"Chunk {chunkIdentity.Position} is not present in this frame.");

        var bounds = VoxelBounds.Enclosing([chunk]);
        int clampedIndex = ClampSliceIndex(chunk.Dimensions, axis, sliceIndex);
        return BuildSlice([chunk], bounds, axis, bounds.GetMinimum(axis) + clampedIndex, null);
    }

    private static SimulationSliceDrawData BuildSlice(
        IEnumerable<ChunkDrawData> source,
        VoxelBounds bounds,
        SliceAxis axis,
        int index,
        SimulationSliceDrawData? previous)
    {
        // The plane assumes one chunk size. The lowest chunk in position order sets it, so the choice does not
        // depend on dictionary order.
        ChunkDrawData? reference = null;
        foreach (var chunk in source)
        {
            if (chunk.CellCount > 0 && (reference == null || ComparePositions(chunk, reference) < 0))
                reference = chunk;
        }

        var dimensions = reference?.Dimensions ?? default;
        var candidates = new List<ChunkDrawData>();
        foreach (var chunk in source)
        {
            if (chunk.CellCount == 0 || chunk.Dimensions != dimensions)
                continue;

            int length = GetSliceAxisLength(dimensions, axis);
            int start = GetAxisComponent(chunk.ChunkPosition, axis) * length;
            if (index >= start && index < start + length)
                candidates.Add(chunk);
        }

        candidates.Sort(ComparePositions);

        Int3 size = bounds.Size;
        (int width, int height) = GetSliceDimensions(size, axis);
        (int originU, int originV) = SimulationSliceDrawData.Project(
            axis,
            bounds.Minimum.X,
            bounds.Minimum.Y,
            bounds.Minimum.Z);

        var layout = new StableHash64();
        layout.Add((int)axis);
        layout.Add(index);
        layout.Add(originU);
        layout.Add(originV);
        layout.Add(width);
        layout.Add(height);
        layout.Add(dimensions.X);
        layout.Add(dimensions.Y);
        layout.Add(dimensions.Z);
        foreach (var chunk in candidates)
        {
            layout.Add(chunk.ChunkPosition.X);
            layout.Add(chunk.ChunkPosition.Y);
            layout.Add(chunk.ChunkPosition.Z);
        }

        var render = layout;
        foreach (var chunk in candidates)
        {
            render.Add(chunk.Identity.Generation);
            render.Add(chunk.TopologyVersion);
            render.Add(chunk.StyleVersion);
        }

        ulong layoutVersion = layout.Value;
        ulong renderVersion = render.Value;
        bool reuseLayout = previous != null && previous.LayoutVersion == layoutVersion;
        bool reusePixels = reuseLayout && previous!.RenderVersion == renderVersion;

        int cellCount = checked(width * height);
        var table = candidates.ToArray();
        var rects = new SliceChunkRect[table.Length];
        var origins = new (int U, int V)[table.Length];
        for (int slot = 0; slot < table.Length; slot++)
        {
            var chunk = table[slot];
            (int chunkU, int chunkV) = SimulationSliceDrawData.Project(
                axis,
                chunk.ChunkPosition.X * dimensions.X,
                chunk.ChunkPosition.Y * dimensions.Y,
                chunk.ChunkPosition.Z * dimensions.Z);

            (int extentU, int extentV) = SimulationSliceDrawData.Project(
                axis,
                dimensions.X,
                dimensions.Y,
                dimensions.Z);

            origins[slot] = (chunkU - originU, chunkV - originV);
            rects[slot] = new SliceChunkRect(chunk.Identity, chunkU - originU, chunkV - originV, extentU, extentV);
        }

        int[] cellChunk;
        ushort[] cellLocal;
        byte[] pixels;
        int visibleCount;
        if (reusePixels)
        {
            cellChunk = previous!.CellChunkArray;
            cellLocal = previous.CellLocalArray;
            pixels = previous.PixelArray;
            visibleCount = previous.VisibleCellCount;
        }
        else
        {
            cellChunk = reuseLayout ? previous!.CellChunkArray : new int[cellCount];
            cellLocal = reuseLayout ? previous!.CellLocalArray : new ushort[cellCount];
            pixels = new byte[checked(cellCount * 4)];
            if (!reuseLayout)
                Array.Fill(cellChunk, -1);

            var counts = new int[table.Length];

            void FillSlot(int slot)
            {
                counts[slot] = FillChunkPlane(
                    table[slot],
                    axis,
                    index,
                    width,
                    origins[slot].U,
                    origins[slot].V,
                    slot,
                    reuseLayout ? null : cellChunk,
                    reuseLayout ? null : cellLocal,
                    pixels);
            }

            if (table.Length >= 16)
                Parallel.For(0, table.Length, FillSlot);
            else
            {
                for (int slot = 0; slot < table.Length; slot++)
                    FillSlot(slot);
            }

            visibleCount = 0;
            foreach (int count in counts)
                visibleCount += count;
        }

        return new SimulationSliceDrawData(
            axis,
            index,
            originU,
            originV,
            width,
            height,
            dimensions,
            table,
            rects,
            cellChunk,
            cellLocal,
            pixels,
            visibleCount,
            layoutVersion,
            renderVersion);
    }

    private static int ComparePositions(ChunkDrawData left, ChunkDrawData right)
    {
        int byZ = left.ChunkPosition.Z.CompareTo(right.ChunkPosition.Z);
        if (byZ != 0)
            return byZ;

        int byY = left.ChunkPosition.Y.CompareTo(right.ChunkPosition.Y);
        return byY != 0 ? byY : left.ChunkPosition.X.CompareTo(right.ChunkPosition.X);
    }

    private static float MaximumSliceGradient(
        IEnumerable<AtmosChunkSnapshot> snapshots, FlowFieldSet fields, SliceAxis axis, int index)
    {
        float maximum = 0f;
        foreach (var snapshot in snapshots)
        {
            if (!fields.TryGetGradient(snapshot.GridPosition, out float[] gradient))
                continue;

            int length = GetSliceAxisLength(snapshot.Dimensions, axis);
            long local = index - (long)GetAxisComponent(snapshot.GridPosition, axis) * length;
            if (local < 0 || local >= length)
                continue;

            var (width, height, strideU, strideV, origin) = SliceLayout(snapshot.Dimensions, axis, (int)local);
            for (int v = 0; v < height; v++)
            for (int u = 0; u < width; u++)
            {
                float value = gradient[origin + v * strideV + u * strideU];
                if (float.IsFinite(value) && value > maximum)
                    maximum = value;
            }
        }

        return maximum;
    }

    private static (int Width, int Height, int StrideU, int StrideV, int Origin) SliceLayout(
        Int3 dimensions, SliceAxis axis, int local)
    {
        int planeArea = dimensions.X * dimensions.Y;
        return axis switch
        {
            SliceAxis.X => (dimensions.Z, dimensions.Y, planeArea, dimensions.X, local),
            SliceAxis.Y => (dimensions.X, dimensions.Z, 1, planeArea, local * dimensions.X),
            _ => (dimensions.X, dimensions.Y, 1, dimensions.X, local * planeArea)
        };
    }

    private static int FillChunkPlane(
        ChunkDrawData chunk,
        SliceAxis axis,
        int index,
        int planeWidth,
        int offsetU,
        int offsetV,
        int slot,
        int[]? cellChunk,
        ushort[]? cellLocal,
        byte[] pixels)
    {
        var dimensions = chunk.Dimensions;
        int local = index - GetAxisComponent(chunk.ChunkPosition, axis) * GetSliceAxisLength(dimensions, axis);
        var (extentU, extentV, strideU, strideV, origin) = SliceLayout(dimensions, axis, local);

        ReadOnlySpan<VoxelDrawData> cells = chunk.Cells;
        int visible = 0;
        for (int v = 0; v < extentV; v++)
        {
            int dense = (offsetV + v) * planeWidth + offsetU;
            int row = origin + v * strideV;
            for (int u = 0; u < extentU; u++)
            {
                int localIndex = row + u * strideU;
                if (cellChunk != null)
                {
                    cellChunk[dense + u] = slot;
                    cellLocal![dense + u] = (ushort)localIndex;
                }

                ref readonly var cell = ref cells[localIndex];
                if (!cell.IsVisible)
                    continue;

                (byte r, byte g, byte b, _) = cell.Color.ToRgba8();
                int offset = 4 * (dense + u);
                pixels[offset] = r;
                pixels[offset + 1] = g;
                pixels[offset + 2] = b;
                pixels[offset + 3] = byte.MaxValue;
                visible++;
            }
        }

        return visible;
    }

    private static int GetAxisComponent(Int3 position, SliceAxis axis)
    {
        return axis switch
        {
            SliceAxis.X => position.X,
            SliceAxis.Y => position.Y,
            _ => position.Z
        };
    }

    /// <summary>
    ///     Puts the faces of a voxel on the sides of its cell in a slice cut along <paramref name="axis" />.
    /// </summary>
    /// <param name="axis">The slice axis. It is the same as <see cref="SimulationSliceDrawData.Axis" />.</param>
    /// <param name="faces">A combination of voxel faces, such as <see cref="VoxelDrawData.BlockedFaces" />.</param>
    /// <returns>
    ///     The cell edges of the in-plane faces, plus <see cref="SliceCellSides.OutOfPage" /> and
    ///     <see cref="SliceCellSides.IntoPage" /> for the faces on the slice axis.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="axis" /> is not one of the <see cref="SliceAxis" /> values.
    /// </exception>
    /// <remarks>
    ///     The U/V mapping is the one on <see cref="SliceAxis" />.
    /// </remarks>
    /// <example>
    ///     A blocked +X face is the right-hand edge of its cell in a Z slice, and it points away from the viewer in an X
    ///     slice:
    ///     <code>
    ///     SimulationFrameBuilder.ProjectFacesOntoSlice(SliceAxis.Z, VoxelFaces.PosX); // SliceCellSides.PositiveU
    ///     SimulationFrameBuilder.ProjectFacesOntoSlice(SliceAxis.X, VoxelFaces.PosX); // SliceCellSides.IntoPage
    ///     </code>
    /// </example>
    public static SliceCellSides ProjectFacesOntoSlice(SliceAxis axis, VoxelFaces faces)
    {
        (VoxelFaces negativeU, VoxelFaces positiveU, VoxelFaces negativeV, VoxelFaces positiveV) = axis switch
        {
            SliceAxis.X => (VoxelFaces.NegZ, VoxelFaces.PosZ, VoxelFaces.NegY, VoxelFaces.PosY),
            SliceAxis.Y => (VoxelFaces.NegX, VoxelFaces.PosX, VoxelFaces.NegZ, VoxelFaces.PosZ),
            SliceAxis.Z => (VoxelFaces.NegX, VoxelFaces.PosX, VoxelFaces.NegY, VoxelFaces.PosY),
            _ => throw new ArgumentOutOfRangeException(nameof(axis))
        };

        (VoxelFaces outOfPage, VoxelFaces intoPage) = GetSliceAxisFaces(axis);
        var sides = SliceCellSides.None;
        if ((faces & negativeU) != 0)
            sides |= SliceCellSides.NegativeU;

        if ((faces & positiveU) != 0)
            sides |= SliceCellSides.PositiveU;

        if ((faces & negativeV) != 0)
            sides |= SliceCellSides.NegativeV;

        if ((faces & positiveV) != 0)
            sides |= SliceCellSides.PositiveV;

        if ((faces & outOfPage) != 0)
            sides |= SliceCellSides.OutOfPage;

        if ((faces & intoPage) != 0)
            sides |= SliceCellSides.IntoPage;

        return sides;
    }

    /// <summary>
    ///     Gets the two faces on the axis of a slice cut along <paramref name="axis" />, split by the direction they
    ///     point in the view.
    /// </summary>
    /// <param name="axis">The slice axis. It is the same as <see cref="SimulationSliceDrawData.Axis" />.</param>
    /// <returns>The face that points toward the viewer and the face that points away from the viewer.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="axis" /> is not one of the <see cref="SliceAxis" /> values.
    /// </exception>
    /// <remarks>
    ///     The slice shows U to the right and V up, so the viewer looks along -(U × V). A Z slice has +Z toward the
    ///     viewer, an X slice -X, and a Y slice -Y.
    /// </remarks>
    public static (VoxelFaces OutOfPage, VoxelFaces IntoPage) GetSliceAxisFaces(SliceAxis axis)
    {
        return axis switch
        {
            SliceAxis.X => (VoxelFaces.NegX, VoxelFaces.PosX),
            SliceAxis.Y => (VoxelFaces.NegY, VoxelFaces.PosY),
            SliceAxis.Z => (VoxelFaces.PosZ, VoxelFaces.NegZ),
            _ => throw new ArgumentOutOfRangeException(nameof(axis))
        };
    }

    /// <summary>
    ///     Gets the number of slices a chunk has along <paramref name="axis" />.
    /// </summary>
    /// <param name="dimensions">Chunk dimensions.</param>
    /// <param name="axis">Slice axis.</param>
    /// <returns>The component of <paramref name="dimensions" /> along <paramref name="axis" />.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="axis" /> is not a defined axis.</exception>
    public static int GetSliceAxisLength(Int3 dimensions, SliceAxis axis)
    {
        return axis switch
        {
            SliceAxis.X => dimensions.X,
            SliceAxis.Y => dimensions.Y,
            SliceAxis.Z => dimensions.Z,
            _ => throw new ArgumentOutOfRangeException(nameof(axis))
        };
    }

    private static void IncludeGasVolumeRange(
        in AtmosChunkSnapshot snapshot,
        AtmosConfig config,
        ref float minimum,
        ref float maximum)
    {
        if (snapshot.VoxelRoomMap == null)
            return;

        CubicMetre voxelVolume = config.GetVoxelVolume();
        CubicMetre minimumGasVolume = config.GetMinimumGasVolume();
        for (int index = 0; index < snapshot.VoxelRoomMap.Length; index++)
        {
            int room = snapshot.VoxelRoomMap[index];
            if (room != VoxelClassification.RoomVoid && room != VoxelClassification.RoomSolid)
            {
                FiniteRange.Include(
                    AtmosConfigSnapshot.GetGasVolume(voxelVolume, minimumGasVolume, in snapshot, index),
                    ref minimum,
                    ref maximum);
            }
        }
    }

    private static ChunkDrawData BuildChunk(
        AtmosChunkSnapshot snapshot,
        ChunkIdentity identity,
        IVisualizationMethod visualization,
        VisualizationDataRequirements faceData,
        ulong visualizationMappingRevision,
        VisualizationRange range,
        FlowFieldSet? flowFields,
        VelocityFieldSet? velocityFields,
        AtmosConfig config)
    {
        int voxelCount = ValidateSnapshot(snapshot, visualization.RequiredData | faceData);
        bool includeGasVolume = (visualization.RequiredData & VisualizationDataRequirements.GasVolume) != 0;
        CubicMetre voxelVolume = config.GetVoxelVolume();
        CubicMetre minimumGasVolume = config.GetMinimumGasVolume();
        bool includeBlockedFaces = (faceData & VisualizationDataRequirements.BlockedFaces) != 0;
        bool includePermeability = (faceData & VisualizationDataRequirements.Permeability) != 0;
        if (voxelCount == 0)
        {
            return new ChunkDrawData(
                identity,
                snapshot.Dimensions,
                snapshot.Version.Revision,
                visualization.Id,
                visualizationMappingRevision,
                [],
                0,
                0,
                0,
                0,
                faceData,
                0);
        }

        var cells = new VoxelDrawData[voxelCount];
        var topologyHash = new StableHash64();
        var styleHash = new StableHash64();
        topologyHash.Add(identity.Generation);
        topologyHash.Add(snapshot.Dimensions.X);
        topologyHash.Add(snapshot.Dimensions.Y);
        topologyHash.Add(snapshot.Dimensions.Z);
        styleHash.Add(visualization.Id);
        var faceHash = new StableHash64();

        int visibleCount = 0;
        bool summarizeGases = (visualization.RequiredData & VisualizationDataRequirements.Gases) != 0;
        VelocityField velocity = default;
        bool hasVelocity = velocityFields != null && velocityFields.TryGet(snapshot.GridPosition, out velocity);
        float[]? densities = null;
        float[]? gradients = null;
        flowFields?.TryGetDensity(snapshot.GridPosition, out densities);
        flowFields?.TryGetGradient(snapshot.GridPosition, out gradients);

        // A visualization that keeps the default of all fields may not read the missing one, so only named fields
        // hide cells.
        var missingData = VisualizationDataRequirements.None;
        if (visualization.RequiredData != VisualizationDataRequirements.All)
        {
            if (!hasVelocity)
                missingData |= VisualizationDataRequirements.Velocity;

            if (densities == null)
                missingData |= VisualizationDataRequirements.Density;

            if (gradients == null)
                missingData |= VisualizationDataRequirements.DensityGradient;

            if (!includePermeability)
                missingData |= VisualizationDataRequirements.Permeability;

            missingData &= visualization.RequiredData;
        }

        int invalidCount = 0;
        int aboveCount = 0;
        int belowCount = 0;
        bool hasMissingData = false;
        for (int index = 0; index < voxelCount; index++)
        {
            ushort localIndex = checked((ushort)index);
            int roomId = snapshot.VoxelRoomMap[index];
            bool canContainAir = roomId != VoxelClassification.RoomVoid &&
                                 roomId != VoxelClassification.RoomSolid;

            bool isInVisualizationDomain = canContainAir ||
                                           visualization.CellDomain == VisualizationCellDomain.AllCells;

            (float totalMoles, int primaryGasId) = summarizeGases
                ? GetGasSummary(snapshot.Gases, localIndex)
                : (0f, -1);

            Kelvin temperature = snapshot.Temperature.Length == voxelCount
                ? snapshot.Temperature[index]
                : float.NaN;

            Pascal pressure = snapshot.TotalPressure.Length == voxelCount
                ? snapshot.TotalPressure[index]
                : float.NaN;

            float velocityX = hasVelocity ? velocity.X[index] : float.NaN;
            float velocityY = hasVelocity ? velocity.Y[index] : float.NaN;
            float velocityZ = hasVelocity ? velocity.Z[index] : float.NaN;

            // Code can make snapshots directly, so this line removes the reserved bits before they get to a renderer.
            var blockedFaces = includeBlockedFaces
                ? snapshot.BlockedFaces[index] & VoxelFaces.All
                : VoxelFaces.None;

            float permeability = includePermeability ? snapshot.Permeability[index] : float.NaN;
            CubicMetre gasVolume = includeGasVolume && canContainAir
                ? AtmosConfigSnapshot.GetGasVolume(voxelVolume, minimumGasVolume, in snapshot, index)
                : float.NaN;

            var sample = new VoxelSample(
                localIndex,
                roomId,
                temperature,
                pressure,
                velocityX,
                velocityY,
                velocityZ,
                totalMoles,
                primaryGasId,
                new VoxelGasData(snapshot.Gases, localIndex))
            {
                Range = range,
                Density = densities != null ? densities[index] : float.NaN,
                DensityGradient = gradients != null ? gradients[index] : float.NaN,
                BlockedFaces = blockedFaces,
                Permeability = permeability,
                GasVolume = gasVolume / UnitConversions.Units.CubicMetre
            };

            var color = default(ColorRgba);
            var valueState = VisualizationValueState.Normal;
            bool visible = false;
            if (isInVisualizationDomain)
            {
                if (missingData != VisualizationDataRequirements.None)
                    hasMissingData = true;
                else
                    visible = visualization.TryGetColor(sample, out color, out valueState);
            }

            if (visible)
            {
                color = ToOpaqueFiniteColor(color);
                switch (valueState)
                {
                    case VisualizationValueState.Invalid:
                        invalidCount++;
                        break;
                    case VisualizationValueState.AboveRange:
                        aboveCount++;
                        break;
                    case VisualizationValueState.BelowRange:
                        belowCount++;
                        break;
                }
            }
            else
                valueState = VisualizationValueState.Normal;

            cells[index] = new VoxelDrawData(
                visible,
                VoxelFaceMask.None,
                sample.Temperature,
                sample.Pressure,
                sample.VelocityX,
                sample.VelocityY,
                sample.VelocityZ,
                sample.TotalMoles,
                sample.PrimaryGasId,
                sample.RoomId,
                visible ? color : default,
                blockedFaces,
                permeability)
            {
                ValueState = valueState
            };

            if (faceData != VisualizationDataRequirements.None)
            {
                faceHash.Add((byte)blockedFaces);
                faceHash.Add(BitConverter.SingleToUInt32Bits(permeability));
            }

            if (visible)
            {
                visibleCount++;
                styleHash.Add(PackColor(color));
            }
            else
                styleHash.Add(0u);
        }

        int surfaceFaceCount = AddVisibleFaceMasks(cells, snapshot.Dimensions, ref topologyHash);

        return new ChunkDrawData(
            identity,
            snapshot.Dimensions,
            snapshot.Version.Revision,
            visualization.Id,
            visualizationMappingRevision,
            cells,
            topologyHash.Value,
            styleHash.Value,
            visibleCount,
            surfaceFaceCount,
            faceData,
            faceData == VisualizationDataRequirements.None ? 0 : faceHash.Value,
            new ChunkValueCounts(invalidCount, aboveCount, belowCount, hasMissingData));
    }

    private static int AddVisibleFaceMasks(
        VoxelDrawData[] cells,
        Int3 dimensions,
        ref StableHash64 topologyHash)
    {
        // Chunk-boundary faces stay exposed. Each retained chunk is then self-contained and can be focused or
        // hidden without remeshing its neighbors. This method removes only intra-chunk faces.
        int surfaceFaceCount = 0;
        for (int index = 0; index < cells.Length; index++)
        {
            if (!cells[index].IsVisible)
            {
                topologyHash.Add(0u);
                continue;
            }

            int x = index % dimensions.X;
            int yz = index / dimensions.X;
            int y = yz % dimensions.Y;
            int z = yz / dimensions.Y;
            var mask = VoxelFaceMask.None;

            if (x == 0 || !cells[index - 1].IsVisible)
                mask |= VoxelFaceMask.NegativeX;

            if (x == dimensions.X - 1 || !cells[index + 1].IsVisible)
                mask |= VoxelFaceMask.PositiveX;

            if (y == 0 || !cells[index - dimensions.X].IsVisible)
                mask |= VoxelFaceMask.NegativeY;

            if (y == dimensions.Y - 1 || !cells[index + dimensions.X].IsVisible)
                mask |= VoxelFaceMask.PositiveY;

            int xyStride = dimensions.X * dimensions.Y;
            if (z == 0 || !cells[index - xyStride].IsVisible)
                mask |= VoxelFaceMask.NegativeZ;

            if (z == dimensions.Z - 1 || !cells[index + xyStride].IsVisible)
                mask |= VoxelFaceMask.PositiveZ;

            cells[index] = cells[index] with { VisibleFaces = mask };
            int faceCount = CountFaces(mask);
            surfaceFaceCount += faceCount;
            topologyHash.Add(VisibleTopologyFlag | (byte)mask);
        }

        return surfaceFaceCount;
    }

    /// <summary>
    ///     Packs a color into 8-bit channels plus a visible flag, so the style hash needs one step per voxel. A color
    ///     change that stays below one 8-bit step cannot change a rendered pixel, so the hash may ignore it.
    /// </summary>
    private static uint PackColor(ColorRgba color)
    {
        (byte r, byte g, byte b, _) = color.ToRgba8();
        return VisibleStyleFlag | (uint)r << 16 | (uint)g << 8 | b;
    }

    private static bool CanReuse(
        SimulationDrawData? previousFrame,
        string visualizationId,
        ulong visualizationMappingRevision,
        VisualizationDataRequirements faceData,
        AtmosChunkSnapshot snapshot,
        ChunkIdentity identity,
        out ChunkDrawData chunk)
    {
        if (snapshot.Version != default &&
            previousFrame != null &&
            previousFrame.Chunks.TryGetValue(snapshot.GridPosition, out chunk!) &&
            chunk.Identity == identity &&
            string.Equals(chunk.VisualizationId, visualizationId, StringComparison.OrdinalIgnoreCase) &&
            chunk.VisualizationMappingRevision == visualizationMappingRevision &&
            chunk.FaceData == faceData &&
            chunk.SourceRevision == snapshot.Version.Revision)
        {
            return true;
        }

        chunk = null!;
        return false;
    }

    private static bool NeighborsUnchanged(
        SimulationDrawData previousFrame,
        Dictionary<Int3, AtmosChunkSnapshot> snapshots,
        Int3 position)
    {
        ReadOnlySpan<Int3> offsets =
        [
            new(-1, 0, 0), new(1, 0, 0), new(0, -1, 0), new(0, 1, 0), new(0, 0, -1), new(0, 0, 1)
        ];

        foreach (var offset in offsets)
        {
            var neighbor = new Int3(position.X + offset.X, position.Y + offset.Y, position.Z + offset.Z);
            bool hasCurrent = snapshots.TryGetValue(neighbor, out var current);
            bool hasPrevious = previousFrame.Chunks.TryGetValue(neighbor, out var previous);
            if (hasCurrent != hasPrevious)
                return false;

            if (!hasCurrent)
                continue;

            if (current.Version == default ||
                previous!.Identity != new ChunkIdentity(neighbor, current.Version.Generation) ||
                previous.SourceRevision != current.Version.Revision)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryRetainChunk(
        SimulationDrawData? previousFrame,
        Int3 position,
        ChunkIdentity identity,
        out ChunkDrawData chunk)
    {
        if (previousFrame != null &&
            previousFrame.Chunks.TryGetValue(position, out chunk!) &&
            chunk.Identity == identity)
        {
            return true;
        }

        chunk = null!;
        return false;
    }

    private static ColorRgba ToOpaqueFiniteColor(ColorRgba color)
    {
        static float Channel(float value)
        {
            return FloatMath.ClampUnitInterval(value);
        }

        return new ColorRgba(Channel(color.R), Channel(color.G), Channel(color.B));
    }

    private static int ValidateSnapshot(
        AtmosChunkSnapshot snapshot,
        VisualizationDataRequirements requirements)
    {
        if (!snapshot.IsSnapshotValid)
            throw new ArgumentException("Snapshot metadata and detached arrays are not initialized.", nameof(snapshot));

        if (snapshot.Dimensions.X <= 0 || snapshot.Dimensions.Y <= 0 || snapshot.Dimensions.Z <= 0)
            throw new ArgumentException("Snapshot dimensions must be positive.", nameof(snapshot));

        int voxelCount = checked(snapshot.Dimensions.X * snapshot.Dimensions.Y * snapshot.Dimensions.Z);
        if (voxelCount > ushort.MaxValue)
        {
            throw new ArgumentException(
                "Snapshot voxel count exceeds the supported ushort index range.",
                nameof(snapshot));
        }

        if (snapshot.VoxelRoomMap == null ||
            snapshot.VoxelRoomMap.Length != voxelCount)
        {
            throw new ArgumentException("Snapshot classifications do not match its dimensions.", nameof(snapshot));
        }

        if ((requirements & VisualizationDataRequirements.Pressure) != 0 &&
            snapshot.TotalPressure.Length != voxelCount)
            throw new ArgumentException("The visualization requires a complete pressure field.", nameof(snapshot));

        if ((requirements & VisualizationDataRequirements.Temperature) != 0 &&
            snapshot.Temperature.Length != voxelCount)
            throw new ArgumentException("The visualization requires a complete temperature field.", nameof(snapshot));

        if ((requirements & VisualizationDataRequirements.Velocity) != 0 &&
            !snapshot.HasFields(VelocityFieldSet.RequiredFields))
            throw new ArgumentException("The visualization requires the gas channels and solver arrays.", nameof(snapshot));

        if ((requirements & VisualizationDataRequirements.BlockedFaces) != 0 &&
            snapshot.BlockedFaces?.Length != voxelCount)
            throw new ArgumentException("The frame requires a complete blocked-face field.", nameof(snapshot));

        if ((requirements & VisualizationDataRequirements.Permeability) != 0 &&
            snapshot.Permeability?.Length != voxelCount)
            throw new ArgumentException("The frame requires a complete permeability field.", nameof(snapshot));

        if ((requirements & VisualizationDataRequirements.GasVolume) != 0 &&
            (snapshot.HostOccupiedVolume?.Length != voxelCount || snapshot.StageOccupiedVolume?.Length != voxelCount))
            throw new ArgumentException("The visualization requires complete occupied volume fields.", nameof(snapshot));

        if (snapshot.Gases == null)
            throw new ArgumentException("Snapshot gas channels are not initialized.", nameof(snapshot));

        if ((requirements & (VisualizationDataRequirements.Gases | FlowFieldRequirements)) == 0)
            return voxelCount;

        foreach (var gas in snapshot.Gases)
        {
            if (gas.Moles == null || gas.Moles.Length != voxelCount)
                throw new ArgumentException("A snapshot gas channel does not match its dimensions.", nameof(snapshot));
        }

        return voxelCount;
    }

    private static void AddGasIds(AtmosChunkSnapshot snapshot, ISet<int> destination)
    {
        if (snapshot.Gases == null)
            return;

        foreach (var gas in snapshot.Gases)
            destination.Add(gas.GasId);
    }

    private static (float totalMoles, int primaryGasId) GetGasSummary(
        GasSnapshot[] gases,
        ushort localIndex)
    {
        float totalMoles = 0f;
        float maximumMoles = 0f;
        int primaryGasId = -1;

        foreach (var gas in gases)
        {
            // The frame data is float with no quantity annotation, so the quantity check stops at the snapshot read.
#pragma warning disable QNT002
            float moles = gas.Moles[localIndex];
#pragma warning restore QNT002
            if (float.IsFinite(moles) && moles > 0f)
                totalMoles += moles;

            if (moles > maximumMoles ||
                moles == maximumMoles && moles > 0f && (primaryGasId < 0 || gas.GasId < primaryGasId))
            {
                maximumMoles = moles;
                primaryGasId = gas.GasId;
            }
        }

        return (totalMoles, primaryGasId);
    }

    private static int ClampSliceIndex(Int3 dimensions, SliceAxis axis, int sliceIndex)
    {
        int maximum = Math.Max(GetSliceAxisLength(dimensions, axis) - 1, 0);
        return Math.Clamp(sliceIndex, 0, maximum);
    }

    /// <summary>
    ///     Gets the size of a slice in slice coordinates.
    /// </summary>
    /// <param name="dimensions">The size of the sliced box.</param>
    /// <param name="axis">The axis the slice is perpendicular to.</param>
    /// <returns>
    ///     The width along U and the height along V, with the U/V mapping of <see cref="SliceAxis" />.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="axis" /> is not a defined axis.</exception>
    public static (int width, int height) GetSliceDimensions(Int3 dimensions, SliceAxis axis)
    {
        return axis switch
        {
            SliceAxis.X => (dimensions.Z, dimensions.Y),
            SliceAxis.Y => (dimensions.X, dimensions.Z),
            SliceAxis.Z => (dimensions.X, dimensions.Y),
            _ => throw new ArgumentOutOfRangeException(nameof(axis))
        };
    }

    /// <summary>
    ///     Maps slice coordinates to box coordinates.
    /// </summary>
    /// <param name="axis">The axis the slice is perpendicular to.</param>
    /// <param name="sliceIndex">The index along <paramref name="axis" />.</param>
    /// <param name="u">The first slice coordinate.</param>
    /// <param name="v">The second slice coordinate.</param>
    /// <returns>The x, y, and z coordinates. See <see cref="GetSliceDimensions" /> for the axis order.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="axis" /> is not a defined axis.</exception>
    public static (int x, int y, int z) MapSliceToLocal(
        SliceAxis axis,
        int sliceIndex,
        int u,
        int v)
    {
        return axis switch
        {
            SliceAxis.X => (sliceIndex, v, u),
            SliceAxis.Y => (u, sliceIndex, v),
            SliceAxis.Z => (u, v, sliceIndex),
            _ => throw new ArgumentOutOfRangeException(nameof(axis))
        };
    }

    private static int CountFaces(VoxelFaceMask mask)
    {
        int value = (byte)mask;
        int count = 0;
        while (value != 0)
        {
            count += value & 1;
            value >>= 1;
        }

        return count;
    }

    private struct StableHash64
    {
        private const ulong OffsetBasis = 14695981039346656037UL;
        private const ulong Prime = 1099511628211UL;
        private ulong _value;

        public ulong Value => _value == 0 ? OffsetBasis : _value;

        public void Add(bool value)
        {
            Add(value ? (byte)1 : (byte)0);
        }

        public void Add(byte value)
        {
            EnsureInitialized();
            _value ^= value;
            _value *= Prime;
        }

        public void Add(int value)
        {
            Add(unchecked((uint)value));
        }

        public void Add(long value)
        {
            Add(unchecked((ulong)value));
        }

        public void Add(ulong value)
        {
            Add((uint)value);
            Add((uint)(value >> 32));
        }

        // One xor and one multiply per 32-bit word. The hash only detects change, so it skips FNV's per-byte steps,
        // which cost about twenty dependent multiplies per voxel.
        public void Add(uint value)
        {
            EnsureInitialized();
            _value = (_value ^ value) * Prime;
        }

        public void Add(string value)
        {
            foreach (char character in value)
                Add(character);
        }

        public void Add(ColorRgba color)
        {
            Add(PackColor(color));
        }

        private void EnsureInitialized()
        {
            if (_value == 0)
                _value = OffsetBasis;
        }
    }
}