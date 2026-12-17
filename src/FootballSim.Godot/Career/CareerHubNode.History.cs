using System;
using System.Collections.Generic;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.World.Career;
using Godot;

namespace FootballSim.GodotClient;

public partial class CareerHubNode
{
    private static readonly (CompetitionBucket Bucket, string Label)[] HistoryFilterOptions =
    {
        (CompetitionBucket.Total, "All Competitions"),
        (CompetitionBucket.League, "League"),
        (CompetitionBucket.DomesticCup, "Domestic Cup"),
        (CompetitionBucket.International, "International")
    };

    private CompetitionBucket _historyFilter = CompetitionBucket.Total;

    private void BuildCareerHistorySection()
    {
        VBoxContainer card = CareerUi.AddCard(_content, elevated: false, separation: 10);
        CareerUi.SectionHeader(card, "CAREER HISTORY", "trophy", 18);

        var filterSelector = new CycleSelector { Caption = "Competition Filter" };
        var filterLabels = new List<string>(HistoryFilterOptions.Length);
        int selectedIdx = 0;
        for (int i = 0; i < HistoryFilterOptions.Length; i++)
        {
            filterLabels.Add(HistoryFilterOptions[i].Label);
            if (HistoryFilterOptions[i].Bucket == _historyFilter) selectedIdx = i;
        }
        filterSelector.SetItems(filterLabels, selectedIdx);
        filterSelector.SelectedIndexChanged += idx =>
        {
            _historyFilter = HistoryFilterOptions[Math.Clamp(idx, 0, HistoryFilterOptions.Length - 1)].Bucket;
            Refresh();
        };
        card.AddChild(filterSelector);

        CareerStintRecord liveStint = _session.CurrentStintSnapshot();
        IReadOnlyList<CareerStintRecord> stints = _session.History.Stints;

        CareerAllTimeHighs highs = _session.History.GetAllTimeHighs(liveStint);
        if (highs.BestSeasonAppearances > 0)
        {
            CareerUi.BodyText(
                card,
                $"Best season marks — Goals: {highs.BestSeasonGoals} (S{highs.BestSeasonGoalsSeason}) · " +
                $"Assists: {highs.BestSeasonAssists} (S{highs.BestSeasonAssistsSeason}) · " +
                $"Rating: {(highs.BestSeasonAverageRating > 0f ? $"{highs.BestSeasonAverageRating:0.00} (S{highs.BestSeasonAverageRatingSeason})" : "—")} · " +
                $"Clean sheets: {highs.BestSeasonCleanSheets}" +
                (highs.BestSeasonCleanSheets > 0 ? $" (S{highs.BestSeasonCleanSheetsSeason})" : string.Empty),
                12,
                UiPalette.TextSecondary);
        }

        IReadOnlyList<TrophyCabinetEntry> trophies = _session.History.GetTrophyCabinet();
        if (trophies.Count > 0)
        {
            var trophyRow = CareerUi.Row(card, separation: 8);
            trophyRow.AddChild(CareerUi.MakePill("TROPHY CABINET", UiPalette.AccentGold, UiPalette.SurfacePressed, UiPalette.WithAlpha(UiPalette.AccentGold, 0.50f)));
            for (int i = 0; i < trophies.Count; i++)
            {
                TrophyCabinetEntry entry = trophies[i];
                string text = entry.Count > 1 ? $"{entry.Honour} ×{entry.Count}" : entry.Honour;
                trophyRow.AddChild(CareerUi.MakePill(text, UiPalette.TextPrimary, UiPalette.SurfaceElevated, UiPalette.BorderStrong));
            }
        }

        // Table header row.
        var headerPanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        headerPanel.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        card.AddChild(headerPanel);
        AddHistoryRowCells(
            CareerUi.Row(headerPanel, separation: 6),
            "SEASON", "CLUB", "TIER", "POS", "APPS", "MINS", "G", "A", "PASS%", "TKL", "RTG", "HONOURS",
            isHeader: true,
            accentColor: null);

        // 1. Current Season (Live) pinned at top.
        AddHistoryStyledRow(
            card,
            $"S{liveStint.Season} (Live)",
            liveStint.ClubName,
            liveStint.Tier > 0 ? $"T{liveStint.Tier}" : "—",
            liveStint.PrimaryPosition.ToString(),
            liveStint.StatsFor(_historyFilter),
            "In progress",
            UiTheme.TableRowHighlight(),
            UiPalette.AccentPrimary);

        // 2. Completed stints / seasons (newest first).
        int rowIndex = 0;
        for (int index = stints.Count - 1; index >= 0; index--)
        {
            CareerStintRecord stint = stints[index];
            bool multiStintSeason = _session.History.StintsForSeason(stint.Season).Count > 1;
            string seasonLabel = multiStintSeason ? $"S{stint.Season}.{stint.StintIndex}" : $"S{stint.Season}";
            string honoursText = FormatHonoursAndMovement(stint.Honours, stint.DivisionMovement);

            AddHistoryStyledRow(
                card,
                seasonLabel,
                stint.ClubName,
                stint.Tier > 0 ? $"T{stint.Tier}" : "—",
                stint.PrimaryPosition.ToString(),
                stint.StatsFor(_historyFilter),
                honoursText,
                rowIndex % 2 == 0 ? UiTheme.TableRowEven() : UiTheme.TableRowOdd(),
                accentColor: null);
            rowIndex++;
        }

        // 3. Pinned All-Time Totals footer.
        CompetitionStatLine totals = _session.History.TotalsIncluding(liveStint, _historyFilter);
        int totalHonoursCount = 0;
        for (int i = 0; i < trophies.Count; i++) totalHonoursCount += trophies[i].Count;

        StyleBoxFlat footerStyle = (StyleBoxFlat)UiTheme.ElevatedCard().Duplicate();
        footerStyle.BorderColor = UiPalette.WithAlpha(UiPalette.AccentGold, 0.45f);
        footerStyle.BorderWidthTop = 1;
        AddHistoryStyledRow(
            card,
            "ALL-TIME",
            $"{_session.History.SeasonsPlayed + 1} seasons",
            _session.History.BestTier <= 6 ? $"T{_session.History.BestTier}" : "—",
            "—",
            totals,
            totalHonoursCount > 0 ? $"{totalHonoursCount} honours" : "—",
            footerStyle,
            UiPalette.AccentGold);
    }

