using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class FileDialogsTests
{
    private const string Directory = "/tmp/replays";

    private static IReadOnlyList<string> Build(
        LinuxDialogTool tool,
        LinuxDialogMode mode,
        string? initialDirectory = Directory)
    {
        return LinuxDialogFallback.BuildArguments(tool, mode, initialDirectory, "Numos replay", "numos", "run.numos");
    }

    [Test]
    public void YamlFiltersIncludeBothExtensions()
    {
        foreach (var tool in new[] { LinuxDialogTool.KDialog, LinuxDialogTool.Zenity })
        foreach (var mode in new[] { LinuxDialogMode.Open, LinuxDialogMode.Save })
        {
            var arguments = LinuxDialogFallback.BuildArguments(tool, mode, Directory, "YAML", "yaml,yml", "gases.yaml");
            Assert.That(arguments.Last(), Does.Contain("*.yaml *.yml"));
        }
    }

    [Test]
    public void KDialog_Open()
    {
        Assert.That(
            Build(LinuxDialogTool.KDialog, LinuxDialogMode.Open),
            Is.EqualTo(new[] { "--getopenfilename", Directory, "*.numos|Numos replay" }));
    }

    [Test]
    public void KDialog_Save_StartsAtSuggestedName()
    {
        Assert.That(
            Build(LinuxDialogTool.KDialog, LinuxDialogMode.Save),
            Is.EqualTo(new[] { "--getsavefilename", Path.Combine(Directory, "run.numos"), "*.numos|Numos replay" }));
    }

    [Test]
    public void KDialog_Folder()
    {
        Assert.That(
            Build(LinuxDialogTool.KDialog, LinuxDialogMode.Folder),
            Is.EqualTo(new[] { "--getexistingdirectory", Directory }));
    }

    [Test]
    public void Zenity_Open()
    {
        Assert.That(
            Build(LinuxDialogTool.Zenity, LinuxDialogMode.Open),
            Is.EqualTo(new[] { "--file-selection", "--filename=" + Directory + "/", "--file-filter=Numos replay | *.numos" }));
    }

    [Test]
    public void Zenity_Save()
    {
        Assert.That(
            Build(LinuxDialogTool.Zenity, LinuxDialogMode.Save),
            Is.EqualTo(
                new[]
                {
                    "--file-selection", "--save", "--confirm-overwrite", "--filename=" + Path.Combine(Directory, "run.numos"),
                    "--file-filter=Numos replay | *.numos"
                }));
    }

    [Test]
    public void Zenity_Folder()
    {
        Assert.That(
            Build(LinuxDialogTool.Zenity, LinuxDialogMode.Folder),
            Is.EqualTo(new[] { "--file-selection", "--directory", "--filename=" + Directory + "/" }));
    }

    [Test]
    public void Zenity_DirectoryWithTrailingSlash_GetsOneSlash()
    {
        Assert.That(
            Build(LinuxDialogTool.Zenity, LinuxDialogMode.Folder, Directory + "/"),
            Is.EqualTo(new[] { "--file-selection", "--directory", "--filename=" + Directory + "/" }));
    }

    [Test]
    public void NullInitialDirectory_StartsInHome()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string homeWithSlash = Path.TrimEndingDirectorySeparator(home) + "/";

        Assert.Multiple(() =>
        {
            Assert.That(Build(LinuxDialogTool.KDialog, LinuxDialogMode.Open, null)[1], Is.EqualTo(home));
            Assert.That(
                Build(LinuxDialogTool.KDialog, LinuxDialogMode.Save, null)[1],
                Is.EqualTo(Path.Combine(home, "run.numos")));

            Assert.That(Build(LinuxDialogTool.KDialog, LinuxDialogMode.Folder, null)[1], Is.EqualTo(home));
            Assert.That(
                Build(LinuxDialogTool.Zenity, LinuxDialogMode.Open, null)[1],
                Is.EqualTo("--filename=" + homeWithSlash));

            Assert.That(
                Build(LinuxDialogTool.Zenity, LinuxDialogMode.Save, null)[3],
                Is.EqualTo("--filename=" + Path.Combine(home, "run.numos")));

            Assert.That(
                Build(LinuxDialogTool.Zenity, LinuxDialogMode.Folder, null)[2],
                Is.EqualTo("--filename=" + homeWithSlash));
        });
    }
}
