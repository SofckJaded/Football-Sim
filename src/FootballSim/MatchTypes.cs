using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Tactics;

namespace FootballSim.Core;

public enum TacticalRole
{
    Goalkeeper,
    CenterBack,
    FullBack,
    DefensiveMidfielder,
    CentralMidfielder,
    Winger,
    Striker
}

/// <summary>
/// A7.6: what kind of player this is, as a set of <b>preferences</b> on the one decision pipeline — never a
/// capability, never a second pipeline.
///
/// The role (<see cref="TacticalRole"/>) says where a player starts and which duties he may be given; the
/// archetype says what he leans toward. A playmaker and a ball winner can occupy the same central-midfield
/// slot and generate exactly the same candidates, because an archetype only moves weights (the role's
/// tendency affinities, off-ball path preference, scan attention) and never a candidate set, a sight range,
/// a reach or a contact rule. <see cref="None"/> is the neutral archetype: it applies no delta at all, so a
/// fixture that never mentions this field behaves exactly as it did before A7.6.
/// </summary>
public enum PlayerArchetype
{
    /// <summary>No archetype: the role's own tendencies and no preference delta (the pre-A7.6 player).</summary>
    None = 0,

    /// <summary>Wants the ball in the middle: progressive, risk-tolerant passing, extra scanning.</summary>
    Playmaker,

    /// <summary>Wins it back: presses higher and longer, recycles simply, stays disciplined.</summary>
    BallWinner,

    /// <summary>Steps inside from fullback: underlaps more than he overlaps, comfortable on the ball.</summary>
    InvertedFullBack,

    /// <summary>Holds the touchline: wide runs, crosses, take-ons; less shooting.</summary>
    TouchlineWinger,

    /// <summary>Attacks the half-space and the box from wide: shoots and makes inside runs, crosses less.</summary>
    InsideForward,

    /// <summary>Holds the last line and the box: pins, late arrivals, hold-up play; little dribbling.</summary>
    TargetForward,

    /// <summary>Plays high behind the line: a deeper support position and a bolder sweep race.</summary>
    SweeperKeeper
}

public enum KickIntentType
{
    None = 0,
    GroundPass,         // Pass 1: To teammate's feet (Ground)
    LoftedPass,         // Pass 1 + High Modifier: To teammate's feet (Air/Lobbed)
    ThroughPass,        // Pass 2: Into space ahead of runner (Ground)
    LobbedThroughPass,  // Pass 2 + High Modifier: Into space ahead of runner (Air/Lobbed)
    DrivenPass,         // Fast pinged pass
    Cross,              // Pass 3: Whipped aerial cross into the box
    Shot,               // Standard shot
    CurledShot,         // Shot + Finesse modifier (RB / Z): inside-foot curled shot
    ChipShot,           // Shot + Chip modifier (LB / V): lofted shot over the keeper
    TrivelaShot,        // Shot + Shield/Trivela modifier (LT / Ctrl): outside-foot curled shot
    Header,
    Clearance,
    /// <summary>Two-handed overhead throw-in from outside the touchline (Law 15, SP2).</summary>
    ThrowIn
}

/// <summary>
/// Classification of <see cref="KickIntentType"/> used by the ownership model, the execution layer
/// and match statistics. Audit F17: pass counting used to be a hand-written list that omitted
/// <see cref="KickIntentType.ThroughPass"/> and <see cref="KickIntentType.LobbedThroughPass"/>
/// entirely, so every through ball was invisible to analytics.
/// </summary>
public static class KickIntents
{
    public static bool IsPass(KickIntentType intent) => intent is
        KickIntentType.GroundPass or
        KickIntentType.LoftedPass or
        KickIntentType.ThroughPass or
        KickIntentType.LobbedThroughPass or
        KickIntentType.DrivenPass or
        KickIntentType.Cross or
        KickIntentType.ThrowIn;

