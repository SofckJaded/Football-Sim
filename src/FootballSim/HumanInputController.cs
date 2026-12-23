using System;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;

namespace FootballSim.Input;

/// <summary>Directed teammate off-ball request issued by a FIFA LB/RB tap.</summary>
public enum HumanTeammateDirectiveKind : byte
{
    None = 0,
    /// <summary>LB / L1 tap: trigger the aimed teammate to sprint forward into depth.</summary>
    SendRun = 1,
    /// <summary>RB / R1 tap: call the aimed teammate short toward the carrier for support.</summary>
    CallShort = 2
}

/// <summary>Kind of off-ball pass requested by the locked human player.</summary>
public enum HumanPassCallKind : byte
{
    None = 0,
    Ground = 1,
    Through = 2,
    Lofted = 3
}

/// <summary>
/// Per-match communication state shared between the locked human controller and the
/// AI controllers of the same engine. Owning it on the match (instead of in statics)
/// keeps independent matches isolated for deterministic replays (audit F19).
/// </summary>
public sealed class MatchCommunicationContext
{
    /// <param name="ai">
    /// The match's validated AI configuration (A9.2). Null — standalone fixtures and drills — leaves every
    /// ablation channel at its shipped default, which keeps an unconfigured context behaving exactly as before.
    /// </param>
    public MatchCommunicationContext(AI.AiRuntimeConfig? ai = null)
    {
        Runs = new AI.RunAdvertisementBoard(ai?.EnableRunCoordination != false);
    }

    public int? HumanCallForPassPlayerId { get; private set; }
    public float HumanCallForPassTimer { get; private set; }
    public HumanPassCallKind HumanCallKind { get; private set; }
    public bool HumanCalledThroughBall => HumanCallKind == HumanPassCallKind.Through;

    /// <summary>
    /// The team whose player asked for the ball. A call is a team instruction: an opponent's call must
    /// never change this team's release timing (audit: a home call bypassed the away carrier's delay).
    /// </summary>
    public TeamId? HumanCallForPassTeam { get; private set; }

    /// <summary>Team that issued the active human teammate directive (LB Send Run / RB Call Short).</summary>
    public TeamId? HumanDirectiveTeam { get; private set; }
    /// <summary>Teammate id targeted by the active human directive.</summary>
    public int? HumanDirectiveTargetPlayerId { get; private set; }
    /// <summary>Active human teammate directive kind.</summary>
    public HumanTeammateDirectiveKind HumanDirectiveKind { get; private set; }
    /// <summary>Remaining lifetime in seconds of the active human teammate directive.</summary>
    public float HumanDirectiveTimer { get; private set; }

    /// <summary>Pending locked-human request to take the active set piece (Stage SP3).</summary>
    public int? PendingTakeSetPiecePlayerId { get; private set; }

    /// <summary>
    /// The team's run advertisement board (A5.3). One channel, extended rather than duplicated: the same
    /// match-owned object that carries the human's call for the pass now carries the AI's announcements of
    /// where its runners have committed to meet the ball, with the communication delay the plan asks for.
    /// </summary>
    public AI.RunAdvertisementBoard Runs { get; }

    /// <summary>
    /// The teams' call boards (A7.2). The same match-owned communication object carries the human's call
    /// for the pass, the AI's run advertisements and now the AI's shouted instructions, with the
    /// communication delay the plan asks for. One channel, extended — never a second one.
    /// </summary>
    public AI.TeamCallBoard Calls { get; } = new();

    /// <summary>
    /// The teams' combination board (A8.1). The same match-owned communication object that carries the
    /// human's call, A5.3's run advertisements and A7.2's calls now carries the bounded one-two and
    /// third-player contracts with their own delay and expiry. Again one channel, extended — never a
    /// second one; the plan names <c>CombinationCoordinator</c> as the module that owns the contracts.
    /// </summary>
    public AI.CombinationCoordinator Combinations { get; } = new();

    /// <summary>
    /// The teams' short-trap board (A8.4). The same match-owned object that carries the human's call, A5.3's run
    /// advertisements, A7.2's calls and A8.1's contracts now carries the bounded trap a team commits to when its
    /// shared picture shows an opponent carrier pinned on a line. One channel, extended — never a second one.
    /// </summary>
    public AI.TrapCoordinator Traps { get; } = new();

    /// <summary>
    /// The match's restart-routine board (A8.5). The same match-owned object that carries the human's call,
    /// A5.3's run advertisements, A7.2's calls, A8.1's contracts and A8.4's traps now carries the small library of
    /// legal restart routines: which option the restarting team plays, and which team-mates are its taker, support
    /// and target. One channel, extended — never a second one.
    /// </summary>
    public AI.RestartCoordinator Restarts { get; } = new();

    public bool HasActiveCall => HumanCallForPassPlayerId.HasValue && HumanCallForPassTimer > 0f;

    /// <summary>True when the active call came from <paramref name="team"/>, i.e. is this team's own shout.</summary>
    public bool IsActiveCallFor(TeamId team) => HasActiveCall && HumanCallForPassTeam == team;

    public void RaiseCallForPass(TeamId team, int playerId, float durationSeconds, bool throughBall) =>
        RaiseCallForPass(team, playerId, durationSeconds,
            throughBall ? HumanPassCallKind.Through : HumanPassCallKind.Ground);

    public void RaiseCallForPass(TeamId team, int playerId, float durationSeconds, HumanPassCallKind kind)
    {
        HumanCallForPassTeam = team;
        HumanCallForPassPlayerId = playerId;
        HumanCallForPassTimer = MathF.Max(0f, durationSeconds);
        HumanCallKind = kind;
    }

    public void TickCallForPassTimer(float dt)
    {
        if (HumanCallForPassTimer <= 0f) return;
        HumanCallForPassTimer = MathF.Max(0f, HumanCallForPassTimer - dt);
        if (HumanCallForPassTimer <= 0f) ClearCallForPass();
    }

    public void ClearCallForPass()
    {
        HumanCallForPassPlayerId = null;
        HumanCallForPassTimer = 0f;
        HumanCallKind = HumanPassCallKind.None;
        HumanCallForPassTeam = null;
    }

    /// <summary>Queues an in-match opt-in request for <paramref name="playerId"/> to take the active set piece (Stage SP3).</summary>
    public void RequestTakeSetPiece(int playerId)
    {
        if (playerId > 0)
            PendingTakeSetPiecePlayerId = playerId;
    }

    /// <summary>Consumes a pending take-set-piece request once, if any.</summary>
    public bool TryConsumeTakeSetPieceRequest(out int playerId)
    {
        if (PendingTakeSetPiecePlayerId is int id)
        {
            PendingTakeSetPiecePlayerId = null;
            playerId = id;
            return true;
        }
        playerId = 0;
        return false;
    }

    /// <summary>Clears any unconsumed take-set-piece request.</summary>
    public void ClearTakeSetPieceRequest()
    {
        PendingTakeSetPiecePlayerId = null;
    }

    public bool HasActiveDirectiveFor(TeamId team, int playerId, out HumanTeammateDirectiveKind kind)
    {
        if (HumanDirectiveTimer > 0f &&
            HumanDirectiveTeam == team &&
            HumanDirectiveTargetPlayerId == playerId &&
            HumanDirectiveKind != HumanTeammateDirectiveKind.None)
        {
            kind = HumanDirectiveKind;
            return true;
        }

        kind = HumanTeammateDirectiveKind.None;
        return false;
    }

    public void IssueTeammateDirective(
        TeamId team,
        int targetPlayerId,
        HumanTeammateDirectiveKind kind,
        float durationSeconds = 3.0f)
    {
        if (kind == HumanTeammateDirectiveKind.None || targetPlayerId <= 0 || durationSeconds <= 0f)
        {
            ClearTeammateDirective();
            return;
        }

        HumanDirectiveTeam = team;
        HumanDirectiveTargetPlayerId = targetPlayerId;
        HumanDirectiveKind = kind;
        HumanDirectiveTimer = durationSeconds;
    }

    public void TickDirectiveTimer(float dt)
    {
        if (HumanDirectiveTimer <= 0f) return;
        HumanDirectiveTimer = MathF.Max(0f, HumanDirectiveTimer - dt);
        if (HumanDirectiveTimer <= 0f) ClearTeammateDirective();
    }

    public void ClearTeammateDirective()
    {
        HumanDirectiveTeam = null;
        HumanDirectiveTargetPlayerId = null;
        HumanDirectiveKind = HumanTeammateDirectiveKind.None;
        HumanDirectiveTimer = 0f;
    }
}

public sealed partial class HumanInputController : IFootballerController
{
    private const float MaxReceivableSpeed = 8.0f;

    public int LockedPlayerId { get; }
    public bool IsSpectatorMode { get; private set; }

    private readonly PassPlanner _passPlanner = new(new PitchDimensions());

    /// <summary>
    /// Pitch the input's own reach predictions assume. It mirrors the planner above: the match is played
    /// on the standard pitch, and a custom one would need the engine to hand the input the same instance.
    /// </summary>
    private readonly PitchDimensions _pitch = new();

    public Vector2 MoveStickXZ { get; set; }

    /// <summary>
    /// World-space pitch point under the mouse cursor, supplied by the Godot layer while the mouse is
    /// the active aim device (audit F16). Null when aiming with movement.
    /// </summary>
    public Vector2? AimPointXZ { get; set; }

    /// <summary>Chip-shot modifier held (dedicated V key or legacy test flag; LB also chips).</summary>
    public bool ChipShotHeld { get; set; }

    /// <summary>Close-control / technical dribble modifier held (RB / Z — FIFA Classic R1).</summary>
    public bool CloseControlHeld { get; set; }

