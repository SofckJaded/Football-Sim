using System;
using System.Collections.Generic;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.World.Career;

/// <summary>Outcome of a free-agent trial scrimmage (Stage C3).</summary>
public enum TrialVerdictKind
{
    /// <summary>Rating &lt; 6.4: trial unsuccessful, club declines to offer a contract (4-week cooldown).</summary>
    Unsuccessful = 0,

    /// <summary>Rating 6.4..7.19: club offers a squad/youth contract.</summary>
    SquadOffer = 1,

    /// <summary>Rating &gt;= 7.2: club offers a strong contract with improved terms.</summary>
    StrongOffer = 2
}

/// <summary>
/// Evaluated post-trial verdict produced by <see cref="TrialEvaluator"/>.
/// Carries the contract offer terms (when successful), qualitative coaching feedback, and any visibility gain
/// earned from a standout display.
/// </summary>
public sealed class TrialVerdict
{
    /// <summary>Trial outcome tier.</summary>
    public TrialVerdictKind Kind { get; init; }

    /// <summary>True when the club is offering a contract.</summary>
    public bool OfferEarned => Kind is TrialVerdictKind.SquadOffer or TrialVerdictKind.StrongOffer;

    /// <summary>Host club id.</summary>
    public ClubId ClubId { get; init; }

    /// <summary>Host club display name.</summary>
    public string ClubName { get; init; } = string.Empty;

    /// <summary>Player's match rating in the trial scrimmage (4.0..10.0).</summary>
    public float Rating { get; init; }

    /// <summary>Weekly wage offered (0 when unsuccessful or amateur).</summary>
    public long OfferedWage { get; init; }

    /// <summary>Contract length offered in seasons (0 when unsuccessful).</summary>
    public int OfferedSeasons { get; init; }

    /// <summary>Small <see cref="WorldPlayer.Visibility01"/> bump earned on a standout display (&gt;= 7.5).</summary>
    public float VisibilityGain { get; init; }

    /// <summary>Short summary headline for the inbox / post-match overlay.</summary>
    public string Headline { get; init; } = string.Empty;

    /// <summary>Explanation of the verdict and positional contribution.</summary>
    public string Explanation { get; init; } = string.Empty;

