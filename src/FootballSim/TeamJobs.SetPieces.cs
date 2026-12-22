using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Rules;

namespace FootballSim.Tactics;

/// <summary>
/// Stage SP3: dedicated, deterministic set-piece tactical shapes and anchor generation for all six
/// restart kinds, owned by the single <see cref="TeamJobCoordinator"/> allocator (Invariant #4).
/// </summary>
public sealed partial class TeamJobCoordinator
{
    private readonly List<FootballerState> _spAttackPool = new(12);
    private readonly List<FootballerState> _spDefendPool = new(12);
    private readonly List<(int PlayerId, Vector3 Anchor)> _spBoxTargets = new(8);

    /// <summary>
    /// Assigns deterministic set-piece jobs and legal world-space anchors for all active players
    /// on both teams during <see cref="StoppageSubPhase.TransitionJog"/> and
    /// <see cref="StoppageSubPhase.Ready"/>.
    /// </summary>
    public void AssignSetPieceShape(
        IReadOnlyList<FootballerState> players,
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 restartSpot,
        int? designatedTakerId,
        Vector3 takerSetupSpot,
        float homeAttackDirX,
        TeamTacticalProfile homeProfile,
        TeamTacticalProfile awayProfile,
        int tick,
        Dictionary<int, Vector3>? outAnchors = null)
    {
        _observedTick = tick;
        _assignments.Clear();
        _assignedAtTick.Clear();
        outAnchors?.Clear();

        if (restartKind == RestartKind.None || players.Count == 0)
            return;

        float attackDirX = awardedTeam == TeamId.Home ? homeAttackDirX : -homeAttackDirX;
        TeamTacticalProfile attackingProfile = awardedTeam == TeamId.Home ? homeProfile : awayProfile;
        TeamTacticalProfile defendingProfile = awardedTeam == TeamId.Home ? awayProfile : homeProfile;

        switch (restartKind)
        {
            case RestartKind.CornerKick:
                AssignCornerShape(players, awardedTeam, restartSpot, designatedTakerId, takerSetupSpot, attackDirX, homeAttackDirX, tick, outAnchors);
                break;

            case RestartKind.ThrowIn:
                AssignThrowInShape(players, awardedTeam, restartSpot, designatedTakerId, takerSetupSpot, attackDirX, homeAttackDirX, tick, outAnchors);
                break;

            case RestartKind.FreeKick:
            case RestartKind.IndirectFreeKick:
                AssignFreeKickShape(players, restartKind, awardedTeam, restartSpot, designatedTakerId, takerSetupSpot, attackDirX, homeAttackDirX, tick, outAnchors);
                break;

            case RestartKind.GoalKick:
                AssignGoalKickShape(players, awardedTeam, restartSpot, designatedTakerId, takerSetupSpot, attackDirX, homeAttackDirX, attackingProfile, defendingProfile, tick, outAnchors);
                break;

            case RestartKind.PenaltyKick:
                AssignPenaltyShape(players, awardedTeam, restartSpot, designatedTakerId, takerSetupSpot, attackDirX, homeAttackDirX, tick, outAnchors);
                break;

            case RestartKind.Kickoff:
                AssignKickoffShape(players, awardedTeam, restartSpot, designatedTakerId, takerSetupSpot, attackDirX, homeAttackDirX, tick, outAnchors);
                break;
        }
    }

