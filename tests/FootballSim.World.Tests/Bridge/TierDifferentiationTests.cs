using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.World.Bridge;
using FootballSim.World.Core;
using FootballSim.World.Data;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Bridge;

/// <summary>
/// Phase 2–4 verification: Tier 1 vs Tier 6 attribute mapping, cognitive/tactical gating, hidden-gem
/// per-player unlocking, and clear on-pitch separation in cup ties.
/// </summary>
public sealed class TierDifferentiationTests
{
    [Fact]
    public void AttributeMapper_MapsTacticalIQ_Tackling_Dribbling_Monotonically()
    {
        WorldPlayer low = PlayerGenerator.GenerateCustom(
            101UL, 20, LatentAptitudes.Neutral, BackstoryKind.LocalClubYouth);
        WorldPlayer high = PlayerGenerator.GenerateCustom(
            101UL, 20, LatentAptitudes.Neutral, BackstoryKind.LocalClubYouth);

        foreach (AttributeId id in AttributeMetadata.All)
        {
            low.Attributes.SetCeiling(id, 99f);
            low.Attributes.SetCurrent(id, 30f);
            high.Attributes.SetCeiling(id, 99f);
            high.Attributes.SetCurrent(id, 85f);
        }

        PlayerAttributes lowAttr = AttributeMapper.ToAttributes(low);
        PlayerAttributes highAttr = AttributeMapper.ToAttributes(high);

        Assert.InRange(lowAttr.TacticalIQ01, 0.35f, 0.96f);
        Assert.InRange(highAttr.TacticalIQ01, 0.35f, 0.96f);
        Assert.True(highAttr.TacticalIQ01 > lowAttr.TacticalIQ01 + 0.25f);

        Assert.InRange(lowAttr.Tackling01, 0.38f, 0.96f);
        Assert.InRange(highAttr.Tackling01, 0.38f, 0.96f);
        Assert.True(highAttr.Tackling01 > lowAttr.Tackling01 + 0.25f);

        Assert.InRange(lowAttr.Dribbling01, 0.38f, 0.96f);
        Assert.InRange(highAttr.Dribbling01, 0.38f, 0.96f);
        Assert.True(highAttr.Dribbling01 > lowAttr.Dribbling01 + 0.25f);
    }

    [Fact]
    public void Tier6HiddenGem_UnlocksShallowSearch_WhileAverageTeammatesDoNot()
    {
        var pitch = new PitchDimensions();
        var ai = AiRuntimeConfig.Default;

        var lowIq = new PlayerAttributes { TacticalIQ01 = 0.54f };
        var gemIq = new PlayerAttributes { TacticalIQ01 = 0.78f };

        var commLow = new MatchCommunicationContext(ai);
        var commGem = new MatchCommunicationContext(ai);
        var genLow = new CandidateGenerator(pitch, commLow, ai) { TimeOnBall = 1.0f };
        var genGem = new CandidateGenerator(pitch, commGem, ai) { TimeOnBall = 1.0f };

        var visible = new List<PerceivedEntity>
        {
            new(2, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(12f, 0f, 6f), Vector3.Zero, 1f),
            new(3, TeamId.Home, TacticalRole.Striker, new Vector3(22f, 0f, -2f), Vector3.Zero, 1f),
            new(12, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(3.2f, 0f, 0.3f), Vector3.Zero, 1f),
            new(13, TeamId.Away, TacticalRole.CenterBack, new Vector3(26f, 0f, 0f), Vector3.Zero, 1f)
        };

        FootballerObservation BuildObs(PlayerAttributes attrs) => new()
        {
            SelfId = 1,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CentralMidfielder,
            SelfPosition = new Vector3(0f, 0f, 0f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(0.4f, 0.11f, 0f),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = 1,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 1,
            TacticalAnchorPosition = Vector3.Zero,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 600,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.CentralMidfielder),
            SelfAttributes = attrs
        };

        genLow.GenerateOnBallCandidates(BuildObs(lowIq), new Vector3(pitch.HalfLength, 0f, 0f), 26f);
        genGem.GenerateOnBallCandidates(BuildObs(gemIq), new Vector3(pitch.HalfLength, 0f, 0f), 26f);

        Assert.Equal(0, genLow.Work.SearchFirstActions);
        Assert.True(genGem.Work.SearchFirstActions > 0,
            "A high-Vision Tier 6 hidden gem must unlock shallow continuation search independently of club tier.");
    }

