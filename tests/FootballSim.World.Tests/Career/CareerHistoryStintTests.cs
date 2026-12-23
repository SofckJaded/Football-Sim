using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Career;

/// <summary>
/// Stage C2 exit-gate and unit tests: per-stint &amp; competition-split career ledger,
/// ShotsOnTarget &amp; CleanSheets tracking, mid-season winter transfer archiving, aggregate helpers,
/// and v3 save/load round-trip (plus v2 backward compatibility).
/// </summary>
public sealed class CareerHistoryStintTests
{
    [Fact]
    public void CareerHistory_AggregatesCompetitionSplits_Highs_AndTrophyCabinet()
    {
        var history = new CareerHistory();

        history.AddStint(new CareerStintRecord
        {
            Season = 1,
            StintIndex = 1,
            ClubId = new ClubId(10),
            ClubName = "Northside",
            Tier = 6,
            PrimaryPosition = PlayerPosition.ST,
            League = new CompetitionStatLine
            {
                Appearances = 14, Starts = 12, SubstituteAppearances = 2, MinutesPlayed = 1120,
                Goals = 9, Assists = 3, Shots = 30, ShotsOnTarget = 16,
                PassesAttempted = 200, PassesCompleted = 150, Tackles = 8, Saves = 0, CleanSheets = 4,
                YellowCards = 2, RedCards = 0, RatingSum = 14 * 7.1f
            },
            DomesticCup = new CompetitionStatLine
            {
                Appearances = 2, Starts = 2, SubstituteAppearances = 0, MinutesPlayed = 180,
                Goals = 2, Assists = 1, Shots = 6, ShotsOnTarget = 4,
                PassesAttempted = 40, PassesCompleted = 30, Tackles = 2, Saves = 0, CleanSheets = 1,
                YellowCards = 0, RedCards = 0, RatingSum = 2 * 7.6f
            }
        });

        // Mid-season transfer in Season 1 -> Stint 2.
        history.AddStint(new CareerStintRecord
        {
            Season = 1,
            StintIndex = 2,
            ClubId = new ClubId(20),
            ClubName = "Southport",
            Tier = 5,
            PrimaryPosition = PlayerPosition.CF,
            League = new CompetitionStatLine
            {
                Appearances = 15, Starts = 15, SubstituteAppearances = 0, MinutesPlayed = 1350,
                Goals = 11, Assists = 6, Shots = 40, ShotsOnTarget = 22,
                PassesAttempted = 300, PassesCompleted = 240, Tackles = 10, Saves = 0, CleanSheets = 5,
                YellowCards = 1, RedCards = 0, RatingSum = 15 * 7.5f
            },
            Honours = new[] { "League champion (Tier 5)", "Golden Boot (Tier 5)" },
            DivisionMovement = "Promoted"
        });

        history.AddStint(new CareerStintRecord
        {
            Season = 2,
            StintIndex = 1,
            ClubId = new ClubId(20),
            ClubName = "Southport",
            Tier = 4,
            PrimaryPosition = PlayerPosition.CF,
            League = new CompetitionStatLine
            {
                Appearances = 30, Starts = 28, SubstituteAppearances = 2, MinutesPlayed = 2500,
                Goals = 18, Assists = 12, Shots = 70, ShotsOnTarget = 38,
                PassesAttempted = 500, PassesCompleted = 410, Tackles = 20, Saves = 0, CleanSheets = 11,
                YellowCards = 3, RedCards = 1, RatingSum = 30 * 7.2f
            },
            International = new CompetitionStatLine
            {
                Appearances = 3, Starts = 2, SubstituteAppearances = 1, MinutesPlayed = 200,
                Goals = 1, Assists = 1, Shots = 5, ShotsOnTarget = 3,
                PassesAttempted = 60, PassesCompleted = 50, Tackles = 2, Saves = 0, CleanSheets = 1,
                YellowCards = 0, RedCards = 0, RatingSum = 3 * 7.0f
            },
            Honours = new[] { "League champion (Tier 5)" }
        });

        Assert.Equal(2, history.SeasonsPlayed);
        Assert.Equal(3, history.StintsPlayed);
        Assert.Equal(2, history.StintsForSeason(1).Count);
        Assert.Single(history.StintsForSeason(2));
        Assert.Equal(3, history.NextStintIndexForSeason(1));

        // Aggregated season 1 combines both stints.
        CareerSeasonRecord? s1 = history.FindSeason(1);
        Assert.NotNull(s1);
        Assert.Equal("Northside / Southport", s1!.ClubName);
        Assert.Equal(31, s1.Appearances);
        Assert.Equal(22, s1.Goals);
        Assert.Equal(10, s1.Assists);
        Assert.Equal(10, s1.CleanSheets);

        // Competition buckets sum cleanly to Total.
        CompetitionStatLine league = history.Totals(CompetitionBucket.League);
        CompetitionStatLine cup = history.Totals(CompetitionBucket.DomesticCup);
        CompetitionStatLine intl = history.Totals(CompetitionBucket.International);
        CompetitionStatLine total = history.Totals(CompetitionBucket.Total);

        Assert.Equal(59, league.Appearances);
        Assert.Equal(2, cup.Appearances);
        Assert.Equal(3, intl.Appearances);
        Assert.Equal(league.Appearances + cup.Appearances + intl.Appearances, total.Appearances);
        Assert.Equal(league.Goals + cup.Goals + intl.Goals, total.Goals);
        Assert.Equal(league.CleanSheets + cup.CleanSheets + intl.CleanSheets, total.CleanSheets);
        Assert.Equal(22, history.TotalCleanSheets);
        Assert.Equal(4, history.BestTier);

        // Pass accuracy: (150+30+240+410+50) / (200+40+300+500+60) = 880 / 1100 = 80%.
        Assert.Equal(80f, history.CareerPassAccuracyPercent, precision: 3);

        // All-time highs aggregate across stints within a season.
        CareerAllTimeHighs highs = history.GetAllTimeHighs();
        Assert.Equal(22, highs.BestSeasonGoals);
        Assert.Equal(1, highs.BestSeasonGoalsSeason);
        Assert.Equal(13, highs.BestSeasonAssists);
        Assert.Equal(2, highs.BestSeasonAssistsSeason);
        Assert.Equal(12, highs.BestSeasonCleanSheets);
        Assert.Equal(2, highs.BestSeasonCleanSheetsSeason);

        // Trophy cabinet grouped deterministically by count desc then name asc.
        IReadOnlyList<TrophyCabinetEntry> cabinet = history.GetTrophyCabinet();
        Assert.Equal(2, cabinet.Count);
        Assert.Equal("League champion (Tier 5)", cabinet[0].Honour);
        Assert.Equal(2, cabinet[0].Count);
        Assert.Equal(new[] { 1, 2 }, cabinet[0].Seasons);
        Assert.Equal("Golden Boot (Tier 5)", cabinet[1].Honour);
        Assert.Equal(1, cabinet[1].Count);

        // Duplicate (Season, StintIndex) throws.
        Assert.Throws<InvalidOperationException>(() => history.AddStint(new CareerStintRecord
        {
            Season = 1,
            StintIndex = 2,
            ClubId = new ClubId(30),
            ClubName = "Dup"
        }));
    }

