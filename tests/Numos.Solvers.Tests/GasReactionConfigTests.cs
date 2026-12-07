using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Solvers.GasReactions;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class GasReactionConfigTests
{
    [Test]
    public void Default_UsesDocumentedValuesAndKey()
    {
        var config = new GasReactionConfig();

        Assert.Multiple(() =>
        {
            Assert.That(config.Key, Is.EqualTo("numos/gas-reactions"));
            Assert.That(config.FlameSpeedScale, Is.EqualTo(1f));
            Assert.That(config.MinimumFlameSpeed, Is.EqualTo(0.01f));
            Assert.That(config.IgnitionTransferEnabled, Is.True);
            Assert.That(config.TransferSeedFraction, Is.EqualTo(0.01f));
            Assert.That(config.DefaultThermalConductivity, Is.EqualTo(0.024f));
            Assert.That(config.SemanticallyEquals(GasReactionConfig.Default), Is.True);
        });
    }

    [Test]
    public void Snapshot_ReturnsItselfWhenAlreadyNormalized()
    {
        var config = new GasReactionConfig { FlameSpeedScale = 3f, TransferSeedFraction = 0f };

        Assert.That(config.CreateSnapshot(new GasRegistry()), Is.SameAs(config));
    }

    /// <summary>
    ///     A simple clamp did not change NaN and infinity, so a flame setting from an incorrect host value got to the
    ///     stage.
    /// </summary>
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(-1f)]
    public void Snapshot_NormalizesInvalidFlameSettingsToZero(float invalid)
    {
        var snapshot = (GasReactionConfig)new GasReactionConfig
        {
            FlameSpeedScale = invalid,
            MinimumFlameSpeed = invalid,
            TransferSeedFraction = invalid
        }.CreateSnapshot(new GasRegistry());

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.FlameSpeedScale, Is.Zero);
            Assert.That(snapshot.MinimumFlameSpeed, Is.Zero);
            Assert.That(snapshot.TransferSeedFraction, Is.Zero);
        });
    }

    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(-1f)]
    [TestCase(0f)]
    public void Snapshot_ReplacesInvalidDefaultConductivityWithTheDefault(float invalid)
    {
        var snapshot = (GasReactionConfig)new GasReactionConfig { DefaultThermalConductivity = invalid }
            .CreateSnapshot(new GasRegistry());

        Assert.That(snapshot.DefaultThermalConductivity, Is.EqualTo(0.024f));
    }

    [Test]
    public void Snapshot_KeepsTheReactionsWhenItNormalizes()
    {
        var registry = new GasRegistry { new GasProperties { Name = "A" }, new GasProperties { Name = "B" } };
        var reaction = Reaction(registry[0], registry[1]);
        var snapshot = (GasReactionConfig)new GasReactionConfig(standardReactions: [reaction]) { FlameSpeedScale = -1f }
            .CreateSnapshot(registry);

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.FlameSpeedScale, Is.Zero);
            Assert.That(snapshot.StandardReactions, Is.EqualTo(new[] { reaction }));
            Assert.That(snapshot.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public void CopyConstructor_KeepsReactionsAndEverySetting()
    {
        var registry = new GasRegistry { new GasProperties { Name = "A" }, new GasProperties { Name = "B" } };
        var reaction = Reaction(registry[0], registry[1]);
        var source = new GasReactionConfig(standardReactions: [reaction])
        {
            FlameSpeedScale = 2f,
            MinimumFlameSpeed = 0.5f,
            IgnitionTransferEnabled = false,
            TransferSeedFraction = 0.2f,
            DefaultThermalConductivity = 0.3f
        };

        var copy = new GasReactionConfig(source) { FlameSpeedScale = 4f };

        Assert.Multiple(() =>
        {
            Assert.That(copy.StandardReactions, Is.EqualTo(source.StandardReactions));
            Assert.That(copy.FlameSpeedScale, Is.EqualTo(4f));
            Assert.That(copy.MinimumFlameSpeed, Is.EqualTo(0.5f));
            Assert.That(copy.IgnitionTransferEnabled, Is.False);
            Assert.That(copy.TransferSeedFraction, Is.EqualTo(0.2f));
            Assert.That(copy.DefaultThermalConductivity, Is.EqualTo(0.3f));
            Assert.That(new GasReactionConfig(source).SemanticallyEquals(source), Is.True);
        });
    }

    [Test]
    public void Hash_ChangesWithEveryField()
    {
        GasReactionConfig[] variants =
        [
            new() { FlameSpeedScale = 2f },
            new() { MinimumFlameSpeed = 0.5f },
            new() { IgnitionTransferEnabled = false },
            new() { TransferSeedFraction = 0.5f },
            new() { DefaultThermalConductivity = 0.1f }
        ];

        ulong[] hashes =
            [GasReactionConfig.Default.ComputeStateHash(), .. variants.Select(static v => v.ComputeStateHash())];

        Assert.Multiple(() =>
        {
            Assert.That(hashes, Is.Unique);
            foreach (var variant in variants)
                Assert.That(variant.SemanticallyEquals(GasReactionConfig.Default), Is.False);
        });
    }

    [Test]
    public void State_RoundTripsEveryField()
    {
        var registry = new GasRegistry { new GasProperties { Name = "A" }, new GasProperties { Name = "B" } };
        var config = new GasReactionConfig(standardReactions: [Reaction(registry[0], registry[1])])
        {
            FlameSpeedScale = 2f,
            MinimumFlameSpeed = 0.5f,
            IgnitionTransferEnabled = false,
            TransferSeedFraction = 0.2f,
            DefaultThermalConductivity = 0.3f
        };

        var sink = new StateBinarySink();
        NumosState.Write(ref sink, config);
        var reader = new StateReader(sink.WrittenSpan);
        var restored = NumosState.Read<GasReactionConfig>(ref reader, registry);
        bool atEnd = reader.IsAtEnd;

        Assert.Multiple(() =>
        {
            Assert.That(restored.SemanticallyEquals(config), Is.True);
            Assert.That(restored.ComputeStateHash(), Is.EqualTo(config.ComputeStateHash()));
            Assert.That(restored.Count, Is.EqualTo(1));
            Assert.That(atEnd, Is.True);
        });
    }

    [Test]
    public void Get_FallsBackToDefaultWhenUnregistered()
    {
        var reactions = new GasReactionConfig { FlameSpeedScale = 2f };
        var without = new AtmosConfig().CreateSnapshot();
        var with = new AtmosConfig { SolverConfigurations = [reactions] }.CreateSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(GasReactionConfig.Get(without), Is.SameAs(GasReactionConfig.Default));
            Assert.That(GasReactionConfig.Get(with), Is.SameAs(reactions));
        });
    }

    [Test]
    public void ReactionTables_ReadTheAppliedSettings()
    {
        var reactions = new GasReactionConfig
        {
            FlameSpeedScale = 2f,
            MinimumFlameSpeed = 0.5f,
            IgnitionTransferEnabled = false,
            TransferSeedFraction = 0.2f,
            DefaultThermalConductivity = 0.3f
        };

        var snapshot = new AtmosConfig
        {
            GasRegistry =
            [
                new GasProperties { Name = "Set" },
                new GasProperties { Name = "Unset" }
            ],
            SolverConfigurations = [reactions]
        }.WithTransport(0, 0f, 0.168f).CreateSnapshot();

        var tables = ReactionTables.Create(snapshot);

        Assert.Multiple(() =>
        {
            Assert.That(tables.FlameSpeedScale, Is.EqualTo(2f));
            Assert.That(tables.MinimumFlameSpeed, Is.EqualTo(0.5f));
            Assert.That(tables.IgnitionTransferEnabled, Is.False);
            Assert.That(tables.TransferSeedFraction, Is.EqualTo(0.2f));
            Assert.That(tables.GetThermalConductivity(0), Is.EqualTo(0.168f));
            Assert.That(tables.GetThermalConductivity(1), Is.EqualTo(0.3f));
        });
    }

    [TestCase(0f)]
    [TestCase(-0.01f)]
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    public void ReactionTables_InvalidGasConductivityUsesTheConfiguredDefault(float invalid)
    {
        var snapshot = new AtmosConfig
        {
            GasRegistry = [new GasProperties { Name = "Unknown" }],
            SolverConfigurations = [new GasReactionConfig { DefaultThermalConductivity = 0.05f }]
        }.WithTransport(0, 0f, invalid).CreateSnapshot();

        var tables = ReactionTables.Create(snapshot);

        Assert.Multiple(() =>
        {
            Assert.That(tables.GetThermalConductivity(0), Is.EqualTo(0.05f));
            Assert.That(
                BitConverter.SingleToInt32Bits(
                    snapshot.GetGasComponents<GasTransportProperties>().TryGet(0, out var stored)
                        ? stored.ThermalConductivity
                        : float.NaN),
                Is.EqualTo(BitConverter.SingleToInt32Bits(invalid)),
                "The snapshot rewrote the stored conductivity");
        });
    }

    [Test]
    public void ReactionTables_UseDefaultsWhenNothingIsRegistered()
    {
        var snapshot = new AtmosConfig { GasRegistry = [new GasProperties { Name = "Unknown" }] }.CreateSnapshot();

        var tables = ReactionTables.Create(snapshot);

        Assert.Multiple(() =>
        {
            Assert.That(tables.GetThermalConductivity(0), Is.EqualTo(0.024f));
            Assert.That(tables.FlameSpeedScale, Is.EqualTo(1f));
            Assert.That(tables.IgnitionTransferEnabled, Is.True);
        });
    }

    private static StandardGasReaction Reaction(GasProperties input, GasProperties output)
    {
        return new StandardGasReaction(
            new Dictionary<GasProperties, float> { [input] = 1f },
            new Dictionary<GasProperties, float> { [output] = 1f },
            -50f,
            1.3f,
            5000f,
            new Dictionary<GasProperties, float> { [input] = 0.5f });
    }
}
