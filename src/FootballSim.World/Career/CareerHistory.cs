using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.World;

namespace FootballSim.World.Career;

/// <summary>Competition bucket used to split and filter career statistics (Stage C2).</summary>
public enum CompetitionBucket
{
    /// <summary>Combined total across every competitive bucket.</summary>
    Total = 0,

    /// <summary>Domestic league matches (including promotion/relegation play-offs).</summary>
    League = 1,

    /// <summary>Domestic knockout cup ties.</summary>
    DomesticCup = 2,

    /// <summary>Senior and U21 international fixtures.</summary>
    International = 3
}

/// <summary>
/// Immutable counting-stat block for one competition bucket (or a sum across buckets/stints).
/// Storing <see cref="RatingSum"/> alongside <see cref="Appearances"/> keeps weighted averages exact
/// across multi-stint and multi-season aggregations.
/// </summary>
public sealed class CompetitionStatLine
{
    /// <summary>Shared zero-stat instance.</summary>
    public static readonly CompetitionStatLine Empty = new();

    public int Appearances { get; init; }
    public int Starts { get; init; }
    public int SubstituteAppearances { get; init; }
    public int MinutesPlayed { get; init; }
    public int Goals { get; init; }
    public int Assists { get; init; }
    public int Shots { get; init; }
    public int ShotsOnTarget { get; init; }
    public int PassesAttempted { get; init; }
    public int PassesCompleted { get; init; }
    public int Tackles { get; init; }
    public int Saves { get; init; }
    public int CleanSheets { get; init; }
    public int YellowCards { get; init; }
    public int RedCards { get; init; }
    public float RatingSum { get; init; }

    /// <summary>Mean match rating across appearances (0 with no appearances).</summary>
    public float AverageRating => Appearances > 0 ? RatingSum / Appearances : 0f;

    /// <summary>Pass completion percentage in 0..100 (0 with no attempted passes).</summary>
    public float PassAccuracyPercent => PassesAttempted > 0 ? 100f * PassesCompleted / PassesAttempted : 0f;

    /// <summary>Shot accuracy percentage in 0..100 (0 with no shots).</summary>
    public float ShotAccuracyPercent => Shots > 0 ? 100f * ShotsOnTarget / Shots : 0f;

    /// <summary>True when every counting stat is zero.</summary>
    public bool IsEmpty =>
        Appearances == 0 && Starts == 0 && SubstituteAppearances == 0 && MinutesPlayed == 0 &&
        Goals == 0 && Assists == 0 && Shots == 0 && ShotsOnTarget == 0 &&
        PassesAttempted == 0 && PassesCompleted == 0 && Tackles == 0 && Saves == 0 &&
        CleanSheets == 0 && YellowCards == 0 && RedCards == 0;

    /// <summary>Adds two stat lines together without mutating either.</summary>
    public static CompetitionStatLine Add(CompetitionStatLine a, CompetitionStatLine b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;

        return new CompetitionStatLine
        {
            Appearances = a.Appearances + b.Appearances,
            Starts = a.Starts + b.Starts,
            SubstituteAppearances = a.SubstituteAppearances + b.SubstituteAppearances,
            MinutesPlayed = a.MinutesPlayed + b.MinutesPlayed,
            Goals = a.Goals + b.Goals,
            Assists = a.Assists + b.Assists,
            Shots = a.Shots + b.Shots,
            ShotsOnTarget = a.ShotsOnTarget + b.ShotsOnTarget,
            PassesAttempted = a.PassesAttempted + b.PassesAttempted,
            PassesCompleted = a.PassesCompleted + b.PassesCompleted,
            Tackles = a.Tackles + b.Tackles,
            Saves = a.Saves + b.Saves,
            CleanSheets = a.CleanSheets + b.CleanSheets,
            YellowCards = a.YellowCards + b.YellowCards,
            RedCards = a.RedCards + b.RedCards,
            RatingSum = a.RatingSum + b.RatingSum
        };
    }

