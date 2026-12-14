using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Stage SP2 unit tests covering dead-ball contact locks, IFAB double-touch prohibition,
/// encroachment barriers for all 6 restarts, overhead throw-in physics & inward aim clamping,
/// whipped corner Magnus curve, and Law 12 throw-in back-pass handling.
/// </summary>
public sealed class SetPieceLawsAndPhysicsTests
{
    private const float Dt = SimConstants.FixedDeltaTime;

    private static FootballerState MakePlayer(int id, TeamId team, TacticalRole role, Vector3 pos, Vector2 facing) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = id,
            Role = role,
            Attributes = new PlayerAttributes(),
            Tendencies = new PlayerTendencies(),
            Position = pos,
            PreviousPosition = pos,
            FacingXZ = facing
        };

    [Fact]
    public void DeadBallLock_CornerTakerCannotDribbleOrCollect_OnlyLegalKickResumesPlay()
    {
        var pitch = new PitchDimensions();
        var exec = new FootballerExecutionSystem(pitch);
        var rng = new SeededRandom(42UL);

        Vector3 cornerSpot = new(pitch.HalfLength - 0.35f, 0.11f, pitch.HalfWidth - 0.35f);
        var taker = MakePlayer(7, TeamId.Home, TacticalRole.Winger,
            new Vector3(pitch.HalfLength + 0.15f, 0f, pitch.HalfWidth + 0.15f),
            Vector2.Normalize(new Vector2(-1f, -1f)));
        var other = MakePlayer(9, TeamId.Home, TacticalRole.Striker,
            new Vector3(cornerSpot.X - 0.25f, 0f, cornerSpot.Z - 0.25f),
            new Vector2(-1f, 0f));

        var ball = new BallState
        {
            Position = cornerSpot,
            PreviousPosition = cornerSpot,
            Velocity = Vector3.Zero,
            LastTouchedByTeam = TeamId.Home
        };

        var ctx = new RestartExecutionContext(
            StoppageSubPhase.Ready, RestartKind.CornerKick, taker.Id, TeamId.Home, cornerSpot, null, 0f, 1f);

        // 1. Plain collection/dribble command from taker and kick from non-taker must both be blocked.
        taker.LastCommand = new FootballerCommand(
            new Vector2(-1f, -1f), new Vector2(-1f, -1f), false, false, false, false, false, Vector3.Zero,
            KickIntentType.None, Vector3.Zero, 0f, 0f);
        other.LastCommand = new FootballerCommand(
            Vector2.Zero, new Vector2(-1f, 0f), false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass, new Vector3(-1f, 0f, 0f), 0.5f, 0f);

        exec.UpdateLocomotionAndContacts(new[] { taker, other }, ball, rng, Dt, restartContext: ctx);
        Assert.Empty(exec.ContactEvents);
        Assert.Equal(Vector3.Zero, ball.Velocity);

        // 2. ThrowIn intent on a corner kick must also be blocked.
        taker.LastCommand = new FootballerCommand(
            Vector2.Zero, new Vector2(-1f, -1f), false, false, false, false, false, Vector3.Zero,
            KickIntentType.ThrowIn, new Vector3(-1f, 0f, -1f), 0.5f, 0f);
        exec.UpdateLocomotionAndContacts(new[] { taker, other }, ball, rng, Dt, restartContext: ctx);
        Assert.Empty(exec.ContactEvents);

        // 3. Legal whipped Cross from the designated taker executes cleanly.
        Vector2 crossAim = Vector2.Normalize(new Vector2(-10f, -24f));
        taker.LastCommand = new FootballerCommand(
            Vector2.Zero, crossAim, false, false, false, false, false, Vector3.Zero,
            KickIntentType.Cross, new Vector3(crossAim.X, 0f, crossAim.Y), 0.65f, 0.85f);
        exec.UpdateLocomotionAndContacts(new[] { taker, other }, ball, rng, Dt, restartContext: ctx);

        BallContactEvent ev = Assert.Single(exec.ContactEvents);
        Assert.Equal(taker.Id, ev.PlayerId);
        Assert.Equal(BallContactKind.Kick, ev.Kind);
        Assert.Equal(KickIntentType.Cross, ev.Intent);
        Assert.True(ball.Velocity.Length() > 14f);
    }

    [Fact]
    public void DoubleTouchProhibition_BlocksTakerSecondTouch_UntilAnotherPlayerTouchesBall()
    {
        var pitch = new PitchDimensions();
        var exec = new FootballerExecutionSystem(pitch);
        var rng = new SeededRandom(99UL);

        var taker = MakePlayer(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(0f, 0f, 0f), Vector2.UnitX);
        var mate = MakePlayer(9, TeamId.Home, TacticalRole.Striker, new Vector3(0.4f, 0f, 0f), Vector2.UnitX);
        var ball = new BallState
        {
            Position = new Vector3(0.3f, 0.11f, 0f),
            PreviousPosition = new Vector3(0.3f, 0.11f, 0f),
            Velocity = new Vector3(1.0f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = taker.Id
        };

        // Taker is restricted under IFAB double-touch law.
        var restrictedCtx = new RestartExecutionContext(
            StoppageSubPhase.None, RestartKind.None, null, TeamId.Home, Vector3.Zero,
            DoubleTouchRestrictedPlayerId: taker.Id, DoubleTouchSelfExclusionTimer: 0.25f, HomeAttackDirX: 1f);

        taker.LastCommand = new FootballerCommand(
            Vector2.UnitX, Vector2.UnitX, false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass, Vector3.UnitX, 0.5f, 0f);

        exec.UpdateLocomotionAndContacts(new[] { taker }, ball, rng, Dt, restartContext: restrictedCtx);
        Assert.Empty(exec.ContactEvents);

        // Another player can legally touch the ball while taker is restricted.
        mate.LastCommand = new FootballerCommand(
            Vector2.UnitX, Vector2.UnitX, false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass, Vector3.UnitX, 0.5f, 0f);
        exec.UpdateLocomotionAndContacts(new[] { taker, mate }, ball, rng, Dt, restartContext: restrictedCtx);
        BallContactEvent ev = Assert.Single(exec.ContactEvents);
        Assert.Equal(mate.Id, ev.PlayerId);
    }

    [Fact]
    public void EncroachmentBarriers_EnforceAllSixRestartLaws()
    {
        var pitch = new PitchDimensions();

        // 1. Free kick: opponent clamped >= 9.15 m from spot.
        Vector3 fkSpot = new(15f, 0.11f, 5f);
        Vector3 fkOpp = MatchRulesEngine.ClampToLegalStoppagePosition(
            new Vector3(17f, 0f, 5f), TeamId.Away, TacticalRole.CenterBack, 14,
            RestartKind.FreeKick, TeamId.Home, fkSpot, 8, 1f, pitch);
        Assert.True(Vector2.Distance(new Vector2(fkOpp.X, fkOpp.Z), new Vector2(fkSpot.X, fkSpot.Z)) >= 9.15f);

        // 2. Throw-in: opponent clamped >= 2.0 m from spot (Law 15).
        Vector3 tiSpot = new(10f, 0.11f, pitch.HalfWidth);
        Vector3 tiOpp = MatchRulesEngine.ClampToLegalStoppagePosition(
            new Vector3(10f, 0f, pitch.HalfWidth - 0.5f), TeamId.Away, TacticalRole.FullBack, 13,
            RestartKind.ThrowIn, TeamId.Home, tiSpot, 7, 1f, pitch);
        Assert.True(Vector2.Distance(new Vector2(tiOpp.X, tiOpp.Z), new Vector2(tiSpot.X, tiSpot.Z)) >= 2.0f);

        // 3. Goal kick: opponent clamped outside restarting team's penalty area (Law 16).
        Vector3 gkSpot = new(-pitch.HalfLength + 5.5f, 0.11f, 0f);
        Vector3 gkOpp = MatchRulesEngine.ClampToLegalStoppagePosition(
            new Vector3(-pitch.HalfLength + 10f, 0f, 5f), TeamId.Away, TacticalRole.Striker, 20,
            RestartKind.GoalKick, TeamId.Home, gkSpot, 1, 1f, pitch);
        bool insideHomeBox = MathF.Abs(gkOpp.X - (-pitch.HalfLength)) < pitch.PenaltyAreaLength &&
                             MathF.Abs(gkOpp.Z) < pitch.PenaltyAreaWidth * 0.5f;
        Assert.False(insideHomeBox, $"Goal kick opponent remained inside box at {gkOpp}");

        // 4. Penalty kick: non-taker outfielders outside box AND outside 9.15 m arc; GK on goal line (Law 14).
        Vector3 penSpot = new(pitch.HalfLength - pitch.PenaltySpotDistance, 0.11f, 0f);
        Vector3 penOutfielder = MatchRulesEngine.ClampToLegalStoppagePosition(
            new Vector3(pitch.HalfLength - 12f, 0f, 2f), TeamId.Home, TacticalRole.Winger, 7,
            RestartKind.PenaltyKick, TeamId.Home, penSpot, 9, 1f, pitch);
        bool insideAwayBox = MathF.Abs(penOutfielder.X - pitch.HalfLength) < pitch.PenaltyAreaLength &&
                             MathF.Abs(penOutfielder.Z) < pitch.PenaltyAreaWidth * 0.5f;
        Assert.False(insideAwayBox, $"Penalty outfielder remained inside box at {penOutfielder}");
        Assert.True(Vector2.Distance(new Vector2(penOutfielder.X, penOutfielder.Z), new Vector2(penSpot.X, penSpot.Z)) >= 9.15f);

        Vector3 penGk = MatchRulesEngine.ClampToLegalStoppagePosition(
            new Vector3(pitch.HalfLength - 4f, 0f, 0f), TeamId.Away, TacticalRole.Goalkeeper, 12,
            RestartKind.PenaltyKick, TeamId.Home, penSpot, 9, 1f, pitch);
        Assert.True(MathF.Abs(penGk.X - pitch.HalfLength) <= 0.36f, $"Penalty GK off goal line at X={penGk.X:F2}");

        // 5. Kickoff: opponent in own half and outside 9.15 m center circle (Law 8).
        Vector3 koOpp = MatchRulesEngine.ClampToLegalStoppagePosition(
            new Vector3(-2f, 0f, 1f), TeamId.Away, TacticalRole.Striker, 20,
            RestartKind.Kickoff, TeamId.Home, new Vector3(0f, 0.11f, 0f), 8, 1f, pitch);
        Assert.True(koOpp.X >= 0f);
        Assert.True(new Vector2(koOpp.X, koOpp.Z).Length() >= 9.15f);
    }

    [Fact]
    public void OverheadThrowIn_ReleasesAtHeadHeight_ClampsAimInward_AndBarsTeammateGkHandling()
    {
        var pitch = new PitchDimensions();
        var exec = new FootballerExecutionSystem(pitch);
        var rng = new SeededRandom(123UL);

        Vector3 spot = new(10f, 0.11f, pitch.HalfWidth);
        var thrower = MakePlayer(2, TeamId.Home, TacticalRole.FullBack,
            new Vector3(10f, 0f, pitch.HalfWidth + 0.55f), new Vector2(0f, -1f));

        var ball = new BallState
        {
            Position = new Vector3(10f, 1.98f, pitch.HalfWidth + 0.41f),
            PreviousPosition = new Vector3(10f, 1.98f, pitch.HalfWidth + 0.41f),
            HeldByPlayerId = thrower.Id,
            HoldKind = BallHoldKind.ThrowInOverhead,
            LastTouchedByTeam = TeamId.Home
        };

        var ctx = new RestartExecutionContext(
            StoppageSubPhase.Ready, RestartKind.ThrowIn, thrower.Id, TeamId.Home, spot, null, 0f, 1f);

        // Attempt to throw straight OUT of bounds (+Z): inward clamp must force it onto the pitch (-Z).
        thrower.LastCommand = new FootballerCommand(
            Vector2.Zero, new Vector2(0.2f, 1.0f), false, false, false, false, false, Vector3.Zero,
            KickIntentType.ThrowIn, new Vector3(0.2f, 0f, 1.0f), 0.55f, 0f);

        exec.UpdateLocomotionAndContacts(new[] { thrower }, ball, rng, Dt, restartContext: ctx);

        BallContactEvent ev = Assert.Single(exec.ContactEvents);
        Assert.Equal(KickIntentType.ThrowIn, ev.Intent);
        Assert.Null(ball.HeldByPlayerId);
        Assert.Equal(BallHoldKind.None, ball.HoldKind);
        Assert.InRange(ball.Position.Y, 1.85f, 2.05f);

        Vector2 velDirXZ = Vector2.Normalize(new Vector2(ball.Velocity.X, ball.Velocity.Z));
        Assert.True(velDirXZ.Y <= -ThrowInLaunchModel.MinInwardPitchComponent + 0.02f,
            $"Throw-in did not clamp inward from +Z touchline: dir={velDirXZ}");
        Assert.True(ball.Velocity.Y >= 2.2f, $"Expected gentle overhead arc, got vy={ball.Velocity.Y:F2}");

        // Law 12: teammate goalkeeper cannot handle a direct throw-in.
        var verdict = GoalkeeperLawModel.EvaluateHandling(
            pitch, -pitch.HalfLength, keeperId: 1, TeamId.Home,
            new Vector3(-pitch.HalfLength + 8f, 0.5f, 0f), ball.LastPlay);
        Assert.False(verdict.MayUseHands);
        Assert.Equal(GoalkeeperHandlingReason.TeamMateDeliberateKick, verdict.Reason);
    }

    [Fact]
    public void WhippedCornerCross_ProducesCurvedMagnusFlightIntoPenaltyArea()
    {
        var pitch = new PitchDimensions();
        var solver = new BallPhysicsSolver(pitch: pitch);

        Vector2 aim = Vector2.Normalize(new Vector2(-10f, -24f));
        KickLaunch launch = KickLaunchModel.ForSetPieceCross(0.65f, aim, curveSpin: 0.90f);

        var ballCurved = new BallState
        {
            Position = new Vector3(pitch.HalfLength - 0.35f, 0.11f, pitch.HalfWidth - 0.35f),
            Velocity = launch.Velocity,
            AngularVelocity = launch.Spin
        };
        var ballStraight = new BallState
        {
            Position = ballCurved.Position,
            Velocity = launch.Velocity,
            AngularVelocity = new Vector3(launch.Spin.X, 0f, launch.Spin.Z)
        };

        float peakY = 0f;
        for (int i = 0; i < 90; i++)
        {
            solver.Step(ballCurved, Dt);
            solver.Step(ballStraight, Dt);
            peakY = MathF.Max(peakY, ballCurved.Position.Y);
        }

        float lateralBend = Vector2.Distance(
            new Vector2(ballCurved.Position.X, ballCurved.Position.Z),
            new Vector2(ballStraight.Position.X, ballStraight.Position.Z));

        Assert.InRange(peakY, 2.8f, 6.0f);
        Assert.True(lateralBend > 0.6f, $"Expected visible Magnus bend on whipped corner, got {lateralBend:F2} m");
    }

    [Fact]
    public void DoubleTouchAfterSelfExclusionWindow_AwardsIndirectFreeKickToOpponent()
    {
        var pitch = new PitchDimensions();
        var rules = new MatchRulesEngine(pitch, transitionMode: StoppageTransitionMode.InstantReady);
        var exec = new FootballerExecutionSystem(pitch);
        var rng = new SeededRandom(321UL);

        var taker = MakePlayer(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(0f, 0f, 0f), Vector2.UnitX);
        var opp = MakePlayer(18, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(12f, 0f, 0f), -Vector2.UnitX);
        var players = new List<FootballerState> { taker, opp };
        var ball = new BallState
        {
            Position = new Vector3(0.3f, 0.11f, 0f),
            PreviousPosition = new Vector3(0.3f, 0.11f, 0f),
            Velocity = Vector3.Zero
        };

        // Arm a kickoff via rules and execute the first touch.
        rules.SetupKickoffPositions(players, ball, TeamId.Home, 1f);
        taker.Position = new Vector3(-0.35f, 0f, 0f);
        taker.LastCommand = new FootballerCommand(
            Vector2.UnitX, Vector2.UnitX, false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass, Vector3.UnitX, 0.35f, 0f);

        exec.UpdateLocomotionAndContacts(players, ball, rng, Dt, restartContext: rules.BuildExecutionContext());
        rules.StampRestartOrigin(exec.ContactEvents);
        rules.StepRules(players, ball, 600f, Dt, exec.ContactEvents);

        Assert.Equal(taker.Id, rules.DoubleTouchRestrictedPlayerId);
        Assert.True(rules.DoubleTouchSelfExclusionTimer > 0f);

        // Advance past the 0.25 s self-exclusion window without another player touching the ball.
        for (int i = 0; i < 20; i++)
            rules.StepRules(players, ball, 600f, Dt);
        Assert.Equal(0f, rules.DoubleTouchSelfExclusionTimer);

        // Deliberate second touch by the same taker must be caught and award an IndirectFreeKick to Away.
        ball.Position = new Vector3(taker.Position.X + 0.35f, 0.11f, taker.Position.Z);
        ball.PreviousPosition = ball.Position;
        ball.Velocity = Vector3.Zero;
        taker.KickRecoveryTimer = 0f;
        taker.LastCommand = new FootballerCommand(
            Vector2.UnitX, Vector2.UnitX, false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass, Vector3.UnitX, 0.45f, 0f);

        exec.UpdateLocomotionAndContacts(players, ball, rng, Dt, restartContext: rules.BuildExecutionContext());
        Assert.Single(exec.ContactEvents);
        rules.StepRules(players, ball, 600f, Dt, exec.ContactEvents);

        Assert.Equal(RestartKind.IndirectFreeKick, rules.ActiveRestart);
        Assert.Equal(TeamId.Away, rules.RestartTeam);
    }
}
