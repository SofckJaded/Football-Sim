using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Targeted deterministic tests for <c>ai94-rs1</c> pass selection &amp; completion calibration:
/// 1) tightened lost-race ramp (0 s to −0.10 s) so a clean lane cannot rescue a lost arrival race,
/// 2) raised clean-corridor floor (0.40) for unpromised passes while keeping 0.30 for promised runs,
/// 3) reception control penalty accounting for ball arrival speed, scouted first touch, and pressure (cap 0.30),
/// 4) positive tactical pass bonuses scaled by completion probability.
/// </summary>
public sealed class Ai94PassSelectionCalibrationTests
{
    private static readonly PitchDimensions Pitch = new();
    private static readonly PassPlanner Planner = new(Pitch);
    private static readonly PassSuccessModel Model = new(Planner);

    [Fact]
    public void LostRace_CleanLaneDoesNotRescuePassWhenDefenderBeatsReceiverByAtLeastTenHundredths()
    {
        Assert.Equal(0.10f, PassSuccessModel.DecisiveRaceMarginSeconds, 4);
        Assert.Equal(0.10f, PassSuccessModel.DecisiveRaceRampSeconds, 4);
        Assert.Equal(1f, PassSuccessModel.LostRaceFactor01(0f), 5);
        Assert.Equal(0.5f, PassSuccessModel.LostRaceFactor01(-0.05f), 5);
        Assert.Equal(0f, PassSuccessModel.LostRaceFactor01(-0.10f), 5);
        Assert.Equal(0f, PassSuccessModel.LostRaceFactor01(-0.15f), 5);

        Vector2 from = Vector2.Zero;
        Vector2 to = new(18f, 0f);
        PassPlan plan = Planner.PlanGroundPass(from, 9, to, Vector2.Zero, 8f);
        Assert.True(plan.Feasible);

        PerceivedEntity receiver = MakeEntity(9, TeamId.Home, to);
        // Defender stands closer to the target so he arrives > 0.10 s before the ball despite a clean corridor.
        PerceivedEntity defender = MakeEntity(14, TeamId.Away, new Vector2(18f, 3.0f));
        FootballerObservation obs = MakeObservation(from, receiver, defender);

        PassSuccessTerms terms = Model.Estimate(obs, receiver, plan, laneClearance01: 1f);
        Assert.True(terms.DefenderMarginSeconds <= -0.10f,
            $"expected defender to win race by >= 0.10 s, got margin {terms.DefenderMarginSeconds:F3}s");
        Assert.Equal(PassSuccessModel.MinCompletion01, terms.CompletionProbability01, 4);
    }

    [Fact]
    public void ReceiverControlPenalty_IncreasesWithBallSpeed_WeakFirstTouch_AndPressure()
    {
        Assert.Equal(0.30f, PassSuccessModel.MaxControlPenalty01, 4);

        Vector2 from = Vector2.Zero;
        Vector2 to = new(10f, 0f);
        // Short hard-struck pass arrives fast (> 14 m/s); gentle pass arrives slower (< 10 m/s).
        PassPlan slowPlan = new(true, Vector2.UnitX, to, Power01: 0.25f, FlightTimeSeconds: 1.25f, DistanceMeters: 10f);
        PassPlan fastPlan = new(true, Vector2.UnitX, to, Power01: 1.00f, FlightTimeSeconds: 0.45f, DistanceMeters: 10f);
        Assert.True(Planner.BallSpeedAtTime(fastPlan.Power01, fastPlan.FlightTimeSeconds) > 14f);
        Assert.True(Planner.BallSpeedAtTime(slowPlan.Power01, slowPlan.FlightTimeSeconds) < 10f);

        PerceivedEntity eliteReceiver = MakeEntity(9, TeamId.Home, to, firstTouch01: 0.90f);
        PerceivedEntity weakReceiver = MakeEntity(9, TeamId.Home, to, firstTouch01: 0.40f);

        PassSuccessTerms slowElite = Model.Estimate(MakeObservation(from, eliteReceiver), eliteReceiver, slowPlan, laneClearance01: 0.8f);
        PassSuccessTerms fastElite = Model.Estimate(MakeObservation(from, eliteReceiver), eliteReceiver, fastPlan, laneClearance01: 0.8f);
        PassSuccessTerms fastWeak = Model.Estimate(MakeObservation(from, weakReceiver), weakReceiver, fastPlan, laneClearance01: 0.8f);

        Assert.True(fastElite.CompletionProbability01 < slowElite.CompletionProbability01,
            $"fast arrival ({fastElite.CompletionProbability01:F3}) should incur higher control penalty than slow ({slowElite.CompletionProbability01:F3})");
        Assert.True(fastWeak.CompletionProbability01 < fastElite.CompletionProbability01,
            $"weak first touch ({fastWeak.CompletionProbability01:F3}) should lower completion vs elite ({fastElite.CompletionProbability01:F3})");
    }

