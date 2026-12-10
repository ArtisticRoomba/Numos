using System.Diagnostics.CodeAnalysis;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim;

internal sealed partial class AtmosKernel
{
    /// <summary>
    ///     The voxels of a local box that a classification edit includes.
    /// </summary>
    private enum ClassificationShape : byte
    {
        /// <summary>
        ///     All voxels of the chunk, stored with one
        ///     <see cref="AtmosChunk.SetChunkClassification(VoxelClassification)" /> call.
        /// </summary>
        Chunk,

        /// <summary>
        ///     All voxels of the box.
        /// </summary>
        Box,

        /// <summary>
        ///     The voxels on the outer faces of the box. The Z faces count only when the box has more than one layer.
        /// </summary>
        Shell
    }

    [Flags]
    private enum ChunkFaces : byte
    {
        None = 0,
        NegX = 1,
        PosX = 2,
        NegY = 4,
        PosY = 8,
        NegZ = 16,
        PosZ = 32,
        All = NegX | PosX | NegY | PosY | NegZ | PosZ
    }

    /// <summary>
    ///     Gets the number of chunks currently registered with the kernel.
    /// </summary>
    /// <remarks>The count includes both awake and sleeping chunks.</remarks>
    internal int ChunkCount
    {
        get
        {
            lock (StateGate)
            {
                return _chunkMap.Count;
            }
        }
    }

    /// <summary>
    ///     Returns a detached list of the currently registered chunk-grid positions.
    /// </summary>
    internal Int3[] GetChunkPositions()
    {
        lock (StateGate)
        {
            return _chunkMap.Keys.ToArray();
        }
    }

    /// <summary>
    ///     Returns the chunk storage itself, not a copy, for the tests and benchmarks that read kernel state directly.
    /// </summary>
    internal AtmosChunk GetChunkForDangerousAccess(Int3 position)
    {
        lock (StateGate)
        {
            return GetChunk(position);
        }
    }

    /// <summary>
    ///     Returns registered positions only when the chunk collection changed.
    /// </summary>
    internal bool TryGetChunkPositions(
        long knownRevision,
        out long revision,
        out Int3[] positions)
    {
        lock (StateGate)
        {
            revision = _chunkCollectionRevision;
            if (revision == knownRevision)
            {
                positions = [];
                return false;
            }

            positions = _chunkMap.Keys.ToArray();
            return true;
        }
    }

