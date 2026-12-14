using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Rules;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Stage SP4 verification: AI throw-in targeting & separation checks, whipped corners & short corners,
/// direct/wide free kicks, deterministic penalties with GK line hold, and goal-kick lane clearance.
/// </summary>
public sealed class SetPieceAiAndThrowInAuditTests
{
    private static readonly PitchDimensions Pitch = new();

    [Fact]
    public void ThrowIn_BlockedNearestTeammate_NeverThrowsIntoOpponent_SelectsOpenOrBackwardOutlet()
    {
        var players = new List<FootballerState>
        {
            MakePlayer(1, TeamId.Home, TacticalRole.Goalkeeper, -45f, 0f),
            MakePlayer(2, TeamId.Home, TacticalRole.FullBack, -10f, 26f),          // Open safe backward outlet
            MakePlayer(8, TeamId.Home, TacticalRole.FullBack, 0f, Pitch.HalfWidth + 0.55f), // Taker outside touchline
            MakePlayer(9, TeamId.Home, TacticalRole.CentralMidfielder, 5f, 28f),  // Nearest teammate — tightly marked!
            MakePlayer(10, TeamId.Home, TacticalRole.Striker, 16f, 27f),          // Forward option — also marked!
            MakePlayer(21, TeamId.Away, TacticalRole.Goalkeeper, 45f, 0f),
            MakePlayer(22, TeamId.Away, TacticalRole.FullBack, 4.2f, 29.0f),      // Blocking #9 (within 2.2 m & lane)
            MakePlayer(23, TeamId.Away, TacticalRole.CenterBack, 15.0f, 28.0f),   // Blocking #10 (within 2.2 m)
        };

        TeamBelief belief = TeamBelief.FromTruth(TeamId.Home, players);
        Vector2 ballXZ = new(0f, Pitch.HalfWidth);

        bool planned = RestartPolicy.TryPlan(
            TeamId.Home, RestartKind.ThrowIn, ballXZ, 8, players, belief,
            new TeamTacticalProfile(), null, 1f, Pitch, out RestartPlan plan);

        Assert.True(planned);
        Assert.Equal(2, plan.ReceiverId);
        Assert.Equal(RestartOption.Short, plan.Option);
        Assert.Equal(RestartDeliveryKind.Short, plan.DeliveryKind);

        // Also verify TacticalUtilityAiController honours the open backward outlet and emits ThrowIn.
        var ai = new TacticalUtilityAiController(Pitch);
        var visible = BuildVisibleFrom(players, selfId: 8);
        FootballerObservation obs = BuildRestartObservation(
            selfId: 8, selfTeam: TeamId.Home, role: TacticalRole.FullBack,
            selfPos: new Vector3(0f, 0f, Pitch.HalfWidth + 0.55f),
            ballPos: new Vector3(0f, 1.95f, Pitch.HalfWidth + 0.55f),
            kind: RestartKind.ThrowIn, subPhase: StoppageSubPhase.Ready, subPhaseTimer: 0.4f,
            visible: visible,
            routine: new RestartRoutineContext(
                1, RestartKind.ThrowIn, plan.Option, RestartRole.Taker, 8, plan.SupportId, plan.TargetId,
                ballXZ, plan.ReceiverXZ, 10, 250, plan.Confidence01, plan.DeliveryKind));

        FootballerCommand cmd = ai.Decide(obs, SimConstants.FixedDeltaTime);
        Assert.Equal(KickIntentType.ThrowIn, cmd.KickType);
        Assert.Equal(2, cmd.IntendedReceiverId);
    }

