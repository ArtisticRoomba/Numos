using Numos.CoreSim;
using Numos.Solvers.GasReactions;
using Numos.CoreSim.State;
using LinearSpeedFactor = Numos.Solvers.GasReactions.LinearGasReaction.LinearSpeedFactor;

namespace Numos.Solvers.Tests;

/// <summary>
///     Checks that the public reaction properties return the constructor values and carry enough to rebuild an
///     equal reaction.
/// </summary>
#pragma warning disable NUMOSSTATE042 // These tests compare unordered sets and maps by value.
[TestFixture]
public sealed class GasReactionDefinitionAccessTests
{
    private static readonly GasProperties GasA = new() { Name = "A" };
    private static readonly GasProperties GasB = new() { Name = "B" };
    private static readonly GasProperties GasC = new() { Name = "C" };

    [Test]
    public void LinearReaction_AccessorsReturnConstructorValues()
    {
        var factor = new LinearSpeedFactor(GasA, 0.1f, 2f, 0.5f, 1.5f, false, true);
        var reaction = Linear(factor);

        Assert.Multiple(() =>
        {
            Assert.That(reaction.Input, Is.EquivalentTo(new Dictionary<GasProperties, float> { [GasA] = 1f, [GasB] = 2f }));
            Assert.That(reaction.Output, Is.EquivalentTo(new Dictionary<GasProperties, float> { [GasC] = 1f }));
            Assert.That((float)reaction.EnergyBalance, Is.EqualTo(100f));
            Assert.That((float)reaction.LowTemperatureBound, Is.EqualTo(200f));
            Assert.That((float)reaction.HighTemperatureBound, Is.EqualTo(500f));
            Assert.That((float)reaction.LowTempSpeed, Is.EqualTo(0.3f));
            Assert.That((float)reaction.HighTempSpeed, Is.EqualTo(0.9f));
            Assert.That(reaction.LowStrict, Is.False);
            Assert.That(reaction.HighStrict, Is.True);
            Assert.That(reaction.SpeedFactors, Is.EquivalentTo(new[] { factor }));
            Assert.That(reaction.RequiresIgnition, Is.True);
            Assert.That(factor.HighMolarityBound, Is.EqualTo(2f));
            Assert.That(factor.HighMolaritySpeed, Is.EqualTo(1.5f));
        });
    }

    [Test]
    public void StandardReaction_AccessorsReturnConstructorValues()
    {
        var reaction = Standard();

        Assert.Multiple(() =>
        {
            Assert.That(reaction.Input, Is.EquivalentTo(new Dictionary<GasProperties, float> { [GasA] = 1f, [GasB] = 2f }));
            Assert.That(reaction.Output, Is.EquivalentTo(new Dictionary<GasProperties, float> { [GasC] = 2f }));
            Assert.That((float)reaction.EnergyBalance, Is.EqualTo(-50f));
            Assert.That(reaction.ArrheniusFactor, Is.EqualTo(1.3f));
            Assert.That((float)reaction.ActivationEnergy, Is.EqualTo(5000f));
            Assert.That(reaction.SpeedFactors, Is.EquivalentTo(new Dictionary<GasProperties, float> { [GasA] = 1f, [GasB] = 0.5f }));
            Assert.That(reaction.RequiresIgnition, Is.True);
        });
    }

    [Test]
    public void ConfigRebuiltFromAccessors_IsSemanticallyEqualWithSameHash()
    {
        var original = new GasReactionConfig([Linear(new LinearSpeedFactor(GasA, 0.1f, 2f, 0.5f, 1.5f, false, true))], [Standard()]);

        var linear = original.LinearReactions[0];
        var standard = original.StandardReactions[0];
        var rebuiltLinear = new LinearGasReaction(
            linear.Input, linear.Output, linear.EnergyBalance,
            linear.LowTemperatureBound, linear.HighTemperatureBound,
            linear.LowTempSpeed, linear.HighTempSpeed,
            linear.LowStrict, linear.HighStrict,
            linear.SpeedFactors.Select(static f => new LinearSpeedFactor(
                f.Gas, f.LowMolarityBound, f.HighMolarityBound, f.LowMolaritySpeed, f.HighMolaritySpeed,
                f.LowStrict, f.HighStrict)).ToHashSet(),
            linear.RequiresIgnition);
        var rebuiltStandard = new StandardGasReaction(
            standard.Input.ToDictionary(static e => e.Key, static e => (float)e.Value),
            standard.Output.ToDictionary(static e => e.Key, static e => (float)e.Value),
            standard.EnergyBalance, standard.ArrheniusFactor, standard.ActivationEnergy,
            standard.SpeedFactors, standard.RequiresIgnition);
        var rebuilt = new GasReactionConfig([rebuiltLinear], [rebuiltStandard]);

        Assert.Multiple(() =>
        {
            Assert.That(rebuilt.SemanticallyEquals(original), Is.True);
            Assert.That(rebuilt.ComputeStateHash(), Is.EqualTo(original.ComputeStateHash()));
        });
    }

    private static LinearGasReaction Linear(params LinearSpeedFactor[] factors)
    {
        return new LinearGasReaction(
            new Dictionary<GasProperties, float> { [GasA] = 1f, [GasB] = 2f },
            new Dictionary<GasProperties, float> { [GasC] = 1f },
            100f, 200f, 500f, 0.3f, 0.9f, false, true, factors.ToHashSet(), requiresIgnition: true);
    }

    private static StandardGasReaction Standard()
    {
        return new StandardGasReaction(
            new Dictionary<GasProperties, float> { [GasA] = 1f, [GasB] = 2f },
            new Dictionary<GasProperties, float> { [GasC] = 2f },
            -50f, 1.3f, 5000f,
            new Dictionary<GasProperties, float> { [GasA] = 1f, [GasB] = 0.5f },
            requiresIgnition: true);
    }
}
#pragma warning restore NUMOSSTATE042