    [Fact]
    public void CleanSheets_RequireSixtyMinutesAndZeroGoalsConceded()
    {
        CareerSession session = CareerSession.StartNewCareer(new CareerConfig
        {
            Mode = CareerCreationMode.Authentic,
            WorldSeed = 2201UL,
            FirstName = "Clean",
            LastName = "Sheet",
            StartingAge = 18,
            Backstory = BackstoryKind.LocalClubYouth,
            StartingPosition = PlayerPosition.CB
        });

        // Advance to a single-fixture human matchday where the human is in the matchday squad
        // (skipping double-fixture League+Cup weeks whose second fixture would quick-sim alongside
        // the committed live report) and commit a 1-0 clean-sheet win with 90 mins.
        CareerMatchContext ctx;
        while (true)
        {
            CareerAdvanceResult matchday = CareerTestHarness.AdvanceUntil(
                session, ev => ev.Kind == CareerEventKind.HumanMatchday, CareerTestHarness.ResponsePolicy.StayPut);
            Assert.Equal(CareerEventKind.HumanMatchday, matchday.Kind);

            bool singleFixtureWeek = session.HumanFixturesThisWeek().Count == 1;
            CareerMatchContext candidate = session.PrepareHumanLiveMatch();
            bool inSquad =
                Contains(candidate.HomeLineup.StartingXI, session.HumanPlayerId) ||
                Contains(candidate.HomeLineup.Bench, session.HumanPlayerId) ||
                Contains(candidate.AwayLineup.StartingXI, session.HumanPlayerId) ||
                Contains(candidate.AwayLineup.Bench, session.HumanPlayerId);
            if (singleFixtureWeek && inSquad)
            {
                ctx = candidate;
                break;
            }

            session.DiscardLiveMatch();
            session.ResolveHumanMatchViaQuickSim();
        }

        int cleanSheetsBefore = session.HumanPlayer.CurrentSeason.CleanSheets;
        int shotsOnTargetBefore = session.HumanPlayer.CurrentSeason.ShotsOnTarget;
        bool humanIsHome = ctx.HomeClubId == session.HumanPlayer.ClubId;
        LiveMatchReport cleanSheetReport = BuildCustomReport(
            ctx,
            session.HumanPlayerId,
            homeGoals: ctx.Competition == CompetitionKind.Cup ? (humanIsHome ? 1 : 0) : (humanIsHome ? 1 : 0),
            awayGoals: humanIsHome ? 0 : 1,
            humanMinutes: 90,
            humanShots: 2,
            humanShotsOnTarget: 1);

        session.CommitHumanLiveMatchResult(cleanSheetReport);
        session.AdvanceToNextEventOrMatchday();

        CareerStintRecord liveAfterCleanSheet = session.CurrentStintSnapshot();
        Assert.Equal(cleanSheetsBefore + 1, session.HumanPlayer.CurrentSeason.CleanSheets);
        Assert.Equal(cleanSheetsBefore + 1, liveAfterCleanSheet.CleanSheets);
        Assert.Equal(shotsOnTargetBefore + 1, session.HumanPlayer.CurrentSeason.ShotsOnTarget);
        Assert.Equal(shotsOnTargetBefore + 1, liveAfterCleanSheet.ShotsOnTarget);

        // Next single-fixture matchday where the human is in the matchday squad: 0 goals conceded
        // for human side, but human only plays 45 mins -> no clean sheet.
        CareerMatchContext ctx2;
        while (true)
        {
            CareerAdvanceResult nextMatchday = CareerTestHarness.AdvanceUntil(
                session, ev => ev.Kind == CareerEventKind.HumanMatchday, CareerTestHarness.ResponsePolicy.StayPut);
            Assert.Equal(CareerEventKind.HumanMatchday, nextMatchday.Kind);

            bool singleFixtureWeek = session.HumanFixturesThisWeek().Count == 1;
            CareerMatchContext candidate = session.PrepareHumanLiveMatch();
            bool inSquad =
                Contains(candidate.HomeLineup.StartingXI, session.HumanPlayerId) ||
                Contains(candidate.HomeLineup.Bench, session.HumanPlayerId) ||
                Contains(candidate.AwayLineup.StartingXI, session.HumanPlayerId) ||
                Contains(candidate.AwayLineup.Bench, session.HumanPlayerId);
            if (singleFixtureWeek && inSquad)
            {
                ctx2 = candidate;
                break;
            }

            session.DiscardLiveMatch();
            session.ResolveHumanMatchViaQuickSim();
        }
        int cleanSheetsBeforeCameo = session.HumanPlayer.CurrentSeason.CleanSheets;
        int shotsOnTargetBeforeCameo = session.HumanPlayer.CurrentSeason.ShotsOnTarget;
        bool humanIsHome2 = ctx2.HomeClubId == session.HumanPlayer.ClubId;
        LiveMatchReport shortCameoReport = BuildCustomReport(
            ctx2,
            session.HumanPlayerId,
            homeGoals: ctx2.Competition == CompetitionKind.Cup ? (humanIsHome2 ? 1 : 0) : 0,
            awayGoals: ctx2.Competition == CompetitionKind.Cup ? (humanIsHome2 ? 0 : 1) : 0,
            humanMinutes: 45,
            humanShots: 3,
            humanShotsOnTarget: 2);

        session.CommitHumanLiveMatchResult(shortCameoReport);
        session.AdvanceToNextEventOrMatchday();

        CareerStintRecord liveAfterCameo = session.CurrentStintSnapshot();
        Assert.Equal(cleanSheetsBeforeCameo, session.HumanPlayer.CurrentSeason.CleanSheets);
        Assert.Equal(cleanSheetsBeforeCameo, liveAfterCameo.CleanSheets);
        Assert.Equal(shotsOnTargetBeforeCameo + 2, session.HumanPlayer.CurrentSeason.ShotsOnTarget);
        Assert.Equal(shotsOnTargetBeforeCameo + 2, liveAfterCameo.ShotsOnTarget);
    }

