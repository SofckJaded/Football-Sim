using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Scenarios;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Regressions for ai91 fixes:
/// 1. Defence positioning (weak-side FB tuck &amp; CB compactness when ball is wide past halfway,
///    goal-side CoverPoint when presser is beaten, CB breakaway leash waiver when non-CBs are beaten).
/// 2. 1v1 breakaway carry (no trailing-defender CloseControl TakeOnDefender hijack, no ShieldBall
///    brake while sprinting, direct goalward carry instead of drifting wide).
/// 3. Goalkeeper catch/hold/release safety (no opponent pressing/tackling KeeperHeld ball, no
///    blocked/backward open-play ground distribution into a nearby attacker, punt release height).
/// </summary>
public sealed class Ai91DefenseBreakawayAndGkHoldTests
{
    private static readonly PitchDimensions Pitch = new();

    [Fact]
    public void WeakSideFullBackTucksIn_EvenWhenWideBallIsInOpponentHalf()
    {
        var teamJobs = new TeamJobCoordinator(Pitch);
        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        var awayFormation = new TeamFormation(TeamId.Away, Pitch);
        List<FootballerState> players = BuildStandardTeam(TeamId.Home, attackDirX: 1f, homeFormation);

        // Simulate wide ball in opponent half (x=+10, z=+22) with attacking-width anchors still wide.
        foreach (FootballerState p in players)
        {
            if (p.Role == TacticalRole.FullBack && p.ShirtNumber == 3)
            {
                p.Position = new Vector3(-16f, 0f, -23f);
                p.TacticalAnchor = new Vector3(-16f, 0f, -22f);
            }
            else if (p.Role == TacticalRole.FullBack && p.ShirtNumber == 2)
            {
                p.Position = new Vector3(-16f, 0f, 21f);
                p.TacticalAnchor = new Vector3(-16f, 0f, 21f);
            }
        }

        FootballerState oppCarrier = MakePlayer(101, 11, TeamId.Away, TacticalRole.Winger,
            new Vector3(10f, 0f, 22f), -Vector2.UnitX);
        players.Add(oppCarrier);

        var ball = new BallState
        {
            Position = new Vector3(10f, 0.11f, 22f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 101
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 101, null);
        var homeBelief = new TeamBelief(TeamId.Home);
        FootballerObservation obs7 = MakeObservation(
            selfId: 7, selfTeam: TeamId.Home, role: TacticalRole.Winger,
            selfPos: new Vector3(11f, 0f, 20f), ballPos: ball.Position, attackDirX: 1f,
            controlState: BallControlState.Controlled, possessingTeam: TeamId.Away, controllingId: 101,
            visible: [new PerceivedEntity(101, TeamId.Away, TacticalRole.Winger, oppCarrier.Position, Vector3.Zero, 1f)]);
        homeBelief.RebuildFromObservations(players, new Dictionary<int, FootballerObservation> { [7] = obs7 });

        teamJobs.Update(
            players, ball, possession,
            possessingTeam: TeamId.Away,
            homeResponderId: 7, awayResponderId: null,
            homeDirX: 1f,
            tick: 60,
            homeProfile: TeamTacticalProfile.PossessionControl,
            awayProfile: TeamTacticalProfile.DirectCounterattack,
            homeOpponents: homeBelief,
            awayOpponents: new TeamBelief(TeamId.Away),
            homeFormation: homeFormation,
            awayFormation: awayFormation);

        FootballerState weakLb = players.Find(p => p.Team == TeamId.Home && p.ShirtNumber == 3)!;
        TeamJobAssignment? lbJob = teamJobs.Get(weakLb.Id);
        Assert.NotNull(lbJob);
        Assert.Equal(TacticalJob.DefensiveLine, lbJob.Value.Job);
        Assert.True(MathF.Abs(lbJob.Value.Anchor.Z) <= 16.5f + 0.01f,
            $"Expected weak-side LB to tuck inside 16.5 m for a wide ball at z=+22 m, got z={lbJob.Value.Anchor.Z:F2}");
    }

    [Fact]
    public void CoverPoint_StaysGoalSideOfCarrier_WhenPresserIsBeatenAheadOfBall()
    {
        var selfPos = new Vector3(5f, 0f, 5f);
        var carrierPos = new Vector3(10f, 0f, 20f);
        var presserPos = new Vector3(16f, 0f, 20f);
        var visible = new List<PerceivedEntity>
        {
            new(101, TeamId.Away, TacticalRole.Winger, carrierPos, new Vector3(-3f, 0f, 0f), 1f),
            new(7, TeamId.Home, TacticalRole.Winger, presserPos, Vector3.Zero, 1f)
        };
        FootballerObservation obs = MakeObservation(
            selfId: 6, selfTeam: TeamId.Home, role: TacticalRole.DefensiveMidfielder,
            selfPos: selfPos, ballPos: carrierPos, attackDirX: 1f,
            controlState: BallControlState.Controlled, possessingTeam: TeamId.Away, controllingId: 101,
            visible: visible, job: TacticalJob.CoverDefender);

        var situation = new PressSituation(
            HasCarrier: true, CarrierId: 101,
            CarrierXZ: new Vector2(carrierPos.X, carrierPos.Z), CarrierVelocityXZ: new Vector2(-3f, 0f),
            PresserId: 7, PresserXZ: new Vector2(presserPos.X, presserPos.Z),
            IsPresser: false, IsSupport: false, IsCover: true,
            HasCoverBehind: true, BypassRisk01: 0.5f, Danger01: 0.4f, Urgency01: 0.4f,
            Evidence: PressEvidence.None);

        Vector2 cover = PressPolicy.CoverPoint(obs, situation, Pitch);
        Vector2 goalSide = PressPolicy.GoalSideXZ(situation.CarrierXZ, obs, Pitch);
        float goalSideProgress = Vector2.Dot(cover - situation.CarrierXZ, goalSide);
        Assert.True(goalSideProgress > 2.0f,
            $"CoverPoint must sit goal-side of the carrier even when presser is beaten, got ({cover.X:F1},{cover.Y:F1}) progress={goalSideProgress:F2}");
    }

    [Fact]
    public void CenterBackStepsOutToPress_WhenFullBackIsBeatenOnDeepBreakaway()
    {
        var election = new BallResponderElection(Pitch);
        var formation = new TeamFormation(TeamId.Home, Pitch);
        var players = new List<FootballerState>
        {
            MakePlayer(1, 1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, 0f), Vector2.UnitX),
            // Beaten LB chasing 8 m behind carrier at (-22, -11)
            MakePlayer(3, 3, TeamId.Home, TacticalRole.FullBack, new Vector3(-22f, 0f, -11f), -Vector2.UnitX,
                anchor: new Vector3(-20f, 0f, -14f)),
            // Goal-side LCB at (-32, -8), 7.6 m from carrier — only defender who can stop 1v1
            MakePlayer(5, 5, TeamId.Home, TacticalRole.CenterBack, new Vector3(-32f, 0f, -8f), -Vector2.UnitX,
                anchor: new Vector3(-20f, 0f, -6f)),
            // Away winger clean through at (-30, -15) moving toward Home goal (-X)
            MakePlayer(18, 7, TeamId.Away, TacticalRole.Winger, new Vector3(-30f, 0f, -15f), -Vector2.UnitX,
                velocity: new Vector3(-8.5f, 0f, 1.0f))
        };
        formation.AssignFromShirts(players, 11);

        var ball = new BallState
        {
            Position = new Vector3(-30.5f, 0.11f, -15f),
            Velocity = new Vector3(-8.5f, 0f, 1.0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 18
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 18, null);
        var lineBand = new DefensiveLineBand(true, -35f, -47.5f, -28f, -20f, 0.2f, 0.3f, 0f, 0.5f, 0, 0, 0, 0, 0, 0, 0, 1, 15f);

        election.Update(players, ball, possession, humanPlayerId: null, homeAttackDirX: 1f,
            homeTrapPresserId: null, awayTrapPresserId: null, homeLineBand: lineBand, homeFormation: formation);

        Assert.Equal(5, election.GetResponder(TeamId.Home));
    }

    [Fact]
    public void BreakawayCarrier_SprintsAtGoal_WithoutTrailingTakeOnHijackOrShieldBrake()
    {
        var ai = new TacticalUtilityAiController(Pitch);
        // Away #7 RW attacking -X, clean through 1v1 at (-34, -13.5), Home #5 chasing behind at (-30, -8).
        var selfPos = new Vector3(-34f, 0f, -13.5f);
        var visible = new List<PerceivedEntity>
        {
            new(5, TeamId.Home, TacticalRole.CenterBack, new Vector3(-30f, 0f, -8f), new Vector3(-7.5f, 0f, -1.5f), 1f),
            new(3, TeamId.Home, TacticalRole.FullBack, new Vector3(-26f, 0f, -11.5f), new Vector3(-8.0f, 0f, -1.0f), 1f),
            new(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, -1.5f), Vector3.Zero, 1f)
        };
        FootballerObservation obs = MakeObservation(
            selfId: 18, selfTeam: TeamId.Away, role: TacticalRole.Winger,
            selfPos: selfPos, ballPos: new Vector3(-34.4f, 0.11f, -13.4f), attackDirX: -1f,
            controlState: BallControlState.Controlled, possessingTeam: TeamId.Away, controllingId: 18,
            visible: visible, velocity: new Vector3(-8.5f, 0f, 1.0f));

        FootballerCommand cmd = ai.Decide(obs, SimConstants.FixedDeltaTime);

        Assert.Equal("DriveWithBall", ai.LastSelected.ActionName);
        Assert.True(cmd.Sprint, "Breakaway 1v1 carrier must sprint forward");
        Assert.False(cmd.ShieldBall, "Sprinting breakaway carrier must not apply ShieldBall speed brake");
        Assert.True(cmd.DesiredMoveDirectionXZ.X < -0.70f,
            $"Expected strong forward (-X) carry, got ({cmd.DesiredMoveDirectionXZ.X:F2},{cmd.DesiredMoveDirectionXZ.Y:F2})");
        Assert.True(cmd.DesiredMoveDirectionXZ.Y >= 0.0f,
            $"Expected goalward (+Z inward) carry rather than drifting top (-Z), got ({cmd.DesiredMoveDirectionXZ.X:F2},{cmd.DesiredMoveDirectionXZ.Y:F2})");
    }

