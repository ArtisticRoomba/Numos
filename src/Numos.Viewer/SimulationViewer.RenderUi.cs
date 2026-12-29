using System.Globalization;
using System.Numerics;
using ImGuiNET;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.SimDrawer;
using Numos.Viewer.Rendering;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;
using Raylib_cs;
using rlImGui_cs;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private const float NumericInputWidth = 100f;

    /// <summary>
    ///     Sizes the value of a readout row with a range bar: a pressure with four integer digits and its unit.
    /// </summary>
    private const string RangeReadoutValueTemplate = "0000.00 kPa";

    /// <summary>
    ///     The longest wall time one frame scrolls a rate tape by, in seconds.
    /// </summary>
    private const float MaximumRateTapeStep = 0.1f;

    private const float AboutTabContentWidth = 520f;
    private const float AboutTabContentHeight = 390f;

    /// <summary>
    ///     A neutral mid voxel colour for the blocked faces swatches, so the light marks show as they do over most
    ///     visualization colours.
    /// </summary>
    private static readonly Vector4 BlockedFaceSwatchCellColor = new(0.4f, 0.42f, 0.45f, 1f);

    private bool _aboutModalOpen;

    private bool _requestOpenAboutModal;
    private bool _showLegendPanel = true;

    private void RenderUi()
    {
        // The menu bar and the toolbar take the top of the work area, so they go before the dockspace host.
        HandleGlobalShortcuts();
        RenderMenuBar();
        RenderToolbar();
        RenderWorkspaceDockspace();

        RenderProgramSettingsPanel();
        RenderResolutionConfirmationModal();
        RenderPerformanceOverlay();
        DrawReplayFileModals();
        DrawSolverAssemblyModal();
        DrawWorldModals();

        if (!_frame.HasProject)
            RenderStartPage();
        else
            RenderSimulationViewports();

        RenderSliceViewport();

        RenderMixtureViewport();
        RenderTreePanel();
        RenderPropertiesPanel();
        RenderLegendPanel();
        RenderTimelinePanel();
        RenderMessagesPanel();
        DrawCreateProjectModal();
        DrawCatalogImportModal();
        DrawCloseProjectModal();
        DrawLayoutResetModal();
        DrawAboutModal();
    }

    private void RenderSliceViewport()
    {
        bool interactive = _simulation != null;
        bool draw = _showSliceViewport && _sliceViewport != null && _frame.HasProject;
        if (draw)
        {
            _sliceViewport!.Draw(
                WorkspacePanels.Slice.WindowName(Locale.GetString(WorkspacePanels.Slice.TitleKey)),
                RenderSimulationSliceScene,
                new Vector2(320, 560),
                new Vector2(660, 330),
                interactive
                    ? () =>
                    {
                        UpdateSlicePicking();
                        RenderSliceCellTooltip();
                        RenderVoxelContextMenu();
                    }
                    : null);
        }

        if (!draw || !interactive)
        {
            _hoveredSliceCell = null;
            RebuildHighlights();
        }
    }

    private void DrawAboutModal()
    {
        const string popupId = "About Numos";

        ImGuiExtensions.OpenPopupWhenRequested(popupId, ref _requestOpenAboutModal);

        float aboutWindowWidth = AboutTabContentWidth + ImGui.GetStyle().WindowPadding.X * 2;
        ImGui.SetNextWindowSize(new Vector2(aboutWindowWidth, 0), ImGuiCond.Appearing);

        using var modal = ImGuiExtensions.BeginPopupModal(popupId, ref _aboutModalOpen);
        if (!modal.IsVisible)
            return;

        DrawAboutHeader();

        DrawAboutTabs();

        ImGui.Spacing();

        const float buttonWidth = 120f;
        float availableWidth = ImGui.GetContentRegionAvail().X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + availableWidth - buttonWidth);

        if (ImGui.Button(Locale.GetString("common-close"), new Vector2(buttonWidth, 0)))
        {
            _aboutModalOpen = false;
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawAboutTabs()
    {
        var tabAreaSize = new Vector2(AboutTabContentWidth, AboutTabContentHeight);

        if (ImGui.BeginTabBar("AboutTabs", ImGuiTabBarFlags.None))
        {
            if (ImGui.BeginTabItem(Locale.GetString("about")))
            {
                DrawAboutTab(tabAreaSize);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem(Locale.GetString("authors")))
            {
                DrawAuthorsTab(tabAreaSize);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem(Locale.GetString("thanks-to")))
            {
                DrawThanksToTab(tabAreaSize);
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawAboutTab(Vector2 size)
    {
        ImGui.BeginChild(
            "AboutTabContent",
            size,
            ImGuiChildFlags.Borders,
            ImGuiWindowFlags.None);

        ImGuiExtensions.TextWrappedUnformatted(Locale.GetString("viewer-description"));

        ImGui.Spacing();

        using (var legal = ImGuiExtensions.BeginDefinitionTable("about-legal"))
        {
            if (legal.IsVisible)
            {
                ImGuiExtensions.DefinitionRow(Locale.GetString("copyright"), Locale.GetString("copyright-notice"));
                ImGuiExtensions.DefinitionRow(Locale.GetString("license"), "MIT");
            }
        }

        ImGui.Spacing();
        ImGui.SeparatorText(Locale.GetString("build-provenance"));
        DrawBuildProvenance(
            Locale.GetString("viewer"),
            ViewerBuildInfo.PackageVersion,
            ViewerBuildInfo.GitBranch ?? ViewerBuildInfo.SourceReference,
            ViewerBuildInfo.GitCommit,
            ViewerBuildInfo.GitCommitShort,
            ViewerBuildInfo.BuildConfiguration,
            ViewerBuildInfo.TargetFramework,
            ViewerBuildInfo.SdkVersion,
            ViewerBuildInfo.RepositoryUrl,
            ViewerBuildInfo.CommitUrl);

        ImGui.Spacing();
        DrawBuildProvenance(
            "CoreSim",
            CoreSimBuildInfo.PackageVersion,
            CoreSimBuildInfo.GitBranch ?? CoreSimBuildInfo.SourceReference,
            CoreSimBuildInfo.GitCommit,
            CoreSimBuildInfo.GitCommitShort,
            CoreSimBuildInfo.BuildConfiguration,
            CoreSimBuildInfo.TargetFramework,
            CoreSimBuildInfo.SdkVersion,
            CoreSimBuildInfo.RepositoryUrl,
            CoreSimBuildInfo.CommitUrl);

        ImGui.EndChild();
    }

    private static void DrawBuildProvenance(
        string component,
        string version,
        string sourceReference,
        string commit,
        string shortCommit,
        string configuration,
        string targetFramework,
        string sdkVersion,
        string repositoryUrl,
        string? commitUrl)
    {
        ImGui.TextUnformatted($"{component} {version}");
        using (var table = ImGuiExtensions.BeginDefinitionTable($"provenance-{component}"))
        {
            if (table.IsVisible)
            {
                ImGuiExtensions.DefinitionRow(Locale.GetString("source"), sourceReference);
                ImGuiExtensions.DefinitionRow(Locale.GetString("commit"), shortCommit);
                ImGuiExtensions.DefinitionRow(Locale.GetString("configuration"), configuration);
                ImGuiExtensions.DefinitionRow(Locale.GetString("framework"), targetFramework);
                ImGuiExtensions.DefinitionRow(Locale.GetString("sdk"), sdkVersion);
            }
        }

        bool hasRepository = IsKnownBuildValue(repositoryUrl);
        if (!hasRepository)
            ImGui.BeginDisabled();

        if (ImGui.SmallButton($"{Locale.GetString("repository")}##{component}"))
            Raylib.OpenURL(repositoryUrl);

        if (!hasRepository)
            ImGui.EndDisabled();

        ImGui.SameLine();
        bool hasCommitUrl = commitUrl != null;
        if (!hasCommitUrl)
            ImGui.BeginDisabled();

        if (ImGui.SmallButton($"{Locale.GetString("commit")}##{component}") && commitUrl != null)
            Raylib.OpenURL(commitUrl);

        if (!hasCommitUrl)
            ImGui.EndDisabled();

        ImGui.SameLine();
        bool hasCommit = IsKnownBuildValue(commit);
        if (!hasCommit)
            ImGui.BeginDisabled();

        if (ImGui.SmallButton($"{Locale.GetString("copy-hash")}##{component}"))
            Raylib.SetClipboardText(commit);

        if (!hasCommit)
            ImGui.EndDisabled();
    }

    private static bool IsKnownBuildValue(string value)
    {
        return !string.IsNullOrWhiteSpace(value) &&
               !string.Equals(value, "unknown", StringComparison.Ordinal);
    }

    private void DrawAuthorsTab(Vector2 size)
    {
        ImGui.BeginChild(
            "AuthorsTabContent",
            size,
            ImGuiChildFlags.Borders,
            ImGuiWindowFlags.None);

        ImGui.TextUnformatted("VeritableCalamity");
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("original-author-of-coresim"));

        ImGui.Separator();

        ImGui.TextUnformatted("ArtisticRoomba");
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("coresim-maintainer-viewer-author"));

        ImGui.EndChild();
    }

    private void DrawThanksToTab(Vector2 size)
    {
        ImGui.BeginChild(
            "ThanksToTabContent",
            size,
            ImGuiChildFlags.Borders,
            ImGuiWindowFlags.None);

        var credits = Locale.ThanksCredits;
        for (int i = 0; i < credits.Count; i++)
        {
            if (i > 0)
                ImGui.Separator();

            // Names and roles come from credits.ftl, so a literal % must not reach a printf-style format.
            ImGui.TextUnformatted(credits[i].Name);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
            ImGui.TextUnformatted(credits[i].Role);
            ImGui.PopStyleColor();
        }

        ImGui.EndChild();
    }

    private void DrawAboutHeader()
    {
        float brandingHeight = ImGui.GetTextLineHeight() * 3 + ImGui.GetStyle().ItemSpacing.Y * 2;
        int logoSize = Math.Max(1, (int)MathF.Ceiling(brandingHeight));

        ImGui.BeginGroup();

        bool hasLogo = _viewportBranding.Id != 0;
        if (hasLogo)
        {
            rlImGui.ImageSize(_viewportBranding, logoSize, logoSize);

            ImGui.SameLine(0, ImGui.GetStyle().ItemSpacing.X);
        }

        ImGui.BeginGroup();
        ImGui.TextUnformatted("Numos.Viewer");
        ImGuiExtensions.TextDisabledUnformatted($"CoreSim v{CoreSimBuildInfo.PackageVersion}");
        ImGuiExtensions.TextDisabledUnformatted($"Viewer v{ViewerBuildInfo.PackageVersion}");
        ImGui.EndGroup();

        ImGui.EndGroup();
    }

    private void DrawEmptyWorkspaceBranding()
    {
        if (_viewportBranding.Id == 0)
            return;

        string title = Locale.GetString("simulation-viewer-title");
        string coreSimVersion = $"CoreSim v{CoreSimBuildInfo.PackageVersion}";
        string viewerVersion = $"Viewer v{ViewerBuildInfo.PackageVersion}";
        float textHeight = ImGui.GetTextLineHeight() * 3 + ImGui.GetStyle().ItemSpacing.Y * 2;
        int logoSize = Math.Max(1, (int)MathF.Ceiling(textHeight));
        float textWidth = Math.Max(
            ImGui.CalcTextSize(title).X,
            Math.Max(ImGui.CalcTextSize(coreSimVersion).X, ImGui.CalcTextSize(viewerVersion).X));

        float logoTextGap = ImGui.GetStyle().ItemSpacing.X * 2;
        float availableWidth = ImGui.GetContentRegionAvail().X;
        float left = ImGui.GetCursorPosX() + Math.Max(0f, (availableWidth - logoSize - logoTextGap - textWidth) * 0.5f);
        ImGui.SetCursorPosX(left);
        rlImGui.ImageSize(_viewportBranding, logoSize, logoSize);
        ImGui.SameLine(0, logoTextGap);

        ImGui.BeginGroup();
        ImGui.TextUnformatted(title);
        ImGuiExtensions.TextDisabledUnformatted(coreSimVersion);
        ImGuiExtensions.TextDisabledUnformatted(viewerVersion);
        ImGui.EndGroup();
    }

    private void OpenAboutModal()
    {
        _requestOpenAboutModal = true;
        _aboutModalOpen = true;
    }

    /// <summary>Handles the global keyboard shortcuts shown in the menus.</summary>
    private void HandleGlobalShortcuts()
    {
        var io = ImGui.GetIO();
        if (io.WantTextInput ||
            ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            return;

        bool ctrl = io.KeyCtrl && !io.KeyAlt && !io.KeyShift;
        bool hasProject = _frame.HasProject && !IsBusy;
        if (ctrl && ImGui.IsKeyPressed(ImGuiKey.N, false))
            RequestCreateProject();
        else if (ctrl && ImGui.IsKeyPressed(ImGuiKey.O, false))
            RequestOpenReplay();
        else if (ctrl && hasProject && ImGui.IsKeyPressed(ImGuiKey.S, false))
            RequestSaveReplay();
        else if (ctrl && hasProject && ImGui.IsKeyPressed(ImGuiKey.W, false))
            RequestCloseProject();
        else if (!io.KeyCtrl && !io.KeyAlt && !io.KeyShift && ImGui.IsKeyPressed(ImGuiKey.F1, false))
            OpenAboutModal();
    }

    private void RenderMenuBar()
    {
        if (ImGui.BeginMainMenuBar())
        {
            if (ImGui.BeginMenu($"{Locale.GetString("file")}###menu-file"))
            {
                if (ImGuiExtensions.MenuItemWithShortcut($"{Icons.FilePlus} {Locale.GetString("common-new-simulation")}", "Ctrl+N"))
                    RequestCreateProject();

                if (ImGuiExtensions.MenuItemWithShortcut($"{Icons.FolderOpen} {Locale.GetString("open-replay")}", "Ctrl+O"))
                    RequestOpenReplay();

                ImGui.BeginDisabled(!_frame.HasProject || IsBusy);
                if (ImGuiExtensions.MenuItemWithShortcut($"{Icons.Save} {Locale.GetString("save-replay")}", "Ctrl+S"))
                    RequestSaveReplay();

                if (ImGuiExtensions.MenuItemWithShortcut($"{Icons.X} {Locale.GetString("close-project")}", "Ctrl+W"))
                    RequestCloseProject();

                ImGui.EndDisabled();

                ImGui.Separator();
                ImGui.BeginDisabled(!_frame.HasProject || IsBusy || _outstandingCommands > 0);
                ImGui.BeginDisabled(IsInspecting);
                if (ImGui.MenuItem(Locale.GetString("catalog-import")))
                    PickCatalogImport();
                ImGui.EndDisabled();
                if (ImGui.MenuItem(Locale.GetString("catalog-export")))
                    ExportCatalog();
                ImGui.EndDisabled();

                ImGui.Separator();
                RenderLoadSolversMenuItem();

                ImGui.Separator();
                if (ImGuiExtensions.MenuItemWithShortcut($"{Icons.LogOut} {Locale.GetString("exit")}", "Alt+F4"))
                    _requestExit = true;

                ImGui.EndMenu();
            }

            if (ImGui.BeginMenu($"{Locale.GetString("view")}###menu-view"))
            {
                RenderPaneMenuItems();
                ImGui.Separator();
                if (ImGui.MenuItem($"{Icons.LayoutDashboard} {Locale.GetString("layout-reset-menu")}"))
                    RequestLayoutReset();

                ImGui.EndMenu();
            }

            if (ImGui.BeginMenu($"{Locale.GetString("settings")}###menu-settings"))
            {
                if (ImGui.MenuItem($"{Icons.SlidersHorizontal} {Locale.GetString("common-configure")}"))
                    _showProgramSettingsPanel = true;

                ImGui.EndMenu();
            }

            if (ImGui.BeginMenu($"{Locale.GetString("help")}###menu-help"))
            {
                if (ImGuiExtensions.MenuItemWithShortcut($"{Icons.Info} {Locale.GetString("about")}", "F1"))
                    OpenAboutModal();

                ImGui.EndMenu();
            }

            ImGui.EndMainMenuBar();
        }
    }

    /// <summary>
    ///     Draws the Legend pane: the visualization mode, its legend, and the legend range controls.
    /// </summary>
    private void RenderLegendPanel()
    {
        if (!_showLegendPanel)
            return;

        using var window = BeginPane(
            WorkspacePanels.Legend,
            ref _showLegendPanel,
            new Vector2(990, 40),
            new Vector2(260, 420));

        if (!window.IsVisible || DrawPanePlaceholder())
            return;

        if (_mixtureViewportVisible)
        {
            ImGui.SeparatorText(Locale.GetString("mixture-viewport-title"));
            DrawMixtureLegend();
            ImGui.SeparatorText(Locale.GetString("mixture-grid-legend"));
        }

        if (_document.FrameBuilder != null)
        {
            var current = _document.FrameBuilder.Visualizations.GetRequired(_currentVisualizationId);
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.BeginCombo("##visualization-mode", current.DisplayName))
            {
                foreach (var method in _document.FrameBuilder.Visualizations.Methods)
                {
                    bool selected = string.Equals(
                        method.Id,
                        _currentVisualizationId,
                        StringComparison.OrdinalIgnoreCase);

                    if (ImGui.Selectable(method.DisplayName, selected))
                        SetVisualization(method.Id);

                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            ImGuiExtensions.ItemTooltip(Locale.GetString("visualization"));
        }

        ImGui.Spacing();
        RenderVisualizationLegend();
        RenderBlockedFacesLegend();
    }

    /// <summary>
    ///     Draws the blocked faces section of the Legend pane: the 3D and 2D overlay toggles and a swatch for each mark
    ///     the enabled overlays draw.
    /// </summary>
    private void RenderBlockedFacesLegend()
    {
        ImGui.SeparatorText(Locale.GetString("blocked-faces-overlay"));
        ImGui.Checkbox(Locale.GetString("three-dimensional") + "##legend-blocked-faces-3d", ref _show3DBlockedFaces);
        ImGui.SameLine();
        ImGui.Checkbox(Locale.GetString("two-dimensional") + "##legend-blocked-faces-2d", ref _show2DBlockedFaces);
        ImGuiExtensions.QuestionTooltip(Locale.GetString("blocked-faces-legend-tooltip"));

        float size = ImGui.GetFrameHeight();
        uint cellColor = ImGui.ColorConvertFloat4ToU32(BlockedFaceSwatchCellColor);
        uint markColor = ImGui.ColorConvertFloat4ToU32(
            new Vector4(
                BlockedFacePaneBuilder.Color.R,
                BlockedFacePaneBuilder.Color.G,
                BlockedFacePaneBuilder.Color.B,
                BlockedFacePaneBuilder.Color.A));

        if (_show3DBlockedFaces)
        {
            var origin = BeginBlockedFaceSwatch(size);
            var draw = ImGui.GetWindowDrawList();
            uint outline = ImGui.ColorConvertFloat4ToU32(ViewerTheme.ControlOutline);
            uint topColor = ImGui.ColorConvertFloat4ToU32(BlockedFaceSwatchCellColor * new Vector4(1.25f, 1.25f, 1.25f, 1f));
            Vector2 Point(float x, float y) => origin + new Vector2(x, y) * size;

            // An isometric cube: the top and right faces in voxel shades, the left face blocked.
            draw.AddQuadFilled(Point(0.13f, 0.33f), Point(0.5f, 0.13f), Point(0.87f, 0.33f), Point(0.5f, 0.53f), topColor);
            draw.AddQuadFilled(Point(0.5f, 0.53f), Point(0.87f, 0.33f), Point(0.87f, 0.73f), Point(0.5f, 0.93f), cellColor);
            draw.AddQuadFilled(Point(0.13f, 0.33f), Point(0.5f, 0.53f), Point(0.5f, 0.93f), Point(0.13f, 0.73f), markColor);
            draw.AddQuad(Point(0.13f, 0.33f), Point(0.5f, 0.53f), Point(0.5f, 0.93f), Point(0.13f, 0.73f), outline);
            draw.AddQuad(Point(0.5f, 0.53f), Point(0.87f, 0.33f), Point(0.87f, 0.73f), Point(0.5f, 0.93f), outline);
            draw.AddQuad(Point(0.13f, 0.33f), Point(0.5f, 0.13f), Point(0.87f, 0.33f), Point(0.5f, 0.53f), outline);
            EndBlockedFaceSwatch(Locale.GetString("blocked-faces-legend-face"));
        }

        if (!_show2DBlockedFaces)
            return;

        var (outOfPage, intoPage) = SimulationFrameBuilder.GetSliceAxisFaces(_currentSliceAxis);

        var edgeOrigin = BeginBlockedFaceSwatch(size, cellColor);
        ImGui.GetWindowDrawList().AddRectFilled(edgeOrigin, edgeOrigin + new Vector2(size * 0.2f, size), markColor);
        EndBlockedFaceSwatch(Locale.GetString("blocked-faces-legend-face"));

        DrawSliceAxisMarkSwatch(size, cellColor, markColor, outOfPage: true, intoPage: false);
        EndBlockedFaceSwatch(
            Locale.GetString(
                "blocked-faces-legend-out-of-page",
                ("face", VoxelFaceLabels.Format(outOfPage))));

        DrawSliceAxisMarkSwatch(size, cellColor, markColor, outOfPage: false, intoPage: true);
        EndBlockedFaceSwatch(
            Locale.GetString(
                "blocked-faces-legend-into-page",
                ("face", VoxelFaceLabels.Format(intoPage))));

        DrawSliceAxisMarkSwatch(size, cellColor, markColor, outOfPage: true, intoPage: true);
        EndBlockedFaceSwatch(
            Locale.GetString(
                "blocked-faces-legend-both",
                ("outOfPage", VoxelFaceLabels.Format(outOfPage)),
                ("intoPage", VoxelFaceLabels.Format(intoPage))));
    }

    /// <summary>
    ///     Draws a cell swatch with the slice renderer's mark for the faces on the slice axis: a ring with a centre dot
    ///     for the face out of the page, a ring with a cross for the face into the page, and a filled disc for both.
    /// </summary>
    private static void DrawSliceAxisMarkSwatch(float size, uint cellColor, uint markColor, bool outOfPage, bool intoPage)
    {
        float lineThickness = MathF.Max(1f, size * 0.08f);
        float ringRadius = size * 0.3f;
        var centre = BeginBlockedFaceSwatch(size, cellColor) + new Vector2(size * 0.5f);
        var draw = ImGui.GetWindowDrawList();
        if (outOfPage && intoPage)
        {
            draw.AddCircleFilled(centre, ringRadius, markColor);
            return;
        }

        draw.AddCircle(centre, ringRadius - lineThickness * 0.5f, markColor, 0, lineThickness);
        if (intoPage)
        {
            float arm = (ringRadius - lineThickness) * MathF.Sqrt(0.5f);
            draw.AddLine(centre + new Vector2(-arm, -arm), centre + new Vector2(arm, arm), markColor, lineThickness);
            draw.AddLine(centre + new Vector2(-arm, arm), centre + new Vector2(arm, -arm), markColor, lineThickness);
        }

        if (outOfPage)
            draw.AddCircleFilled(centre, MathF.Max(1f, size * 0.08f), markColor);
    }

    /// <summary>
    ///     Reserves a square swatch on a new row, fills it with <paramref name="fill" /> when given, and returns its
    ///     top-left corner for the caller to draw on.
    /// </summary>
    private static Vector2 BeginBlockedFaceSwatch(float size, uint? fill = null)
    {
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(size));
        if (fill is { } color)
            ImGui.GetWindowDrawList().AddRectFilled(origin, origin + new Vector2(size), color);

        return origin;
    }

    private static void EndBlockedFaceSwatch(string label)
    {
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
    }

    private void RenderRenderingStyleTable()
    {
        if (!ImGui.BeginTable(
                "RenderingStyleTable##render-style",
                3,
                ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.RowBg))
        {
            return;
        }

        ImGui.TableSetupColumn("");
        ImGui.TableSetupColumn(Locale.GetString("three-dimensional"), ImGuiTableColumnFlags.WidthFixed, 40f);
        ImGui.TableSetupColumn(Locale.GetString("two-dimensional"), ImGuiTableColumnFlags.WidthFixed, 40f);
        ImGui.TableHeadersRow();

        RenderRenderingStyleRow(
            Locale.GetString("chunk-outlines"),
            "chunk-outlines",
            ref _show3DChunkOutlines,
            ref _show2DChunkOutlines);

        RenderRenderingStyleRow(
            Locale.GetString("voxel-outlines"),
            "voxel-outlines",
            ref _show3DVoxelOutlines,
            ref _show2DVoxelOutlines,
            Locale.GetString(
                "voxel-outlines-tooltip",
                ("max-outlined-voxels", SimulationRenderer.MaxOutlinedVoxels),
                ("min-outline-pixels", SliceRenderer.MinOutlinePixels)));

        RenderRenderingStyleRow(
            Locale.GetString("transparent-voxels"),
            "transparent-voxels",
            ref _transparent3DVoxels,
            ref _transparent2DVoxels);

        RenderRenderingStyleRow(
            Locale.GetString("velocity-arrows"),
            "velocity-arrows",
            ref _show3DVelocityArrows,
            ref _show2DVelocityArrows,
            Locale.GetString("velocity-arrows-tooltip", ("max-arrows", VelocityArrows.MaxArrows)));

        RenderRenderingStyleRow(
            Locale.GetString("blocked-faces-overlay"),
            "blocked-faces",
            ref _show3DBlockedFaces,
            ref _show2DBlockedFaces,
            Locale.GetString("blocked-faces-overlay-tooltip"));

        ImGui.EndTable();

        ImGui.BeginDisabled(!_show3DVelocityArrows && !_show2DVelocityArrows);
        if (ImGui.SliderFloat(
                Locale.GetString("arrow-scale") + "##velocity-arrow-scale",
                ref _velocityArrowScaleSeconds,
                VelocityArrows.MinScaleSeconds,
                VelocityArrows.MaxScaleSeconds,
                "%.3f s",
                ImGuiSliderFlags.Logarithmic))
        {
            _velocityArrowScaleSeconds = VelocityArrows.ClampScale(_velocityArrowScaleSeconds);
        }

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("velocity-arrow-scale-tooltip", ("max-length", VelocityArrows.MaxLength)));
    }

    private static void RenderRenderingStyleRow(
        string label,
        string id,
        ref bool show3D,
        ref bool show2D,
        string? tooltip = null)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextUnformatted(label);
        if (tooltip != null)
            ImGuiExtensions.QuestionTooltip(tooltip);

        ImGui.TableSetColumnIndex(1);
        ImGui.Checkbox($"##{id}-3d", ref show3D);
        ImGui.TableSetColumnIndex(2);
        ImGui.Checkbox($"##{id}-2d", ref show2D);
    }

    /// <summary>
    ///     Draws the reset button, the <see cref="AtmosConfig" /> members, and one section for each solver
    ///     configuration key of the configuration draft.
    /// </summary>
    /// <param name="config">The draft to show.</param>
    /// <param name="inspecting">Whether editing is blocked.</param>
    private void RenderAtmosConfigEditor(AtmosConfig config, bool inspecting)
    {
        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("common-reset-to-defaults") + "...##config-reset"))
            RequestResetConfiguration();

        ImGui.EndDisabled();

        DrawFeedback(_document.ConfigurationFeedback);
        ImGui.Separator();

        // Every apply is a recorded replay operation, so typed values wait for Enter or focus loss instead of
        // recording each keystroke.
        ImGui.SeparatorText(ConfigLabels.GetSectionTitle(ConfigLabelKind.Config, ConfigLabels.AtmosKey));
        RenderConfigMembers(null, AtmosConfigEditor.GetAtmosConfigMembers(config), inspecting);
        foreach (var configuration in AtmosConfigEditor.GetSolverConfigurations(config))
            RenderSolverConfiguration(config, configuration, inspecting);
    }

    /// <summary>
    ///     Draws the sections of the solver configuration keys a stage reads, in the order of
    ///     <paramref name="keys" />.
    /// </summary>
    private void RenderSolverConfigurations(IReadOnlyList<string> keys, bool inspecting)
    {
        if (keys.Count == 0 || _document.ConfigDraft.Value is not { } config)
            return;

        var configurations = AtmosConfigEditor.GetSolverConfigurations(config);
        foreach (string key in keys)
        {
            RenderSolverConfiguration(
                config,
                configurations.FirstOrDefault(entry => entry.Key == key) ?? new WorkbenchSolverConfiguration(key, false, []),
                inspecting);
        }
    }

    private void RenderSolverConfiguration(AtmosConfig config, WorkbenchSolverConfiguration configuration, bool inspecting)
    {
        string key = configuration.Key;
        string title = ConfigLabels.GetSectionTitle(ConfigLabelKind.Config, key);
        ImGui.PushID(key);
        ImGui.SeparatorText(title);
        if (AtmosConfigEditor.DiffersFromDefault(config, key))
        {
            ImGui.BeginDisabled(inspecting);
            if (ImGui.SmallButton(Locale.GetString("config-section-reset")))
                ResetSolverConfiguration(key, title);

            ImGui.EndDisabled();
        }

        if (configuration.Members.Count == 0)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("config-section-no-members", ("key", key)));
        else
            RenderConfigMembers(key, configuration.Members, inspecting);

        ImGui.PopID();
    }

    /// <summary>
    ///     Draws a label and an editor for each member of one configuration section. A <see langword="null" />
    ///     solver key identifies the <see cref="AtmosConfig" /> members.
    /// </summary>
    private void RenderConfigMembers(string? solverKey, IReadOnlyList<WorkbenchStateMember> members, bool inspecting)
    {
        string labelKey = solverKey ?? ConfigLabels.AtmosKey;
        foreach (var member in members)
        {
            ImGui.PushID(member.Name);
            ImGui.TextUnformatted(ConfigLabels.GetLabelWithUnit(ConfigLabelKind.Config, labelKey, member));
            if (ConfigLabels.GetTooltip(ConfigLabelKind.Config, labelKey, member) is { } tooltip)
                ImGuiExtensions.QuestionTooltip(tooltip);

            string draftId = labelKey + "/" + member.Name;
            bool rejected = _document.ConfigFieldErrors.ContainsKey(draftId);
            ImGui.SetNextItemWidth(-1f);
            if (RenderStateMemberEditor(
                    member,
                    _document.ConfigTextDrafts,
                    draftId,
                    inspecting,
                    rejected,
                    out string? value,
                    out bool reverted))
                SetConfigMember(solverKey, member, draftId, value);
            else if (reverted)
                _document.ConfigFieldErrors.Remove(draftId);

            ImGuiExtensions.Feedback(_document.ConfigFieldErrors.GetValueOrDefault(draftId), true);
            ImGui.PopID();
        }
    }

    /// <summary>
    ///     Draws the editor that <see cref="SolverStateDraft.GetEditor" /> selects for a member, at the item width set
    ///     before the call. It returns the value text to set when an edit is completed. A collection shows its item
    ///     count.
    /// </summary>
    /// <remarks>
    ///     Typed text stays in the drafts, with the draft id as its key, until you press Enter or the field goes out of
    ///     focus. With the keep flag, the text of a field that is not active stays, such as a value that the panel
    ///     rejected. If an edit is completed on the current value of the member, the method sets
    ///     <paramref name="reverted" />, so the caller clears the error of the field.
    /// </remarks>
    private static bool RenderStateMemberEditor(
        WorkbenchStateMember member,
        Dictionary<string, string> textDrafts,
        string draftId,
        bool inspecting,
        bool keepDraft,
        out string? value,
        out bool reverted)
    {
        value = null;
        reverted = false;
        bool changed = false;
        var editor = SolverStateDraft.GetEditor(member);
        ImGui.BeginDisabled(inspecting && editor != SolverStateEditor.ReadOnly);
        switch (editor)
        {
            case SolverStateEditor.Boolean:
                bool flag = member.Value is true;
                if (ImGui.Checkbox("##value", ref flag))
                    (value, changed) = (flag ? "true" : "false", true);

                break;
            case SolverStateEditor.Enum:
                string[] names = SolverStateDraft.GetEnumNames(member);
                if (ImGui.BeginCombo("##value", member.Text))
                {
                    foreach (string option in names)
                    {
                        if (ImGui.Selectable(option, option == member.Text) && option != member.Text)
                            (value, changed) = (option, true);
                    }

                    ImGui.EndCombo();
                }

                break;
            case SolverStateEditor.Number when TryGetSliderRange(member, out float minimum, out float maximum):
                float current = Convert.ToSingle(member.Value, CultureInfo.InvariantCulture);
                float shown = textDrafts.TryGetValue(draftId, out string? dragged) &&
                              float.TryParse(dragged, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                    ? parsed
                    : current;

                if (ImGui.SliderFloat("##value", ref shown, minimum, maximum, "%.3f"))
                    textDrafts[draftId] = shown.ToString("R", CultureInfo.InvariantCulture);

                if (ImGui.IsItemDeactivatedAfterEdit() && textDrafts.Remove(draftId, out string? released))
                {
                    if (!shown.Equals(current))
                        (value, changed) = (released, true);
                    else
                        reverted = true;
                }
                else if (!ImGui.IsItemActive() && !keepDraft)
                {
                    textDrafts.Remove(draftId);
                }

                break;
            case SolverStateEditor.Number:
            case SolverStateEditor.Text:
                string text = textDrafts.TryGetValue(draftId, out string? typed) ? typed : member.Text;
                var flags = editor == SolverStateEditor.Number
                    ? ImGuiInputTextFlags.CharsScientific
                    : ImGuiInputTextFlags.None;

                if (ImGui.InputText("##value", ref text, 1024, flags))
                    textDrafts[draftId] = text;

                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    textDrafts.Remove(draftId);
                    if (text != member.Text)
                        (value, changed) = (SolverStateDraft.ToValueText(member, text), true);
                    else
                        reverted = true;
                }
                else if (!ImGui.IsItemActive() && !keepDraft)
                {
                    textDrafts.Remove(draftId);
                }

                break;
            default:
                ImGuiExtensions.TextDisabledUnformatted(
                    member.ItemCount is { } count
                        ? Locale.GetString("config-item-count", ("count", count))
                        : member.Text);

                break;
        }

        ImGui.EndDisabled();
        return changed;
    }

    // A float or double member gets a slider if its range has two inclusive, finite limits. The slider can get to an
    // exclusive limit, so a member with an exclusive limit gets a text field.
    private static bool TryGetSliderRange(WorkbenchStateMember member, out float minimum, out float maximum)
    {
        minimum = 0f;
        maximum = 0f;
        if (member.Value is not (float or double) ||
            member is not { Minimum: { } low, Maximum: { } high, MinimumIsExclusive: false, MaximumIsExclusive: false } ||
            !double.IsFinite(low) ||
            high >= float.MaxValue)
            return false;

        minimum = (float)low;
        maximum = (float)high;
        return true;
    }

    /// <summary>
    ///     Writes one member into the configuration draft and sends a copy of the draft to the host. A value the
    ///     member rejects stays in the field, with the error below it. A <see langword="null" /> solver key identifies
    ///     an
    ///     <see cref="AtmosConfig" /> member.
    /// </summary>
    private void SetConfigMember(string? solverKey, WorkbenchStateMember member, string draftId, string? value)
    {
        if (_document.ConfigDraft.Value is not { } config)
            return;

        _document.ConfigurationFeedback = null;
        string labelKey = solverKey ?? ConfigLabels.AtmosKey;
        if (ConfigLabels.Validate(ConfigLabelKind.Config, labelKey, member, value) is { } invalid)
        {
            _document.ConfigTextDrafts[draftId] = value!;
            _document.ConfigFieldErrors[draftId] = invalid;
            return;
        }

        WorkbenchStateMember result;
        try
        {
            result = solverKey == null
                ? AtmosConfigEditor.SetAtmosConfigMember(config, member.Name, value)
                : AtmosConfigEditor.SetSolverConfigurationMember(config, solverKey, member.Name, value);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            if (value != null)
                _document.ConfigTextDrafts[draftId] = value;

            _document.ConfigFieldErrors[draftId] = DescribeEditFailure(exception);
            return;
        }

        _document.ConfigTextDrafts.Remove(draftId);
        _document.ConfigFieldErrors.Remove(draftId);
        string label = ConfigLabels.GetLabel(ConfigLabelKind.Config, labelKey, member);
        string shown = ConfigLabels.GetUnit(result) is { } unit ? $"{result.Text} {unit}" : result.Text;
        ApplyConfigDraft(label, Locale.GetString("config-field-set-feedback", ("field", label), ("value", shown)));
    }

    private void ResetSolverConfiguration(string key, string title)
    {
        if (_document.ConfigDraft.Value is not { } config || !AtmosConfigEditor.ResetSolverConfigurationMembers(config, key))
            return;

        string prefix = key + "/";
        foreach (string draftId in _document.ConfigTextDrafts.Keys.Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
                     .ToArray())
            _document.ConfigTextDrafts.Remove(draftId);

        foreach (string draftId in _document.ConfigFieldErrors.Keys.Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
                     .ToArray())
            _document.ConfigFieldErrors.Remove(draftId);

        ApplyConfigDraft(title, Locale.GetString("config-section-reset-feedback", ("section", title)));
    }

    // The ArgumentException of the editor puts the parameter name after its message. That name has no meaning in the
    // panel, so this method removes it.
    private static string DescribeEditFailure(Exception exception)
    {
        return exception is ArgumentException { ParamName: { } parameter }
            ? exception.Message.Replace($" (Parameter '{parameter}')", "", StringComparison.Ordinal)
            : exception.Message;
    }

    private void ResetConfigurationValues()
    {
        if (_document.ConfigDraft.Value == null)
            return;

        ClearConfigurationDrafts();

        // The reset is one SetAtmosConfig call, so the Timeline records all of the reset as one operation.
        var configDraft = _document.ConfigDraft;
        int token = configDraft.BeginExternalApply();
        Send(
            static session =>
            {
                session.ResetConfiguration();
                return true;
            },
            result =>
            {
                configDraft.EndApply(token, result.Succeeded);
                _document.ConfigurationFeedback = result.Exception switch
                {
                    null => new FeedbackMessage(Locale.GetString("reset-configuration-success"), false),
                    ConfigurationRejectedException rejected => new FeedbackMessage(
                        Locale.GetString("reset-configuration-failure", ("reason", rejected.Reason)),
                        true),
                    var exception => new FeedbackMessage(
                        Locale.GetString("reset-configuration-failure", ("reason", DescribeFailure(exception))),
                        true)
                };
            });
    }

    /// <summary>
    ///     Sends a copy of the draft to the host. The draft keeps the edit until the host answers. A rejected edit
    ///     makes the draft reload the applied configuration.
    /// </summary>
    /// <param name="field">The label that the error message names.</param>
    /// <param name="success">The feedback that shows when the host applies the copy.</param>
    private void ApplyConfigDraft(string field, string success)
    {
        var configDraft = _document.ConfigDraft;
        (var candidate, int token) = configDraft.BeginApply();
        Send(
            session => (Applied: session.TryApplyConfiguration(candidate, out string? error), Error: error),
            result =>
            {
                bool applied = result is { Succeeded: true, Value.Applied: true };
                configDraft.EndApply(token, applied);
                string? error = result.Exception is { } exception ? DescribeFailure(exception) : result.Value.Error;
                _document.ConfigurationFeedback = applied
                    ? new FeedbackMessage(success, false)
                    : new FeedbackMessage(
                        Locale.GetString("config-field-apply-error", ("field", field), ("error", error)),
                        true);
            });
    }

    private void RenderSliceControls()
    {
        if (_drawData == null || _drawData.Chunks.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("no-chunks-available"));
            return;
        }

        int axis = (int)_currentSliceAxis;
        if (ImGui.Combo(
                "Axis##slice-axis",
                ref axis,
                new[]
                {
                    Locale.GetString("axis-x-yz-plane"),
                    Locale.GetString("axis-y-xz-plane"),
                    Locale.GetString("axis-z-xy-plane")
                },
                3))
        {
            _currentSliceAxis = (SliceAxis)axis;
            _sliceCameraFit = true;
            if (_focusedChunk is { } focused && _drawData.Chunks.TryGetValue(focused.Position, out var focusedData))
                FrameSliceOnChunk(focusedData);
        }

        int minimumSlice = _drawData.Bounds.GetMinimum(_currentSliceAxis);
        int maximumSlice = Math.Max(_drawData.Bounds.GetMaximumExclusive(_currentSliceAxis) - 1, minimumSlice);
        _currentSliceIndex = Math.Clamp(_currentSliceIndex, minimumSlice, maximumSlice);

        ImGui.SliderInt("Slice##slice-index", ref _currentSliceIndex, minimumSlice, maximumSlice);
        ImGuiExtensions.QuestionTooltip(Locale.GetString("slice-plane-description"));

        if (ImGui.Button(Locale.GetString("fit-plane-button")))
            _sliceCameraFit = true;

        ImGui.SameLine();
        ImGui.BeginDisabled(!_focusedChunk.HasValue);
        if (ImGui.Button(Locale.GetString("frame-focused-chunk-button")) &&
            _focusedChunk is { } framed &&
            _drawData.Chunks.TryGetValue(framed.Position, out var framedData))
        {
            FrameSliceOnChunk(framedData);
        }

        ImGui.EndDisabled();

        using var readout = ImGuiExtensions.BeginWrappedDefinitionTable("slice-readout");
        if (!readout.IsVisible)
            return;

        ImGuiExtensions.DefinitionRow(
            Locale.GetString("showing-label"),
            $"{_currentSliceAxis} = {_currentSliceIndex} {Locale.GetString("of-label")} {minimumSlice} {Locale.GetString("to-label")} {maximumSlice}");

        if (_sliceDrawData != null)
        {
            ImGuiExtensions.DefinitionRow(
                Locale.GetString("plane-label"),
                Locale.GetString(
                    "slice-plane-cell-count",
                    ("width", _sliceDrawData.Width),
                    ("height", _sliceDrawData.Height),
                    ("chunks", _sliceDrawData.ChunkRects.Length)));
        }
    }

    private void RenderVisualizationLegend()
    {
        if (_drawData == null)
            return;

        var legend = _drawData.Visualization.Legend;

        // Pressure legends arrive in pascals; the viewer shows and edits them in kilopascals.
        bool inKilopascals = legend.Units == "Pa";
        float scale = inKilopascals ? QuantityFormat.KilopascalsPerPascal : 1f;
        string units = inKilopascals ? "kPa" : legend.Units;
        ImGuiExtensions.TextWrappedUnformatted(
            string.IsNullOrWhiteSpace(units)
                ? legend.Title
                : $"{legend.Title} ({units})");

        if (legend.Kind == VisualizationLegendKind.Gradient && legend.Entries.Count > 0)
        {
            RenderGradientLegend(
                legend,
                units,
                scale,
                _drawData.BelowRangeCellCount > 0,
                _drawData.AboveRangeCellCount > 0);

            RenderLegendRangeReadout(legend.Range, units, scale);

            RenderLegendValueStates(_drawData);
            RenderLegendBoundsControls(legend.Range, scale);

            ImGuiExtensions.WrappedCheckbox(
                Locale.GetString("custom-resolution-checkbox"),
                "legend-resolution-enabled",
                ref _legendResolutionEnabled);

            // A diverging map rounds even counts up. Show the effective count without changing the slider setting.
            string levels = Locale.GetString("legend-resolution-levels", ("count", legend.Range.Resolution));
            if (_legendResolutionEnabled)
            {
                ImGui.SetNextItemWidth(-1f);
                ImGui.SliderInt(
                    "##legend-resolution",
                    ref _legendResolution,
                    1,
                    256,
                    levels);
            }
            else
            {
                ImGuiExtensions.TextDisabledUnformatted(levels);
            }

            return;
        }

        float swatchSize = ImGui.GetTextLineHeight();
        foreach (var entry in legend.Entries)
        {
            var color = entry.Color;
            ImGuiExtensions.ColorSwatch(new Vector4(color.R, color.G, color.B, color.A), swatchSize);
            ImGui.SameLine();
            ImGui.TextUnformatted(entry.Label);
        }

        RenderLegendValueStates(_drawData);
    }

    private void RenderLegendRangeReadout(VisualizationRange range, string units, float scale)
    {
        (string Label, string Value)[] rows =
        [
            (Locale.GetString("common-range"), FormatLegendRangeMode(units, scale)),
            (Locale.GetString("minimum-label"), QuantityFormat.Format(range.Minimum * scale, units)),
            (Locale.GetString("maximum-label"), QuantityFormat.Format(range.Maximum * scale, units))
        ];
        string? clipped = FormatClippedCells(_drawData!.AboveRangeCellCount, _drawData.BelowRangeCellCount);
        bool stacked = ImGui.GetContentRegionAvail().X < 12f * ImGui.GetFontSize();
        if (stacked)
        {
            foreach (var row in rows)
                ImGuiExtensions.StatusField(row.Label, row.Value);

            if (clipped != null)
                ImGuiExtensions.StatusField(Locale.GetString("legend-clipped-label"), clipped);

            return;
        }

        using var readout = ImGuiExtensions.BeginWrappedDefinitionTable("legend-readout");
        if (!readout.IsVisible)
            return;

        foreach (var row in rows)
            ImGuiExtensions.DefinitionRow(row.Label, row.Value);

        if (clipped != null)
            ImGuiExtensions.DefinitionRow(Locale.GetString("legend-clipped-label"), clipped);
    }

    private void RenderLegendValueStates(SimulationDrawData frame)
    {
        if (frame.InvalidCellCount > 0)
        {
            float swatchSize = ImGui.GetTextLineHeight();
            var swatchMinimum = ImGui.GetCursorScreenPos();
            var invalid = VisualizationRegistry.InvalidColor;
            ImGuiExtensions.ColorSwatch(new Vector4(invalid.R, invalid.G, invalid.B, invalid.A), swatchSize);
            float inset = MathF.Round(swatchSize * 0.2f);
            uint crossColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface);
            var drawList = ImGui.GetWindowDrawList();
            drawList.AddLine(
                swatchMinimum + new Vector2(inset, inset),
                swatchMinimum + new Vector2(swatchSize - inset, swatchSize - inset),
                crossColor,
                1.2f);

            drawList.AddLine(
                swatchMinimum + new Vector2(swatchSize - inset, inset),
                swatchMinimum + new Vector2(inset, swatchSize - inset),
                crossColor,
                1.2f);

            ImGui.SameLine();
            ImGuiExtensions.StateIcon(ValueState.Error);
            ImGui.SameLine();
            ImGui.TextUnformatted(FormatInvalidCells(frame.InvalidCellCount));
        }

        if (frame.HasMissingData)
        {
            // A swapped registry can lack the frame's visualization until the next frame is built.
            var required = _document.FrameBuilder?.Visualizations.Methods
                               .FirstOrDefault(method => string.Equals(
                                   method.Id,
                                   frame.Visualization.Id,
                                   StringComparison.OrdinalIgnoreCase))
                               ?.RequiredData ??
                           VisualizationDataRequirements.None;

            ImGui.PushStyleColor(ImGuiCol.Text, ViewerTheme.SecondaryText);
            ImGuiExtensions.TextWrappedUnformatted(GetMissingDataMessage(required));
            ImGui.PopStyleColor();
        }
    }

    /// <summary>
    ///     Returns the Clipped row's value, or <see langword="null" /> when no cell lies outside the range.
    /// </summary>
    internal static string? FormatClippedCells(int above, int below)
    {
        if (above <= 0 && below <= 0)
            return null;

        return Locale.GetString("legend-clipped-cells", ("above", above), ("below", below));
    }

    internal static string FormatInvalidCells(int count)
    {
        return Locale.GetString("legend-invalid-cells", ("count", count));
    }

    /// <summary>
    ///     Returns the message for chunks that lack a field the map reads. The frame does not say which field is
    ///     missing, so the message names one only when <paramref name="required" /> holds a single field a chunk can
    ///     lack.
    /// </summary>
    internal static string GetMissingDataMessage(VisualizationDataRequirements required)
    {
        const VisualizationDataRequirements density =
            VisualizationDataRequirements.Density | VisualizationDataRequirements.DensityGradient;

        bool velocity = (required & VisualizationDataRequirements.Velocity) != 0;
        bool permeability = (required & VisualizationDataRequirements.Permeability) != 0;
        bool hasDensity = (required & density) != 0;
        string field = (velocity, hasDensity, permeability) switch
        {
            (true, false, false) => "velocity",
            (false, true, false) => (required & VisualizationDataRequirements.DensityGradient) != 0
                ? "density-gradient"
                : "density",
            (false, false, true) => "permeability",
            _ => "other",
        };

        return Locale.GetString("legend-missing-data", ("field", field));
    }

    private string FormatLegendRangeMode(string units, float scale)
    {
        if (!_legendAutomaticBounds)
            return Locale.GetString("fixed-range-mode");

        return _legendAutomaticRangeOffset > 0f
            ? Locale.GetString(
                "automatic-range-offset-mode",
                ("offset", QuantityFormat.Format(_legendAutomaticRangeOffset * scale, units)))
            : Locale.GetString("automatic-range-mode");
    }

    private void RenderLegendBoundsControls(VisualizationRange currentRange, float scale)
    {
        bool automaticBounds = _legendAutomaticBounds;
        if (ImGuiExtensions.WrappedCheckbox(Locale.GetString("automatic-bounds-checkbox"), "legend-automatic-bounds", ref automaticBounds))
        {
            _legendAutomaticBounds = automaticBounds;
            if (!automaticBounds)
            {
                _legendMinimum = currentRange.Minimum;
                _legendMaximum = currentRange.Maximum;
            }

            _legendRangeRevision++;
        }

        if (_legendAutomaticBounds)
        {
            float offset = _legendAutomaticRangeOffset * scale;
            if (ImGui.InputFloat(
                    ImGuiExtensions.PlaceFieldLabel(Locale.GetString("offset-label") + "##legend-range-offset", NumericInputWidth, withHelp: true),
                    ref offset))
            {
                _legendAutomaticRangeOffset = Math.Max(offset / scale, 0f);
                _legendRangeRevision++;
            }

            ImGuiExtensions.QuestionTooltip(Locale.GetString("automatic-bounds-offset-tooltip"));

            return;
        }

        float minimum = _legendMinimum * scale;
        if (ImGui.InputFloat(
                ImGuiExtensions.PlaceFieldLabel(Locale.GetString("minimum-short-label") + "##legend-minimum", NumericInputWidth),
                ref minimum))
        {
            _legendMinimum = Math.Min(minimum / scale, _legendMaximum);
            _legendRangeRevision++;
        }

        float maximum = _legendMaximum * scale;
        if (ImGui.InputFloat(
                ImGuiExtensions.PlaceFieldLabel(Locale.GetString("maximum-short-label") + "##legend-maximum", NumericInputWidth),
                ref maximum))
        {
            _legendMaximum = Math.Max(maximum / scale, _legendMinimum);
            _legendRangeRevision++;
        }

        if (_legendMaximum <= _legendMinimum)
        {
            _legendMaximum = _legendMinimum + 1f;
            _legendRangeRevision++;
        }
    }

    private static void RenderGradientLegend(
        VisualizationLegend legend,
        string units,
        float scale,
        bool clippedBelow,
        bool clippedAbove)
    {
        const int segmentCount = 256;
        const float barHeight = 18f;
        const float labelHeight = 18f;
        const float capWidth = 8f;
        float leftCap = clippedBelow ? capWidth : 0f;
        float rightCap = clippedAbove ? capWidth : 0f;
        float width = Math.Max(ImGui.GetContentRegionAvail().X - leftCap - rightCap, 1f);
        var topLeft = ImGui.GetCursorScreenPos() + new Vector2(leftCap, 0f);
        var bottomRight = topLeft + new Vector2(width, barHeight);
        var drawList = ImGui.GetWindowDrawList();
        for (int segment = 0; segment < segmentCount; segment++)
        {
            float start = segment / (float)segmentCount;
            float end = (segment + 1) / (float)segmentCount;
            var color = InterpolateLegendColor(legend, QuantizeLegendPosition(start, legend.Range.Resolution));
            drawList.AddRectFilled(
                new Vector2(topLeft.X + width * start, topLeft.Y),
                new Vector2(topLeft.X + width * end + 1f, bottomRight.Y),
                ImGui.GetColorU32(new Vector4(color.R, color.G, color.B, color.A)));
        }

        drawList.AddRect(topLeft, bottomRight, ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine));

        // A cap points out of the end whose colour the clipped cells take.
        uint capOutline = ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText);
        if (clippedBelow)
        {
            var color = InterpolateLegendColor(legend, QuantizeLegendPosition(0f, legend.Range.Resolution));
            var tip = new Vector2(topLeft.X - capWidth + 1f, topLeft.Y + barHeight * 0.5f);
            var top = new Vector2(topLeft.X, topLeft.Y);
            var bottom = new Vector2(topLeft.X, bottomRight.Y);
            drawList.AddTriangleFilled(top, tip, bottom, ImGui.GetColorU32(new Vector4(color.R, color.G, color.B, color.A)));
            drawList.AddTriangle(top, tip, bottom, capOutline);
        }

        if (clippedAbove)
        {
            var color = InterpolateLegendColor(legend, QuantizeLegendPosition(1f, legend.Range.Resolution));
            var tip = new Vector2(bottomRight.X + capWidth - 1f, topLeft.Y + barHeight * 0.5f);
            var top = new Vector2(bottomRight.X, topLeft.Y);
            var bottom = new Vector2(bottomRight.X, bottomRight.Y);
            drawList.AddTriangleFilled(top, bottom, tip, ImGui.GetColorU32(new Vector4(color.R, color.G, color.B, color.A)));
            drawList.AddTriangle(top, bottom, tip, capOutline);
        }

        ImGui.Dummy(new Vector2(leftCap + width + rightCap, barHeight + labelHeight));

        // The readout below the gradient gives both endpoints when their labels do not fit here.
        IReadOnlyList<VisualizationLegendEntry> entries = legend.Entries;
        int first = -1;
        int last = -1;
        for (int index = 0; index < entries.Count; index++)
        {
            if (!entries[index].Value.HasValue)
                continue;

            if (first < 0)
                first = index;

            last = index;
        }

        if (first < 0)
            return;

        const float labelGap = 8f;
        uint textColor = ImGui.GetColorU32(ImGuiCol.Text);
        float labelY = bottomRight.Y + 1f;

        string firstLabel = GetGradientLabel(entries[first], units, scale);
        if (ImGui.CalcTextSize(firstLabel).X > width)
            return;

        float firstX = GetGradientLabelX(entries[first], firstLabel, legend, topLeft.X, bottomRight.X, width);
        float firstEnd = firstX + ImGui.CalcTextSize(firstLabel).X;
        drawList.AddText(new Vector2(firstX, labelY), textColor, firstLabel);
        if (last == first)
            return;

        string lastLabel = GetGradientLabel(entries[last], units, scale);
        float lastX = GetGradientLabelX(entries[last], lastLabel, legend, topLeft.X, bottomRight.X, width);
        if (lastX < firstEnd + labelGap)
            return;

        drawList.AddText(new Vector2(lastX, labelY), textColor, lastLabel);

        float previousEnd = firstEnd;
        for (int index = first + 1; index < last; index++)
        {
            if (!entries[index].Value.HasValue)
                continue;

            string label = GetGradientLabel(entries[index], units, scale);
            float x = GetGradientLabelX(entries[index], label, legend, topLeft.X, bottomRight.X, width);
            float end = x + ImGui.CalcTextSize(label).X;
            if (x < previousEnd + labelGap || end + labelGap > lastX)
                continue;

            drawList.AddText(new Vector2(x, labelY), textColor, label);
            previousEnd = end;
        }
    }

    private static string GetGradientLabel(VisualizationLegendEntry entry, string units, float scale)
    {
        if (scale != 1f && entry.Value.HasValue)
            return $"{(entry.Value.Value * scale).ToString("G6", CultureInfo.InvariantCulture)} {units}";

        // Built-in legends differ: temperature labels already carry "K", pressure labels are bare numbers.
        if (string.IsNullOrWhiteSpace(units) || entry.Label.EndsWith(units, StringComparison.Ordinal))
            return entry.Label;

        return $"{entry.Label} {units}";
    }

    private static float GetGradientLabelX(
        VisualizationLegendEntry entry,
        string label,
        VisualizationLegend legend,
        float left,
        float right,
        float width)
    {
        float position = NormalizeLegendValue(entry.Value ?? 0f, legend);
        float textWidth = ImGui.CalcTextSize(label).X;
        return Math.Clamp(left + width * position - textWidth * position, left, Math.Max(left, right - textWidth));
    }

    private static ColorRgba InterpolateLegendColor(VisualizationLegend legend, float position)
    {
        IReadOnlyList<VisualizationLegendEntry> entries = legend.Entries;
        if (entries.Count == 1)
            return entries[0].Color;

        int lower = 0;
        while (lower < entries.Count - 2 &&
               NormalizeLegendValue(entries[lower + 1].Value ?? 0f, legend) < position)
            lower++;

        float lowerPosition = NormalizeLegendValue(entries[lower].Value ?? 0f, legend);
        float upperPosition = NormalizeLegendValue(entries[lower + 1].Value ?? 1f, legend);
        float amount = upperPosition <= lowerPosition
            ? 0.5f
            : (position - lowerPosition) / (upperPosition - lowerPosition);

        return ColorRgba.Lerp(entries[lower].Color, entries[lower + 1].Color, amount);
    }

    private static float NormalizeLegendValue(float value, VisualizationLegend legend)
    {
        float minimum = legend.Entries[0].Value ?? 0f;
        float maximum = legend.Entries[^1].Value ?? minimum + 1f;
        return maximum <= minimum ? 0.5f : Math.Clamp((value - minimum) / (maximum - minimum), 0f, 1f);
    }

    private static float QuantizeLegendPosition(float position, int resolution)
    {
        resolution = Math.Max(resolution, 1);
        return resolution == 1 ? 0.5f : MathF.Round(position * (resolution - 1)) / (resolution - 1);
    }

    private int GetLegendResolution()
    {
        return _legendResolutionEnabled ? _legendResolution : DefaultLegendResolution;
    }

    private void RenderChunkFocusControls()
    {
        string currentLabel = _focusedChunk.HasValue
            ? FormatChunkPosition(_focusedChunk.Value.Position)
            : Locale.GetString("all-chunks");

        if (ImGui.BeginCombo(Locale.GetString("focus-chunk-id"), currentLabel))
        {
            bool allSelected = !_focusedChunk.HasValue;
            if (ImGui.Selectable(Locale.GetString("all-chunks"), allSelected))
                SetFocusedChunk(null);

            if (allSelected)
                ImGui.SetItemDefaultFocus();

            if (_drawData != null)
            {
                foreach (var chunk in _drawData.Chunks.Values)
                {
                    bool selected = _focusedChunk == chunk.Identity;
                    if (ImGui.Selectable(FormatChunkPosition(chunk.ChunkPosition), selected))
                        SetFocusedChunk(chunk.Identity);

                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }
            }

            ImGui.EndCombo();
        }

        if (ImGui.Button(Locale.GetString("frame-view")))
        {
            if (_focusedChunk.HasValue &&
                _drawData != null &&
                _drawData.Chunks.TryGetValue(_focusedChunk.Value.Position, out var focused))
                FocusCameraOnChunk(focused);
            else
                FocusCameraOnScene();
        }

        if (_focusedChunk.HasValue)
        {
            ImGui.SameLine();
            if (ImGui.Button(Locale.GetString("show-all-chunks")))
                SetFocusedChunk(null);
        }
    }

    /// <summary>
    ///     Draws the tooltip of the voxel under the pointer in the slice view: what Paint Faces would do to it while
    ///     that tool is active, and its full details otherwise.
    /// </summary>
    private void RenderSliceCellTooltip()
    {
        if (_sliceViewport is not { IsHovered: true } || !_hoveredSliceCell.HasValue)
            return;

        ImGui.BeginTooltip();
        ImGui.TextUnformatted(Locale.GetString("slice-cell-2d"));
        ImGui.Separator();
        if (_voxelEditTool == VoxelEditTool.PaintFaces)
        {
            DrawPaintFacesPreview(_hoveredSliceCell.Value.Address);
        }
        else
        {
            DrawCellSelectionDetails(
                _hoveredSliceCell.Value.Address,
                _hoveredSliceCell.Value.U + (_sliceDrawData?.OriginU ?? 0),
                _hoveredSliceCell.Value.V + (_sliceDrawData?.OriginV ?? 0));
        }

        ImGui.EndTooltip();
    }

    /// <summary>
    ///     Draws a voxel's readout and gas makeup.
    /// </summary>
    /// <param name="address">The voxel.</param>
    /// <param name="sliceU">The voxel's U coordinate in the slice plane, shown when the slice view hovers it.</param>
    /// <param name="sliceV">The voxel's V coordinate in the slice plane.</param>
    /// <param name="wrapped">
    ///     Whether the readout sits in a docked pane, where it wraps to the pane width. Tooltips size themselves to
    ///     their content and must leave it off.
    /// </param>
    private void DrawCellSelectionDetails(
        VoxelAddress address,
        int? sliceU = null,
        int? sliceV = null,
        bool wrapped = false)
    {
        // The ID must not depend on the voxel: a new table ID restarts column auto-fit, and a hover tooltip that
        // moves between voxels every frame would keep showing a half-measured table. Properties and the tooltips
        // are separate windows, so their table IDs already differ.
        ImGui.PushID("voxel-details");

        bool exists = _drawData != null && _drawData.TryResolve(address, out _);
        AtmosVoxelSnapshot details = default;
        Vector3 velocity = default;
        bool hasDetails = exists && TryGetVoxelDetails(address, out details, out velocity);
        var summary = hasDetails ? GasAmounts.GetGasSummary(details.Gases) : default;
        double speed = Math.Sqrt(
            (double)velocity.X * velocity.X +
            (double)velocity.Y * velocity.Y +
            (double)velocity.Z * velocity.Z);

        if (hasDetails && wrapped && address == _selectedCell)
            SampleRates(address, details, speed);

        using (var table = wrapped
                   ? ImGuiExtensions.BeginWrappedDefinitionTable("voxel-details")
                   : ImGuiExtensions.BeginDefinitionTable("voxel-details"))
        {
            if (table.IsVisible)
            {
                ImGuiExtensions.DefinitionRow(Locale.GetString("chunk"), FormatChunkPosition(address.Chunk.Position));
                ImGuiExtensions.DefinitionRow(Locale.GetString("cell"), FormatCellCoordinates(address));
                if (sliceU.HasValue && sliceV.HasValue)
                    ImGuiExtensions.DefinitionRow(Locale.GetString("slice-uv"), $"({sliceU.Value}, {sliceV.Value})");

                if (hasDetails)
                {
                    DrawRangeReadoutRow(
                        Locale.GetString("temperature"),
                        QuantityFormat.Temperature(details.Temperature),
                        details.Temperature,
                        NormalRangeQuantity.Temperature,
                        wrapped);

                    DrawRangeReadoutRow(
                        Locale.GetString("pressure"),
                        QuantityFormat.Pressure(details.Pressure),
                        details.Pressure,
                        NormalRangeQuantity.Pressure,
                        wrapped);

                    ImGuiExtensions.DefinitionRow(
                        Locale.GetString("velocity"),
                        QuantityFormat.Velocity(velocity.X, velocity.Y, velocity.Z));

                    DrawRangeReadoutRow(
                        Locale.GetString("speed"),
                        QuantityFormat.Speed(speed),
                        (float)speed,
                        NormalRangeQuantity.Speed,
                        wrapped);

                    ImGuiExtensions.DefinitionRow(
                        Locale.GetString("total-amount"),
                        summary.InvalidCount > 0
                            ? Locale.GetString(
                                "amount-excluding-invalid",
                                ("amount", QuantityFormat.Amount(summary.TotalMoles)))
                            : QuantityFormat.Amount(summary.TotalMoles));

                    ImGuiExtensions.DefinitionRow(Locale.GetString("gas-volume"), QuantityFormat.Volume(details.GasVolume));
                    ImGuiExtensions.DefinitionRow(Locale.GetString("primary-gas"), FormatGas(summary.PrimaryGasId));
                    ImGuiExtensions.DefinitionRow(Locale.GetString("room"), FormatRoomId(details.RoomId));
                    DrawVoxelFaceRows(details, compactNet: !wrapped);
                }
            }
        }

        if (hasDetails && wrapped)
            DrawVoxelFaceFactors(address, details.BlockedFaces);

        if (!exists)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("selected-voxel-chunk-missing"));
        else if (!hasDetails)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("details-unavailable-revision"));
        else
            DrawGasMakeupBar(details.Gases, summary);

        ImGui.PopID();
    }

    /// <summary>
    ///     Adds the primary selected voxel's values to <see cref="_voxelRates" />, once per snapshot tick.
    /// </summary>
    private void SampleRates(VoxelAddress address, in AtmosVoxelSnapshot details, double speed)
    {
        if (_simulation == null)
            return;

        _voxelRates.Track(new RateSubject(_frame.ProjectEpoch, _simulation.Id, address));
        long tick = _simulation.SnapshotTickCount;
        int tickRate = GetTickRate();
        _voxelRates[NormalRangeQuantity.Temperature].Add(tick, tickRate, details.Temperature);
        _voxelRates[NormalRangeQuantity.Pressure].Add(tick, tickRate, details.Pressure);
        _voxelRates[NormalRangeQuantity.Speed].Add(tick, tickRate, speed);
    }

    /// <summary>
    ///     Draws a definition row whose value cell holds the value, a range bar and a rate tape when the quantity's
    ///     normal range is on, and the rate of change. The value takes at least the width of
    ///     <see cref="RangeReadoutValueTemplate" />, so the bars of neighbouring rows line up. A narrow cell drops the
    ///     rate first, then the tape, then the bar.
    /// </summary>
    /// <param name="label">The row label.</param>
    /// <param name="text">The formatted value.</param>
    /// <param name="value">The value in SI units, for the bar.</param>
    /// <param name="quantity">The quantity whose normal range and rate the row shows.</param>
    /// <param name="withBar">
    ///     Whether the row may draw the bar, the tape and the rate. Only the docked Properties readout passes true,
    ///     because a tooltip sizes itself to its content and would grow with them.
    /// </param>
    private void DrawRangeReadoutRow(
        string label,
        string text,
        float value,
        NormalRangeQuantity quantity,
        bool withBar)
    {
        var range = _normalRanges[quantity];
        double rate = _voxelRates[quantity].Rate;
        string rateText = double.IsNaN(rate) ? string.Empty : RateTape.FormatRate(rate, quantity, range);
        if (!withBar || (!range.Enabled && rateText.Length == 0))
        {
            ImGuiExtensions.DefinitionRow(label, text);
            return;
        }

        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGuiExtensions.TextDisabledUnformatted(label);
        ImGui.TableSetColumnIndex(1);

        float valueWidth = Math.Max(ImGui.CalcTextSize(RangeReadoutValueTemplate).X, ImGui.CalcTextSize(text).X);
        float rateWidth = rateText.Length > 0 ? ImGui.CalcTextSize(rateText).X : 0f;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        ReadOnlySpan<float> widths =
        [
            valueWidth,
            range.Enabled ? RangeBar.Width : 0f,
            range.Enabled ? RateTape.Width : 0f,
            rateWidth,
        ];

        int shown = ReadoutRow.Fit(ImGui.GetContentRegionAvail().X, spacing, widths);

        var start = ImGui.GetCursorScreenPos();
        ImGui.TextUnformatted(text);
        float lineHeight = ImGui.GetTextLineHeight();
        float pieceTop = MathF.Round(start.Y + (lineHeight - RangeBar.Height) * 0.5f);
        float x = start.X + valueWidth;
        var drawList = ImGui.GetWindowDrawList();
        for (int piece = 1; piece < shown; piece++)
        {
            if (widths[piece] <= 0f)
                continue;

            x = MathF.Round(x + spacing);
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(x, start.Y));
            if (piece == 3)
            {
                ImGuiExtensions.TextColoredUnformatted(ViewerTheme.SecondaryText, rateText);
                break;
            }

            ImGui.Dummy(new Vector2(widths[piece], Math.Max(lineHeight, RangeBar.Height)));
            var origin = new Vector2(x, pieceTop);
            if (piece == 1)
                RangeBar.Draw(drawList, origin, value, range);
            else
                DrawRateTape(drawList, origin, quantity, RateTape.Classify(rate, range));

            x += widths[piece];
        }
    }

    /// <summary>
    ///     Draws the rate tape of one row and scrolls it while the world runs and <see cref="_animateRateBars" /> is on.
    ///     A paused or inspected world keeps the tape still, so the viewer can stop drawing frames.
    /// </summary>
    private void DrawRateTape(ImDrawListPtr drawList, Vector2 origin, NormalRangeQuantity quantity, RateTapeMotion motion)
    {
        ref float phase = ref _rateTapePhases[(int)quantity];
        bool running = _frame.RunState == WorkbenchRunState.Running && !IsInspecting;
        if (_animateRateBars && running && motion.IsMoving)
        {
            // After an idle stretch the first frame's delta covers the whole wait, so the cap keeps the ticks from
            // jumping.
            float delta = Math.Min(ImGui.GetIO().DeltaTime, MaximumRateTapeStep);
            phase = RateTape.AdvancePhase(phase, motion, delta);
            RequestNextFrame();
        }

        RateTape.Draw(drawList, origin, motion, phase);
    }

    /// <summary>
    ///     Draws the voxel's own blocked faces and permeability as table rows.
    /// </summary>
    /// <remarks>
    ///     The mask shows only the bits of this voxel. The mask of a neighbor can also have the shared face, and the
    ///     face factors of <see cref="DrawVoxelFaceFactors" /> show this.
    /// </remarks>
    /// <param name="details">The voxel.</param>
    /// <param name="compactNet">Whether to add a small net of the own mask after the blocked faces row.</param>
    private static void DrawVoxelFaceRows(in AtmosVoxelSnapshot details, bool compactNet)
    {
        ImGuiExtensions.DefinitionRow(
            Locale.GetString("blocked-faces"),
            VoxelFaceLabels.Format(details.BlockedFaces, Locale.GetString("blocked-faces-none")));

        if (compactNet)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(1);
            VoxelFacePicker.DrawCompactFaceState(details.BlockedFaces);
        }

        if (details.Permeability < VoxelPermeability.Open)
        {
            ImGuiExtensions.DefinitionRow(
                Locale.GetString("permeability"),
                VoxelFaceLabels.FormatPermeability(details.Permeability));
        }
        else
        {
            ImGuiExtensions.DefinitionRow(
                Locale.GetString("permeability"),
                Locale.GetString("permeability-open", ("value", VoxelFaceLabels.FormatPermeability(details.Permeability))));
        }
    }

    /// <summary>
    ///     Draws the face factors line and a net of the six faces with their factors, across the full pane width.
    /// </summary>
    /// <remarks>
    ///     The host supplies the factors, so only Properties shows them. Until it replies, the net shows the own mask.
    /// </remarks>
    /// <param name="address">The voxel.</param>
    /// <param name="own">The voxel's own mask.</param>
    private void DrawVoxelFaceFactors(VoxelAddress address, VoxelFaces own)
    {
        var state = GetVoxelFaceState(address);
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("face-factors"));
        ImGuiExtensions.QuestionTooltip(Locale.GetString("face-factors-tooltip"));
        if (state == null)
        {
            ImGui.SameLine();
            ImGuiExtensions.TextColoredUnformatted(ViewerTheme.SecondaryText, Locale.GetString("face-factors-pending"));
        }

        VoxelFacePicker.DrawFaceState(own, state?.FaceFactors);
    }

    private void DrawGasMakeupBar(
        IReadOnlyList<VoxelGasSnapshot> gases,
        GasSummary summary)
    {
        ImGui.TextUnformatted(Locale.GetString("gas-makeup"));
        ImGui.PushID("gas-makeup");
        Vector2 size = new(Math.Max(ImGui.GetContentRegionAvail().X, 1f), ImGui.GetFrameHeight());
        var minimum = ImGui.GetCursorScreenPos();
        var maximum = minimum + size;
        ImGui.Dummy(size);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(minimum, maximum, ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface));

        float totalMoles = summary.TotalMoles;
        float cursor = minimum.X;
        if (totalMoles > 0f)
        {
            foreach (var gas in gases)
            {
                if (!GasAmounts.IsValidGasAmount(gas.Moles) || gas.Moles == 0f)
                    continue;

                float fraction = gas.Moles / totalMoles;
                float right = Math.Min(maximum.X, cursor + size.X * fraction);
                draw.AddRectFilled(
                    new Vector2(cursor, minimum.Y),
                    new Vector2(right, maximum.Y),
                    ImGui.ColorConvertFloat4ToU32(GetGasColor(gas.GasId)));

                cursor = right;
            }
        }

        draw.AddRect(minimum, maximum, ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine));
        string overlay = totalMoles > 0f
            ? Locale.GetString("gas-count", ("count", summary.GasCount))
            : summary.InvalidCount > 0
                ? Locale.GetString("no-valid-amounts")
                : Locale.GetString("vacuum");

        var textSize = ImGui.CalcTextSize(overlay);
        draw.AddText(
            new Vector2(minimum.X + (size.X - textSize.X) * 0.5f, minimum.Y + (size.Y - textSize.Y) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText),
            overlay);

        if (summary.GasCount + summary.InvalidCount > 0)
            DrawGasMakeupTable(gases, totalMoles);

        ImGui.PopID();
    }

    /// <summary>
    ///     Lists every gas present at the voxel so the composition reads without colour or hovering. Invalid amounts
    ///     (non-finite or negative) are listed and flagged rather than dropped, since they are left out of the bar.
    /// </summary>
    private void DrawGasMakeupTable(IReadOnlyList<VoxelGasSnapshot> gases, float totalMoles)
    {
        _gasMakeupRows.Clear();
        foreach (var gas in gases)
        {
            if (!GasAmounts.IsValidGasAmount(gas.Moles) || gas.Moles != 0f)
                _gasMakeupRows.Add(gas);
        }

        _gasMakeupRows.Sort(static (left, right) => left.GasId.CompareTo(right.GasId));

        using var table = ImGuiExtensions.BeginTable("gas-makeup-table", 4, ImGuiExtensions.ReadoutTableFlags);
        if (!table.IsVisible)
            return;

        float swatchSize = ImGui.GetTextLineHeight();
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, swatchSize);
        ImGui.TableSetupColumn(Locale.GetString("common-gas"), ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn(Locale.GetString("common-amount"), ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn(Locale.GetString("share"), ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();

        foreach (var gas in _gasMakeupRows)
        {
            bool valid = GasAmounts.IsValidGasAmount(gas.Moles);
            ImGui.TableNextRow();

            ImGui.TableSetColumnIndex(0);
            ImGuiExtensions.ColorSwatch(GetGasColor(gas.GasId), swatchSize);

            ImGui.TableSetColumnIndex(1);
            ImGui.TextUnformatted(FormatGas(gas.GasId));

            ImGui.TableSetColumnIndex(2);
            ImGuiExtensions.TextRightAligned(QuantityFormat.Amount(gas.Moles), valid ? ValueState.None : ValueState.Error);

            ImGui.TableSetColumnIndex(3);
            if (valid && totalMoles > 0f)
                ImGuiExtensions.TextRightAligned(QuantityFormat.Percent(gas.Moles / totalMoles));
            else
                ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("invalid-not-in-bar"));
        }
    }

    private static Vector4 GetGasColor(int gasId)
    {
        var color = VisualizationRegistry.ColorForGasId(gasId);
        return new Vector4(color.R, color.G, color.B, color.A);
    }

    private static string FormatRoomId(int roomId)
    {
        return roomId switch
        {
            VoxelClassification.RoomSolid => Locale.GetString("room-solid", ("id", roomId)),
            VoxelClassification.RoomVoid => Locale.GetString("room-void", ("id", roomId)),
            VoxelClassification.RoomUnassigned => Locale.GetString("room-unassigned", ("id", roomId)),
            _ => roomId.ToString(CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    ///     Reads a voxel from the active simulation's snapshot in the frame.
    /// </summary>
    /// <remarks>
    ///     The snapshot holds the detail fields only while <see cref="GetRequestedSnapshotFields" /> asks for them, so
    ///     the first frame after the pointer reaches a voxel can show no details.
    /// </remarks>
    private bool TryGetVoxelDetails(VoxelAddress address, out AtmosVoxelSnapshot snapshot, out Vector3 velocity)
    {
        if (_simulation == null ||
            _frame.ConfigSnapshot is not { } config ||
            !_simulation.Snapshots.TryGetValue(address.Chunk.Position, out var chunk) ||
            chunk.Version.Generation != address.Chunk.Generation)
        {
            snapshot = default;
            velocity = default;
            return false;
        }

        return VoxelDetails.TryRead(chunk, address.LocalIndex, config, out snapshot, out velocity);
    }

    private int GetTickRate()
    {
        return _frame.TickRate > 0 ? _frame.TickRate : AtmosWorld.DefaultTickRate;
    }

    private string FormatCellCoordinates(VoxelAddress address)
    {
        if (_drawData != null &&
            _drawData.Chunks.TryGetValue(address.Chunk.Position, out var chunk) &&
            chunk.Identity == address.Chunk &&
            address.LocalIndex < chunk.CellCount)
        {
            var coordinates = chunk.GetCoordinates(address.LocalIndex);
            return $"({coordinates.X}, {coordinates.Y}, {coordinates.Z})";
        }

        return Locale.GetString("cell-index", ("index", address.LocalIndex));
    }

    private static string FormatChunkPosition(Int3 position)
    {
        return $"({position.X}, {position.Y}, {position.Z})";
    }

    private string FormatGas(int gasId)
    {
        if (gasId < 0)
            return Locale.GetString("none");

        if (gasId < Gases.Count)
            return Locale.GetString(
                "gas-name-id",
                ("name", Gases[gasId].Name),
                ("id", gasId));

        return Locale.GetString("gas-id", ("id", gasId));
    }

    /// <summary>
    ///     Draws the snapshot readout of one chunk: its size, activity, sleep state, and pressure and temperature
    ///     extremes.
    /// </summary>
    /// <param name="simulation">The frame entry of the chunk's simulation.</param>
    /// <param name="position">The chunk's grid position.</param>
    private void DrawChunkState(WorkbenchSimulationFrame simulation, Int3 position)
    {
        if (!simulation.Snapshots.TryGetValue(position, out var snapshot) || snapshot.Dimensions.X <= 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("waiting-for-chunk-snapshot"));
            return;
        }

        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("chunk-state");
        if (!table.IsVisible)
            return;

        var dimensions = snapshot.Dimensions;
        ImGuiExtensions.DefinitionRow(
            Locale.GetString("dimensions"),
            Locale.GetString(
                "voxel-dimensions",
                ("x", dimensions.X),
                ("y", dimensions.Y),
                ("z", dimensions.Z)));

        ImGuiExtensions.DefinitionRow(Locale.GetString("total-voxels"), (dimensions.X * dimensions.Y * dimensions.Z).ToString());
        ImGuiExtensions.DefinitionRow(Locale.GetString("active-voxels"), snapshot.ActiveAirCount.ToString());
        ImGuiExtensions.DefinitionRow(Locale.GetString("active-gases"), snapshot.ActiveGasCount.ToString());
        ImGuiExtensions.DefinitionRow(
            Locale.GetString("simulation-state-label"),
            snapshot.IsAwake ? Locale.GetString("awake") : Locale.GetString("sleeping"));

        // Zero entries are solid or empty voxels, so the average and minimum skip them.
        if (snapshot.TotalPressure is { Length: > 0 } pressures)
        {
            float maximum = pressures[0];
            double sum = 0d;
            int count = 0;
            foreach (float pressure in pressures)
            {
                if (pressure > maximum || float.IsNaN(maximum))
                    maximum = pressure;

                if (pressure > 0f)
                {
                    sum += pressure;
                    count++;
                }
            }

            ImGuiExtensions.DefinitionRow(Locale.GetString("max-pressure"), QuantityFormat.Pressure(maximum));
            ImGuiExtensions.DefinitionRow(
                Locale.GetString("average-pressure-non-zero-voxels"),
                QuantityFormat.Pressure(count == 0 ? 0d : sum / count));

            // The cursor is still in the value cell of the average row, at the start of a new line.
            float valueWidth = ImGui.GetContentRegionAvail().X;
            if (_normalRanges.Pressure.Enabled && valueWidth >= RangeBar.Width)
                DrawChunkPressureBar(count == 0 ? float.NaN : (float)(sum / count), maximum, _normalRanges.Pressure);
        }
        else
        {
            ImGuiExtensions.DefinitionRow(
                Locale.GetString("pressure"),
                Locale.GetString("not-captured-current-visualization"),
                ViewerTheme.SecondaryText);
        }

        if (snapshot.Temperature is { Length: > 0 } temperatures)
        {
            float maximum = temperatures[0];
            float minimum = 0f;
            bool hasPositive = false;
            foreach (float temperature in temperatures)
            {
                if (temperature > maximum || float.IsNaN(maximum))
                    maximum = temperature;

                if (temperature > 0f && (!hasPositive || temperature < minimum))
                {
                    minimum = temperature;
                    hasPositive = true;
                }
            }

            ImGuiExtensions.DefinitionRow(
                Locale.GetString("min-temperature-non-zero-voxels"),
                QuantityFormat.Temperature(minimum));

            ImGuiExtensions.DefinitionRow(Locale.GetString("max-temperature"), QuantityFormat.Temperature(maximum));
        }
        else
        {
            ImGuiExtensions.DefinitionRow(
                Locale.GetString("temperature"),
                Locale.GetString("not-captured-current-visualization"),
                ViewerTheme.SecondaryText);
        }
    }

    /// <summary>
    ///     Draws a table row whose value cell holds a pressure bar with the chunk's average and maximum ticks. The
    ///     caller leaves the row out when the value column is narrower than <see cref="RangeBar.Width" />.
    /// </summary>
    /// <param name="average">The average pressure of the non-zero voxels in Pa, or NaN when there are none.</param>
    /// <param name="maximum">The maximum pressure in Pa.</param>
    /// <param name="range">The pressure normal range.</param>
    private static void DrawChunkPressureBar(float average, float maximum, NormalRange range)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(1);
        var origin = ImGui.GetCursorScreenPos();
        origin = new Vector2(MathF.Round(origin.X), MathF.Round(origin.Y));
        ImGui.Dummy(new Vector2(RangeBar.Width, RangeBar.Height + ImGui.GetTextLineHeight()));
        RangeBar.DrawAverageAndMaximum(
            ImGui.GetWindowDrawList(),
            origin,
            average,
            maximum,
            range,
            Locale.GetString("range-bar-average"),
            Locale.GetString("range-bar-maximum"));
    }

    /// <summary>
    ///     Draws the readout of <see cref="WorkbenchSimulationFrame.StageDiagnostics" />. The readout does not show
    ///     while all values are zero, which is true before the first run of a stage that writes diagnostics.
    /// </summary>
    private void RenderStageDiagnostics()
    {
        if (_simulation == null)
            return;

        var diagnostics = _simulation.StageDiagnostics;
        if (StageDiagnosticsReadout.IsEmpty(diagnostics))
            return;

        if (!ImGui.CollapsingHeader(Locale.GetString("flow"), ImGuiTreeNodeFlags.DefaultOpen))
            return;

        // The label column follows BeginWrappedDefinitionTable, with a leading column for the warning icon.
        float labelWidth = Math.Min(ImGui.GetContentRegionAvail().X * 0.45f, ImGui.GetFontSize() * 12f);
        using var table = ImGuiExtensions.BeginTable(
            "StageDiagnostics##stage-diagnostics",
            3,
            ImGuiExtensions.ReadoutTableFlags);

        if (!table.IsVisible)
            return;

        ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize(Icons.TriangleAlert).X);
        ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed, Math.Max(labelWidth, 1f));
        ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);

        // Wrap position 0 wraps at the right edge of the current table cell.
        ImGui.PushTextWrapPos(0f);
        foreach (var row in StageDiagnosticsReadout.Describe(diagnostics))
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            if (row.IsWarning)
                ImGuiExtensions.StateIcon(ValueState.Warning);

            ImGui.TableSetColumnIndex(1);
            ImGuiExtensions.TextDisabledUnformatted(row.Label);
            ImGui.TableSetColumnIndex(2);
            ImGui.TextUnformatted(row.Value);
        }

        ImGui.PopTextWrapPos();
    }
}