    /// <summary>
    ///     Rejects public operations that would begin another tick from a running solver callback.
    /// </summary>
    internal void EnsureCanExecuteTick()
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("update the simulation recursively");
        }
    }

    /// <summary>
    ///     Applies the owning world's detached configuration to subsequent simulation operations.
    /// </summary>
    /// <param name="config">The detached canonical configuration.</param>
    /// <remarks>Configuration is world state, so the world records the change, not the kernel.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
    internal void SetAtmosConfig(AtmosConfigSnapshot config)
    {
        lock (StateGate)
        {
            ArgumentNullException.ThrowIfNull(config);
            config.ValidateGasRegistry();
            Volatile.Write(ref _config, config);
        }
    }

    /// <summary>
    ///     Gives each chunk the gas volume inputs of the applied configuration. Then builds the pressure and heat
    ///     capacity caches and the vacuum flags again for each chunk that has a gas channel, and marks each of these
    ///     chunks changed.
    /// </summary>
    /// <remarks>
    ///     The world calls this after a configuration change that changes a gas volume input, the pressure law or a
    ///     heat capacity, and
    ///     after a grid-only checkpoint restore. The caches then hold the bits that the applied configuration gives.
    ///     The chunks keep their sleep state. The world calls it when no stage runs: between ticks, or after the last
    ///     stage of the tick that queued the change. The call does not change <see cref="CurrentTickConfig" /> and its
    ///     solver data.
    /// </remarks>
    internal void RefreshDerivedState()
    {
        lock (StateGate)
        {
            AtmosConfigSnapshot config = _config;
            foreach (var chunk in OrderedChunks())
            {
                SetGasVolumeInputs(chunk, config);
                if (chunk.ActiveGasCount == 0)
                    continue;

                DerivedStateRefresh.RefreshChunk(chunk, config);
                chunk.MarkChanged();
            }
        }
    }

    /// <summary>
    ///     Aligns a newly registered kernel with its containing world's completed-tick count.
    /// </summary>
    /// <param name="tickCount">The nonnegative world tick at registration time.</param>
    internal void SetInitialWorldTickCount(long tickCount)
    {
        lock (StateGate)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(tickCount);
            if (TickCount != 0)
                throw new InvalidOperationException("Only a new simulation can be aligned with world time.");

            TickCount = tickCount;
        }
    }

    internal AtmosConfigSnapshot GetAtmosConfig()
    {
        return Volatile.Read(ref _config);
    }

    private static void SetGasVolumeInputs(AtmosChunk chunk, AtmosConfigSnapshot config)
    {
        chunk.SetGasVolumeInputs(config.VoxelVolume, config.MinimumGasVolume);
    }

    /// <summary>
    ///     Registers an initialized chunk at its grid position.
    /// </summary>
    /// <param name="chunk">The chunk whose lifetime becomes owned by this kernel.</param>
    /// <exception cref="InvalidOperationException">
    ///     Another chunk is already registered at <paramref name="chunk" />'s grid position.
    /// </exception>
    internal void RegisterChunk(AtmosChunk chunk)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("register a chunk during the current tick");
            if (chunk.Dimensions != _dimensions)
                throw new ArgumentException("Chunk dimensions must match the simulation.", nameof(chunk));

            if (!_chunkMap.TryAdd(chunk.GridPosition, chunk))
                throw new InvalidOperationException($"A chunk is already registered at {chunk.GridPosition}.");

            chunk.DenseId = _freeChunkDenseIds.Count > 0 ? _freeChunkDenseIds.Pop() : _nextChunkDenseId++;
            chunk.LifecycleClock = LifecycleClock;
            SetGasVolumeInputs(chunk, _config);
            WakeSleepingNeighbors(chunk.GridPosition);
            _chunkCollectionRevision++;
            LifecycleClock.Advance();
            if (ShouldRecord) RecordOperation(new CreateChunkOperation(chunk.GridPosition));
        }
    }

    /// <summary>
    ///     Removes and releases the chunk at a grid position.
    /// </summary>
    /// <param name="position">The chunk-grid position to remove.</param>
    /// <returns><see langword="true" /> if a chunk was removed; otherwise, <see langword="false" />.</returns>
    internal bool UnregisterChunk(Int3 position)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("unregister a chunk used by the current tick");
            if (!_chunkMap.TryRemove(position, out var chunk))
                return false;

            chunk.Release();
            chunk.LifecycleClock = null;
            _freeChunkDenseIds.Push(chunk.DenseId);
            _chunkCollectionRevision++;
            LifecycleClock.Advance();
            if (ShouldRecord) RecordOperation(new RemoveChunkOperation(position));
            return true;
        }
    }

    /// <summary>
    ///     Creates, initializes, and registers a chunk owned by this kernel.
    /// </summary>
    /// <param name="position">The chunk's position in the chunk grid.</param>
    /// <param name="width">The number of voxels along the local x-axis.</param>
    /// <param name="height">The number of voxels along the local y-axis.</param>
    /// <param name="depth">The number of voxels along the local z-axis.</param>
    /// <exception cref="InvalidOperationException">A chunk is already registered at <paramref name="position" />.</exception>
    internal void CreateAndRegisterChunk(Int3 position, int width, int height, int depth)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("register a chunk during the current tick");
            if (_chunkMap.ContainsKey(position))
                throw new InvalidOperationException($"A chunk is already registered at {position}.");

            var chunk = new AtmosChunk(width, height, depth);
            chunk.Initialize(position, width, height, depth);
            RegisterChunk(chunk);
        }
    }

    /// <summary>
    ///     Creates a detached snapshot of the chunk at a grid position.
    /// </summary>
    /// <param name="position">The chunk-grid position to inspect.</param>
    /// <returns>A snapshot with every detached field (<see cref="AtmosChunkSnapshotFields.All" />).</returns>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    internal AtmosChunkSnapshot GetChunkSnapshot(Int3 position)
    {
        lock (StateGate)
        {
            return GetChunk(position).GetNetworkSnapshot(AtmosChunkSnapshotFields.All);
        }
    }

    /// <summary>
    ///     Captures detached interaction details for one voxel without cloning whole chunk fields.
    /// </summary>
    internal AtmosVoxelSnapshot GetVoxelSnapshot(Int3 position, ushort localVoxelIndex)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            return CreateVoxelSnapshot(chunk, position, localVoxelIndex);
        }
    }

    /// <summary>
    ///     Captures one voxel only when the chunk is still at the exact presentation version.
    /// </summary>
    internal bool TryGetVoxelSnapshot(
        Int3 position,
        ushort localVoxelIndex,
        AtmosChunkVersion expectedVersion,
        out AtmosVoxelSnapshot snapshot)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            if (chunk.Version != expectedVersion)
            {
                snapshot = default;
                return false;
            }

            snapshot = CreateVoxelSnapshot(chunk, position, localVoxelIndex);
            return true;
        }
    }

    private AtmosVoxelSnapshot CreateVoxelSnapshot(
        AtmosChunk chunk,
        Int3 position,
        ushort localVoxelIndex)
    {
        ValidateVoxelIndex(chunk, localVoxelIndex);
        var gases = new VoxelGasSnapshot[chunk.ActiveGasCount];
        for (int gas = 0; gas < gases.Length; gas++)
        {
            gases[gas] = new VoxelGasSnapshot(
                chunk.ActiveGases[gas].GasId,
                chunk.ActiveGases[gas].Moles[localVoxelIndex]);
        }

        CubicMetre gasVolume = GetHostGasVolume(chunk, localVoxelIndex);

        return new AtmosVoxelSnapshot(
            chunk.Version,
            position,
            localVoxelIndex,
            chunk.VoxelRoomMap[localVoxelIndex],
            chunk.BlockedFaces[localVoxelIndex],
            chunk.Permeability[localVoxelIndex],
            gasVolume,
            chunk.TotalPressure[localVoxelIndex],
            chunk.Temperature[localVoxelIndex],
            gases);
    }

    /// <summary>
    ///     Creates a detached snapshot only when the chunk differs from a known version.
    /// </summary>
    internal bool TryGetChunkSnapshot(
        Int3 position,
        AtmosChunkVersion knownVersion,
        out AtmosChunkSnapshot snapshot)
    {
        return TryGetChunkSnapshot(
            position,
            knownVersion,
            AtmosChunkSnapshotFields.All,
            out snapshot);
    }

    /// <summary>
    ///     Creates selected detached fields only when the chunk differs from a known version.
    /// </summary>
    internal bool TryGetChunkSnapshot(
        Int3 position,
        AtmosChunkVersion knownVersion,
        AtmosChunkSnapshotFields fields,
        out AtmosChunkSnapshot snapshot)
    {
        if ((fields & ~AtmosChunkSnapshotFields.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(fields));

        lock (StateGate)
        {
            var chunk = GetChunk(position);
            if (chunk.Version == knownVersion)
            {
                snapshot = default;
                return false;
            }

            snapshot = chunk.GetNetworkSnapshot(fields);
            return true;
        }
    }

    /// <summary>
    ///     Captures every changed request from one coherent simulation state.
    /// </summary>
    internal AtmosChunkSnapshotBatch GetChangedChunkSnapshots(
        IReadOnlyList<AtmosChunkSnapshotRequest> requests)
    {
        lock (StateGate)
        {
            var positions = new HashSet<Int3>();
            for (int index = 0; index < requests.Count; index++)
            {
                var request = requests[index];
                if ((request.Fields & ~AtmosChunkSnapshotFields.All) != 0)
                    throw new ArgumentOutOfRangeException(nameof(requests), "A request contains invalid fields.");

                if (!positions.Add(request.Position))
                {
                    throw new ArgumentException(
                        $"Chunk {request.Position} was requested more than once.",
                        nameof(requests));
                }
            }

            var changed = new List<AtmosChunkSnapshot>(requests.Count);
            for (int index = 0; index < requests.Count; index++)
            {
                var request = requests[index];
                // Handle lists are detached. A concurrent unregistration between enumeration
                // and this batch shows up as the chunk missing from the result.
                if (!_chunkMap.TryGetValue(request.Position, out var chunk) || chunk.Version == request.KnownVersion)
                {
                    continue;
                }

                changed.Add(chunk.GetNetworkSnapshot(request.Fields));
            }

            return new AtmosChunkSnapshotBatch(TickCount, changed.ToArray());
        }
    }

    /// <summary>
    ///     Assigns one classification to every voxel in a chunk.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="classification">The room, solid, or void classification to assign.</param>
    /// <param name="displacement">What occurs to the gas of an air voxel that changes to solid.</param>
    /// <remarks>
    ///     A change between air, solid and void wakes the chunk and its face neighbours, as
    ///     <see cref="ApplyClassification" /> gives.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="displacement" /> is not a defined value.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Nothing changes, and the kernel records nothing.
    /// </exception>
    internal void SetChunkClassification(
        Int3 position, VoxelClassification classification,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        lock (StateGate)
        {
            ThrowIfDisplacingDuringTick(classification, displacement);
            var chunk = GetChunk(position);
            ApplyClassification(chunk, ClassificationShape.Chunk, default, default, classification, displacement);

            if (ShouldRecord) RecordOperation(new SetChunkClassificationOperation(position, classification, displacement));
        }
    }

    /// <summary>
    ///     Assigns one classification to the voxels on every simulated outer face of a chunk.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="classification">The room, solid, or void classification to assign.</param>
    /// <param name="displacement">What occurs to the gas of an air voxel that changes to solid.</param>
    /// <remarks>
    ///     X and Y faces are always included. Z faces are included only for chunks with more than one
    ///     layer, since sealing a single-layer chunk's only Z layer would classify every voxel in it
    ///     and not only its perimeter. A change between air, solid and void wakes the chunk and its face
    ///     neighbours, as <see cref="ApplyClassification" /> gives.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="displacement" /> is not a defined value.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Nothing changes, and the kernel records nothing.
    /// </exception>
    internal void SetChunkBoundaryClassification(
        Int3 position, VoxelClassification classification,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        lock (StateGate)
        {
            ThrowIfDisplacingDuringTick(classification, displacement);
            var chunk = GetChunk(position);
            var dimensions = chunk.Dimensions;
            ApplyClassification(
                chunk,
                ClassificationShape.Shell,
                Int3.Zero,
                new Int3(dimensions.X - 1, dimensions.Y - 1, dimensions.Z - 1),
                classification,
                displacement);

            if (ShouldRecord)
                RecordOperation(new SetChunkBoundaryClassificationOperation(position, classification, displacement));
        }
    }

    /// <summary>
    ///     Assigns a classification to one voxel addressed by its flat local index.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="classification">The room, solid, or void classification to assign.</param>
    /// <param name="displacement">What occurs to the gas of the voxel when it changes from air to solid.</param>
    /// <remarks>
    ///     A change between air, solid and void wakes the chunk and its face neighbours, as
    ///     <see cref="ApplyClassification" /> gives.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, or <paramref name="displacement" /> is not a
    ///     defined value.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Nothing changes, and the kernel records nothing.
    /// </exception>
    internal void SetVoxelClassification(
        Int3 position, ushort localVoxelIndex,
        VoxelClassification classification,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        lock (StateGate)
        {
            ThrowIfDisplacingDuringTick(classification, displacement);
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            var voxel = chunk.GetXyzInt3(localVoxelIndex);
            ApplyClassification(chunk, ClassificationShape.Box, voxel, voxel, classification, displacement);
            if (ShouldRecord)
            {
                RecordOperation(
                    new SetVoxelClassificationOperation(position, localVoxelIndex, classification, displacement));
            }
        }
    }

    /// <summary>
    ///     Assigns a classification to one voxel addressed by local coordinates.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="classification">The room, solid, or void classification to assign.</param>
    /// <param name="displacement">What occurs to the gas of the voxel when it changes from air to solid.</param>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, or <paramref name="displacement" /> is not a defined value.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Nothing changes, and the kernel records nothing.
    /// </exception>
    internal void SetVoxelClassification(
        Int3 position, int x, int y, int z,
        VoxelClassification classification,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            SetVoxelClassification(position, GetValidatedVoxelIndex(chunk, x, y, z), classification, displacement);
        }
    }

    /// <summary>
    ///     Assigns one classification to a set of voxels in one or more registered chunks, as one edit.
    /// </summary>
    /// <param name="voxels">
    ///     The voxels, in a random order. If the set contains a voxel two times, the kernel classifies it one time.
    /// </param>
    /// <param name="classification">The room, solid, or void classification to assign.</param>
    /// <param name="displacement">What occurs to the gas of an air voxel that changes to solid.</param>
    /// <remarks>
    ///     <para>
    ///         The kernel validates each voxel before it changes one. Then it collects the displaced gas of the full
    ///         set and classifies the voxels chunk by chunk in canonical order. Then it puts the gas into the
    ///         receivers, as <see cref="EditVoxelBox" /> does for a box. A voxel of the set does not receive gas that
    ///         the edit moves out of a different voxel of the set. Each chunk wakes as
    ///         <see cref="ApplyClassification" /> gives.
    ///     </para>
    ///     <para>
    ///         The edit records one <see cref="SetVoxelSetClassificationOperation" /> with the voxels in canonical
    ///         order. An empty set changes nothing and records nothing.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="voxels" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     The voxels are in more than <see cref="SetVoxelSetClassificationOperation.MaxChunkCount" /> chunks.
    /// </exception>
    /// <exception cref="KeyNotFoundException">A voxel refers to a chunk that is not registered.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A voxel index is not in its chunk, or <paramref name="displacement" /> is not a defined value.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <paramref name="classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Nothing changes, and the kernel records nothing.
    /// </exception>
    internal void SetVoxelSetClassification(
        IReadOnlyList<AtmosVoxelAddress> voxels,
        VoxelClassification classification,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        ArgumentNullException.ThrowIfNull(voxels);
        if (displacement is not (GasDisplacement.Delete or GasDisplacement.Displace))
            throw new ArgumentOutOfRangeException(nameof(displacement), displacement, "Unknown gas displacement.");

        lock (StateGate)
        {
            ThrowIfDisplacingDuringTick(classification, displacement);
            AtmosVoxelAddress[] sorted = SortDistinct(voxels);
            if (sorted.Length == 0)
                return;

            if (SetVoxelSetClassificationOperation.CountChunks(sorted) > SetVoxelSetClassificationOperation.MaxChunkCount)
            {
                throw new ArgumentException(
                    $"A voxel set can span at most {SetVoxelSetClassificationOperation.MaxChunkCount} chunks.",
                    nameof(voxels));
            }

            var runs = new List<(AtmosChunk Chunk, int First, int End)>();
            int first = 0;
            while (first < sorted.Length)
            {
                var chunk = GetChunk(sorted[first].Chunk);
                int end = first;
                while (end < sorted.Length && sorted[end].Chunk == sorted[first].Chunk)
                    ValidateVoxelIndex(chunk, sorted[end++].LocalVoxelIndex);

                runs.Add((chunk, first, end));
                first = end;
            }

            ClassificationDisplacement? displaced = null;
            if (displacement == GasDisplacement.Displace && classification.IsSolid)
            {
                displaced = BeginDisplacement();
                foreach (var run in runs)
                {
                    for (int voxel = run.First; voxel < run.End; voxel++)
                        displaced.AddEditedVoxel(run.Chunk, sorted[voxel].LocalVoxelIndex);
                }

                displaced.Gather(_chunkMap, _config);
            }

            foreach (var run in runs)
                ClassifyVoxels(run.Chunk, sorted.AsSpan(run.First, run.End - run.First), classification);

            displaced?.Deposit(_config);
            if (ShouldRecord)
                RecordOperation(new SetVoxelSetClassificationOperation(Array.AsReadOnly(sorted), classification, displacement));
        }
    }

    private static AtmosVoxelAddress[] SortDistinct(IReadOnlyList<AtmosVoxelAddress> voxels)
    {
        var sorted = new AtmosVoxelAddress[voxels.Count];
        for (int index = 0; index < sorted.Length; index++)
            sorted[index] = voxels[index];

        Array.Sort(sorted);
        int count = 0;
        for (int index = 0; index < sorted.Length; index++)
        {
            if (count == 0 || sorted[index] != sorted[count - 1])
                sorted[count++] = sorted[index];
        }

        return count == sorted.Length ? sorted : sorted[..count];
    }

    /// <summary>
    ///     Stores the blocked faces of one air voxel addressed by its flat local index, and records the edit.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="faces">The mask to store.</param>
    /// <remarks>
    ///     The kernel records the edit, also when the mask does not change. A change wakes the chunk and each sleeping
    ///     neighbour chunk across a changed face on the chunk edge.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, or <paramref name="faces" /> sets a reserved bit.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void.</exception>
    internal void SetVoxelBlockedFaces(Int3 position, ushort localVoxelIndex, VoxelFaces faces)
    {
        VoxelFaceDirections.ThrowIfInvalid(faces, nameof(faces));
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            if (!VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[localVoxelIndex]))
            {
                throw new InvalidOperationException(
                    "Only an air voxel can block faces. A solid or void voxel always has none.");
            }

            if (ApplyBlockedFaces(chunk, localVoxelIndex, faces, out var edgeFaces))
            {
                chunk.KeepAwake();
                WakeSleepingNeighbors(position, edgeFaces);
            }

            chunk.MarkChanged();
            if (ShouldRecord) RecordOperation(new SetVoxelBlockedFacesOperation(position, localVoxelIndex, faces));
        }
    }

    /// <summary>
    ///     Stores the blocked faces of one air voxel addressed by local coordinates, and records the edit.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, or <paramref name="faces" /> sets a reserved bit.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void.</exception>
    internal void SetVoxelBlockedFaces(Int3 position, int x, int y, int z, VoxelFaces faces)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            SetVoxelBlockedFaces(position, GetValidatedVoxelIndex(chunk, x, y, z), faces);
        }
    }

    /// <summary>
    ///     Reads the blocked faces of one voxel.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk.
    /// </exception>
    internal VoxelFaces GetBlockedFaces(Int3 position, ushort localVoxelIndex)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            return chunk.BlockedFaces[localVoxelIndex];
        }
    }

    /// <summary>
    ///     Stores the permeability of one air voxel addressed by its flat local index, and records the edit.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="permeability">The permeability to store.</param>
    /// <remarks>
    ///     The kernel records the edit, also when the value does not change. A change wakes the chunk and each sleeping
    ///     neighbour chunk across a chunk edge that the voxel touches. The value has an effect on all six faces of the
    ///     voxel.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, or <see cref="VoxelPermeability.IsValid" /> returns
    ///     false for <paramref name="permeability" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void.</exception>
    internal void SetVoxelPermeability(Int3 position, ushort localVoxelIndex, float permeability)
    {
        VoxelPermeability.ThrowIfInvalid(permeability, nameof(permeability));
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            if (!VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[localVoxelIndex]))
            {
                throw new InvalidOperationException(
                    "Only an air voxel can have a permeability. A solid or void voxel is always open.");
            }

            if (ApplyPermeability(chunk, localVoxelIndex, permeability, out var edgeFaces))
            {
                chunk.KeepAwake();
                WakeSleepingNeighbors(position, edgeFaces);
            }

            chunk.MarkChanged();
            if (ShouldRecord) RecordOperation(new SetVoxelPermeabilityOperation(position, localVoxelIndex, permeability));
        }
    }

    /// <summary>
    ///     Stores the permeability of one air voxel addressed by local coordinates, and records the edit.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, or <see cref="VoxelPermeability.IsValid" /> returns false for
    ///     <paramref name="permeability" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void.</exception>
    internal void SetVoxelPermeability(Int3 position, int x, int y, int z, float permeability)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            SetVoxelPermeability(position, GetValidatedVoxelIndex(chunk, x, y, z), permeability);
        }
    }

    /// <summary>
    ///     Reads the permeability of one voxel.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk.
    /// </exception>
    internal float GetPermeability(Int3 position, ushort localVoxelIndex)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            return chunk.Permeability[localVoxelIndex];
        }
    }

    /// <summary>
    ///     Returns the face factor between one voxel and its neighbour in one direction, also across a chunk edge.
    /// </summary>
    /// <param name="position">The chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="face">Only one face of the voxel.</param>
    /// <returns>
    ///     The factor from <see cref="VoxelFaceRule.GetFaceFactor" />, or 0 when the neighbour is in a chunk that is
    ///     not registered.
    /// </returns>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="face" /> does not contain only one face.</exception>
    internal float GetFaceFactor(Int3 position, ushort localVoxelIndex, VoxelFaces face)
    {
        int slot = face switch
        {
            VoxelFaces.NegX or VoxelFaces.PosX or VoxelFaces.NegY or VoxelFaces.PosY or VoxelFaces.NegZ
                or VoxelFaces.PosZ => face.ToSlot(),
            _ => throw new ArgumentException("Exactly one face must be set.", nameof(face))
        };

        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            if (!TryGetFaceNeighbor(_chunkMap, chunk, localVoxelIndex, slot, out var neighborChunk, out ushort neighborIndex))
                return 0f;

            return VoxelFaceRule.GetFaceFactor(chunk, localVoxelIndex, neighborChunk, neighborIndex, slot);
        }
    }

    /// <summary>
    ///     Finds the neighbour of a voxel across one face, in the same chunk or across the chunk edge.
    /// </summary>
    /// <param name="chunks">The registered chunks of the simulation.</param>
    /// <param name="chunk">The chunk that holds the voxel.</param>
    /// <param name="index">The voxel's flat index.</param>
    /// <param name="slot">The direction slot, from 0 to 5.</param>
    /// <param name="neighborChunk">The chunk that holds the neighbour.</param>
    /// <param name="neighborIndex">The neighbour's flat index.</param>
    /// <returns>
    ///     <see langword="false" /> when the neighbour is in a chunk that is not registered, or is not in a neighbour
    ///     chunk with different dimensions. Such a face has no neighbour, so no gas goes across it.
    /// </returns>
    internal static bool TryGetFaceNeighbor(
        IReadOnlyDictionary<Int3, AtmosChunk> chunks,
        AtmosChunk chunk,
        ushort index,
        int slot,
        [NotNullWhen(true)] out AtmosChunk? neighborChunk,
        out ushort neighborIndex)
    {
        if (VoxelFaceRule.TryGetInChunkNeighbor(chunk, index, slot, out neighborIndex))
        {
            neighborChunk = chunk;
            return true;
        }

        var direction = NeighborResolution.NeighborDirections[slot];
        if (!chunks.TryGetValue(chunk.GridPosition + direction, out neighborChunk))
            return false;

        // The neighbour is on the opposite edge of its own chunk, at the same coordinates on the other two axes.
        var voxel = chunk.GetXyzInt3(index);
        var neighborDimensions = neighborChunk.Dimensions;
        var neighbor = new Int3(
            WrapAcrossEdge(voxel.X, direction.X, neighborDimensions.X),
            WrapAcrossEdge(voxel.Y, direction.Y, neighborDimensions.Y),
            WrapAcrossEdge(voxel.Z, direction.Z, neighborDimensions.Z));

        if (!neighbor.IsWithin(neighborDimensions))
        {
            neighborChunk = null;
            return false;
        }

        neighborIndex = neighborChunk.GetIndexUnsafe(neighbor);
        return true;
    }

    private static int WrapAcrossEdge(int coordinate, int step, int neighborSize)
    {
        return step switch
        {
            < 0 => neighborSize - 1,
            > 0 => 0,
            _ => coordinate
        };
    }

    /// <summary>
    ///     Stores the permeability of one air voxel. The single-voxel setter and the box edit use it.
    /// </summary>
    /// <param name="chunk">The chunk that holds the voxel.</param>
    /// <param name="index">The flat index of an air voxel.</param>
    /// <param name="permeability">A validated permeability.</param>
    /// <param name="edgeFaces">
    ///     The chunk edges that the voxel touches, when the value changed. The neighbour chunk across each edge must
    ///     wake, because the flow across each face of the voxel changes.
    /// </param>
    /// <returns><see langword="true" /> when the value changed. The caller then wakes the chunk.</returns>
    private static bool ApplyPermeability(AtmosChunk chunk, ushort index, float permeability, out ChunkFaces edgeFaces)
    {
        if (!chunk.SetPermeability(index, permeability))
        {
            edgeFaces = ChunkFaces.None;
            return false;
        }

        var voxel = chunk.GetXyzInt3(index);
        edgeFaces = GetChunkFaces(chunk.Dimensions, voxel.X, voxel.Y, voxel.Z);
        return true;
    }

    /// <summary>
    ///     Stores the blocked faces of one air voxel. The single-voxel setter and the box edit use it.
    /// </summary>
    /// <param name="chunk">The chunk that holds the voxel.</param>
    /// <param name="index">The flat index of an air voxel.</param>
    /// <param name="faces">A validated mask.</param>
    /// <param name="edgeFaces">
    ///     The changed faces that are on the chunk edge. The neighbour chunk across each one must wake, because the
    ///     flow across that face changes.
    /// </param>
    /// <returns><see langword="true" /> when the mask changed. The caller then wakes the chunk.</returns>
    private static bool ApplyBlockedFaces(AtmosChunk chunk, ushort index, VoxelFaces faces, out ChunkFaces edgeFaces)
    {
        var previous = chunk.BlockedFaces[index];
        if (!chunk.SetBlockedFaces(index, faces))
        {
            edgeFaces = ChunkFaces.None;
            return false;
        }

        // ChunkFaces and VoxelFaces have the same bit layout, so the changed bits select the chunk faces directly.
        var voxel = chunk.GetXyzInt3(index);
        edgeFaces = (ChunkFaces)(byte)(previous ^ faces) & GetChunkFaces(chunk.Dimensions, voxel.X, voxel.Y, voxel.Z);
        return true;
    }

    /// <summary>
    ///     Assigns a classification to a region of one chunk. All classification edits use this method, also replayed
    ///     edits, but a voxel set does not. A voxel set uses <see cref="ClassifyVoxels" />, which applies the same
    ///     refresh rules and wake rules at its end.
    /// </summary>
    /// <param name="chunk">The registered chunk to edit.</param>
    /// <param name="shape">Which voxels of the box the edit covers.</param>
    /// <param name="min">
    ///     The inclusive minimum corner, in local voxel coordinates.
    ///     <see cref="ClassificationShape.Chunk" /> ignores it.
    /// </param>
    /// <param name="max">
    ///     The inclusive maximum corner, in local voxel coordinates.
    ///     <see cref="ClassificationShape.Chunk" /> ignores it.
    /// </param>
    /// <param name="classification">The classification to assign.</param>
    /// <param name="displacement">
    ///     What occurs to the gas of an air voxel that changes to solid. An edit that includes more than one chunk
    ///     collects the displaced gas before this call and gives <see cref="GasDisplacement.Delete" /> here.
    /// </param>
    /// <returns>
    ///     <see langword="true" /> when one or more voxels changed between air, solid and void.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The method deletes the gas of a voxel that changes to void. It also deletes the gas of a voxel that
    ///         changes to solid, unless <paramref name="displacement" /> moves that gas into the voxels around the edit
    ///         (<see cref="ClassificationDisplacement" />). The method stores each voxel that the edit includes, also a
    ///         voxel that holds <paramref name="classification" /> before the edit.
    ///     </para>
    ///     <para>
    ///         When a voxel changes between air, solid and void, the chunk wakes. An awake chunk resets its
    ///         clear-on-wake fields, so its sleep timer starts again. Each sleeping neighbour across a face that a
    ///         changed voxel touches also wakes, because the flow across that face changes. A change from one air room
    ///         to a different air room wakes nothing, because no stage reads the room ID. Each chunk that receives
    ///         displaced gas wakes or resets its clear-on-wake fields, as a host gas injection does.
    ///     </para>
    /// </remarks>
    private bool ApplyClassification(
        AtmosChunk chunk,
        ClassificationShape shape,
        Int3 min,
        Int3 max,
        VoxelClassification classification,
        GasDisplacement displacement)
    {
        if (displacement is not (GasDisplacement.Delete or GasDisplacement.Displace))
            throw new ArgumentOutOfRangeException(nameof(displacement), displacement, "Unknown gas displacement.");

        var dimensions = chunk.Dimensions;
        bool wholeChunk = shape == ClassificationShape.Chunk;
        if (wholeChunk)
        {
            min = Int3.Zero;
            max = new Int3(dimensions.X - 1, dimensions.Y - 1, dimensions.Z - 1);
        }

        bool shell = shape == ClassificationShape.Shell;
        bool shellHasZFaces = max.Z > min.Z;
        int roomId = classification.RoomId;
        bool airRoom = VoxelClassification.IsAirRoom(roomId);
        var changedFaces = ChunkFaces.None;
        bool changed = false;

        ClassificationDisplacement? displaced = null;
        if (displacement == GasDisplacement.Displace && classification.IsSolid)
        {
            displaced = BeginDisplacement();
            for (int z = min.Z; z <= max.Z; z++)
            for (int y = min.Y; y <= max.Y; y++)
            {
                int row = dimensions.X * (y + dimensions.Y * z);
                for (int x = min.X; x <= max.X; x++)
                {
                    if (!IsOffShell(shell, shellHasZFaces, min, max, x, y, z))
                        displaced.AddEditedVoxel(chunk, (ushort)(row + x));
                }
            }

            displaced.Gather(_chunkMap, _config);
        }

        for (int z = min.Z; z <= max.Z; z++)
        for (int y = min.Y; y <= max.Y; y++)
        {
            int row = dimensions.X * (y + dimensions.Y * z);
            for (int x = min.X; x <= max.X; x++)
            {
                if (IsOffShell(shell, shellHasZFaces, min, max, x, y, z))
                    continue;

                var index = (ushort)(row + x);
                int previous = chunk.VoxelRoomMap[index];
                if (previous != roomId && !(VoxelClassification.IsAirRoom(previous) && airRoom))
                {
                    changed = true;
                    changedFaces |= GetChunkFaces(dimensions, x, y, z);
                }

                if (!wholeChunk)
                    chunk.SetVoxelClassification(index, classification);
            }
        }

        if (wholeChunk)
            chunk.SetChunkClassification(classification);

        FinishClassification(chunk, changed, changedFaces);
        displaced?.Deposit(_config);
        return changed;
    }

    /// <summary>
    ///     Assigns a classification to a list of voxels in one chunk, with no voxel two times, and deletes the gas of
    ///     each air voxel that changes to solid or void. The caller collects the displaced gas before this call.
    /// </summary>
    /// <remarks>
    ///     A list that includes all voxels of the chunk goes through
    ///     <see cref="AtmosChunk.SetChunkClassification(VoxelClassification)" />, as <see cref="ApplyClassification" />
    ///     does for a full chunk. Only that path resets the fixed-length fields that clear on vacuum, so a voxel set
    ///     and a box of the same chunk give the same state.
    /// </remarks>
    private void ClassifyVoxels(AtmosChunk chunk, ReadOnlySpan<AtmosVoxelAddress> voxels, VoxelClassification classification)
    {
        var dimensions = chunk.Dimensions;
        bool wholeChunk = voxels.Length == chunk.VoxelCount;
        int roomId = classification.RoomId;
        bool airRoom = VoxelClassification.IsAirRoom(roomId);
        var changedFaces = ChunkFaces.None;
        bool changed = false;
        foreach (var voxel in voxels)
        {
            ushort index = voxel.LocalVoxelIndex;
            int previous = chunk.VoxelRoomMap[index];
            if (previous != roomId && !(VoxelClassification.IsAirRoom(previous) && airRoom))
            {
                changed = true;
                var position = chunk.GetXyzInt3(index);
                changedFaces |= GetChunkFaces(dimensions, position.X, position.Y, position.Z);
            }

            if (!wholeChunk)
                chunk.SetVoxelClassification(index, classification);
        }

        if (wholeChunk)
            chunk.SetChunkClassification(classification);

        FinishClassification(chunk, changed, changedFaces);
    }

    /// <summary>
    ///     Builds the active topology of the chunk again after a classification edit. When a voxel changed between air,
    ///     solid and void, it also wakes the chunk and the sleeping neighbours across <paramref name="changedFaces" />.
    /// </summary>
    private void FinishClassification(AtmosChunk chunk, bool changed, ChunkFaces changedFaces)
    {
        RebuildActiveTopology(chunk);
        if (changed)
        {
            chunk.KeepAwake();
            WakeSleepingNeighbors(chunk.GridPosition, changedFaces);
        }

        chunk.MarkChanged();
    }

    /// <summary>
    ///     Throws during a tick when the edit moves gas into the voxels around it. The deposit writes to chunks that
    ///     are not in the edit, and the stage that runs at that time can have an open writer on one of them.
    /// </summary>
    private void ThrowIfDisplacingDuringTick(VoxelClassification classification, GasDisplacement displacement)
    {
        if (displacement == GasDisplacement.Displace && classification.IsSolid)
            ThrowIfTickExecuting("displace gas");
    }

    /// <summary>
    ///     Starts a displacement on the buffers that the kernel keeps between edits.
    /// </summary>
    private ClassificationDisplacement BeginDisplacement()
    {
        _displacement ??= new ClassificationDisplacement();
        _displacement.Begin();
        return _displacement;
    }

    private static bool IsOffShell(bool shell, bool shellHasZFaces, Int3 min, Int3 max, int x, int y, int z)
    {
        return shell &&
               x != min.X &&
               x != max.X &&
               y != min.Y &&
               y != max.Y &&
               !(shellHasZFaces && (z == min.Z || z == max.Z));
    }

    private static ChunkFaces GetChunkFaces(Int3 dimensions, int x, int y, int z)
    {
        var faces = ChunkFaces.None;
        if (x == 0) faces |= ChunkFaces.NegX;
        if (x == dimensions.X - 1) faces |= ChunkFaces.PosX;
        if (y == 0) faces |= ChunkFaces.NegY;
        if (y == dimensions.Y - 1) faces |= ChunkFaces.PosY;
        if (z == 0) faces |= ChunkFaces.NegZ;
        if (z == dimensions.Z - 1) faces |= ChunkFaces.PosZ;
        return faces;
    }

    /// <summary>
    ///     Sets the temperature of one voxel addressed by its flat local index.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="temperature">The absolute temperature to store, in kelvins.</param>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk.
    /// </exception>
    internal void SetVoxelTemperature(Int3 position, ushort localVoxelIndex, Kelvin temperature)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            chunk.WakeForStateWrite();
            chunk.Temperature[localVoxelIndex] = temperature;
            chunk.TotalPressure[localVoxelIndex] =
                AtmosSolverMath.CalculatePressureAtVoxel(_config, chunk, localVoxelIndex);

            chunk.MarkChanged();
            if (ShouldRecord) RecordOperation(new SetVoxelTemperatureOperation(position, localVoxelIndex, temperature));
        }
    }

    /// <summary>
    ///     Sets the temperature of one voxel addressed by local coordinates.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="temperature">The absolute temperature to store, in kelvins.</param>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A local coordinate is not in the chunk.</exception>
    internal void SetVoxelTemperature(Int3 position, int x, int y, int z, Kelvin temperature)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            SetVoxelTemperature(position, GetValidatedVoxelIndex(chunk, x, y, z), temperature);
        }
    }

    /// <summary>
    ///     Adds gas to one voxel addressed by its flat local index and wakes its chunk.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="gasId">The gas channel identifier.</param>
    /// <param name="moles">The amount of gas to add, in moles.</param>
    /// <param name="temperature">The temperature of the added gas, in kelvins.</param>
    /// <remarks>Injection into a solid or void voxel is ignored and not recorded.</remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is outside the chunk, or the gas ID, amount, or temperature is invalid.
    /// </exception>
    internal void AddGasToVoxel(
        Int3 position, ushort localVoxelIndex, int gasId, Mole moles,
        Kelvin temperature)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            ValidateGasInjection(gasId, moles, temperature);

            int classification = chunk.VoxelRoomMap[localVoxelIndex];
            if (!VoxelClassification.IsAirRoom(classification))
                return;

            chunk.WakeForStateWrite();
            HostGasInjection.Inject(chunk, localVoxelIndex, gasId, moles, temperature, _config);
            if (ShouldRecord) RecordOperation(new AddGasToVoxelOperation(position, localVoxelIndex, gasId, moles, temperature));
        }
    }

    /// <summary>
    ///     Adds gas to one voxel addressed by local coordinates and wakes its chunk.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="gasId">The gas channel identifier.</param>
    /// <param name="moles">The amount of gas to add, in moles.</param>
    /// <param name="temperature">The temperature of the added gas, in kelvins.</param>
    /// <remarks>Injection into a solid or void voxel is ignored and not recorded.</remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is outside the chunk, or the gas ID, amount, or temperature is invalid.
    /// </exception>
    internal void AddGasToVoxel(
        Int3 position, int x, int y, int z, int gasId, Mole moles,
        Kelvin temperature)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            AddGasToVoxel(position, GetValidatedVoxelIndex(chunk, x, y, z), gasId, moles, temperature);
        }
    }

    /// <summary>
    ///     Vents gas into one voxel addressed by its flat local index and wakes its chunk.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="gasId">The gas channel identifier.</param>
    /// <param name="moles">The amount of gas to add, in moles.</param>
    /// <param name="temperature">The temperature of the added gas, in kelvins.</param>
    /// <remarks>
    ///     Injection into a solid or void voxel is ignored and not recorded. The gas carries its enthalpy, so an empty
    ///     voxel settles at gamma times <paramref name="temperature" />. <see cref="AddGasToVoxel(Int3, ushort, int, Mole, Kelvin)" />
    ///     adds only the internal energy.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is outside the chunk, or the gas ID, amount, or temperature is invalid.
    /// </exception>
    internal void VentGasToVoxel(
        Int3 position, ushort localVoxelIndex, int gasId, Mole moles,
        Kelvin temperature)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            ValidateGasInjection(gasId, moles, temperature);

            int classification = chunk.VoxelRoomMap[localVoxelIndex];
            if (!VoxelClassification.IsAirRoom(classification))
                return;

            chunk.WakeForStateWrite();
            HostGasInjection.Vent(chunk, localVoxelIndex, gasId, moles, temperature, _config);
            if (ShouldRecord) RecordOperation(new VentGasToVoxelOperation(position, localVoxelIndex, gasId, moles, temperature));
        }
    }

    /// <summary>
    ///     Vents gas into one voxel addressed by local coordinates and wakes its chunk.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="gasId">The gas channel identifier.</param>
    /// <param name="moles">The amount of gas to add, in moles.</param>
    /// <param name="temperature">The temperature of the added gas, in kelvins.</param>
    /// <remarks>Injection into a solid or void voxel is ignored and not recorded. See the flat-index overload for the energy model.</remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is outside the chunk, or the gas ID, amount, or temperature is invalid.
    /// </exception>
    internal void VentGasToVoxel(
        Int3 position, int x, int y, int z, int gasId, Mole moles,
        Kelvin temperature)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            VentGasToVoxel(position, GetValidatedVoxelIndex(chunk, x, y, z), gasId, moles, temperature);
        }
    }

    /// <summary>
    ///     Wakes a chunk so its gas-bearing voxels participate in subsequent simulation ticks.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    internal void WakeChunk(Int3 position)
    {
        lock (StateGate)
        {
            GetChunk(position).Wake();
            if (ShouldRecord) RecordOperation(new WakeChunkOperation(position));
        }
    }

    /// <summary>
    ///     Puts a chunk to sleep so it is skipped by subsequent simulation ticks.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    internal void SleepChunk(Int3 position)
    {
        lock (StateGate)
        {
            GetChunk(position).Sleep();
            if (ShouldRecord) RecordOperation(new SleepChunkOperation(position));
        }
    }

    private AtmosChunk GetChunk(Int3 position)
    {
        if (_chunkMap.TryGetValue(position, out var chunk))
            return chunk;

        throw new KeyNotFoundException($"No atmospheric chunk is registered at ({position.X}, {position.Y}, {position.Z}).");
    }

    private static void RebuildActiveTopology(AtmosChunk chunk)
    {
        if (chunk.IsAwake)
            chunk.RebuildActiveAirIndices();
    }

    private void WakeSleepingNeighbors(Int3 position, ChunkFaces faces = ChunkFaces.All)
    {
        if ((faces & ChunkFaces.NegX) != 0) WakeSleepingChunk(position + Int3.NegX);
        if ((faces & ChunkFaces.PosX) != 0) WakeSleepingChunk(position + Int3.PosX);
        if ((faces & ChunkFaces.NegY) != 0) WakeSleepingChunk(position + Int3.NegY);
        if ((faces & ChunkFaces.PosY) != 0) WakeSleepingChunk(position + Int3.PosY);
        if ((faces & ChunkFaces.NegZ) != 0) WakeSleepingChunk(position + Int3.NegZ);
        if ((faces & ChunkFaces.PosZ) != 0) WakeSleepingChunk(position + Int3.PosZ);
    }

    private void WakeSleepingChunk(Int3 position)
    {
        if (_chunkMap.TryGetValue(position, out var chunk) && !chunk.IsAwake)
            chunk.Wake();
    }

    private static ushort GetValidatedVoxelIndex(AtmosChunk chunk, int x, int y, int z)
    {
        if (x < 0 || x >= chunk.Width)
            throw new ArgumentOutOfRangeException(nameof(x));

        if (y < 0 || y >= chunk.Height)
            throw new ArgumentOutOfRangeException(nameof(y));

        if (z < 0 || z >= chunk.Depth)
            throw new ArgumentOutOfRangeException(nameof(z));

        return chunk.GetIndex(x, y, z);
    }

    /// <summary>
    ///     Validates that the given local voxel index is within the bounds of the chunk's voxel array.
    /// </summary>
    /// <param name="chunk">The chunk to validate against.</param>
    /// <param name="localVoxelIndex">The local voxel index to validate.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the local voxel index is out of bounds.</exception>
    private static void ValidateVoxelIndex(AtmosChunk chunk, ushort localVoxelIndex)
    {
        if (localVoxelIndex >= chunk.VoxelCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(localVoxelIndex),
                localVoxelIndex,
                $"Voxel index must be less than the chunk's voxel count ({chunk.VoxelCount}).");
        }
    }

    private void ValidateGasInjection(int gasId, Mole moles, Kelvin temperature)
    {
        if ((uint)gasId >= (uint)_config.GasRegistry.Count)
            throw new ArgumentOutOfRangeException(nameof(gasId), gasId, "Gas ID must refer to a registered gas.");

        if (!float.IsFinite(moles) || moles <= 0f)
            throw new ArgumentOutOfRangeException(nameof(moles), moles, "Moles must be positive and finite.");

        if (!float.IsFinite(temperature) || temperature < 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(temperature),
                temperature,
                "Temperature must be nonnegative and finite.");
        }
    }
}