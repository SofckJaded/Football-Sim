using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.World.Career;
using FootballSim.World.Simulation;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Stage U5 unified broadcast modal for Quick Match Full-Time reports, Career Post-Match summaries,
/// Trial Verdicts, Bench-Start prompts, Substituted-Off prompts, and Career commit errors.
/// Replaces all legacy green <c>CreateCareerOverlay</c> popups and the static Full-Time HUD banner.
/// </summary>
public partial class PostMatchOverlay : Control
{
    private readonly LiquidGlassPanel _panel;
    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _body;
    private readonly HBoxContainer _actionsRow;
    private readonly FooterHintBar _footer;

    private ulong _openedFrame;

    /// <summary>True while any post-match or career matchday modal is visible and trapping focus.</summary>
    public bool IsOpen { get; private set; }

    public PostMatchOverlay()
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
            CustomMinimumSize = new Vector2(860f, 540f),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        _panel.SetPadding(0);
        _panel.SetGlassStyle(new Color(0.045f, 0.068f, 0.112f, 0.90f), blurLod: 3.0f, sheenStrength: 0.05f);
        center.AddChild(_panel);

        var rootStack = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        rootStack.AddThemeConstantOverride("separation", 0);
        _panel.AddContent(rootStack);

        // Scrollable content body
        var bodyMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        bodyMargin.AddThemeConstantOverride("margin_left", 28);
        bodyMargin.AddThemeConstantOverride("margin_right", 28);
        bodyMargin.AddThemeConstantOverride("margin_top", 22);
        bodyMargin.AddThemeConstantOverride("margin_bottom", 14);
        rootStack.AddChild(bodyMargin);

