using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Regressions for ai93 open-space carrying and breakaway decision-making:
/// <list type="bullet">
/// <item>A carrier with an open forward runway outside <see cref="ActionValueScale.ShotRangeMeters"/> drives
/// into space instead of laying off laterally to the wing (reproducing the 16:48 striker breakaway from seed
/// <c>15186155941011464406</c>).</item>
/// <item>Open-runway drive preference lives in <see cref="ValueTerms.Preference"/> and fades out smoothly as
/// <see cref="ActionValueScale.CarryAdvanceValue"/> ramps in, keeping AIB-07b gain accounting intact.</item>
/// <item><see cref="SwitchRecognition"/> does not fire on a trailing chaser while the forward corridor is open.</item>
/// <item><see cref="TeamCallKind.ManOn"/> does not award <see cref="ActionValueScale.CallBouncePassBonus"/> to
/// long (&gt; 14 m) lateral passes.</item>
/// </list>
/// </summary>
public sealed class Ai93OpenSpaceCarryTests
{
    private static readonly PitchDimensions Pitch = new();

    [Fact]
    public void StrikerBreakawaySnapshot_DrivesTowardGoal_InsteadOfPassingWideToWing()
    {
        // Exact player snapshot at 16:48 (t=5933) from VAL vs MBR seed 15186155941011464406:
        // Away #20 ST at (-10.5, 4.8) attacking -X with an open central lane between retreating CBs #4 and #5,
        // Home #7 trailing 3.8 m behind at (-8.6, 8.1), ManOn active, and 1.55 s on the ball.
        var visible = new List<PerceivedEntity>
        {
            new(1,  TeamId.Home, TacticalRole.Goalkeeper,          new(-48.3f, 0f,   0.6f), new( 0.0f, 0f, -0.2f), 1f),
            new(2,  TeamId.Home, TacticalRole.FullBack,            new(-14.7f, 0f,  18.4f), new(-7.3f, 0f, -3.0f), 1f),
            new(3,  TeamId.Home, TacticalRole.FullBack,            new(-20.9f, 0f, -10.2f), new(-6.8f, 0f, -0.3f), 1f),
            new(4,  TeamId.Home, TacticalRole.CenterBack,          new(-20.1f, 0f,   6.9f), new(-6.5f, 0f, -0.2f), 1f),
            new(5,  TeamId.Home, TacticalRole.CenterBack,          new(-18.3f, 0f,  -3.2f), new(-4.1f, 0f, -2.3f), 1f),
            new(6,  TeamId.Home, TacticalRole.DefensiveMidfielder, new( -6.0f, 0f,  17.8f), new(-3.2f, 0f,  2.1f), 1f),
            new(7,  TeamId.Home, TacticalRole.Winger,              new( -8.6f, 0f,   8.1f), new(-5.4f, 0f, -6.9f), 1f),
            new(8,  TeamId.Home, TacticalRole.CentralMidfielder,   new( -9.8f, 0f,  12.0f), new(-7.7f, 0f, -3.0f), 1f),
            new(9,  TeamId.Home, TacticalRole.Striker,             new(  0.9f, 0f,   3.3f), new(-2.9f, 0f, -2.0f), 1f),
            new(10, TeamId.Home, TacticalRole.CentralMidfielder,   new(  2.1f, 0f,  -0.9f), new(-1.8f, 0f, -0.3f), 1f),
            new(11, TeamId.Home, TacticalRole.Winger,              new( -0.8f, 0f,  -2.9f), new( 1.8f, 0f, -4.5f), 1f),
            new(13, TeamId.Away, TacticalRole.FullBack,            new(  4.6f, 0f, -19.5f), new(-2.2f, 0f, -0.2f), 1f),
            new(14, TeamId.Away, TacticalRole.FullBack,            new( -1.9f, 0f,  20.6f), new( 6.6f, 0f,  2.1f), 1f),
            new(15, TeamId.Away, TacticalRole.CenterBack,          new(  7.7f, 0f,  -7.2f), new(-4.5f, 0f,  0.5f), 1f),
            new(16, TeamId.Away, TacticalRole.CenterBack,          new(  6.3f, 0f,   6.4f), new(-4.5f, 0f, -1.1f), 1f),
            new(17, TeamId.Away, TacticalRole.DefensiveMidfielder, new(  4.5f, 0f,   0.3f), new(-0.3f, 0f, -0.5f), 1f),
            new(18, TeamId.Away, TacticalRole.Winger,              new(  8.7f, 0f, -25.4f), new(-0.8f, 0f,  0.0f), 1f),
            new(19, TeamId.Away, TacticalRole.CentralMidfielder,   new( -3.4f, 0f,  -8.0f), new(-6.2f, 0f, -3.6f), 1f),
            new(21, TeamId.Away, TacticalRole.CentralMidfielder,   new(  3.0f, 0f,  13.5f), new(-8.5f, 0f, -1.0f), 1f),
            new(22, TeamId.Away, TacticalRole.Winger,              new( -7.7f, 0f,  20.1f), new(-6.4f, 0f,  4.1f), 1f),
        };

        FootballerObservation obs = MakeObservation(
            selfId: 20,
            selfTeam: TeamId.Away,
            role: TacticalRole.Striker,
            selfPos: new Vector3(-10.5f, 0f, 4.8f),
            selfVel: new Vector3(-6.9f, 0f, -4.8f),
            ballPos: new Vector3(-11.0f, 0.11f, 4.2f),
            attackDirX: -1f,
            visible: visible,
            calls: new TeamCallContext(TeamCallKind.ManOn, 19, 0, TeamCallKind.None),
            profile: TeamTacticalProfile.HighPressGegenpress);

        var generator = new CandidateGenerator(Pitch) { TimeOnBall = 1.55f };
        generator.GenerateOnBallCandidates(obs, new Vector3(-Pitch.HalfLength, 0f, 0f), offsideLineProjX: 20.1f);

        Assert.False(generator.LastSwitchOpportunity.IsRecognized,
            "Trailing winger behind an open central breakaway must not trigger a wide switch recognition.");

        UtilityCandidate best = generator.Candidates.OrderByDescending(c => c.UtilityScore).First();
        UtilityCandidate carry = Assert.Single(generator.Candidates, c => c.Key.Kind == CandidateKind.Carry);
        UtilityCandidate bestPass = generator.Candidates
            .Where(c => c.Key.Kind == CandidateKind.Pass)
            .OrderByDescending(c => c.UtilityScore)
            .First();

        Assert.Equal(CandidateKind.Carry, best.Key.Kind);
        Assert.True(carry.Command.Sprint, "Breakaway striker with open central grass must sprint.");
        Assert.True(carry.Command.DesiredMoveDirectionXZ.X < -0.75f,
            $"Breakaway carry must drive toward goal (-X), got ({carry.Command.DesiredMoveDirectionXZ.X:F2}, {carry.Command.DesiredMoveDirectionXZ.Y:F2})");
        Assert.True(carry.UtilityScore > bestPass.UtilityScore + 0.20f,
            $"Open breakaway carry ({carry.UtilityScore:F3}) must clearly beat lateral wing pass {bestPass.Identity} ({bestPass.UtilityScore:F3}).");
    }

