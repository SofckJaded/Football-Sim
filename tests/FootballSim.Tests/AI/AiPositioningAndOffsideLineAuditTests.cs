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
/// Regression tests for <c>docs/AI_POSITIONING_AND_OFFSIDE_LINE_AUDIT.md</c> (§8):
/// <list type="number">
/// <item>Flat offside line invariant (&lt;= 1.5 m target spread among <see cref="TacticalJob.DefensiveLine"/> players).</item>
/// <item>CB depth leash under mid-block (including tick 1 of a turnover).</item>
/// <item>CB <see cref="TacticalJob.ProtectGap"/> wide-vacancy discipline (|Z| &lt;= 12 m, depth &lt;= band.ProjX).</item>
/// <item>Team-wide corridor retention and zero <see cref="TeamFormation.Reassignments"/>.</item>
/// </list>
/// </summary>
public sealed class AiPositioningAndOffsideLineAuditTests
{
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState Player(
        int id,
        TeamId team,
        TacticalRole role,
        Vector3 position,
        int shirtNumber = 0) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = shirtNumber > 0 ? shirtNumber : id % 100,
            Role = role,
            Position = position,
            Velocity = Vector3.Zero,
            FacingXZ = new Vector2(team == TeamId.Home ? 1f : -1f, 0f),
            TacticalAnchor = position,
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    private static List<FootballerState> CreateStandardEleven(TeamId team, float attackDirX) =>
        new()
        {
            Player(team == TeamId.Home ? 1 : 12, team, TacticalRole.Goalkeeper, new Vector3(-48f * attackDirX, 0f, 0f), 1),
            Player(team == TeamId.Home ? 2 : 13, team, TacticalRole.FullBack, new Vector3(-25f * attackDirX, 0f, 22f * attackDirX), 2),
            Player(team == TeamId.Home ? 3 : 14, team, TacticalRole.FullBack, new Vector3(-25f * attackDirX, 0f, -22f * attackDirX), 3),
            Player(team == TeamId.Home ? 4 : 15, team, TacticalRole.CenterBack, new Vector3(-26f * attackDirX, 0f, 8f * attackDirX), 4),
            Player(team == TeamId.Home ? 5 : 16, team, TacticalRole.CenterBack, new Vector3(-26f * attackDirX, 0f, -8f * attackDirX), 5),
            Player(team == TeamId.Home ? 6 : 17, team, TacticalRole.DefensiveMidfielder, new Vector3(-16f * attackDirX, 0f, 0f), 6),
            Player(team == TeamId.Home ? 7 : 18, team, TacticalRole.Winger, new Vector3(12f * attackDirX, 0f, 22f * attackDirX), 7),
            Player(team == TeamId.Home ? 8 : 19, team, TacticalRole.CentralMidfielder, new Vector3(-12f * attackDirX, 0f, 10f * attackDirX), 8),
            Player(team == TeamId.Home ? 9 : 20, team, TacticalRole.Striker, new Vector3(14f * attackDirX, 0f, 0f), 9),
            Player(team == TeamId.Home ? 10 : 21, team, TacticalRole.CentralMidfielder, new Vector3(-12f * attackDirX, 0f, -10f * attackDirX), 10),
            Player(team == TeamId.Home ? 11 : 22, team, TacticalRole.Winger, new Vector3(12f * attackDirX, 0f, -22f * attackDirX), 11)
        };

    [Fact]
    [Trait("Category", "Slow")]
    public void FlatOffsideLineInvariant_LineTargetsStayWithinOneAndHalfMetres_AndLowBodySpread()
    {
        StandardElevenSoakMetrics m = StandardElevenSoakCache.Get();

        Assert.True(m.LineGroupSamples > 50, $"Expected > 50 multi-defender line samples, got {m.LineGroupSamples}");
        Assert.True(m.CbPairSamples > 30, $"Expected > 30 CB pair line samples, got {m.CbPairSamples}");
        Assert.True(m.WorstTargetSpread <= 1.5f,
            $"DefensiveLine target spread reached {m.WorstTargetSpread:F2} m (limit <= 1.50 m)");
        Assert.True(m.MeanBodySpread <= 5.0,
            $"Mean DefensiveLine body-to-band spread was {m.MeanBodySpread:F2} m (limit <= 5.00 m)");
        Assert.True(m.MeanCbPairSpread <= 2.75,
            $"Mean CB-to-CB DefensiveLine flatness gap was {m.MeanCbPairSpread:F2} m (limit <= 2.75 m)");
    }