    public static bool IsShot(KickIntentType intent) => intent is
        KickIntentType.Shot or
        KickIntentType.CurledShot or
        KickIntentType.ChipShot or
        KickIntentType.TrivelaShot;
}

public enum ControllerSourceType
{
    AI,
    Scripted,
    RecordedReplay,
    HumanPreMatchLocked
}

/// <summary>How a player last played the ball. Used by the rules engine to judge offside at the
/// moment the ball is played rather than when the toucher identity happens to change (audit F08).</summary>
public enum BallContactKind
{
    /// <summary>Pass, shot, cross, clearance or keeper distribution.</summary>
    Kick,
    /// <summary>Standing tackle that dispossessed an opponent.</summary>
    Tackle,
    /// <summary>First-touch control or a dribble touch.</summary>
    Collection,
    /// <summary>Goalkeeper catch or parry.</summary>
    Save
}

/// <summary>
/// Which restart put the ball back into play (audit F14). Law 11 treats restarts differently:
/// a player can receive the ball directly from a throw-in, goal kick or corner kick without being
/// offside, while a goal cannot be scored directly from an indirect free kick or a throw-in.
/// The old model carried nothing but the phase, so every restart was treated as open play.
/// </summary>
public enum RestartKind
{
    /// <summary>Open play: no restart is awaiting its first touch.</summary>
    None = 0,
    Kickoff,
    ThrowIn,
    GoalKick,
    CornerKick,
    /// <summary>A direct free kick (a foul): it can score directly and offside applies normally.</summary>
    FreeKick,
    /// <summary>An indirect free kick (an offside offence): a goal needs a second touch first.</summary>
    IndirectFreeKick,
    PenaltyKick
}

/// <summary>Law 11 semantics of each <see cref="RestartKind"/>, kept in one place (audit F14).</summary>
public static class RestartRules
{
    /// <summary>
    /// There is no offside offence when a player receives the ball directly from a throw-in, a goal
    /// kick or a corner kick (IFAB Law 11). The restarting team's receivers must therefore not be put
    /// into the offside snapshot at the restart's first touch.
    /// </summary>
    public static bool ExemptsOffside(RestartKind kind) => kind is
        RestartKind.ThrowIn or RestartKind.GoalKick or RestartKind.CornerKick;

    /// <summary>
    /// These restarts cannot score directly: the ball must be touched by another player first. That
    /// covers an indirect free kick and a throw-in. A ball that crosses the goal line from such a
    /// restart without a second touch is a goal kick (opponents' goal) or a corner kick (own goal),
    /// never a goal.
    /// </summary>
    public static bool RequiresSecondTouchBeforeGoal(RestartKind kind) => kind is
        RestartKind.IndirectFreeKick or RestartKind.ThrowIn;
}

/// <summary>
/// A play/touch of the ball, emitted by the execution layer and consumed by the rules engine in the
/// same tick. Player positions at the moment of the play are the positions the rules engine sees when
/// it consumes the event, so no separate snapshot array is carried.
/// </summary>
public readonly record struct BallContactEvent(
    int Tick,
    BallContactKind Kind,
    int PlayerId,
    TeamId Team,
    Vector3 BallPosition
)
{
    /// <summary>The kick that produced this contact (pass, shot, clearance...).</summary>
    public KickIntentType Intent { get; init; } = KickIntentType.None;

    /// <summary>
    /// The player the ball was actually played to, when the play was a planned pass (audit F01/F10).
    /// Reception assistance and the responder election use it instead of guessing from proximity.
    /// </summary>
    public int? IntendedReceiverId { get; init; }

    /// <summary>
    /// True for a <see cref="BallContactKind.Save"/> that only deflected the ball (a parry) rather
    /// than catching it. A deflection must not hand team possession to the keeper's team (F10).
    /// </summary>
    public bool IsParry { get; init; }

    /// <summary>
    /// True for a <see cref="BallContactKind.Tackle"/> that spilled/deflected the ball loose rather
    /// than winning clean control into the tackler's stride.
    /// </summary>
    public bool IsSpill { get; init; }

    /// <summary>
    /// The restart that put the ball back into play, when this touch *is* that restart's first play
    /// (audit F14). It lets the rules engine apply the Law 11 restart exemptions (no offside from a
    /// throw-in, goal kick or corner) and the no-direct-goal rule for indirect restarts, which a bare
    /// contact kind cannot express. <see cref="RestartKind.None"/> for ordinary open play.
    /// </summary>
    public RestartKind RestartOrigin { get; init; } = RestartKind.None;

    /// <summary>
    /// A deliberate play: a kick, a tackle or a controlled touch. Under Law 11 an opponent's
    /// deliberate play removes a previously offside attacker's restriction, whereas a save - a
    /// reaction, not a deliberate play - does not (audit F14).
    /// </summary>
    public bool IsDeliberatePlay => Kind is BallContactKind.Kick or BallContactKind.Tackle or BallContactKind.Collection;

    /// <summary>
    /// A keeper catch/parry. It is a "deliberate save", which by law does **not** reset offside.
    /// </summary>
    public bool IsSaveOrDeflection => Kind == BallContactKind.Save;
}