    [Fact]
    public void OpenForwardRunwayOutsideShotRange_LiftsCarryAboveLateralPass_WithoutAlteringGain()
    {
        var openVisible = new List<PerceivedEntity>
        {
            new(11, TeamId.Home, TacticalRole.Winger, new(14f, 0f, 18f), Vector3.Zero, 1f),
            new(21, TeamId.Away, TacticalRole.Goalkeeper, new(50f, 0f, 0f), Vector3.Zero, 1f),
        };
        var blockedVisible = new List<PerceivedEntity>
        {
            new(11, TeamId.Home, TacticalRole.Winger, new(14f, 0f, 18f), Vector3.Zero, 1f),
            new(21, TeamId.Away, TacticalRole.Goalkeeper, new(50f, 0f, 0f), Vector3.Zero, 1f),
            new(22, TeamId.Away, TacticalRole.CenterBack, new(18.5f, 0f, 0f), Vector3.Zero, 1f),
            new(23, TeamId.Away, TacticalRole.CenterBack, new(18.5f, 0f, 3.0f), Vector3.Zero, 1f),
            new(24, TeamId.Away, TacticalRole.CenterBack, new(18.5f, 0f, -3.0f), Vector3.Zero, 1f),
        };

        FootballerObservation openObs = MakeObservation(
            selfId: 9, selfTeam: TeamId.Home, role: TacticalRole.Striker,
            selfPos: new Vector3(12f, 0f, 0f), selfVel: new Vector3(5f, 0f, 0f),
            ballPos: new Vector3(12.4f, 0.11f, 0f), attackDirX: 1f,
            visible: openVisible, calls: default, profile: TeamTacticalProfile.PossessionControl);
        FootballerObservation blockedObs = MakeObservation(
            selfId: 9, selfTeam: TeamId.Home, role: TacticalRole.Striker,
            selfPos: new Vector3(12f, 0f, 0f), selfVel: new Vector3(5f, 0f, 0f),
            ballPos: new Vector3(12.4f, 0.11f, 0f), attackDirX: 1f,
            visible: blockedVisible, calls: default, profile: TeamTacticalProfile.PossessionControl);

        var openGen = new CandidateGenerator(Pitch) { TimeOnBall = 1.4f };
        var blockedGen = new CandidateGenerator(Pitch) { TimeOnBall = 1.4f };
        openGen.GenerateOnBallCandidates(openObs, new Vector3(Pitch.HalfLength, 0f, 0f), offsideLineProjX: 35f);
        blockedGen.GenerateOnBallCandidates(blockedObs, new Vector3(Pitch.HalfLength, 0f, 0f), offsideLineProjX: 35f);

        UtilityCandidate openCarry = Assert.Single(openGen.Candidates, c => c.Key.Kind == CandidateKind.Carry);
        UtilityCandidate blockedCarry = Assert.Single(blockedGen.Candidates, c => c.Key.Kind == CandidateKind.Carry);
        UtilityCandidate lateralPass = openGen.Candidates
            .Where(c => c.Key.Kind == CandidateKind.Pass)
            .OrderByDescending(c => c.UtilityScore)
            .First();

        Assert.Equal(ActionValueScale.CarryBaseValue + ActionValueScale.CarrySpaceBonus, openCarry.Terms.Gain, 3);
        Assert.True(openCarry.Terms.Preference > blockedCarry.Terms.Preference + 0.20f,
            $"Open forward runway must lift carry preference (open={openCarry.Terms.Preference:F3} vs blocked={blockedCarry.Terms.Preference:F3}).");
        Assert.True(openCarry.UtilityScore > lateralPass.UtilityScore,
            $"Open-runway carry ({openCarry.UtilityScore:F3}) must beat lateral wing pass ({lateralPass.UtilityScore:F3}).");
    }

