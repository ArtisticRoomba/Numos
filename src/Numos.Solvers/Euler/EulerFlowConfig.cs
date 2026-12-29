using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.Solvers.Euler;

/// <summary>
///     Settings for the compressible Euler transport solver, the <c>euler-flow</c> stage.
/// </summary>
/// <remarks>
///     A host registers this object in <see cref="AtmosConfig.SolverConfigurations" />. When the configuration has no
///     such entry, the stage runs with <see cref="Default" />. Numos normalizes each property when it captures the
///     configuration, so the solver does not read an out-of-range value. The documentation of each property gives the
///     value that it normalizes to.
/// </remarks>
/// <example>
///     <code>
///     config.SolverConfigurations.Add(new EulerFlowConfig { CourantNumber = 0.4f, MaxVelocity = 2000f });
///     simulation.SetAtmosConfig(config);
///     </code>
/// </example>
public sealed partial class EulerFlowConfig : IAtmosSolverConfiguration
{
    /// <summary>
    ///     Identifies the configuration consumed by the Euler transport solver.
    /// </summary>
    public const string ConfigurationKey = "numos/euler-flow";

    /// <summary>
    ///     Creates a configuration with every setting at its default.
    /// </summary>
    public EulerFlowConfig()
    {
    }

    /// <summary>
    ///     Copies another configuration, so an object initializer can override a few settings of an applied one.
    /// </summary>
    /// <param name="source">The configuration to copy.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source" /> is <see langword="null" />.</exception>
    /// <example>
    ///     <code>
    ///     var faster = new EulerFlowConfig(current) { CourantNumber = 0.8f };
    ///     </code>
    /// </example>
    public EulerFlowConfig(EulerFlowConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        CourantNumber = source.CourantNumber;
        MaxSubstepsPerSecond = source.MaxSubstepsPerSecond;
        SettlePeriod = source.SettlePeriod;
        VelocityFloor = source.VelocityFloor;
        SleepSpeed = source.SleepSpeed;
        MaxVelocity = source.MaxVelocity;
        WakePressureDelta = source.WakePressureDelta;
        AllMachCorrection = source.AllMachCorrection;
        Reconstruction = source.Reconstruction;
        MomentumDamping = source.MomentumDamping;
        MaxSoundSpeedReduction = source.MaxSoundSpeedReduction;
        FullSpeedPressureJump = source.FullSpeedPressureJump;
        FullSpeedVelocity = source.FullSpeedVelocity;
    }

    /// <summary>
    ///     Gets the configuration the solver runs with when none is registered.
    /// </summary>
    public static EulerFlowConfig Default { get; } = new();

    /// <summary>
    ///     Largest fraction of a voxel a signal may cross per substep, so the substep is
    ///     <c>CourantNumber · Δx / max(|u| + c)</c> over the active faces.
    /// </summary>
    /// <remarks>
    ///     The default of 0.5 is the positivity bound for the dimensionally split first-order scheme: below it a
    ///     substep cannot drain more gas from a voxel than it holds. Values up to 0.8 are linearly stable and take
    ///     fewer substeps, but a face next to vacuum can then produce a negative density that the solver has to
    ///     repair. Non-finite and nonpositive values normalize to 0.5. Values above 1 clamp to 1.
    /// </remarks>
    [NumosSerialize]
    [Quantity("dimensionless")]
    [Description("Largest fraction of a voxel a signal may cross per substep. 0.5 keeps the first-order scheme positive.")]
    [Range(0, 1, MinimumIsExclusive = true)]
    public Scalar CourantNumber { get; init; } = 0.5f;

    /// <summary>
    ///     Cap on the CFL substeps the stage runs per second of gas time, or 0 for no cap.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         In each simulation, groups with the same factor for acoustic scaling use one substep loop.
    ///         For a positive setting, each loop can run up to <c>ceil(MaxSubstepsPerSecond · Interval / TickRate)</c>
    ///         substeps. The limit cannot exceed <c>int.MaxValue</c>.
    ///         The default of 1280 gives 64 substeps for a 50 ms call, 22 for the default 16-tick call at 960 Hz,
    ///         and 2 for a 1 ms call.
    ///     </para>
    ///     <para>
    ///         The CFL signal speed for each loop sets the substep length, so hundreds of substeps can be necessary for
    ///         one shock front into vacuum. If the loop stops at the cap, it simulates less gas time than the stage's
    ///         full time step. The cap controls the work in one loop, so gas flow can become slower. Numos sets
    ///         negative values to 0.
    ///     </para>
    /// </remarks>
    [NumosSerialize]
    [Description("Cap on CFL substeps per second of gas time. 0 means no cap.")]
    [Range(0, double.MaxValue)]
    public int MaxSubstepsPerSecond { get; init; } = 1280;

