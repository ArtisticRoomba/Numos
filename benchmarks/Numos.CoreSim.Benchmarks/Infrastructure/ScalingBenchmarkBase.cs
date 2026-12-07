using BenchmarkDotNet.Attributes;
using Numos.Solvers;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

/// <summary>
///     Owns a deterministic scaling fixture used by one-axis benchmark sweeps.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Scaling")]
[Config(typeof(ScalingColumnsConfig))]
public abstract class ScalingBenchmarkBase
{
    internal SimulationWorkload Workload { get; private set; } = null!;

    /// <summary>
    ///     Gets the workload mode shown in exported results.
    /// </summary>
    public virtual string WorkloadMode => "SteadyState and Transient";
    /// <summary>
    ///     Gets the transport model whose stages the fixture runs.
    /// </summary>
    public AtmosTransportModel TransportModel => Options.TransportModel;
    /// <summary>
    ///     Gets the registered chunk count.
    /// </summary>
    public int RegisteredChunks => Options.RegisteredChunkCount;
    /// <summary>
    ///     Gets the awake chunk count.
    /// </summary>
    public int AwakeChunks => Options.AwakeChunkCount;
    /// <summary>
    ///     Gets the chunk width.
    /// </summary>
    public int ChunkWidth => Options.ChunkWidth;
    /// <summary>
    ///     Gets the chunk height.
    /// </summary>
    public int ChunkHeight => Options.ChunkHeight;
    /// <summary>
    ///     Gets the chunk depth.
    /// </summary>
    public int ChunkDepth => Options.ChunkDepth;
    /// <summary>
    ///     Gets allocated voxels per chunk.
    /// </summary>
    public int VoxelCount => Options.VoxelCount;
    /// <summary>
    ///     Gets active air voxels per awake chunk.
    /// </summary>
    public int ActiveVoxelCount => Options.ActiveVoxelCount;
    /// <summary>
    ///     Gets registered gas species.
    /// </summary>
    public int GasCount => Options.GasCount;
    /// <summary>
    ///     Gets gas species actually injected into every active voxel.
    /// </summary>
    public int PresentGasCount => Options.InjectedGasCount;
    /// <summary>
    ///     Gets configured reactions.
    /// </summary>
    public int ReactionCount => Options.ReactionCount;
    /// <summary>
    ///     Gets condensing gas species.
    /// </summary>
    public int CondensingGasCount => Options.CondensingGasCount;
    /// <summary>
    ///     Gets the supersaturated share of active voxels.
    /// </summary>
    public double SupersaturatedVoxelFraction => Options.SupersaturatedVoxelFraction;
    /// <summary>
    ///     Gets the chunk boundary topology.
    /// </summary>
    public BoundaryTopology BoundaryTopology => Options.BoundaryTopology;
    /// <summary>
    ///     Gets expected directed boundary events for fully occupied chunks.
    /// </summary>
    public int BoundaryEventCount => Workload.BoundaryEventCount;
    /// <summary>
    ///     Gets expected unique cross-chunk thermal edges for fully occupied chunks.
    /// </summary>
    public int ThermalBoundaryEdgeCount => Workload.ThermalBoundaryEdgeCount;

    internal abstract ScalingWorkloadOptions Options { get; }

    /// <summary>
    ///     Gets the world fixture for the thermal stages, built from <see cref="Options" /> on first use.
    /// </summary>
    /// <remarks>
    ///     A benchmark that reads it outside an iteration setup builds the world in its first iteration, which the
    ///     pilot and warmup stages absorb.
    /// </remarks>
    internal WorldThermalWorkload Thermal => _thermal ??= CreateThermalWorkload();

    private WorldThermalWorkload? _thermal;

    /// <summary>
    ///     Gets the world fixture for the <c>gas-reactions</c> stage, built from <see cref="Options" /> on first use.
    /// </summary>
    /// <remarks>
    ///     The first-use rule of <see cref="Thermal" /> applies.
    /// </remarks>
    internal WorldReactionWorkload Reaction => _reaction ??= new WorldReactionWorkload(Options);

    private WorldReactionWorkload? _reaction;

    /// <summary>
    ///     Gets the world fixture for the <c>euler-flow</c> stage, built from <see cref="Options" /> on first use.
    /// </summary>
    /// <remarks>
    ///     The first-use rule of <see cref="Thermal" /> applies.
    /// </remarks>
    internal WorldEulerWorkload Euler => _euler ??= new WorldEulerWorkload(Options);

    private WorldEulerWorkload? _euler;

    /// <summary>
    ///     Gets the world fixture that runs <c>advection</c>, built from <see cref="Options" /> on first use.
    /// </summary>
    /// <remarks>
    ///     The first-use rule of <see cref="Thermal" /> applies.
    /// </remarks>
    internal WorldLegacyWorkload LegacyFlow => _legacyFlow ??= new WorldLegacyWorkload(Options, WorldLegacyWorkload.FlowStages);

    private WorldLegacyWorkload? _legacyFlow;

    /// <summary>
    ///     Gets the world fixture that runs <c>advection</c> and <c>boundary-flow</c>, built from
    ///     <see cref="Options" /> on first use.
    /// </summary>
    /// <remarks>
    ///     The first-use rule of <see cref="Thermal" /> applies.
    /// </remarks>
    internal WorldLegacyWorkload LegacyBoundary =>
        _legacyBoundary ??= new WorldLegacyWorkload(Options, WorldLegacyWorkload.BoundaryStages);

    private WorldLegacyWorkload? _legacyBoundary;

    /// <summary>
    ///     Gets the world fixture that runs every Cartesian gas stage of the legacy layout, built from
    ///     <see cref="Options" /> on first use.
    /// </summary>
    /// <remarks>
    ///     The first-use rule of <see cref="Thermal" /> applies.
    /// </remarks>
    internal WorldLegacyWorkload LegacyTick => _legacyTick ??= new WorldLegacyWorkload(Options, WorldLegacyWorkload.GasStages);

    private WorldLegacyWorkload? _legacyTick;

    /// <summary>
    ///     Builds the fixture that <see cref="Thermal" /> returns.
    /// </summary>
    internal virtual WorldThermalWorkload CreateThermalWorkload()
    {
        return new WorldThermalWorkload(Options);
    }

    /// <summary>
    ///     Creates the fixture for a benchmark case.
    /// </summary>
    [GlobalSetup]
    public virtual void Setup()
    {
        Workload = new SimulationWorkload(Options);
    }

    /// <summary>
    ///     Releases pooled simulation storage.
    /// </summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        Workload.Dispose();
        _thermal?.Dispose();
        _thermal = null;
        _reaction?.Dispose();
        _reaction = null;
        _euler?.Dispose();
        _euler = null;
        _legacyFlow?.Dispose();
        _legacyFlow = null;
        _legacyBoundary?.Dispose();
        _legacyBoundary = null;
        _legacyTick?.Dispose();
        _legacyTick = null;
        DisposeFixtures();
    }

    /// <summary>
    ///     Releases fixtures that a derived benchmark class owns. <see cref="Cleanup" /> calls it last.
    /// </summary>
    internal virtual void DisposeFixtures()
    {
    }
}