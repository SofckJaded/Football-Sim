using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Physics;
using FootballSim.Rules;

namespace FootballSim.Locomotion;

public sealed class FootballerState
{
    public required int Id { get; init; }
    public required TeamId Team { get; init; }
    public required int ShirtNumber { get; init; }
    public required TacticalRole Role { get; set; }
    public required PlayerAttributes Attributes { get; init; }
    public required PlayerTendencies Tendencies { get; init; }

    /// <summary>
    /// A7.6: the player's archetype. It is a preference bundle, not a role: the role still decides the
    /// formation slot and the duties, and the archetype's tendency deltas are already folded into
    /// <see cref="Tendencies"/>. Default <see cref="PlayerArchetype.None"/> (a fixture built before A7.6 is
    /// the pre-A7.6 player).
    /// </summary>
    public PlayerArchetype Archetype { get; init; } = PlayerArchetype.None;

    public Vector3 Position { get; set; }
    public Vector3 PreviousPosition { get; set; }
    public Vector3 Velocity { get; set; }
    public Vector2 FacingXZ { get; set; } = new(1f, 0f);
    /// <summary>Current short-term stamina / sprint energy (0..MaxStamina01).</summary>
    public float Stamina01 { get; set; } = 1.0f;

    /// <summary>
    /// Long-term match stamina ceiling (0..1, FIFA-style). Permanently erodes as the player sprints
    /// and works during the match; short-term <see cref="Stamina01"/> can never recover above this cap.
    /// </summary>
    public float MaxStamina01 { get; set; } = 1.0f;
    public float Balance01 { get; set; } = 1.0f;
    public float ControlQuality01 { get; set; } = 0.0f;
    public float KickRecoveryTimer { get; set; } = 0.0f;
    public float DribbleTouchTimer { get; set; } = 0.0f;
    public float TackleRecoveryTimer { get; set; } = 0.0f;
    public DribbleKind ActiveDribbleMove { get; set; } = DribbleKind.None;
    public DribbleFeintPhase FeintPhase { get; set; } = DribbleFeintPhase.None;
    public float FeintPhaseTimer { get; set; } = 0.0f;
    public float FeintSideSign { get; set; } = 0.0f;
    public Vector2 FeintSellDirXZ { get; set; }
    public Vector2 FeintExitDirXZ { get; set; }
    public float KnockOnBurstTimer { get; set; } = 0.0f;
    public float DribbleMoveCooldownTimer { get; set; } = 0.0f;
    public bool PendingDribbleMoveTouch { get; set; }
    public bool IsJumping { get; set; }
    public bool IsDiving { get; set; }

    /// <summary>Clears transient dribble/feint execution state (used on restarts, teleports, and drill resets).</summary>
    public void ClearDribbleMoveState()
    {
        ActiveDribbleMove = DribbleKind.None;
        FeintPhase = DribbleFeintPhase.None;
        FeintPhaseTimer = 0f;
        FeintSideSign = 0f;
        FeintSellDirXZ = Vector2.Zero;
        FeintExitDirXZ = Vector2.Zero;
        KnockOnBurstTimer = 0f;
        DribbleMoveCooldownTimer = 0f;
        PendingDribbleMoveTouch = false;
    }
    public int YellowCards { get; set; }
    public bool IsSentOff { get; set; }
    public bool IsSubstitutedOrInjured { get; set; }
    public Vector3 TacticalAnchor { get; set; }
    public FootballerCommand LastCommand { get; set; } = FootballerCommand.Idle;
    public string LastExecutionDiagnostic { get; set; } = "Idle";

    public const float CapsuleRadius = 0.36f;
    public const float PlayerHeight = 1.82f;

    public bool IsActiveOnPitch => !IsSentOff && !IsSubstitutedOrInjured;
    // Dribble micro-touches never block a player from executing a pass or shot
    public bool AvailableToKick => IsActiveOnPitch && KickRecoveryTimer <= 0f && TackleRecoveryTimer <= 0f;
}
