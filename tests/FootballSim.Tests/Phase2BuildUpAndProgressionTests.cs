using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Phase 2 unit tests for <c>MATCH_AI_AND_GAMEPLAY_AUDIT_PLAN.md</c> (<c>ai90-rs1</c> → <c>ai91-rs1</c>):
/// softened individual tactical gating &amp; bounded cognitive noise, aligned unpressured early-touch recycle
/// timing, role-aware defender carry tapering, and midfield central-pivot progression in
/// <see cref="ReceptionValueModel"/>.
/// </summary>
public sealed class Phase2BuildUpAndProgressionTests
{
    private const int CarrierId = 6;
    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 GoalCentre = new(Pitch.HalfLength, 0f, 0f);

    /// <summary>
    /// Phase 2.1: a low-IQ midfielder (<c>TacticalIQ01 = 0.50</c>) must still evaluate at least 5 pass
    /// targets rather than pruning down to 3 and dropping central pivots / weak-side outlets.
    /// </summary>
    [Fact]
    public void LowIqMidfielder_EvaluatesAtLeastFivePassTargets()
    {
        PerceivedEntity[] mates =
        [
            Mate(11, TacticalRole.Striker, new Vector2(20f, 4f)),
            Mate(12, TacticalRole.Winger, new Vector2(18f, 22f)),
            Mate(13, TacticalRole.Winger, new Vector2(16f, -20f)),
            Mate(14, TacticalRole.CentralMidfielder, new Vector2(10f, 8f)),
            Mate(15, TacticalRole.DefensiveMidfielder, new Vector2(4f, -2f)),
            Mate(16, TacticalRole.FullBack, new Vector2(2f, -22f))
        ];

        FootballerObservation obs = Observation(
            carrierXZ: new Vector2(0f, 6f),
            role: TacticalRole.CentralMidfielder,
            visible: mates,
            attributes: new PlayerAttributes { TacticalIQ01 = 0.50f });

        var generator = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: 32f);

        int distinctGroundPassTargets = generator.Candidates
            .Where(c => c.Key.Kind == CandidateKind.Pass && c.Key.TargetTag == "ToFeet")
            .Select(c => c.Key.TargetPlayerId)
            .Distinct()
            .Count();

