using System;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;

namespace FootballSim.AI;

/// <summary>
/// A7.3: what the reception is preparing to do with the ball next. The orientation in
/// <see cref="ReceptionPlan"/> points at this action's target; "prepare pass/shot/cross" is exactly the
/// difference between two otherwise identical plans.
/// </summary>
public enum ReceptionNextAction
{
    /// <summary>No next action is worth orienting for from the arrival point.</summary>
    None = 0,

    /// <summary>Prepare a pass: the body opens toward the best-placed team-mate.</summary>
    Pass,

    /// <summary>Prepare a shot: the body opens toward the opponent goal.</summary>
    Shot,

    /// <summary>Prepare a cross: the body opens toward the box from a wide, advanced arrival.</summary>
    Cross
}

/// <summary>
/// A7.3: the reception plan — the answer to "which touch, facing where, meeting the ball at what point,
/// against what next action, and how sure am I?".
///
/// <b>What it is not.</b> It carries no opponent position and no live attribute. <see cref="Pressure01"/>
/// and <see cref="PressureUncertainty01"/> describe <i>this player's belief</i>, built from his own
/// <see cref="FootballerObservation"/> (sightings, memory ages, and A7.2 calls addressed to him). The
/// command the controller emits is still an ordinary <see cref="FootballerCommand"/>: execution decides
/// whether the body actually gets there, whether the ball is reachable, and what the first touch does.
/// An intent never guarantees control (the plan's A7.4 rule, honoured early here).
///
/// <b>"Cannot say" is a value.</b> <see cref="PressureKnown"/> false means the player has no evidence of
/// a presser at all — not that he believes the space is free. The planner records uncertainty instead of
/// substituting a mean pressure, and the options that assume knowledge of the presser are scored down,
/// not ruled out as if the space were known to be empty.
/// </summary>
public readonly record struct ReceptionPlan(
    ReceptionTouchKind TouchKind,
    ReceptionNextAction NextAction,
    Vector2 MeetingPointXZ,
    Vector2 FacingXZ,
    bool Sprint,
    bool Shield,
    float ArrivalSeconds,
    float Pressure01,
    float PressureUncertainty01,
    bool PressureKnown,
    float NextActionValue,
    float Score,
    int PlannedTick)
{
    /// <summary>The neutral plan: what a fixture that knows nothing about reception planning carries.</summary>
    public static ReceptionPlan None => default;

    /// <summary>True when a real touch was planned.</summary>
    public bool IsPlanned => TouchKind != ReceptionTouchKind.None;

    /// <summary>Compact text form for a decision trace, the inspector or a failure message.</summary>
    public string Describe() =>
        IsPlanned
            ? $"{TouchKind} -> {NextAction} @ ({MeetingPointXZ.X:F1},{MeetingPointXZ.Y:F1})" +
              $" facing ({FacingXZ.X:F2},{FacingXZ.Y:F2})" +
              (Sprint ? " sprint" : string.Empty) +
              (Shield ? " shield" : string.Empty) +
              $" arrive {ArrivalSeconds:F2}s pressure {Pressure01:F2}" +
              (PressureKnown ? string.Empty : " (unknown)") +
              $" +/-{PressureUncertainty01:F2} score {Score:F2}"
            : "no plan";
}

/// <summary>
/// One evaluated (orientation, touch) pair, feasible or refused, with the reason. A7.3's plan is the
/// best feasible pair; the whole evaluated set is exposed because "evaluate feasible orientation/touch
/// pairs" is only checkable if the refusals are visible rather than folded into the winner.
/// </summary>
public readonly record struct ReceptionOption(
    ReceptionTouchKind TouchKind,
    bool Feasible,
    float Score,
    Vector2 MeetingPointXZ,
    Vector2 FacingXZ,
    bool Sprint,
    bool Shield,
    string Reason)
{
    /// <summary>A pair that was evaluated and refused, with the stated reason.</summary>
    public static ReceptionOption Refused(ReceptionTouchKind kind, string reason) =>
        new(kind, false, 0f, default, default, false, false, reason);

    /// <summary>Compact text form for a failure message or a probe column.</summary>
    public string Describe() =>
        Feasible
            ? $"{TouchKind} feasible score {Score:F2} ({(Sprint ? "sprint" : "steady")}" +
              $"{(Shield ? ", shield" : string.Empty)})"
            : $"{TouchKind} refused: {Reason}";
}

/// <summary>
/// A7.3: plans the first touch before the ball arrives.
///
/// <b>Inputs, all from one observation.</b> The receiver must be the intended receiver of a pass in
/// flight (<see cref="FootballerObservation.IntendedReceiverId"/>, <see cref="FootballerObservation.BallControlState"/>).
/// The ball's predicted flight is the real solver rolled forward from the <i>perceived</i> ball state
/// (<see cref="BallTrajectoryEstimate"/>, the same estimate the keeper trusts), so reaction delay and ball
/// noise are inherited rather than bypassed. The presser is a <i>believed</i> opponent from
/// <see cref="FootballerObservation.VisiblePlayers"/>: a fresh sighting has no extrapolation uncertainty,
/// an aged one carries <see cref="PerceivedEntity.PositionUncertaintyMeters"/>, and an A7.2 man-on call
/// addressed to this player is evidence that pressure exists even when the sighting is stale. No
/// authoritative player position is read anywhere in this file.
///
/// <b>The evaluation.</b> Bounded (five kinds, no search) and deterministic: for each feasible
/// (body orientation, touch) pair the planner scores the next-action value of the meeting point
/// (<see cref="ReceptionValueModel"/>, the same reception value the passer priced), how much of the
/// needed body turn the arrival time allows, the pressure relief the touch buys, the space the touch
/// needs, and the uncertainty of the belief it leans on. The best feasible pair becomes the plan; the
/// whole set is retained for the trace/tests so a refusal is explained rather than invisible.
///
/// <b>The cost.</b> One trajectory build (32 solver steps at 15 Hz) and at most five reach solves plus
/// five reception-value evaluations per receiver decision, all allocation-free. That is the A9.3 budget
/// shape: bounded counts, reused buffers, no LINQ.
/// </summary>
public sealed class ReceptionPlanner
{
    // ---------------------------------------------------------------------------------------------
    // Bounds.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A9.3: cumulative trajectory work this planner has done, so a probe can show the sample count is
    /// bounded rather than assert it in a comment. Diagnostics only; nothing reads it in a decision.
    /// </summary>
    public AiWorkStats Work { get; } = new();

    /// <summary>Pairs the planner evaluates per decision: one per <see cref="ReceptionTouchKind"/>.</summary>
    public const int MaxOptions = 5;

    /// <summary>
    /// How far ahead the flight is predicted, in seconds. The trajectory estimate's own ceiling is 32
    /// samples at 15 Hz (2.13 s); 2.0 s covers a long pass while staying inside it.
    /// </summary>
    public const float PlanHorizonSeconds = 2.0f;

