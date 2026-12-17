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
/// Phase 3 unit &amp; regression tests for <see cref="RoleDefensiveContract"/>,
/// defensive line smoothing, CB separation, and role spillover prevention (<c>ai90-rs1</c>).
/// </summary>
public sealed class RoleDefensiveContractTests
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
            Stamina01 = 1f,
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    private static DefensiveLineBand Band(float projX, float maxProjX, float bypassDropShift = 0f) => new(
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
        KeeperReachMeters: 0f,
        BypassDropShiftMeters: bypassDropShift);

    [Fact]
    public void Striker_NeverAssignedCoverDefender_EvenWhenMidfieldersOccupied()
    {
        // Away attacks -X (homeDirX = +1, so awayDirX = -1).
        // Home carrier at (-12, 10) with Away DM pressing, Away CM marking another threat,
        // and Away #9 ST positioned close to the cover-defender anchor near (-6, 9).
        var homeGk = Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f));
        var homeCarrier = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-12f, 0f, 10f));
        var homeThreat = Player(110, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-2f, 0f, 4f));

        var awayGk = Player(201, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f));
        var awayCbL = Player(204, TeamId.Away, TacticalRole.CenterBack, new Vector3(16f, 0f, -6f));
        var awayCbR = Player(205, TeamId.Away, TacticalRole.CenterBack, new Vector3(16f, 0f, 6f));
        var awayFbL = Player(202, TeamId.Away, TacticalRole.FullBack, new Vector3(16f, 0f, -18f));
        var awayFbR = Player(203, TeamId.Away, TacticalRole.FullBack, new Vector3(16f, 0f, 18f));
        var awayDm = Player(206, TeamId.Away, TacticalRole.DefensiveMidfielder, new Vector3(-10f, 0f, 10f));
        var awayCm = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(-1f, 0f, 4f));
        var awaySt = Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-6f, 0f, 9f));

        var players = new List<FootballerState>
        {
            homeGk, homeCarrier, homeThreat,
            awayGk, awayCbL, awayCbR, awayFbL, awayFbR, awayDm, awayCm, awaySt
        };

        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        homeFormation.AssignFromPositions([homeGk, homeCarrier, homeThreat], 1f);
        var awayFormation = new TeamFormation(TeamId.Away, Pitch);
        awayFormation.AssignFromPositions([awayGk, awayCbL, awayCbR, awayFbL, awayFbR, awayDm, awayCm, awaySt], -1f);

        var ball = new BallState
        {
            Position = homeCarrier.Position with { Y = BallGeometry.DefaultRadius },
            PreviousPosition = homeCarrier.Position with { Y = BallGeometry.DefaultRadius },
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = homeCarrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, homeCarrier.Id, null);

        // Contract gate directly rejects Striker for CoverDefender and Marker.
        DefensiveLineBand lineBand = Band(projX: -16f, maxProjX: -12f);
        Assert.False(RoleDefensiveContract.CanHoldJob(
            TacticalRole.Striker, TacticalJob.CoverDefender, new Vector2(-6f, 9f), 0f, lineBand, -1f, Pitch.HalfLength));
        Assert.False(RoleDefensiveContract.CanHoldJob(
            TacticalRole.Striker, TacticalJob.Marker, new Vector2(-2f, 4f), 0f, lineBand, -1f, Pitch.HalfLength));

        var coordinator = new TeamJobCoordinator(Pitch);
        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Home,
            homeResponderId: null, awayResponderId: awayDm.Id, homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.HighPressGegenpress,
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation, awayFormation);

        TeamJobAssignment? stJob = coordinator.Get(awaySt.Id);
        Assert.True(stJob is null || stJob.Value.Job == TacticalJob.Shape,
            $"Striker must never be assigned CoverDefender or Marker; got {stJob?.Job}");
    }

    [Fact]
    public void FarSideWinger_DoesNotCrossToOppositeTouchline_ForPressSupportOrScreen()
    {
        // Home defending (+X attackDir). Ball is on the left flank (Z = +18 m).
        // Home Right Winger has nominal slot at Z = -20 m (opposite flank), even if currently drifted inward.
        var carrier = Player(208, TeamId.Away, TacticalRole.FullBack, new Vector3(0f, 0f, 18f));
        var awayMate = Player(206, TeamId.Away, TacticalRole.DefensiveMidfielder, new Vector3(-6f, 0f, 10f));

        var gk = Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f));
        var dm = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-3f, 0f, 15f));
        var cm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-5f, 0f, 11f));
        var rw = Player(107, TeamId.Home, TacticalRole.Winger, new Vector3(-2f, 0f, 16f), anchor: new Vector3(-4f, 0f, -20f));
        var lw = Player(111, TeamId.Home, TacticalRole.Winger, new Vector3(4f, 0f, 20f), anchor: new Vector3(4f, 0f, 20f));

        var players = new List<FootballerState> { gk, dm, cm, rw, lw, carrier, awayMate };
        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        // Assign formation from nominal anchors so RW's worldSlotZ is -20 m.
        var nominalHome = new List<FootballerState>
        {
            gk, dm, cm,
            Player(107, TeamId.Home, TacticalRole.Winger, new Vector3(-4f, 0f, -20f)),
            lw
        };
        homeFormation.AssignFromPositions(nominalHome, 1f);

        Assert.True(RoleDefensiveContract.IsOppositeFlank(-20f, 18f));

        // 1. Responder election leash: RW (opposite flank) must lose to DM even though RW is physically closer.
        var ball = new BallState
        {
            Position = carrier.Position with { Y = BallGeometry.DefaultRadius },
            PreviousPosition = carrier.Position with { Y = BallGeometry.DefaultRadius },
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        DefensiveLineBand lineBand = Band(projX: -18f, maxProjX: -14f);

        var election = new BallResponderElection(Pitch);
        election.Update(
            players, ball, possession, humanPlayerId: null, homeAttackDirX: 1f,
            homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: lineBand, homeFormation: homeFormation);
        Assert.NotEqual(rw.Id, election.GetResponder(TeamId.Home));

        // 2. Support presser election: RW must not be elected support presser on opposite flank.
        TeamBelief opponents = TeamBelief.FromTruth(TeamId.Home, players);
        int supportId = PressPolicy.ElectSupportPresser(
            TeamId.Home, players, opponents,
            presserId: dm.Id, carrierId: carrier.Id, humanPlayerId: null,
            pitch: Pitch, lineBand: lineBand, attackDirX: 1f, formation: homeFormation);
        Assert.NotEqual(rw.Id, supportId);

        // 3. Screen candidate in PressPolicy.Build: RW with NominalSlotWorldZ = -20 m must not emit PressAction.Screen
        //    against a carrier at Z = +18 m.
        var visible = new List<PerceivedEntity>
        {
            new(carrier.Id, TeamId.Away, TacticalRole.FullBack, carrier.Position, Vector3.Zero, 1f),
            new(awayMate.Id, TeamId.Away, TacticalRole.DefensiveMidfielder, awayMate.Position, Vector3.Zero, 1f),
            new(dm.Id, TeamId.Home, TacticalRole.DefensiveMidfielder, dm.Position, Vector3.Zero, 1f),
            new(cm.Id, TeamId.Home, TacticalRole.CentralMidfielder, cm.Position, Vector3.Zero, 1f)
        };
        var obs = new FootballerObservation
        {
            SelfId = rw.Id,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Winger,
            SelfPosition = new Vector3(-2f, 0f, 10f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = false,
            ControlQuality01 = 0f,
            SelfAttributes = rw.Attributes,
            SelfTendencies = rw.Tendencies,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 20f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            PerceivedBallPosition = ball.Position,
            PerceivedBallVelocity = Vector3.Zero,
            BallControlState = BallControlState.Controlled,
            PossessingTeam = TeamId.Away,
            BallLastTouchedByTeam = TeamId.Away,
            BallLastTouchedByPlayerId = carrier.Id,
            BallControllingPlayerId = carrier.Id,
            IsDesignatedBallResponder = false,
            TacticalAnchorPosition = new Vector3(-4f, 0f, -20f),
            NominalSlotWorldZ = -20f,
            TacticalJob = TacticalJob.Shape,
            TeamLineBand = lineBand,
            TeamProfile = TeamTacticalProfile.HighPressGegenpress,
            VisiblePlayers = visible
        };

        PressSituation situation = PressPolicy.BuildSituation(obs, Pitch);
        Span<PressCandidate> buffer = stackalloc PressCandidate[8];
        int count = PressPolicy.Build(obs, situation, Pitch, buffer);
        for (int i = 0; i < count; i++)
        {
            Assert.NotEqual(PressAction.Screen, buffer[i].Action);
        }
    }

    [Fact]
    public void FullBack_OwnFlankAdvanceLeashed_WhenWingerOrMidfielderInRange()
    {
        // Home defending (+X). Defensive line band at -20 m; carrier is wide on Home's left flank (Z = +20 m)
        // at X = -2 m (18 m ahead of band.ProjX = -20 m, well past MaxOwnFlankAdvanceWideMeters = 10 m).
        // Home LB is slightly closer (7.5 m) than Home LW (9.0 m) and Home CDM (9.5 m),
        // so without the wide-channel advance leash, LB would step 18 m ahead of the back line.
        var carrier = Player(207, TeamId.Away, TacticalRole.Winger, new Vector3(-2f, 0f, 20f));
        var gk = Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f));
        var lb = Player(103, TeamId.Home, TacticalRole.FullBack, new Vector3(-9.5f, 0f, 20f), anchor: new Vector3(-20f, 0f, 20f));
        var cb = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-20f, 0f, 5f));
        var lw = Player(111, TeamId.Home, TacticalRole.Winger, new Vector3(7f, 0f, 20f), anchor: new Vector3(4f, 0f, 20f));
        var dm = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-8f, 0f, 12.5f));

        var players = new List<FootballerState> { gk, lb, cb, lw, dm, carrier };
        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        homeFormation.AssignFromPositions([gk, lb, cb, lw, dm], 1f);

        var ball = new BallState
        {
            Position = carrier.Position with { Y = BallGeometry.DefaultRadius },
            PreviousPosition = carrier.Position with { Y = BallGeometry.DefaultRadius },
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        DefensiveLineBand lineBand = Band(projX: -20f, maxProjX: -18f);

        var election = new BallResponderElection(Pitch);
        election.Update(
            players, ball, possession, humanPlayerId: null, homeAttackDirX: 1f,
            homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: lineBand, homeFormation: homeFormation);

        int? homeResponderId = election.GetResponder(TeamId.Home);
        Assert.NotEqual(lb.Id, homeResponderId);
        Assert.True(homeResponderId == lw.Id || homeResponderId == dm.Id,
            $"Expected LW or DM to press wide carrier ahead of back line, got {homeResponderId}");
    }

    [Fact]
    public void MidfielderMarker_ReleasesLongCrossPitchTether()
    {
        var gk = Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f));
        var cbL = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-24f, 0f, -6f));
        var cbR = Player(105, TeamId.Home, TacticalRole.CenterBack, new Vector3(-24f, 0f, 6f));
        var dm = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-8f, 0f, -12f));
        var dmCover = Player(114, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-12f, 0f, -10f));
        var cm = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-13f, 0f, 4f));

        var awayGk = Player(201, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f));
        var awayCarrier = Player(207, TeamId.Away, TacticalRole.Winger, new Vector3(-6f, 0f, -14f));
        var awayMid = Player(206, TeamId.Away, TacticalRole.DefensiveMidfielder, new Vector3(-14f, 0f, 4f));

        var players = new List<FootballerState> { gk, cbL, cbR, dm, dmCover, cm, awayGk, awayCarrier, awayMid };
        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        homeFormation.AssignFromPositions([gk, cbL, cbR, dm, dmCover, cm], 1f);
        var awayFormation = new TeamFormation(TeamId.Away, Pitch);
        awayFormation.AssignFromPositions([awayGk, awayCarrier, awayMid], -1f);

        var ball = new BallState
        {
            Position = awayCarrier.Position with { Y = BallGeometry.DefaultRadius },
            PreviousPosition = awayCarrier.Position with { Y = BallGeometry.DefaultRadius },
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = awayCarrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, awayCarrier.Id, null);

        var coordinator = new TeamJobCoordinator(Pitch);
        // Tick 1: CM picks up Marker on awayMid (only ~2.2 m away).
        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Away,
            homeResponderId: dm.Id, awayResponderId: null, homeDirX: 1f, tick: 1,
            TeamTacticalProfile.HighPressGegenpress, TeamTacticalProfile.PossessionControl,
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation, awayFormation);

        Assert.Equal(TacticalJob.Marker, coordinator.Get(cm.Id)?.Job);
        Assert.Equal(awayMid.Id, coordinator.Get(cm.Id)?.TargetPlayerId);

        // Move CM to the far wide cluster (> 22 m away from awayMid, exceeding MaxMarkerHoldSeparation = 20 m).
        cm.Position = new Vector3(-4f, 0f, -19f);
        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Away,
            homeResponderId: dm.Id, awayResponderId: null, homeDirX: 1f, tick: 12,
            TeamTacticalProfile.HighPressGegenpress, TeamTacticalProfile.PossessionControl,
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation, awayFormation);

        TeamJobAssignment? after = coordinator.Get(cm.Id);
        Assert.True(after is null || after.Value.Job != TacticalJob.Marker,
            $"Midfielder Marker > 20 m from target must release tether; still {after?.Job} -> {after?.TargetPlayerId}");
    }

    [Fact]
    public void CenterBacks_PreserveLateralSeparationAndOrdering_OnDefensiveLine()
    {
        var gk = Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f));
        // Nominal left CB (Z = -6) and right CB (Z = +6), physically drifted near center around a central striker.
        var cbL = Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-22f, 0f, -0.8f));
        var cbR = Player(105, TeamId.Home, TacticalRole.CenterBack, new Vector3(-22f, 0f, 0.8f));
        var fbL = Player(102, TeamId.Home, TacticalRole.FullBack, new Vector3(-22f, 0f, -18f));
        var fbR = Player(103, TeamId.Home, TacticalRole.FullBack, new Vector3(-22f, 0f, 18f));
        var dm = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-6f, 0f, 0f));

        var awayGk = Player(201, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f));
        var awayCarrier = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(-2f, 0f, 0f));
        var awaySt = Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-20f, 0f, 0f));

        var players = new List<FootballerState> { gk, cbL, cbR, fbL, fbR, dm, awayGk, awayCarrier, awaySt };
        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        homeFormation.AssignFromPositions(
        [
            gk,
            Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-22f, 0f, -6f)),
            Player(105, TeamId.Home, TacticalRole.CenterBack, new Vector3(-22f, 0f, 6f)),
            fbL, fbR, dm
        ], 1f);
        var awayFormation = new TeamFormation(TeamId.Away, Pitch);
        awayFormation.AssignFromPositions([awayGk, awayCarrier, awaySt], -1f);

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
            TeamTacticalProfile.HighPressGegenpress, TeamTacticalProfile.PossessionControl,
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation, awayFormation);

        TeamJobAssignment? leftAssign = coordinator.Get(cbL.Id);
        TeamJobAssignment? rightAssign = coordinator.Get(cbR.Id);
        Assert.NotNull(leftAssign);
        Assert.NotNull(rightAssign);

        float lateralSeparation = rightAssign!.Value.Anchor.Z - leftAssign!.Value.Anchor.Z;
        Assert.True(lateralSeparation >= 4.45f,
            $"CB anchors must preserve >= 4.5 m lateral separation and left/right ordering: leftZ={leftAssign.Value.Anchor.Z:F2}, rightZ={rightAssign.Value.Anchor.Z:F2}");
    }

    [Fact]
    public void DefensiveLineBand_DoesNotSnapMultiMeters_OnSingleTickPressureDrop()
    {
        // Previous band at -6.3 m; sudden pressure loss pushes raw band to -10.6 m (4.3 m snap).
        DefensiveLineBand previous = Band(projX: -6.3f, maxProjX: 0f);
        DefensiveLineBand rawDrop = Band(projX: -10.6f, maxProjX: 0f);

        // Normal midfield ball (ballProj = +4 m, outside own-box emergency): step must be capped to <= 0.65 m.
        DefensiveLineBand smoothed = DefensiveLineModel.SmoothBand(
            rawDrop, previous, ballProj: 4f, pitchHalfLength: Pitch.HalfLength,
            turnoverResponse: TurnoverResponse.None, maxStepMeters: 0.65f);

        Assert.InRange(MathF.Abs(smoothed.ProjX - previous.ProjX), 0.64f, 0.66f);
        Assert.Equal(-6.95f, smoothed.ProjX, precision: 2);

        // Own-box emergency (ballProj inside own 18 m): smoothing is waived so the line drops immediately.
        DefensiveLineBand emergency = DefensiveLineModel.SmoothBand(
            rawDrop, previous, ballProj: -Pitch.HalfLength + 12f, pitchHalfLength: Pitch.HalfLength,
            turnoverResponse: TurnoverResponse.None, maxStepMeters: 0.65f);
        Assert.Equal(rawDrop.ProjX, emergency.ProjX, precision: 3);

        // Bypass drop or turnover retreat: smoothing is waived so the line reacts immediately.
        DefensiveLineBand bypassRaw = Band(projX: -10.6f, maxProjX: 0f, bypassDropShift: -3.5f);
        DefensiveLineBand bypass = DefensiveLineModel.SmoothBand(
            bypassRaw, previous, ballProj: 4f, pitchHalfLength: Pitch.HalfLength,
            turnoverResponse: TurnoverResponse.None, maxStepMeters: 0.65f);
        Assert.Equal(bypassRaw.ProjX, bypass.ProjX, precision: 3);

        DefensiveLineBand retreat = DefensiveLineModel.SmoothBand(
            rawDrop, previous, ballProj: 4f, pitchHalfLength: Pitch.HalfLength,
            turnoverResponse: TurnoverResponse.Retreat, maxStepMeters: 0.65f);
        Assert.Equal(rawDrop.ProjX, retreat.ProjX, precision: 3);
    }
}
