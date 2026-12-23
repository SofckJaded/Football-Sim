using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;

namespace FootballSim.AI;

public sealed partial class CandidateGenerator
{
    /// <summary>
    /// The cheap geometric gates every pass target must pass, applied identically by the pre-rank and by
    /// the planner so the two can never disagree about who is a candidate.
    ///
    /// A4.4 removed the blanket "no backward pass in the final third" rule: the value scale now prices a
    /// backward reception by its progression, so a safe recycle simply loses to a better forward option
    /// instead of being forbidden. The offside rule, the distance band and the goalkeeper exclusion stay —
    /// they are feasibility, not policy.
    /// </summary>
    private bool IsPassTargetEligible(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        float offsideLineProjX,
        bool humanCalled,
        out float forwardMeters,
        out string? refusal,
        bool underHeavyPressure = false)
    {
        forwardMeters = 0f;
        refusal = null;

        bool isHumanCaller = humanCalled && mate.PlayerId == _communication!.HumanCallForPassPlayerId;
        if (mate.PlayerId == obs.SelfId) return false;
        if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) return false;

        float mateProjX = mate.EstimatedPosition.X * obs.AttackingDirectionX;
        // A5.4: one tactical margin, and the same number the run generator keeps — the law's own threshold
        // is the contact snapshot (0.15 m), so a ball played to a man a hand's width inside the line is a
        // guess on the passer's own perception rather than a fact. A human caller is exempt because the
        // request is theirs to make and the law is judged at the contact.
        if (!isHumanCaller && mateProjX > offsideLineProjX - OffsideTactics.MarginMeters)
        {
            refusal = RejectionOffside;
            return false;
        }

        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        float rawDistance = Vector2.Distance(ballXZ, mateXZ);
        bool isOneTwoContinuationTarget = _ai.EnableCombinations &&
                                          obs.Combination.IsReceiver &&
                                          obs.Combination.Kind == CombinationKind.OneTwo &&
                                          obs.Combination.ContinuationTargetId == mate.PlayerId;
        float minPassDistance = isOneTwoContinuationTarget
            ? 2.0f
            : (underHeavyPressure ? EmergencyMinPassDistanceMeters : MinPassDistanceMeters);
        bool withinRange = rawDistance >= minPassDistance && rawDistance <= MaxPassDistanceMeters;
        if (!withinRange && isHumanCaller &&
            _communication!.HumanCallKind == HumanPassCallKind.Lofted &&
            rawDistance >= minPassDistance && rawDistance <= MaxAerialPassDistanceMeters)
        {
            withinRange = true;
        }
        if (!withinRange && !isHumanCaller &&
            obs.SelfRole != TacticalRole.Goalkeeper &&
            rawDistance > MaxPassDistanceMeters && rawDistance <= MaxAerialPassDistanceMeters)
        {
            // ai81 (Batch 2.2): admit 32–46 m far-side switches and forward announced runs as aerial-only
            // pass targets; ground passes stay bounded to MaxPassDistanceMeters inside AddPassesToMate.
            bool aerialSwitch = (CanRecognizeSwitch(obs) &&
                                 SwitchRecognition.IsSwitchGeometry(obs, mateXZ, ballXZ, _pitch.HalfLength)) ||
                                (obs.Calls.Kind == TeamCallKind.Switch &&
                                 obs.Calls.NamedPlayerId == mate.PlayerId);
            bool aerialForwardRun = _communication is not null &&
                                    _communication.Runs.TryGetAdvertisement(
                                        obs.SelfTeam, mate.PlayerId, obs.Tick, out RunAdvertisement adv) &&
                                    adv.MeetTick > obs.Tick &&
                                    (adv.MeetXZ.X - ballXZ.X) * obs.AttackingDirectionX >= 10f;
            withinRange = aerialSwitch || aerialForwardRun;
        }

        if (!withinRange)
        {
            refusal = RejectionOutOfRange;
            return false;
        }

        // Feasibility, not policy: a ball played into your own goal is not a pass. The line to an outfield
        // target that close to the own goal line would run at the goal if the first touch misses, and
        // neither the planner nor the success model can rule that out. The goalkeeper is exempt: he is the
        // one player standing there on purpose, and he can handle a ball that reaches him.
        if (mate.Role != TacticalRole.Goalkeeper &&
            mateProjX < -_pitch.HalfLength + OwnGoalPassMarginMeters)
        {
            refusal = RejectionOwnGoalMargin;
            return false;
        }

