using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.World.Bridge;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.World.Career;

/// <summary>One club opening displayed on the Free Agent Board (Stage C3).</summary>
public sealed class FreeAgentOpening
{
    public ClubId ClubId { get; init; }
    public string ClubName { get; init; } = string.Empty;
    public string City { get; init; } = string.Empty;
    public int Tier { get; init; }
    public int Reputation { get; init; }
    public string NeedLevel { get; init; } = "Open";
    public bool OnCooldown { get; init; }
    public int CooldownWeeksRemaining { get; init; }
}

/// <summary>Outcome of applying for a trial via <see cref="CareerSession.ApplyForTrial"/> (Stage C3).</summary>
public sealed class TrialApplicationResult
{
    public bool Accepted { get; init; }
    public ClubId ClubId { get; init; }
    public string ClubName { get; init; } = string.Empty;
    public TrialInviteMessage? Invite { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed partial class CareerSession
{
    /// <summary>Minimum scouting visibility required for a direct free-agent contract offer (no trial).</summary>
    public const float DirectOfferMinVisibility01 = 0.45f;

    /// <summary>Minimum recent average rating that can justify a direct free-agent offer.</summary>
    public const float DirectOfferMinRecentRating = 6.9f;

    /// <summary>Default half length (seconds) for a shortened playable trial scrimmage (2x20 min equivalent).</summary>
    public const float DefaultTrialHalfDurationSeconds = 1200f;

    private bool _isLoanListed;
    private bool _isTransferListed;
    private int _lastLoanRequestSeason = -1;
    private int _lastLoanRequestHalf = -1;
    private int _lastTransferRequestSeason = -1;
    private int _lastTransferRequestHalf = -1;
    private ClubId _pendingTrialClubId = ClubId.None;
    private long _pendingTrialWeeklyWage;
    private int _lastFreeAgentDiscoverySeason = -1;
    private int _lastFreeAgentDiscoveryWeek;
    private readonly Dictionary<int, int> _trialCooldownUntilAbsoluteWeek = new();
    private WorldMatchSetup? _liveTrialSetup;

    /// <summary>True while the contracted player is actively loan-listed (Stage C3).</summary>
    public bool IsLoanListed => _isLoanListed;

    /// <summary>True while the contracted player is actively transfer-listed (Stage C3).</summary>
    public bool IsTransferListed => _isTransferListed;

    /// <summary>True when a free-agent trial scrimmage is scheduled and waiting to be played or quick-simmed.</summary>
    public bool HasPendingTrialMatch => _pendingTrialClubId.IsValid;

    /// <summary>Host club id for a scheduled trial scrimmage, or <see cref="ClubId.None"/>.</summary>
    public ClubId PendingTrialClubId => _pendingTrialClubId;

    /// <summary>True when a live 3D trial match setup has been prepared and not yet committed or discarded.</summary>
    public bool HasPreparedLiveTrialMatch => _liveTrialSetup is not null;

    /// <summary>True when the player can currently submit a loan move request (cooldown: once per half-season).</summary>
    public bool CanRequestLoanMove
    {
        get
        {
            if (HumanPlayer.IsRetired || !HumanPlayer.ClubId.IsValid || HumanPlayer.Contract.IsOnLoan) return false;
            WorldClub? club = HumanClub;
            if (club is null || club.Tier >= 6) return false;
            int half = CurrentHalfSeason(_world.Week);
            return !(_lastLoanRequestSeason == _world.Season && _lastLoanRequestHalf == half);
        }
    }

    /// <summary>True when the player can currently request a transfer listing (cooldown: once per half-season).</summary>
    public bool CanRequestTransferListing
    {
        get
        {
            if (HumanPlayer.IsRetired || !HumanPlayer.ClubId.IsValid || HumanPlayer.Contract.IsOnLoan) return false;
            int half = CurrentHalfSeason(_world.Week);
            return !(_lastTransferRequestSeason == _world.Season && _lastTransferRequestHalf == half);
        }
    }

    private static int CurrentHalfSeason(int week) => week < WorldCalendar.WinterBreakFirstWeek ? 0 : 1;

    private static bool IsOpenTransferWindow(int week) =>
        (week >= WorldCalendar.PreSeasonFirstWeek && week <= WorldCalendar.PreSeasonLastWeek) ||
        (week >= WorldCalendar.WinterBreakFirstWeek && week <= WorldCalendar.WinterBreakLastWeek);

    private int AbsoluteWeek(int season, int week) => (season - 1) * WorldCalendar.WeeksPerSeason + week;

    private int CurrentAbsoluteWeek() => AbsoluteWeek(_world.Season, _world.Week);

    // ---------------------------------------------------------------------------------------------
    // Player-initiated mobility: loan and transfer requests.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Requests a loan move for a contracted player (cooldown: once per half-season). When loan-listed, clubs
    /// 1-2 tiers below actively evaluate the player and send <see cref="LoanOfferMessage"/>s.
    /// </summary>
    public bool RequestLoanMove()
    {
        if (!CanRequestLoanMove) return false;

        _isLoanListed = true;
        _lastLoanRequestSeason = _world.Season;
        _lastLoanRequestHalf = CurrentHalfSeason(_world.Week);

        WorldClub club = HumanClub!;
        AddManagerNote(
            "Loan request accepted",
            $"{club.Name} have placed you on the loan list. Lower-division clubs will be notified to look for a temporary move.");

        if (IsOpenTransferWindow(_world.Week))
        {
            AddLoanOffersForListedPlayer();
        }
        return true;
    }

    /// <summary>
    /// Requests a transfer listing for a contracted player (cooldown: once per half-season).
    /// </summary>
    public bool RequestTransferListing()
    {
        if (!CanRequestTransferListing) return false;

        _isTransferListed = true;
        _lastTransferRequestSeason = _world.Season;
        _lastTransferRequestHalf = CurrentHalfSeason(_world.Week);

        WorldClub club = HumanClub!;
        AddManagerNote(
            "Transfer listing confirmed",
            $"{club.Name} have circulated your availability to other clubs ahead of transfer talks.");

        if (IsOpenTransferWindow(_world.Week))
        {
            EvaluateTransferInterestForListedPlayer();
        }
        return true;
    }

    /// <summary>Clears mobility flags whenever the human changes club.</summary>
    private void ClearMobilityFlagsOnClubChange()
    {
        _isLoanListed = false;
        _isTransferListed = false;
    }

    /// <summary>
    /// Actively evaluates clubs 1-2 tiers below for a loan-listed player, generating up to 2 loan offers.
    /// </summary>
    private void AddLoanOffersForListedPlayer()
    {
        if (!_isLoanListed) return;
        WorldClub? club = HumanClub;
        if (club is null || HumanPlayer.IsRetired || HumanPlayer.Contract.IsOnLoan) return;

        int minReceiverTier = Math.Min(6, club.Tier + 1);
        int maxReceiverTier = Math.Min(6, club.Tier + 2);
        if (minReceiverTier > maxReceiverTier) return;

        float primaryScore = IdentityEvaluator.Evaluate(HumanPlayer).PrimaryScore;
        RosterGroup area = RosterAnalyser.GroupOf(HumanPlayer);
        int sent = 0;

        for (int pass = 0; pass < 2 && sent < 2; pass++)
        {
            bool requireShortfall = pass == 0;
            for (int tier = minReceiverTier; tier <= maxReceiverTier && sent < 2; tier++)
            {
                // Slightly relaxed threshold (-5) when player is explicitly loan-listed from a higher division.
                float minSuitability = Math.Max(20f, TransferMarket.MinimumSuitabilityForTier(tier) - 5f);
                if (primaryScore < minSuitability) continue;

                IReadOnlyList<WorldClub> receivers = _world.Clubs.InTier(tier);
                for (int index = 0; index < receivers.Count && sent < 2; index++)
                {
                    WorldClub receiver = receivers[index];
                    if (receiver.Squad.Count >= MaximumSquadSize) continue;
                    if (HasOpenOfferFromClub(receiver.Id)) continue;

                    RosterGroup? shortfall = RosterAnalyser.FindShortfall(_world, receiver);
                    if (requireShortfall && (shortfall is null || shortfall.Value != area)) continue;

                    // Parent club subsidises wage gap on youth/development loans if needed, but receiver must
                    // be able to cover at least 35% of the wage or have positive headroom.
                    long receiverShare = receiver.Tier >= 6 ? 0L : HumanPlayer.Contract.WeeklyWage / 2;
                    if (receiver.Finances.WeeklyWageBill + receiverShare > receiver.Finances.WeeklyWageBudget)
                    {
                        continue;
                    }

                    int expiresWeek = Math.Min(WorldCalendar.WeeksPerSeason, _world.Week + OfferLifetimeWeeks);
                    var message = new LoanOfferMessage(
                        _nextMessageId++,
                        _world.Season,
                        _world.Week,
                        $"Loan offer: {receiver.Name}",
                        $"{receiver.Name} (tier {receiver.Tier}) have responded to your loan request and want you " +
                        "on loan until the end of the season for regular first-team minutes.",
                        club.Id,
                        receiver.Id,
                        _world.Season,
                        _world.Season,
                        expiresWeek);
                    _inbox.Add(message);
                    sent++;
                }
            }
        }
    }

    private void EvaluateTransferInterestForListedPlayer()
    {
        if (!_isTransferListed || !HumanPlayer.ClubId.IsValid || HumanPlayer.IsRetired) return;
        WorldClub? currentClub = HumanClub;
        if (currentClub is null) return;

        float primaryScore = IdentityEvaluator.Evaluate(HumanPlayer).PrimaryScore;
        RosterGroup area = RosterAnalyser.GroupOf(HumanPlayer);
        int minTier = Math.Max(1, currentClub.Tier - 1);
        int maxTier = Math.Min(6, currentClub.Tier + 2);

        for (int tier = minTier; tier <= maxTier; tier++)
        {
            if (primaryScore < TransferMarket.MinimumSuitabilityForTier(tier) - 3f) continue;
            IReadOnlyList<WorldClub> clubs = _world.Clubs.InTier(tier);
            for (int index = 0; index < clubs.Count; index++)
            {
                WorldClub buyer = clubs[index];
                if (buyer.Id == currentClub.Id || buyer.Squad.Count >= MaximumSquadSize) continue;
                if (HasOpenOfferFromClub(buyer.Id)) continue;

                if (IsClubNegotiationBlocked(buyer.Id)) continue;
                RosterGroup? shortfall = RosterAnalyser.FindShortfall(_world, buyer);
                if (shortfall is not null && shortfall.Value != area) continue;

                long wage = ContractAndFinanceSystem.WageDemand(HumanPlayer, buyer.Tier);
                if (buyer.Tier < 6 && buyer.Finances.WeeklyWageBill + wage > buyer.Finances.WeeklyWageBudget) continue;

                long fee = buyer.Tier >= 5 ? 0L : Math.Min(buyer.Finances.TransferBudget, buyer.Finances.Balance) / 4;
                if (buyer.Tier == 4 && fee > SemiProfessionalFeeCeiling) fee = SemiProfessionalFeeCeiling;
                TransferKind kind = fee > 0L ? TransferKind.Permanent : TransferKind.Free;

                int expiresWeek = Math.Min(WorldCalendar.WeeksPerSeason, _world.Week + OfferLifetimeWeeks);
                int messageId = _nextMessageId++;
                ContractNegotiationState negotiation = CreateNegotiationForOffer(
                    buyer,
                    new NegotiationContext(IsRenewal: false, IsFreeAgent: false, SuggestedWage: wage),
                    messageId);
                string roleText = ContractNegotiationState.RoleLabel(negotiation.CurrentClubRole);
                var message = new TransferOfferMessage(
                    messageId,
                    _world.Season,
                    _world.Week,
                    $"Transfer offer: {buyer.Name}",
                    $"{buyer.Name} (tier {buyer.Tier}) are interested following your transfer request and offer " +
                    (fee > 0L ? $"a {fee:N0} move" : "a free transfer") +
                    (negotiation.IsAmateur
                        ? $" on amateur terms ({negotiation.CurrentClubSeasons} yr, {roleText})."
                        : $" at {negotiation.CurrentClubWage:N0}/wk for {negotiation.CurrentClubSeasons} yr ({roleText}).") +
                    $" Expires week {expiresWeek}.",
                    currentClub.Id,
                    buyer.Id,
                    fee,
                    negotiation.CurrentClubWage,
                    kind,
                    _world.Season,
                    expiresWeek,
                    negotiation.CurrentClubSeasons,
                    negotiation.CurrentClubRole,
                    negotiation);
                _inbox.Add(message);
                return;
            }
        }
    }

    private bool HasOpenOfferFromClub(ClubId clubId)
    {
        for (int i = 0; i < _inbox.Messages.Count; i++)
        {
            CareerInboxMessage msg = _inbox.Messages[i];
            if (!msg.IsAwaitingResponse(_world.Season, _world.Week)) continue;
            if (msg is TransferOfferMessage t && t.ToClubId == clubId) return true;
            if (msg is LoanOfferMessage l && l.ToClubId == clubId) return true;
            if (msg is TrialInviteMessage tr && tr.ClubId == clubId) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // Free-agent discovery pass, Free Agent Board, and trial applications.
    // ---------------------------------------------------------------------------------------------

    private void AddUnattachedWelcome()
    {
        string origin = _config.Backstory switch
        {
            BackstoryKind.StreetFootball => "Coming straight out of street football, no club has signed you yet.",
            BackstoryKind.MultisportLateStarter => "Switching late from another sport, you are starting without a club.",
            _ => "You are starting your career as an unattached free agent."
        };

        var message = new ManagerFeedbackMessage(
            _nextMessageId++,
            _world.Season,
            _world.Week,
            "Unattached — Free Agent & Trials Board",
            $"{origin} Train individually each week, check the Free Agent Board to apply for trials at clubs with " +
            "openings in your position, or advance week-by-week as clubs send trial invitations and contract offers.",
            "Free Agent");
        _inbox.Add(message);
    }

    /// <summary>
    /// Periodic free-agent discovery pass (Stage C3): runs every week during open transfer windows (Weeks 1-4,
    /// 22-25) and every 2 weeks outside windows. Generates either a direct free-agent contract offer (when
    /// visibility &gt;= 0.45 and ability/form justify it) or a trial invitation.
    /// </summary>
    private void RunFreeAgentDiscoveryPass()
    {
        if (HumanPlayer.ClubId.IsValid || HumanPlayer.IsRetired || _pendingTrialClubId.IsValid) return;

        // Do not pile up offers when one is already waiting for an answer.
        if (_inbox.FirstAwaitingResponse(_world.Season, _world.Week) is not null) return;

        int interval = IsOpenTransferWindow(_world.Week) ? 1 : 2;
        if (_lastFreeAgentDiscoverySeason == _world.Season &&
            _world.Week - _lastFreeAgentDiscoveryWeek < interval)
        {
            return;
        }

        _lastFreeAgentDiscoverySeason = _world.Season;
        _lastFreeAgentDiscoveryWeek = _world.Week;

        WorldRng rng = _world.Stream(WorldRandomStream.Trials);
        float primaryScore = IdentityEvaluator.Evaluate(HumanPlayer).PrimaryScore;
        int naturalTier = EstimateNaturalTier(primaryScore);
        bool qualifiesForDirectOffer = QualifiesForDirectFreeAgentOffer(primaryScore, naturalTier);

        List<WorldClub> eligible = CollectFreeAgentCandidates(primaryScore, naturalTier, out int bestFitTier);
        if (eligible.Count == 0) return;

        // Deterministic pick biased toward top candidates.
        int pool = Math.Min(5, eligible.Count);
        WorldClub chosen = eligible[rng.NextIndex(pool)];
        long wage = ContractAndFinanceSystem.WageDemand(HumanPlayer, chosen.Tier);
        long headroom = Math.Max(0L, chosen.Finances.WeeklyWageBudget - chosen.Finances.WeeklyWageBill);
        if (chosen.Tier >= 6) wage = 0L;
        else wage = Math.Min(wage, headroom);

        bool directAtChosenTier =
            qualifiesForDirectOffer &&
            !HumanPlayer.Injury.IsInjured &&
            chosen.Tier >= bestFitTier &&
            primaryScore >= TransferMarket.MinimumSuitabilityForTier(chosen.Tier);

        if (directAtChosenTier && !IsClubNegotiationBlocked(chosen.Id))
        {
            int expiresWeek = Math.Min(WorldCalendar.WeeksPerSeason, _world.Week + OfferLifetimeWeeks);
            int messageId = _nextMessageId++;
            ContractNegotiationState negotiation = CreateNegotiationForOffer(
                chosen,
                new NegotiationContext(IsRenewal: false, IsFreeAgent: true, SuggestedWage: wage),
                messageId);
            string roleText = ContractNegotiationState.RoleLabel(negotiation.CurrentClubRole);
            var offer = new TransferOfferMessage(
                messageId,
                _world.Season,
                _world.Week,
                $"Contract offer: {chosen.Name}",
                $"{chosen.Name} (tier {chosen.Tier}) have been tracking your reputation and want to sign you " +
                $"directly as a free agent" +
                (negotiation.IsAmateur
                    ? $" on amateur terms ({negotiation.CurrentClubSeasons} yr, {roleText})."
                    : $" on {negotiation.CurrentClubWage:N0}/wk for {negotiation.CurrentClubSeasons} yr ({roleText}).") +
                $" Expires week {expiresWeek}.",
                ClubId.None,
                chosen.Id,
                0L,
                negotiation.CurrentClubWage,
                TransferKind.Free,
                _world.Season,
                expiresWeek,
                negotiation.CurrentClubSeasons,
                negotiation.CurrentClubRole,
                negotiation);
            _inbox.Add(offer);
        }
        else
        {
            AddTrialInvite(chosen, wage);
        }
    }

    private bool QualifiesForDirectFreeAgentOffer(float primaryScore, int naturalTier)
    {
        if (HumanPlayer.Visibility01 < DirectOfferMinVisibility01) return false;
        if (primaryScore >= TransferMarket.MinimumSuitabilityForTier(naturalTier))
        {
            return true;
        }
        return HasStrongRecentFormAtOrAboveTier(naturalTier);
    }

    private bool HasStrongRecentFormAtOrAboveTier(int tier)
    {
        if (_history.Seasons.Count == 0) return false;
        CareerSeasonRecord last = _history.Seasons[^1];
        return last.Appearances >= 5 && last.Tier <= tier && last.AverageRating >= DirectOfferMinRecentRating;
    }

    private static int EstimateNaturalTier(float primaryScore)
    {
        for (int tier = 1; tier <= 6; tier++)
        {
            if (primaryScore >= TransferMarket.MinimumSuitabilityForTier(tier)) return tier;
        }
        return 6;
    }

    private List<WorldClub> CollectFreeAgentCandidates(float primaryScore, int naturalTier, out int bestFitTier)
    {
        bestFitTier = naturalTier;
        int minTier = Math.Max(1, naturalTier - 2);
        int maxTier = Math.Min(6, naturalTier + 1);
        int nowAbs = CurrentAbsoluteWeek();

        var ranked = new List<(WorldClub Club, int Score)>(32);
        for (int tier = minTier; tier <= maxTier; tier++)
        {
            IReadOnlyList<WorldClub> clubs = _world.Clubs.InTier(tier);
            for (int i = 0; i < clubs.Count; i++)
            {
                WorldClub club = clubs[i];
                if (club.Squad.Count >= MaximumSquadSize) continue;
                if (IsClubOnTrialCooldown(club.Id, nowAbs)) continue;

                if (club.Tier < 6 && club.Finances.WeeklyWageBudget - club.Finances.WeeklyWageBill <= 0L) continue;
                long wage = club.Tier >= 6 ? 0L : ContractAndFinanceSystem.WageDemand(HumanPlayer, club.Tier);
                if (club.Tier < 6 && club.Finances.WeeklyWageBill + wage / 2 > club.Finances.WeeklyWageBudget) continue;

                int needScore = PositionNeedScore(club);
                int tierDiff = Math.Abs(club.Tier - naturalTier);
                int total = needScore * 10 - tierDiff * 4 + (MaximumSquadSize - club.Squad.Count);
                ranked.Add((club, total));
            }
        }

        ranked.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Club.Id.Value.CompareTo(b.Club.Id.Value);
        });

        var result = new List<WorldClub>(ranked.Count);
        for (int i = 0; i < ranked.Count; i++) result.Add(ranked[i].Club);
        return result;
    }

    private int PositionNeedScore(WorldClub club)
    {
        RosterGroup primaryGroup = RosterAnalyser.GroupOf(HumanPlayer);
        RosterGroup? shortfall = RosterAnalyser.FindShortfall(_world, club);
        int score = 0;
        if (shortfall == primaryGroup) score += 3;

        int exactPosCount = 0;
        for (int i = 0; i < club.Squad.Count; i++)
        {
            if (!_world.Players.TryGet(club.Squad[i], out WorldPlayer? p) || p is null) continue;
            if (p.PrimaryPosition == HumanPlayer.PrimaryPosition) exactPosCount++;
        }
        if (exactPosCount <= 1) score += 3;
        else if (exactPosCount == 2) score += 1;

        // Also reward need at any learned secondary position (familiarity >= 65).
        foreach (PlayerPosition pos in PositionGraph.All)
        {
            if (pos == HumanPlayer.PrimaryPosition) continue;
            if (HumanPlayer.FamiliarityOf(pos) < 65f) continue;
            if (shortfall == RosterGroupForPosition(pos))
            {
                score += 1;
                break;
            }
        }

        return score;
    }

    /// <summary>
    /// Returns 5-8 deterministic clubs with openings at the unattached player's position for the Free Agent Board.
    /// Consumes zero RNG.
    /// </summary>
    public IReadOnlyList<FreeAgentOpening> GetFreeAgentBoard()
    {
        if (HumanPlayer.ClubId.IsValid || HumanPlayer.IsRetired) return Array.Empty<FreeAgentOpening>();

        float primaryScore = IdentityEvaluator.Evaluate(HumanPlayer).PrimaryScore;
        int naturalTier = EstimateNaturalTier(primaryScore);
        int minTier = Math.Max(1, naturalTier - 2);
        int maxTier = Math.Min(6, naturalTier + 1);
        int nowAbs = CurrentAbsoluteWeek();

        var scored = new List<(WorldClub Club, int NeedScore, int Rank)>(48);
        for (int tier = minTier; tier <= maxTier; tier++)
        {
            IReadOnlyList<WorldClub> clubs = _world.Clubs.InTier(tier);
            for (int i = 0; i < clubs.Count; i++)
            {
                WorldClub club = clubs[i];
                if (club.Squad.Count >= MaximumSquadSize) continue;
                if (club.Tier < 6 && club.Finances.WeeklyWageBudget - club.Finances.WeeklyWageBill <= 0L) continue;
                int need = PositionNeedScore(club);
                int tierDiff = Math.Abs(club.Tier - naturalTier);
                int rank = need * 12 - tierDiff * 5 + (MaximumSquadSize - club.Squad.Count);
                scored.Add((club, need, rank));
            }
        }

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Rank.CompareTo(a.Rank);
            return cmp != 0 ? cmp : a.Club.Id.Value.CompareTo(b.Club.Id.Value);
        });

        int count = Math.Clamp(scored.Count, 0, 8);
        var openings = new List<FreeAgentOpening>(count);
        for (int i = 0; i < count; i++)
        {
            WorldClub club = scored[i].Club;
            int need = scored[i].NeedScore;
            int remaining = CooldownWeeksRemaining(club.Id, nowAbs);
            openings.Add(new FreeAgentOpening
            {
                ClubId = club.Id,
                ClubName = club.Name,
                City = club.City,
                Tier = club.Tier,
                Reputation = club.Reputation,
                NeedLevel = need >= 4 ? "High" : need >= 2 ? "Moderate" : "Open",
                OnCooldown = remaining > 0,
                CooldownWeeksRemaining = remaining
            });
        }

        return openings.AsReadOnly();
    }