/// <summary>
/// How the ball was last put into play (A6.6): the contact kind, the kick that produced it and who
/// made it. It exists because one law cannot be decided from "the ball's last toucher" alone — Law 12
/// distinguishes a ball <b>deliberately kicked</b> to the goalkeeper from one that merely deflected off
/// a team-mate, and the goalkeeper's own release from anybody else's play.
///
/// The fact is public play information, exactly like <see cref="Physics.BallState.LastTouchedByTeam"/>: every
/// player saw the pass. It is therefore safe to publish in an observation, where it must not be confused
/// with the ownership model (which is about who <i>has</i> the ball).
/// </summary>
/// <param name="Kind">The contact that played it.</param>
/// <param name="Intent">The kick, when <paramref name="Kind"/> is <see cref="BallContactKind.Kick"/>.</param>
/// <param name="PlayerId">Who played it; null when the play is unknown (a restart setup, a seeded ball).</param>
/// <param name="Team">That player's team.</param>
public readonly record struct BallLastPlay(
    BallContactKind Kind,
    KickIntentType Intent,
    int? PlayerId,
    TeamId? Team)
{
    /// <summary>
    /// No play is recorded: a restart has reset the ball, or a fixture seeded one. Every law that reads
    /// this must treat "unknown" as unconstrained rather than guessing a play.
    /// </summary>
    public static BallLastPlay None => new(BallContactKind.Kick, KickIntentType.None, null, null);

    /// <summary>True when a real contact is recorded here.</summary>
    public bool IsKnown => PlayerId.HasValue;

    /// <summary>
    /// True when the play was a deliberate kick, i.e. the thing Law 12's back-pass clause names. A header
    /// is a deliberate play but not a kick, and a control touch or a tackle is neither, so neither is covered
    /// by that clause. A throw-in is executed as a kick contact in this engine, so it is covered here too.
    /// </summary>
    public bool IsDeliberateKick =>
        Kind == BallContactKind.Kick && Intent != KickIntentType.Header;

    /// <summary>
    /// True when the ball was punched clear rather than caught or parried (A6.5b/M4). A punch is a
    /// <see cref="BallContactKind.Save"/> with <c>IsParry</c>, so <see cref="Kind"/> alone cannot tell it
    /// apart from a dive parry — and the two need different laws: the keeper may gather his own parry, but a
    /// punch is a release into play with nobody having touched it since.
    /// </summary>
    public bool PunchedClearance { get; init; }

    /// <summary>
    /// True when this play was the keeper's own release — a kick, a throw, a clearance or a punched
    /// clearance — so nobody has touched the ball since he put it into play (M4). Deliberately <b>not</b>
    /// <see cref="IsDeliberateKick"/>: a punch must bar his hands without becoming a Law 11 deliberate play,
    /// and a parry must bar nothing at all.
    /// </summary>
    public bool IsOwnRelease =>
        (Kind == BallContactKind.Kick && Intent != KickIntentType.Header) || PunchedClearance;
}