    [Fact]
    public void ThrowIn_PrimaryTargetBecomesBlockedInReady_HoldsUpTo1Point8SecondsThenFallsBackToOpenOutlet()
    {
        var players = new List<FootballerState>
        {
            MakePlayer(2, TeamId.Home, TacticalRole.FullBack, -9f, 26f),         // Open safe backward outlet
            MakePlayer(8, TeamId.Home, TacticalRole.FullBack, 0f, Pitch.HalfWidth + 0.55f),
            MakePlayer(9, TeamId.Home, TacticalRole.CentralMidfielder, 6f, 28f), // Routine target, now marked!
            MakePlayer(22, TeamId.Away, TacticalRole.FullBack, 5.2f, 28.8f),     // Marking #9 tightly (< 2.2 m)
        };

        var visible = BuildVisibleFrom(players, selfId: 8);
        var routine = new RestartRoutineContext(
            1, RestartKind.ThrowIn, RestartOption.Short, RestartRole.Taker,
            TakerId: 8, SupportId: 9, TargetId: 0,
            BallXZ: new Vector2(0f, Pitch.HalfWidth), ReceiverXZ: new Vector2(6f, 28f),
            CreatedTick: 10, ExpiresTick: 250, Confidence01: 0.70f, DeliveryKind: RestartDeliveryKind.Short);

        var aiEarly = new TacticalUtilityAiController(Pitch);
        FootballerObservation obsEarly = BuildRestartObservation(
            8, TeamId.Home, TacticalRole.FullBack,
            new Vector3(0f, 0f, Pitch.HalfWidth + 0.55f),
            new Vector3(0f, 1.95f, Pitch.HalfWidth + 0.55f),
            RestartKind.ThrowIn, StoppageSubPhase.Ready, subPhaseTimer: 0.5f,
            visible: visible, routine: routine);

        FootballerCommand earlyCmd = aiEarly.Decide(obsEarly, SimConstants.FixedDeltaTime);
        Assert.Equal(KickIntentType.None, earlyCmd.KickType);

        var aiAfterWait = new TacticalUtilityAiController(Pitch);
        FootballerObservation obsAfterWait = BuildRestartObservation(
            8, TeamId.Home, TacticalRole.FullBack,
            new Vector3(0f, 0f, Pitch.HalfWidth + 0.55f),
            new Vector3(0f, 1.95f, Pitch.HalfWidth + 0.55f),
            RestartKind.ThrowIn, StoppageSubPhase.Ready, subPhaseTimer: 1.9f,
            visible: visible, routine: routine);

        FootballerCommand fallbackCmd = aiAfterWait.Decide(obsAfterWait, SimConstants.FixedDeltaTime);
        Assert.Equal(KickIntentType.ThrowIn, fallbackCmd.KickType);
        Assert.Equal(2, fallbackCmd.IntendedReceiverId);
    }

    [Fact]
    public void ThrowInSupport_MarkedTeammate_ExecutesSeparationCheckDart()
    {
        Vector3 selfPos = new(6f, 0f, 28f);
        Vector3 markerPos = new(6f, 0f, 29.5f); // Marker just 1.5 m toward touchline
        var visible = new List<PerceivedEntity>
        {
            new(8, TeamId.Home, TacticalRole.FullBack, new Vector3(0f, 0f, Pitch.HalfWidth + 0.55f), Vector3.Zero, 1f),
            new(22, TeamId.Away, TacticalRole.FullBack, markerPos, Vector3.Zero, 1f)
        };

        FootballerObservation obs = new()
        {
            SelfId = 9,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CentralMidfielder,
            SelfPosition = selfPos,
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(0f, 1f),
            Stamina01 = 0.9f,
            AvailableToKick = true,
            ControlQuality01 = 0.8f,
            PerceivedBallPosition = new Vector3(0f, 1.95f, Pitch.HalfWidth + 0.55f),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = null,
            TacticalAnchorPosition = selfPos,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 120f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            StoppageSubPhase = StoppageSubPhase.Ready,
            StoppageSubPhaseTimer = 0.4f,
            Tick = 120,
            VisiblePlayers = visible,
            TeamProfile = new TeamTacticalProfile(),
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes(),
            TacticalJob = TacticalJob.SetPieceThrowSupport,
            TacticalJobAnchor = selfPos,
            TacticalContext = MakeRestartTeamContext(TeamId.Home, RestartKind.ThrowIn, TeamId.Home)
        };

        var ai = new TacticalUtilityAiController(Pitch);
        FootballerCommand cmd = ai.Decide(obs, SimConstants.FixedDeltaTime);
        Vector2 awayFromMarker = Vector2.Normalize(new Vector2(selfPos.X - markerPos.X, selfPos.Z - markerPos.Z));
        Assert.True(cmd.DesiredMoveDirectionXZ.Length() > 0.25f, "Marked throw-in support should move to separate.");
        Assert.True(Vector2.Dot(Vector2.Normalize(cmd.DesiredMoveDirectionXZ), awayFromMarker) > 0.30f,
            $"Expected separation dart away from marker {awayFromMarker}, got {cmd.DesiredMoveDirectionXZ}.");
    }