    /// <summary>Slack a shifted meeting point may need over the ball's own arrival time, in seconds.</summary>
    public const float ArrivalSlackSeconds = 0.12f;

    // ---------------------------------------------------------------------------------------------
    // Believed pressure.
    // ---------------------------------------------------------------------------------------------

    /// <summary>An opponent this close to the meeting point counts as pressing it, in metres.</summary>
    public const float PressureRadiusMeters = 6f;

    /// <summary>Oldest sighting that still counts as fresh when judging how well the presser is known, in ticks.</summary>
    public const int FreshSightingTicks = 12;

    /// <summary>Weakest sighting confidence that still counts as a real sighting of the presser.</summary>
    public const float MinSightingConfidence01 = 0.5f;

    /// <summary>Positional uncertainty that saturates "how well do I know this presser", in metres.</summary>
    public const float UncertaintyReferenceMeters = 2.5f;

    /// <summary>Uncertainty about pressure when nobody is believed near the meeting point at all.</summary>
    public const float NoPressureEvidenceUncertainty01 = 0.15f;

    /// <summary>Age of the whole picture at which "nobody is near" stops meaning much, in ticks (0.5 s).</summary>
    public const int MemoryUncertaintyAgeTicks = 30;

    /// <summary>
    /// Pressure belief an A7.2 man-on call carries. A shout says "there is a man on you", not where he
    /// is, so it raises pressure and lowers the uncertainty of the <i>absence</i> of a sighting without
    /// pretending to be a sighting of the presser's position.
    /// </summary>
    public const float ManOnPressure01 = 0.80f;

    /// <summary>Uncertainty a man-on call leaves: the pressure is known, its direction is not.</summary>
    public const float ManOnUncertainty01 = 0.30f;

    // ---------------------------------------------------------------------------------------------
    // Geometry of each touch.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// How far to the side of the ball's predicted path the body meets it to open up, in metres.
    ///
    /// AUD-P4: this is a <i>body</i> offset, so it has to stay inside the reach execution will actually
    /// apply. Execution's planar receiving reach is <c>0.75 × 1.65 = 1.24 m</c>
    /// (<see cref="BallContactRules.ReachRadius"/>), and the candidate's approach command parks the body
    /// within ~0.15 m of the planned point, so the meeting point has to stay well inside that reach.
    /// 0.40 m leaves ~0.69 m for the approach error and the ball's own movement, where the pre-fix 1.1 m
    /// was already outside the 1.24 m reach before the body even stopped moving (audit Capture 3: the
    /// pass rolled ~1.1 m past the receiver and out of bounds).
    /// </summary>
    public const float OpenBodyOffsetMeters = 0.40f;

    /// <summary>How far ahead of the meeting point a stride touch meets the ball, in metres.</summary>
    public const float StrideLeadMeters = 0.8f;

    /// <summary>
    /// How far a touch away from the presser carries the meeting point, in metres.
    ///
    /// AUD-P4: the escape offset is a body offset too, with the same arithmetic as
    /// <see cref="OpenBodyOffsetMeters"/>: execution's planar receiving reach is <c>0.75 × 1.65 = 1.24 m</c>
    /// (<see cref="BallContactRules.ReachRadius"/>) and the candidate's approach deadband parks the body
    /// inside ~0.15 m of the planned point. 0.50 m leaves ~0.59 m for the body's approach error, where the
    /// pre-fix 1.3 m put the touch point beyond the reach and let a firm pass roll past it.
    /// </summary>
    public const float EscapeOffsetMeters = 0.50f;

    /// <summary>
    /// AUD-P4 invariant: a body-offset touch (<see cref="ReceptionTouchKind.OpenBody"/>,
    /// <see cref="ReceptionTouchKind.EscapePressure"/>) may plan its meeting point at most this far from
    /// the ball's predicted trajectory sample at <see cref="ReceptionPlan.ArrivalSeconds"/>, in metres.
    ///
    /// Execution's planar receiving reach is <c>0.75 × 1.65 = 1.24 m</c>
    /// (<see cref="BallContactRules.ReachRadius"/>) and the candidate's approach command parks the body
    /// inside ~0.15 m of the planned point, so a planned point further than this from the trajectory can
    /// leave a firm pass rolling past the body (audit Capture 3). <c>0.55 + 0.15 = 0.70 m</c> stays
    /// <c>0.54 m</c> inside the reach, with margin for the body's own approach; both offset constants are
    /// below it, and <see cref="TryPlan"/> clamps every produced plan to it so a later tuning change
    /// cannot silently re-break the contact geometry. <see cref="ReceptionTouchKind.Kill"/> and
    /// <see cref="ReceptionTouchKind.Shield"/> meet the sample exactly;
    /// <see cref="ReceptionTouchKind.StrideTouch"/> is documented beside its use as a forward touch on the
    /// path rather than a body offset.
    /// </summary>
    public const float MaxTrajectoryOffsetMeters = 0.55f;

    /// <summary>How much of the escape direction leans up the pitch instead of straight away, 0..1.</summary>
    public const float EscapeUpfieldBias = 0.75f;

    /// <summary>A stride touch needs this much room ahead of the touch point, in metres.</summary>
    public const float StrideClearanceMeters = 2.5f;

    /// <summary>An escape touch needs this much room in the escape direction, in metres.</summary>
    public const float EscapeClearanceMeters = 2.0f;

    /// <summary>Incoming pace at or below this makes a stride touch a clean one, in metres per second.</summary>
    public const float StrideSafeIncomingSpeed = 6f;

    /// <summary>Extra incoming pace over the safe figure at which the stride penalty saturates, in m/s.</summary>
    public const float StrideIncomingSpeedSpan = 6f;

    /// <summary>Believed room at which the space bonus of a stride/escape touch saturates, in metres.</summary>
    public const float SpaceReferenceMeters = 5f;

    /// <summary>
    /// Longest the believed presser's motion is projected forward, in metres. A pure velocity
    /// extrapolation across a two-second flight would be a second prediction model; this bound keeps the
    /// projection a local closing-motion estimate.
    /// </summary>
    public const float MaxPresserProjectionMeters = 8f;

    // ---------------------------------------------------------------------------------------------
    // Next action.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Shooting chance at which the reception prepares a shot rather than a pass, in probability.</summary>
    public const float ShotChanceThreshold = 0.06f;

    /// <summary>Attack-relative projection from which a wide arrival counts as a crossing position, in metres.</summary>
    public const float CrossMinProjMeters = 25f;

    /// <summary>Lateral distance from the centre line at which an arrival is wide enough to cross from, in metres.</summary>
    public const float CrossMinAbsZMeters = 12f;

    /// <summary>Attack-relative depth of the box a cross is aimed at, in metres from the goal line.</summary>
    public const float CrossTargetDepthMeters = 10f;