    /// <summary>
    ///     Interval between the stage's settle passes, in seconds (s).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The velocity floor, species diffusion, momentum settling, and the sleep decision run once
    ///         per settle pass, not on every call. The stage converts this to ticks as
    ///         <c>max(1, round(SettlePeriod · TickRate))</c>. At a tick rate of 20 Hz or less the default of 0.05 s
    ///         settles on every call. At 960 Hz it settles every 48 ticks, which is every third call at the default
    ///         <c>euler-flow</c> interval of 16 ticks.
    ///     </para>
    ///     <para>
    ///         The floor needs this period because a pressure gradient of a pascal or two accelerates a voxel by
    ///         far less than the floor in 1 ms, so a per-call floor would zero the momentum before it could build up.
    ///         NaN and negative values normalize to 0, which settles on every call.
    ///     </para>
    /// </remarks>
    [NumosSerialize]
    [Quantity("seconds")]
    [Description("Time between settle passes (velocity floor, diffusion, cleanup, sleep). 0 settles on every run.")]
    [Range(0, double.MaxValue)]
    public Second SettlePeriod { get; init; } = 0.05f;

    /// <summary>
    ///     Speed limit for the settle pass, in meters per second (m/s). Each settle pass sets the momentum of a slower
    ///     voxel to zero.
    /// </summary>
    /// <remarks>
    ///     Without a floor a settled room keeps sloshing at microscopic speeds forever, which keeps its chunks awake
    ///     and keeps the CFL loop substepping over noise. Non-finite and negative values normalize to 0, which
    ///     disables the floor.
    ///     The floor compares the solver's working velocity. In a chunk that the stage wrote at sound-speed reduction
    ///     α, the unscaled velocity threshold is the floor divided by α. Thus, a slowed flow stops at the same scaled
    ///     speed as a full-speed flow.
    /// </remarks>
    [NumosSerialize]
    [Quantity("velocity")]
    [Description("The settle pass sets speeds less than this to zero, so the gas in a settled room has no movement.")]
    [Range(0, double.MaxValue)]
    public MetrePerSecond VelocityFloor { get; init; } = 0.005f;

    /// <summary>
    ///     The lowest voxel speed that keeps a chunk awake, in metres per second (m/s).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         If the fastest voxel in a chunk moves at this speed or faster, the chunk cannot go to sleep. For a
    ///         slower chunk, only its pressure differences control sleep, as for a chunk with no movement. When the
    ///         chunk goes to sleep, the stage sets its momentum to zero and changes the kinetic energy into heat.
    ///         Thus a chunk that sleeps has no momentum. In a large open room, the remaining sound moves the gas much
    ///         faster than <see cref="VelocityFloor" /> for a long time. Without this property, such a room does not go
    ///         to sleep.
    ///     </para>
    ///     <para>
    ///         Movement wakes a neighbour that sleeps only at speeds more than the larger of this value and
    ///         <see cref="VelocityFloor" />. Thus a neighbour with remaining sound does not wake a chunk that went to
    ///         sleep a short time before. The default is 0.5 m/s. A value of 0 disables this threshold. Then a chunk
    ///         with momentum does not go to sleep, and movement faster than <see cref="VelocityFloor" /> wakes a
    ///         neighbour. A non-finite or negative value becomes 0.
    ///     </para>
    /// </remarks>
    [NumosSerialize]
    [Quantity("velocity")]
    [Description("Motion slower than this no longer keeps a chunk awake or wakes a sleeping neighbour. 0 keeps any motion awake.")]
    [Range(0, double.MaxValue)]
    public MetrePerSecond SleepSpeed { get; init; } = 0.5f;

