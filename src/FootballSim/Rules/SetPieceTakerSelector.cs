using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;

namespace FootballSim.Rules;

/// <summary>
/// Deterministic, role- and attribute-aware specialist taker selector for all six restart kinds
/// (Stage SP3). Replaces naive "nearest player" selection while respecting pre-match human lock
/// preferences and in-match take-set-piece eligibility.
/// </summary>
public static class SetPieceTakerSelector
{
    private const float DirectFreeKickTakerMaxDistanceMeters = 30.0f;
    private const float DirectFreeKickShapeMaxDistanceMeters = 28.0f;
    private const float WideFreeKickDeliveryDepthMeters = 34.0f;
    private const float ThrowInFlankSpecialistRadiusMeters = 18.0f;
    private const float ThrowInSameFlankDistanceBonusMeters = 1.5f;

    /// <summary>
    /// Selects the deterministic set-piece taker for <paramref name="restartKind"/> awarded to
    /// <paramref name="awardedTeam"/> at <paramref name="spot"/>.
    /// </summary>
    public static FootballerState? SelectTaker(
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 spot,
        IReadOnlyList<FootballerState> players,
        float homeAttackDirX,
        PitchDimensions pitch,
        int? humanPlayerId = null,
        HumanSetPiecePreference humanPreference = HumanSetPiecePreference.RoleAppropriate)
    {
        if (restartKind == RestartKind.None || players.Count == 0)
            return null;

        FootballerState? human = FindActiveTeammate(players, awardedTeam, humanPlayerId);
        if (human != null && humanPreference == HumanSetPiecePreference.AlwaysTakeTeamSetPieces &&
            CanHumanRequestTakeSetPiece(human, restartKind, awardedTeam))
        {
            return human;
        }

        int? excludeId = human != null && humanPreference == HumanSetPiecePreference.NeverAutoTake
            ? human.Id
            : null;

        FootballerState? selected = SelectByRestartKind(
            restartKind, awardedTeam, spot, players, homeAttackDirX, pitch, excludeId);

        if (selected != null)
            return selected;

        // If NeverAutoTake excluded the only eligible active player, fall back without exclusion.
        if (excludeId.HasValue)
        {
            selected = SelectByRestartKind(
                restartKind, awardedTeam, spot, players, homeAttackDirX, pitch, excludePlayerId: null);
        }

        return selected;
    }

    /// <summary>
    /// Returns true when <paramref name="player"/> is legally eligible to take
    /// <paramref name="restartKind"/> via <c>RequestTakeSetPiece()</c> or
    /// <see cref="HumanSetPiecePreference.AlwaysTakeTeamSetPieces"/>.
    /// Never overrides GK goal kicks unless the player is a goalkeeper.
    /// </summary>
    public static bool CanHumanRequestTakeSetPiece(
        FootballerState player,
        RestartKind restartKind,
        TeamId awardedTeam)
    {
        if (!player.IsActiveOnPitch || player.Team != awardedTeam || restartKind == RestartKind.None)
            return false;

        if (restartKind == RestartKind.GoalKick)
            return player.Role == TacticalRole.Goalkeeper;

        return player.Role != TacticalRole.Goalkeeper;
    }

    /// <summary>
    /// True when a free kick lies in the direct-shot tactical zone (&lt;= 28 m from the opponent goal
    /// in central or half-space corridors).
    /// </summary>
    public static bool IsDirectShotFreeKickZone(Vector3 spot, float attackDirX, PitchDimensions pitch)
    {
        float oppGoalX = attackDirX * pitch.HalfLength;
        float distToGoal = Vector2.Distance(new Vector2(spot.X, spot.Z), new Vector2(oppGoalX, 0f));
        return distToGoal <= DirectFreeKickShapeMaxDistanceMeters && MathF.Abs(spot.Z) <= 21.0f;
    }

