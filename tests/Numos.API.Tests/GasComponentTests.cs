using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Serialization;

namespace Numos.API.Tests;

/// <summary>
///     A test-assembly gas component through every engine path that copies, compares, saves, or replays a gas
///     registry.
/// </summary>
[TestFixture]
public sealed partial class GasComponentTests
{
    private static readonly GasProperties Air = new() { Name = "Air", MolarHeatCapacityAtConstantVolume = 20.8f };
    private static readonly GasProperties Plasma = new() { Name = "Plasma", MolarHeatCapacityAtConstantVolume = 20f };

    [Test]
    public void Registry_SetsReplacesReadsAndRemovesComponents()
    {
        var registry = new GasRegistry { Air, Plasma };
        registry.SetComponent(1, new Radiation { Absorption = 0.3f, Label = "hot" });
        registry.SetComponent(1, new Opacity { Value = 2f });
        registry.SetComponent(1, new Radiation { Absorption = 0.5f });

        Assert.Multiple(() =>
        {
            Assert.That(registry.TryGetComponent(1, out Radiation radiation), Is.True);
            Assert.That(radiation, Is.EqualTo(new Radiation { Absorption = 0.5f }));
            Assert.That(registry.TryGetComponent(0, out Radiation _), Is.False);
            Assert.That(registry.TryGetComponent(7, out Radiation _), Is.False);
            Assert.That(
                registry.GetComponents(1).Select(static entry => entry.Key),
                Is.EqualTo(new[] { Opacity.Key, Radiation.Key }));

            Assert.That(registry.GetComponents(1)[0].Value, Is.EqualTo(new Opacity { Value = 2f }));
            Assert.That(registry.GetComponents(0), Is.Empty);
            Assert.That(() => registry.SetComponent(2, new Opacity()), Throws.TypeOf<ArgumentOutOfRangeException>());
        });

        Assert.That(registry.RemoveComponent<Opacity>(1), Is.True);
        Assert.That(registry.RemoveComponent<Opacity>(1), Is.False);
        Assert.That(registry.GetComponents(1).Select(static entry => entry.Key), Is.EqualTo(new[] { Radiation.Key }));
    }

