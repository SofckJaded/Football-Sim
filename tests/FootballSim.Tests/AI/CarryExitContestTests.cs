using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests.AI;

/// <summary>
/// Phase 3 unit &amp; regression tests for directional carry exit-corridor contest
/// and forward-space <see cref="ReceptionTouchKind.StrideTouch"/> (<c>ai90-rs1</c>).
/// </summary>
public sealed class CarryExitContestTests
{
    private const int WingerId = 107;
    private const int RightBackId = 102;
    private const int StrikerId = 109;
    private const int LeftBackOppId = 203;
    private const int CenterBackOppId = 204;

    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 GoalCentre = new(Pitch.HalfLength, 0f, 0f);
    private static readonly Vector3 OwnGoalCentre = new(-Pitch.HalfLength, 0f, 0f);

    [Fact]
    public void OpenFlankWinger_WithTrailingDefenderAt1_8m_CarriesForwardAndSprints()
    {
        // Image 1 geometry: #7 RW on the right touchline (Z = +26 m) around midfield (X = -2 m),
        // with 20+ m of open grass straight ahead down the flank, #3 LB trailing 1.8 m behind him,
        // and an open #2 RB behind him as a backward recycle option.
        Vector2 wingerXZ = new(-2f, 26f);
        PerceivedEntity trailingLb = Opponent(LeftBackOppId, TacticalRole.FullBack,
            new Vector2(wingerXZ.X - 1.8f, wingerXZ.Y - 0.1f), velocity: new Vector2(4.5f, 0f));
        PerceivedEntity farCb = Opponent(CenterBackOppId, TacticalRole.CenterBack,
            new Vector2(24f, 8f));
        PerceivedEntity openRbBehind = Mate(RightBackId, TacticalRole.FullBack,
            new Vector2(wingerXZ.X - 12f, 24f));
        PerceivedEntity farStriker = Mate(StrikerId, TacticalRole.Striker,
            new Vector2(22f, 4f));

        FootballerObservation obs = CarrierObservation(
            wingerXZ,
            facingXZ: new Vector2(0.2f, -0.98f), // received facing slightly back/inward
            role: TacticalRole.Winger,
            visible: [trailingLb, farCb, openRbBehind, farStriker]);

        CandidateGenerator generator = GenerateOnBall(obs);
        UtilityCandidate best = BestCandidate(generator);

        Assert.Equal(CandidateKind.Carry, best.Key.Kind);
        Assert.Equal("DriveWithBall", best.ActionName);
        Assert.True(best.Command.Sprint,
            $"Open-flank winger with only a trailing defender at 1.8 m must sprint; best={Describe(generator)}");
        Assert.True(best.Command.DesiredMoveDirectionXZ.X > 0.5f,
            $"Carry direction must drive forward upfield, got {best.Command.DesiredMoveDirectionXZ}");
    }

    [Fact]
    public void CarrierWithFrontBlockerAt1_8m_StillPassesInsteadOfDribblingIntoTackle()
    {
        // Flip the exact same defender from 1.8 m behind to 1.8 m ahead on the forward lane:
        // full exit-corridor contact risk must apply so the safe pass wins instead of dribbling into a tackle.
        Vector2 wingerXZ = new(-2f, 26f);
        PerceivedEntity frontBlocker = Opponent(LeftBackOppId, TacticalRole.FullBack,
            new Vector2(wingerXZ.X + 1.8f, wingerXZ.Y - 0.1f), velocity: new Vector2(-3.5f, 0f));
        PerceivedEntity farCb = Opponent(CenterBackOppId, TacticalRole.CenterBack,
            new Vector2(24f, 8f));
        PerceivedEntity openRbBehind = Mate(RightBackId, TacticalRole.FullBack,
            new Vector2(wingerXZ.X - 12f, 24f));
        PerceivedEntity farStriker = Mate(StrikerId, TacticalRole.Striker,
            new Vector2(22f, 4f));

        FootballerObservation obs = CarrierObservation(
            wingerXZ,
            facingXZ: new Vector2(1f, 0f),
            role: TacticalRole.Winger,
            visible: [frontBlocker, farCb, openRbBehind, farStriker]);

        CandidateGenerator generator = GenerateOnBall(obs);
        UtilityCandidate best = BestCandidate(generator);

        Assert.Equal(CandidateKind.Pass, best.Key.Kind);
        Assert.Equal(RightBackId, best.Key.TargetPlayerId);
    }