    /// <summary>
    ///     Speed a voxel's velocity is clamped to, in metres per second (m/s).
    /// </summary>
    /// <remarks>
    ///     A safety net rather than physics: expansion into hard vacuum is bounded by <c>2c/(γ − 1)</c>, about
    ///     1700 m/s for room-temperature air, so the default of 5000 m/s only engages when a state has already gone
    ///     wrong. The solver counts clamped voxels in a diagnostic counter so a misbehaving scene is visible.
    ///     Non-finite and nonpositive values normalize to 5000 m/s.
    /// </remarks>
    [NumosSerialize]
    [Quantity("velocity")]
    [Description("With sound-speed reduction, the limit applies to the scaled velocity.")]
    [Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public MetrePerSecond MaxVelocity { get; init; } = 5000f;

    /// <summary>
    ///     Gets the pressure threshold for the Euler wake tests, in pascals (Pa).
    /// </summary>
    /// <remarks>
    ///     A boundary face wakes the sleeping side if the absolute pressure difference is more than this threshold.
    ///     It also wakes the sleeping side if the magnitude of the awake side's velocity normal to the face is more
    ///     than <see cref="WakeSpeed" />.
    ///     The heat wake test uses the pressure threshold on interior air faces.
    ///     The default of 50 Pa is more than the acoustic pressure of slow residual ringing in room air (approximately
    ///     0.12 m/s or less). This prevents that ringing from waking a neighboring chunk. A difference of 50 Pa or less
    ///     can stay until a different condition wakes the chunk. Numos sets non-finite and negative values to 0.
    /// </remarks>
    [NumosSerialize]
    [Quantity("pressure")]
    [Description("Pressure difference across a chunk boundary face needed to wake the sleeping side.")]
    [Range(0, double.MaxValue)]
    public Pascal WakePressureDelta { get; init; } = 50f;

    /// <summary>
    ///     Whether the face flux scales its pressure dissipation by the local Mach number.
    /// </summary>
    /// <remarks>
    ///     Godunov fluxes dissipate at the sound speed, which smears flows that move at a small fraction of it. The
    ///     correction keeps slow flows sharp at a small extra cost per face. Off by default.
    /// </remarks>
    [NumosSerialize]
    [Description("Scales the flux's pressure dissipation by the local Mach number so slow flows aren't smeared.")]
    public bool AllMachCorrection { get; init; }

    /// <summary>
    ///     Reconstruction used to build the face states.
    /// </summary>
    /// <remarks>
    ///     Undefined values normalize to <see cref="EulerReconstruction.FirstOrder" />.
    /// </remarks>
    [NumosSerialize]
    [Description("How face states are built.")]
    public EulerReconstruction Reconstruction { get; init; } = EulerReconstruction.FirstOrder;

    /// <summary>
    ///     Exponential decay rate applied to every voxel's momentum on each Euler call, in inverse seconds (1/s).
    /// </summary>
    /// <remarks>
    ///     A crude stand-in for wall friction and drag from whatever furniture the host has in the room, so a
    ///     hallway does not ring at its acoustic modes indefinitely. Non-finite and negative values normalize to 0,
    ///     which applies no damping.
    /// </remarks>
    [NumosSerialize]
    [Quantity("frequency")]
    [Description("Exponential decay rate applied to momentum on each euler-flow run. 0 disables it.")]
    [Range(0, double.MaxValue)]
    public PerSecond MomentumDamping { get; init; }

    /// <summary>
    ///     Largest factor by which the stage may slow the sound speed of a calm region, or 1 for no reduction.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A factor α scales velocity by α and time by 1/α, so the CFL loop takes about α times fewer substeps.
    ///         Mass and every species stay exact. A pressure-driven transient plays in slow motion, and a
    ///         source-driven flow keeps its real velocity. The solver picks α per connected region of active chunks
    ///         from <see cref="FullSpeedPressureJump" /> and <see cref="FullSpeedVelocity" />.
    ///     </para>
    ///     <para>
    ///         <see cref="MaxVelocity" /> and <see cref="VelocityFloor" /> compare the scaled velocity α·|u|, not the
    ///         unscaled velocity. The default of 1 runs the unscaled solver. Values less than 1 and non-finite values
    ///         normalize to 1. Values more than 16 normalize to 16.
    ///     </para>
    /// </remarks>
    [NumosSerialize]
    [Quantity("dimensionless")]
    [Description(
        "Largest factor by which calm regions slow sound to take fewer substeps. 1 disables it, and values above 16 act as 16.")]
    [Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public Scalar MaxSoundSpeedReduction { get; init; } = 1f;

    /// <summary>
    ///     Pressure difference across an open face above which a region runs at full sound speed, in pascals (Pa).
    /// </summary>
    /// <remarks>
    ///     A region that already runs slowed needs a jump above this value to return to full speed. A region at full
    ///     speed needs a jump below half of it to slow down. The gap stops a region from flipping between the two.
    ///     Only used when <see cref="MaxSoundSpeedReduction" /> is above 1. Non-finite and negative values normalize
    ///     to 500 Pa.
    /// </remarks>
    [NumosSerialize]
    [Quantity("pressure")]
    [Description("Pressure difference across an open face above which a region runs at full sound speed.")]
    [Range(0, double.MaxValue)]
    public Pascal FullSpeedPressureJump { get; init; } = 500f;

    /// <summary>
    ///     Gets the limit on a velocity component for acoustic scaling, in meters per second (m/s).
    /// </summary>
    /// <remarks>
    ///     The stage compares the absolute value of each Cartesian velocity component with this limit.
    ///     If a component magnitude is more than the limit, a group with decreased sound speed returns to full sound
    ///     speed. For decreased sound speed, the magnitude of each velocity component must be less than half the
    ///     limit. This is the same rule as for <see cref="FullSpeedPressureJump" />. The stage uses this limit when
    ///     <see cref="MaxSoundSpeedReduction" /> is more than 1. Numos sets non-finite and negative values to 2 m/s.
    /// </remarks>
    [NumosSerialize]
    [Quantity("velocity")]
    [Description("Gas speed above which a region runs at full sound speed.")]
    [Range(0, double.MaxValue)]
    public MetrePerSecond FullSpeedVelocity { get; init; } = 2f;

    /// <summary>
    ///     Normal speed across a chunk face above which motion wakes the sleeping side: the larger of
    ///     <see cref="VelocityFloor" /> and <see cref="SleepSpeed" />.
    /// </summary>
    internal MetrePerSecond WakeSpeed => MathF.Max(VelocityFloor, SleepSpeed);

    /// <inheritdoc />
    public string Key => ConfigurationKey;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="gasRegistry" /> is <see langword="null" />.</exception>
    public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gasRegistry)
    {
        ArgumentNullException.ThrowIfNull(gasRegistry);
        var normalized = new EulerFlowConfig
        {
            CourantNumber = FloatMath.IsFinitePositive(CourantNumber) ? MathF.Min(CourantNumber, 1f) : 0.5f,
            MaxSubstepsPerSecond = Math.Max(0, MaxSubstepsPerSecond),
            SettlePeriod = float.IsNaN(SettlePeriod) ? 0f : MathF.Max(0f, SettlePeriod),
            VelocityFloor = FloatMath.GetNonnegativeFinite(VelocityFloor),
            SleepSpeed = FloatMath.GetNonnegativeFinite(SleepSpeed),
            MaxVelocity = FloatMath.IsFinitePositive(MaxVelocity) ? MaxVelocity : 5000f,
            WakePressureDelta = FloatMath.GetNonnegativeFinite(WakePressureDelta),
            AllMachCorrection = AllMachCorrection,
            Reconstruction = Enum.IsDefined(Reconstruction) ? Reconstruction : EulerReconstruction.FirstOrder,
            MomentumDamping = FloatMath.GetNonnegativeFinite(MomentumDamping),
            MaxSoundSpeedReduction = float.IsFinite(MaxSoundSpeedReduction) ? Math.Clamp(MaxSoundSpeedReduction, 1f, 16f) : 1f,
            FullSpeedPressureJump = float.IsFinite(FullSpeedPressureJump) && FullSpeedPressureJump >= 0f ? FullSpeedPressureJump : 500f,
            FullSpeedVelocity = float.IsFinite(FullSpeedVelocity) && FullSpeedVelocity >= 0f ? FullSpeedVelocity : 2f
        };

        return SemanticallyEquals(normalized) ? this : normalized;
    }

    internal static EulerFlowConfig Get(AtmosConfigSnapshot config)
    {
        return config.TryGetSolverConfiguration(ConfigurationKey, out EulerFlowConfig? euler) ? euler : Default;
    }
}