    [Fact]
    public void KeeperHeldBall_OpponentsRespectHold_AndNeverTackleOrScoreOffRelease()
    {
        // 1. Unit checks: BallResponderElection, PressPolicy.ShouldCommitTackle, TacticalUtilityAiController
        var election = new BallResponderElection(Pitch);
        var gkPos = new Vector3(-42f, 0f, 1f);
        var stPos = new Vector3(-41.2f, 0f, 1.2f);
        var players = new List<FootballerState>
        {
            MakePlayer(1, 1, TeamId.Home, TacticalRole.Goalkeeper, gkPos, Vector2.UnitX),
            MakePlayer(20, 9, TeamId.Away, TacticalRole.Striker, stPos, -Vector2.UnitX)
        };
        var ball = new BallState
        {
            Position = new Vector3(gkPos.X + 0.3f, 1.05f, gkPos.Z),
            HeldByPlayerId = 1,
            HoldKind = BallHoldKind.KeeperHands,
            HeldReleaseDelaySeconds = BallContactRules.KeeperHoldSeconds,
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 1
        };
        var possession = new BallPossessionSnapshot(BallControlState.KeeperHeld, TeamId.Home, 1, null);

        election.Update(players, ball, possession, humanPlayerId: null);
        Assert.Null(election.GetResponder(TeamId.Away));

        FootballerObservation stObs = MakeObservation(
            selfId: 20, selfTeam: TeamId.Away, role: TacticalRole.Striker,
            selfPos: stPos, ballPos: ball.Position, attackDirX: -1f,
            controlState: BallControlState.KeeperHeld, possessingTeam: TeamId.Home, controllingId: 1,
            visible: [new PerceivedEntity(1, TeamId.Home, TacticalRole.Goalkeeper, gkPos, Vector3.Zero, 1f)],
            isPrimaryResponder: true);

        Assert.False(PressPolicy.ShouldCommitTackle(
            stObs, PressPolicy.BuildSituation(stObs, Pitch),
            new Vector2(stPos.X, stPos.Z), new Vector2(ball.Position.X, ball.Position.Z), 0.9f, Pitch));

        var ai = new TacticalUtilityAiController(Pitch);
        FootballerCommand stCmd = ai.Decide(stObs, SimConstants.FixedDeltaTime);
        Assert.Equal("RespectKeeperHold", ai.LastSelected.ActionName);
        Assert.False(stCmd.RequestTackle);
        Assert.True(stCmd.DesiredMoveDirectionXZ.X > 0.3f,
            $"Striker must back off away from holding keeper (+X), got ({stCmd.DesiredMoveDirectionXZ.X:F2},{stCmd.DesiredMoveDirectionXZ.Y:F2})");

        // 2. Full-simulation scenario: GK holds ball near penalty spot with striker right beside him
        //    and CB behind him near the 6-yard box. Striker backs off and never scores off the release.
        var scenario = new MatchScenario
        {
            Name = "GK_Held_Under_Striker_Pressure",
            Seed = 910301UL,
            BallSetup = ScenarioBallSetup.KeeperHeld,
            BallPosition = new Vector3(-41.5f, 1.05f, 0.5f),
            BallVelocity = Vector3.Zero,
            BallOwnerPlayerId = 1,
            BallLastTouchedByTeam = TeamId.Home,
            Players =
            {
                new ScenarioPlayer { Id = 1, ShirtNumber = 1, Team = TeamId.Home, Role = TacticalRole.Goalkeeper, Position = new Vector3(-41.5f, 0f, 0.5f), FacingXZ = Vector2.UnitX },
                new ScenarioPlayer { Id = 4, ShirtNumber = 4, Team = TeamId.Home, Role = TacticalRole.CenterBack, Position = new Vector3(-48.0f, 0f, 6.0f), FacingXZ = Vector2.UnitX },
                new ScenarioPlayer { Id = 3, ShirtNumber = 3, Team = TeamId.Home, Role = TacticalRole.FullBack, Position = new Vector3(-36.0f, 0f, -15.0f), FacingXZ = Vector2.UnitX },
                new ScenarioPlayer { Id = 10, ShirtNumber = 10, Team = TeamId.Home, Role = TacticalRole.CentralMidfielder, Position = new Vector3(-25.0f, 0f, -8.0f), FacingXZ = Vector2.UnitX },
                new ScenarioPlayer { Id = 20, ShirtNumber = 9, Team = TeamId.Away, Role = TacticalRole.Striker, Position = new Vector3(-40.7f, 0f, 0.8f), FacingXZ = -Vector2.UnitX },
                new ScenarioPlayer { Id = 12, ShirtNumber = 1, Team = TeamId.Away, Role = TacticalRole.Goalkeeper, Position = new Vector3(50.0f, 0f, 0f), FacingXZ = -Vector2.UnitX }
            }
        };

        var engine = new MatchSimulationEngine(scenario);
        for (int tick = 0; tick < 180; tick++)
            engine.StepTick();

        Assert.Equal(0, engine.Rules.AwayScore);
    }