    /// <summary>
    /// FIFA Classic LB / L1 (Q / Alt) trigger modifier:
    /// + Shoot = Chip Shot, + Through = Lobbed Through Pass, + Pass = Give-and-Go (One-Two),
    /// + Cross = Early/Lofted Cross, Tap on ball = Send Teammate Run.
    /// </summary>
    public bool TriggerModifierHeld { get; set; }

    /// <summary>
    /// FIFA Classic RB / R1 (Z) finesse/driven modifier:
    /// + Shoot = Finesse (Curled) Shot, + Pass = Driven Ground Pass, + Through = Threaded Through Pass,
    /// + Cross = Low Driven Cross, Hold on ball = Close Control Dribble, Tap on ball = Call Teammate Short.
    /// </summary>
    public bool FinesseModifierHeld { get; set; }

    public bool SprintHeld { get; set; }
    public bool ShieldHeld { get; set; }
    /// <summary>Alias for <see cref="TriggerModifierHeld"/> (LB / L1 lob &amp; chip modifier).</summary>
    public bool HighModifierHeld { get => TriggerModifierHeld; set => TriggerModifierHeld = value; }
    /// <summary>Alias for <see cref="FinesseModifierHeld"/> (RB / R1 finesse/curve modifier).</summary>
    public bool CurveModifierHeld { get => FinesseModifierHeld; set => FinesseModifierHeld = value; }
    public float ChargedPower01 { get; set; } = 0.0f;
    public KickIntentType ChargingIntent { get; private set; } = KickIntentType.None;

    // Compatibility properties for unit tests
    private bool _immediateKickRequested;
    private bool _immediateTackleRequested;

    public bool PassPressed
    {
        get => _bufferedKick == KickIntentType.GroundPass;
        set
        {
            if (value)
            {
                _chargeDurationSeconds = 0.5f;
                ReleaseChargedKick(KickIntentType.GroundPass, 0.55f);
                _immediateKickRequested = true;
            }
        }
    }

    public bool ThroughLobPressed
    {
        get => _bufferedKick == KickIntentType.ThroughPass;
        set
        {
            if (value)
            {
                _chargeDurationSeconds = 0.5f;
                ReleaseChargedKick(KickIntentType.ThroughPass, 0.65f);
                _immediateKickRequested = true;
            }
        }
    }

    public bool ShootPressed
    {
        get => _bufferedKick is KickIntentType.Shot or KickIntentType.CurledShot
            or KickIntentType.ChipShot or KickIntentType.TrivelaShot;
        set
        {
            if (value)
            {
                _chargeDurationSeconds = 0.5f;
                ReleaseChargedKick(KickIntentType.Shot, 0.70f);
                _immediateKickRequested = true;
            }
        }
    }

    public bool TacklePressed
    {
        get => _bufferedTackleTimer > 0f;
        set
        {
            if (value)
            {
                QueueTackle();
                _immediateTackleRequested = true;
            }
        }
    }

    private KickIntentType _bufferedKick = KickIntentType.None;
    private float _bufferedPower01 = 0.55f;
    private float _bufferedKickTimer;
    private float _chargeDurationSeconds;
    private Vector2 _bufferedAimDirectionXZ;
    private float _bufferedTackleTimer;
    private DribbleKind _bufferedDribbleMove = DribbleKind.None;
    private Vector2 _bufferedDribbleExitDirXZ;
    private float _bufferedDribbleTimer;
    private bool _bufferedAutoFeint;
    private int _lastPassTick = int.MinValue;
    private int _lastPassReceiverId;
    private bool _bufferedThreadedThrough;
    private bool _bufferedCrossVariant;
    private bool _bufferedOneTwo;
    private HumanTeammateDirectiveKind _pendingTeammateDirective = HumanTeammateDirectiveKind.None;

    /// <summary>
    /// Match-owned communication state. Audit F19: this used to be static, so one
    /// match could raise or clear the call of a different, live match.
    /// </summary>
    public MatchCommunicationContext Communication { get; }

    public Vector2 LastResolvedAimDirectionXZ { get; private set; } = new(1f, 0f);

    /// <summary>Last observed body facing of the locked player in XZ (used to orient FIFA right-stick flicks).</summary>
    public Vector2 LastSelfFacingXZ { get; private set; } = new(1f, 0f);

    /// <summary>True when a one-shot dribble move/feint is buffered waiting for ball contact.</summary>
    public bool HasBufferedDribbleMove => _bufferedDribbleTimer > 0f && (_bufferedDribbleMove != DribbleKind.None || _bufferedAutoFeint);

    /// <summary>
    /// True when the locked player is in control of the ball this tick (their team has it and it is
    /// inside striking reach). Used to make the shared gamepad X button mean Cross with the ball and
    /// Tackle without it.
    /// </summary>
    public bool HasBallAtFeet { get; private set; }

    /// <summary>
    /// True when the locked player's team currently has possession (or an own-team restart is ready).
    /// Used so the shared gamepad X button calls for a lofted pass off the ball instead of tackling.
    /// </summary>
    public bool TeamHasPossession { get; private set; }

    public HumanInputController(int preMatchDesignatedPlayerId, MatchCommunicationContext? communication = null)
    {
        LockedPlayerId = preMatchDesignatedPlayerId;
        Communication = communication ?? new MatchCommunicationContext();
    }

    public ControllerSourceType SourceType => ControllerSourceType.HumanPreMatchLocked;

    public void NotifyPlayerUnavailableForMatch() => IsSpectatorMode = true;

    public void UpdateButtonCharge(KickIntentType baseIntent, float dt)
    {
        // Audit F16: one charge at a time. Holding a second kick button used to switch the intent
        // and reset the timer every frame, so releasing either one fired with the other's charge.
        if (ChargingIntent != KickIntentType.None && ChargingIntent != baseIntent)
            return;

        if (ChargingIntent != baseIntent)
        {
            ChargingIntent = baseIntent;
            _chargeDurationSeconds = dt;
            ChargedPower01 = 0.20f;
        }
        else
        {
            _chargeDurationSeconds += dt;
            ChargedPower01 = Math.Clamp(0.20f + _chargeDurationSeconds * 1.45f, 0.20f, 1.0f);
        }

        if (AimPointXZ.HasValue)
            _bufferedAimDirectionXZ = SimMath.SafeNormalize(AimPointXZ.Value - _lastSelfXZ, _bufferedAimDirectionXZ);
        else if (MoveStickXZ.LengthSquared() > 1e-4f)
            _bufferedAimDirectionXZ = Vector2.Normalize(MoveStickXZ);
    }

    /// <summary>Last observed self position, used only to turn a cursor world point into a direction.</summary>
    private Vector2 _lastSelfXZ;

    public void ReleaseChargedKick(KickIntentType baseIntent, float power01)
    {
        bool chipActive = TriggerModifierHeld || ChipShotHeld;
        bool finesseActive = FinesseModifierHeld;

        _bufferedThreadedThrough = false;
        _bufferedCrossVariant = false;
        _bufferedOneTwo = false;

        KickIntentType resolved = baseIntent switch
        {
            // FIFA Classic Pass (A / Space):
            // RB + A = Driven Ground Pass; LB + A = Ground Pass with Give-and-Go (One-Two); plain = Ground Pass.
            KickIntentType.GroundPass => finesseActive
                ? KickIntentType.DrivenPass
                : KickIntentType.GroundPass,

            // FIFA Classic Through Pass (Y / E):
            // LB + Y = Lobbed Through Pass; RB + Y = Threaded Through Pass (faster/deeper); plain = Through Pass.
            KickIntentType.ThroughPass => TriggerModifierHeld
                ? KickIntentType.LobbedThroughPass
                : KickIntentType.ThroughPass,

            // FIFA Classic Cross (X / C):
            // RB + X = Low Driven Cross; LB + X = High/Early Lofted Cross; plain = Whipped Cross.
            KickIntentType.Cross => finesseActive
                ? KickIntentType.DrivenPass
                : TriggerModifierHeld
                    ? KickIntentType.LoftedPass
                    : KickIntentType.Cross,

            // FIFA Classic Shot (B / F), priority: Chip (LB / V) > Finesse (RB / Z) > Trivela (LT / Ctrl) > Shot.
            KickIntentType.Shot => chipActive
                ? KickIntentType.ChipShot
                : finesseActive
                    ? KickIntentType.CurledShot
                    : ShieldHeld
                        ? KickIntentType.TrivelaShot
                        : KickIntentType.Shot,
            _ => baseIntent
        };

        if (baseIntent == KickIntentType.GroundPass && TriggerModifierHeld && !finesseActive)
            _bufferedOneTwo = true;

        if (baseIntent == KickIntentType.ThroughPass && finesseActive && !TriggerModifierHeld)
            _bufferedThreadedThrough = true;

        if (baseIntent == KickIntentType.Cross)
            _bufferedCrossVariant = true;

        if (baseIntent == KickIntentType.Shot)
        {
            // One quick tap (< 0.18s) = Grounded Low Driven Shot; Hold = Normal Rising Shot
            _bufferedPower01 = _chargeDurationSeconds < 0.18f
                ? 0.25f
                : Math.Clamp(power01, 0.48f, 0.96f);
        }
        else
        {
            // Tap (< 0.18s) = minimal power (0.20f); Hold = scales smoothly with hold time up to 0.96f
            _bufferedPower01 = _chargeDurationSeconds < 0.18f
                ? 0.20f
                : Math.Clamp(power01, 0.22f, 0.96f);
        }

        _bufferedKick = resolved;
        _bufferedKickTimer = 0.45f;
        ChargingIntent = KickIntentType.None;
        ChargedPower01 = 0f;
        _chargeDurationSeconds = 0f;
    }

