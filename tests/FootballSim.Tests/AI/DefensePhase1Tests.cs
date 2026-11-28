using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Scenarios;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests.AI;

/// <summary>
/// Defense Overhaul Phase 1 regressions (D4, D5 standoff, D8, D12).
/// </summary>
public sealed class DefensePhase1Tests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState Player(
        int id,
        TeamId team,
        TacticalRole role,
        Vector3 position,
        Vector2? facing = null) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = id,
            Role = role,
            Position = position,
            FacingXZ = facing ?? new Vector2(team == TeamId.Home ? 1f : -1f, 0f),
            TacticalAnchor = position,
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    [Fact]
    public void SupportedPresser_ClosesInsideReachAndExecutesTackleWithinOneSecond()
    {
        // Stationary/slow carrier at x=0, z=0; supported presser 3 m goal-side with cover behind him.
        var scenario = new MatchScenario
        {
            Name = "phase1-presser-closes-tackle",
            Seed = 1101UL,
            AwayProfile = TeamTacticalProfile.HighPressGegenpress,
            BallPosition = new Vector3(0.35f, BallGeometry.DefaultRadius, 0f),
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = 109
        };
        scenario.Add(MatchScenario.Player(109, TeamId.Home, TacticalRole.Striker, Vector3.Zero, 9)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(new Vector2(1f, 0f)), "slow/stationary carrier")));
        scenario.Add(new ScenarioPlayer
        {
            Id = 206, Team = TeamId.Away, Role = TacticalRole.DefensiveMidfielder, ShirtNumber = 6,
            Position = new Vector3(3.0f, 0f, 0f), FacingXZ = new Vector2(-1f, 0f)
        });
        scenario.Add(new ScenarioPlayer
        {
            Id = 204, Team = TeamId.Away, Role = TacticalRole.CenterBack, ShirtNumber = 4,
            Position = new Vector3(11.0f, 0f, 0f), FacingXZ = new Vector2(-1f, 0f)
        });

        ScenarioRunResult result = ScenarioRunner.Run(scenario, ticks: 60, traceDecisions: false);

        bool executedTackle = false;
        for (int i = 0; i < result.Contacts.Count; i++)
        {
            BallContactEvent c = result.Contacts[i];
            if (c.PlayerId == 206 && c.Kind is BallContactKind.Tackle or BallContactKind.Collection)
            {
                executedTackle = true;
                break;
            }
        }

        FootballerState presser = result.Player(206);
        Assert.True(executedTackle,
            $"Supported presser did not win tackle/contact within 1.0 s; final dist={Vector2.Distance(new Vector2(presser.Position.X, presser.Position.Z), new Vector2(result.BallPosition.X, result.BallPosition.Z)):F2} m");
    }

    [Fact]
    public void BeatenPresserBallSide_HandsOffImmediatelyToGoalSideTeammate()
    {
        var carrier = Player(109, TeamId.Home, TacticalRole.Striker, new Vector3(0f, 0f, 0f), new Vector2(1f, 0f));
        // Away attacks -X (own goal at +52.5): carrier is at x=0.
        // Beaten presser starts goal-side at x=+1.5 m, gets beaten to x=-1.5 m (ball-side by 1.5 m).
        var beaten = Player(206, TeamId.Away, TacticalRole.DefensiveMidfielder, new Vector3(1.5f, 0f, 0f));
        // Fresh goal-side teammate at x=+3.0 m (goal-side within 6 m).
        var fresh = Player(204, TeamId.Away, TacticalRole.CenterBack, new Vector3(3.0f, 0f, 0.2f));
        var ball = new BallState
        {
            Position = new Vector3(0.3f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = carrier.Id
        };
        var players = new[] { carrier, beaten, fresh };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, carrier.Id, null);

        var election = new BallResponderElection(Pitch);
        election.Update(players, ball, possession, null, homeAttackDirX: 1f, null, null);
        Assert.Equal(beaten.Id, election.GetResponder(TeamId.Away));

        // Carrier dribbles past beaten presser: beaten is now ball-side (-1.5 m behind play),
        // while fresh sits 3.0 m goal-side. Election must hand off immediately without 0.35 s delay.
        beaten.Position = new Vector3(-1.5f, 0f, 0f);
        election.Update(players, ball, possession, null, homeAttackDirX: 1f, null, null);

        Assert.Equal(fresh.Id, election.GetResponder(TeamId.Away));
    }

    [Fact]
    public void OutOfPositionDefensiveLineOrMarker_EmitsSprint()
    {
        var self = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-25f, 0f, 0f));
        var carrier = Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-10f, 0f, 0f));
        var players = new List<FootballerState> { self, carrier };
        var ball = new BallState
        {
            Position = new Vector3(-10f, BallGeometry.DefaultRadius, 0f),
            Velocity = new Vector3(-4f, 0f, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };

        var assignment = new TeamJobAssignment(
            TacticalJob.DefensiveLine,
            new Vector3(-30f, 0f, 0f), // 5 m behind player's current position
            null,
            "Hold band");

        var perception = new PerceptionSystem();
        FootballerObservation obs = perception.BuildObservation(
            self, players, ball, TeamId.Away, MatchPhase.FirstHalf, 10f,
            attackingDirX: 1f, isSetPieceTaker: false, TeamTacticalProfile.PossessionControl,
            new SeededRandom(7),
            new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null),
            isDesignatedBallResponder: false,
            job: assignment);

        var ai = new TacticalUtilityAiController(Pitch);
        FootballerCommand cmd = ai.Decide(obs, Dt);

        Assert.True(cmd.Sprint, $"Expected Sprint=true when 5 m off defensive line target, got action '{ai.LastSelected.ActionName}'");
    }
}