/// <summary>
/// Why the execution layer refused to play the ball for a player who asked to (audit F17).
/// </summary>
public enum ContactRejectionReason
{
    /// <summary>The contact was executed (or nothing was requested).</summary>
    None = 0,
    /// <summary>The ball was outside the physical reach for this player's current action.</summary>
    OutOfReach,
    /// <summary>The ball was above the reachable height (no jump/header, or above it).</summary>
    BallTooHigh,
    /// <summary>The player's body was facing away from the ball and could not play it.</summary>
    FacingAway,
    /// <summary>Kick/tackle recovery: this player was not allowed to play the ball yet.</summary>
    InRecovery,
    /// <summary>In reach, but another player won the single-contact arbitration for this tick.</summary>
    LostArbitration,
    /// <summary>The ball is held by a goalkeeper and only the holder may release it.</summary>
    BallHeld,
    /// <summary>A foul triggered a restart, so the pending contact was cancelled.</summary>
    RestartTriggered,
    /// <summary>An in-reach standing tackle lost the 1v1 duel against a controlled carrier and missed the lunge.</summary>
    TackleMissed
}

/// <summary>
/// One player's requested ball contact this tick and whether execution actually played the ball.
/// Statistics and input buffers consume this instead of assuming a proposed command happened
/// (audit F17). Contacts the execution layer made without a request (a plain first touch) are not
/// recorded here, only players who asked to kick or tackle.
/// </summary>
public readonly record struct BallContactAttempt(
    int Tick,
    int PlayerId,
    TeamId Team,
    KickIntentType Intent,
    bool WantedTackle,
    bool Executed,
    ContactRejectionReason Reason
)
{
    public bool WantedKick => Intent != KickIntentType.None;
    public bool WantedContact => WantedKick || WantedTackle;
}

/// <summary>
/// A7.3/A7.4: the touch a receiver has decided to take before the ball arrives.
///
/// It lives beside <see cref="FootballerCommand"/> rather than in the planner because it is the one
/// piece of the reception plan that crosses the command boundary: the command carries it as a
/// <see cref="ReceptionIntent"/>, and execution decides what a <i>legal</i> contact does differently
/// because of it. The kind never decides <i>whether</i> a contact happens.
/// </summary>
public enum ReceptionTouchKind
{
    /// <summary>No plan (the neutral default of a fixture or a non-receiver).</summary>
    None = 0,

    /// <summary>Kill it: meet the ball slowly and stop it, body already open toward the next action.</summary>
    Kill,

    /// <summary>Open the body: meet the ball on the half-turn so the first touch can go up the pitch.</summary>
    OpenBody,

    /// <summary>Stride touch: keep the run going and touch the ball into the space ahead.</summary>
    StrideTouch,

    /// <summary>Shield it: get the body between the ball and the believed presser.</summary>
    Shield,

    /// <summary>Escape pressure: touch the ball away from the believed presser into the larger space.</summary>
    EscapePressure
}