    /// <summary>
    /// Releases the notch that is actually charging. Audit F16: with four kick buttons sharing one
    /// charge timer, a release that does not match the active charge must not fire (and must not
    /// steal the other button's power).
    /// </summary>
    public void ReleaseActiveCharge(KickIntentType baseIntent, float power01)
    {
        if (ChargingIntent != KickIntentType.None && ChargingIntent != baseIntent)
            return;

        ReleaseChargedKick(baseIntent, power01);
    }

    public void QueueTackle() => _bufferedTackleTimer = 0.25f;

    /// <summary>FIFA Classic LB / L1 tap: send the aimed teammate on a forward depth sprint.</summary>
    public void RequestTeammateRun() => _pendingTeammateDirective = HumanTeammateDirectiveKind.SendRun;

    /// <summary>FIFA Classic RB / R1 tap: call the aimed teammate short toward the carrier.</summary>
    public void RequestTeammateShort() => _pendingTeammateDirective = HumanTeammateDirectiveKind.CallShort;

    /// <summary>
    /// Buffers a one-shot dribble move (BodyFeintLeft/Right, CutBack, KnockOn) for 0.22 s so a
    /// slightly early right-stick flick or key press executes crisply as the ball arrives.
    /// </summary>
    public void QueueDribbleMove(DribbleKind kind, Vector2 exitDirXZ = default)
    {
        if (kind is DribbleKind.None or DribbleKind.CloseControl)
            return;

        _bufferedDribbleMove = kind;
        _bufferedDribbleExitDirXZ = exitDirXZ.LengthSquared() > 1e-4f
            ? Vector2.Normalize(exitDirXZ)
            : Vector2.Zero;
        _bufferedDribbleTimer = 0.22f;
        _bufferedAutoFeint = false;
    }

    /// <summary>
    /// Buffers a body feint whose side is resolved automatically away from the nearest perceived
    /// opponent (keyboard neutral feint tap).
    /// </summary>
    public void QueueAutoFeint()
    {
        _bufferedDribbleMove = DribbleKind.None;
        _bufferedDribbleExitDirXZ = Vector2.Zero;
        _bufferedDribbleTimer = 0.22f;
        _bufferedAutoFeint = true;
    }

    /// <summary>
    /// FIFA Fake Shot / Fake Cross cancel: aborts the active kick charge and buffers a body feint
    /// (or cut-back when pulling the stick back behind facing) toward the live stick direction.
    /// Returns true if an active charge was cancelled.
    /// </summary>
    public bool CancelChargeToFeint()
    {
        if (ChargingIntent == KickIntentType.None)
            return false;

        ChargingIntent = KickIntentType.None;
        ChargedPower01 = 0f;
        _chargeDurationSeconds = 0f;
        _bufferedKick = KickIntentType.None;
        _bufferedKickTimer = 0f;

        Vector2 facing = LastSelfFacingXZ.LengthSquared() > 1e-4f
            ? Vector2.Normalize(LastSelfFacingXZ)
            : new Vector2(1f, 0f);
        if (MoveStickXZ.LengthSquared() > 0.09f)
        {
            Vector2 stickDir = Vector2.Normalize(MoveStickXZ);
            float dot = Vector2.Dot(facing, stickDir);
            if (dot < -0.50f)
            {
                QueueDribbleMove(DribbleKind.CutBack, stickDir);
                return true;
            }

            float cross = facing.X * stickDir.Y - facing.Y * stickDir.X;
            DribbleKind feintKind = cross >= 0f ? DribbleKind.BodyFeintLeft : DribbleKind.BodyFeintRight;
            QueueDribbleMove(feintKind, stickDir);
            return true;
        }

        QueueAutoFeint();
        return true;
    }

    /// <summary>
    /// Drops any held-charge or buffered kick/tackle/dribble move. Used when play restarts from a neutral state
    /// (for example a training drill reset) so a shot queued before the whistle cannot fire after it.
    /// </summary>
    public void ClearBufferedActions()
    {
        _bufferedKick = KickIntentType.None;
        _bufferedKickTimer = 0f;
        _bufferedTackleTimer = 0f;
        _bufferedDribbleMove = DribbleKind.None;
        _bufferedDribbleExitDirXZ = Vector2.Zero;
        _bufferedDribbleTimer = 0f;
        _bufferedAutoFeint = false;
        _lastPassTick = int.MinValue;
        _lastPassReceiverId = 0;
        _bufferedThreadedThrough = false;
        _bufferedCrossVariant = false;
        _bufferedOneTwo = false;
        _pendingTeammateDirective = HumanTeammateDirectiveKind.None;
        _chargeDurationSeconds = 0f;
        _bufferedAimDirectionXZ = Vector2.Zero;
        ChargingIntent = KickIntentType.None;
        ChargedPower01 = 0f;
        _immediateKickRequested = false;
        _immediateTackleRequested = false;
        PendingSkipStoppage = false;
        PendingTakeSetPieceRequest = false;
        ResetSetPieceAimState();
    }

    /// <summary>
    /// How long a refused kick/tackle stays queued for a retry. Short on purpose: the intent must
    /// survive a lost single-contact arbitration or a ball that moved a few centimetres, not fire
    /// seconds later in a completely different situation.
    /// </summary>
    public const float ContactRetryWindowSeconds = 0.22f;

    /// <summary>True while a kick press is queued and has not been played yet (audit F17).</summary>
    public bool HasBufferedKickRequest => _bufferedKick != KickIntentType.None;

    /// <summary>Kick intent currently queued for a retry, or <see cref="KickIntentType.None"/>.</summary>
    public KickIntentType BufferedKickIntent => _bufferedKick;

    /// <summary>
    /// Audit F17: <see cref="Decide"/> consumes the queued kick/tackle when it emits the command, but
    /// the execution layer can still refuse it — a rival wins the tick's single-contact arbitration,
    /// the ball rolls out of reach between decision and execution, the ball is overhead, a foul
    /// restarts play. The match feeds those outcomes back here so a refused input is retried inside a
    /// short window instead of vanishing while the player watches the ball roll past.
    /// </summary>
    public void AcknowledgeContactAttempt(in BallContactAttempt attempt)
    {
        if (attempt.Executed || attempt.PlayerId != LockedPlayerId || !attempt.WantedContact)
            return;

        // A whistle, a keeper's held ball, or a missed tackle lunge is a resolved situation; do not retry it.
        if (attempt.Reason is ContactRejectionReason.RestartTriggered
            or ContactRejectionReason.BallHeld
            or ContactRejectionReason.TackleMissed)
            return;

        if (attempt.WantedKick && _bufferedKick == KickIntentType.None)
        {
            _bufferedKick = attempt.Intent;
            _bufferedKickTimer = ContactRetryWindowSeconds;
        }

        if (attempt.WantedTackle && _bufferedTackleTimer <= 0f)
            _bufferedTackleTimer = ContactRetryWindowSeconds;
    }

