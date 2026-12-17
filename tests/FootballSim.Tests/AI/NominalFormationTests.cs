using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Scenarios;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests.AI;

/// <summary>
/// A3.3 — nominal formation ownership.
///
/// The formation used to be a shirt-number lookup executed every time an anchor was written: a player's
/// place was a property of his number, a 3v2 fixture inherited the eleven-a-side slot table, and two
/// players in the same area were only kept apart by their shirts. Ownership is now assigned once, per
/// player id, and only a deliberate act moves it.
/// </summary>
public sealed class NominalFormationTests
{
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState Player(int id, TeamId team, TacticalRole role, int shirt, Vector3 position) => new()
    {
        Id = id,
        Team = team,
        ShirtNumber = shirt,
        Role = role,
        Attributes = new PlayerAttributes(),
        Tendencies = PlayerTendencyProfile.ForRole(role),
        Position = position,
        FacingXZ = new Vector2(1f, 0f)
    };

    private static List<FootballerState> ElevenAtKickoff()
    {
        var players = new List<FootballerState>
        {
            Player(1, TeamId.Home, TacticalRole.Goalkeeper, 1, new Vector3(-48f, 0f, 0f)),
            Player(2, TeamId.Home, TacticalRole.FullBack, 2, new Vector3(-24f, 0f, 24f)),
            Player(3, TeamId.Home, TacticalRole.FullBack, 3, new Vector3(-24f, 0f, -24f)),
            Player(4, TeamId.Home, TacticalRole.CenterBack, 4, new Vector3(-22f, 0f, 9f)),
            Player(5, TeamId.Home, TacticalRole.CenterBack, 5, new Vector3(-22f, 0f, -9f)),
            Player(6, TeamId.Home, TacticalRole.DefensiveMidfielder, 6, new Vector3(-9f, 0f, 0f)),
            Player(7, TeamId.Home, TacticalRole.Winger, 7, new Vector3(16f, 0f, 26f)),
            Player(8, TeamId.Home, TacticalRole.CentralMidfielder, 8, new Vector3(1f, 0f, 11f)),
            Player(9, TeamId.Home, TacticalRole.Striker, 9, new Vector3(21f, 0f, 0f)),
            Player(10, TeamId.Home, TacticalRole.CentralMidfielder, 10, new Vector3(2f, 0f, -11f)),
            Player(11, TeamId.Home, TacticalRole.Winger, 11, new Vector3(16f, 0f, -26f))
        };

        return players;
    }

    [Fact]
    public void TheSquadTemplate_IsReadOnce_AndNormalPlayNeverRewritesIt()
    {
        List<FootballerState> players = ElevenAtKickoff();
        var formation = new TeamFormation(TeamId.Home, Pitch);

        formation.AssignFromShirts(players, teamSize: 11);

        // The keeper is not an outfield slot (A3.3): eleven players own ten slots.
        Assert.Equal(10, formation.Count);
        Assert.Equal(10, formation.Assignments);
        Assert.Equal(0, formation.Reassignments);

        // A minute of normal play: every player near enough to the slot he owns, so nothing is a
        // mismatch and the formation is untouched.
        for (int tick = 1; tick <= 600; tick++)
        {
            foreach (FootballerState player in players)
            {
                formation.TryGetWorldAnchor(player.Id, 1f, out Vector3 slot);
                player.Position = slot + new Vector3(6f, 0f, 4f);
                formation.ReviewMismatch(player, 1f, tick, onOwnDuty: true);
            }
        }

        Assert.Equal(0, formation.Reassignments);
        Assert.Equal(10, formation.Assignments);
    }

