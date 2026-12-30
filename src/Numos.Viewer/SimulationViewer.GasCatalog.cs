using System.Globalization;
using System.Numerics;
using ImGuiNET;
using NativeFileDialogs.Net;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private string? _importPath;
    private GasCatalog? _importCatalog;
    private (int? BranchId, long Revision) _importContext;
    private bool _requestCatalogImport;
    private bool _catalogImportPending;
    private long? _importedRevision;
    private string? _catalogError;

    private string? PickCatalogPath(bool save)
    {
        try
        {
            string filter = Locale.GetString("catalog-yaml");
            string? path;
            var status = save
                ? FileDialogs.SaveFile(out path, filter, "yaml,yml", null, "gases.yaml")
                : FileDialogs.OpenFile(out path, filter, "yaml,yml", null);
            if (status == NfdStatus.Cancelled)
                return null;
            if (status != NfdStatus.Ok || string.IsNullOrWhiteSpace(path))
                throw new IOException(Locale.GetString("catalog-path-error"));
            return path;
        }
        catch (Exception exception)
        {
            if (_createProjectModalOpen)
                _createProjectError = DescribeFailure(exception);
            else
                ShowCatalogFailure(Locale.GetString(save ? "catalog-export-picker-failed" : "catalog-import-picker-failed"), exception);
            return null;
        }
    }

    private void ShowCatalogFailure(string action, Exception exception)
    {
        WriteException(action, exception);
        ShowMessagesPanel();
    }

    private void ExportCatalog()
    {
        if (_frame.Config is not { } config || PickCatalogPath(true) is not { } path)
            return;
        try
        {
            bool overwrite = File.Exists(path);
            GasCatalogYaml.Save(path, GasCatalog.FromConfig(config), overwrite);
            WriteMessage(WorkbenchLogLevel.Info, Locale.GetString("catalog-source"),
                Locale.GetString("catalog-exported", ("path", path)));
        }
        catch (Exception exception)
        {
            ShowCatalogFailure(Locale.GetString("catalog-export-failed", ("path", path)), exception);
        }
    }

    private void PickCatalogImport()
    {
        if (PickCatalogPath(false) is not { } path)
            return;
        _importPath = path;
        _importContext = ReactionContext;
        _catalogError = null;
        _importedRevision = null;
        _requestCatalogImport = true;
        try
        {
            _importCatalog = GasCatalogYaml.Load(path);
        }
        catch (Exception exception)
        {
            _importCatalog = null;
            _catalogError = DescribeFailure(exception);
            WriteException(Locale.GetString("catalog-import-failed", ("path", path)), exception);
        }
    }

    private void DrawCatalogImportModal()
    {
        if (_importPath is not { } path)
            return;

        string title = Locale.GetString("catalog-replace");
        ImGuiExtensions.OpenPopupWhenRequested(title, ref _requestCatalogImport);
        ImGui.SetNextWindowSize(new Vector2(480, 0), ImGuiCond.Always);
        bool open = true;
        bool pending = _catalogImportPending || _importedRevision.HasValue;
        using var modal = pending
            ? ImGuiExtensions.BeginPopupModal(title)
            : ImGuiExtensions.BeginPopupModal(title, ref open);
        if (!open)
        {
            _importPath = null;
            _importCatalog = null;
        }
        if (!modal.IsVisible)
            return;
        if ((_importedRevision is { } revision && _frame.DefinitionRevision >= revision) ||
            (!pending && ImGui.IsKeyPressed(ImGuiKey.Escape, false)))
        {
            _importPath = null;
            _importCatalog = null;
            ImGui.CloseCurrentPopup();
            return;
        }

        if (_importCatalog is not { } catalog)
        {
            ImGuiExtensions.Feedback(_catalogError, true);
            if (ImGui.Button(Locale.GetString("common-cancel")))
            {
                _importPath = null;
                ImGui.CloseCurrentPopup();
            }
            return;
        }

        ImGuiExtensions.TextColoredUnformatted(ViewerTheme.Caution, Locale.GetString("catalog-warning"));
        ImGuiExtensions.TextWrappedUnformatted(path);
        ImGui.Spacing();
        using (var table = ImGuiExtensions.BeginTable("catalog-comparison", 3, ImGuiExtensions.ReadoutTableFlags))
        {
            if (table.IsVisible)
            {
                ImGui.TableSetupColumn(Locale.GetString("source"), ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn(Locale.GetString("tree-kind-gases"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn(Locale.GetString("tree-kind-reactions"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableHeadersRow();
                DrawCatalogRow(Locale.GetString("catalog-current"), Gases.Count, _frame.Reactions.Count);
                DrawCatalogRow(Locale.GetString("catalog-yaml"), catalog.Gases.Count, catalog.Reactions.Count);
            }
        }
        ImGui.Spacing();
        bool stale = _importContext != ReactionContext;
        ImGuiExtensions.Feedback(stale && !pending ? Locale.GetString("catalog-changed") : _catalogError, true);

        ImGui.BeginDisabled(IsEditingBlocked || stale || pending);
        if (ImGui.Button(Locale.GetString("catalog-replace-button")))
        {
            var context = _importContext;
            var document = _document;
            _catalogImportPending = true;
            Send(session =>
            {
                RequireReactionContext(session, context);
                session.ReplaceGasCatalog(catalog, path);
                return session.DefinitionRevision;
            }, result =>
            {
                _catalogImportPending = false;
                if (result.Exception is { } exception)
                    _catalogError = exception is ReactionChangedException
                        ? Locale.GetString("catalog-changed")
                        : DescribeFailure(exception);
                else if (ReferenceEquals(document, _document))
                {
                    document.ResetCatalogDrafts();
                    _injectionGasId = 0;
                    if (_mixtureField == MixtureField.Concentration)
                        _mixtureField = MixtureField.PrimaryGas;
                    _mixtureFieldGas = 0;
                    _importedRevision = result.Value;
                }
            }, failureAction: Locale.GetString("catalog-import-failed", ("path", path)));
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(_catalogImportPending || _importedRevision.HasValue);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        if (ImGui.Button(Locale.GetString("common-cancel")))
        {
            _importPath = null;
            _importCatalog = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
    }

    private static void DrawCatalogRow(string source, int gases, int reactions)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextUnformatted(source);
        ImGui.TableSetColumnIndex(1);
        ImGuiExtensions.TextRightAligned(gases.ToString(CultureInfo.InvariantCulture));
        ImGui.TableSetColumnIndex(2);
        ImGuiExtensions.TextRightAligned(reactions.ToString(CultureInfo.InvariantCulture));
    }
}