/// <summary>
/// A7.4: the reception intent a command carries — "if this body gets a <i>legal</i> touch on that ball,
/// make it this touch".
///
/// <b>The intent never buys a contact.</b> Reach, contact height, body orientation, recovery and the
/// contact arbitration are decided exactly as before (<c>BallContactRules</c> plus the execution
/// layer's own arbitration); a plan to meet a ball the body cannot reach does nothing at all. What the
/// intent may change is what a contact that <i>did</i> happen does to the ball: how much of the
/// incoming pace is kept and which way the touch sends it, realised in proportion to the receiver's own
/// first-touch quality, so a bad touch still cannot be made good by intending it
/// (<see cref="Locomotion.ReceptionTouchModel"/>).
///
/// The neutral value is <see cref="None"/>, so the locked human, training drills, replay and every
/// fixture keep the pre-A7.4 cushion bit for bit.
/// </summary>
public readonly record struct ReceptionIntent(ReceptionTouchKind TouchKind)
{
    /// <summary>The neutral intent: no planned touch, the exact pre-A7.4 first-touch cushion.</summary>
    public static ReceptionIntent None => default;

    /// <summary>
    /// A7.5: the point the receiver's flight estimate said the ball would be when he met it — his own
    /// <b>anticipation</b>, not a fact. Execution compares it with where the ball actually is at the contact;
    /// a contact somewhere else means the plan was built on a wrong guess, and the rehearsed touch is only
    /// partly realisable (<see cref="Locomotion.ReceptionTouchModel.AnticipationToleranceMeters"/>). Only
    /// meaningful when <see cref="IsPlanned"/>. It is the planner's belief carried on the command, never a
    /// second trajectory estimate.
    /// </summary>
    public Vector2 MeetingPointXZ { get; init; }

    /// <summary>True when a real touch was planned (and execution may shape a legal contact with it).</summary>
    public bool IsPlanned => TouchKind != ReceptionTouchKind.None;

    /// <summary>Compact text form for the execution diagnostic, the inspector or a trace.</summary>
    public string Describe() => IsPlanned ? TouchKind.ToString() : "none";
}

/// <summary>
/// Physical on-ball dribble modifier or one-shot beat-your-man move shared by AI and human controllers.
/// </summary>
public enum DribbleKind
{
    /// <summary>Standard jog/sprint dribble.</summary>
    None = 0,
    /// <summary>Held modifier: tight 0.30 m ball lead, agile pivots, and bonus tackle resistance.</summary>
    CloseControl,
    /// <summary>One-shot: 1.7–2.3 m push ahead into open grass with a brief sprint speed unlock.</summary>
    KnockOn,
    /// <summary>One-shot: sell left (0.16–0.20 s), then explosive exit right (or steered direction).</summary>
    BodyFeintLeft,
    /// <summary>One-shot: sell right (0.16–0.20 s), then explosive exit left (or steered direction).</summary>
    BodyFeintRight,
    /// <summary>One-shot: sharp brake + 135–180 deg drag-back behind the current travel line.</summary>
    CutBack
}

/// <summary>Live execution phase of an active dribble move or body feint on <c>FootballerState</c>.</summary>
public enum DribbleFeintPhase
{
    None = 0,
    Sell,
    Exit
}

/// <summary>
/// Command-boundary dribble intent: held <see cref="DribbleKind.CloseControl"/> or a one-shot move with
/// an optional exit direction in XZ. Defaults to <see cref="None"/>.
/// </summary>
public readonly record struct DribbleIntent(
    DribbleKind Kind,
    Vector2 ExitDirectionXZ)
{
    public static DribbleIntent None => default;

    public bool IsOneShotMove => Kind is DribbleKind.KnockOn
        or DribbleKind.BodyFeintLeft
        or DribbleKind.BodyFeintRight
        or DribbleKind.CutBack;
}

