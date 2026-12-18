using Numos.Viewer.Workspace;

namespace Numos.Viewer.Tests;

/// <summary>
///     Checks the locale keys that tables hold instead of passing to <see cref="Locale.GetString(string)" /> as
///     literals, which <see cref="LocaleKeyTests" /> cannot see.
/// </summary>
[TestFixture]
public sealed class WorkspaceLocaleKeyTests
{
    private static IEnumerable<string> TableKeys()
    {
        foreach (var info in TreeNodeKinds.Info.Values)
            yield return info.LabelKey;

        foreach (var pane in WorkspacePanels.All)
            yield return pane.TitleKey;

        foreach (string key in MixtureDraft.ValidationKeys)
            yield return key;

        foreach (string key in ReactionDraft.ValidationKeys)
            yield return key;
    }

    [Test]
    public void TreeKindAndPaneKeys_ExistInEnglish()
    {
        var failures = new List<string>();
        HashSet<string> ids = LocaleFiles.ReadMessageIds("en");
        foreach (string key in TableKeys().Distinct())
        {
            if (!ids.Contains(key))
                failures.Add(key);
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }
}