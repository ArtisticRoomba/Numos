using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.API.Tests;

/// <summary>
///     The generated <see cref="INumosState{TSelf}.StateMembers" /> of types that Numos builds from data, and the
///     copies their <see cref="AtmosStateMember.WithValue" /> returns.
/// </summary>
[TestFixture]
public sealed class StateMemberCopyTests
{
    private static AtmosStateMember Member<T>(string name) where T : INumosState<T> =>
        NumosState.StateMembers<T>().Single(member => member.Name == name);

    [Test]
    public void WithValue_OnAnInitOnlyConfiguration_ChangesOneMemberAndKeepsTheOthers()
    {
        var original = new GasTransportConfig { SleepDelay = 7f, VacuumThreshold = 3f, BulkFlowCoefficient = 0.5f };
        AtmosStateMember threshold = Member<GasTransportConfig>(nameof(GasTransportConfig.VacuumThreshold));

        var copy = (GasTransportConfig)threshold.WithValue!(original, 9f);

        Assert.Multiple(() =>
        {
            Assert.That(threshold.SetValue, Is.Null);
            Assert.That(threshold.CanWrite, Is.False);
            Assert.That(copy, Is.Not.SameAs(original));
            Assert.That(copy.VacuumThreshold, Is.EqualTo(9f));
            Assert.That(original.VacuumThreshold, Is.EqualTo(3f));
            Assert.That(copy.SleepDelay, Is.EqualTo(7f));
            Assert.That(copy.BulkFlowCoefficient, Is.EqualTo(0.5f));
            Assert.That(copy.SleepEpsilon, Is.EqualTo(original.SleepEpsilon));
            Assert.That(copy.DefaultLinkAreaFraction, Is.EqualTo(original.DefaultLinkAreaFraction));
            Assert.That(copy.Key, Is.EqualTo(GasTransportConfig.ConfigurationKey));
        });
    }

    [Test]
    public void WithValue_OnARecordStructGasComponent_ChangesOneMemberAndKeepsTheOthers()
    {
        var original = new GasTransportProperties { DiffusionCoefficient = 0.25f, ThermalConductivity = 0.03f };
        AtmosStateMember conductivity = Member<GasTransportProperties>(nameof(GasTransportProperties.ThermalConductivity));

        object copy = conductivity.WithValue!(original, 0.5f);

        Assert.Multiple(() =>
        {
            Assert.That(conductivity.SetValue, Is.Null);
            Assert.That(conductivity.ValueType, Is.EqualTo(typeof(float)));
            Assert.That(copy, Is.EqualTo(original with { ThermalConductivity = 0.5f }));
            Assert.That(original.ThermalConductivity, Is.EqualTo(0.03f));
        });
    }

    [Test]
    public void WithValue_RejectsAWrongTypeAndANullForANonNullableMember()
    {
        AtmosStateMember threshold = Member<GasTransportConfig>(nameof(GasTransportConfig.VacuumThreshold));
        var original = new GasTransportConfig();

        Assert.Multiple(() =>
        {
            Assert.That(() => threshold.WithValue!(original, 9.0), Throws.InstanceOf<InvalidCastException>());
            Assert.That(() => threshold.WithValue!(original, null), Throws.ArgumentNullException);
        });
    }

    [Test]
    public void Descriptors_CarryTheDescriptionAndRangeOfTheMember()
    {
        AtmosStateMember rate = Member<AnnotatedSettings>(nameof(AnnotatedSettings.Rate));
        AtmosStateMember fraction = Member<AnnotatedSettings>(nameof(AnnotatedSettings.Fraction));
        AtmosStateMember label = Member<AnnotatedSettings>(nameof(AnnotatedSettings.Label));

        Assert.Multiple(() =>
        {
            Assert.That(rate.Description, Is.EqualTo("How fast it spreads."));
            Assert.That(rate.Minimum, Is.EqualTo(0d));
            Assert.That(rate.Maximum, Is.EqualTo(double.MaxValue));
            Assert.That(rate.MinimumIsExclusive, Is.True);
            Assert.That(rate.MaximumIsExclusive, Is.False);
            Assert.That(fraction.Minimum, Is.EqualTo(0d));
            Assert.That(fraction.Maximum, Is.EqualTo(1d));
            Assert.That(fraction.Description, Is.Null);
            Assert.That(label.Minimum, Is.Null);
            Assert.That(label.Maximum, Is.Null);
            Assert.That(label.WithValue, Is.Not.Null);
            Assert.That(
                NumosState.StateMembers<AnnotatedSettings>().Select(member => member.Name),
                Is.EqualTo(new[] { "Rate", "Fraction", "Label", "Weights" }));
        });
    }

    [Test]
    public void WithValue_SharesCollectionsAndSkipsMembersAToolCannotParse()
    {
        var original = new AnnotatedSettings { Rate = 2f, Fraction = 0.5, Label = "a", Weights = [1, 2] };
        AtmosStateMember label = Member<AnnotatedSettings>(nameof(AnnotatedSettings.Label));

        var copy = (AnnotatedSettings)label.WithValue!(original, null);

        Assert.Multiple(() =>
        {
            Assert.That(Member<AnnotatedSettings>(nameof(AnnotatedSettings.Weights)).WithValue, Is.Null);
            Assert.That(copy.Label, Is.Null);
            Assert.That(copy.Rate, Is.EqualTo(2f));
            Assert.That(copy.Fraction, Is.EqualTo(0.5));
            Assert.That(copy.Weights, Is.SameAs(original.Weights));
        });
    }

    [Test]
    public void Constructor_RejectsAMemberThatIsBothWrittenAndCopied()
    {
        Assert.That(
            () => new AtmosStateMember(
                "Rate", "Rate", typeof(float), static _ => null, setValue: static (_, _) => { },
                withValue: static (target, _) => target),
            Throws.ArgumentException);
    }
}

/// <summary>
///     A data type with a description and ranges on its members.
/// </summary>
public sealed partial class AnnotatedSettings
{
    /// <summary>
    ///     Gets the spread rate.
    /// </summary>
    [NumosSerialize]
    [System.ComponentModel.Description("How fast it spreads.")]
    [System.ComponentModel.DataAnnotations.Range(0, double.MaxValue, MinimumIsExclusive = true)]
    public float Rate { get; init; }

    /// <summary>
    ///     Gets the fraction.
    /// </summary>
    [NumosSerialize]
    [System.ComponentModel.DataAnnotations.Range(0, 1)]
    public double Fraction { get; init; }

    /// <summary>
    ///     Gets the label.
    /// </summary>
    [NumosSerialize]
    public string? Label { get; init; }

    /// <summary>
    ///     Gets the weights.
    /// </summary>
    [NumosSerialize]
    public IReadOnlyList<int> Weights { get; init; } = [];
}