    [Fact]
    public void SwitchRecognition_SuppressesTrailingChaserOnOpenRunway_ButFiresWhenBlockedAhead()
    {
        PerceivedEntity farMate = new(19, TeamId.Away, TacticalRole.Winger, new(-10f, 0f, -18f), Vector3.Zero, 1f);
        PerceivedEntity trailingOpp = new(7, TeamId.Home, TacticalRole.Winger, new(-7.0f, 0f, 6.0f), Vector3.Zero, 1f);
        PerceivedEntity frontOpp = new(4, TeamId.Home, TacticalRole.CenterBack, new(-13.5f, 0f, 4.8f), Vector3.Zero, 1f);

        FootballerObservation trailingObs = MakeObservation(
            selfId: 20, selfTeam: TeamId.Away, role: TacticalRole.Striker,
            selfPos: new Vector3(-10.5f, 0f, 4.8f), selfVel: new Vector3(-6f, 0f, 0f),
            ballPos: new Vector3(-10.9f, 0.11f, 4.8f), attackDirX: -1f,
            visible: new List<PerceivedEntity> { farMate, trailingOpp },
            calls: default, profile: TeamTacticalProfile.PossessionControl);
        FootballerObservation frontBlockedObs = MakeObservation(
            selfId: 20, selfTeam: TeamId.Away, role: TacticalRole.Striker,
            selfPos: new Vector3(-10.5f, 0f, 4.8f), selfVel: new Vector3(-6f, 0f, 0f),
            ballPos: new Vector3(-10.9f, 0.11f, 4.8f), attackDirX: -1f,
            visible: new List<PerceivedEntity> { farMate, frontOpp },
            calls: default, profile: TeamTacticalProfile.PossessionControl);

        SwitchOpportunity trailingSwitch = SwitchRecognition.Evaluate(
            trailingObs, farMate, new Vector2(-10f, -18f), completionProbability01: 0.85f, Pitch.HalfLength);
        SwitchOpportunity frontSwitch = SwitchRecognition.Evaluate(
            frontBlockedObs, farMate, new Vector2(-10f, -18f), completionProbability01: 0.85f, Pitch.HalfLength);

        Assert.False(trailingSwitch.IsRecognized,
            "A trailing chaser behind an open forward runway must not trigger SwitchRecognition.");
        Assert.True(frontSwitch.IsRecognized,
            "An opponent 3 m directly ahead of the carrier must still trigger SwitchRecognition.");
    }

