using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests.AI;

/// <summary>
/// Defense Overhaul Phase 5 regressions (T6 OutletExposure01 sign/target, CounterPress triggers,
/// Retreat ball-side sprint, T7 trap screener fallback and presser transfer).
/// </summary>
public sealed class DefensePhase5Tests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState Player(
        int id,
        TeamId team,
        TacticalRole role,
        float x,
        float z) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = id,
            Role = role,
            Position = new Vector3(x, 0f, z),
            FacingXZ = new Vector2(team == TeamId.Home ? 1f : -1f, 0f),
            TacticalAnchor = new Vector3(x, 0f, z),
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    [Fact]
    public void OutletExposure_IgnoresOpponentKeeper_HighWhenStrikerLaneOpen_LowWhenBlocked()
    {
        var ball = new BallState
        {
            Position = new Vector3(5f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 208
        };

        var openPlayers = new List<FootballerState>
        {
            Player(101, TeamId.Home, TacticalRole.Goalkeeper, -48f, 0f),
            Player(104, TeamId.Home, TacticalRole.CenterBack, -28f, 12f),
            Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, 0f, 18f), // off the carrier->striker lane
            Player(201, TeamId.Away, TacticalRole.Goalkeeper, 48f, 0f),
            Player(208, TeamId.Away, TacticalRole.CentralMidfielder, 5f, 0f),
            Player(209, TeamId.Away, TacticalRole.Striker, -22f, 0f)            // deepest toward Home goal
        };

        RestDefence openSec = TransitionSecurityModel.Evaluate(
            openPlayers, TeamId.Home, ball, TeamBelief.FromTruth(TeamId.Home, openPlayers), 1f, Pitch);

        var blockedPlayers = new List<FootballerState>
        {
            Player(101, TeamId.Home, TacticalRole.Goalkeeper, -48f, 0f),
            Player(104, TeamId.Home, TacticalRole.CenterBack, -28f, 12f),
            Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, -8f, 0f), // squarely blocking carrier->striker
            Player(201, TeamId.Away, TacticalRole.Goalkeeper, 48f, 0f),
            Player(208, TeamId.Away, TacticalRole.CentralMidfielder, 5f, 0f),
            Player(209, TeamId.Away, TacticalRole.Striker, -22f, 0f)
        };

        RestDefence blockedSec = TransitionSecurityModel.Evaluate(
            blockedPlayers, TeamId.Home, ball, TeamBelief.FromTruth(TeamId.Home, blockedPlayers), 1f, Pitch);

        Assert.True(openSec.OutletExposure01 > 0.8f,
            $"open lane to opponent striker must read high exposure (>0.80), got {openSec.OutletExposure01:F2}");
        Assert.True(blockedSec.OutletExposure01 < 0.2f,
            $"DM blocking lane to opponent striker must read low exposure (<0.20), got {blockedSec.OutletExposure01:F2}");
    }

    [Fact]
    public void PressingTeamLosingBallInOpponentHalf_WithLocalEquality_ChoosesCounterPress()
    {
        var ball = new BallState
        {
            Position = new Vector3(18f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 204
        };
        var players = new List<FootballerState>
        {
            Player(101, TeamId.Home, TacticalRole.Goalkeeper, -48f, 0f),
            Player(104, TeamId.Home, TacticalRole.CenterBack, -4f, 0f),           // 1 defender behind the ball
            Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, 14f, 4f), // pressing near carrier, goal-side
            Player(108, TeamId.Home, TacticalRole.CentralMidfielder, 21f, -3f),  // ahead of ball, closing exit
            Player(109, TeamId.Home, TacticalRole.Striker, 22f, 3f),             // ahead of ball, closing exit
            Player(201, TeamId.Away, TacticalRole.Goalkeeper, 48f, 0f),
            Player(204, TeamId.Away, TacticalRole.CenterBack, 18f, 0f),          // carrier
            Player(206, TeamId.Away, TacticalRole.DefensiveMidfielder, 24f, 2f),
            Player(208, TeamId.Away, TacticalRole.CentralMidfielder, 12f, -6f)
        };

        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 204, null);
        TurnoverSituation situation = TurnoverResponseModel.Evaluate(
            TeamId.Home, players, ball, possession,
            TeamBelief.FromTruth(TeamId.Home, players),
            TeamTacticalProfile.HighPressGegenpress, 1f, Pitch,
            transitionSeconds: 0.2f, counterPressWindowOpen: true);

        Assert.Equal(TurnoverResponse.CounterPress, situation.Response);
    }

    [Fact]
    public void RetreatResponse_ForcesBallSideMidfielderToSprintOverTwoMeters()
    {
        static FootballerObservation MakeObs(TurnoverResponse response) => new()
        {
            SelfId = 108,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CentralMidfielder,
            SelfPosition = new Vector3(8f, 0f, 4f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(-1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            IsSetPieceTaker = false,
            PerceivedBallPosition = new Vector3(0f, 0.11f, 0f),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Away,
            BallLastTouchedByPlayerId = 208,
            BallLastTouchedByTeam = TeamId.Away,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 208,
            TacticalAnchorPosition = new Vector3(5f, 0f, 4f),
            TacticalJob = TacticalJob.Shape,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            Tick = 600,
            IsDesignatedBallResponder = false,
            BallResponderPlayerId = 104,
            SupportPresserPlayerId = 0,
            VisiblePlayers = new List<PerceivedEntity>
            {
                new(208, TeamId.Away, TacticalRole.CentralMidfielder,
                    new Vector3(0f, 0f, 0f), Vector3.Zero, 1f),
                new(104, TeamId.Home, TacticalRole.CenterBack,
                    new Vector3(-18f, 0f, 0f), Vector3.Zero, 1f)
            },
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.CentralMidfielder),
            SelfAttributes = new PlayerAttributes(),
            TeamTurnover = TurnoverSituation.None with { Response = response }
        };

        var ai = new TacticalUtilityAiController(Pitch);
        FootballerCommand retreatCmd = ai.Decide(MakeObs(TurnoverResponse.Retreat), Dt);

        Assert.True(retreatCmd.Sprint,
            "ball-side CM under Retreat must sprint to recover when > 2 m from target");

        // Control: without Retreat (None), 3 m distance does not trigger sprint (< 4 m shape sprint threshold).
        FootballerCommand noneCmd = ai.Decide(MakeObs(TurnoverResponse.None), Dt);
        Assert.False(noneCmd.Sprint,
            "ball-side CM at 3 m without Retreat must keep jog threshold rather than forcing sprint");
    }

    [Fact]
    public void TrapCoordinator_TransfersCleanlyToNearbyGoalSideTeammate_AndPolicyUsesLineFbScreenerFallback()
    {
        TrapTestWorld.World world = TrapTestWorld.Build();
        // Move HomeScreener out of trap range (>15 m) so no Shape player is nearby, and place a FullBack near screen point.
        world.Player(TrapTestWorld.HomeScreener).Position = new Vector3(24f, 0f, 20f);
        FootballerState fb = world.Player(TrapTestWorld.HomeCenterBackTwo);
        FootballerState ballSideFb = Player(fb.Id, TeamId.Home, TacticalRole.FullBack, -3f, -25f);
        int idx = world.Players.IndexOf(fb);
        world.Players[idx] = ballSideFb;
        int homeIdx = world.Home.IndexOf(fb);
        world.Home[homeIdx] = ballSideFb;
        world.HomeFormation.AssignFromPositions(world.Home, 1f);
        world.RefreshJobs(1);

        Assert.Equal(TacticalJob.DefensiveLine, world.Jobs.Get(ballSideFb.Id)?.Job);
        TeamBelief belief = TeamBelief.FromTruth(TeamId.Home, world.Players);

        Assert.True(TrapPolicy.TryEvaluate(
            TeamId.Home, world.Players, belief, TrapTestWorld.Possession(),
            TrapTestWorld.HomeFullBack, null, world.Jobs, null, 1f,
            TeamTacticalProfile.PossessionControl.Compactness01, Pitch, out TrapOpportunity opp));
        Assert.Equal(ballSideFb.Id, opp.ScreenId);

        // Now test TrapCoordinator presser transfer to a close goal-side teammate.
        TrapTestWorld.World world2 = TrapTestWorld.Build();
        FootballerState closeMate = Player(115, TeamId.Home, TacticalRole.CentralMidfielder, -4f, -28f);
        world2.Players.Add(closeMate);
        world2.Home.Add(closeMate);
        var board = new TrapCoordinator();
        TeamBelief belief2 = TeamBelief.FromTruth(TeamId.Home, world2.Players);

        Assert.True(board.Update(
            TeamId.Home, world2.Players, belief2, TrapTestWorld.Possession(),
            TrapTestWorld.HomeFullBack, null, world2.Jobs, null, 1f,
            TeamTacticalProfile.PossessionControl.Compactness01, Pitch, tick: 1, enabled: true));

        Assert.True(board.Update(
            TeamId.Home, world2.Players, belief2, TrapTestWorld.Possession(),
            presserId: 115, supportPresserId: null, world2.Jobs, null, 1f,
            TeamTacticalProfile.PossessionControl.Compactness01, Pitch, tick: 2, enabled: true));
        Assert.True(board.TryGetLive(TeamId.Home, tick: 2, out TrapContract updated));
        Assert.Equal(115, updated.PresserId);
        Assert.Equal(0, board.CountOfEnd(TrapEndReason.PresserLost));
    }
}