    /// <summary>Sums three competition stat lines (League + DomesticCup + International).</summary>
    public static CompetitionStatLine Sum(
        CompetitionStatLine league, CompetitionStatLine domesticCup, CompetitionStatLine international)
    {
        ArgumentNullException.ThrowIfNull(league);
        ArgumentNullException.ThrowIfNull(domesticCup);
        ArgumentNullException.ThrowIfNull(international);

        return new CompetitionStatLine
        {
            Appearances = league.Appearances + domesticCup.Appearances + international.Appearances,
            Starts = league.Starts + domesticCup.Starts + international.Starts,
            SubstituteAppearances =
                league.SubstituteAppearances + domesticCup.SubstituteAppearances + international.SubstituteAppearances,
            MinutesPlayed = league.MinutesPlayed + domesticCup.MinutesPlayed + international.MinutesPlayed,
            Goals = league.Goals + domesticCup.Goals + international.Goals,
            Assists = league.Assists + domesticCup.Assists + international.Assists,
            Shots = league.Shots + domesticCup.Shots + international.Shots,
            ShotsOnTarget = league.ShotsOnTarget + domesticCup.ShotsOnTarget + international.ShotsOnTarget,
            PassesAttempted = league.PassesAttempted + domesticCup.PassesAttempted + international.PassesAttempted,
            PassesCompleted = league.PassesCompleted + domesticCup.PassesCompleted + international.PassesCompleted,
            Tackles = league.Tackles + domesticCup.Tackles + international.Tackles,
            Saves = league.Saves + domesticCup.Saves + international.Saves,
            CleanSheets = league.CleanSheets + domesticCup.CleanSheets + international.CleanSheets,
            YellowCards = league.YellowCards + domesticCup.YellowCards + international.YellowCards,
            RedCards = league.RedCards + domesticCup.RedCards + international.RedCards,
            RatingSum = league.RatingSum + domesticCup.RatingSum + international.RatingSum
        };
    }

    /// <summary>Snapshots a <see cref="PlayerSeasonStats"/> into a <see cref="CompetitionStatLine"/>.</summary>
    public static CompetitionStatLine FromSeasonStats(PlayerSeasonStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);

        return new CompetitionStatLine
        {
            Appearances = stats.Appearances,
            Starts = stats.Starts,
            SubstituteAppearances = stats.SubstituteAppearances,
            MinutesPlayed = stats.MinutesPlayed,
            Goals = stats.Goals,
            Assists = stats.Assists,
            Shots = stats.Shots,
            ShotsOnTarget = stats.ShotsOnTarget,
            PassesAttempted = stats.PassesAttempted,
            PassesCompleted = stats.PassesCompleted,
            Tackles = stats.Tackles,
            Saves = stats.Saves,
            CleanSheets = stats.CleanSheets,
            YellowCards = stats.YellowCards,
            RedCards = stats.RedCards,
            RatingSum = stats.RatingSum
        };
    }
}

/// <summary>
/// One club stint within a season (Stage C2). A full season at one club produces a single stint with
/// <see cref="StintIndex"/> = 1; a mid-season transfer or loan archives Stint 1 and opens Stint 2 for the
/// new club so no stats are ever lost or misattributed.
/// </summary>
public sealed class CareerStintRecord
{
    private CompetitionStatLine? _totalCache;

    /// <summary>The season number (1-based).</summary>
    public int Season { get; init; }

    /// <summary>One-based stint index within <see cref="Season"/>.</summary>
    public int StintIndex { get; init; } = 1;

    /// <summary>Club represented during this stint (<see cref="ClubId.None"/> if unattached).</summary>
    public ClubId ClubId { get; init; }

    /// <summary>Club display name at the time of the stint.</summary>
    public string ClubName { get; init; } = string.Empty;

    /// <summary>Division tier the club competed in during this stint.</summary>
    public int Tier { get; init; }

    /// <summary>The player's primary position during this stint.</summary>
    public PlayerPosition PrimaryPosition { get; init; } = PlayerPosition.ST;

    /// <summary>Domestic league statistics (including promotion/relegation play-offs).</summary>
    public CompetitionStatLine League { get; init; } = CompetitionStatLine.Empty;

    /// <summary>Domestic cup statistics.</summary>
    public CompetitionStatLine DomesticCup { get; init; } = CompetitionStatLine.Empty;