    [Fact]
    public void ReceptionPlanner_TrailingPresserWithOpenGrassAhead_PicksForwardStrideTouch()
    {
        // Receiver on the right touchline receiving a lateral pass from midfield,
        // checking slightly back/inward, with a presser trailing behind him (~3.0 m behind)
        // and 20+ m of open grass straight ahead down the flank.
        Vector2 receiverXZ = new(0f, 24f);
        Vector2 ballXZ = new(0f, 18.5f);
        Vector2 ballVelXZ = new(0f, 5.8f);

        FootballerObservation obs = ReceivingObservation(
            receiverXZ,
            selfVelocityXZ: new Vector2(-0.5f, -0.5f),
            ballXZ: ballXZ,
            ballVelXZ: ballVelXZ,
            visible:
            [
                Mate(StrikerId, TacticalRole.Striker, new Vector2(24f, 6f)),
                Mate(RightBackId, TacticalRole.FullBack, new Vector2(-12f, 22f)),
                Opponent(LeftBackOppId, TacticalRole.FullBack, new Vector2(receiverXZ.X - 3.0f, receiverXZ.Y))
            ]);

        var planner = new ReceptionPlanner(Pitch);
        Assert.True(planner.TryPlan(obs, out ReceptionPlan plan));
        var parts = new List<string>();
        for (int i = 0; i < planner.OptionCount; i++)
        {
            ReceptionOption o = planner.GetOption(i);
            parts.Add($"{o.TouchKind}={o.Score:F3}(feas={o.Feasible},reason={o.Reason})");
        }
        Assert.True(plan.TouchKind == ReceptionTouchKind.StrideTouch,
            $"Expected StrideTouch, got {plan.TouchKind} (pressure={plan.Pressure01:F2}, arrival={plan.ArrivalSeconds:F2}s, meet={plan.MeetingPointXZ}); {string.Join(" | ", parts)}");
        Assert.True(plan.FacingXZ.X > 0.5f,
            $"Forward StrideTouch must open hips upfield, got facing={plan.FacingXZ}");
    }

    [Fact]
    public void ReceptionPlanner_FrontOrCloseCrowdedPresser_StillPicksEscapeOrShield()
    {
        // Same pass arrival, but presser is directly in front of the receiver's forward lane (~1.8 m ahead)
        // with another defender closing the corridor: StrideTouch must NOT get pressure relief.
        Vector2 receiverXZ = new(0f, 24f);
        Vector2 ballXZ = new(1.5f, 24f);
        Vector2 ballVelXZ = new(-3.0f, 0f);

        FootballerObservation obs = ReceivingObservation(
            receiverXZ,
            selfVelocityXZ: Vector2.Zero,
            ballXZ: ballXZ,
            ballVelXZ: ballVelXZ,
            visible:
            [
                Mate(StrikerId, TacticalRole.Striker, new Vector2(18f, 16f)),
                Opponent(LeftBackOppId, TacticalRole.FullBack, new Vector2(receiverXZ.X + 1.8f, receiverXZ.Y)),
                Opponent(CenterBackOppId, TacticalRole.CenterBack, new Vector2(receiverXZ.X + 3.5f, receiverXZ.Y - 1.5f))
            ]);

        var planner = new ReceptionPlanner(Pitch);
        Assert.True(planner.TryPlan(obs, out ReceptionPlan plan));
        Assert.True(plan.TouchKind is ReceptionTouchKind.Shield or ReceptionTouchKind.EscapePressure,
            $"Front/crowded presser must still select Shield or EscapePressure, got {plan.TouchKind}");
    }