        forwardMeters = (mate.EstimatedPosition.X - obs.SelfPosition.X) * obs.AttackingDirectionX;
        return true;
    }

    /// <summary>Lower bound on the pre-rank of a receiver who has announced a run (A5.3).</summary>
    /// <remarks>
    /// The pre-rank is progression plus standing space, both in roughly [-1, 1]. The bonus is deliberately
    /// smaller than either term: it rescues an announced runner from the <see cref="AiRuntimeConfig.MaxPassTargets"/>
    /// cut, it does not promote him above a genuinely better placed team-mate. With a budget of two and three
    /// eligible receivers it is the difference between the advertisement being read and the runner being
    /// pruned before any trajectory exists, which a regression pins from both sides.
    /// </remarks>
    internal const float AnnouncedRunRankBonus = 0.35f;

    /// <summary>
    /// A7.2: the pre-rank bonus given to the team-mate who asked for a switch. Same job as
    /// <see cref="AnnouncedRunRankBonus"/> — keep the team-mate the call is about inside
    /// <see cref="AiRuntimeConfig.MaxPassTargets"/> so the preference is actually read — and deliberately
    /// the same size, because both are communication that must not be pruned before it is priced.
    /// </summary>
    internal const float SwitchCallRankBonus = 0.35f;

    /// <summary>
    /// ai79 1.4: pre-rank rescue bonus for an open nearby outlet (5–16 m, space &gt;= 0.55) when the carrier is
    /// under heavy pressure, so a close safe flank/overlap release is not pruned by MaxPassTargets in favour
    /// of distant marked forwards.
    /// </summary>
    internal const float EmergencyOutletRankBonus = 0.30f;

    /// <summary>
    /// Fills the bounded pass-target buffer with the most promising eligible receivers. The rank is
    /// deliberately cheap (progression, the room the receiver stands in, and whether he has announced a
    /// run): it exists to bound the expensive trajectory work, not to make the decision.
    /// </summary>
    private void RankPassTargets(
        in FootballerObservation obs,
        Vector2 ballXZ,
        float offsideLineProjX,
        bool humanCalled,
        bool underHeavyPressure)
    {
        _passTargetCount = 0;
        float iq = float.IsFinite(obs.SelfAttributes.TacticalIQ01)
            ? Math.Clamp(obs.SelfAttributes.TacticalIQ01, 0f, 1f)
            : 0.80f;
        int effectiveMaxPassTargets = _ai.EnableIndividualTacticalGating
            ? Math.Clamp(
                (int)MathF.Round(_ai.MaxPassTargets * Math.Clamp(1.0f - 0.85f * MathF.Max(0f, 0.80f - iq), 0.625f, 1.0f)),
                Math.Min(5, _ai.MaxPassTargets),
                _ai.MaxPassTargets)
            : _ai.MaxPassTargets;
        int capacity = Math.Clamp(effectiveMaxPassTargets, 1, _passTargetIds.Length);
        int callerId = humanCalled ? _communication!.HumanCallForPassPlayerId ?? 0 : 0;

        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[index];
            if (!IsPassTargetEligible(obs, mate, ballXZ, offsideLineProjX, humanCalled,
                    out float forwardMeters, out string? refusal, underHeavyPressure))
            {
                if (refusal is not null) Reject(mate.PlayerId, refusal);
                continue;
            }

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float space = EvaluateSpaceFreedom(mateXZ, obs.VisiblePlayers, obs.SelfTeam);
            float rank = Math.Clamp(forwardMeters / 20f, -1f, 1f) + space;

            if (underHeavyPressure && space >= 0.55f && forwardMeters <= 6.0f)
            {
                float distMeters = Vector2.Distance(ballXZ, mateXZ);
                if (distMeters >= 5.0f && distMeters <= 16.0f)
                    rank += EmergencyOutletRankBonus;
            }

            // A5.3: a receiver who has announced a meeting region is not an anonymous target — the ball can
            // be timed to him. A modest bonus keeps him inside the bounded set, so the advertisement is never
            // pruned before it is read. It does not change who *should* get the ball: the pass model and the
            // value scale still decide that, and a crowded or useless announced run is still priced as one.
            bool announcedRun = _communication is not null &&
                                _communication.Runs.TryGetAdvertisement(
                                    obs.SelfTeam, mate.PlayerId, obs.Tick, out _);
            if (announcedRun)
            {
                rank += AnnouncedRunRankBonus;
            }

            // A7.2: a team-mate who asked for the switch is not an anonymous target either. Like the run
            // advertisement's bonus this only rescues him from the bounded pre-rank; the pass model and the
            // value scale still decide whether the ball should go there.
            if (obs.Calls.Kind == TeamCallKind.Switch && obs.Calls.NamedPlayerId == mate.PlayerId)
                rank += SwitchCallRankBonus;

            // A8.3: the far-side target of a switch the carrier recognizes must survive the pre-rank too. The
            // cheap geometry half of the recognition is used here because a trajectory (and its completion
            // probability) does not exist until this budget has chosen who gets planned — the same split the
            // run advertisement and A8.1's continuation target use.
            if (CanRecognizeSwitch(obs) &&
                SwitchRecognition.IsSwitchGeometry(obs, mateXZ, ballXZ, _pitch.HalfLength))
                rank += SwitchRecognitionRankBonus * SwitchRecognitionScale(obs);

            // A8.1: the first receiver's continuation target must survive the pre-rank too, or the contract
            // would be abandoned before its promised ball was ever priced.
            if (_ai.EnableCombinations && obs.Combination.IsReceiver &&
                obs.Combination.ContinuationTargetId == mate.PlayerId)
            {
                rank += CombinationRankBonus;
            }

            // The human's request is planned whatever its rank: a caller is never silently dropped.
            if (mate.PlayerId == callerId) rank = float.MaxValue;

            InsertPassTarget(mate.PlayerId, rank, capacity);
        }
    }

    /// <summary>
    /// Stable bounded insertion into the descending pre-rank buffer. Ties keep the perception order, so
    /// the survivor set never depends on a sort implementation.
    /// </summary>
    private void InsertPassTarget(int playerId, float rank, int capacity)
    {
        int position = _passTargetCount;
        while (position > 0 && _passTargetRank[position - 1] < rank)
        {
            if (position < capacity)
            {
                _passTargetIds[position] = _passTargetIds[position - 1];
                _passTargetRank[position] = _passTargetRank[position - 1];
            }

            position--;
        }

        if (position >= capacity) return;
        _passTargetIds[position] = playerId;
        _passTargetRank[position] = rank;
        if (_passTargetCount < capacity) _passTargetCount++;
    }

    /// <summary>
    /// Plans one ground pass variant, estimates it with the success model and scores it. Returns false
    /// when the pass was rejected; <paramref name="laneBlocked"/> reports whether a defender physically
    /// blocked the line (which is what offers the raised alternative).
    /// </summary>
    private bool TryAddGroundPass(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        in PassOption option,
        Vector2 ballXZ,
        Vector2 selfXZ,
        float forwardMeters,
        float minCompletion01,
        out bool laneBlocked) =>
        TryAddGroundPass(
            obs, mate, option, ballXZ, selfXZ, forwardMeters, minCompletion01,
            out laneBlocked, out _, out _);

    private bool TryAddGroundPass(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        in PassOption option,
        Vector2 ballXZ,
        Vector2 selfXZ,
        float forwardMeters,
        float minCompletion01,
        out bool laneBlocked,
        out float laneClearance01,
        out bool lowCompletion)
    {
        laneBlocked = false;
        laneClearance01 = 0f;
        lowCompletion = false;

        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        Vector2 mateVelocityXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);

        // Audit F01: one shared planner decides both the receiving point and the power. It aims from the
        // ball (not the player's centre) and leads the receiver by the modelled flight time — the old
        // code advanced the receiver by at most 0.35 s while the ball was in flight for well over a
        // second (measured 8.07 m miss on a 20 m pass).
        //
        // A5.3: when the receiver has advertised a meeting region there is nothing to lead. The target is
        // that region and the power is whatever gets the ball there when he does; a region no power can
        // reach in time is not offered at all rather than played as a different ball.
        //
        // AIB-11 (audit 2026-11-23, finding 6) / 2026-11-24 owner-review correction: a promised pass states its
        // minimum arrival <b>pace</b>, which is the planner's own (previously dead) timed-plan parameter. It is
        // a floor the timing solve can work with — a firm ball whose flight still lands near the meet — where
        // the crisp *range* floor struck the ball so early that the promise mistiming zeroed the completion.
        PassPlan plan = option.Promise.IsPresent
            ? _passPlanner.PlanGroundPassToRegion(
                ballXZ,
                option.Promise.TargetXZ,
                option.Promise.ArrivalSeconds,
                option.MinPower01,
                option.MinArrivalSpeedMetersPerSecond)
            : _passPlanner.PlanGroundPass(
                ballXZ,
                mate.PlayerId,
                mateXZ,
                mateVelocityXZ,
                MaxReceivableSpeed,
                option.LeadMeters,
                option.LeadDirection,
                option.MaxLeadMeters,
                option.MinPower01,
                // A human receiver may turn or stop at any moment, so his ball is aimed no further ahead
                // than the bound; an AI receiver is solved honestly and refused beyond it (A4.11).
                freezeReceiverAtLeadBound: option.HumanCaller,
                // AIB-02c: an uncommitted receiver is hedged instead — the planner freezes him at
                // PassPlanner.UncommittedLeadMaxMeters rather than pretending he will run the whole flight.
                receiverCommittedToRun: option.ReceiverCommittedToRun);

        Vector2 targetXZ;
        Vector2 aimDirection;
        float power01;

        if (plan.Feasible)
        {
            targetXZ = plan.TargetXZ;
            aimDirection = plan.AimDirectionXZ;
            power01 = plan.Power01;
        }
        else if (option.HumanCaller)
        {
            // The caller asked for the ball. Never silently drop the request and pass to somebody else:
            // fall back to a short, old-style lead so the ball still arrives near the caller. The plan is
            // rebuilt on the fallback flight so the success estimate still runs on real numbers.
            Vector2 fallbackLead = mateVelocityXZ * 0.35f;
            if (fallbackLead.Length() > 2.5f)
                fallbackLead = SimMath.SafeNormalize(fallbackLead, Vector2.Zero) * 2.5f;

            targetXZ = mateXZ + fallbackLead;
            aimDirection = SimMath.SafeNormalize(targetXZ - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
            power01 = Math.Clamp(0.25f + Vector2.Distance(ballXZ, targetXZ) / 55f, 0.25f, 0.70f);
            plan = new PassPlan(
                Feasible: true,
                AimDirectionXZ: aimDirection,
                TargetXZ: targetXZ,
                Power01: power01,
                FlightTimeSeconds: Vector2.Distance(ballXZ, targetXZ) / PassPlanner.GroundPassLaunchSpeed(power01),
                DistanceMeters: Vector2.Distance(ballXZ, targetXZ));
        }
        else
        {
            return false;
        }

        // Lane clearance must be judged against the point the pass is actually aimed at, and (ai62) a
        // remembered defender must be charged the positional doubt the sighting carries — the same
        // `chargeUncertainty` that `ShallowActionSearch` and `TryAddGroundPass` pass `true` for
        // (lofted/cross/driven still pass `false`; ai91 Phase 1.6 adds recycle/cutback). Pre-fix this
        // call used the unladen metric, so a stale presser 2.37 m off the lane with 1.49 m of doubt
        // scored the corridor 1.000 and the delivery was priced as open (the 2026-11-24 live Pass 3).
        float laneOpenness = EvaluateLaneClearance(
            ballXZ, targetXZ, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: true);
        PassSuccessTerms terms = _passSuccess.Estimate(obs, mate, plan, laneOpenness, option.Promise);
        laneBlocked = terms.LaneBlocked;
        laneClearance01 = terms.LaneClearance01;

        // Hard rejection for a clearly blocked ground pass survives (A4.2), and a pass the model prices
        // as hopeless is not offered at all. A caller's request is never dropped by either rule.
        if (terms.LaneBlocked && !option.HumanCaller)
        {
            Reject(mate.PlayerId, RejectionLaneBlocked);
            return false;
        }

        // AIB-11 (audit 2026-11-23, finding 6) / 2026-11-24 owner-review correction: ONE roll-out criterion
        // for every promised ground pass, in one place. A promised ball is struck to be near its meet, but a
        // time solve that has to be early (or a paced floor that cannot be that slow) still leaves it rolling:
        // the advertised-run defect the review measured was a ball 6–7 m past MeetXZ at the meet tick with no
        // check at all. The criterion is the same measured roll-out the space probe uses
        // (<see cref="RolledPastPromiseMeters"/>), against the same shared <see cref="PromiseCatchRadiusMeters"/>.
        // It runs after the plan exists and before the completion floor so the reason names the physical fact
        // rather than being hidden behind the probability gate.
        if (!option.HumanCaller)
        {
            float rolledPastMeters = option.Promise.IsPresent
                ? RolledPastPromiseMeters(plan, ballXZ, option.Promise)
                : terms.ReceiverArrivalSeconds > plan.FlightTimeSeconds
                    ? _passPlanner.BallDistanceAtTime(plan.Power01, terms.ReceiverArrivalSeconds) - plan.DistanceMeters
                    : 0f;
            if (rolledPastMeters > EffectivePromiseCatchRadiusMeters(plan.DistanceMeters))
            {
                Reject(mate.PlayerId, RejectionRolledPastPromise);
                return false;
            }

            // ai80: ToRun promised passes apply the same alignment-aware catch radius, touchline roll-out
            // check, and deeper-defender overrun guard that keep ToSpace passes above 95% completion.
            if (option.Promise.IsPresent && string.Equals(option.Tag, RunPassTag, StringComparison.Ordinal))
            {
                float checkArrival = option.Promise.ContestMomentSeconds + SpaceReceiverReactionSeconds;
                float ballDistAtCheck = _passPlanner.BallDistanceAtTime(plan.Power01, checkArrival);
                Vector2 ballAtCheck = ballXZ + plan.AimDirectionXZ * ballDistAtCheck;
                if (MathF.Abs(ballAtCheck.X) > _pitch.HalfLength ||
                    MathF.Abs(ballAtCheck.Y) > _pitch.HalfWidth)
                {
                    Reject(mate.PlayerId, RejectionSpaceRollsOut);
                    return false;
                }

                float rollAtCheck = ballDistAtCheck - plan.DistanceMeters;
                Vector2 runDir = SimMath.SafeNormalize(option.Promise.TargetXZ - mateXZ, plan.AimDirectionXZ);
                float align01 = Math.Clamp(Vector2.Dot(plan.AimDirectionXZ, runDir), 0f, 1f);
                float alignedRadius = EffectivePromiseCatchRadiusMeters(plan.DistanceMeters);
                float perpRadius = MathF.Min(alignedRadius, PassSuccessModel.LaneStepInReachMeters + 0.80f);
                float runCatchRadius = perpRadius + (alignedRadius - perpRadius) * align01;
                if (rolledPastMeters > runCatchRadius)
                {
                    Reject(mate.PlayerId, RejectionRolledPastPromise);
                    return false;
                }

                if (rollAtCheck > 0.8f)
                {
                    // If the ball is already past MeetXZ at receiver arrival and exits the pitch within
                    // the next 0.25 s, the chasing runner cannot overtake it before the line.
                    float exitDist = _passPlanner.BallDistanceAtTime(plan.Power01, checkArrival + 0.25f);
                    Vector2 ballSoon = ballXZ + plan.AimDirectionXZ * exitDist;
                    if (MathF.Abs(ballSoon.X) > _pitch.HalfLength ||
                        MathF.Abs(ballSoon.Y) > _pitch.HalfWidth)
                    {
                        Reject(mate.PlayerId, RejectionSpaceRollsOut);
                        return false;
                    }

                    float oppHorizon = checkArrival + SpaceRaceMarginSeconds;
                    for (int idx = 0; idx < obs.VisiblePlayers.Count; idx++)
                    {
                        PerceivedEntity opp = obs.VisiblePlayers[idx];
                        if (opp.Team == obs.SelfTeam) continue;
                        ReachEstimate oppReach = TimeToReachModel.ToPoint(
                            ReachKinematics.FromEntity(opp), ballAtCheck, oppHorizon);
                        if (oppReach.Reachable &&
                            oppReach.Seconds + PassSuccessModel.OpponentReactionSeconds < checkArrival + 0.15f)
                        {
                            Reject(mate.PlayerId, RejectionRolledPastPromise);
                            return false;
                        }
                    }
                }
            }
        }

        // AIB-02e / ai94: promised runs keep MinViableDeliveryCompletion01 (0.30); unpromised ground passes
        // through a genuinely clean corridor use the tighter MinViableCleanCorridorCompletion01 (0.40) floor
        // (or minCompletion01 when already lower under heavy pressure) instead of dropping all the way to 0.30.
        bool cleanCorridor = terms.LaneClearance01 >= LaneCongestionRatio01;
        float completionFloor = option.Promise.IsPresent
            ? MinViableDeliveryCompletion01
            : cleanCorridor
                ? MathF.Min(minCompletion01, MinViableCleanCorridorCompletion01)
                : minCompletion01;
        if (!option.HumanCaller && terms.CompletionProbability01 < completionFloor)
        {
            lowCompletion = true;
            Reject(mate.PlayerId, RejectionLowCompletion);
            return false;
        }

        // AUD-P2 / Fix 1.2 (2026-11-23): the progression a pass is scored on is the aim point relative to the
        // carrier when it is played into a run, and the receiver's own ground for a ball to feet. The plan
        // exists now, so the aim point is known; a feet pass is aimed at the receiver by construction (its
        // lead is bounded at 2.5 m), so the feet-based `forwardMeters` is still its honest progression.
        // Both variants used to read the receiver's feet, which is why a through ball 12 m beyond the runner
        // got zero extra progress or directness preference over the ball to his feet.
        float progressMeters = option.ProgressFromTarget
            ? (targetXZ.X - obs.SelfPosition.X) * obs.AttackingDirectionX
            : forwardMeters;
        float score = ScorePass(obs, mate, terms, progressMeters, targetXZ, option, out ValueTerms valueTerms);

        var passCommand = new FootballerCommand(
            aimDirection, aimDirection, false, false, false, false, false, Vector3.Zero,
            option.PassType, new Vector3(aimDirection.X, 0f, aimDirection.Y), power01, 0f)
        {
            IntendedReceiverId = mate.PlayerId
        };

        _lastCandidates.Add(new UtilityCandidate($"Pass({option.PassType})To#{mate.PlayerId}", score, passCommand)
        {
            Key = new CandidateKey(CandidateKind.Pass, mate.PlayerId, option.Tag),
            Terms = valueTerms,
            // Diagnostic only: publishes the exact point the planner aimed at, so the decision trace and
            // the rendered debug overlay can show the intended target without re-deriving it from power.
            TargetXZ = new Vector3(targetXZ.X, 0f, targetXZ.Y)
        });
        return true;
    }

    /// <summary>
    /// The documented pass score (A4.2 value convention, A4.3 gain, A4.4 scale):
    /// <c>pComplete × receptionValue − (1 − pComplete) × lossCost + preference</c>.
    ///
    /// Completion probability is applied exactly once, and the loss term is the single owner of transition
    /// risk (it rises in the passer's own third). The reception value only adds value. The remaining terms
    /// are preferences (risk tolerance, directness) — the audit requires them to be visible, and they are
    /// additive around the neutral baselines so a default player is unaffected.
    ///
    /// <paramref name="progressMeters"/> is the pass's progression source (AUD-P2 / Fix 1.2): the aim point
    /// relative to the carrier for a ball played into a run, the receiver's own ground for a ball to feet.
    /// It drives the forward preference and the man-on bounce scope; the reception value is evaluated at
    /// <paramref name="targetXZ"/> in both cases, so a through ball's arrival is still priced where it lands.
    /// </summary>
    private float ScorePass(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        in PassSuccessTerms terms,
        float progressMeters,
        Vector2 targetXZ,
        in PassOption option,
        out ValueTerms valueTerms)
    {
        int receiverId = mate.PlayerId;

        // The one pressure estimate the pass model produced is what the reception is valued under.
        ReceptionValueTerms reception = _receptionValue.Evaluate(
            obs, receiverId, targetXZ, terms.DefenderPressure01);

        float loss = ActionValueScale.LossCost(obs.PerceivedBallPosition.X * obs.AttackingDirectionX);

        float preference = PassPreference(obs, progressMeters, terms.LaneClearance01);

        // A7.2: a call moves the preference of the action it is about, exactly once.
        // - "man on"  → the bounce / first-time return is the ball out of the pressure;
        // - "switch"  → the pass to the team-mate who asked for it is worth more than the others.
        // AIB-06a: the bounce bonus is scoped to the short return the call is about. A 15+ m backward ball
        // is not a bounce out of pressure, it is the long backward launch report §6.4 found collecting the
        // bonus most reliably because it also has the highest completion probability.
        if (obs.Calls.Kind == TeamCallKind.ManOn)
        {
            if (CarrierUnderDoublePress && option.ProgressFromTarget && progressMeters > 0f)
                preference += ActionValueScale.CallEscapePassBonus;
            else if (!IsLongNonBouncePass(obs, progressMeters, targetXZ) &&
                     !(progressMeters < 0f && IsInOpponentPenaltyArea(obs) && HasViableShotCandidate(0f)))
                preference += ActionValueScale.CallBouncePassBonus;
        }
        if (obs.Calls.Kind == TeamCallKind.Switch && obs.Calls.NamedPlayerId == receiverId)
            preference += ActionValueScale.CallSwitchPassBonus;

        // ai89 / ai91 Phase 1.2: inside the opponent penalty area with a viable shot, penalize any
        // backward ToFeet layoff (< 0 m) consistently with AddRecyclePass and AddCutbackCandidate.
        // Outside that case, apply BackwardTerritoryCost to ordinary backward ToFeet passes (< -2 m)
        // when a viable forward pass or open forward carry exists; genuinely trapped carriers pay zero.
        if (!option.ProgressFromTarget && progressMeters < 0f)
        {
            if (IsInOpponentPenaltyArea(obs) && HasViableShotCandidate(InBoxViableShotMinUtility))
            {
                preference -= ActionValueScale.BackwardTerritoryCost * 2.0f;
            }
            else if (progressMeters < -2.0f)
            {
                Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
                float myAttackProjX = obs.SelfPosition.X * obs.AttackingDirectionX;
                if (HasForwardPassOption(obs, myAttackProjX) || HasOpenForwardCarryCorridor(obs, selfXZ))
                    preference -= ActionValueScale.BackwardTerritoryCost;
            }
        }

        // A8.3: a switch / overload-to-isolate opportunity the carrier recognizes in his own picture earns one
        // bounded preference. It is a <i>choice among passes that already exist</i>: no candidate, sight, reach,
        // transmission range or contact rule is added, the ball is still planned by PassPlanner and priced by
        // the pass model above (whose completion probability is the recognition's feasibility input), and
        // execution still decides the contact. This is deliberately separate from A7.2's switch call: the call
        // is a team-mate's report that he is free, the recognition is the carrier's own reading of the far side,
        // and the two bounded nudges together still cannot outbid a clearly better action on the scale.
        if (CanRecognizeSwitch(obs))
        {
            SwitchOpportunity opportunity = SwitchRecognition.Evaluate(
                obs, mate, targetXZ, terms.CompletionProbability01, _pitch.HalfLength);
            if (opportunity.IsRecognized)
            {
                float scaledPreference = opportunity.Preference * SwitchRecognitionScale(obs);
                preference += scaledPreference;
                _switchPreferencesApplied++;
                if (!_lastSwitchOpportunity.IsRecognized ||
                    scaledPreference > _lastSwitchOpportunity.Preference)
                {
                    _lastSwitchOpportunity = opportunity with { Preference = scaledPreference };
                }
            }
        }

        // AIB-04a: the line-breaking half-space ball is the switch's symmetric counterpart. A8.3 gives a
        // recognised wide switch a pre-rank rescue and up to SwitchRecognition.MaxPreference; a central
        // penetrative pass between the lines had no equivalent nudge at all, which is one of the four
        // cumulative biases that funnelled every attack down the wing. The same kind of statement about a
        // pass that already exists: no candidate, no reach, priced by the same pass model, and bounded to the
        // same order as the switch preference so neither geometry is structurally favoured.
        Vector2 passBallXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float lineBreakPref = LineBreakPreference(
            passBallXZ,
            targetXZ,
            obs.AttackingDirectionX,
            obs.VisiblePlayers,
            obs.SelfTeam,
            terms.LaneClearance01,
            terms.CompletionProbability01);

        // ai81 (Batch 4.4): bounded penetration preference for space/run balls that get behind the
        // defensive line or break a wide channel defender (max with lineBreakPref so the two never double-stack).
        float spacePenPref = option.ProgressFromTarget
            ? SpacePenetrationPreference(
                obs,
                passBallXZ,
                targetXZ,
                _currentOffsideLineProjX,
                terms.LaneClearance01,
                terms.CompletionProbability01)
            : 0f;
        preference += MathF.Max(lineBreakPref, spacePenPref);

        // A8.1: the two combination preferences, each applied exactly once. The initiation bonus is the
        // carrier's own offer on this candidate (zero when no contract was proposed); the continuation bonus
        // is the receiver honouring a live contract that names this receiver as the next ball, scaled by how
        // much of the promise is still believable. Neither can force a pass: both are preferences on the
        // action-value scale, and a blocked or unreachable return is still rejected before it is scored.
        preference += option.CombinationPreference;
        if (_ai.EnableCombinations && obs.Combination.IsReceiver &&
            obs.Combination.ContinuationTargetId == receiverId &&
            string.Equals(option.Tag, RunPassTag, StringComparison.Ordinal))
        {
            float contBonus = CombinationContinuationBonus * obs.Combination.Promise01(obs.Tick) * CombinationSkillScale(obs);
            if (obs.Combination.DynamicReturnLead)
                contBonus += 0.35f;
            preference += contBonus;
        }

        // ai94: scale positive tactical bonuses by completion probability so stacked progress, line-break,
        // switch, and combination bonuses cannot carry a low-percentage (<50%) pass over a safe recycle.
        // Negative penalties (backward territory, crowded lane) stay unscaled; human call bonus is added after.
        if (preference > 0f)
            preference *= terms.CompletionProbability01;
        if (option.HumanCaller)
            preference += HumanCallPassBonus;

        valueTerms = new ValueTerms(
            terms.CompletionProbability01, reception.Value, loss, preference);
        return valueTerms.Value;
    }

    /// <summary>
    /// AIB-06a / ai93: true when a pass is too long to be a short first-time bounce out of pressure — either a
    /// long backward launch or a long (&gt; <see cref="ActionValueScale.CallBouncePassMaxMeters"/>) lateral/wide
    /// pass with little forward gain (&lt; 6 m).
    /// </summary>
    private static bool IsLongNonBouncePass(
        in FootballerObservation obs,
        float forwardMeters,
        Vector2 targetXZ)
    {
        if (forwardMeters >= 6f) return false;
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        return Vector2.Distance(ballXZ, targetXZ) > ActionValueScale.CallBouncePassMaxMeters;
    }

    /// <summary>
    /// The preference half of every pass score (A4.4/A5.5b): progress, the risk-tolerance-scaled lane cost and
    /// directness.
    ///
    /// It is one method because <b>every</b> pass has to pay it. A5.5 built the cross, the driven ball and the
    /// raised alternative with <c>preference = 0</c> while the ground passes next to them collected up to
    /// <see cref="ActionValueScale.ProgressBonus"/> (0.35) of forward-progress preference — so a delivery was
    /// compared against a carry and a ground pass with a handicap nobody had stated, larger than the margin
    /// the deliveries were losing by. A delivery into the box is a forward pass; it earns the same preference.
    ///
    /// Public because the scoring rule is quoted by the regression suite and the probe, not because the
    /// decision path needs it from outside: it is a pure function of the carrier's own observation.
    /// </summary>
    public static float PassPreference(
        in FootballerObservation obs,
        float forwardMeters,
        float laneClearance01)
    {
        PlayerTendencies tendencies = obs.SelfTendencies;
        TeamTacticalProfile profile = obs.TeamProfile;

        float forwardRatio = Math.Clamp(forwardMeters / 20f, -1f, 1f);
        float preference = ActionValueScale.ProgressBonus * forwardRatio;

        // AIB-02b: a crowded lane is a cost for every passer; risk tolerance only scales the share of that
        // cost the player feels. The old formula was a bonus multiplier —
        // (tendency − baseline) x 0.40 + (profile − 0.50) x 0.30, times laneRisk — so every risk-taker
        // (tendency above 0.55 or profile above 0.50) was PAID for a crowded lane and the scorer actively
        // preferred traffic. Risk tolerance may lower a penalty or a threshold; it may never reward a
        // covered target over an open one. The ordering of an open lane above a crowded one is therefore
        // invariant to the profile, which the regression pins.
        float laneRisk = 1f - laneClearance01;
        if (laneRisk > 0f)
        {
            float riskAppetite =
                (tendencies.RiskTolerance01 - PlayerTendencyBaselines.RiskTolerance) * 0.40f +
                (profile.RiskTolerance01 - 0.50f) * 0.30f;
            float penaltyShare = Math.Clamp(
                1f - riskAppetite / LaneRiskPenaltySpan,
                LaneRiskPenaltyShareMin,
                LaneRiskPenaltyShareMax);
            preference -= LaneRiskPreferencePenalty01 * laneRisk * penaltyShare;
        }

        // Direct pass preference: how much a forward pass is worth to this player.
        preference += (tendencies.DirectPassPreference01 - PlayerTendencyBaselines.DirectPassPreference) * 0.30f * forwardRatio;

        // A9.1: team directness. The profile's Directness01 used to reach only the counter-attack transition
        // gate (A3.2) and the restart menu, so a "direct" side did not actually value a forward ball more
        // than a possession side did. It now pays the same forward-progress preference a player's own
        // direct-pass tendency pays, symmetric around the neutral 0.50: a balanced profile adds exactly
        // nothing, a possession side discounts the forward ball, a direct side premiums it.
        preference += (profile.Directness01 - 0.50f) * 0.30f * forwardRatio;
        return preference;
    }

    /// <summary>
    /// AIB-04a: the bounded preference a central, line-breaking pass earns — the symmetric counterpart of
    /// <see cref="SwitchRecognition"/>'s wide-switch nudge (A8.3).
    ///
    /// <b>Why it exists.</b> The report's fourth cluster: a switch carries a pre-rank rescue
    /// (<see cref="SwitchRecognitionRankBonus"/>) plus up to <see cref="SwitchRecognition.MaxPreference"/>,
    /// and there was no equivalent for the ball played into the half-space or between the opponent's
    /// midfield and defensive lines — so the one geometry with a stated bonus was the one that goes wide,
    /// and the attack went wide. This is a preference on a pass that already exists, not a capability: the
    /// ball is planned, priced and executed exactly as before.
    ///
    /// <b>What "line-breaking" means from the carrier's own picture.</b> The aim point must be central
    /// (inside <see cref="LineBreakHalfSpaceMeters"/>), forward of the ball, advanced
    /// (<see cref="LineBreakMinTargetProjMeters"/>), and past at least one visible opponent standing in its
    /// channel — the deepest such opponent is the line the ball would break, and the preference scales with
    /// how far past it the ball goes. Everything is read from <paramref name="visiblePlayers"/>; nothing
    /// here reads the match. No opponent in the channel means "cannot say" → no preference.
    ///
    /// <b>Why the lane and completion gates.</b> A penetrative pass through traffic is exactly the ball the
    /// rest of AIB-02 makes less attractive; the nudge is only for a line-breaking ball that is actually on,
    /// so it requires a genuinely open lane (<see cref="LineBreakMinLaneClearance01"/>) and a completion
    /// probability above the ordinary offer floor.
    /// </summary>
    /// <param name="ballXZ">Where the ball is played from (the perceived ball position).</param>
    /// <param name="targetXZ">Aim point the planner chose (the lead, not necessarily the receiver's feet).</param>
    /// <param name="attackingDirectionX">+1 when this team attacks toward +X, -1 otherwise.</param>
    /// <param name="visiblePlayers">The carrier's picture; only the opponents in it are read.</param>
    /// <param name="selfTeam">This team, so team-mates in the same picture are skipped.</param>
    /// <param name="laneClearance01">The pass model's lane clearance for this ball (0..1).</param>
    /// <param name="completionProbability01">The pass model's own completion estimate for this ball.</param>
    /// <returns>A preference in <c>[0, LineBreakPreferenceMax]</c>.</returns>
    public static float LineBreakPreference(
        Vector2 ballXZ,
        Vector2 targetXZ,
        float attackingDirectionX,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam,
        float laneClearance01,
        float completionProbability01)
    {
        if (visiblePlayers is null) return 0f;
        if (!float.IsFinite(laneClearance01) || laneClearance01 < LineBreakMinLaneClearance01) return 0f;
        if (!float.IsFinite(completionProbability01) || completionProbability01 < MinViableCompletion01) return 0f;

        // Central/half-space only. A ball further wide than this is the switch's job (A8.3), which already
        // carries its own bounded preference; the two geometries are worth the same at most.
        if (MathF.Abs(targetXZ.Y) > LineBreakHalfSpaceMeters) return 0f;

        float targetProj = targetXZ.X * attackingDirectionX;
        if (targetProj < LineBreakMinTargetProjMeters) return 0f;

        float ballProj = ballXZ.X * attackingDirectionX;
        // A square ball breaks no line; require the ball to gain ground, not merely to be advanced.
        if (targetProj <= ballProj + 2f) return 0f;

        // The deepest visible opponent standing in the aim point's channel that the ball would go past. No
        // picture of a line means no claim to have broken one.
        float deepestBeatenProj = float.NegativeInfinity;
        for (int index = 0; index < visiblePlayers.Count; index++)
        {
            PerceivedEntity opponent = visiblePlayers[index];
            if (opponent.Team == selfTeam) continue;
            if (opponent.Role == TacticalRole.Goalkeeper) continue;
            if (MathF.Abs(opponent.EstimatedPosition.Z - targetXZ.Y) > LineBreakChannelMeters) continue;

            float opponentProj = opponent.EstimatedPosition.X * attackingDirectionX;
            if (opponentProj <= ballProj) continue;
            if (opponentProj >= targetProj) continue;
            if (opponentProj > deepestBeatenProj) deepestBeatenProj = opponentProj;
        }

        if (!float.IsFinite(deepestBeatenProj)) return 0f;

        float penetrationShare = Math.Clamp(
            (targetProj - deepestBeatenProj) / LineBreakFullPenetrationMeters, 0f, 1f);
        float centralShare = 1f - MathF.Abs(targetXZ.Y) / LineBreakHalfSpaceMeters;
        return LineBreakPreferenceMax * centralShare * penetrationShare;
    }

    /// <summary>
    /// The raised alternative for a blocked ground route (A4.2/A5.5). Its flight, landing and completion
    /// come from <see cref="PassSuccessModel.EstimateRaised"/> — the real airborne trajectory — so a ball
    /// the execution layer cannot actually drop near the target is not offered at all.
    ///
    /// <paramref name="targetXZ"/> is the meeting point the ball is aimed at: the receiver's announced
    /// region when the team has heard one (A5.3/A5.5 "cross targets are future meet points"), his current
    /// position otherwise.
    /// </summary>
    /// <summary>
    /// ai81/ai88: bounded penetration preference for space/run deliveries that place the ball behind the
    /// believed defensive line, past a wide-channel defender, or into open half-space/central grass past an
    /// outfield defender in its channel. Strictly zero when no defender is beaten.
    /// </summary>
    public static float SpacePenetrationPreference(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector2 targetXZ,
        float offsideLineProjX,
        float laneClearance01,
        float completionProbability01)
    {
        if (obs.VisiblePlayers is null) return 0f;
        if (!float.IsFinite(laneClearance01) || laneClearance01 < 0.55f) return 0f;
        if (!float.IsFinite(completionProbability01) || completionProbability01 < 0.48f) return 0f;

        float ballProj = ballXZ.X * obs.AttackingDirectionX;
        float targetProj = targetXZ.X * obs.AttackingDirectionX;
        float forwardGain = targetProj - ballProj;
        if (forwardGain < 6.0f) return 0f;

        bool behindLine = float.IsFinite(offsideLineProjX) && targetProj > offsideLineProjX - 2.0f;
        bool wideChannel = MathF.Abs(targetXZ.Y) > LineBreakHalfSpaceMeters;
        bool openGrass = EvaluateSpaceFreedom(targetXZ, obs.VisiblePlayers, obs.SelfTeam) >= 0.52f;
        if (!behindLine && !wideChannel && !openGrass) return 0f;

        float deepestBeatenProj = float.NegativeInfinity;
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity opp = obs.VisiblePlayers[i];
            if (opp.Team == obs.SelfTeam || opp.Role == TacticalRole.Goalkeeper) continue;

            float oppProj = opp.EstimatedPosition.X * obs.AttackingDirectionX;
            if (oppProj <= ballProj || oppProj >= targetProj) continue;

            if (!behindLine && MathF.Abs(opp.EstimatedPosition.Z - targetXZ.Y) > LineBreakChannelMeters)
                continue;

            if (oppProj > deepestBeatenProj) deepestBeatenProj = oppProj;
        }

        if (!float.IsFinite(deepestBeatenProj)) return 0f;

        float penetrationShare = Math.Clamp(
            (targetProj - deepestBeatenProj) / LineBreakFullPenetrationMeters, 0f, 1f);
        float geometryWeight = behindLine ? 1.0f : (wideChannel ? 0.85f : 0.78f);
        return SpacePenetrationPreferenceMax * geometryWeight * penetrationShare;
    }

    /// <summary>
    /// ai81 (Batch 2.1): applies shared switch-call and switch-recognition preferences to aerial and
    /// driven candidates so they compete on parity with ground switches.
    /// </summary>
    private bool CanUseShallowSearch(in FootballerObservation obs) =>
        _ai.EnableShallowSearch &&
        (!_ai.EnableIndividualTacticalGating || obs.SelfAttributes.TacticalIQ01 >= _ai.ShallowSearchMinTacticalIQ01);

    private bool CanInitiateCombination(in FootballerObservation obs)
    {
        if (!_ai.EnableIndividualTacticalGating) return true;
        float iq = float.IsFinite(obs.SelfAttributes.TacticalIQ01)
            ? Math.Clamp(obs.SelfAttributes.TacticalIQ01, 0f, 1f)
            : 0.80f;
        float cohesion = obs.TeamProfile is not null && float.IsFinite(obs.TeamProfile.TacticalCohesion01)
            ? Math.Clamp(obs.TeamProfile.TacticalCohesion01, 0f, 1f)
            : 0.85f;
        // High-IQ hidden gems (>= 0.72) can spark combinations even at low-cohesion clubs; otherwise any
        // squad with adequate tactical cohesion (>= 0.45) scales smoothly via CombinationSkillScale so
        // ordinary players can still combine instead of hitting a hard IQ cutoff.
        return iq >= 0.72f || cohesion >= 0.45f;
    }

    private float CombinationSkillScale(in FootballerObservation obs)
    {
        if (!_ai.EnableIndividualTacticalGating) return 1f;
        float iq = float.IsFinite(obs.SelfAttributes.TacticalIQ01)
            ? Math.Clamp(obs.SelfAttributes.TacticalIQ01, 0f, 1f)
            : 0.80f;
        float cohesion = obs.TeamProfile is not null && float.IsFinite(obs.TeamProfile.TacticalCohesion01)
            ? Math.Clamp(obs.TeamProfile.TacticalCohesion01, 0f, 1f)
            : 0.85f;
        if (iq >= 0.78f && cohesion >= 0.80f) return 1f;
        float iqKnee = Math.Clamp(_ai.CombinationMinTacticalIQ01, 0.35f, 0.76f);
        float iqShare = iq >= iqKnee
            ? 0.40f + 0.60f * Math.Clamp((iq - iqKnee) / MathF.Max(0.01f, 0.78f - iqKnee), 0f, 1f)
            : 0.40f * Math.Clamp((iq - 0.35f) / MathF.Max(0.01f, iqKnee - 0.35f), 0f, 1f);
        float cohesionShare = Math.Clamp((cohesion - 0.25f) / (0.80f - 0.25f), 0f, 1f);
        return Math.Clamp(0.30f + 0.70f * (0.60f * iqShare + 0.40f * cohesionShare), 0.30f, 1f);
    }

    private bool CanRecognizeSwitch(in FootballerObservation obs) => _ai.EnableSwitchRecognition;

    private float SwitchRecognitionScale(in FootballerObservation obs)
    {
        if (!_ai.EnableIndividualTacticalGating) return 1f;
        float iq = float.IsFinite(obs.SelfAttributes.TacticalIQ01)
            ? Math.Clamp(obs.SelfAttributes.TacticalIQ01, 0f, 1f)
            : PlayerCognitiveState.TacticalIQReference01;
        if (iq >= PlayerCognitiveState.TacticalIQReference01) return 1f;
        float kneeIQ = Math.Clamp(_ai.SwitchRecognitionMinTacticalIQ01, 0.35f, PlayerCognitiveState.TacticalIQReference01 - 0.02f);
        if (iq >= kneeIQ)
        {
            float upperSpan = MathF.Max(0.01f, PlayerCognitiveState.TacticalIQReference01 - kneeIQ);
            return Math.Clamp(0.55f + 0.45f * ((iq - kneeIQ) / upperSpan), 0.55f, 1f);
        }

        // Phase 2.1: replace hard 0f cutoff with a smooth lower ramp so ordinary squads still switch play
        // to an empty far flank instead of looping on the touchline, while keeping IQ differentiation.
        float lowerSpan = MathF.Max(0.01f, kneeIQ - 0.30f);
        float lowerShare = Math.Clamp((iq - 0.30f) / lowerSpan, 0f, 1f);
        return Math.Clamp(0.22f + 0.33f * lowerShare, 0.22f, 0.55f);
    }

    private float ApplySwitchPreferences(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 arrivalXZ,
        float completionProbability01)
    {
        float bonus = 0f;
        if (obs.Calls.Kind == TeamCallKind.Switch && obs.Calls.NamedPlayerId == mate.PlayerId)
            bonus += ActionValueScale.CallSwitchPassBonus;

        if (CanRecognizeSwitch(obs))
        {
            SwitchOpportunity opportunity = SwitchRecognition.Evaluate(
                obs, mate, arrivalXZ, completionProbability01, _pitch.HalfLength);
            if (opportunity.IsRecognized)
            {
                float scaledPreference = opportunity.Preference * SwitchRecognitionScale(obs);
                bonus += scaledPreference;
                _switchPreferencesApplied++;
                if (!_lastSwitchOpportunity.IsRecognized ||
                    scaledPreference > _lastSwitchOpportunity.Preference)
                {
                    _lastSwitchOpportunity = opportunity with { Preference = scaledPreference };
                }
            }
        }

        return bonus;
    }

    private bool AddLoftedPass(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        Vector2 targetXZ,
        bool humanCaller = false)
    {
        float distance = Vector2.Distance(ballXZ, targetXZ);
        if (distance > MaxAerialPassDistanceMeters + 4f) return false;

        Vector2 aimDirection = SimMath.SafeNormalize(targetXZ - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
        float lane = EvaluateLaneClearance(ballXZ, targetXZ, obs.VisiblePlayers, obs.SelfTeam);
        LoftedPassTerms terms = _passSuccess.EstimateRaised(
            obs, mate, targetXZ, RaisedPassProfile.Lofted, lane);
        if (!terms.Feasible) return false;

        if (!humanCaller && terms.CompletionProbability01 < MinViableDeliveryCompletion01)
        {
            Reject(mate.PlayerId, RejectionLowCompletion);
            return false;
        }

        // ai81: prevent long lofted balls aimed near a touchline/byline from bouncing straight out of play
        // before the receiver can bring them down (measured in live audit: 33–40 m diagonals skipping out).
        if (!humanCaller && distance >= 24f)
        {
            float postBounceDist = RaisedPassModel.Default.DistanceAtTime(
                RaisedPassProfile.Lofted, terms.Power01, terms.FlightTimeSeconds + 0.55f);
            Vector2 postBounceXZ = ballXZ + aimDirection * postBounceDist;
            if (MathF.Abs(postBounceXZ.X) > _pitch.HalfLength - 0.5f ||
                MathF.Abs(postBounceXZ.Y) > _pitch.HalfWidth - 0.5f)
            {
                return false;
            }
        }

        ReceptionValueTerms reception = _receptionValue.Evaluate(
            obs, mate.PlayerId, terms.LandingXZ, terms.LandingPressure01);
        float loss = ActionValueScale.LossCost(obs.PerceivedBallPosition.X * obs.AttackingDirectionX);
        float forwardMeters = (targetXZ.X - obs.SelfPosition.X) * obs.AttackingDirectionX;
        float effectiveLoftLane = terms.LaneBlocked
            ? lane
            : 1f - PassSuccessModel.LaneWeight * (1f - lane);
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        float nearestOppDist = NearestOpponent(obs, selfXZ, out _);
        bool unforcedLongDiagonalWithOpenCarry = distance >= 26f &&
                                                 MathF.Abs(targetXZ.Y - ballXZ.Y) >= 15f &&
                                                 nearestOppDist > 3.5f &&
                                                 HasOpenForwardCarryCorridor(obs, selfXZ);
        float switchPref = !humanCaller && unforcedLongDiagonalWithOpenCarry
            ? -0.25f
            : ApplySwitchPreferences(obs, mate, terms.LandingXZ, terms.CompletionProbability01);
        float preference = PassPreference(obs, forwardMeters, effectiveLoftLane) + switchPref;
        if (humanCaller)
            preference += HumanCallPassBonus;
        ValueTerms valueTerms = new(
            terms.CompletionProbability01, reception.Value, loss, preference);
        float score = valueTerms.Value;

        var command = new FootballerCommand(
            aimDirection, aimDirection, false, false, false, false, false, Vector3.Zero,
            KickIntentType.LoftedPass, new Vector3(aimDirection.X, 0f, aimDirection.Y), terms.Power01, 0f)
        {
            IntendedReceiverId = mate.PlayerId
        };

        _lastCandidates.Add(new UtilityCandidate($"Pass(LoftedPass)To#{mate.PlayerId}", score, command)
        {
            Key = new CandidateKey(CandidateKind.Pass, mate.PlayerId, LoftedPassTag),
            Terms = valueTerms,
            TargetXZ = new Vector3(targetXZ.X, 0f, targetXZ.Y)
        });
        return true;
    }

    /// <summary>
    /// ai81 (Batch 3): offers a lobbed through-ball (<see cref="KickIntentType.LobbedThroughPass"/>) over
    /// defenders into empty space ahead of an onside runner. Priced on the calibrated airborne trajectory
    /// (<see cref="PassSuccessModel.EstimateRaised"/>) and verified against pitch bounds and a footrace to
    /// the real landing point.
    /// </summary>
    private bool TryAddLobbedSpacePass(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        float offsideLineProjX,
        Vector2 targetXZ,
        in PassArrivalPromise promise,
        float minCompletion01 = 0.42f)
    {
        float distance = Vector2.Distance(ballXZ, targetXZ);
        if (distance < 14f || distance > 36f) return false;
        if ((targetXZ.X - ballXZ.X) * obs.AttackingDirectionX < 6.0f) return false;

        Vector2 aimDirection = SimMath.SafeNormalize(targetXZ - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
        float lane = EvaluateLaneClearance(ballXZ, targetXZ, obs.VisiblePlayers, obs.SelfTeam);
        LoftedPassTerms terms = _passSuccess.EstimateRaised(
            obs, mate, targetXZ, RaisedPassProfile.Lofted, lane, promise);
        if (!terms.Feasible || terms.LaneBlocked) return false;
        if (terms.CompletionProbability01 < minCompletion01) return false;

        // Landing and first-bounce skip must stay inside the pitch so the receiver can control the ball
        // before it bounces over the touchline or goal line (ai81 live audit fix).
        if (MathF.Abs(terms.LandingXZ.X) > _pitch.HalfLength - 2.0f ||
            MathF.Abs(terms.LandingXZ.Y) > _pitch.HalfWidth - 2.0f)
        {
            return false;
        }

        float bounceLookahead = distance >= 28f ? 1.05f : 0.70f;
        float postBounceDist = RaisedPassModel.Default.DistanceAtTime(
            RaisedPassProfile.Lofted, terms.Power01, terms.FlightTimeSeconds + bounceLookahead);
        Vector2 postBounceXZ = ballXZ + aimDirection * postBounceDist;
        if (MathF.Abs(postBounceXZ.X) > _pitch.HalfLength - 0.5f ||
            MathF.Abs(postBounceXZ.Y) > _pitch.HalfWidth - 0.5f)
        {
            return false;
        }

        // Verify the receiver can actually reach the calibrated landing and wins the race there.
        float maxReachWindow = MathF.Max(terms.FlightTimeSeconds + 0.45f, 2.5f);
        ReachEstimate recvReach = TimeToReachModel.ToPoint(
            ReachKinematics.FromEntity(mate), terms.LandingXZ, maxReachWindow);
        if (!recvReach.Reachable || recvReach.Seconds > terms.FlightTimeSeconds + 0.45f) return false;

        float contestTime = MathF.Max(terms.FlightTimeSeconds, recvReach.Seconds);
        float oppHorizon = contestTime + 0.35f;
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity opp = obs.VisiblePlayers[i];
            if (opp.Team == obs.SelfTeam) continue;
            ReachEstimate oppReach = TimeToReachModel.ToPoint(
                ReachKinematics.FromEntity(opp), terms.LandingXZ, oppHorizon);
            if (oppReach.Reachable &&
                oppReach.Seconds + PassSuccessModel.OpponentReactionSeconds < contestTime - 0.10f)
            {
                return false;
            }
        }

        ReceptionValueTerms reception = _receptionValue.Evaluate(
            obs, mate.PlayerId, terms.LandingXZ, terms.LandingPressure01);
        float loss = ActionValueScale.LossCost(obs.PerceivedBallPosition.X * obs.AttackingDirectionX);
        float forwardMeters = (terms.LandingXZ.X - obs.SelfPosition.X) * obs.AttackingDirectionX;
        float effectiveAirLane = 1f - PassSuccessModel.AirborneGroundLaneWeight * (1f - lane);
        float lobLineBreak = LineBreakPreference(
            ballXZ, terms.LandingXZ, obs.AttackingDirectionX,
            obs.VisiblePlayers, obs.SelfTeam, effectiveAirLane,
            terms.CompletionProbability01);
        float lobSpacePen = SpacePenetrationPreference(
            obs, ballXZ, terms.LandingXZ, offsideLineProjX,
            effectiveAirLane, terms.CompletionProbability01);
        float preference = PassPreference(obs, forwardMeters, effectiveAirLane)
                           + ApplySwitchPreferences(obs, mate, terms.LandingXZ, terms.CompletionProbability01)
                           + MathF.Max(lobLineBreak, lobSpacePen);

        ValueTerms valueTerms = new(
            terms.CompletionProbability01, reception.Value, loss, preference);
        var command = new FootballerCommand(
            aimDirection, aimDirection, false, false, false, false, false, Vector3.Zero,
            KickIntentType.LobbedThroughPass, new Vector3(aimDirection.X, 0f, aimDirection.Y), terms.Power01, 0f)
        {
            IntendedReceiverId = mate.PlayerId
        };

        _lastCandidates.Add(new UtilityCandidate($"Pass(LobbedThroughPass)To#{mate.PlayerId}", valueTerms.Value, command)
        {
            Key = new CandidateKey(CandidateKind.Pass, mate.PlayerId, LobbedSpacePassTag),
            Terms = valueTerms,
            TargetXZ = new Vector3(terms.LandingXZ.X, 0f, terms.LandingXZ.Y)
        });
        return true;
    }

}
