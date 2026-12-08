using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Targeted regression tests for <c>ai79-rs1</c>: passing accuracy, space-ball pacing &amp; overrun guards,
/// mid-lane interception tightening, reception stability, and carrier awareness
/// (<c>docs/AI_PASSING_RECEPTION_AND_CARRIER_AWARENESS_AI79.md</c>).
/// </summary>
public sealed class PassingReceptionAndCarrierAwarenessAi79Tests
{
    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 OpponentGoal = new(Pitch.HalfLength, 0f, 0f);
    private static readonly PassPlanner Planner = new(Pitch);
    private static readonly PassSuccessModel SuccessModel = new(Planner);

    private const int CarrierId = 7;
    private const int StrikerId = 9;
    private const int FlankMateId = 2;
    private const int MidMateId = 8;

    [Fact]
    public void ToSpace_MarkedSlowReceiver_UsesPacedBallAndRejectsOverrunIntoDefender()
    {
        // Reproduces wrong-pass.jpg geometry: #11 LW passes into space for marked slow #9 ST (1.2 m/s),
        // with a defender covering inside the 10 m threat radius of the near probe while still losing the
        // race to the 8 m probe, and deeper CBs shutting down the 14 m far probe / its overrun.
        Vector2 ballXZ = new(18.4f, -12f);
        PerceivedEntity striker = Mate(StrikerId, TacticalRole.Striker, new Vector2(24f, 0f), new Vector2(1.2f, 0f));
        PerceivedEntity lcb = Opponent(15, TacticalRole.CenterBack, new Vector2(39f, 7f), Vector2.Zero);
        PerceivedEntity rcb = Opponent(14, TacticalRole.CenterBack, new Vector2(43f, -2f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(
            ballXZ,
            new Vector2(18f, -12f),
            TacticalRole.Winger,
            striker,
            lcb,
            rcb);

        var generator = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 44f);

        UtilityCandidate space = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == StrikerId &&
                 c.Key.TargetTag == CandidateGenerator.SpacePassTag);

        Assert.True(space.TargetXZ.HasValue);
        Vector2 aim = new(space.TargetXZ!.Value.X, space.TargetXZ.Value.Z);
        float distance = Vector2.Distance(ballXZ, aim);
        ReachEstimate receiverReach = TimeToReachModel.ToPoint(
            ReachKinematics.FromEntity(striker), aim, CandidateGenerator.SpaceRaceHorizonSeconds);
        Assert.True(receiverReach.Reachable);
        Assert.True(Planner.TryGetFlightTime(space.Command.KickPower01, distance, out float flight));

        // Never fires a fast crisp ball that rolls 3+ m past spaceXZ into the CB: either selects the
        // paced time-matched ball (within ~0.25 s of receiver arrival) or the cleaner near probe.
        const float reactionDelaySeconds = 0.12f;
        float rolledPast = Planner.BallDistanceAtTime(
            space.Command.KickPower01,
            receiverReach.Seconds + reactionDelaySeconds) - distance;
        Assert.True(rolledPast < 3.0f,
            $"ToSpace must not roll 3+ m past spaceXZ into covering CBs (rolledPast={rolledPast:F2} m, " +
            $"aim=({aim.X:F1},{aim.Y:F1}), power={space.Command.KickPower01:F2}, flight={flight:F2}s, recv={receiverReach.Seconds:F2}s)");
        Assert.True(aim.X <= 34.5f || MathF.Abs(flight - receiverReach.Seconds) <= 0.25f,
            $"expected clean near probe or time-matched paced ball, got aim=({aim.X:F1},{aim.Y:F1}), " +
            $"flight={flight:F2}s vs recv={receiverReach.Seconds:F2}s");
    }

