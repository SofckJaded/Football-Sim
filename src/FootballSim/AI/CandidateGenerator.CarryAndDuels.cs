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
    // ---------------------------------------------------------------------------------------------
    // Carry, take-on, shield, clearance, recycle (A4.1's remaining on-ball actions).
    // ---------------------------------------------------------------------------------------------

    /// <summary>The carry decision: direction, target, score, its freedom term and whether to sprint.</summary>
    private readonly record struct CarryChoice(
        Vector2 Direction,
        Vector2 Target,
        float Utility,
        float Space,
        bool Sprint,
        ValueTerms Terms,
        bool UseCloseControl = false);

    /// <summary>
    /// Chooses the carry direction: forward first, then the ring of directions around it, holding the
    /// direction already chosen unless another is clearly better (A2.4 pressure plus boundary safety).
    ///
    /// AIB-07b (audit 2026-11-23, finding 1) adds the advance prospect: the value of the better shot the
    /// carry's own target would produce, paid in the gain only while that ground is open. The 2026-11-24
    /// owner-review correction keeps the term but multiplies it by the outfield lane clearance from the carry
    /// target to the goal and ramps it in over <see cref="ActionValueScale.CarryAdvanceRampMeters"/> instead
    /// of gating it in one step at <see cref="ActionValueScale.ShotRangeMeters"/>. AIB-12b (finding 5)
    /// decides the sprint from the path ahead (see <see cref="IsCarryPathBlocked"/>) instead of from the
    /// static nearest-opponent ring, so a chaser behind the carrier no longer forces a jog.
    /// </summary>
    /// <param name="nearestOppDist">Nearest believed opponent, in metres (the static pressure floor).</param>
    /// <param name="opponentArrivalSeconds">
    /// AIB-01: how soon the local pressure field says the best opponent can arrive at the carrier's own
    /// feet, or −1 when nobody can inside the model's horizon. This is the carry's contact risk now; the
    /// static distance alone let a sprinting presser close from 5 m for free.
    /// </param>
    private CarryChoice ChooseCarry(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 goalXZ,
        Vector3 oppGoalCenter,
        bool inFinalThird,
        float nearestOppDist,
        float opponentArrivalSeconds)
    {
        // A9.6b / ai90 / ai91: outside the final third a winger evaluates both the half-space drive and the
        // touchline channel — EXCEPT when already in the attacking half with a clear outfield lane straight
        // to goal (1v1 / breakaway), where driving directly at goal takes priority over drifting wide.
        Vector2 fallbackForward = new(obs.AttackingDirectionX, 0f);
        Vector2 forwardDir;
        float bestScore;
        float bestSpace;
        bool wingerClearBreakaway = obs.SelfRole == TacticalRole.Winger &&
                                    selfXZ.X * obs.AttackingDirectionX > 10f &&
                                    EvaluateLaneClearance(selfXZ, goalXZ, obs.VisiblePlayers, obs.SelfTeam, excludeGoalkeeper: true) >= 0.75f;
        if (obs.SelfRole == TacticalRole.Winger && !inFinalThird && !wingerClearBreakaway)
        {
            float sideSign = MathF.Sign(selfXZ.Y);
            Vector2 halfSpaceTarget = new(oppGoalCenter.X * 0.85f, sideSign * (_pitch.HalfWidth * 0.50f));
            Vector2 channelTarget = new(oppGoalCenter.X * 0.85f, sideSign * (_pitch.HalfWidth - 4.5f));
            Vector2 halfSpaceDir = SimMath.SafeNormalize(halfSpaceTarget - selfXZ, fallbackForward);
            Vector2 channelDir = SimMath.SafeNormalize(channelTarget - selfXZ, fallbackForward);
            float halfSpaceScore = ScoreCarryDirection(obs, selfXZ, halfSpaceDir, out float halfSpaceRoom);
            float channelScore = ScoreCarryDirection(obs, selfXZ, channelDir, out float channelRoom);
            if (channelScore > halfSpaceScore)
            {
                forwardDir = channelDir;
                bestScore = channelScore;
                bestSpace = channelRoom;
            }
            else
            {
                forwardDir = halfSpaceDir;
                bestScore = halfSpaceScore;
                bestSpace = halfSpaceRoom;
            }
        }
        else
        {
            forwardDir = SimMath.SafeNormalize(goalXZ - selfXZ, fallbackForward);
            bestScore = ScoreCarryDirection(obs, selfXZ, forwardDir, out bestSpace);
        }

        // A2.4: the one local pressure window per decision is built in GenerateOnBallCandidates (AIB-01 moved
        // it ahead of the pass trigger so the emergency release can read it); every carry direction and the
        // shield action reuse that build.

        Vector2 bestDir = forwardDir;

        // Candidate carries around the forward direction. The old set only looked at open space, so near
        // a touchline the *emptiest* direction was out of the pitch and the AI dutifully carried the ball
        // out of play. Boundary safety and the contact risk are part of the score now.
        // ai79 1.2: when an opponent is within 3.2 m, add ±1.60 rad lateral evasion cuts.
        ReadOnlySpan<float> angles = [-0.45f, 0.45f, -0.85f, 0.85f, -1.25f, 1.25f];
        foreach (float ang in angles)
        {
            Vector2 candidate = RotateXZ(forwardDir, ang);
            float score = ScoreCarryDirection(obs, selfXZ, candidate, out float space);
            if (score > bestScore)
            {
                bestScore = score;
                bestDir = candidate;
                bestSpace = space;
            }
        }

        if (nearestOppDist < 3.2f)
        {
            ReadOnlySpan<float> evadeAngles = [-1.60f, 1.60f];
            foreach (float ang in evadeAngles)
            {
                Vector2 candidate = RotateXZ(forwardDir, ang);
                float score = ScoreCarryDirection(obs, selfXZ, candidate, out float space);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestDir = candidate;
                    bestSpace = space;
                }
            }
        }

        // Keep the carry direction the player already chose unless another is clearly better. Without
        // this a defender standing on the carrier flips the pressure term left and right every tick and
        // the carrier runs on the spot: measured at 0.1 m of travel in two seconds in a 1v1 face-off.
        // ai79 1.2: waive hysteresis whenever the previous carry direction's near corridor becomes blocked.
        if (_hasLastCarryDirection &&
            EvaluateCarryCorridorClearance(obs, selfXZ, _lastCarryDirection) >= 0.5f)
        {
            float previousScore = ScoreCarryDirection(obs, selfXZ, _lastCarryDirection, out float previousSpace);
            if (previousScore >= 0f && previousScore >= bestScore - CarryDirectionHysteresis)
            {
                bestScore = previousScore;
                bestDir = _lastCarryDirection;
                bestSpace = previousSpace;
            }
        }

        _lastCarryDirection = bestDir;
        _hasLastCarryDirection = true;

        // Boxed in (a corner, or pinned on the line): turn back toward the pitch instead of walking
        // straight out of play. A pass or a shot will normally have won the decision by then.
        if (bestScore < 0f)
        {
            bestDir = SimMath.SafeNormalize(
                new Vector2(-selfXZ.X, -selfXZ.Y), new Vector2(-obs.AttackingDirectionX, 0f));
            bestSpace = 0.5f;
        }

        Vector2 carryTarget = new(
            Math.Clamp(selfXZ.X + bestDir.X * 4.5f, -_pitch.HalfLength + CarryLineMargin, _pitch.HalfLength - CarryLineMargin),
            Math.Clamp(selfXZ.Y + bestDir.Y * 4.5f, -_pitch.HalfWidth + CarryLineMargin, _pitch.HalfWidth - CarryLineMargin));
        bestDir = SimMath.SafeNormalize(carryTarget - selfXZ, bestDir);

        float bestCorridorClearance = EvaluateCarryCorridorClearance(obs, selfXZ, bestDir);
        // ai90: directional exit-corridor contest — front/lateral blockers pay full contact risk against the
        // exit point plus the static front-cone floor, while a strictly trailing chaser behind an open forward
        // lane is discounted so a winger with 20 m of open grass drives forward instead of recycling back.
        float closeness = EvaluateCarryExitContest(
            obs, selfXZ, bestDir, bestCorridorClearance, bestSpace,
            out bool hasImminentExitBlocker, out bool onlyTrailingPressure);
        if (hasImminentExitBlocker)
            CarrierUnderImminentContact = true;
        else if (onlyTrailingPressure)
            CarrierUnderImminentContact = false;

        int closeOppCount28 = CountOpponentsWithin(obs, selfXZ, 2.8f);
        float carryRiskScale = closeOppCount28 >= 2
            ? ActionValueScale.CarryContactRiskCost
            : ActionValueScale.CarrySingleDefenderContactRiskCost;
        float contactRisk = carryRiskScale * closeness;
        float blockedPathPenalty = bestCorridorClearance < 0.5f
            ? ActionValueScale.CarryBlockedPathPenalty * (1f - bestCorridorClearance * 2f)
            : 0f;

        // ai80 / Batch 3 / ai90: a sharp (>= 60 deg) pivot under close pressure (< 3.0 m) costs time unless
        // the carrier is turning away from purely trailing pressure into a clear forward corridor.
        if (nearestOppDist < 3.0f && !onlyTrailingPressure)
        {
            Vector2 selfVelXZ = new(obs.SelfVelocity.X, obs.SelfVelocity.Z);
            Vector2 motionRef = selfVelXZ.LengthSquared() > 0.25f
                ? Vector2.Normalize(selfVelXZ)
                : SimMath.SafeNormalize(obs.SelfFacingXZ, bestDir);
            float turnDot = Vector2.Dot(motionRef, bestDir);
            if (turnDot < 0.50f)
            {
                float prox01 = Math.Clamp((3.0f - nearestOppDist) / 1.5f, 0f, 1f);
                float turnSeverity01 = Math.Clamp((0.50f - turnDot) / 0.80f, 0f, 1f);
                float skillPivotScale = closeOppCount28 <= 1
                    ? Math.Clamp(1.0f - 0.45f * Math.Clamp((obs.SelfAttributes.Dribbling01 - 0.65f) / 0.30f, 0f, 1f), 0.55f, 1.0f)
                    : 1.0f;
                blockedPathPenalty += 0.20f * prox01 * turnSeverity01 * skillPivotScale;
            }
        }

        // The ball sits just ahead of the feet, so being pinned on the line is also a reason to release
        // it: a pass out of the pressure is worth more than another carry into the line.
        float lineMargin = MathF.Min(
            _pitch.HalfLength - MathF.Abs(ballXZ.X),
            _pitch.HalfWidth - MathF.Abs(ballXZ.Y));
        float linePressure = Math.Clamp(1f - lineMargin / 3.0f, 0f, 1f);

        // AIB-07b (audit 2026-11-23, finding 1): the ground ahead is worth more than the ground underfoot.
        // The term is the *change in shot value* the carry's own 4.5 m target would produce, paid once in the
        // gain and only while that ground is actually open — nobody can arrive at the carrier inside the
        // contact window, and nobody can reach the target inside CarryAdvancePathArrivalSeconds. Closed
        // ground pays exactly zero: the contact risk below stays the only pressure deduction, so this is a
        // prospect that does not exist under pressure, never a second discount of the same risk. It is not
        // in ScoreCarryDirection on purpose — the direction fixtures and the sprint decision are about the
        // physical space, and the advance is about what the space is worth.
        //
        // 2026-11-24 owner-review correction (AIB-07b): the first cut paid the prospect on a hardcoded
        // 100 %-open shooting lane and switched it on in one 0.65 step at ShotRangeMeters, so a compact
        // block between the carry target and goal was free and one metre of forward movement could flip a
        // release into a ball-hog. The prospect is now (a) multiplied by the real outfield lane clearance
        // from the carry target to the goal — keeper excluded, the AIB-05 convention for a shot lane — so a
        // block in front of the target collapses it, and (b) faded in over CarryAdvanceRampMeters, so it
        // grows as the carrier enters shooting range instead of stepping on. The ramp is read from the
        // carrier's distance now, like the old gate, and it is exactly 0 beyond ShotRangeMeters.
        float advanceProspect = 0f;
        float distanceToGoalNow = Vector2.Distance(selfXZ, goalXZ);
        float shotRangeRamp01 = Math.Clamp(
            (ActionValueScale.ShotRangeMeters - distanceToGoalNow) / ActionValueScale.CarryAdvanceRampMeters,
            0f, 1f);
        bool carryOriginOpen = bestSpace >= ActionValueScale.CarryAdvanceMinSpace01 &&
                               ((onlyTrailingPressure && !hasImminentExitBlocker) ||
                                opponentArrivalSeconds < 0f ||
                                opponentArrivalSeconds >= ActionValueScale.ContactRiskArrivalSeconds);
        float targetArrival = carryOriginOpen
            ? _pressure.Read(carryTarget, out _).OpponentArrivalSeconds
            : 0f;
        bool carryTargetOpen = carryOriginOpen &&
                               (targetArrival < 0f || targetArrival >= ActionValueScale.CarryAdvancePathArrivalSeconds);
        if (shotRangeRamp01 > 0f && carryTargetOpen)
        {
            // The prospect is priced on the pitch's real goal geometry: it asks "what would this ground
            // be worth", not "what would this shot do", so it must not re-price the shot's keeper a
            // second time. The lane is the exception and it is outfield-only: a wall of bodies between
            // the target and the goal is what the ground is worth, and the keeper is not part of it.
            float laneClearance01 = EvaluateLaneClearance(
                carryTarget, goalXZ, obs.VisiblePlayers, obs.SelfTeam, excludeGoalkeeper: true);
            float shotValueGain = ActionValueScale.ShotValue(
                    Vector2.Distance(carryTarget, goalXZ), 1f,
                    GoalMouthAngleDegrees(carryTarget, oppGoalCenter))
                - ActionValueScale.ShotValue(
                    distanceToGoalNow, 1f,
                    GoalMouthAngleDegrees(selfXZ, oppGoalCenter));
            advanceProspect = ActionValueScale.CarryAdvanceValue
                              * laneClearance01
                              * shotRangeRamp01
                              * Math.Clamp(shotValueGain / ActionValueScale.CarryAdvanceReferenceUnits, 0f, 1f);
        }

        // ai93: outside ShotRangeMeters, advanceProspect is zero while passes evaluate 15–25 m ahead.
        // Measure clear forward runway along the chosen carry direction in the attacking half so an
        // unblocked carrier with open grass ahead drives into space instead of dumping sideways/backwards
        // to a wing or support outlet (never overriding a live one-two return contract).
        float myProjX = selfXZ.X * obs.AttackingDirectionX;
        float attackingHalfRamp01 = Math.Clamp(
            (myProjX - ActionValueScale.CarryOpenRunwayAttackingRampStartMeters) /
            (ActionValueScale.CarryOpenRunwayAttackingRampEndMeters - ActionValueScale.CarryOpenRunwayAttackingRampStartMeters),
            0f, 1f);
        float openRunway01 = 0f;
        bool runwayOriginOpen = bestSpace >= 0.45f &&
                                ((onlyTrailingPressure && !hasImminentExitBlocker) ||
                                 opponentArrivalSeconds < 0f ||
                                 opponentArrivalSeconds >= ActionValueScale.ContactRiskArrivalSeconds);
        bool runwayTargetOpen = runwayOriginOpen &&
                                (onlyTrailingPressure ||
                                 _pressure.Read(carryTarget, out _).OpponentArrivalSeconds is < 0f or >= ActionValueScale.CarryAdvancePathArrivalSeconds);
        if (!obs.Combination.IsReceiver &&
            attackingHalfRamp01 > 0f &&
            !hasImminentExitBlocker &&
            bestDir.X * obs.AttackingDirectionX >= 0.45f &&
            bestCorridorClearance >= 0.75f &&
            runwayTargetOpen)
        {
            openRunway01 = MeasureOpenForwardRunway01(obs, selfXZ, bestDir) * attackingHalfRamp01;
        }

        // A4.4: the carry's value lives in ActionValueScale with the unit documented. See the block
        // comment there for why this stays a heuristic curve rather than the probability-weighted shape a
        // pass uses — measured, not assumed.
        //
        // A5.5b: the bonus is the documented one — tempo, a player who drives before the side settles into
        // passing — and being in the final third is no longer an alternative reason to award it. The
        // OR-clause used to hand every final-third carry an unconditional quarter of a scale unit, which is
        // larger than the whole value of a box delivery: measured, it was the difference between the cross
        // scoring 1.09 against a carry of 1.24 and the delivery being the better ball.
        //
        // AIB-01: the early bonus paid for driving into a touch, which is exactly the wrong advice when an
        // opponent is closing on the carrier (report §1: the bonus was +0.25 and the contact penalty at 1.6 m
        // was only 0.27). Only an actual closing run withdraws it: a stationary defender inside the contact
        // window is priced by the arrival-based contact risk and keeps the tempo bonus, because driving past a
        // player who is standing still is exactly what the bonus is for.
        //
        // AIB-12a (audit 2026-11-23, finding 5): the bonus fell 0.25 → 0.10 and the window 0.70 s → 0.35 s
        // (ActionValueScale carries the corrected arithmetic — the audit's own 1.37 decomposition drops to
        // ≈1.22, not to the 0.95–1.05 the audit quoted, and the remaining ordering is meant to be decided by
        // AIB-07b's advance term and by the re-priced pass set, not by a nominal total).
        bool opponentClosing = IsOpponentClosingOnCarrier(
            obs, selfXZ, bestDir, bestCorridorClearance, bestSpace, opponentArrivalSeconds);
        float carryBonus = _timeOnBall < ActionValueScale.CarryEarlySeconds && !opponentClosing && !obs.Combination.IsReceiver
            ? ActionValueScale.CarryEarlyBonus
            : 0f;
        float carryGain = ActionValueScale.CarryBaseValue
                          + ActionValueScale.CarrySpaceBonus * bestSpace
                          + carryBonus
                          // AIB-07b: what the open ground ahead is worth, exactly zero when closed.
                          + advanceProspect
                          - ActionValueScale.CarryLinePenalty * linePressure
                          // A9.6a / ai79 1.3: carrying into a closing or blocking defender costs value.
                          - contactRisk
                          - blockedPathPenalty;
        // Preferences: forward progress (the same one a pass carries) and zone-scaled dribbling tendency.
        float zoneDribbleScale = ZoneDribblePreferenceWeight(myProjX);
        float carryPreference = ActionValueScale.ProgressBonus
                                * Math.Clamp((carryTarget.X - selfXZ.X) * obs.AttackingDirectionX / 20f, -1f, 1f);
        carryPreference += (obs.SelfTendencies.DribblePreference01 - PlayerTendencyBaselines.DribblePreference) * zoneDribbleScale;
        if (openRunway01 > 0f)
        {
            float outsideShotRange = 1f - shotRangeRamp01;
            carryPreference += ActionValueScale.CarryOpenRunwayPreferenceMax * openRunway01 * outsideShotRange;
            if (outsideShotRange > 0f && openRunway01 >= 0.35f && MathF.Abs(selfXZ.Y) <= 20f)
            {
                float goalLaneClearance = EvaluateLaneClearance(
                    selfXZ, goalXZ, obs.VisiblePlayers, obs.SelfTeam, excludeGoalkeeper: true);
                if (goalLaneClearance >= 0.70f)
                {
                    carryPreference += ActionValueScale.CarryOpenRunwayBreakawayBonus
                                       * goalLaneClearance
                                       * openRunway01
                                       * outsideShotRange;
                }
            }
        }
        // ai84 / ai93: outside clear box-entry range, a prolonged solo carry (> 1.25 s) tapers modestly so
        // carriers lift their head to combine instead of dribbling solo into traffic; attenuate when the
        // carrier is genuinely sprinting into a wide-open forward runway with no defender in front.
        if (_timeOnBall > 1.25f && distanceToGoalNow > 17f)
        {
            float soloTaperScale = 1f - openRunway01;
            carryPreference -= 0.20f * soloTaperScale * Math.Clamp((_timeOnBall - 1.25f) / 1.50f, 0f, 1f);
        }
        // A7.2: a team-mate's call is information about the action it is about, paid in the preference slot.
        // A man-on shout makes the turn into the pressure worth less (the carrier cannot see what the caller
        // saw, but he can act on "somebody is on you"); a turn shout makes turning worth a little more.
        if (obs.Calls.Kind == TeamCallKind.ManOn)
        {
            // ai89 / ai90 / ai93: when the carrier already sees that the only nearby threat is strictly
            // trailing and open grass lies ahead (openRunway01 >= 0.35), do not penalize accelerating away
            // into the open lane; otherwise keep the reduced/full ManOn carry penalty for blindside or
            // contested pressure.
            if (!(onlyTrailingPressure && !hasImminentExitBlocker && openRunway01 >= 0.35f))
            {
                bool openForwardCarry = !hasImminentExitBlocker &&
                                        bestDir.X * obs.AttackingDirectionX >= 0.55f &&
                                        bestCorridorClearance >= 0.75f &&
                                        bestSpace >= 0.45f;
                carryPreference -= openForwardCarry
                    ? ActionValueScale.CallCarryPenalty * 0.40f
                    : ActionValueScale.CallCarryPenalty;
            }
        }
        else if (obs.Calls.Kind == TeamCallKind.Turn)
            carryPreference += ActionValueScale.CallTurnCarryBonus;

        float utility = carryGain + carryPreference;
        // AIB-12b (audit 2026-11-23, finding 5): the old gate was `bestSpace > 0.70 && nearestOppDist > 5.0`,
        // so a chaser 5 m behind forced a jog while he sprinted (audit: 8.4 m/s against 6.3 m/s, caught in
        // images 6–7). Sprinting is now about the path ahead, not about how close the nearest body is on any
        // side: the grass must still be open (0.55), no body may be inside tackle reach plus a step (2.40),
        // and the 6 m × 2.2 m corridor the carrier would run through must be clear of anyone who is still
        // there when he arrives.
        bool pathClear = !IsCarryPathBlocked(obs, selfXZ, bestDir);
        bool openForwardSprint = pathClear &&
                                 !hasImminentExitBlocker &&
                                 bestCorridorClearance >= 0.75f &&
                                 bestDir.X * obs.AttackingDirectionX >= 0.45f;
        float sprintContactFloor = (onlyTrailingPressure || openForwardSprint) ? 1.35f : SprintGateContactFloorMeters;
        float sprintSpaceFloor = openForwardSprint ? 0.42f : SprintGateSpaceThreshold01;
        bool sprint = bestSpace > sprintSpaceFloor &&
                      nearestOppDist > sprintContactFloor &&
                      pathClear;
        bool useCloseControl = !sprint &&
                               nearestOppDist >= 1.5f &&
                               nearestOppDist <= 3.4f &&
                               closeOppCount28 <= 1 &&
                               obs.SelfAttributes.Dribbling01 >= 0.68f &&
                               myProjX > -18f;

        return new CarryChoice(
            bestDir, carryTarget, utility, bestSpace, sprint,
            new ValueTerms(1f, carryGain, 0f, carryPreference),
            useCloseControl);
    }

    /// <summary>
    /// ai93: measures how much clear forward grass (0..1, ramping over
    /// <see cref="ActionValueScale.CarryOpenRunwayMinMeters"/>..<see cref="ActionValueScale.CarryOpenRunwayHorizonMeters"/>)
    /// lies along <paramref name="direction"/> inside the pitch boundaries, using only believed outfield opponents.
    /// Allocation-free, deterministic.
    /// </summary>
    private float MeasureOpenForwardRunway01(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 direction)
    {
        float runwayMeters = ActionValueScale.CarryOpenRunwayHorizonMeters;

        // Bound runway by distance to the inner pitch margin along direction so carrying into a line never
        // claims non-existent grass beyond the touchline or goal line.
        float maxX = _pitch.HalfLength - CarryLineMargin;
        float maxZ = _pitch.HalfWidth - CarryLineMargin;
        if (direction.X > 1e-4f)
            runwayMeters = MathF.Min(runwayMeters, (maxX - selfXZ.X) / direction.X);
        else if (direction.X < -1e-4f)
            runwayMeters = MathF.Min(runwayMeters, (-maxX - selfXZ.X) / direction.X);
        if (direction.Y > 1e-4f)
            runwayMeters = MathF.Min(runwayMeters, (maxZ - selfXZ.Y) / direction.Y);
        else if (direction.Y < -1e-4f)
            runwayMeters = MathF.Min(runwayMeters, (-maxZ - selfXZ.Y) / direction.Y);

        if (runwayMeters <= ActionValueScale.CarryOpenRunwayMinMeters)
            return 0f;

        Vector2 perp = new(-direction.Y, direction.X);
        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity opponent = obs.VisiblePlayers[index];
            if (opponent.Team == obs.SelfTeam || opponent.Role == TacticalRole.Goalkeeper) continue;

            Vector2 rel = new(
                opponent.EstimatedPosition.X - selfXZ.X,
                opponent.EstimatedPosition.Z - selfXZ.Y);
            float ahead = Vector2.Dot(rel, direction);
            if (ahead <= 0.5f || ahead >= runwayMeters + 1.5f) continue;

            float lateral = MathF.Abs(Vector2.Dot(rel, perp));
            if (lateral > ActionValueScale.CarryOpenRunwayHalfWidthMeters) continue;

            float clearBeforeOpp = MathF.Max(0f, ahead - 1.5f);
            if (clearBeforeOpp < runwayMeters)
            {
                runwayMeters = clearBeforeOpp;
                if (runwayMeters <= ActionValueScale.CarryOpenRunwayMinMeters)
                    return 0f;
            }
        }

        return Math.Clamp(
            (runwayMeters - ActionValueScale.CarryOpenRunwayMinMeters) /
            (ActionValueScale.CarryOpenRunwayHorizonMeters - ActionValueScale.CarryOpenRunwayMinMeters),
            0f, 1f);
    }

    /// <summary>
    /// ai90: directional exit-corridor contact risk for carrying along <paramref name="bestDir"/>.
    /// Ahead/lateral opponents (<c>align &gt;= -0.10</c>) pay full contact risk against the carrier's exit
    /// point (plus the front-cone static floor). Strictly trailing chasers (<c>align &lt; -0.10</c>) behind
    /// a clear forward corridor who cannot outpace the carrier into the exit are scaled by 0.20x.
    /// Allocation-free, belief-only.
    /// </summary>
    private static float EvaluateCarryExitContest(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 bestDir,
        float bestCorridorClearance,
        float bestSpace,
        out bool hasImminentExitBlocker,
        out bool onlyTrailingPressure)
    {
        hasImminentExitBlocker = false;
        bool clearCorridor = bestCorridorClearance >= 0.75f &&
                             bestSpace >= 0.45f &&
                             bestDir.X * obs.AttackingDirectionX >= 0.35f;
        bool hasAnyThreat = false;
        bool hasNonTrailingThreat = false;
        float maxCloseness = 0f;
        Vector2 selfVelXZ = new(obs.SelfVelocity.X, obs.SelfVelocity.Z);
        float effectiveCarrierSpeed = MathF.Max(
            Vector2.Dot(selfVelXZ, bestDir),
            obs.SelfAttributes.MaxSprintSpeed * 0.72f);

        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity opponent = obs.VisiblePlayers[index];
            if (opponent.Team == obs.SelfTeam) continue;

            Vector2 oppXZ = new(opponent.EstimatedPosition.X, opponent.EstimatedPosition.Z);
            Vector2 toOpp = oppXZ - selfXZ;
            float distSq = toOpp.LengthSquared();
            if (distSq > 7.0f * 7.0f) continue;

            float dist = MathF.Sqrt(distSq);
            Vector2 toOppDir = dist > 1e-4f ? toOpp / dist : bestDir;
            float align = Vector2.Dot(toOppDir, bestDir);

            ReachKinematics oppReach = ReachKinematics.FromEntity(opponent);
            if (align >= -0.10f)
            {
                Vector2 exitProbeXZ = selfXZ + bestDir * MathF.Min(2.4f, dist + 0.8f);
                float arrivalExit = LocalPressureField.EstimateArrivalSeconds(oppReach, exitProbeXZ);
                float arrivalSelf = LocalPressureField.EstimateArrivalSeconds(oppReach, selfXZ);
                float arrival = arrivalExit >= 0f && (arrivalSelf < 0f || arrivalExit < arrivalSelf)
                    ? arrivalExit
                    : arrivalSelf;
                float oppCloseness = ArrivalToCloseness(arrival);

                if (dist < 2.4f && align > 0.45f)
                {
                    hasImminentExitBlocker = true;
                    float staticCloseness = Math.Clamp((2.4f - dist) / 1.1f, 0f, 1f);
                    if (staticCloseness > oppCloseness) oppCloseness = staticCloseness;
                }

                if (oppCloseness > maxCloseness) maxCloseness = oppCloseness;
                bool threatensExit = dist <= 3.5f ||
                                     (arrivalExit >= 0f && arrivalExit < ActionValueScale.ContactRiskArrivalSeconds && align >= 0.10f);
                if (threatensExit)
                {
                    hasAnyThreat = true;
                    hasNonTrailingThreat = true;
                }
            }
            else
            {
                float arrivalSelf = LocalPressureField.EstimateArrivalSeconds(oppReach, selfXZ);
                float oppCloseness = ArrivalToCloseness(arrivalSelf);
                bool canDiscountChaser = false;
                if (clearCorridor)
                {
                    Vector2 oppVelXZ = new(opponent.EstimatedVelocity.X, opponent.EstimatedVelocity.Z);
                    float chaseAdvantage = Vector2.Dot(oppVelXZ, bestDir) - effectiveCarrierSpeed;
                    if (dist >= 1.45f && chaseAdvantage <= 0.5f)
                    {
                        oppCloseness *= 0.20f;
                        canDiscountChaser = true;
                    }
                }

                if (oppCloseness > maxCloseness) maxCloseness = oppCloseness;
                if (dist <= 3.5f || (arrivalSelf >= 0f && arrivalSelf < ActionValueScale.ContactRiskArrivalSeconds))
                {
                    hasAnyThreat = true;
                    if (!canDiscountChaser)
                        hasNonTrailingThreat = true;
                }
            }
        }

        onlyTrailingPressure = clearCorridor && hasAnyThreat && !hasNonTrailingThreat;
        return maxCloseness;
    }

    private static float ArrivalToCloseness(float arrivalSeconds)
    {
        if (arrivalSeconds < 0f || arrivalSeconds >= ActionValueScale.ContactRiskArrivalSeconds)
            return 0f;
        return Math.Clamp(
            (ActionValueScale.ContactRiskArrivalSeconds - arrivalSeconds) /
            (ActionValueScale.ContactRiskArrivalSeconds - ActionValueScale.ContactRiskFullArrivalSeconds),
            0f, 1f);
    }

    /// <summary>
    /// AIB-01 / ai90: true when an opponent that can arrive at the carrier inside
    /// <see cref="ActionValueScale.CarryEarlySuppressArrivalSeconds"/> is also running at him at least
    /// <see cref="ClosingSpeedThresholdMetersPerSecond"/> fast. Strictly trailing chasers behind a clear
    /// open forward corridor do not strip the early-carry tempo bonus.
    /// </summary>
    private static bool IsOpponentClosingOnCarrier(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 bestDir,
        float bestCorridorClearance,
        float bestSpace,
        float opponentArrivalSeconds)
    {
        // Nothing inside the contact window means no withdrawal at all; the field's own estimate is the
        // cheapest guard, so a settled picture does not pay for the per-opponent arrival recomputation.
        if (opponentArrivalSeconds < 0f ||
            opponentArrivalSeconds >= ActionValueScale.CarryEarlySuppressArrivalSeconds)
        {
            return false;
        }

        bool clearCorridor = bestCorridorClearance >= 0.75f &&
                             bestSpace >= 0.45f &&
                             bestDir.X * obs.AttackingDirectionX >= 0.35f;
        Vector2 selfVelXZ = new(obs.SelfVelocity.X, obs.SelfVelocity.Z);
        float effectiveCarrierSpeed = MathF.Max(
            Vector2.Dot(selfVelXZ, bestDir),
            obs.SelfAttributes.MaxSprintSpeed * 0.72f);
        float fastestClose = 0f;
        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity opponent = obs.VisiblePlayers[index];
            if (opponent.Team == obs.SelfTeam) continue;

            Vector2 opponentXZ = new(opponent.EstimatedPosition.X, opponent.EstimatedPosition.Z);
            Vector2 velocityXZ = new(opponent.EstimatedVelocity.X, opponent.EstimatedVelocity.Z);
            if (clearCorridor)
            {
                Vector2 toOpp = opponentXZ - selfXZ;
                float dist = toOpp.Length();
                if (dist >= 1.45f && Vector2.Dot(toOpp / dist, bestDir) < -0.15f &&
                    Vector2.Dot(velocityXZ, bestDir) - effectiveCarrierSpeed <= 0.5f)
                {
                    continue;
                }
            }

            float arrival = LocalPressureField.EstimateArrivalSeconds(
                ReachKinematics.FromEntity(opponent), selfXZ);
            if (arrival < 0f || arrival >= ActionValueScale.CarryEarlySuppressArrivalSeconds) continue;

            Vector2 toCarrier = SimMath.SafeNormalize(selfXZ - opponentXZ, Vector2.Zero);
            float closingSpeed = Vector2.Dot(velocityXZ, toCarrier);
            if (closingSpeed > fastestClose) fastestClose = closingSpeed;
        }

        return fastestClose >= ClosingSpeedThresholdMetersPerSecond;
    }

    /// <summary>
    /// AIB-12b: true when a believed opponent stands in the corridor a sprinting carrier would run through —
    /// up to <see cref="SprintPathHorizonMeters"/> ahead of him and within
    /// <see cref="SprintPathHalfWidthMeters"/> of the chosen direction. Deterministic index loop over the
    /// perceived picture, no allocation.
    ///
    /// The exemptions are the point of the helper: an opponent behind or beside the path
    /// (<c>dot(rel, dir) &lt;= 0</c>), one further than the horizon, one wider than the half-width, and one
    /// genuinely <b>leaving</b> that ground do not stop the sprint. That is what lets the carrier keep the ball
    /// moving at a chaser's own pace instead of dropping to a jog the moment anyone comes within five metres.
    ///
    /// <b>Review correction (2026-11-24):</b> the first cut exempted any body whose velocity along the carry
    /// axis was <c>&lt;= -1 m/s</c> — i.e. one running <i>straight at the carrier</i>. The sign was backwards:
    /// a head-on charge is the most blocking case there is, and it was being treated as "vacating the
    /// corridor", so the carrier sprinted into a tackle. A body vacates the corridor only in the two physical
    /// senses below; along-axis motion towards the carrier can never exempt it. (The relaxed A4 build-up
    /// possession clause is <b>not</b> this bug: measurement keeps that fixture at 260/600 ticks with the sign
    /// fixed, and at 260/600 with the AIB-07b advance term zeroed — the cost is the sprint decision itself; see
    /// <c>CarrierDecisionGateTests</c>.)
    ///
    /// <para><b>Known precision limit (2026-11-24 owner review, note-level).</b> Exemption (a) is a pure speed
    /// test, so a body almost <i>on</i> the carry axis (e.g. 0.05 m off it) drifting sideways at the 1 m/s
    /// threshold is exempt even though he needs (2.2 − 0.05) / 1.0 ≈ 2.2 s to clear the corridor while the
    /// carrier reaches him in a fraction of a second. The exact form would compare the time to clear the
    /// corridor (<c>(SprintPathHalfWidthMeters − |lateral|) / lateral-out speed</c>) with the time to contact
    /// (<c>ahead / max(0, MaxSprintSpeed − along-speed)</c>) and exempt only when he clears first. It is
    /// deferred rather than shipped: it changes behaviour in a rare geometry and `ai59`'s evidence set is the
    /// one under rendered review. Recorded in `docs/KNOWN_ISSUES.md`.</para>
    /// </summary>
    private static bool IsCarryPathBlocked(in FootballerObservation obs, Vector2 selfXZ, Vector2 direction)
    {
        Vector2 perpendicular = new(-direction.Y, direction.X);
        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity opponent = obs.VisiblePlayers[index];
            if (opponent.Team == obs.SelfTeam) continue;

            Vector2 relative = new(opponent.EstimatedPosition.X - selfXZ.X,
                opponent.EstimatedPosition.Z - selfXZ.Y);
            float ahead = Vector2.Dot(relative, direction);
            if (ahead <= 0f) continue;
            if (relative.Length() > SprintPathHorizonMeters) continue;

            float lateral = Vector2.Dot(relative, perpendicular);
            if (MathF.Abs(lateral) > SprintPathHalfWidthMeters) continue;

            Vector2 velocityXZ = new(opponent.EstimatedVelocity.X, opponent.EstimatedVelocity.Z);

            // (a) He is stepping out of the corridor on his own side of the axis: the ground he occupies
            //     now is not the ground he will occupy when the carrier gets there. Signed by which side of
            //     the axis he stands on, so drifting towards the axis is never an escape.
            float lateralSpeed = Vector2.Dot(velocityXZ, perpendicular);
            if (MathF.Sign(lateral) * lateralSpeed >= SprintPathEscapeSpeedMetersPerSecond) continue;

            // (b) He is outrunning the carrier along the carry axis — the gap does not close, so there is no
            //     contact to sprint into. Only a strictly faster body qualifies; a body moving towards the
            //     carrier has a closing speed above the carrier's own and is blocked below.
            if (Vector2.Dot(velocityXZ, direction) >= obs.SelfAttributes.MaxSprintSpeed) continue;

            return true;
        }

        return false;
    }

    /// <summary>Action: carry the ball into the chosen space.</summary>
    private void AddCarryCandidate(in CarryChoice carry, float nearestOppDist)
    {
        // Never apply the 0.72x shielding brake while sprinting into an open forward corridor.
        bool shield = !carry.Sprint && nearestOppDist < 1.85f && !carry.UseCloseControl;
        var command = new FootballerCommand(
            carry.Direction, carry.Direction, carry.Sprint, shield,
            false, false, false, Vector3.Zero, KickIntentType.None, Vector3.UnitX, 0f, 0f)
        {
            DribbleIntent = carry.UseCloseControl
                ? new DribbleIntent(DribbleKind.CloseControl, carry.Direction)
                : DribbleIntent.None
        };

        _lastCandidates.Add(new UtilityCandidate("DriveWithBall", carry.Utility, command)
        {
            TargetXZ = new Vector3(carry.Target.X, 0f, carry.Target.Y),
            Key = new CandidateKey(CandidateKind.Carry, TargetTag: "forward"),
            Terms = carry.Terms
        });
    }

    /// <summary>
    /// Batch 3.2: zone-scaled dribble preference multiplier. Own third suppresses risky carrying/feinting
    /// (0.25x); middle third balances midfield ball progression (0.48x); attacking third unlocks wide and
    /// central 1v1 isolation (0.85x).
    /// </summary>
    private static float ZoneDribblePreferenceWeight(float projX)
    {
        if (projX < -18f) return 0.25f;
        if (projX <= 18f) return 0.48f;
        return 0.85f;
    }

    /// <summary>
    /// Action: take the nearest opponent on using physical dribble moves (feint, knock-on, cut-back, or
    /// close control) priced on <see cref="ActionValueScale.ExpectedValue"/> from belief-only scouting.
    /// </summary>
    private void AddDribbleCandidate(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 goalXZ,
        in CarryChoice carry,
        Vector2 nearestOppXZ,
        float nearestOppDist,
        float opponentArrivalSeconds)
    {
        if (nearestOppDist < 0.8f || nearestOppDist > DribbleRadiusMeters) return;

        if (!TryFindNearestOpponentEntity(obs, selfXZ, out PerceivedEntity primaryOpp, out float primaryDist))
            return;

        // ai91: never stop a clean breakaway to "take on" a goalkeeper from afar or an already-beaten
        // trailing defender chasing from behind. A take-on is for an opponent actually blocking the
        // carrier's path toward goal (or inside an immediate 2.6 m close-quarters duel).
        if (primaryOpp.Role == TacticalRole.Goalkeeper && primaryDist > 4.0f)
            return;

        Vector2 oppXZ = new(primaryOpp.EstimatedPosition.X, primaryOpp.EstimatedPosition.Z);
        Vector2 oppVelXZ = new(primaryOpp.EstimatedVelocity.X, primaryOpp.EstimatedVelocity.Z);
        Vector2 toGoalFromSelf = SimMath.SafeNormalize(goalXZ - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
        Vector2 toOppFromSelf = SimMath.SafeNormalize(oppXZ - selfXZ, toGoalFromSelf);
        if (primaryDist > 2.6f && Vector2.Dot(toOppFromSelf, toGoalFromSelf) <= 0.20f)
            return;

        Vector2 toGoal = SimMath.SafeNormalize(goalXZ - oppXZ, new Vector2(obs.AttackingDirectionX, 0f));
        Vector2 pastTarget = oppXZ + toGoal * DribbleBeyondMeters;
        if (!IsInsidePitch(pastTarget, CarryLineMargin))
        {
            Vector2 insideNudge = new(obs.AttackingDirectionX * 0.5f, -MathF.Sign(selfXZ.Y == 0f ? 1f : selfXZ.Y) * 0.86f);
            pastTarget = selfXZ + SimMath.SafeNormalize(insideNudge, new Vector2(obs.AttackingDirectionX, 0f)) * 3.0f;
            if (!IsInsidePitch(pastTarget, CarryLineMargin)) return;
        }

        Vector2 direction = SimMath.SafeNormalize(pastTarget - selfXZ, carry.Direction);
        float myProjX = selfXZ.X * obs.AttackingDirectionX;

        Vector2 toOpp = SimMath.SafeNormalize(oppXZ - selfXZ, direction);
        Vector2 rightOfOpp = new(-toOpp.Y, toOpp.X);
        // Attack ~37 deg past the defender's hip (not 57 deg sideways) so a winning feint or knock-on
        // bursts past the defender toward goal instead of drifting laterally in front of him.
        Vector2 leftExitDir = SimMath.SafeNormalize(toOpp * 0.80f - rightOfOpp * 0.60f, direction);
        Vector2 rightExitDir = SimMath.SafeNormalize(toOpp * 0.80f + rightOfOpp * 0.60f, direction);
        float leftScore = ScoreCarryDirection(obs, selfXZ, leftExitDir, out float leftSpace);
        float rightScore = ScoreCarryDirection(obs, selfXZ, rightExitDir, out float rightSpace);

        bool inCloseOneVOne = primaryDist >= 1.3f && primaryDist <= 4.6f && Vector2.Dot(toOpp, toGoal) > -0.25f;
        if (!inCloseOneVOne && Vector2.Dot(direction, carry.Direction) > DribbleDistinctDirectionDot)
            return;

        float straightScore = ScoreCarryDirection(obs, selfXZ, direction, out float straightSpace);
        Vector2 bestExitDir = direction;
        float space = straightSpace;
        float bestExitScore = straightScore;
        bool chosenRightExit = rightScore >= leftScore;
        if (inCloseOneVOne)
        {
            float sideBestScore = chosenRightExit ? rightScore : leftScore;
            if (sideBestScore > bestExitScore)
            {
                bestExitScore = sideBestScore;
                bestExitDir = chosenRightExit ? rightExitDir : leftExitDir;
                space = chosenRightExit ? rightSpace : leftSpace;
                pastTarget = selfXZ + bestExitDir * MathF.Min(DribbleBeyondMeters + 1.2f, 4.5f);
            }
        }
        if (bestExitScore < 0f && !inCloseOneVOne) return;

        // ai91: if the carrier already has a clear sprinting carry toward goal, do not let a sideways or
        // backward CloseControl take-on hijack the breakaway and slow him down into a tackle.
        if (carry.Sprint &&
            carry.Space >= 0.55f &&
            Vector2.Dot(carry.Direction, toGoalFromSelf) >= 0.50f &&
            Vector2.Dot(bestExitDir, toGoalFromSelf) < 0.25f)
        {
            return;
        }

        // Count goal-side cover defenders within 5.0 m of the primary defender, any second presser
        // within 3.8 m of the carrier (2v1 sandwich), or any cover defender directly blocking the
        // chosen exit corridor within 7.5 m (doubled up => shield/pass instead of suicide dribble).
        int coverCount = 0;
        Vector2 exitRight = new(-bestExitDir.Y, bestExitDir.X);
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity other = obs.VisiblePlayers[i];
            if (other.Team == obs.SelfTeam || other.PlayerId == primaryOpp.PlayerId || other.Role == TacticalRole.Goalkeeper)
                continue;
            Vector2 otherXZ = new(other.EstimatedPosition.X, other.EstimatedPosition.Z);
            Vector2 relSelf = otherXZ - selfXZ;
            bool closeSecondPresser = relSelf.LengthSquared() <= 3.8f * 3.8f;
            bool goalSideCover = Vector2.Distance(otherXZ, oppXZ) <= 5.0f &&
                                 Vector2.Dot(relSelf, toGoal) >= Vector2.Dot(oppXZ - selfXZ, toGoal) - 1.0f;
            float exitAhead = Vector2.Dot(relSelf, bestExitDir);
            float exitLateral = MathF.Abs(Vector2.Dot(relSelf, exitRight));
            bool exitBlocker = exitAhead > 0.5f && exitAhead <= 7.5f && exitLateral <= 2.2f;
            if (closeSecondPresser || goalSideCover || exitBlocker)
                coverCount++;
        }

        // If sandwiched (coverCount >= 1) at point-blank range with no clear exit corridor, do not offer
        // a take-on straight into the defenders: shield, evade carry, or release the ball instead.
        if (coverCount >= 1 &&
            primaryDist < 1.65f &&
            EvaluateCarryCorridorClearance(obs, selfXZ, bestExitDir) < 0.30f)
        {
            return;
        }

        // Belief-only pBeat (0.18..0.85): scouted Capability matchup, momentum vulnerability, cover count.
        CapabilityEstimate oppCap = primaryOpp.Capability;
        float skillDelta = (obs.SelfAttributes.Dribbling01 - oppCap.Tackling01) * 0.70f
                           + (obs.SelfAttributes.MaxSprintSpeed - oppCap.MaxSprintSpeed) * 0.04f
                           + (obs.SelfAttributes.AgilityTurnRate - oppCap.AgilityTurnRate) * 0.025f;

        Vector2 dirOppToSelf = SimMath.SafeNormalize(selfXZ - oppXZ, -toOpp);
        float closingSpeed = Vector2.Dot(oppVelXZ, dirOppToSelf);
        float oppSpeed = oppVelXZ.Length();
        float momentumAdj = 0f;
        if (closingSpeed > 4.0f && coverCount == 0)
            momentumAdj = Math.Clamp(0.10f + (closingSpeed - 4.0f) * 0.025f, 0.10f, 0.15f);
        else if (closingSpeed < 1.2f && oppSpeed < 2.5f)
            momentumAdj = -0.08f;

        float closeStaticPenalty = primaryDist < 1.75f && closingSpeed < 3.0f
            ? Math.Clamp((1.75f - primaryDist) * 0.18f, 0f, 0.14f)
            : 0f;

        float pBeat = Math.Clamp(
            0.58f + skillDelta + momentumAdj - coverCount * ActionValueScale.TakeOnCoverPenalty - closeStaticPenalty,
            0.18f, 0.85f);

        float attackingThird01 = Math.Clamp((myProjX - 10f) / 26f, 0f, 1f);
        float wideIsolation01 = Math.Clamp((MathF.Abs(selfXZ.Y) - 10f) / 16f, 0f, 1f);
        float zoneReward = ActionValueScale.TakeOnZoneRewardMax *
                           Math.Clamp(attackingThird01 * 0.80f + attackingThird01 * wideIsolation01 * 0.25f, 0f, 1f);

        float beatGain = ActionValueScale.TakeOnRetentionBase
                         + ActionValueScale.TakeOnBeatSpaceGain * Math.Clamp(space, 0f, 1f)
                         + zoneReward;
        float lossCost = ActionValueScale.LossCost(myProjX);

        float zoneDribbleScale = ZoneDribblePreferenceWeight(myProjX);
        float takeOnPreference = (obs.SelfTendencies.DribblePreference01 - PlayerTendencyBaselines.DribblePreference) * zoneDribbleScale;
        if (obs.Calls.Kind == TeamCallKind.ManOn)
            takeOnPreference -= ActionValueScale.CallTakeOnPenalty;

        float utility = ActionValueScale.ExpectedValue(pBeat, beatGain, lossCost) + takeOnPreference;

        float touchlineMargin = _pitch.HalfWidth - MathF.Abs(selfXZ.Y);
        float bylineMargin = _pitch.HalfLength - myProjX;
        bool wideOrFast = MathF.Abs(selfXZ.Y) >= 10f || obs.SelfAttributes.MaxSprintSpeed >= 8.4f;
        bool openGrassForKnockOn = wideOrFast &&
                                   primaryDist >= 1.6f &&
                                   space >= 0.52f &&
                                   coverCount == 0 &&
                                   HasOpenGrassBeyond(obs, selfXZ, bestExitDir, 7.5f, primaryOpp.PlayerId);

        DribbleIntent dribbleIntent;
        bool sprintOnMove = false;
        Vector2 selfVelXZ = new(obs.SelfVelocity.X, obs.SelfVelocity.Z);
        Vector2 selfForward = selfVelXZ.LengthSquared() > 0.64f
            ? Vector2.Normalize(selfVelXZ)
            : SimMath.SafeNormalize(obs.SelfFacingXZ, bestExitDir);
        Vector2 cutBackDir = SimMath.SafeNormalize(
            new Vector2(-obs.AttackingDirectionX * 0.70f, -MathF.Sign(selfXZ.Y == 0f ? 1f : selfXZ.Y) * 0.70f),
            -toOpp);
        bool validCutBack = (touchlineMargin <= 4.5f || bylineMargin <= 5.5f) &&
                            primaryDist >= 1.4f && primaryDist <= 4.2f &&
                            closingSpeed > 0.3f &&
                            Vector2.Dot(cutBackDir, selfForward) < 0.10f &&
                            IsInsidePitch(selfXZ + cutBackDir * 3.0f, CarryLineMargin) &&
                            ScoreCarryDirection(obs, selfXZ, cutBackDir, out float cutBackSpace) >= 0f &&
                            cutBackSpace >= 0.35f;

        if (validCutBack)
        {
            dribbleIntent = new DribbleIntent(DribbleKind.CutBack, cutBackDir);
            bestExitDir = cutBackDir;
        }
        else if (openGrassForKnockOn)
        {
            dribbleIntent = new DribbleIntent(DribbleKind.KnockOn, bestExitDir);
            sprintOnMove = true;
        }
        else if (coverCount == 0 && primaryDist >= 1.4f && primaryDist <= 4.2f)
        {
            DribbleKind feintKind = chosenRightExit ? DribbleKind.BodyFeintLeft : DribbleKind.BodyFeintRight;
            dribbleIntent = new DribbleIntent(feintKind, bestExitDir);
            // StepPlayerLocomotion already checks speed during Sell (0.78x); sprinting lets the carrier
            // explode out of the exit lane and leave a beaten/jockeying defender behind.
            sprintOnMove = space >= 0.45f;
        }
        else
        {
            dribbleIntent = new DribbleIntent(DribbleKind.CloseControl, bestExitDir);
        }

        var command = new FootballerCommand(
            bestExitDir, bestExitDir, sprintOnMove, false,
            false, false, false, Vector3.Zero, KickIntentType.None, Vector3.UnitX, 0f, 0f)
        {
            DribbleIntent = dribbleIntent
        };

        _lastCandidates.Add(new UtilityCandidate("TakeOnDefender", utility, command)
        {
            TargetXZ = new Vector3(pastTarget.X, 0f, pastTarget.Y),
            Key = new CandidateKey(CandidateKind.Dribble, TargetTag: "beat"),
            Terms = new ValueTerms(pBeat, beatGain, lossCost, takeOnPreference)
        });
    }

    private static bool TryFindNearestOpponentEntity(
        in FootballerObservation obs,
        Vector2 selfXZ,
        out PerceivedEntity nearest,
        out float nearestDist)
    {
        nearest = default;
        nearestDist = float.MaxValue;
        bool found = false;
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity p = obs.VisiblePlayers[i];
            if (p.Team == obs.SelfTeam) continue;
            float d = Vector2.Distance(selfXZ, new Vector2(p.EstimatedPosition.X, p.EstimatedPosition.Z));
            if (d < nearestDist)
            {
                nearestDist = d;
                nearest = p;
                found = true;
            }
        }
        return found;
    }

    private bool HasOpenGrassBeyond(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 dir,
        float requiredMeters,
        int excludeOpponentId = 0)
    {
        Vector2 endPoint = selfXZ + dir * requiredMeters;
        if (!IsInsidePitch(endPoint, 2.0f)) return false;

        Vector2 perp = new(-dir.Y, dir.X);
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity p = obs.VisiblePlayers[i];
            if (p.Team == obs.SelfTeam || p.PlayerId == excludeOpponentId) continue;
            Vector2 rel = new(p.EstimatedPosition.X - selfXZ.X, p.EstimatedPosition.Z - selfXZ.Y);
            float along = Vector2.Dot(rel, dir);
            if (along < 3.5f || along > requiredMeters + 2.0f) continue;
            if (MathF.Abs(Vector2.Dot(rel, perp)) < 3.0f)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Action: shield the ball. The body goes between the ball and the nearest opponent and the carrier
    /// waits for an option instead of forcing one. Bounded in time on purpose: an action that always
    /// keeps the ball would otherwise beat every risky pass forever and the side would stand still. Its
    /// value is a carry that goes nowhere: high retention, no progression.
    /// </summary>
    private void AddShieldCandidate(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 nearestOppXZ,
        float nearestOppDist)
    {
        if (nearestOppDist > ShieldRadiusMeters) return;
        if (_timeOnBall > ShieldMaxTimeOnBall) return;

        Vector2 away = SimMath.SafeNormalize(selfXZ - nearestOppXZ, new Vector2(obs.AttackingDirectionX, 0f));
        Vector2 hold = IsInsidePitch(selfXZ + away * 1.5f, 0.6f) ? away * 0.35f : Vector2.Zero;

        float crowding = 1f - nearestOppDist / ShieldRadiusMeters;
        float patience = 1f - Math.Clamp(_timeOnBall / ShieldMaxTimeOnBall, 0f, 1f);

        // Batch 3.2 / ai88: back-to-goal / hold-up lift when a single defender is behind the carrier's body.
        Vector2 dirToOpp = SimMath.SafeNormalize(nearestOppXZ - selfXZ, -obs.SelfFacingXZ);
        float approachDot = Vector2.Dot(SimMath.SafeNormalize(obs.SelfFacingXZ, new Vector2(obs.AttackingDirectionX, 0f)), dirToOpp);
        bool singleRearDefender = approachDot < -0.25f && !CarrierUnderDoublePress;
        float rearHoldUpBonus = singleRearDefender
            ? ActionValueScale.ShieldRearHoldUpBonus + ActionValueScale.ShieldRearCrowdingBonus * crowding
            : 0f;

        float patienceWeight = CarrierUnderDoublePress
            ? ActionValueScale.ShieldPatienceBonus * 0.5f
            : ActionValueScale.ShieldPatienceBonus;

        float utility = ActionValueScale.ShieldBaseValue
                        + ActionValueScale.ShieldCrowdingBonus * crowding
                        + patienceWeight * patience
                        + rearHoldUpBonus;
        // A7.2 / ai88: "man on" raises shielding against a single defender, but under a double press the
        // carrier should release into an open pass rather than lock into hold-up until dispossessed.
        float callPreference = obs.Calls.Kind == TeamCallKind.ManOn
            ? (CarrierUnderDoublePress ? 0.40f * ActionValueScale.CallShieldBonus : ActionValueScale.CallShieldBonus)
            : 0f;

        var command = new FootballerCommand(
            hold, away, false, true, false, false, false, Vector3.Zero,
            KickIntentType.None, Vector3.UnitX, 0f, 0f);

        _lastCandidates.Add(new UtilityCandidate("ShieldBall", utility + callPreference, command)
        {
            Key = new CandidateKey(CandidateKind.Shield, TargetTag: "pressure"),
            Terms = new ValueTerms(1f, utility, 0f, callPreference)
        });
    }

}