public readonly record struct FootballerCommand(
    Vector2 DesiredMoveDirectionXZ,
    Vector2 DesiredFacingDirectionXZ,
    bool Sprint,
    bool ShieldBall,
    bool RequestTackle,
    bool RequestJumpHeader,
    bool RequestKeeperDive,
    Vector3 KeeperDiveDirection,
    KickIntentType KickType,
    Vector3 KickAimDirectionXZ,
    float KickPower01,
    float RequestedCurveSpin
)
{
    /// <summary>
    /// Player this kick is meant for when <see cref="KickType"/> is a pass. Null for shots,
    /// clearances and unplanned kicks. Carried into the contact event so reception and possession
    /// no longer have to infer the receiver from "whoever is nearest" (audit F10/F11).
    /// </summary>
    public int? IntendedReceiverId { get; init; }

    /// <summary>
    /// A7.4: the touch this player planned for an arriving ball (A7.3's plan, published on the command
    /// boundary). Defaults to <see cref="ReceptionIntent.None"/>, which is the exact pre-A7.4 execution
    /// path — the command is a readonly record struct, so no existing call site had to change.
    /// </summary>
    public ReceptionIntent ReceptionIntent { get; init; } = ReceptionIntent.None;

    /// <summary>
    /// Physical dribble modifier or one-shot feint/knock-on/cut-back move. Neutral default
    /// (<see cref="DribbleIntent.None"/>) preserves all existing call sites.
    /// </summary>
    public DribbleIntent DribbleIntent { get; init; } = DribbleIntent.None;

    public static FootballerCommand Idle => new(
        Vector2.Zero, new Vector2(1f, 0f), false, false, false, false, false,
        Vector3.Zero, KickIntentType.None, new Vector3(1f, 0f, 0f), 0f, 0f);
}

/// <summary>
/// Who actually has the ball, separated from "who last touched it" (audit F10). The old model used
/// <see cref="BallState.LastTouchedByTeam"/> for both, so a deflection, an unreachable clearance or a
/// keeper parry could be read as sustained possession.
/// </summary>
public enum BallControlState
{
    /// <summary>Nobody controls the ball; it is rolling, bouncing or in flight without a planned receiver.</summary>
    Loose,
    /// <summary>A player has the ball at their feet (dribble touch / first-touch control).</summary>
    Controlled,
    /// <summary>A planned pass is travelling toward a teammate.</summary>
    InFlightPass,
    /// <summary>Goalkeeper has caught or parried the ball and currently holds it.</summary>
    KeeperHeld
}

/// <summary>Snapshot of the authoritative ball-ownership model, refreshed every live tick.</summary>
public readonly record struct BallPossessionSnapshot(
    BallControlState State,
    TeamId? PossessionTeam,
    int? ControllingPlayerId,
    int? IntendedReceiverId
)
{
    public static BallPossessionSnapshot Loose => new(BallControlState.Loose, null, null, null);

    public bool IsControlledBy(TeamId team) =>
        State is BallControlState.Controlled or BallControlState.KeeperHeld && PossessionTeam == team;
}

/// <summary>
/// What the execution layer needs to know to apply (or refuse) reception assistance this tick.
/// </summary>
public readonly record struct ReceptionAssistContext(
    BallControlState ControlState,
    int? IntendedReceiverId,
    int? HumanPlayerId
);

public readonly record struct PerceivedEntity(
    int PlayerId,
    TeamId Team,
    TacticalRole Role,
    Vector3 EstimatedPosition,
    Vector3 EstimatedVelocity,
    float Confidence01
)
{
    /// <summary>
    /// Ticks since this entity was actually observed (A2.2). 0 means the estimate comes from this tick's
    /// observation; a positive value means it is a prediction from memory and its position is where the
    /// entity is *expected* to be, not where it is.
    /// </summary>
    public int ObservedAgeTicks { get; init; }

    /// <summary>
    /// Positional uncertainty introduced by that age, in metres (A2.2). Zero for a fresh observation.
    /// A scorer may widen its tolerance by this instead of pretending a stale position is exact.
    /// </summary>
    public float PositionUncertaintyMeters { get; init; }

    /// <summary>
    /// What this observer believes the player is physically capable of (A2.3). Scouting knowledge or a
    /// conservative default — never the live <see cref="PlayerAttributes"/>. A scorer that estimates
    /// arrival times must go through this, which is what keeps a new attribute from becoming a leak.
    /// </summary>
    public CapabilityEstimate Capability { get; init; } = CapabilityEstimate.Generic;
}

public enum MatchPhase
{
    PreKickoff,
    FirstHalf,
    HalfTime,
    SecondHalf,
    GoalScored,
    ThrowIn,
    GoalKick,
    CornerKick,
    FreeKick,
    PenaltyKick,
    FullTime
}

