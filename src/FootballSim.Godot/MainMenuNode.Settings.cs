using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Stage U2 Settings page: 3-tab broadcast layout (<c>Display &amp; HUD</c>, <c>Keyboard</c>,
/// <c>Gamepad</c>) using <see cref="TabRail"/>, <see cref="CycleSelector"/>, modal rebind capture,
/// and <see cref="ConfirmModal"/> for resetting bindings.
/// </summary>
public partial class MainMenuNode
{
    private CycleSelector? _devToolsSelector;

    /// <summary>Exposed for headless verification of the ShowDeveloperTools live toggle.</summary>
    internal CycleSelector? DeveloperToolsSelector => _devToolsSelector;

    internal void ShowSettings()
    {
        CloseCaptureOverlaySilent();
        _backdrop.SetClubTint(null);
        _devToolsSelector = null;

        BeginPage(
            Page.Settings,
            new FooterHintItem(InputPromptGlyph.Navigate, "Navigate / Cycle"),
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.TabPrev, "Prev Tab"),
            new FooterHintItem(InputPromptGlyph.TabNext, "Next Tab"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Back"));

        AddSubPageHeader(
            "SETTINGS",
            "Changes save automatically. Use shoulder buttons or Q / E to switch categories.",
            ShowMainMenu);

        var tabRail = new TabRail();
        tabRail.SetTabs(
            new[]
            {
                new TabRailItem("display", "Display & HUD", "sliders"),
                new TabRailItem("keyboard", "Keyboard", "contract"),
                new TabRailItem("gamepad", "Gamepad", "play")
            },
            (int)_settingsTab);
        tabRail.TabChanged += index =>
        {
            _settingsTab = (SettingsTab)Math.Clamp(index, 0, 2);
            ShowSettings();
        };
        _pageHost.AddChild(tabRail);
        _activeTabRail = tabRail;

        var scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        _pageHost.AddChild(scroll);
        UiFocusManager.SetPrimaryScrollHost(scroll);

        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", UiTheme.Card());
        scroll.AddChild(panel);

        var content = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        content.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        panel.AddChild(content);

        Control? firstFocus = _settingsTab switch
        {
            SettingsTab.DisplayAndHud => BuildDisplayAndHudTab(content),
            SettingsTab.Keyboard => BuildKeyboardSettingsTab(content),
            SettingsTab.Gamepad => BuildGamepadSettingsTab(content),
            _ => BuildDisplayAndHudTab(content)
        };

        RegisterPageFocus(firstFocus);
    }

    internal void SwitchSettingsTab(SettingsTab tab)
    {
        _settingsTab = tab;
        ShowSettings();
    }

    // -------------------------------------------------------------------------
    // Tab 1 — Display & HUD
    // -------------------------------------------------------------------------

    private Control BuildDisplayAndHudTab(VBoxContainer host)
    {
        AddSettingsSectionTitle(host, "DISPLAY & RENDERING");

        // Resolution
        var resolutionSelector = new CycleSelector { Caption = "Resolution" };
        var resLabels = new List<string>(GameSettings.Resolutions.Count);
        for (int i = 0; i < GameSettings.Resolutions.Count; i++)
        {
            Vector2I size = GameSettings.Resolutions[i];
            resLabels.Add($"{size.X} × {size.Y}");
        }
        resolutionSelector.SetItems(resLabels, GameSettings.ResolutionIndex);
        resolutionSelector.SelectedIndexChanged += index =>
        {
            GameSettings.SetResolution(index);
            GameSettings.ApplyResolution();
            GameSettings.Save();
        };
        host.AddChild(resolutionSelector);

        // Window Mode
        var windowModeSelector = new CycleSelector { Caption = "Window Mode" };
        windowModeSelector.SetItems(
            new[] { "Windowed", "Borderless Fullscreen" },
            GameSettings.BorderlessFullscreen ? 1 : 0);
        windowModeSelector.SelectedIndexChanged += index =>
        {
            GameSettings.SetBorderlessFullscreen(index == 1);
            GameSettings.ApplyResolution();
            GameSettings.Save();
        };
        host.AddChild(windowModeSelector);

        // Pitch Detail
        var pitchDetailSelector = new CycleSelector { Caption = "Pitch Detail" };
        var pitchLabels = new string[PitchDetailTiers.Length];
        for (int i = 0; i < PitchDetailTiers.Length; i++)
        {
            pitchLabels[i] = PitchDetailTiers[i].ToString();
        }
        int pitchIndex = Array.IndexOf(PitchDetailTiers, GameSettings.PitchDetail);
        pitchDetailSelector.SetItems(pitchLabels, pitchIndex >= 0 ? pitchIndex : PitchDetailTiers.Length - 1);
        pitchDetailSelector.SelectedIndexChanged += index =>
        {
            GameSettings.SetPitchDetail(PitchDetailTiers[Math.Clamp(index, 0, PitchDetailTiers.Length - 1)]);
            GameSettings.Save();
        };
        host.AddChild(pitchDetailSelector);

        AddSettingsSectionTitle(host, "MATCH HUD & OVERLAYS");

        // HUD Scale
        var hudScaleSelector = new CycleSelector { Caption = "HUD Scale" };
        var scaleLabels = new string[GameSettings.HudScaleOptions.Count];
        int scaleIndex = 1;
        for (int i = 0; i < GameSettings.HudScaleOptions.Count; i++)
        {
            float option = GameSettings.HudScaleOptions[i];
            scaleLabels[i] = GameSettings.DescribeHudScale(option);
            if (MathF.Abs(option - GameSettings.HudScale) < 0.02f)
            {
                scaleIndex = i;
            }
        }
        hudScaleSelector.SetItems(scaleLabels, scaleIndex);
        hudScaleSelector.SelectedIndexChanged += index =>
        {
            int clamped = Math.Clamp(index, 0, GameSettings.HudScaleOptions.Count - 1);
            GameSettings.SetHudScale(GameSettings.HudScaleOptions[clamped]);
            GameSettings.Save();
        };
        host.AddChild(hudScaleSelector);

        // Pitch Radar
        var radarSelector = new CycleSelector { Caption = "2D Pitch Radar" };
        radarSelector.SetItems(new[] { "Off", "On" }, GameSettings.ShowPitchRadar ? 1 : 0);
        radarSelector.SelectedIndexChanged += index =>
        {
            GameSettings.SetShowPitchRadar(index == 1);
            GameSettings.Save();
        };
        host.AddChild(radarSelector);

        // FPS Counter
        var fpsSelector = new CycleSelector { Caption = "FPS Counter" };
        fpsSelector.SetItems(new[] { "Off", "On" }, GameSettings.ShowFpsCounter ? 1 : 0);
        fpsSelector.SelectedIndexChanged += index =>
        {
            GameSettings.SetShowFpsCounter(index == 1);
            GameSettings.Save();
        };
        host.AddChild(fpsSelector);

        AddSettingsSectionTitle(host, "DEVELOPER TOOLS");

        // Developer Tools Toggle + Live Notice
        var devToolsNotice = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        devToolsNotice.AddThemeFontOverride("font", UiTheme.BodyFont);
        devToolsNotice.AddThemeFontSizeOverride("font_size", 12);

        void UpdateDevToolsNotice(bool enabled)
        {
            devToolsNotice.Text = enabled
                ? "Developer tools are ON: Debug Scenarios (One-Two 2v1), the Match Setup debug toggle, the Debug Shortcuts help tab, and F1–F8 overlays are visible."
                : "Developer tools are OFF: Debug scenarios, Match Setup debug toggle, Debug Shortcuts help tab, and F1–F8 debug overlays are hidden immediately.";
            devToolsNotice.AddThemeColorOverride("font_color", enabled ? UiPalette.AccentGold : UiPalette.TextSecondary);
        }

        var devToolsSelector = new CycleSelector { Caption = "Show Developer Tools" };
        devToolsSelector.SetItems(new[] { "Off", "On" }, GameSettings.ShowDeveloperTools ? 1 : 0);
        devToolsSelector.SelectedIndexChanged += index =>
        {
            bool enabled = index == 1;
            GameSettings.SetShowDeveloperTools(enabled);
            GameSettings.Save();
            UpdateDevToolsNotice(enabled);
            if (!enabled && _helpTab == HelpTab.DebugShortcuts)
            {
                _helpTab = HelpTab.MatchGuide;
            }
        };
        host.AddChild(devToolsSelector);
        _devToolsSelector = devToolsSelector;

        UpdateDevToolsNotice(GameSettings.ShowDeveloperTools);
        var noticeCard = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        noticeCard.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        noticeCard.AddChild(devToolsNotice);
        host.AddChild(noticeCard);

        return resolutionSelector;
    }

    // -------------------------------------------------------------------------
    // Tab 2 — Keyboard Controls
    // -------------------------------------------------------------------------

    private Control BuildKeyboardSettingsTab(VBoxContainer host)
    {
        var intro = new Label
        {
            Text = "Select any action to rebind its key. Pressing a key already in use swaps the two bindings. Arrow keys remain movement aliases.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        intro.AddThemeFontOverride("font", UiTheme.BodyFont);
        intro.AddThemeFontSizeOverride("font_size", 13);
        intro.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        host.AddChild(intro);

        (VBoxContainer left, VBoxContainer right) = AddTwoColumnGrid(host);

        Button? firstButton = null;
        int half = (ControlBindings.AllActions.Count + 1) / 2;
        for (int i = 0; i < ControlBindings.AllActions.Count; i++)
        {
            ControlAction action = ControlBindings.AllActions[i];
            ControlAction captured = action;
            VBoxContainer column = i < half ? left : right;

            Button btn = AddBindingRow(
                column,
                ControlBindings.DisplayName(action),
                ControlBindings.KeyName(GameSettings.Controls.Get(action)),
                glyph: null,
                () => OpenKeyboardCaptureModal(captured));
            firstButton ??= btn;
        }

        var footerRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        host.AddChild(footerRow);

        var resetBtn = new Button
        {
            Text = "Reset Keyboard to Defaults",
            CustomMinimumSize = new Vector2(220f, 38f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(resetBtn);
        resetBtn.Pressed += () => OpenConfirmModal(
            "Reset Keyboard Controls",
            "Restore all keyboard bindings to their default keys?",
            "Reset Defaults",
            "Cancel",
            isDestructive: true,
            () =>
            {
                GameSettings.Controls.ResetToDefaults();
                GameSettings.Save();
                ShowSettings();
            });
        footerRow.AddChild(resetBtn);

        return firstButton ?? resetBtn;
    }

    // -------------------------------------------------------------------------
    // Tab 3 — Gamepad Controls
    // -------------------------------------------------------------------------

    private Control BuildGamepadSettingsTab(VBoxContainer host)
    {
        InputDeviceFamily device = InputDeviceTracker.ActiveDevice;
        var topRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        topRow.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        host.AddChild(topRow);

        var intro = new Label
        {
            Text = "Select an action, then press any gamepad button or trigger (LT / RT). Left Stick and D-Pad remain fixed for movement & aiming.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        intro.AddThemeFontOverride("font", UiTheme.BodyFont);
        intro.AddThemeFontSizeOverride("font_size", 13);
        intro.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        topRow.AddChild(intro);

        topRow.AddChild(CreatePillBadge(
            device == InputDeviceFamily.PlayStation ? "PlayStation Glyphs" : "Xbox Glyphs",
            UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.14f),
            UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.45f),
            UiPalette.AccentPrimary));

        (VBoxContainer left, VBoxContainer right) = AddTwoColumnGrid(host);

        Button? firstButton = null;
        int half = (GamepadBindings.AllActions.Count + 1) / 2;
        for (int i = 0; i < GamepadBindings.AllActions.Count; i++)
        {
            GamepadAction action = GamepadBindings.AllActions[i];
            GamepadAction captured = action;
            VBoxContainer column = i < half ? left : right;

            GamepadBinding binding = GameSettings.Gamepad.Get(action);
            string label = FormatGamepadBindingLabel(binding, device);
            Texture2D? glyph = TryGetGamepadBindingGlyph(binding, device);

            Button btn = AddBindingRow(
                column,
                GamepadBindings.DisplayName(action),
                label,
                glyph,
                () => OpenGamepadCaptureModal(captured));
            firstButton ??= btn;
        }

        var footerRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        host.AddChild(footerRow);

        var resetBtn = new Button
        {
            Text = "Reset Gamepad to Defaults",
            CustomMinimumSize = new Vector2(220f, 38f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(resetBtn);
        resetBtn.Pressed += () => OpenConfirmModal(
            "Reset Gamepad Controls",
            "Restore all gamepad bindings to FIFA Classic defaults?",
            "Reset Defaults",
            "Cancel",
            isDestructive: true,
            () =>
            {
                GameSettings.Gamepad.ResetToDefaults();
                GameSettings.Save();
                ShowSettings();
            });
        footerRow.AddChild(resetBtn);

        return firstButton ?? resetBtn;
    }

    // -------------------------------------------------------------------------
    // Modal Rebind Capture
    // -------------------------------------------------------------------------

    private void OpenKeyboardCaptureModal(ControlAction action)
    {
        _awaitingBinding = action;
        _awaitingGamepadBinding = null;
        _captureTitle.Text = "REBIND KEYBOARD";
        _captureSubtitle.Text = ControlBindings.DisplayName(action);
        _captureHint.Text = "Press any key… (Esc to cancel)";
        _captureOverlay.Visible = true;
        UiFocusManager.PushModal(_captureOverlay, _captureCancelButton);
    }

    private void OpenGamepadCaptureModal(GamepadAction action)
    {
        _awaitingGamepadBinding = action;
        _awaitingBinding = null;
        _captureTitle.Text = "REBIND GAMEPAD";
        _captureSubtitle.Text = GamepadBindings.DisplayName(action);
        _captureHint.Text = "Press any gamepad button or trigger (LT / RT)… (Esc or Start to cancel)";
        _captureOverlay.Visible = true;
        UiFocusManager.PushModal(_captureOverlay, _captureCancelButton);
    }

    private void CancelCaptureOverlay()
    {
        CloseCaptureOverlaySilent();
    }

    private void CloseCaptureOverlaySilent()
    {
        bool wasOpen = _captureOverlay is not null && _captureOverlay.Visible;
        _awaitingBinding = null;
        _awaitingGamepadBinding = null;
        if (wasOpen)
        {
            _captureOverlay!.Visible = false;
            UiFocusManager.PopModal(_captureOverlay);
        }
    }

    private void HandleKeyboardBindingInput(ControlAction action, InputEvent @event)
    {
        if (@event is not InputEventKey keyEvent || !keyEvent.Pressed || keyEvent.Echo)
        {
            return;
        }

        if (keyEvent.Keycode == Key.Escape)
        {
            CloseCaptureOverlaySilent();
        }
        else
        {
            GameSettings.Controls.Assign(action, keyEvent.Keycode);
            GameSettings.Save();
            CloseCaptureOverlaySilent();
            ShowSettings();
        }

        GetViewport()?.SetInputAsHandled();
    }

    private void HandleGamepadBindingInput(GamepadAction action, InputEvent @event)
    {
        if (@event is InputEventKey keyEvent && keyEvent.Pressed && !keyEvent.Echo &&
            keyEvent.Keycode == Key.Escape)
        {
            CloseCaptureOverlaySilent();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (@event is InputEventJoypadButton buttonEvent && buttonEvent.Pressed)
        {
            if (buttonEvent.ButtonIndex == JoyButton.Start)
            {
                CloseCaptureOverlaySilent();
                GetViewport()?.SetInputAsHandled();
                return;
            }

            // The D-pad is a fixed movement control; do not let an action steal it.
            if (buttonEvent.ButtonIndex is JoyButton.DpadUp or JoyButton.DpadDown or
                JoyButton.DpadLeft or JoyButton.DpadRight)
            {
                return;
            }

            GameSettings.Gamepad.Assign(action, GamepadBinding.FromButton(buttonEvent.ButtonIndex));
            GameSettings.Save();
            CloseCaptureOverlaySilent();
            ShowSettings();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        if (@event is InputEventJoypadMotion motion &&
            motion.Axis is JoyAxis.TriggerLeft or JoyAxis.TriggerRight &&
            MathF.Abs(motion.AxisValue) > 0.5f)
        {
            GameSettings.Gamepad.Assign(action, GamepadBinding.FromAxis(motion.Axis));
            GameSettings.Save();
            CloseCaptureOverlaySilent();
            ShowSettings();
            GetViewport()?.SetInputAsHandled();
        }
    }

    // -------------------------------------------------------------------------
    // Settings Layout Helpers
    // -------------------------------------------------------------------------

    private static void AddSettingsSectionTitle(VBoxContainer host, string titleText)
    {
        var label = new Label { Text = titleText };
        UiTheme.ApplyDisplayFont(label, 18);
        label.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        host.AddChild(label);
    }

    private static (VBoxContainer Left, VBoxContainer Right) AddTwoColumnGrid(VBoxContainer host)
    {
        var columns = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        columns.AddThemeConstantOverride("separation", UiPalette.SpaceLg);
        host.AddChild(columns);

        var left = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        left.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        var right = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        right.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        columns.AddChild(left);
        columns.AddChild(right);

        return (left, right);
    }

    private static Button AddBindingRow(
        VBoxContainer column,
        string actionName,
        string bindingText,
        Texture2D? glyph,
        Action onPressed)
    {
        var rowCard = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        rowCard.AddThemeStyleboxOverride("panel", UiTheme.TableRowOdd());
        column.AddChild(rowCard);

        var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        rowCard.AddChild(row);

        var label = new Label
        {
            Text = actionName,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        label.AddThemeFontOverride("font", UiTheme.BodyMedium);
        label.AddThemeFontSizeOverride("font_size", 14);
        label.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        row.AddChild(label);

        var button = new Button
        {
            Text = bindingText,
            Icon = glyph,
            CustomMinimumSize = new Vector2(128f, 34f),
            FocusMode = FocusModeEnum.All,
            ExpandIcon = false
        };
        UiTheme.ApplySecondaryButton(button);
        button.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        button.AddThemeFontSizeOverride("font_size", 13);
        button.Pressed += onPressed;
        row.AddChild(button);

        return button;
    }
}
