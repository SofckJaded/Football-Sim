using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Phase 1 unit tests for <c>MATCH_AI_AND_GAMEPLAY_AUDIT_PLAN.md</c> (<c>ai90-rs1</c> → <c>ai91-rs1</c>):
/// narrow shot-block cone, in-box backward/cutback shot guard, close-range shot power &amp; rebound responsiveness,
/// decoupled passing/finishing accuracy, recalibrated amateur pass scatter, and uncertainty/offside/6-yard-box guards.
/// </summary>
public sealed class Phase1FinishingAndPassingTests
{
    private const int CarrierId = 9;
    private const int MateId = 8;
    private const int Defender1Id = 15;
    private const int Defender2Id = 16;
    private const int KeeperId = 50;

    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 GoalCentre = new(Pitch.HalfLength, 0f, 0f);

    /// <summary>
    /// Phase 1.1 &amp; 1.2: an open 10–11 m box chance with beaten defenders offset 1.6–2.0 m off the shot ray
    /// must score a clean shot lane and choose <c>ShootAtGoal</c> over a backward layoff/recycle/cutback to the D.
    /// </summary>
    [Fact]
    public void OpenBoxChance_WithOffsetBeatenDefenders_ChoosesShootOverBackwardLayoffAndCutback()
    {
        Vector2 carrierXZ = new(Pitch.HalfLength - 10.5f, 1.0f);
        Vector2 farPostXZ = new(Pitch.HalfLength, -(Pitch.HalfGoalWidth - 0.75f));

        // Two beaten defenders offset ~1.7–1.9 m off the shot rays: the wide passing cone penalizes them,
        // whereas the dedicated narrow shot cone sees an open finish.
        PerceivedEntity def1 = Opponent(Defender1Id, TacticalRole.CenterBack, new Vector2(Pitch.HalfLength - 5.0f, 2.7f));
        PerceivedEntity def2 = Opponent(Defender2Id, TacticalRole.FullBack, new Vector2(Pitch.HalfLength - 3.5f, -3.4f));
        PerceivedEntity keeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 1.5f, 0.4f));
        PerceivedEntity edgeOfDMate = Mate(MateId, new Vector2(Pitch.HalfLength - 18.5f, 0.0f));

        PerceivedEntity[] visible = [def1, def2, keeper, edgeOfDMate];

        float widePassLane = CandidateGenerator.EvaluateLaneClearance(
            carrierXZ, farPostXZ, visible, TeamId.Home, excludeGoalkeeper: true);
        float narrowShotLane = CandidateGenerator.EvaluateShotLaneClearance(
            carrierXZ, farPostXZ, visible, TeamId.Home);

        Assert.True(narrowShotLane > 0.90f,
            $"narrow shot cone must treat 1.7+ m offset beaten defenders as clear, got {narrowShotLane:F3}");
        Assert.True(narrowShotLane > widePassLane + 0.15f,
            $"narrow shot cone ({narrowShotLane:F3}) must clear offset defenders that wide pass cone ({widePassLane:F3}) penalized");

        var comms = new MatchCommunicationContext();
        FootballerObservation obs = Observation(carrierXZ, visible);
        var generator = new CandidateGenerator(Pitch, comms) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 3f);

        UtilityCandidate best = BestCandidate(generator);
        Assert.Equal(CandidateKind.Shot, best.Key.Kind);
        Assert.Equal("ShootAtGoal", best.ActionName);
    }

    /// <summary>
    /// Phase 1.2: a carrier inside the box at a good shooting angle (&gt;= 16°) with a viable shot must not
    /// let an unadvertised cutback pullback to the edge of the D outbid <c>ShootAtGoal</c>.
    /// </summary>
    [Fact]
    public void InBoxGoodAngleCarrier_ChoosesShotOverCutbackPullback()
    {
        // (42, 12) is inside the penalty area (x >= 36, |z| <= 20.16), ~15.95 m out, ~16.9 deg goal angle.
        Vector2 carrierXZ = new(42.0f, 12.0f);
        PerceivedEntity keeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 1.5f, 1.0f));
        PerceivedEntity openEdgeOfDMate = Mate(MateId, new Vector2(35.0f, 3.0f));

        var comms = new MatchCommunicationContext();
        FootballerObservation obs = Observation(carrierXZ, [keeper, openEdgeOfDMate]);
        var generator = new CandidateGenerator(Pitch, comms) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 3f);

        UtilityCandidate best = BestCandidate(generator);
        Assert.Equal(CandidateKind.Shot, best.Key.Kind);
        Assert.Equal("ShootAtGoal", best.ActionName);
    }

    /// <summary>
    /// Phase 1.3: close-range placed shots carry firm horizontal speed while staying low under the bar, and
    /// close-range rebound shots inside 12 m unlock faster (~0.18 s) while still blocking zero-tick double-strikes.
    /// </summary>
    [Fact]
    public void CloseRangeShotPower_AndQuickReboundWindow_WorkTogether()
    {
        float nearPower = ActionValueScale.ShotPowerForDistance(8.0f);
        Assert.InRange(nearPower, 0.45f, 0.73f);

        Vector2 carrierXZ = new(Pitch.HalfLength - 7.5f, 0.5f);
        PerceivedEntity keeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 1.5f, 0f));
        FootballerObservation obs = Observation(carrierXZ, [keeper]);

        var generator = new CandidateGenerator(Pitch) { TimeOnBall = 0.4f };
        generator.NoteDecision(obs, new CandidateKey(CandidateKind.Shot, TargetTag: "goal"));

        // Zero-tick double-strike still blocked.
        generator.Clear();
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 3f);
        Assert.DoesNotContain(generator.Candidates, c => c.Key.Kind == CandidateKind.Shot);

        // After 0.18 s (~11 ticks), 6-yard scramble tap-in is unlocked.
        generator.TickTimers(0.18f);
        generator.Clear();
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 3f);
        Assert.Contains(generator.Candidates, c => c.Key.Kind == CandidateKind.Shot);

        // Execution close-range shot combines firm horizontal pace (> 28 m/s for default shooter, low under the bar)
        // with faster scramble KickRecoveryTimer (<= 0.20 s).
        var shooter = MakePlayer(CarrierId, TeamId.Home, TacticalRole.Striker, new Vector3(Pitch.HalfLength - 8f, 0f, 0f));
        var ball = MakeBall(new Vector3(Pitch.HalfLength - 7.6f, 0.11f, 0f), CarrierId);
        shooter.LastCommand = ShotCommand(new Vector2(1f, 0f), nearPower);
        new FootballerExecutionSystem(Pitch).UpdateLocomotionAndContacts(
            [shooter], ball, new SeededRandom(11), SimConstants.FixedDeltaTime, tick: 1);
        float horizSpeed = new Vector2(ball.Velocity.X, ball.Velocity.Z).Length();
        Assert.True(horizSpeed >= 28.0f,
            $"close-range placed finish must have crisp pace (>= 28 m/s), got {horizSpeed:F1} m/s");
        Assert.True(shooter.KickRecoveryTimer <= 0.20f,
            $"close-range shot KickRecoveryTimer should allow quick scrambles (<= 0.20 s), got {shooter.KickRecoveryTimer:F2} s");

        var solver = new BallPhysicsSolver();
        float crossingY = float.NaN;
        for (int i = 0; i < 180 && float.IsNaN(crossingY); i++)
        {
            solver.Step(ball, SimConstants.FixedDeltaTime);
            if (ball.Position.X >= Pitch.HalfLength) crossingY = ball.Position.Y;
        }
        Assert.InRange(crossingY, 0.20f, 1.80f);
    }

    /// <summary>
    /// Phase 1.4: <see cref="PlayerAttributes.FinishingAccuracy01"/> defaults to null (falling back to
    /// <see cref="PlayerAttributes.FootAccuracy01"/>), validates 0..1, and decouples pass execution accuracy
    /// from finishing accuracy so a defender with Passing=65, Finishing=30 does not suffer pass scatter.
    /// </summary>
    [Fact]
    public void FinishingAccuracy01_DecouplesPassAndShotExecutionScatter_AndValidates()
    {
        var defaults = new PlayerAttributes();
        Assert.Null(defaults.FinishingAccuracy01);
        Assert.Equal(defaults.FootAccuracy01, defaults.EffectiveFinishingAccuracy01);
        SimulationConfigValidation.ValidatePlayerAttributes(defaults);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SimulationConfigValidation.ValidatePlayerAttributes(new PlayerAttributes { FinishingAccuracy01 = -0.05f }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SimulationConfigValidation.ValidatePlayerAttributes(new PlayerAttributes { FinishingAccuracy01 = 1.05f }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SimulationConfigValidation.ValidatePlayerAttributes(new PlayerAttributes { FinishingAccuracy01 = float.NaN }));

        // Passing=65 -> FootAccuracy01 ~ 0.766 (>= 0.72 cliff); Finishing=30 -> FinishingAccuracy01 ~ 0.566.
        var defenderAttrs = new PlayerAttributes
        {
            FootAccuracy01 = 0.766f,
            FinishingAccuracy01 = 0.566f
        };
        var balancedAttrs = new PlayerAttributes
        {
            FootAccuracy01 = 0.766f,
            FinishingAccuracy01 = 0.766f
        };

        float defenderPassAngleSum = 0f;
        float balancedPassAngleSum = 0f;
        float defenderShotAngleSum = 0f;
        float balancedShotAngleSum = 0f;

        const int samples = 60;
        for (int i = 0; i < samples; i++)
        {
            ulong seed = (ulong)(1000 + i);
            defenderPassAngleSum += MeasureKickAngleErrorDeg(defenderAttrs, KickIntentType.GroundPass, 0.35f, seed);
            balancedPassAngleSum += MeasureKickAngleErrorDeg(balancedAttrs, KickIntentType.GroundPass, 0.35f, seed);
            defenderShotAngleSum += MeasureKickAngleErrorDeg(defenderAttrs, KickIntentType.Shot, 0.65f, seed);
            balancedShotAngleSum += MeasureKickAngleErrorDeg(balancedAttrs, KickIntentType.Shot, 0.65f, seed);
        }

        // Exact same RNG & FootAccuracy01 => pass execution is bit-identical regardless of low FinishingAccuracy01.
        Assert.Equal(balancedPassAngleSum, defenderPassAngleSum, precision: 4);
        Assert.True(defenderShotAngleSum > balancedShotAngleSum * 1.4f,
            $"low FinishingAccuracy01 must still scatter shots more: defender={defenderShotAngleSum / samples:F2}° vs balanced={balancedShotAngleSum / samples:F2}°");
    }

    /// <summary>
    /// Phase 1.5: recalibrated <c>amateurDeficit</c> keeps routine 12 m ground passes playable for lower-tier
    /// passers while preserving clear skill differentiation on long pressured deliveries.
    /// </summary>
    [Fact]
    public void AmateurPassScatter_RoutineShortPassPlayable_LongPressuredPassScattersMore()
    {
        var amateurAttrs = new PlayerAttributes { FootAccuracy01 = 0.58f, Composure01 = 0.55f };

        float shortAngleSum = 0f;
        float shortSpeedDeltaSum = 0f;
        float longPressuredAngleSum = 0f;

        float expectedShortSpeed = KickLaunchModel.For(KickIntentType.GroundPass, 0.35f, new Vector2(1f, 0f), 0f).Velocity.Length();
        const int samples = 80;

        for (int i = 0; i < samples; i++)
        {
            ulong seed = (ulong)(2000 + i);
            (float sAngle, float sSpeed) = MeasurePassError(amateurAttrs, 0.35f, withPressure: false, seed);
            (float lAngle, _) = MeasurePassError(amateurAttrs, 0.85f, withPressure: true, seed);
            shortAngleSum += sAngle;
            shortSpeedDeltaSum += MathF.Abs(sSpeed - expectedShortSpeed) / expectedShortSpeed;
            longPressuredAngleSum += lAngle;
        }

        float meanShortAngle = shortAngleSum / samples;
        float meanShortSpeedRelErr = shortSpeedDeltaSum / samples;
        float meanLongPressuredAngle = longPressuredAngleSum / samples;

        Assert.True(meanShortAngle < 3.5f,
            $"routine 12 m ground pass mean angle error must stay playable (< 3.5°), got {meanShortAngle:F2}°");
        Assert.True(meanShortSpeedRelErr < 0.08f,
            $"routine 12 m ground pass mean speed error must stay playable (< 8%), got {meanShortSpeedRelErr * 100f:F1}%");
        Assert.True(meanLongPressuredAngle > meanShortAngle * 1.5f,
            $"long pressured pass ({meanLongPressuredAngle:F2}°) must scatter significantly more than routine short pass ({meanShortAngle:F2}°)");
    }

    /// <summary>
    /// Phase 1.6: blind passes directly across the own 6-yard box while an opponent lurks nearby must be refused.
    /// </summary>
    [Fact]
    public void BlindPass_DirectlyAcrossOwnSixYardBox_WithOpponentNearby_IsRejected()
    {
        // Home attacks +X, so own 6-yard box is x in [-52.5, -47.0], z in [-9.16, +9.16].
        Vector2 carrierXZ = new(-49.0f, -11.0f);
        PerceivedEntity farSideDefender = Mate(MateId, new Vector2(-49.0f, 11.0f));
        PerceivedEntity lurkingStriker = Opponent(Defender1Id, TacticalRole.Striker, new Vector2(-44.0f, 1.0f));

        FootballerObservation obs = Observation(carrierXZ, [farSideDefender, lurkingStriker]);
        var generator = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: 0f);

        Assert.DoesNotContain(generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == MateId);
    }

    /// <summary>
    /// Phase 1.6: <c>AddRecyclePass</c> charges positional uncertainty on remembered defenders near the lane so
    /// a stale presser cannot be treated as a clean recycle corridor.
    /// </summary>
    [Fact]
    public void RecyclePass_ChargesUncertaintyOnRememberedDefenderNearLane()
    {
        Vector2 carrierXZ = new(10.0f, 0.0f);
        PerceivedEntity deepMate = Mate(MateId, new Vector2(-10.0f, 0.0f));

        // Stale defender 2.4 m off the recycle lane with 1.8 m positional uncertainty: clean without uncertainty,
        // degraded when uncertainty is charged.
        PerceivedEntity freshOpp = new(
            Defender1Id, TeamId.Away, TacticalRole.CentralMidfielder,
            new Vector3(0.0f, 0f, 2.4f), Vector3.Zero, 0.95f)
        {
            Capability = CapabilityEstimate.Generic,
            PositionUncertaintyMeters = 0f
        };
        PerceivedEntity staleOpp = freshOpp with { PositionUncertaintyMeters = 1.8f };

        // Use MaxPassTargets = 1 with a forward decoy mate at settled TimeOnBall so AddPassCandidates claims
        // the forward mate and AddRecyclePass owns the backward "Recycle" candidate rather than ToFeet.
        PerceivedEntity forwardDecoy = Mate(12, new Vector2(22.0f, 12.0f));
        var oneTargetAi = new AiRuntimeConfig { MaxPassTargets = 1 };
        var freshGen = new CandidateGenerator(Pitch, ai: oneTargetAi) { TimeOnBall = 0.8f };
        freshGen.GenerateOnBallCandidates(Observation(carrierXZ, [forwardDecoy, deepMate, freshOpp]), GoalCentre, offsideLineProjX: 30f);

        var staleGen = new CandidateGenerator(Pitch, ai: oneTargetAi) { TimeOnBall = 0.8f };
        staleGen.GenerateOnBallCandidates(Observation(carrierXZ, [forwardDecoy, deepMate, staleOpp]), GoalCentre, offsideLineProjX: 30f);

        UtilityCandidate? freshRecycle = FindRecycle(freshGen, MateId);
        UtilityCandidate? staleRecycle = FindRecycle(staleGen, MateId);

        Assert.NotNull(freshRecycle);
        Assert.Equal("Recycle", freshRecycle.Value.Key.TargetTag);
        if (staleRecycle is not null)
        {
            Assert.True(staleRecycle.Value.Terms.Probability01 < freshRecycle.Value.Terms.Probability01 - 0.05f,
                $"stale defender uncertainty must degrade recycle completion: stale={staleRecycle.Value.Terms.Probability01:F3} vs fresh={freshRecycle.Value.Terms.Probability01:F3}");
        }
    }

    /// <summary>
    /// Phase 1.2 review fix: a short in-box backward <c>ToFeet</c> layoff (<c>-1.5 m</c>, inside the
    /// general <c>-2.0 m</c> outfield deadband) must still pay the doubled in-box backward-territory penalty
    /// whenever a viable shot exists.
    /// </summary>
    [Fact]
    public void InBoxShortBackwardLayoff_WithinTwoMeters_ReceivesInBoxBackwardPenalty()
    {
        Vector2 carrierXZ = new(42.0f, 1.0f);
        PerceivedEntity keeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 1.5f, 0.2f));
        PerceivedEntity shortLayoffMate = Mate(MateId, new Vector2(40.5f, 7.0f)); // -1.5 m behind, ~6.3 m away

        FootballerObservation obs = Observation(carrierXZ, [keeper, shortLayoffMate]);

        var openShotGen = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        openShotGen.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 3f);

        var cooldownGen = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        cooldownGen.NoteDecision(obs, new CandidateKey(CandidateKind.Shot, TargetTag: "goal"));
        cooldownGen.Clear();
        cooldownGen.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 3f);

        UtilityCandidate? openLayoff = FindPassByTag(openShotGen, MateId, "ToFeet");
        UtilityCandidate? noShotLayoff = FindPassByTag(cooldownGen, MateId, "ToFeet");

        Assert.NotNull(openLayoff);
        Assert.NotNull(noShotLayoff);
        Assert.True(
            openLayoff.Value.Terms.Preference < noShotLayoff.Value.Terms.Preference - ActionValueScale.BackwardTerritoryCost * 1.5f,
            $"short in-box backward ToFeet layoff must pay 2x BackwardTerritoryCost when a viable shot exists: withShot={openLayoff.Value.Terms.Preference:F3} vs noShot={noShotLayoff.Value.Terms.Preference:F3}");
        Assert.Equal(CandidateKind.Shot, BestCandidate(openShotGen).Key.Kind);
    }

    /// <summary>
    /// Phase 1.4 review fix: dead-ball shot specialist selection (penalties and direct free kicks &lt;= 30 m)
    /// and direct free-kick shot utility must read <see cref="PlayerAttributes.EffectiveFinishingAccuracy01"/>
    /// so a high-passing / low-finishing playmaker is not picked over a true finisher.
    /// </summary>
    [Fact]
    public void DeadBallShots_PenaltyAndDirectFreeKick_UseEffectiveFinishingAccuracy()
    {
        var playmaker = MakePlayer(
            id: 6, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(10f, 0f, 0f),
            new PlayerAttributes
            {
                FootAccuracy01 = 0.94f,
                FinishingAccuracy01 = 0.45f,
                Composure01 = 0.82f,
                ShotPowerMax = 31.0f
            });
        var finisher = MakePlayer(
            id: 9, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(10f, 0f, 5f),
            new PlayerAttributes
            {
                FootAccuracy01 = 0.68f,
                FinishingAccuracy01 = 0.93f,
                Composure01 = 0.82f,
                ShotPowerMax = 31.0f
            });
        var keeper = MakePlayer(id: 1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f));

        FootballerState[] squad = [keeper, playmaker, finisher];
        Vector3 penSpot = new(Pitch.HalfLength - 11f, 0.11f, 0f);
        Vector3 fkSpot = new(Pitch.HalfLength - 22f, 0.11f, 2f);

        FootballerState? penTaker = SetPieceTakerSelector.SelectTaker(
            RestartKind.PenaltyKick, TeamId.Home, penSpot, squad, homeAttackDirX: 1f, Pitch);
        FootballerState? fkTaker = SetPieceTakerSelector.SelectTaker(
            RestartKind.FreeKick, TeamId.Home, fkSpot, squad, homeAttackDirX: 1f, Pitch);

        Assert.Equal(finisher.Id, penTaker?.Id);
        Assert.Equal(finisher.Id, fkTaker?.Id);

        var belief = new TeamBelief(TeamId.Home);
        Vector2 fkBallXZ = new(fkSpot.X, fkSpot.Z);
        Vector2 oppGoalXZ = new(Pitch.HalfLength, 0f);
        float finisherFkUtility = RestartPolicy.EvaluateDirectFreeKickShotUtility(fkBallXZ, oppGoalXZ, finisher, belief);
        float playmakerFkUtility = RestartPolicy.EvaluateDirectFreeKickShotUtility(fkBallXZ, oppGoalXZ, playmaker, belief);
        Assert.True(finisherFkUtility > playmakerFkUtility + 0.05f,
            $"direct FK shot utility must reflect FinishingAccuracy01: finisher={finisherFkUtility:F3} vs playmaker={playmakerFkUtility:F3}");
    }

    /// <summary>
    /// Phase 1.6 review fix: advertised cross and driven runners who are already statically offside
    /// (<c>mateProj &gt; onsideMax</c>) while stationary or jogging slowly must still be rejected.
    /// </summary>
    [Fact]
    public void AdvertisedCrossAndDriven_RejectStaticallyOffsideRunner()
    {
        const float offsideLineProjX = 40.0f;
        Vector2 carrierXZ = new(33.0f, 22.0f);
        // Already statically offside (41.2 > 39.0) and stationary (forwardSpeed = 0 <= 1.5 m/s).
        PerceivedEntity staticOffsideMate = new(
            MateId, TeamId.Home, TacticalRole.Striker,
            new Vector3(41.2f, 0f, -2.0f),
            Vector3.Zero,
            0.95f)
        {
            Capability = CapabilityEstimate.Generic
        };

        var comms = new MatchCommunicationContext();
        var path = new RunPath(
            RunKind.LateBoxArrival,
            StartXZ: new Vector2(39.0f, -2.0f),
            MeetXZ: new Vector2(42.0f, -2.0f),
            MeetRadiusMeters: 2.5f,
            StartTick: 480,
            MeetTick: 560,
            ExpiresTick: 620,
            HoldUntilTick: 480,
            HoldXZ: new Vector2(39.0f, -2.0f),
            Confidence01: 0.90f);
        comms.Runs.Publish(TeamId.Home, MateId, new RunIntent(path, TacticalJob.DepthRun, 480), 480);

        FootballerObservation obs = Observation(carrierXZ, visible: [staticOffsideMate]);
        var generator = new CandidateGenerator(Pitch, comms) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX);

        Assert.DoesNotContain(generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == MateId);
    }

    /// <summary>
    /// Phase 1.6 review fix: with comms enabled, flat driven switches across the own 6-yard box while an
    /// opponent lurks nearby must also be rejected alongside ground and recycle passes.
    /// </summary>
    [Fact]
    public void DrivenPass_DirectlyAcrossOwnSixYardBox_WithCommsAndOpponentNearby_IsRejected()
    {
        Vector2 carrierXZ = new(-49.0f, -11.0f);
        PerceivedEntity farSideDefender = Mate(MateId, new Vector2(-49.0f, 11.0f));
        PerceivedEntity lurkingStriker = Opponent(Defender1Id, TacticalRole.Striker, new Vector2(-44.0f, 1.0f));

        var comms = new MatchCommunicationContext();
        FootballerObservation obs = Observation(carrierXZ, [farSideDefender, lurkingStriker]);
        var generator = new CandidateGenerator(Pitch, comms) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: 0f);

        Assert.DoesNotContain(generator.Candidates,
            c => c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == MateId);
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    private static UtilityCandidate BestCandidate(CandidateGenerator generator)
    {
        Assert.True(generator.CandidateCount > 0, "expected at least one candidate");
        UtilityCandidate best = generator.Candidates[0];
        for (int i = 1; i < generator.CandidateCount; i++)
        {
            if (generator.Candidates[i].UtilityScore > best.UtilityScore)
                best = generator.Candidates[i];
        }

        return best;
    }

    private static UtilityCandidate? FindRecycle(CandidateGenerator generator, int targetId) =>
        FindPassByTag(generator, targetId, "Recycle");

    private static UtilityCandidate? FindPassByTag(CandidateGenerator generator, int targetId, string tag)
    {
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            UtilityCandidate c = generator.Candidates[i];
            if (c.Key.Kind == CandidateKind.Pass &&
                c.Key.TargetPlayerId == targetId &&
                string.Equals(c.Key.TargetTag, tag, StringComparison.Ordinal))
                return c;
        }

        return null;
    }

    private static float MeasureKickAngleErrorDeg(
        PlayerAttributes attrs, KickIntentType kickType, float power01, ulong seed)
    {
        var player = MakePlayer(CarrierId, TeamId.Home, TacticalRole.CenterBack, Vector3.Zero, attrs);
        var ball = MakeBall(new Vector3(0.4f, 0.11f, 0f), CarrierId);
        player.LastCommand = new FootballerCommand(
            new Vector2(1f, 0f), new Vector2(1f, 0f),
            false, false, false, false, false, Vector3.Zero,
            kickType, new Vector3(1f, 0f, 0f), power01, 0f);

        new FootballerExecutionSystem(Pitch).UpdateLocomotionAndContacts(
            [player], ball, new SeededRandom(seed), SimConstants.FixedDeltaTime, tick: 1);

        Vector2 dir = Vector2.Normalize(new Vector2(ball.Velocity.X, ball.Velocity.Z));
        float dot = Math.Clamp(Vector2.Dot(dir, new Vector2(1f, 0f)), -1f, 1f);
        return MathF.Acos(dot) * (180f / MathF.PI);
    }

    private static (float AngleDeg, float Speed) MeasurePassError(
        PlayerAttributes attrs, float power01, bool withPressure, ulong seed)
    {
        var player = MakePlayer(CarrierId, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero, attrs);
        var ball = MakeBall(new Vector3(0.4f, 0.11f, 0f), CarrierId);
        player.LastCommand = new FootballerCommand(
            new Vector2(1f, 0f), new Vector2(1f, 0f),
            false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass, new Vector3(1f, 0f, 0f), power01, 0f);

        FootballerState[] players = withPressure
            ? [player, MakePlayer(Defender1Id, TeamId.Away, TacticalRole.DefensiveMidfielder, new Vector3(1.1f, 0f, 0.4f))]
            : [player];

        new FootballerExecutionSystem(Pitch).UpdateLocomotionAndContacts(
            players, ball, new SeededRandom(seed), SimConstants.FixedDeltaTime, tick: 1);

        Vector2 velXZ = new(ball.Velocity.X, ball.Velocity.Z);
        float speed = velXZ.Length();
        Vector2 dir = speed > 1e-4f ? velXZ / speed : new Vector2(1f, 0f);
        float dot = Math.Clamp(Vector2.Dot(dir, new Vector2(1f, 0f)), -1f, 1f);
        return (MathF.Acos(dot) * (180f / MathF.PI), speed);
    }

    private static FootballerState MakePlayer(
        int id, TeamId team, TacticalRole role, Vector3 pos, PlayerAttributes? attrs = null) => new()
        {
            Id = id,
            ShirtNumber = id,
            Team = team,
            Role = role,
            Position = pos,
            FacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            Attributes = attrs ?? new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role)
        };

    private static BallState MakeBall(Vector3 pos, int ownerId) => new()
    {
        Position = pos,
        PreviousPosition = pos,
        LastTouchedByPlayerId = ownerId,
        LastTouchedByTeam = TeamId.Home
    };

    private static FootballerCommand ShotCommand(Vector2 aim, float power01) => new(
        aim, aim, false, false, false, false, false, Vector3.Zero,
        KickIntentType.Shot, new Vector3(aim.X, 0f, aim.Y), power01, 0f);

    private static PerceivedEntity Mate(int id, Vector2 pos) =>
        new(id, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(pos.X, 0f, pos.Y), Vector3.Zero, 0.95f)
        {
            Capability = CapabilityEstimate.Generic
        };

    private static PerceivedEntity Opponent(int id, TacticalRole role, Vector2 pos) =>
        new(id, TeamId.Away, role, new Vector3(pos.X, 0f, pos.Y), Vector3.Zero, 0.95f)
        {
            Capability = CapabilityEstimate.Generic
        };

    private static FootballerObservation Observation(
        Vector2 carrierXZ,
        IReadOnlyList<PerceivedEntity> visible,
        Vector2? facingXZ = null) => new()
        {
            SelfId = CarrierId,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Striker,
            SelfPosition = new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = facingXZ ?? new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(carrierXZ.X + 0.35f, 0.11f, carrierXZ.Y),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = CarrierId,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = CarrierId,
            TacticalAnchorPosition = new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 120f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 500,
            VisiblePlayers = visible,
            TeamProfile = new TeamTacticalProfile(),
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.Striker),
            SelfAttributes = new PlayerAttributes()
        };
}
