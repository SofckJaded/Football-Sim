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
    /// <summary>Generates the candidate set for a player who does not have the ball.</summary>
    public void GenerateOffBallCandidates(
        in FootballerObservation obs,
        Vector3 oppGoalCenter,
        Vector3 ownGoalCenter,
        Vector2 myInterceptXZ,
        bool isPrimaryBallResponder,
        float offsideLineProjX)
    {
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 anchorXZ = new(obs.TacticalAnchorPosition.X, obs.TacticalAnchorPosition.Z);
        Vector2 dirToBall = Vector2.Distance(selfXZ, ballXZ) > 1e-4f ? Vector2.Normalize(ballXZ - selfXZ) : new Vector2(obs.AttackingDirectionX, 0f);

        // Law 12: when the opposing goalkeeper holds the ball in his hands, do not crowd or tackle him;
        // back off outside his 4.5 m release space toward our own goal so he can legally distribute.
        if (obs.BallControlState == BallControlState.KeeperHeld && obs.PossessingTeam != obs.SelfTeam)
        {
            float distToKeeperBall = Vector2.Distance(selfXZ, ballXZ);
            if (distToKeeperBall < 4.5f)
            {
                Vector2 retreatDir = PressPolicy.GoalSideXZ(ballXZ, obs, _pitch);
                Vector2 awayFromKeeper = selfXZ - ballXZ;
                if (awayFromKeeper.LengthSquared() > 0.04f)
                    retreatDir = SimMath.SafeNormalize(retreatDir * 0.65f + Vector2.Normalize(awayFromKeeper) * 0.35f, retreatDir);
                Vector2 safePoint = new(
                    Math.Clamp(ballXZ.X + retreatDir.X * 5.2f, -_pitch.HalfLength + 2f, _pitch.HalfLength - 2f),
                    Math.Clamp(ballXZ.Y + retreatDir.Y * 5.2f, -_pitch.HalfWidth + 2f, _pitch.HalfWidth - 2f));
                var respectCmd = new FootballerCommand(
                    retreatDir, dirToBall, true, false, false, false, false, Vector3.Zero,
                    KickIntentType.None, Vector3.UnitX, 0f, 0f);
                _lastCandidates.Add(new UtilityCandidate("RespectKeeperHold", 1.10f, respectCmd)
                {
                    TargetXZ = new Vector3(safePoint.X, 0f, safePoint.Y),
                    Key = new CandidateKey(CandidateKind.Shape, TargetTag: "gk_hold")
                });
                TrimToOffBallCap();
                return;
            }
        }

        // 1. Primary Ball Responder: Receive Pass (if in possession) OR Sprint & Tackle Carrier (if defending)
        if (isPrimaryBallResponder &&
            !(obs.BallControlState == BallControlState.KeeperHeld && obs.PossessingTeam != obs.SelfTeam))
        {
            float distToBallNow = Vector2.Distance(selfXZ, ballXZ);

            // ai89 Phase 2: loose-ball rebound inside the box within immediate strike reach — offer a
            // first-time shot (e.g. after a goalkeeper parry) alongside the normal chase/receive option.
            if (obs.BallControlState == BallControlState.Loose &&
                (obs.PossessingTeam is null || obs.PossessingTeam == obs.SelfTeam) &&
                Vector2.Distance(selfXZ, new Vector2(oppGoalCenter.X, oppGoalCenter.Z)) <= 14.0f)
            {
                TryAddFirstTimeReboundShot(obs, selfXZ, distToBallNow, oppGoalCenter, default);
            }

            if (obs.PossessingTeam != obs.SelfTeam)
            {
                // A6.1/A6.2: the press is angled and its depth follows the cover behind it. A6.2's angle
                // is chosen around the carrier — inside a touchline carrier, because the line is then the
                // second defender, and goal-side of a central one, because that is the exit that hurts.
                // The depth is the balance: a presser nobody covers jockeys instead of committing, so an
                // unsupported press loses to delay rather than to a beaten tackle.
                Vector2 ballVelocityXZ = new(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z);
                PressSituation press = PressPolicy.BuildSituation(obs, _pitch);
                Vector2 ownGoalSide = PressPolicy.GoalSideXZ(ballXZ, obs, _pitch);

                Vector2 chasePoint;
                bool emitContainDelay = false;
                Vector2 containMoveDir = Vector2.Zero;
                bool containSprint = false;
                if (press.HasCarrier)
                {
                    // A presser still behind a moving carrier has to cut him off before any angle matters:
                    // one fixed-speed chase can never close the last metre. Once he is goal-side, the
                    // approach is A6.2's angled one, or H1.1 velocity-matched containment against pace.
                    float carrierSpeed = press.CarrierVelocityXZ.Length();
                    bool goalSideOfCarrier =
                        Vector2.Dot(selfXZ - press.CarrierXZ, ownGoalSide) > 0f;
                    if (!goalSideOfCarrier && carrierSpeed > 1.5f)
                    {
                        chasePoint = PursuitPoint(
                              ReachKinematics.FromObservation(obs), press.CarrierXZ, press.CarrierVelocityXZ) +
                          ownGoalSide * 0.8f;
                    }
                    else if (PressPolicy.ShouldContainCarrier(obs, press, selfXZ, _pitch))
                    {
                        PressPolicy.ComputeContainment(
                            obs, press, selfXZ, _pitch, out chasePoint, out containMoveDir, out containSprint);
                        emitContainDelay = true;
                    }
                    else if (obs.Trap.IsPresser)
                    {
                        // A8.4: the trap names the pressure angle for the whole team (A6.2's own angled-point
                        // scoring, evaluated once from the shared picture). The presser applies the offset to
                        // the carrier in his own picture: a standing point, never a reach, a speed or a
                        // tackle; the tackle is still the execution layer's contact.
                        chasePoint = new Vector2(
                            Math.Clamp(press.CarrierXZ.X + obs.Trap.PressOffsetXZ.X,
                                -_pitch.HalfLength + 1f, _pitch.HalfLength - 1f),
                            Math.Clamp(press.CarrierXZ.Y + obs.Trap.PressOffsetXZ.Y,
                                -_pitch.HalfWidth + 1f, _pitch.HalfWidth - 1f));
                    }
                    else
                    {
                        chasePoint = PressPolicy.PressTarget(
                            obs, press, _pitch, PressPolicy.PressStandoffFor(press), support: false);
                    }
                }
                else
                {
                    if (ballVelocityXZ.LengthSquared() >= 0.5625f)
                    {
                        Vector2 interceptXZ = TimeToReachModel.ComputeDefensiveBallInterceptTarget(
                            ReachKinematics.FromObservation(obs), ballXZ, ballVelocityXZ, _pitch, out bool reachable);
                        chasePoint = reachable
                            ? interceptXZ
                            : new Vector2(
                                Math.Clamp(interceptXZ.X + ownGoalSide.X * 0.6f, -_pitch.HalfLength + 1f, _pitch.HalfLength - 1f),
                                Math.Clamp(interceptXZ.Y + ownGoalSide.Y * 0.6f, -_pitch.HalfWidth + 1f, _pitch.HalfWidth - 1f));
                    }
                    else
                    {
                        chasePoint = ballXZ + ownGoalSide * 0.6f;
                    }
                }

                if (emitContainDelay)
                {
                    var containCmd = new FootballerCommand(
                        containMoveDir, dirToBall, containSprint, !containSprint,
                        false, false, false, Vector3.Zero,
                        KickIntentType.None, Vector3.UnitX, 0f, 0f);

                    _lastCandidates.Add(new UtilityCandidate("DelayCarrier", 0.99f, containCmd)
                    {
                        TargetXZ = new Vector3(chasePoint.X, 0f, chasePoint.Y),
                        Key = new CandidateKey(CandidateKind.Press, obs.BallControllingPlayerId ?? 0, "contain")
                    });
                    TrimToOffBallCap();
                    return;
                }

                Vector2 toBallDirect = chasePoint - selfXZ;
                Vector2 pressDir = toBallDirect.LengthSquared() > 1e-4f ? Vector2.Normalize(toBallDirect) : dirToBall;
                // Audit F18 + ai67 + Batch 3.3: patience-gated standing tackle inside execution's 1.60x reach.
                bool attemptTackle = _tackleCooldown <= 0f &&
                                     PressPolicy.ShouldCommitTackle(obs, press, selfXZ, ballXZ, distToBallNow, _pitch);

                float carrierSpeedNow = press.HasCarrier ? press.CarrierVelocityXZ.Length() : 0f;
                float advancingSpeedNow = press.HasCarrier ? Vector2.Dot(press.CarrierVelocityXZ, ownGoalSide) : 0f;
                bool jockeyStance = press.HasCarrier &&
                                    !attemptTackle &&
                                    distToBallNow <= 3.0f &&
                                    Vector2.Dot(selfXZ - press.CarrierXZ, ownGoalSide) > 0f &&
                                    carrierSpeedNow < 4.5f;
                // Use Running Jockey (sprint + shield) when matching a goal-ward or diagonal drive
                // (>= 2.2 m/s toward goal within ~49 deg), keeping 1v1 feint approaches and
                // near-stationary standoffs in balanced static jockey.
                bool runningJockey = jockeyStance &&
                                     advancingSpeedNow >= 2.2f &&
                                     advancingSpeedNow >= carrierSpeedNow * 0.65f;
                bool pressSprint = !jockeyStance || runningJockey;
                var pressCmd = new FootballerCommand(
                    pressDir, dirToBall, pressSprint, jockeyStance,
                    attemptTackle, false, false, Vector3.Zero,
                    KickIntentType.None, Vector3.UnitX, 0f, 0f);

                _lastCandidates.Add(new UtilityCandidate(attemptTackle ? "ExecuteTackle" : "CloseDownCarrier", 0.99f, pressCmd)
                {
                    // Where the press is going (A6.2). The trace and the inspector show the approach point,
                    // which is what makes "angled pressure" observable rather than a claim about a direction.
                    TargetXZ = new Vector3(chasePoint.X, 0f, chasePoint.Y),
                    // The target is the carrier: pressing a different player is a different act, and a
                    // commitment must not survive a change of who is being pressed.
                    Key = new CandidateKey(CandidateKind.Press, obs.BallControllingPlayerId ?? 0,
                        attemptTackle ? "tackle" : "close")
                });
                TrimToOffBallCap();
                return;
            }

            // Recollecting our own touch (knock-on burst, feint exit, or bouncy first touch) while still
            // holding authoritative Controlled possession (1.0..3.0 m): sprint directly onto the ball's
            // intercept point instead of dropping into off-ball support runs.
            if (obs.BallControlState == BallControlState.Controlled &&
                obs.BallControllingPlayerId == obs.SelfId)
            {
                Vector2 toOwnIntercept = myInterceptXZ - selfXZ;
                float distOwnIntercept = toOwnIntercept.Length();
                Vector2 chaseDir = distOwnIntercept > 0.15f
                    ? toOwnIntercept / distOwnIntercept
                    : dirToBall;
                Vector2 ballVelOwn = new(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z);
                bool sprintChase = distToBallNow > 0.85f || ballVelOwn.LengthSquared() > 4.0f;

                var chaseCmd = new FootballerCommand(
                    chaseDir, chaseDir, sprintChase, false,
                    false, false, false, Vector3.Zero,
                    KickIntentType.None, Vector3.UnitX, 0f, 0f);

                _lastCandidates.Add(new UtilityCandidate("ChaseOwnTouch", 0.99f, chaseCmd)
                {
                    TargetXZ = new Vector3(myInterceptXZ.X, 0f, myInterceptXZ.Y),
                    Key = new CandidateKey(CandidateKind.Carry, TargetTag: "chase")
                });
                TrimToOffBallCap();
                return;
            }

            // Receiving a friendly pass.
            //
            // A7.3: the intended receiver plans the first touch before the ball arrives. When the plan
            // exists it replaces the single fixed intercept ray with the set of feasible
            // (body orientation, touch) pairs — kill, open body, stride touch, shield, escape — each
            // carrying its own meeting point, facing and sprint/shield flags. The command vocabulary is
            // unchanged: A7.4 owns the command/execution boundary, so a plan can only express itself
            // through movement and body orientation the player already has.
            if (_ai.EnableReceptionPlanning && AddReceptionCandidates(obs, selfXZ, dirToBall))
            {
                TrimToOffBallCap();
                return;
            }

            // The pre-A7.3 path, kept as fallback when reception planning is off or returns no feasible plan:
            // use the same tight approach deadband and sprint cutoff as AddReceptionCandidates so a
            // receiver does not jog inside 1.5 m on a fast ball.
            Vector2 toIntercept = myInterceptXZ - selfXZ;
            float distIntercept = toIntercept.Length();
            Vector2 moveDir = distIntercept > ReceptionArrivalDeadbandMeters
                ? toIntercept / distIntercept
                : dirToBall * 0.35f;

            var receiveCmd = new FootballerCommand(
                moveDir, dirToBall, distIntercept > ReceptionSprintDeadbandMeters, false,
                false, false, false, Vector3.Zero,
                KickIntentType.None, Vector3.UnitX, 0f, 0f);

            _lastCandidates.Add(new UtilityCandidate("InterceptPassRay", 0.98f, receiveCmd)
            {
                Key = new CandidateKey(CandidateKind.Intercept, TargetTag: "ray")
            });
            TrimToOffBallCap();
            return;
        }

        // 1b. A6.1: the defensive half of the candidate set. The old second-defender challenge is replaced
        //     by the team's pressure-cover-balance: exactly one team-mate may step in beside the presser,
        //     only when the space behind the press is covered (or he is himself goal-side, so stepping
        //     forward abandons nothing), and everybody else gets screen/track/drop alternatives instead
        //     of independently abandoning the same space. A primary act is this player's defensive
        //     decision for the tick and replaces the duty; a supporting act competes with it.
        if (AddDefensiveCandidates(obs))
        {
            TrimToOffBallCap();
            return;
        }

        // A8.1: a live combination can ask this player for one more thing — a one-two's initiator must run
        // into the frozen return region — and a participant whose move has gone abandons it. The candidate
        // competes with the duty below rather than replacing it, so shape still has a say in whether the
        // player actually goes.
        if (_ai.EnableCombinations)
            AddCombinationCandidates(obs, offsideLineProjX);

        // FIFA Classic LB (Send Run) / RB (Call Short) human teammate directive: the targeted AI teammate
        // immediately makes a forward depth sprint or checks short toward the carrier for support.
        if (obs.PossessingTeam == obs.SelfTeam &&
            _communication is not null &&
            _communication.HasActiveDirectiveFor(obs.SelfTeam, obs.SelfId, out HumanTeammateDirectiveKind directive))
        {
            AddHumanDirectiveCandidate(obs, selfXZ, ballXZ, offsideLineProjX, directive);
        }

        // 2. Job-directed movement (audit F04). The team assigns a persistent job (outlet, third
        //    player, depth run, width, overlap, cover, marker, the defensive line...); score a couple
        //    of reachable target points around its anchor instead of a single formation step.
        if (obs.TacticalJobAnchor is Vector3 jobAnchor &&
            obs.TacticalJob is not TacticalJob.Shape)
        {
            // A5.1/A5.2: a receiving duty's options are the bounded run paths, not one anchor. The duty
            // still decides *who* runs; the path decides where and when.
            bool receivingDuty = JobRegionScoring.IsReceiving(obs.TacticalJob) &&
                                 obs.TacticalJob != TacticalJob.BallResponder &&
                                 obs.PossessingTeam == obs.SelfTeam;
            if (receivingDuty)
                AddRunPathCandidates(obs, new Vector2(jobAnchor.X, jobAnchor.Z), offsideLineProjX);
            else
                AddJobCandidates(obs, new Vector2(jobAnchor.X, jobAnchor.Z), offsideLineProjX);
        }

        // 3. All other 9 outfield players hold lanes, offer clean angles, and STAY ONSIDE — until the ball
        //    has been played to them (A5.4), at which point the line is history and pulling them back
        //    would be cancelling a legal run.
        Vector2 shapeBaseXZ = obs.TacticalJob == TacticalJob.Shape && obs.TacticalJobAnchor is Vector3 shapeJobAnchor
            ? new Vector2(shapeJobAnchor.X, shapeJobAnchor.Z)
            : anchorXZ;
        Vector2 targetSpotXZ = shapeBaseXZ;

        if (obs.TacticalJob == TacticalJob.DefensiveLine && obs.TacticalJobAnchor is Vector3 lineTarget)
        {
            // The allocator already placed this duty on the shared band, accounting for the ball side,
            // the far side and the line's caps. Repulsion and formation-anchor drift belong to a player
            // taking up a support spot; applying them here is what moved line defenders up to 13.9 m off
            // their assigned depth while their job said otherwise.
            targetSpotXZ = new Vector2(lineTarget.X, lineTarget.Z);
        }
        else
        {
            if (obs.PossessingTeam == obs.SelfTeam && !OffsideTactics.IsReleased(obs))
            {
                if (obs.SelfRole is TacticalRole.Striker or TacticalRole.Winger)
                {
                    float desiredProjX = anchorXZ.X * obs.AttackingDirectionX;
                    // Hold the tactical margin so attackers never camp offside (A5.4).
                    float onsideProjX = MathF.Min(desiredProjX, OffsideTactics.MaxAttackingProjection(offsideLineProjX));
                    targetSpotXZ.X = obs.AttackingDirectionX * Math.Clamp(onsideProjX, -_pitch.HalfLength + 4f, _pitch.HalfLength - 4f);
                }
                else if (obs.SelfRole == TacticalRole.CentralMidfielder)
                {
                    float desiredProjX = anchorXZ.X * obs.AttackingDirectionX;
                    float onsideProjX = MathF.Min(desiredProjX, offsideLineProjX - OffsideTactics.MidfieldMarginMeters);
                    targetSpotXZ.X = obs.AttackingDirectionX * Math.Clamp(onsideProjX, -_pitch.HalfLength + 5f, _pitch.HalfLength - 5f);
                }
            }

            // Anti-crowding repulsion: wide passing spacing (8.5 m) only applies in team possession.
            // Out of possession only minimal personal-space separation applies so a compact box shell holds.
            // For rest-defence back-line roles in possession, skip repulsion from fellow back-line / DM
            // players so a CB is not pushed off his station by his partner CB or holding midfielder.
            bool inTeamPossession = obs.PossessingTeam == obs.SelfTeam;
            bool isBackLineShape = obs.SelfRole is TacticalRole.CenterBack or TacticalRole.FullBack;
            float repulsionRadius = inTeamPossession ? 8.5f : 2.2f;
            float repulsionScale = inTeamPossession ? 1.25f : 0.6f;
            Vector2 repulsion = Vector2.Zero;
            foreach (var mate in obs.VisiblePlayers)
            {
                if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) continue;
                if (inTeamPossession && isBackLineShape &&
                    mate.Role is TacticalRole.CenterBack or TacticalRole.FullBack or TacticalRole.DefensiveMidfielder)
                {
                    continue;
                }
                Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
                Vector2 awayFromMate = selfXZ - mateXZ;
                float d = awayFromMate.Length();
                if (d < repulsionRadius && d > 1e-3f)
                {
                    repulsion += (awayFromMate / d) * ((repulsionRadius - d) * repulsionScale);
                }
            }

            targetSpotXZ += repulsion;

            // Audit F18 + positional discipline: bound how far a player strays from the formation anchor
            // when taking up a support spot so roles stay in their assigned corridors.
            float anchorDriftMeters = (1.5f + 6.5f * (1f - obs.SelfTendencies.PositionalDiscipline01))
                                      * (0.70f + 0.55f * obs.TeamProfile.PositionalFreedom01);
            Vector2 driftVec = targetSpotXZ - shapeBaseXZ;
            float driftDist = driftVec.Length();
            if (driftDist > anchorDriftMeters && driftDist > 1e-3f)
                targetSpotXZ = shapeBaseXZ + (driftVec / driftDist) * anchorDriftMeters;

            // Re-enforce the tactical margin after repulsion when in possession — and only before release: a
            // receiver the ball is travelling to is not dragged back behind a line the law has already judged
            // (A5.4).
            if (obs.PossessingTeam == obs.SelfTeam && !OffsideTactics.IsReleased(obs) &&
                (targetSpotXZ.X * obs.AttackingDirectionX) > OffsideTactics.MaxAttackingProjection(offsideLineProjX))
            {
                targetSpotXZ.X = obs.AttackingDirectionX * OffsideTactics.MaxAttackingProjection(offsideLineProjX);
            }
        }

        targetSpotXZ.X = Math.Clamp(targetSpotXZ.X, -_pitch.HalfLength + 3.5f, _pitch.HalfLength - 3.5f);
        targetSpotXZ.Y = Math.Clamp(targetSpotXZ.Y, -_pitch.HalfWidth + 2.5f, _pitch.HalfWidth - 2.5f);

        Vector2 toTarget = targetSpotXZ - selfXZ;
        float distTarget = toTarget.Length();
        float shapeRampMeters = obs.TacticalJob == TacticalJob.DefensiveLine ? 1.0f : 3.5f;
        Vector2 moveVec = distTarget > 0.45f
            ? (toTarget / distTarget) * Math.Clamp(distTarget / shapeRampMeters, 0.35f, 1.0f)
            : Vector2.Zero;

        bool ballInOwnThird = obs.PerceivedBallPosition.X * obs.AttackingDirectionX <= -(_pitch.HalfLength / 3f);
        float defendingSprintThreshold = obs.TacticalJob == TacticalJob.DefensiveLine
            ? 1.15f
            : (ballInOwnThird ? 4.5f : 6.5f);
        bool retreatForced = obs.PossessingTeam != obs.SelfTeam && IsRetreatSprintForced(obs, distTarget);
        bool shapeSprint = (obs.PossessingTeam == obs.SelfTeam ? distTarget > 8.0f : distTarget > defendingSprintThreshold) ||
                           retreatForced;
        if (obs.PossessingTeam != obs.SelfTeam &&
            obs.TacticalJob != TacticalJob.DefensiveLine &&
            obs.Stamina01 < 0.30f &&
            Vector2.Distance(selfXZ, ballXZ) > 18.0f &&
            !retreatForced)
        {
            shapeSprint = false;
        }
        var shapeCmd = new FootballerCommand(
            moveVec, dirToBall, shapeSprint, false,
            false, false, false, Vector3.Zero, KickIntentType.None, Vector3.UnitX, 0f, 0f);

        _lastCandidates.Add(new UtilityCandidate(obs.PossessingTeam == obs.SelfTeam ? "OnsideSupportLane" : "HoldDefensiveZone", 0.88f, shapeCmd)
        {
            TargetXZ = new Vector3(targetSpotXZ.X, 0f, targetSpotXZ.Y),
            // The possession side is part of the identity: supporting the carrier and holding a
            // defensive zone are different duties, and a commitment must not carry across a turnover.
            Key = new CandidateKey(CandidateKind.Shape,
                TargetTag: obs.PossessingTeam == obs.SelfTeam ? "support" : "defend")
        });

        TrimToOffBallCap();
    }

    /// <summary>
    /// AUD-P4 / Fix 3.3 (2026-11-23): planar deadband, in metres, inside which the receiver stops steering
    /// for the plan's meeting point and uses the near-field fallback. It used to be a bare <c>0.45f</c>.
    ///
    /// The other half of Fix 3.3 keeps every body-offset meeting point within <c>0.55 m</c> of the ball's
    /// predicted path (<see cref="ReceptionPlanner"/>), against the <c>1.24 m</c> execution receiving reach
    /// (<c>BallContactRules.ReachRadius</c>: 0.75 m x 1.65). A 0.45 m deadband could therefore leave the
    /// receiver's body <c>0.45 + 0.55 = 1.00 m</c> off the path while the pass was still arriving — 0.24 m
    /// inside the reach, which an 18 m/s ball covers in 13 ms — so he stood still and watched it roll past
    /// him. At 0.15 m the worst case is <c>0.15 + 0.55 = 0.70 m</c>, 0.54 m inside the reach.
    /// </summary>
    internal const float ReceptionArrivalDeadbandMeters = 0.15f;

    /// <summary>ai63 (Task 2.2): sprint cutoff distance for reception approach; lowers the old 1.5 m cutoff so a tight reception keeps sprinting into trap reach.</summary>
    internal const float ReceptionSprintDeadbandMeters = 0.35f;

    /// <summary>
    /// A7.3: turns the reception plan into this decision's candidate set. Every feasible
    /// (orientation, touch) pair becomes one candidate — the receiver's options are now the touches he
    /// could take, not a single intercept ray — and the pair's score is its utility.
    ///
    /// Returns false when there is nothing to plan (not the intended receiver, the flight cannot be
    /// predicted, or no pair is feasible). The caller then uses the exact pre-A7.3 command, so the
    /// ablation reproduces the old build rather than a near-miss of it.
    /// </summary>
    private bool AddReceptionCandidates(in FootballerObservation obs, Vector2 selfXZ, Vector2 dirToBall)
    {
        if (!_receptionPlanner.TryPlan(obs, out _)) return false;

        ReachKinematics reach = ReachKinematics.FromObservation(obs);
        float jogSpeed = MathF.Max(0.5f, TimeToReachModel.SpeedCap(reach, sprint: false));
        float sprintSpeed = MathF.Max(0.5f, TimeToReachModel.SpeedCap(reach, sprint: true));
        float brakeDecel = MathF.Max(1f, obs.SelfAttributes.Acceleration * 1.45f * obs.SelfBalance01);
        Vector2 selfVelXZ = new(obs.SelfVelocity.X, obs.SelfVelocity.Z);
        float speed = selfVelXZ.Length();
        Vector2 perceivedBallXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float distToBallNow = Vector2.Distance(selfXZ, perceivedBallXZ);
        Vector2 ballVelXZ = new(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z);
        float ballSpeedXZ = ballVelXZ.Length();
        Vector2 ballDirXZ = ballSpeedXZ > 1e-3f ? ballVelXZ / ballSpeedXZ : dirToBall;

        bool added = false;
        bool addedFirstTimeShot = false;
        Vector3 oppGoalCenter = new(_pitch.HalfLength * obs.AttackingDirectionX, 0f, 0f);
        Vector2 oppGoalXZ = new(oppGoalCenter.X, oppGoalCenter.Z);
        for (int i = 0; i < _receptionPlanner.OptionCount; i++)
        {
            ReceptionOption option = _receptionPlanner.GetOption(i);
            if (!option.Feasible) continue;

            ReceptionPlan plan = _receptionPlanner.PlanForOption(i);
            if (!addedFirstTimeShot &&
                plan.NextAction == ReceptionNextAction.Shot &&
                Vector2.Distance(plan.MeetingPointXZ, oppGoalXZ) <= 14.0f)
            {
                var receptionIntent = new ReceptionIntent(plan.TouchKind)
                {
                    MeetingPointXZ = plan.MeetingPointXZ
                };
                if (TryAddFirstTimeReboundShot(obs, selfXZ, distToBallNow, oppGoalCenter, receptionIntent))
                {
                    addedFirstTimeShot = true;
                    added = true;
                }
            }
            Vector2 toMeeting = plan.MeetingPointXZ - selfXZ;
            float distance = toMeeting.Length();

            // ai64 (Task 3.3): engage ShieldBall stance slowdown only once actually at the reception zone,
            // so a pressed receiver still sprints to meet the pass early.
            bool shieldMove = plan.Shield &&
                              ((distance <= 1.25f && plan.ArrivalSeconds <= 0.35f) || distToBallNow <= 2.5f);

            // ai64 (Task 2.1): velocity-matched arrival braking so a fast receiver does not blast past
            // MeetingPointXZ. StrideTouch keeps running unless inside 0.8 m and running across the pass line.
            // Do not brake to a dead stop when chasing a ball travelling away/ahead in the same direction
            // (e.g. a ToSpace / ToRun ball rolling ahead of the runner): throttling toward 0 m/s prevents
            // the runner from ever overtaking the rolling ball and turns clean passes into RollPast chases.
            bool ballAheadAndMovingAway =
                ballSpeedXZ > 4.0f &&
                Vector2.Dot(perceivedBallXZ - selfXZ, ballDirXZ) > -0.5f;
            bool chasingSameDirectionBall =
                plan.ArrivalSeconds > 0f &&
                ballSpeedXZ > 4.0f &&
                distance > ReceptionArrivalDeadbandMeters &&
                Vector2.Dot(toMeeting / distance, ballDirXZ) > 0.55f &&
                (ballAheadAndMovingAway || distance > 2.0f);
            bool applyArrivalControl = plan.TouchKind != ReceptionTouchKind.StrideTouch &&
                                       !chasingSameDirectionBall;
            if (!applyArrivalControl && !chasingSameDirectionBall && distance < 0.8f && speed > 1.5f)
            {
                float alongBallAxis = MathF.Abs(Vector2.Dot(selfVelXZ / speed, ballDirXZ));
                if (alongBallAxis < 0.5f)
                    applyArrivalControl = true;
            }

            Vector2 moveDir;
            bool sprint;
            if (!applyArrivalControl)
            {
                moveDir = distance > ReceptionArrivalDeadbandMeters
                    ? toMeeting / distance
                    : dirToBall * 0.35f;
                sprint = (plan.Sprint || chasingSameDirectionBall) && distance > ReceptionSprintDeadbandMeters;
            }
            else if (distance <= ReceptionArrivalDeadbandMeters)
            {
                // Already at the meeting point: hold position (zero target velocity triggers max braking
                // if still carrying momentum).
                moveDir = Vector2.Zero;
                sprint = false;
            }
            else
            {
                Vector2 dirToMeeting = toMeeting / distance;
                float vAlong = Vector2.Dot(selfVelXZ, dirToMeeting);
                float maxStopSpeed = MathF.Sqrt(
                    2f * brakeDecel * MathF.Max(0f, distance - ReceptionArrivalDeadbandMeters));
                float pacedSpeed = plan.ArrivalSeconds > 0.08f
                    ? (distance / plan.ArrivalSeconds) * 1.15f
                    : sprintSpeed;
                float targetSpeedLimit = plan.Pressure01 >= 0.35f || plan.Sprint
                    ? maxStopSpeed
                    : MathF.Min(maxStopSpeed, MathF.Max(pacedSpeed, 1.5f));

                bool overshooting = vAlong > maxStopSpeed || (distance <= 1.2f && vAlong < -0.5f);
                bool fastEnoughToThrottle = speed >= maxStopSpeed * 0.75f ||
                                            (vAlong * plan.ArrivalSeconds > distance + 0.5f && speed > 3.5f);

                if (overshooting)
                {
                    sprint = false;
                    // Velocity-correcting low-magnitude command toward MeetingPointXZ: StepPlayerLocomotion
                    // fires full 1.45 * Acceleration braking against both excess forward speed and lateral drift.
                    float brakeCap = MathF.Min(targetSpeedLimit * 0.5f, jogSpeed * 0.5f);
                    moveDir = dirToMeeting * (brakeCap / jogSpeed);
                }
                else if (fastEnoughToThrottle)
                {
                    sprint = plan.Sprint && distance > ReceptionSprintDeadbandMeters && targetSpeedLimit > jogSpeed;
                    float speedCap = sprint ? sprintSpeed : jogSpeed;
                    float throttle = Math.Clamp(targetSpeedLimit / speedCap, 0.15f, 1f);
                    moveDir = dirToMeeting * throttle;
                }
                else
                {
                    sprint = plan.Sprint && distance > ReceptionSprintDeadbandMeters;
                    moveDir = dirToMeeting;
                }
            }

            var command = new FootballerCommand(
                moveDir, plan.FacingXZ, sprint, shieldMove,
                false, false, false, Vector3.Zero,
                KickIntentType.None, Vector3.UnitX, 0f, 0f)
            {
                // A7.4: the plan crosses the command boundary here, as the shape of a legal contact.
                // It never buys the contact itself — execution still resolves reach, height, facing and
                // arbitration, and a poor first touch still only gets a fraction of the intended touch.
                // A7.5: it carries the plan's meeting point too, so execution can tell a touch that met the
                // ball where the receiver expected it from one built on a wrong guess.
                ReceptionIntent = new ReceptionIntent(plan.TouchKind)
                {
                    MeetingPointXZ = plan.MeetingPointXZ
                }
            };

            CandidateKey key = new(CandidateKind.Intercept, TargetTag: ReceptionPlanner.TagOf(plan.TouchKind));
            _lastCandidates.Add(new UtilityCandidate(ReceptionPlanner.NameOf(plan.TouchKind), plan.Score, command)
            {
                TargetXZ = new Vector3(plan.MeetingPointXZ.X, 0f, plan.MeetingPointXZ.Y),
                Key = key
            });

            _receptionKeys[_receptionPlanCount] = key;
            _receptionPlans[_receptionPlanCount] = plan;
            _receptionPlanCount++;
            added = true;
        }

        return added;
    }

    /// <summary>
    /// ai89 Phase 2: emits an explicit first-time shot candidate when a loose or incoming ball inside the box
    /// is within immediate strike distance. Execution and <see cref="IntentExecutor.ClearDiscreteActions"/>
    /// ensure the one-shot kick intent is never re-issued on cadence skips.
    /// </summary>
    private bool TryAddFirstTimeReboundShot(
        in FootballerObservation obs,
        Vector2 selfXZ,
        float distToBallNow,
        Vector3 oppGoalCenter,
        ReceptionIntent receptionIntent)
    {
        if (obs.BallControlState is not (BallControlState.Loose or BallControlState.InFlightPass)) return false;
        if (!obs.AvailableToKick) return false;
        if (distToBallNow > obs.SelfAttributes.ReachRadius * 1.6f) return false;
        if (!BallContactRules.IsHeightReachable(
                obs.PerceivedBallPosition.Y, obs.SelfPosition.Y,
                BallContactRules.MaxContactHeight(
                    keeperHandling: false, jumpingOrHeading: false, obs.SelfAttributes.HeightMeters)))
            return false;
        Vector2 oppGoalXZ = new(oppGoalCenter.X, oppGoalCenter.Z);
        float distToGoalNow = Vector2.Distance(selfXZ, oppGoalXZ);
        if (distToGoalNow >= ActionValueScale.ShotRangeMeters) return false;

        float effectiveCooldown = distToGoalNow <= 12.0f
            ? _shotCooldown - ShotRecoverySeconds * 0.72f
            : _shotCooldown - ShotRecoverySeconds * 0.5f;
        if (effectiveCooldown > 0f) return false;

        EvaluateBestShotTarget(obs, selfXZ, distToGoalNow, oppGoalCenter, out Vector3 shotTarget, out float bestShotValue);
        float shotPreference = (obs.SelfTendencies.ShootingAppetite01 - PlayerTendencyBaselines.ShootingAppetite) * 0.40f;
        if (distToGoalNow <= 11.5f && shotPreference < 0f)
            shotPreference = 0f;
        float shotUtility = bestShotValue + shotPreference;
        float minReboundUtility = distToGoalNow <= 12.0f ? InBoxViableShotMinUtility : 1.0f;
        if (shotUtility < minReboundUtility) return false;

        Vector2 shotDir2D = SimMath.SafeNormalize(
            new Vector2(shotTarget.X - obs.SelfPosition.X, shotTarget.Z - obs.SelfPosition.Z),
            new Vector2(obs.AttackingDirectionX, 0f));
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 moveDir2D = distToBallNow > obs.SelfAttributes.ReachRadius * 0.9f
            ? SimMath.SafeNormalize(ballXZ - selfXZ, shotDir2D)
            : shotDir2D;

        var firstTimeShotCmd = new FootballerCommand(
            moveDir2D, shotDir2D, false, false, false, false, false, Vector3.Zero,
            KickIntentType.Shot,
            new Vector3(shotDir2D.X, 0f, shotDir2D.Y),
            ActionValueScale.ShotPowerForDistance(distToGoalNow),
            0f)
        {
            ReceptionIntent = receptionIntent
        };

        _lastCandidates.Add(new UtilityCandidate("FirstTimeReboundShot", shotUtility, firstTimeShotCmd)
        {
            TargetXZ = shotTarget,
            Key = new CandidateKey(CandidateKind.Shot, TargetTag: "first_time_rebound"),
            Terms = new ValueTerms(1f, bestShotValue, 0f, shotPreference)
        });
        return true;
    }

    /// <summary>
    /// A7.3: the plan behind one of this decision's reception candidates, if <paramref name="key"/>
    /// names one. The controller records it on the intent (A7.4's seam) and the inspector/probe read it.
    /// </summary>
    public bool TryGetReceptionPlan(in CandidateKey key, out ReceptionPlan plan)
    {
        for (int i = 0; i < _receptionPlanCount; i++)
        {
            if (!_receptionKeys[i].Equals(key)) continue;
            plan = _receptionPlans[i];
            return true;
        }

        plan = ReceptionPlan.None;
        return false;
    }

    /// <summary>
    /// A6.1/A6.2: turns <see cref="PressPolicy"/>'s answer into this player's defensive candidates.
    ///
    /// Returns true when the policy offered a <b>primary</b> act — support press, delay, cover or hold.
    /// A primary act *is* the player's defensive decision for the tick (the balance already chose him as
    /// the second man, the cover or the holder), so the caller stops here instead of also offering his
    /// team duty; that is what keeps two defenders from independently abandoning the same space. A
    /// supporting act (screen, track, drop) is a candidate on the same scale as the duty and is offered
    /// alongside it, so it has to earn the movement.
    /// </summary>
    private bool AddDefensiveCandidates(in FootballerObservation obs)
    {
        PressSituation situation = PressPolicy.BuildSituation(obs, _pitch);
        int count = PressPolicy.Build(obs, situation, _pitch, _defenceBuffer);
        if (count == 0) return false;

        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 toBall = ballXZ - selfXZ;
        Vector2 faceDir = toBall.LengthSquared() > 1e-4f ? Vector2.Normalize(toBall) : obs.SelfFacingXZ;
        bool primary = false;

        for (int i = 0; i < count; i++)
        {
            PressCandidate candidate = _defenceBuffer[i];
            if (!SimMath.IsFinite(candidate.TargetXZ)) continue;

            Vector2 targetXZ = candidate.TargetXZ;
            bool attemptTackle = candidate.WantsTackle &&
                                 _tackleCooldown <= 0f &&
                                 obs.BallControlState != BallControlState.KeeperHeld;

            Vector2 moveDir;
            bool urgent;
            float distance;
            bool isContaining = false;
            if (candidate.Action == PressAction.Delay &&
                situation.HasCarrier &&
                PressPolicy.ShouldContainCarrier(obs, situation, selfXZ, _pitch))
            {
                PressPolicy.ComputeContainment(
                    obs, situation, selfXZ, _pitch, out targetXZ, out moveDir, out urgent);
                distance = Vector2.Distance(targetXZ, selfXZ);
                isContaining = true;
                attemptTackle = false;
            }
            else
            {
                Vector2 toTarget = targetXZ - selfXZ;
                distance = toTarget.Length();
                bool fullClose = candidate.Action is PressAction.SupportPress or PressAction.Track
                    or PressAction.Intercept or PressAction.BlockShot;
                moveDir = fullClose
                    ? (distance > 0.6f
                        ? toTarget / distance
                        : distance > 0.35f
                            ? (toTarget / distance) * Math.Clamp(distance / 0.6f, 0.45f, 1.0f)
                            : Vector2.Zero)
                    : (distance > 0.35f
                        ? (toTarget / distance) * Math.Clamp(distance / 3.0f, 0.45f, 1.0f)
                        : Vector2.Zero);

                urgent = candidate.Action == PressAction.Intercept ||
                         (candidate.Action == PressAction.BlockShot && distance > 1.5f) ||
                         (distance > 2.5f && candidate.Action is PressAction.SupportPress or PressAction.Track) ||
                         (distance > 3.5f && candidate.Action is PressAction.Cover or PressAction.Drop) ||
                         (distance > 5.0f && candidate.Action == PressAction.Screen) ||
                         IsRetreatSprintForced(obs, distance);
            }

            Vector2 candidateFaceDir = candidate.Action == PressAction.BlockShot &&
                                       candidate.TargetPlayerId > 0 &&
                                       TryGetVisibleEntity(obs, candidate.TargetPlayerId, out Vector2 shooterXZ, out _)
                ? SimMath.SafeNormalize(shooterXZ - selfXZ, faceDir)
                : faceDir;
            bool useJockey = candidate.Action == PressAction.Delay && (!urgent || (!isContaining && distance <= 3.0f));
            var command = new FootballerCommand(
                moveDir, candidateFaceDir, urgent, useJockey, attemptTackle, false, false, Vector3.Zero,
                KickIntentType.None, Vector3.UnitX, 0f, 0f);

            _lastCandidates.Add(new UtilityCandidate(
                PressPolicy.ActionNameOf(candidate.Action, attemptTackle), candidate.Score, command)
            {
                TargetXZ = new Vector3(targetXZ.X, 0f, targetXZ.Y),
                Key = DefensiveKey(candidate, attemptTackle)
            });

            if (candidate.IsPrimary) primary = true;
        }

        return primary;
    }

    /// <summary>
    /// The stable identity of a defensive act, so a commitment survives the target moving but not a
    /// change of act or of target player. The support press keeps the old challenge's identity
    /// (<see cref="CandidateKind.Challenge"/> against the carrier) because it <i>is</i> the old challenge,
    /// now resolved by the balance instead of by "I happen to be second nearest".
    /// </summary>
    private static CandidateKey DefensiveKey(in PressCandidate candidate, bool attemptTackle) =>
        candidate.Action switch
        {
            PressAction.SupportPress => new CandidateKey(
                CandidateKind.Challenge, candidate.TargetPlayerId, attemptTackle ? "tackle" : "body"),
            PressAction.Delay => new CandidateKey(CandidateKind.Press, candidate.TargetPlayerId, "delay"),
            PressAction.Cover => new CandidateKey(CandidateKind.Shape, TargetTag: "cover"),
            PressAction.Screen => new CandidateKey(CandidateKind.Shape, TargetTag: "screen"),
            PressAction.Track => new CandidateKey(CandidateKind.Job, TargetTag: "track"),
            PressAction.Intercept => new CandidateKey(CandidateKind.Intercept, TargetTag: "defend"),
            PressAction.BlockShot => new CandidateKey(CandidateKind.Challenge, candidate.TargetPlayerId, "blockshot"),
            PressAction.Drop => new CandidateKey(CandidateKind.Job, TargetTag: "drop"),
            PressAction.Hold => new CandidateKey(CandidateKind.Shape, TargetTag: "hold"),
            _ => CandidateKey.None
        };

    /// <summary>
    /// Phase 5: ball-side midfielders and defenders sprint back on a team <see cref="TurnoverResponse.Retreat"/>
    /// whenever their target is more than 2.0 m away, instead of jogging behind the break.
    /// </summary>
    private static bool IsRetreatSprintForced(in FootballerObservation obs, float distance)
    {
        if (distance <= 2.0f || obs.Stamina01 < 0.35f || obs.TeamTurnover.Response != TurnoverResponse.Retreat) return false;
        if (obs.SelfRole is not (TacticalRole.FullBack or TacticalRole.CenterBack
            or TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder or TacticalRole.Winger))
        {
            return false;
        }

        float refX = obs.BallControllingPlayerId is int carrierId &&
                     TryGetVisibleEntity(obs, carrierId, out Vector2 carrierXZ, out _)
            ? carrierXZ.X
            : obs.PerceivedBallPosition.X;
        return obs.SelfPosition.X * obs.AttackingDirectionX > refX * obs.AttackingDirectionX;
    }

    /// <summary>
    /// Where to run to meet a moving carrier (A2.1). Three "distance ÷ max speed" iterations used to
    /// stand in for this; the reach model knows whether this defender is already running at the
    /// carrier or turning from a standstill, so the lead is no longer the same for both.
    /// </summary>
    private static Vector2 PursuitPoint(in ReachKinematics kinematics, Vector2 targetXZ, Vector2 targetVelXZ)
    {
        if (!SimMath.IsFinite(targetVelXZ) || targetVelXZ.LengthSquared() < 0.25f) return targetXZ;

        return TimeToReachModel.TrySolveInterception(
            kinematics, targetXZ, targetVelXZ, out Vector2 meeting, out _,
            TimeToReachModel.DefaultHorizonSeconds)
            ? meeting
            : targetXZ;
    }

    private static bool TryGetVisibleEntity(
        in FootballerObservation obs,
        int playerId,
        out Vector2 positionXZ,
        out Vector2 velocityXZ)
    {
        foreach (var entity in obs.VisiblePlayers)
        {
            if (entity.PlayerId != playerId) continue;
            positionXZ = new Vector2(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            velocityXZ = new Vector2(entity.EstimatedVelocity.X, entity.EstimatedVelocity.Z);
            return true;
        }

        positionXZ = default;
        velocityXZ = default;
        return false;
    }

    /// <summary>
    /// The whole believed entity, for callers that need its capability band or its sighting age — the
    /// pass-success estimate measures an opponent with <see cref="PerceivedEntity.Capability"/>, never
    /// a live attribute.
    /// </summary>
    private static bool TryGetVisibleEntity(in FootballerObservation obs, int playerId, out PerceivedEntity entity)
    {
        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity candidate = obs.VisiblePlayers[index];
            if (candidate.PlayerId != playerId) continue;
            entity = candidate;
            return true;
        }

        entity = default;
        return false;
    }

    /// <summary>
    /// A5.1/A5.2: emits this decision's run paths as movement candidates.
    ///
    /// The utility is the duty's own base value plus the path's seven scored terms, the same shape the
    /// anchor candidates used (base + lane + space − travel), so a run competes with the shape candidate
    /// and with the other paths on one scale instead of in its own units. The path's current target (its
    /// hold point while the run is timed, its meeting region afterwards) is what the feet are asked for;
    /// <see cref="UtilityCandidate.TargetXZ"/> publishes it so a test can see where the player was sent.
    ///
    /// With no path available for this duty (no space behind the line, nobody to pin, too far from the
    /// box) the duty's anchor is offered instead: a duty with nowhere to run still has a place to stand.
    /// </summary>
    private void AddRunPathCandidates(in FootballerObservation obs, Vector2 dutyAnchorXZ, float offsideLineProjX)
    {
        int count = _runs.Generate(obs, offsideLineProjX, obs.Tick, _ai.MaxRunCandidates);
        if (count == 0)
        {
            AddJobCandidates(obs, dutyAnchorXZ, offsideLineProjX);
            return;
        }

        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float baseUtility = JobBaseUtility(obs.TacticalJob);
        Vector2 faceDir = SimMath.SafeNormalize(ballXZ - selfXZ, obs.SelfFacingXZ);

        for (int i = 0; i < count; i++)
        {
            RunPath path = _runs.PathAt(i);
            RunScoreTerms terms = _runs.TermsAt(i);
            if (!float.IsFinite(terms.Score)) continue;

            Vector2 targetXZ = path.TargetFor(selfXZ, obs.Tick);
            Vector2 toTarget = targetXZ - selfXZ;
            float distance = toTarget.Length();
            Vector2 moveDir = Vector2.Zero;
            if (distance > 0.4f)
            {
                Vector2 runDir = toTarget / distance;
                if (distance > 2.0f && !path.IsHolding(obs.Tick))
                    runDir = SteerAroundImmediateBlocker(obs, selfXZ, runDir);
                moveDir = runDir * Math.Clamp(distance / 3.5f, 0.35f, 1.0f);
            }

            // A forward run is a sprint from the first metre; a hold is a jog at most, and never while the
            // run is being timed into the box.
            bool forward = path.Kind is RunKind.InBehind or RunKind.Overlap or RunKind.Underlap
                or RunKind.LateBoxArrival or RunKind.BlindSideArrival;
            bool sprint = forward && !path.IsHolding(obs.Tick) && distance > 3.0f;

            var command = new FootballerCommand(
                moveDir, faceDir, sprint, false, false, false, false, Vector3.Zero,
                KickIntentType.None, Vector3.UnitX, 0f, 0f);

            _lastCandidates.Add(new UtilityCandidate(
                RunTags.ActionNameOf(path.Kind),
                // A7.2: a team-mate asked this player to run. The request raises the run candidates' value;
                // it does not invent a run for a duty that has none, and it is not a claim on the ball —
                // A5.3's board is still the only place a pass to a run is promised.
                baseUtility + terms.Score + (obs.Calls.Kind == TeamCallKind.Run ? ActionValueScale.CallRunBonus : 0f),
                command)
            {
                TargetXZ = new Vector3(targetXZ.X, 0f, targetXZ.Y),
                Key = RunTags.KeyOf(path.Kind)
            });
        }
    }

    /// <summary>
    /// Belief-only local peel-off steering for off-ball runners: when a defender stands directly in
    /// front of the runner along the straight line to the meeting point, curve around his shoulder
    /// instead of colliding chest-first and stalling in place.
    /// </summary>
    private static Vector2 SteerAroundImmediateBlocker(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 runDir)
    {
        Vector2 right = new(-runDir.Y, runDir.X);
        float closestAhead = float.MaxValue;
        float blockerLateral = 0f;
        bool found = false;

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team == obs.SelfTeam || entity.Role == TacticalRole.Goalkeeper) continue;

            Vector2 rel = new(entity.EstimatedPosition.X - selfXZ.X, entity.EstimatedPosition.Z - selfXZ.Y);
            float ahead = Vector2.Dot(rel, runDir);
            if (ahead <= 0.1f || ahead > 2.6f) continue;

            float lateral = Vector2.Dot(rel, right);
            if (MathF.Abs(lateral) >= 1.05f) continue;

            if (ahead < closestAhead)
            {
                closestAhead = ahead;
                blockerLateral = lateral;
                found = true;
            }
        }

        if (!found) return runDir;

        float peelSign;
        if (MathF.Abs(blockerLateral) > 0.12f)
        {
            peelSign = blockerLateral > 0f ? -1f : 1f;
        }
        else
        {
            // Dead-center blocker: peel toward pitch center (or +right when already centered).
            float centerDot = Vector2.Dot(new Vector2(0f, -selfXZ.Y), right);
            peelSign = centerDot >= 0f ? 1f : -1f;
        }

        float urgency = Math.Clamp((2.6f - closestAhead) / 2.2f, 0.35f, 1.0f);
        return SimMath.SafeNormalize(runDir + right * (peelSign * 0.75f * urgency), runDir);
    }

    /// <summary>
    /// A9.3 part 2: the job candidates' display names, built once. A job candidate's identity is its
    /// <see cref="CandidateKey"/> (kind + target tag + adjusted flag); the action name is a label for the
    /// trace, the inspector and the probes, so caching the text cannot change a decision. Indexed by the
    /// enum's own value: <see cref="TacticalJob"/> is contiguous from <see cref="TacticalJob.Shape"/>.
    /// </summary>
    private static readonly string[] JobActionNames = BuildJobNameTable(prefix: "Job:", suffix: string.Empty);
    private static readonly string[] JobAdjustedActionNames = BuildJobNameTable(prefix: "Job:", suffix: "Adj");
    private static readonly string[] JobTargetTags = BuildJobNameTable(prefix: string.Empty, suffix: string.Empty);

    private static string[] BuildJobNameTable(string prefix, string suffix)
    {
        TacticalJob[] jobs = Enum.GetValues<TacticalJob>();
        var names = new string[jobs.Length];
        for (int index = 0; index < jobs.Length; index++)
            names[(int)jobs[index]] = prefix + jobs[index] + suffix;
        return names;
    }

    /// <summary>
    /// Turns one job anchor into this duty's movement candidates: the anchor itself and, for the duties
    /// that support an attack, a variant stepped out of the nearest opponent's cover shadow (audit F04).
    /// Utility combines the job value with the duty's own position terms and travel cost.
    ///
    /// AIB-09: the two families of duty are classified once (<see cref="IsDefensiveJob"/>) and are scored
    /// on different terms. An attacking duty is asked to be findable and in space; a defensive duty is
    /// asked to sit goal-side of the danger and block the ball/runner lane. Running the attacking path
    /// for a defender was the defect the audit reported: <see cref="StepOutOfCoverShadow"/> pushed a
    /// <c>COVER_GAP</c> protector (and a marker, a cover defender, a line defender) up to six metres away
    /// from the man he was there to cover, and the opened-space reward paid him for the empty grass he
    /// stepped into — so the attacker could run in behind his back.
    ///
    /// 2026-11-24 owner-review note (AIB-09): the depth clamp still applies to every defensive duty. The review
    /// asked to free <see cref="TacticalJob.Marker"/> and <see cref="TacticalJob.CoverDefender"/> from the line
    /// ceiling; three forms of that were measured and none ships without breaking the 5 m
    /// `JobTargetStructureTests` floor — see <see cref="ClampDefensiveJobDepth"/> and `docs/KNOWN_ISSUES.md`.
    /// </summary>
    private void AddJobCandidates(in FootballerObservation obs, Vector2 jobTargetXZ, float offsideLineProjX)
    {
        bool defensiveJob = IsDefensiveJob(obs.TacticalJob);
        bool attackingJob = obs.TacticalJob is TacticalJob.NearOutlet or TacticalJob.ThirdPlayerOption
            or TacticalJob.FarSideWidth or TacticalJob.DepthRun or TacticalJob.Overlap;
        // A5.4: the margin applies before release. A player the ball is already travelling to may work
        // beyond the line — the law settled his position at the contact — so his job target is not pulled
        // back behind it.
        if (attackingJob && obs.PossessingTeam == obs.SelfTeam && !OffsideTactics.IsReleased(obs))
        {
            float maxOnsideProj = OffsideTactics.MaxAttackingProjection(offsideLineProjX);
            if (jobTargetXZ.X * obs.AttackingDirectionX > maxOnsideProj)
                jobTargetXZ.X = obs.AttackingDirectionX * MathF.Max(0f, maxOnsideProj);
        }

        jobTargetXZ = new Vector2(
            Math.Clamp(jobTargetXZ.X, -_pitch.HalfLength + 3.5f, _pitch.HalfLength - 3.5f),
            Math.Clamp(jobTargetXZ.Y, -_pitch.HalfWidth + 2.5f, _pitch.HalfWidth - 2.5f));

        // AIB-09: no defensive duty's target may run forward of the live last line. The allocator's own anchors
        // already live inside the band, but a duty kept from an earlier pass or a fixture that places its own
        // anchor can be forward of it, and the movement point is what the feet obey.
        if (defensiveJob) jobTargetXZ = ClampDefensiveJobDepth(obs, jobTargetXZ);

        float baseUtility = JobBaseUtility(obs.TacticalJob);
        // A9.3 part 2: the names are cached by job, not interpolated per candidate per decision.
        AddJobCandidate(obs, adjusted: false, jobTargetXZ, baseUtility);

        // AIB-09: no stepped-out variant for a defensive duty. Its target is the allocator's goal-side
        // position (the band for the line, the region a line player's slot protects, the standoff beside
        // the marked man); moving that point away from the opponent is the exact failure being fixed.
        if (defensiveJob) return;

        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        if (obs.TacticalJob == TacticalJob.SetPieceThrowSupport &&
            obs.TacticalContext.Restart.IsFor(obs.SelfTeam) &&
            obs.TacticalContext.Restart.Kind == RestartKind.ThrowIn)
        {
            Vector2 separationXZ = ComputeThrowInSeparationTarget(obs, jobTargetXZ, selfXZ);
            if (Vector2.Distance(jobTargetXZ, separationXZ) > 1.0f)
                AddJobCandidate(obs, adjusted: true, separationXZ, baseUtility + 0.04f);
            return;
        }

        Vector2 alternativeXZ = StepOutOfCoverShadow(obs, jobTargetXZ, selfXZ);
        if (Vector2.Distance(jobTargetXZ, alternativeXZ) > 1.5f)
            AddJobCandidate(obs, adjusted: true, alternativeXZ, baseUtility - 0.03f);
    }

    private void AddJobCandidate(
        in FootballerObservation obs,
        bool adjusted,
        Vector2 targetXZ,
        float baseUtility)
    {
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 toTarget = targetXZ - selfXZ;
        float distance = toTarget.Length();
        bool defensiveJob = IsDefensiveJob(obs.TacticalJob);
        bool attackingForwardRun = !defensiveJob &&
                                   obs.PossessingTeam == obs.SelfTeam &&
                                   obs.PerceivedBallPosition.X * obs.AttackingDirectionX > 16f &&
                                   (targetXZ.X - selfXZ.X) * obs.AttackingDirectionX > 2.0f;
        float rampMeters = obs.TacticalJob == TacticalJob.DefensiveLine
            ? 1.0f
            : (attackingForwardRun && obs.TacticalJob == TacticalJob.DepthRun ? 1.5f : 3.5f);
        Vector2 moveDir = distance > 0.4f
            ? (toTarget / distance) * Math.Clamp(distance / rampMeters, 0.35f, 1.0f)
            : Vector2.Zero;

        bool sprint;
        if (obs.TacticalJob == TacticalJob.DefensiveLine)
        {
            sprint = distance > 1.15f || IsRetreatSprintForced(obs, distance);
        }
        else if (defensiveJob)
        {
            bool ballThreatInOwnHalf = obs.PerceivedBallPosition.X * obs.AttackingDirectionX < 0f &&
                                       obs.PerceivedBallVelocity.X * obs.AttackingDirectionX < -0.5f;
            sprint = distance > (ballThreatInOwnHalf ? 3.0f : 5.0f) || IsRetreatSprintForced(obs, distance);
        }
        else if (obs.TacticalJob == TacticalJob.DepthRun)
        {
            sprint = distance > (attackingForwardRun ? 2.2f : 4.0f);
        }
        else if (obs.TacticalJob == TacticalJob.Overlap)
        {
            sprint = distance > 4.0f;
        }
        else if (obs.TacticalJob == TacticalJob.SetPieceThrowSupport && adjusted)
        {
            sprint = distance > 1.2f;
        }
        else if (attackingForwardRun &&
                 ((obs.TacticalJob is TacticalJob.ThirdPlayerOption or TacticalJob.FarSideWidth &&
                   obs.SelfRole != TacticalRole.FullBack) ||
                  (obs.TacticalJob == TacticalJob.Shape &&
                   obs.SelfRole is TacticalRole.Striker or TacticalRole.CentralMidfielder)))
        {
            sprint = distance > 7.5f;
        }
        else
        {
            sprint = distance > 10.0f;
        }

        // AIB-09: one scale, two rules. Both families score the job's own usefulness in [0, 0.60] on top
        // of the 0.90–1.00 job base and pay the same travel cost, so a defensive duty still competes with
        // the shape candidate and with the defensive acts on the scale the rest of the decision uses.
        float travelCost = MathF.Min(distance, 40f) / 30f;
        float utility;
        if (IsDefensiveJob(obs.TacticalJob))
        {
            // AIB-09: goal-side of the man he covers, and standing on a lane that leads to this goal. Each
            // term keeps half credit at the 0.5 "cannot say" neutral, so the score judges how well the
            // assigned position is defended — up to the same 0.60 the attacking terms offered — instead of
            // letting a mediocre but legal position make the player abandon the duty for his shape.
            float goalSide = DefensiveHalfCredit01(EvaluateDefensiveGoalSide01(obs, targetXZ));
            float screen = DefensiveHalfCredit01(EvaluateDefensiveScreen01(obs, targetXZ));
            utility = baseUtility
                      + DefensivePositionWeight * (goalSide + screen)
                      - travelCost;
        }
        else
        {
            float space = EvaluateSpaceFreedom(targetXZ, obs.VisiblePlayers, obs.SelfTeam);
            Vector2 carrierXZ = TryGetCarrierXZ(obs);
            float lane = EvaluateLaneClearance(carrierXZ, targetXZ, obs.VisiblePlayers, obs.SelfTeam);

            utility = baseUtility
                      + 0.30f * lane
                      + 0.30f * space
                      - travelCost;
        }

        Vector2 faceDir = SimMath.SafeNormalize(ballXZ - selfXZ, obs.SelfFacingXZ);
        var command = new FootballerCommand(
            moveDir, faceDir, sprint, false, false, false, false, Vector3.Zero,
            KickIntentType.None, Vector3.UnitX, 0f, 0f);

        _lastCandidates.Add(new UtilityCandidate(
            adjusted ? JobAdjustedActionNames[(int)obs.TacticalJob] : JobActionNames[(int)obs.TacticalJob],
            utility, command)
        {
            TargetXZ = new Vector3(targetXZ.X, 0f, targetXZ.Y),
            // The job is the target identity, and the adjusted point is a variant of the same job, not a
            // different action — that is what lets commitment distinguish "still marking" from "shifted
            // the mark two metres" without inventing a new action every tick.
            Key = new CandidateKey(CandidateKind.Job, TargetTag: JobTargetTags[(int)obs.TacticalJob], Adjusted: adjusted)
        });
    }

    private static Vector2 TryGetCarrierXZ(in FootballerObservation obs)
    {
        if (obs.BallControllingPlayerId is int carrierId)
        {
            foreach (var entity in obs.VisiblePlayers)
            {
                if (entity.PlayerId == carrierId)
                    return new Vector2(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            }
        }

        // The ball itself is the best available reference for a loose ball or a pass in flight.
        return new Vector2(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
    }

    /// <summary>
    /// Stage SP4: quick 2-3 m lateral/checking dart away from the nearest marker when holding
    /// <see cref="TacticalJob.SetPieceThrowSupport"/> during a throw-in so the receiver creates a
    /// clean throwing lane during Ready.
    /// </summary>
    private Vector2 ComputeThrowInSeparationTarget(
        in FootballerObservation obs,
        Vector2 anchorXZ,
        Vector2 selfXZ)
    {
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float nearestDist = 5.0f;
        Vector2 nearestOppXZ = Vector2.Zero;
        bool hasMarker = false;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity entity = obs.VisiblePlayers[i];
            if (entity.Team == obs.SelfTeam) continue;
            Vector2 oppXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float d = Vector2.Distance(selfXZ, oppXZ);
            if (d < nearestDist)
            {
                nearestDist = d;
                nearestOppXZ = oppXZ;
                hasMarker = true;
            }
        }

        if (!hasMarker) return anchorXZ;

        Vector2 awayFromMarker = SimMath.SafeNormalize(selfXZ - nearestOppXZ, new Vector2(-obs.AttackingDirectionX, 0f));
        Vector2 fromBall = SimMath.SafeNormalize(selfXZ - ballXZ, new Vector2(0f, ballXZ.Y >= 0f ? -1f : 1f));
        Vector2 lateral = new(-fromBall.Y, fromBall.X);
        float phaseSign = ((obs.Tick / 45 + obs.SelfId) & 1) == 0 ? 1f : -1f;
        Vector2 dartDir = SimMath.SafeNormalize(awayFromMarker * 0.72f + lateral * (0.28f * phaseSign), awayFromMarker);

        Vector2 candidate = anchorXZ + dartDir * 2.8f;
        candidate.X = Math.Clamp(candidate.X, -_pitch.HalfLength + 3.0f, _pitch.HalfLength - 3.0f);
        candidate.Y = Math.Clamp(candidate.Y, -_pitch.HalfWidth + 2.5f, _pitch.HalfWidth - 2.5f);
        return candidate;
    }

    /// <summary>
    /// Moves a support target out of the nearest opponent's cover shadow, or offers a lateral
    /// alternative when the anchor is already in space.
    /// </summary>
    private static Vector2 StepOutOfCoverShadow(in FootballerObservation obs, Vector2 targetXZ, Vector2 selfXZ)
    {
        float nearestDistance = 12f;
        Vector2 nearestOpponentXZ = Vector2.Zero;
        foreach (var entity in obs.VisiblePlayers)
        {
            if (entity.Team == obs.SelfTeam) continue;
            Vector2 opponentXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float distance = Vector2.Distance(targetXZ, opponentXZ);
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearestOpponentXZ = opponentXZ;
            }
        }

        if (nearestDistance > 6f)
            return targetXZ + new Vector2(0f, targetXZ.Y >= selfXZ.Y ? 4f : -4f);

        Vector2 away = SimMath.SafeNormalize(targetXZ - nearestOpponentXZ, new Vector2(obs.AttackingDirectionX, 0f));
        return targetXZ + away * (6f - nearestDistance);
    }

    private void AddHumanDirectiveCandidate(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ,
        float? offsideLineProjX,
        HumanTeammateDirectiveKind directive)
    {
        float halfLen = _pitch.Length * 0.5f - 2.0f;
        float halfWid = _pitch.Width * 0.5f - 2.0f;
        Vector2 carrierXZ = TryGetCarrierXZ(obs);

        Vector2 targetXZ;
        bool sprint;
        string name;
        string tag;

        if (directive == HumanTeammateDirectiveKind.SendRun)
        {
            float targetX = selfXZ.X + obs.AttackingDirectionX * 14.0f;
            if (offsideLineProjX is float offsideProj)
            {
                float maxOnsideProj = OffsideTactics.MaxAttackingProjection(offsideProj);
                if (targetX * obs.AttackingDirectionX > maxOnsideProj)
                    targetX = obs.AttackingDirectionX * maxOnsideProj;
            }

            targetXZ = new Vector2(
                Math.Clamp(targetX, -halfLen, halfLen),
                Math.Clamp(selfXZ.Y, -halfWid, halfWid));
            sprint = true;
            name = "HumanDirective:SendRun";
            tag = "human-send-run";
        }
        else
        {
            Vector2 awayFromCarrier = SimMath.SafeNormalize(
                selfXZ - carrierXZ,
                new Vector2(-obs.AttackingDirectionX, 0f));
            Vector2 rawTarget = carrierXZ + awayFromCarrier * 6.5f;
            targetXZ = new Vector2(
                Math.Clamp(rawTarget.X, -halfLen, halfLen),
                Math.Clamp(rawTarget.Y, -halfWid, halfWid));
            sprint = Vector2.Distance(selfXZ, targetXZ) > 4.0f;
            name = "HumanDirective:CallShort";
            tag = "human-call-short";
        }

        Vector2 toTarget = targetXZ - selfXZ;
        float dist = toTarget.Length();
        Vector2 moveDir = dist > 0.35f ? toTarget / dist : Vector2.Zero;
        Vector2 faceDir = SimMath.SafeNormalize(ballXZ - selfXZ, obs.SelfFacingXZ);

        var command = new FootballerCommand(
            moveDir, faceDir, sprint, false, false, false, false, Vector3.Zero,
            KickIntentType.None, Vector3.UnitX, 0f, 0f);

        _lastCandidates.Add(new UtilityCandidate(name, 1.85f, command)
        {
            TargetXZ = new Vector3(targetXZ.X, 0f, targetXZ.Y),
            Key = new CandidateKey(CandidateKind.Job, TargetTag: tag)
        });
    }

    private static float JobBaseUtility(TacticalJob job) => job switch
    {
        TacticalJob.DepthRun => 1.00f,
        TacticalJob.ThirdPlayerOption => 0.99f,
        TacticalJob.NearOutlet => 0.97f,
        TacticalJob.FarSideWidth => 0.93f,
        TacticalJob.Overlap => 0.94f,
        TacticalJob.DefensiveCover => 0.90f,
        TacticalJob.CoverDefender => 0.99f,
        TacticalJob.ProtectGap => 0.98f,
        TacticalJob.Marker => 0.97f,
        TacticalJob.SetPieceTaker => 1.05f,
        TacticalJob.SetPieceWall => 1.04f,
        TacticalJob.SetPieceBoxMark => 1.03f,
        TacticalJob.SetPieceBoxZone => 1.02f,
        TacticalJob.SetPieceBoxAttack => 1.02f,
        TacticalJob.SetPieceShortOption => 1.02f,
        TacticalJob.SetPieceThrowSupport => 1.02f,
        TacticalJob.SetPieceRestDefence => 1.00f,
        _ => 0.90f
    };

}