    /// <summary>
    /// Applies directly for a trial at <paramref name="clubId"/> from the Free Agent Board (Stage C3).
    /// Enforces a 4-week per-club cooldown and uses deterministic acceptance probability based on tier gap
    /// and player visibility.
    /// </summary>
    public TrialApplicationResult ApplyForTrial(ClubId clubId)
    {
        if (HumanPlayer.ClubId.IsValid)
        {
            throw new InvalidOperationException("Contracted players cannot apply for free-agent trials.");
        }
        if (HumanPlayer.IsRetired)
        {
            throw new InvalidOperationException("A retired player cannot apply for a trial.");
        }
        if (_pendingTrialClubId.IsValid)
        {
            throw new InvalidOperationException("A trial match is already scheduled; complete it first.");
        }
        if (!_world.Clubs.TryGet(clubId, out WorldClub? club) || club is null)
        {
            throw new ArgumentException($"Club {clubId} does not exist in the world.", nameof(clubId));
        }

        int nowAbs = CurrentAbsoluteWeek();
        int remaining = CooldownWeeksRemaining(clubId, nowAbs);
        if (remaining > 0)
        {
            return new TrialApplicationResult
            {
                Accepted = false,
                ClubId = clubId,
                ClubName = club.Name,
                Summary = $"{club.Name} already reviewed your application; try again in {remaining} week(s)."
            };
        }

        if (club.Tier < 6 && club.Finances.WeeklyWageBudget - club.Finances.WeeklyWageBill <= 0L)
        {
            return new TrialApplicationResult
            {
                Accepted = false,
                ClubId = clubId,
                ClubName = club.Name,
                Summary = $"{club.Name} have no room left in their wage budget to sign trialists right now."
            };
        }

        float primaryScore = IdentityEvaluator.Evaluate(HumanPlayer).PrimaryScore;
        float tierMinimum = TransferMarket.MinimumSuitabilityForTier(club.Tier);
        float abilityDelta = primaryScore - tierMinimum;
        int need = PositionNeedScore(club);

        // Deterministic acceptance probability: guaranteed at or below natural amateur tier, scaled by ability gap
        // and visibility when stretching upward.
        float probability;
        if (club.Tier >= 6)
        {
            probability = 0.95f;
        }
        else
        {
            probability = 0.50f + abilityDelta * 0.025f + HumanPlayer.Visibility01 * 0.30f + need * 0.04f;
            probability = Math.Clamp(probability, 0.08f, 0.95f);
        }

        WorldRng rng = WorldRng.For(_world.Seed, WorldRandomStream.Trials)
            .Fork((ulong)_world.Season * 10_000UL + (ulong)_world.Week * 200UL + (ulong)clubId.Value);

        bool accepted = rng.NextBool(probability);
        if (accepted)
        {
            long wage = club.Tier >= 6 ? 0L : ContractAndFinanceSystem.WageDemand(HumanPlayer, club.Tier);
            long headroom = Math.Max(0L, club.Finances.WeeklyWageBudget - club.Finances.WeeklyWageBill);
            wage = club.Tier >= 6 ? 0L : Math.Min(wage, headroom);

            TrialInviteMessage invite = AddTrialInvite(club, wage);
            return new TrialApplicationResult
            {
                Accepted = true,
                ClubId = clubId,
                ClubName = club.Name,
                Invite = invite,
                Summary = $"{club.Name} accepted your trial application! Check your inbox to confirm the scrimmage."
            };
        }

        SetTrialCooldown(clubId, nowAbs + TrialEvaluator.ReapplyCooldownWeeks);
        AddManagerNote(
            $"Trial application declined: {club.Name}",
            $"{club.Name} (tier {club.Tier}) declined your trial request for now. You can re-apply in {TrialEvaluator.ReapplyCooldownWeeks} weeks.");

        return new TrialApplicationResult
        {
            Accepted = false,
            ClubId = clubId,
            ClubName = club.Name,
            Summary = $"{club.Name} declined your trial application ({TrialEvaluator.ReapplyCooldownWeeks}-week cooldown)."
        };
    }

