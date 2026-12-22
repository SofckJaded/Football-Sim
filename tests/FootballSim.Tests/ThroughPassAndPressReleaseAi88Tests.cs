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
/// Targeted deterministic regression tests for <c>ai88-rs1</c>
/// (<c>docs/THROUGH_PASS_AND_PRESS_RELEASE_PLAN.md</c>):
/// lane-aware space probing, inward half-space channel probing, diagonal splitting fallback,
/// double-press <c>ShieldBall</c> rebalancing under <see cref="TeamCallKind.ManOn"/>, and
/// <see cref="KickIntentType.LobbedThroughPass"/> preservation when all ground space probes are blocked.
/// </summary>
public sealed class ThroughPassAndPressReleaseAi88Tests
{
    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 OpponentGoal = new(Pitch.HalfLength, 0f, 0f);

    private const int CarrierId = 7;
    private const int ReceiverId = 11;

    [Fact]
    public void ToSpace_WideWingerWithTouchlineFullback_ProbesInwardHalfSpaceAndBeatsToFeet()
    {
        // Carrier in right half-space at (4, 14), wide winger at (18, 22) cutting diagonally inward while the
        // opposing full-back at (21.5, 24.5) presses the touchline channel (winning the straight +8/+14 touchline
        // probes and pressuring ToFeet), and CB holds the defensive line at x = 28 on the far side.
        // Open inward half-space pocket behind the line at ~(30, 13.5) should be probed and beat ToFeet.
        Vector2 selfXZ = new(4f, 14f);
        Vector2 ballXZ = new(4.3f, 14f);
        PerceivedEntity winger = Mate(ReceiverId, TacticalRole.Winger, new Vector2(18f, 22f), new Vector2(5.0f, -2.5f));
        PerceivedEntity touchlineFb = Opponent(14, TacticalRole.FullBack, new Vector2(21.5f, 24.5f), new Vector2(0f, 2.0f));
        PerceivedEntity lineCb = Opponent(15, TacticalRole.CenterBack, new Vector2(28f, -10f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(ballXZ, selfXZ, tick: 500, winger, touchlineFb, lineCb);
        var generator = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 28f);

        UtilityCandidate toSpace = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 string.Equals(c.Key.TargetTag, CandidateGenerator.SpacePassTag, StringComparison.Ordinal));

        UtilityCandidate? toFeet = null;
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            UtilityCandidate c = generator.Candidates[i];
            if (c.Key.Kind == CandidateKind.Pass &&
                c.Key.TargetPlayerId == ReceiverId &&
                string.Equals(c.Key.TargetTag, "ToFeet", StringComparison.Ordinal))
            {
                toFeet = c;
                break;
            }
        }