    /// <summary>International statistics.</summary>
    public CompetitionStatLine International { get; init; } = CompetitionStatLine.Empty;

    /// <summary>Combined statistics across all competition buckets.</summary>
    public CompetitionStatLine Total => _totalCache ??= CompetitionStatLine.Sum(League, DomesticCup, International);

    /// <summary>Returns the stat block for the requested competition bucket.</summary>
    public CompetitionStatLine StatsFor(CompetitionBucket bucket) => bucket switch
    {
        CompetitionBucket.League => League,
        CompetitionBucket.DomesticCup => DomesticCup,
        CompetitionBucket.International => International,
        _ => Total
    };

    public int Appearances => Total.Appearances;
    public int Starts => Total.Starts;
    public int SubstituteAppearances => Total.SubstituteAppearances;
    public int MinutesPlayed => Total.MinutesPlayed;
    public int Goals => Total.Goals;
    public int Assists => Total.Assists;
    public int Shots => Total.Shots;
    public int ShotsOnTarget => Total.ShotsOnTarget;
    public int PassesAttempted => Total.PassesAttempted;
    public int PassesCompleted => Total.PassesCompleted;
    public int Tackles => Total.Tackles;
    public int Saves => Total.Saves;
    public int CleanSheets => Total.CleanSheets;
    public int YellowCards => Total.YellowCards;
    public int RedCards => Total.RedCards;
    public float RatingSum => Total.RatingSum;
    public float AverageRating => Total.AverageRating;
    public float PassAccuracyPercent => Total.PassAccuracyPercent;

    /// <summary>Trophies and individual awards won during/at the close of this stint, in display order.</summary>
    public IReadOnlyList<string> Honours { get; init; } = Array.Empty<string>();

    /// <summary>"Promoted", "Relegated" or an empty string when the club stayed in its division.</summary>
    public string DivisionMovement { get; init; } = string.Empty;

    /// <inheritdoc />
    public override string ToString() =>
        $"S{Season}.{StintIndex} {ClubName} (tier {Tier}, {PrimaryPosition}): " +
        $"{Appearances} apps, {Goals} goals, {Assists} assists, rating {AverageRating:0.00}";
}

/// <summary>
/// One completed season summary in the career ledger. When a season had multiple stints (mid-season transfer
/// or loan), this record aggregates all stints for that season; individual stints are exposed via
/// <see cref="CareerHistory.Stints"/>.
/// </summary>
public sealed class CareerSeasonRecord
{
    /// <summary>The finished season number.</summary>
    public int Season { get; init; }

    /// <summary>Club the player finished the season with.</summary>
    public ClubId ClubId { get; init; }

    /// <summary>Club display name (when multiple clubs were represented, lists them in order).</summary>
    public string ClubName { get; init; } = string.Empty;

    /// <summary>Division tier the player finished the season in.</summary>
    public int Tier { get; init; }

    /// <summary>Primary position at season close.</summary>
    public PlayerPosition PrimaryPosition { get; init; } = PlayerPosition.ST;

    /// <summary>Appearances (starts plus substitute appearances).</summary>
    public int Appearances { get; init; }

    /// <summary>Appearances in the starting XI.</summary>
    public int Starts { get; init; }

    /// <summary>Appearances off the bench.</summary>
    public int SubstituteAppearances { get; init; }

    /// <summary>Competitive minutes played.</summary>
    public int MinutesPlayed { get; init; }

    /// <summary>Goals scored.</summary>
    public int Goals { get; init; }

    /// <summary>Assists made.</summary>
    public int Assists { get; init; }

    /// <summary>Shots attempted.</summary>
    public int Shots { get; init; }

    /// <summary>Shots on target.</summary>
    public int ShotsOnTarget { get; init; }

    /// <summary>Passes attempted.</summary>
    public int PassesAttempted { get; init; }

    /// <summary>Passes completed.</summary>
    public int PassesCompleted { get; init; }

    /// <summary>Tackles completed.</summary>
    public int Tackles { get; init; }

    /// <summary>Goalkeeper saves.</summary>
    public int Saves { get; init; }

    /// <summary>Clean sheets (played &gt;= 60 minutes with 0 goals conceded).</summary>
    public int CleanSheets { get; init; }

