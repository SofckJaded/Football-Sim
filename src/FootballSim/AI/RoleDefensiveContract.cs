using System;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Tactics;

namespace FootballSim.AI;

/// <summary>
/// Per-role defensive permissions, travel limits, and longitudinal/lateral anchors.
/// Read by every defensive subsystem (<see cref="TeamTacticalCoordinator"/>, <see cref="TeamJobCoordinator"/>,
/// <see cref="BallResponderElection"/>, and <see cref="PressPolicy"/>) so tightening one role's leash
/// never spills duties onto an unguarded role.
/// </summary>
public readonly record struct RoleDefensiveSpec(
    bool CanTakeCoverDefender,
    bool CanTakeMarker,
    bool AllowOppositeFlankDefending,
    float MaxCoverAheadOfBandMeters,
    float MaxOwnFlankAdvanceWideMeters,
    float MaxOwnFlankAdvanceCentralMeters,
    float MaxMarkerAssignTravelMeters,
    float MaxMarkerAssignAheadTravelMeters,
    float MaxMarkerHoldSeparationMeters,
    float DefendingRoleOffsetMeters,
    float OwnThirdCollapseMeters);

/// <summary>
/// Single authoritative defensive contract table for all outfield roles (zero allocations, pure read-only queries).
/// </summary>
public static class RoleDefensiveContract
{
    private static readonly RoleDefensiveSpec CenterBackSpec = new(
        CanTakeCoverDefender: true,
        CanTakeMarker: true,
        AllowOppositeFlankDefending: false,
        MaxCoverAheadOfBandMeters: 3.0f,
        MaxOwnFlankAdvanceWideMeters: 3.0f,
        MaxOwnFlankAdvanceCentralMeters: 3.0f,
        MaxMarkerAssignTravelMeters: 18.0f,
        MaxMarkerAssignAheadTravelMeters: 10.0f,
        MaxMarkerHoldSeparationMeters: 18.0f,
        DefendingRoleOffsetMeters: -4.0f,
        OwnThirdCollapseMeters: -5.5f);

    private static readonly RoleDefensiveSpec FullBackSpec = new(
        CanTakeCoverDefender: true,
        CanTakeMarker: true,
        AllowOppositeFlankDefending: false,
        MaxCoverAheadOfBandMeters: 4.5f,
        MaxOwnFlankAdvanceWideMeters: 10.0f,
        MaxOwnFlankAdvanceCentralMeters: 4.5f,
        MaxMarkerAssignTravelMeters: 18.0f,
        MaxMarkerAssignAheadTravelMeters: 10.0f,
        MaxMarkerHoldSeparationMeters: 18.0f,
        DefendingRoleOffsetMeters: -4.0f,
        OwnThirdCollapseMeters: -7.5f);

    private static readonly RoleDefensiveSpec DefensiveMidfielderSpec = new(
        CanTakeCoverDefender: true,
        CanTakeMarker: true,
        AllowOppositeFlankDefending: true,
        MaxCoverAheadOfBandMeters: float.PositiveInfinity,
        MaxOwnFlankAdvanceWideMeters: float.PositiveInfinity,
        MaxOwnFlankAdvanceCentralMeters: float.PositiveInfinity,
        MaxMarkerAssignTravelMeters: 16.0f,
        MaxMarkerAssignAheadTravelMeters: 16.0f,
        MaxMarkerHoldSeparationMeters: 20.0f,
        DefendingRoleOffsetMeters: -5.5f,
        OwnThirdCollapseMeters: -10.5f);

    private static readonly RoleDefensiveSpec CentralMidfielderSpec = new(
        CanTakeCoverDefender: true,
        CanTakeMarker: true,
        AllowOppositeFlankDefending: true,
        MaxCoverAheadOfBandMeters: float.PositiveInfinity,
        MaxOwnFlankAdvanceWideMeters: float.PositiveInfinity,
        MaxOwnFlankAdvanceCentralMeters: float.PositiveInfinity,
        MaxMarkerAssignTravelMeters: 16.0f,
        MaxMarkerAssignAheadTravelMeters: 16.0f,
        MaxMarkerHoldSeparationMeters: 20.0f,
        DefendingRoleOffsetMeters: -8.0f,
        OwnThirdCollapseMeters: -14.5f);

    private static readonly RoleDefensiveSpec WingerSpec = new(
        CanTakeCoverDefender: true,
        CanTakeMarker: true,
        AllowOppositeFlankDefending: false,
        MaxCoverAheadOfBandMeters: float.PositiveInfinity,
        MaxOwnFlankAdvanceWideMeters: float.PositiveInfinity,
        MaxOwnFlankAdvanceCentralMeters: float.PositiveInfinity,
        MaxMarkerAssignTravelMeters: 15.0f,
        MaxMarkerAssignAheadTravelMeters: 15.0f,
        MaxMarkerHoldSeparationMeters: 18.0f,
        DefendingRoleOffsetMeters: -10.0f,
        OwnThirdCollapseMeters: -13.5f);

    private static readonly RoleDefensiveSpec StrikerSpec = new(
        CanTakeCoverDefender: false,
        CanTakeMarker: false,
        AllowOppositeFlankDefending: true,
        MaxCoverAheadOfBandMeters: 0f,
        MaxOwnFlankAdvanceWideMeters: float.PositiveInfinity,
        MaxOwnFlankAdvanceCentralMeters: float.PositiveInfinity,
        MaxMarkerAssignTravelMeters: 0f,
        MaxMarkerAssignAheadTravelMeters: 0f,
        MaxMarkerHoldSeparationMeters: 0f,
        DefendingRoleOffsetMeters: -11.75f,
        OwnThirdCollapseMeters: -8.0f);

