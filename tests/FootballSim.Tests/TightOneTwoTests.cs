using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Scenarios;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Batch 4 (ai86-rs1) tests: tight 3.5–12 m pressured wall passes (<c>OneTwo</c>) during
/// <c>penetrativeOnly</c>, one-touch receiver layoff bypassing routine tempo delay, 6-tick visual
/// wall-pass visibility, and FIFA-style human give-and-go (<c>Shield + Pass</c> and reactive
/// <c>CallForPass</c> upgrade with dynamic live return lead).
/// </summary>
public sealed class TightOneTwoTests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();

    [Fact]
    public void TightWallPass_PressuredAiCarrier_ExecutesFourPointFiveMetreOneTwoAndReceivesQuickReturn()
    {
        // Home carrier #10 at (4, 0) pressed by Away #16 closing at 4.0 m/s from (7.0, 0.2).
        // Wall teammate #9 sits 4.5 m away at a ~60 deg angle (6.2, 3.9); open grass behind presser.
        var scenario = new MatchScenario
        {
            Name = "tight-4.5m-one-two",
            Seed = 8641UL,
            BallPosition = new Vector3(4.35f, BallGeometry.DefaultRadius, 0f),
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = 10,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        };

        scenario.Add(new ScenarioPlayer
        {
            Id = 10,
            Team = TeamId.Home,
            Role = TacticalRole.CentralMidfielder,
            ShirtNumber = 10,
            Position = new Vector3(4.0f, 0f, 0.0f),
            FacingXZ = new Vector2(1f, 0f),
            Attributes = new PlayerAttributes { TacticalIQ01 = 0.86f, FootAccuracy01 = 0.88f, FirstTouch01 = 0.88f }
        });
        scenario.Add(new ScenarioPlayer
        {
            Id = 9,
            Team = TeamId.Home,
            Role = TacticalRole.Striker,
            ShirtNumber = 9,
            Position = new Vector3(6.2f, 0f, 3.9f),
            FacingXZ = new Vector2(-0.5f, -0.866f),
            Attributes = new PlayerAttributes { TacticalIQ01 = 0.86f, FootAccuracy01 = 0.88f, FirstTouch01 = 0.88f }
        });
        scenario.Add(new ScenarioPlayer
        {
            Id = 16,
            Team = TeamId.Away,
            Role = TacticalRole.DefensiveMidfielder,
            ShirtNumber = 6,
            Position = new Vector3(7.0f, 0f, 0.2f),
            Velocity = new Vector3(-4.0f, 0f, 0f),
            FacingXZ = new Vector2(-1f, 0f)
        });
        // Deep away defender keeps #10 onside on his return run past the presser.
        scenario.Add(MatchScenario.Player(14, TeamId.Away, TacticalRole.CenterBack, new Vector3(26f, 0f, -6f), 4));
        scenario.Add(MatchScenario.Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(50f, 0f, 0f), 1));
        scenario.Add(MatchScenario.Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, 0f), 1));

        ScenarioRunResult run = ScenarioRunner.Run(scenario, ticks: 140, traceDecisions: false);

        CombinationCoordinator combos = run.Engine.Communication.Combinations;
        Assert.True(combos.CountOfPublished(CombinationKind.OneTwo) > 0,
            "Pressured carrier with 4.5 m wall teammate must publish a tight OneTwo contract");
        Assert.True(combos.CountOfContinued(CombinationKind.OneTwo) > 0,
            "Wall teammate must continue the tight OneTwo with a return pass");

        BallContactEvent firstPass = run.Contacts.First(
            c => c.Kind == BallContactKind.Kick && c.PlayerId == 10 && c.IntendedReceiverId == 9);
        BallContactEvent returnPass = run.Contacts.First(
            c => c.Kind == BallContactKind.Kick && c.PlayerId == 9 && c.IntendedReceiverId == 10 && c.Tick > firstPass.Tick);

        float exchangeSeconds = (returnPass.Tick - firstPass.Tick) * Dt;
        Assert.True(exchangeSeconds <= 1.25f,
            $"Tight 4.5 m wall-pass return should be released within <= 1.25 s, took {exchangeSeconds:F2} s");
    }

    [Fact]
    public void HumanShieldPlusPass_PublishesDynamicOneTwo_AndAiWallTeammateReturnsIntoLiveSprint()
    {
        var scenario = new MatchScenario
        {
            Name = "human-give-and-go",
            Seed = 8642UL,
            HumanPlayerId = 10,
            BallPosition = new Vector3(5.35f, BallGeometry.DefaultRadius, 0f),
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = 10
        };

        scenario.Add(new ScenarioPlayer
        {
            Id = 10,
            Team = TeamId.Home,
            Role = TacticalRole.CentralMidfielder,
            ShirtNumber = 10,
            Position = new Vector3(5.0f, 0f, 0.0f),
            FacingXZ = new Vector2(1f, 0f)
        });

        scenario.Add(new ScenarioPlayer
        {
            Id = 9,
            Team = TeamId.Home,
            Role = TacticalRole.Striker,
            ShirtNumber = 9,
            Position = new Vector3(11.0f, 0f, 5.0f),
            FacingXZ = new Vector2(-1f, -0.5f),
            Attributes = new PlayerAttributes { TacticalIQ01 = 0.88f, FootAccuracy01 = 0.88f, FirstTouch01 = 0.88f }
        });

        scenario.Add(MatchScenario.Player(16, TeamId.Away, TacticalRole.DefensiveMidfielder, new Vector3(11f, 0f, -8f), 6));
        scenario.Add(MatchScenario.Player(14, TeamId.Away, TacticalRole.CenterBack, new Vector3(30f, 0f, -6f), 4));
        scenario.Add(MatchScenario.Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(50f, 0f, 0f), 1));
        scenario.Add(MatchScenario.Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, 0f), 1));

        var engine = new MatchSimulationEngine(scenario);
        // Use the engine's actual HumanInputController instance wired by the scenario.
        var activeHuman = Assert.IsType<HumanInputController>(engine.GetController(10));

        // Tick 1: FIFA Classic LB + A (TriggerModifier + GroundPass) aimed toward #9 at (+6, +5).
        activeHuman.MoveStickXZ = Vector2.Normalize(new Vector2(6f, 5f));
        activeHuman.TriggerModifierHeld = true;
        activeHuman.ReleaseChargedKick(KickIntentType.GroundPass, 0.35f);
        engine.StepTick();

        Assert.True(engine.Communication.Combinations.TryGetInitiatorContract(
                TeamId.Home, 10, engine.CurrentTick, out CombinationContract contract),
            "Human LB + Pass (TriggerModifier + A) must publish a OneTwo contract");
        Assert.Equal(CombinationKind.OneTwo, contract.Kind);
        Assert.Equal(9, contract.ReceiverId);
        Assert.True(contract.DynamicReturnLead, "Human OneTwo must enable DynamicReturnLead");
        Assert.Equal(contract.CreatedTick + CombinationCoordinator.TightWallPassDelayTicks, contract.VisibleTick);

        // Human now sprints diagonally forward-left (+X, -Z) into open space; AI #9 must return the ball.
        activeHuman.TriggerModifierHeld = false;
        activeHuman.SprintHeld = true;
        activeHuman.MoveStickXZ = Vector2.Normalize(new Vector2(1f, -0.35f));

        bool sawReturnPass = false;
        for (int tick = 2; tick <= 120; tick++)
        {
            engine.StepTick();
            if (engine.ContactLog.Any(c =>
                c.Kind == BallContactKind.Kick &&
                c.PlayerId == 9 &&
                c.IntendedReceiverId == 10 &&
                c.Tick > 1))
            {
                sawReturnPass = true;
                break;
            }
        }

        Assert.True(sawReturnPass, "AI wall teammate #9 must return the give-and-go ball to the sprinting human #10");
        Assert.True(engine.Communication.Combinations.CountOfContinued(CombinationKind.OneTwo) > 0);
    }

    [Fact]
    public void HumanReactiveCallForPass_WithinWindowWhileSprintingForward_UpgradesToOneTwo()
    {
        var comm = new MatchCommunicationContext();
        var human = new HumanInputController(preMatchDesignatedPlayerId: 10, communication: comm);

        var wallMate = new PerceivedEntity(
            9, TeamId.Home, TacticalRole.Striker, new Vector3(11f, 0f, 4f), Vector3.Zero, 1f);
        var deepOpp = new PerceivedEntity(
            14, TeamId.Away, TacticalRole.CenterBack, new Vector3(30f, 0f, 0f), Vector3.Zero, 1f);

        // Tick 100: ordinary ground pass (without ShieldHeld) to #9.
        var passObs = new FootballerObservation
        {
            SelfId = 10,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CentralMidfielder,
            SelfPosition = new Vector3(5f, 0f, 0f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(5.35f, BallGeometry.DefaultRadius, 0f),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = 10,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 10,
            TacticalAnchorPosition = new Vector3(5f, 0f, 0f),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 100,
            VisiblePlayers = new[] { wallMate, deepOpp },
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };

        human.MoveStickXZ = Vector2.Normalize(new Vector2(6f, 4f));
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.35f);
        FootballerCommand passCmd = human.Decide(passObs, Dt);
        Assert.Equal(9, passCmd.IntendedReceiverId);
        Assert.False(comm.Combinations.HasLiveContract(TeamId.Home, 100));

        // Tick 130 (0.5 s later): #9 controls the ball at (11, 4), human has sprinted ahead to (11.5, 0) and calls for pass.
        var callObs = new FootballerObservation
        {
            SelfId = 10,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CentralMidfielder,
            SelfPosition = new Vector3(11.5f, 0f, 0f),
            SelfVelocity = new Vector3(7.0f, 0f, 0f),
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            PerceivedBallPosition = new Vector3(11f, BallGeometry.DefaultRadius, 4f),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = 9,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 9,
            TacticalAnchorPosition = new Vector3(5f, 0f, 0f),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10.5f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 130,
            VisiblePlayers = new[] { wallMate, deepOpp },
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };
        human.SprintHeld = true;
        human.MoveStickXZ = new Vector2(1f, 0f);
        human.ReleaseChargedKick(KickIntentType.ThroughPass, 0.30f);
        _ = human.Decide(callObs, Dt);

        Assert.True(comm.Combinations.TryGetInitiatorContract(TeamId.Home, 10, 130, out CombinationContract upgraded),
            "Calling for pass while sprinting past the ball within 1.2 s of passing must upgrade to a OneTwo contract");
        Assert.Equal(CombinationKind.OneTwo, upgraded.Kind);
        Assert.Equal(9, upgraded.ReceiverId);
        Assert.True(upgraded.DynamicReturnLead);
    }
}
