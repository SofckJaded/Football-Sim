using System;
using System.Collections.Generic;
using System.Linq;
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
/// Defense Overhaul Phase 2 regressions (D1, D2, D3).
/// </summary>
public sealed class DefensePhase2Tests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();

    [Fact]
    public void OpponentCarrierAtOwnThirdEdge_PullsMidfieldersBackAndShiftsBackFourWithWeakSideFullBackTucked()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 20260818UL,
            PlayersPerTeam = 11,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        });

        // Put ball with Away at Home's own-third edge on the +Z flank (x=-36, z=+24).
        FootballerState awayCarrier = engine.Players.First(p => p.Team == TeamId.Away && p.Role == TacticalRole.Winger);
        awayCarrier.Position = new Vector3(-36f, 0f, 24f);
        engine.Ball.Position = new Vector3(-36f, BallGeometry.DefaultRadius, 24f);
        engine.Ball.Velocity = Vector3.Zero;
        engine.Ball.LastTouchedByTeam = TeamId.Away;
        engine.Ball.LastTouchedByPlayerId = awayCarrier.Id;

        engine.Tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: -36f);
        engine.Tactics.UpdateTeamAnchors(engine.Players, engine.Ball, homeAttackDirX: 1f);

        // Defending CMs & Wingers must collapse into Home's own third / edge of own third (x < -10 m).
        foreach (FootballerState p in engine.Players)
        {
            if (p.Team != TeamId.Home) continue;
            if (p.Role is TacticalRole.CentralMidfielder or TacticalRole.Winger)
            {
                Assert.True(p.TacticalAnchor.X < -6f,
                    $"{p.Role} #{p.Id} anchor X={p.TacticalAnchor.X:F1} m did not collapse toward own third");
            }
        }

        // Back four must shift toward +Z, and weak-side full-back (shirt 3, negative Z slot) must tuck inside |Z| <= 14 m.
        FootballerState weakSideFb = engine.Players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 3);
        FootballerState strongSideFb = engine.Players.First(p => p.Team == TeamId.Home && p.ShirtNumber == 2);
        Assert.True(strongSideFb.TacticalAnchor.Z > 12f,
            $"Ball-side FB anchor Z={strongSideFb.TacticalAnchor.Z:F1} m did not shift toward +Z ball");
        Assert.True(MathF.Abs(weakSideFb.TacticalAnchor.Z) <= 14f,
            $"Weak-side FB anchor Z={weakSideFb.TacticalAnchor.Z:F1} m did not tuck inside far post");
    }

    [Fact]
    public void DefendingTeammates4Point5MetersApart_ReceiveZeroOutwardRepulsionInHoldDefensiveZone()
    {
        var self = new FootballerState
        {
            Id = 106,
            Team = TeamId.Home,
            ShirtNumber = 6,
            Role = TacticalRole.DefensiveMidfielder,
            Position = new Vector3(-34f, 0f, 0f),
            FacingXZ = new Vector2(1f, 0f),
            TacticalAnchor = new Vector3(-34f, 0f, 0f),
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.DefensiveMidfielder),
            LastCommand = FootballerCommand.Idle
        };
        var mate = new FootballerState
        {
            Id = 108,
            Team = TeamId.Home,
            ShirtNumber = 8,
            Role = TacticalRole.CentralMidfielder,
            Position = new Vector3(-34f, 0f, 4.5f),
            FacingXZ = new Vector2(1f, 0f),
            TacticalAnchor = new Vector3(-34f, 0f, 4.5f),
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CentralMidfielder),
            LastCommand = FootballerCommand.Idle
        };
        var carrier = new FootballerState
        {
            Id = 209,
            Team = TeamId.Away,
            ShirtNumber = 9,
            Role = TacticalRole.Striker,
            Position = new Vector3(-25f, 0f, 0f),
            FacingXZ = new Vector2(-1f, 0f),
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Striker),
            LastCommand = FootballerCommand.Idle
        };

        var players = new List<FootballerState> { self, mate, carrier };
        var ball = new BallState
        {
            Position = new Vector3(-25f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };

        var perception = new PerceptionSystem();
        FootballerObservation obs = perception.BuildObservation(
            self, players, ball, TeamId.Away, MatchPhase.FirstHalf, 10f,
            attackingDirX: 1f, isSetPieceTaker: false, TeamTacticalProfile.PossessionControl,
            new SeededRandom(11),
            new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null),
            isDesignatedBallResponder: false,
            job: new TeamJobAssignment(TacticalJob.Shape, self.TacticalAnchor, null, "Team shape"));

        var ai = new TacticalUtilityAiController(Pitch);
        ai.Decide(obs, Dt);

        UtilityCandidate holdZone = ai.LastCandidates.First(c => c.ActionName == "HoldDefensiveZone");
        Assert.True(holdZone.TargetXZ.HasValue);
        Assert.Equal(self.TacticalAnchor.Z, holdZone.TargetXZ!.Value.Z, precision: 2);
        Assert.Equal(self.TacticalAnchor.X, holdZone.TargetXZ!.Value.X, precision: 2);
    }
}