        Assert.True(distinctGroundPassTargets >= 5,
            $"low-IQ midfielder must evaluate at least 5 pass targets (Phase 2.1 floor), got {distinctGroundPassTargets}");
    }

    /// <summary>
    /// Phase 2.1: an ordinary-IQ carrier (<c>0.52</c>, below <c>SwitchRecognitionMinTacticalIQ01 = 0.62</c>)
    /// still recognizes an open far-side switch with a smooth scaled preference rather than a hard zero cutoff,
    /// while a high-IQ carrier (<c>0.85</c>) still earns a stronger switch preference.
    /// </summary>
    [Fact]
    public void OrdinaryIqCarrier_StillRecognizesOpenFarSideSwitch_WithSmoothIqScaling()
    {
        const int farWingerId = 11;
        PerceivedEntity[] visible =
        [
            Mate(farWingerId, TacticalRole.Winger, new Vector2(6f, -14f)),
            Opponent(21, TacticalRole.CentralMidfielder, new Vector2(2.5f, 16.0f)), // local pressure on carrier
            Opponent(22, TacticalRole.FullBack, new Vector2(18f, -20f))
        ];

        FootballerObservation BuildObs(float iq) => Observation(
            carrierXZ: new Vector2(0f, 16f),
            role: TacticalRole.CentralMidfielder,
            visible: visible,
            attributes: new PlayerAttributes { TacticalIQ01 = iq },
            teamSecurity: TransitionSecurityModel.FullySecure);

        var lowIqGen = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        var highIqGen = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        var offSwitchGen = new CandidateGenerator(Pitch, ai: new AiRuntimeConfig { EnableSwitchRecognition = false })
        {
            TimeOnBall = 0.8f
        };

        lowIqGen.GenerateOnBallCandidates(BuildObs(0.52f), GoalCentre, offsideLineProjX: 30f);
        highIqGen.GenerateOnBallCandidates(BuildObs(0.85f), GoalCentre, offsideLineProjX: 30f);
        offSwitchGen.GenerateOnBallCandidates(BuildObs(0.52f), GoalCentre, offsideLineProjX: 30f);

        Assert.True(lowIqGen.LastSwitchOpportunity.IsRecognized,
            "ordinary-IQ carrier must still recognize an open far-side switch (smooth scaling, no hard 0 cutoff)");
        Assert.True(highIqGen.LastSwitchOpportunity.IsRecognized);
        Assert.True(highIqGen.LastSwitchOpportunity.Preference > lowIqGen.LastSwitchOpportunity.Preference + 0.05f,
            $"high-IQ switch preference ({highIqGen.LastSwitchOpportunity.Preference:F3}) must exceed low-IQ ({lowIqGen.LastSwitchOpportunity.Preference:F3})");
        Assert.False(offSwitchGen.LastSwitchOpportunity.IsRecognized);
    }

    /// <summary>
    /// Phase 2.1: an ordinary-IQ carrier (<c>0.52</c>, below <c>CombinationMinTacticalIQ01 = 0.60</c>) on a
    /// cohesive squad (<c>TacticalCohesion01 &gt;= 0.45</c>) still initiates combinations with smooth IQ scaling
    /// instead of hitting a hard cutoff, while a high-IQ carrier earns a stronger combination preference and a
    /// low-cohesion amateur club (<c>&lt; 0.45</c>) stays gated off.
    /// </summary>
    [Fact]
    public void OrdinaryIqCarrier_StillInitiatesCombinationsOnCohesiveSquad_WithSmoothIqScaling()
    {
        const int receiverId = 10;
        PerceivedEntity[] visible =
        [
            Mate(receiverId, TacticalRole.CentralMidfielder, new Vector2(5f, 8f)),
            Opponent(21, TacticalRole.CentralMidfielder, new Vector2(-7.5f, 0.5f)),
            Opponent(22, TacticalRole.CenterBack, new Vector2(7f, 11.5f))
        ];

        FootballerObservation MakeObs(float iq, float cohesion01) => Observation(
            carrierXZ: new Vector2(-5f, 0f),
            role: TacticalRole.CentralMidfielder,
            visible: visible,
            attributes: new PlayerAttributes { TacticalIQ01 = iq },
            tendencies: new PlayerTendencies(),
            teamProfile: TeamTacticalProfile.Direct.WithTacticalCohesion(cohesion01));

        var ai = AiRuntimeConfig.Default;
        var offAi = new AiRuntimeConfig { EnableCombinations = false };

        float ToFeetScore(CandidateGenerator gen) =>
            Assert.Single(gen.Candidates,
                c => c.Key.Kind == CandidateKind.Pass &&
                     c.Key.TargetPlayerId == receiverId &&
                     c.Key.TargetTag == "ToFeet").UtilityScore;

        var lowIqCohesive = new CandidateGenerator(Pitch, new MatchCommunicationContext(ai), ai) { TimeOnBall = 1f };
        var lowIqOff = new CandidateGenerator(Pitch, new MatchCommunicationContext(offAi), offAi) { TimeOnBall = 1f };
        var highIqCohesive = new CandidateGenerator(Pitch, new MatchCommunicationContext(ai), ai) { TimeOnBall = 1f };
        var lowIqLowCohesion = new CandidateGenerator(Pitch, new MatchCommunicationContext(ai), ai) { TimeOnBall = 1f };

        lowIqCohesive.GenerateOnBallCandidates(MakeObs(0.52f, 0.70f), GoalCentre, offsideLineProjX: 34f);
        lowIqOff.GenerateOnBallCandidates(MakeObs(0.52f, 0.70f), GoalCentre, offsideLineProjX: 34f);
        highIqCohesive.GenerateOnBallCandidates(MakeObs(0.85f, 0.70f), GoalCentre, offsideLineProjX: 34f);
        lowIqLowCohesion.GenerateOnBallCandidates(MakeObs(0.52f, 0.28f), GoalCentre, offsideLineProjX: 34f);

        float offScore = ToFeetScore(lowIqOff);
        float lowCohesiveScore = ToFeetScore(lowIqCohesive);
        float highCohesiveScore = ToFeetScore(highIqCohesive);
        float lowAmateurScore = ToFeetScore(lowIqLowCohesion);

        Assert.True(lowCohesiveScore > offScore + 0.02f,
            $"ordinary-IQ carrier on cohesive squad ({lowCohesiveScore:F3}) must earn combination preference above combinations-off ({offScore:F3})");
        Assert.True(highCohesiveScore > lowCohesiveScore + 0.02f,
            $"high-IQ carrier ({highCohesiveScore:F3}) must earn stronger combination preference than ordinary-IQ ({lowCohesiveScore:F3})");
        Assert.Equal(offScore, lowAmateurScore, precision: 4);
    }

    /// <summary>
    /// Phase 2.1: fresh mid-tier players (<c>IQ = 0.60, Composure = 0.60</c>) stay well below half of
    /// <see cref="AiRuntimeConfig.CommitmentBonus"/> in evaluation noise so tick-to-tick noise does not
    /// cause random carry/pass flicker.
    /// </summary>
    [Fact]
    public void MidTierFreshPlayer_CognitiveEvaluationNoiseStaysBelowCommitmentMargin()
    {
        var midTier = new PlayerAttributes { TacticalIQ01 = 0.60f, Composure01 = 0.60f };
        CognitiveState state = PlayerCognitiveState.Compute(midTier, stamina01: 1f);
        float maxSingleCandidateSwing = state.EvaluationError01 * PlayerCognitiveState.EvaluationUtilitySpan;

        Assert.True(maxSingleCandidateSwing < AiRuntimeConfig.Default.CommitmentBonus * 0.45f,
            $"mid-tier fresh evaluation swing ({maxSingleCandidateSwing:F4}) must stay well below CommitmentBonus ({AiRuntimeConfig.Default.CommitmentBonus:F2})");
    }

    private static PerceivedEntity Mate(int id, TacticalRole role, Vector2 posXZ) => new(
        id, TeamId.Home, role, new Vector3(posXZ.X, 0f, posXZ.Y), Vector3.Zero, 1f)
    {
        Capability = CapabilityEstimate.Generic
    };

    private static PerceivedEntity Opponent(int id, TacticalRole role, Vector2 posXZ) => new(
        id, TeamId.Away, role, new Vector3(posXZ.X, 0f, posXZ.Y), Vector3.Zero, 1f)
    {
        Capability = CapabilityEstimate.Generic
    };

    private static FootballerObservation Observation(
        Vector2 carrierXZ,
        TacticalRole role,
        IReadOnlyList<PerceivedEntity> visible,
        PlayerAttributes? attributes = null,
        PlayerTendencies? tendencies = null,
        RestDefence teamSecurity = default,
        TeamTacticalProfile? teamProfile = null) => new()
    {
        SelfId = CarrierId,
        SelfTeam = TeamId.Home,
        SelfRole = role,
        SelfPosition = new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
        SelfVelocity = Vector3.Zero,
        SelfFacingXZ = new Vector2(1f, 0f),
        Stamina01 = 1f,
        AvailableToKick = true,
        ControlQuality01 = 1f,
        PerceivedBallPosition = new Vector3(carrierXZ.X + 0.4f, 0.11f, carrierXZ.Y),
        PerceivedBallVelocity = Vector3.Zero,
        PossessingTeam = TeamId.Home,
        BallLastTouchedByPlayerId = CarrierId,
        BallLastTouchedByTeam = TeamId.Home,
        BallControlState = BallControlState.Controlled,
        BallControllingPlayerId = CarrierId,
        TacticalAnchorPosition = new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
        AttackingDirectionX = 1f,
        MatchTimeSeconds = 30f,
        CurrentMatchPhase = MatchPhase.FirstHalf,
        IsSetPieceTaker = false,
        Tick = 1800,
        VisiblePlayers = visible,
        TeamProfile = teamProfile ?? TeamTacticalProfile.PossessionControl,
        SelfTendencies = tendencies ?? PlayerTendencyProfile.ForRole(role),
        SelfAttributes = attributes ?? new PlayerAttributes(),
        TeamSecurity = teamSecurity
    };
}
