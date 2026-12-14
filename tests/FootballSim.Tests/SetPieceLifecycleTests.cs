using System;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Stage SP1 unit & integration tests covering the stoppage sub-state machine
/// (Aftermath -> TransitionJog -> Ready -> RunUp -> None), goal-net containment,
/// deterministic skip cuts, and config validation.
/// </summary>
public sealed class SetPieceLifecycleTests
{
    private const float Dt = SimConstants.FixedDeltaTime;

    [Fact]
    public void GoalScored_EntersAftermath_BallSettlesInNet_ThenTransitionJog_ThenReady()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 101UL,
            PlayersPerTeam = 5,
            HalfDurationSeconds = 600f,
            StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable
        });

        // Transition out of kickoff and drive a shot into Away's goal (+X).
        engine.Rules.StartScenario(10f, MatchPeriod.FirstHalf, 0, 0, "GoalAftermath");
        engine.Ball.Position = new Vector3(engine.Pitch.HalfLength - 0.5f, 1.0f, 0.5f);
        engine.Ball.PreviousPosition = engine.Ball.Position;
        engine.Ball.Velocity = new Vector3(24f, 1.5f, 3.0f);
        engine.Ball.LastTouchedByTeam = TeamId.Home;
        engine.Ball.LastTouchedByPlayerId = 5;

        // Park players away from the ball so nobody intercepts the shot.
        foreach (var p in engine.Players)
            p.Position = new Vector3(0f, 0f, p.Team == TeamId.Home ? -10f : 10f);

        // Step until the goal registers.
        for (int i = 0; i < 15 && engine.Rules.Phase != MatchPhase.GoalScored; i++)
            engine.StepTick();

        Assert.Equal(MatchPhase.GoalScored, engine.Rules.Phase);
        Assert.Equal(StoppageSubPhase.Aftermath, engine.Rules.SubPhase);
        Assert.True(engine.Rules.CanSkipCurrentStoppage);
        Assert.True(engine.Rules.IsPlaySuspended);
        float clockAtGoal = engine.Rules.MatchClockSeconds;

        // Step through Aftermath: ball must remain contained inside the goal net, and clock stays paused.
        bool enteredTransitionJog = false;
        float maxBallX = engine.Pitch.HalfLength + engine.Pitch.GoalDepth + 0.05f;
        for (int i = 0; i < 240; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.Aftermath)
            {
                Assert.True(engine.Ball.Position.X <= maxBallX,
                    $"Ball escaped back net during Aftermath: X={engine.Ball.Position.X:F2} > {maxBallX:F2}");
                Assert.True(MathF.Abs(engine.Ball.Position.Z) <= engine.Pitch.HalfGoalWidth + 0.05f,
                    $"Ball escaped side net during Aftermath: Z={engine.Ball.Position.Z:F2}");
            }
            if (engine.Rules.SubPhase == StoppageSubPhase.TransitionJog)
            {
                enteredTransitionJog = true;
                break;
            }
        }

        Assert.True(enteredTransitionJog, "Goal Aftermath did not transition into TransitionJog");
        Assert.Equal(clockAtGoal, engine.Rules.MatchClockSeconds, 4);

        // Step through TransitionJog until Ready (either organic arrival or ceiling).
        bool reachedReady = false;
        for (int i = 0; i < 400; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.Ready)
            {
                reachedReady = true;
                break;
            }
        }

        Assert.True(reachedReady, "TransitionJog did not reach Ready");
        Assert.Equal(RestartKind.Kickoff, engine.Rules.ActiveRestart);
        Assert.Equal(TeamId.Away, engine.Rules.RestartTeam);
        Assert.False(engine.Rules.IsPlaySuspended);
    }

    [Fact]
    public void RequestSkipStoppage_CutsCleanlyFromAftermathAndTransitionJog_WithZeroResidualVelocity()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 202UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 600f,
            StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable
        });

        // Trigger a throw-in.
        engine.Rules.StartScenario(25f, MatchPeriod.FirstHalf, 0, 0, "ThrowInSkip");
        engine.Ball.Position = new Vector3(12f, 0.11f, engine.Pitch.HalfWidth + 1.0f);
        engine.Ball.PreviousPosition = new Vector3(12f, 0.11f, engine.Pitch.HalfWidth - 0.5f);
        engine.Ball.Velocity = new Vector3(2f, 0f, 5f);
        engine.Ball.LastTouchedByTeam = TeamId.Away;
        engine.Ball.LastTouchedByPlayerId = 15;

        engine.StepTick();
        Assert.Equal(MatchPhase.ThrowIn, engine.Rules.Phase);
        Assert.Equal(StoppageSubPhase.Aftermath, engine.Rules.SubPhase);
        Assert.True(engine.Rules.CanSkipCurrentStoppage);
        Assert.Equal(0, engine.Rules.StoppageTransitionCutCount);

        // Skip directly from Aftermath to Ready.
        Assert.True(engine.RequestSkipStoppage());
        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);
        Assert.Equal(1, engine.Rules.StoppageTransitionCutCount);
        Assert.False(engine.Rules.CanSkipCurrentStoppage);
        Assert.False(engine.RequestSkipStoppage());

        // Zero residual velocity on ball and all active players.
        Assert.Equal(Vector3.Zero, engine.Ball.Velocity);
        foreach (var p in engine.Players.Where(p => p.IsActiveOnPitch))
            Assert.Equal(Vector3.Zero, p.Velocity);
    }

    [Fact]
    public void ThrowIn_RealTimeJog_ReachesReadyOrganicallyWithoutSkipOrCut()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 303UL,
            PlayersPerTeam = 5,
            HalfDurationSeconds = 600f,
            StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable
        });

        engine.Rules.StartScenario(30f, MatchPeriod.FirstHalf, 0, 0, "OrganicJog");
        // Place Home #4 close to the touchline and opponents already legal (> 2 m away).
        foreach (var p in engine.Players)
            p.Position = new Vector3(p.Team == TeamId.Home ? -5f : 5f, 0f, 10f);
        var nearHome = engine.Players.First(p => p.Team == TeamId.Home && p.Role != TacticalRole.Goalkeeper);
        nearHome.Position = new Vector3(10f, 0f, engine.Pitch.HalfWidth - 1.0f);

        engine.Ball.Position = new Vector3(10f, 0.11f, engine.Pitch.HalfWidth + 1.0f);
        engine.Ball.PreviousPosition = new Vector3(10f, 0.11f, engine.Pitch.HalfWidth - 0.5f);
        engine.Ball.Velocity = new Vector3(0f, 0f, 4f);
        engine.Ball.LastTouchedByTeam = TeamId.Away;
        engine.Ball.LastTouchedByPlayerId = 8;

        engine.StepTick();
        Assert.Equal(StoppageSubPhase.Aftermath, engine.Rules.SubPhase);

        bool sawJog = false;
        bool reachedReady = false;
        for (int i = 0; i < 200; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.TransitionJog) sawJog = true;
            if (engine.Rules.SubPhase == StoppageSubPhase.Ready)
            {
                reachedReady = true;
                break;
            }
        }

        Assert.True(sawJog, "Expected TransitionJog sub-phase");
        Assert.True(reachedReady, "Expected organic arrival into Ready");
        Assert.Equal(0, engine.Rules.StoppageTransitionCutCount);
    }

    [Fact]
    public void Determinism_IdenticalSeedAndTickStampedSkip_ProducesBitIdenticalState()
    {
        static (Vector3 BallPos, Vector3 BallVel, Vector3[] PlayerPositions, int CutCount) RunWithSkip()
        {
            var engine = new MatchSimulationEngine(new PreMatchConfig
            {
                Seed = 777UL,
                PlayersPerTeam = 5,
                HalfDurationSeconds = 600f,
                StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable
            });

            engine.Rules.StartScenario(15f, MatchPeriod.FirstHalf, 0, 0, "DetSkip");
            engine.Ball.Position = new Vector3(8f, 0.11f, engine.Pitch.HalfWidth + 1.2f);
            engine.Ball.PreviousPosition = new Vector3(8f, 0.11f, engine.Pitch.HalfWidth - 0.2f);
            engine.Ball.Velocity = new Vector3(1f, 0f, 4f);
            engine.Ball.LastTouchedByTeam = TeamId.Away;
            engine.Ball.LastTouchedByPlayerId = 9;

            for (int tick = 0; tick < 90; tick++)
            {
                if (tick == 12)
                    engine.RequestSkipStoppage();
                engine.StepTick();
            }

            return (
                engine.Ball.Position,
                engine.Ball.Velocity,
                engine.Players.Select(p => p.Position).ToArray(),
                engine.Rules.StoppageTransitionCutCount);
        }

        var runA = RunWithSkip();
        var runB = RunWithSkip();

        Assert.Equal(runA.CutCount, runB.CutCount);
        Assert.Equal(1, runA.CutCount);
        Assert.Equal(runA.BallPos, runB.BallPos);
        Assert.Equal(runA.BallVel, runB.BallVel);
        Assert.Equal(runA.PlayerPositions, runB.PlayerPositions);
    }

    [Fact]
    public void ConfigValidation_RejectsInvalidStoppageTransitionMode()
    {
        var badConfig = new PreMatchConfig
        {
            StoppageTransitionMode = (StoppageTransitionMode)99
        };

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SimulationConfigValidation.ValidateMatchConfig(badConfig));
    }

    [Fact]
    public void InteractiveSkipGraceWindow_HoldsBrieflyAfterGoal_ThenEnables()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 404UL,
            PlayersPerTeam = 5,
            HalfDurationSeconds = 600f,
            StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable
        });

        engine.Rules.StartScenario(10f, MatchPeriod.FirstHalf, 0, 0, "GraceSkip");
        engine.Ball.Position = new Vector3(engine.Pitch.HalfLength - 0.5f, 1.0f, 0.5f);
        engine.Ball.PreviousPosition = engine.Ball.Position;
        engine.Ball.Velocity = new Vector3(24f, 1.5f, 0f);
        engine.Ball.LastTouchedByTeam = TeamId.Home;
        engine.Ball.LastTouchedByPlayerId = 5;
        foreach (var p in engine.Players)
            p.Position = new Vector3(0f, 0f, p.Team == TeamId.Home ? -10f : 10f);

        for (int i = 0; i < 15 && engine.Rules.Phase != MatchPhase.GoalScored; i++)
            engine.StepTick();

        Assert.Equal(StoppageSubPhase.Aftermath, engine.Rules.SubPhase);
        Assert.True(engine.Rules.CanSkipCurrentStoppage);
        Assert.False(engine.Rules.IsInteractiveSkipReady,
            "Goal celebration should hold interactive skip briefly so a live-play tap does not skip it.");

        for (int i = 0; i < 40; i++)
            engine.StepTick();

        Assert.True(engine.Rules.IsInteractiveSkipReady,
            "Interactive skip should unlock after the 0.60 s goal aftermath grace window.");
    }

    [Fact]
    public void AiGoalKick_ExecutesViaRunUpFromSetupMark_WithoutStallingUntilTimeout()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 505UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 600f,
            StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable,
            HomeProfile = TeamTacticalProfile.PossessionControl
        });

        // Force an Away shot wide of Home's goal (-X) to award a Home Goal Kick.
        engine.Rules.StartScenario(60f, MatchPeriod.FirstHalf, 0, 0, "AiGoalKickRunUp");
        int awayId = engine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;
        engine.Ball.PreviousPosition = new Vector3(-engine.Pitch.HalfLength + 0.4f, 0.11f, 12f);
        engine.Ball.Position = new Vector3(-engine.Pitch.HalfLength - 0.8f, 0.11f, 12f);
        engine.Ball.Velocity = new Vector3(-8f, 0f, 0f);
        engine.Ball.LastTouchedByTeam = TeamId.Away;
        engine.Ball.LastTouchedByPlayerId = awayId;

        for (int i = 0; i < 10 && engine.Rules.ActiveRestart != RestartKind.GoalKick; i++)
            engine.StepTick();

        Assert.Equal(RestartKind.GoalKick, engine.Rules.ActiveRestart);
        Assert.True(engine.RequestSkipStoppage());
        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);

        bool sawRunUp = false;
        bool resumed = false;
        int ticksTaken = 0;
        for (int i = 0; i < 120; i++)
        {
            engine.StepTick();
            ticksTaken++;
            if (engine.Rules.SubPhase == StoppageSubPhase.RunUp)
                sawRunUp = true;
            if (engine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                break;
            }
        }

        Assert.True(resumed, "AI goalkeeper stalled on goal kick from setup mark.");
        Assert.True(sawRunUp, "Expected goalkeeper to step up via RunUp from 1.6 m setup mark.");
        Assert.True(ticksTaken < 90, $"Goal kick took too long ({ticksTaken} ticks), likely timed out.");
        Assert.Equal(RestartKind.GoalKick, engine.Rules.LastStampedRestartOrigin);
        Assert.True(engine.Ball.Velocity.Length() > 5f, $"Goal kick ball did not launch: {engine.Ball.Velocity}");
    }

    [Fact]
    public void PenaltyRunUp_SlowLowReachTaker_StrikesCleanlyWithoutSoftlock()
    {
        var slowAttrs = new PlayerAttributes
        {
            ReachRadius = 0.65f,
            MaxSprintSpeed = 6.2f,
            Acceleration = 4.5f,
            FootAccuracy01 = 0.85f,
            Composure01 = 0.85f
        };
        var homeLineup = Enumerable.Range(1, 5)
            .Select(s => new MatchPlayerSpec(ShirtNumber: s, Attributes: slowAttrs))
            .ToArray();

        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 606UL,
            PlayersPerTeam = 5,
            HalfDurationSeconds = 600f,
            StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable,
            HomeLineup = homeLineup
        });

        engine.Rules.StartScenario(120f, MatchPeriod.FirstHalf, 0, 0, "SlowPenRunUp");
        int awayTacklerId = engine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;
        int homeVictimId = engine.Players.First(p => p.Team == TeamId.Home && p.Role != TacticalRole.Goalkeeper).Id;
        Assert.True(engine.Rules.EvaluateTackleFoul(
            awayTacklerId, homeVictimId, new Vector3(engine.Pitch.HalfLength - 10f, 0f, 1f),
            0.95f, engine.Players, engine.Ball));
        Assert.True(engine.RequestSkipStoppage());
        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);

        bool sawRunUp = false;
        bool resumed = false;
        for (int i = 0; i < 120; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.RunUp)
                sawRunUp = true;
            if (engine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                break;
            }
        }

        Assert.True(sawRunUp, "Expected penalty taker to enter RunUp.");
        Assert.True(resumed, "Slow/low-reach penalty taker softlocked during RunUp.");
        Assert.Equal(RestartKind.PenaltyKick, engine.Rules.LastStampedRestartOrigin);
        Assert.True(engine.Ball.Velocity.Length() > 10f, $"Penalty did not strike cleanly: {engine.Ball.Velocity}");
    }
}