    [Fact]
    public void IsLaneBlocked_MidLaneDefenderWithZeroAlongRun_BlocksCorridor()
    {
        // Reproduces running-away.jpg geometry: long ground pass past a stationary/jockeying midfielder
        // (alongRun == 0) sitting beside the first half of the corridor (~30% length) whose sprint circle
        // overlaps the quarter-down-lane point where the ball arrives after reaction + step time.
        Vector2 from = Vector2.Zero;
        Vector2 to = new(20f, 0f);
        float power = 0.50f;
        Assert.True(Planner.TryGetFlightTime(power, 20f, out float flight));

        PerceivedEntity midLaneDefender = Opponent(
            18, TacticalRole.CentralMidfielder, new Vector2(8.0f, 1.95f), Vector2.Zero);

        bool blocked = SuccessModel.IsLaneBlocked(
            from, to, power, flight, new[] { midLaneDefender }, TeamId.Home);

        Assert.True(blocked,
            $"stationary mid-lane defender at (8.0, 1.95) with alongRun=0 must block 20 m pass " +
            $"(flight={flight:F2}s) via quarter-down-lane step-in");

        // Also verify EvaluateLaneClearance with PassSuccessModel's distance-scaled horizon sees a
        // closing midfielder on a 22 m pass (dropping below LaneCongestionRatio01 = 0.85).
        PerceivedEntity closingMid = Opponent(
            19, TacticalRole.CentralMidfielder, new Vector2(10f, 3.6f), new Vector2(0f, -4.5f));
        float clearance = CandidateGenerator.EvaluateLaneClearance(
            from, new Vector2(22f, 0f), new[] { closingMid }, TeamId.Home, chargeUncertainty: true);
        Assert.True(clearance < 0.85f,
            $"distance-scaled lane clearance for 22 m pass with closing midfielder must drop below 0.85 (got {clearance:F3})");
    }

    [Fact]
    public void Reception_StrikerMovingAwayFromFastPass_ChecksBackInsteadOfRunningAway()
    {
        // Reproduces running-away.jpg reception state: intended receiver at (20, 0) moving upfield (+X)
        // at 4.5 m/s while a 17.1 m/s pass travels toward him from (4, 0).
        Vector2 ballPos = new(4f, 0f);
        Vector2 ballVel = new(17.1f, 0f);
        Vector2 selfPos = new(20f, 0f);
        Vector2 selfVel = new(4.5f, 0f);

        // 1. TimeToReachModel.ComputeBallInterceptTarget must pick an upstream/at-line point, never +29.5 m.
        ReachKinematics reach = ReachKinematics.Neutral(selfPos, selfVel, new Vector2(1f, 0f));
        Vector2 intercept = TimeToReachModel.ComputeBallInterceptTarget(
            reach, ballPos, ballVel, Pitch, out bool reachable);
        Assert.True(reachable);
        Assert.True(intercept.X <= selfPos.X + 3.0f,
            $"ComputeBallInterceptTarget must not send receiver chasing > 3 m downrange (got x={intercept.X:F2})");

        // 2. BallTrajectoryEstimate.TryMeet must meet at or near current line, never > 3 m downstream.
        var trajectory = new BallTrajectoryEstimate(pitch: Pitch);
        Assert.True(trajectory.TryBuild(new Vector3(ballPos.X, 0.11f, ballPos.Y), new Vector3(ballVel.X, 0f, ballVel.Y),
            ReceptionPlanner.PlanHorizonSeconds));
        Assert.True(trajectory.TryMeet(reach, ReceptionPlanner.PlanHorizonSeconds,
            BallContactRules.MaxContactHeight(false, false), out _, out Vector3 meetPoint));
        Assert.True(meetPoint.X <= selfPos.X + 3.0f,
            $"TryMeet must not select a downstream run-away sample (got x={meetPoint.X:F2})");

        // 3. ReceptionPlanner.TryPlan during pre-kick reaction delay with opponent in corridor must Kill at selfXZ.
        PerceivedEntity passer = Mate(10, TacticalRole.CentralMidfielder, new Vector2(4f, 0f), Vector2.Zero);
        PerceivedEntity corridorDefender = Opponent(18, TacticalRole.CentralMidfielder, new Vector2(12f, 1.5f), Vector2.Zero);
        FootballerObservation preKickObs = ReceivingObservation(
            new Vector2(4.5f, 0f),
            new Vector2(1.0f, 0f),
            selfPos,
            selfVel,
            passer.PlayerId,
            passer,
            corridorDefender);

        var receptionPlanner = new ReceptionPlanner(Pitch);
        Assert.True(receptionPlanner.TryPlan(preKickObs, out ReceptionPlan preKickPlan));
        Assert.Equal(ReceptionTouchKind.Kill, preKickPlan.TouchKind);
        Assert.True(preKickPlan.MeetingPointXZ.X <= selfPos.X + 0.1f,
            $"pre-kick reaction guard with opponent in corridor must hold at selfXZ, not glide away (got x={preKickPlan.MeetingPointXZ.X:F2})");

        // Post-kick in-flight plan must also meet within <= 3 m of selfPos.
        FootballerObservation inFlightObs = ReceivingObservation(
            ballPos,
            ballVel,
            selfPos,
            selfVel,
            passer.PlayerId,
            passer,
            corridorDefender);
        Assert.True(receptionPlanner.TryPlan(inFlightObs, out ReceptionPlan flightPlan));
        Assert.True(flightPlan.MeetingPointXZ.X <= selfPos.X + 3.0f,
            $"in-flight ReceptionPlanner plan must not chase > 3 m downstream (got x={flightPlan.MeetingPointXZ.X:F2})");
    }