    public FootballerCommand Decide(in FootballerObservation observation, float dt)
    {
        if (observation.SelfId != LockedPlayerId)
            throw new InvalidOperationException(
                $"Pre-match lock violation: HumanInputController is locked to Player #{LockedPlayerId} and cannot control Player #{observation.SelfId}.");

        if (IsSpectatorMode)
            return FootballerCommand.Idle;

        bool immediateKick = _immediateKickRequested;
        _immediateKickRequested = false;
        bool immediateTackle = _immediateTackleRequested;
        _immediateTackleRequested = false;

        _bufferedKickTimer = MathF.Max(0f, _bufferedKickTimer - dt);
        _bufferedTackleTimer = MathF.Max(0f, _bufferedTackleTimer - dt);
        _bufferedDribbleTimer = MathF.Max(0f, _bufferedDribbleTimer - dt);
        Communication.TickCallForPassTimer(dt);
        Communication.TickDirectiveTimer(dt);

        if (_bufferedKickTimer <= 0f)
        {
            _bufferedKick = KickIntentType.None;
            _bufferedThreadedThrough = false;
            _bufferedCrossVariant = false;
            _bufferedOneTwo = false;
        }
        if (_bufferedDribbleTimer <= 0f)
        {
            _bufferedDribbleMove = DribbleKind.None;
            _bufferedDribbleExitDirXZ = Vector2.Zero;
            _bufferedAutoFeint = false;
        }

        Vector2 moveDir = MoveStickXZ.LengthSquared() > 1f ? Vector2.Normalize(MoveStickXZ) : MoveStickXZ;
        Vector2 faceDir = moveDir.LengthSquared() > 1e-4f ? Vector2.Normalize(moveDir) : observation.SelfFacingXZ;

        Vector2 selfXZ = new(observation.SelfPosition.X, observation.SelfPosition.Z);
        Vector2 ballXZ = new(observation.PerceivedBallPosition.X, observation.PerceivedBallPosition.Z);
        float distToBall = Vector2.Distance(selfXZ, ballXZ);
        _lastSelfXZ = selfXZ;
        if (observation.SelfFacingXZ.LengthSquared() > 1e-4f)
            LastSelfFacingXZ = Vector2.Normalize(observation.SelfFacingXZ);

        // Stage SP5: mirror stoppage status for HUD/input reader and route designated human takers
        // into dedicated per-restart set-piece control mode during Ready / RunUp.
        LastStoppageSubPhase = observation.StoppageSubPhase;
        LastActiveRestart = observation.TacticalContext.Restart.Kind;
        LastCanSkipStoppage = observation.CanSkipStoppage;
        LastCanTakeSetPiece = !observation.IsSetPieceTaker &&
                              observation.StoppageSubPhase is StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog &&
                              observation.TacticalContext.Restart.IsFor(observation.SelfTeam) &&
                              (observation.TacticalContext.Restart.Kind != RestartKind.GoalKick ||
                               observation.SelfRole == TacticalRole.Goalkeeper);

        bool inSetPieceTakerMode = observation.IsSetPieceTaker &&
                                   observation.StoppageSubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp &&
                                   observation.TacticalContext.Restart.IsFor(observation.SelfTeam);
        if (inSetPieceTakerMode)
        {
            return DecideSetPieceTaker(observation, dt, selfXZ, ballXZ, moveDir, immediateKick);
        }

        if (IsInSetPieceControlMode)
            ResetSetPieceAimState();

        // Audit F16: one current aim source, in priority order — mouse cursor raycast, then the
        // dedicated aim stick, then movement direction, then the buffered charge aim, then facing.
        // "hasDirectionalAim" distinguishes a real aim request from the facing fallback (which is
        // the only case where shot assistance may pick a corner for the player).
        bool hasDirectionalAim = false;
        Vector2 rawAimDir;
        if (AimPointXZ is Vector2 aimPoint && Vector2.Distance(aimPoint, selfXZ) > 0.75f)
        {
            rawAimDir = SimMath.SafeNormalize(aimPoint - selfXZ, observation.SelfFacingXZ);
            hasDirectionalAim = true;
        }
        else if (moveDir.LengthSquared() > 0.04f)
        {
            rawAimDir = Vector2.Normalize(moveDir);
            hasDirectionalAim = true;
        }
        else if (_bufferedAimDirectionXZ.LengthSquared() > 0.04f)
        {
            rawAimDir = _bufferedAimDirectionXZ;
            hasDirectionalAim = true;
        }
        else
        {
            rawAimDir = observation.SelfFacingXZ;
        }

        rawAimDir = SimMath.SafeNormalize(rawAimDir, new Vector2(observation.AttackingDirectionX, 0f));
        LastResolvedAimDirectionXZ = rawAimDir;

        // Audit F17: use the same physical reach the execution layer applies, instead of a private
        // 1.125 m planar range that let a press be "fired" where execution could never play the ball.
        // A6.6: a locked human keeper reaches with his hands only where the law allows them, exactly as
        // the execution layer decides it, or the input would again promise a contact that cannot happen.
        bool receivingOrDribbling = BallContactRules.IsReceivingOrDribbling(
            observation.BallLastTouchedByTeam,
            observation.BallLastTouchedByPlayerId,
            observation.SelfTeam,
            observation.SelfId);
        bool isGoalkeeper = observation.SelfRole == TacticalRole.Goalkeeper &&
                            GoalkeeperLawModel.EvaluateHandling(
                                _pitch,
                                -observation.AttackingDirectionX * _pitch.HalfLength,
                                observation.SelfId,
                                observation.SelfTeam,
                                observation.PerceivedBallPosition,
                                observation.BallLastPlay).MayUseHands;
        float strikeReach = BallContactRules.ReachRadius(
            observation.SelfAttributes.ReachRadius,
            isGoalkeeper,
            isDiving: false,
            requestingTackle: false,
            receivingOrDribbling);

        bool isOffBallOwnRestart = !observation.IsSetPieceTaker &&
                                   observation.StoppageSubPhase == StoppageSubPhase.Ready &&
                                   observation.TacticalContext.Restart.IsFor(observation.SelfTeam);

        HasBallAtFeet = (observation.PossessingTeam == observation.SelfTeam ||
                         observation.BallLastTouchedByPlayerId == observation.SelfId) &&
                        distToBall <= strikeReach &&
                        observation.AvailableToKick;

        TeamHasPossession = observation.PossessingTeam == observation.SelfTeam || isOffBallOwnRestart;

        // Defensive jockey stance: holding Shield off the ball squares the human toward the ball/carrier.
        if (ShieldHeld && !HasBallAtFeet)
            faceDir = SimMath.SafeNormalize(ballXZ - selfXZ, faceDir);

        // Drop our team's active teammate directive immediately on turnover so it never leaks into
        // the next possession spell.
        if (observation.PossessingTeam != observation.SelfTeam &&
            Communication.HumanDirectiveTeam == observation.SelfTeam)
        {
            Communication.ClearTeammateDirective();
        }

        // FIFA Classic LB (Send Run) / RB (Call Short) teammate directive when the human is on the ball.
        if (_pendingTeammateDirective != HumanTeammateDirectiveKind.None)
        {
            HumanTeammateDirectiveKind directive = _pendingTeammateDirective;
            _pendingTeammateDirective = HumanTeammateDirectiveKind.None;
            bool humanCarrying = HasBallAtFeet || observation.BallControllingPlayerId == observation.SelfId;
            if (observation.PossessingTeam == observation.SelfTeam &&
                humanCarrying &&
                TryFindTeammateForDirective(observation, selfXZ, rawAimDir, out int targetMateId))
            {
                Communication.IssueTeammateDirective(observation.SelfTeam, targetMateId, directive, 3.0f);
            }
        }

        // Off-ball Call for Pass when teammate has possession or is taking an own-team set piece (SP5).
        if ((_bufferedCrossVariant ||
             _bufferedKick is KickIntentType.GroundPass or KickIntentType.DrivenPass or KickIntentType.LoftedPass
                 or KickIntentType.Cross or KickIntentType.ThroughPass or KickIntentType.LobbedThroughPass) &&
            (isOffBallOwnRestart || (distToBall > 2.8f && observation.PossessingTeam == observation.SelfTeam)))
        {
            HumanPassCallKind callKind = (_bufferedCrossVariant || _bufferedKick is KickIntentType.Cross or KickIntentType.LoftedPass)
                ? HumanPassCallKind.Lofted
                : _bufferedKick is KickIntentType.ThroughPass or KickIntentType.LobbedThroughPass
                    ? HumanPassCallKind.Through
                    : HumanPassCallKind.Ground;

            Communication.RaiseCallForPass(
                observation.SelfTeam,
                LockedPlayerId,
                2.5f,
                callKind);

            // Batch 4.3: reactive give-and-go upgrade — calling for pass within 1.2 s of passing while
            // sprinting forward past the ball line publishes a OneTwo contract to the wall receiver.
            bool recentWallPass = _lastPassReceiverId > 0 &&
                                  observation.Tick >= _lastPassTick &&
                                  observation.Tick - _lastPassTick <= 72 &&
                                  (observation.BallControllingPlayerId == _lastPassReceiverId ||
                                   observation.IntendedReceiverId == _lastPassReceiverId);
            if (recentWallPass &&
                SprintHeld &&
                selfXZ.X * observation.AttackingDirectionX >= ballXZ.X * observation.AttackingDirectionX - 1.5f)
            {
                PublishHumanOneTwo(observation, selfXZ, _lastPassReceiverId, moveDir);
            }

            if (!immediateKick)
            {
                _bufferedKick = KickIntentType.None;
                _bufferedKickTimer = 0f;
                _bufferedThreadedThrough = false;
                _bufferedCrossVariant = false;
                _bufferedOneTwo = false;
            }
        }

        KickIntentType activeKick = KickIntentType.None;
        Vector2 finalKickAimXZ = rawAimDir;
        float finalPower01 = _bufferedPower01;
        int? intendedReceiverId = null;
        float curveSpin = 0f;

        bool inStrikeRange = distToBall <= strikeReach && observation.AvailableToKick;
        if (_bufferedKick != KickIntentType.None && (inStrikeRange || immediateKick))
        {
            activeKick = _bufferedKick;
            bool isCrossVariant = _bufferedCrossVariant || activeKick == KickIntentType.Cross;
            bool isThreadedThrough = _bufferedThreadedThrough;
            bool isOneTwoPass = _bufferedOneTwo || TriggerModifierHeld;

            // A shot also checks live modifiers at execution time so pressing shoot a frame before
            // the chip/finesse/trivela modifier still upgrades it, without downgrading a modifier
            // that was already latched when the shot button was released.
            if (activeKick is KickIntentType.Shot or KickIntentType.CurledShot
                or KickIntentType.ChipShot or KickIntentType.TrivelaShot)
            {
                if (TriggerModifierHeld || ChipShotHeld)
                    activeKick = KickIntentType.ChipShot;
                else if (FinesseModifierHeld)
                    activeKick = KickIntentType.CurledShot;
                else if (ShieldHeld)
                    activeKick = KickIntentType.TrivelaShot;
            }

            if (isCrossVariant)
            {
                // Contextual crossing-zone check: only auto-target the opposing box from attacking
                // crossing positions when aiming generally toward the box (or with no directional aim).
                // Elsewhere (own half, midfield switch, or aiming away), execute a directional lofted/driven pass.
                float selfProjX = selfXZ.X * observation.AttackingDirectionX;
                Vector2 boxCenter = new(observation.AttackingDirectionX * 41.5f, 0f);
                Vector2 dirToBox = SimMath.SafeNormalize(boxCenter - selfXZ, new Vector2(observation.AttackingDirectionX, 0f));
                bool inCrossingZone = (selfProjX >= 16f && MathF.Abs(selfXZ.Y) >= 10f) || selfProjX >= 28f;
                bool aimingTowardBox = !hasDirectionalAim || Vector2.Dot(rawAimDir, dirToBox) >= 0.35f;

                if (inCrossingZone && aimingTowardBox)
                {
                    // FIFA Classic Cross (X = whipped, RB + X = low driven, LB + X = early/lofted)
                    Vector2 boxTarget = FindBestCrossTargetInBox(
                        observation, selfXZ, rawAimDir, hasDirectionalAim, finalPower01, out intendedReceiverId);
                    finalKickAimXZ = SimMath.SafeNormalize(boxTarget - selfXZ, rawAimDir);
                    float crossDist = Vector2.Distance(selfXZ, boxTarget);
                    if (activeKick == KickIntentType.DrivenPass)
                    {
                        float arrivalSeconds = Math.Clamp(crossDist / 18.0f, 0.35f, 1.50f);
                        if (RaisedPassModel.Default.TryPowerForArrival(
                                RaisedPassProfile.Driven, crossDist, arrivalSeconds,
                                out float solvedPower, out _, out _))
                        {
                            finalPower01 = solvedPower;
                        }
                        else
                        {
                            finalPower01 = Math.Clamp(0.45f + finalPower01 * 0.50f, 0.45f, 0.96f);
                        }
                    }
                    else
                    {
                        RaisedPassProfile profile = activeKick == KickIntentType.LoftedPass
                            ? RaisedPassProfile.Lofted
                            : RaisedPassProfile.Cross;
                        if (RaisedPassModel.Default.TryPowerForLanding(
                                profile, crossDist, out float solvedPower, out _, out _))
                        {
                            finalPower01 = solvedPower;
                        }
                    }
                }
                else
                {
                    KickIntentType directionalIntent = activeKick == KickIntentType.DrivenPass
                        ? KickIntentType.DrivenPass
                        : KickIntentType.LoftedPass;
                    activeKick = directionalIntent;
                    if (TryFindPassToFeetTarget(observation, selfXZ, rawAimDir, finalPower01, directionalIntent,
                            out Vector2 assistedDir, out float assistedPower, out int receiverId))
                    {
                        finalKickAimXZ = assistedDir;
                        finalPower01 = assistedPower;
                        intendedReceiverId = receiverId;
                        _lastPassTick = observation.Tick;
                        _lastPassReceiverId = receiverId;
                    }
                    else
                    {
                        finalKickAimXZ = rawAimDir;
                        float desiredDist = 10.0f + Math.Clamp(finalPower01, 0f, 1f) * 36.0f;
                        if (directionalIntent == KickIntentType.DrivenPass)
                        {
                            float arrivalSeconds = Math.Clamp(desiredDist / 18.0f, 0.35f, 1.80f);
                            if (RaisedPassModel.Default.TryPowerForArrival(
                                    RaisedPassProfile.Driven, desiredDist, arrivalSeconds,
                                    out float solvedPower, out _, out _))
                            {
                                finalPower01 = solvedPower;
                            }
                        }
                        else if (RaisedPassModel.Default.TryPowerForLanding(
                                     RaisedPassProfile.Lofted, desiredDist, out float solvedPower, out _, out _))
                        {
                            finalPower01 = solvedPower;
                        }
                    }
                }
            }
            else if (activeKick is KickIntentType.GroundPass or KickIntentType.DrivenPass or KickIntentType.LoftedPass)
            {
                // Pass Type 1 (Assisted to Feet): plain GroundPass, RB+A DrivenPass, or LoftedPass
                if (TryFindPassToFeetTarget(observation, selfXZ, rawAimDir, finalPower01, activeKick,
                    out Vector2 assistedDir, out float assistedPower, out int receiverId))
                {
                    finalKickAimXZ = assistedDir;
                    finalPower01 = assistedPower;
                    intendedReceiverId = receiverId;
                    _lastPassTick = observation.Tick;
                    _lastPassReceiverId = receiverId;

                    // FIFA Classic LB + A (Q + Space) Give-and-Go: holding TriggerModifier while playing
                    // a ground pass publishes a tight OneTwo contract with dynamic live return lead.
                    if (activeKick == KickIntentType.GroundPass && isOneTwoPass)
                        PublishHumanOneTwo(observation, selfXZ, receiverId, moveDir);
                }
            }
            else if (activeKick is KickIntentType.ThroughPass or KickIntentType.LobbedThroughPass)
            {
                // Pass Type 2 (Semi-Assisted Through Pass): plain Y, LB+Y lobbed, RB+Y threaded
                ComputeSemiAssistedThroughPass(observation, selfXZ, rawAimDir, finalPower01,
                    activeKick, isThreadedThrough,
                    out finalKickAimXZ, out finalPower01, out intendedReceiverId);
            }
            else if (activeKick is KickIntentType.Shot or KickIntentType.CurledShot
                     or KickIntentType.ChipShot or KickIntentType.TrivelaShot)
            {
                // Shoot where the player points: the aim ray is the movement direction (or the
                // cursor when no gamepad is connected), intersected with the goal line.
                finalKickAimXZ = ResolveShotAim(observation, selfXZ, rawAimDir, hasDirectionalAim);
            }

            LastResolvedAimDirectionXZ = finalKickAimXZ;

            // Curled/trivela/cross spin bends the ball back toward the goal centre from the aimed
            // side (an outside-foot trivela bends the opposite way). The execution scales it.
            if (activeKick is KickIntentType.CurledShot or KickIntentType.Cross or KickIntentType.TrivelaShot)
            {
                float side = finalKickAimXZ.X * finalKickAimXZ.Y;
                curveSpin = MathF.Abs(side) > 0.005f ? MathF.Sign(side) : 1f;
            }

            _bufferedKick = KickIntentType.None;
            _bufferedKickTimer = 0f;
            _bufferedThreadedThrough = false;
            _bufferedCrossVariant = false;
            _bufferedOneTwo = false;
        }

        bool jumpHeader = activeKick != KickIntentType.None && observation.PerceivedBallPosition.Y > 1.25f;
        if (jumpHeader)
            activeKick = KickIntentType.Header;

        // Audit F15: standing-tackle execution uses ReachRadius * 1.60f (~1.20 m) of planar
        // reach. A buffered press must fire anywhere inside that reach — point blank included —
        // and stay buffered while out of reach so a slightly early press can still land.
        float tackleReach = BallContactRules.ReachRadius(
            observation.SelfAttributes.ReachRadius,
            isGoalkeeper,
            isDiving: false,
            requestingTackle: true,
            receivingOrDribbling: false);
        bool executeTackle = (_bufferedTackleTimer > 0f && distToBall <= tackleReach) || immediateTackle;
        if (executeTackle)
            _bufferedTackleTimer = 0f;

        // Batch 2.3: resolve human DribbleIntent (one-shot feint/knock-on/cut-back or held CloseControl).
        DribbleIntent dribbleIntent = DribbleIntent.None;
        bool canTriggerDribbleMove = HasBallAtFeet && activeKick == KickIntentType.None && !executeTackle;
        if (_bufferedDribbleTimer > 0f && (_bufferedDribbleMove != DribbleKind.None || _bufferedAutoFeint))
        {
            if (canTriggerDribbleMove)
            {
                DribbleKind kind = _bufferedDribbleMove;
                Vector2 exitDir = _bufferedDribbleExitDirXZ;
                if (_bufferedAutoFeint)
                {
                    ResolveAutoFeint(observation, selfXZ, moveDir, out kind, out exitDir);
                }
                else if (exitDir.LengthSquared() < 1e-4f && moveDir.LengthSquared() > 0.04f)
                {
                    Vector2 normMove = Vector2.Normalize(moveDir);
                    bool isBodyFeint = kind is DribbleKind.BodyFeintLeft or DribbleKind.BodyFeintRight;
                    if (!isBodyFeint || Vector2.Dot(normMove, LastSelfFacingXZ) < 0.88f)
                        exitDir = normMove;
                }

                dribbleIntent = new DribbleIntent(kind, exitDir);
                _bufferedDribbleMove = DribbleKind.None;
                _bufferedDribbleExitDirXZ = Vector2.Zero;
                _bufferedDribbleTimer = 0f;
                _bufferedAutoFeint = false;
            }
            else if (distToBall <= 1.25f &&
                     observation.BallLastTouchedByTeam == observation.SelfTeam &&
                     observation.BallLastTouchedByPlayerId != observation.SelfId)
            {
                // Expose pending one-shot move inside 1.0 m of an incoming friendly pass so ReceptionAssist
                // does not drag the human off their planned first-touch feint/turn.
                DribbleKind previewKind = _bufferedAutoFeint ? DribbleKind.BodyFeintLeft : _bufferedDribbleMove;
                dribbleIntent = new DribbleIntent(previewKind, _bufferedDribbleExitDirXZ);
            }
        }
        else if ((CloseControlHeld || FinesseModifierHeld) && !ShieldHeld && HasBallAtFeet && activeKick == KickIntentType.None)
        {
            dribbleIntent = new DribbleIntent(DribbleKind.CloseControl, moveDir);
        }

        // Batch 2.3: FIFA-style contextual first-touch ReceptionIntent when receiving a teammate's pass.
        ReceptionIntent receptionIntent = BuildHumanReceptionIntent(observation, selfXZ, ballXZ, distToBall, moveDir);

        return new FootballerCommand(
            DesiredMoveDirectionXZ: moveDir,
            DesiredFacingDirectionXZ: faceDir,
            Sprint: SprintHeld,
            ShieldBall: ShieldHeld,
            RequestTackle: executeTackle,
            RequestJumpHeader: jumpHeader,
            RequestKeeperDive: false,
            KeeperDiveDirection: Vector3.Zero,
            KickType: activeKick,
            KickAimDirectionXZ: new Vector3(finalKickAimXZ.X, 0f, finalKickAimXZ.Y),
            KickPower01: Math.Clamp(finalPower01, 0.20f, 0.98f),
            RequestedCurveSpin: curveSpin
        )
        {
            IntendedReceiverId = intendedReceiverId,
            ReceptionIntent = receptionIntent,
            DribbleIntent = dribbleIntent
        };
    }

