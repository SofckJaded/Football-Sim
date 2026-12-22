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
    /// Action: clear the ball out of danger. Fires in a player's own third under pressure after a first touch,
    /// or (ai63 Task 4) as a bounded escape clearance when boxed in outside the own third (near a touchline
    /// or surrounded by ≥ 2 close opponents) with no viable pass candidate. Aimed upfield along the touchline
    /// channel so a pinned carrier has an escape rather than stalling.
    /// </summary>
    private void AddClearanceCandidate(
        in FootballerObservation obs,
        Vector2 selfXZ,
        float myAttackProjX,
        Vector2 nearestOppXZ,
        float nearestOppDist)
    {
        bool ownBoxEmergency = myAttackProjX <= ClearanceEmergencyBoxProjX &&
                               (nearestOppDist <= 2.2f || CarrierUnderDoublePress);
        float ownThirdPassFloor = MathF.Max(ClearanceViablePassFloor, FindCandidateUtility(CandidateKind.Shield));
        bool ownThirdClearance = myAttackProjX <= ClearanceOwnThirdProjX &&
                                 _timeOnBall >= ClearanceMinTimeOnBall &&
                                 (ownBoxEmergency ||
                                  (nearestOppDist <= ClearancePressureMeters && !HasAnyViablePassCandidate(ownThirdPassFloor)));
        bool boxedInEscape = false;
        if (!ownThirdClearance)
        {
            if (_timeOnBall < ClearanceMinTimeOnBall) return;
            if (myAttackProjX > ClearanceBoxedInMaxProjX) return;
            if (nearestOppDist > 2.5f) return;
            bool nearTouchline = _pitch.HalfWidth - MathF.Abs(selfXZ.Y) <= 4.0f;
            int closeOpponents = CountOpponentsWithin(obs, selfXZ, 3.5f);
            bool nearestAheadOrLevel = (nearestOppXZ.X - selfXZ.X) * obs.AttackingDirectionX >= -0.5f;
            bool trappedTouchline = nearTouchline &&
                                    (closeOpponents >= 2 || (nearestOppDist <= 1.75f && nearestAheadOrLevel));
            bool trappedOwnHalfCentral = myAttackProjX <= 0f && closeOpponents >= 2;
            if (!trappedTouchline && !trappedOwnHalfCentral) return;
            if (HasAnyViablePassCandidate()) return;
            boxedInEscape = true;
        }

        float lateral = obs.SelfPosition.Z >= 0f ? 1f : -1f;
        Vector2 aimTarget = boxedInEscape
            ? new Vector2(
                Math.Clamp(selfXZ.X + obs.AttackingDirectionX * 18f, -_pitch.HalfLength + 4f, _pitch.HalfLength - 4f),
                Math.Clamp(selfXZ.Y - lateral * 2.0f, -_pitch.HalfWidth + 4.5f, _pitch.HalfWidth - 4.5f))
            : ownBoxEmergency
                ? new Vector2(
                    Math.Clamp(selfXZ.X + obs.AttackingDirectionX * 22f, -_pitch.HalfLength + 2f, _pitch.HalfLength - 2f),
                    lateral * (_pitch.HalfWidth + 3.0f))
                : new Vector2(
                    Math.Clamp(selfXZ.X + obs.AttackingDirectionX * 25f, -_pitch.HalfLength + 2f, _pitch.HalfLength - 2f),
                    Math.Clamp(selfXZ.Y + lateral * 10f, -_pitch.HalfWidth + 1.5f, _pitch.HalfWidth - 1.5f));
        KickIntentType kickType = boxedInEscape ? KickIntentType.LoftedPass : KickIntentType.Clearance;
        float kickPower = boxedInEscape ? 0.45f : 0.85f;
        Vector2 direction = SimMath.SafeNormalize(aimTarget - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));

        ValueTerms terms;
        float utility;
        if (boxedInEscape)
        {
            float urgency = 1f - Math.Clamp(nearestOppDist / 2.5f, 0f, 1f);
            const float escapeProb = 0.75f;
            const float escapeLoss = 0.28f;
            float targetUtility = 0.34f + 0.10f * urgency;
            float escapeGain = (targetUtility + (1f - escapeProb) * escapeLoss) / escapeProb;
            terms = new ValueTerms(escapeProb, escapeGain, escapeLoss, 0f);
            utility = terms.Value;
        }
        else
        {
            float urgency = 1f - Math.Clamp(nearestOppDist / ClearancePressureMeters, 0f, 1f);
            utility = ActionValueScale.ClearanceBaseValue + ActionValueScale.ClearanceUrgencyBonus * urgency;
            terms = new ValueTerms(1f, utility, 0f, 0f);
        }

        var command = new FootballerCommand(
            direction, direction, false, false, false, false, false, Vector3.Zero,
            kickType, new Vector3(direction.X, 0f, direction.Y), kickPower, 0f);

        _lastCandidates.Add(new UtilityCandidate("ClearBall", utility, command)
        {
            TargetXZ = new Vector3(aimTarget.X, 0f, aimTarget.Y),
            Key = new CandidateKey(CandidateKind.Clearance, TargetTag: "touchline"),
            Terms = terms
        });
    }

    private bool HasAnyViablePassCandidate(float minUtility = ClearanceViablePassFloor)
    {
        for (int i = 0; i < _lastCandidates.Count; i++)
        {
            UtilityCandidate candidate = _lastCandidates[i];
            if (candidate.Key.Kind == CandidateKind.Pass && candidate.UtilityScore >= minUtility)
                return true;
        }
        return false;
    }

    private float FindCandidateUtility(CandidateKind kind)
    {
        float best = float.NegativeInfinity;
        for (int i = 0; i < _lastCandidates.Count; i++)
        {
            UtilityCandidate candidate = _lastCandidates[i];
            if (candidate.Key.Kind == kind && candidate.UtilityScore > best)
                best = candidate.UtilityScore;
        }
        return best;
    }

    private static int CountOpponentsWithin(in FootballerObservation obs, Vector2 pointXZ, float radiusMeters)
    {
        float radiusSq = radiusMeters * radiusMeters;
        int count = 0;
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity entity = obs.VisiblePlayers[i];
            if (entity.Team == obs.SelfTeam) continue;
            Vector2 posXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            if (Vector2.DistanceSquared(posXZ, pointXZ) <= radiusSq) count++;
        }
        return count;
    }

    private static bool IsCarrierUnderDoublePress(in FootballerObservation obs, Vector2 selfXZ)
    {
        if (obs.VisiblePlayers is null) return false;

        const float outerSq = 4.0f * 4.0f;
        const float innerSq = 3.6f * 3.6f;

        float nearestSq = float.MaxValue;
        float secondSq = float.MaxValue;
        int nearestIdx = -1;
        int secondIdx = -1;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity entity = obs.VisiblePlayers[i];
            if (entity.Team == obs.SelfTeam) continue;

            Vector2 posXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float distSq = Vector2.DistanceSquared(posXZ, selfXZ);
            if (distSq > outerSq) continue;

            if (distSq < nearestSq)
            {
                secondSq = nearestSq;
                secondIdx = nearestIdx;
                nearestSq = distSq;
                nearestIdx = i;
            }
            else if (distSq < secondSq)
            {
                secondSq = distSq;
                secondIdx = i;
            }
        }

        if (secondIdx < 0) return false;
        if (secondSq <= innerSq) return true;

        PerceivedEntity secondOpp = obs.VisiblePlayers[secondIdx];
        ReachEstimate reach = TimeToReachModel.ToPoint(
            ReachKinematics.FromEntity(secondOpp), selfXZ, 0.85f);
        return reach.Reachable && reach.Seconds < 0.85f;
    }

    /// <summary>
    /// Action: recycle — a safe ball backwards, including to the keeper when the carrier is deep. Only
    /// teammates the ordinary pass set did not already offer are considered, so a recycle is a second
    /// option and not the same pass under a different label (which would also make commitment flicker
    /// between two identities for one decision).
    /// </summary>
    private void AddRecycleCandidates(
        in FootballerObservation obs,
        Vector2 ballXZ,
        float myAttackProjX)
    {
        int deepestId = 0;
        int deeperId = 0;
        float deepestProj = float.MaxValue;
        float deeperProj = float.MaxValue;

        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[index];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            if (WasOfferedAsPassTarget(mate.PlayerId)) continue;

            float mateProj = mate.EstimatedPosition.X * obs.AttackingDirectionX;
            if (mateProj > myAttackProjX - 2f) continue;
            if (myAttackProjX - mateProj > RecycleMaxBehindMeters) continue;
            if (mate.Role != TacticalRole.Goalkeeper &&
                mateProj < -_pitch.HalfLength + OwnGoalPassMarginMeters) continue;

            if (mate.Role == TacticalRole.Goalkeeper)
            {
                // Keeper support is an own-third option, and only *off his line*: five metres in front of
                // his own goal a ground ball at him is a ground ball at the goal, which is what the pass
                // margin above exists to stop. A keeper who has swept up the pitch is a safe outlet.
                if (myAttackProjX > KeeperSupportOwnThirdProjX) continue;
                if (mateProj < -_pitch.HalfLength + KeeperSupportStandoffMeters) continue;
                if (Vector2.Distance(ballXZ, new Vector2(mate.EstimatedPosition.X, mate.EstimatedPosition.Z)) > 48f)
                    continue;
            }

            if (mateProj < deepestProj)
            {
                deeperProj = deepestProj;
                deeperId = deepestId;
                deepestProj = mateProj;
                deepestId = mate.PlayerId;
            }
            else if (mateProj < deeperProj)
            {
                deeperProj = mateProj;
                deeperId = mate.PlayerId;
            }
        }

        // AIB-06a: a recycle only pays the territory-loss preference when this decision already offered a
        // forward pass. Reading the finished candidate set (the forward builders ran before this one) is the
        // honest test of "a forward option exists": a pass that was refused by the success model or the
        // offside rule is not an option, and the recycle should not be charged for declining it.
        bool forwardOptionExists = HasForwardPassOption(obs, myAttackProjX);
        if (deepestId != 0) AddRecyclePass(obs, deepestId, ballXZ, forwardOptionExists);
        if (deeperId != 0) AddRecyclePass(obs, deeperId, ballXZ, forwardOptionExists);
    }

    /// <summary>
    /// AIB-06a: true when the carrier's candidate set for this decision already contains a pass whose aim
    /// point gains at least <see cref="RecycleForwardOptionMinProjMeters"/> of territory.
    /// </summary>
    /// <summary>True when the carrier is inside the opponent's penalty area.</summary>
    private bool IsInOpponentPenaltyArea(in FootballerObservation obs)
    {
        float selfProjX = obs.SelfPosition.X * obs.AttackingDirectionX;
        return selfProjX >= _pitch.HalfLength - _pitch.PenaltyAreaLength &&
               MathF.Abs(obs.SelfPosition.Z) <= _pitch.PenaltyAreaWidth * 0.5f;
    }

    /// <summary>True when the current candidate set already contains a shot scoring at least <paramref name="minUtility"/>.</summary>
    private bool HasViableShotCandidate(float minUtility)
    {
        for (int index = 0; index < _lastCandidates.Count; index++)
        {
            UtilityCandidate candidate = _lastCandidates[index];
            if (candidate.Key.Kind == CandidateKind.Shot && candidate.UtilityScore >= minUtility)
                return true;
        }

        return false;
    }

    private bool HasForwardPassOption(in FootballerObservation obs, float myAttackProjX)
    {
        float minimumProj = myAttackProjX + RecycleForwardOptionMinProjMeters;
        for (int index = 0; index < _lastCandidates.Count; index++)
        {
            UtilityCandidate candidate = _lastCandidates[index];
            if (candidate.Key.Kind != CandidateKind.Pass) continue;
            if (candidate.TargetXZ is not Vector3 target) continue;
            if (candidate.Terms.IsPresent && candidate.Terms.Probability01 < 0.65f) continue;
            if (candidate.UtilityScore < 0.45f) continue;
            if (target.X * obs.AttackingDirectionX >= minimumProj) return true;
        }

        return false;
    }

    /// <summary>
    /// ai89: true when the carrier is not under heavy pressure or imminent contact and at least one forward carry lane
    /// (0 or ±0.45 rad around the attack axis) stays inside the pitch with a clear corridor and open space.
    /// </summary>
    private bool HasOpenForwardCarryCorridor(in FootballerObservation obs, Vector2 selfXZ)
    {
        if (CarrierUnderImminentContact || _carrierUnderHeavyPressure) return false;
        Vector2 forwardDir = new(obs.AttackingDirectionX, 0f);
        ReadOnlySpan<float> probeAngles = [0f, -0.45f, 0.45f];
        for (int i = 0; i < probeAngles.Length; i++)
        {
            Vector2 dir = i == 0 ? forwardDir : RotateXZ(forwardDir, probeAngles[i]);
            Vector2 probe = selfXZ + dir * CarryProbeMeters;
            Vector2 ballProbe = probe + dir * 0.55f;
            if (!IsInsidePitch(probe, 1.2f) || !IsInsidePitch(ballProbe, 0.2f)) continue;
            if (EvaluateCarryCorridorClearance(obs, selfXZ, dir) < 0.65f) continue;
            if (EvaluateSpaceFreedom(probe, obs.VisiblePlayers, obs.SelfTeam) >= 0.55f)
                return true;
        }

        return false;
    }

    /// <summary>
    /// ai89: true when at least one forward carry direction (attack-axis dot &gt; 0.35) stays inside
    /// the pitch with a clear near corridor (&gt;= 0.65), used to penalize sharply backward carry pivots.
    /// </summary>
    private bool HasClearForwardCarryCorridor(in FootballerObservation obs, Vector2 selfXZ)
    {
        Vector2 forwardDir = new(obs.AttackingDirectionX, 0f);
        ReadOnlySpan<float> probeAngles = [0f, -0.45f, 0.45f, -0.85f, 0.85f];
        for (int i = 0; i < probeAngles.Length; i++)
        {
            Vector2 dir = i == 0 ? forwardDir : RotateXZ(forwardDir, probeAngles[i]);
            if (dir.X * obs.AttackingDirectionX <= 0.35f) continue;
            Vector2 probe = selfXZ + dir * CarryProbeMeters;
            Vector2 ballProbe = probe + dir * 0.55f;
            if (!IsInsidePitch(probe, 1.2f) || !IsInsidePitch(ballProbe, 0.2f)) continue;
            if (EvaluateCarryCorridorClearance(obs, selfXZ, dir) >= 0.65f)
                return true;
        }

        return false;
    }
    /// pass (A4.4). There is no special "safe ball" bonus any more: the reception value already prices the
    /// progression that recycling gives up, so a recycle wins exactly when the forward options are worse.
    ///
    /// AIB-06a: it pays <see cref="PassPreference"/> like every other pass. It used to hardcode
    /// <c>preference = 0f</c>, so a team-mate 25 m behind the ball collected <b>+0.35</b> more preference
    /// than a team-mate 10 m behind who happened to make the pass-target pre-rank — the report's inversion.
    /// It is charged <see cref="ActionValueScale.BackwardTerritoryCost"/> too when a forward option exists
    /// in this decision, and its lead is bounded by <see cref="FeetPassMaxLeadMeters"/> instead of silently
    /// falling back to <see cref="PassPlanner.DefaultMaxLeadMeters"/> (12 m of lead to nowhere).
    /// </summary>
    private void AddRecyclePass(
        in FootballerObservation obs,
        int mateId,
        Vector2 ballXZ,
        bool forwardOptionExists)
    {
        if (!TryGetVisibleEntity(obs, mateId, out PerceivedEntity mate)) return;

        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        Vector2 mateVelocityXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
        PassPlan plan = _passPlanner.PlanGroundPass(
            ballXZ, mateId, mateXZ, mateVelocityXZ, MaxReceivableSpeed,
            extraLeadMeters: 0f,
            extraLeadDirection: Vector2.Zero,
            maxLeadMeters: FeetPassMaxLeadMeters,
            minPower01: 0f,
            // AIB-02c: a recycle is the definition of a pass to a receiver with no run commitment — the
            // planner hedges him at UncommittedLeadMaxMeters instead of letting a 2-5 m jog turn the "safe"
            // backward ball into a lead to nowhere.
            receiverCommittedToRun: false);
        if (!plan.Feasible) return;

        float lane = EvaluateLaneClearance(
            ballXZ, plan.TargetXZ, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: true);
        PassSuccessTerms terms = _passSuccess.Estimate(obs, mate, plan, lane);
        if (terms.LaneBlocked || terms.CompletionProbability01 < MinViableCompletion01) return;

        ReceptionValueTerms reception = _receptionValue.Evaluate(
            obs, mateId, plan.TargetXZ, terms.DefenderPressure01);
        float loss = ActionValueScale.LossCost(obs.PerceivedBallPosition.X * obs.AttackingDirectionX);

        // AIB-06a: the same preference every pass pays (progress, risk tolerance, directness). The
        // forwardMeters convention is the ordinary pass set's: receiver aim point relative to the carrier.
        float forwardMeters = (plan.TargetXZ.X - obs.SelfPosition.X) * obs.AttackingDirectionX;
        float preference = PassPreference(obs, forwardMeters, terms.LaneClearance01);
        if (forwardMeters < 0f)
        {
            if (IsInOpponentPenaltyArea(obs) && HasViableShotCandidate(InBoxViableShotMinUtility))
                preference -= ActionValueScale.BackwardTerritoryCost * 2.0f;
            else if (forwardOptionExists)
                preference -= ActionValueScale.BackwardTerritoryCost;
        }

        ValueTerms valueTerms = new(terms.CompletionProbability01, reception.Value, loss, preference);
        float score = valueTerms.Value;

        bool keeper = mate.Role == TacticalRole.Goalkeeper;
        var command = new FootballerCommand(
            plan.AimDirectionXZ, plan.AimDirectionXZ, false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass, new Vector3(plan.AimDirectionXZ.X, 0f, plan.AimDirectionXZ.Y),
            plan.Power01, 0f)
        {
            IntendedReceiverId = mateId
        };

        _lastCandidates.Add(new UtilityCandidate($"Pass(GroundPass)To#{mateId}", score, command)
        {
            Key = new CandidateKey(CandidateKind.Pass, mateId, keeper ? "Keeper" : "Recycle"),
            Terms = valueTerms,
            // Diagnostic only: the exact recycle aim point.
            TargetXZ = new Vector3(plan.TargetXZ.X, 0f, plan.TargetXZ.Y)
        });
    }

    /// <summary>
    /// Plans the delivery a restart taker plays to <paramref name="mate"/> (A4.9).
    ///
    /// A restart is a free touch, so it gets the same trajectory the carrier uses: the receiver is led to
    /// where he will be when the ball arrives, and the ball stays on the deck whenever the ground route
    /// can reach him. Before this the taker aimed at the receiver's *current feet* with a linear power
    /// ramp (<c>distance / 32</c>): measured on a thirty-minute 11v11 segment, throw-ins completed 29 %
    /// and turned over 57 %, and every long one was a lofted ball that flew 10–20 m past its receiver
    /// (a 22 m throw travelled 40 m, a 30 m throw 50 m).
    ///
    /// Returns false when there is no honest delivery to this mate — the caller keeps its safe fallback,
    /// so a restart is never stranded. The raised ball is only used when the ground route cannot reach
    /// the receiver, and its power comes from <see cref="PassSuccessModel.EstimateLofted"/>, which picks
    /// the lowest power that actually covers the distance.
    /// </summary>
    internal bool TryPlanSetPieceDelivery(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        out FootballerCommand command,
        out bool laneOpen)
    {
        command = default;
        laneOpen = false;

        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        Vector2 mateVelocityXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
        float distance = Vector2.Distance(ballXZ, mateXZ);

        // Stage SP2 / SP4: Throw-ins must be executed as overhead throws via ThrowInLaunchModel
        // with true overhead lane clearance (clears a 2 m touchline marker near the thrower, never
        // an opponent within 2.2 m of the receiver or along the final 60% of the flight path).
        if (obs.TacticalContext.Restart.IsFor(obs.SelfTeam) &&
            obs.TacticalContext.Restart.Kind == RestartKind.ThrowIn)
        {
            if (distance > 26.0f) return false;
            float touchSign = obs.SelfPosition.Z >= 0f ? 1f : -1f;
            float estPower = ThrowInLaunchModel.SolvePowerForDistance(distance, obs.SelfAttributes.Strength01, obs.SelfAttributes.HeightMeters);
            KickLaunch estLaunch = ThrowInLaunchModel.ComputeLaunch(
                estPower, mateXZ - ballXZ, touchSign, obs.SelfAttributes.Strength01);
            float horizSpeed = MathF.Max(6.5f, new Vector2(estLaunch.Velocity.X, estLaunch.Velocity.Z).Length());
            float flightSeconds = Math.Clamp(distance / horizSpeed, 0.20f, 1.35f);
            float mateSpeed = mateVelocityXZ.Length();
            float leadDist = MathF.Min(mateSpeed * flightSeconds * 0.75f, 3.0f);
            Vector2 targetXZ = mateXZ + (mateSpeed > 1e-4f ? mateVelocityXZ * (leadDist / mateSpeed) : Vector2.Zero);
            targetXZ.X = Math.Clamp(targetXZ.X, -_pitch.HalfLength + 1.5f, _pitch.HalfLength - 1.5f);
            targetXZ.Y = Math.Clamp(targetXZ.Y, -_pitch.HalfWidth + 1.5f, _pitch.HalfWidth - 1.5f);

            float targetDistance = Vector2.Distance(ballXZ, targetXZ);
            if (targetDistance > 26.5f) return false;

            float throwPower = ThrowInLaunchModel.SolvePowerForDistance(targetDistance, obs.SelfAttributes.Strength01, obs.SelfAttributes.HeightMeters);
            Vector2 throwAim = ThrowInLaunchModel.ClampInwardAim(targetXZ - ballXZ, touchSign);
            laneOpen = EvaluateThrowInLaneOpen(ballXZ, targetXZ, mateXZ, obs.VisiblePlayers, obs.SelfTeam);
            command = BuildPassCommand(throwAim, throwPower, KickIntentType.ThrowIn, mate.PlayerId);
            return true;
        }

        PassPlan ground = _passPlanner.PlanGroundPass(
            ballXZ, mate.PlayerId, mateXZ, mateVelocityXZ, MaxReceivableSpeed,
            extraLeadMeters: 0f, extraLeadDirection: Vector2.Zero,
            // AIB-02c: restarts are not the audited carrier path and keep their pre-AIB lead bound.
            maxLeadMeters: SetPieceRaisedLeadMaxMeters, minPower01: 0f);

        if (ground.Feasible)
        {
            // The ground route is preferred even when the lane scores as crowded. A flat ball the
            // receiver can actually play beats a lofted one he cannot reach: measured on the same
            // segment, a raised ball into a contest was a turnover every time (0 of 13), while the
            // ground ball at least stays playable. The lane verdict is still reported, so the taker can
            // look for a receiver whose route is open before settling for a crowded one.
            float lane = EvaluateLaneClearance(ballXZ, ground.TargetXZ, obs.VisiblePlayers, obs.SelfTeam);
            PassSuccessTerms terms = _passSuccess.Estimate(obs, mate, ground, lane);
            laneOpen = !terms.LaneBlocked;
            command = BuildPassCommand(ground.AimDirectionXZ, ground.Power01, KickIntentType.GroundPass, mate.PlayerId);
            return true;
        }

        float raisedLane = EvaluateLaneClearance(ballXZ, mateXZ, obs.VisiblePlayers, obs.SelfTeam);
        LoftedPassTerms raised = _passSuccess.EstimateLofted(obs, mate, distance, raisedLane);
        if (!raised.Feasible) return false;

        // The raised route reports its own lane verdict (L8). Without it the caller's "open route first"
        // tier could not see a raised delivery at all, so a blocked lofted ball ranked ahead of an open
        // to-feet ball to another team-mate — the ordering the tier list exists to prevent.
        laneOpen = !raised.LaneBlocked;

        // Aim at where the receiver will be when the ball comes down, bounded like any other lead, and
        // never outside the pitch.
        float speed = mateVelocityXZ.Length();
        float leadSeconds = raised.FlightTimeSeconds;
        float leadLength = MathF.Min(speed * leadSeconds, SetPieceRaisedLeadMaxMeters);
        Vector2 aimPoint = mateXZ + (speed > 1e-4f ? mateVelocityXZ * (leadLength / speed) : Vector2.Zero);
        aimPoint.X = Math.Clamp(aimPoint.X, -_pitch.HalfLength + 1f, _pitch.HalfLength - 1f);
        aimPoint.Y = Math.Clamp(aimPoint.Y, -_pitch.HalfWidth + 1f, _pitch.HalfWidth - 1f);

        Vector2 aim = SimMath.SafeNormalize(aimPoint - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
        command = BuildPassCommand(aim, raised.Power01, KickIntentType.LoftedPass, mate.PlayerId);
        return true;
    }

    /// <summary>
    /// Stage SP4 overhead throw-in lane & receiver separation test: an overhead arc can clear an
    /// opponent standing right next to the thrower (first 40% of flight when throw > 5.5 m), but
    /// rejects any opponent within 2.2 m of the receiver, closer to the target than the receiver,
    /// or blocking the final 60% of the flight path.
    /// </summary>
    internal static bool EvaluateThrowInLaneOpen(
        Vector2 fromXZ,
        Vector2 targetXZ,
        Vector2 mateXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId passerTeam)
    {
        Vector2 seg = targetXZ - fromXZ;
        float segLenSq = seg.LengthSquared();
        if (segLenSq < 1e-4f) return false;
        float segLen = MathF.Sqrt(segLenSq);
        float mateDistToTarget = Vector2.Distance(mateXZ, targetXZ);

        for (int i = 0; i < visiblePlayers.Count; i++)
        {
            PerceivedEntity entity = visiblePlayers[i];
            if (entity.Team == passerTeam) continue;

            Vector2 oppXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float distOppToMate = Vector2.Distance(oppXZ, mateXZ);
            if (distOppToMate < 2.2f) return false;

            float distOppToTarget = Vector2.Distance(oppXZ, targetXZ);
            if (distOppToTarget < 2.2f || distOppToTarget + 0.35f < mateDistToTarget)
                return false;

            float t = Vector2.Dot(oppXZ - fromXZ, seg) / segLenSq;
            if (t >= 0.40f && t <= 1.05f)
            {
                Vector2 closest = fromXZ + seg * Math.Clamp(t, 0f, 1f);
                if (Vector2.Distance(oppXZ, closest) < 1.75f)
                    return false;
            }
            else if (segLen < 5.5f && t > 0.15f && t < 0.40f)
            {
                Vector2 closest = fromXZ + seg * t;
                if (Vector2.Distance(oppXZ, closest) < 1.25f)
                    return false;
            }
        }

        return true;
    }

    private static FootballerCommand BuildPassCommand(
        Vector2 aimDirection, float power01, KickIntentType kickType, int receiverId) =>
        new(aimDirection, aimDirection, false, false, false, false, false, Vector3.Zero,
            kickType, new Vector3(aimDirection.X, 0f, aimDirection.Y), power01, 0f)
        {
            IntendedReceiverId = receiverId
        };

    /// <summary>Records one refused candidate and the reason, bounded by <see cref="MaxRejections"/>.</summary>
    private void Reject(int playerId, string reason)
    {
        if (_rejectionCount >= _rejections.Length) return;
        _rejections[_rejectionCount++] = new CandidateRejection(playerId, reason);
    }

    /// <summary>True when the pass pre-rank already offered this player a pass this decision.</summary>
    private bool WasOfferedAsPassTarget(int playerId)    {
        for (int index = 0; index < _passTargetCount; index++)
        {
            if (_passTargetIds[index] == playerId) return true;
        }
        return false;
    }

    /// <summary>
    /// Applies <see cref="AiRuntimeConfig.MaxCarrierCandidates"/> by keeping the best-scoring candidates.
    /// A selection sort on scores (ties keep the earlier candidate) rather than <c>List.Sort</c>, which is
    /// unstable and would make the surviving set depend on the sort implementation.
    /// </summary>
    private void TrimToCarrierCap()
    {
        int cap = Math.Max(1, _ai.MaxCarrierCandidates);
        int generated = _lastCandidates.Count;
        TrimCandidatesTo(cap);
        Work.RecordCarrierDecision(generated, _lastCandidates.Count, cap);
    }

    /// <summary>
    /// A9.3: applies <see cref="AiRuntimeConfig.MaxOffBallCandidates"/> to the off-ball set, the way
    /// <see cref="TrimToCarrierCap"/> already bounds the carrier set — best score first, ties keeping the
    /// earlier candidate. Called at the end of every off-ball generation path (the early returns emit a
    /// press, a reception plan, an interception or a defensive act and then leave), so the bound holds for
    /// the whole decision and not only for the shape-following tail.
    ///
    /// At the shipped default (12) the off-ball set is structurally smaller — at most four run paths, a
    /// combination return, a defensive act and the shape candidate — so this trims nothing unless a
    /// configuration lowers the cap; the counter is what lets the evidence say that rather than assume it.
    /// </summary>
    private void TrimToOffBallCap()
    {
        int cap = Math.Max(1, _ai.MaxOffBallCandidates);
        int generated = _lastCandidates.Count;
        TrimCandidatesTo(cap);
        OffBallCandidatesTrimmed = generated - _lastCandidates.Count;
        Work.RecordOffBallDecision(generated, _lastCandidates.Count, cap);
    }

    /// <summary>
    /// Keeps the best-scoring <paramref name="cap"/> candidates, in score order, by selection sort on
    /// scores so equal scores keep the earlier candidate. Shared by both caps (A9.3) so the carrier and
    /// off-ball sets are bounded by the same rule rather than by two near-copies of it.
    /// </summary>
    private void TrimCandidatesTo(int cap)
    {
        int count = _lastCandidates.Count;
        if (count <= cap) return;

        for (int i = 0; i < cap; i++)
        {
            int best = i;
            for (int j = i + 1; j < count; j++)
            {
                if (_lastCandidates[j].UtilityScore > _lastCandidates[best].UtilityScore) best = j;
            }

            if (best == i) continue;
            UtilityCandidate swap = _lastCandidates[i];
            _lastCandidates[i] = _lastCandidates[best];
            _lastCandidates[best] = swap;
        }

        _lastCandidates.RemoveRange(cap, count - cap);
    }

    /// <summary>Distance to the nearest believed opponent, clamped to 20 m when none is in the picture.</summary>
    private static float NearestOpponent(in FootballerObservation obs, Vector2 selfXZ, out Vector2 nearestOppXZ)
    {
        float nearest = 20f;
        nearestOppXZ = selfXZ;
        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity entity = obs.VisiblePlayers[index];
            if (entity.Team == obs.SelfTeam) continue;
            Vector2 opponentXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float distance = Vector2.Distance(selfXZ, opponentXZ);
            if (distance >= nearest) continue;
            nearest = distance;
            nearestOppXZ = opponentXZ;
        }
        return nearest;
    }

    /// <summary>
    /// AUD-P3: distance from a spot to the nearest believed opponent, or <see cref="float.PositiveInfinity"/>
    /// when the picture contains none. Unlike <see cref="NearestOpponent"/> this is not clamped to a tactical
    /// default — the space probe's crowd radius is an absolute "somebody is standing in that grass" test, so
    /// an absent opponent must read as absent rather than as 20 m.
    /// </summary>
    private static float NearestOpponentDistanceTo(
        Vector2 spotXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam)
    {
        float nearest = float.PositiveInfinity;
        for (int index = 0; index < visiblePlayers.Count; index++)
        {
            PerceivedEntity entity = visiblePlayers[index];
            if (entity.Team == selfTeam) continue;
            float distance = Vector2.Distance(spotXZ, new Vector2(
                entity.EstimatedPosition.X, entity.EstimatedPosition.Z));
            if (distance < nearest) nearest = distance;
        }
        return nearest;
    }

    /// <summary>
    /// Scores a candidate carry direction: freedom ahead, how safely it stays inside the pitch, and (AIB-04a)
    /// how much it penetrates toward the opponent goal. A direction whose 5 m probe (and the ball just ahead
    /// of the player) would leave the field scores negative, so it can never win. <paramref name="space"/>
    /// stays the freedom term on its own for the sprint decision.
    ///
    /// A2.4: freedom is now a blend of the old distance-to-nearest-opponent measure and the local
    /// pressure field's arrival-based read of the same point. They are blended rather than multiplied on
    /// purpose — both answer "how free is this spot", so applying both in full would charge the same
    /// crowding twice.
    ///
    /// AIB-04a: the old score was only <c>0.55 x space + 0.45 x boundarySafety</c>. Because boundary safety
    /// saturates three metres inside the line and the central lanes are where defenders stand, the emptiest
    /// direction — outward, toward the empty flank — won almost every tick: the reported "always attacking
    /// down the wing". A goalward term is now part of the direction score, plus a final-third inward cut that
    /// ramps with how wide the carrier already is. The room and boundary terms are kept in full: this adds a
    /// direction preference, it does not overrule the physical read of the space.
    /// </summary>
    private float ScoreCarryDirection(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 dir,
        out float space)
    {
        Vector2 probe = selfXZ + dir * CarryProbeMeters;
        Vector2 ballProbe = probe + dir * 0.55f; // the ball is carried just ahead of the feet

        float distanceFreedom = EvaluateSpaceFreedom(probe, obs.VisiblePlayers, obs.SelfTeam);
        PressureCell cell = _pressure.Read(probe, out bool insideWindow);
        space = insideWindow && _pressure.HasBuild
            ? 0.6f * distanceFreedom + 0.4f * (1f - cell.Pressure01)
            : distanceFreedom;

        if (!IsInsidePitch(probe, 1.2f) || !IsInsidePitch(ballProbe, 0.2f))
            return -1f;

        // ai79 1.2: check the immediate 0..3.5 m × 1.65 m carry corridor so an opponent right in front
        // of the carrier collapses both space and direction score even when the 5.0 m probe sits in grass.
        float corridorClearance01 = EvaluateCarryCorridorClearance(obs, selfXZ, dir);
        space *= 0.25f + 0.75f * corridorClearance01;

        float marginX = _pitch.HalfLength - MathF.Abs(probe.X);
        float marginZ = _pitch.HalfWidth - MathF.Abs(probe.Y);
        float boundarySafety = Math.Clamp(MathF.Min(marginX, marginZ) / 3.0f, 0f, 1f);
        float score = 0.55f * space + 0.45f * boundarySafety;
        if (corridorClearance01 < 0.65f)
            score -= 0.35f * ((0.65f - corridorClearance01) / 0.65f);

        // AIB-04a: the opponent goal is the one fixed point the old score ignored. Everything here is derived
        // from the carrier's own observation and the pitch dimensions — no match state is read. The weight
        // ramps in with pitch position: in the own third the room term must dominate (a flat goal term there
        // walked carriers into the press the build-up gate pins against), while in the final third the goal is
        // what the carry is for.
        Vector2 goalXZ = new(obs.AttackingDirectionX * _pitch.HalfLength, 0f);
        Vector2 toGoal = SimMath.SafeNormalize(goalXZ - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
        float myProjX = selfXZ.X * obs.AttackingDirectionX;
        float goalwardWeight = CarryGoalwardWeight * Math.Clamp(
            (myProjX - CarryGoalwardRampFromProjX) / (CarryGoalwardRampToProjX - CarryGoalwardRampFromProjX),
            0f, 1f);
        // ai91: on a clean 1v1 / breakaway (no outfield defender blocking the lane to goal in the
        // attacking half), reward driving straight at goal strongly so wide attackers cut into the
        // shooting lane instead of drifting outward toward the touchline.
        if (myProjX > 15f &&
            EvaluateLaneClearance(selfXZ, goalXZ, obs.VisiblePlayers, obs.SelfTeam, excludeGoalkeeper: true) >= 0.75f)
        {
            goalwardWeight += 0.22f;
        }
        score += goalwardWeight * Math.Clamp(Vector2.Dot(dir, toGoal), -1f, 1f);

        // AIB-04a: in the final third a wide carrier cuts inside. The term ramps with how wide he already is,
        // so a central carrier (or a build-up carry, which is not in the final third) is unaffected; only the
        // inward component is rewarded, so drifting further out never earns it.
        float width = MathF.Abs(selfXZ.Y);
        if (myProjX > CarryFinalThirdProjX && width > CarryInwardMinLateralMeters)
        {
            float width01 = Math.Clamp(
                (width - CarryInwardMinLateralMeters) /
                (_pitch.HalfWidth - CarryInwardMinLateralMeters), 0f, 1f);
            float inwardSign = selfXZ.Y >= 0f ? -1f : 1f;
            Vector2 inward = SimMath.SafeNormalize(
                new Vector2(obs.AttackingDirectionX, inwardSign), new Vector2(obs.AttackingDirectionX, 0f));
            score += CarryFinalThirdInwardWeight * width01 * Math.Clamp(Vector2.Dot(dir, inward), 0f, 1f);
        }

        // ai89: penalize sharply backward carry directions whenever at least one forward corridor has
        // clear space, preventing carriers from pivoting backward when open grass exists ahead.
        float backwardDot = -(dir.X * obs.AttackingDirectionX);
        if (backwardDot > 0.25f && HasClearForwardCarryCorridor(obs, selfXZ))
        {
            float backwardSeverity01 = Math.Clamp((backwardDot - 0.25f) / 0.75f, 0f, 1f);
            score -= 0.18f + 0.14f * backwardSeverity01;
        }

        return score;
    }

    /// <summary>
    /// Near-path carry corridor clearance in [0, 1] over 0 &lt; ahead &lt;= 3.5 m and |lateral| &lt;= 1.65 m
    /// (ai79 1.2). Takes the worse of current position and 0.25 s velocity projection, exempting opponents
    /// actively stepping laterally out of the corridor away from the carry axis.
    /// </summary>
    private static float EvaluateCarryCorridorClearance(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 direction)
    {
        const float horizonMeters = 3.5f;
        const float fullBlockAheadMeters = 2.5f;
        const float halfWidthMeters = 1.35f;
        const float fullBlockLateralMeters = 0.95f;
        const float lookaheadSeconds = 0.25f;

        static float PointClearance(Vector2 rel, Vector2 dir, Vector2 perp)
        {
            float ahead = Vector2.Dot(rel, dir);
            if (ahead <= 0f || ahead > horizonMeters) return 1f;

            float absLat = MathF.Abs(Vector2.Dot(rel, perp));
            if (absLat > halfWidthMeters) return 1f;

            float aheadClear = Math.Clamp((ahead - fullBlockAheadMeters) / (horizonMeters - fullBlockAheadMeters), 0f, 1f);
            float latClear = Math.Clamp((absLat - fullBlockLateralMeters) / (halfWidthMeters - fullBlockLateralMeters), 0f, 1f);
            return MathF.Max(aheadClear, latClear);
        }

        Vector2 perpendicular = new(-direction.Y, direction.X);
        float minClearance = 1f;

        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity opponent = obs.VisiblePlayers[index];
            if (opponent.Team == obs.SelfTeam) continue;

            Vector2 relNow = new(opponent.EstimatedPosition.X - selfXZ.X, opponent.EstimatedPosition.Z - selfXZ.Y);
            float aheadNow = Vector2.Dot(relNow, direction);
            if (aheadNow <= 0f) continue;

            Vector2 velocityXZ = new(opponent.EstimatedVelocity.X, opponent.EstimatedVelocity.Z);
            float lateralNow = Vector2.Dot(relNow, perpendicular);
            float lateralSpeed = Vector2.Dot(velocityXZ, perpendicular);
            if (MathF.Abs(lateralNow) > 0.4f &&
                MathF.Sign(lateralNow) * lateralSpeed >= SprintPathEscapeSpeedMetersPerSecond)
            {
                continue;
            }

            float clearNow = PointClearance(relNow, direction, perpendicular);
            float clearProj = PointClearance(relNow + velocityXZ * lookaheadSeconds, direction, perpendicular);
            float worst = MathF.Min(clearNow, clearProj);
            if (worst < minClearance)
            {
                minClearance = worst;
                if (minClearance <= 0f) return 0f;
            }
        }

        return minClearance;
    }

    /// <summary>True when a point is inside the pitch with the requested margin from every line.</summary>
    private bool IsInsidePitch(Vector2 pointXZ, float margin) =>
        MathF.Abs(pointXZ.X) <= _pitch.HalfLength - margin &&
        MathF.Abs(pointXZ.Y) <= _pitch.HalfWidth - margin;

    private static Vector2 RotateXZ(Vector2 dir, float radians)
    {
        float cos = MathF.Cos(radians);
        float sin = MathF.Sin(radians);
        return new Vector2(dir.X * cos - dir.Y * sin, dir.X * sin + dir.Y * cos);
    }

}
