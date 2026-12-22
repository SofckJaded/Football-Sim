using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FootballSim;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.Core;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Career;

/// <summary>
/// W7 gate tests for the live matchday handoff: a career matchday prepared by the session, played in the real
/// 60 Hz engine through the bridge, committed back into the career, applied by the next advance (standings,
/// stats, condition and the growth tick) and autosaved/reloaded.
/// </summary>
public sealed class CareerLiveMatchTests
{
    [Fact]
    public void CareerMatchday_PlayedInTheRealEngine_IsAppliedToTheWorldAndCareer()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerAdvanceResult matchday = CareerTestHarness.AdvanceUntil(
            session, result => result.Kind == CareerEventKind.HumanMatchday);
        WorldFixture fixture = matchday.Fixture!;
        WorldClub club = session.HumanClub!;
        WorldLeague league = session.World.LeagueForTier(club.Tier);
        int playedBefore = StandingsCalculator.Calculate(league).Sum(row => row.Played);
        int appearancesBefore = session.HumanPlayer.CurrentSeason.Appearances;
        int formCountBefore = session.HumanPlayer.Form.Appearances.Count;
        var attributesBefore = new float[18];
        for (int attribute = 0; attribute < attributesBefore.Length; attribute++)
        {
            attributesBefore[attribute] = session.HumanPlayer.Attributes.Current((AttributeId)attribute);
        }

        // Prepare the natural lineup (no forced-starter workaround). If the 17-year-old starts on the bench,
        // bring him on via the Stage C5 engine substitution queue at half-time so the live match tests his line.
        WorldMatchSetup setup = session.PrepareHumanLiveMatchSetup(halfDurationSeconds: 20f);
        Assert.Equal(fixture.Id, setup.FixtureId);
        Assert.True(setup.IsCupTie == fixture.IsCupTie);

        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        if (setup.HumanStartsOnBench)
        {
            TeamId humanTeam = setup.HumanIsHome ? TeamId.Home : TeamId.Away;
            IReadOnlyList<PlayerId> benchIds = setup.HumanIsHome ? setup.HomeBenchPlayers : setup.AwayBenchPlayers;
            IReadOnlyList<MatchPlayerSpec> benchSpecs = setup.HumanIsHome ? setup.HomeBenchSpecs : setup.AwayBenchSpecs;
            int idx = -1;
            for (int i = 0; i < benchIds.Count; i++)
                if (benchIds[i] == session.HumanPlayerId) { idx = i; break; }
            Assert.True(idx >= 0, "Bench human must be present in the setup's bench list.");
            Assert.True(engine.QueueSubstitution(humanTeam, outgoingShirtNumber: 9, benchSpecs[idx]));
        }

        WorldMatchBridge.RunToFullTime(engine);
        Assert.Equal(MatchPhase.FullTime, engine.Rules.Phase);

        CareerMatchResult result = session.CommitHumanLiveMatchEngine(engine, setup);
        Assert.Equal(fixture.Id, result.FixtureId);
        Assert.NotNull(result.HumanLine);
        Assert.InRange(result.HumanLine!.Rating, 4.0f, 10.0f);
        Assert.True(result.HumanLine.Minutes > 0);

        // The result is only queued: the world is untouched until the next advance applies it.
        Assert.False(fixture.IsPlayed);
        Assert.True(session.HasQueuedMatchResult);
        Assert.False(session.CanSave);

        session.AdvanceToNextEventOrMatchday();

        Assert.True(fixture.IsPlayed);
        Assert.Equal(result.HomeGoals, fixture.HomeGoals);
        Assert.Equal(result.AwayGoals, fixture.AwayGoals);
        int playedAfter = StandingsCalculator.Calculate(league).Sum(row => row.Played);
        Assert.True(playedAfter > playedBefore, "The live match must appear in the league table.");