    private static FootballerState MakePlayer(
        int id, int shirt, TeamId team, TacticalRole role,
        Vector3 position, Vector2 facing,
        Vector3? anchor = null, Vector3 velocity = default) => new()
    {
        Id = id,
        ShirtNumber = shirt,
        Team = team,
        Role = role,
        Position = position,
        Velocity = velocity,
        FacingXZ = facing,
        TacticalAnchor = anchor ?? position,
        Attributes = new PlayerAttributes(),
        Tendencies = PlayerTendencyProfile.ForRole(role),
        LastCommand = FootballerCommand.Idle
    };

    private static List<FootballerState> BuildStandardTeam(TeamId team, float attackDirX, TeamFormation formation)
    {
        var list = new List<FootballerState>(11);
        for (int shirt = 1; shirt <= 11; shirt++)
        {
            (TacticalRole role, float nx, float nz) = TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, 11);
            var pos = new Vector3(nx * Pitch.HalfLength * 0.82f * attackDirX, 0f, nz * Pitch.HalfWidth * 0.6f * attackDirX);
            list.Add(MakePlayer(shirt, shirt, team, role, pos, new Vector2(attackDirX, 0f), pos));
        }
        formation.AssignFromShirts(list, 11);
        return list;
    }

    private static FootballerObservation MakeObservation(
        int selfId, TeamId selfTeam, TacticalRole role,
        Vector3 selfPos, Vector3 ballPos, float attackDirX,
        BallControlState controlState, TeamId? possessingTeam, int? controllingId,
        IReadOnlyList<PerceivedEntity> visible,
        TacticalJob job = TacticalJob.Shape,
        Vector3 velocity = default,
        bool isPrimaryResponder = false) => new()
    {
        SelfId = selfId,
        SelfTeam = selfTeam,
        SelfRole = role,
        SelfPosition = selfPos,
        SelfVelocity = velocity,
        SelfFacingXZ = new Vector2(attackDirX, 0f),
        Stamina01 = 0.95f,
        AvailableToKick = true,
        ControlQuality01 = 1f,
        SelfAttributes = new PlayerAttributes { MaxSprintSpeed = 9.0f, Dribbling01 = 0.88f },
        SelfTendencies = PlayerTendencyProfile.ForRole(role),
        TacticalAnchorPosition = selfPos,
        PerceivedBallPosition = ballPos,
        PerceivedBallVelocity = velocity,
        BallControlState = controlState,
        PossessingTeam = possessingTeam,
        BallControllingPlayerId = controllingId,
        BallLastTouchedByTeam = possessingTeam,
        BallLastTouchedByPlayerId = controllingId,
        VisiblePlayers = visible,
        TeamProfile = TeamTacticalProfile.PossessionControl,
        AttackingDirectionX = attackDirX,
        CurrentMatchPhase = MatchPhase.FirstHalf,
        MatchTimeSeconds = 60f,
        Tick = 3600,
        IsSetPieceTaker = false,
        TacticalJob = job,
        IsDesignatedBallResponder = isPrimaryResponder
    };
}