    [Fact]
    public void CornerKick_WhippedDelivery_ProducesCrossWithFootAppropriateCurveSpin()
    {
        Vector2 cornerSpot = new(Pitch.HalfLength - 0.35f, Pitch.HalfWidth - 0.35f);
        var players = new List<FootballerState>
        {
            MakePlayer(1, TeamId.Home, TacticalRole.Goalkeeper, -45f, 0f),
            MakePlayer(4, TeamId.Home, TacticalRole.CenterBack, Pitch.HalfLength - 9f, 1f),
            MakePlayer(9, TeamId.Home, TacticalRole.Striker, Pitch.HalfLength - 7f, -4f),
            MakePlayer(7, TeamId.Home, TacticalRole.Winger, Pitch.HalfLength + 0.75f, Pitch.HalfWidth + 0.75f),
            MakePlayer(21, TeamId.Away, TacticalRole.Goalkeeper, Pitch.HalfLength - 2f, -1f),
        };

        TeamBelief belief = TeamBelief.FromTruth(TeamId.Home, players);
        bool planned = RestartPolicy.TryPlan(
            TeamId.Home, RestartKind.CornerKick, cornerSpot, 7, players, belief,
            TeamTacticalProfile.DirectCounterattack, null, 1f, Pitch, out RestartPlan plan);

        Assert.True(planned);
        Assert.Equal(RestartOption.Deliver, plan.Option);
        Assert.True(plan.DeliveryKind is RestartDeliveryKind.WhippedNearPost
            or RestartDeliveryKind.WhippedCentral or RestartDeliveryKind.WhippedFarPost);

        var visible = BuildVisibleFrom(players, selfId: 7);
        var routine = new RestartRoutineContext(
            1, RestartKind.CornerKick, plan.Option, RestartRole.Taker, 7, plan.SupportId, plan.TargetId,
            cornerSpot, plan.ReceiverXZ, 10, 250, plan.Confidence01, plan.DeliveryKind);

        var rightFootedObs = BuildRestartObservation(
            7, TeamId.Home, TacticalRole.Winger,
            new Vector3(cornerSpot.X + 0.8f, 0f, cornerSpot.Y + 0.8f),
            new Vector3(cornerSpot.X, 0.11f, cornerSpot.Y),
            RestartKind.CornerKick, StoppageSubPhase.Ready, 0.5f, visible, routine,
            attributes: new PlayerAttributes { PreferredFoot = Footedness.Right, FootAccuracy01 = 0.84f });

        var leftFootedObs = BuildRestartObservation(
            7, TeamId.Home, TacticalRole.Winger,
            new Vector3(cornerSpot.X + 0.8f, 0f, cornerSpot.Y + 0.8f),
            new Vector3(cornerSpot.X, 0.11f, cornerSpot.Y),
            RestartKind.CornerKick, StoppageSubPhase.Ready, 0.5f, visible, routine,
            attributes: new PlayerAttributes { PreferredFoot = Footedness.Left, FootAccuracy01 = 0.84f });

        FootballerCommand rightCmd = new TacticalUtilityAiController(Pitch).Decide(rightFootedObs, SimConstants.FixedDeltaTime);
        FootballerCommand leftCmd = new TacticalUtilityAiController(Pitch).Decide(leftFootedObs, SimConstants.FixedDeltaTime);

        Assert.Equal(KickIntentType.Cross, rightCmd.KickType);
        Assert.Equal(KickIntentType.Cross, leftCmd.KickType);
        Assert.True(rightCmd.RequestedCurveSpin > 0.5f, $"Right-footed corner should have positive spin, got {rightCmd.RequestedCurveSpin}");
        Assert.True(leftCmd.RequestedCurveSpin < -0.5f, $"Left-footed corner should have negative spin, got {leftCmd.RequestedCurveSpin}");
    }