    [Fact]
    public void MultiSeason_WithWinterTransfer_PreservesExactStintStats_AndSurvivesSaveLoad()
    {
        CareerSession session = CareerSession.StartNewCareer(new CareerConfig
        {
            Mode = CareerCreationMode.Custom,
            WorldSeed = 2202UL,
            FirstName = "Winter",
            LastName = "Mover",
            StartingAge = 18,
            Backstory = BackstoryKind.EliteAcademy,
            StartingPosition = PlayerPosition.ST,
            Potential = PotentialPreset.TopFlightStar
        });

        bool winterTransferCompleted = false;
        ClubId winterFromClub = ClubId.None;
        ClubId winterToClub = ClubId.None;

        // Play 3 full seasons; execute a winter mid-season transfer in Season 2.
        const int targetCompletedSeasons = 3;
        int guard = 0;
        while (session.History.SeasonsPlayed < targetCompletedSeasons && guard++ < 6000)
        {
            CareerAdvanceResult ev = session.AdvanceToNextEventOrMatchday();

            if (ev.Kind == CareerEventKind.HumanMatchday)
            {
                session.ResolveHumanMatchViaQuickSim();
            }
            else if (ev.Kind == CareerEventKind.InboxAction && ev.Message is not null)
            {
                bool shouldAccept = ev.Message switch
                {
                    ContractRenewalMessage => true,
                    TrialInviteMessage => true,
                    TransferOfferMessage or LoanOfferMessage => session.Date.Season == 2 && !winterTransferCompleted,
                    _ => false
                };

                ClubId before = session.HumanPlayer.ClubId;
                bool applied = session.RespondToOffer(ev.Message.Id, shouldAccept);
                if (applied && shouldAccept &&
                    ev.Message is TransferOfferMessage or LoanOfferMessage &&
                    session.HumanPlayer.ClubId != before)
                {
                    winterTransferCompleted = true;
                    winterFromClub = before;
                    winterToClub = session.HumanPlayer.ClubId;
                }
            }
            else if (ev.Kind == CareerEventKind.NeedsClub)
            {
                CareerInboxMessage trial = session.RequestAmateurTrial();
                session.RespondToOffer(trial.Id, accept: true);
            }

            // Guarantee a mid-season winter move in Season 2 Week 23 if the organic market didn't bid yet.
            if (!winterTransferCompleted &&
                session.Date.Season == 2 &&
                session.Date.Week >= 23 &&
                session.HumanPlayer.ClubId.IsValid)
            {
                WorldClub? targetClub = FindDifferentClub(session.World, session.HumanPlayer.ClubId);
                Assert.NotNull(targetClub);

                winterFromClub = session.HumanPlayer.ClubId;
                int msgId = InjectWinterTransferOffer(session, winterFromClub, targetClub!.Id);
                bool accepted = session.RespondToOffer(msgId, accept: true);
                Assert.True(accepted);
                Assert.Equal(targetClub.Id, session.HumanPlayer.ClubId);

                winterTransferCompleted = true;
                winterToClub = targetClub.Id;
            }
        }

        Assert.Equal(targetCompletedSeasons, session.History.SeasonsPlayed);
        Assert.True(winterTransferCompleted, "Expected a mid-season transfer in Season 2.");

        // Season 2 must have 2 distinct stints (before and after the winter transfer).
        IReadOnlyList<CareerStintRecord> s2Stints = session.History.StintsForSeason(2);
        Assert.Equal(2, s2Stints.Count);
        Assert.Equal(1, s2Stints[0].StintIndex);
        Assert.Equal(winterFromClub, s2Stints[0].ClubId);
        Assert.Equal(2, s2Stints[1].StintIndex);
        Assert.Equal(winterToClub, s2Stints[1].ClubId);

        // Zero stat loss: for every completed season, sum of stint stats == aggregated season == WorldPlayer.SeasonHistory.
        Assert.True(session.History.StintsPlayed >= 4);
        for (int seasonNum = 1; seasonNum <= targetCompletedSeasons; seasonNum++)
        {
            CareerSeasonRecord? seasonRow = session.History.FindSeason(seasonNum);
            Assert.NotNull(seasonRow);

            IReadOnlyList<CareerStintRecord> stints = session.History.StintsForSeason(seasonNum);
            CompetitionStatLine sum = CompetitionStatLine.Empty;
            for (int i = 0; i < stints.Count; i++)
            {
                CareerStintRecord stint = stints[i];
                Assert.Equal(
                    stint.League.Appearances + stint.DomesticCup.Appearances + stint.International.Appearances,
                    stint.Appearances);
                Assert.Equal(
                    stint.League.Goals + stint.DomesticCup.Goals + stint.International.Goals,
                    stint.Goals);
                Assert.Equal(
                    stint.League.CleanSheets + stint.DomesticCup.CleanSheets + stint.International.CleanSheets,
                    stint.CleanSheets);
                sum = CompetitionStatLine.Add(sum, stint.Total);
            }

            Assert.Equal(sum.Appearances, seasonRow!.Appearances);
            Assert.Equal(sum.Starts, seasonRow.Starts);
            Assert.Equal(sum.SubstituteAppearances, seasonRow.SubstituteAppearances);
            Assert.Equal(sum.MinutesPlayed, seasonRow.MinutesPlayed);
            Assert.Equal(sum.Goals, seasonRow.Goals);
            Assert.Equal(sum.Assists, seasonRow.Assists);
            Assert.Equal(sum.Shots, seasonRow.Shots);
            Assert.Equal(sum.ShotsOnTarget, seasonRow.ShotsOnTarget);
            Assert.Equal(sum.PassesAttempted, seasonRow.PassesAttempted);
            Assert.Equal(sum.PassesCompleted, seasonRow.PassesCompleted);
            Assert.Equal(sum.Tackles, seasonRow.Tackles);
            Assert.Equal(sum.Saves, seasonRow.Saves);
            Assert.Equal(sum.CleanSheets, seasonRow.CleanSheets);
            Assert.Equal(sum.YellowCards, seasonRow.YellowCards);
            Assert.Equal(sum.RedCards, seasonRow.RedCards);

            PlayerSeasonStats? worldHistoryRow = session.HumanPlayer.SeasonHistory
                .FirstOrDefault(h => h.Season == seasonNum);
            if (sum.Appearances > 0)
            {
                Assert.NotNull(worldHistoryRow);
                Assert.Equal(worldHistoryRow!.Appearances, sum.Appearances);
                Assert.Equal(worldHistoryRow.Starts, sum.Starts);
                Assert.Equal(worldHistoryRow.MinutesPlayed, sum.MinutesPlayed);
                Assert.Equal(worldHistoryRow.Goals, sum.Goals);
                Assert.Equal(worldHistoryRow.Assists, sum.Assists);
                Assert.Equal(worldHistoryRow.Shots, sum.Shots);
                Assert.Equal(worldHistoryRow.ShotsOnTarget, sum.ShotsOnTarget);
                Assert.Equal(worldHistoryRow.PassesAttempted, sum.PassesAttempted);
                Assert.Equal(worldHistoryRow.PassesCompleted, sum.PassesCompleted);
                Assert.Equal(worldHistoryRow.Tackles, sum.Tackles);
                Assert.Equal(worldHistoryRow.Saves, sum.Saves);
                Assert.Equal(worldHistoryRow.CleanSheets, sum.CleanSheets);
            }
        }

        // Advance a few matchdays into Season 4 so live CurrentStint has in-progress stats before save/load.
        for (int step = 0; step < 60; step++)
        {
            CareerAdvanceResult ev = session.AdvanceToNextEventOrMatchday();
            if (ev.Kind == CareerEventKind.HumanMatchday)
            {
                session.ResolveHumanMatchViaQuickSim();
                if (session.CurrentStintSnapshot().Appearances >= 2 && session.CanSave) break;
            }
            else if (ev.Kind == CareerEventKind.InboxAction && ev.Message is not null)
            {
                session.RespondToOffer(ev.Message.Id, accept: ev.Message is ContractRenewalMessage);
            }
        }
        while (!session.CanSave)
        {
            CareerAdvanceResult ev = session.AdvanceToNextEventOrMatchday();
            if (ev.Kind == CareerEventKind.HumanMatchday) session.ResolveHumanMatchViaQuickSim();
            else if (ev.Kind == CareerEventKind.InboxAction && ev.Message is not null)
                session.RespondToOffer(ev.Message.Id, accept: ev.Message is ContractRenewalMessage);
        }

        // Save/load round-trip must preserve the entire stint ledger, competition splits, and live stint identically.
        string expectedFingerprint = CareerTestHarness.Fingerprint(session);
        string savedJson = SaveManager.Serialize(session);
        CareerSession loaded = SaveManager.Deserialize(savedJson);

        Assert.Equal(expectedFingerprint, CareerTestHarness.Fingerprint(loaded));
        Assert.Equal(session.History.StintsPlayed, loaded.History.StintsPlayed);
        Assert.Equal(session.History.TotalCleanSheets, loaded.History.TotalCleanSheets);
        Assert.Equal(session.History.TotalShotsOnTarget, loaded.History.TotalShotsOnTarget);
        Assert.Equal(
            session.CurrentStintSnapshot().Appearances,
            loaded.CurrentStintSnapshot().Appearances);
    }

