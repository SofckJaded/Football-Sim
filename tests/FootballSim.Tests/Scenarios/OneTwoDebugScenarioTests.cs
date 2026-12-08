using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Scenarios;
using Xunit;

namespace FootballSim.Tests.Scenarios;

public sealed class OneTwoDebugScenarioTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void OneTwoTightSpace_ExecutesWallPass_KeepsTopAndOpponentStatic_AndIsDeterministic(int variant)
    {
        MatchScenario scenarioA = DebugScenarios.OneTwoTightSpace(variant);
        Assert.Equal(3, scenarioA.Players.Count);
        Assert.Equal(2, scenarioA.HomeCount);
        Assert.Equal(1, scenarioA.AwayCount);
        Assert.True(scenarioA.Ai.EnableCombinations);

        MatchSimulationEngine engineA = DebugScenarios.CreateOneTwoEngine(variant);
        MatchSimulationEngine engineB = DebugScenarios.CreateOneTwoEngine(variant);
        var recorderA = new OneTwoDebugRecorder(engineA, scenarioA.Name);
        var recorderB = new OneTwoDebugRecorder(engineB, scenarioA.Name);

        FootballerState oppA = engineA.Players.Single(p => p.Id == DebugScenarios.OneTwoStaticDefenderId);
        FootballerState topA = engineA.Players.Single(p => p.Id == DebugScenarios.OneTwoPartnerId);
        Vector3 oppStart = oppA.Position;
        Vector3 topStart = topA.Position;

        for (int t = 0; t < 300; t++)
        {
            engineA.StepTick();
            recorderA.AfterTick();
            engineB.StepTick();
            recorderB.AfterTick();
        }

        // Static opponent and static top blue wall-passer both hold their starting marks.
        Assert.True(Vector3.Distance(oppStart, oppA.Position) < 0.25f,
            $"Static opponent drifted {Vector3.Distance(oppStart, oppA.Position):F3}m from start.");
        Assert.True(Vector3.Distance(topStart, topA.Position) < 0.25f,
            $"Static top player drifted {Vector3.Distance(topStart, topA.Position):F3}m from start.");

        // Bottom player plays Pass 1 immediately and top player plays the AI return pass into space.
        Assert.True(recorderA.TotalPasses >= 2,
            $"Expected at least 2 passes (initial + AI return), got {recorderA.TotalPasses}.\n{recorderA.BuildReport()}");

        // Determinism: identical reports and ball states.
        Assert.Equal(engineA.Ball.Position, engineB.Ball.Position);
        Assert.Equal(recorderA.BuildReport(), recorderB.BuildReport());
        Assert.Contains("One-Two / Tight-Space Debug Report", recorderA.BuildReport());
    }
}
