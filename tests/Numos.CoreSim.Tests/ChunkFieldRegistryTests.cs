using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class ChunkFieldRegistryTests
{
    // The registry is process-wide, so every key here is namespaced to this fixture.
    private static string Key(string name)
    {
        return $"{typeof(ChunkFieldRegistryTests).FullName}/{name}";
    }

    [Test]
    public void Register_SameDefinition_ReturnsSameDescriptor()
    {
        ChunkFieldDescriptor<int> first = ChunkFieldRegistry.Register<int>(Key("idempotent"), true);
        ChunkFieldDescriptor<int> second = ChunkFieldRegistry.Register<int>(Key("idempotent"), true);

        Assert.That(second, Is.SameAs(first));
    }

    [Test]
    public void Register_DistinctKeys_GetDistinctSlots()
    {
        ChunkFieldDescriptor<int> left = ChunkFieldRegistry.Register<int>(Key("distinct-left"));
        ChunkFieldDescriptor<int> right = ChunkFieldRegistry.Register<int>(Key("distinct-right"));

        Assert.That(right.Slot, Is.Not.EqualTo(left.Slot));
    }

    [Test]
    public void Register_ConflictingElementType_ThrowsNamingBothDefinitions()
    {
        ChunkFieldRegistry.Register<int>(Key("conflict-type"));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ChunkFieldRegistry.Register<float>(Key("conflict-type")));

        Assert.That(exception!.Message, Does.Contain(typeof(int).FullName).And.Contain(typeof(float).FullName));
    }

    [Test]
    public void Register_ConflictingLength_Throws()
    {
        ChunkFieldRegistry.Register<int>(Key("conflict-length"), false, 4);

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() =>
                ChunkFieldRegistry.Register<int>(Key("conflict-length"), false, 5));

            Assert.Throws<InvalidOperationException>(() =>
                ChunkFieldRegistry.Register<int>(Key("conflict-length")));
        });
    }

    [Test]
    public void Register_ConflictingRollback_Throws()
    {
        ChunkFieldRegistry.Register<int>(Key("conflict-rollback"));

        Assert.Throws<InvalidOperationException>(() =>
            ChunkFieldRegistry.Register<int>(Key("conflict-rollback"), true));
    }

    [Test]
    public void Register_RollbackWithReferences_Throws()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() =>
                ChunkFieldRegistry.Register<string>(Key("rollback-string"), true));

            Assert.Throws<ArgumentException>(() =>
                ChunkFieldRegistry.Register<ReferenceHolder>(Key("rollback-holder"), true));
        });

        // A rejected registration must not claim the key.
        Assert.That(ChunkFieldRegistry.Register<string>(Key("rollback-string")).CaptureForRollback, Is.False);
    }

    [Test]
    public void Register_TransientWithReferences_IsAllowed()
    {
        ChunkFieldDescriptor<string> field = ChunkFieldRegistry.Register<string>(Key("transient-string"));

        Assert.That(field.CaptureForRollback, Is.False);
    }

    [TestCase("")]
    [TestCase("   ")]
    public void Register_BlankKey_Throws(string key)
    {
        Assert.Throws<ArgumentException>(() => ChunkFieldRegistry.Register<int>(key));
    }

    [Test]
    public void Register_NegativeLength_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ChunkFieldRegistry.Register<int>(Key("negative-length"), false, -1));
    }

    [Test]
    public void PublicHandle_FirstPublisherWins()
    {
        ChunkFieldDescriptor<int> field = ChunkFieldRegistry.Register<int>(Key("public-handle"));
        object first = new();
        object second = new();

        Assert.Multiple(() =>
        {
            Assert.That(field.PublicHandle, Is.Null);
            Assert.That(field.GetOrSetPublicHandle(first), Is.SameAs(first));
            Assert.That(field.GetOrSetPublicHandle(second), Is.SameAs(first));
            Assert.That(field.PublicHandle, Is.SameAs(first));
        });
    }

    private readonly record struct ReferenceHolder(object? Value);
}