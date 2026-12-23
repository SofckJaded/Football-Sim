using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.Core;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.Scenarios;
using FootballSim.Training;
using FootballSim.World.Career;
using FootballSim.World.Data;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Start-up broadcast menu built on the Modern Broadcast Slate design system (<c>Ui/</c>):
/// split-screen Main Menu with contextual preview card, Practice &amp; Drills, 3-tab Settings,
/// Controls &amp; Help, and Match Setup (bridged cleanly with <see cref="CycleSelector"/> until Stage U3).
/// </summary>
public partial class MainMenuNode : Control
{
    internal enum Page
    {
        Main,
        MatchSetup,
        Practice,
        Settings,
        Help,
        Debug
    }

    internal enum SettingsTab
    {
        DisplayAndHud,
        Keyboard,
        Gamepad
    }

    internal enum HelpTab
    {
        Gamepad,
        Keyboard,
        MatchGuide,
        DebugShortcuts
    }

    private enum MainPreviewKind
    {
        ContinueCareer,
        QuickMatch,
        CareerMode,
        Practice,
        Settings,
        Help,
        DebugScenarios,
        Quit
    }

    /// <summary>Display order of the persisted pitch detail tiers in Settings.</summary>
    private static readonly PitchQuality[] PitchDetailTiers =
    {
        PitchQuality.Low,
        PitchQuality.Medium,
        PitchQuality.High
    };

    private BroadcastBackdrop _backdrop = null!;
    private MarginContainer _bodyMargin = null!;
    private VBoxContainer _pageHost = null!;
    private FooterHintBar _footerHintBar = null!;
    private ConfirmModal _confirmModal = null!;

    // Rebind capture modal (pushed onto UiFocusManager while awaiting a key or gamepad input).
    private Control _captureOverlay = null!;
    private Label _captureTitle = null!;
    private Label _captureSubtitle = null!;
    private Label _captureHint = null!;
    private Button _captureCancelButton = null!;

    // Main-menu contextual preview host.
    private LiquidGlassPanel? _showcasePanel;
    private VBoxContainer? _previewHost;
    private MainPreviewKind _activePreview = MainPreviewKind.QuickMatch;

    // Active page & tab state.
    private Page _page = Page.Main;
    private SettingsTab _settingsTab = SettingsTab.DisplayAndHud;
    private HelpTab _helpTab = HelpTab.Gamepad;
    private ControlAction? _awaitingBinding;
    private GamepadAction? _awaitingGamepadBinding;

    // Tracked tabs & nav buttons for programmatic verification and focus management.
    private TabRail? _activeTabRail;
    private Button? _debugScenarioButton;
    private Action? _pendingConfirmAction;

    /// <summary>Current active page (exposed for headless UI verification).</summary>
    internal Page CurrentPage => _page;

    /// <summary>Current active Settings tab (exposed for headless UI verification).</summary>
    internal SettingsTab CurrentSettingsTab => _settingsTab;

    /// <summary>Current active Help tab (exposed for headless UI verification).</summary>
    internal HelpTab CurrentHelpTab => _helpTab;

    /// <summary>Active <see cref="TabRail"/> on Settings or Help pages (exposed for verification).</summary>
    internal TabRail? ActiveTabRail => _activeTabRail;

    /// <summary>Whether the Developer Utility Strip button is currently mounted on Main Menu.</summary>
    internal bool HasVisibleDebugScenarioButton =>
        _debugScenarioButton is not null &&
        GodotObject.IsInstanceValid(_debugScenarioButton) &&
        _debugScenarioButton.IsVisibleInTree();

    /// <summary>Shared confirmation modal (exposed for headless UI verification).</summary>
    internal ConfirmModal SharedConfirmModal => _confirmModal;

    public override void _Ready()
    {
        GameSettings.Load();
        GameSettings.ApplyResolution();
        UiInputRouter.EnsureUiActionsRegistered();
        UiTheme.ApplyTo(this);

        BuildChrome();
        if (GameSession.OpenMatchSetupOnMenuLoad)
        {
            GameSession.OpenMatchSetupOnMenuLoad = false;
            ShowMatchSetup();
        }
        else if (GameSession.OpenDebugMenuOnMenuLoad)
        {
            GameSession.OpenDebugMenuOnMenuLoad = false;
            ShowDebugMenu();
        }
        else
        {
            ShowMainMenu();
        }
    }

    public override void _EnterTree()
    {
        InputDeviceTracker.DeviceChanged += OnInputDeviceChanged;
    }

    public override void _ExitTree()
    {
        InputDeviceTracker.DeviceChanged -= OnInputDeviceChanged;
        UiFocusManager.Reset();
    }

