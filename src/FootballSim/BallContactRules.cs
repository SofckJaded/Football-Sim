using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Physics;
using FootballSim.Rules;

namespace FootballSim.Locomotion;

/// <summary>
/// The physical rules for touching the ball: how far a player can reach, how high, and whether their
/// body is facing it. Shared by the execution layer (which applies them) and by controllers (which use
/// them to decide whether a press can be executed at all).
///
/// Audit F17: the human controller had its own 1.125 m planar "strike range" and no vertical check,
/// while execution accepted 0.825–1.2375 m depending on the situation and refused balls above
/// 1.45 m. A press could therefore be "fired" in a place where execution provably could not play the
/// ball, and analytics counted it as an attempt.
/// </summary>
public static class BallContactRules
{
    /// <summary>Lowest accepted ball height relative to the player's feet (a ball on the grass).</summary>
    public const float MinContactHeightDelta = -0.05f;

    /// <summary>Standing torso/leg reach: a ball higher than this cannot be played without a jump.</summary>
    public const float TorsoContactHeight = 1.45f;

    /// <summary>Reach while jumping or heading (the ball can be met above the head).</summary>
    public const float HeaderContactHeight = FootballerState.PlayerHeight + 0.45f;

    /// <summary>Goalkeeper handling height (hands, not feet).</summary>
    public const float KeeperContactHeight = 2.42f;

    /// <summary>Standing torso/leg reach scaled to a specific player's height.</summary>
    public static float TorsoContactHeightFor(float heightMeters) =>
        heightMeters == FootballerState.PlayerHeight
            ? TorsoContactHeight
            : heightMeters * (TorsoContactHeight / FootballerState.PlayerHeight);

    /// <summary>Jumping/heading reach scaled to a specific player's height.</summary>
    public static float HeaderContactHeightFor(float heightMeters) =>
        heightMeters == FootballerState.PlayerHeight
            ? HeaderContactHeight
            : heightMeters + 0.45f;

    /// <summary>Goalkeeper handling reach scaled to a specific keeper's height.</summary>
    public static float KeeperContactHeightFor(float heightMeters) =>
        heightMeters == FootballerState.PlayerHeight
            ? KeeperContactHeight
            : heightMeters + 0.60f;

    /// <summary>
    /// Contest bonus for a player using their body to shield the ball (audit F18). Shielding used to
    /// be written onto the command and never read, so holding the shield button did nothing.
    /// </summary>
    public const float ShieldContestBonus = 0.18f;

    /// <summary>Contest penalty for an opponent trying to take a shielded ball.</summary>
    public const float ShieldOpponentPenalty = 0.40f;

    /// <summary>A tackling opponent suffers only 20% of the shielding penalty — a real tackle still contests a moving shielded carrier.</summary>
    public const float ShieldTacklePenaltyFactor = 0.20f;

    /// <summary>Movement speed while shielding on the ball: the player uses their body instead of running.</summary>
    public const float ShieldSpeedFactor = 0.72f;

    /// <summary>Movement speed while jockeying off the ball (defensive stance): agile lateral mirror.</summary>
    public const float JockeySpeedFactor = 0.80f;

    /// <summary>Movement speed during FIFA-style Running Jockey (Shield + Sprint off the ball).</summary>
    public const float RunningJockeySpeedFactor = 0.90f;

    /// <summary>Turn-rate multiplier during off-ball defensive jockeying.</summary>
    public const float JockeyTurnRateMultiplier = 1.30f;

    /// <summary>Braking and lateral-acceleration multiplier during off-ball defensive jockeying.</summary>
    public const float JockeyLateralAccelMultiplier = 1.20f;

    /// <summary>Movement speed factor during held close-control technical dribble.</summary>
    public const float CloseControlSpeedFactor = 0.82f;

    /// <summary>Turn-rate multiplier during held close-control technical dribble.</summary>
    public const float CloseControlTurnRateMultiplier = 1.25f;

    /// <summary>Anti-spam cooldown after triggering any one-shot dribble move or feint.</summary>
    public const float DribbleMoveCooldownSeconds = 0.60f;

