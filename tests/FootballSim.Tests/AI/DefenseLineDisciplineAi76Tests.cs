using System;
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
/// AI Defense Line Discipline &amp; Zonal Responsibility regressions (<c>ai76-rs1</c>).
/// Covers L1–L6 leaks and the 10-minute 11v11 soak invariant.
/// </summary>
public sealed class DefenseLineDisciplineAi76Tests
{
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState Player(
        int id,
        TeamId team,
        TacticalRole role,
        Vector3 position,
        Vector3? anchor = null,
        Vector3? velocity = null) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = id % 100,
            Role = role,
            Position = position,
            Velocity = velocity ?? Vector3.Zero,
            FacingXZ = new Vector2(team == TeamId.Home ? 1f : -1f, 0f),
            TacticalAnchor = anchor ?? position,
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    private static DefensiveLineBand Band(float projX, float maxProjX) => new(
        IsValid: true,
        ProjX: projX,
        MinProjX: -Pitch.HalfLength + 5f,
        MaxProjX: maxProjX,
        AnchorMeanProjX: projX,
        FieldPosition01: 0.5f,
        PasserPressure01: 0.5f,
        RunThreat01: 0f,
        KeeperCoverage01: 0.5f,
        FieldShiftMeters: 0f,
        PressureShiftMeters: 0f,
        BallCapShiftMeters: 0f,
        RunShiftMeters: 0f,
        KeeperShiftMeters: 0f,
        DeepestRunnerId: 0,
        DeepestRunnerProjX: 0f,
        KeeperId: 0,
        KeeperReachMeters: 0f);

