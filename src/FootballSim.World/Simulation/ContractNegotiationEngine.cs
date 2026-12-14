using System;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.World;

namespace FootballSim.World.Simulation;

/// <summary>
/// Context passed into <see cref="ContractNegotiationEngine.CreateInitialState"/> describing why the club
/// is at the table (fresh transfer, free-agent signing, post-trial offer, or contract renewal).
/// </summary>
public readonly record struct NegotiationContext(
    bool IsRenewal = false,
    bool IsFreeAgent = false,
    long? SuggestedWage = null,
    int? SuggestedSeasons = null,
    float? TrialRating = null);

/// <summary>
/// Outcome of a single counter-offer round in <see cref="ContractNegotiationEngine.SubmitCounterOffer"/>.
/// </summary>
/// <param name="Status">Updated negotiation status after the round.</param>
/// <param name="PatienceDelta">Signed patience change applied this round.</param>
/// <param name="ClubReply">Actionable reply from the club's negotiator.</param>
public sealed record NegotiationRoundOutcome(
    NegotiationStatus Status,
    int PatienceDelta,
    string ClubReply);

/// <summary>
/// Deterministic Stage C4 interactive contract negotiation engine.
///
/// <para>Negotiates three coupled levers — <b>Weekly Wage</b>, <b>Contract Length</b>, and
/// <b>Squad Role Promise</b> — over up to four rounds. Trade-offs work in both directions: taking a
/// wage discount or committing to a longer deal restores patience and unlocks a stronger squad role,
/// while accepting a modest role opens wage headroom. Amateur (Tier 6) clubs negotiate length and role
/// cleanly at £0/week.</para>
/// </summary>
public static class ContractNegotiationEngine
{
    /// <summary>Asking above this multiple of <see cref="ContractNegotiationState.MaxClubWage"/> collapses talks immediately.</summary>
    public const double BudgetCollapseMultiplier = 1.35;

    /// <summary>Minimum allowed contract length in seasons.</summary>
    public const int AbsoluteMinSeasons = 1;

    /// <summary>Maximum allowed contract length in seasons.</summary>
    public const int AbsoluteMaxSeasons = 5;

    /// <summary>
    /// Computes the club's opening offer, hidden stretch ceilings, age-curve length bounds, starting
    /// patience (65..85), and tactical priority badge.
    /// </summary>
    public static ContractNegotiationState CreateInitialState(
        WorldState world,
        WorldPlayer player,
        WorldClub club,
        NegotiationContext context,
        WorldRng rng)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(club);
        ArgumentNullException.ThrowIfNull(rng);

        bool isAmateur = club.Tier >= 6;
        long demand = isAmateur ? 0L : ContractAndFinanceSystem.WageDemand(player, club.Tier);

        // Renewals already count the player's current wage inside WeeklyWageBill, so add it back to headroom.
        bool isCurrentPermanentClub = player.ClubId == club.Id ||
                                      (player.Contract.IsOnLoan && player.Contract.ParentClubId == club.Id);
        long existingClubWage = context.IsRenewal && isCurrentPermanentClub ? player.Contract.WeeklyWage : 0L;
        long headroom = isAmateur
            ? 0L
            : Math.Max(0L, club.Finances.WeeklyWageBudget - club.Finances.WeeklyWageBill + existingClubWage);

        long baseline = context.SuggestedWage is > 0L ? context.SuggestedWage.Value : demand;
        if (isAmateur)
        {
            baseline = 0L;
        }
        else
        {
            // Keep a realistic floor for paid tiers if the club has headroom.
            if (baseline <= 0L && headroom > 0L) baseline = Math.Min(headroom, 100L);
            if (headroom > 0L) baseline = Math.Min(baseline, headroom);
            else baseline = 0L;
        }

        long wageStep = ComputeWageStep(Math.Max(baseline, demand), club.Tier);

        // Determine club need at the player's position and relative ability vs. current starter.
        RosterGroup group = RosterAnalyser.GroupOf(player);
        RosterGroup? shortfall = RosterAnalyser.FindShortfall(world, club);
        bool fillsShortfall = shortfall.HasValue && shortfall.Value == group;

