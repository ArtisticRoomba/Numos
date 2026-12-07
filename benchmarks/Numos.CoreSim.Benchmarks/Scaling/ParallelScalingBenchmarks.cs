using BenchmarkDotNet.Attributes;
using Numos.CoreSim.Benchmarks.Infrastructure;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.Solvers;

namespace Numos.CoreSim.Benchmarks.Scaling;

/// <summary>
///     Measures advection scaling while the runtime exposes different processor counts.
/// </summary>
[ParallelScalingConfig]
//[EventPipeProfiler(EventPipeProfile.CpuSampling)]
[BenchmarkCategory("Full", "ParallelScaling")]
public class ParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        RegisteredChunkCount = 128, AwakeChunkCount = 128, GasCount = 32,
        BoundaryTopology = BoundaryTopology.Grid3D
    };

    /// <summary>
    ///     Restores the same multi-chunk workload before every measured solve.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        LegacyFlow.Reset();
    }

    /// <summary>
    ///     Measures transient advection across 128 dense 8×8×8 chunks with 32 gases.
    /// </summary>
    [Benchmark]
    public void Advection_MultiChunkParallelWorkerScaling_Transient()
    {
        LegacyFlow.Run();
    }
}

/// <summary>
///     Measures boundary-flow scaling while the runtime exposes different processor counts.
/// </summary>
[ParallelScalingConfig]
[BenchmarkCategory("Full", "ParallelScaling", "BoundaryScaling")]
public class BoundaryParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        RegisteredChunkCount = 128, AwakeChunkCount = 128, GasCount = 32,
        BoundaryTopology = BoundaryTopology.Grid3D
    };

    /// <summary>
    ///     Restores the initial state outside the measurement.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        LegacyBoundary.Reset();
    }

    /// <summary>
    ///     Measures transient advection and boundary flow across 128 dense 8×8×8 chunks with 32 gases.
    /// </summary>
    /// <remarks>
    ///     <c>boundary-flow</c> reads only events that <c>advection</c> wrote in the same tick, so the producer runs
    ///     in the measurement. Subtract <see cref="ParallelScalingBenchmarks" /> to isolate the consumer.
    /// </remarks>
    [Benchmark]
    public void Boundary_MultiChunkParallelWorkerScaling_Transient()
    {
        LegacyBoundary.Run();
    }
}

/// <summary>
///     Measures whether one dense chunk supplies enough independent advection work to occupy multiple workers.
/// </summary>
[ParallelScalingConfig]
[BenchmarkCategory("Full", "ParallelScaling")]
public class DenseChunkParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        ChunkWidth = 16, ChunkHeight = 16, ChunkDepth = 16,
        RegisteredChunkCount = 1, AwakeChunkCount = 1, GasCount = 32,
        BoundaryTopology = BoundaryTopology.Isolated
    };

    /// <summary>
    ///     Restores the same dense chunk before every measured solve.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        LegacyFlow.Reset();
    }

    /// <summary>
    ///     Measures transient advection in one dense 16×16×16 chunk with 32 gases.
    /// </summary>
    [Benchmark]
    public void Advection_DenseChunkParallelWorkerScaling_Transient()
    {
        LegacyFlow.Run();
    }
}

/// <summary>
///     Measures how Euler transport scales on a grid with sufficient chunks for each configured worker to process full
///     chunks.
/// </summary>
/// <remarks>
///     As advection does, the Euler stage sets its schedule from <see cref="ParallelPhase.WorkerCount" />. Thus the
///     <c>DOTNET_PROCESSOR_COUNT</c> jobs set the thread count and also the selection between full chunks and tiles.
///     This benchmark does not set <see cref="ParallelPhase.WorkerCountOverride" />. The stage runs in a world
///     (<see cref="WorldEulerWorkload" />). Each chunk starts with the
///     pressure and temperature checkerboard of the workload, so all of the grid is active.
/// </remarks>
[ParallelScalingConfig]
[BenchmarkCategory("Full", "ParallelScaling", "EulerParallelScaling")]
public class EulerParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        TransportModel = AtmosTransportModel.Euler,
        RegisteredChunkCount = 128, AwakeChunkCount = 128, GasCount = 32,
        BoundaryTopology = BoundaryTopology.Grid3D
    };

    /// <summary>
    ///     Restores the same multi-chunk workload before every measured solve.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        Euler.Reset();
    }

    /// <summary>
    ///     Measures one transient Euler tick across 128 dense 8×8×8 chunks with 32 gases.
    /// </summary>
    [Benchmark]
    public void EulerFlow_MultiChunkParallelWorkerScaling_Transient()
    {
        Euler.Run();
    }
}