    /// <summary>Half-width of the box region a cross target/team-mate may occupy, in metres.</summary>
    public const float CrossBoxHalfWidthMeters = 14f;

    /// <summary>Nearest-team-mate support at which preparing a pass is worth it, 0..1.</summary>
    public const float NextOptionMinimum01 = 0.05f;

    // ---------------------------------------------------------------------------------------------
    // Scoring. Hand-set calibration, like every other A7 threshold: A9.2's ablations own the fit.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Weight of the reception value at the plan's meeting point.</summary>
    public const float ValueWeight = 0.55f;

    /// <summary>Weight of the pressure relief a shield/escape touch buys.</summary>
    public const float PressureReliefWeight = 0.40f;

    /// <summary>Weight of being able to face the next action by the time the ball arrives.</summary>
    public const float OrientationWeight = 0.12f;

    /// <summary>Weight of the room a stride/escape touch needs.</summary>
    public const float SpaceWeight = 0.10f;

    /// <summary>Penalty weight of relying on an uncertain belief.</summary>
    public const float UncertaintyWeight = 0.40f;

    /// <summary>Penalty weight of a stride touch on a fast incoming ball.</summary>
    public const float StridePacePenaltyWeight = 0.10f;

    /// <summary>How much of the uncertainty the pressure relief itself loses at full uncertainty.</summary>
    public const float ReliefUncertaintyDiscount = 0.5f;

    /// <summary>Smallest fraction of the required body turn the arrival time must allow to open up.</summary>
    public const float MinOpenBodyOrientation01 = 0.5f;

    private const string ReasonUnreachable = "unreachable in time";
    private const string ReasonCannotOpen = "cannot open the body by arrival";
    private const string ReasonStrideBlocked = "no room ahead for a stride touch";
    private const string ReasonEscapeBlocked = "escape lane blocked";
    private const string ReasonNotFinite = "non-finite score";

    private struct Draft
    {
        public ReceptionTouchKind Kind;
        public bool Feasible;
        public float Score;
        public Vector2 MeetingPointXZ;
        public Vector2 FacingXZ;
        public bool Sprint;
        public bool Shield;
        public float NextActionValue;
        public string Reason;
    }

    private readonly PitchDimensions _pitch;
    private readonly ReceptionValueModel _receptionValue;
    private readonly BallTrajectoryEstimate _trajectory;

    private readonly Draft[] _drafts = new Draft[MaxOptions];
    private readonly ReceptionPlan[] _plans = new ReceptionPlan[MaxOptions];
    private int _optionCount;

    // The common half of every option this decision: what the ball does and what the receiver believes.
    private float _arrivalSeconds;

    /// <summary>
    /// AUD-P4: the ball's predicted trajectory sample this decision meets, in the ground plane. It is the
    /// anchor of the trajectory-tube invariant: every body-offset meeting point must stay within
    /// <see cref="MaxTrajectoryOffsetMeters"/> of it (see <see cref="ClampToTrajectory"/>).
    /// </summary>
    private Vector2 _meetingSampleXZ;
    private float _pressure;
    private float _uncertainty;
    private bool _pressureKnown;
    private ReceptionNextAction _nextAction;

    public ReceptionPlanner(PitchDimensions pitch)
    {
        _pitch = pitch ?? throw new ArgumentNullException(nameof(pitch));
        _receptionValue = new ReceptionValueModel(pitch);
        _trajectory = new BallTrajectoryEstimate(pitch: pitch);
    }

    /// <summary>Pairs evaluated on the last <see cref="TryPlan"/> call (feasible or refused).</summary>
    public int OptionCount => _optionCount;

    /// <summary>One evaluated pair from the last decision.</summary>
    public ReceptionOption GetOption(int index) => new(
        _drafts[index].Kind,
        _drafts[index].Feasible,
        _drafts[index].Score,
        _drafts[index].MeetingPointXZ,
        _drafts[index].FacingXZ,
        _drafts[index].Sprint,
        _drafts[index].Shield,
        _drafts[index].Reason);

    /// <summary>The full plan of one evaluated pair (the best pair is the <see cref="TryPlan"/> output).</summary>
    public ReceptionPlan PlanForOption(int index) => _plans[index];

    /// <summary>The plan's stable candidate tag, used by the candidate identity and the trace.</summary>
    public static string TagOf(ReceptionTouchKind kind) => kind switch
    {
        ReceptionTouchKind.Kill => "kill",
        ReceptionTouchKind.OpenBody => "open-body",
        ReceptionTouchKind.StrideTouch => "stride",
        ReceptionTouchKind.Shield => "shield",
        ReceptionTouchKind.EscapePressure => "escape",
        _ => "none"
    };

    /// <summary>A human-readable action name for a planned touch.</summary>
    public static string NameOf(ReceptionTouchKind kind) => kind switch
    {
        ReceptionTouchKind.Kill => "ReceiveKill",
        ReceptionTouchKind.OpenBody => "ReceiveOpenBody",
        ReceptionTouchKind.StrideTouch => "ReceiveStride",
        ReceptionTouchKind.Shield => "ReceiveShield",
        ReceptionTouchKind.EscapePressure => "ReceiveEscape",
        _ => "ReceiveNone"
    };

