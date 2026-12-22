using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;

namespace FootballSim;

/// <summary>
/// Owns the match's ball-ownership model (audit F10). It consumes the typed contact events the
/// execution layer already publishes and answers, every tick:
///
/// <list type="bullet">
/// <item>is the ball loose, controlled, in flight as a planned pass, or held by a keeper;</item>
/// <item>which player controls it;</item>
/// <item>who a pass in flight is actually meant for.</item>
/// </list>
///
/// This is deliberately separate from <see cref="BallState.LastTouchedByTeam"/>: a deflection or a
/// parry changes the last touch without anybody controlling the ball, which is what made the old
/// possession heuristic hand the ball to the team that merely brushed it. A deliberate play (kick,
/// tackle, control touch) does establish the playing team's claim, which keeps match flow after
/// clearances.
/// </summary>
public sealed class BallPossessionTracker
{
    private const float MaxControlDistance = 3.0f;
    private const float SettledPassSpeed = 2.0f;
    private const float SettledPassGraceSeconds = 0.35f;
    private const float MaxPassFlightSeconds = 8.0f;

    private BallControlState _state = BallControlState.Loose;
    private TeamId? _possessionTeam;
    private int? _controllingPlayerId;
    private int? _intendedReceiverId;
    private TeamId? _lastPlayTeam;
    private float _elapsedInState;

    public BallPossessionSnapshot Current =>
        new(_state, _possessionTeam, _controllingPlayerId, _intendedReceiverId);

    /// <summary>Forgets all ownership state, e.g. across a restart or a drill reset.</summary>
    public void Reset()
    {
        _state = BallControlState.Loose;
        _possessionTeam = null;
        _controllingPlayerId = null;
        _intendedReceiverId = null;
        _lastPlayTeam = null;
        _elapsedInState = 0f;
    }

    /// <summary>
    /// Declares the ownership state directly, for a match that starts mid-play (a scenario fragment)
    /// rather than at a kickoff. Normal play never needs this: ownership is learned from contacts.
    ///
    /// The next <see cref="Update"/> still validates the seed — a controlled ball whose carrier is
    /// more than 3 m away is dropped to loose on the first tick, so a fixture cannot create a
    /// possession the physics would not allow.
    /// </summary>
    public void Seed(BallPossessionSnapshot snapshot)
    {
        _state = snapshot.State;
        _possessionTeam = snapshot.PossessionTeam;
        _controllingPlayerId = snapshot.ControllingPlayerId;
        _intendedReceiverId = snapshot.IntendedReceiverId;

        // A seeded deliberate play is the last team to have played the ball, so a loose ball
        // following it keeps the same claim it would have had after a real kick.
        _lastPlayTeam = snapshot.PossessionTeam;

        // A seeded control and a seeded pass both start their own clock at zero: the pass therefore cannot
        // settle for SettledPassGraceSeconds (L31 — the old comment claimed it could settle immediately).
        _elapsedInState = 0f;
    }

    public void Update(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        IReadOnlyList<BallContactEvent>? contacts,
        float dt)
    {
        if (float.IsFinite(dt) && dt > 0f)
            _elapsedInState += dt;

        if (contacts is { Count: > 0 })
        {
            foreach (BallContactEvent contact in contacts)
                ApplyContact(contact);
        }

        Validate(players, ball);
    }

    private void ApplyContact(in BallContactEvent contact)
    {
        switch (contact.Kind)
        {
            case BallContactKind.Kick:
                _lastPlayTeam = contact.Team;
                if (KickIntents.IsPass(contact.Intent))
                    Set(BallControlState.InFlightPass, contact.Team, null, contact.IntendedReceiverId);
                else
                    SetLoose();
                break;

            case BallContactKind.Tackle:
                _lastPlayTeam = contact.Team;
                if (contact.IsSpill)
                    SetLoose();
                else
                    Set(BallControlState.Controlled, contact.Team, contact.PlayerId, null);
                break;

            case BallContactKind.Collection:
                _lastPlayTeam = contact.Team;
                Set(BallControlState.Controlled, contact.Team, contact.PlayerId, null);
                break;

            case BallContactKind.Save:
                // A catch is a held ball; a parry is only a deflection. The deflection must not
                // hand team possession to the keeper's team (audit F10), so it leaves the ball
                // loose and keeps the previous play's team in possession.
                if (contact.IsParry)
                    SetLoose();
                else
                    Set(BallControlState.KeeperHeld, contact.Team, contact.PlayerId, null);
                break;
        }
    }

