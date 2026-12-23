using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.Core;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.Locomotion;
using FootballSim.Presentation;
using FootballSim.Rules;
using FootballSim.World.Bridge;
using FootballSim.World.Simulation;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Presentation-only club &amp; mode identity passed from <see cref="MatchClientNode"/> or
/// <see cref="FreeTrainingNode"/> into the unified Pause and Post-Match overlays.
/// </summary>
public sealed record MatchClubIdentity(
    int HomeClubId,
    string HomeName,
    string HomeShortCode,
    Color HomePrimary,
    Color HomeSecondary,
    int AwayClubId,
    string AwayName,
    string AwayShortCode,
    Color AwayPrimary,
    Color AwaySecondary,
    IReadOnlyDictionary<int, string>? PlayerSurnames,
    string ModeBadge,
    KitSelectionMode HomeKitMode = KitSelectionMode.Auto,
    KitSelectionMode AwayKitMode = KitSelectionMode.Auto)
{
    /// <summary>Generic HOME vs AWAY identity used when no world club setup is active.</summary>
    public static MatchClubIdentity Generic(string modeBadge = "QUICK MATCH") => new(
        QuickMatchWorld.GenericClubId,
        "HOME",
        "HOM",
        UiPalette.GenericHomePrimary,
        UiPalette.GenericHomeSecondary,
        QuickMatchWorld.GenericClubId,
        "AWAY",
        "AWY",
        UiPalette.GenericAwayPrimary,
        UiPalette.GenericAwaySecondary,
        null,
        modeBadge);
}

/// <summary>
/// Shared broadcast modal builders used by both <see cref="MatchPauseOverlay"/> and
/// <see cref="PostMatchOverlay"/> so match headers, team stat comparison bars, event timelines,
/// human performance cards, and controls references stay visually identical across all modes.
/// </summary>
internal static partial class MatchOverlayShared
{
    private readonly record struct TimelineItem(
        float RawSeconds,
        string MinuteText,
        string IconName,
        Color IconTint,
        TeamId Team,
        string PrimaryText,
        string SecondaryText);

    /// <summary>
    /// Dual-sided horizontal comparison bar (Home share on left, Away share on right) with a 2px
    /// architectural split divider and crisp rounded edges.
    /// </summary>
    private sealed partial class SplitBarTrack : Control
    {
        private readonly float _homeShare;
        private readonly Color _homeColor;
        private readonly Color _awayColor;

        public SplitBarTrack(float homeShare, Color homeColor, Color awayColor)
        {
            _homeShare = Math.Clamp(homeShare, 0f, 1f);
            _homeColor = homeColor;
            _awayColor = awayColor;
            SizeFlagsHorizontal = SizeFlags.ExpandFill;
            CustomMinimumSize = new Vector2(120f, 7f);
            MouseFilter = MouseFilterEnum.Ignore;
        }

        public override void _Draw()
        {
            Vector2 size = Size;
            if (size.X <= 2f || size.Y <= 1f) return;

            DrawRect(new Rect2(Vector2.Zero, size), UiPalette.SurfacePressed, filled: true);

            float gap = 2f;
            float usableW = MathF.Max(0f, size.X - gap);
            float homeW = MathF.Round(usableW * _homeShare);
            float awayW = MathF.Max(0f, usableW - homeW);

            if (homeW > 0.5f)
            {
                DrawRect(new Rect2(0f, 0f, homeW, size.Y), _homeColor, filled: true);
            }

            if (awayW > 0.5f)
            {
                DrawRect(new Rect2(homeW + gap, 0f, awayW, size.Y), _awayColor, filled: true);
            }

            DrawRect(new Rect2(Vector2.Zero, size), UiPalette.BorderSubtle, filled: false, width: 1f);
        }
    }

    /// <summary>Creates a subtle horizontal divider rule.</summary>
    public static ColorRect MakeDivider(float alpha = 0.12f) => new()
    {
        Color = UiPalette.WithAlpha(Colors.White, alpha),
        CustomMinimumSize = new Vector2(0f, 1f),
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        MouseFilter = Control.MouseFilterEnum.Ignore
    };