    private bool IsClubOnTrialCooldown(ClubId clubId, int nowAbs) =>
        _trialCooldownUntilAbsoluteWeek.TryGetValue(clubId.Value, out int until) && nowAbs < until;

    private int CooldownWeeksRemaining(ClubId clubId, int nowAbs) =>
        _trialCooldownUntilAbsoluteWeek.TryGetValue(clubId.Value, out int until) && nowAbs < until
            ? until - nowAbs
            : 0;

    private void SetTrialCooldown(ClubId clubId, int untilAbsoluteWeek) =>
        _trialCooldownUntilAbsoluteWeek[clubId.Value] = untilAbsoluteWeek;

    // ---------------------------------------------------------------------------------------------
    // Playable / simmable trial scrimmage lifecycle.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Prepares the scheduled free-agent trial scrimmage for live 3D play (Stage C3).
    /// </summary>
    public WorldMatchSetup PrepareHumanTrialMatchSetup(float halfDurationSeconds = DefaultTrialHalfDurationSeconds)
    {
        if (!_pendingTrialClubId.IsValid)
        {
            throw new InvalidOperationException("No trial match is currently scheduled.");
        }
        if (_liveContext is not null || _liveTrialSetup is not null)
        {
            throw new InvalidOperationException("A live match is already prepared; commit or discard it first.");
        }

        _liveTrialSetup = WorldMatchBridge.PrepareTrialMatch(
            _world, _pendingTrialClubId, _humanPlayerId, halfDurationSeconds);
        return _liveTrialSetup;
    }

