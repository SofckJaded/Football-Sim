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
    // Passes: to feet, into a run region, a raised alternative where the ground line is blocked.
    // ---------------------------------------------------------------------------------------------

    /// <summary>One pass variant: how it leads the receiver, what it is called and who asked for it.</summary>
    private readonly record struct PassOption(
        Vector2 LeadDirection,
        float LeadMeters,
        float MaxLeadMeters,
        float MinPower01,
        KickIntentType PassType,
        string Tag,
        bool HumanCaller,
        PassArrivalPromise Promise = default,
        // A8.1: the combination this pass would start, if any, as a preference on the action's score.
        // Zero for every pass that is not a combination (and for every decision with combinations off).
        float CombinationPreference = 0f,
        // AIB-02c: whether the receiver has actually committed to the run the lead assumes — an announced
        // meeting region, a promise, or a human who called for the ball. A feet pass is by definition not a
        // promise, so it plans with the planner's uncommitted hedge (PassPlanner.UncommittedLeadMaxMeters);
        // an unadvertised ToRun gets the same hedge plus its own small extra lead.
        bool ReceiverCommittedToRun = true,
        // AUD-P2 / Fix 1.2 (2026-11-23): which progression the pass preference is scored on. A run or
        // through ball is played into the space the runner is heading for, so its progression is the plan's
        // <b>aim point</b> relative to the carrier (<see cref="TryAddGroundPass"/> computes it once the plan
        // exists). A ball to feet keeps the receiver's own ground. Both variants used to read the receiver's
        // feet, so a through ball aimed 12 m past a runner earned exactly the same progress and directness
        // preference as the same ball rolled to his feet — the audit's ToRun-loses-to-ToFeet inversion.
        bool ProgressFromTarget = false,
        // AIB-11 (audit 2026-11-23, finding 6) / 2026-11-24 owner-review correction: the arrival-pace floor,
        // in m/s, a promised pass is timed with. Passed straight into
        // <see cref="PassPlanner.PlanGroundPassToRegion"/>'s <c>minArrivalSpeedMetersPerSecond</c>, which was
        // the dead parameter the AIB-11 fix should have used: a firm *pace* lets the timing solve place the
        // ball near the meet, where a crisp *range* floor struck it seconds early. Zero (the default) means
        // "no pace floor", the planner's pre-AUD-P5 behaviour, and is what every unpromised pass uses.
        float MinArrivalSpeedMetersPerSecond = 0f);

    /// <summary>
    /// Every feasible pass the carrier can play (A4.1), scored with A4.2's success model.
    ///
    /// Two bounds: a cheap pre-rank decides which receivers get a trajectory planned
    /// (<see cref="AiRuntimeConfig.MaxPassTargets"/>), and at most <see cref="MaxLoftedCandidates"/>
    /// raised alternatives are offered per decision.
    /// </summary>
    private void AddPassCandidates(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector2 selfXZ,
        float offsideLineProjX,
        bool underHeavyPressure)
    {
        // A call is this team's instruction only. An opponent's call must not release this carrier's
        // normal pass delay (audit: identical away observations generated a pass only when home called).
        bool humanCalled = _communication?.IsActiveCallFor(obs.SelfTeam) == true;
        // Tempo (team): a high-tempo side releases the ball sooner after receiving it.
        float passTriggerSeconds = Math.Clamp(0.45f - 0.30f * (obs.TeamProfile.Tempo01 - 0.55f), 0.20f, 0.65f);
        // AUD-P6 / Fix 5.1 (2026-11-23): the tempo delay is kept for routine, lateral and safe passes —
        // it is the calibrated release lever and is neither deleted nor lowered. What changes is that a
        // *penetrative* ball is evaluated on the first touch instead of being suppressed with everything
        // else: a promised/advertised run, the carrier-initiated ToSpace pass (AUD-P3), and a plain pass
        // whose geometric aim point would already be a line break (gated cheaply below, before planning).
        // The alternative — a receiver taking a settling touch while a wide-open runner goes — is the
        // audit's Capture 1: the first touch generated zero pass candidates while the carry bonus won.
        //
        // The penetrative window is *scaled*, not zero (see PenetrativeReleaseScale): a zero lockout was
        // tried first and deleted the AUD-F18 tempo trait (every tempo released on tick 1), so a
        // penetrative ball waits a fraction of the team's own routine trigger instead.
        // Batch 4.2: a OneTwo wall-pass receiver bypasses the routine tempo hold for his continuation
        // layoff so the return ball arrives on the first touch before the presser recovers.
        bool oneTwoReceiverReady = _ai.EnableCombinations &&
                                   obs.Combination.IsReceiver &&
                                   obs.Combination.Kind == CombinationKind.OneTwo;
        bool tempoReady = _timeOnBall >= passTriggerSeconds || underHeavyPressure || humanCalled;
        bool penetrativeReady = _timeOnBall >= passTriggerSeconds * PenetrativeReleaseScale;
        if (!tempoReady && !penetrativeReady && !oneTwoReceiverReady) return;
        bool penetrativeOnly = !tempoReady;
        bool oneTwoLayoffOnly = !tempoReady && !penetrativeReady && oneTwoReceiverReady;

        RankPassTargets(obs, ballXZ, offsideLineProjX, humanCalled, underHeavyPressure);

        // A8.2: the shallow search examines the best few first actions from the carrier's own picture and
        // fills the proposal table before the pass candidates are priced. Receivers it did not propose for
        // keep A8.1's heuristic trigger below, so the search is a bounded improvement on the best options
        // rather than a replacement that silences the rest of the pass set.
        //
        // AUD-P6 / Fix 5.1: the search stays behind the tempo gate. It is the expensive branch (a bounded
        // tree of continuations, each a fresh plan and estimate) and a first-touch release is a one-touch
        // ball, not a combination the carrier has had time to set up; making it first-touch too would spend
        // the A8.2 budget on a decision that is by definition taken before the touch settles.
        if (!penetrativeOnly && _ai.EnableCombinations && CanInitiateCombination(obs) && CanUseShallowSearch(obs))
            RunCombinationSearch(obs, ballXZ, offsideLineProjX);

        int loftedBudget = MaxLoftedCandidates;
        int lobbedSpaceBudget = MaxLobbedSpaceCandidates;
        // AIB-02e: under heavy pressure the ordinary ground set falls back to the delivery floor. The
        // emergency release exists because the alternative is a tackle, so filtering every pressured outlet
        // at the raised ordinary floor would re-create the report's "carrier does nothing" defect through a
        // different gate.
        float groundCompletionFloor = underHeavyPressure
            ? MinViableDeliveryCompletion01
            : MinViableCompletion01;
        for (int index = 0; index < _passTargetCount; index++)
        {
            if (oneTwoLayoffOnly && _passTargetIds[index] != obs.Combination.ContinuationTargetId) continue;
            if (!TryGetVisibleEntity(obs, _passTargetIds[index], out PerceivedEntity mate)) continue;
            AddPassesToMate(
                obs, mate, ballXZ, selfXZ, offsideLineProjX, humanCalled, groundCompletionFloor,
                penetrativeOnly, underHeavyPressure, ref loftedBudget, ref lobbedSpaceBudget);
        }

        // M1 / AUD-P6 / Phase 2.2: a settling decision builds no *routine* pass set (the pre-rank above was
        // filled only to choose which receivers get a penetrative probe). Restoring `_passTargetCount = 0`
        // keeps the pre-rank buffer strictly representing the routine pass set built this decision so
        // downstream filters (`WasOfferedAsPassTarget`) never observe penetrative-only probes as routine passes.
        if (penetrativeOnly) _passTargetCount = 0;
    }

    /// <summary>
    /// Adds the feet and run-region variants for one receiver, plus the carrier-initiated space ball
    /// (AUD-P3) and its raised alternative.
    ///
    /// <paramref name="penetrativeOnly"/> is AUD-P6 / Fix 5.1's tempo answer: when the carrier is inside the
    /// routine pass delay only the high-value penetrative balls are built (a promised/advertised run, the
    /// new <c>ToSpace</c> probe and — cheaply pre-gated on pure geometry — a line-breaking feet ball). The
    /// routine feet pass, the uncommitted sprint ball, the combination proposal and the raised alternative
    /// keep waiting, which is what preserves the calibrated tempo behaviour.
    /// </summary>
    private void AddPassesToMate(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        Vector2 selfXZ,
        float offsideLineProjX,
        bool humanCalled,
        float groundCompletionFloor,
        bool penetrativeOnly,
        bool underHeavyPressure,
        ref int loftedBudget,
        ref int lobbedSpaceBudget)
    {
        bool isHumanCaller = humanCalled && mate.PlayerId == _communication!.HumanCallForPassPlayerId;
        if (!IsPassTargetEligible(obs, mate, ballXZ, offsideLineProjX, humanCalled,
                out float forwardMeters, out _, underHeavyPressure))
            return;

        Vector2 mateVelocityXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        float rawDistance = Vector2.Distance(ballXZ, mateXZ);
        bool withinGroundRange = rawDistance <= MaxPassDistanceMeters;

        bool anyGroundPass = false;
        bool anyLaneBlocked = false;
        float bestGroundLaneClearance = 0f;
        bool anyLowCompletion = false;

        if (isHumanCaller)
        {
            HumanPassCallKind callKind = _communication!.HumanCallKind;
            if (callKind == HumanPassCallKind.Lofted)
            {
                Vector2 raisedTarget = LeadRaisedTarget(obs, mate, ballXZ, mateXZ);
                bool addedLofted = AddLoftedPass(obs, mate, ballXZ, raisedTarget, humanCaller: true);
                if (!addedLofted && withinGroundRange)
                {
                    var fallbackOption = new PassOption(
                        LeadDirection: Vector2.Zero,
                        LeadMeters: 0f,
                        MaxLeadMeters: 5f,
                        MinPower01: Math.Clamp(0.30f + rawDistance / 40f, 0.35f, 0.75f),
                        PassType: KickIntentType.GroundPass,
                        Tag: "ToFeet",
                        HumanCaller: true,
                        ProgressFromTarget: false);
                    anyGroundPass = TryAddGroundPass(
                        obs, mate, fallbackOption, ballXZ, selfXZ, forwardMeters, groundCompletionFloor, out anyLaneBlocked);
                }
            }
            else
            {
                bool playIntoSpace = callKind == HumanPassCallKind.Through;
                Vector2 leadDirection = mateVelocityXZ.Length() > 0.5f
                    ? Vector2.Normalize(mateVelocityXZ)
                    : new Vector2(obs.AttackingDirectionX, 0f);
                var callerOption = new PassOption(
                    LeadDirection: leadDirection,
                    LeadMeters: playIntoSpace ? Math.Clamp(rawDistance * 0.28f, 5f, 14f) : 0f,
                    MaxLeadMeters: playIntoSpace ? 10f : 5f,
                    MinPower01: Math.Clamp(0.30f + rawDistance / 40f, 0.35f, 0.75f),
                    PassType: playIntoSpace ? KickIntentType.ThroughPass : KickIntentType.GroundPass,
                    Tag: playIntoSpace ? "Through" : "ToFeet",
                    HumanCaller: true,
                    ProgressFromTarget: playIntoSpace);
                anyGroundPass = TryAddGroundPass(
                    obs, mate, callerOption, ballXZ, selfXZ, forwardMeters, groundCompletionFloor, out anyLaneBlocked);
            }
        }
        else
        {
            float combinationPreference = 0f;
            bool hasTightWallPassProposal = false;
            if (withinGroundRange && _ai.EnableCombinations && CanInitiateCombination(obs))
            {
                if (!penetrativeOnly)
                {
                    if (!TryGetCombinationProposal(mate.PlayerId, out CombinationProposal proposal) &&
                        TryBuildCombinationProposal(obs, mate, ballXZ, selfXZ, offsideLineProjX, rawDistance,
                            out proposal))
                    {
                        RememberCombinationProposal(proposal);
                    }
                }
                else if (!TryGetCombinationProposal(mate.PlayerId, out CombinationProposal tightProposal) &&
                         TryBuildTightOneTwoProposal(obs, mate, ballXZ, selfXZ, offsideLineProjX, rawDistance,
                             out tightProposal))
                {
                    RememberCombinationProposal(tightProposal);
                }

                if (TryGetCombinationProposal(mate.PlayerId, out CombinationProposal activeProposal))
                {
                    combinationPreference = CombinationInitiationBonus * activeProposal.Confidence01 * CombinationSkillScale(obs)
                                            + activeProposal.BaitBonus;
                    hasTightWallPassProposal = activeProposal.IsTightWallPass;
                }
            }

            bool isOneTwoContinuationMate = _ai.EnableCombinations &&
                                            obs.Combination.IsReceiver &&
                                            obs.Combination.Kind == CombinationKind.OneTwo &&
                                            obs.Combination.ContinuationTargetId == mate.PlayerId;

            bool feetBlocked = false;
            if (withinGroundRange &&
                (!penetrativeOnly || isOneTwoContinuationMate || hasTightWallPassProposal || IsFirstTouchLineBreak(obs, ballXZ, mateXZ)))
            {
                var feet = new PassOption(
                    Vector2.Zero, 0f, FeetPassMaxLeadMeters, 0f, KickIntentType.GroundPass, "ToFeet", false,
                    CombinationPreference: combinationPreference, ReceiverCommittedToRun: false);
                bool addedFeet = TryAddGroundPass(
                    obs, mate, feet, ballXZ, selfXZ, forwardMeters, groundCompletionFloor,
                    out bool blocked, out float feetLaneClearance, out bool feetLowCompletion);
                anyGroundPass = addedFeet;
                if (addedFeet)
                    bestGroundLaneClearance = MathF.Max(bestGroundLaneClearance, feetLaneClearance);
                feetBlocked = blocked;
                anyLowCompletion |= feetLowCompletion;
            }

            bool addedRun = false;
            bool runHadPromisedTarget = false;
            PassArrivalPromise blockedRunPromise = default;
            if (TryBuildRunPassOption(obs, mate, offsideLineProjX, out PassOption run))
            {
                if (!penetrativeOnly || isOneTwoContinuationMate || run.Promise.IsPresent)
                {
                    if (withinGroundRange)
                    {
                        run = run with { CombinationPreference = combinationPreference };
                        addedRun = TryAddGroundPass(
                            obs, mate, run, ballXZ, selfXZ, forwardMeters, groundCompletionFloor,
                            out bool runBlocked, out float runLaneClearance, out bool runLowCompletion);
                        anyGroundPass |= addedRun;
                        if (addedRun)
                            bestGroundLaneClearance = MathF.Max(bestGroundLaneClearance, runLaneClearance);
                        feetBlocked |= runBlocked;
                        anyLowCompletion |= runLowCompletion;
                    }

                    if (!addedRun && run.Promise.IsPresent &&
                        (run.Promise.TargetXZ.X - ballXZ.X) * obs.AttackingDirectionX >= 6f)
                    {
                        runHadPromisedTarget = true;
                        blockedRunPromise = run.Promise;
                    }
                }
            }

            bool addedSpaceGround = false;
            bool spaceGroundBlocked = false;
            float spaceGroundLane = 1f;
            if (TryBuildSpacePassOption(
                    obs, mate, ballXZ, offsideLineProjX, addedRun,
                    out PassOption space,
                    out bool hasLobSpace,
                    out Vector2 lobSpaceTargetXZ,
                    out PassArrivalPromise lobSpacePromise,
                    out bool spaceProbeLaneBlocked))
            {
                addedSpaceGround = TryAddGroundPass(
                    obs, mate, space, ballXZ, selfXZ, forwardMeters, groundCompletionFloor,
                    out spaceGroundBlocked, out spaceGroundLane, out _);
            }
            spaceGroundBlocked |= spaceProbeLaneBlocked;

            // ai81 (Batch 3): offer KickIntentType.LobbedThroughPass ("LobToSpace") when a ground
            // through-ball into space or an advertised run is blocked, fails roll-out/range, or faces a
            // degraded ground corridor while the runner is attacking space (near/behind the defensive line,
            // running forward, or fulfilling an advertised run).
            if (lobbedSpaceBudget > 0)
            {
                bool isForwardRunner = mateVelocityXZ.X * obs.AttackingDirectionX >= 2.5f;
                bool groundSpaceBlockedOrDegraded = spaceGroundBlocked ||
                                                    (addedSpaceGround && spaceGroundLane < 0.45f) ||
                                                    (!addedSpaceGround && feetBlocked);
                bool lobFromSpace = hasLobSpace && groundSpaceBlockedOrDegraded;
                if (lobFromSpace)
                {
                    float lobProj = lobSpaceTargetXZ.X * obs.AttackingDirectionX;
                    float lobForwardGain = (lobSpaceTargetXZ.X - ballXZ.X) * obs.AttackingDirectionX;
                    bool behindLine = lobProj > offsideLineProjX - 2.0f;
                    // ai89: allow LobToSpace into open wide/half-space channels behind a pressing full-back
                    // even when the opposing CB line sits deep, as long as the probe gains >= 10 m with a
                    // decisive race win (>= 0.86 confidence) and the ground lane is blocked.
                    bool wideOrHalfSpaceBreak = lobForwardGain >= 10.0f &&
                                                MathF.Abs(lobSpaceTargetXZ.Y) >= SpaceProbeWideMinLateralMeters &&
                                                lobSpacePromise.Confidence01 >= 0.86f &&
                                                (spaceGroundBlocked || feetBlocked);
                    bool penetrativeWideBreak = wideOrHalfSpaceBreak && lobForwardGain >= 12.0f;
                    bool lobWorthy = behindLine ||
                                     (lobProj > offsideLineProjX - 5.0f && isForwardRunner) ||
                                     wideOrHalfSpaceBreak;
                    if (lobWorthy && (!penetrativeOnly || behindLine || penetrativeWideBreak))
                    {
                        float lobMinCompletion = behindLine ? 0.42f : 0.54f;
                        if (TryAddLobbedSpacePass(obs, mate, ballXZ, offsideLineProjX, lobSpaceTargetXZ, lobSpacePromise, lobMinCompletion))
                            lobbedSpaceBudget--;
                    }
                }
                else if (runHadPromisedTarget && feetBlocked)
                {
                    bool behindLine = blockedRunPromise.TargetXZ.X * obs.AttackingDirectionX > offsideLineProjX - 2.0f;
                    if (!penetrativeOnly || behindLine)
                    {
                        if (TryAddLobbedSpacePass(obs, mate, ballXZ, offsideLineProjX, blockedRunPromise.TargetXZ, blockedRunPromise))
                            lobbedSpaceBudget--;
                    }
                }
            }

            anyLaneBlocked = feetBlocked;
        }

        // The raised alternative is offered when the ground route is physically blocked, refused as
        // low-completion over a medium+ distance, survives only through a degraded corridor, or (ai81)
        // when the receiver is a recognized long/crossfield switch target or pressured forward outlet.
        bool groundBlockedOrPoor = (anyLaneBlocked && !anyGroundPass)
                                   || (anyLowCompletion && !anyGroundPass && rawDistance >= 12f)
                                   || (anyGroundPass && bestGroundLaneClearance < 0.55f && rawDistance >= 14f);
        bool isLongAerialTarget = rawDistance > MaxPassDistanceMeters;
        bool isSwitchAerialTarget = rawDistance >= 18f &&
                                    ((CanRecognizeSwitch(obs) &&
                                      SwitchRecognition.IsSwitchGeometry(obs, mateXZ, ballXZ, _pitch.HalfLength)) ||
                                     (obs.Calls.Kind == TeamCallKind.Switch &&
                                      obs.Calls.NamedPlayerId == mate.PlayerId));
        // ai89: permit first-touch lofted balls during penetrativeOnly specifically for recognized wide
        // switches, keeping routine or blocked-lane lobs behind the tempo gate so ground passes are priced first.
        bool isPenetrativeAerial = isSwitchAerialTarget;
        if ((!penetrativeOnly || isPenetrativeAerial) &&
            (groundBlockedOrPoor || isLongAerialTarget || isSwitchAerialTarget) &&
            loftedBudget > 0 &&
            !isHumanCaller)
        {
            Vector2 raisedTarget = mateXZ;
            RunAdvertisement advert = default;
            bool announced = false;
            if (_communication is not null)
            {
                announced = _communication.Runs.TryGetAdvertisement(
                                obs.SelfTeam, mate.PlayerId, obs.Tick, out advert) &&
                            advert.MeetTick > obs.Tick;
            }

            if (announced)
            {
                raisedTarget = advert.MeetXZ;
            }
            else
            {
                raisedTarget = LeadRaisedTarget(obs, mate, ballXZ, mateXZ);
            }

            if (AddLoftedPass(obs, mate, ballXZ, raisedTarget)) loftedBudget--;
        }
    }

    /// <summary>
    /// AIB-02c: where an unled raised ball should be aimed — the receiver's current position plus his own
    /// velocity over the flight the raised model expects for that ball, capped by
    /// <see cref="LoftedUncommittedLeadMaxMeters"/>. The hang time is estimated at his current position
    /// (first order: the lead only has to be right to within a metre or so, and re-estimating it after the
    /// lead would make the aim depend on its own output). No opponent data and no promise are used; a
    /// stationary receiver is aimed at his feet exactly as before.
    /// </summary>
    private Vector2 LeadRaisedTarget(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        Vector2 mateXZ)
    {
        Vector2 velocity = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
        float speed = velocity.Length();
        if (speed < 0.5f) return mateXZ;

        float lane = EvaluateLaneClearance(ballXZ, mateXZ, obs.VisiblePlayers, obs.SelfTeam);
        LoftedPassTerms nominal = _passSuccess.EstimateLofted(obs, mate, Vector2.Distance(ballXZ, mateXZ), lane);
        if (!nominal.Feasible) return mateXZ;

        float leadLength = MathF.Min(speed * nominal.FlightTimeSeconds, LoftedUncommittedLeadMaxMeters);
        Vector2 target = mateXZ + (velocity / speed) * leadLength;
        target.X = Math.Clamp(target.X, -_pitch.HalfLength + 1f, _pitch.HalfLength - 1f);
        target.Y = Math.Clamp(target.Y, -_pitch.HalfWidth + 1f, _pitch.HalfWidth - 1f);
        return target;
    }

    /// <summary>
    /// Builds the pass into the runner (A4.1's <c>ToRun</c>), in two forms (A5.3).
    ///
    /// When the team has heard this receiver advertise a run, the option is that region and that arrival:
    /// the ball is timed to where he said he will be, and the pass model prices the promise instead of
    /// guessing a lead from his velocity. Nothing is added on top of the advertised region — a ten-metre
    /// push past it would be exactly the blindness A5.3 removes.
    ///
    /// Without an advertisement the pre-A5.3 variant stands, tightened by AIB-02c: a genuine run (a
    /// receiver <b>sprinting</b>, not coming back, with room ahead) led by
    /// <see cref="UncommittedThroughLeadMeters"/> along his run and planned with the planner's uncommitted
    /// hedge. It is kept because most off-ball players have no advertised region at any given instant — the
    /// run set is bounded per duty — and a side that only ever passed to announced runs would stop playing
    /// into space entirely. What it no longer is: a full <see cref="ThroughLeadMeters"/> push on top of the
    /// velocity x flight lead, up to <see cref="RunPassMaxLeadMeters"/> (25 m), for a man who promised
    /// nothing.
    ///
    /// <b>AIB-11 (audit 2026-11-23, finding 6), corrected by the 2026-11-24 owner review (item B).</b> Pre-fix
    /// all three variants passed <c>MinPower01: 0f</c>, so the <i>promised</i> variant — whose plan is the
    /// timed-region planner — could only be as firm as the meeting time demanded: an advertised run 2 s away
    /// produced a 0.25–0.35-power roller whose flight the lane test then hard-rejected, exactly the audit's
    /// "still fires slow rollers and gets blocked" finding. The first fix forced <see cref="PassPlanner.MinCrispPower01"/>
    /// (the 9.0 m/s crisp <i>range</i> floor) onto every path, which over-corrected: measured on the review's
    /// geometry, a normal advertised run 16–20 m away with a meet 2.0–2.3 s away was struck to arrive 1.15–1.30 s,
    /// so its promise mistiming was ≈0.63 s, its timing term 0 and its completion ≈0.02 — rejected as
    /// `low-completion`, i.e. the run ball was starved out by the very floor meant to serve it.
    ///
    /// <para><b>2026-11-24 review correction, second cut:</b> the promised paths (advertised run, one-two
    /// return) now choose their power with <see cref="ChoosePromisedRunPower"/>: the <b>crisp floor</b> is
    /// kept while it is on time, and the stated <b>arrival pace</b>
    /// (<see cref="RunPassMinArrivalSpeedMetersPerSecond"/>, 6.0 m/s) is used only when the crisp floor would
    /// arrive more than the promise's own timing tolerance early — the review's starved far-meet case. The
    /// literal "paced floor always" line was measured and refined: for a <i>short</i> advertised meet the
    /// paced floor strikes <b>gentler</b> than the crisp one (11.2 m ball, 1.02 s meet: 0.55 power / 1.00 s
    /// against 0.60 / 0.93 s), so the ball is later and the lane test can reject it — the slow-roller defect
    /// AIB-11 exists to remove, in miniature; the same change flipped the `box-cross` passage and tripped the
    /// protected A3.4 off-ball-target gate at 4.93 m. Keeping the crisp ball when it is on time also keeps the
    /// review's fix product-shaped: only the balls that were actually starved change.
    ///
    /// The remaining over-run of a paced ball is refused by the one shared roll-out criterion
    /// (<see cref="RolledPastPromiseMeters"/> in <see cref="TryAddGroundPass"/>), which is stronger than any
    /// power floor. The uncommitted variant is <c>MinPower01: 0f</c>: it has no promise, its plan is the untimed
    /// <see cref="PassPlanner.PlanGroundPass"/> solve (not <see cref="PassPlanner.PlanGroundPassToRegion"/>), so
    /// a floor measured at the furthest legal meeting point only over-firms a ball whose meeting is unknown —
    /// that was the review's "far-meeting floor" defect. Its lead hedge, the offside gate and the commitment
    /// rules are untouched.</para>
    /// </summary>
    private bool TryBuildRunPassOption(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        float offsideLineProjX,
        out PassOption option)
    {
        option = default;
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);

        if (_communication is not null &&
            _communication.Runs.TryGetAdvertisement(obs.SelfTeam, mate.PlayerId, obs.Tick, out RunAdvertisement advert) &&
            advert.MeetTick > obs.Tick)
        {
            float arriveInSeconds = advert.TicksUntilMeeting(obs.Tick) * SimConstants.FixedDeltaTime;
            float reachHorizon = MathF.Max(TimeToReachModel.DefaultHorizonSeconds, arriveInSeconds + 0.25f);
            ReachEstimate liveReach = TimeToReachModel.ToPoint(
                ReachKinematics.FromEntity(mate),
                advert.MeetXZ,
                reachHorizon);
            // ai80: reject unreachable forward/box run adverts so carriers never launch ToRun balls into
            // empty grass 14+ m ahead of a runner who cannot arrive inside the horizon (CheckShort keeps
            // its promise fallback for synthetic backward-check fixtures).
            if (!liveReach.Reachable && advert.Kind != RunKind.CheckShort) return false;

            bool behindSchedule = liveReach.Reachable && liveReach.Seconds > arriveInSeconds;
            float effectiveArriveSeconds = behindSchedule ? liveReach.Seconds : arriveInSeconds;
            float receiverRealArrival = effectiveArriveSeconds;
            float runDistance = Vector2.Distance(ballXZ, advert.MeetXZ);
            float crispFloor = _passPlanner.MinCrispPower01(runDistance);
            bool hasCrispFlight = _passPlanner.TryGetFlightTime(crispFloor, runDistance, out float crispFlight);

            // Choose crisp vs 6.0 m/s paced floor against the advertised meet (AIB-11), keeping on-time
            // advertised runs crisp and far meets at 6.0 m/s paced.
            ChoosePromisedRunPower(
                ballXZ,
                advert.MeetXZ,
                arriveInSeconds,
                advert.MeetRadiusMeters,
                out float runMinPower01,
                out float runMinArrivalSpeed);

            // ai80: clamp planned arrival to >= crispFlight when using crispFloor so a short/expiring advert
            // (arriveInSeconds < crispFlight) never drives PlanGroundPassToRegion's bisection upward to
            // Power01 = 1.00 (19.5 m/s rockets).
            float plannedArriveSeconds = runMinPower01 > 0f && hasCrispFlight
                ? MathF.Max(effectiveArriveSeconds, crispFlight)
                : effectiveArriveSeconds;

            // ai81 (Batch 4.1): when crispFloor on a medium/long advertised run (>= 10 m) would arrive early
            // enough to overrun the alignment-aware catch radius or roll out of play at receiverRealArrival,
            // rescue it with 6.0 m/s paced timing (mirroring OneTwo) whenever the paced corridor is open.
            // Crisp balls that stay catchable keep crispFloor bit-identical (preserving AIB-11 on-time runs).
            if (runMinPower01 > 0f && runDistance >= 10f && hasCrispFlight &&
                liveReach.Reachable && liveReach.Seconds > crispFlight + 0.05f)
            {
                float crispCheckTime = receiverRealArrival + SpaceReceiverReactionSeconds;
                float crispBallDist = _passPlanner.BallDistanceAtTime(runMinPower01, crispCheckTime);
                float crispRollPast = crispBallDist - runDistance;
                Vector2 matePosXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
                Vector2 aimDir = SimMath.SafeNormalize(advert.MeetXZ - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
                Vector2 runDir = SimMath.SafeNormalize(advert.MeetXZ - matePosXZ, aimDir);
                float align01 = Math.Clamp(Vector2.Dot(aimDir, runDir), 0f, 1f);
                float alignedRadius = EffectivePromiseCatchRadiusMeters(runDistance);
                float perpRadius = MathF.Min(alignedRadius, PassSuccessModel.LaneStepInReachMeters + 0.80f);
                float runCatchRadius = perpRadius + (alignedRadius - perpRadius) * align01;
                Vector2 crispBallPos = ballXZ + aimDir * crispBallDist;
                bool crispOverruns = crispRollPast > runCatchRadius ||
                                     MathF.Abs(crispBallPos.X) > _pitch.HalfLength ||
                                     MathF.Abs(crispBallPos.Y) > _pitch.HalfWidth;
                if (crispOverruns)
                {
                    float pacedArrive = MathF.Max(effectiveArriveSeconds, liveReach.Seconds + 0.08f);
                    PassPlan pacedProbe = _passPlanner.PlanGroundPassToRegion(
                        ballXZ, advert.MeetXZ, pacedArrive,
                        minPower01: 0f, minArrivalSpeedMetersPerSecond: RunPassMinArrivalSpeedMetersPerSecond);
                    if (pacedProbe.Feasible && !_passSuccess.IsLaneBlocked(pacedProbe, obs))
                    {
                        runMinPower01 = 0f;
                        runMinArrivalSpeed = RunPassMinArrivalSpeedMetersPerSecond;
                        plannedArriveSeconds = pacedArrive;
                    }
                }
            }

            option = new PassOption(
                LeadDirection: Vector2.Zero,
                LeadMeters: 0f,
                MaxLeadMeters: RunPassMaxLeadMeters,
                // 2026-11-24 review correction (AIB-11) / ai80: crisp while on time, paced when starved or
                // overrunning, and never over-powered for a short/expiring advert.
                MinPower01: runMinPower01,
                MinArrivalSpeedMetersPerSecond: runMinArrivalSpeed,
                PassType: KickIntentType.ThroughPass,
                Tag: RunPassTag,
                HumanCaller: false,
                Promise: new PassArrivalPromise(
                    advert.MeetXZ,
                    plannedArriveSeconds,
                    advert.MeetRadiusMeters,
                    advert.Promise01(obs.Tick),
                    ContestArrivalSeconds: receiverRealArrival),
                // AUD-P2: a promised ball into a run is scored on the announced region, not on the feet.
                ProgressFromTarget: true);
            return true;
        }

        // A8.1: a one-two contract is its own promise. The initiator named the return region and the meeting
        // tick when he made the pass, and there is no advertisement to read, so the ball is timed to that
        // region instead of to his current feet. A third-player contract deliberately does not do this: its
        // continuation belongs to the third man's advertised run, so if that announcement is gone the receiver
        // abandons the contract rather than playing the ball into a region nobody is running into.
        if (_ai.EnableCombinations && obs.Combination.IsReceiver &&
            obs.Combination.Kind == CombinationKind.OneTwo &&
            obs.Combination.ContinuationTargetId == mate.PlayerId &&
            obs.Combination.ExpectedArrivalTick > obs.Tick + 2)
        {
            // Batch 4.3: for human-initiated give-and-go contracts (DynamicReturnLead), lead the human's
            // live perceived position + velocity rather than freezing pre-pass ReturnXZ, preserving full
            // directional freedom on the human's return run.
            Vector2 returnTargetXZ = obs.Combination.DynamicReturnLead
                ? ComputeDynamicOneTwoReturnTarget(obs, mate, ballXZ, offsideLineProjX)
                : obs.Combination.ReturnXZ;

            ReachEstimate liveReach = TimeToReachModel.ToPoint(
                ReachKinematics.FromEntity(mate),
                returnTargetXZ,
                TimeToReachModel.DefaultHorizonSeconds);
            if (!liveReach.Reachable) return false;

            float arriveInSeconds = (obs.Combination.ExpectedArrivalTick - obs.Tick) * SimConstants.FixedDeltaTime;
            float returnDistance = Vector2.Distance(ballXZ, returnTargetXZ);
            float crispFloor = _passPlanner.MinCrispPower01(returnDistance);
            float minReasonableFlight = _passPlanner.TryGetFlightTime(crispFloor, returnDistance, out float crispFlight)
                ? crispFlight
                : arriveInSeconds;
            float effectiveArriveSeconds;
            float oneTwoMinPower01;
            float oneTwoMinArrivalSpeed;
            float effectiveInitiatorReach = liveReach.Seconds + (liveReach.Seconds > 0.45f ? SpaceReceiverReactionSeconds : 0f);
            if (effectiveInitiatorReach > minReasonableFlight + 0.02f)
            {
                // ai68 (Task 3) + reaction-aware pacing: when the crisp ball would arrive before the
                // initiator physically reaches ReturnXZ (including kick-recognition reaction time for
                // mid-stride runners), weight the return cleanly to effectiveInitiatorReach + 0.06 s
                // using the 6.0 m/s paced floor so the ball meets the runner right on the X instead of
                // rolling past him.
                float weightedArrive = effectiveInitiatorReach + 0.06f;
                effectiveArriveSeconds = liveReach.Seconds >= arriveInSeconds
                    ? MathF.Max(arriveInSeconds, weightedArrive)
                    : weightedArrive;
                oneTwoMinPower01 = 0f;
                oneTwoMinArrivalSpeed = RunPassMinArrivalSpeedMetersPerSecond;
            }
            else
            {
                // Initiator is already at/next to ReturnXZ when the crisp ball arrives: preserve ai67 crisp timing.
                effectiveArriveSeconds = MathF.Max(liveReach.Seconds, MathF.Min(arriveInSeconds, minReasonableFlight));
                ChoosePromisedRunPower(
                    ballXZ,
                    returnTargetXZ,
                    effectiveArriveSeconds,
                    obs.Combination.ReturnRadiusMeters,
                    out oneTwoMinPower01,
                    out oneTwoMinArrivalSpeed);
            }
            option = new PassOption(
                LeadDirection: Vector2.Zero,
                LeadMeters: 0f,
                MaxLeadMeters: RunPassMaxLeadMeters,
                // 2026-11-24 review correction (AIB-11): the same crisp-while-on-time / paced-when-starved rule
                // as the advertised path; the return region is a promise too, so it is timed the same way and
                // rolled out the same way.
                MinPower01: oneTwoMinPower01,
                MinArrivalSpeedMetersPerSecond: oneTwoMinArrivalSpeed,
                PassType: KickIntentType.ThroughPass,
                Tag: RunPassTag,
                HumanCaller: false,
                Promise: new PassArrivalPromise(
                    returnTargetXZ,
                    effectiveArriveSeconds,
                    obs.Combination.ReturnRadiusMeters,
                    obs.Combination.Promise01(obs.Tick),
                    ContestArrivalSeconds: liveReach.Seconds),
                // AUD-P2: the one-two's return region is a run target, so the progression follows the region.
                ProgressFromTarget: true);
            return true;
        }

        if (!RunsIntoSpace(obs, mate, offsideLineProjX)) return false;

        Vector2 mateVelocityXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
        // AIB-02c: a ball into space needs a man actually sprinting into it when nobody has promised the run.
        // RunsIntoSpace's floor (1.5 m/s) is a jog; a lead that assumes a jog keeps going for a whole flight
        // is exactly the guess the audit found punishing the side, so the uncommitted variant is stricter.
        if (mateVelocityXZ.Length() < MinUncommittedRunSpeed) return false;

        option = new PassOption(
            LeadDirection: Vector2.Normalize(mateVelocityXZ),
            LeadMeters: UncommittedThroughLeadMeters,
            MaxLeadMeters: PassPlanner.UncommittedLeadMaxMeters,
            // 2026-11-24 review correction (AIB-11): back to 0. This variant has no promise and its plan is the
            // untimed `PlanGroundPass` solve, so `PlanGroundPassToRegion` — and its pace parameter — is not even
            // used here. The old crisp floor was measured at the furthest legal meeting (current distance + both
            // lead bounds), which over-firmed a ball whose meeting is unknown; a far-meeting floor on an untimed
            // solve is a guess paid as pace. The lead hedge and the sprint gate are unchanged.
            MinPower01: 0f,
            PassType: KickIntentType.ThroughPass,
            Tag: RunPassTag,
            HumanCaller: false,
            ReceiverCommittedToRun: false,
            // AUD-P2: an uncommitted run ball is still played into space ahead of the runner, so its
            // progression is the aim point the planner selects, not the runner's current feet.
            ProgressFromTarget: true);
        return true;
    }

    /// <summary>
    /// AIB-11 (audit 2026-11-23, finding 6) / 2026-11-24 owner-review correction: chooses the minimum power
    /// mode for a <b>promised</b> run ball — the advertised run and the one-two return.
    ///
    /// <para>The review measured a starved ball: the crisp 9.0 m/s floor struck a normal 16–20 m advertised run
    /// (meet 2.0–2.3 s away) to arrive 1.15–1.30 s, so the promise's mistiming was ≈0.63 s, its timing term 0
    /// and its completion ≈0.02 — rejected `low-completion`. The fix is an arrival-<b>pace</b> floor
    /// (<see cref="RunPassMinArrivalSpeedMetersPerSecond"/>) that lets the timing solve place the ball near the
    /// meet instead of a second early.</para>
    ///
    /// <para><b>Why not always paced (the 2026-11-24 refinement).</b> A pace floor is a <i>lower</i> power floor,
    /// so for a <b>short</b> meeting it strikes gentler than the crisp floor: an 11.2 m ball with a 1.02 s meet
    /// plans at 0.55 power / 1.00 s flight where the crisp floor planned 0.60 / 0.93 s. The slower, longer ball
    /// is what the lane test then rejects — the slow-roller defect AIB-11 exists to remove, in miniature — and
    /// the changed winner flipped the `box-cross` passage enough to trip the protected A3.4 off-ball-target
    /// gate. So the crisp floor is kept whenever it is <b>on time</b>: its flight for this distance is read from
    /// the planner's own table and compared with the meet, and the crisp floor is used unless it arrives more
    /// than the promise's own <see cref="PassSuccessModel.PromiseTimingToleranceSeconds"/> early — the only
    /// case where the firm ball is the starved one. The threshold is that existing promise tolerance, not a new
    /// tuning knob: the same number the estimator charges mistiming against, so plan choice and pricing agree.
    /// The paced mode is the fallback and also the answer when the table has no flight for the crisp floor.</para>
    /// </summary>
    private void ChoosePromisedRunPower(
        Vector2 ballXZ,
        Vector2 targetXZ,
        float arriveInSeconds,
        float meetRadiusMeters,
        out float minPower01,
        out float minArrivalSpeedMetersPerSecond)
    {
        minPower01 = 0f;
        minArrivalSpeedMetersPerSecond = 0f;

        float distance = Vector2.Distance(ballXZ, targetXZ);
        if (!float.IsFinite(distance) || distance <= 0f) return;

        float crispFloor = _passPlanner.MinCrispPower01(distance);
        if (!_passPlanner.TryGetFlightTime(crispFloor, distance, out float crispFlight)) return;

        float tolerance = PassSuccessModel.PromiseTimingToleranceSeconds(meetRadiusMeters);
        bool crispIsOnTime = arriveInSeconds - crispFlight <= tolerance;
        if (crispIsOnTime)
        {
            minPower01 = crispFloor;
            return;
        }

        minArrivalSpeedMetersPerSecond = RunPassMinArrivalSpeedMetersPerSecond;
    }

}