    private static void AddHistoryStyledRow(
        VBoxContainer parent,
        string seasonLabel,
        string clubName,
        string tierLabel,
        string positionLabel,
        CompetitionStatLine stats,
        string honoursText,
        StyleBoxFlat style,
        Color? accentColor)
    {
        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", style);
        parent.AddChild(panel);

        AddHistoryRowCells(
            CareerUi.Row(panel, separation: 6),
            seasonLabel,
            clubName,
            tierLabel,
            positionLabel,
            $"{stats.Appearances}({stats.SubstituteAppearances})",
            stats.MinutesPlayed.ToString(),
            stats.Goals.ToString(),
            stats.Assists.ToString(),
            stats.PassesAttempted > 0 ? $"{stats.PassAccuracyPercent:0}%" : "—",
            stats.Tackles.ToString(),
            stats.Appearances > 0 ? $"{stats.AverageRating:0.00}" : "—",
            string.IsNullOrEmpty(honoursText) ? "—" : honoursText,
            isHeader: false,
            accentColor: accentColor);
    }

    private static void AddHistoryRowCells(
        HBoxContainer row,
        string season,
        string club,
        string tier,
        string pos,
        string apps,
        string mins,
        string goals,
        string assists,
        string passPct,
        string tackles,
        string rating,
        string honours,
        bool isHeader,
        Color? accentColor)
    {
        Color col = accentColor ?? (isHeader ? UiPalette.TextSecondary : UiPalette.TextPrimary);
        row.AddChild(CareerUi.TableCell(season, col, tabular: !isHeader, header: isHeader, minWidth: 74f));

        Label clubCell = CareerUi.TableCell(club, col, header: isHeader);
        clubCell.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        row.AddChild(clubCell);

        row.AddChild(CareerUi.TableCell(tier, isHeader ? UiPalette.TextSecondary : UiPalette.TextSecondary, tabular: !isHeader, header: isHeader, align: HorizontalAlignment.Center, minWidth: 36f));
        row.AddChild(CareerUi.TableCell(pos, col, header: isHeader, align: HorizontalAlignment.Center, minWidth: 38f));
        row.AddChild(CareerUi.TableCell(apps, col, tabular: !isHeader, header: isHeader, align: HorizontalAlignment.Right, minWidth: 52f));
        row.AddChild(CareerUi.TableCell(mins, col, tabular: !isHeader, header: isHeader, align: HorizontalAlignment.Right, minWidth: 46f));
        row.AddChild(CareerUi.TableCell(goals, isHeader ? UiPalette.TextSecondary : UiPalette.AccentPrimary, tabular: !isHeader, header: isHeader, align: HorizontalAlignment.Right, minWidth: 32f));
        row.AddChild(CareerUi.TableCell(assists, col, tabular: !isHeader, header: isHeader, align: HorizontalAlignment.Right, minWidth: 32f));
        row.AddChild(CareerUi.TableCell(passPct, col, tabular: !isHeader, header: isHeader, align: HorizontalAlignment.Right, minWidth: 48f));
        row.AddChild(CareerUi.TableCell(tackles, col, tabular: !isHeader, header: isHeader, align: HorizontalAlignment.Right, minWidth: 34f));
        row.AddChild(CareerUi.TableCell(rating, isHeader ? UiPalette.TextSecondary : UiPalette.AccentGold, tabular: !isHeader, header: isHeader, align: HorizontalAlignment.Right, minWidth: 44f));
        row.AddChild(CareerUi.TableCell(honours, isHeader ? UiPalette.TextSecondary : UiPalette.TextSecondary, header: isHeader, align: HorizontalAlignment.Right, minWidth: 112f));
    }

    private static string FormatHonoursAndMovement(IReadOnlyList<string> honours, string divisionMovement)
    {
        if (honours.Count == 0) return divisionMovement;
        string joined = string.Join(", ", honours);
        return divisionMovement.Length == 0 ? joined : $"{joined} · {divisionMovement}";
    }
}