    [Fact]
    public void ElectSupportPresser_DoesNotPullCenterBackIntoMidfield_WhenMidfielderOrFullBackCanSupport()
    {
        // Carrier at midfield (0, 4), Home DM pressing, Home CB 9 m away at (-9, 3), Home CM 10.5 m away at (5, 8).
        var carrier = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(0f, 0f, 4f));
        var dm = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-1f, 0f, 3f));
        var cbLeft = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-9f, 0f, 3f), anchor: new Vector3(-16f, 0f, -5f));
        var cbRight = Player(105, TeamId.Home, TacticalRole.CenterBack, new Vector3(-16f, 0f, 6f));
        var fbLeft = Player(102, TeamId.Home, TacticalRole.FullBack, new Vector3(-16f, 0f, -20f));
        var fbRight = Player(103, TeamId.Home, TacticalRole.FullBack, new Vector3(-16f, 0f, 20f));
        var cm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(5f, 0f, 8f));

        var players = new List<FootballerState> { carrier, dm, cbLeft, cbRight, fbLeft, fbRight, cm };
        TeamBelief opponents = TeamBelief.FromTruth(TeamId.Home, players);
        DefensiveLineBand lineBand = Band(projX: -16f, maxProjX: -14f);

        int elected = PressPolicy.ElectSupportPresser(
            TeamId.Home, players, opponents,
            presserId: dm.Id, carrierId: carrier.Id, humanPlayerId: null,
            pitch: Pitch, lineBand: lineBand, attackDirX: 1f);

        Assert.NotEqual(cbLeft.Id, elected);
        Assert.NotEqual(cbRight.Id, elected);
        Assert.Equal(cm.Id, elected);
    }

    [Fact]
    public void CoverDefenderAllocation_AssignsMidfielderInsteadOfPullingCenterBackIntoMidfield()
    {
        var carrier = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(2f, 0f, 0f));
        var dm = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(0f, 0f, 0f));
        var cm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-5f, 0f, 6f));
        var cbLeft = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-18f, 0f, -6f));
        var cbRight = Player(105, TeamId.Home, TacticalRole.CenterBack, new Vector3(-18f, 0f, 6f));
        var gk = Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f));
        var awayGk = Player(201, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f));

        var players = new List<FootballerState> { gk, cbLeft, cbRight, dm, cm, awayGk, carrier };
        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        homeFormation.AssignFromPositions([gk, cbLeft, cbRight, dm, cm], 1f);
        var awayFormation = new TeamFormation(TeamId.Away, Pitch);
        awayFormation.AssignFromPositions([awayGk, carrier], -1f);

        var ball = new BallState
        {
            Position = new Vector3(2f, BallGeometry.DefaultRadius, 0f),
            PreviousPosition = new Vector3(2f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);

        var coordinator = new TeamJobCoordinator(Pitch);
        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Away,
            homeResponderId: dm.Id, awayResponderId: null, homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation, awayFormation);

        Assert.Equal(TacticalJob.CoverDefender, coordinator.Get(cm.Id)?.Job);
        Assert.Equal(TacticalJob.DefensiveLine, coordinator.Get(cbLeft.Id)?.Job);
        Assert.Equal(TacticalJob.DefensiveLine, coordinator.Get(cbRight.Id)?.Job);
    }

    [Fact]
    public void CenterBackMarker_ReleasesStrikerDroppingIntoMidfield_AndReturnsToDefensiveLine()
    {
        var gk = Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f));
        var cbA = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-25f, 0f, 2f));
        var cbB = Player(105, TeamId.Home, TacticalRole.CenterBack, new Vector3(-25f, 0f, -6f));
        var fbLeft = Player(102, TeamId.Home, TacticalRole.FullBack, new Vector3(-25f, 0f, -18f));
        var fbRight = Player(103, TeamId.Home, TacticalRole.FullBack, new Vector3(-25f, 0f, 18f));
        var dm = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-14f, 0f, -6f));
        var cm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-16f, 0f, -6f));

        var awayCarrier = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(-12f, 0f, -8f));
        var awayStriker = Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-22f, 0f, 2f));
        var awayGk = Player(201, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f));

        var players = new List<FootballerState> { gk, cbA, cbB, fbLeft, fbRight, dm, cm, awayGk, awayCarrier, awayStriker };
        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        homeFormation.AssignFromPositions([gk, cbA, cbB, fbLeft, fbRight, dm, cm], 1f);
        var awayFormation = new TeamFormation(TeamId.Away, Pitch);
        awayFormation.AssignFromPositions([awayGk, awayCarrier, awayStriker], -1f);

        var ball = new BallState
        {
            Position = awayCarrier.Position with { Y = BallGeometry.DefaultRadius },
            PreviousPosition = awayCarrier.Position with { Y = BallGeometry.DefaultRadius },
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = awayCarrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, awayCarrier.Id, null);

        var coordinator = new TeamJobCoordinator(Pitch);
        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Away,
            homeResponderId: dm.Id, awayResponderId: null, homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation, awayFormation);

        Assert.Equal(TacticalJob.Marker, coordinator.Get(cbA.Id)?.Job);
        Assert.Equal(awayStriker.Id, coordinator.Get(cbA.Id)?.TargetPlayerId);

        // Striker drops back into midfield to (-8, 2), well past band.MaxProjX + 5 m (band.MaxProjX ~ -10 m,
        // wait: move awayCarrier back to (-4, -8) or keep band deeper via anchors at -25 -> ball at -12 gives max -10;
        // set awayStriker to (+2, 2) so he is clearly > band.MaxProjX + 5 m!).
        awayStriker.Position = new Vector3(2f, 0f, 2f);
        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Away,
            homeResponderId: dm.Id, awayResponderId: null, homeDirX: 1f, tick: 7,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation, awayFormation);

        Assert.Equal(TacticalJob.DefensiveLine, coordinator.Get(cbA.Id)?.Job);

        // Even if a controller still held a stale Marker observation between allocator passes, PressPolicy.Build
        // must not emit Track beyond band.MaxProjX + BackLineMarkerReleaseAheadMeters.
        var staleObs = new PerceptionSystem().BuildObservation(
            cbA, players, ball, TeamId.Away, MatchPhase.FirstHalf, 1f, 1f, false,
            TeamTacticalProfile.PossessionControl, new SeededRandom(11), possession,
            isDesignatedBallResponder: false,
            job: new TeamJobAssignment(TacticalJob.Marker, awayStriker.Position, awayStriker.Id, "Stale mark"),
            ballResponderPlayerId: dm.Id,
            supportPresserPlayerId: 0,
            lineBand: Band(-23f, -20f));
        PressSituation sit = PressPolicy.BuildSituation(staleObs, Pitch);
        Span<PressCandidate> buf = stackalloc PressCandidate[PressPolicy.MaxCandidates];
        int count = PressPolicy.Build(staleObs, sit, Pitch, buf);
        for (int i = 0; i < count; i++)
            Assert.NotEqual(PressAction.Track, buf[i].Action);
    }

    [Fact]
    public void BackLineDefender_DoesNotSprintTenMetresOutOfLineToInterceptMidfieldPass()
    {
        var cb = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-19f, 0f, 2f));
        var dm = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-2f, 0f, -4f));
        var striker = Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-16f, 0f, -8f));

        var ball = new BallState
        {
            Position = new Vector3(-8f, BallGeometry.DefaultRadius, -6f),
            Velocity = new Vector3(0f, 0f, 11.0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 208
        };
        var possession = new BallPossessionSnapshot(BallControlState.InFlightPass, TeamId.Away, null, 207);

        var obs = new PerceptionSystem().BuildObservation(
            cb, new List<FootballerState> { cb, dm, striker }, ball, TeamId.Away,
            MatchPhase.FirstHalf, 10f, 1f, false,
            TeamTacticalProfile.PossessionControl, new SeededRandom(13), possession,
            isDesignatedBallResponder: false,
            job: new TeamJobAssignment(TacticalJob.DefensiveLine, new Vector3(-19f, 0f, 2f), null, "Hold line"),
            ballResponderPlayerId: dm.Id,
            lineBand: Band(-20f, -18f));

        PressSituation sit = PressPolicy.BuildSituation(obs, Pitch);
        Span<PressCandidate> buf = stackalloc PressCandidate[PressPolicy.MaxCandidates];
        int count = PressPolicy.Build(obs, sit, Pitch, buf);

        for (int i = 0; i < count; i++)
            Assert.NotEqual(PressAction.Intercept, buf[i].Action);
    }

    [Fact]
    public void BallResponderElection_LeashesCenterBackInMidfield_WhenMidfielderIsThirteenMetresAway()
    {
        var carrier = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(0f, 0f, 0f));
        var homeCb = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-7f, 0f, 1f),
            anchor: new Vector3(-20f, 0f, 2f));
        var homeCm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(12f, 0f, 2f));
        var ball = new BallState
        {
            Position = new Vector3(0f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };

        var players = new[] { carrier, homeCb, homeCm };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        var election = new BallResponderElection(Pitch);
        election.Update(
            players, ball, possession, humanPlayerId: null,
            homeAttackDirX: 1f, homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: Band(-20f, -18f), awayLineBand: default);

        Assert.Equal(homeCm.Id, election.GetResponder(TeamId.Home));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void FullElevenVsEleven_TenMinuteSoak_BackLineMaintainsLineDiscipline()
    {
        StandardElevenSoakMetrics m = StandardElevenSoakCache.Get();

        Assert.True(m.CbSamples > 100, $"Expected > 100 defending CB samples, got {m.CbSamples}");
        Assert.True(m.MeanOverrun <= 2.5,
            $"Mean CB depth overrun ahead of band.MaxProjX was {m.MeanOverrun:F2} m (limit <= 2.50 m)");
        Assert.True(m.SevereOverrunRate < 0.05,
            $"Severe CB depth overrun (> 8 m ahead of band.MaxProjX outside own box) rate was {m.SevereOverrunRate:P2} (limit < 5%)");
    }
}
