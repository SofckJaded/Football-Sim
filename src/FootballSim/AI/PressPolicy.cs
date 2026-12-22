using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Tactics;

namespace FootballSim.AI;

/// <summary>
/// The defensive acts A6.1 generates, on one vocabulary.
///
/// Before this the defending half of the candidate set had two acts with names and nothing else: the
/// elected responder's <c>CloseDownCarrier</c> and the second defender's <c>ChallengeCarrier</c>. There was
/// no delay, no screen, no explicit tracking of a marked runner and no drop, so "defend" meant "run at the
/// carrier" for two players and "walk to the anchor" for everybody else. The plan asks for the whole list
/// to exist, and — more importantly — for the acts to be *balanced*: two defenders must not
/// independently abandon the same dangerous space.
/// </summary>
public enum PressAction
{
    /// <summary>Close the carrier down. The elected responder's act, from the goal side (A6.2's angle).</summary>
    Press,

    /// <summary>
    /// A second defender stepping in front of the carrier, from the opposite side to the presser, so the
    /// two bodies shade both exits instead of stacking on one. A6.1's shape of the old body challenge.
    /// </summary>
    SupportPress,

    /// <summary>Hold the carrier at a jockeying distance instead of diving in, when nobody covers behind.</summary>
    Delay,

    /// <summary>Drop behind the presser onto the lane that matters, scored by the cover shadow (A6.2).</summary>
    Cover,

    /// <summary>Stand on the opponent's most dangerous forward pass lane instead of pressing.</summary>
    Screen,

    /// <summary>Stay goal-side of a marked runner and move with him, rather than at his stale job anchor.</summary>
    Track,

    /// <summary>Attack a pass in flight (the existing interceptor / presser chase). Declared for the one vocabulary.</summary>
    Intercept,

    /// <summary>Step onto the carrier-to-goal shooting ray to block a strike inside shot range.</summary>
    BlockShot,

    /// <summary>Keep the ground the duty already owns: the line and the shape hold.</summary>
    Hold,

    /// <summary>Retreat toward the own goal when the press has been beaten and a runner is beyond it.</summary>
    Drop
}

/// <summary>
/// What one defending player can see that says "this is the moment to press" (A6.2).
///
/// Each field is an observable, not an intention: a pass travelling back toward the opponent's own goal, a
/// ball that has squirted away from the opponent who just touched it, a carrier running toward his own
/// goal (the honest read of "rear-facing" without a perception field for an opponent's body), a slow pass,
/// and the touchline standing next to the carrier. The plan says these are *evidence* and that cover and
/// bypass risk moderate it — so they are summed here, once, and never used as a licence to press alone.
/// </summary>
public readonly record struct PressEvidence(
    float BackPass01,
    float PoorTouch01,
    float RearFacing01,
    float SlowPass01,
    float Touchline01)
{
    /// <summary>Nothing supports pressing: the moment is only as good as the carrier's position.</summary>
    public static PressEvidence None => default;

    /// <summary>True when every signal is zero.</summary>
    public bool IsEmpty =>
        BackPass01 <= 0f && PoorTouch01 <= 0f && RearFacing01 <= 0f && SlowPass01 <= 0f && Touchline01 <= 0f;

    /// <summary>Compact text form for a failure message or a trace line.</summary>
    public string Describe() =>
        IsEmpty
            ? "no evidence"
            : $"back {BackPass01:F2} · touch {PoorTouch01:F2} · rear {RearFacing01:F2} · " +
              $"slow {SlowPass01:F2} · line {Touchline01:F2}";
}

/// <summary>
/// The believing team's pressing picture for one player, built only from his own observation (A6.1).
///
/// It answers the questions the balance needs, and it answers them the same way for every member of the
/// team because every member sees the same team-mates (A2.2 observes team-mates in full) and the second man
/// is a match-level election published in <see cref="FootballerObservation.SupportPresserPlayerId"/>:
/// <list type="bullet">
/// <item>who is pressing (<see cref="PresserId"/> — the allocator's elected responder);</item>
/// <item>who is the one defender allowed to step in beside him (<see cref="IsSupport"/>);</item>
/// <item>who is the designated cover behind the press (<see cref="IsCover"/>);</item>
/// <item>whether anybody is actually behind the press (<see cref="HasCoverBehind"/>);</item>
/// <item>how exposed the goal-side space already is (<see cref="BypassRisk01"/>);</item>
/// <item>how much the situation itself argues for pressing (<see cref="Urgency01"/>, moderated by
///   cover and bypass risk);</item>
/// <item>what the team has already decided about the turnover (<see cref="Turnover"/>, A6.4) — a team fact
///   published in the observation, like the elected second man.</item>
/// </list>
/// </summary>
public readonly record struct PressSituation(
    bool HasCarrier,
    int CarrierId,
    Vector2 CarrierXZ,
    Vector2 CarrierVelocityXZ,
    int PresserId,
    Vector2 PresserXZ,
    bool IsPresser,
    bool IsSupport,
    bool IsCover,
    bool HasCoverBehind,
    float BypassRisk01,
    float Danger01,
    float Urgency01,
    PressEvidence Evidence,
    TurnoverResponse Turnover = TurnoverResponse.None)
{
    /// <summary>No carrier in the picture: nothing here applies.</summary>
    public static PressSituation None => default;

    /// <summary>Compact text form for a failure message or a trace line.</summary>
    public string Describe() =>
        !HasCarrier
            ? "no carrier"
            : $"carrier #{CarrierId} at ({CarrierXZ.X:F1}, {CarrierXZ.Y:F1}) · presser #{PresserId}" +
              $" · cover {(HasCoverBehind ? "behind" : "none")} · bypass {BypassRisk01:F2}" +
              $" · urgency {Urgency01:F2} · turnover {Turnover} · {Evidence.Describe()}";
}

/// <summary>
/// One defensive movement candidate (A6.1/A6.2): what to do, where, and why (the score, the cover shadow
/// it casts and how urgent the situation was).
///
/// <see cref="IsPrimary"/> separates the one act that *is* this player's defensive decision this tick
/// (press, support, delay, cover, hold) from the supporting acts that compete with his team duty
/// (screen, track, drop). A primary act replaces the duty for the tick because the balance already
/// decided that this player is the one whose movement is the defence; a supporting act is an extra
/// candidate on the same scale as the job anchor.
/// </summary>
public readonly record struct PressCandidate(
    PressAction Action,
    Vector2 TargetXZ,
    int TargetPlayerId,
    float Score,
    float Shadow01,
    bool IsPrimary)
{
    /// <summary>True when the arrival is close enough for the execution layer to accept a tackle.</summary>
    public bool WantsTackle { get; init; }

    /// <summary>The player's own label for the act, used by the trace and the inspector.</summary>
    public string ActionName => PressPolicy.ActionNameOf(Action, WantsTackle);
}

/// <summary>
/// A6.1/A6.2: the team's pressure-cover-balance, as one bounded, belief-only policy.
///
/// This is deliberately not a second allocator. Team roles stay where they were — the match elects one
/// ball responder (<see cref="TacticalJob.Presser"/>) and <see cref="TeamJobCoordinator"/> keeps assigning
/// the cover, the markers and the line. What this type adds is the *local* answer the old body challenge
/// never asked for: given who is already committing, may this defender commit too, and if not, what does
/// "defend" mean for him? The rules are small on purpose:
///
/// <list type="bullet">
/// <item><b>one second man.</b> Exactly one team-mate may step in beside the presser: the nearest
///   central defender or holding midfielder to the carrier, elected once for the team and published in
///   every player's observation. Everybody else keeps the structure.</item>
/// <item><b>cover first.</b> Stepping in is allowed when somebody is already goal-side of the press (the
///   line is the cover) or when the player is himself goal-side of the carrier — a defender stepping
///   forward from in front of the ball abandons nothing. With no cover and no goal-side position, the act
///   is <see cref="PressAction.Delay"/> (hold him up) or <see cref="PressAction.Hold"/> (keep the ground),
///   never a dive in.</item>
/// <item><b>opposite sides.</b> The second man takes the side of the carrier the presser is not on, so
///   between the two of them both lateral exits are shaded and they cannot be beaten by a single step.</item>
/// <item><b>the cover shadows the lane.</b> The player the allocator made the cover drops behind the
///   presser to the point that blocks the opponent's most dangerous forward pass, scored by
///   <see cref="CoverShadow01"/> instead of by a fixed distance (A6.2).</item>
/// <item><b>the team answer comes first.</b> Whatever the local picture says, a team that has answered its
///   turnover with <see cref="TurnoverResponse.Retreat"/> does not add a second body in front of the ball,
///   while one that chose <see cref="TurnoverResponse.CounterPress"/> has already compared the numbers and
///   its second man steps in without passing this player's own urgency test (A6.4). The presser's standing
///   depth is the same answer — see <see cref="PressStandoffFor"/>.</item>
/// </list>
///
/// <b>Knowledge boundary.</b> Every input is the player's own <see cref="FootballerObservation"/>: the
/// carrier's believed position and velocity, team-mates observed in full (A2.2), opponents as beliefs with
/// their age and uncertainty. No opponent's intent, hidden attribute or live truth is read, and the
/// answer is an estimate about belief, not a read of another player's controller.
/// </summary>
public static class PressPolicy
{
    // ---------------------------------------------------------------------------------------------
    // Engagement geometry.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Furthest a second defender travels to step in beside the presser, in metres.</summary>
    public const float SupportEngageMeters = 12f;

    /// <summary>Attack-relative projection inside which a second defender is always worth engaging
    /// (14 m inside the team's own half). Higher up the pitch the evidence has to argue for it.</summary>
    public const float SupportOwnHalfProjX = -14f;

    /// <summary>Urgency at which a second defender engages even outside his own half (A6.2's evidence).</summary>
    public const float SupportUrgencyGate = 0.52f;

    /// <summary>
    /// Furthest a defender may be goal-side of the presser and still count as the cover behind it, in
    /// metres. This is the depth of a normal defensive block behind a press at the halfway line, not the
    /// length of a back four's own third: set it any tighter and a press with a full line fifteen metres
    /// behind it reads as "alone in the world" and stops closing the carrier down.
    /// </summary>
    public const float CoverLinkMeters = 20f;

    /// <summary>Goal-side distance at which a team-mate counts as behind the press, in metres.</summary>
    public const float CoverBehindMarginMeters = 0.5f;

    /// <summary>Maximum lateral offset from the carrier-to-own-goal axis for a team-mate to count as behind the press.</summary>
    public const float CoverMaxLateralMeters = 11f;

    /// <summary>
    /// Depth of the presser's standing point when somebody covers behind him, in metres. Inside the execution
    /// layer's standing-tackle reach (1.60 × 0.75 = 1.20 m) and trigger range (1.30–1.58 × ReachRadius), so the
    /// presser actually closes into tackle contact instead of braking short.
    /// </summary>
    public const float PressStandoffMeters = 0.85f;

    /// <summary>
    /// Depth of the presser's standing point when he is alone, in metres. A lone defender jockeys: he
    /// keeps himself between the carrier and the goal instead of committing his body, because losing the
    /// tackle with nobody behind is how an unsupported press is beaten.
    /// </summary>
    public const float DelayStandoffMeters = 2.8f;

    /// <summary>
    /// Depth of the presser's standing point when the team has decided to <b>retreat</b> (A6.4), in metres.
    /// Deeper than a jockey on purpose: the side is getting back behind the ball, so the man on the ball
    /// shepherds him rather than holding him at tackling range.
    /// </summary>
    public const float RetreatStandoffMeters = 4.5f;