    [Fact]
    public void LegacyV2Save_MigratesSeasonsAndCurrentSeasonIntoStintLedger()
    {
        CareerSession session = CareerSession.StartNewCareer(new CareerConfig
        {
            Mode = CareerCreationMode.Authentic,
            WorldSeed = 2203UL,
            FirstName = "Legacy",
            LastName = "Save",
            StartingAge = 18,
            Backstory = BackstoryKind.LocalClubYouth,
            StartingPosition = PlayerPosition.CM
        });

        // Play through 1 full season + 2 matchdays of Season 2.
        CareerTestHarness.AdvanceUntil(
            session, _ => session.History.SeasonsPlayed >= 1, CareerTestHarness.ResponsePolicy.StayPut);

        for (int step = 0; step < 60; step++)
        {
            CareerAdvanceResult ev = session.AdvanceToNextEventOrMatchday();
            if (ev.Kind == CareerEventKind.HumanMatchday)
            {
                session.ResolveHumanMatchViaQuickSim();
                if (session.HumanPlayer.CurrentSeason.Appearances >= 2 && session.CanSave) break;
            }
            else if (ev.Kind == CareerEventKind.InboxAction && ev.Message is not null)
            {
                session.RespondToOffer(ev.Message.Id, accept: ev.Message is ContractRenewalMessage);
            }
        }
        while (!session.CanSave)
        {
            CareerAdvanceResult ev = session.AdvanceToNextEventOrMatchday();
            if (ev.Kind == CareerEventKind.HumanMatchday) session.ResolveHumanMatchViaQuickSim();
            else if (ev.Kind == CareerEventKind.InboxAction && ev.Message is not null)
                session.RespondToOffer(ev.Message.Id, accept: ev.Message is ContractRenewalMessage);
        }

        string json = SaveManager.Serialize(session);

        // Rewrite the serialized JSON to mimic a v2 save (SchemaVersion = 2, no Stints, no CurrentStint).
        JsonNode? root = JsonNode.Parse(json);
        Assert.NotNull(root);
        JsonObject careerObj = (root!["career"] ?? root["Career"])!.AsObject();
        careerObj[careerObj.ContainsKey("schemaVersion") ? "schemaVersion" : "SchemaVersion"] = 2;
        careerObj[careerObj.ContainsKey("stints") ? "stints" : "Stints"] = new JsonArray();
        careerObj[careerObj.ContainsKey("currentStint") ? "currentStint" : "CurrentStint"] = null;

        CareerSession migrated = SaveManager.Deserialize(root.ToJsonString());

        Assert.True(session.History.SeasonsPlayed >= 1);
        Assert.Equal(session.History.SeasonsPlayed, migrated.History.SeasonsPlayed);
        Assert.Equal(session.History.SeasonsPlayed, migrated.History.StintsPlayed);
        Assert.Equal(session.History.Seasons[0].Appearances, migrated.History.Stints[0].Appearances);
        Assert.Equal(session.History.Seasons[0].Goals, migrated.History.Stints[0].Goals);
        Assert.Equal(
            session.HumanPlayer.CurrentSeason.Appearances,
            migrated.CurrentStintSnapshot().Appearances);
    }