    /// <summary>Sprint carry speed unlock window after a one-shot knock-on touch.</summary>
    public const float KnockOnBurstSeconds = 0.65f;

    /// <summary>
    /// Top-speed factor while the ball is at the player's feet in open space. A dribbler is slightly
    /// slower than an off-ball defender so equal-pace defenders can close a recovery gap.
    /// </summary>
    public const float OpenDribbleSpeedFactor = 0.96f;

    /// <summary>
    /// Top-speed factor while the ball is at the player's feet with an opponent within
    /// <see cref="PressedDribbleRadiusMeters"/>.
    /// </summary>
    public const float DribbleSpeedFactor = 0.91f;

    /// <summary>Distance within which an opponent forces the tighter pressed-dribble speed factor.</summary>
    public const float PressedDribbleRadiusMeters = 5.5f;

    /// <summary>
    /// True when the ball belongs to this player's team and was last played by someone else (a pass
    /// to them), or was last touched by them. This extends the reaching tolerance in execution.
    /// </summary>
    public static bool IsReceivingOrDribbling(
        TeamId? lastTouchedByTeam,
        int? lastTouchedByPlayerId,
        TeamId playerTeam,
        int playerId) =>
        (lastTouchedByTeam == playerTeam && lastTouchedByPlayerId != playerId) ||
        lastTouchedByPlayerId == playerId;

    /// <summary>
    /// Initial horizontal launch speed of a diving goalkeeper at reflex 1.0, in metres per second. A dive is a
    /// ballistic launch from standing, not a sprint: it replaces velocity immediately and decelerates at
    /// <see cref="KeeperDiveDeceleration"/> over <see cref="KeeperDiveSeconds"/>. Public because the AI's save
    /// decision estimates the exact same travel (<see cref="KeeperDiveTravelMeters"/>).
    /// </summary>
    public const float KeeperDiveLaunchSpeed = 6.8f;

    /// <summary>Horizontal deceleration during a goalkeeper dive (air/turf drag), in m/s².</summary>
    public const float KeeperDiveDeceleration = 3.0f;

    /// <summary>How long a dive lasts, in seconds.</summary>
    public const float KeeperDiveSeconds = 0.55f;

    /// <summary>
    /// Brief get-up cooldown after a dive ends before a second dive can launch from the turf, in seconds.
    /// Keeps <c>KickRecoveryTimer</c> free so the keeper can still smother/parry a close rebound.
    /// </summary>
    public const float KeeperDiveRecoverySeconds = 0.35f;

    /// <summary>
    /// Non-linear dive launch speed in m/s for a keeper with <paramref name="reflex01"/>. Anchored at the
    /// neutral 0.82 default so standard matches keep calibrated reach while lower-tier keepers dive noticeably
    /// slower than top-flight keepers.
    /// </summary>
    public static float KeeperDiveLaunchSpeedFor(float reflex01)
    {
        float reflex = Math.Clamp(reflex01, 0.1f, 1f);
        float effectiveReflex = Math.Clamp(reflex * (0.55f + 0.55f * reflex), 0.15f, 1.05f);
        return KeeperDiveLaunchSpeed * effectiveReflex;
    }

    /// <summary>
    /// Horizontal distance covered by a diving keeper over <paramref name="seconds"/> from launch speed
    /// <see cref="KeeperDiveLaunchSpeedFor"/> under <see cref="KeeperDiveDeceleration"/>.
    /// Single source of truth shared by execution physics and <c>GoalkeeperDecisionModel.DiveReachMeters</c>.
    /// </summary>
    public static float KeeperDiveTravelMeters(float reflex01, float seconds)
    {
        float time = float.IsFinite(seconds) ? Math.Clamp(seconds, 0f, KeeperDiveSeconds) : 0f;
        float launchSpeed = KeeperDiveLaunchSpeedFor(reflex01);
        float stopTime = launchSpeed / KeeperDiveDeceleration;
        float effectiveTime = MathF.Min(time, stopTime);
        return MathF.Max(0f, launchSpeed * effectiveTime - 0.5f * KeeperDiveDeceleration * effectiveTime * effectiveTime);
    }

