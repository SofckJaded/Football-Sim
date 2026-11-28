using System;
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
/// AI Defense Hotfix regressions (ai75-rs1: H1 1v1 containment &amp; flank cover override,
/// H2 anti-run-away defensive intercept, H3 back-line CB/FB positional leash).
/// </summary>
public sealed class DefenseHotfixAi75Tests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState Player(
        int id,
        TeamId team,
        TacticalRole role,
        Vector3 position,
        Vector3? anchor = null,
        Vector3? velocity = null,
        Vector2? facing = null) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = id % 100,
            Role = role,
            Position = position,
            Velocity = velocity ?? Vector3.Zero,
            FacingXZ = facing ?? new Vector2(team == TeamId.Home ? 1f : -1f, 0f),
            TacticalAnchor = anchor ?? position,
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    [Fact]
    public void GoalSideFullBack_AgainstSprintingWinger_ContainsWithVelocityMatchInsteadOfDivingPast()
    {
        // Home defends -X (-52.5); fast Away winger at (-10, +24) sprints toward -X; goal-side Home RB 4 m ahead at (-14, +23).
        var visible = new List<PerceivedEntity>
        {
            new(207, TeamId.Away, TacticalRole.Winger,
                new Vector3(-10f, 0f, 24f), new Vector3(-8.0f, 0f, 0f), 1f),
            new(104, TeamId.Home, TacticalRole.CenterBack,
                new Vector3(-22f, 0f, 8f), Vector3.Zero, 1f)
        };

        var obs = new FootballerObservation
        {
            SelfId = 102,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.FullBack,
            SelfPosition = new Vector3(-14f, 0f, 23f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            IsSetPieceTaker = false,
            PerceivedBallPosition = new Vector3(-10.3f, BallGeometry.DefaultRadius, 24f),
            PerceivedBallVelocity = new Vector3(-8.0f, 0f, 0f),
            PossessingTeam = TeamId.Away,
            BallLastTouchedByPlayerId = 207,
            BallLastTouchedByTeam = TeamId.Away,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 207,
            TacticalAnchorPosition = new Vector3(-18f, 0f, 22f),
            TacticalJob = TacticalJob.Presser,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 15f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            Tick = 900,
            IsDesignatedBallResponder = true,
            BallResponderPlayerId = 102,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.FullBack),
            SelfAttributes = new PlayerAttributes(),
            TeamTurnover = TurnoverSituation.None with { Response = TurnoverResponse.DelayRecover }
        };

        var ai = new TacticalUtilityAiController(Pitch);
        FootballerCommand cmd = ai.Decide(obs, Dt);

        Assert.Equal("DelayCarrier", ai.LastSelected.ActionName);
        Assert.True(ai.LastSelected.TargetXZ is Vector3 target && target.X < -10f - 1.5f,
            $"containment target must be goal-side of carrier (-10.0), got {ai.LastSelected.TargetXZ}");
        Assert.True(cmd.DesiredMoveDirectionXZ.X < 0f,
            $"RB must move goal-side (-X) matching carrier velocity instead of diving upfield (+X), got move=({cmd.DesiredMoveDirectionXZ.X:F2},{cmd.DesiredMoveDirectionXZ.Y:F2})");

        // Live 90-tick scenario: sprinting Away winger toward -X goal against goal-side Home RB & inside CB cover.
        var scenario = new MatchScenario
        {
            Name = "h1-rb-contain-winger",
            Seed = 7501UL,
            BallPosition = new Vector3(-10.35f, BallGeometry.DefaultRadius, 24f),
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = 207,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        };
        scenario.Add(MatchScenario.Player(207, TeamId.Away, TacticalRole.Winger, new Vector3(-10f, 0f, 24f), 7)
            .WithController(new FixedCommandController(ScenarioCommands.Move(new Vector2(-1f, 0f), sprint: true), "sprinting winger")));
        scenario.Add(new ScenarioPlayer
        {
            Id = 102, Team = TeamId.Home, Role = TacticalRole.FullBack, ShirtNumber = 2,
            Position = new Vector3(-14f, 0f, 23f), FacingXZ = new Vector2(1f, 0f)
        });
        scenario.Add(new ScenarioPlayer
        {
            Id = 104, Team = TeamId.Home, Role = TacticalRole.CenterBack, ShirtNumber = 4,
            Position = new Vector3(-22f, 0f, 8f), FacingXZ = new Vector2(1f, 0f)
        });

        ScenarioRunResult run = ScenarioRunner.Run(scenario, ticks: 90, traceDecisions: false);
        FootballerState winger = run.Player(207);
        FootballerState rb = run.Player(102);
        bool awayWonGoalSide = rb.Position.X <= winger.Position.X + 1.0f;
        bool homeWonBall = run.Engine.Possession.PossessionTeam == TeamId.Home;
        Assert.True(awayWonGoalSide || homeWonBall,
            $"RB must stay goal-side or win the ball during 90 ticks: RB X={rb.Position.X:F2}, winger X={winger.Position.X:F2}, poss={run.Engine.Possession.PossessionTeam}");
    }

    [Fact]
    public void CoverDefenderFullBack_DirectlyAttackedOnOwnFlank_ContainsInsteadOfRetreatingToDistantPresser()
    {
        var visible = new List<PerceivedEntity>
        {
            // Midfield presser 16 m away from carrier; flank winger carries 5 m ball-side of RB.
            new(207, TeamId.Away, TacticalRole.Winger,
                new Vector3(-10f, 0f, 24f), new Vector3(-6.0f, 0f, 0f), 1f),
            new(106, TeamId.Home, TacticalRole.DefensiveMidfielder,
                new Vector3(4f, 0f, 12f), Vector3.Zero, 1f)
        };

        var obs = new FootballerObservation
        {
            SelfId = 102,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.FullBack,
            SelfPosition = new Vector3(-15f, 0f, 23f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            IsSetPieceTaker = false,
            PerceivedBallPosition = new Vector3(-10.3f, BallGeometry.DefaultRadius, 24f),
            PerceivedBallVelocity = new Vector3(-6.0f, 0f, 0f),
            PossessingTeam = TeamId.Away,
            BallLastTouchedByPlayerId = 207,
            BallLastTouchedByTeam = TeamId.Away,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 207,
            TacticalAnchorPosition = new Vector3(-20f, 0f, 20f),
            TacticalJob = TacticalJob.CoverDefender,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 15f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            Tick = 900,
            IsDesignatedBallResponder = false,
            BallResponderPlayerId = 106,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.FullBack),
            SelfAttributes = new PlayerAttributes(),
            TeamTurnover = TurnoverSituation.None with { Response = TurnoverResponse.DelayRecover }
        };

        var ai = new TacticalUtilityAiController(Pitch);
        FootballerCommand cmd = ai.Decide(obs, Dt);

        Assert.Equal("DelayCarrier", ai.LastSelected.ActionName);
        Assert.True(Vector2.Dot(cmd.DesiredFacingDirectionXZ, new Vector2(4.7f, 1f)) > 0.7f,
            $"RB must face the attacking winger instead of retreating behind midfield presser, facing=({cmd.DesiredFacingDirectionXZ.X:F2},{cmd.DesiredFacingDirectionXZ.Y:F2})");
    }

    [Fact]
    public void DefendingPresser_AheadOfIncomingBadPass_MeetsBallInsteadOfRunningAway()
    {
        Vector2 ballDir = Vector2.Normalize(new Vector2(1f, 1f));
        Vector2 ballXZ = new(0f, 0f);
        Vector2 ballVelXZ = ballDir * 13f;
        // Defender 5 m downrange and 1.2 m perpendicular off the ray, facing slightly angled from the ball.
        Vector2 perpDir = new(-ballDir.Y, ballDir.X);
        Vector2 defXZ = ballXZ + ballDir * 5.0f + perpDir * 1.2f;

        var obs = new FootballerObservation
        {
            SelfId = 206,
            SelfTeam = TeamId.Away,
            SelfRole = TacticalRole.DefensiveMidfielder,
            SelfPosition = new Vector3(defXZ.X, 0f, defXZ.Y),
            SelfVelocity = new Vector3(0.5f, 0f, 0.5f),
            SelfFacingXZ = ballDir,
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            IsSetPieceTaker = false,
            PerceivedBallPosition = new Vector3(ballXZ.X, BallGeometry.DefaultRadius, ballXZ.Y),
            PerceivedBallVelocity = new Vector3(ballVelXZ.X, 0f, ballVelXZ.Y),
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = 108,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.InFlightPass,
            BallControllingPlayerId = null,
            IntendedReceiverId = 109,
            TacticalAnchorPosition = new Vector3(defXZ.X, 0f, defXZ.Y),
            TacticalJob = TacticalJob.Presser,
            AttackingDirectionX = -1f,
            MatchTimeSeconds = 20f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            Tick = 1200,
            IsDesignatedBallResponder = true,
            BallResponderPlayerId = 206,
            VisiblePlayers = new List<PerceivedEntity>
            {
                // Intended attacker missed / sits well behind the ball, away from the interception lane.
                new(109, TeamId.Home, TacticalRole.Striker,
                    new Vector3(-5f, 0f, -5f), Vector3.Zero, 1f)
            },
            TeamProfile = TeamTacticalProfile.DirectCounterattack,
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.DefensiveMidfielder),
            SelfAttributes = new PlayerAttributes()
        };

        var ai = new TacticalUtilityAiController(Pitch);
        FootballerCommand cmd = ai.Decide(obs, Dt);

        Assert.True(ai.LastSelected.TargetXZ.HasValue);
        Vector2 targetXZ = new(ai.LastSelected.TargetXZ!.Value.X, ai.LastSelected.TargetXZ.Value.Z);
        float targetAlong = Vector2.Dot(targetXZ - ballXZ, ballDir);
        float defenderAlong = Vector2.Dot(defXZ - ballXZ, ballDir);
        Assert.True(targetAlong <= defenderAlong + 2.5f,
            $"interceptor must not chase behind himself downrange (targetAlong={targetAlong:F2}, defenderAlong={defenderAlong:F2})");
        Assert.True(Vector2.Dot(cmd.DesiredMoveDirectionXZ, Vector2.Normalize(ballXZ - defXZ)) >= -0.15f,
            $"interceptor must move to cut across/meet ball rather than running away, move=({cmd.DesiredMoveDirectionXZ.X:F2},{cmd.DesiredMoveDirectionXZ.Y:F2})");

        // Live 60-tick run: defender meets and touches the bad opponent pass.
        var scenario = new MatchScenario
        {
            Name = "h2-intercept-bad-pass",
            Seed = 7502UL,
            BallPosition = new Vector3(ballXZ.X, BallGeometry.DefaultRadius, ballXZ.Y),
            BallVelocity = new Vector3(ballVelXZ.X, 0f, ballVelXZ.Y),
            BallSetup = ScenarioBallSetup.Loose
        };
        scenario.Add(new ScenarioPlayer
        {
            Id = 206, Team = TeamId.Away, Role = TacticalRole.DefensiveMidfielder, ShirtNumber = 6,
            Position = new Vector3(defXZ.X, 0f, defXZ.Y), FacingXZ = ballDir
        });
        scenario.Add(MatchScenario.Player(109, TeamId.Home, TacticalRole.Striker, new Vector3(-6f, 0f, -6f), 9)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(), "passer")));

        ScenarioRunResult run = ScenarioRunner.Run(scenario, ticks: 60, traceDecisions: false);
        Assert.Contains(run.Contacts, c => c.PlayerId == 206);
    }

    [Fact]
    public void CenterBackInBackLine_DoesNotAbandonLineToPressMidfieldCarrier_WhenMidfielderIsNearby()
    {
        // Home attacks +X (own goal -52.5). Away carrier at midfield (0, 6).
        // Home CM slightly ball-side at (1.8, 5.5); Home CB anchored at (-18, 4) standing 8 m goal-side at (-8, 5).
        var carrier = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(0f, 0f, 6f));
        var homeCm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(1.8f, 0f, 5.5f));
        var homeCb = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-8f, 0f, 5f),
            anchor: new Vector3(-18f, 0f, 4f));
        var ball = new BallState
        {
            Position = new Vector3(0.3f, BallGeometry.DefaultRadius, 6f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };

        var players = new[] { carrier, homeCm, homeCb };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        var election = new BallResponderElection(Pitch);
        election.Update(players, ball, possession, null, homeAttackDirX: 1f, null, null);

        Assert.Equal(homeCm.Id, election.GetResponder(TeamId.Home));
    }

    [Fact]
    public void CenterBackAlreadyPressedOut_HandsOffToNearbyMidfielder_WhenCarrierMovesToMidfield()
    {
        var carrier = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(-16f, 0f, 0f));
        var homeCb = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-19f, 0f, 0f),
            anchor: new Vector3(-25f, 0f, 0f));
        var homeCm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-2f, 0f, 2f));
        var ball = new BallState
        {
            Position = new Vector3(-16f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var players = new[] { carrier, homeCb, homeCm };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        var election = new BallResponderElection(Pitch);

        // Step 1: carrier deep in final/low zone close to CB -> CB wins Presser.
        election.Update(players, ball, possession, null, homeAttackDirX: 1f, null, null);
        Assert.Equal(homeCb.Id, election.GetResponder(TeamId.Home));

        // Step 2: carrier moves back out to midfield (x = -2) with CM 4 m away and CB trailed behind at -16.
        carrier.Position = new Vector3(-2f, 0f, 0f);
        ball.Position = new Vector3(-2f, BallGeometry.DefaultRadius, 0f);
        homeCb.Position = new Vector3(-12f, 0f, 0f);
        homeCm.Position = new Vector3(1.5f, 0f, 2f);

        election.Update(players, ball, possession, null, homeAttackDirX: 1f, null, null);
        Assert.Equal(homeCm.Id, election.GetResponder(TeamId.Home));
    }

    [Fact]
    public void CenterBack_StillStepsOutOnBreakaway_WhenNoMidfielderIsNearby()
    {
        var carrier = Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-8f, 0f, 0f));
        var homeCb = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-15f, 0f, 0f),
            anchor: new Vector3(-22f, 0f, 0f));
        var farCm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(14f, 0f, 0f)); // 22 m away
        var ball = new BallState
        {
            Position = new Vector3(-8f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var players = new[] { carrier, homeCb, farCm };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        var election = new BallResponderElection(Pitch);

        election.Update(players, ball, possession, null, homeAttackDirX: 1f, null, null);
        Assert.Equal(homeCb.Id, election.GetResponder(TeamId.Home));
    }
}