    [Fact]
    public void CenterBackDepthLeash_UnderMidBlock_HoldsOnTurnoverTickOne()
    {
        // Build an immediate turnover scenario in mid-block: Home has the ball, then loses it at (-10, 0)
        // with midfielders within 18 m and CBs sitting at -26 m.
        var scenario = new MatchScenario
        {
            Name = "mid-block turnover tick 1 leash",
            Seed = 424242UL,
            BallPosition = new Vector3(-10f, 0f, 0f),
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = 208
        };

        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        // Place Away #208 (CM) at (-10, 0) with the ball, Home DM/CMs within 12 m, Home CBs at -26 m.
        away.Find(p => p.Id == 19)!.Position = new Vector3(-10f, 0f, 0f);
        home.Find(p => p.Id == 6)!.Position = new Vector3(-16f, 0f, 2f);
        home.Find(p => p.Id == 8)!.Position = new Vector3(-12f, 0f, 8f);
        home.Find(p => p.Id == 10)!.Position = new Vector3(-12f, 0f, -8f);

        foreach (FootballerState p in home)
        {
            int id = p.Id;
            scenario.Add(MatchScenario.Player(id, TeamId.Home, p.Role, p.Position, p.ShirtNumber));
        }
        foreach (FootballerState p in away)
        {
            int id = p.Id == 19 ? 208 : 200 + p.ShirtNumber;
            scenario.Add(MatchScenario.Player(id, TeamId.Away, p.Role, p.Position, p.ShirtNumber));
        }

        // Start with Home seeded in possession, then let tick 1 observe Away #208 controlling the ball (turnover!).
        var engine = new MatchSimulationEngine(scenario);
        engine.Tactics.SeedPossession(TeamId.Home, homeAttackDirX: 1f, ballX: -10f);
        engine.Tactics.UpdateTeamAnchors(engine.Players, engine.Ball, homeAttackDirX: 1f);

        // Tick 1: immediate turnover from Home Attacking -> Home Defending.
        engine.StepTick();

        DefensiveLineBand band = engine.TeamJobs.LineBandOf(TeamId.Home);
        Assert.True(band.IsValid, "Home must have a valid DefensiveLineBand on turnover tick 1");

        foreach (int cbId in new[] { 4, 5 })
        {
            TeamJobAssignment? duty = engine.TeamJobs.Get(cbId);
            Assert.NotNull(duty);
            Assert.NotEqual(TacticalJob.Presser, duty!.Value.Job);
            Assert.NotEqual(TacticalJob.ProtectGap, duty.Value.Job);
            Assert.NotEqual(TacticalJob.CoverDefender, duty.Value.Job);

            FootballerObservation? obs = engine.GetLastObservation(cbId);
            Assert.NotNull(obs);
            Assert.NotEqual(cbId, obs!.SupportPresserPlayerId);
            Assert.True(duty.Value.Anchor.X <= band.ProjX + 3.0f,
                $"CB #{cbId} assigned {duty.Value.Job} at X={duty.Value.Anchor.X:F1} m forward of band.ProjX+3 ({band.ProjX + 3.0f:F1} m)");
        }
    }

    [Fact]
    public void CenterBackProtectGap_WideFullBackVacancy_RespectsCentralCorridorAndLineDepth()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        var all = new List<FootballerState>();
        all.AddRange(home);
        all.AddRange(away);

        // Away winger has the ball on Home's left touchline (-10, -28).
        FootballerState carrier = away.Find(p => p.Id == 18)!;
        carrier.Position = new Vector3(-10f, 0f, -28f);

        // Home LB (#3) stepped >= 7 m out of his kickoff slot (-19.7, -24.5) to press.
        FootballerState lb = home.Find(p => p.Id == 3)!;
        lb.Position = new Vector3(-11f, 0f, -27f);
        // Home DM (#6) is too far on the opposite side (> 20 m from LB slot) so LCB (#5) is the nearest bidder.
        FootballerState dm = home.Find(p => p.Id == 6)!;
        dm.Position = new Vector3(-10f, 0f, 10f);
        FootballerState lcb = home.Find(p => p.Id == 5)!;
        lcb.Position = new Vector3(-28f, 0f, -9f);