    [Fact]
    public void Carry_PresserDirectlyAheadAt1p5m_PenalizesCorridorAndReleasesOrEvades()
    {
        // Reproduces lost-the-ball-1.jpg: #7 RW carrying at (20, 26) with Blue presser 1.5 m directly ahead
        // (and 2.0 m stationary check), #2 RB open on the flank (16, 31) and #8 CM open behind (12, 16).
        Vector2 selfXZ = new(20f, 26f);
        Vector2 ballXZ = new(20.2f, 26f);
        PerceivedEntity presser15 = Opponent(17, TacticalRole.Winger, new Vector2(21.6f, 26f), Vector2.Zero);
        PerceivedEntity presser20 = Opponent(17, TacticalRole.Winger, new Vector2(22.0f, 26f), Vector2.Zero);
        PerceivedEntity openRb = Mate(FlankMateId, TacticalRole.FullBack, new Vector2(16f, 31f), Vector2.Zero);
        PerceivedEntity openCm = Mate(MidMateId, TacticalRole.CentralMidfielder, new Vector2(12f, 16f), Vector2.Zero);

        // (a) Stationary/jockeying defender at 2.0 m still imposes real contact risk vs open field.
        FootballerObservation obsOpen = OnBallObservation(ballXZ, selfXZ, TacticalRole.Winger, openRb, openCm);
        FootballerObservation obs20 = OnBallObservation(ballXZ, selfXZ, TacticalRole.Winger, openRb, openCm, presser20);
        var genOpen = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        var gen20 = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        genOpen.GenerateOnBallCandidates(obsOpen, OpponentGoal, offsideLineProjX: 46f);
        gen20.GenerateOnBallCandidates(obs20, OpponentGoal, offsideLineProjX: 46f);

        UtilityCandidate carryOpen = Assert.Single(genOpen.Candidates, c => c.Key.Kind == CandidateKind.Carry);
        UtilityCandidate carry20 = Assert.Single(gen20.Candidates, c => c.Key.Kind == CandidateKind.Carry);
        Assert.True(carry20.UtilityScore < carryOpen.UtilityScore - 0.15f,
            $"2.0 m stationary/jockeying presser must meaningfully penalize Carry (open={carryOpen.UtilityScore:F2}, 2.0m={carry20.UtilityScore:F2})");

        // (b) At 1.5 m directly ahead even on first touch (TimeOnBall = 0.05 s), underHeavyPressure unlocks
        // #2 RB in candidates and Carry loses to the open flank/recycle pass.
        FootballerObservation obs15 = OnBallObservation(ballXZ, selfXZ, TacticalRole.Winger, openRb, openCm, presser15);
        var gen15 = new CandidateGenerator(
            Pitch,
            communication: null,
            new AiRuntimeConfig
            {
                MaxPassTargets = 2,
                EnableCombinations = false,
                EnableShallowSearch = false,
                EnableSwitchRecognition = false
            })
        {
            TimeOnBall = 0.05f
        };
        gen15.GenerateOnBallCandidates(obs15, OpponentGoal, offsideLineProjX: 46f);

        Assert.True(gen15.CarrierUnderImminentContact);
        Assert.Contains(gen15.Candidates, c => c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == FlankMateId);

        UtilityCandidate carry15 = Assert.Single(gen15.Candidates, c => c.Key.Kind == CandidateKind.Carry);
        UtilityCandidate bestPass15 = BestPass(gen15);
        Assert.True(bestPass15.UtilityScore > carry15.UtilityScore,
            $"with presser 1.5 m ahead, open pass ({bestPass15.ActionName} {bestPass15.UtilityScore:F2}) must beat Carry ({carry15.UtilityScore:F2})");

        // (c) Existing Carry commitment in TacticalUtilityAiController breaks immediately on imminent contact.
        var ai = new AiRuntimeConfig
        {
            EnableCommitment = true,
            CommitmentBonus = 0.10f,
            SwitchAbsoluteMargin = 0.02f,
            SwitchRelativeMargin = 0.04f,
            EnableCombinations = false,
            EnableShallowSearch = false,
            EnableSwitchRecognition = false
        };
        var controller = new TacticalUtilityAiController(Pitch, communication: null, ai);
        // Tick 1: open field -> adopts and commits to Carry.
        _ = controller.Decide(OnBallObservation(ballXZ, selfXZ, TacticalRole.Winger, tick: 100, openRb, openCm), SimConstants.FixedDeltaTime);
        Assert.Equal(CandidateKind.Carry, controller.LastSelected.Key.Kind);

        // Tick 2: presser appears 1.5 m ahead -> Carry commitment must break immediately to a pass/release.
        _ = controller.Decide(OnBallObservation(ballXZ, selfXZ, TacticalRole.Winger, tick: 101, openRb, openCm, presser15), SimConstants.FixedDeltaTime);
        Assert.NotEqual(CandidateKind.Carry, controller.LastSelected.Key.Kind);
    }