    /// <summary>
    /// Exact inverse of <see cref="KeeperDiveTravelMeters"/>: seconds needed for a diving keeper with
    /// <paramref name="reflex01"/> to travel <paramref name="distanceMeters"/> horizontally, clamped to
    /// <see cref="KeeperDiveSeconds"/>.
    /// </summary>
    public static float KeeperDiveTimeForDistance(float reflex01, float distanceMeters)
    {
        if (!float.IsFinite(distanceMeters) || distanceMeters <= 0f) return 0f;
        float maxTravel = KeeperDiveTravelMeters(reflex01, KeeperDiveSeconds);
        if (distanceMeters >= maxTravel) return KeeperDiveSeconds;

        float launchSpeed = KeeperDiveLaunchSpeedFor(reflex01);
        float discriminant = MathF.Max(0f, launchSpeed * launchSpeed - 2f * KeeperDiveDeceleration * distanceMeters);
        float seconds = (launchSpeed - MathF.Sqrt(discriminant)) / KeeperDiveDeceleration;
        return Math.Clamp(seconds, 0f, KeeperDiveSeconds);
    }

    /// <summary>
    /// Effective planar save reach against a live opponent shot: the keeper's central torso/legs core (0.36 m)
    /// stays solid on body-line shots, while the outstretched arm/dive reach beyond it scales with reflexes,
    /// incoming shot pace (rockets beat fingertips), and height stretch (diving horizontally cannot cover full
    /// overhead crossbar height at full lateral extension).
    /// </summary>
    public static float KeeperShotSaveReach(
        float baseReachRadius,
        bool isDiving,
        float reflex01,
        float shotSpeedMps,
        float verticalDeltaMeters,
        float heightMeters = FootballerState.PlayerHeight)
    {
        const float coreBodyRadius = 0.36f;
        float nominalReach = ReachRadius(
            baseReachRadius,
            keeperHandling: true,
            isDiving: isDiving,
            requestingTackle: false,
            receivingOrDribbling: false);
        float extension = MathF.Max(0f, nominalReach - coreBodyRadius);
        float reflexFactor = Math.Clamp((reflex01 - 0.35f) / 0.60f, 0.22f, 1.0f);
        float paceFactor = Math.Clamp(1.0f - MathF.Max(0f, shotSpeedMps - 19.0f) * 0.032f, 0.52f, 1.0f);
        float keeperTop = MathF.Min(KeeperContactHeight, KeeperContactHeightFor(heightMeters));
        float heightStretch = verticalDeltaMeters > 1.20f
            ? Math.Clamp((verticalDeltaMeters - 1.20f) / MathF.Max(0.20f, keeperTop - 1.20f), 0f, 1f)
            : 0f;
        float heightFactor = 1.0f - (isDiving ? 0.50f : 0.30f) * heightStretch;
        return coreBodyRadius + extension * reflexFactor * paceFactor * heightFactor;
    }

    /// <summary>
    /// Full-stretch dive/claim clean-catch pace limit in m/s before reflex scaling; central body-line
    /// catches within <see cref="KeeperCentralCatchHalfWidthMeters"/> hold up to
    /// <see cref="KeeperCentralCatchSpeedLimit"/>.
    /// </summary>
    public const float KeeperCatchSpeedLimit = 17.5f;

    /// <summary>Central body-line clean-catch pace limit in m/s (Phase 6).</summary>
    public const float KeeperCentralCatchSpeedLimit = 19.5f;

    /// <summary>Half-width around the keeper's centerline qualifying for central clean catches, in metres.</summary>
    public const float KeeperCentralCatchHalfWidthMeters = 0.85f;

    /// <summary>The pace this keeper can hold a ball at, in m/s scaled by reflexes (A6.5b / Phase 6).</summary>
    public static float KeeperCatchSpeed(float reflex01, float centerlineOffsetMeters = float.MaxValue) =>
        (MathF.Abs(centerlineOffsetMeters) <= KeeperCentralCatchHalfWidthMeters
            ? KeeperCentralCatchSpeedLimit
            : KeeperCatchSpeedLimit) * Math.Clamp(reflex01, 0.1f, 1f);

