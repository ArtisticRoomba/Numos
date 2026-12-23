using Numos.CoreSim.State;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class GasRegistryTests
{
    private static GasRegistry Create()
    {
        var registry = new GasRegistry();
        registry.Add(new GasProperties { Name = "Oxygen", MolarHeatCapacityAtConstantVolume = 20.8f });
        registry.Add(new GasProperties { Name = "Nitrogen", MolarHeatCapacityAtConstantVolume = 20.8f });
        return registry;
    }

    [Test]
    public void TryGetGasIndex_FindsWhatGasIdToIndexFindsOnBothRegistries()
    {
        GasRegistry registry = Create();
        IGasRegistry[] registries = [registry, new GasRegistrySnapshot(registry)];
        Assert.Multiple(() =>
        {
            foreach (IGasRegistry gases in registries)
            {
                Assert.That(gases.TryGetGasIndex("Nitrogen", out int nitrogen), Is.True);
                Assert.That(nitrogen, Is.EqualTo(gases.GasIdToIndex("Nitrogen")));
            }
        });
    }

    [Test]
    public void TryGetGasIndex_ReturnsFalseForAnUnknownName()
    {
        GasRegistry registry = Create();
        IGasRegistry[] registries = [registry, new GasRegistrySnapshot(registry)];
        Assert.Multiple(() =>
        {
            foreach (IGasRegistry gases in registries)
            {
                // Names compare ordinally, so a different case is a different gas.
                Assert.That(gases.TryGetGasIndex("oxygen", out int index), Is.False);
                Assert.That(index, Is.EqualTo(-1));
                Assert.That(gases.TryGetGasIndex("Plasma", out _), Is.False);
                Assert.That(() => gases.GasIdToIndex("Plasma"),
                    Throws.TypeOf<KeyNotFoundException>().With.Message.EqualTo("No gas registered with id 'Plasma'."));
            }
        });
    }

    [Test]
    public void Lookups_RejectNullNames()
    {
        GasRegistry registry = Create();
        IGasRegistry[] registries = [registry, new GasRegistrySnapshot(registry)];
        Assert.Multiple(() =>
        {
            foreach (IGasRegistry gases in registries)
            {
                Assert.That(() => gases.GasIdToIndex(null!), Throws.ArgumentNullException);
                Assert.That(() => gases.TryGetGasIndex(null!, out _),
                    Throws.ArgumentNullException.With.Property(nameof(ArgumentNullException.ParamName)).EqualTo("gasName"));
            }
        });
    }

    [Test]
    public void Snapshot_ReportsDuplicateNamesInFirstOccurrenceOrder()
    {
        GasRegistry registry = Create();
        var snapshot = new GasRegistrySnapshot(new RegistrySequence(registry[1], registry[0], registry[0], registry[1]));
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.GasIdToIndex("Oxygen"), Is.EqualTo(2));
            Assert.That(snapshot.GasIdToIndex("Nitrogen"), Is.EqualTo(3));
            Assert.That(snapshot.ValidateGasRegistry,
                Throws.InvalidOperationException.With.Message.EqualTo("Duplicate gas names found: Nitrogen, Oxygen"));
        });
    }

    [Test]
    public void Snapshot_KeepsNameLookupAfterTheSourceChanges()
    {
        GasRegistry registry = Create();
        var snapshot = new GasRegistrySnapshot(registry);
        registry.RemoveAt(0);
        registry.Replace(0, new GasProperties { Name = "Plasma" });
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.GasIdToIndex("Oxygen"), Is.Zero);
            Assert.That(snapshot.GasIdToIndex("Nitrogen"), Is.EqualTo(1));
            Assert.That(snapshot.TryGetGasIndex("Plasma", out _), Is.False);
            Assert.That(registry.GasIdToIndex("Plasma"), Is.Zero);
        });
    }

    [Test]
    public void TryGetGasIndex_FollowsARemoval()
    {
        GasRegistry registry = Create();
        registry.RemoveAt(0);
        Assert.Multiple(() =>
        {
            Assert.That(registry.TryGetGasIndex("Oxygen", out _), Is.False);
            Assert.That(registry.TryGetGasIndex("Nitrogen", out int nitrogen), Is.True);
            Assert.That(nitrogen, Is.Zero);
        });
    }

    private sealed class RegistrySequence(params GasProperties[] gases) : IGasRegistry
    {
        public int Count => gases.Length;
        public GasProperties this[int index] => gases[index];
        public int GasIdToIndex(string gasId) => throw new NotSupportedException();
        public bool TryGetGasIndex(string gasName, out int gasIndex) => throw new NotSupportedException();
        public void ValidateGasRegistry() => throw new NotSupportedException();
        public bool TryGetComponent<T>(int gasId, out T component) where T : struct, IGasComponent<T>
            => throw new NotSupportedException();
        public IReadOnlyList<GasComponentEntry> GetComponents(int gasId) => [];
        public IEnumerator<GasProperties> GetEnumerator() => ((IEnumerable<GasProperties>)gases).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
