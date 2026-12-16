using System.Text.RegularExpressions;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class ImGuiFormatCallTests
{
    private static readonly Regex FormattingCall = new(
        @"ImGui\.(Text|TextDisabled|TextWrapped|TextColored|SetTooltip|SetItemTooltip|BulletText|LabelText)\(",
        RegexOptions.Compiled);

    [Test]
    public void ViewerSourceDoesNotPassTextAsPrintfFormat()
    {
        string viewerDirectory = Path.Combine(FindRepoRoot(), "src", "Numos.Viewer");
        var offenders = new List<string>();
        foreach (string path in Directory.EnumerateFiles(viewerDirectory, "*.cs", SearchOption.AllDirectories))
        {
            if (path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                continue;

            // TooltipUnformatted escapes '%' before it calls ImGui.SetTooltip, so that file is the one allowed caller.
            bool allowsEscapedTooltip = Path.GetFileName(path) == "ImGuiExtensions.cs";

            string[] lines = File.ReadAllLines(path);
            for (int i = 0; i < lines.Length; i++)
            {
                if (FormattingCall.IsMatch(lines[i]) &&
                    !(allowsEscapedTooltip && lines[i].Contains("ImGui.SetTooltip(text.Replace(\"%\", \"%%\"))")))
                    offenders.Add($"{Path.GetRelativePath(viewerDirectory, path)}:{i + 1}");
            }
        }

        Assert.That(
            offenders,
            Is.Empty,
            "ImGui formats these strings with printf, so a '%' in the text corrupts it. Use ImGui.TextUnformatted or the *Unformatted helpers in ImGuiExtensions: " +
            string.Join(", ", offenders));
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Numos.slnx")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Numos.slnx was not found.");
    }
}