    public override void _Input(InputEvent @event)
    {
        if (_awaitingGamepadBinding is GamepadAction gamepadAction)
        {
            HandleGamepadBindingInput(gamepadAction, @event);
            return;
        }

        if (_awaitingBinding is ControlAction keyAction)
        {
            HandleKeyboardBindingInput(keyAction, @event);
            return;
        }

        // Let active modals (e.g. ConfirmModal) handle cancel/navigation themselves.
        if (UiFocusManager.ModalDepth > 0)
        {
            return;
        }

        if (@event.IsActionPressed("ui_cancel", allowEcho: false) && _page != Page.Main)
        {
            ShowMainMenu();
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void OnInputDeviceChanged(InputDeviceFamily _)
    {
        if (_page == Page.Main && _activePreview is MainPreviewKind.Settings or MainPreviewKind.Help)
        {
            RenderMainPreview(_activePreview);
        }
        else if (_page == Page.Settings && _settingsTab == SettingsTab.Gamepad && _awaitingGamepadBinding is null)
        {
            ShowSettings();
        }
        else if (_page == Page.Help && _helpTab == HelpTab.Gamepad)
        {
            ShowHelp();
        }
    }

    // -------------------------------------------------------------------------
    // Root broadcast chrome (2D backdrop, content region, footer bar, modals)
    // -------------------------------------------------------------------------

    private void BuildChrome()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _backdrop = new BroadcastBackdrop();
        AddChild(_backdrop);

        var rootStack = new VBoxContainer();
        rootStack.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        rootStack.AddThemeConstantOverride("separation", 0);
        AddChild(rootStack);

        _bodyMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _bodyMargin.AddThemeConstantOverride("margin_left", 44);
        _bodyMargin.AddThemeConstantOverride("margin_right", 44);
        _bodyMargin.AddThemeConstantOverride("margin_top", 28);
        _bodyMargin.AddThemeConstantOverride("margin_bottom", 20);
        rootStack.AddChild(_bodyMargin);

        _pageHost = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _pageHost.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        _bodyMargin.AddChild(_pageHost);

        _footerHintBar = new FooterHintBar();
        rootStack.AddChild(_footerHintBar);

        _confirmModal = new ConfirmModal();
        _confirmModal.Confirmed += () =>
        {
            Action? action = _pendingConfirmAction;
            _pendingConfirmAction = null;
            action?.Invoke();
        };
        _confirmModal.Cancelled += () => _pendingConfirmAction = null;
        AddChild(_confirmModal);

        BuildCaptureOverlay();
    }

    private void BuildCaptureOverlay()
    {
        _captureOverlay = new Control
        {
            Visible = false,
            MouseFilter = MouseFilterEnum.Stop,
            ProcessMode = ProcessModeEnum.Always
        };
        _captureOverlay.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var scrim = new ColorRect
        {
            Color = UiPalette.ModalScrim,
            MouseFilter = MouseFilterEnum.Stop
        };
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _captureOverlay.AddChild(scrim);

        var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _captureOverlay.AddChild(center);

        var panel = new PanelContainer { CustomMinimumSize = new Vector2(460f, 0f) };
        panel.AddThemeStyleboxOverride("panel", UiTheme.ModalPanel());
        center.AddChild(panel);

        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        panel.AddChild(stack);

        _captureTitle = new Label
        {
            Text = "REBIND CONTROL",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        UiTheme.ApplyDisplayFont(_captureTitle, 28);
        _captureTitle.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        stack.AddChild(_captureTitle);

        _captureSubtitle = new Label
        {
            Text = string.Empty,
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _captureSubtitle.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        _captureSubtitle.AddThemeFontSizeOverride("font_size", 16);
        _captureSubtitle.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        stack.AddChild(_captureSubtitle);

        _captureHint = new Label
        {
            Text = "Press any key… (Esc to cancel)",
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _captureHint.AddThemeFontOverride("font", UiTheme.BodyFont);
        _captureHint.AddThemeFontSizeOverride("font_size", 14);
        _captureHint.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        stack.AddChild(_captureHint);

        var cancelRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        stack.AddChild(cancelRow);

        _captureCancelButton = new Button
        {
            Text = "Cancel",
            CustomMinimumSize = new Vector2(140f, 38f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(_captureCancelButton);
        _captureCancelButton.Pressed += CancelCaptureOverlay;
        cancelRow.AddChild(_captureCancelButton);

        AddChild(_captureOverlay);
    }

    private void OpenConfirmModal(
        string title,
        string message,
        string confirmLabel,
        string cancelLabel,
        bool isDestructive,
        Action onConfirm)
    {
        _pendingConfirmAction = onConfirm;
        _confirmModal.Open(title, message, confirmLabel, cancelLabel, isDestructive);
    }

    private void BeginPage(Page page, params FooterHintItem[] footerHints)
    {
        _page = page;
        _activeTabRail = null;
        _debugScenarioButton = null;
        _showcasePanel = null;
        _previewHost = null;
        UiFocusManager.SetPrimaryScrollHost(null);

        foreach (Node child in _pageHost.GetChildren())
        {
            _pageHost.RemoveChild(child);
            child.QueueFree();
        }

        _footerHintBar.SetHints(footerHints);
        _footerHintBar.SetRightMetaText(
            GameSettings.ShowDeveloperTools ? $"DEV BUILD · AI {SimulationVersion.AiBehaviour}" : null,
            UiPalette.WithAlpha(UiPalette.AccentGold, 0.72f));
    }

    private void RegisterPageFocus(Control? initialFocus = null)
    {
        UiFocusManager.SetPrimaryRoot(_pageHost, initialFocus);
        UiFocusManager.EnsureFocus(_pageHost, immediate: false);
    }

    // -------------------------------------------------------------------------
    // Main Menu — Split-Screen Broadcast Layout
    // -------------------------------------------------------------------------

    internal void ShowMainMenu()
    {
        CloseCaptureOverlaySilent();
        _backdrop.SetClubTint(null);

        BeginPage(
            Page.Main,
            new FooterHintItem(InputPromptGlyph.Navigate, "Navigate"),
            new FooterHintItem(InputPromptGlyph.Accept, "Select"));

        var split = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        split.AddThemeConstantOverride("separation", 40);
        _pageHost.AddChild(split);

        // --- Left Editorial Navigation Rail (~36% width, zero box clutter) ---
        var leftRail = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.36f,
            CustomMinimumSize = new Vector2(330f, 0f)
        };
        leftRail.AddThemeConstantOverride("separation", 4);
        split.AddChild(leftRail);

        leftRail.AddChild(BuildTitleLockup());

        leftRail.AddChild(new Control { CustomMinimumSize = new Vector2(0f, 24f) });

        Button? firstFocus = null;

        // Elevated "Continue Career" hero item when an active career or disk save exists.
        CareerSummaryData? continueSummary = ResolveContinueCareerSummary();
        if (continueSummary is not null)
        {
            Button continueBtn = CreateContinueCareerHeroCard(continueSummary);
            leftRail.AddChild(continueBtn);
            firstFocus ??= continueBtn;
            leftRail.AddChild(new Control { CustomMinimumSize = new Vector2(0f, 8f) });
        }

        Button quickMatchBtn = CreateNavItem(
            "QUICK MATCH",
            "Pick clubs, tactics & kick off",
            "play",
            MainPreviewKind.QuickMatch,
            ShowMatchSetup);
        leftRail.AddChild(quickMatchBtn);
        firstFocus ??= quickMatchBtn;

        leftRail.AddChild(CreateNavItem(
            "CAREER MODE",
            continueSummary is not null ? "Manage saves or start a new career" : "Begin a player career across 6 divisions",
            "trophy",
            MainPreviewKind.CareerMode,
            OpenCareer));

        leftRail.AddChild(CreateNavItem(
            "PRACTICE & DRILLS",
            "Free training pitch & skill drills",
            "target",
            MainPreviewKind.Practice,
            ShowPractice));

        leftRail.AddChild(CreateNavItem(
            "SETTINGS",
            "Display, HUD scale & controls",
            "sliders",
            MainPreviewKind.Settings,
            ShowSettings));

        leftRail.AddChild(CreateNavItem(
            "CONTROLS & HELP",
            "Gamepad, keyboard & match guide",
            "help",
            MainPreviewKind.Help,
            OpenHelp));

        // Flexible spacer pushing aligned utility links cleanly to the bottom of the rail.
        leftRail.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });

        leftRail.AddChild(new ColorRect
        {
            Color = UiPalette.BorderSubtle,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        });
        leftRail.AddChild(new Control { CustomMinimumSize = new Vector2(0f, 6f) });

        if (GameSettings.ShowDeveloperTools)
        {
            leftRail.AddChild(BuildDeveloperUtilityButton());
        }

        leftRail.AddChild(CreateQuitButton());

        // --- Right Liquid Glass Broadcast Showcase (~64% width, sharp 2px framing) ---
        _showcasePanel = new LiquidGlassPanel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.64f
        };
        _showcasePanel.SetPadding(30, 30, 24, 22);
        split.AddChild(_showcasePanel);

        _previewHost = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _previewHost.AddThemeConstantOverride("separation", 18);
        _showcasePanel.AddContent(_previewHost);

        MainPreviewKind initialPreview = continueSummary is not null
            ? MainPreviewKind.ContinueCareer
            : MainPreviewKind.QuickMatch;
        RenderMainPreview(initialPreview);

        RegisterPageFocus(firstFocus);
    }

    private Control BuildTitleLockup()
    {
        var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 14);

        var accentBar = new ColorRect
        {
            Color = UiPalette.AccentPrimary,
            CustomMinimumSize = new Vector2(4f, 54f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        row.AddChild(accentBar);

        var titleCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        titleCol.AddThemeConstantOverride("separation", 2);
        row.AddChild(titleCol);

        var title = new Label { Text = "FOOTBALL SIMULATION" };
        UiTheme.ApplyDisplayFont(title, 42);
        title.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        titleCol.AddChild(title);

        var edition = new Label { Text = "TACTICAL FOOTBALL ENGINE" };
        edition.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        edition.AddThemeFontSizeOverride("font_size", 11);
        edition.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        titleCol.AddChild(edition);

        return row;
    }

    private Button CreateContinueCareerHeroCard(CareerSummaryData summary)
    {
        var button = new Button
        {
            FocusMode = FocusModeEnum.All,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 70f)
        };

        var idleStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.14f),
            BorderColor = UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.55f),
            BorderWidthLeft = 3,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1
        };
        idleStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var activeStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceActiveLight,
            BorderColor = UiPalette.AccentPrimary,
            BorderWidthLeft = 4,
            BorderWidthTop = 0,
            BorderWidthRight = 0,
            BorderWidthBottom = 0
        };
        activeStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var pressedStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceActiveLight, 0.85f),
            BorderColor = UiPalette.AccentPrimary,
            BorderWidthLeft = 4
        };
        pressedStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var hoverStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.22f),
            BorderColor = UiPalette.AccentPrimary,
            BorderWidthLeft = 3,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1
        };
        hoverStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        button.AddThemeStyleboxOverride("normal", idleStyle);
        button.AddThemeStyleboxOverride("hover", hoverStyle);
        button.AddThemeStyleboxOverride("pressed", pressedStyle);
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        var pad = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
        pad.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        pad.AddThemeConstantOverride("margin_left", 16);
        pad.AddThemeConstantOverride("margin_right", 14);
        pad.AddThemeConstantOverride("margin_top", 8);
        pad.AddThemeConstantOverride("margin_bottom", 8);
        button.AddChild(pad);

        var content = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        content.AddThemeConstantOverride("separation", 12);
        pad.AddChild(content);

        if (summary.ClubId.HasValue && summary.PrimaryColor.HasValue && summary.SecondaryColor.HasValue)
        {
            var crest = new ClubCrestControl();
            crest.SetClub(
                summary.ClubId.Value,
                summary.ClubName,
                summary.ClubShortCode ?? "CLB",
                summary.PrimaryColor.Value,
                summary.SecondaryColor.Value,
                displaySize: 42);
            content.AddChild(crest);
        }
        else
        {
            content.AddChild(CreateIconBadge("trophy", 24, UiPalette.AccentPrimary));
        }

        var textCol = new VBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        textCol.AddThemeConstantOverride("separation", 1);
        content.AddChild(textCol);

        var eyebrow = new Label { Text = "CONTINUE CAREER", MouseFilter = MouseFilterEnum.Ignore };
        eyebrow.AddThemeFontOverride("font", UiTheme.BodyBold);
        eyebrow.AddThemeFontSizeOverride("font_size", 10);
        eyebrow.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        textCol.AddChild(eyebrow);

        var headline = new Label
        {
            Text = $"{summary.PlayerName} · {summary.ClubName}",
            MouseFilter = MouseFilterEnum.Ignore,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        UiTheme.ApplyDisplayFont(headline, 20);
        headline.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        textCol.AddChild(headline);

        var meta = new Label
        {
            Text = $"Season {summary.Season} · Week {summary.Week}",
            MouseFilter = MouseFilterEnum.Ignore
        };
        meta.AddThemeFontOverride("font", UiTheme.BodyFont);
        meta.AddThemeFontSizeOverride("font_size", 11);
        meta.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        textCol.AddChild(meta);

        Color darkInk = new(0.03f, 0.05f, 0.08f, 1f);
        Color darkMuted = new(0.24f, 0.30f, 0.38f, 1f);
        Color darkEmerald = new(0.05f, 0.48f, 0.28f, 1f);

        void RefreshState()
        {
            bool active = button.HasFocus();
            button.AddThemeStyleboxOverride("normal", active ? activeStyle : idleStyle);
            button.AddThemeStyleboxOverride("hover", active ? activeStyle : hoverStyle);
            eyebrow.AddThemeColorOverride("font_color", active ? darkEmerald : UiPalette.AccentPrimary);
            headline.AddThemeColorOverride("font_color", active ? darkInk : UiPalette.TextPrimary);
            meta.AddThemeColorOverride("font_color", active ? darkMuted : UiPalette.TextSecondary);
        }

        button.FocusEntered += () => { RefreshState(); RenderMainPreview(MainPreviewKind.ContinueCareer); };
        button.FocusExited += RefreshState;
        button.MouseEntered += () =>
        {
            if (UiFocusManager.ModalDepth == 0 && !button.HasFocus())
            {
                button.GrabFocus();
            }
        };
        button.Pressed += () => ContinueCareer(summary);
        return button;
    }

    private Button CreateNavItem(
        string title,
        string caption,
        string iconName,
        MainPreviewKind previewKind,
        Action onPressed)
    {
        var button = new Button
        {
            FocusMode = FocusModeEnum.All,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 54f)
        };

        var idleStyle = new StyleBoxFlat
        {
            BgColor = new Color(0f, 0f, 0f, 0f),
            BorderColor = new Color(0f, 0f, 0f, 0f)
        };
        idleStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var activeStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceActiveLight,
            BorderColor = UiPalette.AccentPrimary,
            BorderWidthLeft = 4,
            BorderWidthTop = 0,
            BorderWidthRight = 0,
            BorderWidthBottom = 0
        };
        activeStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var pressedStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceActiveLight, 0.84f),
            BorderColor = UiPalette.AccentPrimary,
            BorderWidthLeft = 4
        };
        pressedStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var hoverStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceHover, 0.45f),
            BorderColor = new Color(0f, 0f, 0f, 0f)
        };
        hoverStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        // The solid liquid-white plate + 4px emerald tick tracks focus exclusively so only ONE item
        // is ever highlighted white at any moment (mouse hover moves focus cleanly to the hovered row).
        button.AddThemeStyleboxOverride("normal", idleStyle);
        button.AddThemeStyleboxOverride("hover", hoverStyle);
        button.AddThemeStyleboxOverride("pressed", pressedStyle);
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        var pad = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
        pad.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        pad.AddThemeConstantOverride("margin_left", 16);
        pad.AddThemeConstantOverride("margin_right", 14);
        pad.AddThemeConstantOverride("margin_top", 6);
        pad.AddThemeConstantOverride("margin_bottom", 6);
        button.AddChild(pad);

        var row = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        row.AddThemeConstantOverride("separation", 14);
        pad.AddChild(row);

        var iconRect = new TextureRect
        {
            Texture = UiIcons.GetIcon(iconName),
            CustomMinimumSize = new Vector2(18f, 18f),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            TextureFilter = TextureFilterEnum.LinearWithMipmaps,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            Modulate = UiPalette.TextSecondary,
            MouseFilter = MouseFilterEnum.Ignore
        };
        row.AddChild(iconRect);

        var textCol = new VBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        textCol.AddThemeConstantOverride("separation", 0);
        row.AddChild(textCol);

        var titleLabel = new Label
        {
            Text = title,
            MouseFilter = MouseFilterEnum.Ignore
        };
        UiTheme.ApplyDisplayFont(titleLabel, 22);
        titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        textCol.AddChild(titleLabel);

        var captionLabel = new Label
        {
            Text = caption,
            MouseFilter = MouseFilterEnum.Ignore,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        captionLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        captionLabel.AddThemeFontSizeOverride("font_size", 11);
        captionLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        textCol.AddChild(captionLabel);

        var chevron = new TextureRect
        {
            Texture = UiIcons.GetIcon("chevron-right"),
            CustomMinimumSize = new Vector2(14f, 14f),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            TextureFilter = TextureFilterEnum.LinearWithMipmaps,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            Modulate = new Color(1f, 1f, 1f, 0f),
            MouseFilter = MouseFilterEnum.Ignore
        };
        row.AddChild(chevron);

        Color darkInk = new(0.03f, 0.05f, 0.08f, 1f);
        Color darkMuted = new(0.24f, 0.30f, 0.38f, 1f);

        void RefreshHighlight()
        {
            bool active = button.HasFocus();
            button.AddThemeStyleboxOverride("normal", active ? activeStyle : idleStyle);
            button.AddThemeStyleboxOverride("hover", active ? activeStyle : hoverStyle);
            iconRect.Modulate = active ? darkInk : UiPalette.TextSecondary;
            titleLabel.AddThemeColorOverride("font_color", active ? darkInk : UiPalette.TextPrimary);
            captionLabel.AddThemeColorOverride("font_color", active ? darkMuted : UiPalette.TextMuted);
            chevron.Modulate = active ? darkInk : new Color(1f, 1f, 1f, 0f);
        }

        button.FocusEntered += () =>
        {
            RefreshHighlight();
            RenderMainPreview(previewKind);
        };
        button.FocusExited += RefreshHighlight;
        button.MouseEntered += () =>
        {
            if (UiFocusManager.ModalDepth == 0 && !button.HasFocus())
            {
                button.GrabFocus();
            }
        };
        button.Pressed += onPressed;
        return button;
    }

    private Button BuildDeveloperUtilityButton()
    {
        Button btn = CreateRailUtilityButton(
            "Debug",
            "wrench",
            UiPalette.AccentGold,
            MainPreviewKind.DebugScenarios,
            ShowDebugMenu);
        _debugScenarioButton = btn;
        return btn;
    }

    private Button CreateQuitButton()
    {
        return CreateRailUtilityButton(
            "Quit Game",
            "exit",
            UiPalette.TextSecondary,
            MainPreviewKind.Quit,
            () => OpenConfirmModal(
                "Quit Game",
                "Exit Football Simulation and return to desktop?",
                "Quit",
                "Cancel",
                isDestructive: true,
                () => GetTree().Quit()));
    }

    /// <summary>
    /// Slim utility button aligned identically to the main left-rail items (exact same 16px left inset).
    /// </summary>
    private Button CreateRailUtilityButton(
        string text,
        string iconName,
        Color iconColor,
        MainPreviewKind previewKind,
        Action onPressed)
    {
        var btn = new Button
        {
            Text = text,
            Icon = UiIcons.GetIcon(iconName),
            Alignment = HorizontalAlignment.Left,
            FocusMode = FocusModeEnum.All,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 36f)
        };

        var normal = new StyleBoxFlat
        {
            BgColor = new Color(0f, 0f, 0f, 0f),
            ContentMarginLeft = 16,
            ContentMarginRight = 14,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        normal.SetCornerRadiusAll(UiPalette.RadiusMd);

        var hover = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceHover, 0.72f),
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = 16,
            ContentMarginRight = 14,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        hover.SetBorderWidthAll(1);
        hover.SetCornerRadiusAll(UiPalette.RadiusMd);

        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", hover);
        btn.AddThemeStyleboxOverride("pressed", hover);
        btn.AddThemeStyleboxOverride("focus", UiTheme.FocusRing());
        btn.AddThemeFontOverride("font", UiTheme.BodyMedium);
        btn.AddThemeFontSizeOverride("font_size", 13);
        btn.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        btn.AddThemeColorOverride("font_hover_color", UiPalette.TextPrimary);
        btn.AddThemeColorOverride("font_focus_color", UiPalette.TextPrimary);
        btn.AddThemeColorOverride("icon_normal_color", iconColor);
        btn.AddThemeColorOverride("icon_hover_color", UiPalette.TextPrimary);
        btn.AddThemeColorOverride("icon_focus_color", UiPalette.TextPrimary);
        btn.AddThemeConstantOverride("icon_max_width", 16);
        btn.AddThemeConstantOverride("h_separation", 14);

        btn.FocusEntered += () => RenderMainPreview(previewKind);
        btn.MouseEntered += () =>
        {
            if (UiFocusManager.ModalDepth == 0 && !btn.HasFocus())
            {
                btn.GrabFocus();
            }
        };
        btn.Pressed += onPressed;
        return btn;
    }

    // -------------------------------------------------------------------------
    // Contextual Liquid Glass Showcase (Right Column of Main Menu)
    // -------------------------------------------------------------------------

    private void RenderMainPreview(MainPreviewKind kind)
    {
        _activePreview = kind;
        if (_previewHost is null || !GodotObject.IsInstanceValid(_previewHost))
        {
            return;
        }

        foreach (Node child in _previewHost.GetChildren())
        {
            _previewHost.RemoveChild(child);
            child.QueueFree();
        }

        switch (kind)
        {
            case MainPreviewKind.ContinueCareer:
                BuildCareerPreviewCard(_previewHost, isContinueHero: true);
                break;
            case MainPreviewKind.QuickMatch:
                BuildQuickMatchPreviewCard(_previewHost);
                break;
            case MainPreviewKind.CareerMode:
                BuildCareerPreviewCard(_previewHost, isContinueHero: false);
                break;
            case MainPreviewKind.Practice:
                BuildPracticePreviewCard(_previewHost);
                break;
            case MainPreviewKind.Settings:
                BuildSettingsPreviewCard(_previewHost);
                break;
            case MainPreviewKind.Help:
                BuildHelpPreviewCard(_previewHost);
                break;
            case MainPreviewKind.DebugScenarios:
                BuildDebugScenarioPreviewCard(_previewHost);
                break;
            case MainPreviewKind.Quit:
                BuildQuitPreviewCard(_previewHost);
                break;
        }
    }

    private static Control CreateHairlineDivider() => new ColorRect
    {
        Color = UiPalette.BorderSubtle,
        CustomMinimumSize = new Vector2(0f, 1f),
        SizeFlagsHorizontal = SizeFlags.ExpandFill,
        MouseFilter = MouseFilterEnum.Ignore
    };

    private static void AddShowcaseFooterNote(VBoxContainer host, string iconName, string text)
    {
        host.AddChild(CreateHairlineDivider());

        var footerRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Begin };
        footerRow.AddThemeConstantOverride("separation", 10);
        host.AddChild(footerRow);

        footerRow.AddChild(CreateIconBadge(iconName, 15, UiPalette.AccentPrimary));

        var note = new Label
        {
            Text = text,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        note.AddThemeFontOverride("font", UiTheme.BodyMedium);
        note.AddThemeFontSizeOverride("font_size", 12);
        note.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        footerRow.AddChild(note);
    }

    private static Control CreateCleanSpecCell(string labelText, string valueText)
    {
        var stack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", 3);

        var label = new Label { Text = labelText };
        label.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        label.AddThemeFontSizeOverride("font_size", 10);
        label.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        stack.AddChild(label);

        var value = new Label
        {
            Text = valueText,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        value.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        value.AddThemeFontSizeOverride("font_size", 14);
        value.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        stack.AddChild(value);

        return stack;
    }

    /// <summary>Clean dark-glass rating tag (neutral obsidian glass + crisp gold numeral, never muddy brown).</summary>
    private static Control CreateRatingTag(string? ovrNumber, string? suffix)
    {
        var panel = new PanelContainer { SizeFlagsVertical = SizeFlags.ShrinkCenter };
        var style = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.72f),
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = 9,
            ContentMarginRight = 9,
            ContentMarginTop = 3,
            ContentMarginBottom = 3
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(UiPalette.RadiusSm);
        panel.AddThemeStyleboxOverride("panel", style);

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("separation", 5);
        panel.AddChild(row);

        if (!string.IsNullOrEmpty(ovrNumber))
        {
            var ovrPrefix = new Label { Text = "OVR" };
            ovrPrefix.AddThemeFontOverride("font", UiTheme.BodySemiBold);
            ovrPrefix.AddThemeFontSizeOverride("font_size", 10);
            ovrPrefix.AddThemeColorOverride("font_color", UiPalette.TextMuted);
            row.AddChild(ovrPrefix);

            var num = new Label { Text = ovrNumber };
            num.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
            num.AddThemeFontSizeOverride("font_size", 12);
            num.AddThemeColorOverride("font_color", UiPalette.AccentGold);
            row.AddChild(num);
        }

        if (!string.IsNullOrEmpty(suffix))
        {
            var suf = new Label { Text = suffix };
            suf.AddThemeFontOverride("font", UiTheme.BodySemiBold);
            suf.AddThemeFontSizeOverride("font_size", 10);
            suf.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            row.AddChild(suf);
        }

        return panel;
    }

    private void BuildQuickMatchPreviewCard(VBoxContainer host)
    {
        bool worldReady = QuickMatchWorld.TryEnsureLoaded(out _);
        QuickMatchClubEntry? home = worldReady ? QuickMatchWorld.FindClub(GameSettings.HomeClubId) : null;
        QuickMatchClubEntry? away = worldReady ? QuickMatchWorld.FindClub(GameSettings.AwayClubId) : null;

        Color homePrimary = home is not null ? UiPalette.FromRgb(home.PrimaryColor) : UiPalette.GenericHomePrimary;
        Color homeSecondary = home is not null ? UiPalette.FromRgb(home.SecondaryColor) : UiPalette.GenericHomeSecondary;
        Color awayPrimary = away is not null ? UiPalette.FromRgb(away.PrimaryColor) : UiPalette.GenericAwayPrimary;
        Color awaySecondary = away is not null ? UiPalette.FromRgb(away.SecondaryColor) : UiPalette.GenericAwaySecondary;

        _backdrop.SetClubTint(homePrimary, awayPrimary);
        _showcasePanel?.SetAccentTints(homePrimary, awayPrimary, washStrength: 0.19f, topStripePx: 2f);

        // Top broadcast metadata line
        var topMeta = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        host.AddChild(topMeta);

        var eyebrow = new Label { Text = "QUICK MATCH  //  NEXT FIXTURE" };
        eyebrow.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        eyebrow.AddThemeFontSizeOverride("font_size", 11);
        eyebrow.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        topMeta.AddChild(eyebrow);

        topMeta.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        string tierTag = home is not null && away is not null
            ? (home.Tier == away.Tier ? $"DIVISION {home.Tier}" : $"DIV {home.Tier} vs DIV {away.Tier}")
            : "EXHIBITION";
        topMeta.AddChild(CreateRatingTag(null, tierTag));

        // Matchup crests & club lockups
        var matchupRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        matchupRow.AddThemeConstantOverride("separation", 18);
        host.AddChild(matchupRow);

        matchupRow.AddChild(BuildClubPreviewColumn("HOME", home, isAway: false));

        var vsCol = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        vsCol.AddThemeConstantOverride("separation", 4);
        matchupRow.AddChild(vsCol);

        var vsLabel = new Label
        {
            Text = "VS",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        UiTheme.ApplyDisplayFont(vsLabel, 26);
        vsLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        vsCol.AddChild(vsLabel);

        matchupRow.AddChild(BuildClubPreviewColumn("AWAY", away, isAway: true));

        // 2D Tactical Pitch Preview (eliminates dead space & shows live kit-clash-safe formations)
        string homeStyle = home?.TacticalStyle ?? TeamTacticalProfile.PossessionControl.Name;
        string awayStyle = away?.TacticalStyle ?? TeamTacticalProfile.DirectCounterattack.Name;

        var pitchSection = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        pitchSection.AddThemeConstantOverride("separation", 8);
        host.AddChild(pitchSection);

        var pitchPreview = new TacticalPitchPreview();
        pitchPreview.SetMatchup(homePrimary, homeSecondary, homeStyle, awayPrimary, awaySecondary, awayStyle);
        pitchSection.AddChild(pitchPreview);

        var tacticsRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        pitchSection.AddChild(tacticsRow);

        var homeTac = new Label
        {
            Text = homeStyle.ToUpperInvariant(),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        homeTac.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        homeTac.AddThemeFontSizeOverride("font_size", 11);
        homeTac.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        tacticsRow.AddChild(homeTac);

        var awayTac = new Label
        {
            Text = awayStyle.ToUpperInvariant(),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        awayTac.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        awayTac.AddThemeFontSizeOverride("font_size", 11);
        awayTac.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        tacticsRow.AddChild(awayTac);

        // Clean bottom match rules strip
        host.AddChild(CreateHairlineDivider());

        MatchPositionOption pos = MatchPositions.All[
            Math.Clamp(GameSettings.LastPositionIndex, 0, MatchPositions.All.Count - 1)];

        var specRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        specRow.AddThemeConstantOverride("separation", 24);
        host.AddChild(specRow);

        specRow.AddChild(CreateCleanSpecCell("HALF LENGTH", MatchPresets.DescribeHalfLength(GameSettings.HalfLengthMinutes)));
        specRow.AddChild(CreateCleanSpecCell("CONTROLLED ROLE", pos.DisplayLabel));
    }

    private static Control BuildClubPreviewColumn(string sideLabel, QuickMatchClubEntry? club, bool isAway)
    {
        var col = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        col.AddThemeConstantOverride("separation", 6);

        var side = new Label
        {
            Text = sideLabel,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        side.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        side.AddThemeFontSizeOverride("font_size", 10);
        side.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        col.AddChild(side);

        var crest = new ClubCrestControl();
        if (club is not null)
        {
            crest.SetClub(club, displaySize: 84);
        }
        else
        {
            crest.SetGeneric(isAway, displaySize: 84);
        }
        col.AddChild(crest);

        var name = new Label
        {
            Text = (club?.Name ?? (isAway ? "Default Away" : "Default Home")).ToUpperInvariant(),
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        UiTheme.ApplyDisplayFont(name, 23);
        name.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        col.AddChild(name);

        var tagCenter = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        tagCenter.AddChild(club is not null
            ? CreateRatingTag($"{club.SquadOverall:0.0}", $"· DIV {club.Tier}")
            : CreateRatingTag(null, "BALANCED XI"));
        col.AddChild(tagCenter);

        return col;
    }

    private void BuildCareerPreviewCard(VBoxContainer host, bool isContinueHero)
    {
        CareerSummaryData? summary = ResolveContinueCareerSummary();
        if (summary is null)
        {
            _backdrop.SetClubTint(UiPalette.AccentPrimary, UiPalette.AccentGold);
            _showcasePanel?.SetAccentTints(UiPalette.AccentPrimary, UiPalette.AccentGold, washStrength: 0.16f, topStripePx: 2f);

            AddPreviewHeader(host, "CAREER MODE  //  PLAYER PATHWAY", "START YOUR FOOTBALL JOURNEY");

            var lead = new Label
            {
                Text = "Create a young footballer and climb from local youth trials to the top division across a living 6-tier football pyramid.",
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            lead.AddThemeFontOverride("font", UiTheme.BodyFont);
            lead.AddThemeFontSizeOverride("font_size", 14);
            lead.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            host.AddChild(lead);

            host.AddChild(CreateHairlineDivider());

            var pillars = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
            pillars.AddThemeConstantOverride("h_separation", 24);
            pillars.AddThemeConstantOverride("v_separation", 18);
            host.AddChild(pillars);

            pillars.AddChild(CreateCleanSpecCell("LIVING PYRAMID", "6 Divisions · 108 Clubs · Cups & National Teams"));
            pillars.AddChild(CreateCleanSpecCell("MATCHDAY CONTROL", "Player-Locked 60 Hz Sim · Real Bench Sub-Ins"));
            pillars.AddChild(CreateCleanSpecCell("CAREER PROGRESSION", "Contracts, Trials & Position Retraining"));
            pillars.AddChild(CreateCleanSpecCell("PERSISTENT LEDGER", "Multi-Season Stint Stats · Auto + 3 Save Slots"));

            host.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });
            AddShowcaseFooterNote(host, "trophy", "Select Career Mode to create your player or manage save slots.");
            return;
        }

        Color primaryTint = summary.PrimaryColor ?? UiPalette.AccentPrimary;
        Color secondaryTint = summary.SecondaryColor ?? UiPalette.AccentGold;
        _backdrop.SetClubTint(primaryTint, secondaryTint);
        _showcasePanel?.SetAccentTints(primaryTint, secondaryTint, washStrength: 0.18f, topStripePx: 2f);

        AddPreviewHeader(
            host,
            isContinueHero ? "CONTINUE CAREER  //  READY" : "CAREER MODE  //  SAVES",
            summary.IsInMemory ? "ACTIVE SESSION" : $"LATEST SAVE · SLOT {summary.SaveSlot}");

        var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 20);
        host.AddChild(row);

        if (summary.ClubId.HasValue && summary.PrimaryColor.HasValue && summary.SecondaryColor.HasValue)
        {
            var crest = new ClubCrestControl();
            crest.SetClub(
                summary.ClubId.Value,
                summary.ClubName,
                summary.ClubShortCode ?? "CLB",
                summary.PrimaryColor.Value,
                summary.SecondaryColor.Value,
                displaySize: 84);
            row.AddChild(crest);
        }
        else
        {
            row.AddChild(CreateIconBadge("trophy", 48, UiPalette.AccentGold));
        }

        var info = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        info.AddThemeConstantOverride("separation", 6);
        row.AddChild(info);

        var playerName = new Label { Text = summary.PlayerName.ToUpperInvariant() };
        UiTheme.ApplyDisplayFont(playerName, 32);
        playerName.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        info.AddChild(playerName);

        var clubLine = new Label { Text = summary.ClubName };
        clubLine.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        clubLine.AddThemeFontSizeOverride("font_size", 15);
        clubLine.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        info.AddChild(clubLine);

        var pills = new HBoxContainer();
        pills.AddThemeConstantOverride("separation", 8);
        info.AddChild(pills);

        pills.AddChild(CreateRatingTag(null, $"SEASON {summary.Season} · WEEK {summary.Week}"));
        if (!string.IsNullOrEmpty(summary.PositionLabel))
        {
            pills.AddChild(CreateRatingTag(null, summary.PositionLabel.ToUpperInvariant()));
        }
        if (summary.Overall.HasValue)
        {
            pills.AddChild(CreateRatingTag($"{summary.Overall.Value:0}", null));
        }

        host.AddChild(CreateHairlineDivider());

        var detailGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        detailGrid.AddThemeConstantOverride("h_separation", 24);
        detailGrid.AddThemeConstantOverride("v_separation", 18);
        host.AddChild(detailGrid);

        detailGrid.AddChild(CreateCleanSpecCell("NEXT FIXTURE", summary.NextFixtureText ?? "Open Career Hub to view schedule"));
        detailGrid.AddChild(CreateCleanSpecCell("SAVE STATUS", summary.SavedSummary));

        host.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });
        AddShowcaseFooterNote(
            host,
            "trophy",
            isContinueHero ? "Jump straight back into your Career Hub." : "Manage career saves, switch slots, or begin a fresh player career.");
    }

    private void BuildPracticePreviewCard(VBoxContainer host)
    {
        Color left = UiPalette.AccentPrimary;
        Color right = new(0.22f, 0.56f, 0.92f, 1f);
        _backdrop.SetClubTint(left, right);
        _showcasePanel?.SetAccentTints(left, right, washStrength: 0.16f, topStripePx: 2f);

        AddPreviewHeader(host, "PRACTICE & DRILLS  //  TRAINING GROUND", "SHARPEN YOUR TOUCH");

        var lead = new Label
        {
            Text = "Open training pitch with instant respawn after every goal or shot. Dial in shot power, finesse curl, chip weight, and close control.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        lead.AddThemeFontOverride("font", UiTheme.BodyFont);
        lead.AddThemeFontSizeOverride("font_size", 14);
        lead.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        host.AddChild(lead);

        host.AddChild(CreateHairlineDivider());

        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 24);
        grid.AddThemeConstantOverride("v_separation", 18);
        host.AddChild(grid);

        grid.AddChild(CreateCleanSpecCell("AVAILABLE DRILL", "Free Training (Open Pitch & GK)"));
        grid.AddChild(CreateCleanSpecCell("CORE SKILLS", "Finishing, Finesse, Chip & Dribbling"));
        grid.AddChild(CreateCleanSpecCell("INSTANT RESET", "Auto-respawn on goal or out of play"));
        grid.AddChild(CreateCleanSpecCell("PRO TIP", "Hold Finesse + Shoot for curled corners"));

        host.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });
        AddShowcaseFooterNote(host, "target", "Double-tap Sprint to knock the ball ahead into open space.");
    }

    private void BuildSettingsPreviewCard(VBoxContainer host)
    {
        Color left = new(0.28f, 0.50f, 0.84f, 1f);
        Color right = UiPalette.AccentPrimary;
        _backdrop.SetClubTint(left, right);
        _showcasePanel?.SetAccentTints(left, right, washStrength: 0.14f, topStripePx: 2f);

        var topRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        host.AddChild(topRow);

        var headerCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        headerCol.AddThemeConstantOverride("separation", 2);
        topRow.AddChild(headerCol);
        AddPreviewHeader(headerCol, "SETTINGS  //  PREFERENCES", "DISPLAY, HUD & INPUT");

        topRow.AddChild(CreateRatingTag(null, DescribeDeviceFamily(InputDeviceTracker.ActiveDevice).ToUpperInvariant()));

        host.AddChild(CreateHairlineDivider());

        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 24);
        grid.AddThemeConstantOverride("v_separation", 18);
        host.AddChild(grid);

        grid.AddChild(CreateCleanSpecCell(
            "DISPLAY",
            $"{GameSettings.Resolution.X} × {GameSettings.Resolution.Y} · {(GameSettings.BorderlessFullscreen ? "Borderless" : "Windowed")}"));
        grid.AddChild(CreateCleanSpecCell("PITCH DETAIL", GameSettings.PitchDetail.ToString()));
        grid.AddChild(CreateCleanSpecCell("HUD SCALE", GameSettings.DescribeHudScale(GameSettings.HudScale)));
        grid.AddChild(CreateCleanSpecCell(
            "OVERLAYS",
            $"Radar: {(GameSettings.ShowPitchRadar ? "On" : "Off")} · FPS: {(GameSettings.ShowFpsCounter ? "On" : "Off")}"));

        host.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });
        AddShowcaseFooterNote(host, "sliders", "Customize resolution, HUD overlays, keyboard keys, gamepad bindings, and developer visibility.");
    }

    private void BuildHelpPreviewCard(VBoxContainer host)
    {
        Color left = UiPalette.AccentPrimary;
        Color right = new(0.28f, 0.50f, 0.84f, 1f);
        _backdrop.SetClubTint(left, right);
        _showcasePanel?.SetAccentTints(left, right, washStrength: 0.14f, topStripePx: 2f);

        InputDeviceFamily device = InputDeviceTracker.ActiveDevice;

        var topRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        host.AddChild(topRow);

        var headerCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        headerCol.AddThemeConstantOverride("separation", 2);
        topRow.AddChild(headerCol);
        AddPreviewHeader(headerCol, "CONTROLS & HELP  //  REFERENCE", "LIVE BINDINGS");

        topRow.AddChild(CreateRatingTag(null, DescribeDeviceFamily(device).ToUpperInvariant()));

        host.AddChild(CreateHairlineDivider());

        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 24);
        grid.AddThemeConstantOverride("v_separation", 18);
        host.AddChild(grid);

        if (device == InputDeviceFamily.KeyboardMouse)
        {
            grid.AddChild(CreateCleanSpecCell("GROUND PASS", $"{ControlBindings.KeyName(GameSettings.Controls.Get(ControlAction.Pass))} / Left Click"));
            grid.AddChild(CreateCleanSpecCell("SHOOT", $"{ControlBindings.KeyName(GameSettings.Controls.Get(ControlAction.Shoot))} / Right Click"));
            grid.AddChild(CreateCleanSpecCell("THROUGH PASS", ControlBindings.KeyName(GameSettings.Controls.Get(ControlAction.ThroughPass))));
            grid.AddChild(CreateCleanSpecCell("SPRINT", ControlBindings.KeyName(GameSettings.Controls.Get(ControlAction.Sprint))));
        }
        else
        {
            grid.AddChild(CreateCleanSpecCell("GROUND PASS", FormatGamepadBindingLabel(GameSettings.Gamepad.Get(GamepadAction.Pass), device)));
            grid.AddChild(CreateCleanSpecCell("SHOOT", FormatGamepadBindingLabel(GameSettings.Gamepad.Get(GamepadAction.Shoot), device)));
            grid.AddChild(CreateCleanSpecCell("THROUGH PASS", FormatGamepadBindingLabel(GameSettings.Gamepad.Get(GamepadAction.ThroughPass), device)));
            grid.AddChild(CreateCleanSpecCell("SPRINT", FormatGamepadBindingLabel(GameSettings.Gamepad.Get(GamepadAction.Sprint), device)));
        }

        host.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });
        AddShowcaseFooterNote(host, "help", "View full attacking, defending, set-piece, and camera controls for gamepad and keyboard.");
    }

    private void BuildDebugScenarioPreviewCard(VBoxContainer host)
    {
        _backdrop.SetClubTint(UiPalette.AccentGold, UiPalette.AccentPrimary);
        _showcasePanel?.SetAccentTints(UiPalette.AccentGold, UiPalette.AccentPrimary, washStrength: 0.16f, topStripePx: 2f);

        AddPreviewHeader(host, "DEVELOPER TOOLS  //  DIAGNOSTIC HUB", "DEBUG MENU");

        var lead = new Label
        {
            Text = "Inspect procedural kits, crests, silhouettes, appearances, and heights up close in the Model Showcase, or launch tactical AI test scenarios.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        lead.AddThemeFontOverride("font", UiTheme.BodyFont);
        lead.AddThemeFontSizeOverride("font_size", 14);
        lead.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        host.AddChild(lead);

        host.AddChild(CreateHairlineDivider());

        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 24);
        grid.AddThemeConstantOverride("v_separation", 18);
        host.AddChild(grid);

        grid.AddChild(CreateCleanSpecCell("MODEL SHOWCASE", "Close-Up Orbit · Club Kits · Clash · V1–V4"));
        grid.AddChild(CreateCleanSpecCell("AI SCENARIOS", "One-Two (2v1) · F5–F11 Diagnostic Tools"));

        host.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });
        AddShowcaseFooterNote(host, "wrench", "Hide developer tools anytime under Settings → Display & HUD → Show Developer Tools.");
    }

    private void BuildQuitPreviewCard(VBoxContainer host)
    {
        _backdrop.SetClubTint(new Color(0.20f, 0.28f, 0.42f, 1f), UiPalette.SemanticDanger);
        _showcasePanel?.SetAccentTints(new Color(0.28f, 0.36f, 0.48f, 1f), UiPalette.SemanticDanger, washStrength: 0.14f, topStripePx: 2f);

        AddPreviewHeader(host, "QUIT GAME  //  SESSION", "EXIT TO DESKTOP");

        var lead = new Label
        {
            Text = "Display, HUD, and control preferences save automatically. Active careers can be saved from the Career Hub before exiting.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        lead.AddThemeFontOverride("font", UiTheme.BodyFont);
        lead.AddThemeFontSizeOverride("font_size", 14);
        lead.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        host.AddChild(lead);

        host.AddChild(new Control { SizeFlagsVertical = SizeFlags.ExpandFill });
        AddShowcaseFooterNote(host, "exit", "A confirmation dialog will appear before closing the application.");
    }

    // -------------------------------------------------------------------------
    // Main Menu Actions
    // -------------------------------------------------------------------------

    private void ContinueCareer(CareerSummaryData summary)
    {
        GameSession.PendingScenarioKey = null;
        GameSession.PendingQuickMatchTeams = null;

        if (GameSession.HasActiveCareer)
        {
            GetTree().ChangeSceneToFile(GameSession.CareerHubScene);
            return;
        }

        if (summary.SaveSlot.HasValue)
        {
            CareerSession? loaded = CareerSaveFiles.TryLoad(summary.SaveSlot.Value, out _);
            if (loaded is not null)
            {
                GameSession.ActiveCareer = loaded;
                GetTree().ChangeSceneToFile(GameSession.CareerHubScene);
                return;
            }
        }

        GetTree().ChangeSceneToFile(GameSession.CareerEntryScene);
    }

    private void OpenCareer()
    {
        GameSession.PendingScenarioKey = null;
        GameSession.PendingQuickMatchTeams = null;
        GetTree().ChangeSceneToFile(GameSession.CareerEntryScene);
    }

    private void StartOneTwoDebugScenario()
    {
        GameSession.PendingCareerMatch = null;
        GameSession.PendingQuickMatchTeams = null;
        GameSession.PendingHomeKitMode = FootballSim.Presentation.KitSelectionMode.Auto;
        GameSession.PendingAwayKitMode = FootballSim.Presentation.KitSelectionMode.Auto;
        GameSession.PendingScenarioKey = DebugScenarios.OneTwoTightSpaceKey;
        GameSession.PendingScenarioVariant = 0;
        GetTree().ChangeSceneToFile(GameSession.MatchScene);
    }

    // -------------------------------------------------------------------------
    // Career Summary Discovery (fast sidecar lookup, zero full-save parsing)
    // -------------------------------------------------------------------------

    private sealed record CareerSummaryData(
        bool IsInMemory,
        int? SaveSlot,
        string PlayerName,
        string ClubName,
        int? ClubId,
        string? ClubShortCode,
        Color? PrimaryColor,
        Color? SecondaryColor,
        int Season,
        int Week,
        string? PositionLabel,
        float? Overall,
        string? NextFixtureText,
        string SavedSummary);

    private static CareerSummaryData? ResolveContinueCareerSummary()
    {
        if (GameSession.HasActiveCareer && GameSession.ActiveCareer is { } active)
        {
            WorldClub? club = active.HumanClub;
            WorldFixture? next = active.NextFixture();
            string? nextText = null;
            if (next is not null)
            {
                string home = active.World.Clubs[next.HomeClubId].Name;
                string away = active.World.Clubs[next.AwayClubId].Name;
                nextText = $"{home} vs {away} (Wk {next.Week})";
            }

            return new CareerSummaryData(
                IsInMemory: true,
                SaveSlot: null,
                PlayerName: active.HumanPlayer.DisplayName,
                ClubName: club?.Name ?? "Free Agent",
                ClubId: club?.Id.Value,
                ClubShortCode: club?.ShortCode,
                PrimaryColor: club is not null ? UiPalette.FromRgb(club.PrimaryColor) : null,
                SecondaryColor: club is not null ? UiPalette.FromRgb(club.SecondaryColor) : null,
                Season: active.Season,
                Week: active.Date.Week,
                PositionLabel: active.HumanPlayer.PrimaryPosition.ToString(),
                Overall: active.HumanPlayer.Attributes.MeanCurrent(),
                NextFixtureText: nextText,
                SavedSummary: "In memory (ready to resume)");
        }

        int? latestSlot = CareerSaveFiles.LatestSlot();
        if (latestSlot is null)
        {
            return null;
        }

        CareerSaveInfo? info = CareerSaveFiles.Info(latestSlot.Value);
        if (info is null)
        {
            return null;
        }

        int? metaClubId = info.ClubId > 0 ? info.ClubId : null;
        string? metaShortCode = !string.IsNullOrWhiteSpace(info.ClubShortCode) ? info.ClubShortCode : null;
        Color? metaPrimary = !string.IsNullOrWhiteSpace(info.ClubPrimaryHex) && Color.HtmlIsValid(info.ClubPrimaryHex)
            ? Color.FromHtml(info.ClubPrimaryHex)
            : null;
        Color? metaSecondary = !string.IsNullOrWhiteSpace(info.ClubSecondaryHex) && Color.HtmlIsValid(info.ClubSecondaryHex)
            ? Color.FromHtml(info.ClubSecondaryHex)
            : (metaPrimary.HasValue ? UiPalette.TextPrimary : null);
        string? metaPosition = !string.IsNullOrWhiteSpace(info.Position) ? info.Position : null;
        float? metaOverall = info.Overall > 0 ? info.Overall : null;

        return new CareerSummaryData(
            IsInMemory: false,
            SaveSlot: info.Slot,
            PlayerName: info.PlayerName,
            ClubName: info.ClubName,
            ClubId: metaClubId,
            ClubShortCode: metaShortCode,
            PrimaryColor: metaPrimary,
            SecondaryColor: metaSecondary,
            Season: info.Season,
            Week: info.Week,
            PositionLabel: metaPosition,
            Overall: metaOverall,
            NextFixtureText: null,
            SavedSummary: $"Saved {info.SavedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
    }

    // -------------------------------------------------------------------------
    // Shared Broadcast Page Helpers
    // -------------------------------------------------------------------------

    private HBoxContainer AddSubPageHeader(string titleText, string subtitleText, Action onBack)
    {
        var headerRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        headerRow.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        _pageHost.AddChild(headerRow);

        var accent = new ColorRect
        {
            Color = UiPalette.AccentPrimary,
            CustomMinimumSize = new Vector2(4f, 40f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        headerRow.AddChild(accent);

        var titleCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        titleCol.AddThemeConstantOverride("separation", 2);
        headerRow.AddChild(titleCol);

        var title = new Label { Text = titleText };
        UiTheme.ApplyDisplayFont(title, 30);
        title.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        titleCol.AddChild(title);

        if (!string.IsNullOrEmpty(subtitleText))
        {
            var subtitle = new Label { Text = subtitleText };
            subtitle.AddThemeFontOverride("font", UiTheme.BodyFont);
            subtitle.AddThemeFontSizeOverride("font_size", 13);
            subtitle.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            titleCol.AddChild(subtitle);
        }

        var backBtn = new Button
        {
            Text = "Back",
            Icon = UiIcons.GetIcon("chevron-left"),
            CustomMinimumSize = new Vector2(116f, 38f),
            FocusMode = FocusModeEnum.All,
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        UiTheme.ApplySecondaryButton(backBtn);
        backBtn.Pressed += onBack;
        headerRow.AddChild(backBtn);

        return headerRow;
    }

    private static void AddPreviewHeader(VBoxContainer host, string eyebrowText, string headlineText)
    {
        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 2);
        host.AddChild(col);

        var eyebrow = new Label { Text = eyebrowText };
        eyebrow.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        eyebrow.AddThemeFontSizeOverride("font_size", 11);
        eyebrow.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        col.AddChild(eyebrow);

        var headline = new Label { Text = headlineText };
        UiTheme.ApplyDisplayFont(headline, 26);
        headline.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        col.AddChild(headline);
    }

    private static Control CreateMetricTile(string labelText, string valueText)
    {
        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());

        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", 2);
        panel.AddChild(stack);

        var label = new Label { Text = labelText };
        label.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        label.AddThemeFontSizeOverride("font_size", 11);
        label.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        stack.AddChild(label);

        var value = new Label
        {
            Text = valueText,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        value.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        value.AddThemeFontSizeOverride("font_size", 14);
        value.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        stack.AddChild(value);

        return panel;
    }

    private static Control CreateIconBadge(string iconName, int sizePx, Color tint)
    {
        return new TextureRect
        {
            Texture = UiIcons.GetIcon(iconName),
            CustomMinimumSize = new Vector2(sizePx, sizePx),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            Modulate = tint,
            MouseFilter = MouseFilterEnum.Ignore
        };
    }

    private static Label CreatePillBadge(
        string text,
        Color? background = null,
        Color? border = null,
        Color? textColor = null)
    {
        var label = new Label
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        label.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        label.AddThemeFontSizeOverride("font_size", 11);
        label.AddThemeColorOverride("font_color", textColor ?? UiPalette.TextSecondary);
        label.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(background, border));
        return label;
    }

    private static void AddBulletLine(VBoxContainer host, string text)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        host.AddChild(row);

        var dot = new ColorRect
        {
            Color = UiPalette.AccentPrimary,
            CustomMinimumSize = new Vector2(6f, 6f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        row.AddChild(dot);

        var label = new Label
        {
            Text = text,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        label.AddThemeFontOverride("font", UiTheme.BodyFont);
        label.AddThemeFontSizeOverride("font_size", 13);
        label.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        row.AddChild(label);
    }

    private static string DescribeDeviceFamily(InputDeviceFamily device) => device switch
    {
        InputDeviceFamily.Xbox => "Xbox Controller",
        InputDeviceFamily.PlayStation => "PlayStation Controller",
        _ => "Keyboard & Mouse"
    };

    private static string FormatGamepadBindingLabel(GamepadBinding binding, InputDeviceFamily device)
    {
        if (device != InputDeviceFamily.PlayStation)
        {
            return binding.DisplayName;
        }

        return binding.Kind switch
        {
            GamepadBindingKind.Button => binding.Button switch
            {
                JoyButton.A => "Cross",
                JoyButton.B => "Circle",
                JoyButton.X => "Square",
                JoyButton.Y => "Triangle",
                JoyButton.LeftShoulder => "L1",
                JoyButton.RightShoulder => "R1",
                JoyButton.Start => "Options",
                _ => binding.DisplayName
            },
            GamepadBindingKind.Axis => binding.Axis switch
            {
                JoyAxis.TriggerLeft => "L2",
                JoyAxis.TriggerRight => "R2",
                _ => binding.DisplayName
            },
            _ => "Unbound"
        };
    }

    private static Texture2D? TryGetGamepadBindingGlyph(GamepadBinding binding, InputDeviceFamily device)
    {
        InputDeviceFamily glyphFamily = device == InputDeviceFamily.PlayStation
            ? InputDeviceFamily.PlayStation
            : InputDeviceFamily.Xbox;

        string? glyphName = binding.Kind switch
        {
            GamepadBindingKind.Button => (glyphFamily, binding.Button) switch
            {
                (InputDeviceFamily.Xbox, JoyButton.A) => "a",
                (InputDeviceFamily.Xbox, JoyButton.B) => "b",
                (InputDeviceFamily.Xbox, JoyButton.X) => "x",
                (InputDeviceFamily.Xbox, JoyButton.Y) => "y",
                (InputDeviceFamily.Xbox, JoyButton.LeftShoulder) => "lb",
                (InputDeviceFamily.Xbox, JoyButton.RightShoulder) => "rb",
                (InputDeviceFamily.Xbox, JoyButton.Start) => "start",
                (InputDeviceFamily.PlayStation, JoyButton.A) => "cross",
                (InputDeviceFamily.PlayStation, JoyButton.B) => "circle",
                (InputDeviceFamily.PlayStation, JoyButton.X) => "square",
                (InputDeviceFamily.PlayStation, JoyButton.Y) => "triangle",
                (InputDeviceFamily.PlayStation, JoyButton.LeftShoulder) => "l1",
                (InputDeviceFamily.PlayStation, JoyButton.RightShoulder) => "r1",
                (InputDeviceFamily.PlayStation, JoyButton.Start) => "options",
                _ => null
            },
            GamepadBindingKind.Axis => (glyphFamily, binding.Axis) switch
            {
                (InputDeviceFamily.Xbox, JoyAxis.TriggerLeft) => "lt",
                (InputDeviceFamily.Xbox, JoyAxis.TriggerRight) => "rt",
                (InputDeviceFamily.PlayStation, JoyAxis.TriggerLeft) => "l2",
                (InputDeviceFamily.PlayStation, JoyAxis.TriggerRight) => "r2",
                _ => null
            },
            _ => null
        };

        return glyphName is not null ? UiIcons.GetPromptByName(glyphFamily, glyphName) : null;
    }
}
