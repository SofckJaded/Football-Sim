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
    internal const float MaxReceivableSpeed = 8.0f;   // bounded receiver sprint assumption

    /// <summary>
    /// Extra lead, in metres, that a pass into a run is played beyond where the runner is now (A4.1).
    /// The planner already leads a receiver by the modelled flight time; this pushes the target into the
    /// space the run is heading for, which is what makes the option a pass *to a region* rather than to
    /// feet.
    /// </summary>
    internal const float ThroughLeadMeters = 5.0f;

    /// <summary>How far ahead a carry direction is probed against the pitch lines, in metres.</summary>
    internal const float CarryProbeMeters = 5.0f;

    /// <summary>Safety margin kept between the carry target and a touch/goal line, in metres.</summary>
    internal const float CarryLineMargin = 1.0f;

    /// <summary>
    /// Minimum time between this player's tackle attempts. AI players used to request a tackle on
    /// every tick the ball was in reach, which produced the reported tackle spam between two close
    /// players (the ball went back and forth without either player moving).
    /// </summary>
    internal const float TackleCooldownSeconds = 0.55f;

    /// <summary>
    /// How much better a new carry direction must be before the carrier abandons the one it is already
    /// running. Small by design: it exists to stop the direction flipping left/right every tick when a
    /// defender is closing, not to make the carrier stubborn.
    /// </summary>
    internal const float CarryDirectionHysteresis = 0.04f;

    /// <summary>
    /// AIB-04a: how much a carry direction is worth for heading at the opponent goal, on the same scale as
    /// the freedom and boundary terms. The old score was <c>0.55 x space + 0.45 x boundarySafety</c> with no
    /// goalward term at all, and <c>boundarySafety</c> saturates anywhere three metres inside the touchline —
    /// so the emptiest direction (outward, toward the empty flank) won almost every tick and the side
    /// attacked down the wing by construction.
    /// </summary>
    internal const float CarryGoalwardWeight = 0.26f;

    /// <summary>
    /// AIB-04a: attack-relative projection, in metres, from which the goalward carry term starts to ramp in.
    /// A build-up carry needs room more than it needs the goal line, and a flat goal term in the own third
    /// walked carriers into the press that the build-up gate pins against. Ten metres past the halfway line
    /// was the original start.
    ///
    /// AUD-P6 / Fix 5.3 (2026-11-23): the start moved from <c>+10 m</c> to <c>−10 m</c>. The audit's capture
    /// found a carrier near the centre circle drifting to the empty flank because the old start made the
    /// weight exactly <c>0.0</c> for every projection below <c>+10 m</c>, leaving
    /// <c>0.55 x space + 0.45 x boundarySafety</c> as pure empty-space seeking. The ramp is now
    /// <c>0.26 x clamp((proj − (−10)) / (20 − (−10)), 0, 1)</c> = <c>0.26 x clamp((proj + 10) / 30, 0, 1)</c>:
    /// exactly <c>0.0</c> at and below −10 m, so the own-third build-up behaviour this gate pins is
    /// untouched; ≈0.087 on the halfway line; ≈0.156 at +8 m; and full weight from +20 m, exactly as before.
    /// </summary>
    internal const float CarryGoalwardRampFromProjX = -10f;

    /// <summary>AIB-04a: attack-relative projection, in metres, at which the goalward carry term is at full weight.</summary>
    internal const float CarryGoalwardRampToProjX = 20f;

    /// <summary>
    /// AIB-04a: how much a wide final-third carrier is worth for cutting inside. Applied only in the final
    /// third (past <see cref="CarryFinalThirdProjX"/>) and ramping with how wide the carrier already is, so
    /// build-up carries and central carriers keep the pure space/boundary score.
    /// </summary>
    internal const float CarryFinalThirdInwardWeight = 0.30f;

    /// <summary>
    /// AIB-04a: attack-relative projection, in metres, from which a carry counts as a final-third carry and
    /// the inward cut-inside term applies. The same 26 m gate the carrier decision uses for
    /// <c>inFinalThird</c>; kept as one constant so the two cannot drift apart.
    /// </summary>
    internal const float CarryFinalThirdProjX = 26f;

    /// <summary>
    /// AIB-04a: lateral distance from the centre line, in metres, beyond which a final-third carrier is
    /// "wide" and an inward cut is rewarded. Inside it a central carrier pays no cut-inside term.
    /// </summary>
    internal const float CarryInwardMinLateralMeters = 8f;

    /// <summary>
    /// A9.6d: time after a shot during which the same player may not shoot again. Every AI shot is parried by
    /// the keeper (the catch speed is below the minimum shot speed), the parry comes back at the shooter, and
    /// without this the first touch after a save was another shot from a worse position — the rendered-review
    /// "bounced back to him and he shot out of bound". A reaction timer, not a cadence: it ticks every live
    /// tick like the tackle cooldown.
    /// </summary>
    internal const float ShotRecoverySeconds = 0.55f;

    // ---------------------------------------------------------------------------------------------
    // AIB audit 2026-11-22 — carrier pressure, the finish and the recycle inversion.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// AIB-01 / ai79 1.4: time-to-contact, in seconds, under which the carrier releases the ball without waiting for
    /// his normal touch (widened from 0.55 s to 0.60 s).
    /// </summary>
    internal const float EmergencyPassArrivalSeconds = 0.65f;

    /// <summary>
    /// AIB-01 / ai79 1.4 / ai80: the static nearest-opponent distance below which the carrier counts as pressured regardless
    /// of the arrival estimate.
    /// </summary>
    internal const float EmergencyPassStaticMeters = 2.85f;

    /// <summary>
    /// AIB-05: how far inside each post the two corner finishes aim, in metres. The goal half-width is
    /// 3.66 m, so a 0.75 m inset puts the corner targets at ±2.91 m — inside the frame and away from the
    /// post, with the centre of the goal as the third option.
    /// </summary>
    internal const float ShotCornerInsetMeters = 0.75f;

    /// <summary>
    /// ai91 Phase 1.2: minimum shot candidate utility inside the opponent penalty area that triggers the
    /// doubled backward-territory penalty on backward passes, recycles, and cutbacks. Lowered from 1.0 so
    /// 0.70–0.95 box chances are not overridden by backward layoffs to the edge of the D.
    /// </summary>
    internal const float InBoxViableShotMinUtility = 0.45f;

    /// <summary>
    /// AIB-06a: forward projection, in metres past the carrier, at which a generated pass counts as the
    /// forward option a backward recycle is choosing against. A recycle is only charged the
    /// <see cref="ActionValueScale.BackwardTerritoryCost"/> when such an option exists in this decision's
    /// candidate set; a safe outlet with nothing ahead pays nothing.
    /// </summary>
    internal const float RecycleForwardOptionMinProjMeters = 6f;

    /// <summary>
    /// AIB-01: how fast an opponent must be running at the carrier, in metres per second, before the
    /// early-carry bonus is withdrawn. The audit wording is "drop CarryEarlyBonus whenever an opponent is
    /// <i>closing</i>"; a stationary defender whose body happens to sit inside the contact-arrival window is
    /// charged through the arrival-based contact risk but is not closing in, and withdrawing the tempo bonus
    /// for him released settled possession on the first touch (the A8.3 switch-attribution regression:
    /// the carry fell 1.01 → 0.74 against a held 2.2 m presser).
    /// </summary>
    internal const float ClosingSpeedThresholdMetersPerSecond = 0.75f;

    // ---------------------------------------------------------------------------------------------
    // AIB-12b (audit 2026-11-23, finding 5) — the carrier's sprint gate.
    //
    // `bool sprint = bestSpace > 0.70f && nearestOppDist > 5.0f` dropped the carrier to a jog the instant
    // any opponent came within 5 m, while the presser closing him sprints unconditionally: the audit
    // measured an 8.4 m/s presser against a 6.3 m/s carrier and the ball being caught. The gate below
    // instead asks whether the *path ahead* is open: a chaser behind or beside the carrier does not stop
    // the sprint, a body standing in the corridor the carrier is about to run through does, and a body
    // already inside tackle reach plus a step is a contact, not a sprint. This changes locomotion only
    // (sprint is 1.0 × MaxSprintSpeed and a longer dribble lead; see FootballerLocomotion) — the shield,
    // tackle and contact rules are untouched.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Free-space reading the carry's probe needs before the carrier sprints into it (AIB-12b). The audit's
    /// own threshold; below it the direction is a jostle, not open grass.
    /// </summary>
    public const float SprintGateSpaceThreshold01 = 0.55f;

    /// <summary>
    /// Nearest-opponent distance, in metres, below which the carrier does not sprint (AIB-12b): tackle
    /// reach plus a step, so a body this close is a contact the sprint has to stop for anyway.
    /// </summary>
    public const float SprintGateContactFloorMeters = 2.40f;

    /// <summary>How far ahead of the carrier the sprint path is checked for a blocking body, in metres (AIB-12b).</summary>
    public const float SprintPathHorizonMeters = 6.0f;

    /// <summary>
    /// Half-width, in metres, of the corridor a sprinting carrier would run through (AIB-12b). Narrower than
    /// a passing lane on purpose: a body 2.2 m off the chosen direction is not in the way of a dribble.
    /// </summary>
    public const float SprintPathHalfWidthMeters = 2.2f;

    /// <summary>
    /// Speed, in m/s, at which an opponent is already running out of the sprint path, so he does not block
    /// it (AIB-12b): his believed velocity has at least this component opposite the carry direction.
    /// </summary>
    public const float SprintPathEscapeSpeedMetersPerSecond = 1.0f;

    // ---------------------------------------------------------------------------------------------
    // AIB audit 2026-11-22 — pass cleanliness: multi-defender corridor congestion, no reward for a
    // crowded lane, bounded leads, the delivery floors and the driven ball's origin.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// AIB-02a: share of a lane's own intercept radius inside which a defender counts as <b>crowding</b>
    /// the corridor rather than merely standing near it. The single-worst-defender metric treated three
    /// clustered defenders exactly like one (the report's "passes through 2–3 defenders"); every defender
    /// inside this share now also adds the bounded congestion charge below.
    /// </summary>
    internal const float LaneCongestionRatio01 = 0.85f;

    /// <summary>
    /// AIB-02a: clearance charged for each crowding defender. The charge is weighted by how deep inside
    /// the corridor he stands, so a man on the edge of the lane costs almost nothing and a man halfway into
    /// it costs most of the step. Bounded by <see cref="LaneCongestionMax01"/> so a crowd can never drive a
    /// lane that is otherwise playable to the hard-blocked value.
    /// </summary>
    internal const float LaneCongestionStep01 = 0.18f;

    /// <summary>AIB-02a: most the corridor congestion may subtract, so the metric stays monotone and bounded.</summary>
    internal const float LaneCongestionMax01 = 0.60f;

    /// <summary>
    /// AIB-08 (audit 2026-11-23, finding 3): look-ahead used by <see cref="EvaluateLaneClearance"/>, in
    /// seconds. The corridor metric was 100 % static — a defender closing into the pass lane before the ball
    /// was scored exactly like the same defender standing still — which is the audit's "looked clear at kick
    /// time". Each opponent is therefore scored at the worse of his current position and the position his own
    /// believed velocity reaches in this horizon. 0.35 s is the audit's figure: about a third of a typical
    /// crisp flight, so it is the window in which a defender can take the one or two strides that change the
    /// lane without inventing a second, long-range intercept model (the pass model's own
    /// <c>IsLaneBlocked</c> owns the hard rejection).
    /// </summary>
    public const float LaneProjectionHorizonSeconds = 0.35f;

    /// <summary>
    /// AIB-08: speed, in m/s, below which an opponent's projected position is not evaluated separately in
    /// <see cref="EvaluateLaneClearance"/>: at this pace 0.35 s moves him under 18 cm, which cannot change the
    /// corridor ratio and only duplicates the current-position sample. The threshold keeps a stationary
    /// defender's clearance value bit-for-bit what it was before the projection.
    /// </summary>
    public const float LaneProjectionMinSpeedMetersPerSecond = 0.5f;


    /// <summary>
    /// AIB-02b: preference penalty a fully crowded lane (<c>laneClearance01 = 0</c>) costs a player of
    /// neutral risk tolerance. Risk tolerance scales the share of this cost he feels; it can never turn the
    /// cost into a reward (that sign inversion is what actively encouraged passes through traffic).
    /// </summary>
    public const float LaneRiskPreferencePenalty01 = 0.18f;

    /// <summary>
    /// AIB-02b: span of the risk-appetite term over which the lane-risk penalty share moves from the neutral
    /// 1.0 to its floor/ceiling. The appetite range itself is the audit's old one — (tendency − baseline) x
    /// 0.40 + (profile − 0.50) x 0.30 — now read as a discount factor instead of a bonus multiplier.
    /// </summary>
    internal const float LaneRiskPenaltySpan = 0.33f;

    /// <summary>AIB-02b: least share of the lane-risk penalty a maximally risk-tolerant player still pays.</summary>
    internal const float LaneRiskPenaltyShareMin = 0.35f;

    /// <summary>AIB-02b: most share of the lane-risk penalty a maximally risk-averse player pays.</summary>
    internal const float LaneRiskPenaltyShareMax = 1.35f;

    /// <summary>
    /// AIB-02c: extra lead, in metres, a <c>ToRun</c> ball may push into space <b>without</b> an advertised
    /// run. The uncommitted variant used to add <see cref="ThroughLeadMeters"/> (5 m) on top of the
    /// velocity x flight lead, and the whole lead was bounded only by <see cref="RunPassMaxLeadMeters"/>
    /// (25 m) — the report's 25 m punt at a man who had promised nothing. A committed run is a promise and
    /// keeps its long leash; an uncommitted one gets this hedge plus the planner's own uncommitted cap.
    /// Public because it is a stated bound on the carrier's action set, quoted by the regression suite.
    /// </summary>
    public const float UncommittedThroughLeadMeters = 1.5f;

    /// <summary>
    /// AIB-02c: a receiver must be moving at least this fast, in m/s, to be offered a <c>ToRun</c> ball with
    /// no advertised run. <see cref="MinRunIntoSpaceSpeed"/> (1.5 m/s) is the floor at which a jog is still a
    /// run; a ball into space needs a man actually sprinting into it, otherwise the lead is a guess with a
    /// long flight to be wrong over. Public because it is a stated gate on the carrier's action set.
    /// </summary>
    public const float MinUncommittedRunSpeed = 3.0f;

    /// <summary>
    /// AIB-11 (audit 2026-11-23, finding 6) / 2026-11-24 owner-review correction (review item B): the arrival
    /// pace floor, in m/s, of a <b>promised</b> <c>ToRun</c> ball — the advertised-run and one-two paths, which
    /// are timed by <see cref="PassPlanner.PlanGroundPassToRegion"/>.
    ///
    /// The first AIB-11 cut forced the 9.0 m/s crisp floor onto every path; measured on the review's own
    /// geometry, a normal advertised run 16–20 m away with a meet tick 2.0–2.3 s away got a 1.15–1.30 s
    /// flight, so the pass model's promise mistiming was <c>|1.2 − 2.2| − 0.385 ≈ 0.63 s</c>, its timing term
    /// clamped to 0 and the completion to ≈0.02 — the candidate was then rejected as `low-completion`, i.e. the
    /// fix starved exactly the run ball it was meant to serve. The floor is now a stated <b>pace</b> instead of
    /// a crisp <i>range</i>: firm enough not to be a 2 s roller (this is about twice the arrival pace a roller
    /// that late would still have), loose enough not to arrive a second before the meet. 6.0 m/s is also below
    /// <see cref="PassSuccessModel.PromisedRegionCrossSpeed"/> (6.5 m/s), the pace at which the promise's own
    /// timing tolerance is defined, so the ball's remaining roll at the meet stays a region-sized quantity; the
    /// shared roll-out criterion (<see cref="PromiseCatchRadiusMeters"/> via
    /// <see cref="RolledPastPromiseMeters"/>) is what refuses a ball that still over-runs its region.
    ///
    /// <para><b>2026-11-24 refinement — the pace floor is a fallback, not a replacement.</b> A lower floor makes
    /// a <i>short</i> meeting's ball gentler (measured: 11.2 m, 1.02 s meet plans 0.55 power / 1.00 s where the
    /// crisp floor planned 0.60 / 0.93 s), which reintroduces a slower, more blockable ball and flipped the
    /// `box-cross` A3.4 gate. <see cref="ChoosePromisedRunPower"/> therefore keeps the crisp floor while it is
    /// on time and uses this pace floor only when the crisp ball would arrive more than the promise's own
    /// timing tolerance early — the review's starved case. The uncommitted variant is deliberately <b>not</b>
    /// given this floor: it has no promise, its plan is the untimed
    /// <see cref="PassPlanner.PlanGroundPass"/> solve, and a pace floor measured at a distance it never
    /// aims at only over-firms it (its timed-region equivalent, the far-meeting floor, was a measured defect).</para>
    /// </summary>
    public const float RunPassMinArrivalSpeedMetersPerSecond = 6.0f;

    /// <summary>
    /// AIB-02c: bounded lead, in metres, that an unled raised ball gives a moving receiver. When a ground
    /// route is blocked and nobody has announced a run, the raised alternative used to aim at the receiver's
    /// <i>current</i> position for a 1.5–2.5 s hang; this is the sensible middle: his own velocity for the
    /// modelled hang, bounded so the ball still lands near a man who may stop or turn. Public because it is a
    /// stated bound on the carrier's action set.
    /// </summary>
    public const float LoftedUncommittedLeadMaxMeters = 5f;

    /// <summary>
    /// AIB-02e: the floor the <b>deliveries</b> keep — a cross, a driven ball, a raised alternative, a
    /// cutback and a ball to an announced/promised arrival. They are low-percentage by design and carry
    /// their value in the box or behind the line reception, so raising the ordinary floor must not silently
    /// delete them. Under heavy pressure the ordinary ground set falls back to this floor too: a pressured
    /// release is a clearance, not a sterile pass.
    /// </summary>
    public const float MinViableDeliveryCompletion01 = 0.30f;

    /// <summary>
    /// ai94: completion floor for an unpromised ground pass through a clean corridor
    /// (<see cref="LaneCongestionRatio01"/>). Raised from <see cref="MinViableDeliveryCompletion01"/> (0.30)
    /// to 0.40 so only promised runs and dedicated deliveries keep the 0.30 floor, while ordinary
    /// clean-lane passes cannot sneak through when the arrival race is already being lost.
    /// </summary>
    public const float MinViableCleanCorridorCompletion01 = 0.40f;

    /// <summary>
    /// AIB-04a: preference, on the action-value scale, a line-breaking ball into the half-space can earn at
    /// most — the symmetric counterpart of <see cref="SwitchRecognition.MaxPreference"/>'s wide-switch
    /// nudge. Bounded well under one scale unit: it is a choice among passes that already exist.
    /// </summary>
    public const float LineBreakPreferenceMax = 0.22f;

    /// <summary>
    /// AIB-04a: central/half-space channel, in metres from the centre line, inside which a penetrative pass
    /// competes for the line-breaking preference. Beyond it the ball is the wide switch's job (A8.3), which
    /// already has its own bounded preference; both are worth the same at most, so neither geometry is
    /// structurally favoured.
    /// </summary>
    public const float LineBreakHalfSpaceMeters = 16f;

    /// <summary>
    /// AIB-04a: attack-relative projection, in metres, the aim point must reach for a ball to be a
    /// line-breaking pass rather than a square ball (the attacking half, where lines exist to break).
    ///
    /// AUD-P6 / Fix 5.3 (2026-11-23): lowered from <c>12 m</c> to <c>4 m</c>. The 12 m floor rewarded central
    /// progression only once the ball was already deep, so a line-breaking ball played in midfield or in
    /// transition — the moment the audited attack actually needed to go forward — earned nothing while the
    /// wide switch's own preference (A8.3) was available at every projection. The bounded
    /// <see cref="LineBreakPreferenceMax"/> cap, the <see cref="LineBreakMinLaneClearance01"/> lane gate, the
    /// half-space width limit and the separate <c>targetProj &gt; ballProj + 2 m</c> forward-ball gate are all
    /// unchanged, so this only lets the same rule see earlier — not a bigger bonus.
    /// </summary>
    public const float LineBreakMinTargetProjMeters = 4f;

    /// <summary>
    /// AIB-04a: lateral half-width, in metres, of the channel around the aim point an opponent has to stand
    /// in to count as a line the ball would break. Roughly a passing lane: a defender further sideways than
    /// this is not in front of the ball.
    /// </summary>
    public const float LineBreakChannelMeters = 9f;

    /// <summary>
    /// AIB-04a: penetration, in metres past the deepest beaten opponent, at which the line-breaking
    /// preference is fully earned. Under it the preference scales with how far past the line the ball goes.
    /// </summary>
    public const float LineBreakFullPenetrationMeters = 10f;

    /// <summary>
    /// AIB-04a: lane clearance a line-breaking ball needs before it earns the preference. The nudge is for a
    /// penetrative pass that is actually on, not for a ball through a crowd (which is priced as the audit
    /// requires: a crowded lane is a cost, never a reward).
    /// </summary>
    public const float LineBreakMinLaneClearance01 = 0.60f;

    // ---------------------------------------------------------------------------------------------
    // A4.1 — the explicit on-ball action set.
    //
    // Every action the carrier can choose is generated by one named builder below, carries a stable
    // CandidateKey, and is bounded twice: a cheap pre-rank decides which receivers get a trajectory
    // planned (AiRuntimeConfig.MaxPassTargets) and the finished set is trimmed to
    // AiRuntimeConfig.MaxCarrierCandidates. The point is that "what can the carrier do?" has an answer
    // that can be listed and tested, instead of being the union of whatever each branch happened to
    // append.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Nearest opponent at which a carrier has somebody to protect the ball from.</summary>
    internal const float ShieldRadiusMeters = 4.0f;

    /// <summary>
    /// How long a carrier may shield instead of releasing the ball. Without a bound, shielding always
    /// beats a risky pass and the side simply stands still with the ball. Public because it is a stated
    /// bound on the carrier's action set rather than an internal tuning number: the inspector and the
    /// regression suite both quote it.
    /// </summary>
    public const float ShieldMaxTimeOnBall = 1.6f;

    /// <summary>Nearest opponent inside which clearing the ball is worth considering.</summary>
    internal const float ClearancePressureMeters = 3.2f;

    /// <summary>Own-half projection (metres, attack-relative) from which a clearance is considered.</summary>
    internal const float ClearanceOwnThirdProjX = -25.0f;

    /// <summary>
    /// Own penalty-box emergency projection (metres, attack-relative) inside which imminent tackle
    /// pressure permits an immediate clearance even when a pass candidate exists.
    /// </summary>
    internal const float ClearanceEmergencyBoxProjX = -34.5f;

    /// <summary>
    /// Highest attack-relative projection (metres) at which a boxed-in touchline escape lob is permitted:
    /// restricts escape clearances to the defensive half and forbids aimless midfield/attacking-half punts.
    /// </summary>
    internal const float ClearanceBoxedInMaxProjX = -10.0f;

    /// <summary>
    /// Minimum pass candidate utility that counts as a playable outlet and suppresses aimless clearances.
    /// </summary>
    internal const float ClearanceViablePassFloor = 0.22f;

    /// <summary>Earliest time on the ball before a clearance is allowed, in seconds.</summary>
    internal const float ClearanceMinTimeOnBall = 0.35f;

    /// <summary>How close the nearest opponent must be for taking him on to be an option.</summary>
    internal const float DribbleRadiusMeters = 8.0f;

    /// <summary>Distance past the beaten opponent the dribble aims for, in metres.</summary>
    internal const float DribbleBeyondMeters = 3.5f;

    /// <summary>COSINE above which a dribble direction counts as the ordinary carry, not a take-on.</summary>
    internal const float DribbleDistinctDirectionDot = 0.94f;

    /// <summary>Furthest behind the carrier a recycle target may stand, in metres.</summary>
    internal const float RecycleMaxBehindMeters = 45.0f;

    /// <summary>Projection (attack-relative) before which the keeper is offered as a support option.</summary>
    internal const float KeeperSupportOwnThirdProjX = -18.0f;

    /// <summary>
    /// How far off his own goal line a keeper must be before a ball back to him is offered, in metres. A
    /// keeper standing on his line is not a pass target: the ball reaches the goal behind him if the
    /// contact is missed, and measured own goals made that option net-negative (A4.4).
    /// </summary>
    internal const float KeeperSupportStandoffMeters = 12f;

    /// <summary>Longest pass offered by the ordinary pass set, in metres.</summary>
    internal const float MaxPassDistanceMeters = 32.0f;

    /// <summary>ai81: longest aerial pass (crossfield lofted switch / lobbed through ball), in metres.</summary>
    internal const float MaxAerialPassDistanceMeters = 46.0f;

    /// <summary>A pass closer than this is a give-and-go, not a pass to a teammate, in metres.</summary>
    internal const float MinPassDistanceMeters = 4.5f;

    /// <summary>
    /// Minimum pass distance under heavy pressure (ai79 1.4), allowing short emergency lay-offs and
    /// overlap releases at 3.5–4.5 m without relaxing routine open-play spacing.
    /// </summary>
    internal const float EmergencyMinPassDistanceMeters = 3.5f;

    /// <summary>
    /// A pass target must stay at least this far from the passer's own goal line, in metres. A ground ball
    /// aimed inside that margin is a ball at your own goal: if the first touch misses it, nothing stops it
    /// and the pass model has no way to know. Measured during A4.4 — the reference match produced own goals
    /// from back-passes at this range — so the option is not offered, like a target outside the pitch.
    /// </summary>
    internal const float OwnGoalPassMarginMeters = 8f;

    /// <summary>
    /// AIB-02e: lowest completion probability still worth generating an <b>ordinary</b> ground pass into a
    /// crowded corridor for (raised from 0.30). The report's low-percentage balls through traffic were offered
    /// at 0.30 and then competed on equal terms. It is the pass-side counterpart of AIB-02a's corridor
    /// congestion: a corridor with nobody in it is not "a pass through 2–3 defenders", and a clean-lane pass
    /// whose completion is discounted at the arrival end keeps the delivery floor (see
    /// <see cref="MinViableDeliveryCompletion01"/>) because its contest is already priced by the reception
    /// value — without that distinction the raise silently deleted A8.3's ordinary crossfield ball. The
    /// deliveries keep their own floor because raising this number must not delete the cross, cutback, raised
    /// alternative or committed through ball. Public because it is a stated bound on the carrier's action set,
    /// like <see cref="FeetPassMaxLeadMeters"/>.
    /// </summary>
    public const float MinViableCompletion01 = 0.45f;

    /// <summary>
    /// Longest lead a normal pass may give a moving receiver, in metres (A4.2). The planner solves the
    /// earliest meeting for the power it chose, and for a fast runner heading away from the ball the only
    /// meeting left is at maximum power — measured as a 43 m punt to a team-mate twelve metres away. A
    /// pass is played to where the runner will be when the ball arrives, not to where a five-second
    /// ball would put him, so the lead is bounded. A through ball gets a longer leash
    /// (<see cref="RunPassMaxLeadMeters"/>) because it is explicitly played into space.
    /// </summary>
    /// <summary>
    /// Longest lead a normal pass may give a moving receiver, in metres.
    ///
    /// A pass is played to where the runner will be when the ball arrives, and the planner refuses a
    /// meeting beyond this bound instead of freezing the runner at it (A4.11). The value is deliberately
    /// small: a "pass to feet" that led a runner twelve metres completed 79 % of the time and read, in a
    /// rendered session, as a ball that had gone to nobody. At four metres the reference match completes
    /// **88 %/89 %** on both sides, because the ball now arrives where the man is rather than where he
    /// would be if he sprinted on. A ball into real space is the `ToRun` variant, which has its own,
    /// longer leash and pays the lead charge in the pass model.
    ///
    /// Public because it is a stated bound on the carrier's action set (like <see cref="ShieldMaxTimeOnBall"/>),
    /// not an internal tuning number: the recycle pass and the regression suite both quote it.
    ///
    /// AIB-02c: tightened from six metres. A pass to feet is a bet that the receiver keeps running on his
    /// current velocity for the whole flight, and nothing in the simulation makes that happen without a
    /// promise — the report measured a team-mate jogging sideways at 5 m/s being aimed 5.5 m away over a
    /// 1.1 s flight, with the ball rolling into empty grass when he turned. A feet pass is now planned with
    /// <c>receiverCommittedToRun: false</c>, so the planner freezes the modelled receiver at this same bound
    /// instead of refusing the pass; a receiver who has promised a run is served by the <c>ToRun</c> variant
    /// (<see cref="RunPassMaxLeadMeters"/>) or by his own advertised region.
    /// </summary>
    public const float FeetPassMaxLeadMeters = 2.5f;

    /// <summary>
    /// AIB-02c: longest lead, in metres, a set-piece delivery gives a moving receiver. Restarts are not the
    /// audited carrier path and keep the pre-AIB six-metre bound: a throw-in or a free kick regularly meets a
    /// runner, and tightening it here would be a second, silent behaviour change.
    /// </summary>
    internal const float SetPieceRaisedLeadMaxMeters = 6f;

    /// <summary>Longest lead a pass into a run region may give, in metres (A4.1's ToRun variant).</summary>
    internal const float RunPassMaxLeadMeters = 25f;

    /// <summary>
    /// Candidate tag of a pass played into a run region (A4.1's <c>ToRun</c> variant, A5.3's promised
    /// variant). Public because it is a candidate identity — commitment, the claim path and the inspector
    /// all recognise the action by it — not a tuning number.
    /// </summary>
    public const string RunPassTag = "ToRun";

    // A4.4: every action's value is expressed in ActionValueScale's documented unit — one clean possession
    // retained in midfield. A pass composes `reach × receptionValue − (1 − reach) × loss`, with the loss
    // term as the single owner of transition risk; the carry, shield, clearance and take-on curves keep
    // their tested heuristic shape and their constants live in the same file so the scales can be compared.
    internal const float HumanCallPassBonus = 0.75f;

    /// <summary>Raised alternatives a single decision may offer (a bounded hoof budget).</summary>
    internal const int MaxLoftedCandidates = 3;

    /// <summary>ai81: bounded lobbed through-balls into space per carrier decision.</summary>
    internal const int MaxLobbedSpaceCandidates = 2;

    /// <summary>Fixed capacity of the pass-target pre-rank buffer (16 covers eleven-a-side).</summary>
    internal const int PassTargetCapacity = 16;

    /// <summary>
    /// How many refused candidates one decision records with a reason (A4.6). Bounded like every other
    /// diagnostic buffer: a carrier with eleven team-mates can be refused by all of them.
    ///
    /// AUD-P3 (2026-11-23) raised it 8 → 16: the carrier-initiated space probe can spend up to two refusals
    /// per planned receiver (crowded grass, race lost) before the ordinary lane/completion refusals, so eight
    /// could be filled by probes alone and hide `lane-blocked`/`low-completion` for other targets from the
    /// inspector. The buffer stores 16 entries regardless of use; this is a diagnostic-size change only.
    /// </summary>
    public const int MaxRejections = 16;

    /// <summary>Reason text for a pass the model priced as not worth offering.</summary>
    public const string RejectionLowCompletion = "low-completion";

    /// <summary>Reason text for a pass whose line a defender physically blocks.</summary>
    public const string RejectionLaneBlocked = "lane-blocked";

    /// <summary>Reason text for a receiver in an offside position.</summary>
    public const string RejectionOffside = "offside";

    /// <summary>Reason text for a receiver outside the pass distance band.</summary>
    public const string RejectionOutOfRange = "out-of-range";

    /// <summary>Reason text for a receiver too close to the passer's own goal line.</summary>
    public const string RejectionOwnGoalMargin = "own-goal-margin";

    /// <summary>Reason text for a human caller whose request could not be planned.</summary>
    public const string RejectionUnplannable = "unplannable";

    /// <summary>
    /// AUD-P3 (audit 2026-11-23): reason text for a space probe whose grass is occupied — a believed
    /// opponent is standing in it (<see cref="SpaceProbeCrowdRadiusMeters"/>) or the probe's
    /// <see cref="EvaluateSpaceFreedom"/> is too low for it to be called space.
    /// </summary>
    public const string RejectionSpaceContested = "space-contested";

    /// <summary>
    /// AUD-P3: reason text for a space probe the receiver cannot win: either he cannot reach the point
    /// inside the reach horizon at all, or the nearest believed opponent would also be there and the
    /// receiver's arrival does not beat him by <see cref="SpaceRaceMarginSeconds"/>.
    /// </summary>
    public const string RejectionSpaceRaceLost = "space-race-lost";

    /// <summary>
    /// AIB-10 (audit 2026-11-23, finding 4): reason text for a space probe whose ball has already rolled out
    /// of the promised region by the time the receiver can get there — the audit's "ball 0.80 s vs receiver
    /// 1.72 s, stopped 29.2 m past" impossible pass. The promise's arrival is the ball's flight by design, so
    /// <see cref="RolledPastPromiseMeters"/> measures the receiver's real arrival through the promise's
    /// contest moment; a ball past the shared <see cref="PromiseCatchRadiusMeters"/> is refused here.
    /// </summary>
    public const string RejectionSpaceRolledPast = "space-rolled-past";

    /// <summary>
    /// AIB-10 / 2026-11-24 owner-review correction (review item A2): reason text for a space probe whose
    /// calibrated roll would take the <b>ball out of the pitch</b> before the receiver can get there. Probes
    /// are clamped <see cref="SpaceProbePitchMarginMeters"/> inside every line, but the ball is not: a probe
    /// aimed near a touchline or goal line that then rolls on can cross the line before the meeting, and a
    /// ball out of play is not a meeting at all. <see cref="PassSuccessModel"/>'s
    /// <see cref="Physics.PassPlanner.BoundaryExitRisk01"/> prices that exit in the completion; it never
    /// refuses it, so the physical feasibility question is asked here.
    /// </summary>
    public const string RejectionSpaceRollsOut = "space-rolls-out";

    /// <summary>
    /// AIB-11 (audit 2026-11-23, finding 6) / 2026-11-24 owner-review correction: reason text for any promised
    /// ground pass whose ball would be more than <see cref="PromiseCatchRadiusMeters"/> past its promised
    /// region at the moment the receiver is there. The advertised-run ball used to have no roll-out check at
    /// all, so a fast ball timed 1 s before a far meet rolled 6–7 m past <c>MeetXZ</c> and the promise still
    /// read as met; this is the same criterion <see cref="RejectionSpaceRolledPast"/> applies to a space probe,
    /// now shared by every promise through <see cref="RolledPastPromiseMeters"/>.
    /// </summary>
    public const string RejectionRolledPastPromise = "rolled-past-promise";

    // ---------------------------------------------------------------------------------------------
    // A8.1 — bounded combinations. The numbers are the hand-set calibration of the trigger, the two
    // preference bonuses and the return run's utility; the contract's own lifecycle (delay, arrival,
    // grace, capacity) lives in CombinationCoordinator. Nothing here creates a new action capability:
    // the pass is still one pass, the run is still one movement, and execution still decides contacts.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Candidate tag of a one-two's return run (A8.1). Interned: a candidate is built per decision.</summary>
    public const string CombinationReturnTag = "CombinationReturn";

    /// <summary>Display name of the return-run candidate (diagnostics only).</summary>
    public const string CombinationReturnActionName = "Run:CombinationReturn";

    /// <summary>
    /// Preference a candidate pass earns when a combination is offered from it, on the action-value scale.
    /// Deliberately a nudge, not a decision: a pass still has to beat every other action on its own
    /// reception value, and the bonus is smaller than the progression preference's own range (A4.4).
    /// </summary>
    public const float CombinationInitiationBonus = 0.18f;

    /// <summary>
    /// Preference the first receiver's continuation pass earns. Larger than the initiation bonus because the
    /// receiver is honouring a promise (the contract names the region and the time), but still bounded so a
    /// blocked or badly positioned return is not forced.
    /// </summary>
    public const float CombinationContinuationBonus = 0.28f;

    /// <summary>
    /// Pre-rank bonus that keeps the continuation target inside <see cref="AiRuntimeConfig.MaxPassTargets"/>
    /// so the promise is priced rather than pruned. Same size and same reason as
    /// <see cref="AnnouncedRunRankBonus"/> and <see cref="SwitchCallRankBonus"/>: communication that is
    /// dropped before it is read is not communication.
    /// </summary>
    public const float CombinationRankBonus = 0.35f;

    /// <summary>Shortest pass a routine one-two can be built from, in metres.</summary>
    internal const float OneTwoMinPassMeters = 5f;

    /// <summary>Shortest pass a pressured tight 1v1 wall pass can be built from, in metres (Batch 4.1).</summary>
    internal const float OneTwoTightMinPassMeters = 3.5f;

    /// <summary>Longest pass a pressured tight 1v1 wall pass can be built from, in metres (Batch 4.1).</summary>
    internal const float OneTwoTightMaxPassMeters = 12.0f;

    /// <summary>Longest pass a one-two can be built from, in metres (a give-and-go is a short move).</summary>
    internal const float OneTwoMaxPassMeters = 20f;

    /// <summary>Pressure on the carrier that makes the bounce worth offering, in metres to the nearest opponent.</summary>
    internal const float OneTwoCarrierPressureMeters = 4.5f;

    /// <summary>Pressure on the receiver that makes the one-touch return natural, in metres to the nearest opponent.</summary>
    internal const float OneTwoReceiverPressureMeters = 5.5f;

    /// <summary>How far up the pitch the return region is placed from the initiator, in metres.</summary>
    public const float OneTwoReturnForwardMeters = 8f;

    /// <summary>How far sideways (toward the receiver's side) the return region is placed, in metres.</summary>
    public const float OneTwoReturnLateralMeters = 2.5f;

    /// <summary>Maximum behind-the-offside-line depth a one-two return region may target, in metres (Law 11).</summary>
    internal const float OneTwoBehindLineMaxMeters = 6.0f;

    /// <summary>Shortest progression the return region must offer for the move to be worth making, in metres.</summary>
    internal const float OneTwoMinProgressionMeters = 5f;

    /// <summary>How wide the return region is, in metres. A region, not a point: the return is met there.</summary>
    internal const float OneTwoReturnRadiusMeters = 3f;

    /// <summary>Room the return region must have around it (0..1, see EvaluateSpaceFreedom) to be a lane.</summary>
    internal const float OneTwoMinSpace01 = 0.30f;

    /// <summary>Clearance the receiver-to-region lane must have (0..1) before it is offered as a return.</summary>
    internal const float OneTwoMinLaneClearance01 = 0.40f;

    /// <summary>Speed the initiator's travel time to the return region is estimated at, in m/s (acceleration-aware).</summary>
    internal const float OneTwoRunnerSpeedMetersPerSecond = 5.6f;

    /// <summary>Time the receiver is assumed to need to control the pass before he can return it, in seconds.</summary>
    internal const float OneTwoReceiverSetupSeconds = 0.45f;

    /// <summary>Speed the return pass is estimated at for the meeting time, in m/s.</summary>
    internal const float OneTwoReturnPassSpeedMetersPerSecond = 11f;

    /// <summary>Longest meeting a one-two may plan for, in seconds. Beyond this it is not a combination.</summary>
    internal const float OneTwoMaxArrivalSeconds = 3.2f;

    /// <summary>One-two confidence: the floor before the lane/space/progression terms are added.</summary>
    internal const float OneTwoConfidenceBase = 0.35f;

    /// <summary>Lane term of the one-two confidence (multiplied by lane clearance 0..1).</summary>
    internal const float OneTwoConfidenceLaneWeight = 0.35f;

    /// <summary>Space term of the one-two confidence (multiplied by space 0..1).</summary>
    internal const float OneTwoConfidenceSpaceWeight = 0.20f;

    /// <summary>Progression term of the one-two confidence (multiplied by progression/10, capped 0..1).</summary>
    internal const float OneTwoConfidenceProgressionWeight = 0.10f;

    /// <summary>Shortest layoff a third-player contract is built from, in metres.</summary>
    internal const float ThirdPlayerMinLayoffMeters = 5f;

    /// <summary>Longest layoff a third-player contract is built from, in metres.</summary>
    internal const float ThirdPlayerMaxLayoffMeters = 24f;

    /// <summary>Clearance the receiver-to-runner lane must have before the third-player move is offered.</summary>
    internal const float ThirdPlayerMinLaneClearance01 = 0.40f;

    /// <summary>Earliest the third runner may be due to arrive, in ticks, for the layoff to be timely.</summary>
    internal const int ThirdPlayerMinLeadTicks = 10;

    /// <summary>
    /// How early a third-player contract's layoff may arrive before the runner's advertised meeting tick,
    /// in ticks. An early ball into a region a man is still running into is a normal through ball; a ball a
    /// second and a half early is a ball to where he was not.
    /// </summary>
    internal const int ThirdPlayerEarlyArrivalTicks = 45;

    /// <summary>Speed the layoff to the third runner is estimated at for the meeting time, in m/s.</summary>
    internal const float ThirdPlayerLayoffSpeedMetersPerSecond = 12f;

    /// <summary>Space the first pass of a third-player move must have behind it, i.e. the receiver's room.</summary>
    internal const float ThirdPlayerConfidenceBase = 0.40f;

    /// <summary>Utility floor of the one-two return run before the contract's confidence and the room are added.</summary>
    internal const float CombinationReturnRunBaseUtility = 0.98f;

    /// <summary>How much of the contract's remaining promise the return run's utility carries.</summary>
    internal const float CombinationReturnRunConfidenceWeight = 0.28f;

    /// <summary>How much the room at the return region adds to the return run's utility.</summary>
    internal const float CombinationReturnRunSpaceWeight = 0.12f;

    /// <summary>Below this room the return region is no longer a lane and the initiator abandons it.</summary>
    internal const float CombinationReturnRunMinSpace01 = 0.25f;

    // ---------------------------------------------------------------------------------------------
    // A8.3 — switch / overload-to-isolate recognition. One bounded preference on a pass that already exists,
    // priced from the carrier's own picture by AI/SwitchRecognition. Nothing here creates a capability.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Pre-rank bonus that keeps the far-side target of a recognized switch inside
    /// <see cref="AiRuntimeConfig.MaxPassTargets"/>, so the opportunity is priced rather than pruned. Same size
    /// and same reason as the advertisement, switch-call and combination bonuses: an option dropped before it
    /// is read was never an option. The rank bonus is a bounded rescue, never the decision.
    /// </summary>
    /// <summary>
    /// A8.3: pre-rank rescue bonus for a carrier-recognized switch opportunity. Sized above
    /// <see cref="EmergencyOutletRankBonus"/> (0.30f) so a recognized far-side switch is never crowded
    /// out of a tight pass-target budget by a near-side emergency outlet.
    /// </summary>
    internal const float SwitchRecognitionRankBonus = 0.55f;

    // ---------------------------------------------------------------------------------------------
    // AUD-P3 (audit 2026-11-23) — the carrier-initiated pass into space (`ToSpace`).
    //
    // Every space pass used to be receiver-initiated. `TryBuildRunPassOption` needs an advertised run or a
    // team-mate already sprinting at `MinUncommittedRunSpeed`, and even then the uncommitted lead is
    // hedged to 1.5 m on top of the planner's 2.5 m cap. A carrier could therefore not look at a
    // team-mate with empty onside grass in front of him, play the ball into that grass, and thereby
    // trigger the run — the audit's Capture 4. The builder below does exactly that: 1–2 bounded probes in
    // the receiver's own lane, a physical race test over the one reach model, and a *firm* (crisp-floor)
    // ball timed to the grass rather than a slow roller aimed at where the receiver is standing.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// AUD-P3: candidate tag of a carrier-initiated pass into empty grass ahead of a team-mate. Public
    /// because it is a candidate identity — commitment, the claim path and the inspector recognise the
    /// action by it. It is deliberately <b>not</b> in <see cref="IsDeliveredToRun"/>: the carrier chose
    /// the grass, no team-mate announced that meeting, so this ball must not claim an advertisement.
    /// </summary>
    public const string SpacePassTag = "ToSpace";

    /// <summary>ai81: candidate tag of a lobbed through-ball played over defenders into space ahead of a runner.</summary>
    public const string LobbedSpacePassTag = "LobToSpace";

    /// <summary>ai81: shorter pocket slip-pass probe distance ahead of a receiver in the attacking third or in motion.</summary>
    public const float SpaceProbePocketMeters = 5.5f;

    /// <summary>ai81: diagonal channel probe forward distance, paired with ±SpaceProbeDiagonalLateralMeters.</summary>
    public const float SpaceProbeDiagonalForwardMeters = 10f;

    /// <summary>ai81: lateral offset of the diagonal channel space probe, in metres.</summary>
    public const float SpaceProbeDiagonalLateralMeters = 4.5f;

    /// <summary>ai88: forward distance of the inward half-space channel probe from a wide receiver, in metres.</summary>
    public const float SpaceProbeInwardForwardMeters = 12f;

    /// <summary>ai88: inward lateral shift of the half-space channel probe from a wide receiver, in metres.</summary>
    public const float SpaceProbeInwardLateralMeters = 8.5f;

    /// <summary>ai88: minimum absolute lateral coordinate for a receiver to trigger the inward half-space probe, in metres.</summary>
    public const float SpaceProbeWideMinLateralMeters = 14f;

    /// <summary>ai81/ai88: bounded penetration preference for behind-the-line, wide-channel, or open half-space passes.</summary>
    public const float SpacePenetrationPreferenceMax = 0.18f;

    /// <summary>
    /// AUD-P3: the nearer of the two space probes, in metres ahead of the receiver along the attack axis.
    /// The pair (8 m, 14 m) is the audit's own suggestion: 8 m is a ball the receiver attacks in a stride,
    /// 14 m is the penetrative ball that actually turns him round and goes past a line.
    /// </summary>
    public const float SpaceProbeNearMeters = 8f;

    /// <summary>
    /// AUD-P3: the farther of the two space probes, in metres ahead of the receiver along the attack axis.
    /// It is tried first — if the far grass is onside and won, it is the more penetrative ball; the near
    /// probe is the bounded fallback when the far one is offside-limited or crowded. Two probes, never more.
    /// </summary>
    public const float SpaceProbeFarMeters = 14f;

    /// <summary>
    /// AUD-P3: smallest forward gain, in metres, a probe must still offer after the offside/pitch clamp
    /// before it is a pass into space at all. Without it a receiver standing on the line would be "played
    /// into space" half a metre ahead of his own feet — a duplicate of the feet pass wearing a new tag.
    /// </summary>
    public const float SpaceProbeMinForwardMeters = 3f;

    /// <summary>
    /// AUD-P3: margin every probe keeps from the goal line and both touchlines, in metres. The audit's own
    /// figure (">= 3.0 m inside touchlines"): a firm ball into grass three metres from the line is a ball
    /// the receiver can still run onto, not a ball aimed out of play.
    /// </summary>
    public const float SpaceProbePitchMarginMeters = 3f;

    /// <summary>
    /// AUD-P3: radius around a probe inside which a believed opponent makes the grass crowded, in metres.
    /// Two bodies inside four metres are not "space": the arena the receiver would run into is occupied.
    /// </summary>
    public const float SpaceProbeCrowdRadiusMeters = 3.6f;

    /// <summary>
    /// AUD-P3: minimum <see cref="EvaluateSpaceFreedom"/> at the probe (0..1, saturating at
    /// <see cref="SpaceFreedomSaturationMeters"/> = 9 m), so 0.55 is roughly five metres of room. The
    /// hard radius above is the "nobody is standing there" test; this is the "there is grass to run into"
    /// test, because the ball is played to a region the receiver has to attack.
    /// </summary>
    public const float SpaceProbeMinFreedom01 = 0.48f;

    /// <summary>
    /// AUD-P3: race margin, in seconds, by which the receiver's real arrival at the probe must beat the
    /// nearest believed opponent's. 0.35 s is a clear stride, not a photo finish: below it the "space" is
    /// a 50/50 and a firm ball into it is a pass into a contest.
    /// </summary>
    public const float SpaceRaceMarginSeconds = 0.35f;

    /// <summary>
    /// AUD-P3: horizon of the race query, in seconds. The shared reach model's own default — a race that
    /// cannot be decided inside it is not a race the carrier can plan against.
    /// </summary>
    public const float SpaceRaceHorizonSeconds = TimeToReachModel.DefaultHorizonSeconds;

    /// <summary>
    /// AUD-P3: radius of the promised meeting region, in metres. The promise is the grass, not a dot: the
    /// ball is played to arrive in a region the receiver runs into, and the pass model's promise timing
    /// tolerance scales with it (<c>radius x 0.5 / PromisedRegionCrossSpeed</c> = 0.31 s here).
    /// </summary>
    public const float SpacePromiseRadiusMeters = 4f;

    /// <summary>
    /// ai68 (Task 1): reaction allowance, in seconds, added to a moving runner's reach arrival when
    /// checking whether a <c>ToSpace</c> ball stays in bounds and catchable.
    /// </summary>
    internal const float SpaceReceiverReactionSeconds = 0.12f;

    /// <summary>
    /// AIB-10 (audit 2026-11-23, finding 4) / AIB-11 (finding 6) / 2026-11-24 owner-review correction: the
    /// <b>one shared roll-out bound</b>, in metres, that every promised ground pass must respect — how far
    /// past the promised region the rolling ball may be at the moment the receiver is there before the promise
    /// is a fiction.
    ///
    /// The space promise's <c>ArrivalSeconds</c> is deliberately the ball's own flight (AUD-P3: the timing
    /// term is exactly 1 and the lead is not double-charged), so the pass model cannot see that a ball struck
    /// well before the receiver's arrival has already rolled out of the region; the advertised-run promise has
    /// the same failure from the other side (a firm ball timed seconds early rolls past the meet). The measured
    /// form of both is <see cref="RolledPastPromiseMeters"/>: the ball must still be within the promise region
    /// <b>plus one receiving reach</b> at the promise's contest moment, or the pass is refused. The reach is
    /// the pass model's own intercept-reach floor (<see cref="PassSuccessModel.LaneStepInReachMeters"/>, 1.22 m;
    /// execution plays the ball at ~1.24 m), because the promise names the region the receiver will be in, not
    /// the exact point: a ball just past the region's edge is still a ball the man in it can touch. Measured:
    /// a legitimate 21.8 m space ball sits 4.1 m past its aim point when the receiver arrives (inside the
    /// 5.22 m bound), while the audit's impossible ball is ~16 m past. The audit's blunt alternative
    /// (<c>receiverArrival &gt; flight + 0.35 s</c>) was not used: the roll-out is the quantity the promise
    /// is actually about, and 0.35 s is a 4–6 m lag at a crisp ball's arrival speed.
    ///
    /// <para><b>2026-11-24 review correction:</b> named <c>SpacePromiseCatchRadiusMeters</c> when only the
    /// space probe used it. It is now the single criterion for every promised pass — the advertised and one-two
    /// <c>ToRun</c> paths reject through it in <see cref="TryAddGroundPass"/> — so it carries the shared name.
    /// The value is unchanged: lowering it to 4 m without new lane evidence flipped a legitimate 21.8 m ball
    /// and three fixtures (AIB-10 batch), and an advertised run's 5 m meeting region is wider than the 4 m space
    /// one, so this bound is if anything conservative there.</para>
    /// </summary>
    public const float PromiseCatchRadiusMeters =
        SpacePromiseRadiusMeters + PassSuccessModel.LaneStepInReachMeters;

    /// <summary>
    /// ai63 (Task 2.3): distance-scaled catch bound, in metres. On a short 6–8 m pass, the flat 5.22 m
    /// radius allows a ball to arrive early and roll nearly another full pass length past the receiver;
    /// scaling with <c>0.35 × distance</c> (floored at <c>LaneStepInReachMeters + 0.5</c> = 1.72 m, capped at
    /// <see cref="PromiseCatchRadiusMeters"/>) keeps short passes tight (~2.1 m at 6 m, ~3.5 m at 10 m) while
    /// preserving the exact 5.22 m bound for passes ≥ 15 m.
    /// </summary>
    public static float EffectivePromiseCatchRadiusMeters(float passDistanceMeters)
    {
        if (!float.IsFinite(passDistanceMeters) || passDistanceMeters <= 0f)
            return PromiseCatchRadiusMeters;

        return MathF.Min(
            PromiseCatchRadiusMeters,
            MathF.Max(PassSuccessModel.LaneStepInReachMeters + 0.5f, 0.35f * passDistanceMeters));
    }

    /// <summary>
    /// AUD-P3: base confidence of a space promise. The confidence is derived from the measured race
    /// margin — <c>base + weight x clamp(margin / scale, 0, 1)</c>, clamped into
    /// <c>[floor, 1]</c> — so a receiver who wins by the minimum 0.35 s gets
    /// <c>0.5 + 0.5 x 0.35 = 0.675</c> and one who wins by a second or more gets 1.0. It is never the
    /// arbitrary 1.0 that would make an unraced ball look certain, and it is the only place the race
    /// enters the pass model (the promise replaces the receiver-arrival estimate).
    /// </summary>
    public const float SpacePromiseConfidenceBase = 0.62f;

    /// <summary>AUD-P3/ai88: how much of a full race margin scale the promise confidence carries.</summary>
    public const float SpacePromiseConfidenceMarginWeight = 0.38f;

    /// <summary>AUD-P3/ai88: race margin, in seconds, at which the confidence term saturates (a clear win).</summary>
    public const float SpacePromiseConfidenceMarginScaleSeconds = 0.85f;

    /// <summary>
    /// AUD-P3: floor of the derived space-promise confidence. Unreachable with the 0.35 s race margin
    /// (<c>base + weight x 0.35 = 0.675</c>); kept as the stated lower bound of the derivation so a later
    /// relaxation of the margin cannot produce a zero-confidence "promise" that the pass model would
    /// silently treat as unpromised.
    /// </summary>
    public const float SpacePromiseConfidenceFloor = 0.2f;

    /// <summary>
    /// AUD-P6 / Fix 5.1: the fraction of the routine pass trigger a penetrative ball gets to wait, as a
    /// first-touch release window. The audit asked for "<b>immediately</b>, without waiting out the 0.45 s
    /// lockout", and that was implemented first — but a zero lockout is contradicted by two recorded
    /// invariants: AUD-F18 pins the team tempo trait ("tempo must change how quickly a carrier releases the
    /// ball") and <c>ScheduledDecisionTests</c> pins that a scheduled decision's first scored command is a
    /// movement command, not a kick. At a zero lockout every tempo released a pass on tick 1, deleting the
    /// tempo ordering the trait exists for. The measured compromise is this scale: a penetrative ball waits
    /// <c>passTriggerSeconds x 0.35</c> (the trigger band is 0.315–0.615 s over the whole tempo range, so the
    /// window is ≈0.11–0.22 s, i.e. 7–13 ticks) instead of 0.315–0.615 s, which keeps the trait's ordering
    /// (fast &lt; slow) while releasing the one-touch through ball well before the routine lockout. The routine,
    /// lateral and safe passes keep the full delay.
    /// <para>Note that the <b>unit</b> of the audit's own fix is preserved: inside the window only the
    /// penetrative subset is built (promised/advertised run, <c>ToSpace</c>, a geometrically line-breaking
    /// feet ball), never the routine set.</para>
    /// </summary>
    public const float PenetrativeReleaseScale = 0.35f;

}