    [Test]
    public void Registry_RemovesAComponentByKey()
    {
        var registry = new GasRegistry { Air, Plasma };
        registry.SetComponent(1, new Opacity { Value = 2f });
        registry.SetComponent(1, new Radiation { Absorption = 0.5f });

        Assert.Multiple(() =>
        {
            Assert.That(registry.RemoveComponent(1, Opacity.Key), Is.True);
            Assert.That(registry.RemoveComponent(1, Opacity.Key), Is.False);
            Assert.That(registry.RemoveComponent(0, Radiation.Key), Is.False);
            Assert.That(registry.GetComponents(1).Select(static entry => entry.Key), Is.EqualTo(new[] { Radiation.Key }));
            Assert.That(registry.RemoveComponent(1, Radiation.Key), Is.True);
            Assert.That(registry.GetComponents(1), Is.Empty);
            Assert.That(() => registry.RemoveComponent(2, Radiation.Key), Throws.TypeOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void Registry_ReplaceKeepsComponentsAndRemoveAtShiftsThem()
    {
        var registry = new GasRegistry { Air, Plasma };
        registry.SetComponent(0, new Opacity { Value = 1f });
        registry.SetComponent(1, new Opacity { Value = 2f });

        registry.Replace(1, Plasma with { MolarMass = 0.04f });
        Assert.That(registry.TryGetComponent(1, out Opacity kept) && kept.Value == 2f, Is.True);

        registry.RemoveAt(0);
        registry.Add(Air);
        Assert.Multiple(() =>
        {
            Assert.That(registry.TryGetComponent(0, out Opacity shifted) && shifted.Value == 2f, Is.True);
            Assert.That(registry.GetComponents(1), Is.Empty, "a new gas starts with no components");
        });
    }

    [Test]
    public void CopiesOfARegistry_KeepComponentsAndStayDetached()
    {
        var registry = new GasRegistry { Air, Plasma };
        registry.SetComponent(1, new Radiation { Absorption = 0.3f });
        var copy = new GasRegistry(registry);
        var snapshot = new GasRegistrySnapshot(registry);
        registry.SetComponent(1, new Radiation { Absorption = 0.9f });

        Assert.Multiple(() =>
        {
            Assert.That(copy.TryGetComponent(1, out Radiation copied) && copied.Absorption == 0.3f, Is.True);
            Assert.That(snapshot.TryGetComponent(1, out Radiation captured) && captured.Absorption == 0.3f, Is.True);
            Assert.That(snapshot.GetComponents(0), Is.Empty);
        });
    }

    [Test]
    public void ConfigSnapshot_KeepsComponentsBothWaysAndBuildsColumns()
    {
        AtmosConfig config = CreateConfig(0.3f);
        AtmosConfigSnapshot snapshot = config.CreateSnapshot();
        config.GasRegistry.SetComponent(0, new Radiation { Absorption = 9f });
        var editable = new AtmosConfig(snapshot);

        GasComponentColumn<Radiation> column = snapshot.GetGasComponents<Radiation>();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.GasRegistry.TryGetComponent(1, out Radiation radiation) && radiation.Absorption == 0.3f, Is.True);
            Assert.That(editable.GasRegistry.TryGetComponent(1, out Radiation copied) && copied.Absorption == 0.3f, Is.True);
            Assert.That(column.Count, Is.EqualTo(1));
            Assert.That(column.Has(0), Is.False, "the edit after capture must not reach the snapshot");
            Assert.That(column.TryGet(1, out Radiation read) ? read.Absorption : -1f, Is.EqualTo(0.3f));
            Assert.That(column.TryGet(2, out _), Is.False);
            Assert.That(column.TryGet(-1, out _), Is.False);
            Assert.That(snapshot.GetGasComponents<Opacity>().Count, Is.Zero);
            Assert.That(snapshot.GetGasComponents<Opacity>().TryGet(1, out _), Is.False);
            Assert.That(default(GasComponentColumn<Opacity>).Has(0), Is.False);
            Assert.That(SameState(snapshot, new AtmosConfig(snapshot).CreateSnapshot()), Is.True);
        });
    }

    [Test]
    public void SignedZeroInAComponent_ComparesUnequalLikeTheHash()
    {
        // float.Equals treats 0f and -0f as equal, but their bits (and so their hashes) differ. Equality follows the
        // bits. The snapshot stores components as given, so -0f reaches it as-is.
        AtmosConfigSnapshot positive = CreateConfig(0f).CreateSnapshot();
        AtmosConfigSnapshot negative = CreateConfig(-0f).CreateSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(SameState(positive, negative), Is.False);
            Assert.That(
                NumosState.ComputeHash(new AtmosConfig(positive)),
                Is.Not.EqualTo(NumosState.ComputeHash(new AtmosConfig(negative))));
        });
    }

    [Test]
    public void ComponentOnlyEdit_IsASemanticChangeAndChangesTheHash()
    {
        AtmosConfigSnapshot first = CreateConfig(0.3f).CreateSnapshot();
        AtmosConfigSnapshot same = CreateConfig(0.3f).CreateSnapshot();
        AtmosConfigSnapshot edited = CreateConfig(0.4f).CreateSnapshot();
        var removed = new AtmosConfig(first);
        removed.GasRegistry.RemoveComponent<Radiation>(1);

        Assert.Multiple(() =>
        {
            Assert.That(SameState(first, same), Is.True);
            Assert.That(SameState(first, edited), Is.False);
            Assert.That(SameState(first, removed.CreateSnapshot()), Is.False);
        });

        using var world = new AtmosWorld(new AtmosConfig(first));
        world.CreateSimulation(1, 1, 1);
        AtmosWorldStateHash before = world.ComputeStateHash();
        world.StartRecording();

        Assert.That(world.SetAtmosConfig(new AtmosConfig(first)), Is.False);
        Assert.That(world.SetAtmosConfig(new AtmosConfig(edited)), Is.True);

        AtmosWorldRecording recording = world.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(recording.Operations, Has.Count.EqualTo(1));
            Assert.That(world.ComputeStateHash(), Is.Not.EqualTo(before));
            Assert.That(
                world.Config.GetGasComponents<Radiation>().TryGet(1, out Radiation radiation) ? radiation.Absorption : 0f,
                Is.EqualTo(0.4f));
        });
    }

    [Test]
    public void WorldCheckpointAndRecordedConfigChange_KeepComponents()
    {
        using var world = new AtmosWorld(CreateConfig(0.3f));
        world.CreateSimulation(1, 1, 1);
        AtmosWorldCheckpoint checkpoint = world.CaptureCheckpoint();
        world.StartRecording();
        world.Tick();
        world.SetAtmosConfig(CreateConfig(0.4f));
        world.Tick();
        AtmosWorldRecording recording = world.StopRecording();
        AtmosWorldStateHash head = world.ComputeStateHash();

        world.RestoreCheckpoint(checkpoint);
        Assert.That(world.Config.GasRegistry.TryGetComponent(1, out Radiation restored) ? restored.Absorption : 0f, Is.EqualTo(0.3f));

        world.ReplayTo(checkpoint, recording);
        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.EqualTo(head));
            Assert.That(
                world.Config.GasRegistry.TryGetComponent(1, out Radiation replayed) ? replayed.Absorption : 0f,
                Is.EqualTo(0.4f));
        });
    }

    [Test]
    public void NumosArchive_RoundTripsCheckpointAndRecordedComponents()
    {
        AtmosWorldReplayArchive archive = RecordArchive(
            new Radiation { Absorption = 0.3f, Label = "hot" },
            new Radiation { Absorption = 0.4f });

        AtmosWorldReplayArchive restored = Load(Serialize(archive));

        AtmosConfigSnapshot recorded = restored.Recording.Operations
            .Select(static operation => operation.Operation).OfType<SetAtmosWorldConfigOperation>().Single().Config;

        Assert.Multiple(() =>
        {
            Assert.That(restored.InitialStateHash, Is.EqualTo(archive.InitialStateHash));
            Assert.That(restored.HeadStateHash, Is.EqualTo(archive.HeadStateHash));
            Assert.That(
                restored.InitialCheckpoint.Config.GasRegistry.TryGetComponent(1, out Radiation initial) ? initial : default,
                Is.EqualTo(new Radiation { Absorption = 0.3f, Label = "hot" }));

            Assert.That(recorded.GasRegistry.TryGetComponent(1, out Radiation changed) ? changed.Absorption : 0f, Is.EqualTo(0.4f));
        });
    }

    [Test]
    public void NumosArchive_WithAnUnknownKey_FailsTheLoad()
    {
        byte[] bytes = Serialize(RecordArchive(new Radiation { Absorption = 0.3f }, null));

        // The new key has the same length, so only the key changes. No type claims it.
        byte[] patched = Replace(bytes, "numos-tests/radiation"u8.ToArray(), "numos-tests/radiatioX"u8.ToArray());
        Assert.That(() => Load(patched), Throws.TypeOf<NotSupportedException>().With.Message.Contains("'numos-tests/radiatioX'"));
    }

    [Test]
    public void ConfigState_WithAChangedFingerprint_FailsTheRead()
    {
        byte[] bytes = WriteConfig(CreateConfig(0.3f));
        byte[] fingerprint = BitConverter.GetBytes(NumosState.SchemaFingerprint<Radiation>());
        byte[] other = BitConverter.GetBytes(NumosState.SchemaFingerprint<Radiation>() ^ 1);

        Assert.That(
            () => ReadConfig(Replace(bytes, fingerprint, other)),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("'numos-tests/radiation'").And.Message.Contains("schema"));
    }

    [Test]
    public void ConfigState_WithComponentKeysOutOfOrder_FailsTheRead()
    {
        AtmosConfig config = CreateConfig(0.3f);
        config.GasRegistry.SetComponent(1, new Opacity { Value = 1f });
        byte[] bytes = WriteConfig(config);
        Assert.That(ReadConfig(bytes).GasRegistry.GetComponents(1), Has.Count.EqualTo(2));

        // The second key now sorts before "numos-tests/opacity", so the order check fails before any type lookup.
        byte[] patched = Replace(bytes, "numos-tests/radiation"u8.ToArray(), "numos-tests/aadiation"u8.ToArray());
        Assert.That(() => ReadConfig(patched), Throws.TypeOf<InvalidDataException>().With.Message.Contains("ascending"));
    }

    [Test]
    public void KeyClaimedByTwoTypes_FailsTheLoadUntilTheHostPicksOne()
    {
        var config = new AtmosConfig { GasRegistry = [Air, Plasma] };
        config.GasRegistry.SetComponent(1, new ClaimedA { Rate = 2f });
        using var world = new AtmosWorld(config);
        world.CreateSimulation(1, 1, 1);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        world.Tick();
        var next = new AtmosConfig(world.Config);
        next.GasRegistry.SetComponent(1, new ClaimedA { Rate = 3f });
        world.SetAtmosConfig(next);
        world.Tick();
        AtmosWorldReplayArchive archive = timeline.CaptureReplay();
        byte[] bytes = Serialize(archive);

        Assert.That(
            () => Load(bytes),
            Throws.InvalidOperationException.With.Message.Contains(nameof(ClaimedA)).And.Message.Contains(nameof(ClaimedB)));

        // The checkpoint reader and the recorded config reader receive the host registry only through the read
        // options. The two components below show that each reader received it.
        var options = new NumosReplayReadOptions();
        options.GasComponents.Register<ClaimedA>();
        AtmosWorldReplayArchive restored = Load(bytes, options);
        AtmosConfigSnapshot recorded = restored.Recording.Operations
            .Select(static operation => operation.Operation).OfType<SetAtmosWorldConfigOperation>().Single().Config;

        Assert.Multiple(() =>
        {
            Assert.That(
                restored.InitialCheckpoint.Config.GasRegistry.TryGetComponent(1, out ClaimedA claimed) ? claimed.Rate : 0f,
                Is.EqualTo(2f));

            Assert.That(recorded.GasRegistry.TryGetComponent(1, out ClaimedA changed) ? changed.Rate : 0f, Is.EqualTo(3f));
            Assert.That(restored.HeadStateHash, Is.EqualTo(archive.HeadStateHash));
        });
    }

    [Test]
    public void GetComponents_ReturnsAReadOnlyView()
    {
        var registry = new GasRegistry { Air, Plasma };
        registry.SetComponent(1, new Radiation { Absorption = 0.3f });
        var snapshot = new GasRegistrySnapshot(registry);

        foreach (IGasRegistry gases in new IGasRegistry[] { registry, snapshot })
        {
            foreach (int gasId in new[] { 0, 1 })
            {
                IReadOnlyList<GasComponentEntry> components = gases.GetComponents(gasId);
                Assert.Multiple(() =>
                {
                    Assert.That(components, Is.Not.InstanceOf<GasComponentEntry[]>());
                    Assert.That(((IList<GasComponentEntry>)components).IsReadOnly, Is.True);
                    Assert.That(components, Has.Count.EqualTo(gasId));
                });
            }
        }
    }

    [Test]
    public void ReplayLoad_RejectsNullComponentRegistry()
    {
        byte[] bytes = Serialize(RecordArchive(new Radiation { Absorption = 0.3f }, null));

        Assert.That(
            () => Load(bytes, new NumosReplayReadOptions { GasComponents = null! }),
            Throws.TypeOf<ArgumentNullException>());
    }

    [Test]
    public void Types_KnowGeneratedComponentsAndRejectConflicts()
    {
        var types = new GasComponentTypes();
        var alternate = new GasComponentTypes().Register<ClaimedB>();
        IReadOnlyCollection<string> keys = types.Keys;
        Assert.Multiple(() =>
        {
            Assert.That(keys, Does.Contain(ClaimedA.SharedKey));
            Assert.That(keys, Is.EqualTo(keys.Order(StringComparer.Ordinal)));
            Assert.That(new SolverConfigurationTypes().Keys, Does.Not.Contain(ClaimedA.SharedKey));
            Assert.That(types.Contains(Radiation.Key), Is.True);
            Assert.That(types.Contains(ClaimedA.SharedKey), Is.False);
            Assert.That(() => types.Register<Radiation>().Register<Radiation>(), Throws.Nothing);
            Assert.That(() => types.Register<ClaimedA>().Register<ClaimedB>(), Throws.ArgumentException);
            Assert.That(types.Contains(ClaimedA.SharedKey), Is.True);
            Assert.That(types.TryCreateDefault(ClaimedA.SharedKey, out var first), Is.True);
            Assert.That(first?.Value, Is.TypeOf<ClaimedA>());
            Assert.That(alternate.TryCreateDefault(ClaimedA.SharedKey, out var second), Is.True);
            Assert.That(second?.Value, Is.TypeOf<ClaimedB>());
        });
    }

    [Test]
    public void Types_GiveMembersAndADefaultEntryByKey()
    {
        var types = new GasComponentTypes();
        Assert.Multiple(() =>
        {
            Assert.That(types.TryGetMembers(Radiation.Key, out var members), Is.True);
            Assert.That(members, Is.SameAs(NumosState.StateMembers<Radiation>()));
            Assert.That(types.TryCreateDefault(Radiation.Key, out GasComponentEntry? entry), Is.True);
            Assert.That(entry!.Value, Is.EqualTo(new Radiation()));
            Assert.That(types.TryGetMembers(ClaimedA.SharedKey, out _), Is.False, "two types claim the key");
            Assert.That(types.TryCreateDefault("numos-tests/missing", out _), Is.False);
        });
    }

    [Test]
    public void Entry_With_ChangesOneMemberAndKeepsTheOthers()
    {
        GasComponentEntry entry = GasComponentEntry.Create(new Radiation { Absorption = 0.5f, Label = "kept" });
        AtmosStateMember absorption = entry.Members.Single(static member => member.Name == nameof(Radiation.Absorption));

        GasComponentEntry changed = entry.With(absorption, 0.25f);

        Assert.Multiple(() =>
        {
            Assert.That(changed.Value, Is.EqualTo(new Radiation { Absorption = 0.25f, Label = "kept" }));
            Assert.That(entry.Value, Is.EqualTo(new Radiation { Absorption = 0.5f, Label = "kept" }));
            Assert.That(changed.Key, Is.EqualTo(Radiation.Key));
            Assert.That(
                () => entry.With(NumosState.StateMembers<Opacity>()[0], 1f),
                Throws.ArgumentException.With.Property(nameof(ArgumentException.ParamName)).EqualTo("member"));
        });
    }

    // The config's generated equality, which covers the gas registry with its components.
    private static bool SameState(AtmosConfigSnapshot left, AtmosConfigSnapshot right)
    {
        return NumosState.StateEquals(new AtmosConfig(left), new AtmosConfig(right));
    }

    private static AtmosConfig CreateConfig(float absorption)
    {
        var config = new AtmosConfig { GasRegistry = [Air, Plasma] };
        config.GasRegistry.SetComponent(1, new Radiation { Absorption = absorption });
        return config;
    }

    private static AtmosWorldReplayArchive RecordArchive(Radiation? initial, Radiation? changed)
    {
        var config = new AtmosConfig { GasRegistry = [Air, Plasma] };
        if (initial is { } first)
            config.GasRegistry.SetComponent(1, first);

        using var world = new AtmosWorld(config);
        world.CreateSimulation(1, 1, 1);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        world.Tick();
        if (changed is { } second)
        {
            var next = new AtmosConfig(world.Config);
            next.GasRegistry.SetComponent(1, second);
            world.SetAtmosConfig(next);
            world.Tick();
        }

        return timeline.CaptureReplay();
    }

    private static byte[] Serialize(AtmosWorldReplayArchive archive)
    {
        var metadata = new NumosReplayMetadata("Gas components", DateTimeOffset.UnixEpoch, "tests", "1", "1");
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, new NumosWorldReplayDocument(metadata, archive));
        return stream.ToArray();
    }

    private static AtmosWorldReplayArchive Load(byte[] bytes, NumosReplayReadOptions? options = null)
    {
        return NumosWorldReplaySerializer.Deserialize(new MemoryStream(bytes), options).Replay;
    }

    private static byte[] WriteConfig(AtmosConfig config)
    {
        var sink = new StateBinarySink();
        NumosState.Write(ref sink, config);
        return sink.WrittenSpan.ToArray();
    }

    private static AtmosConfig ReadConfig(byte[] bytes)
    {
        var reader = new StateReader(bytes);
        return NumosState.Read<AtmosConfig>(ref reader);
    }

    private static byte[] Replace(byte[] bytes, byte[] from, byte[] to)
    {
        byte[] result = bytes.ToArray();
        for (int index = 0; index <= result.Length - from.Length; index++)
        {
            if (!result.AsSpan(index, from.Length).SequenceEqual(from))
                continue;

            to.CopyTo(result, index);
            return result;
        }

        throw new InvalidOperationException("Pattern not found.");
    }

    [GasComponent(Key)]
    public partial record struct Radiation
    {
        public const string Key = "numos-tests/radiation";

        [NumosSerialize]
        public float Absorption;
        [NumosSerialize]
        public string? Label;
    }

    [GasComponent(Key)]
    public partial record struct Opacity
    {
        public const string Key = "numos-tests/opacity";

        [NumosSerialize]
        public float Value;
    }

    // These types simulate two assemblies that claim one key. No type wins until a registry selects one.
    [GasComponent(SharedKey)]
    public partial record struct ClaimedA
    {
        public const string SharedKey = "numos-tests/claimed";

        [NumosSerialize]
        public float Rate;
    }

#pragma warning disable NUMOSSTATE049
    [GasComponent(ClaimedA.SharedKey)]
    public partial record struct ClaimedB
    {
        [NumosSerialize]
        public int Count;
    }
#pragma warning restore NUMOSSTATE049
}