    [Fact]
    public void ManOnCall_DoesNotAwardBouncePassBonus_ToLongLateralPass()
    {
        PerceivedEntity shortMate = new(8, TeamId.Home, TacticalRole.CentralMidfielder, new(8f, 0f, 0f), Vector3.Zero, 1f);
        PerceivedEntity wideMate = new(11, TeamId.Home, TacticalRole.Winger, new(2f, 0f, 18f), Vector3.Zero, 1f);
        var visible = new List<PerceivedEntity> { shortMate, wideMate };

        FootballerObservation controlObs = MakeObservation(
            selfId: 9, selfTeam: TeamId.Home, role: TacticalRole.Striker,
            selfPos: Vector3.Zero, selfVel: Vector3.Zero,
            ballPos: new Vector3(0.3f, 0.11f, 0f), attackDirX: 1f,
            visible: visible, calls: default, profile: TeamTacticalProfile.PossessionControl);
        FootballerObservation manOnObs = MakeObservation(
            selfId: 9, selfTeam: TeamId.Home, role: TacticalRole.Striker,
            selfPos: Vector3.Zero, selfVel: Vector3.Zero,
            ballPos: new Vector3(0.3f, 0.11f, 0f), attackDirX: 1f,
            visible: visible, calls: new TeamCallContext(TeamCallKind.ManOn, 8, 0, TeamCallKind.None),
            profile: TeamTacticalProfile.PossessionControl);

        var controlGen = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        var manOnGen = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        controlGen.GenerateOnBallCandidates(controlObs, new Vector3(Pitch.HalfLength, 0f, 0f), offsideLineProjX: 35f);
        manOnGen.GenerateOnBallCandidates(manOnObs, new Vector3(Pitch.HalfLength, 0f, 0f), offsideLineProjX: 35f);

        UtilityCandidate controlShort = controlGen.Candidates.Single(c => c.Key.Kind == CandidateKind.Pass &&
                                   c.Key.TargetPlayerId == 8 &&
                                   string.Equals(c.Key.TargetTag, "ToFeet", StringComparison.Ordinal));
        float shortDelta = PassScore(manOnGen, 8, "ToFeet") - controlShort.UtilityScore;
        float wideDelta = PassScore(manOnGen, 11, "ToFeet") - PassScore(controlGen, 11, "ToFeet");

        Assert.Equal(ActionValueScale.CallBouncePassBonus * controlShort.Terms.Probability01, shortDelta, precision: 3);
        Assert.Equal(0f, wideDelta, precision: 3);
    }

    private static float PassScore(CandidateGenerator gen, int targetId, string tag) =>
        gen.Candidates.Single(c => c.Key.Kind == CandidateKind.Pass &&
                                   c.Key.TargetPlayerId == targetId &&
                                   string.Equals(c.Key.TargetTag, tag, StringComparison.Ordinal)).UtilityScore;

    private static FootballerObservation MakeObservation(
        int selfId,
        TeamId selfTeam,
        TacticalRole role,
        Vector3 selfPos,
        Vector3 selfVel,
        Vector3 ballPos,
        float attackDirX,
        List<PerceivedEntity> visible,
        TeamCallContext calls,
        TeamTacticalProfile profile) =>
        new()
        {
            SelfId = selfId,
            SelfTeam = selfTeam,
            SelfRole = role,
            SelfPosition = selfPos,
            SelfVelocity = selfVel,
            SelfFacingXZ = selfVel.LengthSquared() > 0.01f
                ? Vector2.Normalize(new Vector2(selfVel.X, selfVel.Z))
                : new Vector2(attackDirX, 0f),
            Stamina01 = 0.9f,
            AvailableToKick = true,
            ControlQuality01 = 0.9f,
            PerceivedBallPosition = ballPos,
            PerceivedBallVelocity = selfVel,
            PossessingTeam = selfTeam,
            BallLastTouchedByPlayerId = selfId,
            BallLastTouchedByTeam = selfTeam,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = selfId,
            TacticalAnchorPosition = selfPos,
            AttackingDirectionX = attackDirX,
            MatchTimeSeconds = 89.67f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 5933,
            VisiblePlayers = visible,
            Calls = calls,
            TeamSecurity = TransitionSecurityModel.FullySecure,
            TeamProfile = profile,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };
}
