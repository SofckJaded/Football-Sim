using System;
using System.Collections.Generic;
using System.Linq;
using FootballSim;
using FootballSim.Core;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Data;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.Tests.Career;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Bridge;

/// <summary>
/// W5 gate tests for the match bridge: a real headless <see cref="MatchSimulationEngine"/> built from two world
/// squads, its per-player report, determinism, cup-tie shoot-outs and the career round trip.
/// </summary>
public sealed class WorldMatchBridgeTests
{
    private const float ShortHalfSeconds = 20f;

    [Fact]
    public void PrepareMatch_BuildsElevenSpecsPerSide_AndLocksTheHuman()
    {
        WorldState world = CreateWorld();
        WorldFixture fixture = FirstLeagueFixture(world);
        SelectedLineup home = SquadSelector.Select(world, world.Clubs[fixture.HomeClubId]);
        SelectedLineup away = SquadSelector.Select(world, world.Clubs[fixture.AwayClubId]);
        PlayerId human = home.StartingXI[5];

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(world, fixture, home, away, human);

        Assert.Equal(11, setup.Config.HomeLineup!.Count);
        Assert.Equal(11, setup.Config.AwayLineup!.Count);
        Assert.Equal(11, setup.HomeShirtPlayers.Count);
        Assert.Equal(11, setup.AwayShirtPlayers.Count);
        Assert.Equal(human, setup.HumanPlayerId);
        Assert.NotNull(setup.HumanEnginePlayerId);
        Assert.True(setup.HumanIsHome);
        Assert.Equal(human, setup.HomeShirtPlayers[setup.HumanEnginePlayerId!.Value - 1]);
        Assert.Equal(setup.HumanEnginePlayerId, setup.Config.DesignatedHumanPlayerId);
        Assert.NotNull(setup.HomeProfile);
        Assert.NotNull(setup.AwayProfile);
        Assert.Equal(world.Clubs[fixture.HomeClubId].Name, setup.HomeClubName);
        Assert.Equal(world.Clubs[fixture.AwayClubId].Name, setup.AwayClubName);

        // The keeper shirt is the best keeper in the world XI (primary-role preference included), and every
        // world starter is used exactly once.
        Assert.Equal(11, setup.HomeShirtPlayers.Distinct().Count());
        Assert.Equal(11, setup.AwayShirtPlayers.Distinct().Count());
        float KeeperScore(PlayerId playerId)
        {
            WorldPlayer candidate = world.Players[playerId];
            float score = IdentityEvaluator.Suitability(candidate, WorldRole.Goalkeeper);
            return IdentityEvaluator.Evaluate(candidate).PrimaryRole == WorldRole.Goalkeeper ? score + 12f : score;
        }

        float bestKeeperScore = home.StartingXI.Max(KeeperScore);
        Assert.Equal(bestKeeperScore, KeeperScore(setup.HomeShirtPlayers[0]));

        // The engine's own construction-time validation accepts the lineup hook.
        SimulationConfigValidation.Validate(setup.Config, new PitchDimensions());
    }

    [Fact]
    public void PrepareMatch_UsesTheManagerTacticalProfiles()
    {
        WorldState world = CreateWorld();
        WorldFixture fixture = FirstLeagueFixture(world);
        WorldClub homeClub = world.Clubs[fixture.HomeClubId];
        WorldClub awayClub = world.Clubs[fixture.AwayClubId];

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(world, fixture);

        Assert.Equal(world.Managers[homeClub.ManagerId].TacticalProfile.Name, setup.HomeProfile.Name);
        Assert.Equal(world.Managers[awayClub.ManagerId].TacticalProfile.Name, setup.AwayProfile.Name);
        Assert.Null(setup.HumanEnginePlayerId);
        Assert.Null(setup.Config.DesignatedHumanPlayerId);
    }

