using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim.Core;
using FootballSim;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Stage SP3 verification suite: deterministic specialist taker selection, human set-piece
/// preferences and in-match RequestTakeSetPiece opt-in, and all six set-piece tactical shapes
/// generated through the single <see cref="TeamJobCoordinator"/> allocator.
/// </summary>
public sealed class SetPieceSpecialistAndShapeTests
{
    private static List<FootballerState> Create11v11Squad(PitchDimensions pitch)
    {
        var players = new List<FootballerState>(22);
        int id = 1;
        for (int teamIdx = 0; teamIdx < 2; teamIdx++)
        {
            TeamId team = teamIdx == 0 ? TeamId.Home : TeamId.Away;
            float side = team == TeamId.Home ? -1f : 1f;
            for (int shirt = 1; shirt <= 11; shirt++)
            {
                var (role, normX, normZ) = TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, 11);
                var attrs = new PlayerAttributes
                {
                    FootAccuracy01 = 0.72f,
                    Composure01 = 0.72f,
                    ShotPowerMax = 28.0f,
                    Strength01 = role is TacticalRole.CenterBack or TacticalRole.Striker ? 0.90f : 0.74f
                };
                var p = new FootballerState
                {
                    Id = id++,
                    Team = team,
                    ShirtNumber = shirt,
                    Role = role,
                    Attributes = attrs,
                    Tendencies = PlayerTendencyProfile.ForRole(role),
                    Position = new Vector3(side * (10f + (1f - normX) * 18f), 0f, normZ * (pitch.HalfWidth * 0.7f)),
                    FacingXZ = new Vector2(-side, 0f)
                };
                p.PreviousPosition = p.Position;
                players.Add(p);
            }
        }
        return players;
    }

    private static FootballerState ReplacePlayer(
        List<FootballerState> players, int id, PlayerAttributes attrs, Vector3? pos = null)
    {
        int idx = players.FindIndex(p => p.Id == id);
        FootballerState old = players[idx];
        var updated = new FootballerState
        {
            Id = old.Id,
            Team = old.Team,
            ShirtNumber = old.ShirtNumber,
            Role = old.Role,
            Attributes = attrs,
            Tendencies = old.Tendencies,
            Position = pos ?? old.Position,
            PreviousPosition = pos ?? old.Position,
            FacingXZ = old.FacingXZ
        };
        players[idx] = updated;
        return updated;
    }

    [Fact]
    public void SpecialistSelector_GoalKick_PicksGkAndFallsBackToHighestShotPowerOutfielder()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        Vector3 gkSpot = new(-pitch.HalfLength + 5.5f, 0.11f, 4.5f);

        FootballerState? taker = SetPieceTakerSelector.SelectTaker(
            RestartKind.GoalKick, TeamId.Home, gkSpot, players, 1f, pitch);
        Assert.NotNull(taker);
        Assert.Equal(TacticalRole.Goalkeeper, taker!.Role);

        // Send off GK and give Home #4 the highest ShotPowerMax.
        taker.IsSentOff = true;
        ReplacePlayer(players, 4, new PlayerAttributes { ShotPowerMax = 35.5f });

        FootballerState? fallback = SetPieceTakerSelector.SelectTaker(
            RestartKind.GoalKick, TeamId.Home, gkSpot, players, 1f, pitch);
        Assert.NotNull(fallback);
        Assert.Equal(4, fallback!.Id);
    }

    [Fact]
    public void SpecialistSelector_CornerKick_PrefersAccurateWingerOverTallCenterBack()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        Vector3 cornerSpot = new(pitch.HalfLength - 0.35f, 0.11f, pitch.HalfWidth - 0.35f);

        // Give a CenterBack (#4) and a Winger (#11) equal base stats; Winger must win so CB stays in box.
        var strongStats = new PlayerAttributes { FootAccuracy01 = 0.90f, Composure01 = 0.85f, ShotPowerMax = 32f };
        FootballerState cb = players.First(p => p.Team == TeamId.Home && p.Role == TacticalRole.CenterBack);
        FootballerState winger = players.First(p => p.Team == TeamId.Home && p.Role == TacticalRole.Winger);
        ReplacePlayer(players, cb.Id, strongStats, pos: new Vector3(cornerSpot.X - 2f, 0f, cornerSpot.Z - 2f));
        ReplacePlayer(players, winger.Id, strongStats, pos: new Vector3(0f, 0f, 0f));

        FootballerState? taker = SetPieceTakerSelector.SelectTaker(
            RestartKind.CornerKick, TeamId.Home, cornerSpot, players, 1f, pitch);
        Assert.NotNull(taker);
        Assert.Equal(winger.Id, taker!.Id);
    }

    [Fact]
    public void SpecialistSelector_DirectFreeKickAndPenalty_PickHighestAttributeSpecialist()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);

        // Direct FK (<= 30 m): #8 has top accuracy + power.
        ReplacePlayer(players, 8, new PlayerAttributes { FootAccuracy01 = 0.95f, ShotPowerMax = 35f, Composure01 = 0.88f });
        Vector3 fkSpot = new(pitch.HalfLength - 22f, 0.11f, 3f);
        FootballerState? fkTaker = SetPieceTakerSelector.SelectTaker(
            RestartKind.FreeKick, TeamId.Home, fkSpot, players, 1f, pitch);
        Assert.Equal(8, fkTaker?.Id);

        // Penalty kick: #9 Striker has top composure + accuracy.
        FootballerState striker = players.First(p => p.Team == TeamId.Home && p.Role == TacticalRole.Striker);
        ReplacePlayer(players, striker.Id, new PlayerAttributes { Composure01 = 0.96f, FootAccuracy01 = 0.92f, ShotPowerMax = 33f });
        Vector3 penSpot = new(pitch.HalfLength - 11f, 0.11f, 0f);
        FootballerState? penTaker = SetPieceTakerSelector.SelectTaker(
            RestartKind.PenaltyKick, TeamId.Home, penSpot, players, 1f, pitch);
        Assert.Equal(striker.Id, penTaker?.Id);
    }

    [Fact]
    public void SpecialistSelector_ThrowIn_PrefersFlankFullBackWithin18mOverCloserStriker()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        Vector3 throwSpot = new(12f, 0.11f, pitch.HalfWidth);

        FootballerState striker = players.First(p => p.Team == TeamId.Home && p.Role == TacticalRole.Striker);
        FootballerState fullBack = players.First(p => p.Team == TeamId.Home && p.Role == TacticalRole.FullBack);

        // Put striker 2 m away and fullback 10 m away on the same flank.
        striker.Position = new Vector3(12f, 0f, pitch.HalfWidth - 2f);
        fullBack.Position = new Vector3(4f, 0f, pitch.HalfWidth - 6f);
        // Move other wingers/fullbacks far away (> 20 m).
        foreach (var p in players.Where(p => p.Team == TeamId.Home && p.Id != striker.Id && p.Id != fullBack.Id && p.Role != TacticalRole.Goalkeeper))
            p.Position = new Vector3(-20f, 0f, -20f);

        FootballerState? taker = SetPieceTakerSelector.SelectTaker(
            RestartKind.ThrowIn, TeamId.Home, throwSpot, players, 1f, pitch);
        Assert.Equal(fullBack.Id, taker?.Id);
    }

    [Fact]
    public void HumanPreference_AlwaysTakeAndNeverAutoTake_RespectGoalKickInvariant()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        int humanStrikerId = players.First(p => p.Team == TeamId.Home && p.Role == TacticalRole.Striker).Id;
        Vector3 cornerSpot = new(pitch.HalfLength - 0.35f, 0.11f, pitch.HalfWidth - 0.35f);
        Vector3 gkSpot = new(-pitch.HalfLength + 5.5f, 0.11f, 4.5f);

        // AlwaysTakeTeamSetPieces: human striker takes corners, NEVER overrides GK goal kick.
        FootballerState? cornerTaker = SetPieceTakerSelector.SelectTaker(
            RestartKind.CornerKick, TeamId.Home, cornerSpot, players, 1f, pitch,
            humanStrikerId, HumanSetPiecePreference.AlwaysTakeTeamSetPieces);
        Assert.Equal(humanStrikerId, cornerTaker?.Id);

        FootballerState? gkTaker = SetPieceTakerSelector.SelectTaker(
            RestartKind.GoalKick, TeamId.Home, gkSpot, players, 1f, pitch,
            humanStrikerId, HumanSetPiecePreference.AlwaysTakeTeamSetPieces);
        Assert.Equal(TacticalRole.Goalkeeper, gkTaker?.Role);

        // NeverAutoTake: even if human has max stats, another teammate takes the penalty.
        ReplacePlayer(players, humanStrikerId, new PlayerAttributes { Composure01 = 1f, FootAccuracy01 = 1f, ShotPowerMax = 36f });
        FootballerState? penTaker = SetPieceTakerSelector.SelectTaker(
            RestartKind.PenaltyKick, TeamId.Home, new Vector3(pitch.HalfLength - 11f, 0.11f, 0f), players, 1f, pitch,
            humanStrikerId, HumanSetPiecePreference.NeverAutoTake);
        Assert.NotNull(penTaker);
        Assert.NotEqual(humanStrikerId, penTaker!.Id);
    }

    [Fact]
    public void ConfigValidation_RejectsInvalidHumanSetPiecePreference()
    {
        var config = new PreMatchConfig
        {
            HumanSetPiecePreference = (HumanSetPiecePreference)99
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => SimulationConfigValidation.ValidateMatchConfig(config));
    }

    [Fact]
    public void RequestTakeSetPiece_DuringTransitionJog_HandsTakerRoleToLockedHumanAndRejectsGoalKick()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 777UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 600f,
            DesignatedHumanPlayerId = 9, // Home #9 Striker
            HumanSetPiecePreference = HumanSetPiecePreference.NeverAutoTake,
            StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable
        });

        engine.Rules.StartScenario(60f, MatchPeriod.FirstHalf, 0, 0, "CornerOptIn");
        // Drive ball over Away's goal line last touched by Away -> Home Corner Kick.
        engine.Ball.Position = new Vector3(engine.Pitch.HalfLength + 0.8f, 0.11f, 18f);
        engine.Ball.PreviousPosition = new Vector3(engine.Pitch.HalfLength - 0.5f, 0.11f, 18f);
        engine.Ball.Velocity = new Vector3(4f, 0f, 0f);
        engine.Ball.LastTouchedByTeam = TeamId.Away;
        engine.Ball.LastTouchedByPlayerId = 15;

        // Step through Aftermath into TransitionJog.
        for (int i = 0; i < 80 && engine.Rules.SubPhase != StoppageSubPhase.TransitionJog; i++)
            engine.StepTick();

        Assert.Equal(RestartKind.CornerKick, engine.Rules.ActiveRestart);
        Assert.Equal(StoppageSubPhase.TransitionJog, engine.Rules.SubPhase);
        Assert.NotEqual(9, engine.Rules.DesignatedSetPieceTakerId);

        // Locked human opts in during TransitionJog.
        Assert.True(engine.RequestTakeSetPiece());
        Assert.Equal(9, engine.Rules.DesignatedSetPieceTakerId);
        Assert.Equal(TacticalJob.SetPieceTaker, engine.TeamJobs.Get(9)?.Job);
        Assert.True(engine.Rules.TryGetStoppageAnchor(9, out Vector3 humanAnchor));
        Assert.Equal(engine.Rules.TakerSetupSpot, humanAnchor);

        // Verify GoalKick cannot be opted into by an outfield human.
        FootballerState human = engine.Players.Single(p => p.Id == 9);
        Assert.False(SetPieceTakerSelector.CanHumanRequestTakeSetPiece(human, RestartKind.GoalKick, TeamId.Home));
    }

    [Fact]
    public void CornerShape_AssignsBoxAttackersShortOptionZonalManMarkersRestDefence_WithZeroEncroachment()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        var jobs = new TeamJobCoordinator(pitch);
        Vector3 spot = new(pitch.HalfLength - 0.35f, 0.11f, pitch.HalfWidth - 0.35f);
        FootballerState taker = SetPieceTakerSelector.SelectTaker(RestartKind.CornerKick, TeamId.Home, spot, players, 1f, pitch)!;
        Vector3 takerSpot = new(pitch.HalfLength + 0.35f, 0f, pitch.HalfWidth + 0.35f);
        var anchors = new Dictionary<int, Vector3>(22);

        jobs.AssignSetPieceShape(
            players, RestartKind.CornerKick, TeamId.Home, spot, taker.Id, takerSpot, 1f,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack, tick: 10, anchors);

        Assert.Equal(22, anchors.Count);
        Assert.Equal(TacticalJob.SetPieceTaker, jobs.Get(taker.Id)?.Job);

        var homeJobs = players.Where(p => p.Team == TeamId.Home).Select(p => jobs.Get(p.Id)!.Value).ToList();
        var awayJobs = players.Where(p => p.Team == TeamId.Away).Select(p => jobs.Get(p.Id)!.Value).ToList();

        Assert.Equal(1, homeJobs.Count(j => j.Job == TacticalJob.SetPieceShortOption));
        Assert.InRange(homeJobs.Count(j => j.Job == TacticalJob.SetPieceBoxAttack), 4, 6);
        Assert.InRange(homeJobs.Count(j => j.Job == TacticalJob.SetPieceRestDefence), 2, 3);
        Assert.InRange(awayJobs.Count(j => j.Job == TacticalJob.SetPieceBoxZone), 2, 5);
        Assert.InRange(awayJobs.Count(j => j.Job == TacticalJob.SetPieceBoxMark), 4, 6);
        Assert.Contains(awayJobs, j => j.Job == TacticalJob.SetPieceBoxMark && j.TargetPlayerId.HasValue);

        // Zero encroachment on every generated anchor.
        foreach (var p in players)
        {
            p.Position = anchors[p.Id];
            Assert.False(MatchRulesEngine.IsPlayerEncroaching(
                p, RestartKind.CornerKick, TeamId.Home, spot, taker.Id, 1f, pitch),
                $"Player #{p.Id} anchor encroached on corner kick");
        }
    }

    [Fact]
    public void ThrowInShape_AssignsFourSupportPocketsAndLegalDefenders()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        var jobs = new TeamJobCoordinator(pitch);
        Vector3 spot = new(10f, 0.11f, pitch.HalfWidth);
        FootballerState taker = SetPieceTakerSelector.SelectTaker(RestartKind.ThrowIn, TeamId.Home, spot, players, 1f, pitch)!;
        Vector3 takerSpot = new(10f, 0f, pitch.HalfWidth + 0.55f);
        var anchors = new Dictionary<int, Vector3>(22);

        jobs.AssignSetPieceShape(
            players, RestartKind.ThrowIn, TeamId.Home, spot, taker.Id, takerSpot, 1f,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack, tick: 10, anchors);

        var homeSupports = players.Where(p => p.Team == TeamId.Home && jobs.Get(p.Id)?.Job == TacticalJob.SetPieceThrowSupport).ToList();
        Assert.Equal(4, homeSupports.Count);
        Assert.Contains(homeSupports, p => anchors[p.Id].X < spot.X - 4f); // Safe backward outlet exists.
        Assert.Contains(homeSupports, p => anchors[p.Id].X > spot.X + 6f); // Down-the-line runner exists.

        // All Away anchors must satisfy Law 15 (>= 2.0 m from spot).
        foreach (var p in players.Where(p => p.Team == TeamId.Away))
        {
            p.Position = anchors[p.Id];
            Assert.False(MatchRulesEngine.IsPlayerEncroaching(
                p, RestartKind.ThrowIn, TeamId.Home, spot, taker.Id, 1f, pitch));
        }
    }

    [Fact]
    public void DirectFreeKickShape_FormsWallAt9_35mWithShoulderSpacingAndFarPostGk()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        var jobs = new TeamJobCoordinator(pitch);
        Vector3 spot = new(pitch.HalfLength - 20f, 0.11f, 4f);
        FootballerState taker = SetPieceTakerSelector.SelectTaker(RestartKind.FreeKick, TeamId.Home, spot, players, 1f, pitch)!;
        Vector3 takerSpot = new(spot.X - 2.2f, 0f, spot.Z);
        var anchors = new Dictionary<int, Vector3>(22);

        jobs.AssignSetPieceShape(
            players, RestartKind.FreeKick, TeamId.Home, spot, taker.Id, takerSpot, 1f,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack, tick: 10, anchors);

        var wallPlayers = players.Where(p => p.Team == TeamId.Away && jobs.Get(p.Id)?.Job == TacticalJob.SetPieceWall).ToList();
        Assert.InRange(wallPlayers.Count, 3, 5);

        foreach (var wp in wallPlayers)
        {
            float distFromBall = Vector2.Distance(
                new Vector2(anchors[wp.Id].X, anchors[wp.Id].Z),
                new Vector2(spot.X, spot.Z));
            Assert.InRange(distFromBall, 9.15f, 10.2f);
        }

        // Defending GK shifts away from near-post wall side (spot.Z > 0 => GK Z < 0).
        FootballerState defGk = players.Single(p => p.Team == TeamId.Away && p.Role == TacticalRole.Goalkeeper);
        Assert.True(anchors[defGk.Id].Z < -0.5f, $"Expected defending GK toward far post, got Z={anchors[defGk.Id].Z:F2}");
    }

    [Fact]
    public void GoalKickShape_SplitsCenterBacksForShortDistribution_AndPushesUpForLongDistribution()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        var jobs = new TeamJobCoordinator(pitch);
        Vector3 spot = new(-pitch.HalfLength + 5.5f, 0.11f, 4.5f);
        FootballerState gk = players.Single(p => p.Team == TeamId.Home && p.Role == TacticalRole.Goalkeeper);
        Vector3 takerSpot = new(spot.X - 1.6f, 0f, spot.Z);
        var shortAnchors = new Dictionary<int, Vector3>(22);
        var longAnchors = new Dictionary<int, Vector3>(22);

        jobs.AssignSetPieceShape(
            players, RestartKind.GoalKick, TeamId.Home, spot, gk.Id, takerSpot, 1f,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack, tick: 10, shortAnchors);

        var cbs = players.Where(p => p.Team == TeamId.Home && p.Role == TacticalRole.CenterBack).ToList();
        Assert.Equal(2, cbs.Count);
        Assert.True(MathF.Abs(shortAnchors[cbs[0].Id].Z - shortAnchors[cbs[1].Id].Z) >= 18f,
            "Short goal-kick build-up must split CBs wide");

        // All opponents strictly outside Home penalty area.
        foreach (var opp in players.Where(p => p.Team == TeamId.Away))
        {
            opp.Position = shortAnchors[opp.Id];
            Assert.False(MatchRulesEngine.IsPlayerEncroaching(
                opp, RestartKind.GoalKick, TeamId.Home, spot, gk.Id, 1f, pitch));
        }

        jobs.AssignSetPieceShape(
            players, RestartKind.GoalKick, TeamId.Home, spot, gk.Id, takerSpot, 1f,
            TeamTacticalProfile.DirectCounterattack, TeamTacticalProfile.PossessionControl, tick: 11, longAnchors);

        float avgShortMidX = players.Where(p => p.Team == TeamId.Home && p.Role == TacticalRole.CentralMidfielder)
            .Average(p => shortAnchors[p.Id].X);
        float avgLongMidX = players.Where(p => p.Team == TeamId.Home && p.Role == TacticalRole.CentralMidfielder)
            .Average(p => longAnchors[p.Id].X);
        Assert.True(avgLongMidX > avgShortMidX + 5f,
            $"Long distribution should push midfielders higher (long={avgLongMidX:F1}, short={avgShortMidX:F1})");
    }

    [Fact]
    public void PenaltyAndKickoffShapes_EnforceAllLaw14AndLaw8Geometry()
    {
        var pitch = new PitchDimensions();
        var players = Create11v11Squad(pitch);
        var jobs = new TeamJobCoordinator(pitch);

        // Penalty Kick
        Vector3 penSpot = new(pitch.HalfLength - 11f, 0.11f, 0f);
        FootballerState penTaker = SetPieceTakerSelector.SelectTaker(RestartKind.PenaltyKick, TeamId.Home, penSpot, players, 1f, pitch)!;
        Vector3 penTakerSpot = new(penSpot.X - 4.2f, 0f, -0.6f);
        var penAnchors = new Dictionary<int, Vector3>(22);

        jobs.AssignSetPieceShape(
            players, RestartKind.PenaltyKick, TeamId.Home, penSpot, penTaker.Id, penTakerSpot, 1f,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack, tick: 10, penAnchors);

        foreach (var p in players)
        {
            p.Position = penAnchors[p.Id];
            Assert.False(MatchRulesEngine.IsPlayerEncroaching(
                p, RestartKind.PenaltyKick, TeamId.Home, penSpot, penTaker.Id, 1f, pitch),
                $"Player #{p.Id} encroached on penalty shape");
        }

        // Kickoff: support teammate placed for immediate pass, all players in own half, opponents >= 9.15 m.
        var koAnchors = new Dictionary<int, Vector3>(22);
        FootballerState koTaker = SetPieceTakerSelector.SelectTaker(RestartKind.Kickoff, TeamId.Home, new Vector3(0f, 0.11f, 0f), players, 1f, pitch)!;
        jobs.AssignSetPieceShape(
            players, RestartKind.Kickoff, TeamId.Home, new Vector3(0f, 0.11f, 0f), koTaker.Id, new Vector3(-0.55f, 0f, 0.15f), 1f,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack, tick: 11, koAnchors);

        Assert.Contains(players, p => p.Team == TeamId.Home && jobs.Get(p.Id)?.Job == TacticalJob.SetPieceShortOption);
        foreach (var p in players)
        {
            p.Position = koAnchors[p.Id];
            Assert.False(MatchRulesEngine.IsPlayerEncroaching(
                p, RestartKind.Kickoff, TeamId.Home, new Vector3(0f, 0.11f, 0f), koTaker.Id, 1f, pitch),
                $"Player #{p.Id} encroached on kickoff shape");
        }
    }
}
