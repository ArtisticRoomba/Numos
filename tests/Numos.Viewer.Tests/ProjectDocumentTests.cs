using Numos.CoreSim.Datatypes.Primitives;
using Numos.Viewer.Workspace;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class ProjectDocumentTests
{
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
