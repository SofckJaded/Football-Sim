using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.Core;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.Rules;
using FootballSim.Training;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>Gameplay mode driving the left-column actions and right-column snapshot of <see cref="MatchPauseOverlay"/>.</summary>
public enum PauseMode
{
    QuickMatch,
    CareerMatch,
    Practice
}

/// <summary>Live context snapshot supplied each time <see cref="MatchPauseOverlay.Open"/> is called.</summary>
public sealed class MatchPauseContext
{
    public required PauseMode Mode { get; init; }
    public required MatchClubIdentity Identity { get; init; }
    public MatchSimulationEngine? Engine { get; init; }
    public float HalfDurationSeconds { get; init; } = MatchSetupOptions.DefaultHalfDurationSeconds;
    public int? HumanPlayerId { get; init; }
    public TrainingSession? TrainingSession { get; init; }
    public required Func<float> GetCameraZoomHeight { get; init; }
    public required Action<float> SetCameraZoomHeight { get; init; }
    public required Action OnResume { get; init; }
    public Action? OnRestartMatch { get; init; }
    public Action? OnReturnToMainMenu { get; init; }
    public Action? OnSimToFullTime { get; init; }
    public Action? OnReturnToCareerHub { get; init; }
    public Action? OnResetDrill { get; init; }
    public Action? OnRequestSubOut { get; init; }
    public bool CanRequestSubOut { get; init; }
    public string? RequestSubOutDisabledReason { get; init; }
}

/// <summary>
/// Stage U5 unified 2-column Broadcast Pause Menu shared across Quick Match, Career Match, and
/// Free Training / Practice. Built on <see cref="LiquidGlassPanel"/>, wired through
/// <see cref="UiFocusManager"/> and <see cref="ConfirmModal"/> for 100% keyboard + gamepad parity.
/// </summary>
public partial class MatchPauseOverlay : Control
{
    private enum RightPaneMode
    {
        Snapshot,
        QuickSettings,
        Controls
    }

    private static readonly (string Label, float ZoomHeight)[] CameraZoomPresets =
    {
        ("Close (24m)", 24f),
        ("Mid-Close (29m)", 29f),
        ("Standard (34m)", 34f),
        ("Wide (42m)", 42f),
        ("Tactical (52m)", 52f)
    };

    private static readonly (string Label, float Scale)[] HudScalePresets =
    {
        ("Compact (85%)", 0.85f),
        ("Standard (100%)", 1.0f),
        ("Large (115%)", 1.15f)
    };

    private readonly LiquidGlassPanel _panel;
    private readonly Label _titleLabel;
    private readonly HBoxContainer _topBadgeHost;
    private readonly VBoxContainer _leftActionList;
    private readonly ScrollContainer _rightScroll;
    private readonly VBoxContainer _rightContent;
    private readonly FooterHintBar _footer;
    private readonly ConfirmModal _confirmModal;

    private MatchPauseContext? _context;
    private RightPaneMode _rightPane = RightPaneMode.Snapshot;
    private Button? _resumeButton;
    private Button? _statsButton;
    private Button? _settingsButton;
    private Button? _controlsButton;
    private Action? _pendingConfirmAction;
    private ulong _openedFrame;

    /// <summary>True while the pause overlay is visible and trapping focus.</summary>
    public bool IsOpen { get; private set; }

    public MatchPauseOverlay()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ProcessMode = ProcessModeEnum.Always;
        Visible = false;

        var scrim = new ColorRect
        {
            Color = UiPalette.ModalScrim,
            MouseFilter = MouseFilterEnum.Stop
        };
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(scrim);