    /// <summary>
    /// Plans the first touch for the intended receiver of a pass in flight. Returns false — leaving the
    /// caller to its pre-A7.3 intercept chase — when this player is not the intended receiver, when the
    /// flight cannot be predicted, when the ball is never meetable at body height inside the horizon, or
    /// when no pair is feasible. False is a statement, not an error: "cannot plan" must stay visible.
    /// </summary>
    public bool TryPlan(in FootballerObservation obs, out ReceptionPlan plan)
    {
        plan = ReceptionPlan.None;
        _optionCount = 0;

        if (obs.BallControlState != BallControlState.InFlightPass) return false;
        if (obs.PossessingTeam != obs.SelfTeam) return false;
        if (obs.IntendedReceiverId != obs.SelfId) return false;

        // ai64 (Task 3.1): during the reaction-delay ticks immediately after a pass kick,
        // PerceivedBallVelocity is still the passer's pre-kick dribble velocity. Hold/brake at
        // selfXZ facing the ball instead of projecting a 2.0 s phantom trajectory.
        if (obs.BallLastTouchedByPlayerId is int passerId &&
            passerId != obs.SelfId &&
            TryFindPlayer(obs.VisiblePlayers, passerId, out PerceivedEntity passer))
        {
            Vector2 perceivedBallXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
            Vector2 passerXZ = new(passer.EstimatedPosition.X, passer.EstimatedPosition.Z);
            float passerSpeed = new Vector2(passer.EstimatedVelocity.X, passer.EstimatedVelocity.Z).Length();
            float perceivedBallSpeed = new Vector2(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z).Length();
            if (Vector2.Distance(perceivedBallXZ, passerXZ) <= 1.25f &&
                perceivedBallSpeed <= MathF.Min(passerSpeed + 1.5f, 9.0f))
            {
                Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
                Vector2 selfVelXZ = new(obs.SelfVelocity.X, obs.SelfVelocity.Z);
                Vector2 preKickAttackXZ = AttackVector(obs);
                float selfSpeed = selfVelXZ.Length();
                // ai79 3.1: during the pre-kick reaction delay, only glide forward (StrideTouch) when the
                // receiver's velocity is an attacking run aligned forward of the passer-to-receiver axis
                // (dot > 0.45) AND no opponent is within 4.0 m of the segment between passer and receiver;
                // otherwise hold/brake (Kill) at selfXZ facing the passer so a checking striker does not
                // sprint away from the pass.
                bool forwardRun = false;
                if (selfSpeed > 2.0f && Vector2.Dot(selfVelXZ, preKickAttackXZ) > 2.0f)
                {
                    Vector2 velDir = selfVelXZ / selfSpeed;
                    Vector2 passerToReceiver = SafeNormalize(selfXZ - passerXZ, preKickAttackXZ);
                    float alignment = Vector2.Dot(velDir, passerToReceiver);
                    if (obs.Combination.IsReturnRunner)
                    {
                        // A one-two return runner is committed to sprinting into ReturnXZ; preserve
                        // forward stride through the brief kick-recognition delay instead of braking.
                        forwardRun = true;
                    }
                    else if (alignment > 0.45f)
                    {
                        bool opponentInCorridor = false;
                        Vector2 seg = selfXZ - passerXZ;
                        float segLenSq = seg.LengthSquared();
                        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
                        {
                            PerceivedEntity entity = obs.VisiblePlayers[i];
                            if (entity.Team == obs.SelfTeam) continue;
                            Vector2 oppXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
                            float t = segLenSq > 1e-4f
                                ? Math.Clamp(Vector2.Dot(oppXZ - passerXZ, seg) / segLenSq, 0f, 1f)
                                : 0f;
                            Vector2 closest = passerXZ + seg * t;
                            if (Vector2.Distance(oppXZ, closest) <= 4.0f)
                            {
                                opponentInCorridor = true;
                                break;
                            }
                        }

                        forwardRun = !opponentInCorridor;
                    }
                }
                Vector2 holdPointXZ = forwardRun
                    ? ClampToPitch(selfXZ + SafeNormalize(selfVelXZ, preKickAttackXZ) * 0.85f)
                    : selfXZ;
                Vector2 faceBall = SafeNormalize(perceivedBallXZ - selfXZ, preKickAttackXZ);
                _arrivalSeconds = 0f;
                _meetingSampleXZ = holdPointXZ;
                _pressure = 0f;
                _uncertainty = MemoryUncertainty(obs);
                _pressureKnown = false;
                _nextAction = ReceptionNextAction.None;

                _drafts[0] = new Draft
                {
                    Kind = forwardRun ? ReceptionTouchKind.StrideTouch : ReceptionTouchKind.Kill,
                    Feasible = true,
                    Score = 0.50f,
                    MeetingPointXZ = holdPointXZ,
                    FacingXZ = faceBall,
                    Sprint = false,
                    Shield = false,
                    NextActionValue = 0f,
                    Reason = string.Empty
                };
                _optionCount = 1;
                BuildPlans(0f, _pressure, _uncertainty, _pressureKnown, obs.Tick);
                plan = _plans[0];
                return true;
            }
        }

        _trajectory.Invalidate();
        if (!_trajectory.TryBuild(obs.PerceivedBallPosition, obs.PerceivedBallVelocity, PlanHorizonSeconds))
            return false;
        // A9.3: one estimate and its sample count, recorded where the work is done. The bound is the
        // estimate's own MaxSamples ceiling, so this counter is the evidence that the ceiling holds.
        Work.RecordTrajectory(_trajectory.Count);

        ReachKinematics reach = ReachKinematics.FromObservation(obs);

        // The receiver can only plan a touch he could physically take: a ball above torso height at the
        // meeting sample is a header/volley the command vocabulary does not describe, so it is left to
        // the legacy chase (the known height-aware gate belongs to this milestone, and it is enforced
        // where the candidate set is chosen).
        float maxHeight = BallContactRules.MaxContactHeight(
            keeperHandling: false, jumpingOrHeading: false, obs.SelfAttributes.HeightMeters);
        if (!_trajectory.TryMeet(reach, PlanHorizonSeconds, maxHeight,
                out float meetSeconds, out Vector3 meetPoint, out int meetIndex))
            return false;

        Vector2 meetXZ = new(meetPoint.X, meetPoint.Z);
        Vector3 ballVelocityAtMeet = _trajectory.VelocityAt(meetIndex);
        float incomingSpeed = new Vector2(ballVelocityAtMeet.X, ballVelocityAtMeet.Z).Length();

        bool hasPresser = TryNearestOpponent(obs, meetXZ, meetSeconds,
            out Vector2 presserAtArrivalXZ, out float presserDistance, out PerceivedEntity presser);
        float pressure = hasPresser ? Clamp01(1f - presserDistance / PressureRadiusMeters) : 0f;
        float uncertainty = hasPresser ? SightingUncertainty(presser) : MemoryUncertainty(obs);

        // A7.2's reception-side consumer: a call addressed to me says somebody is on me. It cannot say
        // where from (no position in the payload), so it moves the belief in pressure, never a sighting.
        bool heardManOn = obs.Calls.Kind == TeamCallKind.ManOn;
        bool pressureKnown = hasPresser;
        if (heardManOn)
        {
            pressure = MathF.Max(pressure, ManOnPressure01);
            uncertainty = MathF.Min(uncertainty, ManOnUncertainty01);
            pressureKnown = true;
        }

        // The direction the pressure comes from, where the body has to be when the ball arrives. Without
        // a sighting the player assumes it comes from his own goal side — a belief, not a read: a shout
        // tells him he is pressed, not where from.
        Vector2 pressureFromXZ = hasPresser
            ? presserAtArrivalXZ
            : new Vector2(-obs.AttackingDirectionX * _pitch.HalfLength, meetXZ.Y);

        ReceptionValueTerms terms = _receptionValue.Evaluate(obs, obs.SelfId, meetXZ, pressure);
        _nextAction = ChooseNextAction(obs, meetXZ, terms, out Vector2 nextActionTargetXZ);
        Vector2 actionFacing = SafeNormalize(nextActionTargetXZ - meetXZ, AttackVector(obs));
        Vector2 attackXZ = AttackVector(obs);

        _arrivalSeconds = meetSeconds;
        _meetingSampleXZ = meetXZ;
        _pressure = pressure;
        _uncertainty = uncertainty;
        _pressureKnown = pressureKnown;

        // 1. Kill: meet it dead, body already open toward the next action. The most robust touch: it
        //    assumes nothing about the presser's position, so uncertainty barely touches it.
        AddOption(obs, reach, meetSeconds, pressure, uncertainty, pressureKnown,
            ReceptionTouchKind.Kill, meetXZ, actionFacing, sprint: false, shield: false, space01: 0f, pace01: 0f);

        // 2. Open body: half a body to the side of the ball, turned toward the next action. The side is
        //    the one away from the believed presser, so opening up does not walk into him.
        Vector2 actionPerp = new(-actionFacing.Y, actionFacing.X);
        float openSide = hasPresser && Vector2.Dot(actionPerp, pressureFromXZ - meetXZ) > 0f ? -1f : 1f;
        AddOption(obs, reach, meetSeconds, pressure, uncertainty, pressureKnown,
            ReceptionTouchKind.OpenBody, meetXZ + actionPerp * (OpenBodyOffsetMeters * openSide), actionFacing,
            sprint: false, shield: false, space01: 0f, pace01: 0f);

        Vector2 awayFromPressure = SafeNormalize(meetXZ - pressureFromXZ, attackXZ);

        // 3. Stride touch: keep running and touch the ball into the space ahead of the run.
        //    The lead is NOT part of the AUD-P4 body-offset invariant: it is a forward touch on the ball's
        //    own path, not a step to one side of it, so it carries the contact point ahead of the meeting
        //    sample instead of beside it. It cannot escape the same reach argument either: the predicted
        //    path passes through the meeting sample, so a touch point one StrideLeadMeters (0.8 m) from
        //    that sample is at most 0.8 m from the path where the ball is, and even with the candidate's
        //    ~0.15 m approach deadband the body still ends up < 0.95 m from the ball — inside the 1.24 m
        //    receiving reach (BallContactRules.ReachRadius). That is why the lead keeps its value: it makes
        //    the touch forward rather than a stop-and-trap.
        //    ai90: if the receiver paused or checked toward the pass while the forward attack lane is open,
        //    evaluate StrideTouch along the open forward lane and grant pressure relief (100% when the pass
        //    arrives from behind/laterally along the stride, 70% on a head-on ball) when the presser is
        //    strictly behind that forward stride direction.
        Vector2 runXZ = SafeNormalize(new Vector2(obs.SelfVelocity.X, obs.SelfVelocity.Z), actionFacing);
        Vector2 strideDir = runXZ;
        Vector2 stridePoint = meetXZ + strideDir * StrideLeadMeters;
        float strideClearance = NearestOpponentDistance(obs, stridePoint + strideDir * StrideLeadMeters, out _);
        float strideSpace01 = Clearance01(strideClearance, SpaceReferenceMeters);

        Vector2 forwardEscapeDir = SafeNormalize(awayFromPressure + attackXZ * EscapeUpfieldBias, attackXZ);
        TryUpgradeForwardStride(obs, meetXZ, attackXZ, attackXZ, ref strideDir, ref stridePoint, ref strideClearance, ref strideSpace01);
        if (hasPresser && Vector2.Dot(forwardEscapeDir, attackXZ) > 0.25f)
            TryUpgradeForwardStride(obs, meetXZ, attackXZ, forwardEscapeDir, ref strideDir, ref stridePoint, ref strideClearance, ref strideSpace01);

        float strideReliefScale = 0f;
        if (hasPresser && strideSpace01 >= 0.65f)
        {
            Vector2 toPresser = SafeNormalize(presserAtArrivalXZ - meetXZ, Vector2.Zero);
            if (toPresser.LengthSquared() > 1e-4f && Vector2.Dot(toPresser, strideDir) < -0.25f)
            {
                Vector2 ballDir = SafeNormalize(new Vector2(ballVelocityAtMeet.X, ballVelocityAtMeet.Z), strideDir);
                // Taking a pass in forward stride relieves a trailing presser fully when the pass arrives
                // from behind or laterally (dot with attackXZ >= -0.25); a head-on pass coming back down
                // the pitch into a close trailing presser still earns partial relief (0.70).
                strideReliefScale = Vector2.Dot(ballDir, attackXZ) >= -0.25f ? 1.00f : 0.70f;
            }
        }

        float stridePace01 = Clamp01((incomingSpeed - StrideSafeIncomingSpeed) / StrideIncomingSpeedSpan);
        if (strideClearance < StrideClearanceMeters)
        {
            AddRefused(ReceptionTouchKind.StrideTouch, ReasonStrideBlocked);
        }
        else
        {
            AddOption(obs, reach, meetSeconds, pressure, uncertainty, pressureKnown,
                ReceptionTouchKind.StrideTouch, stridePoint, strideDir, sprint: true, shield: false,
                space01: strideSpace01, pace01: stridePace01, strideReliefScale: strideReliefScale);
        }

        // 4. Shield: meet it with the body on the presser's side and shield the first touch. When only a
        //    call exists the body still goes between the ball and the goal side — that is what the shout
        //    can justify; it is scored down by the call's own direction uncertainty.
        Vector2 shieldFacing = hasPresser ? awayFromPressure : SafeNormalize(awayFromPressure, attackXZ);
        AddOption(obs, reach, meetSeconds, pressure, uncertainty, pressureKnown,
            ReceptionTouchKind.Shield, meetXZ, shieldFacing, sprint: false, shield: true, space01: 0f, pace01: 0f);

        // 5. Escape pressure: touch it away from the presser, leaning up the pitch, into the larger space.
        Vector2 escapeDir = SafeNormalize(awayFromPressure + attackXZ * EscapeUpfieldBias, awayFromPressure);
        // ai64 (Task 3.3): when under real pressure and the ball is still > 0.35 s away, do not let
        // an escape offset pull the meeting point further down-lane away from the incoming ball and
        // away from the receiver's own position.
        Vector2 incomingBallDir = SafeNormalize(new Vector2(ballVelocityAtMeet.X, ballVelocityAtMeet.Z), Vector2.Zero);
        Vector2 escapeOffsetDir = escapeDir;
        if (meetSeconds > 0.35f && pressure >= 0.35f &&
            incomingBallDir.LengthSquared() > 1e-4f &&
            Vector2.Dot(escapeDir, incomingBallDir) > 0.5f)
        {
            Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
            Vector2 perp = escapeDir - incomingBallDir * Vector2.Dot(escapeDir, incomingBallDir);
            if (perp.LengthSquared() > 0.04f)
                escapeOffsetDir = Vector2.Normalize(perp);
            else if (Vector2.Dot(escapeDir, meetXZ - selfXZ) > 0f)
                escapeOffsetDir = Vector2.Zero;
        }
        Vector2 escapePoint = meetXZ + escapeOffsetDir * EscapeOffsetMeters;
        float escapeClearance = NearestOpponentDistance(obs, escapePoint, out _);
        float escapeSpace01 = Clearance01(escapeClearance, SpaceReferenceMeters);
        if (escapeClearance < EscapeClearanceMeters)
        {
            AddRefused(ReceptionTouchKind.EscapePressure, ReasonEscapeBlocked);
        }
        else
        {
            AddOption(obs, reach, meetSeconds, pressure, uncertainty, pressureKnown,
                ReceptionTouchKind.EscapePressure, escapePoint, escapeDir, sprint: true, shield: false,
                space01: escapeSpace01, pace01: 0f);
        }

        int best = -1;
        float bestScore = float.NegativeInfinity;
        for (int i = 0; i < _optionCount; i++)
        {
            if (!_drafts[i].Feasible) continue;
            if (_drafts[i].Score <= bestScore) continue;
            best = i;
            bestScore = _drafts[i].Score;
        }

        if (best < 0) return false;

        BuildPlans(meetSeconds, pressure, uncertainty, pressureKnown, obs.Tick);
        plan = _plans[best];
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // One evaluated pair.
    // ---------------------------------------------------------------------------------------------

    private void TryUpgradeForwardStride(
        in FootballerObservation obs,
        Vector2 meetXZ,
        Vector2 attackXZ,
        Vector2 candidateDir,
        ref Vector2 strideDir,
        ref Vector2 stridePoint,
        ref float strideClearance,
        ref float strideSpace01)
    {
        Vector2 candPoint = meetXZ + candidateDir * StrideLeadMeters;
        Vector2 candProbe = candPoint + candidateDir * StrideLeadMeters;
        if (MathF.Abs(candProbe.X) > _pitch.HalfLength - 1.0f || MathF.Abs(candProbe.Y) > _pitch.HalfWidth - 1.0f)
            return;

        float candClearance = NearestOpponentDistance(obs, candProbe, out _);
        float candSpace01 = Clearance01(candClearance, SpaceReferenceMeters);
        if (candClearance < StrideClearanceMeters || candSpace01 < 0.65f)
            return;

        bool currentNotForward = Vector2.Dot(strideDir, attackXZ) < 0.35f;
        if (candClearance > strideClearance || (currentNotForward && candClearance >= strideClearance - 0.5f))
        {
            strideDir = candidateDir;
            stridePoint = candPoint;
            strideClearance = candClearance;
            strideSpace01 = candSpace01;
        }
    }

    private void AddOption(
        in FootballerObservation obs,
        in ReachKinematics reach,
        float ballArrivalSeconds,
        float pressure,
        float uncertainty,
        bool pressureKnown,
        ReceptionTouchKind kind,
        Vector2 meetingPointXZ,
        Vector2 facingXZ,
        bool sprint,
        bool shield,
        float space01,
        float pace01,
        float strideReliefScale = 0f)
    {
        meetingPointXZ = ClampToPitch(meetingPointXZ);
        // AUD-P4: a body-offset touch may not carry the contact point further from the ball's predicted
        // path than the receiving reach tolerates. The clamp happens on the draft, before the reach and
        // value tests, so feasibility and score are judged on the point the command will really use.
        meetingPointXZ = ClampToTrajectory(kind, meetingPointXZ);
        facingXZ = SafeNormalize(facingXZ, AttackVector(obs));

        // Feasible means the body can physically be at the meeting point by the time the ball is there:
        // one reach solve against the same arrival clock the trajectory just gave us.
        // ai63 (Task 2.1): if jogging would leave less than 0.10 s margin before ball arrival, promote
        // Kill/OpenBody/Shield to Sprint == true so a receiver never jogs onto a tight pass.
        // ai64 (Task 3.3): also sprint to meet the ball when under real pressure (> 0.50 m away).
        ReachEstimate arrival;
        if (!sprint)
        {
            arrival = TimeToReachModel.ToPoint(reach, meetingPointXZ, PlanHorizonSeconds, sprint: false);
            float distanceToMeet = Vector2.Distance(reach.PositionXZ, meetingPointXZ);
            bool attackUnderPressure = pressure >= 0.35f && distanceToMeet > 0.50f;
            if (!arrival.Reachable || arrival.Seconds > ballArrivalSeconds - 0.10f || attackUnderPressure)
            {
                sprint = true;
                arrival = TimeToReachModel.ToPoint(reach, meetingPointXZ, PlanHorizonSeconds, sprint: true);
            }
        }
        else
        {
            arrival = TimeToReachModel.ToPoint(reach, meetingPointXZ, PlanHorizonSeconds, sprint: true);
        }

        if (!arrival.Reachable || arrival.Seconds > ballArrivalSeconds + ArrivalSlackSeconds)
        {
            AddRefused(kind, ReasonUnreachable);
            return;
        }

        float orientation01 = OrientationFeasibility01(obs, facingXZ, ballArrivalSeconds);
        if (kind == ReceptionTouchKind.OpenBody && orientation01 < MinOpenBodyOrientation01)
        {
            AddRefused(kind, ReasonCannotOpen);
            return;
        }

        ReceptionValueTerms terms = _receptionValue.Evaluate(obs, obs.SelfId, meetingPointXZ, pressure);
        float normalizedValue = _receptionValue.MaxValue > 1e-4f ? terms.Value / _receptionValue.MaxValue : 0f;

        bool reliefKind = kind is ReceptionTouchKind.Shield or ReceptionTouchKind.EscapePressure ||
                          (kind == ReceptionTouchKind.StrideTouch && strideReliefScale > 0f);
        bool spaceKind = kind is ReceptionTouchKind.StrideTouch or ReceptionTouchKind.EscapePressure;
        // ai64 (Task 3.2): EscapePressure only earns its space & relief terms when real pressure exists,
        // so unpressed receptions (pressure <= 0.15) keep Kill/OpenBody instead of forcing Sprint + offset.
        float spaceBonus = kind == ReceptionTouchKind.EscapePressure
            ? SpaceWeight * space01 * Clamp01((pressure - 0.15f) / 0.15f)
            : (spaceKind ? SpaceWeight * space01 : 0f);
        float reliefScale = kind switch
        {
            ReceptionTouchKind.EscapePressure => Clamp01((pressure - 0.10f) / 0.15f),
            ReceptionTouchKind.StrideTouch => strideReliefScale,
            _ => 1f
        };

        float oneTwoWallBias = obs.Combination.IsReceiver &&
                               obs.Combination.Kind == CombinationKind.OneTwo &&
                               kind is ReceptionTouchKind.OpenBody or ReceptionTouchKind.Kill
            ? 0.06f
            : 0f;

        float score = ValueWeight * normalizedValue
                      + OrientationWeight * orientation01
                      + KindBias(kind)
                      + oneTwoWallBias
                      + spaceBonus
                      + (reliefKind && pressureKnown
                          ? PressureReliefWeight * pressure * reliefScale * (1f - ReliefUncertaintyDiscount * uncertainty)
                          : 0f)
                      - UncertaintyWeight * uncertainty * UncertaintySensitivity(kind)
                      - (kind == ReceptionTouchKind.StrideTouch ? StridePacePenaltyWeight * pace01 : 0f);

        if (!float.IsFinite(score))
        {
            AddRefused(kind, ReasonNotFinite);
            return;
        }

        _drafts[_optionCount] = new Draft
        {
            Kind = kind,
            Feasible = true,
            Score = Clamp01(score),
            MeetingPointXZ = meetingPointXZ,
            FacingXZ = facingXZ,
            Sprint = sprint,
            Shield = shield,
            NextActionValue = terms.Value,
            Reason = string.Empty
        };
        _optionCount++;
    }

    private void AddRefused(ReceptionTouchKind kind, string reason)
    {
        _drafts[_optionCount] = new Draft
        {
            Kind = kind,
            Feasible = false,
            Score = 0f,
            Reason = reason
        };
        _optionCount++;
    }

    private void BuildPlans(float arrivalSeconds, float pressure, float uncertainty, bool pressureKnown, int tick)
    {
        for (int i = 0; i < _optionCount; i++)
        {
            Draft draft = _drafts[i];

            // AUD-P4: the invariant is re-applied to the plan that actually becomes the command. The
            // draft was already clamped in AddOption; this second gate is what guarantees that no plan
            // path added later can emit a body-offset meeting point the body cannot reach the ball from.
            Vector2 meetingPointXZ = draft.Feasible
                ? ClampToTrajectory(draft.Kind, draft.MeetingPointXZ)
                : default;

            _plans[i] = draft.Feasible
                ? new ReceptionPlan(
                    draft.Kind, _nextAction, meetingPointXZ, draft.FacingXZ,
                    draft.Sprint, draft.Shield, arrivalSeconds, pressure, uncertainty, pressureKnown,
                    draft.NextActionValue, draft.Score, tick)
                : ReceptionPlan.None;
        }
    }

    /// <summary>
    /// Preference for each touch kind before value and pressure are counted. Kill is the safest default
    /// (it needs nothing but the ball); stride is a run continuation; shield and escape earn their place
    /// through the pressure relief above, so their base is deliberately low.
    /// </summary>
    private static float KindBias(ReceptionTouchKind kind) => kind switch
    {
        ReceptionTouchKind.Kill => 0.06f,
        ReceptionTouchKind.OpenBody => 0.05f,
        ReceptionTouchKind.StrideTouch => 0.03f,
        ReceptionTouchKind.Shield => 0.02f,
        ReceptionTouchKind.EscapePressure => 0.01f,
        _ => 0f
    };

    /// <summary>
    /// How much a touch suffers when the belief it leans on is uncertain. Kill assumes nothing (0.15);
    /// open body assumes the side away from pressure (0.5); a stride touch assumes the space ahead is
    /// really empty and shield/escape assume the presser's position (1.0).
    /// </summary>
    private static float UncertaintySensitivity(ReceptionTouchKind kind) => kind switch
    {
        ReceptionTouchKind.Kill => 0.15f,
        ReceptionTouchKind.OpenBody => 0.5f,
        ReceptionTouchKind.StrideTouch => 1.0f,
        ReceptionTouchKind.Shield => 1.0f,
        ReceptionTouchKind.EscapePressure => 1.0f,
        _ => 0f
    };

    // ---------------------------------------------------------------------------------------------
    // Belief reads.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The nearest believed opponent <i>at the moment the ball arrives</i>, and where he is believed to
    /// be then. A presser closing from behind is a real reception risk even while he is five metres away
    /// now, so the belief's own velocity is projected forward — bounded, and never a live read: this loop
    /// only touches <see cref="FootballerObservation.VisiblePlayers"/>.
    /// </summary>
    private static bool TryNearestOpponent(
        in FootballerObservation obs,
        Vector2 pointXZ,
        float arrivalSeconds,
        out Vector2 opponentAtArrivalXZ,
        out float distance,
        out PerceivedEntity opponent)
    {
        opponentAtArrivalXZ = default;
        distance = float.MaxValue;
        opponent = default;
        bool found = false;
        float horizon = MathF.Max(0f, arrivalSeconds);

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity candidate = obs.VisiblePlayers[i];
            if (candidate.Team == obs.SelfTeam) continue;

            Vector2 candidateXZ = new(candidate.EstimatedPosition.X, candidate.EstimatedPosition.Z);
            Vector2 velocityXZ = new(candidate.EstimatedVelocity.X, candidate.EstimatedVelocity.Z);
            Vector2 projected = candidateXZ + velocityXZ * horizon;
            Vector2 offset = projected - candidateXZ;
            float offsetLength = offset.Length();
            if (offsetLength > MaxPresserProjectionMeters)
                projected = candidateXZ + offset * (MaxPresserProjectionMeters / offsetLength);

            float candidateDistance = Vector2.Distance(projected, pointXZ);
            if (found && candidateDistance >= distance) continue;

            found = true;
            distance = candidateDistance;
            opponentAtArrivalXZ = projected;
            opponent = candidate;
        }

        return found;
    }

