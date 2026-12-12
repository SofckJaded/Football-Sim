using System;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Batch 2 (ai86-rs1) FIFA-style human control tests: dribble-move buffering, CloseControl modifier,
/// Fake-Shot cancel into body feint / cut-back, Running Jockey, and contextual incoming-pass ReceptionIntent.
/// </summary>
public sealed class HumanDribbleControlTests
{
    private const float Dt = SimConstants.FixedDeltaTime;

    private static FootballerObservation BuildObservation(
        int selfId,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 ballVelXZ,
        BallControlState ballState,
        int? lastTouchPlayerId,
        TeamId lastTouchTeam,
        int? intendedReceiverId = null,
        params PerceivedEntity[] visible) =>
        new()
        {
            SelfId = selfId,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Winger,
            SelfPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(ballXZ.X, 0.11f, ballXZ.Y),
            PerceivedBallVelocity = new Vector3(ballVelXZ.X, 0f, ballVelXZ.Y),
            PossessingTeam = lastTouchTeam,
            BallLastTouchedByPlayerId = lastTouchPlayerId,
            BallLastTouchedByTeam = lastTouchTeam,
            BallControlState = ballState,
            BallControllingPlayerId = ballState == BallControlState.Controlled ? lastTouchPlayerId : null,
            IntendedReceiverId = intendedReceiverId,
            TacticalAnchorPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 100,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };

    [Fact]
    public void FakeShotCancel_ClearsShotCharge_AndEmitsBodyFeintOrCutBackTowardStick()
    {
        var human = new HumanInputController(7)
        {
            MoveStickXZ = new Vector2(0.5f, 0.866f) // steering right (+Z) relative to +X facing
        };

        FootballerObservation onBall = BuildObservation(
            selfId: 7,
            selfXZ: Vector2.Zero,
            ballXZ: new Vector2(0.40f, 0f),
            ballVelXZ: Vector2.Zero,
            BallControlState.Controlled,
            lastTouchPlayerId: 7,
            lastTouchTeam: TeamId.Home);

        // Prime facing and start charging a shot.
        _ = human.Decide(onBall, Dt);
        human.UpdateButtonCharge(KickIntentType.Shot, 0.12f);
        Assert.Equal(KickIntentType.Shot, human.ChargingIntent);

        // FIFA Fake Shot: cancel charge -> clears shot and buffers BodyFeintLeft (sell left, exit right along stick).
        Assert.True(human.CancelChargeToFeint());
        Assert.Equal(KickIntentType.None, human.ChargingIntent);
        Assert.False(human.HasBufferedKickRequest);

        FootballerCommand cmd = human.Decide(onBall, Dt);
        Assert.Equal(KickIntentType.None, cmd.KickType);
        Assert.Equal(DribbleKind.BodyFeintLeft, cmd.DribbleIntent.Kind);
        Assert.True(cmd.DribbleIntent.ExitDirectionXZ.Y > 0.7f,
            $"Fake shot exit should follow right stick steer (+Z), got {cmd.DribbleIntent.ExitDirectionXZ}");

        // FIFA Fake Shot Stop / Scoop Cut-Back when pulling stick directly opposite facing (-X).
        human.MoveStickXZ = new Vector2(-1f, 0f);
        human.UpdateButtonCharge(KickIntentType.Shot, 0.10f);
        Assert.True(human.CancelChargeToFeint());

        FootballerCommand cutCmd = human.Decide(onBall, Dt);
        Assert.Equal(KickIntentType.None, cutCmd.KickType);
        Assert.Equal(DribbleKind.CutBack, cutCmd.DribbleIntent.Kind);
    }

    [Fact]
    public void BufferedDribbleMove_SurvivesUntilBallArrives_AndCloseControlEmitsWhenHeld()
    {
        var human = new HumanInputController(7)
        {
            MoveStickXZ = new Vector2(1f, 0f)
        };

        // Queue KnockOn slightly before the ball enters strike reach.
        human.QueueDribbleMove(DribbleKind.KnockOn, new Vector2(1f, 0f));

        FootballerObservation farBall = BuildObservation(
            selfId: 7, selfXZ: Vector2.Zero, ballXZ: new Vector2(2.5f, 0f), ballVelXZ: new Vector2(-8f, 0f),
            BallControlState.InFlightPass, lastTouchPlayerId: 8, lastTouchTeam: TeamId.Home, intendedReceiverId: 7);
        FootballerCommand beforeArrival = human.Decide(farBall, Dt);
        Assert.Equal(DribbleKind.None, beforeArrival.DribbleIntent.Kind);
        Assert.True(human.HasBufferedDribbleMove);

        // Ball arrives at feet inside the 0.22 s buffer window -> KnockOn fires once.
        FootballerObservation atFeet = BuildObservation(
            selfId: 7, selfXZ: Vector2.Zero, ballXZ: new Vector2(0.40f, 0f), ballVelXZ: Vector2.Zero,
            BallControlState.Controlled, lastTouchPlayerId: 7, lastTouchTeam: TeamId.Home);
        FootballerCommand onArrival = human.Decide(atFeet, Dt);
        Assert.Equal(DribbleKind.KnockOn, onArrival.DribbleIntent.Kind);
        Assert.False(human.HasBufferedDribbleMove);

        // Held CloseControl (FIFA R1 / Z) emits CloseControl while dribbling without Shield.
        human.CloseControlHeld = true;
        FootballerCommand closeCmd = human.Decide(atFeet, Dt);
        Assert.Equal(DribbleKind.CloseControl, closeCmd.DribbleIntent.Kind);
    }