    /// <summary>Drops control once the carrier is gone or has left the ball behind.</summary>
    private void Validate(IReadOnlyList<FootballerState> players, BallState ball)
    {
        if (_state is BallControlState.Controlled or BallControlState.KeeperHeld)
        {
            FootballerState? carrier = FindPlayer(players, _controllingPlayerId);
            if (carrier is null || !carrier.IsActiveOnPitch ||
                PlanarDistance(carrier.Position, ball.Position) > MaxControlDistance)
            {
                SetLoose();
            }
            return;
        }

        if (_state != BallControlState.InFlightPass)
            return;

        bool settled = _elapsedInState > SettledPassGraceSeconds &&
                       HorizontalSpeed(ball.Velocity) < SettledPassSpeed;
        bool timedOut = _elapsedInState > MaxPassFlightSeconds;
        bool invalid = !SimMath.IsFinite(ball.Velocity);
        if (settled || timedOut || invalid)
            SetLoose();
    }

    /// <summary>
    /// The ball is nobody's to control right now. Team possession stays with the team that last
    /// <i>deliberately played</i> it (a kick, a tackle or a control touch) — that is what keeps the
    /// match flowing after a clearance or a shot. A save/deflection never updates that team.
    /// </summary>
    private void SetLoose() => Set(BallControlState.Loose, _lastPlayTeam, null, null);

    private void Set(BallControlState state, TeamId? team, int? controllingPlayerId, int? intendedReceiverId)
    {
        // A pass to a different receiver is a new flight, even when the state, team and controlling
        // player are unchanged. Without the receiver in this comparison a one-touch second pass by
        // the same team inherited the previous pass's elapsed flight clock and could settle (or time
        // out) on its first tick, dropping the new intended receiver and the reception assistance.
        if (_state != state || _possessionTeam != team || _controllingPlayerId != controllingPlayerId ||
            _intendedReceiverId != intendedReceiverId)
            _elapsedInState = 0f;

        _state = state;
        _possessionTeam = team;
        _controllingPlayerId = controllingPlayerId;
        _intendedReceiverId = intendedReceiverId;
    }

    private static FootballerState? FindPlayer(IReadOnlyList<FootballerState> players, int? playerId)
    {
        if (!playerId.HasValue) return null;
        foreach (FootballerState player in players)
            if (player.Id == playerId.Value) return player;
        return null;
    }

    private static float PlanarDistance(Vector3 a, Vector3 b) =>
        MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

    private static float HorizontalSpeed(Vector3 velocity) =>
        MathF.Sqrt(velocity.X * velocity.X + velocity.Z * velocity.Z);
}

/// <summary>
/// Elects one ball responder per team (audit F10). Every AI used to decide this independently from
/// its own noisy observations, and it counted the human as a competitor, so an idle human near a
/// loose ball silently switched the whole AI team off the ball. The election is central, uses
/// time-to-reach, respects the intended receiver of a pass, and has hysteresis so the same player
/// keeps the job instead of flickering between candidates.
///
/// A2.1: the reach estimate is <see cref="TimeToReachModel"/> rather than distance ÷ (sprint × 0.85),
/// and each candidate is scored against *its own* meeting with the ball instead of one intercept point
/// the whole team shares. The shared point was the reason a slow player standing on the line could be
/// elected over a fast one who only had to cut across it.
/// </summary>
public sealed class BallResponderElection
{
    private const float RetainMarginSeconds = 0.35f;
    private const float TrapRetainMarginSeconds = 0.45f;
    private const float BeatenDefenderPenaltySeconds = 0.65f;
    private const float BeatenBallSideThresholdMeters = 0.6f;
    private const float GoalSideHandoffRangeMeters = 6.5f;