    /// <summary>Yellow cards.</summary>
    public int YellowCards { get; init; }

    /// <summary>Red cards.</summary>
    public int RedCards { get; init; }

    /// <summary>Sum of match ratings across appearances (used for exact multi-season averaging).</summary>
    public float RatingSum { get; init; }

    /// <summary>Mean match rating (0 with no appearances).</summary>
    public float AverageRating { get; init; }

    /// <summary>Pass completion percentage in 0..100 (0 with no passes attempted).</summary>
    public float PassAccuracyPercent => PassesAttempted > 0 ? 100f * PassesCompleted / PassesAttempted : 0f;

    /// <summary>Trophies and individual awards won that season, in display order.</summary>
    public IReadOnlyList<string> Honours { get; init; } = Array.Empty<string>();

    /// <summary>"Promoted", "Relegated" or an empty string when the club stayed in its division.</summary>
    public string DivisionMovement { get; init; } = string.Empty;

    /// <inheritdoc />
    public override string ToString() =>
        $"S{Season} {ClubName} (tier {Tier}): {Appearances} apps, {Goals} goals, rating {AverageRating:0.00}";
}

/// <summary>One permanent/loan move in the career ledger, derived from the world's transfer log.</summary>
public sealed class CareerTransferRecord
{
    /// <summary>Season the move happened in.</summary>
    public int Season { get; init; }

    /// <summary>Week the move happened in.</summary>
    public int Week { get; init; }

    /// <summary>Club left, or <see cref="ClubId.None"/> for a youth intake/new player.</summary>
    public ClubId FromClubId { get; init; }

    /// <summary>Club joined, or <see cref="ClubId.None"/> for a retirement/release.</summary>
    public ClubId ToClubId { get; init; }

    /// <summary>Display name of the club left ("Free agent" when there was none).</summary>
    public string FromClubName { get; init; } = string.Empty;

    /// <summary>Display name of the club joined ("Free agent" when there is none).</summary>
    public string ToClubName { get; init; } = string.Empty;

    /// <summary>Why the move happened.</summary>
    public TransferKind Kind { get; init; }

    /// <summary>Fee paid in whole currency units (0 for loans and frees).</summary>
    public long Fee { get; init; }

    /// <inheritdoc />
    public override string ToString() => $"S{Season}W{Week:00} {Kind}: {FromClubName} -> {ToClubName}";
}

/// <summary>Best single-season marks across the career (Stage C2).</summary>
public sealed record CareerAllTimeHighs(
    int BestSeasonGoals,
    int BestSeasonGoalsSeason,
    int BestSeasonAssists,
    int BestSeasonAssistsSeason,
    float BestSeasonAverageRating,
    int BestSeasonAverageRatingSeason,
    int BestSeasonCleanSheets,
    int BestSeasonCleanSheetsSeason,
    int BestSeasonAppearances,
    int BestSeasonAppearancesSeason);

/// <summary>One trophy or award entry in the career trophy cabinet summary (Stage C2).</summary>
public sealed record TrophyCabinetEntry(string Honour, int Count, IReadOnlyList<int> Seasons);

/// <summary>
/// The career ledger (W4 / Stage C2): append-only per-stint records with competition splits, aggregated
/// season summaries, all-time highs, trophy cabinet, and the player's own transfer history.
/// </summary>
public sealed class CareerHistory
{
    private readonly List<CareerStintRecord> _stints = new();
    private readonly List<CareerSeasonRecord> _seasons = new();
    private readonly List<CareerTransferRecord> _transfers = new();

    /// <summary>All recorded club stints, oldest first.</summary>
    public IReadOnlyList<CareerStintRecord> Stints => _stints;

    /// <summary>Aggregated per-season summaries, oldest first (one row per distinct recorded season).</summary>
    public IReadOnlyList<CareerSeasonRecord> Seasons => _seasons;

    /// <summary>The player's own moves, oldest first.</summary>
    public IReadOnlyList<CareerTransferRecord> Transfers => _transfers;

    /// <summary>Number of distinct seasons recorded in the ledger.</summary>
    public int SeasonsPlayed => _seasons.Count;

