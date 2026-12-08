using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Physics;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Targeted regression tests for <c>ai81-rs1</c> (<c>docs/AI_AERIAL_AND_SPACE_PASSING_AI81.md</c>):
/// long crossfield lofted switches with scoring parity, <see cref="KickIntentType.LobbedThroughPass"/>
/// over compact defensive lines, multi-geometry non-<c>OneTwo</c> <c>ToSpace</c> probing,
/// non-<c>OneTwo</c> advertised <c>ToRun</c> paced overrun rescue, pressure-sensitive airborne control,
/// and unadvertised in-box cross fallback.
/// </summary>
public sealed class AerialAndSpacePassingAi81Tests
{
    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 OpponentGoal = new(Pitch.HalfLength, 0f, 0f);
    private static readonly PassPlanner Planner = new(Pitch);
    private static readonly PassSuccessModel SuccessModel = new(Planner);

    private const int CarrierId = 7;
    private const int ReceiverId = 11;
    private const int SafeMateId = 6;

    [Fact]
    public void LoftedSwitch_WideOpenFarWingerBeyondGroundRange_BeatsSafeBackwardRecycle()
    {
        // Carrier on right flank (5, 20), safe backward CM at (-5, 16), far-side LW wide open 38 m across at (14, -18).
        // Ground range caps at 32 m; ai81 admits 32–46 m switch targets for aerial delivery with SwitchRecognition parity.
        Vector2 selfXZ = new(5f, 20f);
        Vector2 ballXZ = new(5.3f, 20f);
        PerceivedEntity farWinger = Mate(ReceiverId, TacticalRole.Winger, new Vector2(14f, -18f), Vector2.Zero);
        PerceivedEntity safeBack = Mate(SafeMateId, TacticalRole.DefensiveMidfielder, new Vector2(-5f, 16f), Vector2.Zero);
        PerceivedEntity presser = Opponent(17, TacticalRole.FullBack, new Vector2(8.5f, 20.5f), Vector2.Zero);
        PerceivedEntity centralMid = Opponent(18, TacticalRole.CentralMidfielder, new Vector2(9f, 4f), Vector2.Zero);
        PerceivedEntity farCb = Opponent(19, TacticalRole.CenterBack, new Vector2(22f, 2f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(
            ballXZ, selfXZ, tick: 500,
            new RestDefence(4, 1.2f, 0.20f, 0.20f, 0.10f, 0.78f),
            farWinger, safeBack, presser, centralMid, farCb);

        var ai = new AiRuntimeConfig
        {
            EnableCombinations = false,
            EnableShallowSearch = false,
            EnableSwitchRecognition = true
        };
        var generator = new CandidateGenerator(Pitch, communication: null, ai) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 35f);

        UtilityCandidate loftedSwitch = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 c.Command.KickType == KickIntentType.LoftedPass);

        UtilityCandidate safePass = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == SafeMateId &&
                 c.Command.KickType == KickIntentType.GroundPass);

