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

public sealed partial class AuditRegressionTests
{
    // ---------------------------------------------------------------------
    // Batch 18 — F20 (authoritative boundary crossing, goal attribution)
    // ---------------------------------------------------------------------

    private static (MatchRulesEngine Rules, FootballerState[] Players, BallState Ball) BoundaryScenario(
        float ballRadius = 0.11f)
    {
        var rules = new MatchRulesEngine(new PitchDimensions(), ballRadius);
        var players = new[]
        {
            Player(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(20f, 0f, 0f)),
            Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(40f, 0f, 0f)),
            Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(47f, 0f, 0f)),
            Player(13, TeamId.Away, TacticalRole.CenterBack, new Vector3(30f, 0f, 0f)),
        };
        var ball = new BallState();
        rules.StartMatch(players, ball);
        ball.Position = new Vector3(0f, 0.11f, 0f);
        ball.PreviousPosition = ball.Position;
        ball.Velocity = Vector3.Zero;
        ball.LastTouchedByTeam = TeamId.Home;
        ball.LastTouchedByPlayerId = 9;
        return (rules, players, ball);
    }

    /// <summary>
    /// Audit F20: the goal was judged from the tick's end position, so a shot that crossed the goal
    /// line above the crossbar and only descended behind the goal was scored using its later height.
    /// The crossing height is authoritative.
    /// </summary>
    [Fact]
    public void F20_HighShotDescendingBehindTheGoal_IsNotAGoal()
    {
        var pitch = new PitchDimensions();
        var (rules, players, ball) = BoundaryScenario();
        // A dipping shot: it crosses the goal line well above the crossbar but falls below it within
        // the same tick, so the tick's end state would score it while the crossing says "over the bar".
        ball.Position = new Vector3(52.60f, 2.80f, 0f);
        ball.PreviousPosition = ball.Position;
        ball.Velocity = new Vector3(6f, -25f, 0f);

        var solver = new BallPhysicsSolver();
        int ticks = 0;
        for (; ticks < 40 && rules.Phase == MatchPhase.FirstHalf; ticks++)
        {
            solver.Step(ball, Dt);
            rules.StepRules(players, ball, 2700f, Dt);
        }

        Assert.True(ticks < 40, "the ball never left the field of play");
        Assert.Equal(0, rules.HomeScore);
        Assert.Equal(0, rules.AwayScore);
        Assert.Equal(MatchPhase.GoalKick, rules.Phase);
        Assert.Equal(TeamId.Away, rules.RestartTeam);
        Assert.DoesNotContain(rules.Events, e => e.EventType == "Goal");

        // The height the ball had when the whole ball crossed the goal line was above the crossbar.
        Assert.True(ball.BoundaryCrossings.Count > 0, "no boundary crossing was recorded");
        Assert.Equal(BallBoundary.GoalLinePositiveX, ball.BoundaryCrossings[0].Boundary);
        Assert.True(ball.BoundaryCrossings[0].CrossingPosition.Y > pitch.GoalHeight,
            $"crossing height was {ball.BoundaryCrossings[0].CrossingPosition.Y:F2} m");
        Assert.True(ball.Position.Y < pitch.GoalHeight,
            $"the tick must end below the crossbar, ended at {ball.Position.Y:F2} m");
    }

    /// <summary>
    /// Audit F20: the rules tested the goal line before the touchline, so a ball that crossed the
    /// touchline first near the corner was restarted as a corner/goal kick instead of a throw-in. The
    /// first crossing of the tick decides, and it is recorded in substep order.
    /// </summary>
    [Fact]
    public void F20_DiagonalExitCrossingTheTouchlineFirst_IsAThrowIn()
    {
        var pitch = new PitchDimensions();
        var (rules, players, ball) = BoundaryScenario();

        // Just inside the corner: the touchline plane is crossed a fraction of a tick before the goal
        // line, and the tick ends beyond both lines.
        ball.Position = new Vector3(pitch.HalfLength - 0.05f, 0.11f, pitch.HalfWidth - 0.01f);
        ball.PreviousPosition = ball.Position;
        ball.Velocity = new Vector3(12f, 0f, 12f);
        ball.LastTouchedByTeam = TeamId.Away;
        ball.LastTouchedByPlayerId = 12;

        new BallPhysicsSolver().Step(ball, Dt);

        Assert.True(ball.BoundaryCrossings.Count >= 2,
            $"expected both a touchline and a goal-line crossing, got {ball.BoundaryCrossings.Count}");
        Assert.Equal(BallBoundary.TouchlinePositiveZ, ball.BoundaryCrossings[0].Boundary);
        Assert.True(ball.BoundaryCrossings[0].ElapsedSeconds <= ball.BoundaryCrossings[1].ElapsedSeconds,
            "crossings must be reported in the order they happened");
        Assert.True(MathF.Abs(ball.Position.X) > pitch.HalfLength + 0.11f, "the tick must end beyond the goal line");

        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(MatchPhase.ThrowIn, rules.Phase);
        Assert.Equal(TeamId.Home, rules.RestartTeam);
        Assert.Equal(pitch.HalfWidth, rules.RestartSpot.Z, 3);
        Assert.Equal(BallHoldKind.ThrowInOverhead, ball.HoldKind);
    }

    /// <summary>
    /// The whole-ball rule must not turn a shot that rebounds off the frame back into play into a goal.
    /// </summary>
    [Fact]
    public void F20_PostRebound_IsNotAGoal()
    {
        var pitch = new PitchDimensions();
        var (rules, players, ball) = BoundaryScenario();
        ball.Position = new Vector3(pitch.HalfLength - 0.6f, 0.5f, 3.3f);
        ball.PreviousPosition = ball.Position;
        ball.Velocity = new Vector3(10f, 0f, 6f);

        var solver = new BallPhysicsSolver();
        for (int i = 0; i < 30; i++)
        {
            solver.Step(ball, Dt);
            Assert.DoesNotContain(ball.BoundaryCrossings, c => c.Boundary == BallBoundary.GoalLinePositiveX);
            rules.StepRules(players, ball, 2700f, Dt);
            Assert.Equal(MatchPhase.FirstHalf, rules.Phase);
        }

        Assert.Equal(0, rules.HomeScore + rules.AwayScore);
        Assert.True(MathF.Abs(ball.Position.X) <= pitch.HalfLength,
            $"post rebound left the ball outside the field at X={ball.Position.X:F2}");
    }

    /// <summary>
    /// Audit F20: the out-of-play plane was a hard-coded 0.11 m. IFAB Law 9 requires the WHOLE ball to
    /// cross the line, so the plane must follow the configured ball radius.
    /// </summary>
    [Fact]
    public void F20_WholeBallMustPassTheLine_WithTheConfiguredRadius()
    {
        var pitch = new PitchDimensions();
        var position = new Vector3(pitch.HalfLength + 0.15f, 0.5f, 0f);

        var (bigRules, bigPlayers, bigBall) = BoundaryScenario(ballRadius: 0.20f);
        bigBall.Position = position;
        bigRules.StepRules(bigPlayers, bigBall, 2700f, Dt);
        Assert.Equal(MatchPhase.FirstHalf, bigRules.Phase);

        var (rules, players, ball) = BoundaryScenario();
        ball.Position = position;
        rules.StepRules(players, ball, 2700f, Dt);
        Assert.Equal(MatchPhase.GoalScored, rules.Phase);

        // The solver records crossings against the same configured plane.
        var solver = new BallPhysicsSolver(new BallPhysicsParameters { Radius = 0.20f }, pitch);
        var physicsBall = new BallState
        {
            Position = new Vector3(pitch.HalfLength - 0.2f, 0.11f, 0f),
            PreviousPosition = new Vector3(pitch.HalfLength - 0.2f, 0.11f, 0f),
            Velocity = new Vector3(20f, 0f, 0f)
        };
        for (int i = 0; i < 5 && physicsBall.BoundaryCrossings.Count == 0; i++)
            solver.Step(physicsBall, Dt);

        Assert.Single(physicsBall.BoundaryCrossings);
        BallBoundaryCrossing crossing = physicsBall.BoundaryCrossings[0];
        Assert.Equal(pitch.HalfLength + 0.20f, crossing.LineCoordinate, 3);
        Assert.Equal(0.20f, crossing.BallRadius, 3);
    }

    /// <summary>
    /// Audit F20: a goal scored by the attacking team carries the scorer, not just the last toucher.
    /// </summary>
    [Fact]
    public void F20_AttackerGoal_IsCreditedToTheScorer()
    {
        var pitch = new PitchDimensions();
        var (rules, players, ball) = BoundaryScenario();
        ball.Position = new Vector3(pitch.HalfLength + 0.3f, 0.5f, 0f);
        ball.LastTouchedByPlayerId = 9;
        ball.LastTouchedByTeam = TeamId.Home;

        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(MatchPhase.GoalScored, rules.Phase);
        Assert.Equal(1, rules.HomeScore);
        MatchRuleEvent goal = rules.Events.Last(e => e.EventType == "Goal");
        Assert.Equal(TeamId.Home, goal.Team);
        Assert.Equal(9, goal.ScorerPlayerId);
        Assert.False(goal.IsOwnGoal);
        Assert.Null(goal.OwnGoalPlayerId);
        Assert.Equal(9, goal.PlayerId);
    }

    /// <summary>
    /// Audit F20: a keeper's save is a deflection, not a deliberate play. A shot the keeper can only
    /// parry into the net is the shooter's goal, not an own goal by the keeper.
    /// </summary>
    [Fact]
    public void F20_ShotParriedIntoTheNet_StaysTheShootersGoal()
    {
        var pitch = new PitchDimensions();
        var (rules, players, ball) = BoundaryScenario();

        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(1, BallContactKind.Kick, 9, TeamId.Home, ball.Position) { Intent = KickIntentType.Shot } });

        ball.LastTouchedByPlayerId = 12;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Save, 12, TeamId.Away, ball.Position) { IsParry = true } });

        ball.Position = new Vector3(pitch.HalfLength + 0.3f, 0.5f, 0f);
        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(1, rules.HomeScore);
        MatchRuleEvent goal = rules.Events.Last(e => e.EventType == "Goal");
        Assert.Equal(9, goal.ScorerPlayerId);
        Assert.False(goal.IsOwnGoal);
        // The event still records the physical last touch separately from the attribution.
        Assert.Equal(12, goal.PlayerId);
    }

    /// <summary>
    /// Audit F20: a defender's deliberate play into their own net is an own goal, attributed to that
    /// defender rather than to the attacking team's last shot.
    /// </summary>
    [Fact]
    public void F20_DefenderPutsItIntoTheirOwnNet_IsAnOwnGoal()
    {
        var pitch = new PitchDimensions();
        var (rules, players, ball) = BoundaryScenario();

        // Home #9 shoots, but the away centre-back's clearance sends it into his own goal.
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(1, BallContactKind.Kick, 9, TeamId.Home, ball.Position) { Intent = KickIntentType.Shot } });

        ball.LastTouchedByPlayerId = 13;
        ball.LastTouchedByTeam = TeamId.Away;
        rules.StepRules(players, ball, 2700f, Dt,
            new[] { new BallContactEvent(2, BallContactKind.Kick, 13, TeamId.Away, ball.Position) { Intent = KickIntentType.Clearance } });

        ball.Position = new Vector3(pitch.HalfLength + 0.3f, 0.5f, 0f);
        rules.StepRules(players, ball, 2700f, Dt);

        Assert.Equal(1, rules.HomeScore);
        Assert.Equal(0, rules.AwayScore);
        MatchRuleEvent goal = rules.Events.Last(e => e.EventType == "Goal");
        Assert.Equal(TeamId.Home, goal.Team);
        Assert.True(goal.IsOwnGoal);
        Assert.Equal(13, goal.OwnGoalPlayerId);
        Assert.Null(goal.ScorerPlayerId);
        Assert.Equal(13, goal.PlayerId);
    }

    // ---------------------------------------------------------------------
    // Batch 19 — F22 (player contact geometry)
    // ---------------------------------------------------------------------

    private static FootballerState LandedPlayer(int id, TeamId team, Vector3 position, float strength = 0.78f) => new()
    {
        Id = id,
        Team = team,
        ShirtNumber = id,
        Role = TacticalRole.CentralMidfielder,
        Position = position,
        Attributes = new PlayerAttributes { Strength01 = strength },
        Tendencies = new PlayerTendencies(),
        LastCommand = FootballerCommand.Idle
    };

    private static void StepPlayers(FootballerState[] players)
    {
        var ball = new BallState { Position = new Vector3(20f, 0.11f, 20f), LastTouchedByTeam = TeamId.Home };
        new FootballerExecutionSystem(new PitchDimensions()).UpdateLocomotionAndContacts(
            players, ball, new SeededRandom(1), Dt);
    }

    /// <summary>
    /// Audit F22: exactly coincident centres were skipped, so two players could occupy the same spot
    /// forever. They must be separated, deterministically.
    /// </summary>
    [Fact]
    public void F22_CoincidentPlayers_AreSeparatedDeterministically()
    {
        static (Vector3 A, Vector3 B) Run()
        {
            var a = LandedPlayer(8, TeamId.Home, new Vector3(5f, 0f, -3f));
            var b = LandedPlayer(9, TeamId.Home, new Vector3(5f, 0f, -3f));
            StepPlayers(new[] { a, b });
            return (a.Position, b.Position);
        }

        var first = Run();
        float distance = Vector2.Distance(new(first.A.X, first.A.Z), new(first.B.X, first.B.Z));
        Assert.True(distance >= FootballerState.CapsuleRadius * 2.0f - 1e-3f,
            $"coincident players stayed {distance:F3} m apart");
        Assert.True(SimMath.IsFinite(first.A) && SimMath.IsFinite(first.B));

        var second = Run();
        Assert.Equal(first.A, second.A);
        Assert.Equal(first.B, second.B);
    }

    /// <summary>
    /// Audit F22: a player whose body clears the other's head is not a horizontal contact, so an
    /// airborne player must not be pushed sideways by a grounded one.
    /// </summary>
    [Fact]
    public void F22_AirbornePlayerClearingAGroundedOne_IsNotPushedHorizontally()
    {
        var jumper = LandedPlayer(8, TeamId.Home, new Vector3(5f, 2.4f, -3f));
        var grounded = LandedPlayer(9, TeamId.Home, new Vector3(5f, 0f, -3f));

        StepPlayers(new[] { jumper, grounded });

        Assert.Equal(5f, jumper.Position.X, 3);
        Assert.Equal(-3f, jumper.Position.Z, 3);
        Assert.Equal(5f, grounded.Position.X, 3);
        Assert.Equal(-3f, grounded.Position.Z, 3);
    }

    /// <summary>
    /// The vertical rule must not stop two players on the ground from separating, nor players whose
    /// bodies still overlap vertically (a normal jump).
    /// </summary>
    [Fact]
    public void F22_GroundedAndPartlyAirbornePairs_StillCollide()
    {
        var a = LandedPlayer(8, TeamId.Home, new Vector3(5f, 0f, -3f));
        var b = LandedPlayer(9, TeamId.Home, new Vector3(5.2f, 0f, -3f));
        StepPlayers(new[] { a, b });
        float groundedDistance = Vector2.Distance(new(a.Position.X, a.Position.Z), new(b.Position.X, b.Position.Z));
        Assert.True(groundedDistance >= FootballerState.CapsuleRadius * 2.0f - 1e-3f,
            $"grounded pair stayed {groundedDistance:F3} m apart");

        var lowJumper = LandedPlayer(10, TeamId.Home, new Vector3(-5f, 0.6f, 3f));
        var below = LandedPlayer(11, TeamId.Home, new Vector3(-4.8f, 0f, 3f));
        StepPlayers(new[] { lowJumper, below });
        float airborneDistance = Vector2.Distance(new(lowJumper.Position.X, lowJumper.Position.Z), new(below.Position.X, below.Position.Z));
        Assert.True(airborneDistance >= FootballerState.CapsuleRadius * 2.0f - 1e-3f,
            $"partly airborne pair stayed {airborneDistance:F3} m apart");
    }

    /// <summary>
    /// Degenerate strength attributes must not divide by zero and poison the positions with NaNs.
    /// </summary>
    [Fact]
    public void F22_ZeroStrengthPlayers_DoNotProduceNonFinitePositions()
    {
        var a = LandedPlayer(8, TeamId.Home, new Vector3(0f, 0f, 0f), strength: 0f);
        var b = LandedPlayer(9, TeamId.Home, new Vector3(0.1f, 0f, 0f), strength: 0f);

        StepPlayers(new[] { a, b });

        Assert.True(SimMath.IsFinite(a.Position) && SimMath.IsFinite(b.Position));
        Assert.True(SimMath.IsFinite(a.Velocity) && SimMath.IsFinite(b.Velocity));
        float distance = Vector2.Distance(new(a.Position.X, a.Position.Z), new(b.Position.X, b.Position.Z));
        Assert.True(distance >= FootballerState.CapsuleRadius * 2.0f - 1e-3f,
            $"zero-strength pair stayed {distance:F3} m apart");
    }

    // ---------------------------------------------------------------------
    // Batch 5 — F12 (keeper eligibility/threat), F02 (parry spin)
    // ---------------------------------------------------------------------

    private static (GoalkeeperController Controller, FootballerState Keeper, BallState Ball) KeeperScenario(
        Vector3 keeperPosition, Vector3 ballPosition, Vector3 ballVelocity, Vector3? spin = null)
    {
        var keeper = Player(1, TeamId.Home, TacticalRole.Goalkeeper, keeperPosition);
        keeper.LastCommand = FootballerCommand.Idle;
        var ball = new BallState
        {
            Position = ballPosition,
            Velocity = ballVelocity,
            AngularVelocity = spin ?? Vector3.Zero,
            LastTouchedByTeam = TeamId.Away
        };
        return (new GoalkeeperController(new PitchDimensions()), keeper, ball);
    }

    /// <summary>
    /// Audit F02: a parry kept the incoming rolling spin, which then drove the ball back toward the
    /// goal it had just been pushed away from.
    /// </summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(24f)]
    [InlineData(120f)]
    public void F02_Parry_NeverSendsTheBallBackTowardItsOwnGoal(float incomingSpinZ)
    {
        var pitch = new PitchDimensions();
        var (_, keeper, ball) = KeeperScenario(
            new Vector3(-51.7f, 0f, 0f),
            new Vector3(-51.0f, 0.11f, 0f),
            new Vector3(-16f, 0f, 0f),
            new Vector3(0f, 0f, incomingSpinZ));

        new FootballerExecutionSystem(pitch).UpdateLocomotionAndContacts(
            new[] { keeper }, ball, new SeededRandom(1), Dt);

        Assert.Equal("GK:ReflexParry", keeper.LastExecutionDiagnostic);
        Assert.True(ball.Velocity.X > 0f,
            $"Parry left the ball travelling toward its own goal (velX={ball.Velocity.X:F2})");

        var solver = new BallPhysicsSolver();
        float mostGoalwardVelocity = 0f;
        bool crossedOwnGoalLine = false;
        for (int i = 0; i < 180; i++)
        {
            solver.Step(ball, Dt);
            mostGoalwardVelocity = MathF.Min(mostGoalwardVelocity, ball.Velocity.X);
            if (ball.Position.X < -pitch.HalfLength - 0.11f && MathF.Abs(ball.Position.Z) < pitch.HalfGoalWidth)
                crossedOwnGoalLine = true;
        }

        Assert.False(crossedOwnGoalLine, "Parry returned the ball into its own goal");
        Assert.True(mostGoalwardVelocity > -0.5f,
            $"Ball was driven back toward its own goal at {mostGoalwardVelocity:F2} m/s");
    }

    /// <summary>
    /// Incoming spin must not decide a parry's outcome: identical shots with different spin must
    /// leave the goalkeeper in the same state.
    /// </summary>
    [Fact]
    public void F02_Parry_OutcomeIsIndependentOfIncomingSpin()
    {
        var pitch = new PitchDimensions();
        Vector3 FinalStateFor(float spinZ)
        {
            var (_, keeper, ball) = KeeperScenario(
                new Vector3(-51.7f, 0f, 0f),
                new Vector3(-51.0f, 0.11f, 0f),
                new Vector3(-16f, 0f, 0f),
                new Vector3(0f, 0f, spinZ));
            new FootballerExecutionSystem(pitch).UpdateLocomotionAndContacts(
                new[] { keeper }, ball, new SeededRandom(1), Dt);
            return ball.Velocity;
        }

        Assert.Equal(FinalStateFor(0f), FinalStateFor(120f));
    }

    /// <summary>
    /// Audit F12: the save branch fired for any fast ball with an opposing last touch, including a
    /// ball travelling away from the keeper's goal.
    /// </summary>
    [Fact]
    public void F12_Save_RequiresBallMovingTowardOwnGoal()
    {
        var (_, keeper, ball) = KeeperScenario(
            new Vector3(-51.7f, 0f, 0f),
            new Vector3(-51.0f, 0.11f, 0f),
            new Vector3(8f, 0f, 0f)); // moving away from the -X goal

        new FootballerExecutionSystem(new PitchDimensions()).UpdateLocomotionAndContacts(
            new[] { keeper }, ball, new SeededRandom(1), Dt);

        Assert.DoesNotContain("Save", keeper.LastExecutionDiagnostic);
        Assert.DoesNotContain("Catch", keeper.LastExecutionDiagnostic);
    }

    /// <summary>
    /// Audit F12: the keeper decided distribution at ~1.24 m while its standing contact reach is
    /// ~0.84 m, so it could start walking away from a ball it could not yet play.
    /// </summary>
    [Fact]
    public void F12_Keeper_DoesNotDistributeOutsideHandlingReach()
    {
        var keeper = Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-51.9f, 0f, 0f));
        keeper.LastCommand = FootballerCommand.Idle;
        var ball = new BallState
        {
            Position = new Vector3(-50.7f, 0.11f, 0f), // 1.2 m away: inside the old 1.24 m gate
            LastTouchedByTeam = TeamId.Home
        };

        var cmd = new GoalkeeperController(new PitchDimensions())
            .Decide(Observe(keeper, new[] { keeper }, ball), Dt);

        Assert.Equal(KickIntentType.None, cmd.KickType);
    }

    /// <summary>
    /// Audit F12: handling was purely planar, so a ball over the keeper's head counted as controlled.
    /// </summary>
    [Fact]
    public void F12_Keeper_DoesNotHandleBallAboveReachHeight()
    {
        var keeper = Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-51.9f, 0f, 0f));
        keeper.LastCommand = FootballerCommand.Idle;
        var ball = new BallState
        {
            Position = new Vector3(-51.5f, 3.0f, 0f), // directly overhead, above the 2.42 m reach
            LastTouchedByTeam = TeamId.Home
        };

        var cmd = new GoalkeeperController(new PitchDimensions())
            .Decide(Observe(keeper, new[] { keeper }, ball), Dt);

        Assert.Equal(KickIntentType.None, cmd.KickType);
    }

    /// <summary>
    /// Audit F12: an already-passed ball used |ballX - keeperX|, so it still looked like a future
    /// shot and triggered a dive.
    /// </summary>
    [Fact]
    public void F12_Keeper_DoesNotDiveForBallThatAlreadyPassed()
    {
        var keeper = Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-51.6f, 0f, 0f));
        keeper.LastCommand = FootballerCommand.Idle;
        var ball = new BallState
        {
            Position = new Vector3(-52.3f, 0.11f, 0f), // behind the keeper, still travelling -X
            Velocity = new Vector3(-12f, 0f, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 12
        };

        var controller = new GoalkeeperController(new PitchDimensions());
        controller.Decide(Observe(keeper, new[] { keeper }, ball), Dt);

        Assert.DoesNotContain("DiveSave", controller.GetDebugSummary());
    }

    // ---------------------------------------------------------------------
    // Batch 6 — F01 (shared pass planner)
    // ---------------------------------------------------------------------

    /// <summary>Reception reach used by the execution system for a teammate collecting a pass.</summary>
    private const float ReceptionReachMeters = 0.75f * 1.65f; // ReachRadius * 1.65 ≈ 1.24 m

    /// <summary>
    /// Plans a pass, executes the kick through the real execution layer, then flies the ball with the
    /// real physics solver while the receiver keeps running. Returns the closest approach.
    /// </summary>
    private static (float ClosestApproach, float ArrivalSpeed, PassPlan Plan) MeasurePlannedPass(
        Vector2 ballOrigin,
        Vector2 receiverPosition,
        Vector2 receiverVelocity)
    {
        var pitch = new PitchDimensions();
        var planner = new PassPlanner(pitch);
        var plan = planner.PlanGroundPass(ballOrigin, 9, receiverPosition, receiverVelocity, 8.0f);
        Assert.True(plan.Feasible, "Planner rejected a pass a player could physically make");

        var passer = Player(8, TeamId.Home, TacticalRole.CentralMidfielder,
            new Vector3(ballOrigin.X - 0.4f, 0f, ballOrigin.Y));
        var ball = new BallState
        {
            Position = new Vector3(ballOrigin.X, 0.11f, ballOrigin.Y),
            LastTouchedByTeam = TeamId.Home
        };
        passer.LastCommand = new FootballerCommand(
            Vector2.Zero, plan.AimDirectionXZ, false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass,
            new Vector3(plan.AimDirectionXZ.X, 0f, plan.AimDirectionXZ.Y),
            plan.Power01, 0f);

        new FootballerExecutionSystem(pitch).UpdateLocomotionAndContacts(
            new[] { passer }, ball, new SeededRandom(1), Dt);

        Assert.NotEqual(KickIntentType.None, passer.LastCommand.KickType);

        var solver = new BallPhysicsSolver();
        float closest = float.MaxValue;
        float speedAtClosest = 0f;
        for (int i = 1; i <= 300; i++)
        {
            solver.Step(ball, Dt);
            Vector2 receiverAtTime = receiverPosition + receiverVelocity * (i * Dt);
            float miss = Vector2.Distance(new Vector2(ball.Position.X, ball.Position.Z), receiverAtTime);
            if (miss < closest)
            {
                closest = miss;
                speedAtClosest = new Vector2(ball.Velocity.X, ball.Velocity.Z).Length();
            }
        }

        return (closest, speedAtClosest, plan);
    }

    [Theory]
    [InlineData(5f, 0f, 0f)]      // stationary short
    [InlineData(10f, 0f, 0f)]     // stationary medium
    [InlineData(20f, 0f, 0f)]     // stationary long
    [InlineData(30f, 0f, 0f)]     // stationary very long
    [InlineData(20f, 0f, 6f)]     // lateral run at 6 m/s (the audit's measured case)
    [InlineData(10f, 4f, 0f)]     // running away from the passer
    [InlineData(20f, -6f, 0f)]    // running toward the passer
    [InlineData(20f, 2f, 5f)]     // diagonal run
    public void F01_PlannedPass_ArrivesWithinReceptionReach(float distance, float runAway, float runLateral)
    {
        var receiverPosition = new Vector2(distance, 0f);
        var receiverVelocity = new Vector2(runAway, runLateral);

        var (closest, arrivalSpeed, _) = MeasurePlannedPass(Vector2.Zero, receiverPosition, receiverVelocity);

        Assert.True(closest <= ReceptionReachMeters,
            $"Closest approach {closest:F2} m exceeds reception reach {ReceptionReachMeters:F2} m " +
            $"(distance {distance} m, run {receiverVelocity})");
        Assert.True(arrivalSpeed <= 18f, $"Arrival speed {arrivalSpeed:F1} m/s is not trapable");
    }

    /// <summary>
    /// A ground pass cannot catch a sprinter running directly away — the handoff asks the planner to
    /// reject such a pass rather than aim somewhere optimistic. Rejection must be reported, not faked.
    /// </summary>
    [Fact]
    public void F01_UnreachableRunner_IsReportedInfeasible()
    {
        var planner = new PassPlanner(new PitchDimensions());
        var plan = planner.PlanGroundPass(
            Vector2.Zero,
            9,
            new Vector2(20f, 0f),
            new Vector2(6f, 0f),   // sprinting straight away
            8.0f);

        Assert.False(plan.Feasible, "Planner claimed it could catch a sprinter running away");
    }

    /// <summary>The same geometry mirrored for a team attacking in -X.</summary>
    [Fact]
    public void F01_PlannedPass_WorksInBothAttackDirections()
    {
        var (closest, _, _) = MeasurePlannedPass(
            Vector2.Zero,
            new Vector2(-20f, 0f),
            new Vector2(0f, -6f));

        Assert.True(closest <= ReceptionReachMeters, $"Mirrored direction miss was {closest:F2} m");
    }

    /// <summary>
    /// The defect that started the audit: a 20 m pass to a runner moving laterally at 6 m/s used to
    /// miss by 8.07 m because the receiver was led by at most 0.35 s.
    /// </summary>
    [Fact]
    public void F01_LateralRunnerLead_IsNoLongerAFractionOfASecond()
    {
        var (closest, _, plan) = MeasurePlannedPass(
            Vector2.Zero,
            new Vector2(20f, 0f),
            new Vector2(0f, 6f));

        Assert.True(plan.FlightTimeSeconds > 1.0f,
            $"Planner still assumes a sub-second flight time ({plan.FlightTimeSeconds:F2} s)");
        Assert.True(closest < 1.0f, $"Closest approach was {closest:F2} m");
    }

    // ---------------------------------------------------------------------
    // F01b — the human "call for pass" path (reported from play)
    // ---------------------------------------------------------------------

    private static (bool Found, string Offered, float ClosestToPath, float ClosestToStart, float Power, Vector2 Aim, Vector2 EndBall) MeasureCallForPass(
        bool throughBall,
        Vector2 callerVelocity)
    {
        var pitch = new PitchDimensions();
        var comms = new MatchCommunicationContext();
        var passer = Player(8, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var caller = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(14f, 0f, 3f));
        caller.Velocity = new Vector3(callerVelocity.X, 0f, callerVelocity.Y);
        Vector2 callerStart = new(caller.Position.X, caller.Position.Z);

        var ball = new BallState
        {
            Position = new Vector3(0.4f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 8
        };

        var ai = new TacticalUtilityAiController(pitch, comms);
        var obs = Observe(passer, new[] { passer, caller }, ball);

        comms.RaiseCallForPass(TeamId.Home, 9, 2.5f, throughBall);
        for (int i = 0; i < 12; i++) ai.Decide(obs, Dt);

        var candidate = ai.LastCandidates.FirstOrDefault(c => c.ActionName.Contains("To#9"));
        if (candidate.ActionName is null)
            return (false, string.Join(" | ", ai.LastCandidates.Select(c => c.ActionName)), float.NaN, float.NaN, 0f, Vector2.Zero, Vector2.Zero);

        passer.LastCommand = candidate.Command;
        new FootballerExecutionSystem(pitch).UpdateLocomotionAndContacts(
            new[] { passer }, ball, new SeededRandom(1), Dt);

        var solver = new BallPhysicsSolver();
        float closestToPath = float.MaxValue;
        float closestToStart = float.MaxValue;
        for (int i = 1; i <= 300; i++)
        {
            solver.Step(ball, Dt);
            Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);
            closestToStart = MathF.Min(closestToStart, Vector2.Distance(ballXZ, callerStart));
            closestToPath = MathF.Min(closestToPath,
                Vector2.Distance(ballXZ, callerStart + callerVelocity * (i * Dt)));
        }

        return (true, candidate.ActionName, closestToPath, closestToStart, candidate.Command.KickPower01,
            new Vector2(candidate.Command.KickAimDirectionXZ.X, candidate.Command.KickAimDirectionXZ.Z), EndBall: new Vector2(ball.Position.X, ball.Position.Z));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F01b_CallForPass_ReachesTheCaller(bool throughBall)
    {
        var (found, offered, closestToPath, _, power, aim, _) = MeasureCallForPass(throughBall, new Vector2(2f, 3f));

        Assert.True(found, $"No pass to the caller was offered. AI offered: {offered}");

        if (!throughBall)
        {
            Assert.True(closestToPath <= 1.5f,
                $"Pass missed the caller by {closestToPath:F2} m (power={power:F2}, aim={aim})");
        }
    }

    /// <summary>
    /// A "through" call must be played into the space the caller is running into — ahead of them along
    /// their run, not toward the goal and not at their feet (reported from play with a screenshot).
    /// </summary>
    [Fact]
    public void F01b_ThroughCall_IsPlayedAheadAlongTheRunDirection()
    {
        Vector2 runDirection = Vector2.Normalize(new Vector2(2f, 3f));
        var (found, offered, _, _, power, aim, endBall) = MeasureCallForPass(true, new Vector2(2f, 3f));

        Assert.True(found, $"No through pass was offered. AI offered: {offered}");

        Vector2 callerStart = new(14f, 3f);
        Vector2 toBall = endBall - callerStart;
        float aheadAlongRun = Vector2.Dot(toBall, runDirection);
        float acrossRun = MathF.Abs(Vector2.Dot(toBall, new Vector2(-runDirection.Y, runDirection.X)));

        Assert.True(aheadAlongRun >= 3f,
            $"Through ball ended {aheadAlongRun:F1} m along the run (expected space ahead), aim={aim}, power={power:F2}");
        Assert.True(acrossRun <= 4f,
            $"Through ball was {acrossRun:F1} m off the runner's line");
    }

    /// <summary>
    /// Reported requirement: when the human *asks* for the pass, the button hold must not set the
    /// power — the AI decides how hard to play it.
    /// </summary>
    [Fact]
    public void F01b_CallForPass_PowerComesFromTheAiNotTheButtonHold()
    {
        float PowerForHold(float hold)
        {
            var comms = new MatchCommunicationContext();
            var human = new HumanInputController(9, comms);
            var caller = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(14f, 0f, 3f));
            var passer = Player(8, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
            var ball = new BallState
            {
                Position = new Vector3(0.4f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 8
            };

            // The human presses pass while off the ball, holding for a given duration.
            human.ReleaseChargedKick(KickIntentType.GroundPass, hold);
            human.Decide(Observe(caller, new[] { passer, caller }, ball), Dt);
            Assert.True(comms.HasActiveCall, "The call for pass was not raised");

            var ai = new TacticalUtilityAiController(new PitchDimensions(), comms);
            for (int i = 0; i < 12; i++) ai.Decide(Observe(passer, new[] { passer, caller }, ball), Dt);

            var candidate = ai.LastCandidates.FirstOrDefault(c => c.ActionName.Contains("To#9"));
            Assert.True(candidate.ActionName is not null, "No pass to the caller was offered");
            return candidate.Command.KickPower01;
        }

        float lightTap = PowerForHold(0.22f);
        float longHold = PowerForHold(0.95f);

        Assert.Equal(lightTap, longHold, 3);
    }

    /// <summary>
    /// A sprinting caller must not be "led" far upfield: if they stop or turn, an unbounded lead
    /// puts the ball nowhere near them, which is exactly what was reported from play.
    /// </summary>
    [Fact]
    public void F01b_CallForPass_SprintingCaller_GetsTheBallNearWhereTheyAre()
    {
        var (found, offered, _, closestToStart, power, aim, _) = MeasureCallForPass(false, new Vector2(0f, 8f));

        Assert.True(found, $"No pass to the caller was offered. AI offered: {offered}");
        Assert.True(closestToStart <= 4.5f,
            $"Ball never came within {closestToStart:F1} m of the caller's position when they asked (power={power:F2}, aim={aim})");
    }

    /// <summary>
    /// When the planner cannot connect (e.g. the caller is sprinting away), the call must still be
    /// honoured with a simple pass to feet instead of being silently dropped.
    /// </summary>
    [Fact]
    public void F01b_CallForPass_UnreachableRunner_StillOffersAPassToTheCaller()
    {
        var (found, offered, _, _, _, _, _) = MeasureCallForPass(false, new Vector2(8f, 0f));

        Assert.True(found, $"AI ignored the call and offered: {offered}");
    }

}