    [Fact]
    public void Bridge_SimulatesAFullMatch_AndProducesAValidReport()
    {
        WorldState world = CreateWorld();
        WorldFixture fixture = FirstLeagueFixture(world);
        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(world, fixture, humanPlayerId: null, ShortHalfSeconds);

        LiveMatchReport report = WorldMatchBridge.SimulateHeadless(world, setup);

        Assert.Equal(fixture.Id, report.FixtureId);
        Assert.InRange(report.HomeGoals, 0, 30);
        Assert.InRange(report.AwayGoals, 0, 30);
        int homeSubs = report.Substitutions.Count(s => s.IsHome);
        int awaySubs = report.Substitutions.Count(s => !s.IsHome);
        Assert.InRange(homeSubs, 0, MatchSimulationEngine.MaxSubstitutionsPerTeam);
        Assert.InRange(awaySubs, 0, MatchSimulationEngine.MaxSubstitutionsPerTeam);
        Assert.Equal(11 + homeSubs, report.HomePlayers.Count);
        Assert.Equal(11 + awaySubs, report.AwayPlayers.Count);
        Assert.Empty(report.Injuries); // the engine models no in-match injuries (documented v1 limit)

        foreach (PlayerMatchLine line in report.HomePlayers.Concat(report.AwayPlayers))
        {
            Assert.InRange(line.Rating, 4.0f, 10.0f);
            Assert.InRange(line.EndingStamina01, 0f, 1f);
            Assert.InRange(line.ConditionCost01, 0f, 1f);
            Assert.True(line.Minutes > 0, "Every engine starter plays the whole match.");
            Assert.True(line.Assists <= line.Goals + 3);
            Assert.True(line.Shots >= 0);
        }

        int homeGoalsFromLines = report.HomePlayers.Sum(line => line.Goals);
        int awayGoalsFromLines = report.AwayPlayers.Sum(line => line.Goals);
        Assert.True(homeGoalsFromLines <= report.HomeGoals, "Own goals are not credited to an attacker.");
        Assert.True(awayGoalsFromLines <= report.AwayGoals);
        Assert.InRange(report.HomeStats.PossessionPercent + report.AwayStats.PossessionPercent, 99, 101);
        Assert.True(report.HomeStats.ShotsOnTarget >= report.HomeGoals);
        Assert.True(report.AwayStats.ShotsOnTarget >= report.AwayGoals);
        Assert.True(report.HomeStats.Shots >= report.HomeStats.ShotsOnTarget);
    }

    [Fact]
    public void Bridge_IsDeterministicForTheSameFixtureAndLineups()
    {
        WorldState world = CreateWorld();
        WorldFixture fixture = FirstLeagueFixture(world);

        LiveMatchReport first = WorldMatchBridge.SimulateHeadless(
            world, WorldMatchBridge.PrepareMatch(world, fixture, humanPlayerId: null, 15f));
        LiveMatchReport second = WorldMatchBridge.SimulateHeadless(
            world, WorldMatchBridge.PrepareMatch(world, fixture, humanPlayerId: null, 15f));

        Assert.Equal(first.HomeGoals, second.HomeGoals);
        Assert.Equal(first.AwayGoals, second.AwayGoals);
        Assert.Equal(first.HomePlayers.Count, second.HomePlayers.Count);
        for (int index = 0; index < first.HomePlayers.Count; index++)
        {
            PlayerMatchLine left = first.HomePlayers[index];
            PlayerMatchLine right = second.HomePlayers[index];
            Assert.Equal(left.PlayerId, right.PlayerId);
            Assert.Equal(left.Minutes, right.Minutes);
            Assert.Equal(left.Goals, right.Goals);
            Assert.Equal(left.Assists, right.Assists);
            Assert.Equal(BitConverter.SingleToInt32Bits(left.Rating), BitConverter.SingleToInt32Bits(right.Rating));
            Assert.Equal(
                BitConverter.SingleToInt32Bits(left.EndingStamina01),
                BitConverter.SingleToInt32Bits(right.EndingStamina01));
        }
    }

    [Fact]
    public void Bridge_LevelCupTie_IsSettledByADecisiveShootout()
    {
        WorldState world = CreateWorld();
        CupTie tie = world.Cup.CurrentRound!.Ties[0];
        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, tie.Fixture, humanPlayerId: null, halfDurationSeconds: 10f);

        LiveMatchReport report = WorldMatchBridge.SimulateHeadless(world, setup);

        Assert.True(setup.IsCupTie);
        if (report.HomeGoals == report.AwayGoals)
        {
            Assert.True(report.WentToPenalties);
            Assert.NotEqual(report.HomePenaltyGoals, report.AwayPenaltyGoals);
        }
        else
        {
            Assert.False(report.WentToPenalties);
            Assert.Equal(0, report.HomePenaltyGoals + report.AwayPenaltyGoals);
        }