    [Fact]
    public void TouchlineCarrier_InsideBoundaryMargin_StillDetectsOpponentPressure()
    {
        // Carrier 0.6 m inside the touchline (z = 33.4 on HalfWidth = 34.0) with presser 1.8 m inside (z = 31.6).
        Vector2 selfXZ = new(10f, Pitch.HalfWidth - 0.6f);
        Vector2 ballXZ = new(10.3f, Pitch.HalfWidth - 0.6f);
        PerceivedEntity presser = Opponent(17, TacticalRole.FullBack, new Vector2(10f, Pitch.HalfWidth - 2.4f), Vector2.Zero);
        PerceivedEntity openMate = Mate(MidMateId, TacticalRole.CentralMidfielder, new Vector2(6f, 20f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(ballXZ, selfXZ, TacticalRole.Winger, openMate, presser);

        float arrival = LocalPressureField.EstimateNearestOpponentArrival(obs, selfXZ);
        Assert.True(arrival >= 0f && arrival < 0.72f,
            $"touchline carrier inside BoundaryMarginMeters must detect opponent arrival (got {arrival:F3}s)");

        var generator = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.05f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 46f);

        Assert.True(generator.CarrierUnderImminentContact);
        Assert.Contains(generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == MidMateId);
    }

    private static AiRuntimeConfig PlainAi() => new()
    {
        EnableCombinations = false,
        EnableShallowSearch = false,
        EnableSwitchRecognition = false
    };

    private static PerceivedEntity Mate(int id, TacticalRole role, Vector2 pos, Vector2 vel) =>
        new(id, TeamId.Home, role, new Vector3(pos.X, 0f, pos.Y), new Vector3(vel.X, 0f, vel.Y), 1f)
        {
            Capability = CapabilityEstimate.Generic
        };

    private static PerceivedEntity Opponent(int id, TacticalRole role, Vector2 pos, Vector2 vel) =>
        new(id, TeamId.Away, role, new Vector3(pos.X, 0f, pos.Y), new Vector3(vel.X, 0f, vel.Y), 1f)
        {
            Capability = CapabilityEstimate.Generic
        };

    private static FootballerObservation OnBallObservation(
        Vector2 ballXZ,
        Vector2 selfXZ,
        TacticalRole selfRole,
        params PerceivedEntity[] visible) =>
        OnBallObservation(ballXZ, selfXZ, selfRole, tick: 500, visible);

    private static FootballerObservation OnBallObservation(
        Vector2 ballXZ,
        Vector2 selfXZ,
        TacticalRole selfRole,
        int tick,
        params PerceivedEntity[] visible) =>
        new()
        {
            SelfId = CarrierId,
            SelfTeam = TeamId.Home,
            SelfRole = selfRole,
            SelfPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(ballXZ.X, 0.11f, ballXZ.Y),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = CarrierId,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = CarrierId,
            TacticalAnchorPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = tick,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };

    private static FootballerObservation ReceivingObservation(
        Vector2 ballXZ,
        Vector2 ballVelXZ,
        Vector2 selfXZ,
        Vector2 selfVelXZ,
        int passerId,
        params PerceivedEntity[] visible) =>
        new()
        {
            SelfId = StrikerId,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Striker,
            SelfPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            SelfVelocity = new Vector3(selfVelXZ.X, 0f, selfVelXZ.Y),
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = false,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(ballXZ.X, 0.11f, ballXZ.Y),
            PerceivedBallVelocity = new Vector3(ballVelXZ.X, 0f, ballVelXZ.Y),
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = passerId,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.InFlightPass,
            IntendedReceiverId = StrikerId,
            TacticalAnchorPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 500,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes(),
            IsDesignatedBallResponder = true,
            BallResponderPlayerId = StrikerId
        };

    private static UtilityCandidate BestPass(CandidateGenerator generator)
    {
        UtilityCandidate? best = null;
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            UtilityCandidate c = generator.Candidates[i];
            if (c.Key.Kind != CandidateKind.Pass) continue;
            if (best is null || c.UtilityScore > best.Value.UtilityScore)
                best = c;
        }
        Assert.True(best.HasValue, "expected at least one pass candidate");
        return best!.Value;
    }
}
