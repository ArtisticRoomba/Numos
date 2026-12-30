using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class MessageFormatTests
{
    [Test]
    public void CopiedMessageIncludesItsTickAndBranch()
    {
        var entry = new WorkbenchLogEntry(1, DateTimeOffset.UnixEpoch, WorkbenchLogLevel.Info,
            "Simulation", "Changed permeability.", Details: null, Tick: 42)
        {
            Branch = "branch-1"
        };

        Assert.That(SimulationViewer.FormatMessage(entry),
            Does.Contain("tick=42").And.Contain("[branch-1] Changed permeability."));
    }
}