    [Fact]
    public void IncomingTeammatePass_MapsHumanModifiersToContextualReceptionIntent()
    {
        FootballerObservation incoming = BuildObservation(
            selfId: 7,
            selfXZ: new Vector2(10f, 0f),
            ballXZ: new Vector2(7f, 0f),
            ballVelXZ: new Vector2(9f, 0f),
            BallControlState.InFlightPass,
            lastTouchPlayerId: 8,
            lastTouchTeam: TeamId.Home,
            intendedReceiverId: 7);

        var human = new HumanInputController(7) { MoveStickXZ = new Vector2(1f, 0f), SprintHeld = true };
        Assert.Equal(ReceptionTouchKind.StrideTouch, human.Decide(incoming, Dt).ReceptionIntent.TouchKind);

        human.SprintHeld = false;
        human.ShieldHeld = true;
        Assert.Equal(ReceptionTouchKind.Shield, human.Decide(incoming, Dt).ReceptionIntent.TouchKind);

        human.ShieldHeld = false;
        human.CloseControlHeld = true;
        Assert.Equal(ReceptionTouchKind.Kill, human.Decide(incoming, Dt).ReceptionIntent.TouchKind);

        // Pressing stick away from a close opponent (< 3.5 m) selects EscapePressure.
        var closeOpp = new PerceivedEntity(
            15, TeamId.Away, TacticalRole.FullBack, new Vector3(11.8f, 0f, 0f), Vector3.Zero, 1f);
        FootballerObservation pressuredIncoming = BuildObservation(
            selfId: 7,
            selfXZ: new Vector2(10f, 0f),
            ballXZ: new Vector2(7f, 0f),
            ballVelXZ: new Vector2(9f, 0f),
            BallControlState.InFlightPass,
            lastTouchPlayerId: 8,
            lastTouchTeam: TeamId.Home,
            intendedReceiverId: 7,
            closeOpp);

        human.CloseControlHeld = false;
        human.MoveStickXZ = new Vector2(-1f, 0f); // pushing away from opponent at +1.8 m
        Assert.Equal(ReceptionTouchKind.EscapePressure, human.Decide(pressuredIncoming, Dt).ReceptionIntent.TouchKind);
    }

    [Fact]
    public void BodyFeintQueuedWithForwardStick_PreservesDefaultOppositeExit_AndCloseControlDuringSellDoesNotOverwrite()
    {
        var human = new HumanInputController(7)
        {
            MoveStickXZ = new Vector2(1f, 0f) // holding straight forward (+X)
        };

        FootballerObservation onBall = BuildObservation(
            selfId: 7,
            selfXZ: Vector2.Zero,
            ballXZ: new Vector2(0.40f, 0f),
            ballVelXZ: new Vector2(4f, 0f),
            BallControlState.Controlled,
            lastTouchPlayerId: 7,
            lastTouchTeam: TeamId.Home);

        // Prime facing (+X), then queue BodyFeintRight with no explicit exit (simulating RS right while LS held forward).
        _ = human.Decide(onBall, Dt);
        human.QueueDribbleMove(DribbleKind.BodyFeintRight, Vector2.Zero);

        FootballerCommand cmd = human.Decide(onBall, Dt);
        Assert.Equal(DribbleKind.BodyFeintRight, cmd.DribbleIntent.Kind);
        Assert.Equal(Vector2.Zero, cmd.DribbleIntent.ExitDirectionXZ);

        // Step physics with CloseControl held during Sell: exit must still break left (-Z), not straight forward.
        var carrier = new FootballerState
        {
            Id = 7,
            Team = TeamId.Home,
            ShirtNumber = 7,
            Role = TacticalRole.Winger,
            Position = Vector3.Zero,
            Velocity = new Vector3(4f, 0f, 0f),
            FacingXZ = new Vector2(1f, 0f),
            Attributes = new PlayerAttributes { Dribbling01 = 0.88f, AgilityTurnRate = 10.5f },
            Tendencies = new PlayerTendencies(),
            LastCommand = cmd
        };
        var ball = new BallState
        {
            Position = new Vector3(0.42f, 0.11f, 0f),
            Velocity = new Vector3(4f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 7
        };
        var exec = new FootballerExecutionSystem(new PitchDimensions());
        var solver = new Physics.BallPhysicsSolver(null, new PitchDimensions());

        for (int tick = 1; tick <= 30; tick++)
        {
            if (tick >= 2)
            {
                carrier.LastCommand = FootballerCommand.Idle with
                {
                    DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                    DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                    DribbleIntent = new DribbleIntent(DribbleKind.CloseControl, new Vector2(1f, 0f))
                };
            }
            exec.UpdateLocomotionAndContacts(new[] { carrier }, ball, new SeededRandom((ulong)tick), Dt, tick: tick);
            solver.Step(ball, Dt);
        }

        Assert.True(ball.Position.Z < -0.35f,
            $"BodyFeintRight with LS forward + CloseControl during Sell must still exit left (-Z), got Z={ball.Position.Z:F2}");
    }
}
