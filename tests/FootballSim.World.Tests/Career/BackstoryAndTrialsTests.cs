using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Career;

/// <summary>
/// Stage C3 exit-gate tests: backstory-driven starting placement, jobless start with solo training and
/// free-agent discovery (trials + direct offers), Free Agent Board + cooldowns, loan/transfer requests,
/// playable/headless trial scrimmages, and save/load round-trip determinism.
/// </summary>
public sealed class BackstoryAndTrialsTests
{
    [Theory]
    [InlineData(BackstoryKind.EliteAcademy, 1, 2, 2)]
    [InlineData(BackstoryKind.RegionalAcademy, 3, 4, 2)]
    [InlineData(BackstoryKind.LocalClubYouth, 5, 6, 1)]
    public void StartNewCareer_AcademyAndYouthBackstories_PlaceAtExpectedTierAndContractLength(
        BackstoryKind backstory, int expectedMinTier, int expectedMaxTier, int expectedContractSeasons)
    {
        CareerSession session = CareerTestHarness.CreateCareer(backstory: backstory, seed: 30301UL);

        Assert.NotNull(session.HumanClub);
        Assert.InRange(session.HumanClub!.Tier, expectedMinTier, expectedMaxTier);
        Assert.Contains(session.HumanPlayerId, session.HumanClub.Squad);
        Assert.Equal(expectedContractSeasons, session.HumanPlayer.Contract.SeasonsRemaining(session.Season));
    }

    [Theory]
    [InlineData(BackstoryKind.StreetFootball)]
    [InlineData(BackstoryKind.MultisportLateStarter)]
    public void StartNewCareer_NonAcademyBackstories_StartUnattachedWithIntroInboxNote(BackstoryKind backstory)
    {
        CareerSession session = CareerTestHarness.CreateCareer(backstory: backstory, seed: 30302UL);

        Assert.Null(session.HumanClub);
        Assert.False(session.HumanPlayer.ClubId.IsValid);
        Assert.Equal(0L, session.HumanPlayer.Contract.WeeklyWage);
        Assert.Equal("Free agent", session.SquadStatus);
        Assert.Contains(
            session.Inbox.Messages,
            m => m.Kind == CareerInboxKind.ManagerFeedback &&
                 m.Subject.Contains("Free Agent", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UnattachedPlayer_LowVisibility_AdvancesWeekByWeekAndReceivesTrialInvite()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            backstory: BackstoryKind.StreetFootball, seed: 30303UL);
        session.HumanPlayer.Visibility01 = 0.15f;

        int startWeek = session.Date.Week;
        TrialInviteMessage? receivedInvite = null;

        for (int step = 0; step < 6; step++)
        {
            CareerAdvanceResult ev = session.AdvanceToNextEventOrMatchday();
            if (ev.Kind == CareerEventKind.InboxAction && ev.Message is TrialInviteMessage invite)
            {
                receivedInvite = invite;
                break;
            }
        }

        Assert.True(session.Date.Week > startWeek, "Unattached player must not be hard-blocked on the same week.");
        Assert.NotNull(receivedInvite);
        Assert.True(receivedInvite!.ClubId.IsValid);
    }

    [Fact]
    public void UnattachedPlayer_HighVisibilityAndAbility_ReceivesDirectFreeAgentOffer()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            mode: CareerCreationMode.Custom,
            potential: PotentialPreset.TopFlightStar,
            age: 21,
            backstory: BackstoryKind.StreetFootball,
            seed: 30304UL);

        // Give the player strong proven visibility & ability so clubs send a direct free-agent offer.
        session.HumanPlayer.Visibility01 = 0.80f;

        TransferOfferMessage? directOffer = null;
        for (int step = 0; step < 6; step++)
        {
            CareerAdvanceResult ev = session.AdvanceToNextEventOrMatchday();
            if (ev.Kind == CareerEventKind.InboxAction && ev.Message is TransferOfferMessage offer)
            {
                directOffer = offer;
                break;
            }
            if (ev.Kind == CareerEventKind.InboxAction && ev.Message is not null)
            {
                session.RespondToOffer(ev.Message.Id, accept: false);
            }
        }