    [Fact]
    public void CornerKick_ShortOption_PlaysGroundPassToShortTeammate()
    {
        Vector2 cornerSpot = new(Pitch.HalfLength - 0.35f, Pitch.HalfWidth - 0.35f);
        var players = new List<FootballerState>
        {
            MakePlayer(7, TeamId.Home, TacticalRole.Winger, Pitch.HalfLength + 0.75f, Pitch.HalfWidth + 0.75f),
            MakePlayer(8, TeamId.Home, TacticalRole.CentralMidfielder, Pitch.HalfLength - 6.5f, Pitch.HalfWidth - 4.5f),
            MakePlayer(9, TeamId.Home, TacticalRole.Striker, Pitch.HalfLength - 8f, 0f),
            MakePlayer(21, TeamId.Away, TacticalRole.Goalkeeper, Pitch.HalfLength - 2f, 0f),
        };

        var visible = BuildVisibleFrom(players, selfId: 7);
        var routine = new RestartRoutineContext(
            1, RestartKind.CornerKick, RestartOption.Short, RestartRole.Taker,
            TakerId: 7, SupportId: 8, TargetId: 9,
            BallXZ: cornerSpot, ReceiverXZ: new Vector2(Pitch.HalfLength - 6.5f, Pitch.HalfWidth - 4.5f),
            CreatedTick: 10, ExpiresTick: 250, Confidence01: 0.80f, DeliveryKind: RestartDeliveryKind.Short);

        var obs = BuildRestartObservation(
            7, TeamId.Home, TacticalRole.Winger,
            new Vector3(cornerSpot.X + 0.6f, 0f, cornerSpot.Y + 0.6f),
            new Vector3(cornerSpot.X, 0.11f, cornerSpot.Y),
            RestartKind.CornerKick, StoppageSubPhase.Ready, 0.5f, visible, routine);

        FootballerCommand cmd = new TacticalUtilityAiController(Pitch).Decide(obs, SimConstants.FixedDeltaTime);
        Assert.Equal(KickIntentType.GroundPass, cmd.KickType);
        Assert.Equal(8, cmd.IntendedReceiverId);
    }

