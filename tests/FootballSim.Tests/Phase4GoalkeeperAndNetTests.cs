using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Phase 4 unit tests for <c>MATCH_AI_AND_GAMEPLAY_AUDIT_PLAN.md</c> (<c>ai90-rs1</c> → <c>ai91-rs1</c>):
/// goalkeeper goal-line X-depth clamp &amp; angle bisection (4.1), defender-cover gating on 1v1 Block
/// rush-outs beyond the six-yard box (4.2), legal-handling ground smother into <see cref="BallHoldKind.KeeperHands"/>
/// inside the own penalty area (4.3), and swept goal-mouth entry + dead-drop goal-net damping (4.4).
/// </summary>
public sealed class Phase4GoalkeeperAndNetTests
{
    private static readonly PitchDimensions Pitch = new();
    private const float Dt = SimConstants.FixedDeltaTime;
    private const int HomeKeeperId = 1;
    private const int AwayKeeperId = 101;
    private const int HomeCbId = 4;
    private const int AwayStrikerId = 109;

    // ---------------------------------------------------------------------------------------------
    // 4.1: GK X-depth clamp in front of own goal line & angle bisection
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(TeamId.Home, -52.4f, 9.0f)]  // Wide near own byline
    [InlineData(TeamId.Home, -53.2f, 2.5f)]  // Behind own goal line
    [InlineData(TeamId.Away, 52.4f, -9.0f)]  // Symmetric away keeper near byline
    [InlineData(TeamId.Away, 53.2f, -2.5f)]  // Symmetric away keeper behind goal line
    public void Positioning_NeverRetreatsBehindOwnGoalLine_WhenBallIsNearOrBehindByline(
        TeamId team, float ballX, float ballZ)
    {
        float attackDir = team == TeamId.Home ? 1f : -1f;
        float ownGoalX = -attackDir * Pitch.HalfLength;
        TeamId oppTeam = team == TeamId.Home ? TeamId.Away : TeamId.Home;
        // Start keeper right on the goal line to verify positioning drives them strictly inside the pitch.
        Vector3 keeperPos = new(ownGoalX + attackDir * 0.05f, 0f, 0f);
        FootballerState keeper = MakeKeeper(team == TeamId.Home ? HomeKeeperId : AwayKeeperId, team, keeperPos, attackDir);
        BallState ball = MakeBall(new Vector3(ballX, BallGeometry.DefaultRadius, ballZ), Vector3.Zero,
            oppTeam, AwayStrikerId);
        // Opponent winger on the ball for in-play byline cases; empty visible list for behind-goal-line cases
        // also verifies IsInsideOwnPenaltyArea refuses sweeping behind the goal line.
        bool behindGoalLine = (ballX - ownGoalX) * attackDir < 0f;
        PerceivedEntity[] visible = behindGoalLine
            ? Array.Empty<PerceivedEntity>()
            : [new PerceivedEntity(AwayStrikerId, oppTeam, TacticalRole.Winger, new Vector3(ballX, 0f, ballZ), Vector3.Zero, 1f)];
        BallControlState controlState = behindGoalLine ? BallControlState.Loose : BallControlState.Controlled;
        int? controllerId = behindGoalLine ? null : AwayStrikerId;

        var controller = new GoalkeeperController(Pitch);
        FootballerCommand cmd = controller.Decide(
            Observe(keeper, ball, possessingTeam: oppTeam,
                attackDirX: attackDir, visible: visible, controlState: controlState, controllingPlayerId: controllerId),
            Dt);

        Assert.Equal(GoalkeeperState.Positioning, controller.State);
        Assert.Equal("GK:AngleBisect", controller.GetDebugSummary());
        // Move command must push pitch-side (along attackDir), never behind the goal line.
        Assert.True(cmd.DesiredMoveDirectionXZ.X * attackDir > 0f,
            $"Keeper on goal line must move pitch-side (attackDir={attackDir}), got moveX={cmd.DesiredMoveDirectionXZ.X:F3}");

        // Stepping locomotion under the positioning controller keeps the keeper >= MinGoalLineDepthMeters inside pitch.
        var execution = new FootballerExecutionSystem(Pitch);
        for (int i = 0; i < 60; i++)
        {
            keeper.LastCommand = controller.Decide(
                Observe(keeper, ball, possessingTeam: oppTeam,
                    attackDirX: attackDir, visible: visible, controlState: controlState, controllingPlayerId: controllerId),
                Dt);
            execution.UpdateLocomotionOnly([keeper], ball, Dt);
        }

        float finalDepthFromGoalLine = (keeper.Position.X - ownGoalX) * attackDir;
        Assert.True(finalDepthFromGoalLine >= GoalkeeperSupportModel.MinGoalLineDepthMeters - 0.10f,
            $"Keeper depth from own goal line must remain >= {GoalkeeperSupportModel.MinGoalLineDepthMeters:F2} m, got {finalDepthFromGoalLine:F2} m");
    }

    [Fact]
    public void Positioning_TracksAngleBisectorAcrossSixYardBox_AndFacesBall()
    {
        // Keeper starts hugging the negative post while an opponent controls the ball on the positive side.
        FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-51.6f, 0f, -2.2f), 1f);
        BallState ball = MakeBall(new Vector3(-46.5f, BallGeometry.DefaultRadius, 4.0f), Vector3.Zero,
            TeamId.Away, AwayStrikerId);
        var visible = new PerceivedEntity[]
        {
            new(AwayStrikerId, TeamId.Away, TacticalRole.Striker, new Vector3(-46.5f, 0f, 4.0f), Vector3.Zero, 1f)
        };

        var controller = new GoalkeeperController(Pitch);
        FootballerCommand cmd = controller.Decide(
            Observe(keeper, ball, possessingTeam: TeamId.Away, attackDirX: 1f,
                visible: visible, controlState: BallControlState.Controlled, controllingPlayerId: AwayStrikerId),
            Dt);

        Assert.Equal("GK:AngleBisect", controller.GetDebugSummary());
        Assert.True(cmd.DesiredMoveDirectionXZ.Y > 0.6f,
            $"Keeper must shift laterally across the goal mouth toward +Z ball, got move={cmd.DesiredMoveDirectionXZ}");
        Assert.True(cmd.Sprint, "Keeper must sprint when shifting > 1.15 m across the six-yard box");

        Vector2 expectedFace = Vector2.Normalize(new Vector2(ball.Position.X - keeper.Position.X, ball.Position.Z - keeper.Position.Z));
        Assert.True(Vector2.Dot(cmd.DesiredFacingDirectionXZ, expectedFace) > 0.98f,
            "Keeper must square up facing the ball rather than a stale goal-center ray");
    }

    [Fact]
    public void Positioning_BylineAngleBisector_IsContinuousWithoutCenterSnap()
    {
        // Sweep a winger along the byline (0.25 m inside pitch, Z = 4..12) and step the keeper to settle.
        // Previously the |bisectorTowardGoal.X| <= 0.05 fallback snapped bisectorGoalZ to 0 around Z ~ 6.5 m.
        float previousFinalZ = 0f;
        for (int zMeters = 4; zMeters <= 12; zMeters++)
        {
            FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-51.5f, 0f, 1.5f), 1f);
            BallState ball = MakeBall(new Vector3(-52.25f, BallGeometry.DefaultRadius, zMeters), Vector3.Zero,
                TeamId.Away, AwayStrikerId);
            var visible = new PerceivedEntity[]
            {
                new(AwayStrikerId, TeamId.Away, TacticalRole.Winger, new Vector3(-52.25f, 0f, zMeters), Vector3.Zero, 1f)
            };

            var controller = new GoalkeeperController(Pitch, new AiRuntimeConfig { EnableGoalkeeperSweep = false });
            var execution = new FootballerExecutionSystem(Pitch);
            for (int i = 0; i < 60; i++)
            {
                keeper.LastCommand = controller.Decide(
                    Observe(keeper, ball, possessingTeam: TeamId.Away, attackDirX: 1f,
                        visible: visible, controlState: BallControlState.Controlled, controllingPlayerId: AwayStrikerId),
                    Dt);
                Assert.Equal("GK:AngleBisect", controller.GetDebugSummary());
                execution.UpdateLocomotionOnly([keeper], ball, Dt);
            }

            Assert.True(keeper.Position.Z > 1.8f,
                $"Keeper must stay on near-post side when ball is at byline Z={zMeters}, got Z={keeper.Position.Z:F2}");
            if (zMeters > 4)
            {
                Assert.True(keeper.Position.Z >= previousFinalZ - 0.15f,
                    $"Angle bisector snapped back toward center between Z={zMeters - 1} ({previousFinalZ:F2}) and Z={zMeters} ({keeper.Position.Z:F2})");
            }
            previousFinalZ = keeper.Position.Z;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 4.2: Gate 1v1 sweeper Block rush-outs beyond the six-yard box on defender cover
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Block1v1_DeclinedBeyondSixYardBox_WhenOutfieldDefenderHasCover()
    {
        // Keeper 6.5 m off line, opponent carrier pushed a heavy dribble touch 2.5 m ahead at (-43.5, 1.0)
        // (9 m from goal: outside 5.5 m six-yard box, inside 16.5 m penalty area).
        FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-46.0f, 0f, 0.5f), 1f);
        BallState ball = MakeBall(new Vector3(-43.5f, BallGeometry.DefaultRadius, 1.0f), new Vector3(-3.0f, 0f, 0f),
            TeamId.Away, AwayStrikerId);

        var visibleUncovered = new PerceivedEntity[]
        {
            new(AwayStrikerId, TeamId.Away, TacticalRole.Striker, new Vector3(-41.0f, 0f, 1.0f), new Vector3(-3.0f, 0f, 0f), 1f)
        };
        var uncoveredController = new GoalkeeperController(Pitch);
        uncoveredController.Decide(
            Observe(keeper, ball, possessingTeam: TeamId.Away, attackDirX: 1f, visible: visibleUncovered,
                controlState: BallControlState.Controlled, controllingPlayerId: AwayStrikerId),
            Dt);
        Assert.True(uncoveredController.LastSweep.ShouldGo,
            $"Baseline without defender cover should authorize Block1v1: {uncoveredController.LastSweep.Describe()}");

        var visibleWithCbCover = new PerceivedEntity[]
        {
            new(AwayStrikerId, TeamId.Away, TacticalRole.Striker, new Vector3(-41.0f, 0f, 1.0f), new Vector3(-3.0f, 0f, 0f), 1f),
            // Friendly CB goal-side and within 2.5 m of the ball/carrier.
            new(HomeCbId, TeamId.Home, TacticalRole.CenterBack, new Vector3(-44.5f, 0f, 0.5f), Vector3.Zero, 1f)
        };

        var controller = new GoalkeeperController(Pitch);
        controller.Decide(
            Observe(keeper, ball, possessingTeam: TeamId.Away, attackDirX: 1f, visible: visibleWithCbCover,
                controlState: BallControlState.Controlled, controllingPlayerId: AwayStrikerId),
            Dt);

        Assert.True(controller.SweepEvaluated);
        Assert.Equal(GoalkeeperRaceMode.Block, controller.LastSweep.Mode);
        Assert.False(controller.LastSweep.ShouldGo, controller.LastSweep.Describe());
        Assert.Equal(GoalkeeperRaceReason.DefenderCovered, controller.LastSweep.Reason);
        Assert.Equal("GK:AngleBisect", controller.GetDebugSummary());
    }

    [Fact]
    public void Block1v1_StillAuthorized_WhenUnscreened_OrInsideSixYardBox()
    {
        FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-46.5f, 0f, 0f), 1f);

        // 1. Beyond six-yard box, opponent pushed a heavy touch ahead, friendly CB is beaten 7 m upfield (not covering).
        BallState unscreenedBall = MakeBall(new Vector3(-43.5f, BallGeometry.DefaultRadius, 0f), new Vector3(-3.0f, 0f, 0f),
            TeamId.Away, AwayStrikerId);
        var visibleBeatenCb = new PerceivedEntity[]
        {
            new(AwayStrikerId, TeamId.Away, TacticalRole.Striker, new Vector3(-40.5f, 0f, 0f), new Vector3(-3.0f, 0f, 0f), 1f),
            new(HomeCbId, TeamId.Home, TacticalRole.CenterBack, new Vector3(-35.5f, 0f, 3.0f), Vector3.Zero, 1f)
        };

        var unscreenedController = new GoalkeeperController(Pitch);
        unscreenedController.Decide(
            Observe(keeper, unscreenedBall, possessingTeam: TeamId.Away, attackDirX: 1f, visible: visibleBeatenCb,
                controlState: BallControlState.Controlled, controllingPlayerId: AwayStrikerId),
            Dt);

        Assert.Equal(GoalkeeperRaceMode.Block, unscreenedController.LastSweep.Mode);
        Assert.True(unscreenedController.LastSweep.ShouldGo, unscreenedController.LastSweep.Describe());
        Assert.StartsWith("GK:Block1v1", unscreenedController.GetDebugSummary());

        // 2. Inside six-yard box (3.5 m from goal): even with a defender close by, keeper closes down.
        FootballerState lineKeeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-51.2f, 0f, 0f), 1f);
        BallState sixYardBall = MakeBall(new Vector3(-49.0f, BallGeometry.DefaultRadius, 0.5f), new Vector3(-2.5f, 0f, 0f),
            TeamId.Away, AwayStrikerId);
        var visibleSixYard = new PerceivedEntity[]
        {
            new(AwayStrikerId, TeamId.Away, TacticalRole.Striker, new Vector3(-47.0f, 0f, 0.5f), new Vector3(-2.5f, 0f, 0f), 1f),
            new(HomeCbId, TeamId.Home, TacticalRole.CenterBack, new Vector3(-49.5f, 0f, 2.2f), Vector3.Zero, 1f)
        };

        var sixYardController = new GoalkeeperController(Pitch);
        sixYardController.Decide(
            Observe(lineKeeper, sixYardBall, possessingTeam: TeamId.Away, attackDirX: 1f, visible: visibleSixYard,
                controlState: BallControlState.Controlled, controllingPlayerId: AwayStrikerId),
            Dt);

        Assert.Equal(GoalkeeperRaceMode.Block, sixYardController.LastSweep.Mode);
        Assert.True(sixYardController.LastSweep.ShouldGo, sixYardController.LastSweep.Describe());
    }

    [Fact]
    public void LooseBallSweep_NotBlockedByDefenderCover()
    {
        FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-48.5f, 0f, 0f), 1f);
        BallState looseBall = MakeBall(new Vector3(-42.5f, BallGeometry.DefaultRadius, 0f), new Vector3(-3.0f, 0f, 0f),
            TeamId.Away, AwayStrikerId);
        var visible = new PerceivedEntity[]
        {
            new(AwayStrikerId, TeamId.Away, TacticalRole.Striker, new Vector3(-36.0f, 0f, 1.0f), Vector3.Zero, 1f),
            new(HomeCbId, TeamId.Home, TacticalRole.CenterBack, new Vector3(-44.0f, 0f, 1.5f), Vector3.Zero, 1f)
        };

        var controller = new GoalkeeperController(Pitch);
        controller.Decide(
            Observe(keeper, looseBall, possessingTeam: TeamId.Away, attackDirX: 1f, visible: visible,
                controlState: BallControlState.Loose, controllingPlayerId: null),
            Dt);

        Assert.Equal(GoalkeeperRaceMode.Sweep, controller.LastSweep.Mode);
        Assert.True(controller.LastSweep.ShouldGo, controller.LastSweep.Describe());
    }

    [Fact]
    public void Block1v1_StillAuthorized_WhenDefenderIsBeatenBehindCarrier()
    {
        FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-46.5f, 0f, 0f), 1f);
        BallState ball = MakeBall(new Vector3(-43.5f, BallGeometry.DefaultRadius, 0f), new Vector3(-3.0f, 0f, 0f),
            TeamId.Away, AwayStrikerId);
        // Friendly CB has been beaten and trails 3.2 m upfield behind the ball/carrier (outside 2.2 m close contact).
        var visibleBeatenTrail = new PerceivedEntity[]
        {
            new(AwayStrikerId, TeamId.Away, TacticalRole.Striker, new Vector3(-41.0f, 0f, 0f), new Vector3(-3.0f, 0f, 0f), 1f),
            new(HomeCbId, TeamId.Home, TacticalRole.CenterBack, new Vector3(-40.3f, 0f, 0.5f), Vector3.Zero, 1f)
        };

        var controller = new GoalkeeperController(Pitch);
        controller.Decide(
            Observe(keeper, ball, possessingTeam: TeamId.Away, attackDirX: 1f, visible: visibleBeatenTrail,
                controlState: BallControlState.Controlled, controllingPlayerId: AwayStrikerId),
            Dt);

        Assert.Equal(GoalkeeperRaceMode.Block, controller.LastSweep.Mode);
        Assert.True(controller.LastSweep.ShouldGo,
            $"Beaten CB trailing 3.2 m behind carrier must not block 1v1 rush-out: {controller.LastSweep.Describe()}");
    }

    // ---------------------------------------------------------------------------------------------
    // 4.3: Low / loose-ball ground smother inside own penalty area
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void SlowLooseGroundBallInsideBox_IsSmotheredIntoKeeperHands()
    {
        FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-50.0f, 0f, 0f), 1f);
        keeper.LastCommand = new FootballerCommand(
            new Vector2(1f, 0f), new Vector2(1f, 0f), true, false, false, false, false,
            Vector3.Zero, KickIntentType.None, Vector3.UnitX, 0f, 0f);

        // Slow loose ground ball (2.0 m/s sideways — below 6.5 m/s shot threshold and below torso height).
        BallState looseBall = MakeBall(new Vector3(-49.55f, BallGeometry.DefaultRadius, 0.1f), new Vector3(0.5f, 0f, 2.0f),
            TeamId.Away, AwayStrikerId,
            new BallLastPlay(BallContactKind.Kick, KickIntentType.Shot, AwayStrikerId, TeamId.Away));

        var execution = new FootballerExecutionSystem(Pitch);
        execution.UpdateLocomotionAndContacts([keeper], looseBall, new SeededRandom(7), Dt);

        Assert.Equal(keeper.Id, looseBall.HeldByPlayerId);
        Assert.Equal(BallHoldKind.KeeperHands, looseBall.HoldKind);
        Assert.True(looseBall.HeldReleaseDelaySeconds > 0f);
        Assert.Equal(Vector3.Zero, looseBall.Velocity);
        Assert.Equal("GK:GroundSmother", keeper.LastExecutionDiagnostic);
        Assert.Contains(execution.ContactEvents, c => c.Kind == BallContactKind.Save && !c.IsParry);
    }

    [Fact]
    public void GroundSmother_RespectsBackPassLaw_AndPenaltyAreaBoundary()
    {
        // 1. Deliberate teammate back-pass at slow speed inside the box must NOT be smothered.
        FootballerState keeperBackPass = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-50.0f, 0f, 0f), 1f);
        keeperBackPass.LastCommand = FootballerCommand.Idle;
        BallState backPassBall = MakeBall(new Vector3(-49.55f, BallGeometry.DefaultRadius, 0f), new Vector3(-2.0f, 0f, 0f),
            TeamId.Home, HomeCbId,
            new BallLastPlay(BallContactKind.Kick, KickIntentType.GroundPass, HomeCbId, TeamId.Home));

        new FootballerExecutionSystem(Pitch).UpdateLocomotionAndContacts([keeperBackPass], backPassBall, new SeededRandom(7), Dt);
        Assert.Null(backPassBall.HeldByPlayerId);
        Assert.NotEqual("GK:GroundSmother", keeperBackPass.LastExecutionDiagnostic);

        // 2. Slow opponent ball outside the 16.5 m penalty area must NOT be smothered.
        FootballerState keeperOutside = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-34.0f, 0f, 0f), 1f);
        keeperOutside.LastCommand = FootballerCommand.Idle;
        BallState outsideBall = MakeBall(new Vector3(-33.55f, BallGeometry.DefaultRadius, 0f), new Vector3(-2.0f, 0f, 0f),
            TeamId.Away, AwayStrikerId,
            new BallLastPlay(BallContactKind.Kick, KickIntentType.ThroughPass, AwayStrikerId, TeamId.Away));

        new FootballerExecutionSystem(Pitch).UpdateLocomotionAndContacts([keeperOutside], outsideBall, new SeededRandom(7), Dt);
        Assert.Null(outsideBall.HeldByPlayerId);
        Assert.NotEqual("GK:GroundSmother", keeperOutside.LastExecutionDiagnostic);
    }

    [Fact]
    public void Controller_SmothersLooseOpponentBallInReach_InsteadOfOneTimeFootKick()
    {
        FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-50.0f, 0f, 0f), 1f);
        BallState looseBall = MakeBall(new Vector3(-49.5f, BallGeometry.DefaultRadius, 0.1f), new Vector3(0f, 0f, 1.5f),
            TeamId.Away, AwayStrikerId,
            new BallLastPlay(BallContactKind.Save, KickIntentType.None, HomeKeeperId, TeamId.Home)); // Own parry

        var controller = new GoalkeeperController(Pitch);
        FootballerCommand cmd = controller.Decide(
            Observe(keeper, looseBall, possessingTeam: TeamId.Away, attackDirX: 1f,
                visible: Array.Empty<PerceivedEntity>(), controlState: BallControlState.Loose),
            Dt);

        Assert.Equal(KickIntentType.None, cmd.KickType);
        Assert.Equal(GoalkeeperState.Claiming, controller.State);
        Assert.Equal("GK:SmotherLooseBall", controller.GetDebugSummary());
    }

    [Fact]
    public void GroundSmother_FollowsUpKeeperOwnTackleSpill()
    {
        FootballerState keeper = MakeKeeper(HomeKeeperId, TeamId.Home, new Vector3(-50.0f, 0f, 0f), 1f);
        keeper.LastCommand = FootballerCommand.Idle;

        // Ball spilled loose by the keeper's own 1v1 tackle (LastPlay.Kind == Tackle, not a release).
        BallState spilledBall = MakeBall(new Vector3(-49.55f, BallGeometry.DefaultRadius, 0.1f), new Vector3(0.4f, 0f, 1.8f),
            TeamId.Home, HomeKeeperId,
            new BallLastPlay(BallContactKind.Tackle, KickIntentType.None, HomeKeeperId, TeamId.Home));

        var execution = new FootballerExecutionSystem(Pitch);
        execution.UpdateLocomotionAndContacts([keeper], spilledBall, new SeededRandom(13), Dt);

        Assert.Equal(keeper.Id, spilledBall.HeldByPlayerId);
        Assert.Equal(BallHoldKind.KeeperHands, spilledBall.HoldKind);
        Assert.Equal("GK:GroundSmother", keeper.LastExecutionDiagnostic);
    }

    // ---------------------------------------------------------------------------------------------
    // 4.4: Goal-net containment & dead-drop damping
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1f, 28f, 1.5f, 0.8f)]    // Fast straight shot into +X goal (crosses goal line in one substep)
    [InlineData(-1f, -28f, 1.2f, -1.0f)] // Fast straight shot into -X goal
    [InlineData(1f, 24f, 0.5f, 11.5f)]   // Angled shot into +X side netting right behind post
    [InlineData(1f, 26f, 6.0f, 0.0f)]    // High rocket hitting roof/back of +X net
    public void FastShotIntoGoal_DropsDeadInsideNet_WithoutReboundingOut(
        float goalSign, float vx, float vy, float vz)
    {
        var solver = new BallPhysicsSolver(pitch: Pitch);
        float startX = goalSign * (Pitch.HalfLength - 1.5f);
        var ball = new BallState
        {
            Position = new Vector3(startX, 0.50f, 0f),
            PreviousPosition = new Vector3(startX, 0.50f, 0f),
            Velocity = new Vector3(vx, vy, vz),
            AngularVelocity = new Vector3(0f, 18f, 0f)
        };

        bool crossedGoalLine = false;
        bool touchedGoalNet = false;

        for (int tick = 0; tick < 120; tick++)
        {
            solver.Step(ball, Dt);
            if (ball.ContactState == BallContactSurface.GoalNet ||
                ball.RecentCollisions.Exists(c => c.SurfaceType == "GoalNet"))
            {
                touchedGoalNet = true;
            }

            bool pastLine = goalSign > 0f
                ? ball.Position.X > Pitch.HalfLength + BallGeometry.DefaultRadius
                : ball.Position.X < -(Pitch.HalfLength + BallGeometry.DefaultRadius);
            if (pastLine)
                crossedGoalLine = true;

            if (crossedGoalLine)
            {
                // Once scored, the ball must remain contained inside the goal box and never rebound onto the pitch.
                float depthBehindLine = goalSign > 0f
                    ? ball.Position.X - Pitch.HalfLength
                    : -Pitch.HalfLength - ball.Position.X;
                Assert.True(depthBehindLine >= 0f,
                    $"Scored ball rebounded back out of goal at tick {tick}: X={ball.Position.X:F2}, V={ball.Velocity}");
                Assert.True(depthBehindLine <= Pitch.GoalDepth + 0.05f,
                    $"Scored ball escaped back net at tick {tick}: depth={depthBehindLine:F2}");
                Assert.True(MathF.Abs(ball.Position.Z) <= Pitch.HalfGoalWidth + 0.05f,
                    $"Scored ball escaped side net at tick {tick}: Z={ball.Position.Z:F2}");
            }
        }

        Assert.True(crossedGoalLine, "Test shot must actually enter the goal");
        Assert.True(touchedGoalNet, "Scored shot must interact with BallContactSurface.GoalNet");
        Assert.True(ball.Velocity.Length() < 0.75f,
            $"Scored ball should settle nearly dead inside the net, speed={ball.Velocity.Length():F2} m/s");
    }

    [Fact]
    public void WideShotOutsidePost_IsNotPulledIntoGoalNet()
    {
        var solver = new BallPhysicsSolver(pitch: Pitch);
        var ball = new BallState
        {
            Position = new Vector3(Pitch.HalfLength - 2.0f, 0.6f, Pitch.HalfGoalWidth + 1.0f),
            PreviousPosition = new Vector3(Pitch.HalfLength - 2.0f, 0.6f, Pitch.HalfGoalWidth + 1.0f),
            Velocity = new Vector3(25f, 0f, 0f)
        };

        for (int tick = 0; tick < 20; tick++)
            solver.Step(ball, Dt);

        Assert.NotEqual(BallContactSurface.GoalNet, ball.ContactState);
        Assert.True(ball.Position.X > Pitch.HalfLength + Pitch.GoalDepth,
            "Wide shot passing outside the goal post must continue freely past the goal line");
        Assert.True(ball.Position.Z > Pitch.HalfGoalWidth,
            "Wide shot must never be clamped into the interior goal net");
    }

    [Fact]
    public void GoalNet_AtRestDoesNotSpamCollisions_AndInwardDescendingBallIsNotDamped()
    {
        var solver = new BallPhysicsSolver(pitch: Pitch);

        // 1. Ball already at rest against the back net must not emit duplicate GoalNet collision events.
        float backRestX = Pitch.HalfLength + Pitch.GoalDepth - BallGeometry.DefaultRadius;
        var restingBall = new BallState
        {
            Position = new Vector3(backRestX, BallGeometry.DefaultRadius, 0f),
            PreviousPosition = new Vector3(backRestX, BallGeometry.DefaultRadius, 0f),
            Velocity = Vector3.Zero,
            AngularVelocity = Vector3.Zero
        };
        solver.Step(restingBall, Dt);
        Assert.Empty(restingBall.RecentCollisions);

        // 2. A ball already inside the goal right below the top net with downward velocity (e.g. off the
        // underside of the crossbar) must not get damped by the top net plane or log a false GoalNet hit.
        var descendingBall = new BallState
        {
            Position = new Vector3(Pitch.HalfLength + 0.35f, Pitch.GoalHeight - BallGeometry.DefaultRadius + 0.02f, 0f),
            PreviousPosition = new Vector3(Pitch.HalfLength + 0.35f, Pitch.GoalHeight - BallGeometry.DefaultRadius + 0.02f, 0f),
            Velocity = new Vector3(14f, -3.0f, 0f),
            AngularVelocity = Vector3.Zero
        };
        solver.Step(descendingBall, Dt);
        Assert.DoesNotContain(descendingBall.RecentCollisions, c => c.SurfaceType == "GoalNet");
        Assert.True(descendingBall.Velocity.X > 12f,
            $"Descending ball under roof of net must not be damped by top-net face, got vx={descendingBall.Velocity.X:F2}");
    }

    // ---------------------------------------------------------------------------------------------
    // Fixtures
    // ---------------------------------------------------------------------------------------------

    private static FootballerState MakeKeeper(int id, TeamId team, Vector3 position, float attackDirX) => new()
    {
        Id = id,
        Team = team,
        ShirtNumber = 1,
        Role = TacticalRole.Goalkeeper,
        Position = position,
        Velocity = Vector3.Zero,
        FacingXZ = new Vector2(attackDirX, 0f),
        Attributes = new PlayerAttributes(),
        Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Goalkeeper),
        LastCommand = FootballerCommand.Idle
    };

    private static BallState MakeBall(
        Vector3 position,
        Vector3 velocity,
        TeamId lastTeam,
        int lastPlayerId,
        BallLastPlay lastPlay = default) => new()
    {
        Position = position,
        PreviousPosition = position,
        Velocity = velocity,
        LastTouchedByTeam = lastTeam,
        LastTouchedByPlayerId = lastPlayerId,
        LastPlay = lastPlay
    };

    private static FootballerObservation Observe(
        FootballerState keeper,
        BallState ball,
        TeamId possessingTeam,
        float attackDirX,
        IReadOnlyList<PerceivedEntity> visible,
        BallControlState controlState = BallControlState.Loose,
        int? controllingPlayerId = null) => new()
    {
        SelfId = keeper.Id,
        SelfTeam = keeper.Team,
        SelfRole = TacticalRole.Goalkeeper,
        SelfPosition = keeper.Position,
        SelfVelocity = keeper.Velocity,
        SelfFacingXZ = keeper.FacingXZ,
        Stamina01 = 1f,
        AvailableToKick = true,
        ControlQuality01 = 0f,
        PerceivedBallPosition = ball.Position,
        PerceivedBallVelocity = ball.Velocity,
        PossessingTeam = possessingTeam,
        BallLastTouchedByTeam = ball.LastTouchedByTeam,
        BallLastTouchedByPlayerId = ball.LastTouchedByPlayerId,
        BallLastPlay = ball.LastPlay,
        BallControlState = controlState,
        BallControllingPlayerId = controllingPlayerId,
        TacticalAnchorPosition = keeper.Position,
        TacticalJob = TacticalJob.Shape,
        AttackingDirectionX = attackDirX,
        MatchTimeSeconds = 60f,
        CurrentMatchPhase = MatchPhase.FirstHalf,
        IsSetPieceTaker = false,
        Tick = 3600,
        VisiblePlayers = visible,
        TeamProfile = TeamTacticalProfile.PossessionControl,
        SelfTendencies = keeper.Tendencies,
        SelfAttributes = keeper.Attributes
    };
}