        float playerScore = SquadSelector.SelectionScore(player, player.PrimaryPosition, club);
        float starterScore = BestStarterScoreAtPosition(world, club, player.PrimaryPosition, player.Id);
        // SelectionScore returns 0..1; scale to 0..100 to match DetermineMaxAcceptableRole thresholds.
        float scoreGap = (playerScore - starterScore) * 100f; // positive => better than current starter

        bool strongTrial = context.TrialRating is >= 7.2f;
        bool tightBudget = !isAmateur && demand > 0L && headroom < (long)Math.Round(demand * 1.15);

        // Opening wage starts slightly below ceiling so haggling feels rewarding.
        long initialWage;
        long maxClubWage;
        if (isAmateur || headroom <= 0L)
        {
            initialWage = 0L;
            maxClubWage = 0L;
            wageStep = 0L;
        }
        else
        {
            float stretch = 1.14f + rng.NextRange(0f, 0.08f);
            if (fillsShortfall) stretch += 0.05f;
            if (strongTrial) stretch += 0.06f;
            if (context.IsRenewal && club.ManagerTrustOf(player.Id) >= 0.65f) stretch += 0.06f;
            if (tightBudget) stretch = Math.Min(stretch, 1.12f);

            // Opening offer sits at ~92-100% of baseline, leaving room for a fun 1-2 round climb.
            double openingFactor = strongTrial ? 1.00 : 0.94;
            initialWage = RoundToStep(Math.Min(headroom, (long)Math.Round(baseline * openingFactor)), wageStep);
            if (initialWage <= 0L && headroom >= wageStep) initialWage = wageStep;
            else if (initialWage <= 0L) initialWage = headroom;

            long rawMax = (long)Math.Round(Math.Max(baseline, initialWage) * stretch);
            maxClubWage = RoundToStep(Math.Min(headroom, rawMax), wageStep);
            if (maxClubWage < initialWage) maxClubWage = initialWage;
        }

        // Preferred & acceptable contract length from age curve.
        (int prefMin, int prefMax, int accMin, int accMax) = LengthCurveForAge(player.Age);
        int openingSeasons = context.SuggestedSeasons is >= AbsoluteMinSeasons and <= AbsoluteMaxSeasons
            ? Math.Clamp(context.SuggestedSeasons.Value, accMin, accMax)
            : prefMin;

        // Squad role ceiling and opening offer.
        SquadRolePromise maxRole = DetermineMaxAcceptableRole(player, scoreGap, fillsShortfall, strongTrial);
        SquadRolePromise openingRole = DetermineOpeningRole(player, maxRole, strongTrial, context.IsRenewal);

        // Patience starts 65..85 depending on club need, trial impression, or renewal priority.
        int basePatience = 70 + rng.NextInt(0, 7); // 70..76
        if (fillsShortfall) basePatience += 5;
        if (strongTrial) basePatience += 7;
        if (context.IsRenewal && club.ManagerTrustOf(player.Id) >= 0.60f) basePatience += 5;
        if (tightBudget) basePatience -= 4;
        int patience = Math.Clamp(basePatience, 65, 85);

        string priorityTag = DeterminePriorityTag(isAmateur, strongTrial, context.IsRenewal, fillsShortfall, tightBudget, player.Age);
        string openingReply = BuildOpeningReply(club.Name, isAmateur, strongTrial, context.IsRenewal, fillsShortfall, tightBudget, openingRole, openingSeasons);

