using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Serialization;
using Numos.Solvers;
using Numos.Solvers.Euler;
using Numos.Solvers.GasReactions;

namespace Numos.API.Tests;

/// <summary>
///     Saving and loading solver configurations with <see cref="NumosSerializeAttribute" /> members, in world archives
///     and on their own.
/// </summary>
[TestFixture]
public sealed partial class SolverConfigurationArchiveTests
{
    internal static readonly GasProperties Air = new() { Name = "Air" };
    internal static readonly GasProperties Fuel = new() { Name = "Fuel" };

    [Test]
    public void ReactionWorld_IsPortableAndReplaysToTheSameHead()
    {
        AtmosWorldReplayArchive archive = RecordReactionWorld(out _);
        Assert.That(archive.UnsupportedFeatures, Is.Empty);

        AtmosWorldReplayArchive restored = RoundTrip(archive);
        Assert.Multiple(() =>
        {
            Assert.That(restored.InitialStateHash, Is.EqualTo(archive.InitialStateHash));
            Assert.That(restored.HeadStateHash, Is.EqualTo(archive.HeadStateHash));
            Assert.That(restored.InitialCheckpoint.ComputeStateHash(), Is.EqualTo(archive.InitialStateHash));
        });

        using var world = new AtmosWorld(new AtmosConfig(restored.InitialCheckpoint.Config));
        var imported = AtmosWorldReplayTimeline.Import(world, restored, 0.05);
        imported.ReturnToHead();
        Assert.That(world.ComputeStateHash(), Is.EqualTo(archive.HeadStateHash));
    }

    [Test]
    public void ReactionAndEulerConfigs_PassEnsurePortableAndRoundTrip()
    {
        var euler = new EulerFlowConfig { CourantNumber = 0.4f, MaxVelocity = 2000f };
        AtmosWorldReplayArchive archive = RecordWorld(euler, Reactions(1f));

        Assert.That(archive.EnsurePortable, Throws.Nothing);
        AtmosWorldReplayArchive restored = RoundTrip(archive);

        var configurations = restored.InitialCheckpoint.Config.SolverConfigurations;
        Assert.Multiple(() =>
        {
            Assert.That(
                configurations.Select(static value => value.Key),
                Is.EqualTo(new[] { "numos/euler-flow", "numos/gas-reactions" }));

            Assert.That(configurations[0].SemanticallyEquals(euler.CreateSnapshot(new GasRegistry())), Is.True);
            Assert.That(restored.HeadStateHash, Is.EqualTo(archive.HeadStateHash));
        });
    }

    [Test]
    public void ReactionWorld_ActuallyReacts()
    {
        // Guards the test above against passing because nothing happened.
        RecordReactionWorld(out float fuelLeft);
        Assert.That(fuelLeft, Is.LessThan(10f));
    }

    [Test]
    public void RecordedConfigChange_KeepsItsReactionConfig()
    {
        AtmosWorldReplayArchive archive = RecordReactionWorld(out _);
        AtmosWorldReplayArchive restored = RoundTrip(archive);

        IAtmosSolverConfiguration Recorded(AtmosWorldReplayArchive replay) =>
            replay.Recording.Operations.Select(static op => op.Operation).OfType<SetAtmosWorldConfigOperation>().Single()
                .Config.SolverConfigurations.Single();

        Assert.Multiple(() =>
        {
            Assert.That(Recorded(restored), Is.TypeOf<GasReactionConfig>());
            Assert.That(Recorded(restored).SemanticallyEquals(Recorded(archive)), Is.True);
            Assert.That(Recorded(restored).ComputeStateHash(), Is.EqualTo(Recorded(archive).ComputeStateHash()));
            Assert.That(
                Recorded(restored).SemanticallyEquals(restored.InitialCheckpoint.Config.SolverConfigurations.Single()),
                Is.False);
        });
    }