/// <summary>
/// Which half is being played, tracked independently of <see cref="MatchPhase"/>.
/// Audit F05: the old code inferred the half from the phase, so every restart inside the
/// second half (throw-in, corner, goal kick, free kick, penalty, goal celebration) looked
/// like the first half and flipped attacking directions.
/// </summary>
public enum MatchPeriod
{
    FirstHalf,
    SecondHalf
}

/// <summary>
/// Fine-grained lifecycle stage of a dead-ball stoppage or post-goal sequence (Stage SP1).
/// Replaces the legacy binary world-freeze pause with live aftermath, real-time jogging,
/// ready setup, and committed run-up phases.
/// </summary>
public enum StoppageSubPhase
{
    /// <summary>Open live play.</summary>
    None = 0,
    /// <summary>Post-whistle / post-goal live window where the ball settles and players react/celebrate.</summary>
    Aftermath = 1,
    /// <summary>Players jog in real time toward their set-piece or kickoff anchors; skippable at any tick.</summary>
    TransitionJog = 2,
    /// <summary>Taker is at the spot, encroachment barriers are enforced, awaiting a lawful restart execution.</summary>
    Ready = 3,
    /// <summary>Brief committed approach before foot-to-ball impact on a penalty, free kick, or corner.</summary>
    RunUp = 4
}

/// <summary>
/// Controls how the simulation transitions through stoppages and goals (Stage SP1).
/// </summary>
public enum StoppageTransitionMode
{
    /// <summary>Full FIFA-style Aftermath -> TransitionJog -> Ready -> (RunUp) -> Live, skippable on demand.</summary>
    RealTimeSkippable = 0,
    /// <summary>Skips Aftermath and TransitionJog directly into Ready while enforcing all dead-ball laws.</summary>
    InstantReady = 1
}

/// <summary>
/// Controls whether a locked human player is automatically designated as their team's set-piece
/// taker or only when their role and attributes qualify (Stage SP3).
/// </summary>
public enum HumanSetPiecePreference
{
    /// <summary>Use normal specialist selection (human takes set pieces when their role/attributes win).</summary>
    RoleAppropriate = 0,
    /// <summary>Automatically designate the locked human for team set pieces (excluding GK goal kicks unless human is GK).</summary>
    AlwaysTakeTeamSetPieces = 1,
    /// <summary>Avoid auto-designating the locked human unless no other eligible active teammate exists.</summary>
    NeverAutoTake = 2
}

/// <summary>
/// Distinguishes why a player is authoritatively holding the ball (Stage SP2) so goalkeeper-hand
/// timers and rules never collide with an overhead throw-in hold.
/// </summary>
public enum BallHoldKind
{
    None = 0,
    /// <summary>Goalkeeper holding a caught ball in their hands inside the penalty area.</summary>
    KeeperHands = 1,
    /// <summary>Throw-in taker holding the ball overhead outside the touchline awaiting release.</summary>
    ThrowInOverhead = 2
}

/// <summary>
/// Lightweight authoritative snapshot of the active restart and double-touch state passed into
/// <see cref="Locomotion.FootballerExecutionSystem"/> each tick (Stage SP2).
/// </summary>
public readonly record struct RestartExecutionContext(
    StoppageSubPhase SubPhase,
    RestartKind ActiveRestart,
    int? DesignatedTakerId,
    TeamId RestartTeam,
    Vector3 RestartSpot,
    int? DoubleTouchRestrictedPlayerId,
    float DoubleTouchSelfExclusionTimer = 0f,
    float HomeAttackDirX = 1f)
{
    public static RestartExecutionContext OpenPlay => new(
        StoppageSubPhase.None,
        RestartKind.None,
        null,
        TeamId.Home,
        Vector3.Zero,
        null,
        0f,
        1f);

    public bool IsDeadBall => SubPhase != StoppageSubPhase.None;
}
