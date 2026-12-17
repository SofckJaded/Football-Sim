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
    /// AUD-P3 / Fix 2 (audit 2026-11-23): the <b>carrier-initiated</b> pass into empty onside grass ahead of
    /// a team-mate — the missing builder behind the audit's Capture 4. Until this existed every space pass
    /// was receiver-initiated: an advertised run (<see cref="TryBuildRunPassOption"/>'s promised variant) or
    /// a team-mate already sprinting at <see cref="MinUncommittedRunSpeed"/> (whose uncommitted lead is
    /// hedged to 1.5 m on top of the planner's 2.5 m cap). A carrier could therefore not play a team-mate
    /// into the grass in front of him and trigger the run.
    ///
    /// <b>When.</b> The receiver must be a non-keeper in the middle or attacking third (attack-relative
    /// projection from the team's own third boundary, <c>mateProjX &gt;= -HalfLength / 3</c>), with no
    /// surviving ground <c>ToRun</c> serving a live forward <see cref="RunKind.InBehind"/> advertisement —
    /// when that promised <c>ToRun</c> already succeeded it serves the runner, while a stopped receiver or
    /// one whose advertised run was rejected is served by this probe.
    ///
    /// <b>Where.</b> Two probes only (14 m then 8 m ahead along the attack axis, keeping his lane), each
    /// clamped 3 m inside every pitch line and onside to <c>offsideLineProjX - OffsideTactics.MarginMeters</c>.
    /// A probe that is crowded (a believed opponent inside <see cref="SpaceProbeCrowdRadiusMeters"/>, or
    /// <see cref="EvaluateSpaceFreedom"/> under <see cref="SpaceProbeMinFreedom01"/>) is refused with a stated
    /// reason; a probe left less than <see cref="SpaceProbeMinForwardMeters"/> ahead of the receiver after the
    /// clamp is not space at all. The farther probe is tried first because it is the more penetrative ball;
    /// the near one is the bounded fallback.
    ///
    /// <b>Race.</b> The receiver's own <see cref="TimeToReachModel"/> arrival at the probe must beat the
    /// nearest believed opponent's by <see cref="SpaceRaceMarginSeconds"/>. An unreachable estimate is not an
    /// exception and not a NaN: an unreachable receiver refuses the probe, and an unreachable defender is
    /// treated as the horizon itself (the conservative "nobody can be there" bound), which is deterministic.
    ///
    /// <b>Firm ball.</b> The plan is solved to the receiver's real arrival with
    /// <see cref="PassPlanner.MinCrispPower01"/> as the power floor, so the ball arrives earlier than he does
    /// and rolls into the grass in front of him — the audit's core complaint about slow timed rollers.
    ///
    /// <b>Promise.</b> The candidate carries a <see cref="PassArrivalPromise"/> at the probe whose
    /// <c>ArrivalSeconds</c> is the probe plan's <i>own flight time</i>: the pass model's promise timing term
    /// is then exactly 1 (the ball is certain to be there at its own flight time), the promise confidence
    /// carries the race (derived from the measured margin below), and the model does not charge the lead
    /// again — a promised arrival is never double-charged (<c>PassSuccessModel</c>'s A5.3 rule).
    /// <see cref="TryAddGroundPass"/> replans the ball from the promise itself, which returns the same plan
    /// (same fixed target, same crisp floor, same wanted flight), and prices it with
    /// <see cref="PassSuccessModel.Estimate"/> and the shared <c>PassPreference</c> on the aim point.
    ///
    /// <b>AIB-10 (audit 2026-11-23, finding 4): the promise is only allowed if the ball is still in it.</b>
    /// Keeping <c>ArrivalSeconds</c> as the ball's flight blinds the pass model to a ball that has rolled far
    /// past the aim point before the receiver can get there, so the builder measures the ball's own calibrated
    /// roll-out at the receiver's real arrival and refuses the probe once it exceeds
    /// <see cref="PromiseCatchRadiusMeters"/> (the promise region plus one receiving reach). That is
    /// the measured form of
    /// the audit's "ball 0.80 s vs receiver 1.72 s, stopped 29.2 m past" finding; writing
    /// <c>receiverReach.Seconds</c> into <c>ArrivalSeconds</c> was rejected because it re-introduces AUD-P3's
    /// lead double-charge — the receiver's moment is carried on
    /// <see cref="PassArrivalPromise.ContestArrivalSeconds"/> instead, so the pass model's contest is priced at
    /// it while the timing term stays on the ball's own flight.
    ///
    /// <b>2026-11-24 owner-review corrections (A1 and A2).</b> (A1) The promise now states
    /// <see cref="PassArrivalPromise.ContestArrivalSeconds"/> = the receiver's real arrival, so the AIB-10
    /// contest fix is not collapsed back to <c>max(flight, flight)</c> for this candidate. (A2) The roll-out
    /// guard also asks where the <b>ball</b> is at that arrival, not only how far past the aim point it rolled:
    /// the probe is clamped <see cref="SpaceProbePitchMarginMeters"/> inside every line but the ball is not, so
    /// a ball aimed near a line can be out of play before the receiver gets there. A ball out of play is not a
    /// meeting at all, so the probe is refused with <see cref="RejectionSpaceRollsOut"/> — and that check runs
    /// before the roll-out bound, because "out of the pitch" is the stronger physical fact. The roll-out
    /// criterion itself is the shared <see cref="RolledPastPromiseMeters"/> every promised pass uses. The pace
    /// floor, offside clamp, crowd gate and race margin are all untouched.
    /// </summary>
    private bool TryBuildSpacePassOption(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        float offsideLineProjX,
        bool groundRunSucceeded,
        out PassOption option,
        out bool hasLobCandidate,
        out Vector2 lobTargetXZ,
        out PassArrivalPromise lobPromise,
        out bool anyProbeLaneBlocked)
    {
        option = default;
        hasLobCandidate = false;
        lobTargetXZ = default;
        lobPromise = default;
        anyProbeLaneBlocked = false;

        // Feasibility mirrors IsPassTargetEligible; kept explicit so a later caller cannot feed the probe an
        // opponent or a keeper.
        if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) return false;
        if (mate.Role == TacticalRole.Goalkeeper) return false;
        if (obs.AttackingDirectionX == 0f) return false;

        float mateProjX = mate.EstimatedPosition.X * obs.AttackingDirectionX;
        if (mateProjX < -_pitch.HalfLength / 3f) return false;
        if (mateProjX > OffsideTactics.MaxAttackingProjection(offsideLineProjX))
        {
            Reject(mate.PlayerId, RejectionOffside);
            return false;
        }

        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        if (!SimMath.IsFinite(ballXZ) || !SimMath.IsFinite(mateXZ)) return false;

        Vector2 mateVelocityXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
        float mateSpeed = mateVelocityXZ.Length();
        bool hasForwardDepthAdvert =
            _communication is not null &&
            _communication.Runs.TryGetAdvertisement(
                obs.SelfTeam, mate.PlayerId, obs.Tick, out RunAdvertisement advertisement) &&
            advertisement.MeetTick > obs.Tick &&
            advertisement.Kind == RunKind.InBehind &&
            (advertisement.MeetXZ.X - mateXZ.X) * obs.AttackingDirectionX >= SpaceProbeMinForwardMeters;
        // A forward depth runner whose advertised ground ToRun survived is served by that promised
        // ToRun ball; if the ground ToRun was rejected, still probe space (ai81).
        if (hasForwardDepthAdvert && groundRunSucceeded) return false;

        // ai67: when the initiator is actively running into a frozen OneTwo ReturnXZ, suppress the
        // ToSpace probe so it cannot steal the pass past ReturnXZ.
        bool isLiveOneTwoReturnTarget = _ai.EnableCombinations &&
                                        obs.Combination.IsReceiver &&
                                        obs.Combination.Kind == CombinationKind.OneTwo &&
                                        obs.Combination.ContinuationTargetId == mate.PlayerId &&
                                        obs.Combination.ExpectedArrivalTick > obs.Tick + 2;
        if (isLiveOneTwoReturnTarget) return false;

        float maxPitchProjX = _pitch.HalfLength - SpaceProbePitchMarginMeters;
        float laneMarginZ = _pitch.HalfWidth - SpaceProbePitchMarginMeters;
        float ballProjX = ballXZ.X * obs.AttackingDirectionX;
        float forwardSpeed = mateVelocityXZ.X * obs.AttackingDirectionX;

        // ai81/ai88: bounded, allocation-free multi-geometry space probe set (up to 8 deduplicated probes):
        //   1) Straight far (+14 m) and near (+8 m)
        //   2) Both diagonal sides (+10 m, ±4.5 m) so lane-openness decides rather than pre-pruning one side
        //   3) Inward half-space channel (+12 m, 8.5 m inward) for wide receivers (|z| >= 14 m)
        //   4) Screened-lane splitting probe (+8 m, ±7.5 m) for central/half-space receivers whose direct lane is screened
        //   5) Pocket slip-pass (+5.5 m), runner-momentum (+11 m), or high-line counter (+18 m)
        Span<Vector2> probes = stackalloc Vector2[8];
        int probeCount = 0;

        float clampedMateZ = Math.Clamp(mateXZ.Y, -laneMarginZ, laneMarginZ);
        TryAddSpaceProbe(probes, ref probeCount, new Vector2(mateXZ.X + obs.AttackingDirectionX * SpaceProbeFarMeters, clampedMateZ));
        TryAddSpaceProbe(probes, ref probeCount, new Vector2(mateXZ.X + obs.AttackingDirectionX * SpaceProbeNearMeters, clampedMateZ));

        if (mateProjX >= ballProjX - 4.0f &&
            (mateProjX >= -10f || offsideLineProjX - mateProjX <= 22f || mateSpeed >= 1.5f))
        {
            float diagX = mateXZ.X + obs.AttackingDirectionX * SpaceProbeDiagonalForwardMeters;
            Vector2 diagPos = new(diagX, Math.Clamp(mateXZ.Y + SpaceProbeDiagonalLateralMeters, -laneMarginZ, laneMarginZ));
            Vector2 diagNeg = new(diagX, Math.Clamp(mateXZ.Y - SpaceProbeDiagonalLateralMeters, -laneMarginZ, laneMarginZ));
            TryAddSpaceProbe(probes, ref probeCount, diagPos);
            TryAddSpaceProbe(probes, ref probeCount, diagNeg);
        }

        if (MathF.Abs(mateXZ.Y) >= SpaceProbeWideMinLateralMeters && mateProjX >= -5f)
        {
            Vector2 inwardProbe = new(
                mateXZ.X + obs.AttackingDirectionX * SpaceProbeInwardForwardMeters,
                Math.Clamp(mateXZ.Y - MathF.Sign(mateXZ.Y) * SpaceProbeInwardLateralMeters, -laneMarginZ, laneMarginZ));
            TryAddSpaceProbe(probes, ref probeCount, inwardProbe);
        }

        if (MathF.Abs(mateXZ.Y) < 18f &&
            EvaluateLaneClearance(ballXZ, mateXZ, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: true) < 0.70f)
        {
            float splitX = mateXZ.X + obs.AttackingDirectionX * SpaceProbeNearMeters;
            Vector2 splitPos = new(splitX, Math.Clamp(mateXZ.Y + 7.5f, -laneMarginZ, laneMarginZ));
            Vector2 splitNeg = new(splitX, Math.Clamp(mateXZ.Y - 7.5f, -laneMarginZ, laneMarginZ));
            float scorePos = EvaluateLaneClearance(ballXZ, splitPos, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: true)
                             + 0.5f * EvaluateSpaceFreedom(splitPos, obs.VisiblePlayers, obs.SelfTeam);
            float scoreNeg = EvaluateLaneClearance(ballXZ, splitNeg, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: true)
                             + 0.5f * EvaluateSpaceFreedom(splitNeg, obs.VisiblePlayers, obs.SelfTeam);
            TryAddSpaceProbe(probes, ref probeCount, scorePos >= scoreNeg ? splitPos : splitNeg);
        }

        if (mateProjX <= 30f && (mateProjX >= 18f || offsideLineProjX - mateProjX <= 12f))
        {
            TryAddSpaceProbe(probes, ref probeCount, new Vector2(mateXZ.X + obs.AttackingDirectionX * SpaceProbePocketMeters, clampedMateZ));
        }

        if (mateSpeed >= 3.0f && forwardSpeed / mateSpeed >= 0.50f)
        {
            Vector2 velDir = mateVelocityXZ / mateSpeed;
            Vector2 momProbe = mateXZ + velDir * 11.0f;
            momProbe.Y = Math.Clamp(momProbe.Y, -laneMarginZ, laneMarginZ);
            TryAddSpaceProbe(probes, ref probeCount, momProbe);
        }
        else if (offsideLineProjX < 25f && mateProjX >= 0f && mateProjX >= offsideLineProjX - 10f &&
                 mateProjX >= ballProjX - 2.0f)
        {
            TryAddSpaceProbe(probes, ref probeCount, new Vector2(mateXZ.X + obs.AttackingDirectionX * 18.0f, clampedMateZ));
        }

        bool hasBest = false;
        PassOption bestOption = default;
        float bestQuality = float.NegativeInfinity;
        float bestLobQuality = float.NegativeInfinity;

        for (int pIdx = 0; pIdx < probeCount; pIdx++)
        {
            Vector2 spaceXZ = probes[pIdx];
            if (spaceXZ.X * obs.AttackingDirectionX > maxPitchProjX)
                spaceXZ.X = obs.AttackingDirectionX * maxPitchProjX;

            float forwardGain = (spaceXZ.X - mateXZ.X) * obs.AttackingDirectionX;
            if (forwardGain < SpaceProbeMinForwardMeters)
                continue;
            // ai80: a carrier-initiated through ball into space (ToSpace) must not target deep grass
            // > 6 m behind the carrier (e.g., a deep full-back in the own half), while keeping nearby
            // supporting runners level with or slightly behind the ball eligible.
            if ((spaceXZ.X - ballXZ.X) * obs.AttackingDirectionX < -6.0f)
                continue;

            // Crowded grass is not space: a body in the landing area, or too little room to attack the
            // point, refuses the probe rather than turning this into a hopeful punt.
            float nearestOpponentMeters = NearestOpponentDistanceTo(spaceXZ, obs.VisiblePlayers, obs.SelfTeam);
            float freedom01 = EvaluateSpaceFreedom(spaceXZ, obs.VisiblePlayers, obs.SelfTeam);
            if (nearestOpponentMeters < SpaceProbeCrowdRadiusMeters || freedom01 < SpaceProbeMinFreedom01)
            {
                Reject(mate.PlayerId, RejectionSpaceContested);
                continue;
            }

            // The race, over the one reach model. Both estimates are measured from the same tick and the
            // same reach horizon, so the margin is a like-for-like quantity.
            ReachEstimate receiverReach = TimeToReachModel.ToPoint(
                ReachKinematics.FromEntity(mate), spaceXZ, SpaceRaceHorizonSeconds);
            if (!receiverReach.Reachable)
            {
                Reject(mate.PlayerId, RejectionSpaceRaceLost);
                continue;
            }

            float defenderHorizon = MathF.Max(
                SpaceRaceHorizonSeconds,
                receiverReach.Seconds + SpaceRaceMarginSeconds + 0.25f);
            float defenderArrivalSeconds = defenderHorizon;
            for (int index = 0; index < obs.VisiblePlayers.Count; index++)
            {
                PerceivedEntity opponent = obs.VisiblePlayers[index];
                if (opponent.Team == obs.SelfTeam) continue;

                ReachEstimate opponentReach = TimeToReachModel.ToPoint(
                    ReachKinematics.FromEntity(opponent), spaceXZ, defenderHorizon);
                if (!opponentReach.Reachable) continue;
                if (opponentReach.Seconds < defenderArrivalSeconds)
                    defenderArrivalSeconds = opponentReach.Seconds;
            }

            float raceMarginSeconds = defenderArrivalSeconds - receiverReach.Seconds;
            if (raceMarginSeconds < SpaceRaceMarginSeconds)
            {
                Reject(mate.PlayerId, RejectionSpaceRaceLost);
                continue;
            }

            float confidence01 = Math.Clamp(
                SpacePromiseConfidenceBase + SpacePromiseConfidenceMarginWeight * Math.Clamp(
                    raceMarginSeconds / SpacePromiseConfidenceMarginScaleSeconds, 0f, 1f),
                SpacePromiseConfidenceFloor,
                1f);

            float probeDistanceMeters = Vector2.Distance(ballXZ, spaceXZ);

            // ai81 (Batch 3): remember the best race-won probe inside aerial lob range (12–46 m) so a
            // LobbedThroughPass can still be offered if the ground corridor is blocked or out of range.
            if (probeDistanceMeters >= 14f && probeDistanceMeters <= 36f)
            {
                float lobQuality = forwardGain * 0.05f + freedom01 * 0.15f + MathF.Min(raceMarginSeconds, 1f) * 0.10f;
                if (lobQuality > bestLobQuality)
                {
                    bestLobQuality = lobQuality;
                    hasLobCandidate = true;
                    lobTargetXZ = spaceXZ;
                    lobPromise = new PassArrivalPromise(
                        spaceXZ,
                        receiverReach.Seconds,
                        SpacePromiseRadiusMeters,
                        confidence01,
                        ContestArrivalSeconds: receiverReach.Seconds);
                }
            }

            if (probeDistanceMeters < MinPassDistanceMeters || probeDistanceMeters > MaxPassDistanceMeters)
            {
                Reject(mate.PlayerId, RejectionOutOfRange);
                continue;
            }

            float nearestOpponentToMate = NearestOpponentDistanceTo(mateXZ, obs.VisiblePlayers, obs.SelfTeam);
            bool receiverMarkedOrCloseThreat = nearestOpponentMeters < 10f || nearestOpponentToMate < 6f;

            // ai63/ai68/ai79 2.1: try the crisp floor first (clamped to crispFlight so PlanGroundPassToRegion
            // does not bisect upward above crispFloor when receiverReach < crispFlight); if uncatchable, fall
            // back to 6.0 m/s paced mode. When crispChecked passes but arrives early (> 0.08 s), prefer the
            // time-matched 6.0 m/s paced pass (guarded by !IsLaneBlocked) for moving runners or when a slow/
            // stationary receiver is marked or threatened near spaceXZ.
            float crispFloor = _passPlanner.MinCrispPower01(probeDistanceMeters);
            float crispWantedSeconds = _passPlanner.TryGetFlightTime(crispFloor, probeDistanceMeters, out float crispFlight)
                ? MathF.Max(receiverReach.Seconds, crispFlight)
                : receiverReach.Seconds;
            float minPower01 = crispFloor;
            float minArrivalSpeed = 0f;
            PassPlan probePlan = _passPlanner.PlanGroundPassToRegion(
                ballXZ, spaceXZ, crispWantedSeconds, minPower01);
            bool crispRollsOut = false;
            bool crispRolledPast = false;
            float chosenRolledPastMeters = 0f;
            float receiverSprintCap = TimeToReachModel.SpeedCap(ReachKinematics.FromEntity(mate), sprint: true);
            bool crispChecked = probePlan.Feasible && CheckSpaceBallCatchable(
                obs, ballXZ, mateXZ, mateVelocityXZ, receiverSprintCap, spaceXZ, probePlan, receiverReach.Seconds,
                probeDistanceMeters, out crispRollsOut, out crispRolledPast, out chosenRolledPastMeters);
            if (!crispChecked)
            {
                if (crispRollsOut && !crispRolledPast)
                {
                    Reject(mate.PlayerId, RejectionSpaceRollsOut);
                    continue;
                }

                minPower01 = 0f;
                minArrivalSpeed = RunPassMinArrivalSpeedMetersPerSecond;
                PassPlan pacedPlan = _passPlanner.PlanGroundPassToRegion(
                    ballXZ, spaceXZ, receiverReach.Seconds, minPower01, minArrivalSpeed);
                bool pacedRollsOut = false;
                if (pacedPlan.Feasible && CheckSpaceBallCatchable(
                        obs, ballXZ, mateXZ, mateVelocityXZ, receiverSprintCap, spaceXZ, pacedPlan, receiverReach.Seconds,
                        probeDistanceMeters, out pacedRollsOut, out _, out float pacedRolledPastMeters))
                {
                    probePlan = pacedPlan;
                    chosenRolledPastMeters = pacedRolledPastMeters;
                }
                else
                {
                    if (!probePlan.Feasible && !pacedPlan.Feasible)
                    {
                        Reject(mate.PlayerId, RejectionUnplannable);
                    }
                    else
                    {
                        bool anyRollsOut = (probePlan.Feasible && crispRollsOut) ||
                                           (pacedPlan.Feasible && pacedRollsOut);
                        Reject(mate.PlayerId, anyRollsOut ? RejectionSpaceRollsOut : RejectionSpaceRolledPast);
                    }
                    continue;
                }
            }
            else if ((mateVelocityXZ.LengthSquared() > 1.5f * 1.5f || receiverMarkedOrCloseThreat) &&
                     probePlan.FlightTimeSeconds < receiverReach.Seconds - 0.08f)
            {
                PassPlan pacedPlan = _passPlanner.PlanGroundPassToRegion(
                    ballXZ, spaceXZ, receiverReach.Seconds + SpaceReceiverReactionSeconds,
                    minPower01: 0f, minArrivalSpeedMetersPerSecond: RunPassMinArrivalSpeedMetersPerSecond);
                if (pacedPlan.Feasible &&
                    pacedPlan.Power01 < probePlan.Power01 &&
                    CheckSpaceBallCatchable(
                        obs, ballXZ, mateXZ, mateVelocityXZ, receiverSprintCap, spaceXZ, pacedPlan, receiverReach.Seconds,
                        probeDistanceMeters, out _, out _, out float pacedRolledPastMeters))
                {
                    if (_passSuccess.IsLaneBlocked(pacedPlan, obs))
                    {
                        // Tight-space guard: the crisp ball arrives materially early and rolls past spaceXZ,
                        // and the properly weighted paced ball is blocked by a nearby defender. Refuse this
                        // probe instead of falling back to an early high-speed rocket past the runner.
                        if (probePlan.FlightTimeSeconds < receiverReach.Seconds - 0.15f &&
                            chosenRolledPastMeters > 2.0f)
                        {
                            anyProbeLaneBlocked = true;
                            continue;
                        }
                    }
                    else
                    {
                        probePlan = pacedPlan;
                        minPower01 = 0f;
                        minArrivalSpeed = RunPassMinArrivalSpeedMetersPerSecond;
                        chosenRolledPastMeters = pacedRolledPastMeters;
                    }
                }
            }

            // ai88: filter lane-blocked ground probes inside the loop so a blocked +14 m straight probe never
            // beats an open diagonal or inward half-space channel probe (lobTargetXZ is already seeded above).
            if (_passSuccess.IsLaneBlocked(probePlan, obs))
            {
                anyProbeLaneBlocked = true;
                continue;
            }

            float laneClearance = EvaluateLaneClearance(
                ballXZ, spaceXZ, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: true);

            var promise = new PassArrivalPromise(
                spaceXZ,
                probePlan.FlightTimeSeconds,
                SpacePromiseRadiusMeters,
                confidence01,
                ContestArrivalSeconds: receiverReach.Seconds);

            var candidateOption = new PassOption(
                LeadDirection: Vector2.Zero,
                LeadMeters: 0f,
                MaxLeadMeters: RunPassMaxLeadMeters,
                MinPower01: minPower01,
                MinArrivalSpeedMetersPerSecond: minArrivalSpeed,
                PassType: KickIntentType.ThroughPass,
                Tag: SpacePassTag,
                HumanCaller: false,
                // The plan's own flight time: the promise is "the ball is in this grass at the instant the
                // plan says it is", which is exact, so the model's timing term is 1 and no lead is charged.
                Promise: promise,
                // AUD-P2: a ball into space is scored on where it is aimed, not on the receiver's feet.
                ProgressFromTarget: true);

            // ai79 2.3 / ai88: rank playable ground probes by depth, corridor openness, and landing space
            // while penalizing large roll-past near defenders and thin race margins.
            float rollPenalty = chosenRolledPastMeters > 1.5f && nearestOpponentMeters < 12f
                ? 0.20f * (chosenRolledPastMeters - 1.5f)
                : 0f;
            float marginPenalty = raceMarginSeconds < 0.55f
                ? 0.22f * (0.55f - raceMarginSeconds) / MathF.Max(0.05f, 0.55f - SpaceRaceMarginSeconds)
                : 0f;
            float quality = forwardGain * 0.05f
                            + laneClearance * 0.35f
                            + freedom01 * 0.15f
                            - rollPenalty
                            - marginPenalty;

            if (!hasBest || quality > bestQuality)
            {
                hasBest = true;
                bestQuality = quality;
                bestOption = candidateOption;
            }
        }

        if (hasBest)
        {
            option = bestOption;
            return true;
        }

        if (anyProbeLaneBlocked)
            Reject(mate.PlayerId, RejectionLaneBlocked);

        return false;
    }

    private static void TryAddSpaceProbe(Span<Vector2> probes, ref int probeCount, Vector2 candidate)
    {
        if (probeCount >= probes.Length) return;
        const float minSepSq = 2.0f * 2.0f;
        for (int i = 0; i < probeCount; i++)
        {
            if (Vector2.DistanceSquared(probes[i], candidate) < minSepSq)
                return;
        }
        probes[probeCount++] = candidate;
    }

    private bool CheckSpaceBallCatchable(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector2 mateXZ,
        Vector2 mateVelocityXZ,
        float receiverSprintCap,
        Vector2 spaceXZ,
        in PassPlan plan,
        float receiverArrivalSeconds,
        float probeDistanceMeters,
        out bool rollsOut,
        out bool rolledPast,
        out float rolledPastMeters)
    {
        // ai79 2.2: apply reaction delay for both moving and stationary receivers (full 0.12 s when
        // already moving at > 1.5 m/s; half-step 0.06 s kick-recognition for stationary receivers).
        bool receiverMoving = mateVelocityXZ.LengthSquared() > 1.5f * 1.5f;
        float effectiveArrivalSeconds = receiverMoving
            ? receiverArrivalSeconds + SpaceReceiverReactionSeconds
            : receiverArrivalSeconds + SpaceReceiverReactionSeconds * 0.5f;
        float ballDistanceAtReceiverArrival = _passPlanner.BallDistanceAtTime(
            plan.Power01, effectiveArrivalSeconds);
        Vector2 ballAtReceiverArrival = ballXZ + plan.AimDirectionXZ * ballDistanceAtReceiverArrival;
        rollsOut = MathF.Abs(ballAtReceiverArrival.X) > _pitch.HalfLength ||
                   MathF.Abs(ballAtReceiverArrival.Y) > _pitch.HalfWidth;
        rolledPastMeters = ballDistanceAtReceiverArrival - probeDistanceMeters;
        float alignedCatchRadius = EffectivePromiseCatchRadiusMeters(probeDistanceMeters);
        float catchRadius = alignedCatchRadius;
        if (receiverMoving)
        {
            // A moving runner crossing the ball's flight at a steep angle cannot pivot sideways to chase
            // 5 m past spaceXZ; stationary receivers keep the full aligned catch radius (AIB10).
            Vector2 runDir = SimMath.SafeNormalize(spaceXZ - mateXZ, plan.AimDirectionXZ);
            float align01 = Math.Clamp(Vector2.Dot(plan.AimDirectionXZ, runDir), 0f, 1f);
            float perpendicularCatchRadius = MathF.Min(alignedCatchRadius, PassSuccessModel.LaneStepInReachMeters + 0.80f);
            catchRadius = perpendicularCatchRadius + (alignedCatchRadius - perpendicularCatchRadius) * align01;

            // Runaway-ball guard: if the ball is already >2.2 m past spaceXZ when the moving runner arrives
            // AND is still travelling faster than the runner's sprint cap, the gap keeps widening into a
            // 10+ m chase downfield rather than a catch in stride.
            if (rolledPastMeters > 2.2f)
            {
                float ballSpeedAtArrival =
                    (_passPlanner.BallDistanceAtTime(plan.Power01, effectiveArrivalSeconds + 0.10f) -
                     ballDistanceAtReceiverArrival) / 0.10f;
                if (ballSpeedAtArrival > receiverSprintCap + 0.6f)
                {
                    rolledPast = true;
                    return false;
                }
            }
        }

        if (rolledPastMeters > 0.5f)
        {
            // ai79 2.2: guard the roll-past segment against defenders sitting deeper than spaceXZ who
            // would collect the overrun before the receiver reaches ballAtReceiverArrival.
            float oppHorizon = effectiveArrivalSeconds + SpaceRaceMarginSeconds;
            float receiverDistToOverrun = Vector2.Distance(spaceXZ, ballAtReceiverArrival);
            for (int index = 0; index < obs.VisiblePlayers.Count; index++)
            {
                PerceivedEntity opponent = obs.VisiblePlayers[index];
                if (opponent.Team == obs.SelfTeam) continue;

                Vector2 oppXZ = new(opponent.EstimatedPosition.X, opponent.EstimatedPosition.Z);
                float oppDistToOverrun = Vector2.Distance(oppXZ, ballAtReceiverArrival);
                ReachEstimate oppReach = TimeToReachModel.ToPoint(
                    ReachKinematics.FromEntity(opponent), ballAtReceiverArrival, oppHorizon);
                if (oppReach.Reachable)
                {
                    float oppArrivalWithReaction = oppReach.Seconds + PassSuccessModel.OpponentReactionSeconds;
                    if (oppArrivalWithReaction < effectiveArrivalSeconds ||
                        (oppArrivalWithReaction < effectiveArrivalSeconds + 0.15f &&
                         oppDistToOverrun <= receiverDistToOverrun + 1.5f))
                    {
                        rolledPast = true;
                        return false;
                    }
                }

                if (Vector2.Dot(oppXZ - spaceXZ, plan.AimDirectionXZ) > 0f &&
                    oppDistToOverrun < receiverDistToOverrun)
                {
                    catchRadius = MathF.Min(catchRadius, MathF.Max(1.0f, oppDistToOverrun * 0.85f));
                }
            }
        }

        rolledPast = rolledPastMeters > catchRadius;
        return !rollsOut && !rolledPast;
    }

    /// <summary>
    /// AIB-10 (audit 2026-11-23, finding 4) / AIB-11 (finding 6) / 2026-11-24 owner-review correction: the
    /// <b>one roll-out criterion every promised ground pass is measured by</b> — how many metres past
    /// <see cref="PassArrivalPromise.TargetXZ"/> the rolling ball is at the promise's contest moment
    /// (<see cref="PassArrivalPromise.ContestMomentSeconds"/>: the receiver's real arrival when the builder
    /// states one, otherwise the promised arrival). A positive value means the ball has over-run its region;
    /// the callers refuse the pass once it exceeds the shared <see cref="PromiseCatchRadiusMeters"/>.
    ///
    /// <para>Why the contest moment and not <c>ArrivalSeconds</c>: for the ToSpace promise
    /// <c>ArrivalSeconds</c> is deliberately the ball's own flight (AUD-P3), so the ball is exactly at its aim
    /// point then and a check at that instant always passes — the review's impossible ball rolled ~16 m past by
    /// the time the receiver arrived. The contest moment is the instant the receiver can actually play the
    /// ball, which is the instant the promise is about. For an advertised run or a one-two the two coincide
    /// (the promised arrival is the receiver's), so the same call is the pre-existing check.</para>
    ///
    /// <para>Uses the planner's own calibrated roll (<see cref="PassPlanner.BallDistanceAtTime"/>), the same
    /// table the plan and the lane test use — never a second trajectory. Deterministic and allocation-free:
    /// two table lookups. Returns zero for a non-finite input or an absent promise, so a caller can never
    /// produce a NaN rejection.</para>
    /// </summary>
    public float RolledPastPromiseMeters(in PassPlan plan, Vector2 ballXZ, in PassArrivalPromise promise)
    {
        if (!plan.Feasible || !promise.IsPresent || !SimMath.IsFinite(ballXZ)) return 0f;

        float aimDistance = Vector2.Distance(ballXZ, promise.TargetXZ);
        if (!float.IsFinite(aimDistance)) return 0f;

        float covered = _passPlanner.BallDistanceAtTime(plan.Power01, promise.ContestMomentSeconds);
        if (!float.IsFinite(covered)) return 0f;

        return covered - aimDistance;
    }

    /// <summary>
    /// AUD-P6 / Fix 5.1: the cheap geometric half of "a plain pass to this receiver would break a line",
    /// asked before any trajectory is planned so a first-touch decision can include that one penetrative
    /// ball without waiting out the tempo delay. It is the same <see cref="LineBreakPreference"/> the scorer
    /// will run — on the receiver's current position, which is where a feet pass is aimed, and with the lane
    /// clearance the scorer's target will approximate — and completion is passed as 1 because the question
    /// here is only geometry: the planner and the pass model price the real ball (and its real completion)
    /// immediately afterwards, so this gate can admit a ball but can never score one.
    /// </summary>
    private bool IsFirstTouchLineBreak(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector2 mateXZ)
    {
        float lane01 = EvaluateLaneClearance(ballXZ, mateXZ, obs.VisiblePlayers, obs.SelfTeam);
        return LineBreakPreference(
            ballXZ,
            mateXZ,
            obs.AttackingDirectionX,
            obs.VisiblePlayers,
            obs.SelfTeam,
            lane01,
            completionProbability01: 1f) > 0f;
    }

}