    [Fact]
    public void APositionalPerturbation_DoesNotSwapNominalRoles()
    {
        List<FootballerState> players = ElevenAtKickoff();
        var formation = new TeamFormation(TeamId.Home, Pitch);
        formation.AssignFromShirts(players, teamSize: 11);

        FootballerState right = players[3];   // #4, the +Z centre-back
        FootballerState left = players[4];    // #5, the −Z centre-back
        Assert.True(formation.TryGet(right.Id, out NominalSlot rightSlot));
        Assert.True(formation.TryGet(left.Id, out NominalSlot leftSlot));
        Assert.True(rightSlot.NormZ > 0f && leftSlot.NormZ < 0f);

        // The two centre-backs cross over each other by a couple of metres. A role that were derived
        // from position would now hand each man the other's slot.
        for (int tick = 1; tick <= 300; tick++)
        {
            right.Position = new Vector3(-20f + tick * 0.002f, 0f, 6f - tick * 0.02f);
            left.Position = new Vector3(-20f, 0f, -6f + tick * 0.02f);
            formation.ReviewMismatch(right, 1f, tick, onOwnDuty: true);
            formation.ReviewMismatch(left, 1f, tick, onOwnDuty: true);
        }

        Assert.True(formation.TryGet(right.Id, out NominalSlot rightAfter));
        Assert.True(formation.TryGet(left.Id, out NominalSlot leftAfter));
        Assert.Equal(rightSlot, rightAfter);
        Assert.Equal(leftSlot, leftAfter);
        Assert.Equal(0, formation.Reassignments);
    }

    [Fact]
    public void AFixtureOwnsTheShapeItDescribes_NotTheElevenASideTable()
    {
        // build-up-3v2 is a three-a-side home team whose centre-back stands at (−20, −4). The eleven-a-
        // side table would give shirt #4 the slot (−0.55, 0.26) — about (−22.5, +8.8) in the world.
        var engine = new MatchSimulationEngine(ScenarioLibrary.BuildUpThreeVersusTwo());
        TeamFormation formation = engine.Tactics.HomeFormation;

        Assert.Equal(2, formation.Count);   // the keeper holds no outfield slot
        Assert.Equal(2, formation.Assignments);

        foreach (ScenarioPlayer spec in ScenarioLibrary.BuildUpThreeVersusTwo().Players)
        {
            if (spec.Team != TeamId.Home) continue;
            if (spec.Role == TacticalRole.Goalkeeper) continue;
            Assert.True(formation.TryGetWorldAnchor(spec.Id, 1f, out Vector3 anchor));
            Assert.Equal(spec.Position.X, anchor.X, precision: 2);
            Assert.Equal(spec.Position.Z, anchor.Z, precision: 2);
        }

        FootballerState centreBack = engine.Players.First(p => p.Id == ScenarioLibrary.BuildUpHomeCb);
        Assert.True(formation.TryGetWorldAnchor(centreBack.Id, 1f, out Vector3 fixtureSlot));
        Vector3 tableSlot = new(-22.5f, 0f, 8.84f);
        Assert.True(Vector3.Distance(fixtureSlot, tableSlot) > 5f,
            $"fixture slot {fixtureSlot} looks like the eleven-a-side table slot {tableSlot}");
    }

    [Fact]
    public void APersistentStationaryMismatch_MovesOneSlot_OnlyAfterItsWindow()
    {
        var formation = new TeamFormation(TeamId.Home, Pitch);
        FootballerState striker = Player(9, TeamId.Home, TacticalRole.Striker, 9, new Vector3(21f, 0f, 0f));
        var players = new List<FootballerState> { striker };
        formation.AssignFromShirts(players, teamSize: 11);
        Assert.True(formation.TryGet(9, out NominalSlot before));

        // He has been standing 25 m away from the slot he owns. Under the window, nothing moves.
        striker.Position = new Vector3(5f, 0f, -30f);
        for (int tick = 1; tick < 1100; tick++)
            Assert.False(formation.ReviewMismatch(striker, 1f, tick, onOwnDuty: true));

        Assert.Equal(0, formation.Reassignments);
        Assert.True(formation.TryGet(9, out NominalSlot unchanged));
        Assert.Equal(before, unchanged);

        // Past the 20 s window the slot moves — by a bounded step, not a teleport.
        bool moved = false;
        for (int tick = 1100; tick < 1300 && !moved; tick++)
            moved = formation.ReviewMismatch(striker, 1f, tick, onOwnDuty: true);

        Assert.True(moved, "a 20 s stationary mismatch never moved the slot");
        Assert.Equal(1, formation.Reassignments);
        Assert.True(formation.TryGet(9, out NominalSlot after));
        Assert.NotEqual(before, after);
        Assert.True(NominalSlotGap(before, after) <= 0.51f, "the reassignment was not a bounded step");

        // And not again on the next tick: the window restarts.
        Assert.False(formation.ReviewMismatch(striker, 1f, 1301, onOwnDuty: true));
        Assert.Equal(1, formation.Reassignments);
    }

