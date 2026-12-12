using System;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Presentation;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Batch 2 (ai86-rs1) tests: physical dribble moves (CloseControl, BodyFeintLeft/Right, CutBack,
/// KnockOn), anti-spam cooldown, discrete one-shot clearing in IntentExecutor, and procedural
/// presentation pose readability without 3D skeletal animations.
/// </summary>
public sealed class FeintPhysicsTests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState MakePlayer(
        int id,
        TeamId team,
        TacticalRole role,
        Vector3 position,
        Vector2 facing,
        Vector3? velocity = null,
        PlayerAttributes? attributes = null) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = id,
            Role = role,
            Position = position,
            Velocity = velocity ?? Vector3.Zero,
            FacingXZ = Vector2.Normalize(facing),
            Attributes = attributes ?? new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    [Fact]
    public void BodyFeintRight_SellsRightThenExitsLeft_AndAntiSpamCooldownBlocksImmediateRepeat()
    {
        var carrier = MakePlayer(
            7, TeamId.Home, TacticalRole.Winger,
            position: new Vector3(0f, 0f, 0f),
            facing: new Vector2(1f, 0f),
            velocity: new Vector3(4.0f, 0f, 0f),
            attributes: new PlayerAttributes { Dribbling01 = 0.90f, AgilityTurnRate = 10.5f });

        var ball = new BallState
        {
            Position = new Vector3(0.42f, BallGeometry.DefaultRadius, 0f),
            Velocity = new Vector3(4.0f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = carrier.Id
        };

        var exec = new FootballerExecutionSystem(Pitch);
        var solver = new BallPhysicsSolver(null, Pitch);

        // Trigger one-shot BodyFeintRight on tick 1; clear one-shot on subsequent ticks (matching Rule 4).
        carrier.LastCommand = FootballerCommand.Idle with
        {
            DesiredMoveDirectionXZ = new Vector2(1f, 0f),
            DesiredFacingDirectionXZ = new Vector2(1f, 0f),
            DribbleIntent = new DribbleIntent(DribbleKind.BodyFeintRight, Vector2.Zero)
        };

        bool sawSell = false;
        bool sawExit = false;
        float maxPositiveSellZ = 0f;
        float minNegativeExitZ = 0f;

        for (int tick = 1; tick <= 35; tick++)
        {
            if (tick == 2)
            {
                carrier.LastCommand = carrier.LastCommand with { DribbleIntent = DribbleIntent.None };
            }

            exec.UpdateLocomotionAndContacts(new[] { carrier }, ball, new SeededRandom((ulong)tick), Dt, tick: tick);
            solver.Step(ball, Dt);

            if (carrier.FeintPhase == DribbleFeintPhase.Sell)
            {
                sawSell = true;
                maxPositiveSellZ = MathF.Max(maxPositiveSellZ, carrier.FacingXZ.Y);
            }
            else if (carrier.FeintPhase == DribbleFeintPhase.Exit)
            {
                sawExit = true;
                minNegativeExitZ = MathF.Min(minNegativeExitZ, carrier.FacingXZ.Y);
            }
        }

        Assert.True(sawSell, "BodyFeintRight must enter Sell phase");
        Assert.True(sawExit, "BodyFeintRight must transition from Sell to Exit phase");
        Assert.True(maxPositiveSellZ > 0.25f, $"Sell phase should rotate facing right (+Z), got max Z={maxPositiveSellZ:F2}");
        Assert.True(minNegativeExitZ < -0.35f, $"Exit phase should break left (-Z), got min Z={minNegativeExitZ:F2}");
        Assert.True(ball.Position.Z < -0.40f, $"Ball should exit cleanly into the -Z lane, got Z={ball.Position.Z:F2}");

        // Anti-spam cooldown: immediately requesting another feint while cooldown > 0 must not trigger.
        carrier.DribbleMoveCooldownTimer = 0.40f;
        carrier.LastCommand = carrier.LastCommand with
        {
            DribbleIntent = new DribbleIntent(DribbleKind.BodyFeintLeft, Vector2.Zero)
        };
        exec.UpdateLocomotionAndContacts(new[] { carrier }, ball, new SeededRandom(99), Dt, tick: 36);
        Assert.Equal(DribbleFeintPhase.None, carrier.FeintPhase);
    }

    [Fact]
    public void KnockOn_PushesBallAheadIntoOpenGrass_AndUnlocksBurstCarrySpeed()
    {
        var carrier = MakePlayer(
            11, TeamId.Home, TacticalRole.Winger,
            position: new Vector3(0f, 0f, 0f),
            facing: new Vector2(1f, 0f),
            velocity: new Vector3(5.5f, 0f, 0f),
            attributes: new PlayerAttributes { Dribbling01 = 0.88f, MaxSprintSpeed = 9.0f });

        var ball = new BallState
        {
            Position = new Vector3(0.45f, BallGeometry.DefaultRadius, 0f),
            Velocity = new Vector3(5.5f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = carrier.Id
        };

        var exec = new FootballerExecutionSystem(Pitch);
        var solver = new BallPhysicsSolver(null, Pitch);

        carrier.LastCommand = FootballerCommand.Idle with
        {
            DesiredMoveDirectionXZ = new Vector2(1f, 0f),
            DesiredFacingDirectionXZ = new Vector2(1f, 0f),
            Sprint = true,
            DribbleIntent = new DribbleIntent(DribbleKind.KnockOn, new Vector2(1f, 0f))
        };

        exec.UpdateLocomotionAndContacts(new[] { carrier }, ball, new SeededRandom(1), Dt, tick: 1);
        solver.Step(ball, Dt);

        Assert.Equal("KnockOn", carrier.LastExecutionDiagnostic);
        Assert.True(carrier.KnockOnBurstTimer > 0.50f, $"KnockOn must arm burst timer, got {carrier.KnockOnBurstTimer:F2}s");
        Assert.True(ball.Velocity.X > 8.5f, $"KnockOn must push ball briskly ahead, got Vx={ball.Velocity.X:F2}");

        carrier.LastCommand = carrier.LastCommand with { DribbleIntent = DribbleIntent.None };
        float maxLead = 0f;
        for (int tick = 2; tick <= 18; tick++)
        {
            exec.UpdateLocomotionAndContacts(new[] { carrier }, ball, new SeededRandom((ulong)tick), Dt, tick: tick);
            solver.Step(ball, Dt);
            maxLead = MathF.Max(maxLead, ball.Position.X - carrier.Position.X);
        }

        Assert.True(maxLead >= 1.10f, $"KnockOn should create real ball lead ahead of feet, got {maxLead:F2} m");
    }

    [Fact]
    public void CutBack_ReversesCarrierAndBallBehindTravelLine()
    {
        var carrier = MakePlayer(
            10, TeamId.Home, TacticalRole.CentralMidfielder,
            position: new Vector3(10f, 0f, 0f),
            facing: new Vector2(1f, 0f),
            velocity: new Vector3(5.0f, 0f, 0f));

        var ball = new BallState
        {
            Position = new Vector3(10.45f, BallGeometry.DefaultRadius, 0f),
            Velocity = new Vector3(5.0f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = carrier.Id
        };

        var exec = new FootballerExecutionSystem(Pitch);
        var solver = new BallPhysicsSolver(null, Pitch);

        carrier.LastCommand = FootballerCommand.Idle with
        {
            DesiredMoveDirectionXZ = new Vector2(-1f, 0f),
            DesiredFacingDirectionXZ = new Vector2(-1f, 0f),
            DribbleIntent = new DribbleIntent(DribbleKind.CutBack, new Vector2(-1f, 0f))
        };

        for (int tick = 1; tick <= 24; tick++)
        {
            if (tick == 2)
                carrier.LastCommand = carrier.LastCommand with { DribbleIntent = DribbleIntent.None };

            exec.UpdateLocomotionAndContacts(new[] { carrier }, ball, new SeededRandom((ulong)tick), Dt, tick: tick);
            solver.Step(ball, Dt);
        }

        Assert.True(ball.Velocity.X < -1.0f, $"CutBack must drag the ball back toward -X, got Vx={ball.Velocity.X:F2}");
        Assert.True(carrier.FacingXZ.X < -0.5f, $"CutBack must spin carrier around toward -X, got facingX={carrier.FacingXZ.X:F2}");
    }

    [Fact]
    public void IntentExecutor_ClearsOneShotDribbleMoves_WhileKeepingHeldCloseControl()
    {
        FootballerCommand feintCmd = FootballerCommand.Idle with
        {
            DribbleIntent = new DribbleIntent(DribbleKind.BodyFeintLeft, new Vector2(0f, 1f))
        };
        FootballerCommand clearedFeint = IntentExecutor.ClearDiscreteActions(feintCmd);
        Assert.Equal(DribbleKind.None, clearedFeint.DribbleIntent.Kind);

        FootballerCommand closeCmd = FootballerCommand.Idle with
        {
            DribbleIntent = new DribbleIntent(DribbleKind.CloseControl, new Vector2(1f, 0f))
        };
        FootballerCommand clearedClose = IntentExecutor.ClearDiscreteActions(closeCmd);
        Assert.Equal(DribbleKind.CloseControl, clearedClose.DribbleIntent.Kind);
    }

    [Fact]
    public void PresentationDynamics_RendersFeintSellShoulderDrop_AndMissedTackleStumbleReadOnly()
    {
        var carrier = MakePlayer(
            7, TeamId.Home, TacticalRole.Winger, Vector3.Zero, new Vector2(1f, 0f),
            velocity: new Vector3(3.0f, 0f, 0f));
        var ball = new BallState
        {
            Position = new Vector3(0.40f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = carrier.Id
        };

        var plainSolver = new PlayerDynamicsSolver(carrier.Id, isGoalkeeper: false);
        var feintSolver = new PlayerDynamicsSolver(carrier.Id, isGoalkeeper: false);

        var feintCarrier = MakePlayer(
            7, TeamId.Home, TacticalRole.Winger, Vector3.Zero, new Vector2(1f, 0f),
            velocity: new Vector3(3.0f, 0f, 0f));
        feintCarrier.ActiveDribbleMove = DribbleKind.BodyFeintRight;
        feintCarrier.FeintPhase = DribbleFeintPhase.Sell;
        feintCarrier.FeintSideSign = 1f;
        feintCarrier.FeintPhaseTimer = 0.14f;

        for (int tick = 1; tick <= 14; tick++)
        {
            var plainIn = new PlayerDynamicsInput
            {
                Player = carrier,
                VisualPosition = carrier.Position,
                BallPosition = ball.Position,
                ControlsBall = true
            };
            var feintIn = new PlayerDynamicsInput
            {
                Player = feintCarrier,
                VisualPosition = feintCarrier.Position,
                BallPosition = ball.Position,
                ControlsBall = true
            };
            plainSolver.Step(in plainIn, Dt);
            feintSolver.Step(in feintIn, Dt);
        }

        PlayerPose plainPose = plainSolver.Pose;
        PlayerPose feintPose = feintSolver.Pose;

        Assert.True(feintPose.BodyOffset.Y < plainPose.BodyOffset.Y - 0.03f,
            $"BodyFeint Sell must drop centre of gravity (feintY={feintPose.BodyOffset.Y:F3} vs plainY={plainPose.BodyOffset.Y:F3})");
        Assert.True(feintPose.TorsoRotation.X > plainPose.TorsoRotation.X + 0.08f,
            $"BodyFeintRight Sell must roll torso toward +side (feintRoll={feintPose.TorsoRotation.X:F3} vs plainRoll={plainPose.TorsoRotation.X:F3})");
        Assert.True(feintPose.TorsoRotation.Y < plainPose.TorsoRotation.Y - 0.08f,
            $"BodyFeintRight Sell must twist torso right (-TorsoYaw) toward dropped shoulder (feintYaw={feintPose.TorsoRotation.Y:F3} vs plainYaw={plainPose.TorsoRotation.Y:F3})");

        // Moving off-ball defensive jockey must not stack on-ball ShieldCrouch (-0.14 m) on top of JockeyCrouch.
        var jockeyDef = MakePlayer(2, TeamId.Away, TacticalRole.FullBack, Vector3.Zero, new Vector2(-1f, 0f),
            velocity: new Vector3(0f, 0f, 2.5f));
        jockeyDef.LastCommand = FootballerCommand.Idle with { ShieldBall = true };
        var jockeySolver = new PlayerDynamicsSolver(jockeyDef.Id, isGoalkeeper: false);
        for (int tick = 1; tick <= 20; tick++)
        {
            var jIn = new PlayerDynamicsInput
            {
                Player = jockeyDef,
                VisualPosition = jockeyDef.Position,
                BallPosition = ball.Position,
                ControlsBall = false
            };
            jockeySolver.Step(in jIn, Dt);
        }
        Assert.True(jockeySolver.Pose.BodyOffset.Y > -0.14f,
            $"Moving off-ball jockey must not double-crouch with ShieldStance (Y={jockeySolver.Pose.BodyOffset.Y:F3})");

        // Missed-tackle stumble pose.
        var defender = MakePlayer(4, TeamId.Away, TacticalRole.CenterBack, Vector3.Zero, new Vector2(-1f, 0f));
        defender.TackleRecoveryTimer = 0.36f;
        var defSolver = new PlayerDynamicsSolver(defender.Id, isGoalkeeper: false);
        for (int tick = 1; tick <= 12; tick++)
        {
            var defIn = new PlayerDynamicsInput
            {
                Player = defender,
                VisualPosition = defender.Position,
                BallPosition = ball.Position,
                ControlsBall = false
            };
            defSolver.Step(in defIn, Dt);
        }

        PlayerPose stumblePose = defSolver.Pose;
        Assert.True(stumblePose.BodyOffset.Y < -0.02f,
            $"Missed-tackle recovery should show a stumble crouch drop (Y={stumblePose.BodyOffset.Y:F3})");
    }
}
