using Numos.API;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class ReactionActionTests
{
    [Test]
    public void RemoveRejectsAReactionThatMovedIntoTheSamePosition()
    {
        var first = new ReactionDefinition { Inputs = [new ReactionGasAmount(0, 1f)] };
        var second = first with { EnergyBalance = 10f };
        var pending = new ReactionAction.Remove(0, first, (1, 1));

        Assert.Multiple(() =>
        {
            Assert.That(pending.IsCurrent([first, second], []), Is.True);
            Assert.That(pending.IsCurrent([second], []), Is.False);
            Assert.That(pending.IsCurrent([], []), Is.False);
        });
    }

    [Test]
    public void NeitherMixtureActionFollowsAReusedSlot()
    {
        var id = new GasMixtureId(0, 1);
        var clear = new ReactionAction.Clear(id);
        var release = new ReactionAction.Release(id);
        var mixture = new WorkbenchMixtureFrame(id, 1f, 300f, 0f, 1f, []);
        var replacement = mixture with { Id = new GasMixtureId(0, 2) };
        var empty = mixture with { TotalMoles = 0f };

        Assert.Multiple(() =>
        {
            Assert.That(clear.IsCurrent([], [mixture]), Is.True);
            Assert.That(clear.IsCurrent([], [empty]), Is.False);
            Assert.That(release.IsCurrent([], [empty]), Is.True);
            Assert.That(clear.IsCurrent([], [replacement]), Is.False);
            Assert.That(release.IsCurrent([], [replacement]), Is.False);
            Assert.That(release.IsCurrent([], []), Is.False);
        });
    }
}