    /// <summary>Ball pace below which the ball is treated as a stationary point to run at.</summary>
    private const float MovingBallSpeed = 0.75f;

    private readonly PitchDimensions _pitch;
    private readonly Dictionary<TeamId, int> _responders = new();

    public BallResponderElection(PitchDimensions pitch)
    {
        _pitch = pitch;
    }

    public int? GetResponder(TeamId team) =>
        _responders.TryGetValue(team, out int playerId) ? playerId : null;

    public bool IsResponder(TeamId team, int playerId) => GetResponder(team) == playerId;

    public void Update(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        BallPossessionSnapshot possession,
        int? humanPlayerId) =>
        Update(players, ball, possession, humanPlayerId, homeAttackDirX: 1f, homeTrapPresserId: null, awayTrapPresserId: null);

    public void Update(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        BallPossessionSnapshot possession,
        int? humanPlayerId,
        float homeAttackDirX,
        int? homeTrapPresserId,
        int? awayTrapPresserId,
        AI.DefensiveLineBand homeLineBand = default,
        AI.DefensiveLineBand awayLineBand = default,
        TeamFormation? homeFormation = null,
        TeamFormation? awayFormation = null)
    {
        SetResponder(TeamId.Home, ElectTeam(TeamId.Home, players, ball, possession, humanPlayerId, homeAttackDirX, homeTrapPresserId, homeLineBand, homeFormation));
        SetResponder(TeamId.Away, ElectTeam(TeamId.Away, players, ball, possession, humanPlayerId, -homeAttackDirX, awayTrapPresserId, awayLineBand, awayFormation));
    }