    /// <summary>Structured coaching observations (attached to the unsuccessful coach report).</summary>
    public IReadOnlyList<string> FeedbackSentences { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Deterministic Stage C3 trial scrimmage evaluator: turns a trial match line and player context into a
/// <see cref="TrialVerdict"/> without consuming any RNG.
/// </summary>
public static class TrialEvaluator
{
    /// <summary>Minimum rating for a strong contract offer.</summary>
    public const float StrongOfferRating = 7.2f;

    /// <summary>Minimum rating for a squad/youth contract offer.</summary>
    public const float SquadOfferRating = 6.4f;

    /// <summary>Minimum rating that grants a scouting visibility bump.</summary>
    public const float StandoutVisibilityRating = 7.5f;

    /// <summary>Weeks before the player may re-apply to the same club after a failed or declined trial.</summary>
    public const int ReapplyCooldownWeeks = 4;

    /// <summary>Evaluates a completed trial scrimmage for <paramref name="player"/> at <paramref name="club"/>.</summary>
    /// <param name="player">The trialling player.</param>
    /// <param name="club">The host club.</param>
    /// <param name="humanLine">The player's match line from the trial scrimmage (or null if he did not play).</param>
    /// <param name="teamGoals">Goals scored by the player's trial XI.</param>
    /// <param name="opponentGoals">Goals conceded by the player's trial XI.</param>
    /// <returns>The deterministic verdict.</returns>
    public static TrialVerdict Evaluate(
        WorldPlayer player,
        WorldClub club,
        PlayerMatchLine? humanLine,
        int teamGoals,
        int opponentGoals)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(club);

        float rating = humanLine?.Rating ?? 0f;
        TrialVerdictKind kind = rating >= StrongOfferRating
            ? TrialVerdictKind.StrongOffer
            : rating >= SquadOfferRating
                ? TrialVerdictKind.SquadOffer
                : TrialVerdictKind.Unsuccessful;

        float visibilityGain = rating >= StandoutVisibilityRating
            ? Math.Clamp(0.04f + (rating - StandoutVisibilityRating) * 0.03f, 0.04f, 0.10f)
            : 0f;

        long baseDemand = ContractAndFinanceSystem.WageDemand(player, club.Tier);
        long headroom = Math.Max(0L, club.Finances.WeeklyWageBudget - club.Finances.WeeklyWageBill);

        long offeredWage = 0L;
        int offeredSeasons = 0;
        if (kind == TrialVerdictKind.StrongOffer)
        {
            long desired = club.Tier >= 6 ? 0L : (long)Math.Round(baseDemand * 1.15);
            offeredWage = club.Tier >= 6 ? 0L : Math.Min(desired, headroom);
            offeredSeasons = 2;
        }
        else if (kind == TrialVerdictKind.SquadOffer)
        {
            long desired = club.Tier >= 6 ? 0L : (long)Math.Round(baseDemand * 0.90);
            offeredWage = club.Tier >= 6 ? 0L : Math.Min(desired, headroom);
            offeredSeasons = club.Tier >= 5 ? 1 : 2;
        }

        List<string> sentences = BuildPositionalFeedback(player.PrimaryPosition, humanLine, teamGoals, opponentGoals, kind);

        string headline = kind switch
        {
            TrialVerdictKind.StrongOffer => $"Impressive trial at {club.Name} ({rating:0.0})",
            TrialVerdictKind.SquadOffer => $"Trial passed at {club.Name} ({rating:0.0})",
            _ => $"Trial unsuccessful at {club.Name} ({rating:0.0})"
        };

        string explanation = kind switch
        {
            TrialVerdictKind.StrongOffer =>
                $"{club.Name} were thoroughly convinced by your {rating:0.0} trial display and have sent a strong " +
                $"{offeredSeasons}-season contract offer" +
                (offeredWage > 0L ? $" at {offeredWage:N0}/week." : " on amateur terms."),
            TrialVerdictKind.SquadOffer =>
                $"{club.Name} saw enough promise in your {rating:0.0} trial display to offer you a " +
                $"{offeredSeasons}-season squad contract" +
                (offeredWage > 0L ? $" at {offeredWage:N0}/week." : " on amateur terms."),
            _ =>
                $"{club.Name} have decided not to offer a contract after your {rating:0.0} trial display. " +
                $"You can re-apply to {club.Name} in {ReapplyCooldownWeeks} weeks."
        };

        return new TrialVerdict
        {
            Kind = kind,
            ClubId = club.Id,
            ClubName = club.Name,
            Rating = rating,
            OfferedWage = offeredWage,
            OfferedSeasons = offeredSeasons,
            VisibilityGain = visibilityGain,
            Headline = headline,
            Explanation = explanation,
            FeedbackSentences = sentences.AsReadOnly()
        };
    }

    private static List<string> BuildPositionalFeedback(
        PlayerPosition position,
        PlayerMatchLine? line,
        int teamGoals,
        int opponentGoals,
        TrialVerdictKind kind)
    {
        var notes = new List<string>(3);
        if (line is null || line.Minutes <= 0)
        {
            notes.Add("You did not register meaningful minutes during the trial scrimmage.");
            return notes;
        }

        float passPct = line.PassesAttempted > 0
            ? (float)line.PassesCompleted / line.PassesAttempted * 100f
            : 0f;

        if (kind == TrialVerdictKind.Unsuccessful)
        {
            switch (position)
            {
                case PlayerPosition.GK:
                    if (opponentGoals >= 2)
                        notes.Add($"Conceding {opponentGoals} goals raised doubts about your command of the box.");
                    else
                        notes.Add("The coaching staff wanted to see sharper shot-stopping and distribution.");
                    break;

                case PlayerPosition.CB:
                case PlayerPosition.LB:
                case PlayerPosition.RB:
                case PlayerPosition.CDM:
                    if (line.Tackles < 2)
                        notes.Add("You were too passive in duels and needed more decisive ball-winning tackles.");
                    if (opponentGoals >= 2)
                        notes.Add("Defensive organisation looked stretched when the opposition attacked.");
                    break;

                case PlayerPosition.CM:
                case PlayerPosition.CAM:
                    if (line.PassesAttempted < 8 || passPct < 65f)
                        notes.Add($"Your ball retention ({passPct:0}% pass completion) fell below what the staff wanted.");
                    else
                        notes.Add("The staff wanted greater influence in linking midfield and attack.");
                    break;

                default:
                    if (line.Goals == 0 && line.ShotsOnTarget == 0)
                        notes.Add("You did not test the goalkeeper enough to convince the staff of your end product.");
                    else
                        notes.Add("Your movement showed glimpses, but your overall impact was too quiet.");
                    break;
            }

            if (notes.Count == 0)
            {
                notes.Add("The coaches felt you needed more sharpness before stepping into their squad.");
            }
        }
        else
        {
            if (line.Goals > 0) notes.Add($"Found the net ({line.Goals} goal{(line.Goals == 1 ? "" : "s")}) to catch the manager's eye.");
            if (line.Assists > 0) notes.Add($"Created {line.Assists} assist{(line.Assists == 1 ? "" : "s")} with sharp final-third play.");
            if (position == PlayerPosition.GK && opponentGoals == 0) notes.Add("Kept a clean sheet with composed goalkeeping.");
            else if (line.Tackles >= 3) notes.Add($"Won {line.Tackles} tackles and looked assured out of possession.");
            if (line.PassesAttempted >= 10 && passPct >= 78f) notes.Add($"Kept possession cleanly ({passPct:0}% pass accuracy).");
            if (notes.Count == 0) notes.Add("Showed tidy positioning and work rate throughout the trial scrimmage.");
        }

        return notes;
    }
}
