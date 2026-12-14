using System;
using System.Collections.Generic;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.World.Career;

/// <summary>
/// Result of submitting one counter-offer round on <see cref="CareerSession.SubmitCounterOffer"/>.
/// </summary>
public sealed class NegotiationStepResult
{
    /// <summary>Updated negotiation lifecycle status.</summary>
    public NegotiationStatus Status { get; init; }

    /// <summary>True when the club accepted and the contract was immediately signed.</summary>
    public bool DealSigned { get; init; }

    /// <summary>Signed patience delta applied during this round.</summary>
    public int PatienceDelta { get; init; }

    /// <summary>Actionable club reply for the UI.</summary>
    public string ClubReply { get; init; } = string.Empty;

    /// <summary>Updated negotiation state.</summary>
    public ContractNegotiationState State { get; init; } = new();
}

public sealed partial class CareerSession
{
    /// <summary>First week of the season in which clubs open final-year (Bosman) renewal talks.</summary>
    public const int BosmanRenewalFirstWeek = 22;

    /// <summary>Last week of the season in which clubs open final-year (Bosman) renewal talks.</summary>
    public const int BosmanRenewalLastWeek = 45;

    /// <summary>Consecutive fit benchings before a KeyPlayer unlocks immediate mobility leverage.</summary>
    private const int KeyPlayerBenchLeverageThreshold = 3;

    /// <summary>Consecutive fit benchings before a FirstTeam player unlocks immediate mobility leverage.</summary>
    private const int FirstTeamBenchLeverageThreshold = 5;

    /// <summary>Match rating threshold below which a paid KeyPlayer loses extra ManagerTrust.</summary>
    private const float KeyPlayerLowRatingThreshold = 6.2f;

    /// <summary>Extra ManagerTrust penalty applied when a paid KeyPlayer underperforms.</summary>
    private const float KeyPlayerExtraTrustPenalty = 0.025f;

    private long _lifetimeEarnings;
    private int _consecutiveBenchedWhileFit;
    private int _negotiationCollapsedWindowKey;
    private readonly List<ClubId> _negotiationCollapsedClubs = new();
    private bool _humanAppearedThisWeek;

    /// <summary>Total career wages earned across all weeks while contracted (Stage C4).</summary>
    public long LifetimeEarnings => _lifetimeEarnings;

    /// <summary>Consecutive club matchdays where the fit human player was benched/unused (Stage C4).</summary>
    public int ConsecutiveBenchedWhileFit => _consecutiveBenchedWhileFit;

    /// <summary>
    /// True when <paramref name="clubId"/> had contract talks collapse in the current transfer window
    /// and will not re-bid until the next window opens.
    /// </summary>
    public bool IsClubNegotiationBlocked(ClubId clubId)
    {
        if (!clubId.IsValid) return false;
        SyncNegotiationWindowKey();
        for (int i = 0; i < _negotiationCollapsedClubs.Count; i++)
        {
            if (_negotiationCollapsedClubs[i] == clubId) return true;
        }
        return false;
    }