    /// <summary>Total number of recorded club stints.</summary>
    public int StintsPlayed => _stints.Count;

    /// <summary>Aggregates all recorded stints for the requested competition bucket.</summary>
    public CompetitionStatLine Totals(CompetitionBucket bucket = CompetitionBucket.Total) =>
        TotalsIncluding(liveStint: null, bucket);

    /// <summary>
    /// Aggregates all recorded stints plus an optional live current-season stint for the requested bucket.
    /// </summary>
    public CompetitionStatLine TotalsIncluding(
        CareerStintRecord? liveStint, CompetitionBucket bucket = CompetitionBucket.Total)
    {
        int apps = 0;
        int starts = 0;
        int subs = 0;
        int mins = 0;
        int goals = 0;
        int assists = 0;
        int shots = 0;
        int shotsOnTarget = 0;
        int passesAttempted = 0;
        int passesCompleted = 0;
        int tackles = 0;
        int saves = 0;
        int cleanSheets = 0;
        int yellows = 0;
        int reds = 0;
        float ratingSum = 0f;

        for (int index = 0; index < _stints.Count; index++)
        {
            CompetitionStatLine line = _stints[index].StatsFor(bucket);
            apps += line.Appearances;
            starts += line.Starts;
            subs += line.SubstituteAppearances;
            mins += line.MinutesPlayed;
            goals += line.Goals;
            assists += line.Assists;
            shots += line.Shots;
            shotsOnTarget += line.ShotsOnTarget;
            passesAttempted += line.PassesAttempted;
            passesCompleted += line.PassesCompleted;
            tackles += line.Tackles;
            saves += line.Saves;
            cleanSheets += line.CleanSheets;
            yellows += line.YellowCards;
            reds += line.RedCards;
            ratingSum += line.RatingSum;
        }

        if (liveStint is not null)
        {
            CompetitionStatLine live = liveStint.StatsFor(bucket);
            apps += live.Appearances;
            starts += live.Starts;
            subs += live.SubstituteAppearances;
            mins += live.MinutesPlayed;
            goals += live.Goals;
            assists += live.Assists;
            shots += live.Shots;
            shotsOnTarget += live.ShotsOnTarget;
            passesAttempted += live.PassesAttempted;
            passesCompleted += live.PassesCompleted;
            tackles += live.Tackles;
            saves += live.Saves;
            cleanSheets += live.CleanSheets;
            yellows += live.YellowCards;
            reds += live.RedCards;
            ratingSum += live.RatingSum;
        }

        return new CompetitionStatLine
        {
            Appearances = apps,
            Starts = starts,
            SubstituteAppearances = subs,
            MinutesPlayed = mins,
            Goals = goals,
            Assists = assists,
            Shots = shots,
            ShotsOnTarget = shotsOnTarget,
            PassesAttempted = passesAttempted,
            PassesCompleted = passesCompleted,
            Tackles = tackles,
            Saves = saves,
            CleanSheets = cleanSheets,
            YellowCards = yellows,
            RedCards = reds,
            RatingSum = ratingSum
        };
    }

    /// <summary>Total appearances across completed stints.</summary>
    public int TotalAppearances => Totals().Appearances;

    /// <summary>Total starts across completed stints.</summary>
    public int TotalStarts => Totals().Starts;

    /// <summary>Total substitute appearances across completed stints.</summary>
    public int TotalSubstituteAppearances => Totals().SubstituteAppearances;

    /// <summary>Total minutes played across completed stints.</summary>
    public int TotalMinutesPlayed => Totals().MinutesPlayed;

    /// <summary>Total goals across completed stints.</summary>
    public int TotalGoals => Totals().Goals;

    /// <summary>Total assists across completed stints.</summary>
    public int TotalAssists => Totals().Assists;

    /// <summary>Total shots across completed stints.</summary>
    public int TotalShots => Totals().Shots;

    /// <summary>Total shots on target across completed stints.</summary>
    public int TotalShotsOnTarget => Totals().ShotsOnTarget;

    /// <summary>Total passes attempted across completed stints.</summary>
    public int TotalPassesAttempted => Totals().PassesAttempted;