    /// <summary>
    /// True when a free kick lies in the wide attacking delivery zone (within 34 m of the opponent
    /// goal line, outside the direct-shot central corridor).
    /// </summary>
    public static bool IsWideDeliveryFreeKickZone(Vector3 spot, float attackDirX, PitchDimensions pitch)
    {
        if (IsDirectShotFreeKickZone(spot, attackDirX, pitch))
            return false;

        float distToOppGoalLine = MathF.Abs(attackDirX * pitch.HalfLength - spot.X);
        return distToOppGoalLine <= WideFreeKickDeliveryDepthMeters;
    }

    private static FootballerState? SelectByRestartKind(
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 spot,
        IReadOnlyList<FootballerState> players,
        float homeAttackDirX,
        PitchDimensions pitch,
        int? excludePlayerId)
    {
        float attackDirX = awardedTeam == TeamId.Home ? homeAttackDirX : -homeAttackDirX;

        return restartKind switch
        {
            RestartKind.GoalKick => SelectGoalKickTaker(awardedTeam, players, excludePlayerId),
            RestartKind.CornerKick => SelectCornerTaker(awardedTeam, players, excludePlayerId),
            RestartKind.PenaltyKick => SelectPenaltyTaker(awardedTeam, players, excludePlayerId),
            RestartKind.ThrowIn => SelectThrowInTaker(awardedTeam, spot, players, excludePlayerId),
            RestartKind.Kickoff => SelectKickoffTaker(awardedTeam, players, excludePlayerId),
            RestartKind.FreeKick or RestartKind.IndirectFreeKick =>
                SelectFreeKickTaker(awardedTeam, spot, players, attackDirX, pitch, excludePlayerId),
            _ => SelectNearestOutfielder(awardedTeam, spot, players, excludePlayerId)
        };
    }