    [Fact]
    public void AContextualDuty_IsNotAMismatch_NoMatterHowLongItLasts()
    {
        var formation = new TeamFormation(TeamId.Home, Pitch);
        FootballerState winger = Player(7, TeamId.Home, TacticalRole.Winger, 7, new Vector3(16f, 0f, 26f));
        formation.AssignFromShirts(new List<FootballerState> { winger }, teamSize: 11);

        // Holding far-side width is a duty somewhere else, not a broken formation.
        winger.Position = new Vector3(16f, 0f, -30f);
        for (int tick = 1; tick <= 5000; tick++)
            Assert.False(formation.ReviewMismatch(winger, 1f, tick, onOwnDuty: false));

        Assert.Equal(0, formation.Reassignments);
    }

    [Fact]
    public void RemovingAPlayer_DropsHisOwnership()
    {
        List<FootballerState> players = ElevenAtKickoff();
        var formation = new TeamFormation(TeamId.Home, Pitch);
        formation.AssignFromShirts(players, teamSize: 11);

        formation.Remove(4);

        Assert.Equal(9, formation.Count);
        Assert.False(formation.TryGet(4, out _));
        Assert.False(formation.TryGetWorldAnchor(4, 1f, out _));
    }

    [Fact]
    public void AttackDirMinusOne_MirrorsLeftAndRightFlanksInWorldZ()
    {
        List<FootballerState> players = ElevenAtKickoff();
        var formation = new TeamFormation(TeamId.Home, Pitch);
        formation.AssignFromShirts(players, teamSize: 11);

        Assert.True(formation.TryGetWorldAnchor(3, +1f, out Vector3 lbPos));
        Assert.True(formation.TryGetWorldAnchor(11, +1f, out Vector3 lwPos));
        Assert.True(formation.TryGetWorldAnchor(2, +1f, out Vector3 rbPos));
        Assert.True(formation.TryGetWorldAnchor(7, +1f, out Vector3 rwPos));

        Assert.True(lbPos.Z < 0f && lwPos.Z < 0f);
        Assert.True(rbPos.Z > 0f && rwPos.Z > 0f);

        Assert.True(formation.TryGetWorldAnchor(3, -1f, out Vector3 lbMirrored));
        Assert.True(formation.TryGetWorldAnchor(11, -1f, out Vector3 lwMirrored));
        Assert.True(formation.TryGetWorldAnchor(2, -1f, out Vector3 rbMirrored));
        Assert.True(formation.TryGetWorldAnchor(7, -1f, out Vector3 rwMirrored));

        Assert.True(lbMirrored.Z > 0f && lwMirrored.Z > 0f, "Left flank must map to +Z when attacking -X.");
        Assert.True(rbMirrored.Z < 0f && rwMirrored.Z < 0f, "Right flank must map to -Z when attacking -X.");
        Assert.Equal(-lbPos.Z, lbMirrored.Z, precision: 3);
        Assert.Equal(-lwPos.Z, lwMirrored.Z, precision: 3);
        Assert.Equal(-rbPos.Z, rbMirrored.Z, precision: 3);
        Assert.Equal(-rwPos.Z, rwMirrored.Z, precision: 3);
    }