    /// <summary>Quick-sims the scheduled trial scrimmage and commits its verdict (Stage C3).</summary>
    public TrialVerdict ResolveTrialMatchViaQuickSim(float halfDurationSeconds = DefaultTrialHalfDurationSeconds) =>
        SimulateHumanTrialMatch(halfDurationSeconds);

    /// <summary>Runs the scheduled trial scrimmage headlessly through the real match engine and evaluates it.</summary>
    public TrialVerdict SimulateHumanTrialMatch(float halfDurationSeconds = DefaultTrialHalfDurationSeconds)
    {
        WorldMatchSetup setup = PrepareHumanTrialMatchSetup(halfDurationSeconds);
        LiveMatchReport report = WorldMatchBridge.SimulateHeadless(_world, setup);
        return CommitHumanTrialMatchResult(report);
    }

    /// <summary>Reads a finished live trial engine and commits the trial verdict (Stage C3).</summary>
    public TrialVerdict CommitHumanTrialMatchEngine(MatchSimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (_liveTrialSetup is null)
        {
            throw new InvalidOperationException("No live trial match is prepared.");
        }

        LiveMatchReport report = WorldMatchBridge.BuildLiveMatchReport(_world, _liveTrialSetup, engine);
        return CommitHumanTrialMatchResult(report);
    }