    /// <summary>Creates an uppercase section kicker label (Barlow Condensed SemiBold, muted/secondary).</summary>
    public static Label MakeSectionKicker(string text, Color? color = null)
    {
        var label = new Label
        {
            Text = text.ToUpperInvariant(),
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        label.AddThemeFontOverride("font", UiTheme.DisplaySemiBold);
        label.AddThemeFontSizeOverride("font_size", 13);
        label.AddThemeColorOverride("font_color", color ?? UiPalette.TextSecondary);
        return label;
    }

    /// <summary>Creates a dark-glass pill badge with crisp text (never muddy low-alpha gold fills).</summary>
    public static PanelContainer MakeBadgePill(string text, Color textColor, Color? borderColor = null, int fontSize = 12)
    {
        var pill = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        pill.AddThemeStyleboxOverride("panel", UiTheme.PillBadge(
            UiPalette.WithAlpha(UiPalette.BgCanvas, 0.72f),
            borderColor ?? UiPalette.BorderStrong));

        var lbl = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        lbl.AddThemeFontOverride("font", UiTheme.DisplayFont);
        lbl.AddThemeFontSizeOverride("font_size", fontSize);
        lbl.AddThemeColorOverride("font_color", textColor);
        pill.AddChild(lbl);
        return pill;
    }

    /// <summary>
    /// Builds the broadcast match scoreboard header with both club crests, club names, large tabular
    /// scoreline, accelerated match minute / status pill, and competition/mode badge.
    /// </summary>
    public static Control BuildScoreHeader(
        MatchClubIdentity identity,
        int homeScore,
        int awayScore,
        string clockBadgeText,
        string? subtitleText = null,
        int crestSize = 48,
        bool largeScore = false,
        bool showModeBadge = true)
    {
        var root = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        root.AddThemeConstantOverride("separation", 8);

        // Top meta row: optional Mode badge + live minute / status pill.
        var metaRow = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        metaRow.AddThemeConstantOverride("separation", 8);
        root.AddChild(metaRow);

        if (showModeBadge)
        {
            metaRow.AddChild(MakeBadgePill(
                identity.ModeBadge.ToUpperInvariant(),
                UiPalette.TextSecondary,
                UiPalette.BorderSubtle,
                fontSize: 11));
        }
        metaRow.AddChild(MakeBadgePill(
            clockBadgeText.ToUpperInvariant(),
            UiPalette.AccentPrimary,
            UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.55f),
            fontSize: 12));

        // Main scoreboard row: [Home Crest + Name]  [Score - Score]  [Name + Away Crest]
        var board = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        board.AddThemeConstantOverride("separation", 14);
        root.AddChild(board);

        // Home side (right-aligned toward the score).
        var homeSide = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.End,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        homeSide.AddThemeConstantOverride("separation", 10);
        board.AddChild(homeSide);

        var homeTextBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        homeTextBox.AddThemeConstantOverride("separation", 1);
        homeSide.AddChild(homeTextBox);

        var homeNameLbl = new Label
        {
            Text = identity.HomeName,
            HorizontalAlignment = HorizontalAlignment.Right,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        homeNameLbl.AddThemeFontOverride("font", UiTheme.BodyBold);
        homeNameLbl.AddThemeFontSizeOverride("font_size", largeScore ? 16 : 14);
        homeNameLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        homeTextBox.AddChild(homeNameLbl);

        var homeCodeLbl = new Label
        {
            Text = identity.HomeShortCode,
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        homeCodeLbl.AddThemeFontOverride("font", UiTheme.DisplaySemiBold);
        homeCodeLbl.AddThemeFontSizeOverride("font_size", 11);
        homeCodeLbl.AddThemeColorOverride("font_color", EnsureLegibleAccent(identity.HomePrimary));
        homeTextBox.AddChild(homeCodeLbl);

        var homeCrest = new ClubCrestControl();
        if (identity.HomeClubId <= QuickMatchWorld.GenericClubId)
            homeCrest.SetGeneric(isAway: false, crestSize);
        else
            homeCrest.SetClub(identity.HomeClubId, identity.HomeName, identity.HomeShortCode, identity.HomePrimary, identity.HomeSecondary, crestSize);
        homeSide.AddChild(homeCrest);

        // Center score box.
        var scorePanel = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        var scoreStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.78f),
            BorderColor = UiPalette.BorderStrong,
            ContentMarginLeft = largeScore ? 20 : 14,
            ContentMarginRight = largeScore ? 20 : 14,
            ContentMarginTop = largeScore ? 6 : 4,
            ContentMarginBottom = largeScore ? 6 : 4
        };
        scoreStyle.SetBorderWidthAll(1);
        scoreStyle.SetCornerRadiusAll(UiPalette.RadiusSm);
        scorePanel.AddThemeStyleboxOverride("panel", scoreStyle);
        board.AddChild(scorePanel);

        var scoreLbl = new Label
        {
            Text = $"{homeScore}  –  {awayScore}",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        UiTheme.ApplyDisplayFont(scoreLbl, largeScore ? 38 : 30, tabular: true);
        scoreLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        scorePanel.AddChild(scoreLbl);

        // Away side (left-aligned away from the score).
        var awaySide = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Begin,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        awaySide.AddThemeConstantOverride("separation", 10);
        board.AddChild(awaySide);

        var awayCrest = new ClubCrestControl();
        if (identity.AwayClubId <= QuickMatchWorld.GenericClubId)
            awayCrest.SetGeneric(isAway: true, crestSize);
        else
            awayCrest.SetClub(identity.AwayClubId, identity.AwayName, identity.AwayShortCode, identity.AwayPrimary, identity.AwaySecondary, crestSize);
        awaySide.AddChild(awayCrest);

        var awayTextBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        awayTextBox.AddThemeConstantOverride("separation", 1);
        awaySide.AddChild(awayTextBox);

        var awayNameLbl = new Label
        {
            Text = identity.AwayName,
            HorizontalAlignment = HorizontalAlignment.Left,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        awayNameLbl.AddThemeFontOverride("font", UiTheme.BodyBold);
        awayNameLbl.AddThemeFontSizeOverride("font_size", largeScore ? 16 : 14);
        awayNameLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        awayTextBox.AddChild(awayNameLbl);

        var awayCodeLbl = new Label
        {
            Text = identity.AwayShortCode,
            HorizontalAlignment = HorizontalAlignment.Left,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        awayCodeLbl.AddThemeFontOverride("font", UiTheme.DisplaySemiBold);
        awayCodeLbl.AddThemeFontSizeOverride("font_size", 11);
        awayCodeLbl.AddThemeColorOverride("font_color", ResolveAwayBarColor(identity.HomePrimary, identity.AwayPrimary, identity.AwaySecondary));
        awayTextBox.AddChild(awayCodeLbl);

        if (!string.IsNullOrWhiteSpace(subtitleText))
        {
            var sub = new Label
            {
                Text = subtitleText,
                HorizontalAlignment = HorizontalAlignment.Center,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            sub.AddThemeFontOverride("font", UiTheme.BodyFont);
            sub.AddThemeFontSizeOverride("font_size", 13);
            sub.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            root.AddChild(sub);
        }

        return root;
    }

    /// <summary>
    /// Builds the team-vs-team live stats comparison block (Possession %, Shots, Passes, Pass Accuracy %)
    /// directly from <see cref="MatchAnalyticsSummary"/>.
    /// </summary>
    public static VBoxContainer BuildTeamStatsComparison(
        MatchAnalyticsSummary analytics,
        MatchClubIdentity identity)
    {
        var box = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        box.AddThemeConstantOverride("separation", 9);

        Color homeColor = EnsureLegibleAccent(identity.HomePrimary);
        Color awayColor = ResolveAwayBarColor(homeColor, identity.AwayPrimary, identity.AwaySecondary);

        int homePoss = (int)MathF.Round(analytics.HomePossessionShare * 100f);
        int awayPoss = 100 - homePoss;
        AddComparisonRow(
            box,
            "Possession",
            $"{homePoss}%",
            $"{awayPoss}%",
            analytics.HomePossessionShare,
            homeColor,
            awayColor);

        int totalShots = analytics.HomeShots + analytics.AwayShots;
        float shotsShare = totalShots > 0 ? (float)analytics.HomeShots / totalShots : 0.5f;
        AddComparisonRow(
            box,
            "Shots",
            analytics.HomeShots.ToString(),
            analytics.AwayShots.ToString(),
            shotsShare,
            homeColor,
            awayColor);

        int totalCompleted = analytics.HomePassesCompleted + analytics.AwayPassesCompleted;
        float passShare = totalCompleted > 0 ? (float)analytics.HomePassesCompleted / totalCompleted : 0.5f;
        AddComparisonRow(
            box,
            "Passes",
            $"{analytics.HomePassesCompleted}/{analytics.HomePassesAttempted}",
            $"{analytics.AwayPassesCompleted}/{analytics.AwayPassesAttempted}",
            passShare,
            homeColor,
            awayColor);

        int homeAcc = (int)MathF.Round(analytics.HomePassCompletionShare * 100f);
        int awayAcc = (int)MathF.Round(analytics.AwayPassCompletionShare * 100f);
        int accSum = homeAcc + awayAcc;
        float accShare = accSum > 0 ? (float)homeAcc / accSum : 0.5f;
        AddComparisonRow(
            box,
            "Pass Accuracy",
            $"{homeAcc}%",
            $"{awayAcc}%",
            accShare,
            homeColor,
            awayColor);

        return box;
    }

    private static void AddComparisonRow(
        VBoxContainer host,
        string label,
        string homeValue,
        string awayValue,
        float homeShare,
        Color homeColor,
        Color awayColor)
    {
        var row = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        row.AddThemeConstantOverride("separation", 4);
        host.AddChild(row);

        var header = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        row.AddChild(header);

        var homeLbl = new Label
        {
            Text = homeValue,
            CustomMinimumSize = new Vector2(68f, 0f),
            HorizontalAlignment = HorizontalAlignment.Left,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        homeLbl.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        homeLbl.AddThemeFontSizeOverride("font_size", 13);
        homeLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        header.AddChild(homeLbl);

        var titleLbl = new Label
        {
            Text = label.ToUpperInvariant(),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        titleLbl.AddThemeFontOverride("font", UiTheme.DisplaySemiBold);
        titleLbl.AddThemeFontSizeOverride("font_size", 12);
        titleLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        header.AddChild(titleLbl);

        var awayLbl = new Label
        {
            Text = awayValue,
            CustomMinimumSize = new Vector2(68f, 0f),
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        awayLbl.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        awayLbl.AddThemeFontSizeOverride("font_size", 13);
        awayLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        header.AddChild(awayLbl);

        row.AddChild(new SplitBarTrack(homeShare, homeColor, awayColor));
    }

    /// <summary>
    /// Builds the match events timeline (Goals, Yellow/Red Cards, Substitutions) with accelerated
    /// broadcast minutes and monochrome SVG icons.
    /// </summary>
    public static VBoxContainer BuildEventsTimeline(
        MatchSimulationEngine engine,
        MatchClubIdentity identity,
        float halfDurationSeconds)
    {
        var list = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        list.AddThemeConstantOverride("separation", 5);

        var items = new List<TimelineItem>();
        IReadOnlyList<MatchRuleEvent> ruleEvents = engine.Rules.Events;
        for (int i = 0; i < ruleEvents.Count; i++)
        {
            MatchRuleEvent ev = ruleEvents[i];
            if (ev.EventType is not ("Goal" or "YellowCard" or "RedCard"))
            {
                continue;
            }

            MatchPeriod period = ev.MatchTimeSeconds > halfDurationSeconds + 0.05f
                ? MatchPeriod.SecondHalf
                : MatchPeriod.FirstHalf;
            MatchPhase phase = period == MatchPeriod.SecondHalf ? MatchPhase.SecondHalf : MatchPhase.FirstHalf;
            string minuteText = MatchDisplayClock.FormatMatchMinute(ev.MatchTimeSeconds, halfDurationSeconds, period, phase);

            if (ev.EventType == "Goal")
            {
                int? creditId = ev.IsOwnGoal ? ev.OwnGoalPlayerId : (ev.ScorerPlayerId ?? ev.PlayerId);
                string playerLabel = ResolvePlayerName(engine, identity, creditId);
                string detail = ev.IsOwnGoal ? $"{playerLabel} (OG)" : playerLabel;
                string teamCode = ev.Team == TeamId.Home ? identity.HomeShortCode : identity.AwayShortCode;
                items.Add(new TimelineItem(ev.MatchTimeSeconds, minuteText, "ball", UiPalette.AccentPrimary, ev.Team, detail, $"GOAL · {teamCode}"));
            }
            else if (ev.EventType == "YellowCard")
            {
                string playerLabel = ResolvePlayerName(engine, identity, ev.PlayerId);
                string teamCode = ev.Team == TeamId.Home ? identity.HomeShortCode : identity.AwayShortCode;
                items.Add(new TimelineItem(ev.MatchTimeSeconds, minuteText, "card-yellow", UiPalette.SemanticWarn, ev.Team, playerLabel, $"YELLOW · {teamCode}"));
            }
            else if (ev.EventType == "RedCard")
            {
                string playerLabel = ResolvePlayerName(engine, identity, ev.PlayerId);
                string teamCode = ev.Team == TeamId.Home ? identity.HomeShortCode : identity.AwayShortCode;
                items.Add(new TimelineItem(ev.MatchTimeSeconds, minuteText, "card-red", UiPalette.SemanticDanger, ev.Team, playerLabel, $"RED CARD · {teamCode}"));
            }
        }

        IReadOnlyList<MatchSubstitutionEvent> subs = engine.ExecutedSubstitutions;
        for (int i = 0; i < subs.Count; i++)
        {
            MatchSubstitutionEvent sub = subs[i];
            float rawSeconds = sub.MatchMinute * 60f;
            MatchPeriod period = rawSeconds > halfDurationSeconds + 0.05f
                ? MatchPeriod.SecondHalf
                : MatchPeriod.FirstHalf;
            MatchPhase phase = period == MatchPeriod.SecondHalf ? MatchPhase.SecondHalf : MatchPhase.FirstHalf;
            string minuteText = MatchDisplayClock.FormatMatchMinute(rawSeconds, halfDurationSeconds, period, phase);
            string outName = ResolvePlayerName(engine, identity, sub.OutgoingPlayerId);
            string inName = !string.IsNullOrWhiteSpace(sub.IncomingName)
                ? sub.IncomingName
                : ResolvePlayerName(engine, identity, sub.IncomingPlayerId);
            string teamCode = sub.Team == TeamId.Home ? identity.HomeShortCode : identity.AwayShortCode;
            items.Add(new TimelineItem(rawSeconds, minuteText, "sub-arrows", UiPalette.TextSecondary, sub.Team, $"{inName} on for {outName}", $"SUB · {teamCode}"));
        }

        items.Sort((a, b) => a.RawSeconds.CompareTo(b.RawSeconds));

        if (items.Count == 0)
        {
            var empty = new Label
            {
                Text = "No goals, cards, or substitutions recorded yet.",
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            empty.AddThemeFontOverride("font", UiTheme.BodyFont);
            empty.AddThemeFontSizeOverride("font_size", 12);
            empty.AddThemeColorOverride("font_color", UiPalette.TextMuted);
            list.AddChild(empty);
            return list;
        }

        for (int i = 0; i < items.Count; i++)
        {
            TimelineItem item = items[i];
            var rowPanel = new PanelContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            rowPanel.AddThemeStyleboxOverride("panel", i % 2 == 0 ? UiTheme.TableRowEven() : UiTheme.TableRowOdd());

            var row = new HBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            row.AddThemeConstantOverride("separation", 8);
            rowPanel.AddChild(row);

            var minLbl = new Label
            {
                Text = item.MinuteText,
                CustomMinimumSize = new Vector2(40f, 0f),
                HorizontalAlignment = HorizontalAlignment.Right,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            minLbl.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
            minLbl.AddThemeFontSizeOverride("font_size", 12);
            minLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            row.AddChild(minLbl);

            var icon = new TextureRect
            {
                Texture = UiIcons.GetIcon(item.IconName),
                CustomMinimumSize = new Vector2(14f, 14f),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Modulate = item.IconTint,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            row.AddChild(icon);

            var nameLbl = new Label
            {
                Text = item.PrimaryText,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                ClipText = true,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            nameLbl.AddThemeFontOverride("font", UiTheme.BodySemiBold);
            nameLbl.AddThemeFontSizeOverride("font_size", 12);
            nameLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
            row.AddChild(nameLbl);

            var tagLbl = new Label
            {
                Text = item.SecondaryText,
                HorizontalAlignment = HorizontalAlignment.Right,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            tagLbl.AddThemeFontOverride("font", UiTheme.DisplaySemiBold);
            tagLbl.AddThemeFontSizeOverride("font_size", 11);
            tagLbl.AddThemeColorOverride("font_color", item.IconTint);
            row.AddChild(tagLbl);

            list.AddChild(rowPanel);
        }

        return list;
    }

    /// <summary>
    /// Builds the compact "Your Performance" summary card shown when the human is locked to a player.
    /// </summary>
    public static PanelContainer? BuildHumanPerformanceCard(
        MatchSimulationEngine engine,
        MatchClubIdentity identity,
        int? humanPlayerId)
    {
        if (!humanPlayerId.HasValue) return null;

        MatchPlayerPerformance? perf = engine.PlayerStats.Get(humanPlayerId.Value);
        if (perf is null) return null;

        FootballerState? livePlayer = null;
        for (int i = 0; i < engine.Players.Count; i++)
        {
            if (engine.Players[i].Id == humanPlayerId.Value)
            {
                livePlayer = engine.Players[i];
                break;
            }
        }

        bool isHome = perf.Team == TeamId.Home;
        int teamGoals = isHome ? engine.Rules.HomeScore : engine.Rules.AwayScore;
        int oppGoals = isHome ? engine.Rules.AwayScore : engine.Rules.HomeScore;
        float poss = isHome ? engine.Analytics.HomePossessionShare : 1f - engine.Analytics.HomePossessionShare;
        float liveRating = MatchRatingCalculator.Rate(perf, isHome, teamGoals, oppGoals, perf.Role, poss);
        if (liveRating < 1.0f)
        {
            // Mid-match before full-time minutes are finalised, compute a responsive live baseline.
            liveRating = Math.Clamp(
                6.0f +
                perf.Goals * 1.1f +
                perf.Assists * 0.7f +
                perf.Shots * 0.12f +
                perf.PassesCompleted * 0.04f +
                perf.Tackles * 0.22f +
                perf.Saves * 0.30f -
                perf.YellowCards * 0.4f -
                perf.RedCards * 1.5f,
                4.0f,
                10.0f);
        }
        float stamina01 = livePlayer?.Stamina01 ?? perf.EndingStamina01;
        string? surname = null;
        if (identity.PlayerSurnames is not null &&
            identity.PlayerSurnames.TryGetValue(humanPlayerId.Value, out string? mapped) &&
            !string.IsNullOrWhiteSpace(mapped))
        {
            surname = mapped;
        }
        else if (!string.IsNullOrWhiteSpace(perf.Name))
        {
            surname = perf.Name;
        }

        string headerLine = surname is not null
            ? $"#{perf.ShirtNumber} {surname}  ·  {perf.Role}"
            : $"#{perf.ShirtNumber}  ·  {perf.Role}";

        var card = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        card.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());

        var stack = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        stack.AddThemeConstantOverride("separation", 8);
        card.AddChild(stack);

        // Header row: YOUR PERFORMANCE · Player Name + Rating Pill.
        var header = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        header.AddThemeConstantOverride("separation", 8);
        stack.AddChild(header);

        var leftTitle = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        leftTitle.AddThemeConstantOverride("separation", 1);
        header.AddChild(leftTitle);

        leftTitle.AddChild(MakeSectionKicker("Your Performance", UiPalette.AccentPrimary));

        var nameLbl = new Label
        {
            Text = headerLine,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        nameLbl.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        nameLbl.AddThemeFontSizeOverride("font_size", 13);
        nameLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        leftTitle.AddChild(nameLbl);

        Color ratingColor = liveRating >= 7.5f
            ? UiPalette.AccentGold
            : liveRating >= 6.2f
                ? UiPalette.SemanticGood
                : liveRating >= 5.2f
                    ? UiPalette.SemanticWarn
                    : UiPalette.SemanticDanger;
        header.AddChild(MakeBadgePill($"{liveRating:0.0} RTG", ratingColor, UiPalette.BorderStrong, fontSize: 14));

        // 4 compact metric tiles: Passes | Shots | G/A | Tackles/Saves
        var metrics = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        metrics.AddThemeConstantOverride("separation", 8);
        stack.AddChild(metrics);

        AddMiniMetric(metrics, "PASSES", $"{perf.PassesCompleted}/{perf.PassesAttempted}");
        AddMiniMetric(metrics, "SHOTS", perf.Shots.ToString());
        AddMiniMetric(metrics, "G / A", $"{perf.Goals} / {perf.Assists}");
        AddMiniMetric(metrics, perf.Role == TacticalRole.Goalkeeper ? "SAVES" : "TACKLES",
            perf.Role == TacticalRole.Goalkeeper ? perf.Saves.ToString() : perf.Tackles.ToString());

        // Stamina bar.
        var staminaBar = new StatBar
        {
            Title = "Stamina",
            BarHeight = 7f,
            Segments = 4
        };
        staminaBar.SetValue(stamina01 * 100f, 100f, 0f, $"{stamina01 * 100f:0}%");
        stack.AddChild(staminaBar);

        return card;
    }

    private static void AddMiniMetric(HBoxContainer host, string label, string value)
    {
        var box = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        var style = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.56f),
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 5,
            ContentMarginBottom = 5
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(UiPalette.RadiusSm);
        box.AddThemeStyleboxOverride("panel", style);

        var col = new VBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        col.AddThemeConstantOverride("separation", 1);
        box.AddChild(col);

        var valLbl = new Label
        {
            Text = value,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        valLbl.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        valLbl.AddThemeFontSizeOverride("font_size", 13);
        valLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        col.AddChild(valLbl);

        var capLbl = new Label
        {
            Text = label,
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        capLbl.AddThemeFontOverride("font", UiTheme.DisplaySemiBold);
        capLbl.AddThemeFontSizeOverride("font_size", 10);
        capLbl.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        col.AddChild(capLbl);

        host.AddChild(box);
    }

    /// <summary>
    /// Builds a live two-column Controls Reference (Gamepad &amp; Keyboard) reflecting current
    /// <see cref="GameSettings.Gamepad"/> and <see cref="GameSettings.Controls"/> bindings.
    /// </summary>
    public static VBoxContainer BuildControlsReference()
    {
        var root = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        root.AddThemeConstantOverride("separation", 10);

        var columns = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        columns.AddThemeConstantOverride("separation", 14);
        root.AddChild(columns);

        // Left: Gamepad bindings
        var padCol = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        padCol.AddThemeConstantOverride("separation", 4);
        columns.AddChild(padCol);
        padCol.AddChild(MakeSectionKicker("Gamepad", UiPalette.AccentPrimary));

        GamepadBindings pad = GameSettings.Gamepad;
        AddControlRow(padCol, "Move / Aim", "Left Stick", 0);
        int padIdx = 1;
        foreach (GamepadAction action in GamepadBindings.AllActions)
        {
            string binding = FormatGamepadBinding(pad.Get(action));
            AddControlRow(padCol, GamepadBindings.DisplayName(action), binding, padIdx++);
        }
        AddControlRow(padCol, "Pause Menu", "Start / Options", padIdx);

        // Right: Keyboard bindings
        var kbCol = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        kbCol.AddThemeConstantOverride("separation", 4);
        columns.AddChild(kbCol);
        kbCol.AddChild(MakeSectionKicker("Keyboard & Mouse", UiPalette.AccentPrimary));

        ControlBindings kb = GameSettings.Controls;
        int kbIdx = 0;
        AddControlRow(kbCol, "Move",
            $"{OS.GetKeycodeString(kb.Get(ControlAction.MoveUp))}/{OS.GetKeycodeString(kb.Get(ControlAction.MoveLeft))}/{OS.GetKeycodeString(kb.Get(ControlAction.MoveDown))}/{OS.GetKeycodeString(kb.Get(ControlAction.MoveRight))}",
            kbIdx++);
        AddControlRow(kbCol, "Pass / Call", OS.GetKeycodeString(kb.Get(ControlAction.Pass)), kbIdx++);
        AddControlRow(kbCol, "Through Ball", OS.GetKeycodeString(kb.Get(ControlAction.ThroughPass)), kbIdx++);
        AddControlRow(kbCol, "Cross / Lob", OS.GetKeycodeString(kb.Get(ControlAction.Cross)), kbIdx++);
        AddControlRow(kbCol, "Shoot", OS.GetKeycodeString(kb.Get(ControlAction.Shoot)), kbIdx++);
        AddControlRow(kbCol, "Chip / Finesse", OS.GetKeycodeString(kb.Get(ControlAction.ChipShot)), kbIdx++);
        AddControlRow(kbCol, "Tackle / Press", OS.GetKeycodeString(kb.Get(ControlAction.Tackle)), kbIdx++);
        AddControlRow(kbCol, "Sprint", OS.GetKeycodeString(kb.Get(ControlAction.Sprint)), kbIdx++);
        AddControlRow(kbCol, "Shield / Close", $"{OS.GetKeycodeString(kb.Get(ControlAction.Shield))} / {OS.GetKeycodeString(kb.Get(ControlAction.CloseControl))}", kbIdx++);
        AddControlRow(kbCol, "Camera Zoom", "- / = or Scroll", kbIdx++);
        AddControlRow(kbCol, "Pause Menu", "Esc", kbIdx);

        return root;
    }

    private static void AddControlRow(VBoxContainer host, string action, string binding, int index)
    {
        var panel = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        panel.AddThemeStyleboxOverride("panel", index % 2 == 0 ? UiTheme.TableRowEven() : UiTheme.TableRowOdd());

        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        panel.AddChild(row);

        var actionLbl = new Label
        {
            Text = action,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        actionLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
        actionLbl.AddThemeFontSizeOverride("font_size", 12);
        actionLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        row.AddChild(actionLbl);

        var keyLbl = new Label
        {
            Text = binding,
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        keyLbl.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        keyLbl.AddThemeFontSizeOverride("font_size", 12);
        keyLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        row.AddChild(keyLbl);

        host.AddChild(panel);
    }

    private static string FormatGamepadBinding(GamepadBinding binding)
    {
        bool isPs = InputDeviceTracker.ActiveDevice == InputDeviceFamily.PlayStation;
        if (binding.Kind == GamepadBindingKind.None) return "Unbound";
        if (binding.Kind == GamepadBindingKind.Axis)
        {
            return binding.Axis switch
            {
                JoyAxis.TriggerLeft => isPs ? "L2" : "LT",
                JoyAxis.TriggerRight => isPs ? "R2" : "RT",
                _ => binding.Axis.ToString()
            };
        }

        return binding.Button switch
        {
            JoyButton.A => isPs ? "Cross" : "A",
            JoyButton.B => isPs ? "Circle" : "B",
            JoyButton.X => isPs ? "Square" : "X",
            JoyButton.Y => isPs ? "Triangle" : "Y",
            JoyButton.LeftShoulder => isPs ? "L1" : "LB",
            JoyButton.RightShoulder => isPs ? "R1" : "RB",
            JoyButton.LeftStick => "L3",
            JoyButton.RightStick => "R3",
            _ => binding.Button.ToString()
        };
    }

    public static string ResolvePlayerName(MatchSimulationEngine engine, MatchClubIdentity identity, int? playerId)
    {
        if (!playerId.HasValue) return "Unknown";
        int id = playerId.Value;

        if (identity.PlayerSurnames is not null && identity.PlayerSurnames.TryGetValue(id, out string? surname) &&
            !string.IsNullOrWhiteSpace(surname))
        {
            return surname;
        }

        MatchPlayerPerformance? perf = engine.PlayerStats.Get(id);
        if (perf is not null)
        {
            if (!string.IsNullOrWhiteSpace(perf.Name)) return perf.Name;
            return $"#{perf.ShirtNumber} {perf.Role}";
        }

        return $"Player #{id}";
    }

    /// <summary>Ensures a club bar color stays bright enough to read cleanly against dark obsidian glass.</summary>
    public static Color EnsureLegibleAccent(Color color)
    {
        float lum = 0.2126f * color.R + 0.7152f * color.G + 0.0722f * color.B;
        if (lum < 0.22f)
        {
            return color.Lerp(Colors.White, 0.42f);
        }

        return color;
    }

    /// <summary>Guards against similar home/away colors in split comparison bars.</summary>
    public static Color ResolveAwayBarColor(Color homeColor, Color awayPrimary, Color awaySecondary)
    {
        Color candidate = EnsureLegibleAccent(awayPrimary);
        float dist = MathF.Abs(homeColor.R - candidate.R) +
                     MathF.Abs(homeColor.G - candidate.G) +
                     MathF.Abs(homeColor.B - candidate.B);
        if (dist >= 0.45f) return candidate;

        Color alt = EnsureLegibleAccent(awaySecondary);
        float altDist = MathF.Abs(homeColor.R - alt.R) +
                        MathF.Abs(homeColor.G - alt.G) +
                        MathF.Abs(homeColor.B - alt.B);
        return altDist >= 0.40f ? alt : UiPalette.TextSecondary;
    }
}
