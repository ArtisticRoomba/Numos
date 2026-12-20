using Numos.CoreSim.Datatypes.Primitives;
using Numos.Viewer.Workspace;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class ProjectDocumentTests
{
    [Test]
    public void ResetCatalogDrafts_DropsGasEditsAndSelection()
    {
        using var document = new ProjectDocument();
        document.Selection.Select(TreeNodeId.ForGas(3), document.Tree);
        document.Gas.TextDrafts.Add("3/component/member", "unfinished");
        document.Mixture.GasId = 3;
        document.Mixture.FillReactionId = 2;
        document.NewReaction.Inputs[0].GasId = 3;
        document.ConfigTextDrafts.Add("other/member", "preserve");

        document.ResetCatalogDrafts();

        Assert.Multiple(() =>
        {
            Assert.That(document.Selection.Current, Is.EqualTo(TreeNodeId.Gases));
            Assert.That(document.Gas.TextDrafts, Is.Empty);
            Assert.That(document.Mixture.GasId, Is.Zero);
            Assert.That(document.Mixture.FillReactionId, Is.Zero);
            Assert.That(document.NewReaction.Inputs[0].GasId, Is.Zero);
            Assert.That(document.ConfigTextDrafts["other/member"], Is.EqualTo("preserve"));
        });
    }

    [Test]
    public void Displacement_FollowsPushGasOutAndStartsAsDelete()
    {
        using var document = new ProjectDocument();
        var initial = document.Displacement;
        document.PushGasOut = true;

        Assert.Multiple(() =>
        {
            Assert.That(initial, Is.EqualTo(GasDisplacement.Delete));
            Assert.That(document.Displacement, Is.EqualTo(GasDisplacement.Displace));
        });
    }
}