    /// <summary>
    /// Enters or resumes interactive contract negotiations for a <see cref="TransferOfferMessage"/> or
    /// <see cref="ContractRenewalMessage"/>. Lazily initializes the negotiation state if an older save
    /// or direct offer has not yet attached one.
    /// </summary>
    public ContractNegotiationState BeginNegotiation(int messageId)
    {
        CareerInboxMessage message = _inbox.Get(messageId)
            ?? throw new KeyNotFoundException($"No inbox message with id {messageId}.");
        message.MarkRead();

        switch (message)
        {
            case TransferOfferMessage transfer:
            {
                if (transfer.Negotiation is null)
                {
                    WorldClub club = _world.Clubs[transfer.ToClubId];
                    var context = new NegotiationContext(
                        IsRenewal: false,
                        IsFreeAgent: !transfer.FromClubId.IsValid,
                        SuggestedWage: transfer.WeeklyWage,
                        SuggestedSeasons: transfer.Seasons);
                    transfer.Negotiation = CreateNegotiationForOffer(club, context, transfer.Id);
                    transfer.SyncTermsFromNegotiation();
                }
                return transfer.Negotiation;
            }

            case ContractRenewalMessage renewal:
            {
                if (renewal.Negotiation is null)
                {
                    WorldClub club = _world.Clubs[renewal.ClubId];
                    var context = new NegotiationContext(
                        IsRenewal: true,
                        IsFreeAgent: false,
                        SuggestedWage: renewal.WeeklyWage,
                        SuggestedSeasons: renewal.Seasons);
                    renewal.Negotiation = CreateNegotiationForOffer(club, context, renewal.Id);
                    renewal.SyncTermsFromNegotiation();
                }
                return renewal.Negotiation;
            }

            default:
                throw new InvalidOperationException(
                    $"Message #{messageId} ({message.Kind}) does not support contract negotiations.");
        }
    }

    /// <summary>
    /// Pure zero-RNG live preview of how the club will react to the player's prospective counter-offer.
    /// </summary>
    public ProposalPreview PreviewCounterOffer(int messageId, long wage, int seasons, SquadRolePromise role)
    {
        ContractNegotiationState state = BeginNegotiation(messageId);
        return ContractNegotiationEngine.EvaluateProposalPreview(state, wage, seasons, role);
    }

    /// <summary>
    /// Submits one counter-offer round for a <see cref="TransferOfferMessage"/> or
    /// <see cref="ContractRenewalMessage"/>. If the club accepts, the deal is signed immediately;
    /// if talks collapse, the offer is withdrawn and the club won't re-bid this window.
    /// </summary>
    public NegotiationStepResult SubmitCounterOffer(int messageId, long wage, int seasons, SquadRolePromise role)
    {
        CareerInboxMessage message = _inbox.Get(messageId)
            ?? throw new KeyNotFoundException($"No inbox message with id {messageId}.");
        if (!message.IsAwaitingResponse(_world.Season, _world.Week))
        {
            throw new InvalidOperationException($"Offer #{messageId} is no longer open for negotiation.");
        }

        ContractNegotiationState state = BeginNegotiation(messageId);
        if (!state.IsActive)
        {
            return new NegotiationStepResult
            {
                Status = state.Status,
                DealSigned = false,
                PatienceDelta = 0,
                ClubReply = state.LastClubReply,
                State = state
            };
        }

        WorldRng rng = _world.Stream(WorldRandomStream.Negotiations)
            .Fork((ulong)_world.Season * 1_000_000UL + (ulong)messageId * 100UL + (ulong)state.Round);

        NegotiationRoundOutcome outcome = ContractNegotiationEngine.SubmitCounterOffer(
            state, wage, seasons, role, rng);

        if (message is TransferOfferMessage transfer) transfer.SyncTermsFromNegotiation();
        else if (message is ContractRenewalMessage renewal) renewal.SyncTermsFromNegotiation();

        bool signed = false;
        if (outcome.Status == NegotiationStatus.Accepted)
        {
            signed = RespondToOffer(messageId, accept: true);
        }
        else if (outcome.Status == NegotiationStatus.Collapsed)
        {
            HandleNegotiationCollapsed(message);
        }

        return new NegotiationStepResult
        {
            Status = outcome.Status,
            DealSigned = signed,
            PatienceDelta = outcome.PatienceDelta,
            ClubReply = outcome.ClubReply,
            State = state
        };
    }

    /// <summary>Accepts the terms currently on the table for the given offer or renewal message.</summary>
    public bool AcceptCurrentOfferTerms(int messageId) => RespondToOffer(messageId, accept: true);

    /// <summary>Walks away from negotiations and declines the offer.</summary>
    public bool WalkAwayFromNegotiation(int messageId) => RespondToOffer(messageId, accept: false);

