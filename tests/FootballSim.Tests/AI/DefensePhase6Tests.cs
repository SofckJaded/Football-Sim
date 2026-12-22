using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Scenarios;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests.AI;

/// <summary>
/// Defense Overhaul Phase 6 regressions (T8 keeper shot gate, recovery sprint, catch vs parry recovery,
/// extended horizon/claim/support scaling).
/// </summary>
public sealed class DefensePhase6Tests
{
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState Keeper(Vector3 pos) => new()
    {
        Id = 1,
        Team = TeamId.Home,
        ShirtNumber = 1,
        Role = TacticalRole.Goalkeeper,
        Position = pos,
        FacingXZ = new Vector2(1f, 0f),
        TacticalAnchor = new Vector3(-51f, 0f, 0f),
        Attributes = new PlayerAttributes(),
        Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Goalkeeper),
        LastCommand = FootballerCommand.Idle
    };

    private static FootballerObservation ObserveKeeper(
        FootballerState keeperState,
        BallState ball,
        TeamId possession = TeamId.Away,
        RestDefence? security = null,
        IReadOnlyList<PerceivedEntity>? visible = null) =>
        new()
        {
            SelfId = keeperState.Id,
            SelfTeam = keeperState.Team,
            SelfRole = TacticalRole.Goalkeeper,
            SelfPosition = keeperState.Position,
            SelfVelocity = keeperState.Velocity,
            SelfFacingXZ = keeperState.FacingXZ,
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            IsSetPieceTaker = false,
            PerceivedBallPosition = ball.Position,
            PerceivedBallVelocity = ball.Velocity,
            PossessingTeam = possession,
            BallControlState = BallControlState.Loose,
            BallLastTouchedByPlayerId = ball.LastTouchedByPlayerId,
            BallLastTouchedByTeam = ball.LastTouchedByTeam ?? possession,
            BallLastPlay = BallLastPlay.None,
            TacticalAnchorPosition = keeperState.TacticalAnchor,
            TacticalJob = TacticalJob.Shape,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 30f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            Tick = 1200,
            VisiblePlayers = visible ?? new List<PerceivedEntity>(),
            TeamProfile = TeamTacticalProfile.PossessionControl,
            TeamSecurity = security ?? default,
            SelfTendencies = keeperState.Tendencies,
            SelfAttributes = keeperState.Attributes
        };

    [Fact]
    public void AngledFortyFiveDegreeShotAtFourteenMetersPerSecond_TriggersSavingDive()
    {
        var controller = new GoalkeeperController(Pitch);
        FootballerState keeper = Keeper(new Vector3(-51f, 0f, 1.5f));
        // 45 deg angled 14 m/s shot toward goal mouth: Vx ~ -9.9 (< old 11 m/s gate), radial closing ~ 14 m/s.
        Vector3 shotOrigin = new(-44.5f, 0.11f, -8.0f);
        Vector3 target = new(-52.5f, 0.11f, 0.0f);
        Vector3 dir = Vector3.Normalize(target - shotOrigin);
        var ball = new BallState
        {
            Position = shotOrigin,
            PreviousPosition = shotOrigin - dir * (14f / 60f),
            Velocity = dir * 14f,
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 209
        };

        FootballerCommand cmd = controller.Decide(ObserveKeeper(keeper, ball), 1f / 60f);

        Assert.True(controller.ShotEvaluated, "angled 14 m/s shot must pass the radial shot gate");
        Assert.True(controller.LastShot.IsOnTarget, controller.LastShot.Describe());
        Assert.True(controller.LastShot.CanSave, controller.LastShot.Describe());
        Assert.Equal(GoalkeeperState.Saving, controller.State);
        // At ~11.3 m out (14 m/s, ~0.75 s to intercept), a 0.55 s dive would expire before arrival,
        // so the keeper tracks the intercept on foot first instead of diving prematurely.
        Assert.False(cmd.RequestKeeperDive, "angled 14 m/s shot ~0.75 s out must track on foot before diving");

        // Once the same 45 deg 14 m/s shot closes into the dive launch window (~0.40 s to intercept),
        // the keeper launches the dive.
        Vector3 closerOrigin = shotOrigin + dir * 4.5f;
        var closerBall = new BallState
        {
            Position = closerOrigin,
            PreviousPosition = closerOrigin - dir * (14f / 60f),
            Velocity = dir * 14f,
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 209
        };
        FootballerCommand diveCmd = controller.Decide(ObserveKeeper(keeper, closerBall), 1f / 60f);

        Assert.True(controller.LastShot.CanSave, controller.LastShot.Describe());
        Assert.Equal(GoalkeeperState.Saving, controller.State);
        Assert.True(diveCmd.RequestKeeperDive, "angled saveable shot inside the dive window must trigger a dive request");
    }

    [Fact]
    public void StrandedKeeperAtFourteenMeters_SprintsBackToLineOnTurnover()
    {
        var controller = new GoalkeeperController(Pitch);
        FootballerState stranded = Keeper(new Vector3(-38.5f, 0f, 0f)); // 14 m off -52.5 goal line
        var ballAtHalfway = new BallState
        {
            Position = new Vector3(0f, 0.11f, 0f),
            Velocity = Vector3.Zero,
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 208
        };

        FootballerCommand cmd = controller.Decide(
            ObserveKeeper(stranded, ballAtHalfway, possession: TeamId.Away), 1f / 60f);

        Assert.Equal(GoalkeeperState.Positioning, controller.State);
        Assert.True(cmd.Sprint, "stranded keeper at 14 m must sprint back onto defensive bisector on turnover");
        Assert.True(cmd.DesiredMoveDirectionXZ.X < -0.5f,
            $"stranded keeper must sprint toward own goal (-X), got ({cmd.DesiredMoveDirectionXZ.X:F2}, {cmd.DesiredMoveDirectionXZ.Y:F2})");
    }

    [Fact]
    public void CentralChestShotAtEighteenPointFiveMps_CaughtCleanly_AndFlankParryRecoversQuickly()
    {
        // Central 18.5 m/s shot straight at standing chest-line keeper -> GK:CleanCatch.
        var central = new MatchScenario
        {
            Name = "phase6-central-catch",
            Seed = 601UL,
            BallPosition = new Vector3(-47.5f, 0.9f, 0f),
            BallVelocity = new Vector3(-18.5f, 0.2f, 0f),
            BallSetup = ScenarioBallSetup.Loose
        };
        var centralKeeper = new ScenarioPlayer
        {
            Id = 101, Team = TeamId.Home, Role = TacticalRole.Goalkeeper, ShirtNumber = 1,
            Position = new Vector3(-51f, 0f, 0f), FacingXZ = new Vector2(1f, 0f),
            Attributes = new PlayerAttributes { GoalkeepingReflex01 = 0.98f }
        };
        central.Add(centralKeeper);
        central.Add(MatchScenario.Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-30f, 0f, 0f), 9)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(), "shooter")));
        ScenarioRunResult catchRun = ScenarioRunner.Run(central, ticks: 25, traceDecisions: false);

        FootballerState catcherState = catchRun.Engine.Players[0];
        Assert.True(catchRun.Engine.Ball.HeldByPlayerId == 101 ||
                    catcherState.LastExecutionDiagnostic == "GK:CleanCatch",
            $"expected clean catch on 18.5 m/s central chest shot, diag={catcherState.LastExecutionDiagnostic}");

        // Fast angled shot (> 19.5 m/s) -> GK:ReflexParry sets KickRecoveryTimer <= 0.35s.
        var parry = new MatchScenario
        {
            Name = "phase6-flank-parry-recovery",
            Seed = 602UL,
            BallPosition = new Vector3(-46.5f, 0.5f, 1.3f),
            BallVelocity = new Vector3(-23.0f, 0.2f, 1.2f),
            BallSetup = ScenarioBallSetup.Loose
        };
        var parryKeeper = new ScenarioPlayer
        {
            Id = 101, Team = TeamId.Home, Role = TacticalRole.Goalkeeper, ShirtNumber = 1,
            Position = new Vector3(-51f, 0f, 1.35f), FacingXZ = new Vector2(1f, 0f),
            Attributes = new PlayerAttributes { GoalkeepingReflex01 = 0.92f }
        };
        parry.Add(parryKeeper);
        parry.Add(MatchScenario.Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-30f, 0f, 0f), 9)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(), "shooter")));
        ScenarioRunResult parryRun = ScenarioRunner.Run(parry, ticks: 25, traceDecisions: false);

        FootballerState parryState = parryRun.Engine.Players[0];
        Assert.Contains(parryRun.Contacts, c => c.PlayerId == 101 && c.Kind == BallContactKind.Save);
        Assert.Equal("GK:ReflexParry", parryState.LastExecutionDiagnostic);
        Assert.True(parryState.KickRecoveryTimer <= 0.35f,
            $"parry recovery timer must be <= 0.35 s, got {parryState.KickRecoveryTimer:F2} s");
    }

    [Fact]
    public void SupportDepthScalesDownWithExposedSecurity_AndDeepensInCloseOneVsOne()
    {
        float secureDepth = GoalkeeperSupportModel.StandoffMeters(45f, teamHasBall: true, security01: 0.85f);
        float exposedDepth = GoalkeeperSupportModel.StandoffMeters(45f, teamHasBall: true, security01: 0.20f);
        Assert.True(exposedDepth < secureDepth - 2f,
            $"low security (0.20) must pull support keeper deeper ({exposedDepth:F2} m vs {secureDepth:F2} m)");

        float screenedDef = GoalkeeperSupportModel.StandoffMeters(16f, teamHasBall: false, oneVsOneClose: false);
        float unscreened1v1 = GoalkeeperSupportModel.StandoffMeters(40f, teamHasBall: false, oneVsOneClose: true);
        Assert.Equal(1.6f, screenedDef, precision: 2);
        Assert.Equal(5.2f, unscreened1v1, precision: 2);
    }

    [Fact]
    public void DivingKeeper_DeceleratesBallisticallyWithoutMidAirSprint_AndScalesWithReflex()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        const float dt = SimConstants.FixedDeltaTime;

        FootballerState CreateDiver(float reflex01) => new()
        {
            Id = 1,
            Team = TeamId.Home,
            ShirtNumber = 1,
            Role = TacticalRole.Goalkeeper,
            Position = new Vector3(-51f, 0f, 0f),
            FacingXZ = new Vector2(1f, 0f),
            Attributes = new PlayerAttributes { GoalkeepingReflex01 = reflex01, MaxSprintSpeed = 9.0f },
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Goalkeeper),
            LastCommand = new FootballerCommand(
                new Vector2(0f, 1f), new Vector2(1f, 0f),
                Sprint: true, ShieldBall: false, RequestTackle: false, RequestJumpHeader: false,
                RequestKeeperDive: true, KeeperDiveDirection: new Vector3(0f, 0f, 1f),
                KickIntentType.None, Vector3.UnitX, 0f, 0f)
        };

        FootballerState elite = CreateDiver(0.92f);
        FootballerState amateur = CreateDiver(0.55f);
        var ball = new BallState { Position = new Vector3(-20f, 0.11f, 0f) };

        execution.UpdateLocomotionAndContacts(new[] { elite }, ball, new SeededRandom(11), dt);
        float eliteLaunchSpeed = new Vector2(elite.Velocity.X, elite.Velocity.Z).Length();
        Assert.True(elite.IsDiving);
        Assert.Equal(BallContactRules.KeeperDiveLaunchSpeedFor(0.92f), eliteLaunchSpeed, precision: 2);

        for (int tick = 0; tick < 15; tick++)
            execution.UpdateLocomotionAndContacts(new[] { elite }, ball, new SeededRandom((ulong)(11 + tick)), dt);
        float eliteMidDiveSpeed = new Vector2(elite.Velocity.X, elite.Velocity.Z).Length();
        Assert.True(eliteMidDiveSpeed < eliteLaunchSpeed - 0.5f,
            $"Diving keeper must decelerate ballistically instead of accelerating mid-air (launch={eliteLaunchSpeed:F2}, mid={eliteMidDiveSpeed:F2}).");

        for (int tick = 0; tick < 16; tick++)
            execution.UpdateLocomotionAndContacts(new[] { amateur }, ball, new SeededRandom((ulong)(41 + tick)), dt);
        Assert.True(elite.Position.Z > amateur.Position.Z + 0.5f,
            $"Elite keeper dive distance ({elite.Position.Z:F2} m) must clearly exceed amateur keeper ({amateur.Position.Z:F2} m).");
    }

    [Fact]
    public void KeeperShotSaveReach_ScalesWithReflexPaceAndHeight_AndFastStrikeBeatsAmateurOuterEdge()
    {
        float eliteSlowLow = BallContactRules.KeeperShotSaveReach(0.78f, isDiving: true, reflex01: 0.92f, shotSpeedMps: 18f, verticalDeltaMeters: 0.8f);
        float amateurSlowLow = BallContactRules.KeeperShotSaveReach(0.78f, isDiving: true, reflex01: 0.55f, shotSpeedMps: 18f, verticalDeltaMeters: 0.8f);
        float eliteFastLow = BallContactRules.KeeperShotSaveReach(0.78f, isDiving: true, reflex01: 0.92f, shotSpeedMps: 31f, verticalDeltaMeters: 0.8f);
        float eliteSlowHigh = BallContactRules.KeeperShotSaveReach(0.78f, isDiving: true, reflex01: 0.92f, shotSpeedMps: 18f, verticalDeltaMeters: 2.1f);

        Assert.True(eliteSlowLow > amateurSlowLow + 0.25f,
            $"Elite reflex reach ({eliteSlowLow:F2} m) must exceed amateur ({amateurSlowLow:F2} m).");
        Assert.True(eliteFastLow < eliteSlowLow - 0.15f,
            $"Fast 31 m/s shot reach ({eliteFastLow:F2} m) must be tighter than 18 m/s ({eliteSlowLow:F2} m).");
        Assert.True(eliteSlowHigh < eliteSlowLow - 0.15f,
            $"High 2.1 m diving reach ({eliteSlowHigh:F2} m) must be tighter than low 0.8 m ({eliteSlowLow:F2} m).");

        // Live execution: a 31 m/s high corner strike 0.72 m off an amateur keeper's centre beats his outer hitbox.
        var execution = new FootballerExecutionSystem(Pitch);
        var amateurKeeper = new FootballerState
        {
            Id = 101, Team = TeamId.Home, ShirtNumber = 1, Role = TacticalRole.Goalkeeper,
            Position = new Vector3(-51f, 0f, 0f), FacingXZ = new Vector2(1f, 0f),
            IsDiving = true, DribbleTouchTimer = 0.25f,
            Attributes = new PlayerAttributes { GoalkeepingReflex01 = 0.55f, ReachRadius = 0.76f },
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Goalkeeper),
            LastCommand = FootballerCommand.Idle
        };
        var fastCornerBall = new BallState
        {
            Position = new Vector3(-51.0f, 1.9f, 0.72f),
            PreviousPosition = new Vector3(-50.5f, 1.9f, 0.72f),
            Velocity = new Vector3(-31.0f, 0f, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 209,
            LastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.Shot, 209, TeamId.Away)
        };

        execution.UpdateLocomotionAndContacts(
            new[] { amateurKeeper }, fastCornerBall, new SeededRandom(99), SimConstants.FixedDeltaTime, homeAttackDirX: 1f);

        Assert.DoesNotContain(execution.ContactEvents, c => c.PlayerId == amateurKeeper.Id && c.Kind == BallContactKind.Save);
    }
}