        var ball = new BallState
        {
            Position = new Vector3(-10f, BallGeometry.DefaultRadius, -28f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        var coordinator = new TeamJobCoordinator(Pitch);
        coordinator.Update(
            all, ball, possession, TeamId.Away,
            homeResponderId: lb.Id, awayResponderId: carrier.Id,
            homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl,
            TeamBelief.FromTruth(TeamId.Home, all), TeamBelief.FromTruth(TeamId.Away, all),
            tactics.HomeFormation, tactics.AwayFormation,
            tactics.HomeContext, tactics.AwayContext);

        DefensiveLineBand band = coordinator.LineBandOf(TeamId.Home);
        Assert.True(band.IsValid);

        TeamJobAssignment? lcbDuty = coordinator.Get(lcb.Id);
        Assert.NotNull(lcbDuty);
        Assert.True(MathF.Abs(lcbDuty!.Value.Anchor.Z) <= 12.01f,
            $"LCB {lcbDuty.Value.Job} target Z={lcbDuty.Value.Anchor.Z:F1} m left the central corridor (|Z| <= 12 m)");
        Assert.True(lcbDuty.Value.Anchor.X <= band.ProjX + 1.0f,
            $"LCB {lcbDuty.Value.Job} target X={lcbDuty.Value.Anchor.X:F1} m stepped ahead of band.ProjX ({band.ProjX:F1} m)");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void TeamWideCorridorRetention_TenMinuteMatch_ZeroReassignmentsAndLowWrongFlankTime()
    {
        StandardElevenSoakMetrics m = StandardElevenSoakCache.Get();

        Assert.Equal(0, m.HomeFormationReassignments);
        Assert.Equal(0, m.AwayFormationReassignments);
        Assert.True(m.WideSamples > 100);

        double wrongFlankRate = (double)m.WrongFlankSamples / m.WideSamples;
        Assert.True(wrongFlankRate < 0.05,
            $"Wide/CB wrong-flank rate (> 4 m across centerline) was {wrongFlankRate:P2} (limit < 5%)");
    }

    [Fact]
    public void CenterBackDepthLeash_MidfieldBall_DoesNotWaiveEightMetrePressWhenMidfielderIsBeaten()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);

        // Carrier at X = -12 (ahead of band.ProjX ~ -24 m + 4.5 m), DM momentarily beaten 1.5 m ball-side.
        FootballerState carrier = away.Find(p => p.Id == 20)!;
        carrier.Position = new Vector3(-12f, 0f, 0f);
        home.Find(p => p.Id == 6)!.Position = new Vector3(-10.5f, 0f, 0f);
        // Goal-side CB stands 8 m away at -20 m; CMs sit 8.5 m away -> CB leash must NOT be waived at 8 m.
        home.Find(p => p.Id == 4)!.Position = new Vector3(-20f, 0f, 3f);
        home.Find(p => p.Id == 5)!.Position = new Vector3(-24f, 0f, -6f);
        home.Find(p => p.Id == 8)!.Position = new Vector3(-12f, 0f, 8.5f);
        home.Find(p => p.Id == 10)!.Position = new Vector3(-12f, 0f, -8.5f);

        var all = new List<FootballerState>(home.Count + away.Count);
        all.AddRange(home);
        all.AddRange(away);

        var ball = new BallState
        {
            Position = new Vector3(-12f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        DefensiveLineBand band = DefensiveLineModel.Evaluate(
            TeamId.Home, all, ball, possession, TeamBelief.FromTruth(TeamId.Home, all),
            TeamTacticalProfile.PossessionControl, 1f, Pitch);

        var election = new BallResponderElection(Pitch);
        election.Update(
            all, ball, possession, humanPlayerId: null, homeAttackDirX: 1f,
            homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: band, awayLineBand: DefensiveLineBand.None,
            homeFormation: tactics.HomeFormation, awayFormation: tactics.AwayFormation);

        int? electedHome = election.GetResponder(TeamId.Home);
        Assert.NotNull(electedHome);
        FootballerState electedPlayer = home.Find(p => p.Id == electedHome!.Value)!;
        Assert.NotEqual(TacticalRole.CenterBack, electedPlayer.Role);
    }
}
