using Numos.API;
using Numos.SimDrawer;

namespace Numos.Viewer.Ui;

/// <summary>
///     Estimates how fast one quantity changes, as the least-squares slope of its samples over the last
///     <see cref="WindowSeconds" /> of sim time.
/// </summary>
/// <remarks>
///     Add one sample per snapshot tick. A busy job republishes its last frame, so a sample at the last tick is
///     ignored. A sample at an earlier tick, or more than <see cref="WindowSeconds" /> after the last, starts the
///     window again. That covers seeks and branch switches.
/// </remarks>
internal sealed class RateSampler
{
    /// <summary>
    ///     The span of sim time the slope is fitted over, in seconds.
    /// </summary>
    public const double WindowSeconds = 5d;

    /// <summary>
    ///     The span of sim time the samples must cover before the rate is known, in seconds.
    /// </summary>
    public const double MinimumSpanSeconds = 1d;

    private readonly Queue<Sample> _samples = new();
    private long _lastTick;

    /// <summary>
    ///     Gets the rate of change per second of sim time, in the unit of the samples per second. NaN while the
    ///     samples cover less than <see cref="MinimumSpanSeconds" />.
    /// </summary>
    public double Rate { get; private set; } = double.NaN;

    /// <summary>
    ///     Removes every sample, so the rate is unknown.
    /// </summary>
    public void Clear()
    {
        _samples.Clear();
        Rate = double.NaN;
    }

    /// <summary>
    ///     Adds the value at <paramref name="tick" />. A value that is not finite clears the sampler.
    /// </summary>
    /// <param name="tick">The tick the value was captured at.</param>
    /// <param name="tickRate">The ticks per second of sim time. Must be positive.</param>
    /// <param name="value">The value.</param>
    public void Add(long tick, int tickRate, double value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tickRate);
        if (!double.IsFinite(value))
        {
            Clear();
            return;
        }

        if (_samples.Count > 0)
        {
            if (tick == _lastTick)
                return;

            if (tick < _lastTick || (tick - _lastTick) / (double)tickRate > WindowSeconds)
                Clear();
        }

        double time = tick / (double)tickRate;
        _samples.Enqueue(new Sample(time, value));
        _lastTick = tick;
        while (_samples.Peek().Time < time - WindowSeconds)
            _samples.Dequeue();

        Rate = ComputeSlope(time);
    }

    private double ComputeSlope(double newest)
    {
        if (newest - _samples.Peek().Time < MinimumSpanSeconds)
            return double.NaN;

        // Times are taken relative to the newest sample, so a long run keeps its precision.
        double timeSum = 0d;
        double valueSum = 0d;
        foreach (var sample in _samples)
        {
            timeSum += sample.Time - newest;
            valueSum += sample.Value;
        }

        double timeMean = timeSum / _samples.Count;
        double valueMean = valueSum / _samples.Count;
        double covariance = 0d;
        double variance = 0d;
        foreach (var sample in _samples)
        {
            double time = sample.Time - newest - timeMean;
            covariance += time * (sample.Value - valueMean);
            variance += time * time;
        }

        return covariance / variance;
    }

    private readonly record struct Sample(double Time, double Value);
}

/// <summary>
///     The voxel whose rates the viewer samples, in one project.
/// </summary>
/// <param name="ProjectEpoch">The project the voxel belongs to.</param>
/// <param name="Simulation">The simulation of the voxel.</param>
/// <param name="Voxel">The voxel.</param>
internal readonly record struct RateSubject(long ProjectEpoch, AtmosSimulationId Simulation, VoxelAddress Voxel);

/// <summary>
///     One <see cref="RateSampler" /> per <see cref="NormalRangeQuantity" /> for the primary selected voxel.
/// </summary>
internal sealed class VoxelRates
{
    private readonly RateSampler[] _samplers = [new(), new(), new()];
    private RateSubject? _subject;

    public RateSampler this[NormalRangeQuantity quantity] => _samplers[(int)quantity];

    /// <summary>
    ///     Points the samplers at <paramref name="subject" />. A subject that differs from the last one clears them.
    /// </summary>
    public void Track(RateSubject subject)
    {
        if (_subject == subject)
            return;

        _subject = subject;
        foreach (var sampler in _samplers)
            sampler.Clear();
    }
}