    private void AssignCornerShape(
        IReadOnlyList<FootballerState> players,
        TeamId awardedTeam,
        Vector3 spot,
        int? takerId,
        Vector3 takerSetupSpot,
        float attackDirX,
        float homeAttackDirX,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        float oppGoalX = attackDirX * _pitch.HalfLength;
        float ownGoalX = -attackDirX * _pitch.HalfLength;
        float cornerSignZ = spot.Z >= 0f ? 1f : -1f;

        CollectPools(players, awardedTeam, takerId, out FootballerState? attGk, out FootballerState? defGk);
        _spBoxTargets.Clear();

        // Taker outside corner arc.
        AssignTakerIfPresent(players, takerId, takerSetupSpot, tick, outAnchors, "corner taker");

        // Attacking GK stays near own goal.
        if (attGk != null)
        {
            AssignSetPiecePlayer(attGk, TacticalJob.Shape,
                new Vector3(ownGoalX + attackDirX * 6.0f, 0f, 0f), null, "corner att gk",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // Defending GK in claim stance 2.5 m off goal line, slightly toward far-center of 6-yard box.
        if (defGk != null)
        {
            AssignSetPiecePlayer(defGk, TacticalJob.Shape,
                new Vector3(oppGoalX - attackDirX * 2.5f, 0f, -cornerSignZ * 1.2f), null, "corner def gk claim",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 1. Attacking short-corner option (6-8 m from flag along inward angle).
        Vector3? shortOptionAnchor = null;
        int? shortOptionPlayerId = null;
        if (_spAttackPool.Count >= 2)
        {
            int shortIdx = PickBestIndex(_spAttackPool, p =>
            {
                float roleBonus = p.Role switch
                {
                    TacticalRole.Winger => 12f,
                    TacticalRole.FullBack => 10f,
                    TacticalRole.CentralMidfielder => 8f,
                    _ => 0f
                };
                float dist = Vector2.Distance(new Vector2(p.Position.X, p.Position.Z), new Vector2(spot.X, spot.Z));
                return roleBonus - dist * 0.25f;
            });
            FootballerState shortOpt = TakeAt(_spAttackPool, shortIdx);
            Vector3 anchor = ClampInsidePitch(new Vector3(
                oppGoalX - attackDirX * 3.0f, 0f, cornerSignZ * (_pitch.HalfWidth - 6.5f)), 1.2f);
            shortOptionAnchor = anchor;
            shortOptionPlayerId = shortOpt.Id;
            AssignSetPiecePlayer(shortOpt, TacticalJob.SetPieceShortOption, anchor, null, "corner short option",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 2. Attacking box targets (4-5 players: near-post, central 6-yd, penalty spot, far-post, back-post).
        int restDefenceReserve = _spAttackPool.Count >= 7 ? 3 : (_spAttackPool.Count >= 5 ? 2 : (_spAttackPool.Count >= 3 ? 1 : 0));
        int edgeOfBoxReserve = _spAttackPool.Count - restDefenceReserve >= 5 ? 1 : 0;
        int boxAttackCount = Math.Clamp(_spAttackPool.Count - restDefenceReserve - edgeOfBoxReserve, 0, 5);

        Span<Vector3> boxSlots = stackalloc Vector3[5]
        {
            new Vector3(oppGoalX - attackDirX * 6.5f, 0f, cornerSignZ * 5.2f),   // Near-post runner
            new Vector3(oppGoalX - attackDirX * 6.8f, 0f, 0f),                    // Central 6-yard attacker
            new Vector3(oppGoalX - attackDirX * 11.2f, 0f, cornerSignZ * 1.5f),   // Penalty-spot target
            new Vector3(oppGoalX - attackDirX * 7.2f, 0f, -cornerSignZ * 5.8f),   // Far-post attacker
            new Vector3(oppGoalX - attackDirX * 12.2f, 0f, -cornerSignZ * 5.2f)   // Back-post arrival
        };

        for (int s = 0; s < boxAttackCount && _spAttackPool.Count > 0; s++)
        {
            int idx = PickBestIndex(_spAttackPool, AerialBoxPriority);
            FootballerState attacker = TakeAt(_spAttackPool, idx);
            Vector3 anchor = ClampInsidePitch(boxSlots[s], 1.5f);
            _spBoxTargets.Add((attacker.Id, anchor));
            AssignSetPiecePlayer(attacker, TacticalJob.SetPieceBoxAttack, anchor, null, "corner box attack",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 3. Edge-of-box rebounder (18-20 m central).
        if (edgeOfBoxReserve > 0 && _spAttackPool.Count > 0)
        {
            int idx = PickBestIndex(_spAttackPool, p =>
                (p.Role is TacticalRole.CentralMidfielder or TacticalRole.Winger ? 5f : 0f) + p.Attributes.ShotPowerMax * 0.2f);
            FootballerState edge = TakeAt(_spAttackPool, idx);
            Vector3 anchor = ClampInsidePitch(new Vector3(oppGoalX - attackDirX * 19.0f, 0f, 0f), 1.5f);
            AssignSetPiecePlayer(edge, TacticalJob.SetPieceBoxAttack, anchor, null, "corner edge-of-box",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 4. Rest-defence players near halfway (32-36 m from opp goal).
        Span<float> restZ = stackalloc float[4] { -8.5f, 8.5f, 0f, -15f };
        int restIdx = 0;
        while (_spAttackPool.Count > 0)
        {
            FootballerState cover = TakeAt(_spAttackPool, 0);
            float z = restZ[restIdx % restZ.Length];
            restIdx++;
            Vector3 anchor = ClampInsidePitch(new Vector3(oppGoalX - attackDirX * 34.0f, 0f, z), 2.0f);
            AssignSetPiecePlayer(cover, TacticalJob.SetPieceRestDefence, anchor, null, "corner rest defence",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // Defending team:
        // 1. Counter-attack outlet forward (38 m upfield, near halfway).
        if (_spDefendPool.Count >= 5)
        {
            int outletIdx = PickBestIndex(_spDefendPool, p =>
                (p.Role == TacticalRole.Striker ? 15f : (p.Role == TacticalRole.Winger ? 10f : 0f)) + p.Attributes.MaxSprintSpeed);
            FootballerState outlet = TakeAt(_spDefendPool, outletIdx);
            Vector3 anchor = ClampInsidePitch(new Vector3(oppGoalX - attackDirX * 38.0f, 0f, -cornerSignZ * 6.0f), 2.0f);
            AssignSetPiecePlayer(outlet, TacticalJob.SetPieceRestDefence, anchor, null, "corner counter outlet",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 2. Short-corner marker (9.5 m from flag toward short option).
        if (shortOptionAnchor.HasValue && _spDefendPool.Count >= 3)
        {
            int idx = PickBestIndex(_spDefendPool, p =>
                (p.Role is TacticalRole.FullBack or TacticalRole.Winger ? 6f : 0f)
                - Vector2.Distance(new Vector2(p.Position.X, p.Position.Z), new Vector2(spot.X, spot.Z)) * 0.2f);
            FootballerState marker = TakeAt(_spDefendPool, idx);
            Vector2 dirToShort = SimMath.SafeNormalize(
                new Vector2(shortOptionAnchor.Value.X - spot.X, shortOptionAnchor.Value.Z - spot.Z),
                new Vector2(-attackDirX, -cornerSignZ));
            Vector3 anchor = ClampInsidePitch(new Vector3(spot.X + dirToShort.X * 9.5f, 0f, spot.Z + dirToShort.Y * 9.5f), 1.5f);
            AssignSetPiecePlayer(marker, TacticalJob.SetPieceBoxMark, anchor, shortOptionPlayerId, "corner short marker",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 3. Zonal box protectors (2-3 players: near-post 6-yd, central 6-yd, penalty-spot zone).
        int zonalCount = _spDefendPool.Count >= 7 ? 3 : (_spDefendPool.Count >= 3 ? 2 : Math.Min(1, _spDefendPool.Count));
        Span<Vector3> zonalSlots = stackalloc Vector3[3]
        {
            new Vector3(oppGoalX - attackDirX * 5.5f, 0f, cornerSignZ * 4.2f),
            new Vector3(oppGoalX - attackDirX * 5.5f, 0f, 0f),
            new Vector3(oppGoalX - attackDirX * 10.5f, 0f, -cornerSignZ * 2.0f)
        };
        for (int z = 0; z < zonalCount && _spDefendPool.Count > 0; z++)
        {
            int idx = PickBestIndex(_spDefendPool, DefensiveAerialPriority);
            FootballerState zonal = TakeAt(_spDefendPool, idx);
            Vector3 anchor = ClampInsidePitch(zonalSlots[z], 1.5f);
            AssignSetPiecePlayer(zonal, TacticalJob.SetPieceBoxZone, anchor, null, "corner zonal box",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 4. Man-markers matched deterministically to attacking box targets (goal-side by 0.9 m).
        for (int t = 0; t < _spBoxTargets.Count && _spDefendPool.Count > 0; t++)
        {
            // Keep 1 player for edge-of-box screener when squad is full.
            if (_spDefendPool.Count == 1 && t < _spBoxTargets.Count - 1)
                break;

            (int attId, Vector3 attAnchor) = _spBoxTargets[t];
            int idx = PickBestIndex(_spDefendPool, DefensiveAerialPriority);
            FootballerState marker = TakeAt(_spDefendPool, idx);
            Vector2 toGoal = SimMath.SafeNormalize(new Vector2(oppGoalX - attAnchor.X, -attAnchor.Z), new Vector2(attackDirX, 0f));
            Vector3 anchor = ClampInsidePitch(new Vector3(attAnchor.X + toGoal.X * 0.9f, 0f, attAnchor.Z + toGoal.Y * 0.9f), 1.5f);
            AssignSetPiecePlayer(marker, TacticalJob.SetPieceBoxMark, anchor, attId, "corner man mark",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 5. Edge-of-box screener(s) for remaining defenders.
        int extraIdx = 0;
        while (_spDefendPool.Count > 0)
        {
            FootballerState screener = TakeAt(_spDefendPool, 0);
            float zOffset = (extraIdx == 0 ? 1.5f : -4.5f) * cornerSignZ;
            extraIdx++;
            Vector3 anchor = ClampInsidePitch(new Vector3(oppGoalX - attackDirX * 18.0f, 0f, zOffset), 1.5f);
            AssignSetPiecePlayer(screener, TacticalJob.SetPieceBoxZone, anchor, null, "corner edge screener",
                RestartKind.CornerKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }
    }

    private void AssignThrowInShape(
        IReadOnlyList<FootballerState> players,
        TeamId awardedTeam,
        Vector3 spot,
        int? takerId,
        Vector3 takerSetupSpot,
        float attackDirX,
        float homeAttackDirX,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        float oppGoalX = attackDirX * _pitch.HalfLength;
        float ownGoalX = -attackDirX * _pitch.HalfLength;
        float sideSign = spot.Z >= 0f ? 1f : -1f;
        float inwardZ = -sideSign;

        CollectPools(players, awardedTeam, takerId, out FootballerState? attGk, out FootballerState? defGk);
        _spBoxTargets.Clear();

        AssignTakerIfPresent(players, takerId, takerSetupSpot, tick, outAnchors, "throw-in taker");

        if (attGk != null)
        {
            AssignSetPiecePlayer(attGk, TacticalJob.Shape,
                ClampInsidePitch(attGk.Position, 1.0f), null, "throw-in att gk",
                RestartKind.ThrowIn, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        if (defGk != null)
        {
            AssignSetPiecePlayer(defGk, TacticalJob.Shape,
                ClampInsidePitch(defGk.Position, 1.0f), null, "throw-in def gk",
                RestartKind.ThrowIn, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // Four structured throw-in receiving pockets:
        // 0: Short-feet support (5-7 m inward, slightly square/back)
        // 1: Down-the-line runner (9-14 m ahead along flank, 2-4 m inside touchline)
        // 2: Inside/central pivot (9-13 m diagonally inward)
        // 3: Safe backward outlet (7-11 m behind along touchline/back-pass lane)
        Span<Vector3> pockets = stackalloc Vector3[4]
        {
            ClampInsidePitch(new Vector3(spot.X - attackDirX * 1.2f, 0f, spot.Z + inwardZ * 5.8f), 2.0f),
            ClampInsidePitch(new Vector3(spot.X + attackDirX * 11.5f, 0f, sideSign * (_pitch.HalfWidth - 3.0f)), 2.0f),
            ClampInsidePitch(new Vector3(spot.X + attackDirX * 4.5f, 0f, spot.Z + inwardZ * 10.5f), 2.0f),
            ClampInsidePitch(new Vector3(spot.X - attackDirX * 9.0f, 0f, sideSign * (_pitch.HalfWidth - 4.0f)), 2.0f)
        };

        for (int k = 0; k < 4 && _spAttackPool.Count > 0; k++)
        {
            Vector3 pocket = pockets[k];
            int idx = PickBestIndex(_spAttackPool, p =>
            {
                float dist = Vector2.Distance(new Vector2(p.Position.X, p.Position.Z), new Vector2(pocket.X, pocket.Z));
                float roleBonus = k switch
                {
                    1 => p.Role is TacticalRole.Winger or TacticalRole.Striker ? 5f : 0f,
                    2 => p.Role is TacticalRole.CentralMidfielder or TacticalRole.DefensiveMidfielder ? 5f : 0f,
                    3 => p.Role is TacticalRole.FullBack or TacticalRole.CenterBack or TacticalRole.DefensiveMidfielder ? 5f : 0f,
                    _ => p.Role is TacticalRole.CentralMidfielder or TacticalRole.Winger ? 3f : 0f
                };
                return roleBonus - dist;
            });
            FootballerState receiver = TakeAt(_spAttackPool, idx);
            if (k < 3)
                _spBoxTargets.Add((receiver.Id, pocket));

            string reason = k switch
            {
                0 => "throw short-feet support",
                1 => "throw down-the-line runner",
                2 => "throw inside pivot",
                _ => "throw safe backward outlet"
            };
            AssignSetPiecePlayer(receiver, TacticalJob.SetPieceThrowSupport, pocket, null, reason,
                RestartKind.ThrowIn, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // Remaining attacking outfielders shift laterally toward ball-side half-space with balance.
        int remAtt = 0;
        while (_spAttackPool.Count > 0)
        {
            FootballerState p = TakeAt(_spAttackPool, 0);
            float shiftedZ = Math.Clamp(p.Position.Z * 0.55f + sideSign * (_pitch.HalfWidth * 0.25f), -_pitch.HalfWidth + 3f, _pitch.HalfWidth - 3f);
            float shiftedX = Math.Clamp(p.Position.X * 0.6f + spot.X * 0.4f - (remAtt % 2 == 0 ? attackDirX * 8f : -attackDirX * 6f),
                -_pitch.HalfLength + 6f, _pitch.HalfLength - 6f);
            remAtt++;
            TacticalJob job = (p.Role is TacticalRole.CenterBack or TacticalRole.FullBack or TacticalRole.DefensiveMidfielder)
                ? TacticalJob.SetPieceRestDefence
                : TacticalJob.Shape;
            AssignSetPiecePlayer(p, job, new Vector3(shiftedX, 0f, shiftedZ), null, "throw-in balance",
                RestartKind.ThrowIn, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // Defending team:
        // 1. Nearest defender stands 2.8 m inside touchline cutting down-the-line lane (respecting 2.0 m Law 15).
        if (_spDefendPool.Count > 0)
        {
            Vector3 laneBlockerSpot = ClampInsidePitch(
                new Vector3(spot.X + attackDirX * 2.0f, 0f, sideSign * (_pitch.HalfWidth - 2.8f)), 2.0f);
            int idx = PickNearestIndex(_spDefendPool, laneBlockerSpot);
            FootballerState blocker = TakeAt(_spDefendPool, idx);
            AssignSetPiecePlayer(blocker, TacticalJob.SetPieceBoxMark, laneBlockerSpot, takerId, "throw-in line blocker",
                RestartKind.ThrowIn, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 2. Next 2-3 defenders tightly man-mark short support, down-the-line runner, and inside pivot (goal-side).
        for (int t = 0; t < _spBoxTargets.Count && _spDefendPool.Count > 0; t++)
        {
            (int attId, Vector3 attAnchor) = _spBoxTargets[t];
            Vector2 goalSide = SimMath.SafeNormalize(new Vector2(oppGoalX - attAnchor.X, -attAnchor.Z * 0.25f), new Vector2(attackDirX, 0f));
            Vector3 markPos = ClampInsidePitch(new Vector3(attAnchor.X + goalSide.X * 1.15f, 0f, attAnchor.Z + goalSide.Y * 1.15f), 2.0f);
            int idx = PickNearestIndex(_spDefendPool, markPos);
            FootballerState marker = TakeAt(_spDefendPool, idx);
            AssignSetPiecePlayer(marker, TacticalJob.SetPieceBoxMark, markPos, attId, "throw-in man mark",
                RestartKind.ThrowIn, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // 3. Rest of defending team compresses ball-side.
        while (_spDefendPool.Count > 0)
        {
            FootballerState def = TakeAt(_spDefendPool, 0);
            float compZ = Math.Clamp(def.Position.Z * 0.6f + sideSign * (_pitch.HalfWidth * 0.28f), -_pitch.HalfWidth + 3f, _pitch.HalfWidth - 3f);
            float compX = Math.Clamp(def.Position.X * 0.65f + spot.X * 0.35f, -_pitch.HalfLength + 6f, _pitch.HalfLength - 6f);
            AssignSetPiecePlayer(def, TacticalJob.Shape, new Vector3(compX, 0f, compZ), null, "throw-in compact",
                RestartKind.ThrowIn, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }
    }

    private void AssignFreeKickShape(
        IReadOnlyList<FootballerState> players,
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 spot,
        int? takerId,
        Vector3 takerSetupSpot,
        float attackDirX,
        float homeAttackDirX,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        float oppGoalX = attackDirX * _pitch.HalfLength;
        float ownGoalX = -attackDirX * _pitch.HalfLength;
        float distToGoal = Vector2.Distance(new Vector2(spot.X, spot.Z), new Vector2(oppGoalX, 0f));
        bool directZone = SetPieceTakerSelector.IsDirectShotFreeKickZone(spot, attackDirX, _pitch);
        bool wideZone = !directZone && SetPieceTakerSelector.IsWideDeliveryFreeKickZone(spot, attackDirX, _pitch);

        CollectPools(players, awardedTeam, takerId, out FootballerState? attGk, out FootballerState? defGk);
        _spBoxTargets.Clear();

        AssignTakerIfPresent(players, takerId, takerSetupSpot, tick, outAnchors, "free kick taker");

        if (attGk != null)
        {
            AssignSetPiecePlayer(attGk, TacticalJob.Shape,
                new Vector3(ownGoalX + attackDirX * 7.0f, 0f, 0f), null, "fk att gk",
                restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        if (directZone)
        {
            // Direct shot zone (<= 28 m central/half-space): 3-5 man wall at 9.35 m perpendicular to ball->near-post ray.
            float nearPostSign = MathF.Abs(spot.Z) > 1.5f ? MathF.Sign(spot.Z) : 1f;
            Vector2 nearPost = new(oppGoalX, nearPostSign * (_pitch.HalfGoalWidth * 0.65f));
            Vector2 spotXZ = new(spot.X, spot.Z);
            Vector2 rayDir = SimMath.SafeNormalize(nearPost - spotXZ, new Vector2(attackDirX, 0f));
            Vector2 perp = new(-rayDir.Y, rayDir.X);

            if (defGk != null)
            {
                // GK positioned toward far post (~1.2 m off center away from wall side).
                AssignSetPiecePlayer(defGk, TacticalJob.Shape,
                    new Vector3(oppGoalX - attackDirX * 1.5f, 0f, -nearPostSign * 1.2f), null, "fk direct def gk",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            int desiredWall = distToGoal <= 21f && MathF.Abs(spot.Z) <= 10f ? 5
                : (distToGoal <= 26f && MathF.Abs(spot.Z) <= 14f ? 4 : 3);
            int wallCount = Math.Min(desiredWall, Math.Max(0, _spDefendPool.Count - 2));
            Vector2 wallCenter = spotXZ + rayDir * 9.35f;

            for (int w = 0; w < wallCount && _spDefendPool.Count > 0; w++)
            {
                float offset = (w - (wallCount - 1) * 0.5f) * 0.58f;
                Vector2 wPos = wallCenter + perp * offset;
                Vector3 anchor = ClampInsidePitch(new Vector3(wPos.X, 0f, wPos.Y), 1.0f);
                int idx = PickBestIndex(_spDefendPool, p =>
                    (p.Role is TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder or TacticalRole.Striker ? 6f : 0f)
                    + p.Attributes.Strength01 * 4f);
                FootballerState wallPlayer = TakeAt(_spDefendPool, idx);
                AssignSetPiecePlayer(wallPlayer, TacticalJob.SetPieceWall, anchor, null, "fk defensive wall",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            // Attacking team: 1 short/layoff option 4.8 m laterally, 3-4 box runners onside, 3 rest-defence.
            if (_spAttackPool.Count >= 2)
            {
                float layZ = spot.Z + (spot.Z >= 0f ? -4.8f : 4.8f);
                Vector3 layoffAnchor = ClampInsidePitch(new Vector3(spot.X - attackDirX * 0.8f, 0f, layZ), 1.5f);
                int idx = PickNearestIndex(_spAttackPool, layoffAnchor);
                FootballerState shortOpt = TakeAt(_spAttackPool, idx);
                AssignSetPiecePlayer(shortOpt, TacticalJob.SetPieceShortOption, layoffAnchor, null, "fk layoff option",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            float defLineDistFromGoal = Math.Clamp(MathF.Min(16.0f, distToGoal * 0.52f), 8.5f, 16.0f);
            float attBoxX = oppGoalX - attackDirX * (defLineDistFromGoal + 0.6f);
            int restCount = _spAttackPool.Count >= 6 ? 3 : (_spAttackPool.Count >= 4 ? 2 : 1);
            int runnerCount = Math.Clamp(_spAttackPool.Count - restCount, 0, 4);
            Span<float> runnerZs = stackalloc float[4] { -7.5f, -2.5f, 2.5f, 7.5f };

            for (int r = 0; r < runnerCount && _spAttackPool.Count > 0; r++)
            {
                int idx = PickBestIndex(_spAttackPool, AerialBoxPriority);
                FootballerState runner = TakeAt(_spAttackPool, idx);
                Vector3 anchor = ClampInsidePitch(new Vector3(attBoxX, 0f, runnerZs[r]), 1.5f);
                _spBoxTargets.Add((runner.Id, anchor));
                AssignSetPiecePlayer(runner, TacticalJob.SetPieceBoxAttack, anchor, null, "fk direct box runner",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            AssignRestDefenceRemaining(_spAttackPool, oppGoalX - attackDirX * MathF.Max(34f, distToGoal + 12f),
                restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);

            // Remaining defenders mark box runners on offside line + 1 counter outlet.
            for (int t = 0; t < _spBoxTargets.Count && _spDefendPool.Count > 0; t++)
            {
                (int attId, Vector3 attAnchor) = _spBoxTargets[t];
                int idx = PickBestIndex(_spDefendPool, DefensiveAerialPriority);
                FootballerState marker = TakeAt(_spDefendPool, idx);
                Vector3 anchor = ClampInsidePitch(new Vector3(oppGoalX - attackDirX * defLineDistFromGoal, 0f, attAnchor.Z), 1.5f);
                AssignSetPiecePlayer(marker, TacticalJob.SetPieceBoxMark, anchor, attId, "fk direct box mark",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            while (_spDefendPool.Count > 0)
            {
                FootballerState extra = TakeAt(_spDefendPool, 0);
                Vector3 anchor = ClampInsidePitch(new Vector3(oppGoalX - attackDirX * 36f, 0f, 0f), 2.0f);
                AssignSetPiecePlayer(extra, TacticalJob.SetPieceRestDefence, anchor, null, "fk counter outlet",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }
            return;
        }

        if (wideZone)
        {
            // Wide delivery zone (<= 34 m from goal line, wide flank): 1-2 man wall, high box line, onside attackers.
            float sideSign = spot.Z >= 0f ? 1f : -1f;
            if (defGk != null)
            {
                AssignSetPiecePlayer(defGk, TacticalJob.Shape,
                    new Vector3(oppGoalX - attackDirX * 2.8f, 0f, -sideSign * 1.0f), null, "fk wide def gk claim",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            Vector2 boxCenter = new(oppGoalX - attackDirX * 11.0f, 0f);
            Vector2 spotXZ = new(spot.X, spot.Z);
            Vector2 rayDir = SimMath.SafeNormalize(boxCenter - spotXZ, new Vector2(attackDirX, -sideSign));
            Vector2 perp = new(-rayDir.Y, rayDir.X);
            int wallCount = Math.Min(_spDefendPool.Count >= 6 ? 2 : 1, _spDefendPool.Count);
            Vector2 wallCenter = spotXZ + rayDir * 9.35f;

            for (int w = 0; w < wallCount && _spDefendPool.Count > 0; w++)
            {
                float offset = (w - (wallCount - 1) * 0.5f) * 0.62f;
                Vector2 wPos = wallCenter + perp * offset;
                FootballerState wallPlayer = TakeAt(_spDefendPool, PickNearestIndex(_spDefendPool, new Vector3(wPos.X, 0f, wPos.Y)));
                AssignSetPiecePlayer(wallPlayer, TacticalJob.SetPieceWall,
                    ClampInsidePitch(new Vector3(wPos.X, 0f, wPos.Y), 1.0f), null, "fk wide wall",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            // Attacking short option + 4-5 onside box runners + rest defence.
            if (_spAttackPool.Count >= 2)
            {
                Vector3 shortAnchor = ClampInsidePitch(new Vector3(spot.X - attackDirX * 3.5f, 0f, spot.Z - sideSign * 6.0f), 1.5f);
                FootballerState shortOpt = TakeAt(_spAttackPool, PickNearestIndex(_spAttackPool, shortAnchor));
                AssignSetPiecePlayer(shortOpt, TacticalJob.SetPieceShortOption, shortAnchor, null, "fk wide short option",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            float defLineX = oppGoalX - attackDirX * 13.0f;
            float attLineX = oppGoalX - attackDirX * 13.8f;
            int restCount = _spAttackPool.Count >= 6 ? 3 : (_spAttackPool.Count >= 4 ? 2 : 1);
            int runnerCount = Math.Clamp(_spAttackPool.Count - restCount, 0, 5);
            Span<float> wideRunnerZs = stackalloc float[5] { sideSign * 6.5f, sideSign * 2.0f, -sideSign * 2.0f, -sideSign * 6.5f, -sideSign * 10.5f };

            for (int r = 0; r < runnerCount && _spAttackPool.Count > 0; r++)
            {
                FootballerState runner = TakeAt(_spAttackPool, PickBestIndex(_spAttackPool, AerialBoxPriority));
                Vector3 anchor = ClampInsidePitch(new Vector3(attLineX, 0f, wideRunnerZs[r]), 1.5f);
                _spBoxTargets.Add((runner.Id, anchor));
                AssignSetPiecePlayer(runner, TacticalJob.SetPieceBoxAttack, anchor, null, "fk wide box runner",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            AssignRestDefenceRemaining(_spAttackPool, oppGoalX - attackDirX * 36f,
                restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);

            // Defending high box line marking runners + zonal cover.
            for (int t = 0; t < _spBoxTargets.Count && _spDefendPool.Count > 0; t++)
            {
                (int attId, Vector3 attAnchor) = _spBoxTargets[t];
                FootballerState marker = TakeAt(_spDefendPool, PickBestIndex(_spDefendPool, DefensiveAerialPriority));
                Vector3 anchor = ClampInsidePitch(new Vector3(defLineX, 0f, attAnchor.Z), 1.5f);
                AssignSetPiecePlayer(marker, TacticalJob.SetPieceBoxMark, anchor, attId, "fk wide box mark",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            int defExtra = 0;
            while (_spDefendPool.Count > 0)
            {
                FootballerState def = TakeAt(_spDefendPool, 0);
                Vector3 anchor = defExtra == 0
                    ? ClampInsidePitch(new Vector3(oppGoalX - attackDirX * 35f, 0f, -sideSign * 6f), 2.0f)
                    : ClampInsidePitch(new Vector3(defLineX, 0f, (defExtra % 2 == 0 ? 1f : -1f) * 4f), 1.5f);
                TacticalJob job = defExtra == 0 ? TacticalJob.SetPieceRestDefence : TacticalJob.SetPieceBoxZone;
                defExtra++;
                AssignSetPiecePlayer(def, job, anchor, null, "fk wide def cover",
                    restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }
            return;
        }

        // Deep / midfield free kick (> 34 m from goal line): build-up shape shifted around ball, opponents >= 9.35 m back.
        if (defGk != null)
        {
            AssignSetPiecePlayer(defGk, TacticalJob.Shape,
                new Vector3(oppGoalX - attackDirX * 7.5f, 0f, 0f), null, "fk deep def gk",
                restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        if (_spAttackPool.Count > 0)
        {
            float side = spot.Z >= 0f ? -1f : 1f;
            Vector3 shortOptAnchor = ClampInsidePitch(new Vector3(spot.X + attackDirX * 5.0f, 0f, spot.Z + side * 7.5f), 2.0f);
            FootballerState shortOpt = TakeAt(_spAttackPool, PickNearestIndex(_spAttackPool, shortOptAnchor));
            AssignSetPiecePlayer(shortOpt, TacticalJob.SetPieceShortOption, shortOptAnchor, null, "fk deep short option",
                restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        for (int i = 0; i < _spAttackPool.Count; i++)
        {
            FootballerState p = _spAttackPool[i];
            bool rest = p.Role is TacticalRole.CenterBack or TacticalRole.DefensiveMidfielder;
            Vector3 anchor = ClampInsidePitch(p.Position, 1.5f);
            if (rest)
            {
                float backX = spot.X - attackDirX * 10.0f;
                if ((anchor.X - backX) * attackDirX > 0f)
                    anchor = ClampInsidePitch(new Vector3(backX, 0f, anchor.Z), 2.0f);
            }
            AssignSetPiecePlayer(p, rest ? TacticalJob.SetPieceRestDefence : TacticalJob.Shape,
                anchor, null, "fk deep buildup",
                restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        for (int i = 0; i < _spDefendPool.Count; i++)
        {
            FootballerState def = _spDefendPool[i];
            Vector3 desired = def.Position;
            Vector2 fromSpot = new(desired.X - spot.X, desired.Z - spot.Z);
            if (fromSpot.LengthSquared() < 9.6f * 9.6f)
            {
                // Push nearby opponents cleanly goal-side (toward their own goal, along +attackDirX)
                // at >= 9.6 m so indirect/deep free kicks never trap defenders beside or behind the ball.
                Vector2 retreatDir = new(attackDirX, fromSpot.Y * 0.12f);
                retreatDir = SimMath.SafeNormalize(retreatDir, new Vector2(attackDirX, 0f));
                desired = ClampInsidePitch(
                    new Vector3(spot.X + retreatDir.X * 9.65f, 0f, spot.Z + retreatDir.Y * 9.65f), 1.5f);
            }
            AssignSetPiecePlayer(def, TacticalJob.Shape, desired, null, "fk deep def block",
                restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }
    }

    private void AssignGoalKickShape(
        IReadOnlyList<FootballerState> players,
        TeamId awardedTeam,
        Vector3 spot,
        int? takerId,
        Vector3 takerSetupSpot,
        float attackDirX,
        float homeAttackDirX,
        TeamTacticalProfile attackingProfile,
        TeamTacticalProfile defendingProfile,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        float ownGoalX = -attackDirX * _pitch.HalfLength;
        float oppGoalX = attackDirX * _pitch.HalfLength;

        CollectPools(players, awardedTeam, takerId, out FootballerState? attGk, out FootballerState? defGk);

        AssignTakerIfPresent(players, takerId, takerSetupSpot, tick, outAnchors, "goal kick taker");

        if (attGk != null && attGk.Id != takerId)
        {
            AssignSetPiecePlayer(attGk, TacticalJob.Shape,
                new Vector3(ownGoalX + attackDirX * 4.0f, 0f, 0f), null, "gk att",
                RestartKind.GoalKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        if (defGk != null)
        {
            AssignSetPiecePlayer(defGk, TacticalJob.Shape,
                new Vector3(oppGoalX - attackDirX * 8.0f, 0f, 0f), null, "gk opp gk",
                RestartKind.GoalKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        if (attackingProfile.ShortGoalkeeperDistribution)
        {
            // Short build-up profile: 2 CBs split wide (±12.5 m Z, 12 m from goal line),
            // 2 FBs advance to 27 m wide, DM drops to 19 m central, rest push 36-52 m.
            int cbPlaced = 0;
            int fbPlaced = 0;
            bool dmPlaced = false;
            int fwdIdx = 0;

            for (int i = 0; i < _spAttackPool.Count; i++)
            {
                FootballerState p = _spAttackPool[i];
                Vector3 anchor;
                TacticalJob job;

                if (p.Role == TacticalRole.CenterBack && cbPlaced < 2)
                {
                    float zSign = cbPlaced == 0 ? -1f : 1f;
                    cbPlaced++;
                    anchor = new Vector3(ownGoalX + attackDirX * 12.0f, 0f, zSign * 12.5f);
                    job = TacticalJob.SetPieceShortOption;
                }
                else if (p.Role == TacticalRole.FullBack && fbPlaced < 2)
                {
                    float zSign = fbPlaced == 0 ? -1f : 1f;
                    fbPlaced++;
                    anchor = new Vector3(ownGoalX + attackDirX * 27.0f, 0f, zSign * (_pitch.HalfWidth - 5.0f));
                    job = TacticalJob.SetPieceShortOption;
                }
                else if (!dmPlaced && p.Role is TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder)
                {
                    dmPlaced = true;
                    anchor = new Vector3(ownGoalX + attackDirX * 19.0f, 0f, 0f);
                    job = TacticalJob.SetPieceShortOption;
                }
                else
                {
                    float depth = p.Role == TacticalRole.Striker ? 50.0f : (38.0f + (fwdIdx % 3) * 5.0f);
                    float zSpread = ((fwdIdx % 5) - 2) * 9.5f;
                    fwdIdx++;
                    anchor = new Vector3(ownGoalX + attackDirX * depth, 0f, zSpread);
                    job = TacticalJob.Shape;
                }

                AssignSetPiecePlayer(p, job, ClampInsidePitch(anchor, 2.0f), null, "gk short buildup",
                    RestartKind.GoalKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }
        }
        else
        {
            // Long distribution profile: defenders hold 18-22 m, mids/strikers cluster 38-54 m for aerial duels.
            int backIdx = 0;
            int longIdx = 0;
            for (int i = 0; i < _spAttackPool.Count; i++)
            {
                FootballerState p = _spAttackPool[i];
                if (p.Role is TacticalRole.CenterBack or TacticalRole.FullBack)
                {
                    float zSpread = (backIdx - 1.5f) * 11.0f;
                    backIdx++;
                    Vector3 anchor = ClampInsidePitch(new Vector3(ownGoalX + attackDirX * 20.0f, 0f, zSpread), 2.0f);
                    AssignSetPiecePlayer(p, TacticalJob.SetPieceRestDefence, anchor, null, "gk long rest defence",
                        RestartKind.GoalKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
                }
                else
                {
                    float depth = p.Role == TacticalRole.Striker ? 53.0f : (40.0f + (longIdx % 3) * 4.5f);
                    float zSpread = ((longIdx % 5) - 2) * 7.5f;
                    longIdx++;
                    Vector3 anchor = ClampInsidePitch(new Vector3(ownGoalX + attackDirX * depth, 0f, zSpread), 2.0f);
                    AssignSetPiecePlayer(p, TacticalJob.SetPieceBoxAttack, anchor, null, "gk long aerial cluster",
                        RestartKind.GoalKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
                }
            }
        }

        // Defending team: strictly outside penalty area, press height scaled by PressingIntensity01.
        float pressT = Math.Clamp(defendingProfile.PressingIntensity01, 0f, 1f);
        float pressBaseDist = 32.0f + (18.5f - 32.0f) * pressT;
        int defIdx = 0;
        for (int i = 0; i < _spDefendPool.Count; i++)
        {
            FootballerState def = _spDefendPool[i];
            float lineOffset = def.Role switch
            {
                TacticalRole.Striker or TacticalRole.Winger => 0f,
                TacticalRole.CentralMidfielder or TacticalRole.DefensiveMidfielder => 11.0f,
                _ => 24.0f
            };
            float zSpread = ((defIdx % 5) - 2) * 9.0f;
            defIdx++;
            Vector3 anchor = ClampInsidePitch(new Vector3(ownGoalX + attackDirX * (pressBaseDist + lineOffset), 0f, zSpread), 2.0f);
            AssignSetPiecePlayer(def, TacticalJob.Shape, anchor, null, "gk def press block",
                RestartKind.GoalKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }
    }

    private void AssignPenaltyShape(
        IReadOnlyList<FootballerState> players,
        TeamId awardedTeam,
        Vector3 spot,
        int? takerId,
        Vector3 takerSetupSpot,
        float attackDirX,
        float homeAttackDirX,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        float oppGoalX = attackDirX * _pitch.HalfLength;
        float ownGoalX = -attackDirX * _pitch.HalfLength;

        CollectPools(players, awardedTeam, takerId, out FootballerState? attGk, out FootballerState? defGk);

        AssignTakerIfPresent(players, takerId, takerSetupSpot, tick, outAnchors, "penalty taker");

        if (attGk != null)
        {
            AssignSetPiecePlayer(attGk, TacticalJob.Shape,
                new Vector3(ownGoalX + attackDirX * 6.0f, 0f, 0f), null, "penalty att gk",
                RestartKind.PenaltyKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // Defending GK centered on goal line facing taker.
        if (defGk != null)
        {
            AssignSetPiecePlayer(defGk, TacticalJob.Shape,
                new Vector3(oppGoalX - attackDirX * 0.15f, 0f, 0f), null, "penalty def gk",
                RestartKind.PenaltyKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }

        // Other outfield players line up along 17.4 m from goal line, outside the 9.15 m D-arc
        // across Z in [-14.0, -6.8] U [6.8, 14.0], alternating attackers and defenders.
        Span<float> edgeZs = stackalloc float[12]
        {
            -7.0f, 7.0f, -8.8f, 8.8f, -10.6f, 10.6f, -12.4f, 12.4f, -14.0f, 14.0f, -15.6f, 15.6f
        };

        int slotIndex = 0;
        int attCursor = 0;
        int defCursor = 0;
        while (attCursor < _spAttackPool.Count || defCursor < _spDefendPool.Count)
        {
            if (attCursor < _spAttackPool.Count)
            {
                FootballerState att = _spAttackPool[attCursor++];
                float rowDepth = 17.4f + (slotIndex / edgeZs.Length) * 2.4f;
                float z = edgeZs[slotIndex % edgeZs.Length];
                slotIndex++;
                Vector3 anchor = ClampInsidePitch(new Vector3(oppGoalX - attackDirX * rowDepth, 0f, z), 1.5f);
                AssignSetPiecePlayer(att, TacticalJob.SetPieceBoxAttack, anchor, null, "penalty rebound runner",
                    RestartKind.PenaltyKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }

            if (defCursor < _spDefendPool.Count)
            {
                FootballerState def = _spDefendPool[defCursor++];
                float rowDepth = 17.4f + (slotIndex / edgeZs.Length) * 2.4f;
                float z = edgeZs[slotIndex % edgeZs.Length];
                slotIndex++;
                Vector3 anchor = ClampInsidePitch(new Vector3(oppGoalX - attackDirX * rowDepth, 0f, z), 1.5f);
                AssignSetPiecePlayer(def, TacticalJob.SetPieceBoxMark, anchor, null, "penalty rebound marker",
                    RestartKind.PenaltyKick, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
            }
        }
    }

    private void AssignKickoffShape(
        IReadOnlyList<FootballerState> players,
        TeamId kickoffTeam,
        Vector3 spot,
        int? takerId,
        Vector3 takerSetupSpot,
        float attackDirX,
        float homeAttackDirX,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        int activeRosterCount = 0;
        for (int i = 0; i < players.Count; i++)
        {
            if (!players[i].IsSubstitutedOrInjured)
                activeRosterCount++;
        }
        int teamSize = Math.Max(1, activeRosterCount / 2);

        // Pick one kickoff support teammate (prefer Striker / #9, else CentralMidfielder, else nearest non-GK)
        // to sit 3.5 m behind / 2.5 m beside the spot for an immediate legal kickoff pass.
        FootballerState? supportTeammate = null;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != kickoffTeam || p.Id == takerId || p.Role == TacticalRole.Goalkeeper)
                continue;

            if (p.Role == TacticalRole.Striker)
            {
                if (supportTeammate == null || supportTeammate.Role != TacticalRole.Striker || p.Id < supportTeammate.Id)
                    supportTeammate = p;
            }
            else if (supportTeammate == null ||
                     (supportTeammate.Role != TacticalRole.Striker && p.Role == TacticalRole.CentralMidfielder && supportTeammate.Role != TacticalRole.CentralMidfielder))
            {
                supportTeammate = p;
            }
        }

        int homeSlotIdx = 0;
        int awaySlotIdx = 0;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch) continue;
            int localSlot = p.Team == TeamId.Home ? ++homeSlotIdx : ++awaySlotIdx;

            if (takerId == p.Id)
            {
                AssignSetPieceDirect(p, TacticalJob.SetPieceTaker, takerSetupSpot, null, "kickoff taker", tick, outAnchors);
                continue;
            }

            if (supportTeammate != null && p.Id == supportTeammate.Id)
            {
                Vector3 supportSpot = new(-attackDirX * 3.5f, 0f, -2.5f);
                AssignSetPiecePlayer(p, TacticalJob.SetPieceShortOption, supportSpot, null, "kickoff support",
                    RestartKind.Kickoff, kickoffTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
                continue;
            }

            float sideDir = p.Team == TeamId.Home ? -homeAttackDirX : homeAttackDirX;
            float playerAttackDirX = -sideDir;
            int slotShirt = p.ShirtNumber >= 1 && p.ShirtNumber <= teamSize ? p.ShirtNumber : localSlot;
            var (_, normX, normZ) = TeamTacticalCoordinator.GetFormationRoleAndSlot(slotShirt, teamSize);

            float halfX = sideDir * ((1.0f - (normX + 1.0f) * 0.42f) * (_pitch.HalfLength * 0.85f));
            float z = playerAttackDirX * normZ * (_pitch.HalfWidth * 0.72f);

            if (p.Team != kickoffTeam)
            {
                Vector2 pos2 = new(halfX, z);
                if (pos2.Length() < 9.5f)
                {
                    pos2 = SimMath.SafeNormalize(pos2, new Vector2(sideDir, 0f)) * 9.5f;
                    halfX = pos2.X;
                    z = pos2.Y;
                }
            }

            AssignSetPiecePlayer(p, TacticalJob.Shape, new Vector3(halfX, 0f, z), null, "kickoff shape",
                RestartKind.Kickoff, kickoffTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }
    }

    private void CollectPools(
        IReadOnlyList<FootballerState> players,
        TeamId awardedTeam,
        int? takerId,
        out FootballerState? attackingGk,
        out FootballerState? defendingGk)
    {
        _spAttackPool.Clear();
        _spDefendPool.Clear();
        attackingGk = null;
        defendingGk = null;

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Id == takerId)
                continue;

            if (p.Team == awardedTeam)
            {
                if (p.Role == TacticalRole.Goalkeeper && attackingGk == null)
                    attackingGk = p;
                else
                    _spAttackPool.Add(p);
            }
            else
            {
                if (p.Role == TacticalRole.Goalkeeper && defendingGk == null)
                    defendingGk = p;
                else
                    _spDefendPool.Add(p);
            }
        }
    }

    private void AssignTakerIfPresent(
        IReadOnlyList<FootballerState> players,
        int? takerId,
        Vector3 takerSetupSpot,
        int tick,
        Dictionary<int, Vector3>? outAnchors,
        string reason)
    {
        if (!takerId.HasValue) return;
        int id = takerId.Value;
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i].Id == id && players[i].IsActiveOnPitch)
            {
                AssignSetPieceDirect(players[i], TacticalJob.SetPieceTaker, takerSetupSpot, null, reason, tick, outAnchors);
                return;
            }
        }
    }

    private void AssignSetPiecePlayer(
        FootballerState player,
        TacticalJob job,
        Vector3 desiredAnchor,
        int? targetPlayerId,
        string reason,
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 restartSpot,
        int? takerId,
        float homeAttackDirX,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        // Enforce IFAB encroachment laws on every generated anchor so shapes are 100% legal on every pitch/squad size.
        Vector3 legalAnchor = MatchRulesEngine.ClampToLegalStoppagePosition(
            desiredAnchor, player.Team, player.Role, player.Id,
            restartKind, awardedTeam, restartSpot, takerId, homeAttackDirX, _pitch);

        // Keep non-wall teammates cleanly separated so no two set-piece anchors ever stack on top of each other.
        float minSep = job == TacticalJob.Shape ? 5.2f : 2.5f;
        if (job != TacticalJob.SetPieceWall && HasNearbyAssignedAnchor(legalAnchor, minSep))
        {
            float step = job == TacticalJob.Shape ? 5.6f : 3.0f;
            float diag = step * 0.78f;
            Span<Vector2> offsets = stackalloc Vector2[8]
            {
                new Vector2(0f, step), new Vector2(0f, -step),
                new Vector2(-step, 0f), new Vector2(step, 0f),
                new Vector2(-diag, diag), new Vector2(-diag, -diag),
                new Vector2(diag, diag), new Vector2(diag, -diag)
            };
            for (int k = 0; k < offsets.Length; k++)
            {
                Vector3 candidate = ClampInsidePitch(
                    new Vector3(legalAnchor.X + offsets[k].X, 0f, legalAnchor.Z + offsets[k].Y), 1.0f);
                candidate = MatchRulesEngine.ClampToLegalStoppagePosition(
                    candidate, player.Team, player.Role, player.Id,
                    restartKind, awardedTeam, restartSpot, takerId, homeAttackDirX, _pitch);
                if (!HasNearbyAssignedAnchor(candidate, minSep))
                {
                    legalAnchor = candidate;
                    break;
                }
            }
        }

        AssignSetPieceDirect(player, job, legalAnchor, targetPlayerId, reason, tick, outAnchors);
    }

    private bool HasNearbyAssignedAnchor(Vector3 candidate, float minSeparationMeters)
    {
        float minDistSq = minSeparationMeters * minSeparationMeters;
        foreach (var kv in _assignments)
        {
            Vector3 existing = kv.Value.Anchor;
            float dx = existing.X - candidate.X;
            float dz = existing.Z - candidate.Z;
            if (dx * dx + dz * dz < minDistSq)
                return true;
        }
        return false;
    }

    private void AssignSetPieceDirect(
        FootballerState player,
        TacticalJob job,
        Vector3 anchor,
        int? targetPlayerId,
        string reason,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        _assignments[player.Id] = new TeamJobAssignment(job, anchor, targetPlayerId, reason);
        _assignedAtTick[player.Id] = tick;
        if (outAnchors != null)
            outAnchors[player.Id] = anchor;
    }

    private void AssignRestDefenceRemaining(
        List<FootballerState> pool,
        float restX,
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 spot,
        int? takerId,
        float homeAttackDirX,
        int tick,
        Dictionary<int, Vector3>? outAnchors)
    {
        Span<float> restZs = stackalloc float[4] { -9.0f, 9.0f, 0f, -16.0f };
        int idx = 0;
        while (pool.Count > 0)
        {
            FootballerState cover = TakeAt(pool, 0);
            float z = restZs[idx % restZs.Length];
            idx++;
            Vector3 anchor = ClampInsidePitch(new Vector3(restX, 0f, z), 2.0f);
            AssignSetPiecePlayer(cover, TacticalJob.SetPieceRestDefence, anchor, null, "set-piece rest defence",
                restartKind, awardedTeam, spot, takerId, homeAttackDirX, tick, outAnchors);
        }
    }

    private Vector3 ClampInsidePitch(Vector3 pos, float margin) => new(
        Math.Clamp(pos.X, -_pitch.HalfLength + margin, _pitch.HalfLength - margin),
        0f,
        Math.Clamp(pos.Z, -_pitch.HalfWidth + margin, _pitch.HalfWidth - margin));

    private static float AerialBoxPriority(FootballerState p)
    {
        float roleScore = p.Role switch
        {
            TacticalRole.CenterBack => 12f,
            TacticalRole.Striker => 11f,
            TacticalRole.DefensiveMidfielder => 7f,
            TacticalRole.CentralMidfielder => 6f,
            TacticalRole.Winger => 5f,
            _ => 2f
        };
        return roleScore + p.Attributes.Strength01 * 5f + p.Attributes.Balance01 * 2f +
               (p.Attributes.HeightMeters - FootballerState.PlayerHeight) * 28f;
    }

    private static float DefensiveAerialPriority(FootballerState p)
    {
        float roleScore = p.Role switch
        {
            TacticalRole.CenterBack => 14f,
            TacticalRole.DefensiveMidfielder => 10f,
            TacticalRole.FullBack => 7f,
            TacticalRole.CentralMidfielder => 6f,
            TacticalRole.Striker => 5f,
            _ => 3f
        };
        return roleScore + p.Attributes.Strength01 * 5f + p.Attributes.Tackling01 * 3f +
               (p.Attributes.HeightMeters - FootballerState.PlayerHeight) * 28f;
    }

    private static int PickBestIndex(List<FootballerState> pool, Func<FootballerState, float> scorer)
    {
        int bestIdx = 0;
        float bestScore = float.NegativeInfinity;
        int bestId = int.MaxValue;
        for (int i = 0; i < pool.Count; i++)
        {
            FootballerState p = pool[i];
            float score = scorer(p);
            if (i == 0 || score > bestScore + 1e-4f || (MathF.Abs(score - bestScore) <= 1e-4f && p.Id < bestId))
            {
                bestIdx = i;
                bestScore = score;
                bestId = p.Id;
            }
        }
        return bestIdx;
    }

    private static int PickNearestIndex(List<FootballerState> pool, Vector3 target)
    {
        int bestIdx = 0;
        float bestDistSq = float.MaxValue;
        int bestId = int.MaxValue;
        for (int i = 0; i < pool.Count; i++)
        {
            FootballerState p = pool[i];
            float dx = p.Position.X - target.X;
            float dz = p.Position.Z - target.Z;
            float dSq = dx * dx + dz * dz;
            if (i == 0 || dSq < bestDistSq - 1e-4f || (MathF.Abs(dSq - bestDistSq) <= 1e-4f && p.Id < bestId))
            {
                bestIdx = i;
                bestDistSq = dSq;
                bestId = p.Id;
            }
        }
        return bestIdx;
    }

    private static FootballerState TakeAt(List<FootballerState> pool, int index)
    {
        FootballerState item = pool[index];
        pool.RemoveAt(index);
        return item;
    }
}