    private int? ElectTeam(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        BallPossessionSnapshot possession,
        int? humanPlayerId,
        float attackDirX,
        int? trapPresserId,
        AI.DefensiveLineBand lineBand,
        TeamFormation? formation)
    {
        // The team that controls the ball needs support shape, not a chaser.
        // Law 12: when a goalkeeper holds the ball in his hands, neither team elects a ball chaser —
        // opponents must respect the keeper's release instead of sprinting into him and spamming tackles.
        if (possession.IsControlledBy(team) || possession.State == BallControlState.KeeperHeld)
            return null;

        // A pass in flight: the planned receiver goes for it. A human receiver is left alone —
        // they were asked for the ball, so the AI must not crowd them out of the reception.
        if (possession.State == BallControlState.InFlightPass && possession.PossessionTeam == team)
        {
            if (possession.IntendedReceiverId is int receiverId)
            {
                FootballerState? receiver = FindPlayer(players, receiverId);
                if (receiver is not null && receiver.Team == team && receiver.IsActiveOnPitch &&
                    receiver.Role != TacticalRole.Goalkeeper)
                {
                    return receiverId == humanPlayerId ? null : receiverId;
                }
            }
        }

        // Phase 1 (D4): when defending against a controlled carrier, penalize beaten ball-side defenders
        // so a fresh goal-side teammate takes over immediately instead of watching from behind.
        bool defendingCarrier = false;
        Vector2 carrierXZ = default;
        Vector2 toOwnGoal = default;
        if (possession.State == BallControlState.Controlled &&
            possession.PossessionTeam is TeamId carrierTeam &&
            carrierTeam != team &&
            possession.ControllingPlayerId is int carrierId)
        {
            FootballerState? carrier = FindPlayer(players, carrierId);
            if (carrier is not null && carrier.IsActiveOnPitch)
            {
                defendingCarrier = true;
                carrierXZ = new Vector2(carrier.Position.X, carrier.Position.Z);
                Vector2 ownGoalXZ = new(-attackDirX * _pitch.HalfLength, 0f);
                toOwnGoal = SimMath.SafeNormalize(ownGoalXZ - carrierXZ, new Vector2(-attackDirX, 0f));
            }
        }

        // H3: back-line positional leash so CBs hold the back four when midfield/wide cover is nearby.
        bool applyLineLeash = defendingCarrier ||
                              (possession.State == BallControlState.InFlightPass && possession.PossessionTeam != team) ||
                              (possession.State == BallControlState.Loose && possession.PossessionTeam != team);
        Vector2 contestXZ = defendingCarrier ? carrierXZ : new Vector2(ball.Position.X, ball.Position.Z);
        Vector2 contestToGoal = defendingCarrier
            ? toOwnGoal
            : SimMath.SafeNormalize(
                new Vector2(-attackDirX * _pitch.HalfLength, 0f) - contestXZ,
                new Vector2(-attackDirX, 0f));

        bool hasNonCbWithinPressRange = false;
        bool hasNonCbWithin5m = false;
        bool hasGoalSideNonCb = false;
        bool hasNonBackLineWithin10m = false;
        bool hasNonBackLineWithin14m = false;
        int candidatesWithin18m = 0;
        int candidatesWithin22m = 0;
        if (applyLineLeash)
        {
            float contestProj = contestXZ.X * attackDirX;
            for (int i = 0; i < players.Count; i++)
            {
                FootballerState p = players[i];
                if (!IsCandidate(p, team, humanPlayerId)) continue;
                Vector2 pXZ = new(p.Position.X, p.Position.Z);
                float dist = Vector2.Distance(pXZ, contestXZ);
                if (dist <= 18.0f) candidatesWithin18m++;
                if (dist <= 22.0f) candidatesWithin22m++;
                if (p.Role is TacticalRole.Winger or TacticalRole.CentralMidfielder or TacticalRole.DefensiveMidfielder)
                {
                    if (dist <= 10.0f) hasNonBackLineWithin10m = true;
                    if (dist <= 14.0f) hasNonBackLineWithin14m = true;
                }
                if (p.Role == TacticalRole.CenterBack) continue;
                bool notBeaten = contestProj >= -5.0f ||
                                 Vector2.Dot(pXZ - contestXZ, contestToGoal) > -3.0f;
                if (dist <= 18.0f && notBeaten) hasNonCbWithinPressRange = true;
                if (dist <= 5.0f) hasNonCbWithin5m = true;
                if (dist <= 12.0f && Vector2.Dot(pXZ - contestXZ, contestToGoal) > 0.0f)
                    hasGoalSideNonCb = true;
            }
        }

        // Loose ball, opponent control, or an interception: the quickest AI to a meeting with the ball.
        int? best = null;
        FootballerState? bestPlayer = null;
        float bestTime = float.MaxValue;
        bool bestIsLeashedBackLine = false;

        foreach (FootballerState player in players)
        {
            if (!IsCandidate(player, team, humanPlayerId)) continue;
            float time = TimeToBall(player, ball);
            Vector2 playerXZ = new(player.Position.X, player.Position.Z);
            if (defendingCarrier)
            {
                if (Vector2.Dot(playerXZ - carrierXZ, toOwnGoal) < -BeatenBallSideThresholdMeters)
                    time += BeatenDefenderPenaltySeconds;
            }

            float distToContest = Vector2.Distance(playerXZ, contestXZ);
            bool hasOtherDefenderWithin18m = distToContest <= 18.0f
                ? candidatesWithin18m > 1
                : candidatesWithin18m > 0;
            bool hasOtherDefenderWithin22m = distToContest <= 22.0f
                ? candidatesWithin22m > 1
                : candidatesWithin22m > 0;
            time += ComputeResponderLeashPenalty(
                player, playerXZ, contestXZ, contestToGoal, attackDirX, lineBand, formation,
                applyLineLeash, hasNonCbWithinPressRange, hasNonCbWithin5m, hasGoalSideNonCb,
                hasNonBackLineWithin10m, hasNonBackLineWithin14m, hasOtherDefenderWithin18m, hasOtherDefenderWithin22m,
                out bool isLeashedBackLine);

            if (time < bestTime || (MathF.Abs(time - bestTime) < 1e-3f && best.HasValue && player.Id < best.Value))
            {
                bestTime = time;
                best = player.Id;
                bestPlayer = player;
                bestIsLeashedBackLine = isLeashedBackLine;
            }
        }

        if (best is null) return null;

        // Hysteresis: keep the current responder unless a rival is clearly quicker, waiving retain margin
        // when a beaten ball-side incumbent has a goal-side teammate within 6 m (unless that teammate is a
        // leashed back-line defender), or when a leashed CB/opposite-flank FB can hand pressing back.
        if (_responders.TryGetValue(team, out int previous) && previous != best.Value)
        {
            FootballerState? incumbent = FindPlayer(players, previous);
            if (incumbent is not null && IsCandidate(incumbent, team, humanPlayerId))
            {
                float incumbentTime = TimeToBall(incumbent, ball);
                bool incumbentBallSide = false;
                Vector2 incXZ = new(incumbent.Position.X, incumbent.Position.Z);
                if (defendingCarrier)
                {
                    incumbentBallSide = Vector2.Dot(incXZ - carrierXZ, toOwnGoal) < -BeatenBallSideThresholdMeters;
                    if (incumbentBallSide)
                        incumbentTime += BeatenDefenderPenaltySeconds;
                }

                float incDist = Vector2.Distance(incXZ, contestXZ);
                bool incHasOtherDefenderWithin18m = incDist <= 18.0f
                    ? candidatesWithin18m > 1
                    : candidatesWithin18m > 0;
                bool incHasOtherDefenderWithin22m = incDist <= 22.0f
                    ? candidatesWithin22m > 1
                    : candidatesWithin22m > 0;
                incumbentTime += ComputeResponderLeashPenalty(
                    incumbent, incXZ, contestXZ, contestToGoal, attackDirX, lineBand, formation,
                    applyLineLeash, hasNonCbWithinPressRange, hasNonCbWithin5m, hasGoalSideNonCb,
                    hasNonBackLineWithin10m, hasNonBackLineWithin14m, incHasOtherDefenderWithin18m, incHasOtherDefenderWithin22m,
                    out bool incumbentIsLeashedBackLine);

                bool waiveForGoalSideHandoff = false;
                if (defendingCarrier && incumbentBallSide && bestPlayer is not null)
                {
                    Vector2 bestXZ = new(bestPlayer.Position.X, bestPlayer.Position.Z);
                    float bestDistToCarrier = Vector2.Distance(bestXZ, carrierXZ);
                    bool bestCanTakeHandoff = !bestIsLeashedBackLine ||
                                              (bestPlayer.Role == TacticalRole.CenterBack &&
                                               !hasGoalSideNonCb &&
                                               carrierXZ.X * attackDirX <= -14.0f &&
                                               bestDistToCarrier <= 6.5f);
                    waiveForGoalSideHandoff = bestCanTakeHandoff &&
                                              Vector2.Dot(bestXZ - carrierXZ, toOwnGoal) > 0f &&
                                              bestDistToCarrier <= GoalSideHandoffRangeMeters;
                }

                bool waiveForBackLineReturn = applyLineLeash &&
                                              incumbentIsLeashedBackLine &&
                                              !bestIsLeashedBackLine &&
                                              bestPlayer is not null &&
                                              Vector2.Distance(new Vector2(bestPlayer.Position.X, bestPlayer.Position.Z), contestXZ) <= 18.0f;

                if (!waiveForGoalSideHandoff && !waiveForBackLineReturn)
                {
                    float retainMargin = RetainMarginSeconds;
                    if (defendingCarrier &&
                        trapPresserId == previous &&
                        !incumbentBallSide &&
                        Vector2.Distance(incXZ, carrierXZ) <= TrapPolicy.TrapPresserEngageMeters)
                    {
                        retainMargin = TrapRetainMarginSeconds;
                    }

                    if (incumbentTime <= bestTime + retainMargin)
                        return previous;
                }
            }
        }

        return best;
    }