        var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        _panel = new LiquidGlassPanel
        {
            CustomMinimumSize = new Vector2(920f, 540f),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        _panel.SetPadding(0);
        _panel.SetGlassStyle(new Color(0.045f, 0.068f, 0.112f, 0.88f), blurLod: 3.0f, sheenStrength: 0.045f);
        center.AddChild(_panel);

        var rootStack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        rootStack.AddThemeConstantOverride("separation", 0);
        _panel.AddContent(rootStack);

        // Header bar
        var headerMargin = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        headerMargin.AddThemeConstantOverride("margin_left", 28);
        headerMargin.AddThemeConstantOverride("margin_right", 28);
        headerMargin.AddThemeConstantOverride("margin_top", 20);
        headerMargin.AddThemeConstantOverride("margin_bottom", 14);
        rootStack.AddChild(headerMargin);

        var headerRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        headerRow.AddThemeConstantOverride("separation", 12);
        headerMargin.AddChild(headerRow);

        _titleLabel = new Label
        {
            Text = "MATCH PAUSED",
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        UiTheme.ApplyDisplayFont(_titleLabel, 30);
        _titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        headerRow.AddChild(_titleLabel);

        _topBadgeHost = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.End,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _topBadgeHost.AddThemeConstantOverride("separation", 8);
        headerRow.AddChild(_topBadgeHost);

        rootStack.AddChild(MatchOverlayShared.MakeDivider(0.14f));

        // 2-Column Body
        var bodyMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        bodyMargin.AddThemeConstantOverride("margin_left", 28);
        bodyMargin.AddThemeConstantOverride("margin_right", 28);
        bodyMargin.AddThemeConstantOverride("margin_top", 18);
        bodyMargin.AddThemeConstantOverride("margin_bottom", 18);
        rootStack.AddChild(bodyMargin);

        var columns = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        columns.AddThemeConstantOverride("separation", 22);
        bodyMargin.AddChild(columns);

        // Left Column: Action Buttons
        _leftActionList = new VBoxContainer
        {
            CustomMinimumSize = new Vector2(246f, 0f),
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _leftActionList.AddThemeConstantOverride("separation", 8);
        columns.AddChild(_leftActionList);

        // Vertical separator
        var vDivider = new ColorRect
        {
            Color = UiPalette.WithAlpha(Colors.White, 0.10f),
            CustomMinimumSize = new Vector2(1f, 0f),
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        columns.AddChild(vDivider);

        // Right Column: Scrollable Snapshot / Quick Settings / Controls
        _rightScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        columns.AddChild(_rightScroll);

        var rightPad = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        rightPad.AddThemeConstantOverride("margin_right", 6);
        _rightScroll.AddChild(rightPad);

        _rightContent = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _rightContent.AddThemeConstantOverride("separation", 12);
        rightPad.AddChild(_rightContent);

        // Footer Hint Bar
        _footer = new FooterHintBar();
        _footer.SetCompactModalStyle(horizontalPadding: 28, centerHints: false);
        _footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Resume"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"));
        rootStack.AddChild(_footer);

        // Confirmation dialog owned by the pause overlay.
        _confirmModal = new ConfirmModal();
        _confirmModal.Confirmed += () =>
        {
            Action? action = _pendingConfirmAction;
            _pendingConfirmAction = null;
            action?.Invoke();
        };
        _confirmModal.Cancelled += () => _pendingConfirmAction = null;
        AddChild(_confirmModal);
    }

    public override void _Input(InputEvent @event)
    {
        if (!IsOpen || !Visible || !ReferenceEquals(UiFocusManager.ActiveModalRoot, this))
        {
            return;
        }

        // Ignore the exact frame Open() was triggered so Esc/Start cannot open and immediately close.
        if (Engine.GetProcessFrames() == _openedFrame)
        {
            return;
        }

        if (@event.IsActionPressed(UiInputRouter.ActionPause, allowEcho: false) ||
            @event.IsActionPressed("ui_cancel", allowEcho: false))
        {
            ResumeAndClose();
            GetViewport()?.SetInputAsHandled();
        }
    }

    /// <summary>Opens the pause overlay with a fresh snapshot of the active match or drill.</summary>
    public void Open(MatchPauseContext context)
    {
        _context = context;
        _rightPane = RightPaneMode.Snapshot;
        _pendingConfirmAction = null;
        _openedFrame = Engine.GetProcessFrames();

        // Adapt panel footprint cleanly for 720p vs 1080p+.
        Vector2 viewportSize = GetViewportRect().Size;
        float maxW = MathF.Min(940f, MathF.Max(700f, viewportSize.X - 64f));
        float maxH = MathF.Min(580f, MathF.Max(460f, viewportSize.Y - 64f));
        _panel.CustomMinimumSize = new Vector2(maxW, maxH);

        _panel.SetAccentTints(
            MatchOverlayShared.EnsureLegibleAccent(context.Identity.HomePrimary),
            MatchOverlayShared.ResolveAwayBarColor(
                MatchOverlayShared.EnsureLegibleAccent(context.Identity.HomePrimary),
                context.Identity.AwayPrimary,
                context.Identity.AwaySecondary),
            washStrength: 0.15f,
            topStripePx: 2f);

        _titleLabel.Text = context.Mode == PauseMode.Practice ? "PRACTICE PAUSED" : "MATCH PAUSED";

        ClearChildren(_topBadgeHost);
        _topBadgeHost.AddChild(MatchOverlayShared.MakeBadgePill(
            context.Identity.ModeBadge.ToUpperInvariant(),
            UiPalette.TextSecondary,
            UiPalette.BorderSubtle,
            fontSize: 11));

        RebuildLeftActions();
        RebuildRightPane(focusFirstInteractive: false);

        Visible = true;
        IsOpen = true;
        UiFocusManager.SetPrimaryScrollHost(_rightScroll);
        UiFocusManager.PushModal(this, _resumeButton);
    }

    /// <summary>Closes the pause overlay silently without invoking <see cref="MatchPauseContext.OnResume"/>.</summary>
    public void CloseSilent()
    {
        if (!IsOpen) return;
        _confirmModal.CloseSilent();
        _pendingConfirmAction = null;
        IsOpen = false;
        Visible = false;
        UiFocusManager.SetPrimaryScrollHost(null);
        UiFocusManager.PopModal(this);
    }

    private void ResumeAndClose()
    {
        if (!IsOpen) return;
        Action? onResume = _context?.OnResume;
        CloseSilent();
        onResume?.Invoke();
    }

    private void RebuildLeftActions()
    {
        ClearChildren(_leftActionList);
        if (_context is null) return;

        bool isPractice = _context.Mode == PauseMode.Practice;

        _resumeButton = AddActionButton(
            isPractice ? "Resume Practice" : "Resume Match",
            "play",
            ResumeAndClose,
            primary: true);

        _statsButton = AddActionButton(
            isPractice ? "Drill Info" : "Match Stats",
            isPractice ? "target" : "table",
            () => SwitchRightPane(RightPaneMode.Snapshot, focusFirstInteractive: false));

        _settingsButton = AddActionButton(
            "Quick Settings",
            "sliders",
            () => SwitchRightPane(RightPaneMode.QuickSettings, focusFirstInteractive: true));

        _controlsButton = AddActionButton(
            "Controls Reference",
            "help",
            () => SwitchRightPane(RightPaneMode.Controls, focusFirstInteractive: false));

        _leftActionList.AddChild(new Control { CustomMinimumSize = new Vector2(0f, 4f) });
        _leftActionList.AddChild(MatchOverlayShared.MakeDivider(0.12f));
        _leftActionList.AddChild(new Control { CustomMinimumSize = new Vector2(0f, 4f) });

        switch (_context.Mode)
        {
            case PauseMode.QuickMatch:
                if (_context.OnRestartMatch is not null)
                {
                    AddActionButton("Restart Match", "whistle", () => OpenConfirm(
                        "Restart Match",
                        "Reset the clock and restart this match from kick-off?",
                        "Restart",
                        isDestructive: false,
                        onConfirm: () =>
                        {
                            Action? restart = _context?.OnRestartMatch;
                            CloseSilent();
                            restart?.Invoke();
                        }));
                }

                if (_context.OnReturnToMainMenu is not null)
                {
                    AddActionButton("Return to Main Menu", "exit", () => OpenConfirm(
                        "Return to Main Menu",
                        "Leave this match and return to the Main Menu? Current match progress will be lost.",
                        "Leave Match",
                        isDestructive: true,
                        onConfirm: () =>
                        {
                            Action? leave = _context?.OnReturnToMainMenu;
                            CloseSilent();
                            leave?.Invoke();
                        }), danger: true);
                }
                break;

            case PauseMode.CareerMatch:
                if (_context.CanRequestSubOut && _context.OnRequestSubOut is not null)
                {
                    AddActionButton("Request Sub Out", "sub-arrows", () => OpenConfirm(
                        "Request Substitution",
                        "Ask the manager to substitute you off at the next stoppage?",
                        "Request Sub Out",
                        isDestructive: false,
                        onConfirm: () =>
                        {
                            Action? requestSub = _context?.OnRequestSubOut;
                            CloseSilent();
                            requestSub?.Invoke();
                        }));
                }
                else if (!string.IsNullOrEmpty(_context.RequestSubOutDisabledReason))
                {
                    Button disabledSubBtn = AddActionButton(
                        _context.RequestSubOutDisabledReason,
                        "sub-arrows",
                        static () => { });
                    disabledSubBtn.Disabled = true;
                    disabledSubBtn.FocusMode = FocusModeEnum.None;
                }

                if (_context.OnSimToFullTime is not null)
                {
                    AddActionButton("Sim to Full Time", "play", () => OpenConfirm(
                        "Sim to Full Time",
                        "Fast-forward the remainder of this career match to the final whistle? The result will be recorded.",
                        "Sim to Full Time",
                        isDestructive: false,
                        onConfirm: () =>
                        {
                            Action? sim = _context?.OnSimToFullTime;
                            CloseSilent();
                            sim?.Invoke();
                        }));
                }

                if (_context.OnReturnToCareerHub is not null)
                {
                    AddActionButton("Return to Career Hub", "exit", () => OpenConfirm(
                        "Abandon Match",
                        "Return to the Career Hub without recording this match? The fixture will remain unplayed.",
                        "Return to Hub",
                        isDestructive: true,
                        onConfirm: () =>
                        {
                            Action? hub = _context?.OnReturnToCareerHub;
                            CloseSilent();
                            hub?.Invoke();
                        }), danger: true);
                }
                break;

            case PauseMode.Practice:
                if (_context.OnResetDrill is not null)
                {
                    AddActionButton("Reset Drill", "target", () =>
                    {
                        Action? reset = _context?.OnResetDrill;
                        CloseSilent();
                        reset?.Invoke();
                    });
                }

                if (_context.OnReturnToMainMenu is not null)
                {
                    AddActionButton("Return to Main Menu", "exit", () => OpenConfirm(
                        "Return to Main Menu",
                        "Exit practice and return to the Main Menu?",
                        "Main Menu",
                        isDestructive: true,
                        onConfirm: () =>
                        {
                            Action? leave = _context?.OnReturnToMainMenu;
                            CloseSilent();
                            leave?.Invoke();
                        }), danger: true);
                }
                break;
        }

        UpdateLeftButtonActiveHighlights();
    }

    private Button AddActionButton(
        string label,
        string iconName,
        Action onPressed,
        bool primary = false,
        bool danger = false)
    {
        var button = new Button
        {
            Text = $"  {label}",
            Icon = UiIcons.GetIcon(iconName),
            ExpandIcon = false,
            Alignment = HorizontalAlignment.Left,
            CustomMinimumSize = new Vector2(0f, 40f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.All
        };

        if (primary)
        {
            UiTheme.ApplyPrimaryButton(button);
        }
        else if (danger)
        {
            UiTheme.ApplyDangerButton(button);
        }
        else
        {
            UiTheme.ApplySecondaryButton(button);
        }

        button.Pressed += onPressed;
        _leftActionList.AddChild(button);
        return button;
    }

    private void SwitchRightPane(RightPaneMode mode, bool focusFirstInteractive)
    {
        _rightPane = mode;
        UpdateLeftButtonActiveHighlights();
        RebuildRightPane(focusFirstInteractive);
    }

    private void UpdateLeftButtonActiveHighlights()
    {
        SetPaneButtonTint(_statsButton, _rightPane == RightPaneMode.Snapshot);
        SetPaneButtonTint(_settingsButton, _rightPane == RightPaneMode.QuickSettings);
        SetPaneButtonTint(_controlsButton, _rightPane == RightPaneMode.Controls);
    }

    private static void SetPaneButtonTint(Button? button, bool active)
    {
        if (button is null) return;
        button.AddThemeColorOverride("font_color", active ? UiPalette.AccentPrimary : UiPalette.TextPrimary);
        button.AddThemeColorOverride("icon_normal_color", active ? UiPalette.AccentPrimary : UiPalette.TextSecondary);
    }

    private void RebuildRightPane(bool focusFirstInteractive)
    {
        ClearChildren(_rightContent);
        _rightScroll.ScrollVertical = 0;

        if (_context is null) return;

        Control? firstInteractive = _rightPane switch
        {
            RightPaneMode.Snapshot => BuildSnapshotPane(_context),
            RightPaneMode.QuickSettings => BuildQuickSettingsPane(_context),
            RightPaneMode.Controls => BuildControlsPane(),
            _ => null
        };

        if (focusFirstInteractive && firstInteractive is not null)
        {
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(firstInteractive) && firstInteractive.IsInsideTree())
                {
                    firstInteractive.GrabFocus();
                }
            }).CallDeferred();
        }
    }

    private Control? BuildSnapshotPane(MatchPauseContext ctx)
    {
        if (ctx.Mode == PauseMode.Practice || ctx.Engine is null)
        {
            BuildPracticeSnapshot(ctx);
            return null;
        }

        MatchSimulationEngine engine = ctx.Engine;
        string clockBadge = MatchDisplayClock.FormatMatchMinute(
            engine.Rules.MatchClockSeconds,
            ctx.HalfDurationSeconds,
            engine.Rules.Period,
            engine.Rules.Phase);

        _rightContent.AddChild(MatchOverlayShared.BuildScoreHeader(
            ctx.Identity,
            engine.Rules.HomeScore,
            engine.Rules.AwayScore,
            clockBadge,
            crestSize: 44,
            largeScore: false,
            showModeBadge: false));

        _rightContent.AddChild(MatchOverlayShared.MakeDivider(0.10f));
        _rightContent.AddChild(MatchOverlayShared.MakeSectionKicker("Match Statistics"));
        _rightContent.AddChild(MatchOverlayShared.BuildTeamStatsComparison(engine.Analytics, ctx.Identity));

        PanelContainer? humanCard = MatchOverlayShared.BuildHumanPerformanceCard(
            engine, ctx.Identity, ctx.HumanPlayerId);
        if (humanCard is not null)
        {
            _rightContent.AddChild(humanCard);
        }

        _rightContent.AddChild(MatchOverlayShared.MakeDivider(0.10f));
        _rightContent.AddChild(MatchOverlayShared.MakeSectionKicker("Match Events"));
        _rightContent.AddChild(MatchOverlayShared.BuildEventsTimeline(engine, ctx.Identity, ctx.HalfDurationSeconds));
        return null;
    }

    private void BuildPracticeSnapshot(MatchPauseContext ctx)
    {
        TrainingSession? session = ctx.TrainingSession;
        string title = session?.Drill.Title ?? "Free Training";
        string desc = session?.Drill.Description ?? "Open pitch practice session.";
        int resets = session?.Resets ?? 0;
        float stamina01 = session?.Player.Stamina01 ?? 1f;

        var card = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        card.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        _rightContent.AddChild(card);

        var stack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", 10);
        card.AddChild(stack);

        stack.AddChild(MatchOverlayShared.MakeSectionKicker("Active Drill", UiPalette.AccentPrimary));

        var titleLbl = new Label { Text = title };
        UiTheme.ApplyDisplayFont(titleLbl, 26);
        titleLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        stack.AddChild(titleLbl);

        var descLbl = new Label
        {
            Text = desc,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        descLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
        descLbl.AddThemeFontSizeOverride("font_size", 14);
        descLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        stack.AddChild(descLbl);

        stack.AddChild(MatchOverlayShared.MakeDivider(0.10f));

        var staminaBar = new StatBar
        {
            Title = "Trainee Stamina",
            BarHeight = 8f,
            Segments = 4
        };
        staminaBar.SetValue(stamina01 * 100f, 100f, 0f, $"{stamina01 * 100f:0}%");
        stack.AddChild(staminaBar);

        var resetLbl = new Label { Text = $"Drill resets this session: {resets}" };
        resetLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
        resetLbl.AddThemeFontSizeOverride("font_size", 13);
        resetLbl.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        stack.AddChild(resetLbl);

        _rightContent.AddChild(MatchOverlayShared.MakeSectionKicker("Quick Controls"));
        _rightContent.AddChild(MatchOverlayShared.BuildControlsReference());
    }

    private Control BuildQuickSettingsPane(MatchPauseContext ctx)
    {
        _rightContent.AddChild(MatchOverlayShared.MakeSectionKicker("Live HUD & Camera Settings", UiPalette.AccentPrimary));

        var note = new Label
        {
            Text = "Changes apply immediately to the live match without restarting.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        note.AddThemeFontOverride("font", UiTheme.BodyFont);
        note.AddThemeFontSizeOverride("font_size", 13);
        note.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        _rightContent.AddChild(note);

        // 1. Pitch Radar toggle
        var radarSelector = new CycleSelector { Caption = "2D Pitch Radar" };
        radarSelector.SetItems(
            new[] { new CycleOption("Off", false), new CycleOption("On", true) },
            GameSettings.ShowPitchRadar ? 1 : 0);
        radarSelector.SelectedIndexChanged += idx =>
        {
            GameSettings.SetShowPitchRadar(idx == 1);
            GameSettings.Save();
        };
        _rightContent.AddChild(radarSelector);

        // 2. HUD Scale selector
        var hudOptions = new List<CycleOption>(HudScalePresets.Length);
        int hudSelected = 1;
        float bestHudDiff = float.MaxValue;
        for (int i = 0; i < HudScalePresets.Length; i++)
        {
            hudOptions.Add(new CycleOption(HudScalePresets[i].Label, HudScalePresets[i].Scale));
            float diff = MathF.Abs(GameSettings.HudScale - HudScalePresets[i].Scale);
            if (diff < bestHudDiff)
            {
                bestHudDiff = diff;
                hudSelected = i;
            }
        }
        var hudScaleSelector = new CycleSelector { Caption = "HUD Scale" };
        hudScaleSelector.SetItems(hudOptions, hudSelected);
        hudScaleSelector.SelectedIndexChanged += idx =>
        {
            if (idx >= 0 && idx < HudScalePresets.Length)
            {
                GameSettings.SetHudScale(HudScalePresets[idx].Scale);
                GameSettings.Save();
            }
        };
        _rightContent.AddChild(hudScaleSelector);

        // 3. Camera Zoom selector (live)
        float currentZoom = ctx.GetCameraZoomHeight();
        var zoomOptions = new List<CycleOption>(CameraZoomPresets.Length);
        int zoomSelected = 2;
        float bestZoomDiff = float.MaxValue;
        for (int i = 0; i < CameraZoomPresets.Length; i++)
        {
            zoomOptions.Add(new CycleOption(CameraZoomPresets[i].Label, CameraZoomPresets[i].ZoomHeight));
            float diff = MathF.Abs(currentZoom - CameraZoomPresets[i].ZoomHeight);
            if (diff < bestZoomDiff)
            {
                bestZoomDiff = diff;
                zoomSelected = i;
            }
        }
        var zoomSelector = new CycleSelector { Caption = "Camera Zoom" };
        zoomSelector.SetItems(zoomOptions, zoomSelected);
        zoomSelector.SelectedIndexChanged += idx =>
        {
            if (idx >= 0 && idx < CameraZoomPresets.Length)
            {
                ctx.SetCameraZoomHeight(CameraZoomPresets[idx].ZoomHeight);
            }
        };
        _rightContent.AddChild(zoomSelector);

        // 4. FPS Counter toggle
        var fpsSelector = new CycleSelector { Caption = "FPS Counter" };
        fpsSelector.SetItems(
            new[] { new CycleOption("Off", false), new CycleOption("On", true) },
            GameSettings.ShowFpsCounter ? 1 : 0);
        fpsSelector.SelectedIndexChanged += idx =>
        {
            GameSettings.SetShowFpsCounter(idx == 1);
            GameSettings.Save();
        };
        _rightContent.AddChild(fpsSelector);

        _rightContent.AddChild(new Control { CustomMinimumSize = new Vector2(0f, 6f) });

        var openControlsBtn = new Button
        {
            Text = "  Open Controls Reference",
            Icon = UiIcons.GetIcon("help"),
            CustomMinimumSize = new Vector2(0f, 38f),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(openControlsBtn);
        openControlsBtn.Pressed += () => SwitchRightPane(RightPaneMode.Controls, focusFirstInteractive: false);
        _rightContent.AddChild(openControlsBtn);

        return radarSelector;
    }

    private Control? BuildControlsPane()
    {
        _rightContent.AddChild(MatchOverlayShared.MakeSectionKicker("Controls Reference", UiPalette.AccentPrimary));
        _rightContent.AddChild(MatchOverlayShared.BuildControlsReference());
        return null;
    }

    private void OpenConfirm(
        string title,
        string message,
        string confirmLabel,
        bool isDestructive,
        Action onConfirm)
    {
        _pendingConfirmAction = onConfirm;
        _confirmModal.Open(title, message, confirmLabel, "Cancel", isDestructive);
    }

    private static void ClearChildren(Node host)
    {
        foreach (Node child in host.GetChildren())
        {
            host.RemoveChild(child);
            child.QueueFree();
        }
    }
}