        // A decisive outcome is exactly what WorldFixture.RecordCupResult accepts.
        var fixture = new WorldFixture(
            new MatchId(900_001), world.Season, 10, CompetitionKind.Cup,
            LeagueId.None, 0, tie.Fixture.CupRound, tie.Fixture.HomeClubId, tie.Fixture.AwayClubId);
        fixture.RecordCupResult(
            report.HomeGoals, report.AwayGoals, report.HomePenaltyGoals, report.AwayPenaltyGoals);
        Assert.True(fixture.IsPlayed);
    }

    [Fact]
    public void CareerSession_LiveMatch_UpdatesTheWorldStandingsAndPlayerStats()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerAdvanceResult matchday = CareerTestHarness.AdvanceUntil(
            session, result => result.Kind == CareerEventKind.HumanMatchday);
        WorldFixture fixture = matchday.Fixture!;
        WorldLeague league = session.World.LeagueForTier(session.HumanClub!.Tier);
        int playedBefore = StandingsCalculator.Calculate(league).Sum(row => row.Played);
        int appsBefore = session.HumanPlayer.CurrentSeason.Appearances;

        CareerMatchResult result = session.SimulateHumanLiveMatch(halfDurationSeconds: 20f);

        Assert.Equal(fixture.Id, result.FixtureId);
        Assert.False(session.HasPreparedLiveMatch);
        Assert.True(session.HasQueuedMatchResult);

        session.AdvanceToNextEventOrMatchday();

        Assert.True(fixture.IsPlayed);
        Assert.Equal(result.HomeGoals, fixture.HomeGoals);
        Assert.Equal(result.AwayGoals, fixture.AwayGoals);
        int playedAfter = StandingsCalculator.Calculate(league).Sum(row => row.Played);
        Assert.True(playedAfter > playedBefore, "The played fixture must appear in the league table.");
        Assert.True(session.CanSave);

        if (result.HumanLine is not null)
        {
            Assert.True(session.HumanPlayer.CurrentSeason.Appearances > appsBefore);
            Assert.True(session.HumanPlayer.CurrentSeason.MinutesPlayed >= result.HumanLine.Minutes);
        }
    }

    [Fact]
    public void CareerSession_LiveMatch_CanBeDiscardedWithoutTouchingTheWorld()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerTestHarness.AdvanceUntil(session, result => result.Kind == CareerEventKind.HumanMatchday);
        string before = CareerTestHarness.Fingerprint(session);

        session.PrepareHumanLiveMatchSetup(10f);
        Assert.False(session.CanSave);
        Assert.Throws<InvalidOperationException>(() => session.AdvanceToNextEventOrMatchday());

        session.DiscardLiveMatch();
        Assert.True(session.CanSave);
        Assert.Equal(before, CareerTestHarness.Fingerprint(session));
    }

    [Fact]
    public void Bridge_ScalesShortLiveHalfToCanonical90Minutes_AndTriggersFullMatchGrowthBonus()
    {
        WorldState world = CreateWorld();
        WorldFixture fixture = FirstLeagueFixture(world);
        SelectedLineup home = SquadSelector.Select(world, world.Clubs[fixture.HomeClubId]);
        SelectedLineup away = SquadSelector.Select(world, world.Clubs[fixture.AwayClubId]);
        PlayerId humanId = home.StartingXI[8];

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, humanId, halfDurationSeconds: ShortHalfSeconds);
        LiveMatchReport report = WorldMatchBridge.SimulateHeadless(world, setup);

        Assert.Equal(90, setup.ReportedMatchMinutes);
        PlayerMatchLine humanLine = report.HomePlayers.Single(line => line.PlayerId == humanId);
        Assert.Equal(90, humanLine.Minutes);
        Assert.InRange(humanLine.ConditionCost01, 0.20f, 0.65f);

        // Full scaled 90 minutes avoids cameo sharpness decay and grants full-match skill acceleration.
        WorldPlayer fullPlayer = PlayerGenerator.GenerateAuthentic(991UL, age: 19, BackstoryKind.EliteAcademy);
        WorldPlayer cameoPlayer = PlayerGenerator.GenerateAuthentic(991UL, age: 19, BackstoryKind.EliteAcademy);
        var env = new TrainingEnvironment(Tier: 2, CoachingQuality01: 1.0f, WeeklySessions: 5);
        GrowthWeekResult fullGrowth = GrowthEngine.AdvanceWeek(
            fullPlayer, env, TrainingFocus.PassingAndVision, humanLine.Minutes, 8.0f, new WorldRng(55UL));
        GrowthWeekResult cameoGrowth = GrowthEngine.AdvanceWeek(
            cameoPlayer, env, TrainingFocus.PassingAndVision, 9, 8.0f, new WorldRng(55UL));

        Assert.True(fullGrowth.SharpnessDelta > 0f, "90 scaled minutes must build sharpness rather than decay it.");
        Assert.True(cameoGrowth.SharpnessDelta < 0f, "Raw 9 minutes would trigger cameo sharpness decay.");
        Assert.True(fullGrowth.TrainingGain > cameoGrowth.TrainingGain);
    }

    [Fact]
    public void Bridge_ForcedHumanGoalkeeperCameo_ReplacesShirtZeroInsteadOfOutfield()
    {
        WorldState world = CreateWorld();
        WorldFixture fixture = FirstLeagueFixture(world);
        WorldClub homeClub = world.Clubs[fixture.HomeClubId];
        SelectedLineup baseHome = SquadSelector.Select(world, homeClub);
        SelectedLineup away = SquadSelector.Select(world, world.Clubs[fixture.AwayClubId]);

        WorldPlayer reserveGk = PlayerGenerator.GenerateAuthentic(
            777UL, age: 22, BackstoryKind.EliteAcademy, preferGoalkeeper: true, id: world.AllocatePlayerId());
        reserveGk.ClubId = homeClub.Id;
        world.Players.Add(reserveGk);
        homeClub.AddPlayer(reserveGk.Id);
        Assert.Equal(WorldRole.Goalkeeper, IdentityEvaluator.Evaluate(reserveGk).PrimaryRole);

        // reserveGk is not in baseHome.StartingXI; PrepareMatch preserves the real XI without forcing him in.
        Assert.DoesNotContain(reserveGk.Id, baseHome.StartingXI);

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world,
            fixture,
            baseHome,
            away,
            reserveGk.Id,
            halfDurationSeconds: ShortHalfSeconds);

        Assert.Null(setup.HumanEnginePlayerId);
        Assert.Equal(11, setup.HomeShirtPlayers.Distinct().Count());
        Assert.Equal(baseHome.StartingXI[0], setup.HomeShirtPlayers[0]);
        Assert.Equal(baseHome.Bench.Count, setup.HomeBenchPlayers.Count);
        Assert.Equal(baseHome.Bench.Count, setup.HomeBenchSpecs.Count);

        LiveMatchReport report = WorldMatchBridge.SimulateHeadless(world, setup);
        Assert.DoesNotContain(report.HomePlayers, line => line.PlayerId == reserveGk.Id);
    }

    [Fact]
    public void PrepareExhibitionMatch_Tier1VsTier6_PreservesAttributesCohesionAndRunsToFullTime()
    {
        WorldState world = CreateWorld();
        WorldClub tier1 = world.Clubs.All.First(club => club.Tier == 1);
        WorldClub tier6 = world.Clubs.All.First(club => club.Tier == 6);

        WorldMatchSetup setup = WorldMatchBridge.PrepareExhibitionMatch(
            world, tier1.Id, tier6.Id, humanEnginePlayerId: null, halfDurationSeconds: ShortHalfSeconds, matchSeed: 4242UL);

        Assert.Equal(MatchId.None, setup.FixtureId);
        Assert.False(setup.IsCupTie);
        Assert.Equal(tier1.Id, setup.HomeClubId);
        Assert.Equal(tier6.Id, setup.AwayClubId);
        Assert.Equal(tier1.Name, setup.HomeClubName);
        Assert.Equal(tier6.Name, setup.AwayClubName);
        Assert.Null(setup.HumanEnginePlayerId);
        Assert.Null(setup.HumanPlayerId);
        Assert.Equal(11, setup.Config.HomeLineup!.Count);
        Assert.Equal(11, setup.Config.AwayLineup!.Count);
        Assert.True(
            setup.HomeProfile.TacticalCohesion01 > setup.AwayProfile.TacticalCohesion01 + 0.40f,
            $"Expected Tier 1 cohesion ({setup.HomeProfile.TacticalCohesion01:F2}) well above Tier 6 ({setup.AwayProfile.TacticalCohesion01:F2}).");

        float tier1MeanIq = setup.Config.HomeLineup.Average(spec => spec.Attributes!.TacticalIQ01);
        float tier6MeanIq = setup.Config.AwayLineup.Average(spec => spec.Attributes!.TacticalIQ01);
        Assert.True(
            tier1MeanIq > tier6MeanIq + 0.15f,
            $"Expected Tier 1 mean TacticalIQ ({tier1MeanIq:F2}) well above Tier 6 ({tier6MeanIq:F2}).");

        SimulationConfigValidation.Validate(setup.Config, new PitchDimensions());
        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        WorldMatchBridge.RunToFullTime(engine);
        Assert.Equal(MatchPhase.FullTime, engine.Rules.Phase);
    }

    [Fact]
    public void PrepareExhibitionMatch_SupportsHumanLockAndMirrorMatch()
    {
        WorldState world = CreateWorld();
        WorldClub club = world.Clubs.All.First(c => c.Tier == 1);

        WorldMatchSetup setup = WorldMatchBridge.PrepareExhibitionMatch(
            world, club.Id, club.Id, humanEnginePlayerId: 9, halfDurationSeconds: ShortHalfSeconds);

        Assert.Equal(club.Id, setup.HomeClubId);
        Assert.Equal(club.Id, setup.AwayClubId);
        Assert.Equal(9, setup.HumanEnginePlayerId);
        Assert.Equal(9, setup.Config.DesignatedHumanPlayerId);
        Assert.True(setup.HumanIsHome);
        Assert.Equal(setup.HomeShirtPlayers[8], setup.HumanPlayerId);
        SimulationConfigValidation.Validate(setup.Config, new PitchDimensions());
    }

    [Fact]
    public void PrepareExhibitionMatch_RejectsInvalidHumanEnginePlayerId()
    {
        WorldState world = CreateWorld();
        WorldClub home = world.Clubs.All[0];
        WorldClub away = world.Clubs.All[1];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WorldMatchBridge.PrepareExhibitionMatch(world, home.Id, away.Id, humanEnginePlayerId: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WorldMatchBridge.PrepareExhibitionMatch(world, home.Id, away.Id, humanEnginePlayerId: 23));
    }

    [Fact]
    public void Bridge_ExposesClubShortCodesAndKitColors_AcrossMatchPreparationPaths()
    {
        WorldState world = CreateWorld();
        WorldFixture fixture = FirstLeagueFixture(world);
        WorldClub home = world.Clubs[fixture.HomeClubId];
        WorldClub away = world.Clubs[fixture.AwayClubId];

        WorldClubMatchSide side = WorldMatchBridge.PrepareClubSide(world, home.Id);
        Assert.Equal(home.ShortCode, side.ShortCode);
        Assert.Equal(home.PrimaryColor, side.PrimaryColor);
        Assert.Equal(home.SecondaryColor, side.SecondaryColor);

        WorldMatchSetup leagueSetup = WorldMatchBridge.PrepareMatch(world, fixture, halfDurationSeconds: ShortHalfSeconds);
        Assert.Equal(home.ShortCode, leagueSetup.HomeShortCode);
        Assert.Equal(away.ShortCode, leagueSetup.AwayShortCode);
        Assert.Equal(home.PrimaryColor, leagueSetup.HomePrimaryColor);
        Assert.Equal(home.SecondaryColor, leagueSetup.HomeSecondaryColor);
        Assert.Equal(away.PrimaryColor, leagueSetup.AwayPrimaryColor);
        Assert.Equal(away.SecondaryColor, leagueSetup.AwaySecondaryColor);

        WorldMatchSetup exhibition = WorldMatchBridge.PrepareExhibitionMatch(world, home.Id, away.Id, halfDurationSeconds: ShortHalfSeconds);
        Assert.Equal(home.ShortCode, exhibition.HomeShortCode);
        Assert.Equal(away.ShortCode, exhibition.AwayShortCode);
        Assert.Equal(home.PrimaryColor, exhibition.HomePrimaryColor);
        Assert.Equal(home.SecondaryColor, exhibition.HomeSecondaryColor);
        Assert.Equal(away.PrimaryColor, exhibition.AwayPrimaryColor);
        Assert.Equal(away.SecondaryColor, exhibition.AwaySecondaryColor);

        WorldPlayer triallist = world.Players[home.Squad[0]];
        WorldMatchSetup trial = WorldMatchBridge.PrepareTrialMatch(world, home.Id, triallist.Id, halfDurationSeconds: ShortHalfSeconds);
        Assert.Equal(home.ShortCode, trial.HomeShortCode);
        Assert.Equal("RES", trial.AwayShortCode);
        Assert.Equal(home.PrimaryColor, trial.HomePrimaryColor);
        Assert.Equal(home.SecondaryColor, trial.HomeSecondaryColor);
        Assert.Equal(home.SecondaryColor, trial.AwayPrimaryColor);
        Assert.Equal(home.PrimaryColor, trial.AwaySecondaryColor);
    }

    [Fact]
    public void PrepareMatch_PreservesSelectedStrikerOnEngineStrikerShirt()
    {
        WorldState world = CreateWorld();
        WorldFixture fixture = FirstLeagueFixture(world);
        WorldClub home = world.Clubs[fixture.HomeClubId];

        WorldPlayer? striker = null;
        foreach (PlayerId id in home.Squad)
        {
            WorldPlayer candidate = world.Players[id];
            if (candidate.PrimaryPosition == PlayerPosition.ST)
            {
                striker = candidate;
                break;
            }
        }

        Assert.NotNull(striker);
        WorldPlayer bestStriker = striker!;
        foreach (AttributeId attr in AttributeMetadata.All)
        {
            float target = attr == AttributeId.Goalkeeping ? 10f : 96f;
            bestStriker.Attributes.SetCeiling(attr, MathF.Max(target, 20f));
            bestStriker.Attributes.SetCurrent(attr, target);
        }
        bestStriker.Condition01 = 1f;
        bestStriker.MatchSharpness01 = 1f;
        bestStriker.Form.Record(new MatchAppearance(1, 1, 90, 9.1f));
        home.SetManagerTrust(bestStriker.Id, 1.0f);

        SelectedLineup homeLineup = SquadSelector.Select(world, home);
        IReadOnlyList<PlayerPosition> homePositions = Formations.StartingPositions(homeLineup.Formation);

        int selectedSlot = -1;
        for (int i = 0; i < homeLineup.StartingXI.Count; i++)
        {
            if (homeLineup.StartingXI[i] == bestStriker.Id)
            {
                selectedSlot = i;
                break;
            }
        }

        Assert.True(selectedSlot >= 0);
        Assert.Equal(PlayerPosition.ST, homePositions[selectedSlot]);

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, homeLineup, SquadSelector.Select(world, world.Clubs[fixture.AwayClubId]),
            humanPlayerId: bestStriker.Id, halfDurationSeconds: ShortHalfSeconds);

        // Engine shirt #9 (index 8) is the Striker shirt in TeamTacticalCoordinator.
        Assert.Equal(bestStriker.Id, setup.HomeShirtPlayers[8]);
        Assert.Equal(TacticalRole.Striker, setup.Config.HomeLineup![8].Role);
        Assert.Equal(9, setup.HumanEnginePlayerId);

        WorldClubMatchSide clubSide = WorldMatchBridge.PrepareClubSide(world, home.Id);
        Assert.Equal(bestStriker.Id, clubSide.ShirtPlayers[8]);
        Assert.Equal(TacticalRole.Striker, clubSide.Lineup[8].Role);
    }

    private static WorldState CreateWorld(ulong seed = 20261127UL)
    {
        WorldPack pack = WorldPackLoader.Load(WorldPackPaths.ResolveDefaultPack());
        WorldState world = WorldGenerator.Generate(pack, new WorldGenerationOptions { Seed = seed });
        new WorldEcosystem(world).EnsureInitialized();
        return world;
    }

    private static WorldFixture FirstLeagueFixture(WorldState world)
    {
        WorldLeague league = world.Leagues[0];
        for (int index = 0; index < league.Fixtures.Count; index++)
        {
            WorldFixture fixture = league.Fixtures[index];
            if (fixture.Week == WorldCalendar.LeagueFirstHalfFirstWeek) return fixture;
        }

        throw new InvalidOperationException("The generated world has no first-week league fixture.");
    }
}