        // Appearance, condition and the growth tick all see the match.
        Assert.True(session.HumanPlayer.CurrentSeason.Appearances > appearancesBefore);
        Assert.True(session.HumanPlayer.CurrentSeason.MinutesPlayed >= result.HumanLine.Minutes);
        // After the week finishes, inter-week rest recovery lifts condition above raw post-whistle exhaustion
        // (while staying in valid 0..1 bounds and respecting any cup tie played in the same week).
        Assert.InRange(session.HumanPlayer.Condition01, 0.02f, 1f);
        Assert.True(session.HumanPlayer.Form.Appearances.Count > formCountBefore);

        // One growth tick ran for the week (match minutes accelerate skill growth); at least one current value
        // must have moved, and no attribute may leave its valid range.
        bool anyAttributeMoved = false;
        for (int attribute = 0; attribute < attributesBefore.Length; attribute++)
        {
            float after = session.HumanPlayer.Attributes.Current((AttributeId)attribute);
            Assert.InRange(after, 1f, 99f);
            if (MathF.Abs(after - attributesBefore[attribute]) > 0.0001f) anyAttributeMoved = true;
        }

        Assert.True(anyAttributeMoved, "The weekly growth tick should have moved at least one attribute.");
        Assert.True(session.CanSave);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void CareerMatchday_SaveAndReload_ContinuesIdentically()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerTestHarness.AdvanceUntil(session, result => result.Kind == CareerEventKind.HumanMatchday);
        WorldMatchSetup setup = session.PrepareHumanLiveMatchSetup(15f);
        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        var director = new MatchSubstitutionDirector(session.World, setup);
        WorldMatchBridge.RunToFullTime(engine, director);
        session.CommitHumanLiveMatchEngine(engine, setup);
        session.AdvanceToNextEventOrMatchday();

        string beforeSave = CareerTestHarness.Fingerprint(session);
        string path = Path.Combine(Path.GetTempPath(), $"career-w7-{Guid.NewGuid():N}.json");
        try
        {
            SaveManager.Save(session, path);
            Assert.True(File.Exists(path));

            CareerSession reloaded = SaveManager.Load(path);
            Assert.Equal(session.HumanPlayerId, reloaded.HumanPlayerId);
            Assert.Equal(beforeSave, CareerTestHarness.Fingerprint(reloaded));
            Assert.True(reloaded.CanSave);

            // Both careers then advance the same two weeks with the same handling and must stay identical.
            CareerTestHarness.AdvanceWeeks(session, 2);
            CareerTestHarness.AdvanceWeeks(reloaded, 2);
            Assert.Equal(CareerTestHarness.Fingerprint(session), CareerTestHarness.Fingerprint(reloaded));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void BenchStart_RealSubstitution_BringsHumanOntoPitchWithoutForcedStarter()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerTestHarness.AdvanceUntil(session, result => result.Kind == CareerEventKind.HumanMatchday);

        WorldMatchSetup setup = session.PrepareHumanLiveMatchSetup(15f);
        Assert.NotEmpty(setup.HomeBenchPlayers);
        Assert.NotEmpty(setup.AwayBenchPlayers);
        Assert.Equal(setup.HomeBenchPlayers.Count, setup.HomeBenchSpecs.Count);
        Assert.Equal(setup.AwayBenchPlayers.Count, setup.AwayBenchSpecs.Count);

        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        if (setup.HumanStartsOnBench)
        {
            Assert.Null(setup.HumanEnginePlayerId);
            Assert.Null(engine.ActiveHumanPlayerId);
            TeamId team = setup.HumanIsHome ? TeamId.Home : TeamId.Away;
            IReadOnlyList<PlayerId> benchIds = setup.HumanIsHome ? setup.HomeBenchPlayers : setup.AwayBenchPlayers;
            IReadOnlyList<MatchPlayerSpec> benchSpecs = setup.HumanIsHome ? setup.HomeBenchSpecs : setup.AwayBenchSpecs;
            int idx = -1;
            for (int i = 0; i < benchIds.Count; i++)
                if (benchIds[i] == session.HumanPlayerId) { idx = i; break; }
            Assert.True(idx >= 0);
            Assert.True(engine.QueueSubstitution(team, outgoingShirtNumber: 9, benchSpecs[idx]));
        }

        WorldMatchBridge.RunToFullTime(engine);
        CareerMatchResult result = session.CommitHumanLiveMatchEngine(engine, setup);
        Assert.NotNull(result.HumanLine);
        Assert.Equal(session.HumanPlayerId, result.HumanLine!.PlayerId);
        Assert.True(result.HumanLine.Minutes > 0);
    }