    // ---------------------------------------------------------------------------------------------
    // Internal negotiation lifecycle, Bosman renewals, earnings & role consequences.
    // ---------------------------------------------------------------------------------------------

    private ContractNegotiationState CreateNegotiationForOffer(
        WorldClub club,
        NegotiationContext context,
        int messageId)
    {
        WorldRng rng = _world.Stream(WorldRandomStream.Negotiations)
            .Fork((ulong)_world.Season * 1_000_000UL + (ulong)messageId * 100UL);
        return ContractNegotiationEngine.CreateInitialState(_world, HumanPlayer, club, context, rng);
    }

    private void HandleNegotiationCollapsed(CareerInboxMessage message)
    {
        ClubId clubId = message switch
        {
            TransferOfferMessage transfer => transfer.ToClubId,
            ContractRenewalMessage renewal => renewal.ClubId,
            _ => ClubId.None
        };

        message.MarkResolved();
        if (clubId.IsValid)
        {
            RecordCollapsedNegotiationClub(clubId);
        }

        string clubName = clubId.IsValid ? ClubName(clubId) : "the club";
        AddManagerNote(
            "Negotiations collapsed",
            $"Contract talks with {clubName} broke down and they withdrew their offer for this window.");
    }

    private int CurrentNegotiationWindowKey()
    {
        int windowBucket = _world.Week < WorldCalendar.WinterBreakFirstWeek ? 1 : 2;
        return _world.Season * 10 + windowBucket;
    }

    private void SyncNegotiationWindowKey()
    {
        int key = CurrentNegotiationWindowKey();
        if (_negotiationCollapsedWindowKey != key)
        {
            _negotiationCollapsedWindowKey = key;
            _negotiationCollapsedClubs.Clear();
        }
    }

    private void RecordCollapsedNegotiationClub(ClubId clubId)
    {
        SyncNegotiationWindowKey();
        for (int i = 0; i < _negotiationCollapsedClubs.Count; i++)
        {
            if (_negotiationCollapsedClubs[i] == clubId) return;
        }
        _negotiationCollapsedClubs.Add(clubId);
    }

    /// <summary>Accrues one week of contracted salary into <see cref="LifetimeEarnings"/>.</summary>
    private void AccrueWeeklyWage()
    {
        if (!HumanPlayer.ClubId.IsValid || HumanPlayer.IsRetired) return;
        long wage = HumanPlayer.Contract.WeeklyWage;
        if (wage > 0L)
        {
            _lifetimeEarnings += wage;
        }
    }

    /// <summary>
    /// Opens a final-year (Bosman) contract renewal negotiation during Weeks 22..45 of the player's
    /// expiring contract season. Declining lets the player run down the deal to become a free agent.
    /// </summary>
    private void TryCreateBosmanRenewalOffer()
    {
        if (_renewalOfferCreated) return;
        if (_world.Week < BosmanRenewalFirstWeek || _world.Week > BosmanRenewalLastWeek) return;
        if (!HumanContractExpiresThisSeason()) return;

        WorldClub? club = PermanentClub();
        if (club is null || IsClubNegotiationBlocked(club.Id)) return;

        _renewalOfferCreated = true;
        AddContractRenewalOffer();
    }