    [Fact]
    public void DirectFreeKick_InsideShootingRange_ElectsDirectShot_WhileIndirectDoesNot()
    {
        Vector2 fkSpot = new(Pitch.HalfLength - 22f, 3f);
        var takerAttrs = new PlayerAttributes { FootAccuracy01 = 0.88f, ShotPowerMax = 32f, Composure01 = 0.85f };
        var taker = MakePlayer(10, TeamId.Home, TacticalRole.CentralMidfielder, fkSpot.X - 2.2f, fkSpot.Y, takerAttrs);

        var players = new List<FootballerState>
        {
            MakePlayer(1, TeamId.Home, TacticalRole.Goalkeeper, -45f, 0f),
            taker,
            MakePlayer(8, TeamId.Home, TacticalRole.CentralMidfielder, fkSpot.X - 4f, fkSpot.Y + 6f),
            MakePlayer(9, TeamId.Home, TacticalRole.Striker, Pitch.HalfLength - 13f, -2f),
            MakePlayer(21, TeamId.Away, TacticalRole.Goalkeeper, Pitch.HalfLength - 1.5f, -1.2f),
            MakePlayer(22, TeamId.Away, TacticalRole.CenterBack, Pitch.HalfLength - 12f, 2f),
            MakePlayer(23, TeamId.Away, TacticalRole.CenterBack, Pitch.HalfLength - 12f, -3f),
        };

        TeamBelief belief = TeamBelief.FromTruth(TeamId.Home, players);

        bool directPlanned = RestartPolicy.TryPlan(
            TeamId.Home, RestartKind.FreeKick, fkSpot, 10, players, belief,
            new TeamTacticalProfile(), null, 1f, Pitch, out RestartPlan directPlan);
        Assert.True(directPlanned);
        Assert.Equal(RestartDeliveryKind.DirectShot, directPlan.DeliveryKind);

        bool indirectPlanned = RestartPolicy.TryPlan(
            TeamId.Home, RestartKind.IndirectFreeKick, fkSpot, 10, players, belief,
            new TeamTacticalProfile(), null, 1f, Pitch, out RestartPlan indirectPlan);
        Assert.True(indirectPlanned);
        Assert.NotEqual(RestartDeliveryKind.DirectShot, indirectPlan.DeliveryKind);

        var visible = BuildVisibleFrom(players, selfId: 10);
        var routine = new RestartRoutineContext(
            1, RestartKind.FreeKick, directPlan.Option, RestartRole.Taker, 10, directPlan.SupportId, directPlan.TargetId,
            fkSpot, directPlan.ReceiverXZ, 10, 250, directPlan.Confidence01, directPlan.DeliveryKind);

        var obs = BuildRestartObservation(
            10, TeamId.Home, TacticalRole.CentralMidfielder,
            new Vector3(fkSpot.X - 2.2f, 0f, fkSpot.Y),
            new Vector3(fkSpot.X, 0.11f, fkSpot.Y),
            RestartKind.FreeKick, StoppageSubPhase.Ready, 0.5f, visible, routine,
            attributes: takerAttrs);

        FootballerCommand cmd = new TacticalUtilityAiController(Pitch).Decide(obs, SimConstants.FixedDeltaTime);
        Assert.True(cmd.KickType is KickIntentType.CurledShot or KickIntentType.Shot,
            $"Expected direct free kick shot, got {cmd.KickType}.");
        Assert.True(cmd.KickAimDirectionXZ.X > 0.85f);
    }

    [Fact]
    public void WideFreeKick_WhippedCross_TargetsOnsideRunnerAndNeverOffsideRunner()
    {
        Vector2 fkSpot = new(Pitch.HalfLength - 26f, 22f);
        var players = new List<FootballerState>
        {
            MakePlayer(7, TeamId.Home, TacticalRole.Winger, fkSpot.X - 1.5f, fkSpot.Y),
            MakePlayer(9, TeamId.Home, TacticalRole.Striker, Pitch.HalfLength - 6f, 0f),    // OFFSIDE (past defenders at -12)
            MakePlayer(4, TeamId.Home, TacticalRole.CenterBack, Pitch.HalfLength - 14f, -2f), // ONSIDE
            MakePlayer(21, TeamId.Away, TacticalRole.Goalkeeper, Pitch.HalfLength - 2f, 0f),
            MakePlayer(22, TeamId.Away, TacticalRole.CenterBack, Pitch.HalfLength - 12f, 1f),
            MakePlayer(23, TeamId.Away, TacticalRole.CenterBack, Pitch.HalfLength - 12f, -4f),
        };

        var visible = BuildVisibleFrom(players, selfId: 7);
        var obs = BuildRestartObservation(
            7, TeamId.Home, TacticalRole.Winger,
            new Vector3(fkSpot.X - 1.5f, 0f, fkSpot.Y),
            new Vector3(fkSpot.X, 0.11f, fkSpot.Y),
            RestartKind.FreeKick, StoppageSubPhase.Ready, 0.5f, visible, RestartRoutineContext.None);

        FootballerCommand cmd = new TacticalUtilityAiController(Pitch).Decide(obs, SimConstants.FixedDeltaTime);
        Assert.Equal(KickIntentType.Cross, cmd.KickType);
        Assert.Equal(4, cmd.IntendedReceiverId);
    }