    /// <summary>Total passes completed across completed stints.</summary>
    public int TotalPassesCompleted => Totals().PassesCompleted;

    /// <summary>Total tackles across completed stints.</summary>
    public int TotalTackles => Totals().Tackles;

    /// <summary>Total saves across completed stints.</summary>
    public int TotalSaves => Totals().Saves;

    /// <summary>Total clean sheets across completed stints.</summary>
    public int TotalCleanSheets => Totals().CleanSheets;

    /// <summary>Total yellow cards across completed stints.</summary>
    public int TotalYellowCards => Totals().YellowCards;

    /// <summary>Total red cards across completed stints.</summary>
    public int TotalRedCards => Totals().RedCards;

    /// <summary>Appearance-weighted career mean rating across completed stints (0 with no appearances).</summary>
    public float CareerAverageRating => Totals().AverageRating;

    /// <summary>Career pass completion percentage across completed stints (0 with no attempted passes).</summary>
    public float CareerPassAccuracyPercent => Totals().PassAccuracyPercent;

    /// <summary>The highest division tier the player has appeared in (7 when nothing was played yet).</summary>
    public int BestTier
    {
        get
        {
            int best = 7;
            for (int index = 0; index < _stints.Count; index++)
            {
                if (_stints[index].Appearances > 0 && _stints[index].Tier < best) best = _stints[index].Tier;
            }
            return best;
        }
    }

    /// <summary>
    /// Computes single-season all-time highs across all recorded seasons (optionally including the live stint
    /// merged into its season).
    /// </summary>
    public CareerAllTimeHighs GetAllTimeHighs(CareerStintRecord? liveStint = null)
    {
        var seasonTotals = new List<(int Season, CompetitionStatLine Stats)>(_seasons.Count + 1);
        for (int index = 0; index < _stints.Count; index++)
        {
            CareerStintRecord stint = _stints[index];
            MergeSeasonTotal(seasonTotals, stint.Season, stint.Total);
        }

        if (liveStint is not null && liveStint.Appearances > 0)
        {
            MergeSeasonTotal(seasonTotals, liveStint.Season, liveStint.Total);
        }

        int bestGoals = 0, bestGoalsSeason = 0;
        int bestAssists = 0, bestAssistsSeason = 0;
        float bestRating = 0f;
        int bestRatingSeason = 0;
        int bestCleanSheets = 0, bestCleanSheetsSeason = 0;
        int bestApps = 0, bestAppsSeason = 0;

        bool hasQualifiedRatingSeason = false;
        for (int index = 0; index < seasonTotals.Count; index++)
        {
            if (seasonTotals[index].Stats.Appearances >= 5)
            {
                hasQualifiedRatingSeason = true;
                break;
            }
        }

        for (int index = 0; index < seasonTotals.Count; index++)
        {
            (int season, CompetitionStatLine stats) = seasonTotals[index];
            if (stats.Goals > bestGoals)
            {
                bestGoals = stats.Goals;
                bestGoalsSeason = season;
            }

            if (stats.Assists > bestAssists)
            {
                bestAssists = stats.Assists;
                bestAssistsSeason = season;
            }

            if (stats.CleanSheets > bestCleanSheets)
            {
                bestCleanSheets = stats.CleanSheets;
                bestCleanSheetsSeason = season;
            }

            if (stats.Appearances > bestApps)
            {
                bestApps = stats.Appearances;
                bestAppsSeason = season;
            }

            bool ratingEligible = hasQualifiedRatingSeason ? stats.Appearances >= 5 : stats.Appearances > 0;
            if (ratingEligible && stats.AverageRating > bestRating)
            {
                bestRating = stats.AverageRating;
                bestRatingSeason = season;
            }
        }

        return new CareerAllTimeHighs(
            bestGoals,
            bestGoalsSeason,
            bestAssists,
            bestAssistsSeason,
            bestRating,
            bestRatingSeason,
            bestCleanSheets,
            bestCleanSheetsSeason,
            bestApps,
            bestAppsSeason);
    }

