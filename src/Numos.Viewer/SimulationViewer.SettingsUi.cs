using System.Numerics;
using ImGuiNET;
using Numos.Viewer.Ui;
using Raylib_cs;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private const double ResolutionConfirmationDuration = 15.0;
    private int _previousResolutionHeight;
    private int _previousResolutionWidth;
    private bool _requestResolutionConfirmation;
    private double _resolutionChangedAt;
    private bool _resolutionConfirmationPending;
    private Vector2 _settingsWorkSize;

    private void RenderProgramSettingsPanel()
    {
        if (!_showProgramSettingsPanel)
            return;

        var viewport = ImGui.GetMainViewport();
        var maxSize = Vector2.Max(Vector2.One, viewport.WorkSize - new Vector2(16f));
        ImGui.SetNextWindowSizeConstraints(Vector2.Min(new Vector2(420, 230), maxSize), maxSize);
        ImGui.SetNextWindowSize(Vector2.Min(new Vector2(760, 430), maxSize), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowPos(
            viewport.WorkPos + viewport.WorkSize * 0.5f,
            _settingsWorkSize == viewport.WorkSize ? ImGuiCond.Appearing : ImGuiCond.Always,
            new Vector2(0.5f, 0.5f));
        _settingsWorkSize = viewport.WorkSize;

        using var window = ImGuiExtensions.BeginWindow(
            $"{Locale.GetString("common-configure")}###program-settings",
            ref _showProgramSettingsPanel);

        if (!window.IsVisible)
            return;

        float categoriesWidth = Math.Min(180f, ImGui.GetContentRegionAvail().X * 0.30f);
        ImGui.BeginChild("SettingsCategories##program-settings", new Vector2(categoriesWidth, 0), ImGuiChildFlags.Borders);

        if (ImGui.Selectable(Locale.GetString("graphics"), _programSettingsTab == 0))
            _programSettingsTab = 0;

        if (ImGui.Selectable(Locale.GetString("interface"), _programSettingsTab == 1))
            _programSettingsTab = 1;

        ImGui.EndChild();

        ImGui.SameLine();
        ImGui.BeginChild("SettingsContent##program-settings", Vector2.Zero);

        if (_programSettingsTab == 0)
            RenderGraphicsSettings();
        else
            RenderInterfaceSettings();

        ImGui.EndChild();
    }

    private void RenderGraphicsSettings()
    {
        ImGui.SeparatorText(Locale.GetString("graphics"));

        (int Width, int Height)[] resolutions = GetTargetResolutions();
        int currentWidth = Raylib.GetScreenWidth();
        int currentHeight = Raylib.GetScreenHeight();
        int selectedResolution = FindResolutionIndex(resolutions, currentWidth, currentHeight);
        string resolutionLabel = selectedResolution >= 0
            ? FormatResolution(resolutions[selectedResolution])
            : Locale.GetString("custom-resolution", ("width", currentWidth), ("height", currentHeight));

        bool resolutionSelectorDisabled = _resolutionConfirmationPending;
        if (resolutionSelectorDisabled)
            ImGui.BeginDisabled();

        if (ImGui.BeginCombo(ImGuiExtensions.PlaceFieldLabel(Locale.GetString("target-resolution"), 220f), resolutionLabel))
        {
            for (int index = 0; index < resolutions.Length; index++)
            {
                bool selected = index == selectedResolution;
                if (ImGui.Selectable(FormatResolution(resolutions[index]), selected))
                    ApplyTargetResolution(resolutions[index].Width, resolutions[index].Height);

                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        if (resolutionSelectorDisabled)
            ImGui.EndDisabled();

        bool fullscreen = Raylib.IsWindowState(ConfigFlags.FullscreenMode);
        if (ImGui.Checkbox(Locale.GetString("fullscreen"), ref fullscreen))
            Raylib.ToggleFullscreen();

        ImGui.SeparatorText(Locale.GetString("frame-pacing"));

        ImGui.Checkbox(Locale.GetString("uncap-fps"), ref _uncappedFps);

        ImGuiExtensions.QuestionTooltip(Locale.GetString("uncap-fps-tooltip"));

        if (_uncappedFps)
            ImGui.BeginDisabled();

        ImGui.SliderInt(ImGuiExtensions.PlaceFieldLabel(Locale.GetString("frame-rate-limit"), 220f), ref _targetFps, 30, 240);

        if (_uncappedFps)
            ImGui.EndDisabled();

        ImGui.Checkbox(Locale.GetString("limit-fps-when-unfocused"), ref _limitFpsWhenUnfocused);
        ImGuiExtensions.QuestionTooltip(Locale.GetString("limit-fps-when-unfocused-tooltip"));

        if (!_limitFpsWhenUnfocused)
            ImGui.BeginDisabled();

        ImGui.SliderInt(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("unfocused-frame-rate"), 220f), ref _unfocusedFps, 1, 60);

        if (!_limitFpsWhenUnfocused)
            ImGui.EndDisabled();

        bool vsyncEnabled = Raylib.IsWindowState(ConfigFlags.VSyncHint);
        if (ImGui.Checkbox(Locale.GetString("vsync"), ref vsyncEnabled))
        {
            if (vsyncEnabled)
                Raylib.SetWindowState(ConfigFlags.VSyncHint);
            else
                Raylib.ClearWindowState(ConfigFlags.VSyncHint);
        }

        ImGui.Checkbox(Locale.GetString("use-event-based-rendering"), ref _eventBasedRenderingEnabled);
        ImGuiExtensions.QuestionTooltip(Locale.GetString("event-based-rendering-tooltip"));
    }

    private void RenderInterfaceSettings()
    {
        ImGui.SeparatorText(Locale.GetString("interface"));

        if (ImGui.BeginCombo(
                ImGuiExtensions.PlaceFieldLabel(Locale.GetString("language"), 220f),
                Locale.GetCultureDisplayName(Locale.CurrentCulture.Name)))
        {
            foreach (string culture in Locale.AvailableCultures)
            {
                bool isSelected = string.Equals(culture, Locale.CurrentCulture.Name, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(Locale.GetCultureDisplayName(culture) + "##culture", isSelected))
                    _pendingCulture = culture;

                if (isSelected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        ImGui.Spacing();

        ImGui.Checkbox(Locale.GetString("show-fps-overlay"), ref _showPerformanceOverlay);

        ImGui.Spacing();
        ImGui.Checkbox(Locale.GetString("animate-rate-bars"), ref _animateRateBars);
        ImGuiExtensions.QuestionTooltip(Locale.GetString("animate-rate-bars-tooltip"));

        ImGui.Spacing();
        ImGui.Checkbox(Locale.GetString("show-viewport-branding"), ref _showViewportBranding);

        ImGui.SliderFloat(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("branding-opacity"), 220f),
            ref _viewportBrandingOpacityPercent,
            0f,
            100f,
            "%.0f%%");
        if (ImGui.BeginCombo(
                ImGuiExtensions.PlaceFieldLabel(Locale.GetString("corner"), 220f),
                GetViewportBrandingCornerLabel(_viewportBrandingCorner)))
        {
            foreach (var corner in Enum.GetValues<ViewportBrandingCorner>())
            {
                bool isSelected = corner == _viewportBrandingCorner;
                if (ImGui.Selectable(GetViewportBrandingCornerLabel(corner), isSelected))
                    _viewportBrandingCorner = corner;

                if (isSelected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        ImGui.SliderFloat(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("offset-x"), 220f), ref _viewportBrandingOffsetX, 0f, 500f, "%.0f px");
        ImGui.SliderFloat(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("offset-y"), 220f), ref _viewportBrandingOffsetY, 0f, 500f, "%.0f px");
        ImGui.SliderFloat(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("logo-size"), 220f), ref _viewportBrandingSizePercent, 1f, 25f, "%.0f%%");

        ImGui.SeparatorText(Locale.GetString("window-layout"));
        if (ImGui.Button(Locale.GetString("save-current-layout")))
            SaveCurrentLayout();

        if (ImGui.Button(Locale.GetString("layout-reset-menu")))
            RequestLayoutReset();
    }

    private static (int Width, int Height)[] GetTargetResolutions()
    {
        return
        [
            (1280, 720),
            (1366, 768),
            (1600, 900),
            (1920, 1080),
            (2560, 1440),
            (3840, 2160)
        ];
    }

    private static int FindResolutionIndex((int Width, int Height)[] resolutions, int width, int height)
    {
        for (int index = 0; index < resolutions.Length; index++)
        {
            if (resolutions[index].Width == width && resolutions[index].Height == height)
                return index;
        }

        return -1;
    }

    private static string FormatResolution((int Width, int Height) resolution)
    {
        return $"{resolution.Width} x {resolution.Height}";
    }

    private void ApplyTargetResolution(int width, int height)
    {
        if (_resolutionConfirmationPending)
            return;

        _previousResolutionWidth = Raylib.GetScreenWidth();
        _previousResolutionHeight = Raylib.GetScreenHeight();
        Raylib.SetWindowSize(width, height);
        _resolutionChangedAt = ImGui.GetTime();
        _resolutionConfirmationPending = true;
        _requestResolutionConfirmation = true;
    }

    private void RenderResolutionConfirmationModal()
    {
        const string popupId = "Confirm Resolution Change";
        if (_requestResolutionConfirmation)
        {
            ImGui.OpenPopup(popupId);
            _requestResolutionConfirmation = false;
        }

        if (!_resolutionConfirmationPending)
            return;

        double elapsed = ImGui.GetTime() - _resolutionChangedAt;
        int secondsRemaining = Math.Max(
            0,
            (int)Math.Ceiling(ResolutionConfirmationDuration - elapsed));

        if (elapsed >= ResolutionConfirmationDuration)
        {
            RevertTargetResolution();
            ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.SetNextWindowSize(new Vector2(420, 0), ImGuiCond.Appearing);
        bool modalOpen = true;
        using var modal = ImGuiExtensions.BeginPopupModal(popupId, ref modalOpen);
        if (!modal.IsVisible)
            return;

        ImGuiExtensions.TextWrappedUnformatted(Locale.GetString("keep-resolution-prompt"));
        ImGui.Spacing();
        ImGuiExtensions.TextColoredUnformatted(
            ViewerTheme.Caution,
            Locale.GetString("reverting-in-seconds", ("seconds", secondsRemaining)));

        ImGui.Spacing();

        if (ImGui.Button(Locale.GetString("keep-resolution"), new Vector2(150, 0)))
        {
            _resolutionConfirmationPending = false;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        bool revert = ImGui.Button(Locale.GetString("revert"), new Vector2(120, 0));

        // Reverting is the safe choice if the new mode left the window unusable.
        ImGui.SetItemDefaultFocus();
        if (revert)
        {
            RevertTargetResolution();
            ImGui.CloseCurrentPopup();
        }

        if (!modalOpen && _resolutionConfirmationPending)
            RevertTargetResolution();
    }

    private void RevertTargetResolution()
    {
        Raylib.SetWindowSize(_previousResolutionWidth, _previousResolutionHeight);
        _resolutionConfirmationPending = false;
    }

    private void RenderPerformanceOverlay()
    {
        if (!_showPerformanceOverlay)
            return;

        ImGui.SetNextWindowPos(new Vector2(12, 36), ImGuiCond.Always);
        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoDecoration |
            ImGuiWindowFlags.NoInputs |
            ImGuiWindowFlags.AlwaysAutoResize |
            ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoNav;

        ImGui.Begin("Performance##performance-overlay", flags);
        ImGuiExtensions.TextDisabledUnformatted($"{ImGui.GetIO().Framerate:F1} FPS");
        ImGui.End();
    }
}