    /// <summary>Nearest believed-opponent distance to a point, or +infinity when none is believed.</summary>
    private static float NearestOpponentDistance(in FootballerObservation obs, Vector2 pointXZ, out int playerId)
    {
        float nearest = float.MaxValue;
        playerId = 0;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity candidate = obs.VisiblePlayers[i];
            if (candidate.Team == obs.SelfTeam) continue;

            Vector2 candidateXZ = new(candidate.EstimatedPosition.X, candidate.EstimatedPosition.Z);
            float candidateDistance = Vector2.Distance(candidateXZ, pointXZ);
            if (candidateDistance >= nearest) continue;

            nearest = candidateDistance;
            playerId = candidate.PlayerId;
        }

        return nearest;
    }

    private static float SightingUncertainty(in PerceivedEntity presser)
    {
        if (presser.ObservedAgeTicks <= FreshSightingTicks && presser.Confidence01 >= MinSightingConfidence01)
        {
            // A fresh sighting still carries the distance-based confidence of the picture.
            return Clamp01((1f - presser.Confidence01) * 0.5f);
        }

        // An aged belief: the A2.2 memory's own growing positional uncertainty is the honest number.
        return MathF.Max(0.5f, Clamp01(presser.PositionUncertaintyMeters / UncertaintyReferenceMeters));
    }

    private static float MemoryUncertainty(in FootballerObservation obs)
    {
        float age = Clamp01(obs.KnowledgeAgeTicks / (float)MemoryUncertaintyAgeTicks);
        return NoPressureEvidenceUncertainty01
               + (1f - NoPressureEvidenceUncertainty01) * age;
    }

    /// <summary>How much of the body turn the arrival time allows, 0 (not at all) to 1 (done already).</summary>
    private static float OrientationFeasibility01(in FootballerObservation obs, Vector2 desiredFacingXZ, float seconds)
    {
        Vector2 current = SafeNormalize(obs.SelfFacingXZ, Vector2.UnitX);
        float dot = Math.Clamp(Vector2.Dot(current, desiredFacingXZ), -1f, 1f);
        float angle = MathF.Acos(dot);
        if (angle < 1e-3f) return 1f;

        float speed = new Vector2(obs.SelfVelocity.X, obs.SelfVelocity.Z).Length();
        float speedRatio = obs.SelfAttributes.MaxSprintSpeed > 1e-3f
            ? Math.Clamp(speed / obs.SelfAttributes.MaxSprintSpeed, 0f, 1f)
            : 0f;
        float available = obs.SelfAttributes.AgilityTurnRate * 1.25f * (1f - 0.25f * speedRatio) * MathF.Max(0f, seconds);
        if (available <= 1e-4f) return 0f;
        return Clamp01(available / angle);
    }

    // ---------------------------------------------------------------------------------------------
    // Next action.
    // ---------------------------------------------------------------------------------------------

    private ReceptionNextAction ChooseNextAction(
        in FootballerObservation obs,
        Vector2 meetingPointXZ,
        in ReceptionValueTerms terms,
        out Vector2 targetXZ)
    {
        Vector2 opponentGoalXZ = new(obs.AttackingDirectionX * _pitch.HalfLength, 0f);

        // Batch 4.2: a OneTwo wall-pass receiver opens his body straight toward ReturnXZ so his
        // first touch or one-touch layoff is aligned with the return lane before the ball arrives.
        if (obs.Combination.IsReceiver && obs.Combination.Kind == CombinationKind.OneTwo)
        {
            targetXZ = obs.Combination.ReturnXZ;
            return ReceptionNextAction.Pass;
        }

        if (terms.ShootingChance01 >= ShotChanceThreshold)
        {
            targetXZ = opponentGoalXZ;
            return ReceptionNextAction.Shot;
        }

        float projection = meetingPointXZ.X * obs.AttackingDirectionX;
        if (projection >= CrossMinProjMeters &&
            MathF.Abs(meetingPointXZ.Y) >= CrossMinAbsZMeters &&
            TryFindBoxMate(obs, out Vector2 boxMateXZ))
        {
            targetXZ = boxMateXZ;
            return ReceptionNextAction.Cross;
        }

        if (terms.NextOptions01 >= NextOptionMinimum01 && TryFindForwardMate(obs, out Vector2 mateXZ))
        {
            targetXZ = mateXZ;
            return ReceptionNextAction.Pass;
        }

        targetXZ = opponentGoalXZ;
        return ReceptionNextAction.None;
    }

    /// <summary>
    /// The deepest team-mate inside the opponent's box: the cross target. "Deepest" rather than nearest
    /// to a chosen point because the question is where the delivery should go, not how far the pass is.
    /// </summary>
    private bool TryFindBoxMate(in FootballerObservation obs, out Vector2 mateXZ)
    {
        mateXZ = default;
        float attackDir = obs.AttackingDirectionX;
        float boxDepth = _pitch.HalfLength - CrossTargetDepthMeters;
        float bestProjection = float.MinValue;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;

            float projection = mate.EstimatedPosition.X * attackDir;
            if (projection < boxDepth) continue;
            if (MathF.Abs(mate.EstimatedPosition.Z) > CrossBoxHalfWidthMeters) continue;
            if (projection <= bestProjection) continue;

            bestProjection = projection;
            mateXZ = new Vector2(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        }

        return bestProjection > float.MinValue;
    }

    /// <summary>
    /// The most advanced visible team-mate: what a prepared pass should point at. Choosing the deepest
    /// option (rather than the nearest) is what makes "prepare pass" open the body up the pitch instead
    /// of squaring it to whoever happens to stand beside the receiver.
    /// </summary>
    private bool TryFindForwardMate(in FootballerObservation obs, out Vector2 mateXZ)
    {
        mateXZ = default;
        float attackDir = obs.AttackingDirectionX;
        float bestProjection = float.MinValue;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            if (mate.Role == TacticalRole.Goalkeeper) continue;

            float projection = mate.EstimatedPosition.X * attackDir;
            if (projection <= bestProjection) continue;

            bestProjection = projection;
            mateXZ = new Vector2(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        }

        return bestProjection > float.MinValue;
    }

    // ---------------------------------------------------------------------------------------------
    // Small helpers.
    // ---------------------------------------------------------------------------------------------

    private Vector2 ClampToPitch(Vector2 point) => new(
        Math.Clamp(point.X, -_pitch.HalfLength + 1f, _pitch.HalfLength - 1f),
        Math.Clamp(point.Y, -_pitch.HalfWidth + 1f, _pitch.HalfWidth - 1f));

    /// <summary>
    /// AUD-P4: bounds a body-offset meeting point to <see cref="MaxTrajectoryOffsetMeters"/> from the
    /// ball's predicted trajectory sample (<see cref="_meetingSampleXZ"/>), clamping the offset along its
    /// own direction so the touch keeps its side/escape intent while the contact point stays inside the
    /// receiving reach. The arithmetic behind the bound is documented on
    /// <see cref="MaxTrajectoryOffsetMeters"/>.
    ///
    /// <para>Kill and Shield meet the sample itself, so the clamp is a no-op for them (and keeps that
    /// exactness if a later option is given a tiny offset). StrideTouch is exempt on purpose: its lead is
    /// a forward touch on the ball's own path, bounded by <see cref="StrideLeadMeters"/> instead.</para>
    /// </summary>
    private Vector2 ClampToTrajectory(ReceptionTouchKind kind, Vector2 meetingPointXZ)
    {
        if (kind == ReceptionTouchKind.StrideTouch) return meetingPointXZ;

        Vector2 offset = meetingPointXZ - _meetingSampleXZ;
        float length = offset.Length();
        if (!float.IsFinite(length) || length <= MaxTrajectoryOffsetMeters) return meetingPointXZ;

        return _meetingSampleXZ + offset * (MaxTrajectoryOffsetMeters / length);
    }

    private static bool TryFindPlayer(
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        int playerId,
        out PerceivedEntity player)
    {
        for (int i = 0; i < visiblePlayers.Count; i++)
        {
            PerceivedEntity candidate = visiblePlayers[i];
            if (candidate.PlayerId != playerId) continue;
            player = candidate;
            return true;
        }

        player = default;
        return false;
    }

    private static Vector2 AttackVector(in FootballerObservation obs) => new(obs.AttackingDirectionX, 0f);

    private static Vector2 SafeNormalize(Vector2 value, Vector2 fallback)
    {
        float length = value.Length();
        return length > 1e-4f && float.IsFinite(length) ? value / length : fallback;
    }

    private static float Clearance01(float distance, float reference) =>
        distance == float.MaxValue || !float.IsFinite(distance) ? 1f : Clamp01(distance / reference);

    private static float Clamp01(float value) => value < 0f ? 0f : value > 1f ? 1f : value;
}