    /// <summary>
    /// Applies Stage C4 <see cref="SquadRolePromise"/> expectations after a human match appearance:
    /// a paid <see cref="SquadRolePromise.KeyPlayer"/> who underperforms (&lt; 6.2) loses extra
    /// <see cref="WorldClub.ManagerTrust"/>.
    /// </summary>
    private void EvaluateRolePromiseAfterMatch(PlayerMatchLine line)
    {
        _humanAppearedThisWeek = true;
        _consecutiveBenchedWhileFit = 0;

        WorldClub? club = HumanClub;
        if (club is null) return;

        PlayerContract contract = HumanPlayer.Contract;
        if (contract.RolePromise == SquadRolePromise.KeyPlayer &&
            contract.WeeklyWage > 0L &&
            line.Minutes >= 30)
        {
            bool lowMatch = line.Rating < KeyPlayerLowRatingThreshold;
            bool lowSeasonAvg = HumanPlayer.CurrentSeason.Appearances >= 5 &&
                                HumanPlayer.CurrentSeason.AverageRating < KeyPlayerLowRatingThreshold;
            if (lowMatch || lowSeasonAvg)
            {
                float currentTrust = club.ManagerTrustOf(_humanPlayerId);
                club.SetManagerTrust(_humanPlayerId, Math.Clamp(currentTrust - KeyPlayerExtraTrustPenalty, 0f, 1f));
            }
        }
    }

    /// <summary>
    /// Tracks consecutive fit benchings on club matchdays. When a <see cref="SquadRolePromise.KeyPlayer"/>
    /// (3+ games) or <see cref="SquadRolePromise.FirstTeam"/> (5+ games) is repeatedly left unused while fit,
    /// clears transfer/loan request cooldowns so the player gains immediate move leverage.
    /// </summary>
    private void EvaluateRolePromiseAfterWeek(bool clubHadMatch)
    {
        bool appeared = _humanAppearedThisWeek;
        _humanAppearedThisWeek = false;

        if (!clubHadMatch || !HumanPlayer.ClubId.IsValid || HumanPlayer.IsRetired) return;
        if (appeared || HumanPlayer.Injury.IsInjured)
        {
            if (appeared) _consecutiveBenchedWhileFit = 0;
            return;
        }

        _consecutiveBenchedWhileFit++;

        SquadRolePromise role = HumanPlayer.Contract.RolePromise;
        int threshold = role switch
        {
            SquadRolePromise.KeyPlayer => KeyPlayerBenchLeverageThreshold,
            SquadRolePromise.FirstTeam => FirstTeamBenchLeverageThreshold,
            _ => int.MaxValue
        };

        if (_consecutiveBenchedWhileFit == threshold)
        {
            // Broken playing-time promise: waive mobility cooldowns so the player can push for a move immediately.
            _lastTransferRequestSeason = -1;
            _lastTransferRequestHalf = -1;
            _lastLoanRequestSeason = -1;
            _lastLoanRequestHalf = -1;

            WorldClub? club = HumanClub;
            if (club is not null)
            {
                AddManagerNote(
                    "Squad role promise under strain",
                    $"You were promised a {ContractNegotiationState.RoleLabel(role)} role at {club.Name}, " +
                    $"but have been left out for {_consecutiveBenchedWhileFit} straight matches while fit. " +
                    "You now have leverage to request a transfer or loan immediately.");
            }
        }
    }

    private void ResetNegotiationsOnClubChange()
    {
        _consecutiveBenchedWhileFit = 0;
        _humanAppearedThisWeek = false;
    }

    // ---------------------------------------------------------------------------------------------
    // Save / load helpers.
    // ---------------------------------------------------------------------------------------------

    private void CaptureNegotiationsToSave(CareerSaveData data)
    {
        SyncNegotiationWindowKey();
        data.LifetimeEarnings = _lifetimeEarnings;
        data.ConsecutiveBenchedWhileFit = _consecutiveBenchedWhileFit;
        data.NegotiationCollapsedWindowKey = _negotiationCollapsedWindowKey;
        data.NegotiationCollapsedClubIds.Clear();
        for (int i = 0; i < _negotiationCollapsedClubs.Count; i++)
        {
            data.NegotiationCollapsedClubIds.Add(_negotiationCollapsedClubs[i].Value);
        }
    }