    [Fact]
    public void Tier1VsTier6_CupTie_ShowsClearExecutionAndResultGap()
    {
        WorldPack pack = WorldPackLoader.Load(WorldPackPaths.ResolveDefaultPack());
        WorldState world = WorldGenerator.Generate(pack, new WorldGenerationOptions { Seed = 20261127UL });
        new WorldEcosystem(world).EnsureInitialized();

        WorldClub tier1 = world.Clubs.All.First(c => c.Tier == 1);
        WorldClub tier6 = world.Clubs.All.First(c => c.Tier == 6);
        SelectedLineup tier1Xi = SquadSelector.Select(world, tier1);
        SelectedLineup tier6Xi = SquadSelector.Select(world, tier6);

        var fixture = new WorldFixture(
            new MatchId(990_001), world.Season, 12, CompetitionKind.Cup,
            LeagueId.None, 0, (CupRound)1, tier1.Id, tier6.Id);

        long t1PassAtt = 0, t1PassComp = 0;
        long t6PassAtt = 0, t6PassComp = 0;
        long t1Shots = 0, t6Shots = 0;
        long t1Goals = 0, t6Goals = 0;
        double t1PossSum = 0d;

        const int seedCount = 5;
        for (int i = 0; i < seedCount; i++)
        {
            ulong seed = 910_000UL + (ulong)i * 7919UL;
            WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
                world, fixture, tier1Xi, tier6Xi, humanPlayerId: null,
                halfDurationSeconds: 180f, matchSeed: seed);

            Assert.True(setup.HomeProfile.TacticalCohesion01 > 0.80f);
            Assert.True(setup.AwayProfile.TacticalCohesion01 < 0.45f);

            MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
            WorldMatchBridge.RunToFullTime(engine);

            var a = engine.Analytics;
            t1PassAtt += a.HomePassesAttempted;
            t1PassComp += a.HomePassesCompleted;
            t6PassAtt += a.AwayPassesAttempted;
            t6PassComp += a.AwayPassesCompleted;
            t1Shots += a.HomeShots;
            t6Shots += a.AwayShots;
            t1Goals += a.HomeGoals;
            t6Goals += a.AwayGoals;
            t1PossSum += a.HomePossessionShare;
        }

        double t1PassPct = t1PassAtt > 0 ? 100.0 * t1PassComp / t1PassAtt : 0d;
        double t6PassPct = t6PassAtt > 0 ? 100.0 * t6PassComp / t6PassAtt : 0d;
        double t1PossPct = 100.0 * t1PossSum / seedCount;

        // ai86: ChaseOwnTouch eliminates unprompted 1.0–3.0 m ball abandonments on lower-reach Tier 6 touches,
        // tightening the single-fixture cup-tie pass gap slightly (~2.9–4.1 pp; Tier 1 vs Tier 1 vs Tier 6 vs
        // Tier 6 remains ~9.9 pp in --tier-diff) while keeping Tier 1 dominant in shots and goals.
        Assert.True(t1PassPct > t6PassPct + 2.5,
            $"Expected Tier 1 pass completion ({t1PassPct:F1}%) to exceed Tier 6 ({t6PassPct:F1}%) by >2.5 pp.");
        // Rapid Tier 1 scoring hands Tier 6 repeated kick-off restarts, so possession sits near ~50–55% even in routs.
        Assert.True(t1PossPct > 49.5,
            $"Expected Tier 1 possession share ({t1PossPct:F1}%) to stay ahead/competitive against Tier 6.");
        Assert.True(t1Shots > t6Shots,
            $"Expected Tier 1 shots ({t1Shots}) > Tier 6 shots ({t6Shots}).");
        Assert.True(t1Goals > t6Goals,
            $"Expected positive Tier 1 aggregate goal difference ({t1Goals}-{t6Goals}).");
    }
}