/// <summary>
///     Measures whether one dense chunk gives the Euler stage's pencil tiles enough work to occupy multiple workers.
/// </summary>
[ParallelScalingConfig]
[BenchmarkCategory("Full", "ParallelScaling", "EulerParallelScaling")]
public class DenseChunkEulerParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        TransportModel = AtmosTransportModel.Euler,
        ChunkWidth = 16, ChunkHeight = 16, ChunkDepth = 16,
        RegisteredChunkCount = 1, AwakeChunkCount = 1, GasCount = 32,
        BoundaryTopology = BoundaryTopology.Isolated
    };

    /// <summary>
    ///     Restores the same dense chunk before every measured solve.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        Euler.Reset();
    }

    /// <summary>
    ///     Measures one transient Euler tick in one dense 16×16×16 chunk with 32 gases.
    /// </summary>
    [Benchmark]
    public void EulerFlow_DenseChunkParallelWorkerScaling_Transient()
    {
        Euler.Run();
    }
}

/// <summary>
///     Measures thermodynamics scaling across enough chunks to keep every configured worker busy.
/// </summary>
[ParallelScalingConfig]
[BenchmarkCategory("Full", "ParallelScaling", "ThermodynamicsParallelScaling")]
public class ThermodynamicsParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        RegisteredChunkCount = 128, AwakeChunkCount = 128, GasCount = 32,
        CondensingGasCount = 32, SupersaturatedVoxelFraction = 0.25d,
        BoundaryTopology = BoundaryTopology.Grid3D
    };

    /// <summary>
    ///     Restores the same thermal gradients and supersaturated mixture before every measured solve.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        Thermal.Reset();
    }

    /// <summary>
    ///     Measures thermal diffusion and phase change across 128 dense 8×8×8 chunks with 32 condensing gases.
    /// </summary>
    [Benchmark]
    public void Thermodynamics_MultiChunkParallelWorkerScaling_Transient()
    {
        Thermal.Run();
    }
}

/// <summary>
///     Measures whether thermodynamics can use additional workers when all work belongs to one chunk.
/// </summary>
[ParallelScalingConfig]
[BenchmarkCategory("Full", "ParallelScaling", "ThermodynamicsParallelScaling")]
public class DenseChunkThermodynamicsParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        ChunkWidth = 16, ChunkHeight = 16, ChunkDepth = 16,
        RegisteredChunkCount = 1, AwakeChunkCount = 1, GasCount = 32,
        CondensingGasCount = 32, SupersaturatedVoxelFraction = 0.25d,
        BoundaryTopology = BoundaryTopology.Isolated
    };

    /// <summary>
    ///     Restores the same thermal gradients and supersaturated mixture before every measured solve.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        Thermal.Reset();
    }

    /// <summary>
    ///     Measures thermal diffusion and phase change in one dense 16×16×16 chunk with 32 condensing gases.
    /// </summary>
    [Benchmark]
    public void Thermodynamics_DenseChunkParallelWorkerScaling_Transient()
    {
        Thermal.Run();
    }
}

/// <summary>
///     Measures reaction scaling across enough chunks to keep every configured worker busy.
/// </summary>
[ParallelScalingConfig]
[BenchmarkCategory("Full", "ParallelScaling", "ReactionParallelScaling")]
public class ReactionParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        RegisteredChunkCount = 128, AwakeChunkCount = 128, GasCount = 32,
        ReactionCount = 2, ReactionWorkload = ReactionWorkload.ActiveSparse,
        BoundaryTopology = BoundaryTopology.Grid3D
    };

    /// <summary>
    ///     Restores the same reactant mixture before every measured solve.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        Reaction.Reset();
    }

    /// <summary>
    ///     Measures two active reactions across 128 dense 8×8×8 chunks with 32 gases.
    /// </summary>
    [Benchmark]
    public void Reactions_MultiChunkParallelWorkerScaling_Transient()
    {
        Reaction.Run();
    }
}

/// <summary>
///     Measures whether one dense chunk supplies enough independent reaction work to occupy multiple workers.
/// </summary>
[ParallelScalingConfig]
[BenchmarkCategory("Full", "ParallelScaling", "ReactionParallelScaling")]
public class DenseChunkReactionParallelScalingBenchmarks : ScalingBenchmarkBase
{
    internal override ScalingWorkloadOptions Options => new()
    {
        ChunkWidth = 16, ChunkHeight = 16, ChunkDepth = 16,
        RegisteredChunkCount = 1, AwakeChunkCount = 1, GasCount = 32,
        ReactionCount = 2, ReactionWorkload = ReactionWorkload.ActiveSparse,
        BoundaryTopology = BoundaryTopology.Isolated
    };

    /// <summary>
    ///     Restores the same reactant mixture before every measured solve.
    /// </summary>
    [IterationSetup]
    public void ResetTransient()
    {
        Reaction.Reset();
    }

    /// <summary>
    ///     Measures two active reactions in one dense 16×16×16 chunk with 32 gases.
    /// </summary>
    [Benchmark]
    public void Reactions_DenseChunkParallelWorkerScaling_Transient()
    {
        Reaction.Run();
    }
}