    private float ComputeResponderLeashPenalty(
        FootballerState player,
        Vector2 playerXZ,
        Vector2 contestXZ,
        Vector2 contestToGoal,
        float attackDirX,
        in AI.DefensiveLineBand lineBand,
        TeamFormation? formation,
        bool applyLineLeash,
        bool hasNonCbWithinPressRange,
        bool hasNonCbWithin5m,
        bool hasGoalSideNonCb,
        bool hasNonBackLineWithin10m,
        bool hasNonBackLineWithin14m,
        bool hasOtherDefenderWithin18m,
        bool hasOtherDefenderWithin22m,
        out bool isLeashedBackLine)
    {
        isLeashedBackLine = false;
        if (!applyLineLeash) return 0f;

        float anchorProj = (player.TacticalAnchor == Vector3.Zero ? player.Position.X : player.TacticalAnchor.X) * attackDirX;
        float lineCeiling = lineBand.IsValid ? lineBand.ProjX : anchorProj;
        float ballProj = contestXZ.X * attackDirX;
        float aheadOfAnchor = ballProj - anchorProj;
        float distToCarrier = Vector2.Distance(playerXZ, contestXZ);
        bool insideOwnPenaltyBox = ballProj <= -_pitch.HalfLength + 18.0f;

        if (player.Role == TacticalRole.CenterBack)
        {
            // Waive leash on breakaways (no non-CB within 18 m), inside CB's own line zone or own box,
            // when carrier dribbles right into CB's feet with no non-CB within 5 m, or when every nearby
            // non-CB was beaten ball-side and the goal-side CB is the one defender who can close down a
            // deep-half breakaway or 1v1 before the box.
            bool cbGoalSide = Vector2.Dot(playerXZ - contestXZ, contestToGoal) > 0f;
            if (!hasNonCbWithinPressRange ||
                insideOwnPenaltyBox ||
                (ballProj <= lineCeiling + 3.0f && ballProj <= -14.0f) ||
                (distToCarrier <= 3.0f && !hasNonCbWithin5m) ||
                (!hasGoalSideNonCb && cbGoalSide && distToCarrier <= 6.5f && ballProj <= -14.0f) ||
                (!hasGoalSideNonCb && cbGoalSide && distToCarrier <= 11.0f && ballProj <= -18.0f) ||
                (!hasGoalSideNonCb && cbGoalSide && distToCarrier <= 5.5f &&
                 (ballProj <= lineCeiling + 4.5f || ballProj <= -22.0f)) ||
                (!hasGoalSideNonCb && distToCarrier <= 5.0f && aheadOfAnchor <= 5.0f))
            {
                return 0f;
            }

            if (ballProj > -14.0f)
            {
                isLeashedBackLine = true;
                return MathF.Min(3.50f, 2.40f + 0.10f * MathF.Max(0f, ballProj - (lineCeiling + 3.0f)));
            }

            if (ballProj > lineCeiling + 3.0f)
            {
                isLeashedBackLine = true;
                return MathF.Min(2.60f, 1.40f + 0.10f * (ballProj - (lineCeiling + 3.0f)));
            }

            return 0f;
        }

        if (player.Role == TacticalRole.FullBack)
        {
            float slotZ = formation is not null && formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 worldSlot)
                ? worldSlot.Z
                : (player.TacticalAnchor == Vector3.Zero ? player.Position.Z : player.TacticalAnchor.Z);

            bool oppositeFlank = AI.RoleDefensiveContract.IsOppositeFlank(slotZ, contestXZ.Y) ||
                                 MathF.Abs(contestXZ.Y - slotZ) > AI.DefensiveLineModel.FbZoneMaxLateralFromSlotMeters + 3.0f;
            if (oppositeFlank && !insideOwnPenaltyBox && hasOtherDefenderWithin22m)
            {
                isLeashedBackLine = true;
                float lateralExcess = MathF.Max(0f, MathF.Abs(contestXZ.Y - slotZ) - 14.0f);
                return Math.Clamp(2.80f + 0.05f * lateralExcess, 2.80f, 3.60f);
            }

            AI.RoleDefensiveSpec fbSpec = AI.RoleDefensiveContract.For(TacticalRole.FullBack);
            if (MathF.Abs(contestXZ.Y) < 11.0f &&
                ballProj > lineCeiling + fbSpec.MaxOwnFlankAdvanceCentralMeters &&
                hasNonCbWithinPressRange)
            {
                return 0.90f;
            }

            if (MathF.Abs(contestXZ.Y) >= 11.0f &&
                ballProj > lineCeiling + fbSpec.MaxOwnFlankAdvanceWideMeters &&
                hasNonBackLineWithin14m &&
                (distToCarrier > 8.5f || hasNonBackLineWithin10m))
            {
                isLeashedBackLine = true;
                return 1.40f;
            }
        }