    /// <summary>Bypass risk above which the lone presser jockeys instead of closing to contact range.</summary>
    public const float JockeyBypassRisk = 0.30f;

    /// <summary>Base score of the screen act, before the shadow it casts and the travel to it (A6.2).</summary>
    private const float ScreenBaseScore = 1.03f;

    /// <summary>How much of the shadow a screening point casts the screen's score carries.</summary>
    private const float ScreenShadowWeight = 0.12f;

    /// <summary>How much travelling to a screening point costs, per unit of <see cref="ScreenTravelReferenceMeters"/>.</summary>
    private const float ScreenTravelWeight = 0.08f;

    /// <summary>Distance over which the screen's travel cost is charged.</summary>
    private const float ScreenTravelReferenceMeters = 30f;

    /// <summary>Depth of the second defender's standing point, in metres.</summary>
    public const float SupportStandoffMeters = 1.05f;

    /// <summary>Shared standing-tackle trigger multiplier inside execution's 1.60x reach, scaled by pressing aggression.</summary>
    public static float TackleTriggerMultiplier(float pressingAggression01) => Math.Clamp(
        1.45f + 0.20f * (pressingAggression01 - PlayerTendencyBaselines.PressingAggression),
        1.30f,
        1.58f);

    /// <summary>
    /// Batch 3.3 (ai86): belief-only defensive tackle patience gate. Because a missed lunge now carries
    /// a 0.38 s stumble recovery, defenders jockey and wait for a real trigger (loose/heavy touch, tight
    /// front-cone access, cover behind with front/side angle, high aggression, or urgent own-box defence)
    /// instead of lunging blindly from behind an isolated carrier.
    /// </summary>
    public static bool ShouldCommitTackle(
        in FootballerObservation obs,
        in PressSituation situation,
        Vector2 selfXZ,
        Vector2 ballXZ,
        float distToBallNow,
        PitchDimensions pitch)
    {
        // Law 12: never lunge/tackle into a goalkeeper holding the ball in their hands.
        if (obs.BallControlState == BallControlState.KeeperHeld)
            return false;

        // Do not emit a doomed tackle request while still in kick/tackle recovery.
        if (!obs.AvailableToKick)
            return false;

        float reach = obs.SelfAttributes.ReachRadius;
        float triggerRange = reach * TackleTriggerMultiplier(obs.SelfTendencies.PressingAggression01);
        if (distToBallNow > triggerRange)
            return false;

        // Loose or in-flight balls have no controlling carrier to beat the defender: claim crisply.
        if (!situation.HasCarrier)
            return true;

        float ballProjX = ballXZ.X * obs.AttackingDirectionX;
        bool urgentOwnBox = ballProjX < -30f;

        Vector2 toBallDir = SimMath.SafeNormalize(ballXZ - selfXZ, obs.SelfFacingXZ);
        float facingDot = Vector2.Dot(SimMath.SafeNormalize(obs.SelfFacingXZ, toBallDir), toBallDir);
        float distBallToCarrier = Vector2.Distance(ballXZ, situation.CarrierXZ);

        // Estimate carrier travel/shield axis strictly from perceived velocity + attack direction.
        Vector2 carrierAxis = situation.CarrierVelocityXZ.LengthSquared() > 0.36f
            ? Vector2.Normalize(situation.CarrierVelocityXZ)
            : new Vector2(-obs.AttackingDirectionX, 0f);
        Vector2 dirCarrierToSelf = SimMath.SafeNormalize(selfXZ - situation.CarrierXZ, -carrierAxis);
        float approachDot = Vector2.Dot(carrierAxis, dirCarrierToSelf);

        // Never blind-lunge from directly behind (> 130 deg) without cover outside the own box.
        if (approachDot < -0.64f && !situation.HasCoverBehind && !urgentOwnBox)
            return false;

        // Trigger 1: exposed/heavy touch or tight front-cone reach.
        if (distBallToCarrier > 0.65f || (distToBallNow <= reach * 1.15f && facingDot > 0.55f))
            return true;

        // Trigger 2: cover behind and front/side approach (never blind rear clip).
        if (situation.HasCoverBehind && approachDot >= -0.45f && facingDot > 0.25f)
            return true;

        // Trigger 3: high pressing aggression, trap presser, or desperate own-box defence.
        if (facingDot > 0.15f &&
            (urgentOwnBox ||
             obs.Trap.IsPresser ||
             (obs.SelfTendencies.PressingAggression01 > 0.72f && approachDot >= -0.50f)))
            return true;

        return false;
    }

    /// <summary>How far a jockeying second defender keeps from the carrier, in metres.</summary>
    public const float SupportDelayStandoffMeters = 3.8f;

    /// <summary>Furthest a second defender jockeys from; beyond this he holds his ground instead.</summary>
    public const float DelayRangeMeters = 13f;

    /// <summary>Distance at which a marked runner is tracked on his goal side, in metres.</summary>
    public const float TrackStandoffMeters = 1.4f;

    /// <summary>Depth a beaten line drops toward its own goal, in metres.</summary>
    public const float DropMeters = 2.5f;

    /// <summary>Bypass risk at which a line duty adds a drop candidate.</summary>
    public const float DropBypassRisk = 0.45f;

    // ---------------------------------------------------------------------------------------------
    // Evidence and urgency (A6.2).
    // ---------------------------------------------------------------------------------------------

    /// <summary>Start of the touchline band inside which the line counts as a defender, in metres.</summary>
    public const float TouchlineWarnMeters = 10f;

    /// <summary>Ball speed at which a pass is no longer "slow", in metres per second.</summary>
    public const float SlowPassSpeedMeters = 11f;

    /// <summary>How far from the last toucher a loose ball still reads as a poor touch, in metres.</summary>
    public const float PoorTouchRadiusMeters = 6f;

    /// <summary>Slowest loose ball that reads as a touch getting away from the player, in metres per second.</summary>
    public const float PoorTouchMinSpeed = 1.5f;

    /// <summary>How much urgency is discounted when nobody is behind the press.</summary>
    public const float UncoveredUrgencyScale = 0.55f;

    /// <summary>How much an already-bypassed press discounts the urgency.</summary>
    public const float BypassedUrgencyScale = 0.30f;

    /// <summary>Evidence weights, in the order the evidence is recorded. They sum to 1.</summary>
    private const float BackPassWeight = 0.20f;
    private const float PoorTouchWeight = 0.28f;
    private const float RearFacingWeight = 0.16f;
    private const float SlowPassWeight = 0.16f;
    private const float TouchlineWeight = 0.20f;

    /// <summary>How much the evidence weighs against the carrier's own danger in the urgency.</summary>
    private const float DangerUrgencyWeight = 0.42f;
    private const float EvidenceUrgencyWeight = 0.38f;
    private const float ProfileUrgencyWeight = 0.20f;

    // ---------------------------------------------------------------------------------------------
    // Angled pressure and the cover shadow (A6.2).
    // ---------------------------------------------------------------------------------------------

    /// <summary>Number of approach angles scanned around the carrier (45° apart).</summary>
    private const int ApproachAngles = 8;

    /// <summary>Weight of standing goal-side of the carrier in the approach score.</summary>
    private const float ApproachGoalSideWeight = 0.52f;

    /// <summary>Weight of blocking the carrier's useful exits in the approach score.</summary>
    private const float ApproachExitWeight = 0.36f;

    /// <summary>Weight of taking the side of the carrier the presser is not on.</summary>
    private const float ApproachSpacingWeight = 0.12f;

    /// <summary>How much an exit toward the nearer touchline is discounted, at the line itself.</summary>
    private const float TouchlineExitSafety = 0.55f;

    /// <summary>Corridor width inside which a body blocks a pass lane, in metres.</summary>
    public const float CoverCorridorMeters = 2.4f;

    /// <summary>Depth from the carrier at which a forward option is worth shadowing, in metres.</summary>
    public const float ScreenDangerMeters = 24f;

    /// <summary>Closest a shadowed receiver may be to the carrier to count as a forward option, in metres.</summary>
    public const float ScreenMinForwardMeters = 2f;

    /// <summary>How far along the carrier-to-receiver line the screen stands.</summary>
    public const float ScreenFraction = 0.55f;

    /// <summary>Base depth of the cover behind the presser, in metres.</summary>
    public const float CoverBaseDepthMeters = 5.5f;

    /// <summary>Extra depth a compact side puts between the press and its cover, in metres.</summary>
    public const float CoverDepthSpreadMeters = 5f;

    /// <summary>How far from the presser the cover may be placed laterally, in metres.</summary>
    private const float CoverLateralMeters = 4f;

    /// <summary>Largest number of candidates one player can be offered by this policy.</summary>
    public const int MaxCandidates = 2;

    /// <summary>Maximum distance from an opponent pass ray for a non-responder to step in to intercept.</summary>
    public const float InterceptRayMaxDistanceMeters = 14f;

    /// <summary>Maximum perpendicular distance from the carrier-to-goal ray for a defender to block a shot.</summary>
    public const float ShotBlockRayMaxDistanceMeters = 3.2f;

    /// <summary>Maximum carrier-to-goal distance at which a non-presser steps onto the ray to block a shot.</summary>
    private const float ShotBlockActivationRangeMeters = 19.5f;

    // ---------------------------------------------------------------------------------------------
    // Builders.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Builds this player's pressing picture from his own observation. Pure: no match state, no shared
    /// cache, no clock. Every role is resolved the same way for every member of the team, because every
    /// member observes the team in full.
    /// </summary>
    public static PressSituation BuildSituation(in FootballerObservation obs, PitchDimensions pitch)
    {
        Vector2 ownGoalXZ = new(-obs.AttackingDirectionX * pitch.HalfLength, 0f);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);

        bool hasCarrier = false;
        int carrierId = 0;
        Vector2 carrierXZ = ballXZ;
        Vector2 carrierVel = Vector2.Zero;

        if (obs.BallControlState == BallControlState.Controlled &&
            obs.BallControllingPlayerId is int controlling &&
            controlling != obs.SelfId &&
            TryFind(obs, controlling, out PerceivedEntity carrier) &&
            carrier.Team != obs.SelfTeam)
        {
            carrierId = controlling;
            carrierXZ = new Vector2(carrier.EstimatedPosition.X, carrier.EstimatedPosition.Z);
            carrierVel = new Vector2(carrier.EstimatedVelocity.X, carrier.EstimatedVelocity.Z);
            hasCarrier = true;
        }

        Vector2 goalSide = SimMath.SafeNormalize(
            ownGoalXZ - carrierXZ, new Vector2(-obs.AttackingDirectionX, 0f));

        int presserId = ResolvePresser(obs, ballXZ, selfXZ);
        bool isPresser = presserId == obs.SelfId;
        Vector2 presserXZ = selfXZ;
        if (!isPresser && presserId > 0 && TryFind(obs, presserId, out PerceivedEntity presser))
            presserXZ = new Vector2(presser.EstimatedPosition.X, presser.EstimatedPosition.Z);

        int supportId = 0;
        if (hasCarrier && !isPresser)
        {
            // With a match-level election this is the one declared second man; without one (standalone
            // probes and fixtures) fall back to this player's own picture. The fallback is approximate by
            // construction — the observation is noisy — which is exactly why the live path does not use it.
            supportId = obs.SupportPresserPlayerId is int designated
                ? Math.Max(0, designated)
                : ResolveSupport(obs, carrierXZ, presserId, pitch);
        }
        // A temporary responsibility (A3.3) is an exception layered on a team-mate's vacated slot: it takes
        // precedence over taking a second pressing role, or the gap it exists to protect opens again.
        bool isSupport = supportId == obs.SelfId && !obs.IsTemporaryResponsibility;

