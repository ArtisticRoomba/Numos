using System.Numerics;
using ImGuiNET;
using NativeFileDialogs.Net;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private const string SolverAssemblySource = "Solvers";

    /// <summary>
    ///     Loads the solver assemblies that the Load Solvers dialog names. It is off in a NativeAOT build.
    /// </summary>
    private readonly SolverAssemblyLoader _solverLoader = new();

    private bool _requestSolverAssemblyModal;
    private IReadOnlyList<(string Text, WorkbenchLogLevel Level)>? _solverAssemblyFeedback;
    private bool _solverAssemblyLoadPending;
    private string _solverAssemblyPath = string.Empty;

    /// <summary>
    ///     Writes the reports of the `--solvers` paths that loaded before the window opened to Messages.
    /// </summary>
    internal void LogSolverAssemblies(IReadOnlyList<SolverAssemblyLoadReport> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);
        foreach (var report in reports)
            WriteSolverAssemblyMessages(report.DescribeMessages());
    }

    /// <summary>
    ///     Draws the menu item that opens the Load Solvers dialog. A NativeAOT build shows it disabled, with the reason
    ///     in its tooltip.
    /// </summary>
    private void RenderLoadSolversMenuItem()
    {
        ImGui.BeginDisabled(!_solverLoader.IsSupported || IsPipelineInteractionBlocked);
        if (ImGui.MenuItem($"{Icons.Plug} {Locale.GetString("load-solvers-menu")}"))
            RequestLoadSolvers();

        ImGui.EndDisabled();
        if (!_solverLoader.IsSupported)
            ImGuiExtensions.ItemTooltip(Locale.GetString("load-solvers-unavailable"));
    }

    /// <summary>
    ///     Draws the button that opens the Load Solvers dialog, for the solver pipeline panel.
    /// </summary>
    private void RenderLoadSolversButton()
    {
        ImGui.BeginDisabled(!_solverLoader.IsSupported || IsPipelineInteractionBlocked);
        if (ImGui.Button(Locale.GetString("load-solvers-menu") + "##solver-load-assemblies"))
            RequestLoadSolvers();

        ImGui.EndDisabled();
        if (!_solverLoader.IsSupported)
            ImGuiExtensions.ItemTooltip(Locale.GetString("load-solvers-unavailable"));
    }

    private void RequestLoadSolvers()
    {
        _solverAssemblyFeedback = null;
        _requestSolverAssemblyModal = true;
    }

    private void DrawSolverAssemblyModal()
    {
        string popupId = $"{Locale.GetString("load-solvers-title")}###load-solvers";
        ImGuiExtensions.OpenPopupWhenRequested(popupId, ref _requestSolverAssemblyModal);
        CenterNextReplayModal();
        float width = Math.Min(38f * ImGui.GetFontSize(), ImGui.GetMainViewport().WorkSize.X);
        ImGui.SetNextWindowSize(new Vector2(width, 0f));
        bool open = true;
        using var modal = ImGuiExtensions.BeginPopupModal(popupId, ref open);
        if (!modal.IsVisible)
            return;

        ImGuiExtensions.TextWrappedUnformatted(Locale.GetString("load-solvers-purpose"));
        ImGui.Spacing();
        ImGuiExtensions.StateIcon(ValueState.Warning);
        ImGui.SameLine();
        ImGui.BeginGroup();
        ImGui.PushTextWrapPos(0f);
        ImGuiExtensions.TextColoredUnformatted(ViewerTheme.Caution, Locale.GetString("load-solvers-code-title"));
        ImGui.TextUnformatted(Locale.GetString("load-solvers-code-warning"));
        ImGui.PopTextWrapPos();
        ImGui.EndGroup();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextUnformatted(Locale.GetString("load-solvers-path-label"));
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputText("##solver-assembly-path", ref _solverAssemblyPath, 4096);
        if (ImGui.Button(Locale.GetString("load-solvers-browse-file")))
            PickSolverAssemblyPath(folder: false);

        ImGui.SameLine();
        if (ImGui.Button(Locale.GetString("load-solvers-browse-folder")))
            PickSolverAssemblyPath(folder: true);

        if (_solverAssemblyFeedback is { } feedback)
        {
            ImGui.PushTextWrapPos(0f);
            foreach (var (line, level) in feedback)
            {
                ImGuiExtensions.TextColoredUnformatted(
                    level == WorkbenchLogLevel.Error ? ViewerTheme.Error : ViewerTheme.Running,
                    line);
            }

            ImGui.PopTextWrapPos();
        }

        ImGui.Spacing();
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_solverAssemblyPath) || _solverAssemblyLoadPending || !_solverLoader.IsSupported);

        if (ImGui.Button(Locale.GetString("load-solvers-button"), new Vector2(120f, 0f)))
            StartSolverAssemblyLoad(_solverAssemblyPath);

        ImGui.EndDisabled();
        ImGui.SameLine();
        string dismiss = Locale.GetString(_solverAssemblyLoadPending || _solverAssemblyFeedback != null ? "common-close" : "common-cancel");
        if (ImGui.Button(dismiss + "###solver-assembly-dismiss", new Vector2(120f, 0f)))
            ImGui.CloseCurrentPopup();

        ImGui.SetItemDefaultFocus();
    }

    private void PickSolverAssemblyPath(bool folder)
    {
        string failure = Locale.GetString("load-solvers-picker-error");
        try
        {
            string? initialDirectory = null;
            if (!string.IsNullOrWhiteSpace(_solverAssemblyPath))
            {
                string fullPath = Path.GetFullPath(_solverAssemblyPath);
                initialDirectory = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
            }

            string? path;
            var result = folder
                ? FileDialogs.PickFolder(out path, initialDirectory)
                : FileDialogs.OpenFile(out path, Locale.GetString("load-solvers-filter-name"), "dll", initialDirectory);

            if (result == NfdStatus.Cancelled)
                return;

            if (string.IsNullOrWhiteSpace(path))
            {
                _solverAssemblyFeedback = [(failure, WorkbenchLogLevel.Error)];
                return;
            }

            _solverAssemblyPath = path;
            _solverAssemblyFeedback = null;
        }
        catch (Exception exception)
        {
            _solverAssemblyFeedback = [($"{failure} {exception.Message}", WorkbenchLogLevel.Error)];
        }
    }

    /// <summary>
    ///     Loads on the host thread, so no module initializer runs while a tick reads the catalogs.
    /// </summary>
    private void StartSolverAssemblyLoad(string path)
    {
        var loader = _solverLoader;
        string failureAction = $"Could not load solvers from '{path}'";
        _solverAssemblyLoadPending = true;
        _solverAssemblyFeedback = null;
        Send(
            _ => loader.Load(path),
            result =>
            {
                _document.Tree.InvalidateSolverConfigurations();
                _solverAssemblyLoadPending = false;
                if (result.Exception is { } exception)
                    _solverAssemblyFeedback = [($"{failureAction}: {DescribeFailure(exception)}", WorkbenchLogLevel.Error)];
                else
                {
                    var lines = result.Value!.DescribeMessages();
                    _solverAssemblyFeedback = lines;
                    WriteSolverAssemblyMessages(lines);
                }

                RequestNextFrame();
            },
            failureAction: failureAction);
    }

    private void WriteSolverAssemblyMessages(IReadOnlyList<(string Text, WorkbenchLogLevel Level)> lines)
    {
        foreach (var (line, level) in lines)
            WriteMessage(level, SolverAssemblySource, line);
    }
}