    /// <summary>
    /// How long a keeper holds a caught ball before he may release it. One owner (L2): the catch and the
    /// scenario seed both use it, so a seeded <c>KeeperHeld</c> fixture starts in the same state a real
    /// catch does instead of letting the keeper distribute on tick 1.
    /// </summary>
    public const float KeeperHoldSeconds = 0.55f;

    /// <summary>
    /// Planar reach for the player's current action, in metres.
    ///
    /// A6.6: <paramref name="keeperHandling"/> is the keeper's <i>lawful</i> handling privilege, not his
    /// role. A keeper outside his own penalty area, or going for a ball he may not handle (a team-mate's
    /// deliberate kick, his own release), must be passed <c>false</c> so he reaches like an outfielder —
    /// <see cref="GoalkeeperLawModel.EvaluateHandling"/> is the one thing that answers the question.
    /// </summary>
    public static float ReachRadius(
        float baseReachRadius,
        bool keeperHandling,
        bool isDiving,
        bool requestingTackle,
        bool receivingOrDribbling) =>
        keeperHandling
            ? baseReachRadius * (isDiving ? 1.42f : 1.12f)
            : requestingTackle
                ? baseReachRadius * 1.60f
                : baseReachRadius * (receivingOrDribbling ? 1.65f : 1.10f);

    /// <summary>
    /// Highest ball height (relative to the player's feet) the player can play.
    /// <paramref name="keeperHandling"/> carries the same meaning as in <see cref="ReachRadius"/>: the
    /// 2.42 m handling height belongs to a keeper's hands, so it exists only where the law allows them.
    /// </summary>
    public static float MaxContactHeight(
        bool keeperHandling,
        bool jumpingOrHeading,
        float heightMeters = FootballerState.PlayerHeight) =>
        keeperHandling
            ? KeeperContactHeightFor(heightMeters)
            : jumpingOrHeading
                ? HeaderContactHeightFor(heightMeters)
                : TorsoContactHeightFor(heightMeters);

    /// <summary>
    /// The pressure a body is under when it touches the ball, 0..1: the nearest opponent inside
    /// <see cref="ContactPressureRangeMeters"/>, linearly. One owner since A7.5 — the kick's accuracy and the
    /// first touch's quality read the same number, and the cognitive probe measures with it, so "under
    /// pressure" means one thing everywhere.
    /// </summary>
    public static float PressureAtContact(
        Vector3 position,
        TeamId team,
        IReadOnlyList<FootballerState> players)
    {
        float pressure = 0f;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState other = players[i];
            if (!other.IsActiveOnPitch || other.Team == team) continue;
            float distance = Vector3.Distance(position, other.Position);
            if (distance < ContactPressureRangeMeters)
                pressure = MathF.Max(pressure, (ContactPressureRangeMeters - distance) / ContactPressureRangeMeters);
        }

        return pressure;
    }

    /// <summary>Range inside which an opponent puts a body under pressure at contact, in metres.</summary>
    public const float ContactPressureRangeMeters = 3.0f;

    /// <summary>True when the ball's height is inside the player's reach window.</summary>
    public static bool IsHeightReachable(float ballY, float playerY, float maxContactHeight)
    {
        float delta = ballY - playerY;
        return delta >= MinContactHeightDelta && delta <= maxContactHeight;
    }

    /// <summary>
    /// True when a non-keeper can physically play a ball at this planar direction: execution refuses
    /// a ball that is mostly behind the player unless it was played by their own team or by them.
    /// A keeper's exemption is his hands, so it follows <paramref name="keeperHandling"/> and not his
    /// role (A6.6).
    /// </summary>
    public static bool IsFacingTheBall(float facingDot, bool receivingOrDribbling, bool keeperHandling) =>
        facingDot >= -0.55f || receivingOrDribbling || keeperHandling;
}