        bool isCover = !isPresser &&
                       !obs.IsTemporaryResponsibility &&
                       obs.TacticalJob == TacticalJob.CoverDefender;

        bool hasCoverBehind = HasTeammateBehind(obs, presserXZ, carrierXZ, goalSide) ||
                              // A7.2: the elected second man has told this player he is behind him. The
                              // shout is about the caller's own position, not about the opponent, so it is
                              // the one team fact that can replace a geometry the presser could not see.
                              obs.Calls.Kind == TeamCallKind.Cover;
        float bypass = BypassRisk(
            obs, presserXZ, carrierXZ, carrierId, hasCarrier, goalSide, pitch);
        float danger = Clamp01(1f - Vector2.Distance(carrierXZ, ownGoalXZ) / (pitch.HalfLength * 1.65f));
        PressEvidence evidence = ReadEvidence(obs, hasCarrier, carrierVel, carrierXZ, ballXZ, pitch);

        float urgency = Clamp01(
            DangerUrgencyWeight * danger +
            EvidenceUrgencyWeight * EvidenceStrength(evidence) +
            ProfileUrgencyWeight * Clamp01(obs.TeamProfile.PressingIntensity01));
        if (!hasCoverBehind) urgency *= UncoveredUrgencyScale;
        urgency *= 1f - BypassedUrgencyScale * bypass;
        urgency = Clamp01(urgency);