    private static FootballerObservation CarrierObservation(
        Vector2 carrierXZ,
        Vector2 facingXZ,
        TacticalRole role,
        PerceivedEntity[] visible) => new()
    {
        SelfId = WingerId,
        SelfTeam = TeamId.Home,
        SelfRole = role,
        SelfPosition = new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
        SelfVelocity = Vector3.Zero,
        SelfFacingXZ = Vector2.Normalize(facingXZ),
        Stamina01 = 1f,
        AvailableToKick = true,
        ControlQuality01 = 1f,
        PerceivedBallPosition = new Vector3(carrierXZ.X + 0.35f, BallGeometry.DefaultRadius, carrierXZ.Y),
        PerceivedBallVelocity = Vector3.Zero,
        PossessingTeam = TeamId.Home,
        BallLastTouchedByPlayerId = WingerId,
        BallLastTouchedByTeam = TeamId.Home,
        BallControlState = BallControlState.Controlled,
        BallControllingPlayerId = WingerId,
        TacticalAnchorPosition = new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
        AttackingDirectionX = 1f,
        MatchTimeSeconds = 30f,
        CurrentMatchPhase = MatchPhase.FirstHalf,
        IsSetPieceTaker = false,
        Tick = 600,
        VisiblePlayers = visible,
        TeamProfile = TeamTacticalProfile.PossessionControl,
        SelfTendencies = PlayerTendencyProfile.ForRole(role),
        SelfAttributes = new PlayerAttributes()
    };

    private static FootballerObservation ReceivingObservation(
        Vector2 receiverXZ,
        Vector2 selfVelocityXZ,
        Vector2 ballXZ,
        Vector2 ballVelXZ,
        PerceivedEntity[] visible) => new()
    {
        SelfId = WingerId,
        SelfTeam = TeamId.Home,
        SelfRole = TacticalRole.Winger,
        SelfPosition = new Vector3(receiverXZ.X, 0f, receiverXZ.Y),
        SelfVelocity = new Vector3(selfVelocityXZ.X, 0f, selfVelocityXZ.Y),
        SelfFacingXZ = new Vector2(1f, 0f),
        Stamina01 = 1f,
        AvailableToKick = false,
        ControlQuality01 = 0f,
        PerceivedBallPosition = new Vector3(ballXZ.X, BallGeometry.DefaultRadius, ballXZ.Y),
        PerceivedBallVelocity = new Vector3(ballVelXZ.X, 0f, ballVelXZ.Y),
        PossessingTeam = TeamId.Home,
        BallLastTouchedByPlayerId = RightBackId,
        BallLastTouchedByTeam = TeamId.Home,
        BallControlState = BallControlState.InFlightPass,
        IntendedReceiverId = WingerId,
        TacticalAnchorPosition = new Vector3(receiverXZ.X, 0f, receiverXZ.Y),
        AttackingDirectionX = 1f,
        MatchTimeSeconds = 30f,
        CurrentMatchPhase = MatchPhase.FirstHalf,
        IsSetPieceTaker = false,
        Tick = 600,
        VisiblePlayers = visible,
        TeamProfile = TeamTacticalProfile.PossessionControl,
        SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.Winger),
        SelfAttributes = new PlayerAttributes()
    };

    private static PerceivedEntity Mate(int id, TacticalRole role, Vector2 position, Vector2 velocity = default) => new(
        id, TeamId.Home, role,
        new Vector3(position.X, 0f, position.Y),
        new Vector3(velocity.X, 0f, velocity.Y),
        1f)
    {
        Capability = CapabilityEstimate.Generic
    };

    private static PerceivedEntity Opponent(int id, TacticalRole role, Vector2 position, Vector2 velocity = default) => new(
        id, TeamId.Away, role,
        new Vector3(position.X, 0f, position.Y),
        new Vector3(velocity.X, 0f, velocity.Y),
        0.95f)
    {
        Capability = CapabilityEstimate.Generic
    };

    private static CandidateGenerator GenerateOnBall(in FootballerObservation obs)
    {
        var generator = new CandidateGenerator(Pitch);
        generator.GenerateOnBallCandidates(obs, GoalCentre, Pitch.HalfLength);
        return generator;
    }

    private static UtilityCandidate BestCandidate(CandidateGenerator generator)
    {
        Assert.True(generator.CandidateCount > 0);
        UtilityCandidate best = generator.Candidates[0];
        for (int i = 1; i < generator.CandidateCount; i++)
        {
            if (generator.Candidates[i].UtilityScore > best.UtilityScore)
                best = generator.Candidates[i];
        }
        return best;
    }

    private static string Describe(CandidateGenerator generator)
    {
        var list = new List<string>();
        for (int i = 0; i < generator.CandidateCount; i++)
            list.Add($"{generator.Candidates[i].ActionName}[{generator.Candidates[i].Key.Kind}]={generator.Candidates[i].UtilityScore:F2}(sprint={generator.Candidates[i].Command.Sprint})");
        return string.Join(" | ", list);
    }
}