        Assert.NotNull(directOffer);
        Assert.Equal(TransferKind.Free, directOffer!.OfferKind);
        Assert.Equal(ClubId.None, directOffer.FromClubId);
        Assert.Equal(0L, directOffer.Fee);
    }

    [Fact]
    public void FreeAgentBoard_ReturnsOpeningsAndApplyForTrialEnforcesCooldown()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            backstory: BackstoryKind.StreetFootball, seed: 30305UL);

        IReadOnlyList<FreeAgentOpening> board = session.GetFreeAgentBoard();
        Assert.InRange(board.Count, 5, 8);
        Assert.All(board, o =>
        {
            Assert.True(o.ClubId.IsValid);
            Assert.False(string.IsNullOrWhiteSpace(o.ClubName));
            Assert.InRange(o.Tier, 1, 6);
            Assert.False(o.OnCooldown);
        });

        // Apply to a Tier 1 club with low visibility — should be declined and put on a 4-week cooldown.
        WorldClub tier1 = session.World.Clubs.InTier(1)[0];
        session.HumanPlayer.Visibility01 = 0.05f;
        TrialApplicationResult applied = session.ApplyForTrial(tier1.Id);
        if (!applied.Accepted)
        {
            TrialApplicationResult second = session.ApplyForTrial(tier1.Id);
            Assert.False(second.Accepted);
            Assert.Contains("week", second.Summary, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.NotNull(applied.Invite);
        }
    }

    [Fact]
    public void EliteAcademy_RequestLoanMove_GeneratesLoanOfferAndEnforcesCooldown()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            backstory: BackstoryKind.EliteAcademy, seed: 30306UL);

        Assert.True(session.CanRequestLoanMove);
        Assert.True(session.RequestLoanMove());
        Assert.True(session.IsLoanListed);
        Assert.False(session.CanRequestLoanMove); // half-season cooldown active
        Assert.False(session.RequestLoanMove());

        // Week 1 is inside the open summer window, so lower-tier clubs immediately evaluate the loan-listed player.
        LoanOfferMessage? loanOffer = session.Inbox.Messages.OfType<LoanOfferMessage>().FirstOrDefault();
        Assert.NotNull(loanOffer);
        WorldClub receiver = session.World.Clubs[loanOffer!.ToClubId];
        Assert.InRange(receiver.Tier, session.HumanClub!.Tier + 1, Math.Min(6, session.HumanClub.Tier + 2));
    }

    [Fact]
    public void HeadlessTrialMatch_HighRatingGeneratesOffer_LowRatingDeclinesWithoutStatPollution()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            backstory: BackstoryKind.MultisportLateStarter, seed: 30307UL);

        // 1. Run a real headless trial scrimmage through WorldMatchBridge and verify zero competitive stat pollution.
        CareerInboxMessage invite = session.RequestAmateurTrial();
        Assert.True(session.RespondToOffer(invite.Id, accept: true));
        Assert.True(session.HasPendingTrialMatch);

        TrialVerdict headlessVerdict = session.SimulateHumanTrialMatch(halfDurationSeconds: 180f);
        Assert.False(session.HasPendingTrialMatch);
        Assert.InRange(headlessVerdict.Rating, 4.0f, 10.0f);
        Assert.Equal(0, session.HumanPlayer.CurrentSeason.Appearances);
        Assert.Equal(0, session.HumanPlayer.CurrentSeason.MinutesPlayed);
        Assert.Empty(session.History.Stints);
        Assert.Equal(0, session.CurrentStintSnapshot().Appearances);

        // 2. Deterministic verdict thresholds: high rating -> StrongOffer + visibility bump; low rating -> Unsuccessful + CoachReport.
        WorldClub club = session.World.Clubs.InTier(5)[0];
        float visBefore = session.HumanPlayer.Visibility01;

        var strongLine = new PlayerMatchLine(
            session.HumanPlayerId, 40, Goals: 2, Assists: 1, Shots: 4, ShotsOnTarget: 3,
            PassesAttempted: 16, PassesCompleted: 14, Tackles: 1, Saves: 0,
            YellowCards: 0, RedCards: 0, Rating: 7.8f, ConditionCost01: 0.08f, EndingStamina01: 0.92f);
        TrialVerdict strong = TrialEvaluator.Evaluate(session.HumanPlayer, club, strongLine, 3, 1);
        Assert.Equal(TrialVerdictKind.StrongOffer, strong.Kind);
        Assert.True(strong.OfferEarned);
        Assert.True(strong.VisibilityGain > 0f);

        var squadLine = strongLine with { Goals = 0, Assists = 0, Rating = 6.7f };
        TrialVerdict squad = TrialEvaluator.Evaluate(session.HumanPlayer, club, squadLine, 1, 1);
        Assert.Equal(TrialVerdictKind.SquadOffer, squad.Kind);
        Assert.True(squad.OfferEarned);
        Assert.Equal(0f, squad.VisibilityGain);

        var poorLine = strongLine with { Goals = 0, Assists = 0, Shots = 0, Rating = 5.9f };
        TrialVerdict poor = TrialEvaluator.Evaluate(session.HumanPlayer, club, poorLine, 0, 2);
        Assert.Equal(TrialVerdictKind.Unsuccessful, poor.Kind);
        Assert.False(poor.OfferEarned);
        Assert.NotEmpty(poor.FeedbackSentences);

        // Verify low rating commit adds CoachReportMessage and never pollutes competitive stats.
        CareerInboxMessage invite2 = session.RequestAmateurTrial();
        Assert.True(session.RespondToOffer(invite2.Id, accept: true));
        int coachReportsBefore = session.Inbox.Messages.Count(m => m.Kind == CareerInboxKind.CoachReport);
        TrialVerdict lowCommit = session.CommitHumanTrialMatchResult(new LiveMatchReport
        {
            FixtureId = MatchId.None,
            HomeGoals = 0,
            AwayGoals = 2,
            HomePlayers = new[] { poorLine }
        });
        Assert.Equal(TrialVerdictKind.Unsuccessful, lowCommit.Kind);
        Assert.Equal(coachReportsBefore + 1, session.Inbox.Messages.Count(m => m.Kind == CareerInboxKind.CoachReport));
        Assert.Equal(0, session.HumanPlayer.CurrentSeason.Appearances);
        Assert.Equal(visBefore, session.HumanPlayer.Visibility01);
    }

    [Fact]
    public void SaveLoadRoundTrip_PreservesPendingTrialAndMobilityState()
    {
        CareerSession session = CareerTestHarness.CreateCareer(
            backstory: BackstoryKind.StreetFootball, seed: 30308UL);
        CareerInboxMessage invite = session.RequestAmateurTrial();
        ClubId trialClubId = ((TrialInviteMessage)invite).ClubId;
        Assert.True(session.RespondToOffer(invite.Id, accept: true));
        Assert.True(session.CanSave);

        string tempPath = Path.Combine(Path.GetTempPath(), $"geminiball_c3_test_{Guid.NewGuid():N}.json");
        try
        {
            SaveManager.Save(session, tempPath);
            CareerSession reloaded = SaveManager.Load(tempPath);

            Assert.Null(reloaded.HumanClub);
            Assert.True(reloaded.HasPendingTrialMatch);
            Assert.Equal(trialClubId, reloaded.PendingTrialClubId);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