        return new PressSituation(
            hasCarrier, carrierId, carrierXZ, carrierVel,
            presserId, presserXZ, isPresser, isSupport, isCover,
            hasCoverBehind, bypass, danger, urgency, evidence,
            obs.TeamTurnover.Response);
    }

    /// <summary>
    /// Offers this player's defensive candidates. Returns how many were written (0–<see cref="MaxCandidates"/>).
    ///
    /// The primary acts are returned alone because they *are* this player's defensive decision for the
    /// tick; the supporting acts are extra candidates that compete with the player's duty on the same
    /// scale. Order is deterministic: primary first, then at most one supporting act.
    /// </summary>
    public static int Build(
        in FootballerObservation obs,
        in PressSituation situation,
        PitchDimensions pitch,
        Span<PressCandidate> buffer)
    {
        if (buffer.Length == 0) return 0;

        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);

        // A8.4: a live trap names this player as its screener. That is a team commitment, so the candidate is
        // offered even when the carrier himself is outside this player's own sight cone — the ball's position
        // is always known, and the trap gives the point relative to it.
        bool isTrapScreener = obs.Trap.IsScreener;

        if (!situation.HasCarrier)
        {
            if (obs.BallControlState == BallControlState.InFlightPass &&
                obs.PossessingTeam != obs.SelfTeam &&
                !situation.IsPresser &&
                obs.SelfRole != TacticalRole.Goalkeeper &&
                TryFindIntercept(obs, situation, selfXZ, ballXZ, pitch, out Vector2 interceptXZ))
            {
                buffer[0] = new PressCandidate(
                    PressAction.Intercept, interceptXZ, 0, 1.04f, 0f, IsPrimary: true);
                return 1;
            }

            return isTrapScreener ? OfferTrapScreen(obs, situation, selfXZ, ballXZ, pitch, buffer) : 0;
        }

        // The presser is the other path's business: he closes down, optionally at jockeying depth.
        if (situation.IsPresser) return 0;

        Vector2 goalSide = GoalSideXZ(situation.CarrierXZ, obs, pitch);
        float carrierDistance = Vector2.Distance(selfXZ, situation.CarrierXZ);

        // Phase 3 (D11): when an opponent carrier is in shooting range with an open shot lane, the
        // nearest goal-side non-presser on the shooting ray steps onto the carrier-to-goal-center line.
        bool blockShotAvailable = TryFindShotBlock(obs, situation, selfXZ, pitch, out Vector2 blockShotXZ);

        // H1.2: a CoverDefender whose own flank/lane is directly attacked must contain/engage the carrier
        // right in front of him instead of retreating behind a distant midfield presser.
        bool coverDirectlyAttacked =
            situation.IsCover &&
            carrierDistance <= 7.0f &&
            Vector2.Dot(selfXZ - situation.CarrierXZ, goalSide) > 0f &&
            carrierDistance < Vector2.Distance(situation.PresserXZ, situation.CarrierXZ) - 1.5f;
        if (coverDirectlyAttacked)
        {
            if (ShouldContainCarrier(obs, situation, selfXZ, pitch))
            {
                ComputeContainment(obs, situation, selfXZ, pitch, out Vector2 target, out _, out _);
                buffer[0] = new PressCandidate(
                    PressAction.Delay, target, situation.CarrierId, 1.01f, 0f, IsPrimary: true);
                return 1;
            }

            Vector2 engageTarget = PressTarget(
                obs, situation, pitch, PressStandoffMeters, support: true);
            bool wantsTackle = ShouldCommitTackle(
                obs, situation, selfXZ, ballXZ, Vector2.Distance(selfXZ, ballXZ), pitch);
            buffer[0] = new PressCandidate(
                PressAction.SupportPress, engageTarget, situation.CarrierId, 1.01f, 0f, IsPrimary: true)
            {
                WantsTackle = wantsTackle
            };
            return 1;
        }

        // A6.1: the allocator's cover holds the lane behind the press, scored by what it shadows.
        if (situation.IsCover)
        {
            Vector2 cover = CoverPoint(obs, situation, pitch);
            float shadow = CoverShadow01(
                cover, situation, obs.VisiblePlayers, obs.SelfTeam, obs.AttackingDirectionX, pitch);
            buffer[0] = new PressCandidate(
                PressAction.Cover, cover, situation.CarrierId,
                0.99f + 0.10f * shadow, shadow, IsPrimary: true);
            return 1;
        }

        // A8.4: the trap's named screener takes the trap's point before local support logic can override it.
        if (isTrapScreener)
            return OfferTrapScreen(obs, situation, selfXZ, ballXZ, pitch, buffer);

        // A6.1/A6.2: exactly one team-mate may be the second man. He steps in only if the space behind
        // the press is covered (or he is himself goal-side, so stepping forward abandons nothing).
        if (situation.IsSupport)
        {
            // A6.4: a team that has decided to retreat is not adding a second body in front of the ball —
            // the whole point of the answer is that the side re-forms behind it.
            if (situation.Turnover == TurnoverResponse.Retreat)
            {
                if (blockShotAvailable)
                {
                    buffer[0] = new PressCandidate(
                        PressAction.BlockShot, blockShotXZ, situation.CarrierId, 1.03f, 1f, IsPrimary: true);
                    return 1;
                }

                Vector2 keep = obs.TacticalJobAnchor is Vector3 jobAnchor
                    ? new Vector2(jobAnchor.X, jobAnchor.Z)
                    : selfXZ + goalSide * 1.5f;
                buffer[0] = new PressCandidate(PressAction.Hold, keep, 0, 0.94f, 0f, IsPrimary: true);
                return 1;
            }

            bool goalSideOfCarrier = Vector2.Dot(selfXZ - situation.CarrierXZ, goalSide) > 0f;
            bool balanceHolds = situation.HasCoverBehind || goalSideOfCarrier;
            float carrierProj = situation.CarrierXZ.X * obs.AttackingDirectionX;

            // A6.4: a counter-press is the team's own answer to "are we enough bodies here?", so it replaces
            // this player's local urgency estimate. Every other answer keeps the local test.
            bool worthEngaging = situation.Turnover == TurnoverResponse.CounterPress ||
                                 carrierProj <= SupportOwnHalfProjX ||
                                 situation.Urgency01 >= SupportUrgencyGate ||
                                 EvidenceStrength(situation.Evidence) >= 0.5f;

            if (balanceHolds && worthEngaging && carrierDistance <= SupportEngageMeters)
            {
                float ballDistance = Vector2.Distance(selfXZ, ballXZ);

                Vector2 target = PressTarget(
                    obs, situation, pitch, SupportStandoffMeters, support: true);

                buffer[0] = new PressCandidate(
                    PressAction.SupportPress, target, situation.CarrierId,
                    0.995f + 0.10f * situation.Urgency01 + 0.05f * situation.BypassRisk01,
                    0f, IsPrimary: true)
                {
                    WantsTackle = ShouldCommitTackle(obs, situation, selfXZ, ballXZ, ballDistance, pitch)
                };
                return 1;
            }

            if (blockShotAvailable)
            {
                buffer[0] = new PressCandidate(
                    PressAction.BlockShot, blockShotXZ, situation.CarrierId, 1.03f, 1f, IsPrimary: true);
                return 1;
            }

            // Only step in to delay the carrier when no cover-backed primary presser is already tightly
            // engaging him goal-side; an unsupported second man still delays instead of diving in, while
            // a covered press lets the third defender hold shape instead of swarming into a 3-man pile.
            bool presserAlreadyEngagedWithCover =
                situation.HasCoverBehind &&
                situation.PresserId > 0 &&
                Vector2.Distance(situation.PresserXZ, situation.CarrierXZ) <= 5.5f &&
                Vector2.Dot(situation.PresserXZ - situation.CarrierXZ, goalSide) > 0f;
            if (carrierDistance <= DelayRangeMeters && !presserAlreadyEngagedWithCover)
            {
                Vector2 jockey = PressTarget(
                    obs, situation, pitch, SupportDelayStandoffMeters, support: true);
                buffer[0] = new PressCandidate(
                    PressAction.Delay, jockey, situation.CarrierId,
                    0.93f + 0.06f * situation.Urgency01, 0f, IsPrimary: true);
                return 1;
            }

            Vector2 hold = obs.TacticalJobAnchor is Vector3 anchor
                ? new Vector2(anchor.X, anchor.Z)
                : selfXZ + goalSide * 1.5f;
            buffer[0] = new PressCandidate(PressAction.Hold, hold, 0, 0.90f, 0f, IsPrimary: true);
            return 1;
        }

        if (blockShotAvailable)
        {
            buffer[0] = new PressCandidate(
                PressAction.BlockShot, blockShotXZ, situation.CarrierId, 1.03f, 1f, IsPrimary: true);
            return 1;
        }

        // A8.4: the trap's named screener takes the trap's point. The trap's whole mechanical contribution is
        // the bounded preference inside the candidate; the duty he still owns can outbid it.
        if (isTrapScreener)
            return OfferTrapScreen(obs, situation, selfXZ, ballXZ, pitch, buffer);

        // Supporting acts: never a second bodies-on decision, always an alternative that has to beat the
        // player's own duty on the same scale.
        int count = 0;
        if (obs.TacticalJob == TacticalJob.Marker &&
            obs.JobTargetPlayerId is int marked &&
            TryFind(obs, marked, out PerceivedEntity runner) &&
            runner.Team != obs.SelfTeam)
        {
            Vector2 runnerXZ = new(runner.EstimatedPosition.X, runner.EstimatedPosition.Z);
            bool isBackLine = obs.SelfRole is TacticalRole.CenterBack or TacticalRole.FullBack;
            float runnerProj = runnerXZ.X * obs.AttackingDirectionX;
            bool skipTrack = isBackLine &&
                             obs.TeamLineBand.IsValid &&
                             runnerProj > -pitch.HalfLength + 18.0f &&
                             runnerProj > obs.TeamLineBand.ProjX + DefensiveLineModel.BackLineMarkerReleaseAheadMeters;

            if (!skipTrack)
            {
                Vector2 runnerVel = new(runner.EstimatedVelocity.X, runner.EstimatedVelocity.Z);
                Vector2 runnerGoalSide = GoalSideXZ(runnerXZ, obs, pitch);
                Vector2 target = ClampToPitch(
                    runnerXZ + runnerVel * 0.12f + runnerGoalSide * TrackStandoffMeters, pitch);

                if (isBackLine && obs.TeamLineBand.IsValid)
                {
                    float maxTrackProj = obs.TeamLineBand.ProjX +
                        (obs.SelfRole == TacticalRole.CenterBack ? 2.5f : 4.0f);
                    if (target.X * obs.AttackingDirectionX > maxTrackProj)
                        target.X = obs.AttackingDirectionX * maxTrackProj;
                }

                float shadow = CoverShadow01(
                    target, situation, obs.VisiblePlayers, obs.SelfTeam, obs.AttackingDirectionX, pitch);
                buffer[count++] = new PressCandidate(
                    PressAction.Track, target, marked,
                    0.97f + 0.15f * shadow - 0.05f * Clamp01(carrierDistance / 40f),
                    shadow, IsPrimary: false);
                if (count >= buffer.Length) return count;
            }
        }

        float selfSlotZ = obs.NominalSlotWorldZ ?? obs.TacticalAnchorPosition.Z;
        bool screenEligibleRole = obs.SelfRole is TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder ||
            (obs.SelfRole is TacticalRole.Winger or TacticalRole.FullBack &&
             carrierDistance <= 16f &&
             !RoleDefensiveContract.IsOppositeFlank(selfSlotZ, situation.CarrierXZ.Y));
        if (obs.TacticalJob == TacticalJob.Shape &&
            screenEligibleRole &&
            carrierDistance <= 24f &&
            TryFindScreen(obs, situation, pitch, out Vector2 screenXZ, out int screenId, out float shadow01) &&
            (obs.SelfRole != TacticalRole.Winger || !RoleDefensiveContract.IsOppositeFlank(selfSlotZ, screenXZ.Y)) &&
            (Vector2.Distance(selfXZ, screenXZ) <= 14.0f || carrierDistance <= 14.0f))
        {
            float travel = Clamp01(Vector2.Distance(selfXZ, screenXZ) / ScreenTravelReferenceMeters);
            buffer[count++] = new PressCandidate(
                PressAction.Screen, screenXZ, screenId,
                ScreenBaseScore + ScreenShadowWeight * shadow01 - ScreenTravelWeight * travel, shadow01,
                IsPrimary: false);
        }

        return count;
    }

    /// <summary>
    /// A8.4: the candidate a trap's named screener is offered. The trap names the screen point as an offset from
    /// the carrier, and this player places it from <b>his own</b> believed carrier position (the ball's, when the
    /// carrier is outside his sight cone) — so the act stays his own decision on his own picture for the short
    /// window the contract lives. The trap's contribution is exactly
    /// <see cref="TrapPolicy.ScreenPreference"/> × the published confidence on the same screen act A6.1 already
    /// offers: a bounded nudge, never a forced move and never a new capability.
    /// </summary>
    private static int OfferTrapScreen(
        in FootballerObservation obs,
        in PressSituation situation,
        Vector2 selfXZ,
        Vector2 ballXZ,
        PitchDimensions pitch,
        Span<PressCandidate> buffer)
    {
        Vector2 carrierXZ = situation.HasCarrier ? situation.CarrierXZ : ballXZ;
        Vector2 screenXZ = ClampToPitch(obs.Trap.ScreenPoint(carrierXZ), pitch);
        float shadow = situation.HasCarrier
            ? CoverShadow01(screenXZ, situation, obs.VisiblePlayers, obs.SelfTeam, obs.AttackingDirectionX, pitch)
            : 0f;
        float travel = Clamp01(Vector2.Distance(selfXZ, screenXZ) / ScreenTravelReferenceMeters);
        float preference = TrapPolicy.ScreenPreference * Clamp01(obs.Trap.Confidence01);

        buffer[0] = new PressCandidate(
            PressAction.Screen, screenXZ, situation.CarrierId,
            ScreenBaseScore + ScreenShadowWeight * shadow - ScreenTravelWeight * travel + preference,
            shadow, IsPrimary: false);
        return 1;
    }

    // ---------------------------------------------------------------------------------------------
    // A6.2: angled pressure.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The point the presser should stand on: scanned around the carrier, scoring how goal-side the
    /// position is, how much of the carrier's useful space it takes away, and — for the second man —
    /// whether it takes the side the presser is not already on.
    ///
    /// This is what makes pressure *angled* rather than a straight run at the ball. A carrier on the
    /// touchline is pressed from the inside, so his only remaining exit is the line, which is already a
    /// defender; a central carrier is pressed from the goal side, because that is the exit that hurts.
    /// </summary>
    public static Vector2 PressTarget(
        in FootballerObservation obs,
        in PressSituation situation,
        PitchDimensions pitch,
        float standoffMeters,
        bool support)
    {
        if (!situation.HasCarrier) return situation.CarrierXZ;

        return PressTarget(
            obs.AttackingDirectionX, situation.CarrierXZ, situation.CarrierVelocityXZ, situation.PresserXZ,
            situation.Evidence.Touchline01, pitch, standoffMeters, support);
    }

    /// <summary>Press point without a situation: the presser's own chase, from the carrier he can see.</summary>
    public static Vector2 PressTarget(
        in FootballerObservation obs,
        Vector2 carrierXZ,
        Vector2 carrierVelocityXZ,
        PitchDimensions pitch,
        float standoffMeters,
        bool support)
    {
        Vector2 presserXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        float touchline = Touchline01(carrierXZ, pitch);
        return PressTarget(
            obs.AttackingDirectionX, carrierXZ, carrierVelocityXZ, presserXZ, touchline, pitch,
            standoffMeters, support);
    }

    /// <summary>
    /// A6.2's angled-pressure point for a whole-picture (or shared-belief) carrier and presser, exposed so a
    /// team-level election can use the one angle scoring instead of inventing a second one (A8.4's trap is the
    /// first caller). The parameters mean exactly what they do on the individual path: the carrier and presser
    /// positions, the touchline scale at the carrier, the team's attacking direction, and the depth to stand.
    /// </summary>
    public static Vector2 AngledPressPoint(
        Vector2 carrierXZ,
        Vector2 carrierVelocityXZ,
        Vector2 presserXZ,
        float touchline01,
        float attackDirX,
        PitchDimensions pitch,
        float standoffMeters,
        bool support) =>
        PressTarget(attackDirX, carrierXZ, carrierVelocityXZ, presserXZ, touchline01, pitch, standoffMeters,
            support);

    private static Vector2 PressTarget(
        float attackDirX,
        Vector2 carrierXZ,
        Vector2 carrierVelocityXZ,
        Vector2 presserXZ,
        float touchline01,
        PitchDimensions pitch,
        float standoffMeters,
        bool support)
    {
        Vector2 ownGoalXZ = new(-attackDirX * pitch.HalfLength, 0f);
        Vector2 goalSide = SimMath.SafeNormalize(
            ownGoalXZ - carrierXZ, new Vector2(-attackDirX, 0f));
        Vector2 toPresser = support
            ? SimMath.SafeNormalize(presserXZ - carrierXZ, Vector2.Zero)
            : Vector2.Zero;

        // The carrier is moving: stand where he is going rather than where he was.
        Vector2 lead = carrierVelocityXZ * 0.10f;

        float bestScore = float.NegativeInfinity;
        Vector2 bestPoint = carrierXZ + goalSide * standoffMeters;

        for (int i = 0; i < ApproachAngles; i++)
        {
            float angle = i * (MathF.PI * 2f / ApproachAngles);
            Vector2 direction = Rotate(goalSide, angle);
            Vector2 point = ClampToPitch(carrierXZ + lead + direction * standoffMeters, pitch);

            Vector2 offset = point - carrierXZ;
            Vector2 actual = offset.LengthSquared() > 1e-6f
                ? offset / offset.Length()
                : direction;

            float goalSideAlignment = Vector2.Dot(actual, goalSide);
            float exits = ExitCost(actual, goalSide, carrierXZ.Y, touchline01);
            float spacing = toPresser.LengthSquared() > 1e-6f
                ? Clamp01(-Vector2.Dot(actual, toPresser))
                : 0f;

            float score = ApproachGoalSideWeight * goalSideAlignment +
                          ApproachExitWeight * (1f - exits) +
                          ApproachSpacingWeight * spacing;
            if (score <= bestScore + 1e-5f) continue;

            bestScore = score;
            bestPoint = point;
        }

        return bestPoint;
    }

    /// <summary>
    /// How much of the carrier's useful space a standing point takes away: 0 when the position blocks
    /// every worthwhile exit, 1 when it blocks none.
    ///
    /// "Useful" is direction-dependent: progress toward the goal we are defending is what hurts, a lateral
    /// exit is half as bad, and an exit toward the nearer touchline is discounted because the line itself
    /// is a defender there (A6.2's touchline-as-evidence).
    /// </summary>
    private static float ExitCost(Vector2 standDirection, Vector2 goalSide, float carrierZ, float touchline01)
    {
        float totalDanger = 0f;
        float blockedDanger = 0f;
        float lineSign = carrierZ >= 0f ? 1f : -1f;

        for (int i = 0; i < ApproachAngles; i++)
        {
            Vector2 exit = Rotate(goalSide, i * (MathF.PI * 2f / ApproachAngles));
            float towardGoal = Clamp01(Vector2.Dot(exit, goalSide));
            float lateral = MathF.Abs(exit.Y);
            float danger = 0.70f * towardGoal + 0.30f * lateral;

            if (exit.Y * lineSign > 0f)
                danger *= 1f - TouchlineExitSafety * Clamp01(touchline01);

            totalDanger += danger;
            blockedDanger += danger * Clamp01(Vector2.Dot(standDirection, exit));
        }

        return totalDanger <= 1e-5f ? 1f : Clamp01(1f - blockedDanger / totalDanger);
    }

    // ---------------------------------------------------------------------------------------------
    // A6.2: cover shadow and the points it chooses.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// How much of the opponent's most dangerous forward option this body blocks: 1 when standing on the
    /// lane to the receiver furthest up the pitch, 0 when it shadows nothing.
    ///
    /// A cover defender's value is not that he is seven metres behind the presser — it is that a pass into
    /// the space the press is trying to win back has to beat him. That is the shadow, and the point is
    /// chosen to maximise it rather than by a fixed depth.
    /// </summary>
    public static float CoverShadow01(
        Vector2 pointXZ,
        in PressSituation situation,
        IReadOnlyList<PerceivedEntity> visible,
        TeamId selfTeam,
        float attackDirX,
        PitchDimensions pitch)
    {
        if (!situation.HasCarrier || visible.Count == 0) return 0f;

        Vector2 goalSide = SimMath.SafeNormalize(
            new Vector2(-attackDirX * pitch.HalfLength, 0f) - situation.CarrierXZ,
            new Vector2(-attackDirX, 0f));

        float best = 0f;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team == selfTeam) continue;
            if (entity.PlayerId == situation.CarrierId) continue;
            if (entity.Role == TacticalRole.Goalkeeper) continue;

            Vector2 receiverXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float forward = Vector2.Dot(receiverXZ - situation.CarrierXZ, goalSide);
            if (forward < ScreenMinForwardMeters) continue;

            float blocked = LaneBlockage(pointXZ, situation.CarrierXZ, receiverXZ);
            if (blocked <= 0f) continue;

            float danger = Clamp01(forward / ScreenDangerMeters);
            float shadow = blocked * danger;
            if (shadow > best) best = shadow;
        }

        return best;
    }

    /// <summary>
    /// Where the allocated cover should stand: behind the presser, on the depth the profile's
    /// compactness asks for, at the lateral offset that shadows the most dangerous lane. Nine bounded
    /// probes, deterministic tie-break (the first candidate wins an exact tie).
    /// </summary>
    public static Vector2 CoverPoint(
        in FootballerObservation obs,
        in PressSituation situation,
        PitchDimensions pitch)
    {
        Vector2 goalSide = GoalSideXZ(situation.CarrierXZ, obs, pitch);
        Vector2 tangent = new(-goalSide.Y, goalSide.X);
        // Anchor cover from whichever of presser or carrier is more goal-side: if the presser was
        // beaten on the wrong (opponent-goal) side of the carrier, cover must still sit goal-side of
        // the ball rather than behind the carrier in the opponent's half.
        Vector2 coverOriginXZ = Vector2.Dot(situation.PresserXZ - situation.CarrierXZ, goalSide) > 0f
            ? situation.PresserXZ
            : situation.CarrierXZ;

        float compactness = Clamp01(obs.TeamProfile.Compactness01);
        float preferredDepth = CoverBaseDepthMeters + CoverDepthSpreadMeters * compactness;
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);

        float bestScore = float.NegativeInfinity;
        Vector2 bestPoint = ClampToPitch(coverOriginXZ + goalSide * preferredDepth, pitch);

        for (int depthStep = 0; depthStep < 3; depthStep++)
        {
            float depth = CoverBaseDepthMeters + depthStep * 2.25f;
            for (int lateralStep = -1; lateralStep <= 1; lateralStep++)
            {
                float lateral = lateralStep * CoverLateralMeters;
                Vector2 point = ClampToPitch(
                    coverOriginXZ + goalSide * depth + tangent * lateral, pitch);

                float shadow = CoverShadow01(
                    point, situation, obs.VisiblePlayers, obs.SelfTeam, obs.AttackingDirectionX, pitch);
                float depthFit = Clamp01(1f - MathF.Abs(depth - preferredDepth) / 6f);
                float central = Clamp01(
                    Vector2.Dot(point - situation.CarrierXZ, goalSide) / 20f);
                float travel = Clamp01(1f - Vector2.Distance(selfXZ, point) / 35f);

                float score = 0.42f * shadow + 0.28f * depthFit + 0.18f * central + 0.12f * travel;
                if (score <= bestScore + 1e-5f) continue;

                bestScore = score;
                bestPoint = point;
            }
        }

        return bestPoint;
    }

    /// <summary>
    /// The point a shape-duty player stands on to screen the opponent's most dangerous forward pass: part
    /// way along the lane from the carrier to the receiver who is furthest up the pitch.
    /// </summary>
    public static bool TryFindScreen(
        in FootballerObservation obs,
        in PressSituation situation,
        PitchDimensions pitch,
        out Vector2 screenXZ,
        out int receiverId,
        out float shadow01)
    {
        screenXZ = default;
        receiverId = 0;
        shadow01 = 0f;
        if (!situation.HasCarrier) return false;

        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        if (Vector2.DistanceSquared(selfXZ, situation.CarrierXZ) > 26f * 26f)
            return false;

        Vector2 goalSide = GoalSideXZ(situation.CarrierXZ, obs, pitch);
        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;

        // AI77 (P1-3): pre-filter eligible screening teammates once before scanning receivers to avoid O(V^2).
        Span<Vector2> matePositions = stackalloc Vector2[8];
        Span<int> mateIds = stackalloc int[8];
        int mateCount = 0;
        float mateRangeSq = (ScreenDangerMeters + 4f) * (ScreenDangerMeters + 4f);
        for (int m = 0; m < visible.Count; m++)
        {
            PerceivedEntity mate = visible[m];
            if (mate.Team != obs.SelfTeam ||
                mate.PlayerId == obs.SelfId ||
                mate.PlayerId == situation.PresserId ||
                mate.Role is not (TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder or TacticalRole.Winger))
                continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float distSq = Vector2.DistanceSquared(mateXZ, situation.CarrierXZ);
            if (distSq <= 2.5f * 2.5f || distSq > mateRangeSq) continue;

            matePositions[mateCount] = mateXZ;
            mateIds[mateCount] = mate.PlayerId;
            mateCount++;
            if (mateCount >= matePositions.Length) break;
        }

        float bestScore = 0f;
        float bestDanger = 0f;
        Vector2 bestReceiver = default;

        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team == obs.SelfTeam) continue;
            if (entity.PlayerId == situation.CarrierId) continue;
            if (entity.Role == TacticalRole.Goalkeeper) continue;

            Vector2 receiverXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float forward = Vector2.Dot(receiverXZ - situation.CarrierXZ, goalSide);
            if (forward < ScreenMinForwardMeters) continue;

            float centrality = 1f - 0.35f * Clamp01(MathF.Abs(receiverXZ.Y) / pitch.HalfWidth);
            float danger = Clamp01(forward / ScreenDangerMeters) * centrality;
            if (danger <= bestScore + 1e-5f) continue;

            Vector2 candidateScreenXZ = ClampToPitch(
                situation.CarrierXZ + (receiverXZ - situation.CarrierXZ) * ScreenFraction, pitch);
            float distToScreenPoint = Vector2.Distance(selfXZ, candidateScreenXZ);
            float score = danger * (1f - 0.45f * Clamp01(distToScreenPoint / 22f));
            if (score <= bestScore + 1e-5f) continue;

            bool alreadyScreened = false;
            if (mateCount > 0)
            {
                Vector2 laneMidpoint = (situation.CarrierXZ + receiverXZ) * 0.5f;
                float selfDistToMidSq = Vector2.DistanceSquared(selfXZ, laneMidpoint);
                for (int m = 0; m < mateCount; m++)
                {
                    Vector2 mateXZ = matePositions[m];
                    if (LaneBlockage(mateXZ, situation.CarrierXZ, receiverXZ) < 0.55f) continue;

                    float mateDistToMidSq = Vector2.DistanceSquared(mateXZ, laneMidpoint);
                    if (mateDistToMidSq < selfDistToMidSq - 0.5f ||
                        (MathF.Abs(mateDistToMidSq - selfDistToMidSq) <= 0.5f && mateIds[m] < obs.SelfId))
                    {
                        alreadyScreened = true;
                        break;
                    }
                }
            }
            if (alreadyScreened) continue;

            bestScore = score;
            bestDanger = danger;
            bestReceiver = receiverXZ;
            receiverId = entity.PlayerId;
        }

        if (receiverId == 0) return false;

        Vector2 lane = bestReceiver - situation.CarrierXZ;
        screenXZ = ClampToPitch(situation.CarrierXZ + lane * ScreenFraction, pitch);
        shadow01 = LaneBlockage(screenXZ, situation.CarrierXZ, bestReceiver) * bestDanger;
        return true;
    }

    /// <summary>How much of the straight line <paramref name="fromXZ"/>→<paramref name="toXZ"/> a body blocks.</summary>
    private static float LaneBlockage(Vector2 pointXZ, Vector2 fromXZ, Vector2 toXZ)
    {
        Vector2 segment = toXZ - fromXZ;
        float length = segment.Length();
        if (length < 1f) return 0f;

        Vector2 direction = segment / length;
        float projection = Vector2.Dot(pointXZ - fromXZ, direction);
        if (projection <= 0.5f || projection >= length) return 0f;

        float perpendicularSq = Vector2.DistanceSquared(pointXZ, fromXZ + direction * projection);
        if (perpendicularSq >= CoverCorridorMeters * CoverCorridorMeters) return 0f;
        return Clamp01(1f - MathF.Sqrt(perpendicularSq) / CoverCorridorMeters);
    }

    // ---------------------------------------------------------------------------------------------
    // Evidence, urgency and the role resolution.
    // ---------------------------------------------------------------------------------------------

    /// <summary>The composite strength of the A6.2 evidence, in 0–1.</summary>
    public static float EvidenceStrength(in PressEvidence evidence) => Clamp01(
        BackPassWeight * Clamp01(evidence.BackPass01) +
        PoorTouchWeight * Clamp01(evidence.PoorTouch01) +
        RearFacingWeight * Clamp01(evidence.RearFacing01) +
        SlowPassWeight * Clamp01(evidence.SlowPass01) +
        TouchlineWeight * Clamp01(evidence.Touchline01));

    /// <summary>
    /// The depth the presser stands at. Three inputs, in this order:
    /// <list type="number">
    /// <item>A6.4's team answer — a decided counter-press closes to contact range because the numbers were
    ///   already compared; a decided retreat shepherds at <see cref="RetreatStandoffMeters"/>; a decided
    ///   delay/recover holds the jockeying depth whatever the cover is.</item>
    /// <item>with no team answer (a standalone controller, or a settled block) the old rule stands: close
    ///   down when somebody covers behind, jockey when the press can be bypassed.</item>
    /// </list>
    /// This is the whole "an unsupported press can lose to delay" rule, expressed as a distance rather than
    /// as a different action, because the act — closing the carrier down — is the same either way.
    /// </summary>
    public static float PressStandoffFor(in PressSituation situation)
    {
        float standoff = situation.Turnover switch
        {
            TurnoverResponse.CounterPress => PressStandoffMeters,
            TurnoverResponse.Retreat => RetreatStandoffMeters,
            TurnoverResponse.DelayRecover => situation.HasCoverBehind && situation.Danger01 >= 0.40f
                ? SupportStandoffMeters
                : DelayStandoffMeters,
            _ => !situation.HasCoverBehind && situation.BypassRisk01 > JockeyBypassRisk
                ? DelayStandoffMeters
                : PressStandoffMeters
        };

        bool ownBoxDanger = situation.Danger01 >= 0.80f;
        bool insideOwnBox = situation.Danger01 >= 0.83f;
        if (situation.Turnover == TurnoverResponse.Retreat)
        {
            if (insideOwnBox)
                standoff = MathF.Min(standoff, 1.85f);
            if (situation.Evidence.Touchline01 >= 0.55f)
                standoff = MathF.Min(standoff, situation.HasCoverBehind ? 1.05f : 1.35f);
        }
        else
        {
            if (ownBoxDanger && situation.HasCoverBehind)
                standoff = MathF.Min(standoff, PressStandoffMeters);
            if (insideOwnBox)
                standoff = MathF.Min(standoff, 0.95f);

            if (situation.Evidence.Touchline01 >= 0.55f)
                standoff = MathF.Min(standoff, situation.HasCoverBehind ? 1.05f : 1.35f);
            else if (situation.Evidence.Touchline01 >= 0.40f)
                standoff = MathF.Min(standoff, 1.55f);
        }

        return standoff;
    }

    /// <summary>The direction from a point toward this player's own goal.</summary>
    public static Vector2 GoalSideXZ(Vector2 fromXZ, in FootballerObservation obs, PitchDimensions pitch) =>
        SimMath.SafeNormalize(
            new Vector2(-obs.AttackingDirectionX * pitch.HalfLength, 0f) - fromXZ,
            new Vector2(-obs.AttackingDirectionX, 0f));

    /// <summary>
    /// H1.1: true when a goal-side defender should jockey/contain a fast-advancing carrier with matched
    /// speed and cushion instead of sprinting head-on past him into a 0.85 m tackle point.
    /// </summary>
    public static bool ShouldContainCarrier(
        in FootballerObservation obs,
        in PressSituation situation,
        Vector2 selfXZ,
        PitchDimensions pitch)
    {
        if (!situation.HasCarrier || situation.Turnover == TurnoverResponse.CounterPress)
            return false;

        Vector2 ownGoalXZ = new(-obs.AttackingDirectionX * pitch.HalfLength, 0f);
        Vector2 goalSide = GoalSideXZ(situation.CarrierXZ, obs, pitch);
        if (Vector2.Dot(selfXZ - situation.CarrierXZ, goalSide) <= 0.25f)
            return false;

        float carrierSpeed = situation.CarrierVelocityXZ.Length();
        float advancingSpeed = Vector2.Dot(situation.CarrierVelocityXZ, goalSide);
        bool flankSprint = MathF.Abs(situation.CarrierXZ.Y) >= 12.0f &&
                           carrierSpeed >= 5.2f &&
                           advancingSpeed >= 2.8f;
        bool isolatedPace = !situation.HasCoverBehind &&
                            carrierSpeed >= 4.6f &&
                            advancingSpeed >= 2.6f;
        if (!flankSprint && !isolatedPace)
            return false;

        if (Vector2.Distance(situation.CarrierXZ, ownGoalXZ) <= 22.0f)
            return false;

        if (situation.Evidence.Touchline01 >= 0.55f && situation.HasCoverBehind)
            return false;

        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float closeRangeExit = situation.HasCoverBehind
            ? MathF.Max(obs.SelfAttributes.ReachRadius * 2.25f, 1.75f)
            : obs.SelfAttributes.ReachRadius * 1.90f;
        float distToCarrier = Vector2.Distance(selfXZ, situation.CarrierXZ);
        if (Vector2.Distance(selfXZ, ballXZ) <= closeRangeExit || distToCarrier <= closeRangeExit)
            return false;

        return distToCarrier <= 8.5f;
    }

    /// <summary>
    /// H1.1: computes the inside-shaded containment point and PD velocity-matched steering vector so a
    /// defending player keeps cushion in front of a sprinting carrier without overshooting past him.
    /// </summary>
    public static void ComputeContainment(
        in FootballerObservation obs,
        in PressSituation situation,
        Vector2 selfXZ,
        PitchDimensions pitch,
        out Vector2 containPointXZ,
        out Vector2 moveDirXZ,
        out bool sprint)
    {
        float containStandoff = situation.HasCoverBehind ? 1.95f : 2.55f;
        Vector2 goalSide = GoalSideXZ(situation.CarrierXZ, obs, pitch);
        // Dampen lateral velocity mirroring modestly so a body feint's sideways sell does not pull
        // the defender wildly off line, while keeping genuine 1v1 winger feints playable.
        Vector2 lateralAxis = new(-goalSide.Y, goalSide.X);
        float goalWardSpeed = Vector2.Dot(situation.CarrierVelocityXZ, goalSide);
        float lateralSpeed = Vector2.Dot(situation.CarrierVelocityXZ, lateralAxis);
        Vector2 dampedCarrierVel = goalSide * goalWardSpeed + lateralAxis * (lateralSpeed * 0.78f);

        Vector2 lead = dampedCarrierVel * 0.35f;
        Vector2 insideBias = MathF.Abs(situation.CarrierXZ.Y) >= 10.0f
            ? new Vector2(0f, -MathF.Sign(situation.CarrierXZ.Y) * 0.55f)
            : Vector2.Zero;
        containPointXZ = ClampToPitch(
            situation.CarrierXZ + lead + goalSide * containStandoff + insideBias, pitch);

        Vector2 positionError = containPointXZ - selfXZ;
        Vector2 desiredVel = dampedCarrierVel + positionError * 2.4f;
        float desiredSpeed = desiredVel.Length();
        ReachKinematics kinematics = ReachKinematics.FromObservation(obs);
        float jogCap = TimeToReachModel.SpeedCap(kinematics, sprint: false);
        float sprintCap = TimeToReachModel.SpeedCap(kinematics, sprint: true);
        sprint = desiredSpeed > jogCap * 1.05f;
        float speedCap = sprint ? sprintCap : jogCap;
        moveDirXZ = desiredSpeed > 0.25f
            ? (desiredVel / desiredSpeed) * Math.Clamp(desiredSpeed / MathF.Max(0.5f, speedCap), 0.25f, 1.0f)
            : Vector2.Zero;
    }

    /// <summary>The human-readable label of an act, as the trace and the inspector show it.</summary>
    public static string ActionNameOf(PressAction action, bool tackle) => action switch
    {
        PressAction.Press => tackle ? "ExecuteTackle" : "CloseDownCarrier",
        PressAction.SupportPress => tackle ? "ChallengeCarrierTackle" : "ChallengeCarrier",
        PressAction.Delay => "DelayCarrier",
        PressAction.Cover => "CoverTheLane",
        PressAction.Screen => "ScreenThePass",
        PressAction.Track => "TrackTheRunner",
        PressAction.Intercept => "InterceptPass",
        PressAction.BlockShot => "BlockShot",
        PressAction.Drop => "DropAndHold",
        _ => "HoldTheGround"
    };

    /// <summary>
    /// Phase 3 (D6): checks whether a non-responder defender within 14 m of an opponent pass ray can
    /// reach a decelerating-ray point at least 0.05 s before the ball arrives, and guarantees at most
    /// one non-responder interceptor per pass.
    /// </summary>
    private static bool TryFindIntercept(
        in FootballerObservation obs,
        in PressSituation situation,
        Vector2 selfXZ,
        Vector2 ballXZ,
        PitchDimensions pitch,
        out Vector2 interceptXZ)
    {
        interceptXZ = default;
        Vector2 ballVelXZ = new(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z);
        float ballSpeed = ballVelXZ.Length();
        if (!SimMath.IsFinite(ballVelXZ) || ballSpeed < 1.5f) return false;

        Vector2 ballDir = ballVelXZ / ballSpeed;
        float stopDist = MathF.Min(
            ballSpeed * ballSpeed / (2f * 4.6f),
            TimeToReachModel.TruncateStopDistToPitch(ballXZ, ballDir, ballSpeed * 3.5f, pitch));
        float selfProj = Vector2.Dot(selfXZ - ballXZ, ballDir);
        float clampedProj = Math.Clamp(selfProj, 0f, MathF.Max(0f, stopDist));
        float selfRayDist = Vector2.Distance(selfXZ, ballXZ + ballDir * clampedProj);
        float maxRayDist = obs.SelfRole switch
        {
            TacticalRole.CenterBack => 5.5f,
            TacticalRole.FullBack => 7.0f,
            _ => InterceptRayMaxDistanceMeters
        };
        if (selfRayDist > maxRayDist) return false;

        if (!TimeToReachModel.TrySolveDeceleratingIntercept(
                ReachKinematics.FromObservation(obs),
                ballXZ,
                ballVelXZ,
                out Vector2 meetingXZ,
                out float mySeconds,
                minArrivalLeadSeconds: 0.05f,
                stepSeconds: 0.15f,
                steps: 20,
                useFullReachModel: true))
        {
            return false;
        }

        if (MathF.Abs(meetingXZ.X) > pitch.HalfLength + 0.5f ||
            MathF.Abs(meetingXZ.Y) > pitch.HalfWidth + 0.5f)
        {
            return false;
        }

        float distAlong = Vector2.Dot(meetingXZ - ballXZ, ballDir);
        if (distAlong > stopDist + 1.0f) return false;
        if (selfProj > 0f && selfRayDist <= 2.5f && distAlong > selfProj + 2.5f) return false;

        interceptXZ = ClampToPitch(meetingXZ, pitch);

        float myDistToIntercept = Vector2.Distance(selfXZ, interceptXZ);
        if (obs.SelfRole is TacticalRole.CenterBack or TacticalRole.FullBack)
        {
            float interceptProj = interceptXZ.X * obs.AttackingDirectionX;
            bool inOwnBox = interceptProj <= -pitch.HalfLength + 18.0f;
            float maxTravelDist = obs.SelfRole == TacticalRole.CenterBack ? 6.0f : 8.0f;
            if (!inOwnBox && myDistToIntercept > maxTravelDist)
                return false;

            if (obs.TeamLineBand.IsValid)
            {
                float zoneAhead = obs.SelfRole == TacticalRole.CenterBack
                    ? DefensiveLineModel.CbZoneAheadOfBandMeters
                    : DefensiveLineModel.FbZoneAheadOfBandMeters;
                if (interceptProj > obs.TeamLineBand.ProjX + zoneAhead)
                    return false;
            }
        }
        float responderDist = situation.PresserId > 0 && situation.PresserId != obs.SelfId
            ? Vector2.Distance(situation.PresserXZ, interceptXZ)
            : float.MaxValue;
        bool closerThanResponder = myDistToIntercept < responderDist - 0.25f;

        float ownThirdCeiling = -pitch.HalfLength / 3f;
        bool headingIntoOwnThird = interceptXZ.X * obs.AttackingDirectionX <= ownThirdCeiling ||
            (ballXZ.X * obs.AttackingDirectionX <= ownThirdCeiling && ballVelXZ.X * obs.AttackingDirectionX < 0f);
        if (!closerThanResponder && !headingIntoOwnThird) return false;

        // Deterministic 1-interceptor cap per pass using only teammate kinematics and perceived pass ray.
        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) continue;
            if (mate.PlayerId == obs.SelfId || mate.PlayerId == situation.PresserId) continue;

            float mateMaxRayDist = mate.Role switch
            {
                TacticalRole.CenterBack => 5.5f,
                TacticalRole.FullBack => 7.0f,
                _ => InterceptRayMaxDistanceMeters
            };
            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float mateProj = Math.Clamp(Vector2.Dot(mateXZ - ballXZ, ballDir), 0f, MathF.Max(0f, stopDist));
            if (Vector2.Distance(mateXZ, ballXZ + ballDir * mateProj) > mateMaxRayDist) continue;

            float mateDist = Vector2.Distance(mateXZ, interceptXZ);
            if (mateDist > myDistToIntercept + 1.5f) continue;

            ReachEstimate mateReach = TimeToReachModel.ToPoint(
                ReachKinematics.FromEntity(mate), interceptXZ, horizonSeconds: mySeconds + 0.15f, sprint: true);
            if (!mateReach.Reachable) continue;

            if (mateReach.Seconds < mySeconds - 0.05f ||
                (MathF.Abs(mateReach.Seconds - mySeconds) <= 0.05f && mate.PlayerId < obs.SelfId))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Phase 3 (D11): when an opponent carrier enters shooting range, the single nearest goal-side
    /// non-presser defender within 7 m of the carrier-to-goal-center segment steps onto the shooting ray.
    /// </summary>
    private static bool TryFindShotBlock(
        in FootballerObservation obs,
        in PressSituation situation,
        Vector2 selfXZ,
        PitchDimensions pitch,
        out Vector2 blockPointXZ)
    {
        blockPointXZ = default;
        if (!situation.HasCarrier || obs.SelfRole == TacticalRole.Goalkeeper) return false;

        Vector2 ownGoalXZ = new(-obs.AttackingDirectionX * pitch.HalfLength, 0f);
        Vector2 seg = ownGoalXZ - situation.CarrierXZ;
        float segLen = seg.Length();
        if (segLen < 2.5f || segLen > ShotBlockActivationRangeMeters) return false;

        Vector2 segDir = seg / segLen;

        // If the primary presser already sits goal-side close to the shooting ray and carrier, the lane is contested.
        if (situation.PresserId > 0)
        {
            float presserT = Vector2.Dot(situation.PresserXZ - situation.CarrierXZ, segDir);
            if (presserT > 0.3f && presserT < segLen - 0.5f &&
                Vector2.Distance(situation.PresserXZ, situation.CarrierXZ + segDir * presserT) <= 2.2f &&
                Vector2.Distance(situation.PresserXZ, situation.CarrierXZ) <= 3.5f)
            {
                return false;
            }
        }

        float selfT = Vector2.Dot(selfXZ - situation.CarrierXZ, segDir);
        if (selfT < 0.5f || selfT > segLen - 0.5f) return false;

        float selfPerp = Vector2.Distance(selfXZ, situation.CarrierXZ + segDir * selfT);
        if (selfPerp > ShotBlockRayMaxDistanceMeters) return false;

        // Deterministic single-blocker selection among non-presser outfield teammates.
        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) continue;
            if (mate.PlayerId == obs.SelfId || mate.PlayerId == situation.PresserId) continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float mateT = Vector2.Dot(mateXZ - situation.CarrierXZ, segDir);
            if (mateT < 0.5f || mateT > segLen - 0.5f) continue;

            float matePerp = Vector2.Distance(mateXZ, situation.CarrierXZ + segDir * mateT);
            if (matePerp > ShotBlockRayMaxDistanceMeters) continue;

            if (matePerp < selfPerp - 0.15f ||
                (MathF.Abs(matePerp - selfPerp) <= 0.15f &&
                 (mateT < selfT - 0.25f || (MathF.Abs(mateT - selfT) <= 0.25f && mate.PlayerId < obs.SelfId))))
            {
                return false;
            }
        }

        float blockDepth = Math.Clamp(selfT, 2.2f, MathF.Min(3.5f, segLen - 1.0f));
        blockPointXZ = ClampToPitch(situation.CarrierXZ + segDir * blockDepth, pitch);
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // Internals.
    // ---------------------------------------------------------------------------------------------

    private static int ResolvePresser(in FootballerObservation obs, Vector2 ballXZ, Vector2 selfXZ)
    {
        if (obs.IsDesignatedBallResponder == true) return obs.SelfId;
        if (obs.BallResponderPlayerId is int responderId && responderId > 0) return responderId;

        // No match-level election behind this controller (standalone probes, fixtures): the nearest
        // outfield team-mate to the ball is the local estimate the controller itself uses.
        int bestId = obs.SelfId;
        float best = Vector2.Distance(selfXZ, ballXZ);

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team != obs.SelfTeam) continue;
            if (entity.Role == TacticalRole.Goalkeeper) continue;

            Vector2 mateXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float distance = Vector2.Distance(mateXZ, ballXZ);
            if (distance < best - 0.05f ||
                (MathF.Abs(distance - best) <= 0.05f && entity.PlayerId < bestId))
            {
                best = distance;
                bestId = entity.PlayerId;
            }
        }

        return bestId;
    }

    /// <summary>
    /// Elects the one second man for a team from the team's shared inputs: its own players' exact positions
    /// and the <see cref="TeamBelief"/> position of the carrier. Every player's observation is then given
    /// the same answer, so two defenders cannot independently conclude that each is the nearest candidate
    /// (which is what happens when each uses his own noisy copy of the same picture).
    ///
    /// Returns 0 when there is no carrier to press, no eligible central defender/holding midfielder, or the
    /// nearest one is outside <see cref="SupportEngageMeters"/>. The caller publishes the value in
    /// <see cref="FootballerObservation.SupportPresserPlayerId"/>.
    /// </summary>
    private static readonly PitchDimensions DefaultPitch = new();

    public static int ElectSupportPresser(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        TeamBelief opponents,
        int? presserId,
        int? carrierId,
        int? humanPlayerId,
        PitchDimensions? pitch = null,
        DefensiveLineBand lineBand = default,
        float attackDirX = 0f,
        TeamFormation? formation = null)
    {
        if (presserId is not int presser || carrierId is not int carrier) return 0;
        PitchDimensions activePitch = pitch ?? DefaultPitch;

        // The shared picture, not an individual's noisy estimate: the election has to be one answer for
        // the whole team or it is not an election.
        bool found = false;
        Vector2 carrierXZ = default;
        IReadOnlyList<TeamBelief.Opponent> believed = opponents.Opponents;
        for (int i = 0; i < believed.Count; i++)
        {
            if (believed[i].PlayerId != carrier) continue;
            carrierXZ = believed[i].PositionXZ;
            found = true;
            break;
        }

        if (!found) return 0;

        bool enforceZoneLeash = attackDirX != 0f;
        float carrierProj = enforceZoneLeash ? carrierXZ.X * attackDirX : 0f;
        bool hasNonCbSupport = false;
        if (enforceZoneLeash)
        {
            for (int i = 0; i < players.Count; i++)
            {
                FootballerState candidate = players[i];
                if (candidate.Team != team || !candidate.IsActiveOnPitch) continue;
                if (candidate.Id == presser || candidate.Id == humanPlayerId) continue;
                if (candidate.Role == TacticalRole.CenterBack) continue;
                if (!IsSupportEligible(candidate.Role, carrierXZ, activePitch, attackDirX)) continue;
                if (candidate.Role == TacticalRole.FullBack)
                {
                    float fbSlotZ = formation is not null && formation.TryGetWorldAnchor(candidate.Id, attackDirX, out Vector3 worldSlot)
                        ? worldSlot.Z
                        : (candidate.TacticalAnchor == Vector3.Zero
                            ? candidate.Position.Z
                            : candidate.TacticalAnchor.Z);
                    if (!IsFullBackSupportInZone(carrierXZ, fbSlotZ, lineBand, carrierProj))
                        continue;
                }
                else if (candidate.Role == TacticalRole.Winger)
                {
                    float wingerSlotZ = formation is not null && formation.TryGetWorldAnchor(candidate.Id, attackDirX, out Vector3 worldSlot)
                        ? worldSlot.Z
                        : (candidate.TacticalAnchor == Vector3.Zero
                            ? candidate.Position.Z
                            : candidate.TacticalAnchor.Z);
                    if (RoleDefensiveContract.IsOppositeFlank(wingerSlotZ, carrierXZ.Y))
                        continue;
                }

                Vector2 pXZ = new(candidate.Position.X, candidate.Position.Z);
                if (Vector2.Distance(pXZ, carrierXZ) <= SupportEngageMeters)
                {
                    hasNonCbSupport = true;
                    break;
                }
            }
        }

        int bestId = 0;
        float bestDistance = float.MaxValue;

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState player = players[i];
            if (player.Team != team || !player.IsActiveOnPitch) continue;
            if (player.Id == presser || player.Id == humanPlayerId) continue;
            if (!IsSupportEligible(player.Role, carrierXZ, activePitch, attackDirX)) continue;

            if (enforceZoneLeash)
            {
                float slotZ = formation is not null && formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 worldSlot)
                    ? worldSlot.Z
                    : (player.TacticalAnchor == Vector3.Zero ? player.Position.Z : player.TacticalAnchor.Z);
                if (player.Role == TacticalRole.CenterBack)
                {
                    if (!DefensiveLineModel.IsInsideBackLineZone(
                            TacticalRole.CenterBack, carrierXZ, slotZ, lineBand, attackDirX, activePitch.HalfLength))
                        continue;

                    if (carrierProj > -18.0f && hasNonCbSupport)
                        continue;

                    int totalBackLine = 0;
                    int otherBackLineHolding = 0;
                    float lineLimit = lineBand.IsValid
                        ? lineBand.ProjX + DefensiveLineModel.FbZoneAheadOfBandMeters
                        : -14.0f;
                    for (int j = 0; j < players.Count; j++)
                    {
                        FootballerState mate = players[j];
                        if (mate.Team != team || !mate.IsActiveOnPitch) continue;
                        if (mate.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack)) continue;
                        totalBackLine++;
                        if (mate.Id == presser || mate.Id == player.Id) continue;
                        if (mate.Position.X * attackDirX <= lineLimit)
                            otherBackLineHolding++;
                    }
                    int requiredHolding = totalBackLine >= 3 ? 2 : 1;
                    if (totalBackLine >= 2 && otherBackLineHolding < requiredHolding)
                        continue;
                }
                else if (player.Role == TacticalRole.FullBack)
                {
                    if (!IsFullBackSupportInZone(carrierXZ, slotZ, lineBand, carrierProj))
                        continue;
                }
                else if (player.Role == TacticalRole.Winger)
                {
                    if (RoleDefensiveContract.IsOppositeFlank(slotZ, carrierXZ.Y))
                        continue;
                }
            }

            Vector2 playerXZ = new(player.Position.X, player.Position.Z);
            float distance = Vector2.Distance(playerXZ, carrierXZ);
            if (distance < bestDistance - 0.05f ||
                (MathF.Abs(distance - bestDistance) <= 0.05f &&
                 (bestId == 0 || player.Id < bestId)))
            {
                bestDistance = distance;
                bestId = player.Id;
            }
        }

        return bestDistance <= SupportEngageMeters ? bestId : 0;
    }

    private static int ResolveSupport(
        in FootballerObservation obs,
        Vector2 carrierXZ,
        int presserId,
        PitchDimensions pitch)
    {
        int bestId = 0;
        float bestDistance = float.MaxValue;
        bool enforceZoneLeash = obs.TeamLineBand.IsValid && obs.AttackingDirectionX != 0f;
        float carrierProj = carrierXZ.X * obs.AttackingDirectionX;

        bool hasNonCbSupport = false;
        if (enforceZoneLeash)
        {
            if (obs.SelfId != presserId &&
                obs.SelfRole != TacticalRole.CenterBack &&
                IsSupportEligible(obs.SelfRole, carrierXZ, pitch, obs.AttackingDirectionX) &&
                (obs.SelfRole != TacticalRole.FullBack ||
                 IsFullBackSupportInZone(carrierXZ,
                     obs.TacticalAnchorPosition == Vector3.Zero ? obs.SelfPosition.Z : obs.TacticalAnchorPosition.Z,
                     obs.TeamLineBand, carrierProj)) &&
                Vector2.Distance(new Vector2(obs.SelfPosition.X, obs.SelfPosition.Z), carrierXZ) <= SupportEngageMeters)
            {
                hasNonCbSupport = true;
            }
            else
            {
                IReadOnlyList<PerceivedEntity> mates = obs.VisiblePlayers;
                for (int i = 0; i < mates.Count; i++)
                {
                    PerceivedEntity entity = mates[i];
                    if (entity.Team != obs.SelfTeam || entity.PlayerId == presserId) continue;
                    if (entity.Role == TacticalRole.CenterBack) continue;
                    if (!IsSupportEligible(entity.Role, carrierXZ, pitch, obs.AttackingDirectionX)) continue;
                    if (entity.Role == TacticalRole.FullBack &&
                        !IsFullBackSupportInZone(carrierXZ, entity.EstimatedPosition.Z, obs.TeamLineBand, carrierProj))
                    {
                        continue;
                    }

                    Vector2 mateXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
                    if (Vector2.Distance(mateXZ, carrierXZ) <= SupportEngageMeters)
                    {
                        hasNonCbSupport = true;
                        break;
                    }
                }
            }
        }

        if (obs.SelfId != presserId && IsSupportEligible(obs.SelfRole, carrierXZ, pitch, obs.AttackingDirectionX))
        {
            bool allowed = true;
            if (enforceZoneLeash)
            {
                float selfSlotZ = obs.TacticalAnchorPosition == Vector3.Zero
                    ? obs.SelfPosition.Z
                    : obs.TacticalAnchorPosition.Z;
                if (obs.SelfRole == TacticalRole.CenterBack)
                {
                    allowed = DefensiveLineModel.IsInsideBackLineZone(
                                  TacticalRole.CenterBack, carrierXZ, selfSlotZ,
                                  obs.TeamLineBand, obs.AttackingDirectionX, pitch.HalfLength) &&
                              !(carrierProj > -18.0f && hasNonCbSupport) &&
                              HasRequiredBackLineHoldingFromObs(obs, presserId, obs.SelfId);
                }
                else if (obs.SelfRole == TacticalRole.FullBack)
                {
                    allowed = IsFullBackSupportInZone(carrierXZ, selfSlotZ, obs.TeamLineBand, carrierProj);
                }
            }

            if (allowed)
            {
                bestId = obs.SelfId;
                bestDistance = Vector2.Distance(
                    new Vector2(obs.SelfPosition.X, obs.SelfPosition.Z), carrierXZ);
            }
        }

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team != obs.SelfTeam) continue;
            if (entity.PlayerId == presserId) continue;
            if (!IsSupportEligible(entity.Role, carrierXZ, pitch, obs.AttackingDirectionX)) continue;

            if (enforceZoneLeash)
            {
                if (entity.Role == TacticalRole.CenterBack)
                {
                    if (!DefensiveLineModel.IsInsideBackLineZone(
                            TacticalRole.CenterBack, carrierXZ, entity.EstimatedPosition.Z,
                            obs.TeamLineBand, obs.AttackingDirectionX, pitch.HalfLength))
                        continue;
                    if (carrierProj > -18.0f && hasNonCbSupport)
                        continue;
                    if (!HasRequiredBackLineHoldingFromObs(obs, presserId, entity.PlayerId))
                        continue;
                }
                else if (entity.Role == TacticalRole.FullBack)
                {
                    if (!IsFullBackSupportInZone(carrierXZ, entity.EstimatedPosition.Z, obs.TeamLineBand, carrierProj))
                        continue;
                }
            }

            Vector2 mateXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float distance = Vector2.Distance(mateXZ, carrierXZ);
            if (distance < bestDistance - 0.05f ||
                (MathF.Abs(distance - bestDistance) <= 0.05f && entity.PlayerId < bestId))
            {
                bestDistance = distance;
                bestId = entity.PlayerId;
            }
        }

        return bestId;
    }

    private static bool IsFullBackSupportInZone(
        Vector2 carrierXZ,
        float slotZ,
        in DefensiveLineBand lineBand,
        float carrierProj)
    {
        bool sameFlank = (slotZ != 0f && MathF.Sign(carrierXZ.Y) == MathF.Sign(slotZ)) ||
                         MathF.Abs(carrierXZ.Y - slotZ) <= DefensiveLineModel.FbZoneMaxLateralFromSlotMeters;
        bool depthOk = !lineBand.IsValid || carrierProj <= lineBand.ProjX + DefensiveLineModel.FbZoneAheadOfBandMeters;
        return sameFlank && depthOk;
    }

    private static bool HasRequiredBackLineHoldingFromObs(in FootballerObservation obs, int presserId, int excludeId)
    {
        float lineLimit = obs.TeamLineBand.IsValid
            ? obs.TeamLineBand.ProjX + DefensiveLineModel.FbZoneAheadOfBandMeters
            : -14.0f;
        int totalBackLine = 0;
        int count = 0;

        if (obs.SelfRole is TacticalRole.CenterBack or TacticalRole.FullBack)
        {
            totalBackLine++;
            if (obs.SelfId != presserId &&
                obs.SelfId != excludeId &&
                obs.SelfPosition.X * obs.AttackingDirectionX <= lineLimit)
            {
                count++;
            }
        }

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team != obs.SelfTeam) continue;
            if (entity.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack)) continue;
            totalBackLine++;
            if (entity.PlayerId == presserId || entity.PlayerId == excludeId) continue;
            if (entity.EstimatedPosition.X * obs.AttackingDirectionX <= lineLimit)
                count++;
        }

        if (totalBackLine < 2) return true;
        int requiredHolding = totalBackLine >= 3 ? 2 : 1;
        return count >= requiredHolding;
    }

    /// <summary>
    /// Phase 3 (D5) + AI76: roles allowed to step in as the second defender — central defenders (zonal/line
    /// gated in <see cref="ElectSupportPresser"/>), holding midfielders, central midfielders (outside touchline
    /// trap lanes where the line acts as second defender and CMs screen the exit), full-backs on their own
    /// wide channel (<c>|Z| >= 12 m</c>), and wingers in the wide channel when defending in the own half.
    /// </summary>
    private static bool IsSupportEligible(TacticalRole role, Vector2 carrierXZ, PitchDimensions pitch, float attackDirX = 0f) =>
        role is TacticalRole.CenterBack or TacticalRole.DefensiveMidfielder ||
        (role == TacticalRole.CentralMidfielder && Touchline01(carrierXZ, pitch) < 0.50f) ||
        (role == TacticalRole.FullBack && MathF.Abs(carrierXZ.Y) >= 12f) ||
        (role == TacticalRole.Winger && MathF.Abs(carrierXZ.Y) >= 12f && (attackDirX == 0f || carrierXZ.X * attackDirX <= 0f));

    /// <summary>
    /// AI77: true when the locked human player is on the defending team against a controlled
    /// opponent carrier and is actively pressing within 3.5 m (either within 2.2 m or moving
    /// toward the carrier). Pure read-only helper so AI cover and support press anchor around
    /// the human's actual press without letting an idle human turn AI off the ball.
    /// </summary>
    public static bool IsHumanActivelyPressing(
        IReadOnlyList<FootballerState> players,
        TeamId defendingTeam,
        int? humanPlayerId,
        BallPossessionSnapshot possession,
        Vector2 carrierXZ)
    {
        if (humanPlayerId is not int hId) return false;
        if (possession.State != BallControlState.Controlled || possession.PossessionTeam == defendingTeam)
            return false;

        FootballerState? human = null;
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i].Id == hId)
            {
                human = players[i];
                break;
            }
        }

        if (human is null || !human.IsActiveOnPitch || human.Team != defendingTeam)
            return false;

        Vector2 humanXZ = new(human.Position.X, human.Position.Z);
        Vector2 toCarrier = carrierXZ - humanXZ;
        float dist = toCarrier.Length();
        if (dist > 3.5f) return false;
        if (dist <= 2.2f) return true;

        Vector2 humanVel = new(human.Velocity.X, human.Velocity.Z);
        Vector2 dirToCarrier = toCarrier / dist;
        return Vector2.Dot(humanVel, dirToCarrier) > 0.5f;
    }

    private static bool HasTeammateBehind(
        in FootballerObservation obs,
        Vector2 presserXZ,
        Vector2 carrierXZ,
        Vector2 goalSide)
    {
        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        Vector2 lateralAxis = new(-goalSide.Y, goalSide.X);

        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team != obs.SelfTeam) continue;
            if (entity.PlayerId == obs.SelfId) continue;
            if (entity.Role == TacticalRole.Goalkeeper) continue;

            Vector2 mateXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            if (Vector2.Distance(mateXZ, presserXZ) > CoverLinkMeters) continue;

            float lateral = MathF.Abs(Vector2.Dot(mateXZ - carrierXZ, lateralAxis));
            if (lateral > CoverMaxLateralMeters) continue;

            float behind = Vector2.Dot(mateXZ - presserXZ, goalSide);
            if (behind > CoverBehindMarginMeters) return true;
        }

        return false;
    }

    private static float BypassRisk(
        in FootballerObservation obs,
        Vector2 presserXZ,
        Vector2 carrierXZ,
        int carrierId,
        bool hasCarrier,
        Vector2 goalSide,
        PitchDimensions pitch)
    {
        float risk = 0f;

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team == obs.SelfTeam) continue;
            if (entity.Role == TacticalRole.Goalkeeper) continue;
            if (hasCarrier && entity.PlayerId == carrierId) continue;

            Vector2 opponentXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float beyond = Vector2.Dot(opponentXZ - presserXZ, goalSide);
            if (beyond <= 0f) continue;

            float centrality = 1f - 0.35f * Clamp01(MathF.Abs(opponentXZ.Y) / pitch.HalfWidth);
            risk = MathF.Max(risk, Clamp01(beyond / 25f) * centrality);
        }

        if (hasCarrier && Vector2.Dot(carrierXZ - presserXZ, goalSide) > 0f)
            risk = MathF.Max(risk, 0.5f);

        return Clamp01(risk);
    }

    private static PressEvidence ReadEvidence(
        in FootballerObservation obs,
        bool hasCarrier,
        Vector2 carrierVelocityXZ,
        Vector2 carrierXZ,
        Vector2 ballXZ,
        PitchDimensions pitch)
    {
        bool opponentBall = obs.BallLastTouchedByTeam is TeamId touchingTeam &&
                            touchingTeam != obs.SelfTeam;

        Vector2 ballVelocity = new(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z);
        float ballSpeed = ballVelocity.Length();

        float backPass = 0f;
        float slowPass = 0f;
        if (obs.BallControlState == BallControlState.InFlightPass && opponentBall)
        {
            // The opponents attack toward +attackDirX * halfLength (this player's attacking direction is
            // the opposite one), so a pass travelling toward their own goal travels *with* attackDirX.
            backPass = ballVelocity.X * obs.AttackingDirectionX > 0.5f ? 1f : 0f;
            slowPass = Clamp01(1f - ballSpeed / SlowPassSpeedMeters);
        }

        float poorTouch = 0f;
        if (obs.BallControlState == BallControlState.Loose &&
            opponentBall &&
            obs.BallLastTouchedByPlayerId is int toucher &&
            TryFind(obs, toucher, out PerceivedEntity lastToucher) &&
            ballSpeed > PoorTouchMinSpeed)
        {
            Vector2 toucherXZ = new(lastToucher.EstimatedPosition.X, lastToucher.EstimatedPosition.Z);
            float distance = Vector2.Distance(ballXZ, toucherXZ);
            if (distance < PoorTouchRadiusMeters)
            {
                poorTouch = Clamp01(1f - distance / PoorTouchRadiusMeters) *
                            Clamp01(ballSpeed / 6f);
            }
        }

        float rearFacing = 0f;
        if (hasCarrier)
        {
            // The opponent's forward is -attackDirX; moving toward his own goal is moving with attackDirX.
            float backwards = carrierVelocityXZ.X * obs.AttackingDirectionX;
            rearFacing = Clamp01((backwards - 0.5f) / 3.5f);
        }

        Vector2 touchlinePosition = hasCarrier ? carrierXZ : ballXZ;
        float touchline = Touchline01(touchlinePosition, pitch);

        return new PressEvidence(backPass, poorTouch, rearFacing, slowPass, touchline);
    }

    /// <summary>
    /// How close a point is to the nearer touchline, on A6.2's one scale: 1 at the line, 0 at
    /// <see cref="TouchlineWarnMeters"/> away and beyond. Public because the trap election (A8.4) has to ask the
    /// same question of the team's shared picture.
    /// </summary>
    public static float Touchline01(Vector2 positionXZ, PitchDimensions pitch) =>
        Clamp01(1f - (pitch.HalfWidth - MathF.Abs(positionXZ.Y)) / TouchlineWarnMeters);

    private static bool TryFind(in FootballerObservation obs, int playerId, out PerceivedEntity entity)
    {
        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            if (visible[i].PlayerId != playerId) continue;
            entity = visible[i];
            return true;
        }

        entity = default;
        return false;
    }

    private static Vector2 Rotate(Vector2 direction, float radians)
    {
        float cos = MathF.Cos(radians);
        float sin = MathF.Sin(radians);
        return new Vector2(
            direction.X * cos - direction.Y * sin,
            direction.X * sin + direction.Y * cos);
    }

    private static Vector2 ClampToPitch(Vector2 pointXZ, PitchDimensions pitch) => new(
        Math.Clamp(pointXZ.X, -pitch.HalfLength + 1f, pitch.HalfLength - 1f),
        Math.Clamp(pointXZ.Y, -pitch.HalfWidth + 1f, pitch.HalfWidth - 1f));

    private static float Clamp01(float value) =>
        !float.IsFinite(value) ? 0f : value < 0f ? 0f : value > 1f ? 1f : value;
}