    [Fact]
    public void PenaltyKick_DeterministicPlacement_AndDefendingKeeperHoldsGoalLineInReady()
    {
        Vector2 spot = new(Pitch.HalfLength - 11f, 0f);
        var obs1 = BuildRestartObservation(
            9, TeamId.Home, TacticalRole.Striker,
            new Vector3(spot.X - 4.2f, 0f, 0.6f),
            new Vector3(spot.X, 0.11f, 0f),
            RestartKind.PenaltyKick, StoppageSubPhase.Ready, 0.5f,
            new List<PerceivedEntity>(), RestartRoutineContext.None,
            attributes: new PlayerAttributes { Composure01 = 0.90f, FootAccuracy01 = 0.88f });

        FootballerCommand cmd1 = new TacticalUtilityAiController(Pitch).Decide(obs1, SimConstants.FixedDeltaTime);
        FootballerCommand cmd2 = new TacticalUtilityAiController(Pitch).Decide(obs1, SimConstants.FixedDeltaTime);

        Assert.Equal(cmd1, cmd2); // Deterministic
        Assert.True(cmd1.KickType is KickIntentType.Shot or KickIntentType.CurledShot);
        Assert.InRange(cmd1.KickPower01, 0.68f, 0.90f);

        // Defending goalkeeper holds the goal line during Ready/RunUp
        var gkController = new GoalkeeperController(Pitch);
        var gkObs = new FootballerObservation
        {
            SelfId = 21,
            SelfTeam = TeamId.Away,
            SelfRole = TacticalRole.Goalkeeper,
            SelfPosition = new Vector3(Pitch.HalfLength - 0.15f, 0f, 0f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(-1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(spot.X, 0.11f, 0f),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = null,
            TacticalAnchorPosition = new Vector3(Pitch.HalfLength - 0.15f, 0f, 0f),
            AttackingDirectionX = -1f,
            MatchTimeSeconds = 300f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            StoppageSubPhase = StoppageSubPhase.RunUp,
            StoppageSubPhaseTimer = 0.2f,
            Tick = 18000,
            VisiblePlayers = new List<PerceivedEntity>(),
            TeamProfile = new TeamTacticalProfile(),
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes(),
            TacticalContext = MakeRestartTeamContext(TeamId.Away, RestartKind.PenaltyKick, TeamId.Home)
        };

        FootballerCommand gkCmd = gkController.Decide(gkObs, SimConstants.FixedDeltaTime);
        Assert.Equal(KickIntentType.None, gkCmd.KickType);
        Assert.False(gkCmd.RequestKeeperDive);
        Assert.Equal(GoalkeeperState.Positioning, gkController.State);
    }

    [Fact]
    public void GoalKick_RejectsBlockedGroundLaneAndDistributesToOpenTeammate()
    {
        float ownGoalX = -Pitch.HalfLength;
        Vector3 ballPos = new(ownGoalX + 5.5f, 0.11f, 4.5f);
        var visible = new List<PerceivedEntity>
        {
            // Blocked near CB: opponent striker stands directly on the pass lane
            new(2, TeamId.Home, TacticalRole.CenterBack, new Vector3(ownGoalX + 14f, 0f, 12f), Vector3.Zero, 1f),
            new(29, TeamId.Away, TacticalRole.Striker, new Vector3(ownGoalX + 10.0f, 0f, 8.5f), Vector3.Zero, 1f),
            // Open opposite CB on the other side
            new(3, TeamId.Home, TacticalRole.CenterBack, new Vector3(ownGoalX + 14f, 0f, -12f), Vector3.Zero, 1f),
        };

        var gkObs = new FootballerObservation
        {
            SelfId = 1,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Goalkeeper,
            SelfPosition = new Vector3(ownGoalX + 5.1f, 0f, 4.5f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = ballPos,
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = null,
            TacticalAnchorPosition = new Vector3(ownGoalX + 5.1f, 0f, 4.5f),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 100f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = true,
            StoppageSubPhase = StoppageSubPhase.Ready,
            StoppageSubPhaseTimer = 0.5f,
            Tick = 6000,
            VisiblePlayers = visible,
            TeamProfile = new TeamTacticalProfile { ShortGoalkeeperDistribution = true },
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes(),
            TacticalContext = MakeRestartTeamContext(TeamId.Home, RestartKind.GoalKick, TeamId.Home)
        };

        var gk = new GoalkeeperController(Pitch);
        FootballerCommand cmd = gk.Decide(gkObs, SimConstants.FixedDeltaTime);
        Assert.NotEqual(KickIntentType.None, cmd.KickType);
        Assert.Equal(3, cmd.IntendedReceiverId);
    }

    private static FootballerState MakePlayer(
        int id, TeamId team, TacticalRole role, float x, float z, PlayerAttributes? attributes = null) => new()
    {
        Id = id,
        Team = team,
        ShirtNumber = id,
        Role = role,
        Position = new Vector3(x, 0f, z),
        PreviousPosition = new Vector3(x, 0f, z),
        TacticalAnchor = new Vector3(x, 0f, z),
        FacingXZ = new Vector2(team == TeamId.Home ? 1f : -1f, 0f),
        Attributes = attributes ?? new PlayerAttributes(),
        Tendencies = PlayerTendencyProfile.ForRole(role),
        LastCommand = FootballerCommand.Idle
    };

    private static List<PerceivedEntity> BuildVisibleFrom(IReadOnlyList<FootballerState> players, int selfId)
    {
        var list = new List<PerceivedEntity>(players.Count);
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (p.Id == selfId) continue;
            list.Add(new PerceivedEntity(p.Id, p.Team, p.Role, p.Position, p.Velocity, 1f));
        }
        return list;
    }

    private static TeamContext MakeRestartTeamContext(TeamId selfTeam, RestartKind kind, TeamId restartTeam) =>
        default(TeamContext) with
        {
            Phase = selfTeam == restartTeam ? TeamPhase.Attacking : TeamPhase.Defending,
            Restart = new RestartContext(kind, restartTeam)
        };

    private static FootballerObservation BuildRestartObservation(
        int selfId,
        TeamId selfTeam,
        TacticalRole role,
        Vector3 selfPos,
        Vector3 ballPos,
        RestartKind kind,
        StoppageSubPhase subPhase,
        float subPhaseTimer,
        IReadOnlyList<PerceivedEntity> visible,
        RestartRoutineContext routine,
        PlayerAttributes? attributes = null) =>
        new()
        {
            SelfId = selfId,
            SelfTeam = selfTeam,
            SelfRole = role,
            SelfPosition = selfPos,
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(selfTeam == TeamId.Home ? 1f : -1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = ballPos,
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = selfTeam,
            BallLastTouchedByPlayerId = null,
            TacticalAnchorPosition = selfPos,
            AttackingDirectionX = selfTeam == TeamId.Home ? 1f : -1f,
            MatchTimeSeconds = 120f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = true,
            StoppageSubPhase = subPhase,
            StoppageSubPhaseTimer = subPhaseTimer,
            Tick = 7200,
            VisiblePlayers = visible,
            TeamProfile = new TeamTacticalProfile(),
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = attributes ?? new PlayerAttributes(),
            Routine = routine,
            TacticalContext = MakeRestartTeamContext(selfTeam, kind, selfTeam)
        };
}
