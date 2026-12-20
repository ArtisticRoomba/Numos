using System.Diagnostics;
using NativeFileDialogs.Net;

namespace Numos.Viewer.Ui;

/// <summary>
///     Opens the native file dialogs through <see cref="Nfd" />. On Linux, when <see cref="Nfd" /> throws an
///     <see cref="NfdException" /> (for example, no xdg-desktop-portal is running), it runs <c>kdialog</c>, then
///     <c>zenity</c>, whichever it finds first on <c>PATH</c>. When it finds neither, it rethrows the original
///     exception. A cancelled dialog never starts the fallback. Windows and macOS use <see cref="Nfd" /> only.
/// </summary>
/// <remarks>
///     Every method blocks the calling thread until the user closes the dialog, as <see cref="Nfd" /> does.
/// </remarks>
internal static class FileDialogs
{
    public static NfdStatus OpenFile(out string? path, string filterName, string extension, string? initialDirectory)
    {
        try
        {
            return Nfd.OpenDialog(out path, new Dictionary<string, string> { [filterName] = extension }, initialDirectory);
        }
        catch (NfdException) when (OperatingSystem.IsLinux())
        {
            if (!LinuxDialogFallback.TryRun(
                    LinuxDialogMode.Open,
                    initialDirectory,
                    filterName,
                    extension,
                    string.Empty,
                    out path,
                    out var status))
                throw;

            return status;
        }
    }

    public static NfdStatus SaveFile(
        out string? path,
        string filterName,
        string extension,
        string? initialDirectory,
        string suggestedName)
    {
        try
        {
            return Nfd.SaveDialog(
                out path,
                new Dictionary<string, string> { [filterName] = extension },
                suggestedName,
                initialDirectory);
        }
        catch (NfdException) when (OperatingSystem.IsLinux())
        {
            if (!LinuxDialogFallback.TryRun(
                    LinuxDialogMode.Save,
                    initialDirectory,
                    filterName,
                    extension,
                    suggestedName,
                    out path,
                    out var status))
                throw;

            return status;
        }
    }

    public static NfdStatus PickFolder(out string? path, string? initialDirectory)
    {
        try
        {
            return Nfd.PickFolder(out path, initialDirectory);
        }
        catch (NfdException) when (OperatingSystem.IsLinux())
        {
            if (!LinuxDialogFallback.TryRun(
                    LinuxDialogMode.Folder,
                    initialDirectory,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    out path,
                    out var status))
                throw;

            return status;
        }
    }
}

internal enum LinuxDialogTool
{
    KDialog,
    Zenity,
}

internal enum LinuxDialogMode
{
    Open,
    Save,
    Folder,
}

/// <summary>
///     Runs <c>kdialog</c> or <c>zenity</c> as a child process when the portal dialog fails.
/// </summary>
internal static class LinuxDialogFallback
{
    private static readonly (LinuxDialogTool Tool, string Executable)[] Tools =
    [
        (LinuxDialogTool.KDialog, "kdialog"),
        (LinuxDialogTool.Zenity, "zenity"),
    ];

    /// <summary>
    ///     Runs the first tool found on <c>PATH</c>.
    /// </summary>
    /// <returns><see langword="false" /> when neither tool is on <c>PATH</c>.</returns>
    /// <exception cref="InvalidOperationException">The tool exited with a code other than 0 (chosen) or 1 (cancelled).
    /// The message carries the tool's stderr.</exception>
    public static bool TryRun(
        LinuxDialogMode mode,
        string? initialDirectory,
        string filterName,
        string extension,
        string suggestedName,
        out string? path,
        out NfdStatus status)
    {
        foreach (var (tool, executable) in Tools)
        {
            string? fullPath = FindOnPath(executable);
            if (fullPath == null)
                continue;

            var arguments = BuildArguments(tool, mode, initialDirectory, filterName, extension, suggestedName);
            status = Run(fullPath, arguments, out path);
            return true;
        }

        path = null;
        status = NfdStatus.Cancelled;
        return false;
    }

    /// <summary>
    ///     Builds the command-line arguments for <paramref name="tool" />. A null <paramref name="initialDirectory" />
    ///     starts the dialog in the user's home folder. <paramref name="filterName" /> and
    ///     <paramref name="extension" /> (without the dot) are unused in <see cref="LinuxDialogMode.Folder" />, and
    ///     <paramref name="suggestedName" /> is used only in <see cref="LinuxDialogMode.Save" />.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        LinuxDialogTool tool,
        LinuxDialogMode mode,
        string? initialDirectory,
        string filterName,
        string extension,
        string suggestedName)
    {
        string directory = initialDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string directoryWithSlash = Path.TrimEndingDirectorySeparator(directory) + "/";
        string savePath = Path.Combine(directory, suggestedName);
        string patterns = string.Join(' ', extension.Split(',').Select(static value => $"*.{value}"));

        return (tool, mode) switch
        {
            (LinuxDialogTool.KDialog, LinuxDialogMode.Open) =>
                ["--getopenfilename", directory, $"{patterns}|{filterName}"],
            (LinuxDialogTool.KDialog, LinuxDialogMode.Save) =>
                ["--getsavefilename", savePath, $"{patterns}|{filterName}"],
            (LinuxDialogTool.KDialog, LinuxDialogMode.Folder) => ["--getexistingdirectory", directory],
            (LinuxDialogTool.Zenity, LinuxDialogMode.Open) =>
                ["--file-selection", $"--filename={directoryWithSlash}", $"--file-filter={filterName} | {patterns}"],
            // zenity 3 asks before it overwrites a file only with --confirm-overwrite. zenity 4 accepts the flag
            // and ignores it, because its save dialog always asks.
            (LinuxDialogTool.Zenity, LinuxDialogMode.Save) =>
            [
                "--file-selection", "--save", "--confirm-overwrite", $"--filename={savePath}",
                $"--file-filter={filterName} | {patterns}",
            ],
            (LinuxDialogTool.Zenity, LinuxDialogMode.Folder) =>
                ["--file-selection", "--directory", $"--filename={directoryWithSlash}"],
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
    }

    private static string? FindOnPath(string executable)
    {
        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVariable))
            return null;

        foreach (string directory in pathVariable.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(directory, executable);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static NfdStatus Run(string executable, IReadOnlyList<string> arguments, out string? path)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {executable}.");

        // Read stderr on another task, or else a tool that fills the stderr pipe blocks while this thread waits on
        // stdout.
        var errorTask = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        string error = errorTask.GetAwaiter().GetResult();

        switch (process.ExitCode)
        {
            case 0:
                path = output.TrimEnd('\r', '\n');
                return NfdStatus.Ok;
            case 1:
                path = null;
                return NfdStatus.Cancelled;
            default:
                throw new InvalidOperationException(
                    $"{Path.GetFileName(executable)} exited with code {process.ExitCode}: {error.Trim()}");
        }
    }
}