    [Fact]
    public void DiscardingALiveMatch_LeavesTheCareerSavableAndUnchanged()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerTestHarness.AdvanceUntil(session, result => result.Kind == CareerEventKind.HumanMatchday);
        string before = CareerTestHarness.Fingerprint(session);

        session.PrepareHumanLiveMatchSetup(10f);
        Assert.False(session.CanSave);
        Assert.True(session.HasPreparedLiveMatch);
        Assert.Throws<InvalidOperationException>(() => session.AdvanceToNextEventOrMatchday());

        session.DiscardLiveMatch();

        Assert.True(session.CanSave);
        Assert.False(session.HasPreparedLiveMatch);
        Assert.Equal(before, CareerTestHarness.Fingerprint(session));
    }

    [Fact]
    public void CommitWithoutAPreparedMatch_Throws()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerTestHarness.AdvanceUntil(session, result => result.Kind == CareerEventKind.HumanMatchday);

        Assert.Throws<InvalidOperationException>(() =>
        {
            WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
                session.World, session.HumanFixturesThisWeek()[0], halfDurationSeconds: 10f);
            MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
            WorldMatchBridge.RunToFullTime(engine);
            session.CommitHumanLiveMatchEngine(engine, setup);
        });
    }

    [Fact]
    public void PeekPendingEvent_DetectsMatchdayAfterReload_WithoutAdvancingCalendar()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        // Pre-season week 1 has no matchday yet.
        CareerAdvanceResult? preSeason = session.PeekPendingEvent();
        Assert.True(preSeason is null || preSeason.Kind != CareerEventKind.HumanMatchday);

        CareerAdvanceResult matchday = CareerTestHarness.AdvanceUntil(
            session, result => result.Kind == CareerEventKind.HumanMatchday);
        WorldDate dateBefore = session.Date;
        string fingerprintBefore = CareerTestHarness.Fingerprint(session);

        CareerAdvanceResult? peeked = session.PeekPendingEvent();
        Assert.NotNull(peeked);
        Assert.Equal(CareerEventKind.HumanMatchday, peeked!.Kind);
        Assert.Equal(matchday.Fixture!.Id, peeked.Fixture!.Id);
        Assert.Equal(dateBefore, session.Date);
        Assert.Equal(fingerprintBefore, CareerTestHarness.Fingerprint(session));

        // Round-trip through save/load: a newly loaded hub must immediately see the pending matchday.
        string path = Path.Combine(Path.GetTempPath(), $"career-peek-{Guid.NewGuid():N}.json");
        try
        {
            SaveManager.Save(session, path);
            CareerSession reloaded = SaveManager.Load(path);

            CareerAdvanceResult? reloadedPeek = reloaded.PeekPendingEvent();
            Assert.NotNull(reloadedPeek);
            Assert.Equal(CareerEventKind.HumanMatchday, reloadedPeek!.Kind);
            Assert.Equal(matchday.Fixture!.Id, reloadedPeek.Fixture!.Id);
            Assert.Equal(dateBefore, reloaded.Date);
            Assert.Equal(fingerprintBefore, CareerTestHarness.Fingerprint(reloaded));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void WeeklyConditionRecovery_LiftsLowStaminaStarterOutOfFatigueHoleAcrossMatches()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerAdvanceResult matchday = CareerTestHarness.AdvanceUntil(
            session, result => result.Kind == CareerEventKind.HumanMatchday);

        // Simulate a low-stamina starter entering matchday already fatigued at 48% condition.
        WorldPlayer human = session.HumanPlayer;
        human.Condition01 = 0.48f;
        WorldFixture fixture = matchday.Fixture!;

        WorldMatchSetup setup = session.PrepareHumanLiveMatchSetup(halfDurationSeconds: 15f);
        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        WorldMatchBridge.RunToFullTime(engine);
        session.CommitHumanLiveMatchEngine(engine, setup);

        // While a result is queued, PeekPendingEvent returns null until the week resolves.
        Assert.Null(session.PeekPendingEvent());

        CareerAdvanceResult next = session.AdvanceToNextEventOrMatchday();
        Assert.True(fixture.IsPlayed);
        Assert.True(
            human.Condition01 > 0.55f,
            $"Expected 7-day inter-week recovery to lift condition above 48% after the week resolves, got {human.Condition01:P0}.");

        // If the next stop is a matchday, PeekPendingEvent agrees immediately without another advance.
        if (next.Kind == CareerEventKind.HumanMatchday)
        {
            CareerAdvanceResult? peeked = session.PeekPendingEvent();
            Assert.NotNull(peeked);
            Assert.Equal(CareerEventKind.HumanMatchday, peeked!.Kind);
            Assert.Equal(next.Fixture!.Id, peeked.Fixture!.Id);
        }
    }

    [Fact]
    public void TwoPhaseWeek_ApplyMatchdayThenAdvanceWeek_ShowsPostMatchFatigueThenRecoversAndPreservesSaveLoad()
    {
        CareerSession session = CareerTestHarness.CreateCareer();
        CareerAdvanceResult matchday = CareerTestHarness.AdvanceUntil(
            session, result => result.Kind == CareerEventKind.HumanMatchday);
        WorldDate matchWeek = session.Date;
        WorldFixture fixture = matchday.Fixture!;
        int formCountBefore = session.HumanPlayer.Form.Appearances.Count;

        // Phase 1: Quick-sim and apply matchday results without running weekly training/recovery yet.
        session.ResolveHumanMatchViaQuickSim();
        session.ApplyMatchdayResults();

        Assert.True(fixture.IsPlayed);
        Assert.True(session.HasUnfinishedMatchday);
        Assert.False(session.HasQueuedMatchResult);
        Assert.True(session.CanSave);
        Assert.Equal(matchWeek, session.Date);
        Assert.Null(session.PeekPendingEvent());
        Assert.True(session.HumanPlayer.Form.Appearances.Count >= formCountBefore);

        float postMatchCondition = session.HumanPlayer.Condition01;
        // Player can change training focus during the post-match pause before advancing the week.
        session.SetTrainingFocus(TrainingFocus.RecoveryAndLight);

        // Save and reload right in the Post-Match Recovery state: both sessions must advance identically.
        string path = Path.Combine(Path.GetTempPath(), $"career-postmatch-{Guid.NewGuid():N}.json");
        try
        {
            SaveManager.Save(session, path);
            CareerSession reloaded = SaveManager.Load(path);

            Assert.True(reloaded.HasUnfinishedMatchday);
            Assert.True(reloaded.CanSave);
            Assert.Equal(matchWeek, reloaded.Date);
            Assert.Null(reloaded.PeekPendingEvent());
            Assert.Equal(TrainingFocus.RecoveryAndLight, reloaded.TrainingFocus);
            Assert.Equal(postMatchCondition, reloaded.HumanPlayer.Condition01);

            // Phase 2: Advance Week runs training, 7-day condition recovery, and moves the calendar forward.
            CareerAdvanceResult nextOriginal = session.AdvanceToNextEventOrMatchday();
            CareerAdvanceResult nextReloaded = reloaded.AdvanceToNextEventOrMatchday();

            Assert.False(session.HasUnfinishedMatchday);
            Assert.False(reloaded.HasUnfinishedMatchday);
            Assert.True(session.Date.CompareTo(matchWeek) > 0);
            Assert.Equal(nextOriginal.Kind, nextReloaded.Kind);
            Assert.Equal(nextOriginal.Date, nextReloaded.Date);
            Assert.True(
                session.HumanPlayer.Condition01 >= postMatchCondition,
                $"Expected Advance Week to recover condition from {postMatchCondition:P0}, got {session.HumanPlayer.Condition01:P0}.");
            Assert.Equal(CareerTestHarness.Fingerprint(session), CareerTestHarness.Fingerprint(reloaded));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