        if (player.Role == TacticalRole.Winger)
        {
            float slotZ = formation is not null && formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 worldSlot)
                ? worldSlot.Z
                : (player.TacticalAnchor == Vector3.Zero ? player.Position.Z : player.TacticalAnchor.Z);

            if (AI.RoleDefensiveContract.IsOppositeFlank(slotZ, contestXZ.Y) &&
                !insideOwnPenaltyBox &&
                hasOtherDefenderWithin18m)
            {
                float lateralExcess = MathF.Max(0f, MathF.Abs(contestXZ.Y - slotZ) - 12.0f);
                return Math.Clamp(2.20f + 0.04f * lateralExcess, 2.20f, 3.00f);
            }
        }

        return 0f;
    }

    /// <summary>
    /// How long until this player can play the ball, in the units the ranking needs (seconds; larger is
    /// worse). A ball nobody can meet inside the horizon is scored *beyond* the horizon, so it can never
    /// outrank a player who genuinely can intercept — which is the failure mode of ranking an
    /// unreachable ball by "distance to where it is now".
    /// </summary>
    private float TimeToBall(FootballerState player, BallState ball)
    {
        ReachKinematics kinematics = ReachKinematics.From(player);
        // A player cannot run off the pitch to reach the ball; locomotion stops them 3 m past the line,
        // and the estimate would otherwise reward the player closest to a ball that is already out.
        Vector2 ballXZ = new(
            Math.Clamp(ball.Position.X, -_pitch.HalfLength - 3f, _pitch.HalfLength + 3f),
            Math.Clamp(ball.Position.Z, -_pitch.HalfWidth - 3f, _pitch.HalfWidth + 3f));
        Vector2 ballVelocityXZ = new(ball.Velocity.X, ball.Velocity.Z);
        float horizon = TimeToReachModel.DefaultHorizonSeconds;

        if (!SimMath.IsFinite(ballVelocityXZ) || ballVelocityXZ.Length() < MovingBallSpeed)
        {
            return TimeToReachModel.ToPoint(kinematics, ballXZ, horizon).Seconds;
        }

        ReachEstimate meeting = TimeToReachModel.ToMovingPoint(kinematics, ballXZ, ballVelocityXZ, horizon);
        if (meeting.Reachable) return meeting.Seconds;

        float toCurrentPosition = TimeToReachModel.ToPoint(kinematics, ballXZ, horizon * 2f).Seconds;
        return horizon + toCurrentPosition;
    }

    /// <summary>
    /// AI candidates only. The human is never elected: they decide for themselves, and counting
    /// them as the nearest player was exactly what made an idle human switch the AI team off the
    /// ball (audit F10).
    /// </summary>
    private static bool IsCandidate(FootballerState player, TeamId team, int? humanPlayerId) =>
        player.Team == team &&
        player.IsActiveOnPitch &&
        player.Role != TacticalRole.Goalkeeper &&
        player.Id != humanPlayerId;

    private void SetResponder(TeamId team, int? playerId)
    {
        if (playerId.HasValue) _responders[team] = playerId.Value;
        else _responders.Remove(team);
    }

    private static FootballerState? FindPlayer(IReadOnlyList<FootballerState> players, int playerId)
    {
        foreach (FootballerState player in players)
            if (player.Id == playerId) return player;
        return null;
    }
}