    [Test]
    public void NestedCodec_SeesHostRegistriesInCheckpointAndRecordedConfiguration()
    {
        var config = new AtmosConfig { GasRegistry = [Air], SolverConfigurations = [new RegistrySettings { Rate = 1 }] };
        using var world = new AtmosWorld(config);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        config.SolverConfigurations.Clear();
        config.SolverConfigurations.Add(new RegistrySettings { Rate = 2 });
        world.SetAtmosConfig(config);
        var archive = timeline.CaptureReplay();

        var options = new NumosReplayReadOptions();
        options.SolverConfigurations.Register<DuplicateA>();
        options.GasComponents.Register<GasComponentTests.ClaimedA>();
        var restored = RoundTrip(archive, options);
        var edit = (SetAtmosWorldConfigOperation)restored.Recording.Operations.Single().Operation;
        Assert.That(restored.InitialCheckpoint.Config.SolverConfigurations.Single(), Is.EqualTo(new RegistrySettings { Rate = 1 }));
        Assert.That(edit.Config.SolverConfigurations.Single(), Is.EqualTo(new RegistrySettings { Rate = 2 }));
    }

    [Test]
    public void Configurations_RejectUnorderedKeysInCheckpointAndRecording([Values(1, 2)] int occurrence)
    {
        var config = new AtmosConfig
        {
            GasRegistry = [Air],
            SolverConfigurations = [new Defaulted(), new FireSettings(600f, Mode.Flame, [])]
        };
        using var world = new AtmosWorld(config);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        config.VoxelVolume = 2f;
        world.SetAtmosConfig(config);

        // The second key must sort after tests/defaulted.
        var bytes = Replace(Serialize(timeline.CaptureReplay()), "tests/fire"u8.ToArray(), "tests/aire"u8.ToArray(), occurrence);
        Assert.That(
            () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(bytes)),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("ascending ordinal key order"));
    }

    [Test]
    public void HostConfiguration_RoundTripsWithoutRegistration()
    {
        AtmosWorldReplayArchive archive = RecordWorld(new FireSettings(600f, Mode.Smoulder, ["a", "b"]));
        Assert.That(archive.UnsupportedFeatures, Is.Empty);

        // No options: the generated module initializer registered FireSettings when this assembly loaded.
        AtmosWorldReplayArchive restored = RoundTrip(archive);

        var fire = (FireSettings)restored.InitialCheckpoint.Config.SolverConfigurations.Single();
        Assert.Multiple(() =>
        {
            Assert.That(fire.IgnitionTemperature, Is.EqualTo(600f));
            Assert.That(fire.Mode, Is.EqualTo(Mode.Smoulder));
            Assert.That(fire.Fuels.Order(StringComparer.Ordinal), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(restored.HeadStateHash, Is.EqualTo(archive.HeadStateHash));
        });
    }

    [Test]
    public void UnregisteredKey_FailsTheLoad()
    {
        AtmosWorldReplayArchive archive = RecordWorld(new FireSettings(600f, Mode.Flame, []));

        // Same length, so only the key changes. Nothing claims it.
        byte[] bytes = Replace(Serialize(archive), "tests/fire"u8.ToArray(), "tests/fixe"u8.ToArray(), 1);
        Assert.That(
            () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(bytes)),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("'tests/fixe'"));
    }

    [Test]
    public void KeyClaimedByTwoTypes_FailsUntilTheHostPicksOne()
    {
        AtmosWorldReplayArchive archive = RecordWorld(new DuplicateA(1f));
        byte[] bytes = Serialize(archive);

        Assert.That(
            () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(bytes)),
            Throws.InvalidOperationException.With.Message.Contains(nameof(DuplicateA)).And.Message.Contains(nameof(DuplicateB)));

        var options = new NumosReplayReadOptions();
        options.SolverConfigurations.Register<DuplicateA>();
        AtmosWorldReplayArchive restored = RoundTrip(archive, options);
        Assert.That(restored.InitialCheckpoint.Config.SolverConfigurations.Single(), Is.TypeOf<DuplicateA>());
    }

    [Test]
    public void Types_GiveMembersByKey_AndADefaultWhenTheTypeHasAParameterlessConstructor()
    {
        var types = new SolverConfigurationTypes();
        Assert.Multiple(() =>
        {
            Assert.That(types.TryGetMembers("tests/fire", out var members), Is.True);
            Assert.That(members, Is.SameAs(NumosState.StateMembers<FireSettings>()));
            Assert.That(types.TryCreateDefault("tests/fire", out _), Is.False, "FireSettings has no parameterless constructor");
            Assert.That(types.TryCreateDefault(Defaulted.ConfigurationKey, out IAtmosSolverConfiguration? created), Is.True);
            Assert.That(created, Is.TypeOf<Defaulted>().With.Property(nameof(Defaulted.Rate)).EqualTo(3f));
            Assert.That(types.TryGetMembers("tests/duplicate", out _), Is.False, "two types claim the key");
            Assert.That(types.TryCreateDefault("tests/missing", out _), Is.False);
        });
    }

    [Test]
    public void HandWrittenConfiguration_IsStillUnsupported()
    {
        AtmosWorldReplayArchive archive = RecordWorld(new HandWritten(), new FireSettings(1f, Mode.Flame, []));

        Assert.That(archive.UnsupportedFeatures, Has.Count.EqualTo(1));
        Assert.That(archive.UnsupportedFeatures[0], Does.Contain("'tests/hand-written'"));
        Assert.That(() => Serialize(archive), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void Registry_KnowsGeneratedTypesAndRejectsConflicts()
    {
        const string duplicateKey = "tests/duplicate";
        var types = new SolverConfigurationTypes();
        var alternate = new SolverConfigurationTypes().Register<DuplicateB>();
        IReadOnlyCollection<string> keys = types.Keys;
        Assert.Multiple(() =>
        {
            Assert.That(keys, Does.Contain(duplicateKey));
            Assert.That(keys, Is.EqualTo(keys.Order(StringComparer.Ordinal)));
            Assert.That(new GasComponentTypes().Keys, Does.Not.Contain(duplicateKey));
            Assert.That(types.Contains(GasReactionConfig.ConfigurationKey), Is.True);
            Assert.That(types.Contains("tests/fire"), Is.True);
            Assert.That(types.Contains(duplicateKey), Is.False);
            Assert.That(() => types.Register<FireSettings>().Register<FireSettings>(), Throws.Nothing);
            Assert.That(() => types.Register<DuplicateA>().Register<DuplicateB>(), Throws.ArgumentException);
            Assert.That(types.TryGetMembers(duplicateKey, out var first), Is.True);
            Assert.That(first, Is.SameAs(NumosState.StateMembers<DuplicateA>()));
            Assert.That(alternate.TryGetMembers(duplicateKey, out var second), Is.True);
            Assert.That(second, Is.SameAs(NumosState.StateMembers<DuplicateB>()));
        });
    }

    private static AtmosWorldReplayArchive RecordReactionWorld(out float fuelLeft)
    {
        var config = new AtmosConfig { GasRegistry = [Air, Fuel] }.WithTransport(0, 0.02f).WithTransport(1, 0.05f);
        config.SolverConfigurations.Add(Reactions(1f));

        using var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        var simulation = world.CreateSimulation(1, 1, 1);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        simulation.AddGasToVoxel(chunk, 0, 1, 10f, 300f);
        world.Tick();

        var changed = new AtmosConfig(world.Config);
        changed.SolverConfigurations.Clear();
        changed.SolverConfigurations.Add(Reactions(3f));
        world.SetAtmosConfig(changed);
        world.Tick();
        world.Tick();

        fuelLeft = simulation.GetVoxelGasMixture(chunk, 0).GetMoles(1);
        return timeline.CaptureReplay();
    }

    private static AtmosWorldReplayArchive RecordWorld(params IAtmosSolverConfiguration[] configurations)
    {
        var config = new AtmosConfig { GasRegistry = [Air, Fuel] }.WithTransport(0, 0.02f).WithTransport(1, 0.05f);
        config.SolverConfigurations.AddRange(configurations);

        using var world = new AtmosWorld(config);
        world.CreateSimulation(1, 1, 1);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        world.Tick();
        return timeline.CaptureReplay();
    }

    // Fuel burns into air at room temperature, faster as the config's scale grows.
    internal static GasReactionConfig Reactions(float scale)
    {
        var linear = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [Fuel] = 1f },
            new Dictionary<GasProperties, float> { [Air] = 1f },
            10f,
            200f,
            400f,
            0.5f * scale,
            1f * scale,
            false,
            false,
            new HashSet<LinearGasReaction.LinearSpeedFactor>());

        return new GasReactionConfig([linear]);
    }

    private static AtmosWorldReplayArchive RoundTrip(AtmosWorldReplayArchive archive, NumosReplayReadOptions? options = null)
    {
        return NumosWorldReplaySerializer.Deserialize(new MemoryStream(Serialize(archive)), options).Replay;
    }

    private static byte[] Serialize(AtmosWorldReplayArchive archive)
    {
        var metadata = new NumosReplayMetadata("Solver configs", DateTimeOffset.UnixEpoch, "tests", "1", "1");
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, new NumosWorldReplayDocument(metadata, archive));
        return stream.ToArray();
    }

    private static byte[] Replace(byte[] bytes, byte[] from, byte[] to, int occurrence)
    {
        byte[] result = bytes.ToArray();
        int seen = 0;
        for (int index = 0; index <= result.Length - from.Length; index++)
        {
            if (!result.AsSpan(index, from.Length).SequenceEqual(from) || ++seen != occurrence)
                continue;

            to.CopyTo(result, index);
            return result;
        }

        throw new InvalidOperationException("Pattern not found.");
    }

    public enum Mode
    {
        Flame,
        Smoulder,
    }

    public sealed partial record RegistrySettings : IAtmosSolverConfiguration
    {
        [NumosSerialize(Codec = typeof(RegistryCodec))]
        public int Rate { get; init; }

        public string Key => "tests/registry-settings";

        // A generated snapshot can also run the codec. This test exercises only archive reads.
        public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gasRegistry) => this;
    }

    public readonly struct RegistryCodec : IStateCodec<int>
    {
        public static void Write<TSink>(ref TSink sink, int value) where TSink : struct, IStateSink => sink.WriteInt32(value);

        public static bool StateEquals(int left, int right) => left == right;

        public static int Compare(int left, int right) => left.CompareTo(right);

        public static int Read(ref StateReader reader, IGasRegistry? gases)
        {
            // Both keys have conflicting defaults. Only the host registries can resolve them.
            Assert.That(reader.SolverConfigurations?.Contains("tests/duplicate"), Is.True);
            Assert.That(reader.GasComponents?.Contains(GasComponentTests.ClaimedA.SharedKey), Is.True);
            return reader.ReadInt32();
        }
    }

    public sealed partial class FireSettings(float ignitionTemperature, Mode mode, IEnumerable<string> fuels)
        : IAtmosSolverConfiguration
    {
        [NumosSerialize]
        public float IgnitionTemperature { get; } = ignitionTemperature;
        [NumosSerialize]
        public Mode Mode { get; } = mode;
        [NumosSerialize]
        public IReadOnlySet<string> Fuels { get; } = fuels.ToHashSet();
        public string Key => "tests/fire";
    }

    // Two assemblies claiming one key, simulated in one: neither wins until a registry picks one.
    public sealed partial record DuplicateA([property: NumosSerialize] float Rate) : IAtmosSolverConfiguration
    {
        public string Key => "tests/duplicate";
    }

    public sealed partial record DuplicateB([property: NumosSerialize] float Rate) : IAtmosSolverConfiguration
    {
        public string Key => "tests/duplicate";
    }

    public sealed partial class Defaulted : IAtmosSolverConfiguration
    {
        public const string ConfigurationKey = "tests/defaulted";

        [NumosSerialize]
        public float Rate { get; init; } = 3f;

        public string Key => ConfigurationKey;
    }

    private sealed class HandWritten : IAtmosSolverConfiguration
    {
        public string Key => "tests/hand-written";

        public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gasRegistry) => this;

        public bool SemanticallyEquals(IAtmosSolverConfiguration other) => other is HandWritten;

        public ulong ComputeStateHash() => 1;
    }
}