    /// <summary>
    /// Commits a completed trial scrimmage report without touching competitive league/cup stats (Stage C3).
    /// High ratings generate a contract offer; low ratings send a coach report and set a 4-week cooldown.
    /// </summary>
    public TrialVerdict CommitHumanTrialMatchResult(LiveMatchReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!_pendingTrialClubId.IsValid)
        {
            throw new InvalidOperationException("No trial match is currently scheduled.");
        }

        ClubId clubId = _pendingTrialClubId;
        WorldClub club = _world.Clubs[clubId];

        PlayerMatchLine? humanLine = FindHumanLine(report.HomePlayers) ?? FindHumanLine(report.AwayPlayers);
        TrialVerdict verdict = TrialEvaluator.Evaluate(
            HumanPlayer, club, humanLine, report.HomeGoals, report.AwayGoals);

        if (verdict.VisibilityGain > 0f)
        {
            HumanPlayer.Visibility01 = Math.Clamp(HumanPlayer.Visibility01 + verdict.VisibilityGain, 0f, 1f);
        }

        _pendingTrialClubId = ClubId.None;
        _pendingTrialWeeklyWage = 0L;
        _liveTrialSetup = null;

        if (verdict.OfferEarned)
        {
            int expiresWeek = Math.Min(WorldCalendar.WeeksPerSeason, _world.Week + OfferLifetimeWeeks);
            int messageId = _nextMessageId++;
            ContractNegotiationState negotiation = CreateNegotiationForOffer(
                club,
                new NegotiationContext(
                    IsRenewal: false,
                    IsFreeAgent: true,
                    SuggestedWage: verdict.OfferedWage,
                    SuggestedSeasons: verdict.OfferedSeasons,
                    TrialRating: verdict.Rating),
                messageId);
            var offer = new TransferOfferMessage(
                messageId,
                _world.Season,
                _world.Week,
                $"Contract offer after trial: {club.Name}",
                verdict.Explanation,
                ClubId.None,
                club.Id,
                0L,
                negotiation.CurrentClubWage,
                TransferKind.Free,
                _world.Season,
                expiresWeek,
                negotiation.CurrentClubSeasons,
                negotiation.CurrentClubRole,
                negotiation);
            _inbox.Add(offer);
        }
        else
        {
            SetTrialCooldown(club.Id, CurrentAbsoluteWeek() + TrialEvaluator.ReapplyCooldownWeeks);
            var feedback = new CoachReportMessage(
                _nextMessageId++,
                _world.Season,
                _world.Week,
                $"Trial report: {club.Name}",
                verdict.Explanation,
                "Trial unsuccessful",
                verdict.FeedbackSentences);
            _inbox.Add(feedback);
        }

