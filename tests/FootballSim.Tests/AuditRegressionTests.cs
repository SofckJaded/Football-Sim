using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Xunit;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Tactics;

namespace FootballSim.Tests;

/// <summary>
/// Regressions for defects reproduced in docs/AUDIT_HANDOFF_2026-11-06.md.
/// Each test drives the same public path a real match uses (never the test-only
/// compatibility properties) so a green suite means the live path is fixed.
/// </summary>
public sealed partial class AuditRegressionTests
{
    private static readonly float Dt = SimConstants.FixedDeltaTime;

    private static FootballerState Player(int id, TeamId team, TacticalRole role, Vector3 pos, int? shirtNumber = null) => new()
    {
        Id = id,
        Team = team,
        ShirtNumber = shirtNumber ?? id,
        Role = role,
        Position = pos,
        Attributes = new PlayerAttributes(),
        Tendencies = new PlayerTendencies()
    };

    /// <summary>
    /// A truth view of the opponents for the job coordinator (A2.6). These tests exercise the
    /// assignment rules themselves, so they feed truth; the belief path is covered separately by
    /// <see cref="TeamBeliefTests"/>.
    /// </summary>
    private static TeamBelief TruthBelief(IReadOnlyList<FootballerState> players, TeamId team) =>
        TeamBelief.FromTruth(team, players);

    private static FootballerObservation Observe(
        FootballerState self,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        BallPossessionSnapshot? possession = null,
        bool? isDesignatedBallResponder = null,
        TeamJobAssignment? job = null,
        TeamTacticalProfile? profile = null) => new PerceptionSystem().BuildObservation(
            self,
            players,
            ball,
            ball.LastTouchedByTeam,
            MatchPhase.FirstHalf,
            10f,
            self.Team == TeamId.Home ? 1f : -1f,
            false,
            profile ?? TeamTacticalProfile.PossessionControl,
            new SeededRandom(42),
            possession,
            isDesignatedBallResponder,
            job);

