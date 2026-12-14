using System;
using System.IO;
using System.Linq;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Career;

/// <summary>
/// Stage C4 interactive contract negotiation tests: immediate acceptance, multi-round compromise,
/// two-way wage/length/role trade-offs, budget-cap collapse, Tier 6 amateur negotiations,
/// Bosman renewals, lifetime earnings, mid-negotiation save/load round-trip, and determinism.
/// </summary>
public sealed class ContractNegotiationTests
{
    private const ulong TestSeed = 20261214UL;

    [Fact]
    public void ImmediateAcceptance_WhenTermsWithinComfortZone()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            seed: TestSeed,
            age: 22,
            backstory: BackstoryKind.EliteAcademy);

        WorldClub club = session.HumanClub!;
        WorldRng rng = session.World.Stream(WorldRandomStream.Negotiations).Fork(101UL);
        ContractNegotiationState state = ContractNegotiationEngine.CreateInitialState(
            session.World,
            session.HumanPlayer,
            club,
            new NegotiationContext(IsRenewal: true),
            rng);

        Assert.Equal(NegotiationStatus.Open, state.Status);
        Assert.InRange(state.Patience, 65, 85);
        Assert.True(state.CurrentClubWage > 0L);

        // Preview predicts immediate acceptance when matching club's current comfort zone.
        ProposalPreview preview = ContractNegotiationEngine.EvaluateProposalPreview(
            state, state.CurrentClubWage, state.CurrentClubSeasons, state.CurrentClubRole);
        Assert.Equal(ProposalTone.LikelyAccepted, preview.Tone);

        NegotiationRoundOutcome outcome = ContractNegotiationEngine.SubmitCounterOffer(
            state, state.CurrentClubWage, state.CurrentClubSeasons, state.CurrentClubRole, rng);

        Assert.Equal(NegotiationStatus.Accepted, outcome.Status);
        Assert.Equal(NegotiationStatus.Accepted, state.Status);
    }

    [Fact]
    public void MultiRoundCompromise_StepsHalfwayAndReachesFinalOffer()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            seed: TestSeed + 1,
            age: 22,
            backstory: BackstoryKind.EliteAcademy);

        WorldClub club = session.HumanClub!;
        // Ensure generous wage headroom so MaxClubWage > CurrentClubWage.
        club.Finances.WeeklyWageBudget = club.Finances.WeeklyWageBill + 500_000L;

        WorldRng rng = session.World.Stream(WorldRandomStream.Negotiations).Fork(202UL);
        ContractNegotiationState state = ContractNegotiationEngine.CreateInitialState(
            session.World,
            session.HumanPlayer,
            club,
            new NegotiationContext(IsRenewal: false, SuggestedWage: 20_000L),
            rng);

        Assert.True(state.MaxClubWage > state.CurrentClubWage, "Club should have stretch room above opening wage.");
        long openingWage = state.CurrentClubWage;
        int openingPatience = state.Patience;

        // Round 1: push for MaxClubWage (stretch ask — club should counter partway and reduce patience).
        long askWage = state.MaxClubWage;
        NegotiationRoundOutcome r1 = ContractNegotiationEngine.SubmitCounterOffer(
            state, askWage, state.CurrentClubSeasons, state.CurrentClubRole, rng);

        Assert.True(r1.Status is NegotiationStatus.Open or NegotiationStatus.FinalOffer);
        Assert.True(state.CurrentClubWage > openingWage, "Club should step wage upward on counter.");
        Assert.True(state.CurrentClubWage <= state.MaxClubWage);
        Assert.True(state.Patience < openingPatience);
        Assert.Equal(2, state.Round);

        // Round 2: push again slightly above current offer -> should advance to Round 3 (FinalOffer).
        if (state.Status == NegotiationStatus.Open)
        {
            long secondAsk = Math.Min(state.MaxClubWage + state.WageStep, (long)(state.MaxClubWage * 1.15));
            NegotiationRoundOutcome r2 = ContractNegotiationEngine.SubmitCounterOffer(
                state, secondAsk, state.CurrentClubSeasons, state.CurrentClubRole, rng);
            Assert.Equal(NegotiationStatus.FinalOffer, r2.Status);
        }

        // Accepting the club's FinalOffer closes the deal cleanly.
        NegotiationRoundOutcome finalAccept = ContractNegotiationEngine.SubmitCounterOffer(
            state, state.CurrentClubWage, state.CurrentClubSeasons, state.CurrentClubRole, rng);
        Assert.Equal(NegotiationStatus.Accepted, finalAccept.Status);
    }

    [Fact]
    public void TradeOffs_WageDiscountAndLongerDeal_UnlockRoleAndPreservePatience()
    {
        // Construct a clean deterministic state where CurrentClubRole < MaxAcceptableRole.
        var stateWithDiscount = new ContractNegotiationState
        {
            InitialWage = 10_000L,
            CurrentClubWage = 10_000L,
            MaxClubWage = 12_000L,
            WageStep = 500L,
            CurrentClubSeasons = 2,
            MinAcceptableSeasons = 2,
            MaxAcceptableSeasons = 5,
            PreferredMinSeasons = 3,
            PreferredMaxSeasons = 4,
            CurrentClubRole = SquadRolePromise.Rotation,
            MaxAcceptableRole = SquadRolePromise.FirstTeam,
            Patience = 75,
            Round = 1,
            Status = NegotiationStatus.Open
        };

        var stateNoDiscount = new ContractNegotiationState
        {
            InitialWage = 10_000L,
            CurrentClubWage = 10_000L,
            MaxClubWage = 12_000L,
            WageStep = 500L,
            CurrentClubSeasons = 2,
            MinAcceptableSeasons = 2,
            MaxAcceptableSeasons = 5,
            PreferredMinSeasons = 3,
            PreferredMaxSeasons = 4,
            CurrentClubRole = SquadRolePromise.Rotation,
            MaxAcceptableRole = SquadRolePromise.FirstTeam,
            Patience = 75,
            Round = 1,
            Status = NegotiationStatus.Open
        };

        // Player A offers a 15% wage discount + longer 4-year deal in exchange for FirstTeam role.
        NegotiationRoundOutcome withTradeOff = ContractNegotiationEngine.SubmitCounterOffer(
            stateWithDiscount,
            proposedWage: 8_500L,
            proposedSeasons: 4,
            proposedRole: SquadRolePromise.FirstTeam,
            new WorldRng(777UL));

        // Player B demands a 15% wage raise + same short 2-year deal + FirstTeam role.
        NegotiationRoundOutcome withoutTradeOff = ContractNegotiationEngine.SubmitCounterOffer(
            stateNoDiscount,
            proposedWage: 11_500L,
            proposedSeasons: 2,
            proposedRole: SquadRolePromise.FirstTeam,
            new WorldRng(777UL));

        // With the wage/length trade-off, the club either accepts FirstTeam outright or grants it with much higher patience.
        Assert.Equal(SquadRolePromise.FirstTeam, stateWithDiscount.CurrentClubRole);
        Assert.True(
            withTradeOff.Status == NegotiationStatus.Accepted ||
            stateWithDiscount.Patience > stateNoDiscount.Patience,
            "Offering a wage discount & longer term should grant role leverage and protect patience.");
    }

    [Fact]
    public void BudgetCapCollapse_GrosslyOverBudget_WithdrawsOfferAndBlocksWindowRebid()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            seed: TestSeed + 2,
            age: 19,
            backstory: BackstoryKind.RegionalAcademy);

        // Put the human in his final contract season and advance until the Bosman renewal arrives.
        session.HumanPlayer.Contract.EndSeason = session.Season;
        CareerAdvanceResult ev = CareerTestHarness.AdvanceUntil(
            session,
            r => r.Kind == CareerEventKind.InboxAction && r.Message is ContractRenewalMessage,
            CareerTestHarness.ResponsePolicy.StayPut);

        var renewal = Assert.IsType<ContractRenewalMessage>(ev.Message);
        ContractNegotiationState state = session.BeginNegotiation(renewal.Id);
        Assert.True(state.MaxClubWage > 0L);

        // Ask > 1.35x MaxClubWage -> preview warns RiskyCollapse and submission collapses immediately.
        long absurdWage = (long)Math.Ceiling(state.MaxClubWage * 1.60) + 1_000L;
        ProposalPreview preview = session.PreviewCounterOffer(renewal.Id, absurdWage, state.CurrentClubSeasons, state.CurrentClubRole);
        Assert.Equal(ProposalTone.RiskyCollapse, preview.Tone);

        NegotiationStepResult result = session.SubmitCounterOffer(
            renewal.Id, absurdWage, state.CurrentClubSeasons, state.CurrentClubRole);

        Assert.Equal(NegotiationStatus.Collapsed, result.Status);
        Assert.False(result.DealSigned);
        Assert.Equal(0, result.State.Patience);
        Assert.True(renewal.IsResolved);
        Assert.True(session.IsClubNegotiationBlocked(renewal.ClubId));
    }

    [Fact]
    public void Tier6AmateurClub_NegotiatesLengthAndRoleAtZeroWage()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            seed: TestSeed + 3,
            age: 20,
            backstory: BackstoryKind.LocalClubYouth);

        WorldClub tier6Club = session.World.Clubs.All.First(c => c.Tier == 6);
        WorldRng rng = session.World.Stream(WorldRandomStream.Negotiations).Fork(303UL);

        ContractNegotiationState state = ContractNegotiationEngine.CreateInitialState(
            session.World,
            session.HumanPlayer,
            tier6Club,
            new NegotiationContext(IsFreeAgent: true),
            rng);

        Assert.True(state.IsAmateur);
        Assert.Equal(0L, state.InitialWage);
        Assert.Equal(0L, state.CurrentClubWage);
        Assert.Equal(0L, state.MaxClubWage);
        Assert.Equal("Amateur Terms", state.ClubPriorityTag);

        // Even if someone passes a positive wage to an amateur club, wage stays clamped at 0 and length/role negotiate cleanly.
        int desiredSeasons = Math.Clamp(state.PreferredMaxSeasons, state.MinAcceptableSeasons, state.MaxAcceptableSeasons);
        NegotiationRoundOutcome outcome = ContractNegotiationEngine.SubmitCounterOffer(
            state,
            proposedWage: 500L,
            proposedSeasons: desiredSeasons,
            proposedRole: state.CurrentClubRole,
            rng);

        Assert.Equal(NegotiationStatus.Accepted, outcome.Status);
        Assert.Equal(0L, state.CurrentClubWage);
        Assert.Equal(desiredSeasons, state.CurrentClubSeasons);
    }

    [Fact]
    public void BosmanRenewal_OpensInWindowAndDeclineLeadsToFreeAgency()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            seed: TestSeed + 4,
            age: 18,
            backstory: BackstoryKind.LocalClubYouth); // starts on a 1-season contract

        ClubId originalClubId = session.HumanPlayer.ClubId;
        Assert.True(originalClubId.IsValid);
        Assert.Equal(session.Season, session.HumanPlayer.Contract.EndSeason);

        // Advance until the Bosman renewal arrives during Weeks 22..45.
        CareerAdvanceResult renewalEv = CareerTestHarness.AdvanceUntil(
            session,
            r => r.Kind == CareerEventKind.InboxAction && r.Message is ContractRenewalMessage,
            CareerTestHarness.ResponsePolicy.StayPut);

        var renewal = Assert.IsType<ContractRenewalMessage>(renewalEv.Message);
        Assert.InRange(session.Date.Week, CareerSession.BosmanRenewalFirstWeek, CareerSession.BosmanRenewalLastWeek);

        // Decline / walk away so the player runs down his deal into free agency.
        Assert.True(session.WalkAwayFromNegotiation(renewal.Id));

        // Advance through season rollover: the player should be released to free agency, not auto-renewed.
        CareerTestHarness.AdvanceUntil(
            session,
            r => r.Kind == CareerEventKind.SeasonRolledOver,
            CareerTestHarness.ResponsePolicy.StayPut);

        Assert.Equal(ClubId.None, session.HumanPlayer.ClubId);
    }

    [Fact]
    public void LifetimeEarnings_AccruesWeeklyWhileContracted()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            seed: TestSeed + 5,
            age: 19,
            backstory: BackstoryKind.EliteAcademy);

        long weeklyWage = session.HumanPlayer.Contract.WeeklyWage;
        Assert.True(weeklyWage > 0L);
        Assert.Equal(0L, session.LifetimeEarnings);

        int startWeek = session.Date.Week;
        CareerTestHarness.AdvanceUntil(
            session,
            _ => session.Date.Week >= startWeek + 5,
            CareerTestHarness.ResponsePolicy.StayPut);

        int weeksElapsed = session.Date.Week - startWeek;
        Assert.Equal(weeklyWage * weeksElapsed, session.LifetimeEarnings);
    }

    [Fact]
    public void MidNegotiation_SaveLoadRoundTrip_PreservesExactStateAndDeterminism()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "geminiball-c4-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            CareerSession session = CareerTestHarness.CreateCareer(
                seed: TestSeed + 6,
                age: 20,
                backstory: BackstoryKind.RegionalAcademy);

            session.HumanPlayer.Contract.EndSeason = session.Season;
            session.HumanClub!.Finances.WeeklyWageBudget = session.HumanClub.Finances.WeeklyWageBill + 250_000L;

            CareerAdvanceResult ev = CareerTestHarness.AdvanceUntil(
                session,
                r => r.Kind == CareerEventKind.InboxAction && r.Message is ContractRenewalMessage,
                CareerTestHarness.ResponsePolicy.StayPut);

            var renewal = Assert.IsType<ContractRenewalMessage>(ev.Message);
            ContractNegotiationState before = session.BeginNegotiation(renewal.Id);

            // Submit Round 1 counter-offer to mutate negotiation state mid-flight.
            long counterWage = before.MaxClubWage;
            NegotiationStepResult r1 = session.SubmitCounterOffer(
                renewal.Id, counterWage, before.CurrentClubSeasons, before.CurrentClubRole);

            Assert.True(r1.Status is NegotiationStatus.Open or NegotiationStatus.FinalOffer);
            long savedWage = r1.State.CurrentClubWage;
            int savedPatience = r1.State.Patience;
            int savedRound = r1.State.Round;
            string savedReply = r1.State.LastClubReply;
            long savedEarnings = session.LifetimeEarnings;

            // Save and reload via SaveManager.
            string savePath = Path.Combine(tempDir, "c4-mid-neg.json");
            SaveManager.Save(session, savePath);
            CareerSession reloaded = SaveManager.Load(savePath);

            Assert.Equal(savedEarnings, reloaded.LifetimeEarnings);
            var reloadedRenewal = Assert.IsType<ContractRenewalMessage>(reloaded.Inbox.Get(renewal.Id));
            Assert.NotNull(reloadedRenewal.Negotiation);
            Assert.Equal(savedWage, reloadedRenewal.Negotiation!.CurrentClubWage);
            Assert.Equal(savedPatience, reloadedRenewal.Negotiation.Patience);
            Assert.Equal(savedRound, reloadedRenewal.Negotiation.Round);
            Assert.Equal(savedReply, reloadedRenewal.Negotiation.LastClubReply);
            Assert.Equal(r1.Status, reloadedRenewal.Negotiation.Status);

            // Accept on both original and reloaded sessions -> identical signed contract.
            Assert.True(session.AcceptCurrentOfferTerms(renewal.Id));
            Assert.True(reloaded.AcceptCurrentOfferTerms(renewal.Id));
            Assert.Equal(session.HumanPlayer.Contract.WeeklyWage, reloaded.HumanPlayer.Contract.WeeklyWage);
            Assert.Equal(session.HumanPlayer.Contract.EndSeason, reloaded.HumanPlayer.Contract.EndSeason);
            Assert.Equal(session.HumanPlayer.Contract.RolePromise, reloaded.HumanPlayer.Contract.RolePromise);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EngineDeterminism_SameSeedAndChoices_IdenticalOutcome()
    {
        CareerSession a = CareerTestHarness.CreateCareer(seed: TestSeed + 7, age: 21, backstory: BackstoryKind.EliteAcademy);
        CareerSession b = CareerTestHarness.CreateCareer(seed: TestSeed + 7, age: 21, backstory: BackstoryKind.EliteAcademy);

        ContractNegotiationState stateA = ContractNegotiationEngine.CreateInitialState(
            a.World, a.HumanPlayer, a.HumanClub!, new NegotiationContext(IsRenewal: true), new WorldRng(999UL));
        ContractNegotiationState stateB = ContractNegotiationEngine.CreateInitialState(
            b.World, b.HumanPlayer, b.HumanClub!, new NegotiationContext(IsRenewal: true), new WorldRng(999UL));

        Assert.Equal(stateA.CurrentClubWage, stateB.CurrentClubWage);
        Assert.Equal(stateA.MaxClubWage, stateB.MaxClubWage);
        Assert.Equal(stateA.Patience, stateB.Patience);
        Assert.Equal(stateA.CurrentClubRole, stateB.CurrentClubRole);
        Assert.Equal(stateA.ClubPriorityTag, stateB.ClubPriorityTag);

        long ask = stateA.CurrentClubWage + stateA.WageStep * 2;
        NegotiationRoundOutcome outA = ContractNegotiationEngine.SubmitCounterOffer(
            stateA, ask, stateA.CurrentClubSeasons + 1, stateA.CurrentClubRole, new WorldRng(1234UL));
        NegotiationRoundOutcome outB = ContractNegotiationEngine.SubmitCounterOffer(
            stateB, ask, stateB.CurrentClubSeasons + 1, stateB.CurrentClubRole, new WorldRng(1234UL));

        Assert.Equal(outA.Status, outB.Status);
        Assert.Equal(outA.PatienceDelta, outB.PatienceDelta);
        Assert.Equal(outA.ClubReply, outB.ClubReply);
        Assert.Equal(stateA.CurrentClubWage, stateB.CurrentClubWage);
        Assert.Equal(stateA.Patience, stateB.Patience);
    }

    [Fact]
    public void RoleCeilings_ScaleAcrossAbilityGaps_ReachAllFourRolePromises()
    {
        CareerSession session = CareerTestHarness.CreateCareer(seed: TestSeed + 19, age: 18, backstory: BackstoryKind.LocalClubYouth);
        WorldClub club = session.HumanClub!;
        WorldPlayer player = session.HumanPlayer;
        var context = new NegotiationContext(IsRenewal: false);

        void SetAllAttributes(float value)
        {
            foreach (AttributeId id in Enum.GetValues<AttributeId>())
            {
                player.Attributes.SetCeiling(id, 99f);
                player.Attributes.SetCurrent(id, value);
            }
        }

        // 1. Far weaker than starter + age 18 => YouthProspect ceiling.
        SetAllAttributes(15f);
        ContractNegotiationState youth = ContractNegotiationEngine.CreateInitialState(
            session.World, player, club, context, new WorldRng(101UL));
        Assert.Equal(SquadRolePromise.YouthProspect, youth.MaxAcceptableRole);

        // 2. Clearly stronger than starter => KeyPlayer ceiling (reachable by ability alone).
        SetAllAttributes(96f);
        ContractNegotiationState key = ContractNegotiationEngine.CreateInitialState(
            session.World, player, club, context, new WorldRng(102UL));
        Assert.Equal(SquadRolePromise.KeyPlayer, key.MaxAcceptableRole);

        // 3. Find starter score and tune player slightly below (-5 pts) and near parity (0 pts)
        //    to verify Rotation and FirstTeam ceilings are distinct and reachable.
        float starterScore = 0f;
        foreach (PlayerId id in club.Squad)
        {
            if (id == player.Id) continue;
            if (!session.World.Players.TryGet(id, out WorldPlayer? mate) || mate is null || mate.IsRetired) continue;
            float s = SquadSelector.SelectionScore(mate, player.PrimaryPosition, club);
            if (s > starterScore) starterScore = s;
        }

        // Sweep attribute levels from 20..90 to confirm both Rotation and FirstTeam ceilings occur.
        bool sawRotation = false;
        bool sawFirstTeam = false;
        for (float attr = 20f; attr <= 90f; attr += 2.5f)
        {
            SetAllAttributes(attr);
            ContractNegotiationState state = ContractNegotiationEngine.CreateInitialState(
                session.World, player, club, context, new WorldRng(103UL));
            if (state.MaxAcceptableRole == SquadRolePromise.Rotation) sawRotation = true;
            if (state.MaxAcceptableRole == SquadRolePromise.FirstTeam) sawFirstTeam = true;
        }

        Assert.True(starterScore > 0f);
        Assert.True(sawRotation, "Expected Rotation ceiling to be reachable for a player moderately below starter.");
        Assert.True(sawFirstTeam, "Expected FirstTeam ceiling to be reachable for a player near starter level.");
    }

    [Fact]
    public void FinalOfferPreview_MatchesSubmitCounterOffer_ForPreferredSeasonRange()
    {
        var state = new ContractNegotiationState
        {
            InitialWage = 1000L,
            CurrentClubWage = 1200L,
            MaxClubWage = 1200L,
            WageStep = 100L,
            CurrentClubSeasons = 2,
            MinAcceptableSeasons = 1,
            MaxAcceptableSeasons = 4,
            PreferredMinSeasons = 2,
            PreferredMaxSeasons = 3,
            CurrentClubRole = SquadRolePromise.FirstTeam,
            MaxAcceptableRole = SquadRolePromise.FirstTeam,
            Patience = 20,
            Round = 3,
            Status = NegotiationStatus.FinalOffer
        };

        // Preferred range (3 seasons != CurrentClubSeasons 2): both preview and submit must accept.
        ProposalPreview acceptedPreview = ContractNegotiationEngine.EvaluateProposalPreview(
            state, proposedWage: 1200L, proposedSeasons: 3, proposedRole: SquadRolePromise.FirstTeam);
        Assert.Equal(ProposalTone.LikelyAccepted, acceptedPreview.Tone);
        Assert.Equal("Matches Final Offer", acceptedPreview.Label);

        NegotiationRoundOutcome acceptedOutcome = ContractNegotiationEngine.SubmitCounterOffer(
            state, proposedWage: 1200L, proposedSeasons: 3, proposedRole: SquadRolePromise.FirstTeam, new WorldRng(55UL));
        Assert.Equal(NegotiationStatus.Accepted, acceptedOutcome.Status);

        // Outside preferred range (4 seasons): both preview and submit must warn/collapse.
        state.Status = NegotiationStatus.FinalOffer;
        state.Patience = 20;
        ProposalPreview collapsePreview = ContractNegotiationEngine.EvaluateProposalPreview(
            state, proposedWage: 1200L, proposedSeasons: 4, proposedRole: SquadRolePromise.FirstTeam);
        Assert.Equal(ProposalTone.RiskyCollapse, collapsePreview.Tone);

        NegotiationRoundOutcome collapseOutcome = ContractNegotiationEngine.SubmitCounterOffer(
            state, proposedWage: 1200L, proposedSeasons: 4, proposedRole: SquadRolePromise.FirstTeam, new WorldRng(56UL));
        Assert.Equal(NegotiationStatus.Collapsed, collapseOutcome.Status);
    }

    [Fact]
    public void OneYearBosmanRenewal_ExtendsIntoNextSeason_AndSurvivesRollover()
    {
        CareerSession session = CareerTestHarness.CreateCareer(seed: TestSeed + 31, age: 22, backstory: BackstoryKind.EliteAcademy);
        ClubId clubId = session.HumanPlayer.ClubId;
        Assert.True(clubId.IsValid);
        int seasonOne = session.World.Season;

        // Force expiring deal in Season 1 so Bosman renewal opens in Weeks 22..45.
        session.HumanPlayer.Contract.EndSeason = seasonOne;

        CareerAdvanceResult renewalEv = CareerTestHarness.AdvanceUntil(
            session,
            r => r.Kind == CareerEventKind.InboxAction && r.Message is ContractRenewalMessage,
            CareerTestHarness.ResponsePolicy.StayPut);

        var renewal = Assert.IsType<ContractRenewalMessage>(renewalEv.Message);
        Assert.NotNull(renewal.Negotiation);

        // Age 35 defaults to a 1-year preferred deal; explicitly ensure we accept a 1-season extension.
        renewal.Negotiation!.CurrentClubSeasons = 1;
        Assert.True(session.AcceptCurrentOfferTerms(renewal.Id));

        // 1-season renewal signed in Season 1 must cover Season 2 (EndSeason == seasonOne + 1).
        Assert.Equal(seasonOne + 1, session.HumanPlayer.Contract.EndSeason);

        // Advance through Season 1 rollover into Season 2: player must remain contracted to the same club!
        CareerTestHarness.AdvanceUntil(
            session,
            r => r.Kind == CareerEventKind.SeasonRolledOver,
            CareerTestHarness.ResponsePolicy.StayPut);

        Assert.Equal(seasonOne + 1, session.World.Season);
        Assert.Equal(clubId, session.HumanPlayer.ClubId);
        Assert.Equal(seasonOne + 1, session.HumanPlayer.Contract.EndSeason);
    }

    [Fact]
    public void PaidClubWithZeroWageHeadroom_IsNotLabeledAmateur()
    {
        CareerSession session = CareerTestHarness.CreateCareer(seed: TestSeed + 41, age: 21, backstory: BackstoryKind.EliteAcademy);
        WorldClub paidClub = session.HumanClub!;
        Assert.True(paidClub.Tier < 6);

        // Exhaust the paid club's wage headroom completely.
        paidClub.Finances.WeeklyWageBill = paidClub.Finances.WeeklyWageBudget + 50_000L;

        ContractNegotiationState state = ContractNegotiationEngine.CreateInitialState(
            session.World,
            session.HumanPlayer,
            paidClub,
            new NegotiationContext(IsRenewal: false),
            new WorldRng(777UL));

        Assert.False(state.IsAmateur, "Tier 1-5 paid clubs with zero headroom must not be labeled Amateur.");
    }

    [Fact]
    public void NewContractedCareer_InitializesCurrentStintWithStartingClubBeforeFirstMatch()
    {
        CareerSession session = CareerTestHarness.CreateCareer(seed: TestSeed + 47, age: 18, backstory: BackstoryKind.EliteAcademy);
        WorldClub club = session.HumanClub!;

        CareerStintRecord liveStint = session.CurrentStintSnapshot();
        Assert.Equal(club.Id, liveStint.ClubId);
        Assert.Equal(club.Name, liveStint.ClubName);
        Assert.Equal(club.Tier, liveStint.Tier);
    }

    [Fact]
    public void LoanedPlayerInFinalContractYear_ReceivesParentClubRenewal_AndReturnsContractedAtRollover()
    {
        CareerSession session = CareerTestHarness.CreateCareer(seed: TestSeed + 53, age: 20, backstory: BackstoryKind.EliteAcademy);
        WorldClub parentClub = session.HumanClub!;
        WorldClub loanClub = session.World.Clubs.InTier(Math.Min(6, parentClub.Tier + 1))[0];
        int seasonOne = session.World.Season;

        // Place human on loan at loanClub for Season 1 while permanent contract with parentClub expires in Season 1.
        parentClub.RemovePlayer(session.HumanPlayer.Id);
        session.HumanPlayer.ClubId = loanClub.Id;
        loanClub.AddPlayer(session.HumanPlayer.Id);
        session.HumanPlayer.Contract.IsOnLoan = true;
        session.HumanPlayer.Contract.ParentClubId = parentClub.Id;
        session.HumanPlayer.Contract.LoanEndSeason = seasonOne;
        session.HumanPlayer.Contract.EndSeason = seasonOne;

        CareerAdvanceResult renewalEv = CareerTestHarness.AdvanceUntil(
            session,
            r => r.Kind == CareerEventKind.InboxAction && r.Message is ContractRenewalMessage,
            CareerTestHarness.ResponsePolicy.StayPut);

        var parentRenewal = Assert.IsType<ContractRenewalMessage>(renewalEv.Message);
        Assert.Equal(parentClub.Id, parentRenewal.ClubId);

        // Accept parent club renewal: must preserve active loan until rollover and extend permanent EndSeason.
        Assert.True(session.AcceptCurrentOfferTerms(parentRenewal.Id));
        Assert.True(session.HumanPlayer.Contract.IsOnLoan);
        Assert.Equal(parentClub.Id, session.HumanPlayer.Contract.ParentClubId);
        Assert.Equal(loanClub.Id, session.HumanPlayer.ClubId);
        Assert.True(session.HumanPlayer.Contract.EndSeason >= seasonOne + 1);

        // Roll over to Season 2: loan ends, player returns to parentClub and is NOT released.
        CareerTestHarness.AdvanceUntil(
            session,
            r => r.Kind == CareerEventKind.SeasonRolledOver,
            CareerTestHarness.ResponsePolicy.StayPut);

        Assert.False(session.HumanPlayer.Contract.IsOnLoan);
        Assert.Equal(parentClub.Id, session.HumanPlayer.ClubId);
    }
}