    private static FootballerState? SelectGoalKickTaker(
        TeamId awardedTeam,
        IReadOnlyList<FootballerState> players,
        int? excludePlayerId)
    {
        FootballerState? gk = null;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Id == excludePlayerId) continue;
            if (p.Role == TacticalRole.Goalkeeper && (gk == null || p.Id < gk.Id))
                gk = p;
        }
        if (gk != null)
            return gk;

        // Fallback if GK was sent off: highest ShotPowerMax active outfielder.
        FootballerState? best = null;
        float bestPower = float.NegativeInfinity;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Id == excludePlayerId) continue;
            float power = p.Attributes.ShotPowerMax;
            if (best == null || power > bestPower + 1e-4f || (MathF.Abs(power - bestPower) <= 1e-4f && p.Id < best.Id))
            {
                best = p;
                bestPower = power;
            }
        }
        return best;
    }

    private static FootballerState? SelectCornerTaker(
        TeamId awardedTeam,
        IReadOnlyList<FootballerState> players,
        int? excludePlayerId)
    {
        FootballerState? best = null;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Role == TacticalRole.Goalkeeper || p.Id == excludePlayerId)
                continue;

            float roleBonus = p.Role switch
            {
                TacticalRole.Winger => 0.06f,
                TacticalRole.FullBack => 0.05f,
                TacticalRole.CentralMidfielder => 0.04f,
                TacticalRole.CenterBack => -0.05f,
                TacticalRole.Striker => -0.05f,
                _ => 0f
            };

            float score = 0.55f * p.Attributes.FootAccuracy01
                        + 0.25f * p.Attributes.Composure01
                        + 0.20f * ShotPowerNorm(p.Attributes)
                        + roleBonus;

            if (IsBetterScore(score, p.Id, bestScore, best))
            {
                best = p;
                bestScore = score;
            }
        }

        return best ?? SelectAnyActiveTeammate(awardedTeam, players, excludePlayerId);
    }

    private static FootballerState? SelectFreeKickTaker(
        TeamId awardedTeam,
        Vector3 spot,
        IReadOnlyList<FootballerState> players,
        float attackDirX,
        PitchDimensions pitch,
        int? excludePlayerId)
    {
        float oppGoalX = attackDirX * pitch.HalfLength;
        float distToOppGoal = Vector2.Distance(new Vector2(spot.X, spot.Z), new Vector2(oppGoalX, 0f));

        // Direct free kick in shooting range (<= 30 m): pure dead-ball strike specialist.
        if (distToOppGoal <= DirectFreeKickTakerMaxDistanceMeters)
        {
            FootballerState? best = null;
            float bestScore = float.NegativeInfinity;

            for (int i = 0; i < players.Count; i++)
            {
                FootballerState p = players[i];
                if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Role == TacticalRole.Goalkeeper || p.Id == excludePlayerId)
                    continue;

                float score = 0.50f * p.Attributes.EffectiveFinishingAccuracy01
                            + 0.30f * ShotPowerNorm(p.Attributes)
                            + 0.20f * p.Attributes.Composure01;

                if (IsBetterScore(score, p.Id, bestScore, best))
                {
                    best = p;
                    bestScore = score;
                }
            }

            return best ?? SelectAnyActiveTeammate(awardedTeam, players, excludePlayerId);
        }

        // Wide attacking-third delivery zone: use the corner/delivery specialist.
        if (IsWideDeliveryFreeKickZone(spot, attackDirX, pitch))
            return SelectCornerTaker(awardedTeam, players, excludePlayerId);

        // Deep/midfield free kick: nearest FullBack / DM / CB / CM for fast deep distribution.
        FootballerState? bestDeep = null;
        float bestDist = float.MaxValue;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Role == TacticalRole.Goalkeeper || p.Id == excludePlayerId)
                continue;

            bool deepRole = p.Role is TacticalRole.FullBack or TacticalRole.DefensiveMidfielder
                or TacticalRole.CenterBack or TacticalRole.CentralMidfielder;
            if (!deepRole)
                continue;

            float d = Vector2.Distance(new Vector2(p.Position.X, p.Position.Z), new Vector2(spot.X, spot.Z));
            if (bestDeep == null || d < bestDist - 1e-4f || (MathF.Abs(d - bestDist) <= 1e-4f && p.Id < bestDeep.Id))
            {
                bestDeep = p;
                bestDist = d;
            }
        }

        return bestDeep ?? SelectNearestOutfielder(awardedTeam, spot, players, excludePlayerId);
    }

    private static FootballerState? SelectPenaltyTaker(
        TeamId awardedTeam,
        IReadOnlyList<FootballerState> players,
        int? excludePlayerId)
    {
        FootballerState? best = null;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Role == TacticalRole.Goalkeeper || p.Id == excludePlayerId)
                continue;

            float roleBonus = p.Role switch
            {
                TacticalRole.Striker => 0.06f,
                TacticalRole.CentralMidfielder => 0.03f,
                TacticalRole.Winger => 0.02f,
                _ => 0f
            };

            float score = 0.45f * p.Attributes.Composure01
                        + 0.35f * p.Attributes.EffectiveFinishingAccuracy01
                        + 0.20f * ShotPowerNorm(p.Attributes)
                        + roleBonus;

            if (IsBetterScore(score, p.Id, bestScore, best))
            {
                best = p;
                bestScore = score;
            }
        }

        return best ?? SelectAnyActiveTeammate(awardedTeam, players, excludePlayerId);
    }

    private static FootballerState? SelectThrowInTaker(
        TeamId awardedTeam,
        Vector3 spot,
        IReadOnlyList<FootballerState> players,
        int? excludePlayerId)
    {
        FootballerState? bestFlankSpecialist = null;
        float bestSpecialistCost = float.MaxValue;
        float spotSideSign = spot.Z >= 0f ? 1f : -1f;

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Role == TacticalRole.Goalkeeper || p.Id == excludePlayerId)
                continue;

            if (p.Role is not (TacticalRole.FullBack or TacticalRole.Winger))
                continue;

            float d = Vector2.Distance(new Vector2(p.Position.X, p.Position.Z), new Vector2(spot.X, spot.Z));
            if (d > ThrowInFlankSpecialistRadiusMeters)
                continue;

            bool sameFlank = p.Position.Z * spotSideSign >= -1.0f;
            float cost = d - (sameFlank ? ThrowInSameFlankDistanceBonusMeters : 0f)
                           - (p.Role == TacticalRole.FullBack ? 0.5f : 0f);

            if (bestFlankSpecialist == null || cost < bestSpecialistCost - 1e-4f ||
                (MathF.Abs(cost - bestSpecialistCost) <= 1e-4f && p.Id < bestFlankSpecialist.Id))
            {
                bestFlankSpecialist = p;
                bestSpecialistCost = cost;
            }
        }

        return bestFlankSpecialist ?? SelectNearestOutfielder(awardedTeam, spot, players, excludePlayerId);
    }

    private static FootballerState? SelectKickoffTaker(
        TeamId awardedTeam,
        IReadOnlyList<FootballerState> players,
        int? excludePlayerId)
    {
        int activeRosterCount = 0;
        for (int i = 0; i < players.Count; i++)
        {
            if (!players[i].IsSubstitutedOrInjured)
                activeRosterCount++;
        }
        int teamSize = Math.Max(1, activeRosterCount / 2);
        int preferredShirt = teamSize >= 8 ? 8 : 4;

        // First: preferred kickoff shirt (#8 in 11v11, #4 in 5v5) so #9 is free as kickoff support / human lock.
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (p.IsActiveOnPitch && p.Team == awardedTeam && p.Id != excludePlayerId &&
                p.Role != TacticalRole.Goalkeeper && p.ShirtNumber == preferredShirt)
            {
                return p;
            }
        }

        // Second: active Striker, then CentralMidfielder, then nearest outfielder.
        FootballerState? striker = null;
        FootballerState? cm = null;
        FootballerState? anyOutfielder = null;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Id == excludePlayerId || p.Role == TacticalRole.Goalkeeper)
                continue;

            if (p.Role == TacticalRole.Striker && (striker == null || p.Id < striker.Id))
                striker = p;
            if (p.Role == TacticalRole.CentralMidfielder && (cm == null || p.Id < cm.Id))
                cm = p;
            if (anyOutfielder == null || p.Id < anyOutfielder.Id)
                anyOutfielder = p;
        }

        return striker ?? cm ?? anyOutfielder ?? SelectAnyActiveTeammate(awardedTeam, players, excludePlayerId);
    }

    private static FootballerState? SelectNearestOutfielder(
        TeamId awardedTeam,
        Vector3 spot,
        IReadOnlyList<FootballerState> players,
        int? excludePlayerId)
    {
        FootballerState? best = null;
        float bestDist = float.MaxValue;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Role == TacticalRole.Goalkeeper || p.Id == excludePlayerId)
                continue;

            float d = Vector2.Distance(new Vector2(p.Position.X, p.Position.Z), new Vector2(spot.X, spot.Z));
            if (best == null || d < bestDist - 1e-4f || (MathF.Abs(d - bestDist) <= 1e-4f && p.Id < best.Id))
            {
                best = p;
                bestDist = d;
            }
        }

        return best ?? SelectAnyActiveTeammate(awardedTeam, players, excludePlayerId);
    }

    private static FootballerState? SelectAnyActiveTeammate(
        TeamId awardedTeam,
        IReadOnlyList<FootballerState> players,
        int? excludePlayerId)
    {
        FootballerState? best = null;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch || p.Team != awardedTeam || p.Id == excludePlayerId)
                continue;
            if (best == null || p.Id < best.Id)
                best = p;
        }
        return best;
    }

    private static FootballerState? FindActiveTeammate(
        IReadOnlyList<FootballerState> players,
        TeamId team,
        int? playerId)
    {
        if (!playerId.HasValue)
            return null;
        int id = playerId.Value;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (p.Id == id && p.Team == team && p.IsActiveOnPitch)
                return p;
        }
        return null;
    }

    private static float ShotPowerNorm(PlayerAttributes attributes) =>
        Math.Clamp((attributes.ShotPowerMax - 20.0f) / 16.0f, 0.0f, 1.0f);

    private static bool IsBetterScore(float score, int id, float bestScore, FootballerState? best) =>
        best == null || score > bestScore + 1e-4f || (MathF.Abs(score - bestScore) <= 1e-4f && id < best.Id);
}