    private ReceptionIntent BuildHumanReceptionIntent(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ,
        float distToBall,
        Vector2 moveDir)
    {
        // Only shape first touches on an incoming teammate pass (never when already owning the ball).
        if (obs.BallLastTouchedByTeam != obs.SelfTeam ||
            obs.BallLastTouchedByPlayerId == obs.SelfId ||
            distToBall > 5.0f)
        {
            return ReceptionIntent.None;
        }

        bool isPassToMe = obs.BallControlState == BallControlState.InFlightPass &&
                          (obs.IntendedReceiverId == obs.SelfId || !obs.IntendedReceiverId.HasValue);
        Vector2 ballVelXZ = new(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z);
        float ballSpeed = ballVelXZ.Length();
        bool approachingFriendlyBall = ballSpeed > 1.5f &&
                                       Vector2.Dot(ballVelXZ / ballSpeed, SimMath.SafeNormalize(selfXZ - ballXZ, Vector2.Zero)) > 0.35f;
        if (!isPassToMe && !approachingFriendlyBall)
            return ReceptionIntent.None;

        Vector2 stickDir = moveDir.LengthSquared() > 0.04f ? Vector2.Normalize(moveDir) : Vector2.Zero;

        if (ShieldHeld)
            return new ReceptionIntent(ReceptionTouchKind.Shield) { MeetingPointXZ = ballXZ };

        if (CloseControlHeld || FinesseModifierHeld || stickDir.LengthSquared() < 1e-4f)
            return new ReceptionIntent(ReceptionTouchKind.Kill) { MeetingPointXZ = ballXZ };

        // If an opponent is within 3.5 m and the human pushes the stick away from him, take an escape touch.
        float nearestOppDist = float.MaxValue;
        Vector2 nearestOppXZ = default;
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity other = obs.VisiblePlayers[i];
            if (other.Team == obs.SelfTeam) continue;
            Vector2 oppXZ = new(other.EstimatedPosition.X, other.EstimatedPosition.Z);
            float d = Vector2.Distance(selfXZ, oppXZ);
            if (d < nearestOppDist)
            {
                nearestOppDist = d;
                nearestOppXZ = oppXZ;
            }
        }