    /// <summary>
    /// Audit F19: call-for-pass state was static, so constructing a second engine
    /// cleared the call of a live first engine and both shared one countdown.
    /// </summary>
    [Fact]
    public void F19_CallForPassState_IsIsolatedPerMatch()
    {
        var engineA = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 7UL,
            PlayersPerTeam = 11,
            DesignatedHumanPlayerId = 9
        });
        var humanA = engineA.Players.Single(p => p.Id == 9);
        humanA.Position = new Vector3(10f, 0f, 0f);
        engineA.Ball.Position = new Vector3(0f, 0.11f, 0f);
        engineA.Ball.LastTouchedByTeam = TeamId.Home;

        var ctrlA = engineA.LockedHumanController!;
        ctrlA.ReleaseChargedKick(KickIntentType.GroundPass, 0.5f);
        ctrlA.Decide(Observe(humanA, engineA.Players, engineA.Ball), Dt);

        Assert.Equal<int?>(9, ctrlA.Communication.HumanCallForPassPlayerId);
        Assert.True(ctrlA.Communication.HasActiveCall);

        // A second, independent match must not touch the first match's call.
        var engineB = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 8UL,
            PlayersPerTeam = 11,
            DesignatedHumanPlayerId = 9
        });
        var ctrlB = engineB.LockedHumanController!;

        Assert.NotSame(ctrlA.Communication, ctrlB.Communication);
        Assert.Equal<int?>(9, ctrlA.Communication.HumanCallForPassPlayerId);
        Assert.Null(ctrlB.Communication.HumanCallForPassPlayerId);

        // Advancing match B must not decrement match A's call timer.
        for (int i = 0; i < 10; i++)
            engineB.StepTick();

        Assert.Equal<int?>(9, ctrlA.Communication.HumanCallForPassPlayerId);
        Assert.True(ctrlA.Communication.HumanCallForPassTimer > 2.4f,
            $"Match B consumed match A's call timer: {ctrlA.Communication.HumanCallForPassTimer:F3}s");
    }

    /// <summary>
    /// Audit F15: the live QueuedTackle path required distance &gt; 0.85 m, so a
    /// point-blank tackle press produced no request at all.
    /// </summary>
    [Theory]
    [InlineData(0.3f)]
    [InlineData(0.6f)]
    [InlineData(1.0f)]
    public void F15_QueuedTackle_FiresAnywhereInsideStandingTackleReach(float distanceMeters)
    {
        var human = new HumanInputController(9);
        var p = Player(9, TeamId.Home, TacticalRole.Striker, Vector3.Zero);
        var ball = new BallState
        {
            Position = new Vector3(distanceMeters, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Away
        };

        human.QueueTackle();
        var cmd = human.Decide(Observe(p, new[] { p }, ball), Dt);

        Assert.True(cmd.RequestTackle, $"Buffered tackle did not fire at {distanceMeters} m");
    }

    /// <summary>
    /// Audit F15: an early press used to be spent at long range where contact is
    /// impossible. It must stay buffered and fire once the ball is reachable.
    /// </summary>
    [Fact]
    public void F15_QueuedTackle_IsRetainedWhileOutOfReach_ThenFires()
    {
        var human = new HumanInputController(9);
        var p = Player(9, TeamId.Home, TacticalRole.Striker, Vector3.Zero);
        var ball = new BallState { Position = new Vector3(4.0f, 0.11f, 0f), LastTouchedByTeam = TeamId.Away };

        human.QueueTackle();
        var outOfReach = human.Decide(Observe(p, new[] { p }, ball), Dt);
        Assert.False(outOfReach.RequestTackle, "Tackle fired outside physical reach");

        ball.Position = new Vector3(1.0f, 0.11f, 0f);
        var inReach = human.Decide(Observe(p, new[] { p }, ball), Dt);
        Assert.True(inReach.RequestTackle, "Retained tackle press was lost before reaching the ball");
    }

    /// <summary>
    /// The buffer must still expire: a press many frames before contact is not a
    /// licence to tackle indefinitely.
    /// </summary>
    [Fact]
    public void F15_QueuedTackle_ExpiresAfterBufferWindow()
    {
        var human = new HumanInputController(9);
        var p = Player(9, TeamId.Home, TacticalRole.Striker, Vector3.Zero);
        var ball = new BallState { Position = new Vector3(4.0f, 0.11f, 0f), LastTouchedByTeam = TeamId.Away };

        human.QueueTackle();
        // 0.25 s buffer; 20 ticks = 0.333 s.
        for (int i = 0; i < 20; i++)
            human.Decide(Observe(p, new[] { p }, ball), Dt);

        ball.Position = new Vector3(1.0f, 0.11f, 0f);
        var late = human.Decide(Observe(p, new[] { p }, ball), Dt);
        Assert.False(late.RequestTackle, "Expired tackle press still fired");
    }

    // ---------------------------------------------------------------------
    // Batch 2 — F05 (period vs phase), F07 (restart consumption), F09 (numerics)
    // ---------------------------------------------------------------------

    /// <summary>11-a-side squad with real shirt numbers so kickoff selection is exercised.</summary>
    private static List<FootballerState> Squad()
    {
        var list = new List<FootballerState>();
        int id = 1;
        foreach (var team in new[] { TeamId.Home, TeamId.Away })
        {
            for (int shirt = 1; shirt <= 11; shirt++)
            {
                var p = Player(id++, team,
                    shirt == 1 ? TacticalRole.Goalkeeper : TacticalRole.CentralMidfielder,
                    new Vector3(team == TeamId.Home ? -10f : 10f, 0f, shirt * 0.5f),
                    shirt);
                list.Add(p);
            }
        }
        return list;
    }

    /// <summary>
    /// Audit F05: attack direction was derived from Phase, so every second-half restart
    /// (throw-in, corner, goal kick, free kick, penalty, goal) reported first-half directions.
    /// </summary>
    [Fact]
    public void F05_SecondHalfRestart_KeepsSecondHalfAttackDirection()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = new[]
        {
            Player(8, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero),
            Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(10f, 0f, 0f)),
            Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(-40f, 0f, 0f)),
            Player(13, TeamId.Away, TacticalRole.CenterBack, new Vector3(-20f, 0f, 0f))
        };
        var ball = new BallState();
        rules.StartMatch(players, ball);
        Assert.Equal(1f, rules.GetHomeAttackDirectionX());

        // 1-second halves: reach half time, then wait out the 0.5 s break.
        for (int i = 0; i < 65; i++) rules.StepRules(players, ball, 1f, Dt);
        Assert.Equal(MatchPhase.HalfTime, rules.Phase);
        for (int i = 0; i < 35; i++) rules.StepRules(players, ball, 1f, Dt);

        Assert.Equal(MatchPhase.SecondHalf, rules.Phase);
        Assert.Equal(MatchPeriod.SecondHalf, rules.Period);
        Assert.Equal(-1f, rules.GetHomeAttackDirectionX());

        // Throw-in for Away while the second half is running.
        ball.Position = new Vector3(0f, 0.11f, 40f);
        ball.LastTouchedByTeam = TeamId.Home;
        rules.StepRules(players, ball, 1f, Dt);

        Assert.Equal(MatchPhase.ThrowIn, rules.Phase);
        Assert.Equal(-1f, rules.GetHomeAttackDirectionX());

        // Clear the 0.25 s restart window: play must resume in the same half.
        for (int i = 0; i < 20; i++) rules.StepRules(players, ball, 1f, Dt);
        Assert.Equal(MatchPhase.SecondHalf, rules.Phase);
    }

    /// <summary>
    /// Audit F07: the kickoff taker stayed designated for the rest of the match, so the AI
    /// re-entered set-piece logic whenever that player neared the ball in open play.
    /// </summary>
    [Fact]
    public void F07_KickoffDesignation_IsConsumedByTheTakersFirstKick()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = Squad();
        var ball = new BallState();
        rules.StartMatch(players, ball);

        Assert.Equal<int?>(8, rules.DesignatedSetPieceTakerId);
        Assert.True(rules.RestartAwaitingKick);

        // #8 kicks off: the setup leaves the ball still, so this can only be the restart.
        ball.Velocity = new Vector3(4f, 0f, 0f);
        ball.LastTouchedByPlayerId = 8;
        ball.LastTouchedByTeam = TeamId.Home;
        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Null(rules.DesignatedSetPieceTakerId);
        Assert.False(rules.RestartAwaitingKick);
    }

    /// <summary>
    /// A restart can also be taken by a teammate or cut out by an opponent; either way the
    /// designation must not survive into open play.
    /// </summary>
    [Fact]
    public void F07_RestartDesignation_IsConsumedWhenAnyoneTakesIt()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = Squad();
        var ball = new BallState();
        rules.StartMatch(players, ball);
        Assert.Equal<int?>(8, rules.DesignatedSetPieceTakerId);

        // An Away player intercepts the kickoff instead of the designated Home #8.
        ball.Velocity = new Vector3(-3f, 0f, 2f);
        ball.LastTouchedByPlayerId = 14;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt);

        Assert.False(rules.RestartAwaitingKick);
        Assert.Null(rules.DesignatedSetPieceTakerId);
    }

    /// <summary>
    /// Audit F07: setup searched for a new taker without clearing the old designation, so a
    /// sent-off preferred taker left the restart pointing at an unavailable player.
    /// </summary>
    [Fact]
    public void F07_SentOffPreferredTaker_DoesNotLeaveStaleDesignation()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = Squad();
        var ball = new BallState();
        rules.StartMatch(players, ball);

        var preferred = players.Single(p => p.Team == TeamId.Home && p.ShirtNumber == 8);
        preferred.IsSentOff = true;

        rules.SetupKickoffPositions(players, ball, TeamId.Home, rules.GetHomeAttackDirectionX());

        Assert.NotNull(rules.DesignatedSetPieceTakerId);
        Assert.NotEqual(preferred.Id, rules.DesignatedSetPieceTakerId);
        var taker = players.Single(p => p.Id == rules.DesignatedSetPieceTakerId);
        Assert.Equal(TeamId.Home, taker.Team);
        Assert.True(taker.IsActiveOnPitch, "Designated taker is not on the pitch");
    }

    /// <summary>
    /// Audit F09: a keeper standing exactly over the ball normalized a zero vector and emitted
    /// a NaN movement command.
    /// </summary>
    [Fact]
    public void F09_KeeperExactlyOverBall_ProducesFiniteCommand()
    {
        var keeper = Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, 0f));
        var ball = new BallState
        {
            Position = new Vector3(-50f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home
        };

        var cmd = new GoalkeeperController(new PitchDimensions())
            .Decide(Observe(keeper, new[] { keeper }, ball), Dt);

        Assert.True(SimMath.IsFinite(cmd.DesiredMoveDirectionXZ), "Move direction is not finite");
        Assert.True(SimMath.IsFinite(cmd.DesiredFacingDirectionXZ), "Facing direction is not finite");
        Assert.True(SimMath.IsFinite(cmd.KickAimDirectionXZ), "Kick aim is not finite");
    }

    /// <summary>
    /// Audit F09: ball safety only inspected X, so a NaN Z, a NaN spin, or an infinite
    /// component survived the solver untouched.
    /// </summary>
    [Fact]
    public void F09_SolverRecoversNonFiniteComponentsOnEveryAxis()
    {
        var badPositions = new[]
        {
            new Vector3(0f, 0.11f, float.NaN),
            new Vector3(float.NaN, 0.11f, 0f),
            new Vector3(0f, float.PositiveInfinity, 0f)
        };

        foreach (var bad in badPositions)
        {
            var solver = new BallPhysicsSolver();
            var ball = new BallState { Position = bad };
            solver.Step(ball, Dt);

            Assert.True(SimMath.IsFinite(ball.Position), $"Position not recovered from {bad}");
            Assert.True(SimMath.IsFinite(ball.Velocity), $"Velocity not recovered from {bad}");
            Assert.True(SimMath.IsFinite(ball.AngularVelocity), $"Spin not recovered from {bad}");
            Assert.True(ball.InvalidStateRecoveries > 0, "Recovery was not reported");
        }

        // A non-finite spin alone must also be rejected. A resting ball recomputes rolling spin
        // from the (finite) velocity, so assert the observable outcome: no NaN may survive.
        var spinSolver = new BallPhysicsSolver();
        var spun = new BallState
        {
            Position = new Vector3(0f, 0.11f, 0f),
            AngularVelocity = new Vector3(float.NaN, 0f, 0f)
        };
        spinSolver.Step(spun, Dt);
        Assert.True(SimMath.IsFinite(spun.AngularVelocity), "NaN spin survived the solver");
        Assert.True(SimMath.IsFinite(spun.Position), "NaN spin corrupted the position");
    }

    [Fact]
    public void F09_SafeNormalize_NeverReturnsNonFinite()
    {
        var fallback = new Vector2(1f, 0f);

        Assert.Equal(fallback, SimMath.SafeNormalize(Vector2.Zero, fallback));
        Assert.Equal(fallback, SimMath.SafeNormalize(new Vector2(float.NaN, 0f), fallback));
        Assert.Equal(fallback, SimMath.SafeNormalize(new Vector2(0f, float.PositiveInfinity), fallback));

        var normal = SimMath.SafeNormalize(new Vector2(3f, 4f), Vector2.Zero);
        Assert.InRange(normal.Length(), 0.999f, 1.001f);
        Assert.InRange(normal.X, 0.599f, 0.601f);
        Assert.InRange(normal.Y, 0.799f, 0.801f);
    }

    // ---------------------------------------------------------------------
    // Batch 3 — F06 (execution gating), F13 (atomic restart setup)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Audit F06: controllers, contacts and ball physics used to keep running while
    /// <c>PhasePauseTimer</c> was counting down, so players could kick during a whistle delay.
    /// </summary>
    [Fact]
    public void F06_PlayIsFrozenDuringRestartPause()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 11UL,
            PlayersPerTeam = 11,
            StoppageTransitionMode = StoppageTransitionMode.InstantReady
        });
        engine.Ball.Position = new Vector3(0f, 0.11f, 40f); // out over the touchline
        engine.Ball.LastTouchedByTeam = TeamId.Away;
        engine.StepTick();

        Assert.True(engine.Rules.IsPlaySuspended, "Throw-in did not enter a paused restart");
        Assert.True(engine.Rules.PhasePauseTimer > 0f);

        var ballPosition = engine.Ball.Position;
        var ballVelocity = engine.Ball.Velocity;
        var playerPositions = engine.Players.Select(p => p.Position).ToArray();

        engine.StepTick();
        engine.StepTick();

        Assert.Equal(ballPosition, engine.Ball.Position);
        Assert.Equal(ballVelocity, engine.Ball.Velocity);
        for (int i = 0; i < engine.Players.Count; i++)
            Assert.Equal(playerPositions[i], engine.Players[i].Position);

        Assert.True(engine.Rules.IsPlaySuspended, "Pause ended earlier than expected");
    }

    /// <summary>
    /// Audit F06: <c>StepTick</c> kept integrating the ball after full time, so a still-running
    /// game loop could move the ball and change state after the match had ended.
    /// </summary>
    [Fact]
    public void F06_FullTime_StopsAuthoritativeExecution()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 12UL,
            PlayersPerTeam = 5,
            HalfDurationSeconds = 1f
        });

        for (int i = 0; i < 1000 && engine.Rules.Phase != MatchPhase.FullTime; i++)
            engine.StepTick();

        Assert.Equal(MatchPhase.FullTime, engine.Rules.Phase);

        int tickAtFullTime = engine.CurrentTick;
        var ballPosition = engine.Ball.Position;
        engine.Ball.Velocity = new Vector3(5f, 0f, 0f);

        engine.StepTick();
        engine.StepTick();

        Assert.Equal(tickAtFullTime, engine.CurrentTick);
        Assert.Equal(ballPosition, engine.Ball.Position);
    }

    /// <summary>
    /// Audit F13: a restart kept the previous toucher, ball history and stale offside passer.
    /// </summary>
    [Fact]
    public void F13_RestartSetup_ClearsStaleToucherAndBallHistory()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = Squad();
        var ball = new BallState();
        rules.StartMatch(players, ball);

        ball.LastTouchedByPlayerId = 5;
        ball.LastTouchedByTeam = TeamId.Away;
        ball.Velocity = new Vector3(3f, 0f, 0f);
        ball.Position = new Vector3(10f, 0.11f, 40f); // out for a Home throw-in

        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(MatchPhase.ThrowIn, rules.Phase);
        Assert.Null(ball.LastTouchedByPlayerId);
        Assert.Equal(Vector3.Zero, ball.Velocity);
        Assert.Equal(ball.Position, ball.PreviousPosition);
    }

    /// <summary>
    /// Audit F13: the taker was always placed using the HOME attack direction, so away restarts
    /// put the taker on the wrong side of the ball and facing backwards.
    /// </summary>
    [Fact]
    public void F13_AwayRestart_TakerStandsBehindBallForOwnAttackDirection()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = Squad();
        var ball = new BallState();
        rules.StartMatch(players, ball);

        // Award an Away free kick in open field: Away attacks -X in the first half, so the taker
        // must stand on the +X side of the ball facing -X. (Throw-ins stand outside the touchline
        // facing inward under SP2.)
        Assert.True(rules.EvaluateTackleFoul(5, 14, new Vector3(10f, 0f, 0f), 0.85f, players, ball));

        var taker = players.Single(p => p.Id == rules.DesignatedSetPieceTakerId);
        Assert.Equal(TeamId.Away, taker.Team);

        // Away attacks -X in the first half, so the taker must stand on the +X side of the ball.
        Assert.True(taker.Position.X > ball.Position.X,
            $"Away taker at X={taker.Position.X:F2} but ball at X={ball.Position.X:F2}");
        Assert.True(taker.FacingXZ.X < -0.9f, $"Away taker faces {taker.FacingXZ}");
    }

    /// <summary>
    /// Audit F13: the designation was dropped the moment the pause ended, so the restart was
    /// never actually taken by the designated player.
    /// </summary>
    [Fact]
    public void F13_TakerDesignation_SurvivesTheRestartPause()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = Squad();
        var ball = new BallState();
        rules.StartMatch(players, ball);

        ball.LastTouchedByTeam = TeamId.Home;
        ball.Position = new Vector3(10f, 0.11f, 40f);
        rules.StepRules(players, ball, 2700f, Dt);

        int? designated = rules.DesignatedSetPieceTakerId;
        Assert.NotNull(designated);

        for (int i = 0; i < 20; i++)
            rules.StepRules(players, ball, 2700f, Dt); // past the 0.25 s pause

        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
        Assert.Equal(designated, rules.DesignatedSetPieceTakerId);
        Assert.True(rules.RestartAwaitingKick);
    }

    /// <summary>
    /// Audit F13: a foul callback set up a restart, but the pending ball contact then overwrote
    /// the freshly reset ball.
    /// </summary>
    [Fact]
    public void F13_TackleFoul_ReportsRestartToTheExecutionLayer()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = Squad();
        var ball = new BallState();
        rules.StartMatch(players, ball);

        Assert.False(rules.EvaluateTackleFoul(14, 9, Vector3.Zero, 0.50f, players, ball),
            "Minor contact must not report a restart");
        Assert.True(rules.EvaluateTackleFoul(14, 9, Vector3.Zero, 0.80f, players, ball),
            "Foul did not report a restart");
        Assert.Equal(MatchPhase.FreeKick, rules.Phase);
    }

    /// <summary>
    /// Audit F13: an opponent standing exactly on the restart spot was skipped (distance 0), so
    /// it stayed on top of the ball.
    /// </summary>
    [Fact]
    public void F13_CoincidentOpponent_IsDisplacedFromTheRestartSpot()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var players = Squad();
        var ball = new BallState();
        rules.StartMatch(players, ball);

        var spot = new Vector3(10f, 0.11f, 5f); // free-kick spot (9.15 m encroachment radius)
        var opponent = players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 5);
        opponent.Position = new Vector3(spot.X, 0f, spot.Z);

        Assert.True(rules.EvaluateTackleFoul(opponent.Id, 14, new Vector3(spot.X, 0f, spot.Z), 0.85f, players, ball));

        Assert.True(Vector3.Distance(opponent.Position, ball.Position) > 9.0f,
            $"Coincident opponent left {Vector3.Distance(opponent.Position, ball.Position):F2} m from the spot");
    }

    // ---------------------------------------------------------------------
    // Batch 4 — F08 (typed contact events, offside at the moment of the play)
    // ---------------------------------------------------------------------

    private static (MatchRulesEngine Rules, FootballerState[] Players, BallState Ball) OffsideScenario()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var passer = Player(8, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var receiver = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(30f, 0f, 0f));
        var keeper = Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(20f, 0f, 0f));
        var centreBack = Player(13, TeamId.Away, TacticalRole.CenterBack, new Vector3(10f, 0f, 0f));
        var players = new[] { passer, receiver, keeper, centreBack };
        var ball = new BallState();
        rules.StartMatch(players, ball);

        // Re-place after the kickoff reset: opponents at X=20 and X=10 put the offside line at 10.
        passer.Position = Vector3.Zero;
        receiver.Position = new Vector3(30f, 0f, 0f);
        keeper.Position = new Vector3(20f, 0f, 0f);
        centreBack.Position = new Vector3(10f, 0f, 0f);
        ball.Position = new Vector3(0f, 0.11f, 0f);
        ball.LastTouchedByTeam = TeamId.Home;
        ball.LastTouchedByPlayerId = 8;

        return (rules, players, ball);
    }

    /// <summary>
    /// Audit F08: the offside snapshot was refreshed only when the toucher id changed, so a second
    /// play by the same player reused the positions from his first touch.
    /// </summary>
    [Fact]
    public void F08_RepeatedPlayBySamePlayer_RefreshesOffsideBaseline()
    {
        var (rules, players, ball) = OffsideScenario();

        // Play 1: #9 is beyond the line.
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(1, BallContactKind.Kick, 8, TeamId.Home, ball.Position) });

        // #9 drops onside before the same player plays the ball again.
        players[1].Position = new Vector3(5f, 0f, 0f);
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Kick, 8, TeamId.Home, ball.Position) });

        // Reception must not be penalised: the baseline was refreshed at the second play.
        ball.Position = new Vector3(5f, 0.11f, 0f);
        ball.LastTouchedByPlayerId = 9;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(3, BallContactKind.Collection, 9, TeamId.Home, ball.Position) });

        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
    }

    /// <summary>
    /// The fix must not stop genuine offside from being detected.
    /// </summary>
    [Fact]
    public void F08_ReceptionWhileStillOffside_AwardsFreeKick()
    {
        var (rules, players, ball) = OffsideScenario();

        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(1, BallContactKind.Kick, 8, TeamId.Home, ball.Position) });

        ball.Position = new Vector3(30f, 0.11f, 0f);
        ball.LastTouchedByPlayerId = 9;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Collection, 9, TeamId.Home, ball.Position) });

        Assert.Equal(MatchPhase.FreeKick, rules.Phase);
    }

    /// <summary>
    /// Once an opponent controls the ball the attacking offside phase is over, so the previously
    /// flagged player cannot be penalised for the earlier pass.
    /// </summary>
    [Fact]
    public void F08_OpponentControl_EndsTheOffsidePhase()
    {
        var (rules, players, ball) = OffsideScenario();

        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(1, BallContactKind.Kick, 8, TeamId.Home, ball.Position) });

        // Away #13 intercepts.
        ball.LastTouchedByPlayerId = 13;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Collection, 13, TeamId.Away, ball.Position) });

        // The formerly offside Home #9 now touches it: no offence.
        ball.LastTouchedByPlayerId = 9;
        ball.LastTouchedByTeam = TeamId.Home;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(3, BallContactKind.Collection, 9, TeamId.Home, ball.Position) });

        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
    }

    /// <summary>
    /// The execution layer must publish a typed event at the exact place it mutates the ball.
    /// </summary>
    [Fact]
    public void F08_ExecutionLayer_EmitsTypedContactEvents()
    {
        var player = Player(8, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var ball = new BallState
        {
            Position = new Vector3(0.4f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home
        };
        player.LastCommand = new FootballerCommand(
            new Vector2(1f, 0f), new Vector2(1f, 0f), false, false, false, false, false,
            Vector3.Zero, KickIntentType.GroundPass, new Vector3(1f, 0f, 0f), 0.5f, 0f);

        var execution = new FootballerExecutionSystem(new PitchDimensions());
        execution.UpdateLocomotionAndContacts(
            new[] { player }, ball, new SeededRandom(1), Dt, onTackleContactCallback: null, tick: 42);

        var contact = Assert.Single(execution.ContactEvents);
        Assert.Equal(BallContactKind.Kick, contact.Kind);
        Assert.Equal(8, contact.PlayerId);
        Assert.Equal(TeamId.Home, contact.Team);
        Assert.Equal(42, contact.Tick);
    }

    // ---------------------------------------------------------------------
    // Batch 17 — F14 (offside restart/contact semantics)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Sets up a real restart for Home through the rules engine's own out-of-play detection, lets the
    /// setup whistle expire, and re-places the players into a fixed shape: the designated taker stands
    /// behind the ball and Home #9 is beyond the offside line (the second-last Away player is at X = 10).
    /// </summary>
    private static (MatchRulesEngine Rules, FootballerState[] Players, BallState Ball, FootballerState Taker)
        RestartScenario(MatchPhase restartPhase)
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var midfielder = Player(8, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var runner = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(30f, 0f, 0f));
        var winger = Player(11, TeamId.Home, TacticalRole.Winger, new Vector3(46f, 0f, 20f));
        var keeper = Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(20f, 0f, 0f));
        var centreBack = Player(13, TeamId.Away, TacticalRole.CenterBack, new Vector3(10f, 0f, 0f));
        var players = new[] { midfielder, runner, winger, keeper, centreBack };
        var ball = new BallState();
        rules.StartMatch(players, ball);

        // Put the ball out of play in the way that awards Home the requested restart.
        ball.LastTouchedByPlayerId = 12;
        ball.LastTouchedByTeam = TeamId.Away;
        ball.Position = restartPhase switch
        {
            MatchPhase.ThrowIn => new Vector3(10f, 0.11f, 35f),
            MatchPhase.GoalKick => new Vector3(-53f, 0.11f, 20f),
            MatchPhase.CornerKick => new Vector3(53f, 0.11f, 20f),
            _ => throw new ArgumentOutOfRangeException(nameof(restartPhase))
        };
        rules.StepRules(players, ball, 2700f, Dt);
        Assert.Equal(restartPhase, rules.Phase);
        Assert.Equal(TeamId.Home, rules.RestartTeam);
        Assert.True(rules.ActiveRestart is RestartKind.ThrowIn or RestartKind.GoalKick or RestartKind.CornerKick,
            $"restart kind was {rules.ActiveRestart}");

        // Let the 0.25 s setup delay expire so the restart is live.
        rules.StepRules(players, ball, 2700f, 0.25f);
        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
        Assert.True(rules.DesignatedSetPieceTakerId.HasValue, "restart has no designated taker");

        var taker = players.First(p => p.Id == rules.DesignatedSetPieceTakerId!.Value);
        var spot = rules.RestartSpot;
        runner.Position = new Vector3(30f, 0f, 0f);
        winger.Position = new Vector3(46f, 0f, 20f);
        keeper.Position = new Vector3(20f, 0f, 0f);
        centreBack.Position = new Vector3(10f, 0f, 0f);
        taker.Position = new Vector3(spot.X - 0.45f, 0f, spot.Z);
        ball.Position = spot;
        ball.Velocity = Vector3.Zero;
        ball.LastTouchedByPlayerId = null;
        ball.LastTouchedByTeam = TeamId.Home;
        return (rules, players, ball, taker);
    }

    /// <summary>
    /// Plays the restart's first kick the way the match engine does: the contact is stamped with
    /// <see cref="MatchRulesEngine.ActiveRestart"/> and handed to the rules engine in the same tick.
    /// </summary>
    private static void TakeStampedRestart(
        MatchRulesEngine rules,
        FootballerState taker,
        FootballerState[] players,
        BallState ball,
        int tick,
        KickIntentType intent)
    {
        ball.Velocity = new Vector3(12f, 0f, 0f);
        ball.LastTouchedByPlayerId = taker.Id;
        ball.LastTouchedByTeam = taker.Team;

        var contacts = new List<BallContactEvent>
        {
            new(tick, BallContactKind.Kick, taker.Id, taker.Team, ball.Position) { Intent = intent }
        };
        RestartKind pending = rules.ActiveRestart;
        Assert.NotEqual(RestartKind.None, pending);
        rules.StampRestartOrigin(contacts);
        Assert.Equal(pending, contacts[0].RestartOrigin);
        rules.StepRules(players, ball, 2700f, Dt, contacts);
    }

    /// <summary>
    /// Audit F14: a player could be flagged offside for receiving the ball directly from a throw-in,
    /// a goal kick or a corner kick, all of which are explicitly exempt under Law 11.
    /// </summary>
    [Theory]
    [InlineData(MatchPhase.ThrowIn)]
    [InlineData(MatchPhase.GoalKick)]
    [InlineData(MatchPhase.CornerKick)]
    public void F14_DirectReceptionFromAnExemptRestart_IsNotOffside(MatchPhase restartPhase)
    {
        var (rules, players, ball, taker) = RestartScenario(restartPhase);
        var runner = players.First(p => p.Team == TeamId.Home && p.Id != taker.Id);
        runner.Position = new Vector3(30f, 0f, 0f);

        // A corner is taken from the goal line, so the only way to be beyond the line is to stand
        // behind the ball, right by the goal line - which the law still exempts.
        if (restartPhase == MatchPhase.CornerKick)
            runner.Position = new Vector3(rules.RestartSpot.X + 0.2f, 0f, 30f);

        TakeStampedRestart(rules, taker, players, ball, 1, KickIntentType.GroundPass);
        Assert.Equal(RestartKind.None, rules.ActiveRestart);

        // The receiver plays the ball directly from that restart.
        ball.Position = new Vector3(runner.Position.X, 0.11f, runner.Position.Z);
        ball.LastTouchedByPlayerId = runner.Id;
        ball.LastTouchedByTeam = TeamId.Home;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Collection, runner.Id, TeamId.Home, ball.Position) });

        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
        Assert.DoesNotContain(rules.Events, e => e.Details.Contains("Offside"));
    }

    /// <summary>
    /// The other half of the same rule: a kickoff is NOT exempt (nor is a free kick or a penalty, which
    /// are snapshotted as normal play). A player standing beyond the line at the kickoff is flagged.
    /// </summary>
    [Fact]
    public void F14_Kickoff_IsNotAnExemptRestart()
    {
        var (rules, players, ball, _) = RestartScenario(MatchPhase.ThrowIn);

        // Re-create the kickoff, which is the restart the engine starts a match with.
        rules.SetupKickoffPositions(players, ball, TeamId.Home, rules.GetHomeAttackDirectionX());
        players[0].Position = new Vector3(-0.45f, 0f, 0f);
        players[1].Position = new Vector3(30f, 0f, 0f);
        players[2].Position = new Vector3(46f, 0f, 20f);
        players[3].Position = new Vector3(20f, 0f, 0f);
        players[4].Position = new Vector3(10f, 0f, 0f);
        ball.Position = new Vector3(0f, 0.11f, 0f);

        var kickoffTaker = players.First(p => p.Id == rules.DesignatedSetPieceTakerId!.Value);
        TakeStampedRestart(rules, kickoffTaker, players, ball, 3, KickIntentType.GroundPass);

        ball.Position = new Vector3(30f, 0.11f, 0f);
        ball.LastTouchedByPlayerId = 9;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(4, BallContactKind.Collection, 9, TeamId.Home, ball.Position) });

        Assert.Equal(MatchPhase.FreeKick, rules.Phase);
        Assert.True(rules.ActiveRestart == RestartKind.IndirectFreeKick,
            "an offside offence must restart with an indirect free kick");
    }

    /// <summary>
    /// Audit F14: a save or deflection from the keeper cleared the attacking offside snapshot, so an
    /// attacker who was in an offside position when the ball was played escaped the offence by
    /// converting the rebound. A deliberate save does not reset offside under Law 11.
    /// </summary>
    [Fact]
    public void F14_KeeperSave_DoesNotEndTheOffsidePhase()
    {
        var (rules, players, ball) = OffsideScenario();

        // Home #9 is beyond the line when #8 plays the ball: a genuine offside position.
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(1, BallContactKind.Kick, 8, TeamId.Home, ball.Position) });

        // The Away keeper parries it instead of a defender playing it.
        ball.LastTouchedByPlayerId = 12;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Save, 12, TeamId.Away, ball.Position) { IsParry = true } });

        // #9 converts the rebound: still offside.
        ball.Position = new Vector3(30f, 0.11f, 0f);
        ball.LastTouchedByPlayerId = 9;
        ball.LastTouchedByTeam = TeamId.Home;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(3, BallContactKind.Collection, 9, TeamId.Home, ball.Position) });

        Assert.Equal(MatchPhase.FreeKick, rules.Phase);
        Assert.Equal(TeamId.Away, rules.RestartTeam);
        Assert.Equal(RestartKind.IndirectFreeKick, rules.ActiveRestart);
        Assert.Contains(rules.Events, e => e.Details.Contains("Offside against Player #9"));
    }

    /// <summary>
    /// The counterpart of the save rule: a defender's deliberate play (a kick or a controlled touch)
    /// does remove the attacker's offside restriction, so the same run must not be penalised.
    /// </summary>
    [Fact]
    public void F14_OpponentDeliberatePlay_EndsTheOffsidePhase()
    {
        var (rules, players, ball) = OffsideScenario();

        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(1, BallContactKind.Kick, 8, TeamId.Home, ball.Position) });

        // The Away centre-back deliberately plays the ball out of defence.
        ball.LastTouchedByPlayerId = 13;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Kick, 13, TeamId.Away, ball.Position) });

        // The formerly offside Home #9 now plays it: no offence.
        ball.Position = new Vector3(30f, 0.11f, 0f);
        ball.LastTouchedByPlayerId = 9;
        ball.LastTouchedByTeam = TeamId.Home;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(3, BallContactKind.Collection, 9, TeamId.Home, ball.Position) });

        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
        Assert.DoesNotContain(rules.Events, e => e.Details.Contains("Offside"));
    }

    /// <summary>
    /// Law 15: a throw-in cannot score directly. The throw-in is also offside-exempt, so it is the
    /// one restart where the two law rules overlap; the exemption used to return before the
    /// second-touch requirement was armed, and a throw straight into the goal was awarded as a goal.
    /// </summary>
    [Theory]
    [InlineData(53f, MatchPhase.GoalKick)]
    [InlineData(-53f, MatchPhase.CornerKick)]
    public void F14_ThrowInStraightIntoTheGoal_IsNotAGoal(float goalX, MatchPhase expectedRestart)
    {
        var (rules, players, ball, taker) = RestartScenario(MatchPhase.ThrowIn);

        TakeStampedRestart(rules, taker, players, ball, tick: 2, KickIntentType.LoftedPass);
        Assert.True(rules.AwaitingSecondTouchForGoal,
            "the throw-in did not arm the second-touch requirement");

        // The throw itself crosses the goal line without another player touching it.
        ball.Position = new Vector3(goalX, 0.5f, 0f);
        ball.Velocity = Vector3.Zero;
        ball.LastTouchedByPlayerId = taker.Id;
        ball.LastTouchedByTeam = taker.Team;
        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(0, rules.HomeScore);
        Assert.Equal(0, rules.AwayScore);
        Assert.Equal(expectedRestart, rules.Phase);
        Assert.Equal(TeamId.Away, rules.RestartTeam);
        Assert.Contains(rules.Events, e => e.Details.Contains("indirect restart"));
    }

    /// <summary>
    /// The same law from the other side: an opponent who intercepts the restart's first touch is in
    /// open play. The throw-in's direct-goal restriction is the thrower's, so the interceptor's own
    /// kick must not be treated as a second touch of that restart.
    /// </summary>
    [Fact]
    public void F14_AnInterceptedThrowIn_DoesNotArmTheThrowersSecondTouch()
    {
        var (rules, players, ball, _) = RestartScenario(MatchPhase.ThrowIn);
        FootballerState interceptor = players.First(p => p.Team == TeamId.Away);

        ball.Velocity = new Vector3(-12f, 0f, 0f);
        ball.LastTouchedByPlayerId = interceptor.Id;
        ball.LastTouchedByTeam = interceptor.Team;
        var contacts = new List<BallContactEvent>
        {
            new(2, BallContactKind.Kick, interceptor.Id, interceptor.Team, ball.Position)
            {
                Intent = KickIntentType.Clearance
            }
        };
        RestartKind pending = rules.ActiveRestart;
        Assert.Equal(RestartKind.ThrowIn, pending);
        rules.StampRestartOrigin(contacts);

        Assert.Equal(RestartKind.None, contacts[0].RestartOrigin);
        Assert.Equal(RestartKind.None, rules.ActiveRestart);
        rules.StepRules(players, ball, 2700f, Dt, contacts);

        Assert.False(rules.AwaitingSecondTouchForGoal,
            "an opponent's interception was treated as the throw-in team's first touch");
        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
    }

    /// <summary>
    /// Audit F14: an offside offence is restarted with an INDIRECT free kick, so a ball kicked
    /// straight into the goal from it is a goal kick, not a goal.
    /// </summary>
    [Fact]
    public void F14_IndirectFreeKickStraightIntoTheGoal_IsAGoalKick()
    {
        var (rules, players, ball, taker) = OffsideForAwayScenario();

        // Away's free kick is played straight at the Home goal by the away centre-back.
        TakeStampedRestart(rules, taker, players, ball, 3, KickIntentType.DrivenPass);
        Assert.Equal(RestartKind.None, rules.ActiveRestart);

        ball.Position = new Vector3(-53f, 0.5f, 0f);
        ball.LastTouchedByPlayerId = 13;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(0, rules.HomeScore);
        Assert.Equal(0, rules.AwayScore);
        Assert.Equal(MatchPhase.GoalKick, rules.Phase);
        Assert.Equal(TeamId.Home, rules.RestartTeam);
        Assert.Contains(rules.Events, e => e.Details.Contains("indirect restart"));
    }

    /// <summary>
    /// The second-touch requirement is satisfied by any other touch, after which a goal counts.
    /// </summary>
    [Fact]
    public void F14_IndirectFreeKick_GoalAfterASecondTouch_Counts()
    {
        var (rules, players, ball, taker) = OffsideForAwayScenario();

        // The second touch must be legal: a non-taker team-mate stands onside when the free kick is played.
        var awayTeammate = players.First(p => p.Team == TeamId.Away && p.Id != taker.Id);
        awayTeammate.Position = new Vector3(25f, 0f, 5f);
        TakeStampedRestart(rules, taker, players, ball, 3, KickIntentType.DrivenPass);

        // The team-mate touches it on, which satisfies the indirect restart.
        ball.LastTouchedByPlayerId = awayTeammate.Id;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(4, BallContactKind.Collection, awayTeammate.Id, TeamId.Away, ball.Position) });
        Assert.False(rules.AwaitingSecondTouchForGoal);

        ball.Position = new Vector3(-53f, 0.5f, 0f);
        ball.LastTouchedByPlayerId = awayTeammate.Id;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(1, rules.AwayScore);
        Assert.Equal(0, rules.HomeScore);
    }

    /// <summary>
    /// The direct/indirect distinction: a free kick awarded for a foul is direct, so it can score
    /// without another touch. Only the offside restart is indirect.
    /// </summary>
    [Fact]
    public void F14_DirectFreeKick_CanScoreWithoutASecondTouch()
    {
        var (rules, players, ball, _) = OffsideForAwayScenario();

        // A foul by Home #8 on the away midfielder at the halfway line: a direct free kick to Away.
        bool restart = rules.EvaluateTackleFoul(
            8, 14, new Vector3(0f, 0f, 0f), 0.80f, players, ball);
        Assert.True(restart);
        Assert.Equal(MatchPhase.FreeKick, rules.Phase);
        Assert.Equal(TeamId.Away, rules.RestartTeam);
        Assert.Equal(RestartKind.FreeKick, rules.ActiveRestart);

        rules.StepRules(players, ball, 2700f, 0.25f);
        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
        Assert.True(rules.DesignatedSetPieceTakerId.HasValue);

        var taker = players.First(p => p.Id == rules.DesignatedSetPieceTakerId!.Value);
        ball.Position = rules.RestartSpot;
        ball.Velocity = new Vector3(-12f, 0f, 0f);
        ball.LastTouchedByPlayerId = taker.Id;
        ball.LastTouchedByTeam = TeamId.Away;
        var contacts = new List<BallContactEvent>
        {
            new(5, BallContactKind.Kick, taker.Id, TeamId.Away, ball.Position) { Intent = KickIntentType.DrivenPass }
        };
        rules.StampRestartOrigin(contacts);
        Assert.Equal(RestartKind.FreeKick, contacts[0].RestartOrigin);
        rules.StepRules(players, ball, 2700f, Dt, contacts);
        Assert.False(rules.AwaitingSecondTouchForGoal);

        ball.Position = new Vector3(-53f, 0.5f, 0f);
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(1, rules.AwayScore);
        Assert.Equal(0, rules.HomeScore);
    }

    /// <summary>
    /// A full match must stamp its restarts itself. A throw-in forced through the engine has to reach
    /// the rules engine as a <see cref="RestartKind.ThrowIn"/> contact, not as ordinary open play.
    /// </summary>
    [Fact]
    public void F14_MatchEngine_StampsTheThrowInOntoItsFirstContact()
    {
        var sim = new MatchSimulationEngine(new PreMatchConfig { Seed = 11UL });

        sim.Ball.Position = new Vector3(0f, 0.11f, 40f);
        sim.Ball.LastTouchedByTeam = TeamId.Home;
        sim.StepTick();

        Assert.Equal(MatchPhase.ThrowIn, sim.Rules.Phase);
        Assert.Equal(RestartKind.ThrowIn, sim.Rules.ActiveRestart);
        Assert.Equal(RestartKind.None, sim.Rules.LastStampedRestartOrigin);

        for (int i = 0; i < 400 && sim.Rules.LastStampedRestartOrigin == RestartKind.None; i++)
            sim.StepTick();

        Assert.Equal(RestartKind.ThrowIn, sim.Rules.LastStampedRestartOrigin);
        Assert.Equal(RestartKind.None, sim.Rules.ActiveRestart);
    }

    /// <summary>
    /// Shared setup for the free-kick scenarios: Home #9 is offside, so the offence awards Away an
    /// indirect free kick at the offside spot, which the rules engine has already set up.
    /// </summary>
    private static (MatchRulesEngine Rules, FootballerState[] Players, BallState Ball, FootballerState Taker)
        OffsideForAwayScenario()
    {
        var rules = new MatchRulesEngine(new PitchDimensions());
        var homePasser = Player(8, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var homeRunner = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(30f, 0f, 0f));
        var awayKeeper = Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(20f, 0f, 0f));
        var awayCentreBack = Player(13, TeamId.Away, TacticalRole.CenterBack, new Vector3(10f, 0f, 0f));
        var awayMidfielder = Player(14, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(-5f, 0f, 5f));
        var players = new[] { homePasser, homeRunner, awayKeeper, awayCentreBack, awayMidfielder };
        var ball = new BallState();
        rules.StartMatch(players, ball);

        homePasser.Position = Vector3.Zero;
        homeRunner.Position = new Vector3(30f, 0f, 0f);
        awayKeeper.Position = new Vector3(20f, 0f, 0f);
        awayCentreBack.Position = new Vector3(10f, 0f, 0f);
        ball.Position = new Vector3(0f, 0.11f, 0f);
        ball.LastTouchedByTeam = TeamId.Home;
        ball.LastTouchedByPlayerId = 8;

        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(1, BallContactKind.Kick, 8, TeamId.Home, ball.Position) });

        ball.Position = new Vector3(30f, 0.11f, 0f);
        ball.LastTouchedByPlayerId = 9;
        ball.LastTouchedByTeam = TeamId.Home;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Collection, 9, TeamId.Home, ball.Position) });

        Assert.Equal(MatchPhase.FreeKick, rules.Phase);
        Assert.Equal(TeamId.Away, rules.RestartTeam);
        Assert.Equal(RestartKind.IndirectFreeKick, rules.ActiveRestart);
        Assert.Equal(0, rules.HomeScore + rules.AwayScore);

        rules.StepRules(players, ball, 2700f, 0.25f);
        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);

        // The restart taker is the nearest away outfield player; put it behind the ball.
        var taker = players.First(p => p.Id == rules.DesignatedSetPieceTakerId!.Value);
        taker.Position = new Vector3(rules.RestartSpot.X + 0.45f, 0f, rules.RestartSpot.Z);
        ball.Position = rules.RestartSpot;
        ball.Velocity = Vector3.Zero;
        ball.LastTouchedByPlayerId = null;
        ball.LastTouchedByTeam = TeamId.Away;
        return (rules, players, ball, taker);
    }

}
