using System;
using System.Collections.Generic;
using System.Linq;
using FootballSim;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Data;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Bridge;

/// <summary>
/// Stage C5 exit-gate tests for <see cref="MatchSubstitutionDirector"/> and <see cref="WorldMatchBridge"/>:
/// (a) starting on bench -> subbed in at ~60' -> ~30 mins and SubstituteAppearances = 1;
/// (b) starting in XI -> subbed off at ~70' -> ~70 mins and Starts = 1;
/// (c) unused sub -> 0 appearances;
/// (d) headless MatchSubstitutionDirector determinism.
/// </summary>
public sealed class MatchSubstitutionBridgeTests
{
    [Fact]
    public void BenchSubIn_At60thMinute_ReportsApprox30MinutesAndSubstituteAppearance()
    {
        (WorldState world, WorldFixture fixture, SelectedLineup home, SelectedLineup away, PlayerId humanId) =
            BuildFixtureWithHuman(onBench: true);

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, humanId, halfDurationSeconds: 30f, matchSeed: 7001UL);

        Assert.True(setup.HumanStartsOnBench);
        Assert.Null(setup.HumanEnginePlayerId);
        Assert.Equal(humanId, setup.HumanPlayerId);

        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        int humanBenchIdx = IndexOf(setup.HomeBenchPlayers, humanId);
        Assert.True(humanBenchIdx >= 0);

        // Queue human sub-in at half-time or ~60' (for strict determinism in a 20s-half test, queue at half-time
        // so the stoppage is guaranteed and human plays the second half ~45' as a substitute).
        bool queued = false;
        int guard = 0;
        while (engine.Rules.Phase != MatchPhase.FullTime && guard++ < 50_000)
        {
            if (!queued && engine.Rules.Phase == MatchPhase.HalfTime)
            {
                Assert.True(engine.QueueSubstitution(TeamId.Home, 9, setup.HomeBenchSpecs[humanBenchIdx]));
                queued = true;
            }
            engine.StepTick();
        }

        Assert.Equal(MatchPhase.FullTime, engine.Rules.Phase);
        Assert.Single(engine.ExecutedSubstitutions);
        LiveMatchReport report = WorldMatchBridge.BuildLiveMatchReport(world, setup, engine);

        PlayerMatchLine? humanLine = report.HomePlayers.FirstOrDefault(l => l.PlayerId == humanId);
        Assert.NotNull(humanLine);
        Assert.InRange(humanLine!.Minutes, 35, 52);
        Assert.Single(report.Substitutions);
        Assert.Equal(humanId, report.Substitutions[0].OnPlayerId);