    private static LiveMatchReport BuildCustomReport(
        CareerMatchContext ctx,
        PlayerId humanPlayerId,
        int homeGoals,
        int awayGoals,
        int humanMinutes,
        int humanShots,
        int humanShotsOnTarget)
    {
        bool isCupDraw = ctx.Competition == CompetitionKind.Cup && homeGoals == awayGoals;
        return new LiveMatchReport
        {
            FixtureId = ctx.FixtureId,
            HomeGoals = homeGoals,
            AwayGoals = awayGoals,
            WentToPenalties = isCupDraw,
            HomePenaltyGoals = isCupDraw ? 5 : 0,
            AwayPenaltyGoals = isCupDraw ? 4 : 0,
            HomePlayers = BuildTeamLines(ctx.HomeLineup, humanPlayerId, humanMinutes, humanShots, humanShotsOnTarget),
            AwayPlayers = BuildTeamLines(ctx.AwayLineup, humanPlayerId, humanMinutes, humanShots, humanShotsOnTarget)
        };
    }

    private static IReadOnlyList<PlayerMatchLine> BuildTeamLines(
        SelectedLineup lineup,
        PlayerId humanId,
        int humanMinutes,
        int humanShots,
        int humanShotsOnTarget)
    {
        var lines = new List<PlayerMatchLine>(lineup.StartingXI.Count + 1);
        bool humanIncluded = false;
        for (int i = 0; i < lineup.StartingXI.Count; i++)
        {
            PlayerId id = lineup.StartingXI[i];
            bool isHuman = id == humanId;
            if (isHuman) humanIncluded = true;
            lines.Add(new PlayerMatchLine(
                PlayerId: id,
                Minutes: isHuman ? humanMinutes : 90,
                Goals: 0,
                Assists: 0,
                Shots: isHuman ? humanShots : 0,
                ShotsOnTarget: isHuman ? humanShotsOnTarget : 0,
                PassesAttempted: 20,
                PassesCompleted: 16,
                Tackles: 2,
                Saves: 0,
                YellowCards: 0,
                RedCards: 0,
                Rating: 7.0f,
                ConditionCost01: 0.25f,
                EndingStamina01: 0.7f));
        }

        if (!humanIncluded && Contains(lineup.Bench, humanId))
        {
            lines.Add(new PlayerMatchLine(
                PlayerId: humanId,
                Minutes: humanMinutes,
                Goals: 0,
                Assists: 0,
                Shots: humanShots,
                ShotsOnTarget: humanShotsOnTarget,
                PassesAttempted: 15,
                PassesCompleted: 12,
                Tackles: 1,
                Saves: 0,
                YellowCards: 0,
                RedCards: 0,
                Rating: 7.0f,
                ConditionCost01: 0.15f,
                EndingStamina01: 0.8f));
        }

        return lines;
    }

    private static bool Contains(IReadOnlyList<PlayerId> list, PlayerId id)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] == id) return true;
        }
        return false;
    }

    private static WorldClub? FindDifferentClub(WorldState world, ClubId excludeId)
    {
        foreach (WorldClub club in world.Clubs.All)
        {
            if (club.Id != excludeId && club.Squad.Count < 28) return club;
        }
        return null;
    }

    private static int InjectWinterTransferOffer(CareerSession session, ClubId fromClubId, ClubId toClubId)
    {
        int nextId = 900_000 + session.Inbox.Messages.Count;
        var offer = new TransferOfferMessage(
            id: nextId,
            season: session.Date.Season,
            week: session.Date.Week,
            subject: "Winter transfer offer",
            body: "Test winter move.",
            fromClubId: fromClubId,
            toClubId: toClubId,
            fee: 0L,
            weeklyWage: 500L,
            offerKind: TransferKind.Permanent,
            expiresSeason: session.Date.Season,
            expiresWeek: Math.Min(WorldCalendar.WeeksPerSeason, session.Date.Week + 2));
        session.Inbox.Add(offer);
        return nextId;
    }
}