        return verdict;
    }

    private PlayerMatchLine? FindHumanLine(IReadOnlyList<PlayerMatchLine> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].PlayerId == _humanPlayerId) return lines[i];
        }
        return null;
    }

    // ---------------------------------------------------------------------------------------------
    // Persistence helpers for Stage C3 fields.
    // ---------------------------------------------------------------------------------------------

    private void CaptureTrialsAndMobilityToSave(CareerSaveData data)
    {
        data.IsLoanListed = _isLoanListed;
        data.IsTransferListed = _isTransferListed;
        data.LastLoanRequestSeason = _lastLoanRequestSeason;
        data.LastLoanRequestHalf = _lastLoanRequestHalf;
        data.LastTransferRequestSeason = _lastTransferRequestSeason;
        data.LastTransferRequestHalf = _lastTransferRequestHalf;
        data.PendingTrialClubId = _pendingTrialClubId.Value;
        data.PendingTrialWeeklyWage = _pendingTrialWeeklyWage;
        data.LastFreeAgentDiscoverySeason = _lastFreeAgentDiscoverySeason;
        data.LastFreeAgentDiscoveryWeek = _lastFreeAgentDiscoveryWeek;

        if (_trialCooldownUntilAbsoluteWeek.Count > 0)
        {
            var keys = new List<int>(_trialCooldownUntilAbsoluteWeek.Keys);
            keys.Sort();
            for (int i = 0; i < keys.Count; i++)
            {
                int key = keys[i];
                data.TrialCooldowns.Add(new TrialCooldownSave
                {
                    ClubId = key,
                    UntilAbsoluteWeek = _trialCooldownUntilAbsoluteWeek[key]
                });
            }
        }
    }

    private void RestoreTrialsAndMobilityFromSave(CareerSaveData data)
    {
        _isLoanListed = data.IsLoanListed;
        _isTransferListed = data.IsTransferListed;
        _lastLoanRequestSeason = data.LastLoanRequestSeason;
        _lastLoanRequestHalf = data.LastLoanRequestHalf;
        _lastTransferRequestSeason = data.LastTransferRequestSeason;
        _lastTransferRequestHalf = data.LastTransferRequestHalf;
        _pendingTrialClubId = new ClubId(data.PendingTrialClubId);
        _pendingTrialWeeklyWage = data.PendingTrialWeeklyWage;
        _lastFreeAgentDiscoverySeason = data.LastFreeAgentDiscoverySeason;
        _lastFreeAgentDiscoveryWeek = data.LastFreeAgentDiscoveryWeek;

        _trialCooldownUntilAbsoluteWeek.Clear();
        if (data.TrialCooldowns is not null)
        {
            for (int i = 0; i < data.TrialCooldowns.Count; i++)
            {
                TrialCooldownSave entry = data.TrialCooldowns[i];
                if (entry.ClubId > 0)
                {
                    _trialCooldownUntilAbsoluteWeek[entry.ClubId] = entry.UntilAbsoluteWeek;
                }
            }
        }
    }
}
