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
/// Defense Overhaul Phase 4 regressions (D7, D14).
/// </summary>
public sealed class DefensePhase4Tests
{
    [Fact]
    public void ThreeAttackersInOwnPenaltyBox_ProduceAtLeastTwoActiveMarkersCloseGoalSide()
    {
        var scenario = new MatchScenario
        {
            Name = "phase4-box-marking",
            Seed = 4101UL,
            HomeProfile = TeamTacticalProfile.DirectCounterattack, // Base MarkerCount = 1, must scale up in own box!
            BallPosition = new Vector3(-34f, BallGeometry.DefaultRadius, 18f),
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = 207
        };

        scenario.Add(MatchScenario.Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, 0f), 1));
        scenario.Add(MatchScenario.Player(102, TeamId.Home, TacticalRole.FullBack, new Vector3(-37f, 0f, 15f), 2));
        scenario.Add(MatchScenario.Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-43f, 0f, 4f), 4));
        scenario.Add(MatchScenario.Player(105, TeamId.Home, TacticalRole.CenterBack, new Vector3(-43f, 0f, -5f), 5));
        scenario.Add(MatchScenario.Player(103, TeamId.Home, TacticalRole.FullBack, new Vector3(-41f, 0f, -10f), 3));
        scenario.Add(MatchScenario.Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-37f, 0f, 4f), 6));

        scenario.Add(MatchScenario.Player(207, TeamId.Away, TacticalRole.Winger, new Vector3(-34f, 0f, 18f), 7)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(new Vector2(-1f, 0f)), "wide carrier")));
        scenario.Add(MatchScenario.Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-41f, 0f, 2f), 9)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(new Vector2(-1f, 0f)), "box striker")));
        scenario.Add(MatchScenario.Player(211, TeamId.Away, TacticalRole.Winger, new Vector3(-41f, 0f, -7f), 11)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(new Vector2(-1f, 0f)), "far-post winger")));
        scenario.Add(MatchScenario.Player(210, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(-36f, 0f, 0f), 10)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(new Vector2(-1f, 0f)), "box-edge mid")));

        var engine = new MatchSimulationEngine(scenario);
        // Step enough ticks to allow a second allocator pass (simulating held DefensiveLine players being recruited).
        for (int t = 0; t < 12; t++) engine.StepTick();

        var markers = new List<(int PlayerId, TeamJobAssignment Duty)>();
        foreach (FootballerState p in engine.Players)
        {
            if (p.Team != TeamId.Home || p.Role == TacticalRole.Goalkeeper) continue;
            TeamJobAssignment? duty = engine.TeamJobs.Get(p.Id);
            if (duty?.Job == TacticalJob.Marker)
                markers.Add((p.Id, duty.Value));
        }

        Assert.True(markers.Count >= 2, $"Expected >= 2 active markers against 3 box attackers, got {markers.Count}");

        foreach ((_, TeamJobAssignment duty) in markers)
        {
            Assert.True(duty.TargetPlayerId.HasValue);
            FootballerState target = engine.Players.First(p => p.Id == duty.TargetPlayerId!.Value);
            float distFromThreat = Vector2.Distance(
                new Vector2(duty.Anchor.X, duty.Anchor.Z),
                new Vector2(target.Position.X, target.Position.Z));
            Assert.True(distFromThreat <= 2.0f,
                $"Marker anchor is {distFromThreat:F2} m from marked threat #{target.Id} (expected <= 2.0 m)");
            Assert.True(duty.Anchor.X <= target.Position.X + 0.05f,
                $"Marker anchor X={duty.Anchor.X:F2} is not goal-side of threat X={target.Position.X:F2}");
        }
    }

    [Fact]
    public void HeldMarkerAnchor_TracksMovingRunnerAcrossConsecutiveAllocatorPasses()
    {
        var scenario = new MatchScenario
        {
            Name = "phase4-marker-live-refresh",
            Seed = 4102UL,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            BallPosition = new Vector3(-10f, BallGeometry.DefaultRadius, 12f),
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = 207
        };

        scenario.Add(MatchScenario.Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, 0f), 1));
        scenario.Add(MatchScenario.Player(104, TeamId.Home, TacticalRole.CenterBack, new Vector3(-34f, 0f, -2f), 4));
        scenario.Add(MatchScenario.Player(105, TeamId.Home, TacticalRole.CenterBack, new Vector3(-22f, 0f, 8f), 5));
        scenario.Add(MatchScenario.Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-12f, 0f, 12f), 6));
        scenario.Add(MatchScenario.Player(207, TeamId.Away, TacticalRole.Winger, new Vector3(-10f, 0f, 12f), 7)
            .WithController(new FixedCommandController(ScenarioCommands.Hold(), "carrier")));
        scenario.Add(MatchScenario.Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-30f, 0f, -2f), 9)
            .WithController(new FixedCommandController(ScenarioCommands.Move(new Vector2(-1f, 0f)), "moving runner")));

        var engine = new MatchSimulationEngine(scenario);

        // Pass 1 (tick 1) assigns marker #104 to runner #209.
        engine.StepTick();
        TeamJobAssignment? initial = engine.TeamJobs.Get(104);
        Assert.NotNull(initial);
        Assert.Equal(TacticalJob.Marker, initial!.Value.Job);
        Assert.Equal(209, initial.Value.TargetPlayerId);
        Vector3 firstAnchor = initial.Value.Anchor;

        // Step through 3 more allocator passes (well inside MinimumHoldTicks = 42).
        for (int t = 1; t < 25; t++) engine.StepTick();
        TeamJobAssignment? refreshed = engine.TeamJobs.Get(104);
        Assert.NotNull(refreshed);
        Assert.Equal(TacticalJob.Marker, refreshed!.Value.Job);
        Assert.Equal(209, refreshed.Value.TargetPlayerId);

        // The held anchor must have shifted toward own goal (-X) along with #209 instead of freezing at firstAnchor.
        Assert.True(refreshed.Value.Anchor.X < firstAnchor.X - 0.5f,
            $"Held Marker anchor stayed frozen ({firstAnchor.X:F2} -> {refreshed.Value.Anchor.X:F2}) while runner sprinted toward goal");
    }

    [Fact]
    public void BoxMarkerStandoff_TightensInsideTwentyTwoMeters()
    {
        float outsideBox = DefensiveLineModel.MarkerStandoffMeters(TeamTacticalProfile.PossessionControl, 30f);
        float insideBox = DefensiveLineModel.MarkerStandoffMeters(TeamTacticalProfile.PossessionControl, 8f);
        float highManInsideBox = DefensiveLineModel.MarkerStandoffMeters(TeamTacticalProfile.ManOriented, 8f);
        Assert.True(insideBox < outsideBox - 0.25f,
            $"Expected tighter standoff inside box ({insideBox:F2} m) vs 30 m ({outsideBox:F2} m)");
        Assert.InRange(insideBox, 0.95f, 1.60f);
        Assert.InRange(highManInsideBox, 0.95f, 1.35f);
    }
}
