using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.Core;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Stage C5 exit-gate tests for <see cref="MatchSimulationEngine.QueueSubstitution"/>:
/// tick-for-tick replay determinism with mid-match substitutions, dead-ball stoppage execution,
/// 5-sub cap, and human controller lock bind/unbind across sub-in and sub-off.
/// </summary>
public sealed class SubstitutionEngineTests
{
    [Fact]
    public void MidMatchSubstitutions_ReplayDeterministically_TickForTick()
    {
        (int scoreA, int awayA, int subsA, float ballXA, float ballZA, int subMinCountA) = RunDeterministicMatchWithSubs(seed: 91042UL);
        (int scoreB, int awayB, int subsB, float ballXB, float ballZB, int subMinCountB) = RunDeterministicMatchWithSubs(seed: 91042UL);

        Assert.Equal(scoreA, scoreB);
        Assert.Equal(awayA, awayB);
        Assert.Equal(subsA, subsB);
        Assert.True(subsA >= 2, $"Expected at least 2 executed substitutions, got {subsA}.");
        Assert.Equal(ballXA, ballXB);
        Assert.Equal(ballZA, ballZB);
        Assert.Equal(subMinCountA, subMinCountB);
    }

    private static (int HomeScore, int AwayScore, int SubCount, float BallX, float BallZ, int TrackedPlayers)
        RunDeterministicMatchWithSubs(ulong seed)
    {
        var config = new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 30f
        };
        var engine = new MatchSimulationEngine(config);

        bool queuedHalfTimeSubs = false;
        int guard = 0;
        while (engine.Rules.Phase != MatchPhase.FullTime && guard++ < 50_000)
        {
            if (!queuedHalfTimeSubs && engine.Rules.Phase == MatchPhase.HalfTime)
            {
                Assert.True(engine.QueueSubstitution(TeamId.Home, 9, new MatchPlayerSpec(
                    Name: "Home Sub Striker",
                    InitialStamina01: 0.98f,
                    ExternalId: 901)));
                Assert.True(engine.QueueSubstitution(TeamId.Away, 10, new MatchPlayerSpec(
                    Name: "Away Sub Winger",
                    InitialStamina01: 0.97f,
                    ExternalId: 902)));
                queuedHalfTimeSubs = true;
            }
            engine.StepTick();
        }

        Assert.Equal(MatchPhase.FullTime, engine.Rules.Phase);
        return (
            engine.Rules.HomeScore,
            engine.Rules.AwayScore,
            engine.ExecutedSubstitutions.Count,
            engine.Ball.Position.X,
            engine.Ball.Position.Z,
            engine.PlayerStats.Players.Count);
    }

    [Fact]
    public void QueueSubstitution_EnforcesMaxFivePerTeam_AndRejectsDuplicateShirt()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 12345UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 20f
        });

        // Duplicate shirt rejected while pending.
        Assert.True(engine.QueueSubstitution(TeamId.Home, 9, new MatchPlayerSpec(Name: "Sub 1")));
        Assert.False(engine.QueueSubstitution(TeamId.Home, 9, new MatchPlayerSpec(Name: "Sub Dup")));

        // Queue remaining 4 subs up to the cap of 5.
        Assert.True(engine.QueueSubstitution(TeamId.Home, 10, new MatchPlayerSpec(Name: "Sub 2")));
        Assert.True(engine.QueueSubstitution(TeamId.Home, 11, new MatchPlayerSpec(Name: "Sub 3")));
        Assert.True(engine.QueueSubstitution(TeamId.Home, 8, new MatchPlayerSpec(Name: "Sub 4")));
        Assert.True(engine.QueueSubstitution(TeamId.Home, 7, new MatchPlayerSpec(Name: "Sub 5")));

        // 6th sub must be rejected.
        Assert.False(engine.QueueSubstitution(TeamId.Home, 6, new MatchPlayerSpec(Name: "Sub 6")));
        Assert.Equal(5, engine.PendingSubstitutionsCount);

        // Away team still has its own independent 5-sub allowance.
        Assert.True(engine.QueueSubstitution(TeamId.Away, 9, new MatchPlayerSpec(Name: "Away Sub 1")));
    }

    [Fact]
    public void HumanSubstitution_BindsOnSubIn_AndUnbindsOnSubOff()
    {
        // Case A: Human starts on bench (DesignatedHumanPlayerId == null), subs in at half-time.
        var benchEngine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 54321UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 20f,
            DesignatedHumanPlayerId = null
        });
        Assert.Null(benchEngine.ActiveHumanPlayerId);
        Assert.Null(benchEngine.LockedHumanController);

        bool queuedIn = false;
        int guard = 0;
        while (benchEngine.Rules.Phase != MatchPhase.FullTime && guard++ < 40_000)
        {
            if (!queuedIn && benchEngine.Rules.Phase == MatchPhase.HalfTime)
            {
                Assert.True(benchEngine.QueueSubstitution(TeamId.Home, 9, new MatchPlayerSpec(
                    Name: "Human Sub",
                    InitialStamina01: 1.0f,
                    IsHuman: true,
                    ExternalId: 777)));
                queuedIn = true;
            }
            benchEngine.StepTick();
        }

        Assert.Single(benchEngine.ExecutedSubstitutions);
        MatchSubstitutionEvent subIn = benchEngine.ExecutedSubstitutions[0];
        Assert.True(subIn.IncomingIsHuman);
        Assert.Equal(subIn.IncomingPlayerId, benchEngine.ActiveHumanPlayerId);
        Assert.NotNull(benchEngine.LockedHumanController);
        Assert.Equal(subIn.IncomingPlayerId, benchEngine.LockedHumanController!.LockedPlayerId);

        MatchPlayerPerformance? outPerf = benchEngine.PlayerStats.Get(subIn.OutgoingPlayerId);
        MatchPlayerPerformance? inPerf = benchEngine.PlayerStats.Get(subIn.IncomingPlayerId);
        Assert.NotNull(outPerf);
        Assert.NotNull(inPerf);
        Assert.True(outPerf!.IsStarter);
        Assert.NotNull(outPerf.MinuteExited);
        Assert.False(inPerf!.IsStarter);
        Assert.True(inPerf.MinuteEntered > 0f);
        Assert.Equal(777, inPerf.ExternalId);

        // Case B: Human starts in XI (#9), gets subbed off at half-time.
        var starterEngine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 54321UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 20f,
            DesignatedHumanPlayerId = 9
        });
        Assert.Equal(9, starterEngine.ActiveHumanPlayerId);

        bool queuedOut = false;
        guard = 0;
        while (starterEngine.Rules.Phase != MatchPhase.FullTime && guard++ < 40_000)
        {
            if (!queuedOut && starterEngine.Rules.Phase == MatchPhase.HalfTime)
            {
                Assert.True(starterEngine.QueueSubstitution(TeamId.Home, 9, new MatchPlayerSpec(
                    Name: "AI Replacement",
                    InitialStamina01: 1.0f,
                    IsHuman: false)));
                queuedOut = true;
            }
            starterEngine.StepTick();
        }

        Assert.Null(starterEngine.ActiveHumanPlayerId);
        Assert.True(starterEngine.LockedHumanController!.IsSpectatorMode);
    }
}
