using System;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Physics;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Targeted regression tests for <c>ai80-rs1</c>: closing the behind-the-ball Check 3 paralysis,
/// expiring-<c>ToRun</c> bisection over-powering, <c>ToRun</c> touchline/overrun guards,
/// <c>TakeOnDefender</c> pressure scaling, and <c>ShieldBall</c> commitment hold breaking.
/// </summary>
public sealed class PassingAndCarrierHotfixAi80Tests
{
    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 OpponentGoal = new(Pitch.HalfLength, 0f, 0f);
    private static readonly PassPlanner Planner = new(Pitch);
    private static readonly PassSuccessModel SuccessModel = new(Planner);

    private const int CarrierId = 7;
    private const int ReceiverId = 9;

    [Fact]
    public void IsLaneBlocked_ChaserDirectlyBehindShieldingCarrier_DoesNotVetoOpenForwardPass()
    {
        // A chaser standing 0.72 m (capsule contact) directly behind the carrier at 180 deg used to fail
        // Check 1 (sample 0 <= 1.22 m), Check 2 (projectionRaw >= -0.90 m), and Check 3 (point 0 clamped to
        // fromXZ <= 0.90 m), rejecting 100% of open forward passes in all 360 deg.
        Vector2 from = new(10f, 0f);
        Vector2 to = new(24f, 0f);
        PassPlan plan = Planner.PlanGroundPass(from, ReceiverId, to, Vector2.Zero, 8.0f);
        Assert.True(plan.Feasible);

        PerceivedEntity behindChaser = Opponent(17, TacticalRole.CentralMidfielder, new Vector2(from.X - 0.72f, 0f), Vector2.Zero);
        bool blocked = SuccessModel.IsLaneBlocked(
            from, plan.TargetXZ, plan.Power01, plan.FlightTimeSeconds, new[] { behindChaser }, TeamId.Home);

        Assert.False(blocked,
            "a defender 0.72 m directly behind the carrier must not veto an open forward ground pass");
    }

    [Fact]
    public void ToRun_ExpiringAdvertisement_ClampsToCrispFlightInsteadOfBlastingMaxPower()
    {
        // When a runner's advertisement is only 0.25 s from MeetTick on a 10 m pass, passing 0.25 s
        // straight into PlanGroundPassToRegion used to drive Power01 all the way to 1.00 (19.5 m/s).
        Vector2 ballXZ = new(0f, 0f);
        Vector2 meetXZ = new(10f, 0f);
        PerceivedEntity runner = Mate(ReceiverId, TacticalRole.Striker, new Vector2(8.5f, 0f), new Vector2(5.0f, 0f));

        var comm = new MatchCommunicationContext();
        int obsTick = 500;
        int publishedTick = obsTick - RunAdvertisementBoard.CommunicationDelayTicks;
        int meetTick = obsTick + 15; // 0.25 s left
        var path = new RunPath(
            RunKind.InBehind,
            new Vector2(4f, 0f),
            meetXZ,
            MeetRadiusMeters: 4f,
            publishedTick,
            meetTick,
            meetTick + 60,
            HoldUntilTick: publishedTick,
            new Vector2(4f, 0f),
            0.90f);
        comm.Runs.Publish(
            TeamId.Home,
            ReceiverId,
            new RunIntent(path, TacticalJob.DepthRun, publishedTick),
            publishedTick);

        FootballerObservation obs = OnBallObservation(ballXZ, new Vector2(-0.2f, 0f), obsTick, runner);
        var generator = new CandidateGenerator(Pitch, comm, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 40f);

        UtilityCandidate run = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 c.Key.TargetTag == CandidateGenerator.RunPassTag);

        float crispFloor = Planner.MinCrispPower01(10f);
        Assert.True(run.Command.KickPower01 <= crispFloor + 0.051f,
            $"expiring 10 m ToRun advert must stay near crispFloor ({crispFloor:F2}), not blast Power01={run.Command.KickPower01:F2}");
    }

    [Fact]
    public void TakeOnDefender_UnderClosePressure_YieldsToOpenOutletPass()
    {
        // With a presser 1.4 m away, TakeOnDefender must pay contact risk instead of bypassing Carry's
        // pressure deduction and walking into a tackle.
        Vector2 selfXZ = new(12f, 10f);
        Vector2 ballXZ = new(12.2f, 10f);
        PerceivedEntity presser = Opponent(17, TacticalRole.Winger, new Vector2(13.2f, 10.9f), Vector2.Zero);
        PerceivedEntity openMate = Mate(ReceiverId, TacticalRole.CentralMidfielder, new Vector2(20f, 4f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(ballXZ, selfXZ, tick: 500, openMate, presser);
        var generator = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 40f);

        UtilityCandidate? dribble = null;
        UtilityCandidate? bestPass = null;
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            UtilityCandidate c = generator.Candidates[i];
            if (c.Key.Kind == CandidateKind.Dribble) dribble = c;
            if (c.Key.Kind == CandidateKind.Pass && (bestPass is null || c.UtilityScore > bestPass.Value.UtilityScore))
                bestPass = c;
        }

        Assert.True(bestPass.HasValue, "expected an open outlet pass");
        if (dribble.HasValue)
        {
            Assert.True(bestPass.Value.UtilityScore > dribble.Value.UtilityScore,
                $"under 1.4 m pressure, open pass ({bestPass.Value.UtilityScore:F2}) must beat TakeOnDefender ({dribble.Value.UtilityScore:F2})");
        }
    }

    [Fact]
    public void ShieldCommitment_BreaksImmediately_WhenPassOpensUnderImminentContact()
    {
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
        Vector2 selfXZ = new(10f, 0f);
        Vector2 ballXZ = new(10.2f, 0f);
        PerceivedEntity behindPresser = Opponent(17, TacticalRole.CentralMidfielder, new Vector2(9.3f, 0f), Vector2.Zero);

        // Tick 100: no teammate available -> carrier commits to ShieldBall under close pressure.
        _ = controller.Decide(OnBallObservation(ballXZ, selfXZ, tick: 100, behindPresser), SimConstants.FixedDeltaTime);
        Assert.Equal(CandidateKind.Shield, controller.LastSelected.Key.Kind);

        // Tick 101: open forward teammate appears -> Shield commitment must break immediately to Pass.
        PerceivedEntity openForward = Mate(ReceiverId, TacticalRole.Striker, new Vector2(22f, 0f), Vector2.Zero);
        _ = controller.Decide(OnBallObservation(ballXZ, selfXZ, tick: 101, behindPresser, openForward), SimConstants.FixedDeltaTime);
        Assert.Equal(CandidateKind.Pass, controller.LastSelected.Key.Kind);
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
        int tick,
        params PerceivedEntity[] visible) =>
        new()
        {
            SelfId = CarrierId,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Winger,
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
}
