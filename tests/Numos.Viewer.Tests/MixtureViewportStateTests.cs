using Numos.API;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class MixtureViewportStateTests
{
    private static WorkbenchMixtureFrame Mixture(int slot) =>
        new(new GasMixtureId(slot, 1), 1f, 300f, 0f, 0f, []);

    [Test]
    public void SelectionFollowsLiveSlotsAcrossSparsePages()
    {
        WorkbenchMixtureFrame[] mixtures = [Mixture(14), Mixture(512), Mixture(600)];
        var view = new MixtureViewportState { Detailed = true };
        Assert.That(view.Sync(mixtures, mixtures[1].Id, 256, 3), Is.EqualTo(1));
        Assert.That(view.Page, Is.EqualTo(2));
        Assert.That(view.Sync(mixtures, mixtures[0].Id, 256, 3), Is.Zero);
        Assert.That(view.Page, Is.Zero);
        Assert.That(view.Detailed, Is.True);
        Assert.That(MixtureViewportState.LowerBound(mixtures, 256), Is.EqualTo(1));
        Assert.That(MixtureViewportState.LowerBound(mixtures, 768), Is.EqualTo(3));
    }

    [Test]
    public void AReusedSlotDoesNotSelectTheReplacement()
    {
        var view = new MixtureViewportState();
        Assert.That(view.Sync([Mixture(256)], new GasMixtureId(256, 2), 256, 2), Is.EqualTo(-1));
        Assert.That(view.Page, Is.Zero);
    }

    [Test]
    public void EmptyPagesRemainVisibleUntilASeekRemovesThem()
    {
        var view = new MixtureViewportState { Page = 2, Detailed = true };
        Assert.That(view.Sync([], null, 256, 3), Is.EqualTo(-1));
        Assert.That(view.Page, Is.EqualTo(2));
        Assert.That(view.Detailed, Is.False);
        view.Sync([], null, 256, 0);
        Assert.That(view.Page, Is.Zero);
    }

    [TestCase(-1, 0, -1)]
    [TestCase(0, 0, 0)]
    [TestCase(10, 0, 1)]
    [TestCase(0, 10, 16)]
    [TestCase(159, 159, 255)]
    [TestCase(160, 159, -1)]
    [TestCase(159, 160, -1)]
    public void GridUsesRowMajorSlotOrder(int x, int y, int expected)
    {
        Assert.That(MixtureViewportState.HitCell(x, y, 10f, 16, 256), Is.EqualTo(expected));
    }
}