        Assert.True(toSpace.TargetXZ.HasValue);
        Vector3 target = toSpace.TargetXZ!.Value;
        Assert.True(MathF.Abs(target.Z) < MathF.Abs(winger.EstimatedPosition.Z) - 3.0f,
            $"ToSpace must probe inward half-space (target z={target.Z:F1}, winger z={winger.EstimatedPosition.Z:F1})");
        Assert.True(MathF.Abs(target.Z) <= Pitch.HalfWidth - CandidateGenerator.SpaceProbePitchMarginMeters + 0.01f,
            $"ToSpace target must stay inside pitch margin, got z={target.Z:F1}");
        if (toFeet is not null)
        {
            Assert.True(toSpace.UtilityScore > toFeet.Value.UtilityScore,
                $"inward half-space ToSpace ({toSpace.UtilityScore:F2}) must outscore ToFeet ({toFeet.Value.UtilityScore:F2})");
        }
    }

    [Fact]
    public void ToSpace_StraightProbeBlocked_FallsBackToOpenDiagonalSplittingChannel()
    {
        // Carrier at (0, 12), CAM at (10, 4). A midfielder stands directly on the straight +14 m
        // probe corridor at (10, 8.2), blocking the straight probe lane while leaving the diagonal
        // splitting corridor ahead of the CAM (z ~ -0.5 to -3.5) wide open.
        Vector2 selfXZ = new(0f, 12f);
        Vector2 ballXZ = new(0.3f, 12f);
        PerceivedEntity cam = Mate(ReceiverId, TacticalRole.CentralMidfielder, new Vector2(10f, 4f), new Vector2(3.0f, -1.0f));
        PerceivedEntity blocker = Opponent(16, TacticalRole.CentralMidfielder, new Vector2(11.5f, 8.2f), Vector2.Zero);
        PerceivedEntity deepCb = Opponent(15, TacticalRole.CenterBack, new Vector2(32f, 12f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(ballXZ, selfXZ, tick: 500, cam, blocker, deepCb);
        var generator = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 32f);

        UtilityCandidate toSpace = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 string.Equals(c.Key.TargetTag, CandidateGenerator.SpacePassTag, StringComparison.Ordinal));

        Assert.True(toSpace.TargetXZ.HasValue);
        Vector3 target = toSpace.TargetXZ!.Value;
        Assert.True(target.X > cam.EstimatedPosition.X + 4.0f,
            $"ToSpace must advance ahead of CAM, got x={target.X:F1}");
        Assert.True(target.Z < cam.EstimatedPosition.Z - 2.0f,
            $"blocked straight probe must fall back to open diagonal splitting channel (target z={target.Z:F1}, cam z={cam.EstimatedPosition.Z:F1})");
    }

    [Fact]
    public void ShieldBall_UnderDoublePressWithManOn_YieldsToOpenReleaseThroughPass()
    {
        // Double-pressed carrier near the touchline at (2, 18) with ManOn call:
        // one defender at 1.2 m behind and a second presser closing from ahead-wide at 2.8 m,
        // leaving the diagonal splitting corridor inward to CAM at (12, 8) open.
        Vector2 selfXZ = new(2f, 18f);
        Vector2 ballXZ = new(2.3f, 18f);
        PerceivedEntity cam = Mate(ReceiverId, TacticalRole.CentralMidfielder, new Vector2(12f, 8f), new Vector2(4.0f, -0.5f));
        PerceivedEntity rearPresser = Opponent(14, TacticalRole.FullBack, new Vector2(0.8f, 18.0f), new Vector2(3.0f, 0f));
        PerceivedEntity secondPresser = Opponent(16, TacticalRole.CentralMidfielder, new Vector2(4.4f, 19.6f), new Vector2(-3.0f, -1.5f));
        PerceivedEntity deepCb = Opponent(15, TacticalRole.CenterBack, new Vector2(34f, 14f), Vector2.Zero);

        TeamCallContext manOn = new(TeamCallKind.ManOn, CallerId: ReceiverId, NamedPlayerId: 0, LineDirective: TeamCallKind.None);

        // 1) Double press + ManOn: CarrierUnderDoublePress == true, open ToSpace beats ShieldBall.
        FootballerObservation doublePressObs = OnBallObservation(
            ballXZ, selfXZ, tick: 500, calls: manOn, cam, rearPresser, secondPresser, deepCb);
        var doubleGen = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.6f };
        doubleGen.GenerateOnBallCandidates(doublePressObs, OpponentGoal, offsideLineProjX: 32f);

        Assert.True(doubleGen.CarrierUnderDoublePress,
            "second presser within 3.6 m must trigger CarrierUnderDoublePress");

        UtilityCandidate shieldDouble = Assert.Single(
            doubleGen.Candidates,
            c => c.Key.Kind == CandidateKind.Shield);
        UtilityCandidate releasePass = Assert.Single(
            doubleGen.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 string.Equals(c.Key.TargetTag, CandidateGenerator.SpacePassTag, StringComparison.Ordinal));

        Assert.Equal(0.40f * ActionValueScale.CallShieldBonus, shieldDouble.Terms.Preference, precision: 4);
        Assert.True(releasePass.UtilityScore > shieldDouble.UtilityScore,
            $"under double press + ManOn, open through-ball ({releasePass.UtilityScore:F2}) must beat ShieldBall ({shieldDouble.UtilityScore:F2})");

        // 2) Single defender + ManOn: CarrierUnderDoublePress == false, full CallShieldBonus preserved.
        FootballerObservation singlePressObs = OnBallObservation(
            ballXZ, selfXZ, tick: 500, calls: manOn, cam, rearPresser, deepCb);
        var singleGen = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.6f };
        singleGen.GenerateOnBallCandidates(singlePressObs, OpponentGoal, offsideLineProjX: 32f);

        Assert.False(singleGen.CarrierUnderDoublePress,
            "single defender must not trigger CarrierUnderDoublePress");
        UtilityCandidate shieldSingle = Assert.Single(
            singleGen.Candidates,
            c => c.Key.Kind == CandidateKind.Shield);
        Assert.Equal(ActionValueScale.CallShieldBonus, shieldSingle.Terms.Preference, precision: 4);
    }

    [Fact]
    public void ToSpace_AllProbesBlocked_PreservesLobToSpaceFallback()
    {
        // Carrier at (0, 0), striker at (18, 0) running forward against a compact high line at x = 22.
        // A screen of midfielders at x = 9 across z = -3.5, 0, +3.5 blocks every ground space probe lane
        // (straight, diagonal, split), while grass behind the line (x = 28..32) is open for LobToSpace.
        Vector2 selfXZ = new(0f, 0f);
        Vector2 ballXZ = new(0.4f, 0f);
        PerceivedEntity striker = Mate(ReceiverId, TacticalRole.Striker, new Vector2(18f, 0f), new Vector2(5.5f, 0f));
        PerceivedEntity screenCenter = Opponent(15, TacticalRole.CentralMidfielder, new Vector2(9f, 0.0f), Vector2.Zero);
        PerceivedEntity screenRight = Opponent(16, TacticalRole.CentralMidfielder, new Vector2(9f, 3.2f), Vector2.Zero);
        PerceivedEntity screenLeft = Opponent(17, TacticalRole.CentralMidfielder, new Vector2(9f, -3.2f), Vector2.Zero);
        PerceivedEntity lineCb = Opponent(18, TacticalRole.CenterBack, new Vector2(22f, 16f), Vector2.Zero);

        FootballerObservation obs = OnBallObservation(
            ballXZ, selfXZ, tick: 500, striker, screenCenter, screenRight, screenLeft, lineCb);
        var generator = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 22f);

        Assert.DoesNotContain(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 string.Equals(c.Key.TargetTag, CandidateGenerator.SpacePassTag, StringComparison.Ordinal));

        UtilityCandidate lob = Assert.Single(
            generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == ReceiverId &&
                 c.Command.KickType == KickIntentType.LobbedThroughPass);

        Assert.Equal(CandidateGenerator.LobbedSpacePassTag, lob.Key.TargetTag);
        Assert.True(lob.TargetXZ.HasValue && lob.TargetXZ.Value.X > 22f,
            $"LobToSpace fallback must still target space behind the line (x=22), got x={lob.TargetXZ?.X:F1}");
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
        OnBallObservation(ballXZ, selfXZ, tick, calls: default, visible);

    private static FootballerObservation OnBallObservation(
        Vector2 ballXZ,
        Vector2 selfXZ,
        int tick,
        TeamCallContext calls,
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
            Calls = calls,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.Winger),
            SelfAttributes = new PlayerAttributes()
        };
}
