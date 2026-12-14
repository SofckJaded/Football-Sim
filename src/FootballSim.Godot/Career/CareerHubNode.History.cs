using System;
using System.Collections.Generic;
using FootballSim.World.Career;
using Godot;

namespace FootballSim.GodotClient;

public partial class CareerHubNode
{
    private static readonly (CompetitionBucket Bucket, string Label)[] HistoryFilterOptions =
    {
        (CompetitionBucket.Total, "All"),
        (CompetitionBucket.League, "League"),
        (CompetitionBucket.DomesticCup, "Cup"),
        (CompetitionBucket.International, "International")
    };

    private CompetitionBucket _historyFilter = CompetitionBucket.Total;

    private void BuildCareerHistorySection()
    {
        CareerUi.Heading(_content, "CAREER HISTORY", 15);

        HBoxContainer filterBar = CareerUi.Row(_content, 8);
        filterBar.AddChild(LabelCell("Competition:", CareerUi.MutedColor));
        for (int index = 0; index < HistoryFilterOptions.Length; index++)
        {
            (CompetitionBucket bucket, string label) = HistoryFilterOptions[index];
            Button button = CareerUi.Button(filterBar, label, () =>
            {
                _historyFilter = bucket;
                Refresh();
            }, primary: _historyFilter == bucket);
            button.CustomMinimumSize = new Vector2(96f, 28f);
        }

        CareerStintRecord liveStint = _session.CurrentStintSnapshot();
        IReadOnlyList<CareerStintRecord> stints = _session.History.Stints;

        CareerAllTimeHighs highs = _session.History.GetAllTimeHighs(liveStint);
        if (highs.BestSeasonAppearances > 0)
        {
            CareerUi.Paragraph(
                _content,
                $"Best season marks — Goals: {highs.BestSeasonGoals} (S{highs.BestSeasonGoalsSeason}), " +
                $"Assists: {highs.BestSeasonAssists} (S{highs.BestSeasonAssistsSeason}), " +
                $"Rating: {(highs.BestSeasonAverageRating > 0f ? $"{highs.BestSeasonAverageRating:0.00} (S{highs.BestSeasonAverageRatingSeason})" : "—")}, " +
                $"Clean sheets: {highs.BestSeasonCleanSheets}" +
                (highs.BestSeasonCleanSheets > 0 ? $" (S{highs.BestSeasonCleanSheetsSeason})" : string.Empty) + ".",
                13,
                CareerUi.MutedColor);
        }

        IReadOnlyList<TrophyCabinetEntry> trophies = _session.History.GetTrophyCabinet();
        if (trophies.Count > 0)
        {
            var parts = new List<string>(trophies.Count);
            for (int index = 0; index < trophies.Count; index++)
            {
                TrophyCabinetEntry entry = trophies[index];
                parts.Add(entry.Count > 1 ? $"{entry.Honour} ×{entry.Count}" : entry.Honour);
            }

            CareerUi.Paragraph(
                _content,
                $"Trophy cabinet: {string.Join(" · ", parts)}",
                13,
                CareerUi.GoodColor);
        }

        GridContainer table = AddGrid(15);
        foreach (string header in new[]
                 {
                     "Season", "Club", "Tier", "Pos", "Apps (Sub)", "Mins",
                     "G", "A", "Sh (OT)", "Pass%", "Tkl", "Sv/CS", "Cards", "Rating", "Honours"
                 })
        {
            table.AddChild(LabelCell(header, CareerUi.MutedColor));
        }

        // 1. Current Season (Live) pinned at top.
        AddHistoryRow(
            table,
            $"S{liveStint.Season} (Live)",
            liveStint.ClubName,
            liveStint.Tier > 0 ? liveStint.Tier.ToString() : "—",
            liveStint.PrimaryPosition.ToString(),
            liveStint.StatsFor(_historyFilter),
            "In progress",
            CareerUi.Accent);

        // 2. Completed stints / seasons (newest first).
        for (int index = stints.Count - 1; index >= 0; index--)
        {
            CareerStintRecord stint = stints[index];
            bool multiStintSeason = _session.History.StintsForSeason(stint.Season).Count > 1;
            string seasonLabel = multiStintSeason ? $"S{stint.Season}.{stint.StintIndex}" : $"S{stint.Season}";
            string honoursText = FormatHonoursAndMovement(stint.Honours, stint.DivisionMovement);

            AddHistoryRow(
                table,
                seasonLabel,
                stint.ClubName,
                stint.Tier > 0 ? stint.Tier.ToString() : "—",
                stint.PrimaryPosition.ToString(),
                stint.StatsFor(_historyFilter),
                honoursText,
                color: null);
        }

        // 3. All-Time Totals footer.
        CompetitionStatLine totals = _session.History.TotalsIncluding(liveStint, _historyFilter);
        int totalHonoursCount = 0;
        for (int index = 0; index < trophies.Count; index++) totalHonoursCount += trophies[index].Count;

        AddHistoryRow(
            table,
            "All-Time",
            $"{_session.History.SeasonsPlayed + 1}s",
            _session.History.BestTier <= 6 ? $"T{_session.History.BestTier}" : "—",
            "—",
            totals,
            totalHonoursCount > 0 ? $"{totalHonoursCount} honours" : "—",
            CareerUi.GoodColor);
    }

    private static void AddHistoryRow(
        GridContainer table,
        string seasonLabel,
        string clubName,
        string tierLabel,
        string positionLabel,
        CompetitionStatLine stats,
        string honoursText,
        Color? color)
    {
        table.AddChild(LabelCell(seasonLabel, color));
        table.AddChild(LabelCell(clubName, color));
        table.AddChild(LabelCell(tierLabel, color));
        table.AddChild(LabelCell(positionLabel, color));
        table.AddChild(LabelCell($"{stats.Appearances} ({stats.SubstituteAppearances})", color));
        table.AddChild(LabelCell(stats.MinutesPlayed.ToString(), color));
        table.AddChild(LabelCell(stats.Goals.ToString(), color));
        table.AddChild(LabelCell(stats.Assists.ToString(), color));
        table.AddChild(LabelCell($"{stats.Shots} ({stats.ShotsOnTarget})", color));
        table.AddChild(LabelCell(stats.PassesAttempted > 0 ? $"{stats.PassAccuracyPercent:0}%" : "—", color));
        table.AddChild(LabelCell(stats.Tackles.ToString(), color));
        table.AddChild(LabelCell($"{stats.Saves}/{stats.CleanSheets}", color));
        table.AddChild(LabelCell($"{stats.YellowCards}/{stats.RedCards}", color));
        table.AddChild(LabelCell(stats.Appearances > 0 ? $"{stats.AverageRating:0.00}" : "—", color));
        table.AddChild(LabelCell(string.IsNullOrEmpty(honoursText) ? "—" : honoursText, color));
    }

    private static string FormatHonoursAndMovement(IReadOnlyList<string> honours, string divisionMovement)
    {
        if (honours.Count == 0) return divisionMovement;
        string joined = string.Join(", ", honours);
        return divisionMovement.Length == 0 ? joined : $"{joined} · {divisionMovement}";
    }
}
