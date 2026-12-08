using System;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using Xunit;

namespace FootballSim.Tests.AI;

/// <summary>
/// Phase 1 verification: different match seeds produce genuinely varied openings while identical seeds
/// replay bit-for-bit deterministically.
/// </summary>
public sealed class MatchVarietyTests
{
    [Fact]
    public void EvaluationBias_DiffersAcrossSeeds_AtSameTickAndCandidate()
    {
        var key = new CandidateKey(CandidateKind.Pass, TargetPlayerId: 8, TargetTag: "ToFeet");
        ulong seedA = RandomStreams.Derive(1001UL, RandomStream.Decision);
        ulong seedB = RandomStreams.Derive(1002UL, RandomStream.Decision);

        float biasA = PlayerCognitiveState.EvaluationBias(7, 10, key, seedA);
        float biasB = PlayerCognitiveState.EvaluationBias(7, 10, key, seedB);

        Assert.InRange(biasA, -1f, 1f);
        Assert.InRange(biasB, -1f, 1f);
        Assert.NotEqual(biasA, biasB);
    }

    [Fact]
    public void DifferentSeeds_DivergeWithinFirstThirtySeconds_InFullAiMatch()
    {
        var engineA = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 1001UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 120f,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        });
        var engineB = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 1002UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 120f,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        });

        int firstDivergenceTick = -1;
        float maxBallSep = 0f;
        const int thirtySecondsTicks = 30 * 60;
        for (int tick = 1; tick <= thirtySecondsTicks; tick++)
        {
            engineA.StepTick();
            engineB.StepTick();

            float sep = Vector3.Distance(engineA.Ball.Position, engineB.Ball.Position);
            if (sep > maxBallSep) maxBallSep = sep;
            if (firstDivergenceTick < 0 && sep > 0.25f)
                firstDivergenceTick = tick;
        }

        Assert.True(firstDivergenceTick > 0 && firstDivergenceTick <= 10 * 60,
            $"Expected seeds 1001 vs 1002 to diverge within 10s (600 ticks), first divergence was tick {firstDivergenceTick} (max sep {maxBallSep:F2} m).");
        Assert.True(maxBallSep > 2.0f, $"Expected clear trajectory divergence, max ball separation was {maxBallSep:F2} m.");
    }

    [Fact]
    public void SameSeed_ReplaysBitForBitIdentically()
    {
        var config = new PreMatchConfig
        {
            Seed = 20260818UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 120f,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        };

        var first = new MatchSimulationEngine(config);
        var second = new MatchSimulationEngine(config);

        for (int tick = 0; tick < 1200; tick++)
        {
            first.StepTick();
            second.StepTick();

            Assert.Equal(first.Ball.Position, second.Ball.Position);
            Assert.Equal(first.Ball.Velocity, second.Ball.Velocity);
        }

        Assert.Equal(first.Rules.HomeScore, second.Rules.HomeScore);
        Assert.Equal(first.Rules.AwayScore, second.Rules.AwayScore);
        Assert.Equal(first.Analytics.HomePassesAttempted, second.Analytics.HomePassesAttempted);
        Assert.Equal(first.Analytics.AwayPassesAttempted, second.Analytics.AwayPassesAttempted);
        Assert.Equal(first.Analytics.HomePassesCompleted, second.Analytics.HomePassesCompleted);
        Assert.Equal(first.Analytics.AwayPassesCompleted, second.Analytics.AwayPassesCompleted);
    }
}
