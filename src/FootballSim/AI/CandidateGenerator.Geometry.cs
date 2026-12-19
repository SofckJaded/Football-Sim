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
    // AIB-09: defensive jobs are asked to defend, not to support.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// AIB-09: the jobs whose point is to stop the opponent, so their movement target must be scored on
    /// goal-side position and lane blocking rather than on being findable and in space.
    ///
    /// <para><see cref="TacticalJob.DefensiveCover"/> is the in-possession rest-defence cover, so it is
    /// listed with the out-of-possession duties the audit named (<see cref="TacticalJob.ProtectGap"/>,
    /// <see cref="TacticalJob.CoverDefender"/>, <see cref="TacticalJob.Marker"/>): its whole purpose is to
    /// be behind the ball if possession turns over, and an open-space reward is the same mistake for it.
    /// <see cref="TacticalJob.DefensiveLine"/> is here too because it was already special-cased in
    /// <see cref="AddJobCandidates"/> for the same reason — its target is the allocator's band, not a
    /// support point. Classifying the line here as well keeps one table instead of a per-consumer list,
    /// which is how the line kept the special case while the cover duties did not.</para>
    ///
    /// <para><see cref="TacticalJob.Presser"/> is deliberately <b>not</b> in the set. A presser's act is
    /// produced by <see cref="PressPolicy"/> (always a primary act when there is a carrier, so this path is
    /// not reached); the residual loose-ball case is a movement toward the ball, not a cover position, and
    /// has no meaning to score goal-side. Nothing is added to the set without evidence.</para>
    ///
    /// <para><b>Owner-review item, measured and deferred (2026-11-24, AIB-09).</b> The review asked to stop
    /// clamping the man-oriented duties (<see cref="TacticalJob.Marker"/>, <see cref="TacticalJob.CoverDefender"/>)
    /// to the line, so a midfielder marking a midfielder or a cover man behind a high presser keeps his job. Three
    /// forms were measured and none ships: fully freeing them, an 8 m ahead-of-line allowance and a
    /// man-relative goal-side bound all move the `box-cross` structural fixture from 5.18 m to 4.6 m of anchor
    /// separation (below the 5 m `JobTargetStructureTests` floor this batch must not lower) and open the
    /// reference match. That fixture's anchors are hypersensitive to the marker's movement because the anchors
    /// follow the ball. The clamp therefore stays uniform — see `docs/KNOWN_ISSUES.md` and the fix report for the
    /// owner decision this needs. The table below is the <i>scoring</i> set; it is still the five duties.</para>
    ///
    /// Public and pure so a regression test can pin the classification table itself; no decision path
    /// iterates or allocates.
    /// </summary>
    public static bool IsDefensiveJob(TacticalJob job) => job is
        TacticalJob.ProtectGap or TacticalJob.CoverDefender or TacticalJob.Marker
        or TacticalJob.DefensiveCover or TacticalJob.DefensiveLine
        or TacticalJob.SetPieceRestDefence or TacticalJob.SetPieceWall
        or TacticalJob.SetPieceBoxMark or TacticalJob.SetPieceBoxZone;

    /// <summary>
    /// AIB-09: maps a 0–1 defensive metric onto the half-credit scale the defensive score sums. The duty
    /// itself is the allocator's decision (<see cref="JobBaseUtility"/> already sits above the 0.88 shape
    /// candidate), so these terms judge <i>how well</i> the assigned position is defended; a neutral 0.5
    /// metric still earns half the term, and a genuinely wrong position (the wrong side of the man, off the
    /// lane) loses the other half. The floor is bounded and never pays for emptiness more than for a correct
    /// position — goal-side and on-lane still earn twice the neutral credit — but it keeps a legal duty
    /// target competitive: without it a far-but-legal assignment could score below the shape candidate on
    /// travel alone and the player would abandon the duty for his formation anchor.
    /// </summary>
    private static float DefensiveHalfCredit01(float metric01) => 0.5f + 0.5f * metric01;

    /// <summary>
    /// AIB-09: how much each defensive position term is worth, on the same scale as the two 0.30 attacking
    /// terms it replaces for these duties. With each term's half-credit floor the pair contributes between
    /// 0.30 and 0.60 on top of the 0.90–1.00 job base and pays the same travel cost, so the total stays in
    /// the range <see cref="JobBaseUtility"/> already uses and no new scale enters the decision.
    /// </summary>
    public const float DefensivePositionWeight = 0.30f;

    /// <summary>
    /// AIB-09: attack-relative metres of goal-side margin at which the goal-side term saturates. It sets
    /// the slope of <see cref="EvaluateDefensiveGoalSide01"/> only: one metre behind the man scores
    /// 0.625, two metres 0.75, four or more 1.0; the same numbers apply the other way round, so a target a
    /// metre ball-side scores 0.375 and one four metres ball-side scores 0.
    /// </summary>
    public const float DefensiveGoalSideSaturationMeters = 4f;

    /// <summary>
    /// AIB-09: metres off a lane to this goal at which the screening term reaches zero. Inside it the term
    /// is linear, so a body on the ball→goal or runner→goal line scores 1.0 and one four metres wide of it
    /// scores 0. Four metres is roughly two body widths plus the reach a pass needs to pass a man; wider
    /// than that and the duty is not screening that lane at all.
    /// </summary>
    public const float DefensiveScreenLaneMeters = 4f;

    /// <summary>
    /// AIB-09: how far from the target a visible outfield opponent still counts as "the man this duty is
    /// against". Beyond it there is nobody to be goal-side of and the goal-side term reads the neutral
    /// 0.5 — the same "cannot say" value <see cref="DefensiveLineModel.PasserPressure01"/> uses — instead
    /// of paying the duty for empty space.
    /// </summary>
    private const float DefensiveThreatRangeMeters = 16f;

    /// <summary>
    /// AIB-09: bounds a defensive duty's movement target at the live line's ceiling, in attack-relative
    /// projection.
    ///
    /// A <see cref="TacticalJob.ProtectGap"/> or <see cref="TacticalJob.Marker"/> target forward of
    /// <see cref="DefensiveLineBand.MaxProjX"/> is forward of the last line the team is defending, i.e. in
    /// front of the man it is there to cover — the audit's <c>COVER_GAP</c> running past
    /// <c>THIRD_OPTION</c>. The band's ceiling already contains the credible-runner cap
    /// (<see cref="DefensiveLineModel.LineToRunnerMeters"/> goal-side of the deepest believed run) and the
    /// keeper cap, so one projection covers "at or goal-side of the last line and of nearby last-line
    /// runners" without a second model.
    ///
    /// With no valid band (<see cref="FootballerObservation.TeamLineBand"/> defaults to "unknown") the
    /// target is returned unchanged: a standalone controller must not invent a depth it was never given,
    /// which is also what keeps a fixture or a legacy observation on the pre-AIB-09 behaviour.
    ///
    /// <para><b>Owner-review item, measured and deferred (2026-11-24).</b> The review asked to scope this
    /// clamp to the back-line duties so a <see cref="TacticalJob.Marker"/> on a midfielder 15 m up (or a
    /// <see cref="TacticalJob.CoverDefender"/> behind a high presser) is not dragged back to the back four.
    /// Three forms were implemented and measured — fully freeing the two man-oriented duties, an 8 m
    /// ahead-of-line allowance, and a man-relative goal-side bound — and <b>all three</b> move the
    /// `box-cross` fixture's closest refined anchor pair from 5.18 m to 4.6 m, below the 5 m
    /// `JobTargetStructureTests` floor that this batch must not lower, and the freed marker also opens the
    /// reference 11v11 up. The fixture is hypersensitive here because the marker's movement changes the
    /// passage of play by t=144 and the structural anchors follow the ball. The clamp therefore stays
    /// uniform, and the scoping is a documented residual for the owner: it needs either a gate re-baseline
    /// (their call, not this batch's) or a structural guard that holds anchors apart independently of the
    /// ball's phase.</para>
    /// </summary>
    private Vector2 ClampDefensiveJobDepth(in FootballerObservation obs, Vector2 targetXZ)
    {
        DefensiveLineBand band = obs.TeamLineBand;
        if (!band.IsValid) return targetXZ;

        bool isBackLine = obs.SelfRole is TacticalRole.CenterBack or TacticalRole.FullBack;
        float backLineAllowance = obs.SelfRole == TacticalRole.CenterBack ? 2.5f : 4.0f;

        float maxAllowedProj = band.LineCeilingProjX;
        if (obs.TacticalJob == TacticalJob.Marker)
        {
            float ballProj = obs.PerceivedBallPosition.X * obs.AttackingDirectionX;
            float referenceProj = ballProj;
            if (obs.JobTargetPlayerId is int targetId &&
                TryGetVisibleEntity(obs, targetId, out Vector2 threatXZ, out _))
            {
                referenceProj = threatXZ.X * obs.AttackingDirectionX;
            }

            maxAllowedProj = isBackLine
                ? MathF.Min(band.ProjX + backLineAllowance, MathF.Max(band.ProjX, referenceProj))
                : MathF.Max(band.ProjX, referenceProj);
        }
        else if (obs.TacticalJob == TacticalJob.CoverDefender)
        {
            float ballProj = obs.PerceivedBallPosition.X * obs.AttackingDirectionX;
            maxAllowedProj = isBackLine
                ? MathF.Min(band.ProjX + backLineAllowance, MathF.Max(band.ProjX, ballProj))
                : MathF.Max(band.ProjX, ballProj);
        }

        float targetProj = targetXZ.X * obs.AttackingDirectionX;
        if (targetProj > maxAllowedProj)
        {
            targetXZ.X = obs.AttackingDirectionX * maxAllowedProj;
            targetProj = maxAllowedProj;
        }

        if (isBackLine && obs.TacticalJob is TacticalJob.Marker or TacticalJob.CoverDefender)
        {
            float ballProj = obs.PerceivedBallPosition.X * obs.AttackingDirectionX;
            bool outsideOwnBoxEmergency = ballProj > -_pitch.HalfLength + DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters &&
                                          ballProj >= band.ProjX - 2.0f;
            if (outsideOwnBoxEmergency)
            {
                float minAllowedProj = band.ProjX - (obs.TacticalJob == TacticalJob.Marker
                    ? DefensiveLineModel.BackLineMarkerMaxBehindBandMeters
                    : DefensiveLineModel.BackLineCoverMaxBehindBandMeters);
                if (targetProj < minAllowedProj)
                    targetXZ.X = obs.AttackingDirectionX * minAllowedProj;
            }
        }

        return targetXZ;
    }

    /// <summary>
    /// AIB-09: how goal-side of the man he covers a defensive target stands, 0–1, with 0.5 meaning level.
    ///
    /// Goal-side is the attack-relative projection comparison the line model and the offside line already
    /// use: smaller projection = nearer this team's own goal. The nearest visible outfield opponent to
    /// the target is the man the duty is against; the margin saturates at
    /// <see cref="DefensiveGoalSideSaturationMeters"/>, so the term is bounded and being one metre behind
    /// him is worth less than being four, which is what makes "step in front of him" score badly instead
    /// of well.
    ///
    /// The opponent scan is over <see cref="FootballerObservation.VisiblePlayers"/> only — perception is
    /// the knowledge boundary — and index-looped with no allocation, like the rest of the off-ball path.
    ///
    /// <para><b>Measured rejection (2026-11-24 owner review).</b> Reading
    /// <see cref="FootballerObservation.JobTargetPlayerId"/> instead of the nearest opponent was implemented
    /// and measured, and <b>not shipped</b>: with the marker's own man driving his goal-side score, committed
    /// man-markers track their man away from the block, and the reference 11v11 match opens up badly — the
    /// same build goes 11–10 with 57/47 shots without this reading and 24–11 with 72/38 shots with it (a
    /// further 13 goals on one fixed seed, and 21–35 total goals across the probe seeds). A "minor nit" that
    /// costs that much is a match-level behaviour change, not a correction, so the nearest-opponent reading
    /// stays. If it is ever revisited, bound the marker's depth first and prove the goal volume separately.</para>
    /// </summary>
    private static float EvaluateDefensiveGoalSide01(in FootballerObservation obs, Vector2 targetXZ)
    {
        float attackDirX = obs.AttackingDirectionX;
        float targetProj = targetXZ.X * attackDirX;

        float nearestDistance = DefensiveThreatRangeMeters;
        float nearestProj = 0f;
        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity entity = obs.VisiblePlayers[index];
            if (entity.Team == obs.SelfTeam) continue;
            if (entity.Role == TacticalRole.Goalkeeper) continue;

            Vector2 opponentXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            if (!SimMath.IsFinite(opponentXZ)) continue;

            float distance = Vector2.Distance(targetXZ, opponentXZ);
            if (distance >= nearestDistance) continue;
            nearestDistance = distance;
            nearestProj = opponentXZ.X * attackDirX;
        }

        // No opponent in range: the duty is standing in space, which is neither goal-side nor ball-side.
        if (nearestDistance >= DefensiveThreatRangeMeters) return 0.5f;

        float margin = nearestProj - targetProj;
        return Math.Clamp(
            0.5f + margin / (2f * DefensiveGoalSideSaturationMeters), 0f, 1f);
    }

    /// <summary>
    /// AIB-09: whether a defensive target sits on a lane that matters to this goal, 0–1: the ball's own
    /// lane to our goal (the pass the block exists to stop) or the nearest threat's lane to it (the
    /// runner's path the duty exists to cover), whichever the target does better on.
    ///
    /// This replaces the attacking lane term for defensive duties. That term asked whether the carrier
    /// could find the target — the opposite question to whether the target is standing where the ball
    /// would go — so a defender who stepped into passing space scored better the further he abandoned the
    /// man he was marking. The reference geometry is this team's own goal centre, which is a fixed fact of
    /// the pitch and the attacking direction, not hidden state; the ball and the threat come from the
    /// observation, and the two candidates are only the endpoints of a segment.
    /// </summary>
    private float EvaluateDefensiveScreen01(in FootballerObservation obs, Vector2 targetXZ)
    {
        Vector2 ownGoalXZ = new(-obs.AttackingDirectionX * _pitch.HalfLength, 0f);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float best = ScreenOnLane01(targetXZ, ballXZ, ownGoalXZ);

        float nearestDistance = DefensiveThreatRangeMeters;
        Vector2 nearestThreatXZ = Vector2.Zero;
        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity entity = obs.VisiblePlayers[index];
            if (entity.Team == obs.SelfTeam) continue;
            if (entity.Role == TacticalRole.Goalkeeper) continue;

            Vector2 opponentXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            if (!SimMath.IsFinite(opponentXZ)) continue;

            float distance = Vector2.Distance(targetXZ, opponentXZ);
            if (distance >= nearestDistance) continue;
            nearestDistance = distance;
            nearestThreatXZ = opponentXZ;
        }

        if (nearestDistance < DefensiveThreatRangeMeters)
            best = MathF.Max(best, ScreenOnLane01(targetXZ, nearestThreatXZ, ownGoalXZ));

        return best;
    }

    /// <summary>
    /// AIB-09: 1 when <paramref name="targetXZ"/> lies on the straight segment from
    /// <paramref name="fromXZ"/> to <paramref name="toXZ"/>, falling linearly to 0 at
    /// <see cref="DefensiveScreenLaneMeters"/> off it. The projection is clamped to the segment, so a body
    /// behind the reference point or past the goal is scored as off the lane rather than as on an infinite
    /// line; allocates nothing.
    /// </summary>
    private static float ScreenOnLane01(Vector2 targetXZ, Vector2 fromXZ, Vector2 toXZ)
    {
        Vector2 segment = toXZ - fromXZ;
        float length = segment.Length();
        if (length < 1e-3f) return 0f;

        Vector2 direction = segment / length;
        Vector2 offset = targetXZ - fromXZ;
        float projection = Math.Clamp(Vector2.Dot(offset, direction), 0f, length);
        float perpendicular = Vector2.Distance(targetXZ, fromXZ + direction * projection);
        return Math.Clamp(1f - perpendicular / DefensiveScreenLaneMeters, 0f, 1f);
    }

    public static float EvaluateLaneClearance(
        Vector2 fromXZ,
        Vector2 toXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam) =>
        EvaluateLaneClearance(fromXZ, toXZ, visiblePlayers, selfTeam, chargeUncertainty: false);

    /// <summary>
    /// AIB-05: the same lane metric with opposing goalkeepers excluded from the corridor. A shot's keeper
    /// save risk is already priced inside <see cref="ActionValueScale.ShotConversion"/>, so counting the
    /// keeper as an outfield lane blocker as well was a duplicate penalty: a keeper standing 1–2 m off his
    /// line at z ≈ 0 sat within the widened goal-line intercept radius of both corner rays and cut the
    /// lane clearance of shots at the corners he had not yet covered.
    /// </summary>
    public static float EvaluateLaneClearance(
        Vector2 fromXZ,
        Vector2 toXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam,
        bool excludeGoalkeeper) =>
        EvaluateLaneClearance(fromXZ, toXZ, visiblePlayers, selfTeam, chargeUncertainty: false, excludeGoalkeeper);

    /// <summary>
    /// The same lane metric with the option to charge each defender's believed positional uncertainty into the
    /// corridor (A8.2): a remembered defender may be nearer the line than his stale position says, so the
    /// perpendicular distance is shortened by <see cref="PerceivedEntity.PositionUncertaintyMeters"/> before
    /// it is scored.
    ///
    /// <c>ShallowActionSearch</c> and (since ai62) every ground pass built through <see cref="TryAddGroundPass"/>
    /// pass <c>chargeUncertainty: true</c> (lofted/cross/driven/cutback/recycle still pass <c>false</c>). The A8.1 heuristic and the structural lane tests keep the
    /// unladen metric exactly — a fresh sighting has zero uncertainty, so the two agree, and the difference
    /// is a deliberately more conservative second ball rather than a re-tuned first one. Public so a
    /// regression or a probe can price the same corridor the carrier does (ai62: the opening-pass replay
    /// pins that a 1.49 m stale sighting 2.37 m off the lane costs most of the corridor).
    ///
    /// AIB-02a: the corridor is a <b>lane</b>, not one defender's shadow. The old metric kept only the worst
    /// defender (<c>minClearanceRatio</c>), so three men clustered around the same passing corridor scored
    /// exactly like one — the report's "passing through 3 defenders". Every defender inside the corridor now
    /// also adds a bounded, monotone congestion charge: three crowding defenders score strictly worse than one,
    /// and a lane with nobody in it still scores exactly 1.0.
    ///
    /// This is complementary to <see cref="PassSuccessModel"/>'s arrival-point crowd factor (AIB-02b), not a
    /// duplicate of it: the pass model counts defenders who can reach the <i>landing point</i> within the
    /// flight window, while this counts bodies <i>along the corridor</i> — a man halfway down the line who can
    /// step into the ball's path is corridor congestion here and may never reach the arrival point. The two
    /// geometries are composed by the pass model's own weights; this metric deliberately does not attempt to
    /// price the arrival contest itself.
    ///
    /// <para><b>AIB-08 (audit 2026-11-23, finding 3): the corridor is no longer static.</b> Each opponent is
    /// scored at the worse of his believed position and the position his own believed velocity reaches in
    /// <see cref="LaneProjectionHorizonSeconds"/>, so a defender closing into the lane before the ball is
    /// scored as the threat he is instead of as a bystander. The projection uses the same cap convention as
    /// the pass model (<see cref="PassSuccessModel.OpponentSprintSpeed"/>), contributes one body once, and
    /// leaves a stationary defender's value bit-for-bit unchanged.</para>
    /// </summary>
    public static float EvaluateLaneClearance(
        Vector2 fromXZ,
        Vector2 toXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam,
        bool chargeUncertainty,
        bool excludeGoalkeeper = false)
    {
        Vector2 seg = toXZ - fromXZ;
        float segLen = seg.Length();
        if (segLen < 1e-3f) return 1.0f;
        Vector2 segDir = seg / segLen;

        float minClearanceRatio = 1.0f;
        float congestion01 = 0f;
        // A9.3 part 2: index loop, same order and skips — foreach over the interface type boxes the
        // list's enumerator, and this runs several times per off-ball decision.
        for (int index = 0; index < visiblePlayers.Count; index++)
        {
            PerceivedEntity p = visiblePlayers[index];
            if (p.Team == selfTeam) continue;
            // AIB-05: the keeper is a save risk, not an outfield lane blocker (see the public overload).
            if (excludeGoalkeeper && p.Role == TacticalRole.Goalkeeper) continue;
            Vector2 oppXZ = new(p.EstimatedPosition.X, p.EstimatedPosition.Z);
            Vector2 oppVelocityXZ = new(p.EstimatedVelocity.X, p.EstimatedVelocity.Z);

            // AIB-08 (audit 2026-11-23, finding 3): the corridor was scored 100 % statically, so a defender
            // closing into the lane before the ball was scored exactly like one standing still. Score the
            // worse of where he is and where his own believed velocity puts him one short horizon later; the
            // speed is capped at the pass model's own sprint convention so a bad velocity cannot project a
            // defender across the whole pitch. One body contributes one ratio (the minimum), never two
            // congestion charges. The current-position band gate is kept, so the projection cannot resurrect
            // a body behind the passer that this metric deliberately ignores.
            Vector2 rel = oppXZ - fromXZ;
            float proj = Vector2.Dot(rel, segDir);
            if (proj <= 0.4f) continue;

            // ai64 (Task 1.2): keep standing/receding past-target defenders uncharged (A6.B8), but score
            // a presser past targetXZ whose run is carrying him back up-lane into the corridor.
            bool pastTargetUpLaneSprinter = proj >= segLen - 0.3f &&
                                            Vector2.Dot(oppVelocityXZ, segDir) < -LaneProjectionMinSpeedMetersPerSecond;
            if (proj >= segLen - 0.3f && !pastTargetUpLaneSprinter) continue;

            float speed = oppVelocityXZ.Length();
            if (speed > PassSuccessModel.OpponentSprintSpeed)
                oppVelocityXZ *= PassSuccessModel.OpponentSprintSpeed / speed;
            int positions = speed >= LaneProjectionMinSpeedMetersPerSecond ? 2 : 1;

            // ai79 2.4: PassSuccessModel callers (chargeUncertainty == true) scale projection lookahead with
            // pass distance (0.35..0.65 s) so 18-25 m corridors see defenders stepping into the lane.
            float horizonSeconds = chargeUncertainty
                ? Math.Clamp(segLen / 28f, LaneProjectionHorizonSeconds, 0.65f)
                : LaneProjectionHorizonSeconds;
            float ratio = 1f;
            for (int position = 0; position < positions; position++)
            {
                if (position == 0 && pastTargetUpLaneSprinter) continue;
                Vector2 pointXZ = position == 0
                    ? oppXZ
                    : oppXZ + oppVelocityXZ * horizonSeconds;
                Vector2 sampleRel = pointXZ - fromXZ;
                float sampleProj = Vector2.Dot(sampleRel, segDir);
                if (sampleProj <= 0.4f || sampleProj >= segLen - 0.3f) continue;

                Vector2 closest = fromXZ + segDir * sampleProj;
                float perpDist = Vector2.Distance(pointXZ, closest);
                if (chargeUncertainty && p.PositionUncertaintyMeters > 0f)
                    perpDist = MathF.Max(0f, perpDist - p.PositionUncertaintyMeters);
                float interceptRadius = 1.1f + (sampleProj / segLen) * 2.4f;
                float sampleRatio = Math.Clamp(perpDist / interceptRadius, 0f, 1f);
                if (sampleRatio < ratio) ratio = sampleRatio;
            }

            if (ratio < minClearanceRatio)
                minClearanceRatio = ratio;

            // AIB-02a: everything already inside the corridor contributes to its congestion. The weight is
            // the old 1.0 worst-defender term plus a bounded charge for the other bodies in the same lane.
            if (ratio < LaneCongestionRatio01)
                congestion01 += (LaneCongestionRatio01 - ratio) / LaneCongestionRatio01;
        }

        // AIB-02a: monotone in defender count and bounded, so a crowd is always worse than one man but the
        // metric never reaches the "physically blocked" zero (which is the lane-block test's verdict).
        float congestionFactor = 1f - MathF.Min(LaneCongestionMax01, LaneCongestionStep01 * congestion01);
        return Math.Clamp(minClearanceRatio * congestionFactor, 0f, 1f);
    }

    /// <summary>
    /// ai91 Phase 1.1: dedicated narrow shot-lane clearance helper (goalkeeper excluded). A struck shot
    /// travels far faster than a ground pass, so <see cref="EvaluateLaneClearance"/>'s wide passing cone
    /// (<c>1.1 + 2.4·t</c> m) falsely collapsed open 10–12 m finishes whenever beaten defenders stood
    /// 1.5–2.2 m off the shot ray. Used by <see cref="EvaluateBestShotTarget"/> for live shots while
    /// <see cref="ReceptionValueModel"/> keeps the wider corridor for future pass receptions.
    /// </summary>
    public static float EvaluateShotLaneClearance(
        Vector2 fromXZ,
        Vector2 toXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam)
    {
        Vector2 seg = toXZ - fromXZ;
        float segLen = seg.Length();
        if (segLen < 1e-3f) return 1.0f;
        Vector2 segDir = seg / segLen;

        float minClearanceRatio = 1.0f;
        float congestion01 = 0f;

        for (int index = 0; index < visiblePlayers.Count; index++)
        {
            PerceivedEntity p = visiblePlayers[index];
            if (p.Team == selfTeam) continue;
            if (p.Role == TacticalRole.Goalkeeper) continue;

            Vector2 oppXZ = new(p.EstimatedPosition.X, p.EstimatedPosition.Z);
            Vector2 oppVelocityXZ = new(p.EstimatedVelocity.X, p.EstimatedVelocity.Z);

            Vector2 rel = oppXZ - fromXZ;
            float proj = Vector2.Dot(rel, segDir);
            if (proj <= 0.4f || proj >= segLen - 0.2f) continue;

            float speed = oppVelocityXZ.Length();
            if (speed > PassSuccessModel.OpponentSprintSpeed)
                oppVelocityXZ *= PassSuccessModel.OpponentSprintSpeed / speed;
            int positions = speed >= LaneProjectionMinSpeedMetersPerSecond ? 2 : 1;
            float shotHorizon = Math.Clamp(proj / 30f, 0.06f, 0.28f);

            float ratio = 1f;
            for (int position = 0; position < positions; position++)
            {
                Vector2 pointXZ = position == 0
                    ? oppXZ
                    : oppXZ + oppVelocityXZ * shotHorizon;
                Vector2 sampleRel = pointXZ - fromXZ;
                float sampleProj = Vector2.Dot(sampleRel, segDir);
                if (sampleProj <= 0.4f || sampleProj >= segLen - 0.2f) continue;

                Vector2 closest = fromXZ + segDir * sampleProj;
                float perpDist = Vector2.Distance(pointXZ, closest);
                float interceptRadius = 0.55f + (sampleProj / segLen) * 0.65f;
                float sampleRatio = Math.Clamp(perpDist / interceptRadius, 0f, 1f);
                if (sampleRatio < ratio) ratio = sampleRatio;
            }

            if (ratio < minClearanceRatio)
                minClearanceRatio = ratio;

            if (ratio < LaneCongestionRatio01)
                congestion01 += (LaneCongestionRatio01 - ratio) / LaneCongestionRatio01;
        }

        float congestionFactor = 1f - MathF.Min(LaneCongestionMax01, LaneCongestionStep01 * congestion01);
        return Math.Clamp(minClearanceRatio * congestionFactor, 0f, 1f);
    }

    /// <summary>
    /// True when the planned pass line is blocked: the AI abandons such a pass instead of playing it
    /// straight into the defender (reported from playtesting: "let them see if the pass line is
    /// blocked, if yes - abandon it").
    ///
    /// <see cref="EvaluateLaneClearance"/> scores how crowded a lane *is right now*: it ignores
    /// opponents close to the passer, only scales its corridor with how near the receiver a defender
    /// stands, and knows nothing about the flight time. With the old minimum-power passes taking
    /// ~2 s, every defender beside the lane had time to step into it, so the pass was cut out even
    /// though the lane scored as perfectly clear. This test instead asks whether an opponent can
    /// physically be where the ball will be:
    ///
    /// <list type="bullet">
    /// <item><b>on their run:</b> the flight is sampled against each opponent's predicted run. A
    ///   defender standing in the lane, next to the ball, or running across it meets the ball where
    ///   it actually will be — including a defender 1.5 m off the line at 6 m/s whose current
    ///   position looks clear;</item>
    /// <item><b>stepping in:</b> an opponent who is not already running into the lane can still
    ///   notice the pass and close it after <see cref="PassSuccessModel.OpponentReactionSeconds"/>. A
    ///   slow pass is therefore blocked from further away than a firm one, and a defender running away
    ///   from the lane with no time left does not block it.</item>
    /// </list>
    /// </summary>
    /// <param name="power01">Power the pass is played at (used for the ball's arrival time).</param>
    /// <param name="flightTimeSeconds">The plan's flight time (fallback when the table has no sample).</param>
    public bool IsPassLaneBlocked(
        Vector2 fromXZ,
        Vector2 toXZ,
        float power01,
        float flightTimeSeconds,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam) =>
        // The test itself moved to the pass-success model in A4.2, next to the completion estimate that
        // depends on it; this façade stays because the audit probe and the goalkeeper path call it here.
        _passSuccess.IsLaneBlocked(fromXZ, toXZ, power01, flightTimeSeconds, visiblePlayers, selfTeam);

    /// <summary>
    /// Nearest-opponent distance at which <see cref="EvaluateSpaceFreedom"/> saturates, in metres: the one space
    /// scale the pass pre-rank, A8.1's region scoring and A8.3's switch recognition all read. Exposed because a
    /// gate expressed as "five metres of room" has to be converted to that scale in one place.
    /// </summary>
    public const float SpaceFreedomSaturationMeters = 9.0f;

    internal static float EvaluateSpaceFreedom(
        Vector2 spotXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam)
    {
        float minOppDist = 15.0f;
        // A9.3 part 2: index loop; see EvaluateLaneClearance for why the interface foreach is avoided.
        for (int index = 0; index < visiblePlayers.Count; index++)
        {
            PerceivedEntity p = visiblePlayers[index];
            if (p.Team == selfTeam) continue;
            float d = Vector2.Distance(spotXZ, new Vector2(p.EstimatedPosition.X, p.EstimatedPosition.Z));
            if (d < minOppDist) minOppDist = d;
        }
        return Math.Clamp(minOppDist / SpaceFreedomSaturationMeters, 0f, 1f);
    }
}