        Assert.True(generator.SwitchPreferencesApplied > 0,
            "aerial switch must receive SwitchRecognition preference");
        Assert.True(loftedSwitch.UtilityScore > safePass.UtilityScore,
            $"open 38 m lofted switch ({loftedSwitch.UtilityScore:F2}) must beat safe backward pass ({safePass.UtilityScore:F2})");
    }

    [Fact]
    public void LobbedThroughPass_CompactLineBlocksGroundLane_LobsOverTopIntoSpace()
    {
        // Carrier at (0, 0), onside striker at (18, 0) running forward against a high line at x = 22.
        // CB stands at (10, 0) screening the ground pass lane while grass behind the line (x = 28..32) is empty.
        Vector2 selfXZ = new(0f, 0f);
        Vector2 ballXZ = new(0.4f, 0f);
        PerceivedEntity striker = Mate(ReceiverId, TacticalRole.Striker, new Vector2(18f, 0f), new Vector2(5.5f, 0f));
        PerceivedEntity screenCb = Opponent(15, TacticalRole.CenterBack, new Vector2(10f, 0.1f), Vector2.Zero);
        PerceivedEntity lineCb = Opponent(16, TacticalRole.CenterBack, new Vector2(22f, 15f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(ballXZ, selfXZ, tick: 500, striker, screenCb, lineCb);
        var generator = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 22f);

        UtilityCandidate lob = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 c.Command.KickType == KickIntentType.LobbedThroughPass);

        Assert.Equal(CandidateGenerator.LobbedSpacePassTag, lob.Key.TargetTag);
        Assert.True(lob.TargetXZ.HasValue);
        Assert.True(lob.TargetXZ!.Value.X > 22f,
            $"lobbed through-ball must land behind the high line (x=22), got x={lob.TargetXZ.Value.X:F1}");
        Assert.True(lob.UtilityScore > 0.60f,
            $"open lobbed through-ball behind the line must score strongly, got {lob.UtilityScore:F2}");
    }

    [Fact]
    public void ToSpace_DiagonalChannelBehindDefender_GeneratedWithoutOneTwo()
    {
        // Carrier at (8, 8), winger at (22, 14) cutting diagonally inward while a full-back at (29, 15.5)
        // guards the straight touchline channel (blocking straight +8/+14 probes), leaving the diagonal
        // inward channel (32, 9.5) open and won cleanly in the footrace.
        Vector2 selfXZ = new(8f, 8f);
        Vector2 ballXZ = new(8.4f, 8f);
        PerceivedEntity winger = Mate(ReceiverId, TacticalRole.Winger, new Vector2(22f, 14f), new Vector2(6.5f, -3.0f));
        PerceivedEntity straightFb = Opponent(14, TacticalRole.FullBack, new Vector2(29f, 16.5f), new Vector2(2.0f, 3.0f));
        PerceivedEntity farCb = Opponent(15, TacticalRole.CenterBack, new Vector2(36f, -12f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(ballXZ, selfXZ, tick: 500, winger, straightFb, farCb);
        var generator = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 34f);

        UtilityCandidate space = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 c.Key.TargetTag == CandidateGenerator.SpacePassTag);

        Assert.Equal(KickIntentType.ThroughPass, space.Command.KickType);
        Assert.True(space.TargetXZ.HasValue);
        Assert.True(space.TargetXZ!.Value.X > 25f,
            $"diagonal ToSpace must penetrate ahead of winger (x=20), got x={space.TargetXZ.Value.X:F1}");
    }

    [Fact]
    public void AdvertisedInBehindRun_CrispOverrunRescuedByPacedWeightWithoutOneTwo()
    {
        // Carrier at (0, 0), runner at (4, 14) with an advertised InBehind run to (16, 14) at meet = 1.60 s (~96 ticks).
        // Distance = 21.26 m, crispFloor = 0.95 (flight 1.48 s), receiver takes ~2.05 s to reach (16, 14).
        // At 2.05 s + 0.12 s reaction, crisp 0.95 ball rolls > 6 m past MeetXZ and would be rejected by ai80's
        // RejectionRolledPastPromise unless Batch 4.1 rescues it with 6.0 m/s paced weight.
        Vector2 ballXZ = new(0f, 0f);
        Vector2 meetXZ = new(12f, 12f);
        PerceivedEntity runner = Mate(ReceiverId, TacticalRole.Winger, new Vector2(0f, 12f), Vector2.Zero);

        var comm = new MatchCommunicationContext();
        int obsTick = 500;
        int publishedTick = obsTick - RunAdvertisementBoard.CommunicationDelayTicks;
        int meetTick = obsTick + 96; // 1.60 s (within crisp tolerance so ChoosePromisedRunPower picks crispFloor)
        var path = new RunPath(
            RunKind.InBehind,
            new Vector2(0f, 12f),
            meetXZ,
            MeetRadiusMeters: 5f,
            publishedTick,
            meetTick,
            meetTick + 60,
            HoldUntilTick: publishedTick,
            new Vector2(0f, 12f),
            0.90f);
        comm.Runs.Publish(
            TeamId.Home, ReceiverId, new RunIntent(path, TacticalJob.DepthRun, publishedTick), publishedTick);

        FootballerObservation obs = OnBallObservation(ballXZ, new Vector2(-0.2f, 0f), obsTick, runner);
        var generator = new CandidateGenerator(Pitch, comm, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 40f);

        UtilityCandidate run = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 c.Key.TargetTag == CandidateGenerator.RunPassTag);

        float dist = Vector2.Distance(ballXZ, meetXZ);
        float crispFloor = Planner.MinCrispPower01(dist);
        Assert.Equal(KickIntentType.ThroughPass, run.Command.KickType);
        Assert.True(run.Command.KickPower01 < crispFloor,
            $"non-OneTwo ToRun overrun must pace below crispFloor ({crispFloor:F2}), got {run.Command.KickPower01:F2}");
    }

    [Fact]
    public void AirborneControl_UncontestedVsContested_PreservesGroundPreferenceWhenOpen()
    {
        Vector2 selfXZ = Vector2.Zero;
        Vector2 ballXZ = Vector2.Zero;
        PerceivedEntity receiver = Mate(ReceiverId, TacticalRole.Winger, new Vector2(24f, 0f), Vector2.Zero);

        FootballerObservation openObs = OnBallObservation(ballXZ, selfXZ, tick: 500, receiver);
        LoftedPassTerms openLoft = SuccessModel.EstimateRaised(
            openObs, receiver, new Vector2(24f, 0f), RaisedPassProfile.Lofted, laneClearance01: 1f);
        PassPlan openGround = Planner.PlanGroundPass(ballXZ, ReceiverId, new Vector2(24f, 0f), Vector2.Zero, 8f);
        PassSuccessTerms groundTerms = SuccessModel.Estimate(openObs, receiver, openGround, laneClearance01: 1f);

        PerceivedEntity marker = Opponent(15, TacticalRole.CenterBack, new Vector2(24f, 1.5f), Vector2.Zero);
        FootballerObservation contestedObs = OnBallObservation(ballXZ, selfXZ, tick: 500, receiver, marker);
        LoftedPassTerms contestedLoft = SuccessModel.EstimateRaised(
            contestedObs, receiver, new Vector2(24f, 0f), RaisedPassProfile.Lofted, laneClearance01: 1f);

        Assert.True(openLoft.Feasible && contestedLoft.Feasible);
        Assert.True(openLoft.CompletionProbability01 >= 0.72f,
            $"uncontested lofted pass must price reliably (>= 0.72), got {openLoft.CompletionProbability01:F3}");
        Assert.True(openLoft.CompletionProbability01 < groundTerms.CompletionProbability01,
            $"open ground pass ({groundTerms.CompletionProbability01:F3}) must still beat open loft ({openLoft.CompletionProbability01:F3})");
        Assert.True(contestedLoft.CompletionProbability01 <= 0.55f,
            $"contested aerial duel must stay conservative (<= 0.55), got {contestedLoft.CompletionProbability01:F3}");
    }

    [Fact]
    public void CrossCandidate_OnsideStrikerInBoxWithoutLateBoxAdvert_GeneratesViableCross()
    {
        // Wide carrier in final third (36, 22) with a live communication context (no box advert published),
        // and an onside striker already inside the box at (40, -4).
        Vector2 selfXZ = new(36f, 22f);
        Vector2 ballXZ = new(36.3f, 22f);
        PerceivedEntity striker = Mate(ReceiverId, TacticalRole.Striker, new Vector2(40f, -4f), Vector2.Zero);
        PerceivedEntity keeper = Opponent(25, TacticalRole.Goalkeeper, new Vector2(50f, 0f), Vector2.Zero);
        PerceivedEntity cb = Opponent(26, TacticalRole.CenterBack, new Vector2(44f, 5f), Vector2.Zero);

        var comm = new MatchCommunicationContext();
        FootballerObservation obs = OnBallObservation(ballXZ, selfXZ, tick: 500, striker, keeper, cb);
        var generator = new CandidateGenerator(Pitch, comm, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 44f);

        UtilityCandidate cross = Assert.Single(
            generator.Candidates,
            c => c.Command.KickType == KickIntentType.Cross && c.Key.TargetPlayerId == ReceiverId);

        Assert.True(cross.UtilityScore > 0.5f,
            $"viable cross to open striker in box must score positively, got {cross.UtilityScore:F2}");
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
        OnBallObservation(ballXZ, selfXZ, tick, default, visible);

    private static FootballerObservation OnBallObservation(
        Vector2 ballXZ,
        Vector2 selfXZ,
        int tick,
        RestDefence teamSecurity,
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
            MatchTimeSeconds = 20f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = tick,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.Winger),
            SelfAttributes = new PlayerAttributes(),
            TeamSecurity = teamSecurity
        };
}