        return new ContractNegotiationState
        {
            InitialWage = initialWage,
            CurrentClubWage = initialWage,
            MaxClubWage = maxClubWage,
            WageStep = wageStep,
            CurrentClubSeasons = openingSeasons,
            MinAcceptableSeasons = accMin,
            MaxAcceptableSeasons = accMax,
            PreferredMinSeasons = prefMin,
            PreferredMaxSeasons = prefMax,
            CurrentClubRole = openingRole,
            MaxAcceptableRole = maxRole,
            Patience = patience,
            Round = 1,
            Status = NegotiationStatus.Open,
            ClubPriorityTag = priorityTag,
            LastClubReply = openingReply,
            IsAmateur = isAmateur
        };
    }

    /// <summary>
    /// Pure zero-RNG agent intuition helper: estimates how the club will react to a prospective proposal
    /// before the user submits it, making negotiations transparent and fun without revealing hidden ceilings.
    /// </summary>
    public static ProposalPreview EvaluateProposalPreview(
        ContractNegotiationState state,
        long proposedWage,
        int proposedSeasons,
        SquadRolePromise proposedRole)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.IsActive)
        {
            return new ProposalPreview(
                ProposalTone.RiskyCollapse,
                state.Status.ToString(),
                "This negotiation is already closed.");
        }

        long wage = state.IsAmateur ? 0L : Math.Max(0L, proposedWage);
        int seasons = Math.Clamp(proposedSeasons, AbsoluteMinSeasons, AbsoluteMaxSeasons);

        if (state.Status == NegotiationStatus.FinalOffer)
        {
            return MeetsFinalOffer(state, wage, seasons, proposedRole)
                ? new ProposalPreview(ProposalTone.LikelyAccepted, "Matches Final Offer", "Accepting their final terms closes the deal.")
                : new ProposalPreview(ProposalTone.RiskyCollapse, "Final Offer Warning", "Pushing past a final offer will almost certainly collapse talks.");
        }

        bool atOrBelowCurrent =
            wage <= state.CurrentClubWage &&
            proposedRole <= state.CurrentClubRole &&
            seasons >= state.PreferredMinSeasons &&
            seasons <= state.PreferredMaxSeasons;

        if (atOrBelowCurrent)
        {
            return new ProposalPreview(
                ProposalTone.LikelyAccepted,
                "Likely Accepted",
                "Right in the club's comfort zone — they should sign immediately.");
        }

        if (!state.IsAmateur && state.MaxClubWage > 0L &&
            wage > (long)Math.Round(state.MaxClubWage * BudgetCollapseMultiplier))
        {
            return new ProposalPreview(
                ProposalTone.RiskyCollapse,
                "Way Over Budget",
                "That wage ask looks far beyond what the club can afford — high collapse risk.");
        }

        AskMetrics metrics = ComputeAskMetrics(state, wage, seasons, proposedRole);

        bool withinBounds =
            (state.IsAmateur || wage <= state.MaxClubWage) &&
            seasons >= state.MinAcceptableSeasons &&
            seasons <= state.MaxAcceptableSeasons &&
            proposedRole <= state.MaxAcceptableRole;

        if (withinBounds && metrics.NetAsk <= 0.22f)
        {
            string hint = metrics.TradeOffCredit > 0.08f
                ? BuildTradeOffHint(metrics, positive: true)
                : "Very reasonable terms — strong chance of immediate agreement.";
            return new ProposalPreview(ProposalTone.LikelyAccepted, "Likely Accepted", hint);
        }

        if (metrics.NetAsk <= 0.65f && proposedRole <= state.MaxAcceptableRole + 1)
        {
            string hint = metrics.TradeOffCredit > 0.08f
                ? BuildTradeOffHint(metrics, positive: true)
                : BuildNegotiationTip(state, wage, seasons, proposedRole);
            return new ProposalPreview(ProposalTone.FairCounter, "Fair Counter", hint);
        }

        if (metrics.NetAsk <= 1.15f && state.Patience > 30)
        {
            return new ProposalPreview(
                ProposalTone.AmbitiousPush,
                "Ambitious Push",
                BuildNegotiationTip(state, wage, seasons, proposedRole));
        }

        return new ProposalPreview(
            ProposalTone.RiskyCollapse,
            "Risky — May Collapse",
            "You're asking a lot on multiple fronts — consider trading wage or length to soften the demand.");
    }

    /// <summary>
    /// Resolves one counter-offer round deterministically, mutating <paramref name="state"/> in place.
    /// </summary>
    public static NegotiationRoundOutcome SubmitCounterOffer(
        ContractNegotiationState state,
        long proposedWage,
        int proposedSeasons,
        SquadRolePromise proposedRole,
        WorldRng rng)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(rng);

        if (!state.IsActive)
        {
            return new NegotiationRoundOutcome(state.Status, 0, state.LastClubReply);
        }

        long wage = state.IsAmateur ? 0L : Math.Max(0L, proposedWage);
        int seasons = Math.Clamp(proposedSeasons, AbsoluteMinSeasons, AbsoluteMaxSeasons);

        // 1. Check grossly over-budget collapse first.
        if (!state.IsAmateur && state.MaxClubWage > 0L &&
            wage > (long)Math.Round(state.MaxClubWage * BudgetCollapseMultiplier))
        {
            int lost = -state.Patience;
            state.Patience = 0;
            state.Status = NegotiationStatus.Collapsed;
            state.LastClubReply =
                $"\"{wage:N0} a week is completely outside our wage structure. We can't do business at those numbers — talks are off.\"";
            return new NegotiationRoundOutcome(NegotiationStatus.Collapsed, lost, state.LastClubReply);
        }

        AskMetrics metrics = ComputeAskMetrics(state, wage, seasons, proposedRole);

        // Two-way trade-off: generous wage discount or longer commitment can unlock a +1 role step up to MaxAcceptableRole,
        // and even a modest stretch when the club is close.
        bool withinWage = state.IsAmateur || wage <= state.MaxClubWage;
        bool withinSeasons = seasons >= state.MinAcceptableSeasons && seasons <= state.MaxAcceptableSeasons;
        bool withinRole = proposedRole <= state.MaxAcceptableRole;

        // 2. FinalOffer rule: if the club already issued a FinalOffer, only terms at or better for the club
        // than the final offer (or within bounds with zero positive net ask) are accepted; pushing further collapses.
        if (state.Status == NegotiationStatus.FinalOffer)
        {
            if (MeetsFinalOffer(state, wage, seasons, proposedRole))
            {
                return AcceptTerms(state, wage, seasons, proposedRole,
                    "\"Glad we could get this over the line. Welcome aboard — let's get the paperwork signed.\"");
            }

            int lost = -state.Patience;
            state.Patience = 0;
            state.Status = NegotiationStatus.Collapsed;
            state.LastClubReply =
                "\"We told you that was our final offer. Since we can't bridge the gap, we're walking away from the table.\"";
            return new NegotiationRoundOutcome(NegotiationStatus.Collapsed, lost, state.LastClubReply);
        }

        // 3. Immediate acceptance when all axes are within acceptable bounds and net ask is small
        //    (or player accepted/improved on club's current terms).
        bool atOrBetterForClub =
            (state.IsAmateur || wage <= state.CurrentClubWage) &&
            proposedRole <= state.CurrentClubRole &&
            withinSeasons &&
            (seasons >= state.PreferredMinSeasons && seasons <= state.PreferredMaxSeasons);

        if (atOrBetterForClub || (withinWage && withinSeasons && withinRole && metrics.NetAsk <= 0.22f))
        {
            string reply = metrics.TradeOffCredit >= 0.12f
                ? "\"That's a smart compromise from your side — we're happy to shake hands on those terms right now.\""
                : "\"Those terms work for everyone. Deal agreed!\"";
            return AcceptTerms(state, wage, seasons, proposedRole, reply);
        }

        // 4. Compromise / Counter-offer calculation.
        // Patience delta: deducts 15..40 based on net ask, softened by trade-offs (small patience restoration possible on pure concessions).
        int rawLoss = (int)Math.Round(15f + Math.Clamp(metrics.NetAsk, 0f, 1.4f) * 18f);
        rawLoss += rng.NextInt(-2, 3); // small deterministic personality jitter (-2..+2)
        if (state.Round == 1) rawLoss = Math.Max(12, rawLoss - 4); // friendlier opening round

        int tradeOffRestore = (int)Math.Round(metrics.TradeOffCredit * 22f);
        int patienceDelta;
        if (metrics.RawPositiveAsk <= 0.05f && tradeOffRestore > 0)
        {
            // Pure concession (e.g. player offered lower wage or longer term): restore small patience.
            patienceDelta = Math.Clamp(tradeOffRestore, 3, 8);
        }
        else
        {
            patienceDelta = -Math.Clamp(rawLoss - tradeOffRestore, 10, 40);
        }

        state.Patience = Math.Clamp(state.Patience + patienceDelta, 0, 95);

        // Collapse if patience ran out or we've exhausted all rounds.
        if (state.Patience <= 0 || state.Round >= ContractNegotiationState.MaxRounds)
        {
            state.Patience = 0;
            state.Status = NegotiationStatus.Collapsed;
            state.LastClubReply =
                "\"We've gone back and forth long enough and we're still too far apart. We're withdrawing our offer.\"";
            return new NegotiationRoundOutcome(NegotiationStatus.Collapsed, patienceDelta, state.LastClubReply);
        }

        // Step club terms halfway toward player's request, clamped to club limits.
        long prevWage = state.CurrentClubWage;
        int prevSeasons = state.CurrentClubSeasons;
        SquadRolePromise prevRole = state.CurrentClubRole;

        if (!state.IsAmateur)
        {
            long targetWage = Math.Min(wage, state.MaxClubWage);
            if (targetWage > state.CurrentClubWage)
            {
                // Trade-off credit lets the club move more generously toward the player's wage ask.
                double stepRatio = 0.50 + Math.Min(0.25, metrics.TradeOffCredit * 0.5);
                long moved = state.CurrentClubWage + (long)Math.Round((targetWage - state.CurrentClubWage) * stepRatio);
                moved = RoundToStep(moved, state.WageStep);
                if (moved <= state.CurrentClubWage && state.CurrentClubWage < targetWage)
                {
                    moved = Math.Min(targetWage, state.CurrentClubWage + Math.Max(1L, state.WageStep));
                }
                state.CurrentClubWage = Math.Min(state.MaxClubWage, moved);
            }
            else if (targetWage < state.CurrentClubWage)
            {
                // Player voluntarily offered a wage cut — lock it in as part of the trade-off!
                state.CurrentClubWage = RoundToStep(targetWage, state.WageStep);
            }
        }

        int clampedSeasons = Math.Clamp(seasons, state.MinAcceptableSeasons, state.MaxAcceptableSeasons);
        if (clampedSeasons != state.CurrentClubSeasons)
        {
            int diff = clampedSeasons - state.CurrentClubSeasons;
            int step = Math.Abs(diff) == 1 ? diff : diff / 2;
            state.CurrentClubSeasons = Math.Clamp(
                state.CurrentClubSeasons + step,
                state.MinAcceptableSeasons,
                state.MaxAcceptableSeasons);
        }

        SquadRolePromise clampedRole = proposedRole > state.MaxAcceptableRole ? state.MaxAcceptableRole : proposedRole;
        if (clampedRole > state.CurrentClubRole)
        {
            // Grant role upgrade if within ceiling and either ask is reasonable or trade-off credit backs it.
            int roleGap = (int)clampedRole - (int)state.CurrentClubRole;
            if (roleGap == 1 && (metrics.TradeOffCredit >= 0.08f || state.Round >= 2 || metrics.WageAsk <= 0.15f))
            {
                state.CurrentClubRole = clampedRole;
            }
            else if (roleGap >= 2)
            {
                state.CurrentClubRole = (SquadRolePromise)((int)state.CurrentClubRole + 1);
            }
        }
        else if (clampedRole < state.CurrentClubRole)
        {
            state.CurrentClubRole = clampedRole;
        }

        state.Round++;
        bool isFinal = state.Patience <= 20 || state.Round >= 3;
        state.Status = isFinal ? NegotiationStatus.FinalOffer : NegotiationStatus.Open;

        state.LastClubReply = BuildCounterReply(
            state,
            prevWage, prevSeasons, prevRole,
            wage, seasons, proposedRole,
            isFinal);

        return new NegotiationRoundOutcome(state.Status, patienceDelta, state.LastClubReply);
    }

    // ---------------------------------------------------------------------------------------------
    // Internal helpers.
    // ---------------------------------------------------------------------------------------------

    private readonly record struct AskMetrics(
        float WageAsk,
        float SeasonAsk,
        float RoleAsk,
        float RawPositiveAsk,
        float TradeOffCredit,
        float NetAsk,
        bool OfferedWageDiscount,
        bool OfferedLongerDeal,
        bool AcceptedLowerRole);

    private static AskMetrics ComputeAskMetrics(
        ContractNegotiationState state,
        long proposedWage,
        int proposedSeasons,
        SquadRolePromise proposedRole)
    {
        // Wage axis: % over CurrentClubWage (negative when offering a wage discount).
        float wageAsk = 0f;
        bool offeredWageDiscount = false;
        if (!state.IsAmateur)
        {
            long anchor = Math.Max(state.WageStep, Math.Max(1L, state.CurrentClubWage));
            float pctOver = (float)(proposedWage - state.CurrentClubWage) / anchor;
            if (pctOver > 0f)
            {
                wageAsk = pctOver * 1.8f; // +10% => 0.18, +25% => 0.45
                if (proposedWage > state.MaxClubWage && state.MaxClubWage > 0L)
                {
                    float overMax = (float)(proposedWage - state.MaxClubWage) / state.MaxClubWage;
                    wageAsk += overMax * 2.5f;
                }
            }
            else if (pctOver < -0.04f)
            {
                offeredWageDiscount = true;
                wageAsk = pctOver; // negative credit
            }
        }

        // Length axis: deviation from preferred range (longer commitment within preferred/acceptable gives credit).
        float seasonAsk = 0f;
        bool offeredLongerDeal = false;
        if (proposedSeasons < state.PreferredMinSeasons)
        {
            seasonAsk = (state.PreferredMinSeasons - proposedSeasons) * 0.22f;
            if (proposedSeasons < state.MinAcceptableSeasons) seasonAsk += 0.45f;
        }
        else if (proposedSeasons > state.PreferredMaxSeasons)
        {
            seasonAsk = (proposedSeasons - state.PreferredMaxSeasons) * 0.18f;
            if (proposedSeasons > state.MaxAcceptableSeasons) seasonAsk += 0.45f;
        }
        else if (proposedSeasons > state.CurrentClubSeasons)
        {
            offeredLongerDeal = true;
            seasonAsk = -0.10f * (proposedSeasons - state.CurrentClubSeasons);
        }

        // Role axis: steps above CurrentClubRole (negative when accepting a lower role).
        int roleDiff = (int)proposedRole - (int)state.CurrentClubRole;
        float roleAsk = 0f;
        bool acceptedLowerRole = false;
        if (roleDiff > 0)
        {
            roleAsk = roleDiff * 0.34f;
            if (proposedRole > state.MaxAcceptableRole)
            {
                roleAsk += ((int)proposedRole - (int)state.MaxAcceptableRole) * 0.55f;
            }
        }
        else if (roleDiff < 0)
        {
            acceptedLowerRole = true;
            roleAsk = roleDiff * 0.18f; // negative credit
        }

        float positiveAsk = Math.Max(0f, wageAsk) + Math.Max(0f, seasonAsk) + Math.Max(0f, roleAsk);
        float credit = Math.Max(0f, -wageAsk * 1.15f) + Math.Max(0f, -seasonAsk) + Math.Max(0f, -roleAsk);
        credit = Math.Min(credit, 0.45f);
        float netAsk = Math.Max(0f, positiveAsk - credit);

        return new AskMetrics(
            wageAsk, seasonAsk, roleAsk,
            positiveAsk, credit, netAsk,
            offeredWageDiscount, offeredLongerDeal, acceptedLowerRole);
    }

    private static NegotiationRoundOutcome AcceptTerms(
        ContractNegotiationState state,
        long wage,
        int seasons,
        SquadRolePromise role,
        string reply)
    {
        state.CurrentClubWage = state.IsAmateur ? 0L : wage;
        state.CurrentClubSeasons = seasons;
        state.CurrentClubRole = role;
        state.Status = NegotiationStatus.Accepted;
        state.LastClubReply = reply;
        return new NegotiationRoundOutcome(NegotiationStatus.Accepted, 0, reply);
    }

    private static (int PrefMin, int PrefMax, int AccMin, int AccMax) LengthCurveForAge(int age) => age switch
    {
        <= 23 => (3, 4, 2, 5),
        <= 29 => (2, 4, 1, 5),
        <= 33 => (1, 2, 1, 3),
        _ => (1, 1, 1, 2)
    };

    private static float BestStarterScoreAtPosition(
        WorldState world,
        WorldClub club,
        PlayerPosition position,
        PlayerId excludePlayerId)
    {
        float best = 0f;
        for (int i = 0; i < club.Squad.Count; i++)
        {
            PlayerId id = club.Squad[i];
            if (id == excludePlayerId) continue;
            if (!world.Players.TryGet(id, out WorldPlayer? squadPlayer) || squadPlayer is null) continue;
            if (squadPlayer.IsRetired) continue;

            float score = SquadSelector.SelectionScore(squadPlayer, position, club);
            if (score > best) best = score;
        }
        return best;
    }

    private static bool MeetsFinalOffer(
        ContractNegotiationState state,
        long wage,
        int seasons,
        SquadRolePromise proposedRole)
    {
        bool withinSeasons = seasons >= state.MinAcceptableSeasons && seasons <= state.MaxAcceptableSeasons;
        return (state.IsAmateur || wage <= state.CurrentClubWage) &&
               proposedRole <= state.CurrentClubRole &&
               withinSeasons &&
               (seasons == state.CurrentClubSeasons ||
                (seasons >= state.PreferredMinSeasons && seasons <= state.PreferredMaxSeasons));
    }

    private static SquadRolePromise DetermineMaxAcceptableRole(
        WorldPlayer player,
        float scoreGap,
        bool fillsShortfall,
        bool strongTrial)
    {
        float adjustedGap = scoreGap + (fillsShortfall ? 3.0f : 0f) + (strongTrial ? 3.5f : 0f);

        if (adjustedGap >= 4.0f) return SquadRolePromise.KeyPlayer;
        if (adjustedGap >= -2.5f) return SquadRolePromise.FirstTeam;
        if (adjustedGap >= -9.0f || player.Age >= 21) return SquadRolePromise.Rotation;
        return SquadRolePromise.YouthProspect;
    }

    private static SquadRolePromise DetermineOpeningRole(
        WorldPlayer player,
        SquadRolePromise maxRole,
        bool strongTrial,
        bool isRenewal)
    {
        if (maxRole == SquadRolePromise.YouthProspect) return SquadRolePromise.YouthProspect;
        if (strongTrial || isRenewal) return maxRole;

        // Open one notch below ceiling for young players or ambitious signings so bargaining has teeth.
        if (player.Age <= 20 && maxRole >= SquadRolePromise.FirstTeam)
        {
            return (SquadRolePromise)((int)maxRole - 1);
        }

        return maxRole == SquadRolePromise.KeyPlayer
            ? SquadRolePromise.FirstTeam
            : maxRole;
    }

    private static long ComputeWageStep(long referenceWage, int tier)
    {
        if (tier >= 6) return 0L;
        if (referenceWage >= 50_000L) return 2_500L;
        if (referenceWage >= 15_000L) return 1_000L;
        if (referenceWage >= 5_000L) return 500L;
        if (referenceWage >= 1_500L) return 250L;
        if (referenceWage >= 500L) return 100L;
        if (referenceWage >= 150L) return 50L;
        return 25L;
    }

    private static long RoundToStep(long value, long step)
    {
        if (value <= 0L) return 0L;
        if (step <= 1L) return value;
        return (long)Math.Round((double)value / step) * step;
    }

    private static string DeterminePriorityTag(
        bool isAmateur,
        bool strongTrial,
        bool isRenewal,
        bool fillsShortfall,
        bool tightBudget,
        int age)
    {
        if (isAmateur) return "Amateur Terms";
        if (strongTrial) return "Impressed by Trial";
        if (isRenewal) return "Priority Renewal";
        if (fillsShortfall) return "Needs a Starter";
        if (tightBudget) return "Tight Budget";
        if (age <= 22) return "Long-Term Project";
        return "Balanced Offer";
    }

    private static string BuildOpeningReply(
        string clubName,
        bool isAmateur,
        bool strongTrial,
        bool isRenewal,
        bool fillsShortfall,
        bool tightBudget,
        SquadRolePromise openingRole,
        int openingSeasons)
    {
        string roleText = ContractNegotiationState.RoleLabel(openingRole);
        if (isAmateur)
        {
            return $"\"{clubName} operate on amateur terms, so wages aren't on the table — but we can talk contract length and your {roleText} role.\"";
        }
        if (strongTrial)
        {
            return $"\"You turned heads in that trial. We've put a strong {openingSeasons}-year {roleText} offer on the table — tell us what gets it signed.\"";
        }
        if (isRenewal)
        {
            return $"\"We want you staying at {clubName}. Here's our {openingSeasons}-year renewal offer as a {roleText} — let's talk.\"";
        }
        if (fillsShortfall)
        {
            return $"\"We're actively looking for help in your position. We see you as a {roleText} on a {openingSeasons}-year deal — let's find common ground.\"";
        }
        if (tightBudget)
        {
            return $"\"Our wage budget is tight this window, so we can't go wild on salary — though we're open to talking length and squad role.\"";
        }
        return $"\"We'd love to bring you to {clubName} on a {openingSeasons}-year deal as a {roleText}. Let's hear your thoughts.\"";
    }

    private static string BuildTradeOffHint(AskMetrics metrics, bool positive)
    {
        if (!positive) return "Consider balancing wage, length, and role to find common ground.";
        if (metrics.OfferedWageDiscount) return "Offering a wage discount boosts patience and helps unlock a bigger squad role.";
        if (metrics.OfferedLongerDeal) return "Committing to a longer contract earns goodwill on wage and role.";
        if (metrics.AcceptedLowerRole) return "Accepting a modest squad role makes the club much more flexible on wages.";
        return "Good give-and-take — the club will appreciate the compromise.";
    }

    private static string BuildNegotiationTip(
        ContractNegotiationState state,
        long wage,
        int seasons,
        SquadRolePromise role)
    {
        if (!state.IsAmateur && wage > state.MaxClubWage)
        {
            return "That wage looks near or above their ceiling — try easing the wage or offering a longer deal.";
        }
        if (role > state.MaxAcceptableRole)
        {
            return $"The manager may hesitate to promise {ContractNegotiationState.RoleLabel(role)} right away — a lower wage could help, or aim one step down.";
        }
        if (seasons < state.PreferredMinSeasons)
        {
            return $"They prefer a longer commitment ({state.PreferredMinSeasons}–{state.PreferredMaxSeasons} yrs) at your age.";
        }
        if (seasons > state.PreferredMaxSeasons)
        {
            return $"They prefer a shorter deal ({state.PreferredMinSeasons}–{state.PreferredMaxSeasons} yrs) right now.";
        }
        return "Room to bargain — expect the club to meet you partway.";
    }

    private static string BuildCounterReply(
        ContractNegotiationState state,
        long prevWage,
        int prevSeasons,
        SquadRolePromise prevRole,
        long requestedWage,
        int requestedSeasons,
        SquadRolePromise requestedRole,
        bool isFinal)
    {
        bool wageMoved = state.CurrentClubWage > prevWage;
        bool roleMoved = state.CurrentClubRole > prevRole;
        bool seasonsMoved = state.CurrentClubSeasons != prevSeasons;
        bool hitWageCap = !state.IsAmateur && requestedWage > state.MaxClubWage;
        bool hitRoleCap = requestedRole > state.MaxAcceptableRole;

        string prefix = isFinal
            ? "This is as far as we can go — our final offer: "
            : "We're listening. ";

        if (hitWageCap && hitRoleCap)
        {
            return $"\"{prefix}We can't stretch to {requestedWage:N0}/wk or promise {ContractNegotiationState.RoleLabel(requestedRole)}, " +
                   $"so here is our best counter: {FormatOfferSummary(state)}.\"";
        }
        if (hitWageCap)
        {
            return $"\"{prefix}Our wage budget won't stretch to {requestedWage:N0}/wk, " +
                   (roleMoved || seasonsMoved
                       ? $"but we've moved on terms to offer {FormatOfferSummary(state)}.\""
                       : $"so {state.CurrentClubWage:N0}/wk is our ceiling — {FormatOfferSummary(state)}.\"");
        }
        if (hitRoleCap)
        {
            return $"\"{prefix}The gaffer can't guarantee {ContractNegotiationState.RoleLabel(requestedRole)} straight away, " +
                   (wageMoved
                       ? $"though we've bumped the wage to {FormatOfferSummary(state)}.\""
                       : $"so we're proposing {FormatOfferSummary(state)}.\"");
        }
        if (wageMoved || roleMoved || seasonsMoved)
        {
            return $"\"{prefix}We can meet you partway with {FormatOfferSummary(state)}.\"";
        }
        if (requestedSeasons < state.PreferredMinSeasons || requestedSeasons > state.PreferredMaxSeasons)
        {
            return $"\"{prefix}We'd rather lock in {state.CurrentClubSeasons} season(s) than {requestedSeasons} — how about {FormatOfferSummary(state)}?\"";
        }

        return $"\"{prefix}Here's our updated proposal: {FormatOfferSummary(state)}.\"";
    }

    private static string FormatOfferSummary(ContractNegotiationState state)
    {
        string role = ContractNegotiationState.RoleLabel(state.CurrentClubRole);
        string len = state.CurrentClubSeasons == 1 ? "1 season" : $"{state.CurrentClubSeasons} seasons";
        return state.IsAmateur
            ? $"{len}, {role} (amateur terms)"
            : $"{state.CurrentClubWage:N0}/wk for {len} ({role})";
    }
}