    private void RestoreNegotiationsFromSave(CareerSaveData data)
    {
        _lifetimeEarnings = Math.Max(0L, data.LifetimeEarnings);
        _consecutiveBenchedWhileFit = Math.Max(0, data.ConsecutiveBenchedWhileFit);
        _negotiationCollapsedWindowKey = data.NegotiationCollapsedWindowKey;
        _negotiationCollapsedClubs.Clear();
        if (data.NegotiationCollapsedClubIds is not null)
        {
            for (int i = 0; i < data.NegotiationCollapsedClubIds.Count; i++)
            {
                int id = data.NegotiationCollapsedClubIds[i];
                if (id > 0) _negotiationCollapsedClubs.Add(new ClubId(id));
            }
        }
    }

    private static ContractNegotiationSave? ToNegotiationSave(ContractNegotiationState? state)
    {
        if (state is null) return null;
        return new ContractNegotiationSave
        {
            InitialWage = state.InitialWage,
            CurrentClubWage = state.CurrentClubWage,
            MaxClubWage = state.MaxClubWage,
            WageStep = state.WageStep,
            CurrentClubSeasons = state.CurrentClubSeasons,
            MinAcceptableSeasons = state.MinAcceptableSeasons,
            MaxAcceptableSeasons = state.MaxAcceptableSeasons,
            PreferredMinSeasons = state.PreferredMinSeasons,
            PreferredMaxSeasons = state.PreferredMaxSeasons,
            CurrentClubRole = (int)state.CurrentClubRole,
            MaxAcceptableRole = (int)state.MaxAcceptableRole,
            Patience = state.Patience,
            Round = state.Round,
            Status = (int)state.Status,
            ClubPriorityTag = state.ClubPriorityTag,
            LastClubReply = state.LastClubReply,
            IsAmateur = state.IsAmateur
        };
    }

    private static ContractNegotiationState? FromNegotiationSave(ContractNegotiationSave? save)
    {
        if (save is null) return null;
        return new ContractNegotiationState
        {
            InitialWage = Math.Max(0L, save.InitialWage),
            CurrentClubWage = Math.Max(0L, save.CurrentClubWage),
            MaxClubWage = Math.Max(0L, save.MaxClubWage),
            WageStep = Math.Max(0L, save.WageStep),
            CurrentClubSeasons = Math.Clamp(save.CurrentClubSeasons, 1, ContractNegotiationEngine.AbsoluteMaxSeasons),
            MinAcceptableSeasons = Math.Clamp(save.MinAcceptableSeasons, 1, ContractNegotiationEngine.AbsoluteMaxSeasons),
            MaxAcceptableSeasons = Math.Clamp(save.MaxAcceptableSeasons, 1, ContractNegotiationEngine.AbsoluteMaxSeasons),
            PreferredMinSeasons = Math.Clamp(save.PreferredMinSeasons, 1, ContractNegotiationEngine.AbsoluteMaxSeasons),
            PreferredMaxSeasons = Math.Clamp(save.PreferredMaxSeasons, 1, ContractNegotiationEngine.AbsoluteMaxSeasons),
            CurrentClubRole = Enum.IsDefined((SquadRolePromise)save.CurrentClubRole)
                ? (SquadRolePromise)save.CurrentClubRole
                : SquadRolePromise.Rotation,
            MaxAcceptableRole = Enum.IsDefined((SquadRolePromise)save.MaxAcceptableRole)
                ? (SquadRolePromise)save.MaxAcceptableRole
                : SquadRolePromise.Rotation,
            Patience = Math.Clamp(save.Patience, 0, 100),
            Round = Math.Clamp(save.Round, 1, ContractNegotiationState.MaxRounds),
            Status = Enum.IsDefined((NegotiationStatus)save.Status)
                ? (NegotiationStatus)save.Status
                : NegotiationStatus.Open,
            ClubPriorityTag = save.ClubPriorityTag ?? string.Empty,
            LastClubReply = save.LastClubReply ?? string.Empty,
            IsAmateur = save.IsAmateur ?? (save.MaxClubWage <= 0L)
        };
    }
}
