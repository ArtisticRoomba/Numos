using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

internal sealed class SimulationWorkload : IDisposable
{
    /// <summary>
    ///     The tick that a restore of <see cref="Initial" /> puts the workload back to.
    /// </summary>
    internal const int InitialTickCount = 1;

    internal SimulationWorkload(int chunks, int activeVoxels, int gases, bool reactions = false, bool condensation = false)
        : this(
            new ScalingWorkloadOptions
            {
                RegisteredChunkCount = chunks, AwakeChunkCount = chunks, ActiveVoxelFraction = activeVoxels / 512d,
                GasCount = gases, ReactionCount = reactions ? 2 : 0,
                ReactionWorkload = reactions ? ReactionWorkload.ActiveSparse : ReactionWorkload.None,
                CondensingGasCount = condensation ? gases : 0,
                SupersaturatedVoxelFraction = condensation ? 0.25d : 0d
            })
    {
    }

    internal SimulationWorkload(ScalingWorkloadOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.RegisteredChunkCount);
        ArgumentOutOfRangeException.ThrowIfNegative(options.AwakeChunkCount);
        if (options.AwakeChunkCount > options.RegisteredChunkCount)
            throw new ArgumentException("Awake chunks cannot exceed registered chunks.", nameof(options));

        if (options.GasCount <= 0 ||
            options.CondensingGasCount < 0 ||
            options.CondensingGasCount > options.GasCount ||
            options.InjectedGasCount <= 0 ||
            options.InjectedGasCount > options.GasCount)
            throw new ArgumentException("Gas dimensions are invalid.", nameof(options));

        if (options.ActiveVoxelCount is < 0 or > AtmosChunkConstants.MaximumVoxelCount)
            throw new ArgumentException("Active voxel count is invalid.", nameof(options));

        Options = options;
        Kernel = new AtmosKernel(options.ChunkWidth, options.ChunkHeight, options.ChunkDepth);

        var config = WorkloadSeed.CreateConfig(options, includeReactions: true);
        Kernel.SetAtmosConfig(config.CreateSnapshot());
        Config = Kernel.GetAtmosConfig();

        Int3[] positions = WorkloadSeed.CreatePositions(options.RegisteredChunkCount, options.BoundaryTopology);
        for (int index = 0; index < positions.Length; index++)
            CreateChunk(options, positions[index], index, index < options.AwakeChunkCount);

        Kernel.TickCount = InitialTickCount;
        Initial = Kernel.CaptureCheckpoint();
        RefreshChunks();
        BoundaryEventCount = GetBoundaryEventCount(options);
        ThermalBoundaryEdgeCount = GetThermalBoundaryEdgeCount(options);
    }

    internal ScalingWorkloadOptions Options { get; }
    internal AtmosKernel Kernel { get; }
    internal AtmosConfigSnapshot Config { get; }
    internal AtmosChunk[] Chunks { get; private set; } = [];

    internal AtmosSimulationCheckpoint Initial { get; }
    internal int BoundaryEventCount { get; }
    internal int ThermalBoundaryEdgeCount { get; }

    public void Dispose()
    {
        Kernel.Dispose();
    }

    /// <summary>
    ///     Restores <see cref="Initial" />.
    /// </summary>
    internal void Reset()
    {
        Restore(Initial);
    }

    /// <summary>
    ///     Installs a checkpoint captured from this workload at <see cref="InitialTickCount" />.
    /// </summary>
    internal void Restore(AtmosSimulationCheckpoint checkpoint)
    {
        Kernel.RestoreCheckpoint(checkpoint, InitialTickCount);
        RefreshChunks();
    }

    /// <summary>
    ///     Captures the current grid so a benchmark can return to a state it prepared itself.
    /// </summary>
    internal AtmosSimulationCheckpoint Capture()
    {
        return Kernel.CaptureCheckpoint();
    }

    /// <summary>
    ///     Adds gas to one voxel of the current grid, the way the workload populates its chunks.
    /// </summary>
    internal void Inject(int chunkIndex, Int3 voxel, int gas, float moles, float temperature)
    {
        var chunk = Chunks[chunkIndex];
        HostGasInjection.Inject(chunk, chunk.GetIndex(voxel), gas, moles, temperature, Config);
    }

    private void CreateChunk(ScalingWorkloadOptions options, Int3 position, int chunkIndex, bool awake)
    {
        Kernel.CreateAndRegisterChunk(position, options.ChunkWidth, options.ChunkHeight, options.ChunkDepth);
        var chunk = Kernel.GetChunkForDangerousAccess(position);
        if (!awake)
        {
            chunk.SetChunkClassification(VoxelClassification.RoomSolid);
            return;
        }

        int activeVoxels = options.ActiveVoxelCount;
        chunk.SetChunkClassification(0);
        for (int voxel = activeVoxels; voxel < options.VoxelCount; voxel++)
            chunk.SetVoxelClassification((ushort)voxel, VoxelClassification.RoomSolid);

        chunk.Wake();
        foreach (var (voxel, gas, moles, temperature) in WorkloadSeed.Injections(options, chunkIndex))
            HostGasInjection.Inject(chunk, voxel, gas, moles, temperature, Config);

        int expectedActiveGases = activeVoxels == 0 ? 0 : options.InjectedGasCount;
        if (!chunk.IsAwake || chunk.ActiveAirCount != activeVoxels || chunk.ActiveGasCount != expectedActiveGases)
            throw new InvalidOperationException("Benchmark dimensions do not match the populated workload.");
    }

    internal static int GetBoundaryEventCount(ScalingWorkloadOptions options)
    {
        return options.AwakeChunkCount * GetBoundaryVoxelCount(options);
    }

    internal static int GetThermalBoundaryEdgeCount(ScalingWorkloadOptions options)
    {
        Int3[] positions = WorkloadSeed.CreatePositions(options.RegisteredChunkCount, options.BoundaryTopology)
            .Take(options.AwakeChunkCount).ToArray();

        return CountAdjacentPairs(positions) * options.ChunkWidth * options.ChunkHeight;
    }

    private static int CountAdjacentPairs(IEnumerable<Int3> positions)
    {
        HashSet<Int3> set = positions.ToHashSet();
        int count = 0;
        foreach (var position in set)
        {
            if (set.Contains(position + Int3.PosX)) count++;
            if (set.Contains(position + Int3.PosY)) count++;
            if (set.Contains(position + Int3.PosZ)) count++;
        }

        return count;
    }

    private static int GetBoundaryVoxelCount(ScalingWorkloadOptions options)
    {
        int interiorWidth = Math.Max(0, options.ChunkWidth - 2);
        int interiorHeight = Math.Max(0, options.ChunkHeight - 2);
        int interiorDepth = options.ChunkDepth > 1 ? Math.Max(0, options.ChunkDepth - 2) : 1;
        return options.VoxelCount - interiorWidth * interiorHeight * interiorDepth;
    }

    private void RefreshChunks()
    {
        Chunks = Kernel.GetChunkPositions().Select(Kernel.GetChunkForDangerousAccess).ToArray();
    }
}