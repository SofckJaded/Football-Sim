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

namespace FootballSim.Tests;

/// <summary>
/// Batch 3 (ai86-rs1) tests: EV-priced <c>TakeOnDefender</c> with physical feints/knock-ons,
/// zone &amp; role separation (final-third isolated winger vs own-third centre-back), double-team
/// pass-out via cover penalty, scouted <c>Capability.Tackling01</c> sensitivity, and defensive
/// jockey patience (<see cref="PressPolicy.ShouldCommitTackle"/>).
/// </summary>
public sealed class AiDribbleAndJockeyTests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 OpponentGoal = new(Pitch.HalfLength, 0f, 0f);

    private static FootballerObservation BuildCarrierObs(
        int selfId,
        TacticalRole role,
        Vector2 selfXZ,
        PlayerAttributes attrs,
        PlayerTendencies tendencies,
        params PerceivedEntity[] visible) =>
        new()
        {
            SelfId = selfId,
            SelfTeam = TeamId.Home,
            SelfRole = role,
            SelfPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            SelfVelocity = new Vector3(3.0f, 0f, 0f),
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(selfXZ.X + 0.40f, BallGeometry.DefaultRadius, selfXZ.Y),
            PerceivedBallVelocity = new Vector3(3.0f, 0f, 0f),
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = selfId,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = selfId,
            TacticalAnchorPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 20f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 600,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = tendencies,
            SelfAttributes = attrs
        };

    private static AiRuntimeConfig PlainAi() => new()
    {
        EnableCombinations = false,
        EnableShallowSearch = false,
        EnableSwitchRecognition = false
    };

    [Fact]
    public void IsolatedFinalThirdWinger_ChoosesTakeOnWithFeintOrKnockOn_WhileOwnThirdCenterBackPasses()
    {
        // A. Final-third isolated TouchlineWinger (Dribbling01=0.88) vs closing FullBack (2.8 m ahead).
        var wingerAttrs = new PlayerAttributes { Dribbling01 = 0.88f, MaxSprintSpeed = 9.0f, AgilityTurnRate = 10.6f };
        var wingerTendencies = PlayerTendencyProfile.For(TacticalRole.Winger, PlayerArchetype.TouchlineWinger);

        var closingFb = new PerceivedEntity(
            13, TeamId.Away, TacticalRole.FullBack,
            new Vector3(32.8f, 0f, 20.5f), new Vector3(-4.5f, 0f, 0f), 1f)
        {
            Capability = new CapabilityEstimate(8.2f, 6.5f, 9.0f, 0.75f, 0.80f, Tackling01: 0.70f, Dribbling01: 0.70f)
        };
        var recycleMate = new PerceivedEntity(
            8, TeamId.Home, TacticalRole.CentralMidfielder,
            new Vector3(18f, 0f, 12f), Vector3.Zero, 1f)
        {
            Capability = CapabilityEstimate.Generic
        };

        FootballerObservation wingerObs = BuildCarrierObs(
            7, TacticalRole.Winger, new Vector2(30f, 20f), wingerAttrs, wingerTendencies, closingFb, recycleMate);
        var wingerGen = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.6f };
        wingerGen.GenerateOnBallCandidates(wingerObs, OpponentGoal, offsideLineProjX: 44f);

        UtilityCandidate bestWinger = wingerGen.Candidates.OrderByDescending(c => c.UtilityScore).First();
        Assert.Equal("TakeOnDefender", bestWinger.ActionName);
        Assert.True(
            bestWinger.Command.DribbleIntent.Kind is DribbleKind.BodyFeintLeft
                or DribbleKind.BodyFeintRight
                or DribbleKind.KnockOn,
            $"Isolated winger take-on must emit a real feint/knock-on move, got {bestWinger.Command.DribbleIntent.Kind}");
        Assert.True(bestWinger.Terms.IsPresent && bestWinger.Terms.Probability01 > 0.60f,
            $"TakeOnDefender must publish EV terms with pBeat > 0.60, got {bestWinger.Terms.Describe()}");

        // B. Own-third CenterBack (Dribbling01=0.55) under equivalent single-defender pressure with an open outlet.
        var cbAttrs = new PlayerAttributes { Dribbling01 = 0.55f, MaxSprintSpeed = 7.6f, AgilityTurnRate = 8.2f };
        var cbTendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack);
        var pressingStriker = new PerceivedEntity(
            19, TeamId.Away, TacticalRole.Striker,
            new Vector3(-27.2f, 0f, 5.5f), new Vector3(-4.5f, 0f, 0f), 1f)
        {
            Capability = new CapabilityEstimate(8.4f, 6.8f, 9.5f, 0.75f, 0.80f, Tackling01: 0.75f, Dribbling01: 0.80f)
        };
        var safeFbOutlet = new PerceivedEntity(
            2, TeamId.Home, TacticalRole.FullBack,
            new Vector3(-24f, 0f, 18f), Vector3.Zero, 1f)
        {
            Capability = CapabilityEstimate.Generic
        };

        FootballerObservation cbObs = BuildCarrierObs(
            4, TacticalRole.CenterBack, new Vector2(-30f, 5f), cbAttrs, cbTendencies, pressingStriker, safeFbOutlet);
        var cbGen = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.6f };
        cbGen.GenerateOnBallCandidates(cbObs, OpponentGoal, offsideLineProjX: 10f);

        UtilityCandidate bestCb = cbGen.Candidates.OrderByDescending(c => c.UtilityScore).First();
        UtilityCandidate? cbTakeOn = cbGen.Candidates.FirstOrDefault(c => c.ActionName == "TakeOnDefender");
        UtilityCandidate? cbPass = cbGen.Candidates.Where(c => c.Key.Kind == CandidateKind.Pass)
            .OrderByDescending(c => c.UtilityScore).FirstOrDefault();
        Assert.True(bestCb.Key.Kind is CandidateKind.Pass or CandidateKind.Clearance,
            $"Own-third CB under pressure must release safely (Pass/Clearance), not {bestCb.ActionName}");
        if (cbTakeOn is { ActionName: "TakeOnDefender" } t && cbPass is { Key.Kind: CandidateKind.Pass } p)
        {
            Assert.True(p.UtilityScore > t.UtilityScore,
                $"Own-third CB safe pass ({p.UtilityScore:F2}) must outscore TakeOnDefender ({t.UtilityScore:F2})");
        }
    }

    [Fact]
    public void DoubleTeamedWinger_PassesOutInsteadOfDribblingIntoCover()
    {
        var wingerAttrs = new PlayerAttributes { Dribbling01 = 0.88f, MaxSprintSpeed = 9.0f, AgilityTurnRate = 10.6f };
        var wingerTendencies = PlayerTendencyProfile.For(TacticalRole.Winger, PlayerArchetype.TouchlineWinger);

        var primaryFb = new PerceivedEntity(
            13, TeamId.Away, TacticalRole.FullBack,
            new Vector3(32.8f, 0f, 20.5f), new Vector3(-2.0f, 0f, 0f), 1f)
        {
            Capability = new CapabilityEstimate(8.4f, 6.8f, 9.5f, 0.75f, 0.80f, Tackling01: 0.80f, Dribbling01: 0.75f)
        };
        var coverDm = new PerceivedEntity(
            16, TeamId.Away, TacticalRole.DefensiveMidfielder,
            new Vector3(35.0f, 0f, 17.8f), Vector3.Zero, 1f)
        {
            Capability = CapabilityEstimate.Generic
        };
        var openCm = new PerceivedEntity(
            8, TeamId.Home, TacticalRole.CentralMidfielder,
            new Vector3(24f, 0f, 8f), Vector3.Zero, 1f)
        {
            Capability = CapabilityEstimate.Generic
        };

        FootballerObservation obs = BuildCarrierObs(
            7, TacticalRole.Winger, new Vector2(30f, 20f), wingerAttrs, wingerTendencies, primaryFb, coverDm, openCm);
        var gen = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.6f };
        gen.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 44f);

        UtilityCandidate? takeOn = gen.Candidates.FirstOrDefault(c => c.ActionName == "TakeOnDefender");
        UtilityCandidate best = gen.Candidates.OrderByDescending(c => c.UtilityScore).First();

        Assert.Equal(CandidateKind.Pass, best.Key.Kind);
        if (takeOn is { Terms.IsPresent: true } t)
        {
            Assert.True(t.Terms.Probability01 < 0.55f,
                $"Goal-side cover defender must cut pBeat sharply, got {t.Terms.Probability01:F2}");
        }
    }

    [Fact]
    public void TakeOnDefender_ReadsScoutedTacklingBand_NotHardcodedOdds()
    {
        var wingerAttrs = new PlayerAttributes { Dribbling01 = 0.84f };
        var wingerTendencies = PlayerTendencyProfile.ForRole(TacticalRole.Winger);

        float TakeOnUtilityAgainst(float scoutedTackling)
        {
            var opp = new PerceivedEntity(
                13, TeamId.Away, TacticalRole.FullBack,
                new Vector3(32.5f, 0f, 20.5f), new Vector3(-2.0f, 0f, 0f), 1f)
            {
                Capability = new CapabilityEstimate(8.4f, 6.8f, 9.5f, 0.75f, 0.80f, Tackling01: scoutedTackling)
            };
            FootballerObservation obs = BuildCarrierObs(
                7, TacticalRole.Winger, new Vector2(30f, 20f), wingerAttrs, wingerTendencies, opp);
            var gen = new CandidateGenerator(Pitch, communication: null, PlainAi()) { TimeOnBall = 0.6f };
            gen.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 44f);
            return gen.Candidates.Single(c => c.ActionName == "TakeOnDefender").UtilityScore;
        }

        float vsWeakTackler = TakeOnUtilityAgainst(0.50f);
        float vsEliteTackler = TakeOnUtilityAgainst(0.95f);

        Assert.True(vsWeakTackler > vsEliteTackler + 0.30f,
            $"TakeOnDefender must value beating a 0.50 tackler ({vsWeakTackler:F2}) well above a 0.95 tackler ({vsEliteTackler:F2})");
    }

    [Fact]
    public void LoneDefenderTrailingCarrier_JockeysInsteadOfBlindLungingFromBehind()
    {
        // Home defends -X; Away carrier drives toward -X at (-4, 15).
        // Lone Home defender sits behind the carrier at (-2.9, 15) with NO cover behind him (no teammates).
        var carrier = new PerceivedEntity(
            207, TeamId.Away, TacticalRole.Winger,
            new Vector3(-4.0f, 0f, 15f), new Vector3(-3.5f, 0f, 0f), 1f);

        var obs = new FootballerObservation
        {
            SelfId = 102,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.FullBack,
            SelfPosition = new Vector3(-2.95f, 0f, 15f),
            SelfVelocity = new Vector3(-3.0f, 0f, 0f),
            SelfFacingXZ = new Vector2(-1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            PerceivedBallPosition = new Vector3(-4.35f, BallGeometry.DefaultRadius, 15f),
            PerceivedBallVelocity = new Vector3(-3.5f, 0f, 0f),
            PossessingTeam = TeamId.Away,
            BallLastTouchedByPlayerId = 207,
            BallLastTouchedByTeam = TeamId.Away,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 207,
            TacticalAnchorPosition = new Vector3(-12f, 0f, 15f),
            TacticalJob = TacticalJob.Presser,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 20f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 900,
            IsDesignatedBallResponder = true,
            BallResponderPlayerId = 102,
            VisiblePlayers = new[] { carrier },
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies { PressingAggression01 = 0.55f },
            SelfAttributes = new PlayerAttributes()
        };

        PressSituation situation = PressPolicy.BuildSituation(obs, Pitch);
        Assert.False(situation.HasCoverBehind);

        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        bool commit = PressPolicy.ShouldCommitTackle(
            obs, situation, selfXZ, ballXZ, Vector2.Distance(selfXZ, ballXZ), Pitch);

        Assert.False(commit, "Lone trailing defender with no cover must not blind-lunge from directly behind");
    }

    [Fact]
    public void LiveIsolatedWingerOneVOne_BeatsDefenderWithFeintInAtLeastFortyPercentOfSeeds()
    {
        int wins = 0;
        const int seeds = 10;

        for (int s = 0; s < seeds; s++)
        {
            var scenario = new MatchScenario
            {
                Name = $"isolated-winger-1v1-{s}",
                Seed = 8600UL + (ulong)s * 17UL,
                BallPosition = new Vector3(26.4f, BallGeometry.DefaultRadius, 22f),
                BallSetup = ScenarioBallSetup.Controlled,
                BallOwnerPlayerId = 107
            };

            scenario.Add(new ScenarioPlayer
            {
                Id = 107,
                Team = TeamId.Home,
                Role = TacticalRole.Winger,
                Archetype = PlayerArchetype.TouchlineWinger,
                ShirtNumber = 7,
                Position = new Vector3(26f, 0f, 22f),
                FacingXZ = new Vector2(1f, 0f),
                Attributes = new PlayerAttributes
                {
                    Dribbling01 = 0.90f,
                    MaxSprintSpeed = 9.1f,
                    Acceleration = 7.8f,
                    AgilityTurnRate = 10.8f
                },
                Tendencies = PlayerTendencyProfile.For(TacticalRole.Winger, PlayerArchetype.TouchlineWinger)
            });

            scenario.Add(new ScenarioPlayer
            {
                Id = 202,
                Team = TeamId.Away,
                Role = TacticalRole.FullBack,
                ShirtNumber = 2,
                Position = new Vector3(29.2f, 0f, 22.3f),
                FacingXZ = new Vector2(-1f, 0f),
                Attributes = new PlayerAttributes
                {
                    Tackling01 = 0.72f,
                    MaxSprintSpeed = 8.1f,
                    AgilityTurnRate = 9.0f
                },
                Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.FullBack)
            });

            // Distant keeper so match stays open-play.
            scenario.Add(MatchScenario.Player(201, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(50f, 0f, 0f), 1));
            scenario.Add(MatchScenario.Player(101, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, 0f), 1));

            ScenarioRunResult run = ScenarioRunner.Run(scenario, ticks: 110, traceDecisions: true);
            FootballerState winger = run.Player(107);
            FootballerState fb = run.Player(202);
            bool stillHomePoss = run.Engine.Possession.PossessionTeam == TeamId.Home;
            bool tookShot = run.Engine.Analytics.HomeShots > 0;
            bool usedTakeOn = run.Decisions.Any(e => e.PlayerId == 107 && e.SelectedAction == "TakeOnDefender");
            bool gotPastOrCreatedSpace = winger.Position.X > fb.Position.X + 0.5f
                                         || winger.Position.X > 33f
                                         || (winger.Position.Z < 17f && winger.Position.X > 29f);
            if (usedTakeOn && ((stillHomePoss && gotPastOrCreatedSpace) || tookShot))
                wins++;
        }

        Assert.True(wins >= 4,
            $"Isolated high-dribbling winger should beat the fullback cleanly in >= 40% of seeds, got {wins}/{seeds}");
    }
}