        _scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            FollowFocus = true
        };
        bodyMargin.AddChild(_scroll);

        var scrollPad = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        scrollPad.AddThemeConstantOverride("margin_right", 6);
        _scroll.AddChild(scrollPad);

        _body = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _body.AddThemeConstantOverride("separation", 14);
        scrollPad.AddChild(_body);

        rootStack.AddChild(MatchOverlayShared.MakeDivider(0.12f));

        // Action buttons bar
        var actionsMargin = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        actionsMargin.AddThemeConstantOverride("margin_left", 28);
        actionsMargin.AddThemeConstantOverride("margin_right", 28);
        actionsMargin.AddThemeConstantOverride("margin_top", 14);
        actionsMargin.AddThemeConstantOverride("margin_bottom", 14);
        rootStack.AddChild(actionsMargin);

        _actionsRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.End
        };
        _actionsRow.AddThemeConstantOverride("separation", 10);
        actionsMargin.AddChild(_actionsRow);

        // Footer hint bar
        _footer = new FooterHintBar();
        _footer.SetCompactModalStyle(horizontalPadding: 28, centerHints: false);
        rootStack.AddChild(_footer);
    }

    public override void _Input(InputEvent @event)
    {
        if (!IsOpen || !Visible || !ReferenceEquals(UiFocusManager.ActiveModalRoot, this))
        {
            return;
        }

        if (Engine.GetProcessFrames() == _openedFrame)
        {
            return;
        }

        // Prevent Pause / Cancel from leaking through to MatchClientNode while a mandatory modal is open.
        if (@event.IsActionPressed(UiInputRouter.ActionPause, allowEcho: false) ||
            @event.IsActionPressed("ui_cancel", allowEcho: false))
        {
            GetViewport()?.SetInputAsHandled();
            return;
        }

        // Scroll the post-match report with keyboard arrows / D-pad / Left-Stick / PageUp / PageDown
        // (the action buttons sit horizontally below the scroll region, so vertical input drives scroll).
        if (@event.IsActionPressed("ui_down", allowEcho: true))
        {
            UiFocusManager.ScrollTargetBy(_scroll, 72f);
            GetViewport()?.SetInputAsHandled();
            return;
        }
        if (@event.IsActionPressed("ui_up", allowEcho: true))
        {
            UiFocusManager.ScrollTargetBy(_scroll, -72f);
            GetViewport()?.SetInputAsHandled();
            return;
        }
        if (@event.IsActionPressed("ui_page_down", allowEcho: true))
        {
            UiFocusManager.ScrollTargetBy(_scroll, 260f);
            GetViewport()?.SetInputAsHandled();
            return;
        }
        if (@event.IsActionPressed("ui_page_up", allowEcho: true))
        {
            UiFocusManager.ScrollTargetBy(_scroll, -260f);
            GetViewport()?.SetInputAsHandled();
            return;
        }

        // Also allow mouse wheel scrolling anywhere over the modal even outside the scroll viewport rect.
        if (@event is InputEventMouseButton mb && mb.Pressed &&
            mb.ButtonIndex is MouseButton.WheelDown or MouseButton.WheelUp &&
            !_scroll.GetGlobalRect().HasPoint(mb.Position))
        {
            float factor = mb.Factor > 0f ? mb.Factor : 1f;
            float deltaY = (mb.ButtonIndex == MouseButton.WheelDown ? 64f : -64f) * factor;
            UiFocusManager.ScrollTargetBy(_scroll, deltaY);
            GetViewport()?.SetInputAsHandled();
        }
    }

    /// <summary>Opens the Quick Match Full-Time broadcast report.</summary>
    public void OpenQuickMatchFullTime(
        MatchSimulationEngine engine,
        MatchClubIdentity identity,
        float halfDurationSeconds,
        int? humanPlayerId,
        Action onRematch,
        Action onMatchSetup,
        Action onMainMenu)
    {
        PrepareOpen(identity, compact: false);

        _body.AddChild(MatchOverlayShared.BuildScoreHeader(
            identity,
            engine.Rules.HomeScore,
            engine.Rules.AwayScore,
            "FULL TIME",
            crestSize: 56,
            largeScore: true));

        _body.AddChild(MatchOverlayShared.MakeDivider(0.12f));
        _body.AddChild(MatchOverlayShared.MakeSectionKicker("Match Statistics"));
        _body.AddChild(MatchOverlayShared.BuildTeamStatsComparison(engine.Analytics, identity));

        PanelContainer? humanCard = MatchOverlayShared.BuildHumanPerformanceCard(engine, identity, humanPlayerId);
        if (humanCard is not null)
        {
            _body.AddChild(humanCard);
        }

        _body.AddChild(MatchOverlayShared.MakeDivider(0.10f));
        _body.AddChild(MatchOverlayShared.MakeSectionKicker("Match Events"));
        _body.AddChild(MatchOverlayShared.BuildEventsTimeline(engine, identity, halfDurationSeconds));

        Button mainMenuBtn = AddActionButton("Main Menu", () => CloseAndInvoke(onMainMenu), primary: false);
        Button setupBtn = AddActionButton("Match Setup", () => CloseAndInvoke(onMatchSetup), primary: false);
        Button rematchBtn = AddActionButton("Rematch", () => CloseAndInvoke(onRematch), primary: true);
        WireHorizontalNeighbors(mainMenuBtn, setupBtn, rematchBtn);

        _footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"));

        FinalizeOpen(rematchBtn);
    }

    /// <summary>Opens the Career Post-Match broadcast report with rating badge, stats, and manager reaction.</summary>
    public void OpenCareerPostMatch(
        CareerMatchResult result,
        MatchSimulationEngine engine,
        MatchClubIdentity identity,
        float halfDurationSeconds,
        float conditionBefore01,
        string managerReaction,
        Action onContinue)
    {
        PrepareOpen(identity, compact: false);

        string outcomeText = result.HumanWon ? "VICTORY" : result.HumanDrew ? "DRAW" : "DEFEAT";
        Color outcomeColor = result.HumanWon
            ? UiPalette.SemanticGood
            : result.HumanDrew ? UiPalette.SemanticWarn : UiPalette.SemanticDanger;
        string clubName = result.HumanIsHome ? result.HomeClubName : result.AwayClubName;

        _body.AddChild(MatchOverlayShared.BuildScoreHeader(
            identity,
            result.HomeGoals,
            result.AwayGoals,
            $"FULL TIME · {outcomeText}",
            subtitleText: $"{clubName} — {(result.HumanWon ? "Won" : result.HumanDrew ? "Drew" : "Lost")}",
            crestSize: 56,
            largeScore: true));

        // Career player performance card
        var perfCard = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        perfCard.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        _body.AddChild(perfCard);

        var perfStack = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        perfStack.AddThemeConstantOverride("separation", 10);
        perfCard.AddChild(perfStack);

        if (result.HumanLine is { } line)
        {
            var topRow = new HBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = MouseFilterEnum.Ignore
            };
            topRow.AddThemeConstantOverride("separation", 10);
            perfStack.AddChild(topRow);

            var titleCol = new VBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore
            };
            titleCol.AddThemeConstantOverride("separation", 2);
            topRow.AddChild(titleCol);
            titleCol.AddChild(MatchOverlayShared.MakeSectionKicker("Your Match Report", UiPalette.AccentPrimary));

            var minsLbl = new Label
            {
                Text = $"{line.Minutes} minutes played  ·  {outcomeText}",
                MouseFilter = MouseFilterEnum.Ignore
            };
            minsLbl.AddThemeFontOverride("font", UiTheme.BodySemiBold);
            minsLbl.AddThemeFontSizeOverride("font_size", 14);
            minsLbl.AddThemeColorOverride("font_color", outcomeColor);
            titleCol.AddChild(minsLbl);

            Color ratingColor = line.Rating >= 7.5f
                ? UiPalette.AccentGold
                : line.Rating >= 6.2f
                    ? UiPalette.SemanticGood
                    : line.Rating >= 5.2f
                        ? UiPalette.SemanticWarn
                        : UiPalette.SemanticDanger;
            topRow.AddChild(MatchOverlayShared.MakeBadgePill(
                $"{line.Rating:0.0} / 10",
                ratingColor,
                UiPalette.BorderStrong,
                fontSize: 18));

            // Key stat rows
            var statGrid = new HBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore
            };
            statGrid.AddThemeConstantOverride("separation", 10);
            perfStack.AddChild(statGrid);

            AddStatTile(statGrid, "GOALS / ASSISTS", $"{line.Goals} / {line.Assists}");
            AddStatTile(statGrid, "SHOTS", line.Shots.ToString());
            AddStatTile(statGrid, "PASSES", $"{line.PassesCompleted}/{line.PassesAttempted}");
            AddStatTile(statGrid, "TACKLES / SAVES", $"{line.Tackles} / {line.Saves}");

            var staminaBar = new StatBar
            {
                Title = "Condition",
                BarHeight = 8f,
                Segments = 4
            };
            staminaBar.SetValue(
                line.EndingStamina01 * 100f,
                100f,
                0f,
                $"{conditionBefore01 * 100f:0}% → {line.EndingStamina01 * 100f:0}% (-{line.ConditionCost01 * 100f:0}%)");
            perfStack.AddChild(staminaBar);

            var quoteLbl = new Label
            {
                Text = $"Manager: {managerReaction}",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = MouseFilterEnum.Ignore
            };
            quoteLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
            quoteLbl.AddThemeFontSizeOverride("font_size", 13);
            quoteLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            perfStack.AddChild(quoteLbl);
        }
        else
        {
            perfStack.AddChild(MatchOverlayShared.MakeSectionKicker("Unused Substitute", UiPalette.SemanticWarn));
            var unusedLbl = new Label
            {
                Text = "You did not get on the pitch. The manager kept the same eleven to the end.",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = MouseFilterEnum.Ignore
            };
            unusedLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
            unusedLbl.AddThemeFontSizeOverride("font_size", 14);
            unusedLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            perfStack.AddChild(unusedLbl);
        }

        _body.AddChild(MatchOverlayShared.MakeDivider(0.10f));
        _body.AddChild(MatchOverlayShared.MakeSectionKicker("Match Statistics"));
        _body.AddChild(MatchOverlayShared.BuildTeamStatsComparison(engine.Analytics, identity));

        _body.AddChild(MatchOverlayShared.MakeDivider(0.10f));
        _body.AddChild(MatchOverlayShared.MakeSectionKicker("Match Events"));
        _body.AddChild(MatchOverlayShared.BuildEventsTimeline(engine, identity, halfDurationSeconds));

        Button continueBtn = AddActionButton("Continue to Career Hub", () => CloseAndInvoke(onContinue), primary: true);
        _footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Accept, "Continue"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"));

        FinalizeOpen(continueBtn);
    }

    /// <summary>Opens the Career Trial Scrimmage verdict modal.</summary>
    public void OpenTrialPostMatch(
        TrialVerdict verdict,
        MatchSimulationEngine engine,
        MatchClubIdentity identity,
        float halfDurationSeconds,
        Action onContinue)
    {
        PrepareOpen(identity, compact: false);

        _body.AddChild(MatchOverlayShared.BuildScoreHeader(
            identity,
            engine.Rules.HomeScore,
            engine.Rules.AwayScore,
            "TRIAL FULL TIME",
            crestSize: 56,
            largeScore: true));

        var verdictCard = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        verdictCard.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        _body.AddChild(verdictCard);

        var stack = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        stack.AddThemeConstantOverride("separation", 10);
        verdictCard.AddChild(stack);

        var header = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        header.AddThemeConstantOverride("separation", 10);
        stack.AddChild(header);

        string verdictLabel = verdict.Kind switch
        {
            TrialVerdictKind.StrongOffer => "STRONG CONTRACT OFFER",
            TrialVerdictKind.SquadOffer => "SQUAD / YOUTH CONTRACT OFFER",
            _ => "TRIAL UNSUCCESSFUL"
        };
        Color verdictColor = verdict.OfferEarned ? UiPalette.SemanticGood : UiPalette.SemanticWarn;

        var leftCol = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        leftCol.AddThemeConstantOverride("separation", 2);
        header.AddChild(leftCol);
        leftCol.AddChild(MatchOverlayShared.MakeSectionKicker("Scout Verdict", verdictColor));

        var headline = new Label { Text = verdictLabel, MouseFilter = MouseFilterEnum.Ignore };
        UiTheme.ApplyDisplayFont(headline, 24);
        headline.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        leftCol.AddChild(headline);

        header.AddChild(MatchOverlayShared.MakeBadgePill(
            $"{verdict.Rating:0.0} / 10",
            verdict.OfferEarned ? UiPalette.AccentGold : UiPalette.SemanticWarn,
            UiPalette.BorderStrong,
            fontSize: 18));

        var expLbl = new Label
        {
            Text = verdict.Explanation,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore
        };
        expLbl.AddThemeFontOverride("font", UiTheme.BodyMedium);
        expLbl.AddThemeFontSizeOverride("font_size", 14);
        expLbl.AddThemeColorOverride("font_color", verdictColor);
        stack.AddChild(expLbl);

        foreach (string note in verdict.FeedbackSentences)
        {
            var noteLbl = new Label
            {
                Text = $"•  {note}",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = MouseFilterEnum.Ignore
            };
            noteLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
            noteLbl.AddThemeFontSizeOverride("font_size", 13);
            noteLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            stack.AddChild(noteLbl);
        }

        _body.AddChild(MatchOverlayShared.MakeDivider(0.10f));
        _body.AddChild(MatchOverlayShared.MakeSectionKicker("Match Statistics"));
        _body.AddChild(MatchOverlayShared.BuildTeamStatsComparison(engine.Analytics, identity));

        _body.AddChild(MatchOverlayShared.MakeDivider(0.10f));
        _body.AddChild(MatchOverlayShared.MakeSectionKicker("Match Events"));
        _body.AddChild(MatchOverlayShared.BuildEventsTimeline(engine, identity, halfDurationSeconds));

        Button continueBtn = AddActionButton("Continue to Career Hub", () => CloseAndInvoke(onContinue), primary: true);
        _footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Accept, "Continue"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"));

        FinalizeOpen(continueBtn);
    }

    /// <summary>Opens the Career Bench-Start prompt modal.</summary>
    public void OpenBenchStart(
        MatchClubIdentity identity,
        Action onFastSimToSubIn,
        Action onWatchFromBench)
    {
        PrepareOpen(identity, compact: true);

        _body.AddChild(MatchOverlayShared.BuildScoreHeader(
            identity,
            0,
            0,
            "PRE-MATCH · ON THE BENCH",
            crestSize: 48,
            largeScore: false));

        _body.AddChild(MatchOverlayShared.MakeDivider(0.10f));

        var infoLbl = new Label
        {
            Text = "You are starting today's match on the substitutes' bench. Fast-sim until the manager calls you on (you'll take live control at that exact minute), or watch live from the touchline.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        infoLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
        infoLbl.AddThemeFontSizeOverride("font_size", 14);
        infoLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        _body.AddChild(infoLbl);

        Button watchBtn = AddActionButton("Watch from Bench", () => CloseAndInvoke(onWatchFromBench), primary: false);
        Button fastSimBtn = AddActionButton("Fast-Sim to Sub-In", () => CloseAndInvoke(onFastSimToSubIn), primary: true);
        WireHorizontalNeighbors(watchBtn, fastSimBtn);

        _footer.SetHints(new FooterHintItem(InputPromptGlyph.Accept, "Select"));
        FinalizeOpen(fastSimBtn);
    }

    /// <summary>Opens the Career Substituted-Off touchline modal.</summary>
    public void OpenSubstitutedOff(
        MatchClubIdentity identity,
        int exitMinute,
        float liveRating,
        int homeScore,
        int awayScore,
        Action onSimToFullTime,
        Action onWatchRemainder)
    {
        PrepareOpen(identity, compact: true);

        _body.AddChild(MatchOverlayShared.BuildScoreHeader(
            identity,
            homeScore,
            awayScore,
            $"SUBSTITUTED · {exitMinute}'",
            crestSize: 48,
            largeScore: false));

        _body.AddChild(MatchOverlayShared.MakeDivider(0.10f));

        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        row.AddThemeConstantOverride("separation", 12);
        _body.AddChild(row);

        var msg = new Label
        {
            Text = "The manager has brought you off for fresh legs. Choose whether to simulate the remainder to full time or watch from the touchline.",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        msg.AddThemeFontOverride("font", UiTheme.BodyFont);
        msg.AddThemeFontSizeOverride("font_size", 14);
        msg.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        row.AddChild(msg);

        row.AddChild(MatchOverlayShared.MakeBadgePill(
            $"{liveRating:0.0} RTG",
            liveRating >= 7.0f ? UiPalette.AccentGold : UiPalette.AccentPrimary,
            UiPalette.BorderStrong,
            fontSize: 16));

        Button watchBtn = AddActionButton("Watch Remainder", () => CloseAndInvoke(onWatchRemainder), primary: false);
        Button simBtn = AddActionButton("Sim to Full Time", () => CloseAndInvoke(onSimToFullTime), primary: true);
        WireHorizontalNeighbors(watchBtn, simBtn);

        _footer.SetHints(new FooterHintItem(InputPromptGlyph.Accept, "Select"));
        FinalizeOpen(simBtn);
    }

    /// <summary>Opens the Career commit-error modal with safe navigation back to the hub.</summary>
    public void OpenCareerError(MatchClubIdentity identity, string errorMessage, Action onBackToHub)
    {
        PrepareOpen(identity, compact: true, dangerAccent: true);

        _body.AddChild(MatchOverlayShared.MakeSectionKicker("Career Match Error", UiPalette.SemanticDanger));

        var title = new Label { Text = "MATCH NOT RECORDED" };
        UiTheme.ApplyDisplayFont(title, 28);
        title.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        _body.AddChild(title);

        var errLbl = new Label
        {
            Text = errorMessage,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        errLbl.AddThemeFontOverride("font", UiTheme.BodyMedium);
        errLbl.AddThemeFontSizeOverride("font_size", 14);
        errLbl.AddThemeColorOverride("font_color", UiPalette.SemanticWarn);
        _body.AddChild(errLbl);

        var hintLbl = new Label
        {
            Text = "Your career is still on this matchday, so you can play or simulate the fixture again from the hub.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        hintLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
        hintLbl.AddThemeFontSizeOverride("font_size", 13);
        hintLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        _body.AddChild(hintLbl);

        Button backBtn = AddActionButton("Back to Career Hub", () => CloseAndInvoke(onBackToHub), primary: true);
        _footer.SetHints(new FooterHintItem(InputPromptGlyph.Accept, "Continue"));
        FinalizeOpen(backBtn);
    }

    /// <summary>Closes the modal silently without firing any action callback.</summary>
    public void CloseSilent()
    {
        if (!IsOpen) return;
        IsOpen = false;
        Visible = false;
        UiFocusManager.SetPrimaryScrollHost(null);
        UiFocusManager.PopModal(this);
    }

    private void PrepareOpen(MatchClubIdentity identity, bool compact, bool dangerAccent = false)
    {
        ClearChildren(_body);
        ClearChildren(_actionsRow);
        _scroll.ScrollVertical = 0;
        _openedFrame = Engine.GetProcessFrames();

        Vector2 viewportSize = GetViewportRect().Size;
        if (compact)
        {
            float w = MathF.Min(640f, MathF.Max(460f, viewportSize.X - 64f));
            _panel.CustomMinimumSize = new Vector2(w, 0f);
            _scroll.CustomMinimumSize = new Vector2(0f, 180f);
        }
        else
        {
            float w = MathF.Min(860f, MathF.Max(660f, viewportSize.X - 64f));
            float h = MathF.Min(600f, MathF.Max(460f, viewportSize.Y - 64f));
            _panel.CustomMinimumSize = new Vector2(w, h);
            _scroll.CustomMinimumSize = Vector2.Zero;
        }

        if (dangerAccent)
        {
            _panel.SetAccentTints(UiPalette.SemanticDanger, UiPalette.SemanticDanger, washStrength: 0.16f, topStripePx: 2f);
        }
        else
        {
            Color homeTint = MatchOverlayShared.EnsureLegibleAccent(identity.HomePrimary);
            Color awayTint = MatchOverlayShared.ResolveAwayBarColor(homeTint, identity.AwayPrimary, identity.AwaySecondary);
            _panel.SetAccentTints(homeTint, awayTint, washStrength: 0.16f, topStripePx: 2f);
        }
    }

    private void FinalizeOpen(Control initialFocus)
    {
        Visible = true;
        IsOpen = true;
        UiFocusManager.SetPrimaryScrollHost(_scroll);
        UiFocusManager.PushModal(this, initialFocus);
    }

    private void CloseAndInvoke(Action callback)
    {
        CloseSilent();
        callback();
    }

    private Button AddActionButton(string label, Action onPressed, bool primary)
    {
        var button = new Button
        {
            Text = label,
            CustomMinimumSize = new Vector2(150f, 40f),
            FocusMode = FocusModeEnum.All
        };
        if (primary)
            UiTheme.ApplyPrimaryButton(button);
        else
            UiTheme.ApplySecondaryButton(button);
        button.Pressed += onPressed;
        _actionsRow.AddChild(button);
        return button;
    }

    private static void WireHorizontalNeighbors(params Button[] buttons)
    {
        if (buttons.Length < 2) return;
        for (int i = 0; i < buttons.Length; i++)
        {
            Button prev = buttons[(i - 1 + buttons.Length) % buttons.Length];
            Button next = buttons[(i + 1) % buttons.Length];
            buttons[i].FocusNeighborLeft = buttons[i].GetPathTo(prev);
            buttons[i].FocusNeighborRight = buttons[i].GetPathTo(next);
        }
    }

    private static void AddStatTile(HBoxContainer host, string caption, string value)
    {
        var panel = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        var style = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.56f),
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = 10,
            ContentMarginRight = 10,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(UiPalette.RadiusSm);
        panel.AddThemeStyleboxOverride("panel", style);

        var col = new VBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        col.AddThemeConstantOverride("separation", 2);
        panel.AddChild(col);

        var valLbl = new Label
        {
            Text = value,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        valLbl.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        valLbl.AddThemeFontSizeOverride("font_size", 15);
        valLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        col.AddChild(valLbl);

        var capLbl = new Label
        {
            Text = caption,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        capLbl.AddThemeFontOverride("font", UiTheme.DisplaySemiBold);
        capLbl.AddThemeFontSizeOverride("font_size", 10);
        capLbl.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        col.AddChild(capLbl);

        host.AddChild(panel);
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