    [Fact]
    public void ScoutingReport_QuantisesFirstTouchIntoCapabilityEstimate()
    {
        var player = new FootballerState
        {
            Id = 7,
            ShirtNumber = 7,
            Team = TeamId.Home,
            Role = TacticalRole.Winger,
            Attributes = new PlayerAttributes { FirstTouch01 = 0.63f },
            Tendencies = new PlayerTendencies()
        };

        ScoutingReport report = ScoutingReport.FromSquad(new[] { player });
        CapabilityEstimate est = report.Get(7);
        Assert.Equal(0.65f, est.FirstTouch01, 4);
    }

    [Fact]
    public void PositivePassPreference_ScalesByCompletionProbability_WhileNegativeStaysUnscaled()
    {
        Assert.Equal(0.40f, CandidateGenerator.MinViableCleanCorridorCompletion01, 4);

        Vector2 selfXZ = Vector2.Zero;
        Vector2 ballXZ = new(0.4f, 0f);
        PerceivedEntity forwardMate = MakeEntity(9, TeamId.Home, new Vector2(16f, 0f));
        PerceivedEntity backwardMate = MakeEntity(4, TeamId.Home, new Vector2(-12f, 0f));
        FootballerObservation obs = MakeObservation(ballXZ, forwardMate, backwardMate);

        var ai = new AiRuntimeConfig { EnableCombinations = false, EnableSwitchRecognition = false, EnableShallowSearch = false };
        var gen = new CandidateGenerator(Pitch, communication: null, ai) { TimeOnBall = 0.8f };
        gen.GenerateOnBallCandidates(obs, new Vector3(Pitch.HalfLength, 0f, 0f), offsideLineProjX: 40f);

        UtilityCandidate forwardPass = gen.Candidates.Single(c =>
            c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == 9 && c.Key.TargetTag == "ToFeet");
        UtilityCandidate backwardPass = gen.Candidates.Single(c =>
            c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == 4 && c.Key.TargetTag == "ToFeet");

        float rawForwardPref = CandidateGenerator.PassPreference(obs, 16f, laneClearance01: 1f);
        Assert.True(rawForwardPref > 0f);
        Assert.Equal(rawForwardPref * forwardPass.Terms.Probability01, forwardPass.Terms.Preference, 3);

        // Backward pass has negative preference (plus BackwardTerritoryCost) and must NOT be shrunk by p.
        Assert.True(backwardPass.Terms.Preference < 0f);
        float rawBackwardPref = CandidateGenerator.PassPreference(obs, -12f, laneClearance01: 1f)
                                - ActionValueScale.BackwardTerritoryCost;
        Assert.Equal(rawBackwardPref, backwardPass.Terms.Preference, 3);
    }

    private static PerceivedEntity MakeEntity(int id, TeamId team, Vector2 pos, float firstTouch01 = 0.80f) =>
        new(id, team, TacticalRole.CentralMidfielder, new Vector3(pos.X, 0f, pos.Y), Vector3.Zero, 1f)
        {
            Capability = CapabilityEstimate.Generic with { FirstTouch01 = firstTouch01 }
        };

    private static FootballerObservation MakeObservation(Vector2 ballXZ, params PerceivedEntity[] visible) => new()
    {
        SelfId = 8,
        SelfTeam = TeamId.Home,
        SelfRole = TacticalRole.CentralMidfielder,
        SelfPosition = new Vector3(0f, 0f, 0f),
        SelfVelocity = Vector3.Zero,
        SelfFacingXZ = Vector2.UnitX,
        Stamina01 = 1f,
        AvailableToKick = true,
        ControlQuality01 = 1f,
        PerceivedBallPosition = new Vector3(ballXZ.X, 0.11f, ballXZ.Y),
        PerceivedBallVelocity = Vector3.Zero,
        PossessingTeam = TeamId.Home,
        BallLastTouchedByPlayerId = 8,
        BallLastTouchedByTeam = TeamId.Home,
        BallControlState = BallControlState.Controlled,
        BallControllingPlayerId = 8,
        TacticalAnchorPosition = Vector3.Zero,
        AttackingDirectionX = 1f,
        MatchTimeSeconds = 10f,
        CurrentMatchPhase = MatchPhase.FirstHalf,
        IsSetPieceTaker = false,
        Tick = 600,
        VisiblePlayers = visible,
        TeamProfile = new TeamTacticalProfile(),
        SelfTendencies = new PlayerTendencies(),
        SelfAttributes = new PlayerAttributes()
    };
}