    private static readonly RoleDefensiveSpec GoalkeeperSpec = new(
        CanTakeCoverDefender: false,
        CanTakeMarker: false,
        AllowOppositeFlankDefending: false,
        MaxCoverAheadOfBandMeters: 0f,
        MaxOwnFlankAdvanceWideMeters: 0f,
        MaxOwnFlankAdvanceCentralMeters: 0f,
        MaxMarkerAssignTravelMeters: 0f,
        MaxMarkerAssignAheadTravelMeters: 0f,
        MaxMarkerHoldSeparationMeters: 0f,
        DefendingRoleOffsetMeters: -4.0f,
        OwnThirdCollapseMeters: -6.0f);

    /// <summary>Returns the authoritative defensive contract for <paramref name="role"/>.</summary>
    public static RoleDefensiveSpec For(TacticalRole role) => role switch
    {
        TacticalRole.CenterBack => CenterBackSpec,
        TacticalRole.FullBack => FullBackSpec,
        TacticalRole.DefensiveMidfielder => DefensiveMidfielderSpec,
        TacticalRole.CentralMidfielder => CentralMidfielderSpec,
        TacticalRole.Winger => WingerSpec,
        TacticalRole.Striker => StrikerSpec,
        _ => GoalkeeperSpec
    };

    /// <summary>
    /// Single sign-and-channel test for whether <paramref name="targetZ"/> lies on the opposite flank
    /// from a wide player's nominal <paramref name="worldSlotZ"/>. Used identically by
    /// <see cref="BallResponderElection"/>, <see cref="TeamJobCoordinator"/>, and <see cref="PressPolicy"/>.
    /// </summary>
    public static bool IsOppositeFlank(float worldSlotZ, float targetZ, float minTargetAbsZ = 5.0f) =>
        MathF.Abs(worldSlotZ) >= 4.0f &&
        MathF.Abs(targetZ) >= minTargetAbsZ &&
        worldSlotZ * targetZ < 0f;

    /// <summary>
    /// Single eligibility gate for whether <paramref name="role"/> may be assigned or retain
    /// <paramref name="job"/> at <paramref name="targetXZ"/>.
    /// </summary>
    public static bool CanHoldJob(
        TacticalRole role,
        TacticalJob job,
        Vector2 targetXZ,
        float worldSlotZ,
        in DefensiveLineBand band,
        float attackDirX,
        float pitchHalfLength)
    {
        RoleDefensiveSpec spec = For(role);

        if (job == TacticalJob.CoverDefender)
        {
            if (!spec.CanTakeCoverDefender)
                return false;

            float targetProj = targetXZ.X * attackDirX;
            bool inOwnBoxEmergency = targetProj <= -pitchHalfLength + DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters;
            if (role == TacticalRole.CenterBack)
            {
                if (inOwnBoxEmergency)
                    return true;
                if (band.IsValid)
                    return targetProj <= band.ProjX + spec.MaxCoverAheadOfBandMeters;
                return targetProj <= -14.0f;
            }

            if (role == TacticalRole.FullBack)
            {
                if (inOwnBoxEmergency)
                    return true;
                if (band.IsValid && targetProj > band.ProjX + spec.MaxCoverAheadOfBandMeters)
                    return false;
                if (!band.IsValid && targetProj > -12.0f)
                    return false;
                if (MathF.Abs(targetXZ.Y - worldSlotZ) > 12.0f ||
                    (!spec.AllowOppositeFlankDefending && IsOppositeFlank(worldSlotZ, targetXZ.Y)))
                    return false;
                return true;
            }

            if (!spec.AllowOppositeFlankDefending && IsOppositeFlank(worldSlotZ, targetXZ.Y))
                return false;

            return true;
        }

        if (job == TacticalJob.Marker)
        {
            if (!spec.CanTakeMarker)
                return false;

            if (role == TacticalRole.Winger &&
                !spec.AllowOppositeFlankDefending &&
                IsOppositeFlank(worldSlotZ, targetXZ.Y, minTargetAbsZ: 4.0f))
                return false;

            return true;
        }

        return true;
    }

    /// <summary>Maximum distance a player of <paramref name="role"/> may travel to pick up a new mark.</summary>
    public static float MaxMarkerAssignTravel(TacticalRole role, bool aheadOfBand, float threatGoalDist)
    {
        RoleDefensiveSpec spec = For(role);
        if (role is TacticalRole.CenterBack or TacticalRole.FullBack && threatGoalDist > 18.0f && aheadOfBand)
            return spec.MaxMarkerAssignAheadTravelMeters;
        return spec.MaxMarkerAssignTravelMeters;
    }

    /// <summary>Maximum separation at which a held <see cref="TacticalJob.Marker"/> may be retained outside own-box emergency.</summary>
    public static float MaxMarkerHoldSeparation(TacticalRole role) => For(role).MaxMarkerHoldSeparationMeters;

    /// <summary>Defending longitudinal station offset by role.</summary>
    public static float DefendingRoleOffsetFor(TacticalRole role) => For(role).DefendingRoleOffsetMeters;

    /// <summary>Own-third defending collapse offset by role.</summary>
    public static float OwnThirdCollapseFor(TacticalRole role) => For(role).OwnThirdCollapseMeters;
}