        if (nearestOppDist < 3.5f)
        {
            Vector2 awayFromOpp = SimMath.SafeNormalize(selfXZ - nearestOppXZ, stickDir);
            if (Vector2.Dot(stickDir, awayFromOpp) > 0.30f)
                return new ReceptionIntent(ReceptionTouchKind.EscapePressure) { MeetingPointXZ = ballXZ };
        }

        if (SprintHeld)
            return new ReceptionIntent(ReceptionTouchKind.StrideTouch) { MeetingPointXZ = ballXZ };

        return new ReceptionIntent(ReceptionTouchKind.OpenBody) { MeetingPointXZ = ballXZ };
    }

    private void PublishHumanOneTwo(
        in FootballerObservation obs,
        Vector2 selfXZ,
        int receiverId,
        Vector2 moveDir)
    {
        Vector2 runDir = moveDir.LengthSquared() > 0.04f
            ? Vector2.Normalize(moveDir)
            : new Vector2(obs.AttackingDirectionX, 0f);
        // Bias slightly forward along attacking direction so a give-and-go return always attacks space.
        if (runDir.X * obs.AttackingDirectionX < 0.25f)
            runDir = SimMath.SafeNormalize(runDir + new Vector2(obs.AttackingDirectionX * 0.85f, 0f), new Vector2(obs.AttackingDirectionX, 0f));

        float leadMeters = SprintHeld ? 9.5f : 7.5f;
        Vector2 returnXZ = selfXZ + runDir * leadMeters;

        float offsideLineProj = AI.OffsideTactics.BelievedLineProjX(obs, _pitch.HalfLength);
        float maxReturnProj = AI.ShallowActionSearch.MaxOneTwoReturnProjection(offsideLineProj, _pitch.HalfLength);
        if (returnXZ.X * obs.AttackingDirectionX > maxReturnProj)
            returnXZ.X = obs.AttackingDirectionX * maxReturnProj;

        returnXZ = new Vector2(
            Math.Clamp(returnXZ.X, -_pitch.HalfLength + 2.5f, _pitch.HalfLength - 2.5f),
            Math.Clamp(returnXZ.Y, -_pitch.HalfWidth + 2.0f, _pitch.HalfWidth - 2.0f));

        int expectedArrivalTick = obs.Tick + 72; // ~1.2 s window for crisp wall return
        Communication.Combinations.Publish(
            AI.CombinationKind.OneTwo,
            obs.SelfTeam,
            LockedPlayerId,
            receiverId,
            thirdPlayerId: 0,
            returnXZ,
            returnRadiusMeters: 3.5f,
            expectedArrivalTick: expectedArrivalTick,
            confidence01: 0.90f,
            tick: obs.Tick,
            tightWallPass: true,
            dynamicReturnLead: true);
    }

    private static void ResolveAutoFeint(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 moveDir,
        out DribbleKind kind,
        out Vector2 exitDir)
    {
        Vector2 forward = moveDir.LengthSquared() > 0.04f
            ? Vector2.Normalize(moveDir)
            : SimMath.SafeNormalize(obs.SelfFacingXZ, new Vector2(obs.AttackingDirectionX, 0f));

        float nearestDist = float.MaxValue;
        Vector2 nearestOppXZ = default;
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity p = obs.VisiblePlayers[i];
            if (p.Team == obs.SelfTeam) continue;
            Vector2 oppXZ = new(p.EstimatedPosition.X, p.EstimatedPosition.Z);
            float d = Vector2.Distance(selfXZ, oppXZ);
            if (d < nearestDist)
            {
                nearestDist = d;
                nearestOppXZ = oppXZ;
            }
        }

        // Sell toward the defender's side and burst away into the open side.
        float sellSign = -1f;
        if (nearestDist < 8.0f)
        {
            Vector2 toOpp = SimMath.SafeNormalize(nearestOppXZ - selfXZ, forward);
            float cross = forward.X * toOpp.Y - forward.Y * toOpp.X;
            sellSign = cross >= 0f ? 1f : -1f;
        }

        kind = sellSign > 0f ? DribbleKind.BodyFeintRight : DribbleKind.BodyFeintLeft;
        float exitAngle = -sellSign * (55f * MathF.PI / 180f);
        float cos = MathF.Cos(exitAngle);
        float sin = MathF.Sin(exitAngle);
        exitDir = new Vector2(forward.X * cos - forward.Y * sin, forward.X * sin + forward.Y * cos);
    }

    /// <summary>
    /// Audit F16: resolves a shot from the player's current aim source. The aim ray is intersected
    /// with the opponent goal line and clamped just inside the posts, so a shot goes where the
    /// player points it instead of always snapping to a fixed corner. Only a player with no
    /// directional input at all gets the assisted "corner away from the keeper" fallback.
    /// </summary>
    private Vector2 ResolveShotAim(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 aimDir,
        bool hasDirectionalAim)
    {
        const float halfGoalInside = 3.66f - 0.35f;
        float goalLineX = obs.AttackingDirectionX * (52.5f - 0.35f);
        float dx = goalLineX - selfXZ.X;

        bool towardGoal = MathF.Abs(dx) > 1e-3f && dx * aimDir.X > 0f;
        if (hasDirectionalAim && towardGoal)
        {
            float t = dx / aimDir.X;
            float zAtGoalLine = selfXZ.Y + aimDir.Y * t;
            float clampedZ = Math.Clamp(zAtGoalLine, -halfGoalInside, halfGoalInside);
            return SimMath.SafeNormalize(new Vector2(goalLineX, clampedZ) - selfXZ, aimDir);
        }

        // No aim, or aiming away from goal: assisted shot to the corner furthest from the keeper.
        float goalkeeperZ = 0f;
        foreach (var p in obs.VisiblePlayers)
        {
            if (p.Team == obs.SelfTeam || p.Role != TacticalRole.Goalkeeper) continue;
            goalkeeperZ = p.EstimatedPosition.Z;
            break;
        }

        float assistedZ = goalkeeperZ >= 0f ? -halfGoalInside : halfGoalInside;
        return SimMath.SafeNormalize(new Vector2(goalLineX, assistedZ) - selfXZ, aimDir);
    }

    /// <summary>
    /// Lane clearance at or above which an assisted pass counts as "open" (A4.12). The same 0.45 the
    /// keeper's distribution uses: below it the ball is played into a body more often than not.
    /// </summary>
    private const float MinAssistedLaneClearance01 = 0.45f;

    private static bool TryFindTeammateForDirective(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 aimDir,
        out int targetPlayerId)
    {
        targetPlayerId = 0;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam ||
                mate.PlayerId == obs.SelfId ||
                mate.PlayerId == obs.BallControllingPlayerId ||
                mate.Role == TacticalRole.Goalkeeper)
                continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            Vector2 toMate = mateXZ - selfXZ;
            float dist = toMate.Length();
            if (dist < 2.5f || dist > 45.0f) continue;

            float cosAngle = Vector2.Dot(aimDir, toMate / dist);
            if (cosAngle < 0.40f) continue;

            float score = cosAngle * 2.5f - dist / 45.0f;
            if (score > bestScore)
            {
                bestScore = score;
                targetPlayerId = mate.PlayerId;
            }
        }

        return targetPlayerId > 0;
    }

    private bool TryFindPassToFeetTarget(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 rawAimDir,
        float userPower01,
        KickIntentType intent,
        out Vector2 assistedDir,
        out float assistedPower,
        out int receiverId)
    {
        assistedDir = rawAimDir;
        assistedPower = userPower01;
        receiverId = 0;

        bool isQuickTap = userPower01 <= 0.28f;
        // Quick tap targets closest teammate (~5m); holding targets progressively further teammates (up to 42m)
        float desiredDist = isQuickTap ? 5.0f : (8.0f + (userPower01 - 0.20f) * 42.0f);

        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);

        // A4.12: rank the team-mates in the aim cone by the *ball that would actually be played*, and take
        // the best one that is physically playable — preferring a lane that is open.
        Vector2 bestOpenAim = rawAimDir;
        float bestOpenPower = userPower01;
        Vector2 bestAim = rawAimDir;
        float bestPower = userPower01;
        float bestOpenScore = float.NegativeInfinity;
        float bestScore = float.NegativeInfinity;
        int bestOpenId = 0;
        int bestMateId = 0;

        foreach (var mate in obs.VisiblePlayers)
        {
            if (mate.Team != obs.SelfTeam) continue;

            Vector3 targetPos = mate.EstimatedPosition;
            Vector2 mateXZ = new(targetPos.X, targetPos.Z);
            Vector2 toMate = mateXZ - selfXZ;
            float dist = toMate.Length();
            if (dist < 2.0f || dist > 48.0f) continue;

            Vector2 dirToMate = toMate / dist;
            float cosAngle = Vector2.Dot(rawAimDir, dirToMate);

            // Must be in the direction the user is aiming (~60 deg cone; cos(60) = 0.50)
            if (cosAngle < 0.50f) continue;

            float score;
            if (isQuickTap)
            {
                score = cosAngle * 1.8f - (dist / 12.0f) * 1.5f;
            }
            else
            {
                float distDiff = MathF.Abs(dist - desiredDist);
                score = cosAngle * 2.0f - (distDiff / 18.0f) * 1.4f;
            }

            Vector2 aimDir;
            float solvedPower;
            Vector2 targetXZ;

            if (intent == KickIntentType.DrivenPass)
            {
                float estFlight = Math.Clamp(dist / 17.5f, 0.20f, 1.80f);
                Vector2 velXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
                Vector2 leadOffset = velXZ * MathF.Min(estFlight, 0.45f);
                if (leadOffset.LengthSquared() > 9f) leadOffset = Vector2.Normalize(leadOffset) * 3f;
                targetXZ = mateXZ + leadOffset;
                float targetDist = Vector2.Distance(ballXZ, targetXZ);
                aimDir = SimMath.SafeNormalize(targetXZ - ballXZ, dirToMate);
                if (!RaisedPassModel.Default.TryPowerForArrival(
                        RaisedPassProfile.Driven, targetDist, Math.Clamp(targetDist / 17.5f, 0.25f, 1.80f),
                        out solvedPower, out _, out _))
                {
                    solvedPower = Math.Clamp(0.35f + targetDist / 42.0f, 0.35f, 0.96f);
                }
            }
            else if (intent == KickIntentType.LoftedPass)
            {
                Vector2 velXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
                float estFlight = Math.Clamp(dist / 15.0f, 0.55f, 2.20f);
                Vector2 leadOffset = velXZ * MathF.Min(estFlight, 0.70f);
                if (leadOffset.LengthSquared() > 16f) leadOffset = Vector2.Normalize(leadOffset) * 4f;
                targetXZ = mateXZ + leadOffset;
                float targetDist = Vector2.Distance(ballXZ, targetXZ);
                aimDir = SimMath.SafeNormalize(targetXZ - ballXZ, dirToMate);
                if (!RaisedPassModel.Default.TryPowerForLanding(
                        RaisedPassProfile.Lofted, targetDist, out solvedPower, out _, out _))
                {
                    solvedPower = Math.Clamp(0.25f + targetDist / 46.0f, 0.25f, 0.96f);
                }
            }
            else
            {
                PassPlan plan = _passPlanner.PlanGroundPass(
                    ballXZ,
                    mate.PlayerId,
                    mateXZ,
                    new Vector2(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z),
                    MaxReceivableSpeed,
                    freezeReceiverAtLeadBound: true);

                if (!plan.Feasible) continue;
                aimDir = plan.AimDirectionXZ;
                solvedPower = plan.Power01;
                targetXZ = plan.TargetXZ;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestAim = aimDir;
                bestPower = solvedPower;
                bestMateId = mate.PlayerId;
            }

            float lane = intent == KickIntentType.LoftedPass
                ? 1.0f
                : FootballSim.AI.CandidateGenerator.EvaluateLaneClearance(
                    ballXZ, targetXZ, obs.VisiblePlayers, obs.SelfTeam);
            if (lane >= MinAssistedLaneClearance01 && score > bestOpenScore)
            {
                bestOpenScore = score;
                bestOpenAim = aimDir;
                bestOpenPower = solvedPower;
                bestOpenId = mate.PlayerId;
            }
        }

        if (bestOpenId != 0)
        {
            assistedDir = bestOpenAim;
            assistedPower = bestOpenPower;
            receiverId = bestOpenId;
            return true;
        }

        if (bestMateId == 0) return false;

        assistedDir = bestAim;
        assistedPower = bestPower;
        receiverId = bestMateId;
        return true;
    }

    private void ComputeSemiAssistedThroughPass(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 rawAimDir,
        float userPower01,
        KickIntentType intent,
        bool threaded,
        out Vector2 semiAssistedDir,
        out float semiAssistedPower,
        out int? runnerId)
    {
        // Keep the user's tap/hold power; FIFA Classic RB+Y threaded through boosts pace & depth.
        float effectivePower = threaded
            ? Math.Clamp(userPower01 + 0.22f, 0.50f, 0.98f)
            : Math.Clamp(userPower01, 0.15f, 0.98f);
        semiAssistedPower = effectivePower;
        semiAssistedDir = rawAimDir;
        runnerId = null;

        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 attackDir = new(obs.AttackingDirectionX, 0f);
        float maxX = _pitch.HalfLength - 2.0f;
        float maxZ = _pitch.HalfWidth - 2.0f;

        // Compute opponent offside line (second-deepest opponent, floored by halfway line and ball)
        // and locate the opposing goalkeeper so lead spots stay out of immediate GK claim range.
        float deepestOppProjX = float.NegativeInfinity;
        float secondOppProjX = float.NegativeInfinity;
        bool hasOppGk = false;
        Vector2 oppGkXZ = Vector2.Zero;

        var visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity e = visible[i];
            if (e.Team == obs.SelfTeam) continue;

            float projX = e.EstimatedPosition.X * obs.AttackingDirectionX;
            if (projX > deepestOppProjX)
            {
                secondOppProjX = deepestOppProjX;
                deepestOppProjX = projX;
            }
            else if (projX > secondOppProjX)
            {
                secondOppProjX = projX;
            }

            if (e.Role == TacticalRole.Goalkeeper)
            {
                hasOppGk = true;
                oppGkXZ = new Vector2(e.EstimatedPosition.X, e.EstimatedPosition.Z);
            }
        }

        float ballProjX = ballXZ.X * obs.AttackingDirectionX;
        bool hasOffsideLine = secondOppProjX > float.NegativeInfinity;
        float offsideLineProjX = MathF.Max(0f, MathF.Max(ballProjX, secondOppProjX));

        float targetPassDistance = 6.0f + effectivePower * 34.0f;
        float bestScore = float.NegativeInfinity;
        Vector2 bestSpaceSpotXZ = Vector2.Zero;
        Vector2 bestMateXZ = Vector2.Zero;
        float bestMateSpeed = 0f;
        bool foundRunner = false;
        int bestRunnerId = 0;

        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            Vector2 velXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
            float speed = velXZ.Length();

            // Runner-aware lead direction: follow actual movement when moving, blended with attacking
            // direction and a touch of user aim so the player can steer inside/outside a defender.
            Vector2 leadDir;
            if (speed >= 1.2f)
            {
                Vector2 runDir = velXZ / speed;
                leadDir = SimMath.SafeNormalize(
                    runDir * 0.65f + attackDir * 0.20f + rawAimDir * 0.15f,
                    runDir);
            }
            else
            {
                leadDir = SimMath.SafeNormalize(
                    attackDir * 0.60f + rawAimDir * 0.40f,
                    attackDir);
            }

            // Smooth power-scaled lead depth: tap = 4-6m, medium = 10-16m, heavy/RB+Y = 18-28m.
            float baseLead = threaded
                ? (5.0f + effectivePower * effectivePower * 19.0f + effectivePower * 4.0f)
                : (3.0f + effectivePower * effectivePower * 18.0f + effectivePower * 4.0f);
            float leadMeters = baseLead + MathF.Min(speed * 0.35f, 2.5f);

            Vector2 spaceXZ = mateXZ + leadDir * leadMeters;
            spaceXZ.X = Math.Clamp(spaceXZ.X, -maxX, maxX);
            spaceXZ.Y = Math.Clamp(spaceXZ.Y, -maxZ, maxZ);

            // Keep lead spot out of the opposing goalkeeper's immediate claim radius.
            if (hasOppGk)
            {
                Vector2 fromGk = spaceXZ - oppGkXZ;
                float gkDist = fromGk.Length();
                const float GkClaimBuffer = 7.5f;
                if (gkDist < GkClaimBuffer)
                {
                    Vector2 pushDir = gkDist > 0.25f
                        ? fromGk / gkDist
                        : SimMath.SafeNormalize(mateXZ - oppGkXZ, -attackDir);
                    spaceXZ = oppGkXZ + pushDir * GkClaimBuffer;
                    spaceXZ.X = Math.Clamp(spaceXZ.X, -maxX, maxX);
                    spaceXZ.Y = Math.Clamp(spaceXZ.Y, -maxZ, maxZ);
                }
            }

            Vector2 toSpace = spaceXZ - ballXZ;
            float dist = toSpace.Length();
            if (dist < 3.0f || dist > 48.0f) continue;

            Vector2 dirToSpace = toSpace / dist;
            float cosAngle = Vector2.Dot(rawAimDir, dirToSpace);

            // FIFA-style ~52-degree semi-assist cone (cos(51.7 deg) ~= 0.62)
            if (cosAngle < 0.62f) continue;

            float laneClearance = intent == KickIntentType.LobbedThroughPass
                ? 1.0f
                : FootballSim.AI.CandidateGenerator.EvaluateLaneClearance(
                    ballXZ, spaceXZ, visible, obs.SelfTeam);

            // Nudge the lead spot slightly left/right (up to +/-2.5m) if a small lateral offset
            // opens a cleaner splitting lane for a ground through ball.
            if (intent != KickIntentType.LobbedThroughPass && laneClearance < 0.72f)
            {
                Vector2 perp = new(-dirToSpace.Y, dirToSpace.X);
                float bestLane = laneClearance;
                Vector2 nudgedSpot = spaceXZ;
                for (int n = 0; n < 4; n++)
                {
                    float offset = n switch
                    {
                        0 => 1.25f,
                        1 => -1.25f,
                        2 => 2.50f,
                        _ => -2.50f
                    };
                    Vector2 candidate = spaceXZ + perp * offset;
                    candidate.X = Math.Clamp(candidate.X, -maxX, maxX);
                    candidate.Y = Math.Clamp(candidate.Y, -maxZ, maxZ);
                    Vector2 toCand = candidate - ballXZ;
                    float candDist = toCand.Length();
                    if (candDist < 3.0f || candDist > 48.0f) continue;
                    if (Vector2.Dot(rawAimDir, toCand / candDist) < 0.62f) continue;

                    float candLane = FootballSim.AI.CandidateGenerator.EvaluateLaneClearance(
                        ballXZ, candidate, visible, obs.SelfTeam);
                    if (candLane > bestLane + 0.08f)
                    {
                        bestLane = candLane;
                        nudgedSpot = candidate;
                    }
                }

                if (bestLane > laneClearance)
                {
                    spaceXZ = nudgedSpot;
                    toSpace = spaceXZ - ballXZ;
                    dist = toSpace.Length();
                    dirToSpace = toSpace / dist;
                    cosAngle = Vector2.Dot(rawAimDir, dirToSpace);
                    laneClearance = bestLane;
                }
            }

            float distMatch = 1.0f - MathF.Abs(dist - targetPassDistance) / 36.0f;
            float forwardSpeed = MathF.Max(0f, velXZ.X * obs.AttackingDirectionX);
            float momentumBonus = Math.Clamp(forwardSpeed / 7.5f, 0f, 0.65f);
            if (Communication.Runs.TryGetAdvertisement(obs.SelfTeam, mate.PlayerId, obs.Tick, out AI.RunAdvertisement adv) &&
                adv.MeetTick > obs.Tick)
            {
                momentumBonus += 0.40f;
            }
            if (Communication.HasActiveDirectiveFor(obs.SelfTeam, mate.PlayerId, out HumanTeammateDirectiveKind directiveKind) &&
                directiveKind == HumanTeammateDirectiveKind.SendRun)
            {
                momentumBonus += 0.50f;
            }

            float mateProjX = mateXZ.X * obs.AttackingDirectionX;
            float offsidePenalty = hasOffsideLine && mateProjX > offsideLineProjX + 0.35f ? -1.60f : 0f;

            float score = cosAngle * 2.4f + distMatch * 0.9f + momentumBonus + laneClearance * 0.75f + offsidePenalty;
            if (score > bestScore)
            {
                bestScore = score;
                bestSpaceSpotXZ = spaceXZ;
                bestMateXZ = mateXZ;
                bestMateSpeed = speed;
                bestRunnerId = mate.PlayerId;
                foundRunner = true;
            }
        }

        if (foundRunner)
        {
            Vector2 idealDir = SimMath.SafeNormalize(bestSpaceSpotXZ - ballXZ, rawAimDir);
            // FIFA-style semi-assist: 68% toward solved lead vector, 32% manual inside/outside steer.
            semiAssistedDir = SimMath.SafeNormalize(Vector2.Lerp(rawAimDir, idealDir, 0.68f), idealDir);
            runnerId = bestRunnerId;

            if (intent == KickIntentType.LobbedThroughPass)
            {
                float lobDist = Vector2.Distance(ballXZ, bestSpaceSpotXZ);
                if (RaisedPassModel.Default.TryPowerForLanding(
                        RaisedPassProfile.Lofted, lobDist, out float solvedLobPower, out _, out _))
                {
                    semiAssistedPower = solvedLobPower;
                }
            }
            else
            {
                // Physics-solved ground arrival speed so the ball meets the runner in stride
                // without taps rocketing past or threaded balls dying short.
                float passDist = Vector2.Distance(ballXZ, bestSpaceSpotXZ);
                float runnerDistToSpot = Vector2.Distance(bestMateXZ, bestSpaceSpotXZ);
                float runnerPace = MathF.Max(bestMateSpeed, 6.2f);
                float runnerArrive = runnerDistToSpot / runnerPace;
                float desiredAvgSpeed = threaded
                    ? (14.5f + effectivePower * 9.0f)
                    : (10.5f + effectivePower * 8.5f);
                float targetFlight = passDist / desiredAvgSpeed;
                float arriveInSeconds = threaded
                    ? Math.Clamp(MathF.Min(targetFlight, runnerArrive * 0.85f), 0.35f, 2.60f)
                    : Math.Clamp(MathF.Max(targetFlight, runnerArrive * 0.95f), 0.45f, 3.20f);

                float minPower = threaded ? 0.55f : 0.25f;
                float minArrivalSpeed = threaded ? 8.5f : 4.5f;
                PassPlan plan = _passPlanner.PlanGroundPassToRegion(
                    ballXZ, bestSpaceSpotXZ, arriveInSeconds, minPower, minArrivalSpeed);
                if (plan.Feasible)
                {
                    semiAssistedPower = plan.Power01;
                }
                else
                {
                    semiAssistedPower = Math.Clamp((threaded ? 0.55f : 0.30f) + passDist / 42.0f, minPower, 0.96f);
                }
            }
        }
    }

    private static Vector2 FindBestCrossTargetInBox(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 rawAimDir,
        bool hasDirectionalAim,
        float power01,
        out int? receiverId)
    {
        float clampedPower = Math.Clamp(power01, 0f, 1f);
        float boxX = obs.AttackingDirectionX * 41.5f;
        float flankSign = MathF.Abs(selfXZ.Y) > 1.0f ? MathF.Sign(selfXZ.Y) : 1f;
        // Tap = near post (carrier's flank side), Hold = far post (opposite side).
        Vector2 defaultSpot = new(boxX, flankSign * (1.0f - 2.0f * clampedPower) * 7.0f);
        receiverId = null;

        float desiredDist = 12.0f + clampedPower * 28.0f;
        float bestScore = float.NegativeInfinity;
        var visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) continue;

            float forwardX = mate.EstimatedPosition.X * obs.AttackingDirectionX;
            if (forwardX <= 25.0f || MathF.Abs(mate.EstimatedPosition.Z) >= 18.0f) continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            Vector2 toMate = mateXZ - selfXZ;
            float dist = toMate.Length();
            if (dist < 1.0f) continue;

            float aimAlign = hasDirectionalAim ? Vector2.Dot(rawAimDir, toMate / dist) : 0.5f;
            float distScore = 1.0f - MathF.Abs(dist - desiredDist) / 28.0f;
            float forwardScore = (forwardX - 25.0f) / 25.0f;
            float score = (hasDirectionalAim ? aimAlign * 2.2f : 0f) + distScore * 1.1f + forwardScore * 0.8f;

            if (score > bestScore)
            {
                bestScore = score;
                receiverId = mate.PlayerId;
                defaultSpot = new Vector2(
                    Math.Clamp(mate.EstimatedPosition.X + obs.AttackingDirectionX * 2.2f, -50f, 50f),
                    mate.EstimatedPosition.Z);
            }
        }
        return defaultSpot;
    }

    public string GetDebugSummary()
    {
        if (IsSpectatorMode) return $"Human(#{LockedPlayerId}):SPECTATOR";
        if (ChargingIntent != KickIntentType.None)
        {
            string mod = (TriggerModifierHeld || ChipShotHeld) ? "+LB/CHIP"
                : FinesseModifierHeld ? "+RB/FINESSE"
                : ShieldHeld ? "+LT/TRIVELA"
                : "";
            return $"CHARGING {ChargingIntent}{mod}: {ChargedPower01 * 100f:F0}%";
        }
        if (Communication.HumanCallForPassPlayerId == LockedPlayerId) return $"Human(#{LockedPlayerId}):CallForPass!";
        return $"Human(#{LockedPlayerId}):Ready";
    }
}

public sealed class RecordedCommandController : IFootballerController
{
    private readonly IReadOnlyDictionary<int, FootballerCommand> _commandsByTick;
    private readonly Func<int> _currentTickProvider;

    public RecordedCommandController(
        ControllerSourceType labelSourceType,
        IReadOnlyDictionary<int, FootballerCommand> commandsByTick,
        Func<int> currentTickProvider)
    {
        SourceType = labelSourceType;
        _commandsByTick = commandsByTick;
        _currentTickProvider = currentTickProvider;
    }

    public ControllerSourceType SourceType { get; }

    public FootballerCommand Decide(in FootballerObservation observation, float dt)
    {
        int tick = _currentTickProvider();
        return _commandsByTick.TryGetValue(tick, out var cmd) ? cmd : FootballerCommand.Idle;
    }

    public string GetDebugSummary() => $"Recorded({SourceType})";
}