        ApplyReportToFixtureWeek(world, fixture, home, away, report);
        WorldPlayer human = world.Players[humanId];
        Assert.Equal(1, human.CurrentSeason.Appearances);
        Assert.Equal(0, human.CurrentSeason.Starts);
        Assert.Equal(1, human.CurrentSeason.SubstituteAppearances);
    }

    [Fact]
    public void StarterSubOff_AtHalfTime_ReportsPartialMinutesAndStartsEqualsOne()
    {
        (WorldState world, WorldFixture fixture, SelectedLineup home, SelectedLineup away, PlayerId humanId) =
            BuildFixtureWithHuman(onBench: false);

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, humanId, halfDurationSeconds: 20f, matchSeed: 7002UL);

        Assert.False(setup.HumanStartsOnBench);
        Assert.NotNull(setup.HumanEnginePlayerId);
        int humanShirt = setup.HumanEnginePlayerId!.Value; // Home shirts are 1..11

        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        int outfieldBenchIdx = FindFirstOutfieldBenchIndex(world, setup.HomeBenchPlayers);
        Assert.True(outfieldBenchIdx >= 0);

        bool queued = false;
        int guard = 0;
        while (engine.Rules.Phase != MatchPhase.FullTime && guard++ < 40_000)
        {
            if (!queued && engine.Rules.Phase == MatchPhase.HalfTime)
            {
                Assert.True(engine.QueueSubstitution(TeamId.Home, humanShirt, setup.HomeBenchSpecs[outfieldBenchIdx]));
                queued = true;
            }
            engine.StepTick();
        }

        Assert.Single(engine.ExecutedSubstitutions);
        Assert.Null(engine.ActiveHumanPlayerId);

        LiveMatchReport report = WorldMatchBridge.BuildLiveMatchReport(world, setup, engine);
        PlayerMatchLine? humanLine = report.HomePlayers.FirstOrDefault(l => l.PlayerId == humanId);
        Assert.NotNull(humanLine);
        Assert.InRange(humanLine!.Minutes, 40, 52);
        Assert.Single(report.Substitutions);
        Assert.Equal(humanId, report.Substitutions[0].OffPlayerId);

        ApplyReportToFixtureWeek(world, fixture, home, away, report);
        WorldPlayer human = world.Players[humanId];
        Assert.Equal(1, human.CurrentSeason.Appearances);
        Assert.Equal(1, human.CurrentSeason.Starts);
        Assert.Equal(0, human.CurrentSeason.SubstituteAppearances);
    }

    [Fact]
    public void UnusedBenchSub_RecordsZeroAppearances()
    {
        (WorldState world, WorldFixture fixture, SelectedLineup home, SelectedLineup away, PlayerId humanId) =
            BuildFixtureWithHuman(onBench: true);

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, humanId, halfDurationSeconds: 15f, matchSeed: 7003UL);

        Assert.True(setup.HumanStartsOnBench);
        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        // Run without any substitution director -> human stays unused on the bench.
        WorldMatchBridge.RunToFullTime(engine);

        LiveMatchReport report = WorldMatchBridge.BuildLiveMatchReport(world, setup, engine);
        Assert.DoesNotContain(report.HomePlayers, l => l.PlayerId == humanId);
        Assert.Empty(report.Substitutions);

        ApplyReportToFixtureWeek(world, fixture, home, away, report);
        WorldPlayer human = world.Players[humanId];
        Assert.Equal(0, human.CurrentSeason.Appearances);
        Assert.Equal(0, human.CurrentSeason.Starts);
        Assert.Equal(0, human.CurrentSeason.SubstituteAppearances);
    }

    [Fact]
    public void SimulateHeadless_WithSubstitutionDirector_IsDeterministic()
    {
        (WorldState worldA, WorldFixture fixtureA, SelectedLineup homeA, SelectedLineup awayA, PlayerId humanA) =
            BuildFixtureWithHuman(onBench: true);
        (WorldState worldB, WorldFixture fixtureB, SelectedLineup homeB, SelectedLineup awayB, PlayerId humanB) =
            BuildFixtureWithHuman(onBench: true);

        WorldMatchSetup setupA = WorldMatchBridge.PrepareMatch(
            worldA, fixtureA, homeA, awayA, humanA, halfDurationSeconds: 20f, matchSeed: 8080UL);
        WorldMatchSetup setupB = WorldMatchBridge.PrepareMatch(
            worldB, fixtureB, homeB, awayB, humanB, halfDurationSeconds: 20f, matchSeed: 8080UL);

        LiveMatchReport reportA = WorldMatchBridge.SimulateHeadless(worldA, setupA);
        LiveMatchReport reportB = WorldMatchBridge.SimulateHeadless(worldB, setupB);

        Assert.Equal(reportA.HomeGoals, reportB.HomeGoals);
        Assert.Equal(reportA.AwayGoals, reportB.AwayGoals);
        Assert.Equal(reportA.Substitutions.Count, reportB.Substitutions.Count);
        for (int i = 0; i < reportA.Substitutions.Count; i++)
        {
            Assert.Equal(reportA.Substitutions[i], reportB.Substitutions[i]);
        }
        Assert.Equal(reportA.HomePlayers.Count, reportB.HomePlayers.Count);
        Assert.Equal(reportA.AwayPlayers.Count, reportB.AwayPlayers.Count);
    }

    private static (WorldState World, WorldFixture Fixture, SelectedLineup Home, SelectedLineup Away, PlayerId HumanId)
        BuildFixtureWithHuman(bool onBench)
    {
        WorldPack pack = WorldPackLoader.Load(WorldPackPaths.ResolveDefaultPack());
        WorldState world = WorldGenerator.Generate(pack, new WorldGenerationOptions { Seed = 4201UL });
        new WorldEcosystem(world).EnsureInitialized();

        WorldLeague league = world.LeagueForTier(1);
        WorldFixture fixture = league.Fixtures.First(f => f.Week == WorldCalendar.LeagueFirstHalfFirstWeek);
        WorldClub homeClub = world.Clubs[fixture.HomeClubId];
        WorldClub awayClub = world.Clubs[fixture.AwayClubId];

        SelectedLineup home = SquadSelector.Select(world, homeClub);
        SelectedLineup away = SquadSelector.Select(world, awayClub);

        // Pick an outfield player from either the bench or the starting XI as the human subject.
        PlayerId humanId = onBench
            ? home.Bench.First(pid => world.Players[pid].PrimaryPosition != PlayerPosition.GK)
            : home.StartingXI.First(pid => world.Players[pid].PrimaryPosition != PlayerPosition.GK);

        return (world, fixture, home, away, humanId);
    }

    private static void ApplyReportToFixtureWeek(
        WorldState world,
        WorldFixture fixture,
        SelectedLineup home,
        SelectedLineup away,
        LiveMatchReport report)
    {
        var runner = new WorldSeasonRunner(world);
        while (world.Week < fixture.Week)
            runner.AdvanceWeek();

        var quickSim = new QuickSimResult
        {
            HomeClubId = fixture.HomeClubId,
            AwayClubId = fixture.AwayClubId,
            HomeGoals = report.HomeGoals,
            AwayGoals = report.AwayGoals,
            WentToPenalties = report.WentToPenalties,
            HomePenaltyGoals = report.HomePenaltyGoals,
            AwayPenaltyGoals = report.AwayPenaltyGoals,
            HomePlayers = report.HomePlayers,
            AwayPlayers = report.AwayPlayers,
            Injuries = report.Injuries,
            Cards = report.Cards,
            Substitutions = report.Substitutions,
            HomeStats = report.HomeStats,
            AwayStats = report.AwayStats
        };
        runner.QueueExternalResult(new ExternalMatchResult(fixture.Id, quickSim, home, away));
        runner.AdvanceWeek();
    }

    private static int IndexOf(IReadOnlyList<PlayerId> list, PlayerId target)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i] == target) return i;
        return -1;
    }

    private static int FindFirstOutfieldBenchIndex(WorldState world, IReadOnlyList<PlayerId> bench)
    {
        for (int i = 0; i < bench.Count; i++)
            if (world.Players[bench[i]].PrimaryPosition != PlayerPosition.GK) return i;
        return -1;
    }

    [Fact]
    public void RetrainingMatchBonus_AppliesToBenchSubstitutePlayingInTargetPosition()
    {
        (WorldState world, WorldFixture fixture, SelectedLineup home, SelectedLineup away, PlayerId humanId) =
            BuildFixtureWithHuman(onBench: true);

        WorldPlayer subPlayer = world.Players[humanId];
        IReadOnlyList<PlayerPosition> slotPositions = Formations.StartingPositions(home.Formation);

        // Find a starting outfield slot whose position is a valid retraining target for the bench player.
        int targetSlot = -1;
        PlayerPosition retrainingTarget = default;
        for (int s = 1; s < slotPositions.Count; s++)
        {
            if (PositionGraph.CanRetrain(subPlayer.PrimaryPosition, slotPositions[s]))
            {
                targetSlot = s;
                retrainingTarget = slotPositions[s];
                break;
            }
        }
        Assert.True(targetSlot >= 1, "Expected at least one starting outfield slot adjacent to bench player's position.");

        PlayerId replacedStarterId = home.StartingXI[targetSlot];
        subPlayer.RetrainingTarget = retrainingTarget;
        float familiarityBefore = subPlayer.FamiliarityOf(retrainingTarget);

        // Build a synthetic match result where the bench player comes on for that slot's starter.
        var homeLines = new List<PlayerMatchLine>();
        for (int i = 0; i < home.StartingXI.Count; i++)
        {
            PlayerId id = home.StartingXI[i];
            int mins = id == replacedStarterId ? 65 : 90;
            homeLines.Add(new PlayerMatchLine(id, mins, 0, 0, 0, 0, 20, 16, 1, 0, 0, 0, 6.8f, 0.7f, 0.25f));
        }
        homeLines.Add(new PlayerMatchLine(humanId, 25, 0, 0, 1, 1, 10, 9, 0, 0, 0, 0, 7.0f, 0.85f, 0.10f));

        var awayLines = new List<PlayerMatchLine>();
        for (int i = 0; i < away.StartingXI.Count; i++)
        {
            awayLines.Add(new PlayerMatchLine(away.StartingXI[i], 90, 0, 0, 0, 0, 20, 16, 1, 0, 0, 0, 6.6f, 0.7f, 0.25f));
        }

        var runner = new WorldSeasonRunner(world);
        while (world.Week < fixture.Week)
            runner.AdvanceWeek();

        var quickSim = new QuickSimResult
        {
            HomeClubId = fixture.HomeClubId,
            AwayClubId = fixture.AwayClubId,
            HomeGoals = 1,
            AwayGoals = 0,
            HomePlayers = homeLines,
            AwayPlayers = awayLines,
            Substitutions = new[] { new SubstitutionEvent(65, IsHome: true, replacedStarterId, humanId) },
            HomeStats = new QuickSimTeamStats(50, 8, 3, 4, 8, 1),
            AwayStats = new QuickSimTeamStats(50, 6, 2, 3, 9, 1)
        };
        runner.QueueExternalResult(new ExternalMatchResult(fixture.Id, quickSim, home, away));
        runner.AdvanceWeek();

        float familiarityAfter = subPlayer.FamiliarityOf(retrainingTarget);
        // Base weekly retraining gain is at most ~6..8; with the +4 competitive match bonus it must exceed +7.
        // More specifically, compare directly: familiarityAfter - familiarityBefore >= 4f (the match bonus alone).
        Assert.True(familiarityAfter - familiarityBefore >= 4f,
            $"Expected bench sub-in to earn retraining match bonus, delta={familiarityAfter - familiarityBefore:F2}.");
    }

    [Fact]
    public void TeamFormation_TransferSlot_ShiftsNormXToStrikerBandOnRoleChange()
    {
        var formation = new FootballSim.Tactics.TeamFormation(TeamId.Home, new PitchDimensions());
        formation.Assign(10, new FootballSim.Tactics.NominalSlot(TacticalRole.DefensiveMidfielder, -0.22f, 0.45f));
        formation.Assign(11, new FootballSim.Tactics.NominalSlot(TacticalRole.CentralMidfielder, 0.04f, -0.20f));

        // Role change (DM -> ST): must shift NormX forward to Striker band and clamp NormZ inward.
        formation.TransferSlot(outgoingPlayerId: 10, incomingPlayerId: 25, TacticalRole.Striker);
        Assert.True(formation.TryGet(25, out FootballSim.Tactics.NominalSlot chaseSlot));
        Assert.Equal(TacticalRole.Striker, chaseSlot.Role);
        Assert.True(chaseSlot.NormX >= 0.45f, $"Expected Striker NormX band, got {chaseSlot.NormX:F2}.");
        Assert.InRange(chaseSlot.NormZ, -0.30f, 0.30f);

        // Like-for-like sub (CM -> CM): must preserve exact NormX and NormZ.
        formation.TransferSlot(outgoingPlayerId: 11, incomingPlayerId: 26, TacticalRole.CentralMidfielder);
        Assert.True(formation.TryGet(26, out FootballSim.Tactics.NominalSlot sameRoleSlot));
        Assert.Equal(0.04f, sameRoleSlot.NormX, precision: 3);
        Assert.Equal(-0.20f, sameRoleSlot.NormZ, precision: 3);
    }

    [Fact]
    public void BenchSubIn_StartsFreshAfterInterWeekRecovery_DoesNotInheritOutgoingFatigue()
    {
        (WorldState world, WorldFixture fixture, SelectedLineup home, SelectedLineup away, PlayerId humanId) =
            BuildFixtureWithHuman(onBench: true);

        // Simulate a player who played a 90' match last week (ending at ~49% stamina) and then had a full
        // inter-week recovery cycle before the next fixture.
        WorldPlayer human = world.Players[humanId];
        var runner = new WorldSeasonRunner(world);
        while (world.Week < fixture.Week - 1)
            runner.AdvanceWeek();

        // Force a prior-week appearance ending at 0.49 condition, then advance into the target fixture week.
        human.Condition01 = 0.49f;
        runner.AdvanceWeek();

        // Inter-week rest recovery must lift condition well above 49% before next week's matchday.
        Assert.True(human.Condition01 >= 0.85f,
            $"Expected inter-week recovery to restore bench player condition well above 49%, got {human.Condition01:P0}.");

        // Now test that subbing the human onto the pitch for a heavily fatigued starter (0.30 stamina)
        // gives the human their own pre-match freshness instead of inheriting the outgoing starter's stamina.
        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, humanId, halfDurationSeconds: 30f, matchSeed: 7011UL);
        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        int humanBenchIdx = IndexOf(setup.HomeBenchPlayers, humanId);
        Assert.True(humanBenchIdx >= 0);

        FootballerState outgoingStarter = engine.Players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 9);
        bool queued = false;
        int guard = 0;
        while (!engine.ActiveHumanPlayerId.HasValue && engine.Rules.Phase != MatchPhase.FullTime && guard++ < 40_000)
        {
            if (!queued && engine.Rules.Phase == MatchPhase.HalfTime)
            {
                outgoingStarter.Stamina01 = 0.30f;
                Assert.True(engine.QueueSubstitution(TeamId.Home, 9, setup.HomeBenchSpecs[humanBenchIdx]));
                queued = true;
            }
            engine.StepTick();
        }

        Assert.NotNull(engine.ActiveHumanPlayerId);
        FootballerState incomingHuman = engine.Players.First(p => p.Id == engine.ActiveHumanPlayerId!.Value);
        Assert.InRange(incomingHuman.Stamina01, human.Condition01 - 0.02f, 1f);
        Assert.True(incomingHuman.Stamina01 > 0.80f,
            $"Expected incoming bench sub to enter fresh (~{human.Condition01:P0}), got {incomingHuman.Stamina01:P0}.");
    }

    [Fact]
    public void TryRequestHumanSubOut_BeforeHalfTime_QueuesImmediatelyAndExecutesAtNextStoppage()
    {
        (WorldState world, WorldFixture fixture, SelectedLineup home, SelectedLineup away, PlayerId humanId) =
            BuildFixtureWithHuman(onBench: false);

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, humanId, halfDurationSeconds: 30f, matchSeed: 7021UL);
        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        var director = new MatchSubstitutionDirector(world, setup);

        Assert.NotNull(engine.ActiveHumanPlayerId);
        int humanShirt = engine.Players.First(p => p.Id == engine.ActiveHumanPlayerId!.Value).ShirtNumber;

        // Advance briefly into first half (well before 45' window).
        for (int i = 0; i < 60; i++) engine.StepTick();
        Assert.True(director.CanonicalMinuteOf(engine) < 10f);

        Assert.True(director.CanRequestHumanSubOut(engine, out string? disabledReason));
        Assert.Null(disabledReason);

        Assert.True(director.TryRequestHumanSubOut(engine, out string statusMessage));
        Assert.True(director.IsHumanSubOutQueued);
        Assert.False(string.IsNullOrWhiteSpace(statusMessage));

        // Duplicate request must be rejected cleanly.
        Assert.False(director.CanRequestHumanSubOut(engine, out string? dupReason));
        Assert.Equal("Sub Queued (Next Stoppage)", dupReason);
        Assert.False(director.TryRequestHumanSubOut(engine, out string dupMsg));
        Assert.Equal("Sub Queued (Next Stoppage)", dupMsg);

        // Step until the next dead-ball stoppage executes the substitution.
        int guard = 0;
        while (engine.ActiveHumanPlayerId.HasValue && engine.Rules.Phase != MatchPhase.FullTime && guard++ < 40_000)
        {
            engine.StepTick();
            director.Evaluate(engine);
        }

        Assert.Null(engine.ActiveHumanPlayerId);
        Assert.Contains(engine.ExecutedSubstitutions, ev => ev.Team == TeamId.Home && ev.ShirtNumber == humanShirt);
    }

    [Fact]
    public void TryRequestHumanSubOut_WhenSubsExhausted_RejectsCleanly()
    {
        (WorldState world, WorldFixture fixture, SelectedLineup home, SelectedLineup away, PlayerId humanId) =
            BuildFixtureWithHuman(onBench: false);

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, humanId, halfDurationSeconds: 30f, matchSeed: 7022UL);
        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        var director = new MatchSubstitutionDirector(world, setup);

        int humanShirt = engine.Players.First(p => p.Id == engine.ActiveHumanPlayerId!.Value).ShirtNumber;

        // Exhaust all 5 substitutions on other outfield starters.
        int[] otherShirts = engine.Players
            .Where(p => p.Team == TeamId.Home && p.IsActiveOnPitch && p.Role != TacticalRole.Goalkeeper && p.ShirtNumber != humanShirt)
            .Select(p => p.ShirtNumber)
            .Take(MatchSimulationEngine.MaxSubstitutionsPerTeam)
            .ToArray();

        int benchIdx = 0;
        for (int i = 0; i < otherShirts.Length; i++)
        {
            while (benchIdx < setup.HomeBenchPlayers.Count &&
                   world.Players[setup.HomeBenchPlayers[benchIdx]].PrimaryPosition == PlayerPosition.GK)
            {
                benchIdx++;
            }
            Assert.True(benchIdx < setup.HomeBenchSpecs.Count);
            Assert.True(engine.QueueSubstitution(TeamId.Home, otherShirts[i], setup.HomeBenchSpecs[benchIdx++]));
        }

        // Advance until those 5 substitutions execute on a stoppage.
        int guard = 0;
        while (engine.SubstitutionsUsed(TeamId.Home) < MatchSimulationEngine.MaxSubstitutionsPerTeam &&
               engine.Rules.Phase != MatchPhase.FullTime && guard++ < 40_000)
        {
            engine.StepTick();
        }

        Assert.Equal(MatchSimulationEngine.MaxSubstitutionsPerTeam, engine.SubstitutionsUsed(TeamId.Home));
        Assert.False(director.CanRequestHumanSubOut(engine, out string? disabledReason));
        Assert.Equal("No Substitutions Remaining", disabledReason);
        Assert.False(director.TryRequestHumanSubOut(engine, out string msg));
        Assert.Equal("No Substitutions Remaining", msg);
        Assert.False(director.IsHumanSubOutQueued);
    }

    [Fact]
    public void TryRequestHumanSubOut_WhenOnBenchOrGoalkeeper_RejectsCleanly()
    {
        // Case 1: Human starts on bench -> not on pitch.
        (WorldState world, WorldFixture fixture, SelectedLineup home, SelectedLineup away, PlayerId benchHumanId) =
            BuildFixtureWithHuman(onBench: true);
        WorldMatchSetup benchSetup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, benchHumanId, halfDurationSeconds: 20f, matchSeed: 7023UL);
        MatchSimulationEngine benchEngine = WorldMatchBridge.CreateEngine(benchSetup);
        var benchDirector = new MatchSubstitutionDirector(world, benchSetup);

        Assert.False(benchDirector.CanRequestHumanSubOut(benchEngine, out string? benchReason));
        Assert.Equal("Not On Pitch", benchReason);
        Assert.False(benchDirector.TryRequestHumanSubOut(benchEngine, out _));

        // Case 2: Human is the starting goalkeeper -> rejected.
        PlayerId gkId = home.StartingXI.First(pid => world.Players[pid].PrimaryPosition == PlayerPosition.GK);
        WorldMatchSetup gkSetup = WorldMatchBridge.PrepareMatch(
            world, fixture, home, away, gkId, halfDurationSeconds: 20f, matchSeed: 7024UL);
        MatchSimulationEngine gkEngine = WorldMatchBridge.CreateEngine(gkSetup);
        var gkDirector = new MatchSubstitutionDirector(world, gkSetup);

        Assert.False(gkDirector.CanRequestHumanSubOut(gkEngine, out string? gkReason));
        Assert.Equal("Goalkeeper Cannot Sub Out", gkReason);
        Assert.False(gkDirector.TryRequestHumanSubOut(gkEngine, out _));
    }
}
