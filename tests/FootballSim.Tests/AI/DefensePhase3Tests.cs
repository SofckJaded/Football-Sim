using System;
using System.Collections.Generic;
using System.Linq;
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
/// Defense Overhaul Phase 3 regressions (D5 role expansion, D6 interception, D11 shot blocking).
/// </summary>
public sealed class DefensePhase3Tests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();

    [Fact]
    public void SlowOpponentPassNearNonResponder_TriggersInterceptAndWinsBall()
    {
        // 1) Model check: non-responder defender 2.5 m off an opponent pass ray emits PressAction.Intercept
        //    (score 1.04, primary), while a second further non-responder yields (at most 1 interceptor/pass).
        var nearObs = new PerceptionSystem().BuildObservation(
            new FootballerState
            {
                Id = 104, Team = TeamId.Home, Role = TacticalRole.CenterBack, ShirtNumber = 4,
                Position = new Vector3(-28f, 0f, 2.5f), FacingXZ = new Vector2(0f, -1f),
                Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack)
            },
            new List<FootballerState>
            {
                new()
                {
                    Id = 104, Team = TeamId.Home, Role = TacticalRole.CenterBack, ShirtNumber = 4,
                    Position = new Vector3(-28f, 0f, 2.5f), FacingXZ = new Vector2(0f, -1f),
                    Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack)
                },
                new()
                {
                    Id = 105, Team = TeamId.Home, Role = TacticalRole.CenterBack, ShirtNumber = 5,
                    Position = new Vector3(-29f, 0f, -4.5f), FacingXZ = new Vector2(0f, 1f),
                    Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack)
                },
                new()
                {
                    Id = 106, Team = TeamId.Home, Role = TacticalRole.DefensiveMidfielder, ShirtNumber = 6,
                    Position = new Vector3(-18.5f, 0f, -2.0f), FacingXZ = new Vector2(-1f, 0f),
                    Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.DefensiveMidfielder)
                },
                new()
                {
                    Id = 209, Team = TeamId.Away, Role = TacticalRole.Striker, ShirtNumber = 9,
                    Position = new Vector3(-37f, 0f, 0f), FacingXZ = new Vector2(-1f, 0f),
                    Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Striker)
                }
            },
            new BallState
            {
                Position = new Vector3(-18f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(-11.0f, 0f, 0f),
                LastTouchedByTeam = TeamId.Away,
                LastTouchedByPlayerId = 208
            },
            TeamId.Away, MatchPhase.FirstHalf, 10f, attackingDirX: 1f, isSetPieceTaker: false,
            TeamTacticalProfile.PossessionControl, new SeededRandom(5),
            new BallPossessionSnapshot(BallControlState.InFlightPass, TeamId.Away, null, 209),
            isDesignatedBallResponder: false,
            ballResponderPlayerId: 106);

        PressSituation nearSit = PressPolicy.BuildSituation(nearObs, Pitch);
        Span<PressCandidate> buf = stackalloc PressCandidate[PressPolicy.MaxCandidates];
        int nearCount = PressPolicy.Build(nearObs, nearSit, Pitch, buf);
        Assert.Equal(1, nearCount);
        Assert.Equal(PressAction.Intercept, buf[0].Action);
        Assert.True(buf[0].IsPrimary);

        // 2) Live scenario check: #106 presses #208, #208 passes into Home's own third past #104 (2.5 m off ray),
        //    and #104 intercepts and wins the ball.
        var scenario = new MatchScenario
        {
            Name = "phase3-non-responder-intercept",
            Seed = 3101UL,
            BallPosition = new Vector3(-18f, BallGeometry.DefaultRadius, 0f),
            BallVelocity = new Vector3(-11.0f, 0f, 0f),
            BallSetup = ScenarioBallSetup.InFlightPass,
            BallOwnerPlayerId = 208
        };
        scenario.Add(new ScenarioPlayer
        {
            Id = 208, Team = TeamId.Away, Role = TacticalRole.CentralMidfielder, ShirtNumber = 8,
            Position = new Vector3(-15f, 0f, 0f), FacingXZ = new Vector2(-1f, 0f),
            Controller = new FixedCommandController(ScenarioCommands.Hold(new Vector2(-1f, 0f)), "passer")
        });
        scenario.Add(new ScenarioPlayer
        {
            Id = 209, Team = TeamId.Away, Role = TacticalRole.Striker, ShirtNumber = 9,
            Position = new Vector3(-37f, 0f, 0f), FacingXZ = new Vector2(-1f, 0f),
            Controller = new FixedCommandController(ScenarioCommands.Hold(new Vector2(-1f, 0f)), "target")
        });
        scenario.Add(new ScenarioPlayer
        {
            Id = 104, Team = TeamId.Home, Role = TacticalRole.CenterBack, ShirtNumber = 4,
            Position = new Vector3(-25f, 0f, 2.5f), FacingXZ = new Vector2(0f, -1f)
        });
        scenario.Add(new ScenarioPlayer
        {
            Id = 106, Team = TeamId.Home, Role = TacticalRole.DefensiveMidfielder, ShirtNumber = 6,
            Position = new Vector3(-16.5f, 0f, -2.5f), FacingXZ = new Vector2(-1f, 0f)
        });

        ScenarioRunResult result = ScenarioRunner.Run(scenario, ticks: 90, traceDecisions: true);
        Assert.True(result.Contacts.Any(c => c.Team == TeamId.Home && c.PlayerId == 104),
            $"Expected defender #104 to intercept the pass; contacts=[{string.Join(", ", result.Contacts.Select(c => $"{c.Tick}:p{c.PlayerId}:{c.Kind}"))}], ball={result.BallPosition}");
    }

    [Fact]
    public void OpponentCarrierInShotRange_NearestGoalSideNonPresserStepsIntoBlockShot()
    {
        // Away carrier at x=-34.5 m (18 m from Home goal at x=-52.5 m) with open lane.
        // Home presser is on carrier's ball-side/flank; Home CB (#104) is goal-side 2.5 m off the ray.
        var carrier = new FootballerState
        {
            Id = 209, Team = TeamId.Away, ShirtNumber = 9, Role = TacticalRole.Striker,
            Position = new Vector3(-34.5f, 0f, 0f), FacingXZ = new Vector2(-1f, 0f),
            Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Striker)
        };
        var presser = new FootballerState
        {
            Id = 106, Team = TeamId.Home, ShirtNumber = 6, Role = TacticalRole.DefensiveMidfielder,
            Position = new Vector3(-33.5f, 0f, -1.5f), FacingXZ = new Vector2(-1f, 0f),
            Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.DefensiveMidfielder)
        };
        var support = new FootballerState
        {
            Id = 108, Team = TeamId.Home, ShirtNumber = 8, Role = TacticalRole.CentralMidfielder,
            Position = new Vector3(-33.0f, 0f, 1.5f), FacingXZ = new Vector2(-1f, 0f),
            Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CentralMidfielder)
        };
        var blocker = new FootballerState
        {
            Id = 104, Team = TeamId.Home, ShirtNumber = 4, Role = TacticalRole.CenterBack,
            Position = new Vector3(-37.5f, 0f, 2.5f), FacingXZ = new Vector2(1f, 0f),
            TacticalAnchor = new Vector3(-40f, 0f, 4f),
            Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack)
        };

        var players = new List<FootballerState> { carrier, presser, support, blocker };
        var ball = new BallState
        {
            Position = new Vector3(-34.8f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };

        var perception = new PerceptionSystem();
        FootballerObservation obs = perception.BuildObservation(
            blocker, players, ball, TeamId.Away, MatchPhase.FirstHalf, 10f,
            attackingDirX: 1f, isSetPieceTaker: false, TeamTacticalProfile.PossessionControl,
            new SeededRandom(19),
            new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null),
            isDesignatedBallResponder: false,
            job: new TeamJobAssignment(TacticalJob.DefensiveLine, blocker.TacticalAnchor, null, "Hold line"),
            ballResponderPlayerId: presser.Id,
            supportPresserPlayerId: support.Id);

        var ai = new TacticalUtilityAiController(Pitch);
        FootballerCommand cmd = ai.Decide(obs, Dt);

        Assert.Equal("BlockShot", ai.LastSelected.ActionName);
        Assert.True(ai.LastSelected.TargetXZ.HasValue);
        // Block point must sit directly on the carrier-to-goal-center ray (Z ~= 0, 2.2-3.5 m goal-side of -34.5).
        Assert.InRange(ai.LastSelected.TargetXZ!.Value.Z, -0.35f, 0.35f);
        Assert.InRange(ai.LastSelected.TargetXZ!.Value.X, -38.1f, -36.6f);
        Assert.True(cmd.Sprint, "Expected Sprint=true when stepping > 1.5 m onto the shooting ray");
    }

    [Fact]
    public void FastShotStraightThroughSquareOnDefender_IsBlockedOrDeflected()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        var shooter = new FootballerState
        {
            Id = 209, Team = TeamId.Away, ShirtNumber = 9, Role = TacticalRole.Striker,
            Position = new Vector3(-30f, 0f, 0f), FacingXZ = new Vector2(-1f, 0f),
            Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Striker)
        };
        var defender = new FootballerState
        {
            Id = 104, Team = TeamId.Home, ShirtNumber = 4, Role = TacticalRole.CenterBack,
            Position = new Vector3(-38f, 0f, 0f), FacingXZ = new Vector2(1f, 0f),
            KickRecoveryTimer = 0.25f, // Even in kick recovery, reflex body block catches a fast shot.
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack),
            LastCommand = FootballerCommand.Idle
        };

        // Shot at 26 m/s passing 0.6 m laterally off centerline and Y=1.2 m toward Home goal (-52.5, 0).
        var ball = new BallState
        {
            Position = new Vector3(-38.0f, 1.2f, 0.6f),
            PreviousPosition = new Vector3(-37.5f, 1.2f, 0.6f),
            Velocity = new Vector3(-26.0f, 0f, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = shooter.Id,
            LastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.Shot, shooter.Id, TeamId.Away)
        };

        execution.UpdateLocomotionAndContacts(
            new[] { shooter, defender }, ball, new SeededRandom(77), Dt, homeAttackDirX: 1f);

        Assert.Equal("ReflexShotBlock", defender.LastExecutionDiagnostic);
        Assert.Contains(execution.ContactEvents, c => c.PlayerId == defender.Id && c.Team == TeamId.Home);
        Assert.True(ball.Velocity.X > 0f, $"Expected deflected ball to bounce outward away from goal, got vx={ball.Velocity.X:F2}");
    }

    [Fact]
    public void LiveOpponentShotOutsideDefenderBodyCylinder_IsNotVacuumedByTackleReach()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        var shooter = new FootballerState
        {
            Id = 209, Team = TeamId.Away, ShirtNumber = 9, Role = TacticalRole.Striker,
            Position = new Vector3(-30f, 0f, 0f), FacingXZ = new Vector2(-1f, 0f),
            Attributes = new PlayerAttributes(), Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Striker)
        };
        var defender = new FootballerState
        {
            Id = 104, Team = TeamId.Home, ShirtNumber = 4, Role = TacticalRole.CenterBack,
            Position = new Vector3(-38f, 0f, 0f), FacingXZ = new Vector2(1f, 0f),
            Attributes = new PlayerAttributes { ReachRadius = 0.78f, Tackling01 = 0.80f },
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack),
            LastCommand = new FootballerCommand(
                Vector2.Zero, new Vector2(1f, 0f), false, false, RequestTackle: true, false, false,
                Vector3.Zero, KickIntentType.None, Vector3.UnitX, 0f, 0f)
        };

        // Shot at 26 m/s passing 0.95 m laterally: inside normal 1.60x tackle reach (~1.25 m), but outside
        // the defender's body-block cylinder (~0.69 m), so it must travel past cleanly.
        var ball = new BallState
        {
            Position = new Vector3(-38.0f, 0.9f, 0.95f),
            PreviousPosition = new Vector3(-37.5f, 0.9f, 0.95f),
            Velocity = new Vector3(-26.0f, 0f, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = shooter.Id,
            LastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.Shot, shooter.Id, TeamId.Away)
        };

        execution.UpdateLocomotionAndContacts(
            new[] { shooter, defender }, ball, new SeededRandom(78), Dt, homeAttackDirX: 1f);

        Assert.DoesNotContain(execution.ContactEvents, c => c.PlayerId == defender.Id);
        Assert.True(ball.Velocity.X < -20f, $"Expected live shot outside body cylinder to stay unblocked, got vx={ball.Velocity.X:F2}");
    }
}