    /// <summary>
    /// Summarises every trophy and individual award won across the career, grouped by honour name and
    /// ordered deterministically by count descending then name ascending.
    /// </summary>
    public IReadOnlyList<TrophyCabinetEntry> GetTrophyCabinet()
    {
        var grouped = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int index = 0; index < _stints.Count; index++)
        {
            CareerStintRecord stint = _stints[index];
            for (int h = 0; h < stint.Honours.Count; h++)
            {
                string honour = stint.Honours[h];
                if (string.IsNullOrWhiteSpace(honour)) continue;
                if (!grouped.TryGetValue(honour, out List<int>? seasons))
                {
                    seasons = new List<int>(2);
                    grouped[honour] = seasons;
                }
                seasons.Add(stint.Season);
            }
        }

        if (grouped.Count == 0) return Array.Empty<TrophyCabinetEntry>();

        var entries = new List<TrophyCabinetEntry>(grouped.Count);
        foreach (KeyValuePair<string, List<int>> pair in grouped)
        {
            entries.Add(new TrophyCabinetEntry(pair.Key, pair.Value.Count, pair.Value.AsReadOnly()));
        }

        entries.Sort(static (a, b) =>
        {
            int byCount = b.Count.CompareTo(a.Count);
            return byCount != 0 ? byCount : string.CompareOrdinal(a.Honour, b.Honour);
        });

