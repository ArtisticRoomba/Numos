using BenchmarkDotNet.Attributes;
using Numos.API;
using Numos.CoreSim.Benchmarks.Infrastructure;
using Numos.Solvers;

namespace Numos.CoreSim.Benchmarks.Scaling;

/// <summary>
///     Makes the alternating thermodynamics cadence explicit.
/// </summary>
[BenchmarkCategory("PR", "TickCadence")]
public class TickCadenceBenchmarks : ScalingBenchmarkBase
{
    private WorldLegacyWorkload? _cadence;

    internal override ScalingWorkloadOptions Options => new()
    {
        RegisteredChunkCount = 8, AwakeChunkCount = 8, GasCount = 8,
        CondensingGasCount = 2, SupersaturatedVoxelFraction = 0.25d
    };

    /// <summary>
    ///     Gets the world fixture that runs the legacy gas stages and both thermal stages, built on first use.
    /// </summary>
    /// <remarks>
    ///     The world runs at 20 Hz, where the thermal stages run on even ticks only. A restore returns the world to
    ///     tick 0, so the tick after it is light and the next one is heavy.
    /// </remarks>
    private WorldLegacyWorkload Cadence => _cadence ??= new WorldLegacyWorkload(
        Options,
        [
            ..WorldLegacyWorkload.GasStages, NumosStages.Thermodynamics, NumosStages.ThermalBoundary
        ]);

    internal override void DisposeFixtures()
    {
        _cadence?.Dispose();
        _cadence = null;
    }

    /// <summary>
    ///     Prepares an odd, light tick.
    /// </summary>
    [IterationSetup(Target = nameof(Tick_NoThermodynamics))]
    public void PrepareLightTick()
    {
        Cadence.Reset();
    }

    /// <summary>
    ///     Measures a tick which skips thermodynamics.
    /// </summary>
    [Benchmark]
    public void Tick_NoThermodynamics()
    {
        Cadence.Run();
    }

    /// <summary>
    ///     Prepares an even thermodynamics tick.
    /// </summary>
    [IterationSetup(Target = nameof(Tick_WithThermodynamics))]
    public void PrepareThermodynamicsTick()
    {
        Cadence.Reset();
        Cadence.Run();
    }

    /// <summary>
    ///     Measures a tick which runs thermodynamics.
    /// </summary>
    [Benchmark]
    public void Tick_WithThermodynamics()
    {
        Cadence.Run();
    }

    /// <summary>
    ///     Prepares a normal light-plus-thermodynamics pair.
    /// </summary>
    [IterationSetup(Target = nameof(Tick_NormalCadencePair))]
    public void PrepareCadencePair()
    {
        Cadence.Reset();
    }

    /// <summary>
    ///     Measures two consecutive ticks; divide the result by two for average per tick.
    /// </summary>
    [Benchmark(OperationsPerInvoke = 2)]
    public void Tick_NormalCadencePair()
    {
        Cadence.Run();
        Cadence.Run();
    }
}