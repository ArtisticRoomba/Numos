using Numos.CoreSim;
using Numos.Solvers.GasReactions;
using LinearSpeedFactor = Numos.Solvers.GasReactions.LinearGasReaction.LinearSpeedFactor;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class ReactionDefinitionTests
{
    private static AtmosConfig CreateCombustionConfig()
    {
        var config = new AtmosConfig();
        CombustionFixture.Read().ApplyTo(config);
        return config;
    }

    private static ReactionDefinition ValidLinear()
    {
        return new ReactionDefinition
        {
            Kind = ReactionKind.Linear,
            Inputs = [new ReactionGasAmount(0, 1f)],
            Outputs = [new ReactionGasAmount(2, 1f)],
            EnergyBalance = 100f,
            LowTemperature = 300f,
            HighTemperature = 600f,
            LowSpeed = 0.1f,
            HighSpeed = 1f
        };
    }

    [Test]
    public void FromConfig_ListsTheConfiguredHydrogenFire()
    {
        var reactions = ReactionDefinitions.FromConfig(CreateCombustionConfig());

        Assert.That(reactions, Has.Count.EqualTo(1));
        var fire = reactions[0];
        Assert.Multiple(() =>
        {
            Assert.That(fire.Kind, Is.EqualTo(ReactionKind.Standard));
            Assert.That(fire.Inputs, Is.EqualTo(new[] { new ReactionGasAmount(0, 2f), new ReactionGasAmount(1, 1f) }));
            Assert.That(fire.Outputs, Is.EqualTo(new[] { new ReactionGasAmount(3, 2f) }));
            Assert.That(fire.Exponents, Is.EqualTo(new[] { new ReactionGasAmount(0, 1f), new ReactionGasAmount(1, 0.5f) }));
            Assert.That(fire.EnergyBalance, Is.EqualTo(483.6f * 1000f).Within(0.5f));
            Assert.That(fire.ArrheniusFactor, Is.EqualTo(1.8e13f));
            Assert.That(fire.ActivationEnergy, Is.EqualTo(256_000f).Within(0.5f));
            Assert.That(fire.RequiresIgnition, Is.True);
            Assert.That(fire.SpeedFactors, Is.Empty);
        });
    }

    [Test]
    public void FromConfig_IsEmptyWithoutAReactionConfig()
    {
        Assert.That(ReactionDefinitions.FromConfig(new AtmosConfig()), Is.Empty);
    }

    [Test]
    public void FromConfigThenToConfig_GivesAnEqualConfigForBothKinds()
    {
        var config = CreateCombustionConfig();
        var standard = config.SolverConfigurations.OfType<GasReactionConfig>().SingleOrDefault()!.StandardReactions[0];
        var linear = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [config.GasRegistry[2]] = 1f, [config.GasRegistry[1]] = 2f },
            new Dictionary<GasProperties, float> { [config.GasRegistry[3]] = 2f },
            -50f, 400f, 900f, 0.2f, 3f, true, false,
            new HashSet<LinearSpeedFactor>
            {
                new(config.GasRegistry[1], 0.5f, 4f, 0.1f, 1f, false, true),
                new(config.GasRegistry[1], 1f, 8f, 0.3f, 2f, true, false),
                new(config.GasRegistry[2], 0f, 10f, 1f, 2f, false, false),
                new(config.GasRegistry[1], 0.5f, 4f, 0.1f, 1f, true, false),
                new(config.GasRegistry[1], 0.5f, 4f, 0.1f, 1f, false, false)
            },
            requiresIgnition: false);

        var original = new GasReactionConfig([linear], [standard]) { FlameSpeedScale = 2f, IgnitionTransferEnabled = false };
        config.SolverConfigurations = [original];

        var definitions = ReactionDefinitions.FromConfig(config);
        NumosToolDefaults.SetReactions(definitions, config);
        var rebuilt = config.SolverConfigurations.OfType<GasReactionConfig>().Single();

        Assert.Multiple(() =>
        {
            Assert.That(definitions.Select(static d => d.Kind), Is.EqualTo(new[] { ReactionKind.Linear, ReactionKind.Standard }));
            Assert.That(definitions[0].SpeedFactors, Is.EqualTo(new[]
            {
                new ReactionSpeedFactor(1, 0.5f, 4f, 0.1f, 1f, false, false),
                new ReactionSpeedFactor(1, 0.5f, 4f, 0.1f, 1f, false, true),
                new ReactionSpeedFactor(1, 0.5f, 4f, 0.1f, 1f, true, false),
                new ReactionSpeedFactor(1, 1f, 8f, 0.3f, 2f, true, false),
                new ReactionSpeedFactor(2, 0f, 10f, 1f, 2f, false, false)
            }));
            Assert.That(rebuilt.SemanticallyEquals(original), Is.True);
            Assert.That(rebuilt.ComputeStateHash(), Is.EqualTo(original.ComputeStateHash()));
            Assert.That(ReactionDefinitions.FromConfig(config), Is.EqualTo(definitions));
        });
    }

    [Test]
    public void ToConfig_PutsLinearReactionsFirst()
    {
        var config = CreateCombustionConfig();
        var fire = ReactionDefinitions.FromConfig(config)[0];

        NumosToolDefaults.SetReactions([fire, ValidLinear()], config);
        var result = config.SolverConfigurations.OfType<GasReactionConfig>().Single();

        Assert.Multiple(() =>
        {
            Assert.That(result.LinearReactions, Has.Count.EqualTo(1));
            Assert.That(result.StandardReactions, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void ToConfig_RejectsAnInvalidDefinition()
    {
        var config = CreateCombustionConfig();

        Assert.Throws<ArgumentException>(() =>
            NumosToolDefaults.SetReactions([ValidLinear() with { Inputs = [] }], config));
    }

    [Test]
    public void Validate_AcceptsAValidDefinition()
    {
        Assert.That(ReactionDefinitions.Validate(ValidLinear(), 6), Is.Null);
    }

    [TestCaseSource(nameof(InvalidDefinitions))]
    public void Validate_RejectsInvalidDefinitions(ReactionDefinition definition)
    {
        Assert.That(ReactionDefinitions.Validate(definition, 6), Is.Not.Null);
    }

    private static IEnumerable<TestCaseData> InvalidDefinitions()
    {
        var linear = ValidLinear();
        var factor = new ReactionSpeedFactor(1, 0f, 2f, 1f, 2f, false, false);
        yield return new TestCaseData(linear with { SpeedFactors = [factor, factor] }).SetName("DuplicateSpeedFactor");
        var standard = linear with { Kind = ReactionKind.Standard, ArrheniusFactor = 1f, ActivationEnergy = 1000f };
        yield return new TestCaseData(linear with { Inputs = [] }).SetName("NoInputs");
        yield return new TestCaseData(linear with { Inputs = [new ReactionGasAmount(6, 1f)] }).SetName("UnregisteredInput");
        yield return new TestCaseData(linear with { Outputs = [new ReactionGasAmount(-1, 1f)] }).SetName("NegativeGasId");
        yield return new TestCaseData(linear with { Inputs = [new ReactionGasAmount(0, 1f), new ReactionGasAmount(0, 2f)] })
            .SetName("DuplicateInput");
        yield return new TestCaseData(linear with { Inputs = [new ReactionGasAmount(0, float.NaN)] }).SetName("NaNAmount");
        yield return new TestCaseData(linear with { Inputs = [new ReactionGasAmount(0, 0f)] }).SetName("ZeroAmount");
        yield return new TestCaseData(linear with { EnergyBalance = float.PositiveInfinity }).SetName("InfiniteEnergy");
        yield return new TestCaseData(linear with { HighTemperature = 300f }).SetName("EqualTemperatures");
        yield return new TestCaseData(linear with { LowSpeed = float.NaN }).SetName("NaNSpeed");
        yield return new TestCaseData(linear with { SpeedFactors = [new ReactionSpeedFactor(1, 2f, 2f, 1f, 2f, false, false)] })
            .SetName("EqualSpeedFactorBounds");
        yield return new TestCaseData(linear with { SpeedFactors = [new ReactionSpeedFactor(9, 0f, 2f, 1f, 2f, false, false)] })
            .SetName("UnregisteredSpeedFactor");
        yield return new TestCaseData(standard with { ArrheniusFactor = float.NaN }).SetName("NaNArrhenius");
        yield return new TestCaseData(standard with { Exponents = [new ReactionGasAmount(0, 1f), new ReactionGasAmount(0, 1f)] })
            .SetName("DuplicateExponent");
        yield return new TestCaseData(standard with { Exponents = [new ReactionGasAmount(0, float.NaN)] }).SetName("NaNExponent");
    }

    [Test]
    public void Validate_IgnoresTheMembersOfTheOtherKind()
    {
        var standard = ValidLinear() with
        {
            Kind = ReactionKind.Standard,
            ArrheniusFactor = 1f,
            ActivationEnergy = 1000f,
            HighTemperature = 300f
        };

        Assert.That(ReactionDefinitions.Validate(standard, 6), Is.Null);
    }

    [Test]
    public void FormatEquation_LeavesOutUnitCoefficients()
    {
        var config = CreateCombustionConfig();
        var gases = config.GasRegistry.ToArray();
        var fire = ReactionDefinitions.FromConfig(config)[0];

        Assert.Multiple(() =>
        {
            Assert.That(ReactionDefinitions.FormatEquation(fire, gases), Is.EqualTo("2 Hydrogen + Oxygen -> 2 Water Vapour"));
            Assert.That(
                ReactionDefinitions.FormatEquation(
                    ValidLinear() with { Inputs = [new ReactionGasAmount(0, 0.5f), new ReactionGasAmount(9, 1f)], Outputs = [] },
                    gases),
                Is.EqualTo("0.5 Hydrogen + #9 -> nothing"));
        });
    }

    [Test]
    public void Equality_ComparesListsByElement()
    {
        var first = ValidLinear();
        var second = ValidLinear();

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.EqualTo(first));
            Assert.That(second.GetHashCode(), Is.EqualTo(first.GetHashCode()));
            Assert.That(second with { Outputs = [new ReactionGasAmount(3, 1f)] }, Is.Not.EqualTo(first));
        });
    }
}