    [Theory]
    [InlineData(+1f)]
    [InlineData(-1f)]
    public void AssignFromPositions_RoundTrips_ForBothAttackDirections(float attackDirX)
    {
        var players = new List<FootballerState>
        {
            Player(2, TeamId.Home, TacticalRole.FullBack, 2, new Vector3(-18f * attackDirX, 0f, 20f * attackDirX)),
            Player(3, TeamId.Home, TacticalRole.FullBack, 3, new Vector3(-18f * attackDirX, 0f, -20f * attackDirX)),
            Player(7, TeamId.Home, TacticalRole.Winger, 7, new Vector3(14f * attackDirX, 0f, 24f * attackDirX)),
            Player(11, TeamId.Home, TacticalRole.Winger, 11, new Vector3(14f * attackDirX, 0f, -24f * attackDirX))
        };

        var formation = new TeamFormation(TeamId.Home, Pitch);
        formation.AssignFromPositions(players, attackDirX);

        foreach (FootballerState player in players)
        {
            Assert.True(formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 anchor));
            Assert.Equal(player.Position.X, anchor.X, precision: 2);
            Assert.Equal(player.Position.Z, anchor.Z, precision: 2);
        }

        // Player #3 stood on the team's left flank (-20 * attackDirX), so NormZ is negative in the attacking frame.
        Assert.True(formation.TryGet(3, out NominalSlot lbSlot));
        Assert.True(formation.TryGet(2, out NominalSlot rbSlot));
        Assert.True(lbSlot.NormZ < 0f);
        Assert.True(rbSlot.NormZ > 0f);
    }

    [Fact]
    public void ComputePlayerAnchor_MirrorsFlanksAndDefensiveClamps_WhenAttackingMinusX()
    {
        List<FootballerState> players = ElevenAtKickoff();
        var tactics = new TeamTacticalCoordinator(Pitch, new TeamTacticalProfile(), new TeamTacticalProfile());
        tactics.AssignFormations(players, teamSize: 11, fromPositions: false, homeAttackDirX: -1f);

        // Defending with ball wide on -Z (the team's right flank when facing -X):
        // left-side #3 LB and #11 LW must stay on +Z and respect the +4 m / +2 m defensive clamps.
        var ball = new BallState { Position = new Vector3(20f, 0.11f, -28f) };
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: -1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(players, ball, homeAttackDirX: -1f);

        FootballerState lb = players.First(p => p.ShirtNumber == 3);
        FootballerState lw = players.First(p => p.ShirtNumber == 11);
        FootballerState rb = players.First(p => p.ShirtNumber == 2);
        FootballerState rw = players.First(p => p.ShirtNumber == 7);

        Assert.True(lb.TacticalAnchor.Z >= 4.0f, $"Expected LB anchor Z >= 4.0 when attacking -X, got {lb.TacticalAnchor.Z:F2}");
        Assert.True(lw.TacticalAnchor.Z >= 2.0f, $"Expected LW anchor Z >= 2.0 when attacking -X, got {lw.TacticalAnchor.Z:F2}");
        Assert.True(rb.TacticalAnchor.Z < 0f, $"Expected RB anchor Z < 0 when attacking -X, got {rb.TacticalAnchor.Z:F2}");
        Assert.True(rw.TacticalAnchor.Z < 0f, $"Expected RW anchor Z < 0 when attacking -X, got {rw.TacticalAnchor.Z:F2}");
    }

    [Fact]
    public void KickoffSetup_MirrorsFlanks_ForMinusXAttackingTeam()
    {
        var players = new List<FootballerState>();
        int nextId = 1;
        foreach (TeamId team in new[] { TeamId.Home, TeamId.Away })
        {
            for (int shirt = 1; shirt <= 11; shirt++)
            {
                var (role, _, _) = TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, 11);
                players.Add(Player(nextId++, team, role, shirt, Vector3.Zero));
            }
        }

        var jobs = new TeamJobCoordinator(Pitch);
        var anchors = new Dictionary<int, Vector3>();
        FootballerState homeStriker = players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 9);
        jobs.AssignSetPieceShape(
            players,
            RestartKind.Kickoff,
            TeamId.Home,
            Vector3.Zero,
            homeStriker.Id,
            new Vector3(-0.35f, 0f, 0f),
            homeAttackDirX: +1f,
            new TeamTacticalProfile(),
            new TeamTacticalProfile(),
            tick: 1,
            outAnchors: anchors);

        // Home attacks +X: left flank (#3 LB, #11 LW) at -Z, right flank (#2 RB, #7 RW) at +Z.
        Assert.True(anchors[players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 3).Id].Z < 0f);
        Assert.True(anchors[players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 11).Id].Z < 0f);
        Assert.True(anchors[players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 2).Id].Z > 0f);
        Assert.True(anchors[players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 7).Id].Z > 0f);

        // Away attacks -X: left flank (#3 LB, #11 LW) at +Z, right flank (#2 RB, #7 RW) at -Z.
        Assert.True(anchors[players.First(p => p.Team == TeamId.Away && p.ShirtNumber == 3).Id].Z > 0f);
        Assert.True(anchors[players.First(p => p.Team == TeamId.Away && p.ShirtNumber == 11).Id].Z > 0f);
        Assert.True(anchors[players.First(p => p.Team == TeamId.Away && p.ShirtNumber == 2).Id].Z < 0f);
        Assert.True(anchors[players.First(p => p.Team == TeamId.Away && p.ShirtNumber == 7).Id].Z < 0f);
    }

    [Fact]
    public void TeamJobs_OverlapFarSideWidthAndDefensiveLineZ_MirrorForMinusXAttackingTeam()
    {
        // Away attacks -X (homeDirX = +1f): Away's left flank is +Z (#3 LB, #11 LW) and right flank is -Z (#2 RB, #7 RW).
        var awayPlayers = new List<FootballerState>
        {
            Player(101, TeamId.Away, TacticalRole.Goalkeeper, 1, new Vector3(48f, 0f, 0f)),
            Player(102, TeamId.Away, TacticalRole.FullBack, 2, new Vector3(12f, 0f, -20f)),
            Player(103, TeamId.Away, TacticalRole.FullBack, 3, new Vector3(6f, 0f, 20f)),
            Player(104, TeamId.Away, TacticalRole.CenterBack, 4, new Vector3(22f, 0f, -8f)),
            Player(105, TeamId.Away, TacticalRole.CenterBack, 5, new Vector3(22f, 0f, 8f)),
            Player(106, TeamId.Away, TacticalRole.DefensiveMidfielder, 6, new Vector3(10f, 0f, 0f)),
            Player(107, TeamId.Away, TacticalRole.Winger, 7, new Vector3(-6f, 0f, -22f)),
            Player(108, TeamId.Away, TacticalRole.CentralMidfielder, 8, new Vector3(0f, 0f, -8f)),
            Player(109, TeamId.Away, TacticalRole.Striker, 9, new Vector3(-18f, 0f, 0f)),
            Player(110, TeamId.Away, TacticalRole.CentralMidfielder, 10, new Vector3(0f, 0f, 8f)),
            Player(111, TeamId.Away, TacticalRole.Winger, 11, new Vector3(-8f, 0f, 20f))
        };
        var homeKeeper = Player(1, TeamId.Home, TacticalRole.Goalkeeper, 1, new Vector3(-48f, 0f, 0f));
        var allPlayers = new List<FootballerState>(awayPlayers) { homeKeeper };

        var profile = new TeamTacticalProfile();
        var tactics = new TeamTacticalCoordinator(Pitch, profile, profile);
        tactics.AssignFormations(allPlayers, teamSize: 11, fromPositions: false, homeAttackDirX: +1f);

        // 1. Attacking: Away #11 LW carries on Away's left flank (+Z).
        // FarSideWidth must go to Away's right-flank wide player (#7 RW or #2 RB) on -Z,
        // and Overlap must go to Away's left-flank full-back (#3 LB) on +Z.
        var attackBall = new BallState { Position = new Vector3(-8f, 0.11f, 20f) };
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: +1f, ballX: attackBall.Position.X);
        tactics.UpdateTeamAnchors(allPlayers, attackBall, homeAttackDirX: +1f);

        var jobs = new TeamJobCoordinator(Pitch);
        var awayPossession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 111, null);
        jobs.Update(
            allPlayers,
            attackBall,
            awayPossession,
            TeamId.Away,
            homeResponderId: null,
            awayResponderId: 111,
            homeDirX: +1f,
            tick: 100,
            profile,
            profile,
            new TeamBelief(TeamId.Home),
            new TeamBelief(TeamId.Away),
            tactics.HomeFormation,
            tactics.AwayFormation,
            tactics.HomeContext,
            tactics.AwayContext);

        (int PlayerId, TeamJobAssignment Assignment)? farSide = awayPlayers
            .Select(p => (p.Id, Job: jobs.Get(p.Id)))
            .Where(x => x.Job is { Job: TacticalJob.FarSideWidth })
            .Select(x => ((int, TeamJobAssignment)?)(x.Id, x.Job!.Value))
            .FirstOrDefault();
        Assert.NotNull(farSide);
        Assert.True(farSide.Value.PlayerId is 107 or 102, $"Expected right-flank player (#7 RW or #2 RB) for FarSideWidth on -Z, got player {farSide.Value.PlayerId}");
        Assert.True(farSide.Value.Assignment.Anchor.Z < 0f, $"Expected FarSideWidth target on -Z, got {farSide.Value.Assignment.Anchor.Z:F2}");

        TeamJobAssignment? overlap = jobs.Get(103); // #3 LB
        Assert.NotNull(overlap);
        Assert.Equal(TacticalJob.Overlap, overlap.Value.Job);
        Assert.True(overlap.Value.Anchor.Z > 0f, $"Expected #3 LB Overlap target on +Z, got {overlap.Value.Anchor.Z:F2}");

        // 2. Defending in own half with ball on -Z (Away's right flank):
        // Weak-side full-back (#3 LB, world flank +Z) must tuck into [+4, +15], not negative Z.
        var defendBall = new BallState { Position = new Vector3(22f, 0.11f, -22f) };
        tactics.SeedPossession(TeamId.Home, homeAttackDirX: +1f, ballX: defendBall.Position.X);
        tactics.UpdateTeamAnchors(allPlayers, defendBall, homeAttackDirX: +1f);

        var homePossession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, 1, null);
        jobs.Update(
            allPlayers,
            defendBall,
            homePossession,
            TeamId.Home,
            homeResponderId: 1,
            awayResponderId: 102,
            homeDirX: +1f,
            tick: 200,
            profile,
            profile,
            new TeamBelief(TeamId.Home),
            new TeamBelief(TeamId.Away),
            tactics.HomeFormation,
            tactics.AwayFormation,
            tactics.HomeContext,
            tactics.AwayContext);

        TeamJobAssignment? lbDefend = jobs.Get(103);
        Assert.NotNull(lbDefend);
        Assert.True(lbDefend.Value.Anchor.Z >= 4.0f && lbDefend.Value.Anchor.Z <= 15.0f,
            $"Expected weak-side #3 LB defensive target Z in [4, 15], got {lbDefend.Value.Anchor.Z:F2}");
    }

    private static float NominalSlotGap(in NominalSlot a, in NominalSlot b)
    {
        float dx = a.NormX - b.NormX;
        float dz = a.NormZ - b.NormZ;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}