        return entries;
    }

    /// <summary>
    /// Appends a completed club stint. Each <c>(Season, StintIndex)</c> pair is unique and append-only.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Season or StintIndex is less than 1.</exception>
    /// <exception cref="InvalidOperationException">That (Season, StintIndex) is already recorded.</exception>
    public void AddStint(CareerStintRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Season < 1) throw new ArgumentOutOfRangeException(nameof(record), "A season is one-based.");
        if (record.StintIndex < 1) throw new ArgumentOutOfRangeException(nameof(record), "A stint index is one-based.");

        for (int index = 0; index < _stints.Count; index++)
        {
            if (_stints[index].Season == record.Season && _stints[index].StintIndex == record.StintIndex)
            {
                throw new InvalidOperationException(
                    $"Season {record.Season} stint {record.StintIndex} is already in the career history.");
            }
        }

        _stints.Add(record);
        RebuildSeasonSummary(record.Season);
    }

    /// <summary>
    /// Appends a completed single-stint season (backward-compatible entry point for v1/v2 saves and tests).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is null.</exception>
    /// <exception cref="InvalidOperationException">That season is already recorded.</exception>
    public void AddSeason(CareerSeasonRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Season < 1) throw new ArgumentOutOfRangeException(nameof(record), "A season is one-based.");
        if (FindSeason(record.Season) is not null)
        {
            throw new InvalidOperationException($"Season {record.Season} is already in the career history.");
        }

        float ratingSum = record.RatingSum > 0f
            ? record.RatingSum
            : record.AverageRating * record.Appearances;

        var leagueLine = new CompetitionStatLine
        {
            Appearances = record.Appearances,
            Starts = record.Starts,
            SubstituteAppearances = record.SubstituteAppearances,
            MinutesPlayed = record.MinutesPlayed,
            Goals = record.Goals,
            Assists = record.Assists,
            Shots = record.Shots,
            ShotsOnTarget = record.ShotsOnTarget,
            PassesAttempted = record.PassesAttempted,
            PassesCompleted = record.PassesCompleted,
            Tackles = record.Tackles,
            Saves = record.Saves,
            CleanSheets = record.CleanSheets,
            YellowCards = record.YellowCards,
            RedCards = record.RedCards,
            RatingSum = ratingSum
        };

        AddStint(new CareerStintRecord
        {
            Season = record.Season,
            StintIndex = 1,
            ClubId = record.ClubId,
            ClubName = record.ClubName,
            Tier = record.Tier,
            PrimaryPosition = record.PrimaryPosition,
            League = leagueLine,
            Honours = record.Honours,
            DivisionMovement = record.DivisionMovement
        });
    }

    /// <summary>Appends one transfer record (append-only; duplicates are the world's problem, not the ledger's).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is null.</exception>
    public void AddTransfer(CareerTransferRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _transfers.Add(record);
    }

    /// <summary>The aggregated season summary, or null.</summary>
    /// <param name="season">Season number.</param>
    public CareerSeasonRecord? FindSeason(int season)
    {
        for (int index = 0; index < _seasons.Count; index++)
        {
            if (_seasons[index].Season == season) return _seasons[index];
        }
        return null;
    }

    /// <summary>All recorded stints for one season, in stint order.</summary>
    public IReadOnlyList<CareerStintRecord> StintsForSeason(int season)
    {
        var list = new List<CareerStintRecord>(2);
        for (int index = 0; index < _stints.Count; index++)
        {
            if (_stints[index].Season == season) list.Add(_stints[index]);
        }
        return list;
    }

    /// <summary>Next 1-based stint index for <paramref name="season"/>.</summary>
    public int NextStintIndexForSeason(int season)
    {
        int highest = 0;
        for (int index = 0; index < _stints.Count; index++)
        {
            if (_stints[index].Season == season && _stints[index].StintIndex > highest)
            {
                highest = _stints[index].StintIndex;
            }
        }
        return highest + 1;
    }

    /// <inheritdoc />
    public override string ToString() =>
        $"{SeasonsPlayed} seasons ({StintsPlayed} stints), {TotalAppearances} apps, " +
        $"{TotalGoals} goals, {_transfers.Count} moves";

    private static void MergeSeasonTotal(
        List<(int Season, CompetitionStatLine Stats)> list, int season, CompetitionStatLine stats)
    {
        for (int index = 0; index < list.Count; index++)
        {
            if (list[index].Season == season)
            {
                list[index] = (season, CompetitionStatLine.Add(list[index].Stats, stats));
                return;
            }
        }

        list.Add((season, stats));
    }

    private void RebuildSeasonSummary(int season)
    {
        var seasonStints = new List<CareerStintRecord>(2);
        for (int index = 0; index < _stints.Count; index++)
        {
            if (_stints[index].Season == season) seasonStints.Add(_stints[index]);
        }

        if (seasonStints.Count == 0) return;

        CompetitionStatLine total = CompetitionStatLine.Empty;
        var honours = new List<string>(3);
        var clubNames = new List<string>(seasonStints.Count);
        string movement = string.Empty;

        for (int index = 0; index < seasonStints.Count; index++)
        {
            CareerStintRecord stint = seasonStints[index];
            total = CompetitionStatLine.Add(total, stint.Total);

            if (!string.IsNullOrEmpty(stint.ClubName) &&
                (clubNames.Count == 0 || !string.Equals(clubNames[^1], stint.ClubName, StringComparison.Ordinal)))
            {
                clubNames.Add(stint.ClubName);
            }

            for (int h = 0; h < stint.Honours.Count; h++)
            {
                honours.Add(stint.Honours[h]);
            }

            if (!string.IsNullOrEmpty(stint.DivisionMovement))
            {
                movement = stint.DivisionMovement;
            }
        }

        CareerStintRecord last = seasonStints[^1];
        var aggregated = new CareerSeasonRecord
        {
            Season = season,
            ClubId = last.ClubId,
            ClubName = clubNames.Count <= 1 ? last.ClubName : string.Join(" / ", clubNames),
            Tier = last.Tier,
            PrimaryPosition = last.PrimaryPosition,
            Appearances = total.Appearances,
            Starts = total.Starts,
            SubstituteAppearances = total.SubstituteAppearances,
            MinutesPlayed = total.MinutesPlayed,
            Goals = total.Goals,
            Assists = total.Assists,
            Shots = total.Shots,
            ShotsOnTarget = total.ShotsOnTarget,
            PassesAttempted = total.PassesAttempted,
            PassesCompleted = total.PassesCompleted,
            Tackles = total.Tackles,
            Saves = total.Saves,
            CleanSheets = total.CleanSheets,
            YellowCards = total.YellowCards,
            RedCards = total.RedCards,
            RatingSum = total.RatingSum,
            AverageRating = total.AverageRating,
            Honours = honours.AsReadOnly(),
            DivisionMovement = movement
        };

        for (int index = 0; index < _seasons.Count; index++)
        {
            if (_seasons[index].Season == season)
            {
                _seasons[index] = aggregated;
                return;
            }
        }

        _seasons.Add(aggregated);
    }
}
