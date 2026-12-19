using System;
using Godot;
using FootballSim.Presentation;
using NVector3 = System.Numerics.Vector3;

namespace FootballSim.GodotClient.Visuals;

/// <summary>
/// One footballer's articulated visual node hierarchy: the ground shadow and the optional ground decals sit
/// flat under the root, while the body chain (body → lower → torso → head) inherits the solver's pose.
///
/// <para>
/// <see cref="ApplyPose"/> is the only way the rig is ever moved. It writes the pose onto pre-cached node
/// fields — no node lookups, no material creation, no managed allocations — because it runs for every
/// player on every rendered frame (11v11 = 22 rigs at 60 Hz, twice during free training).
/// </para>
/// </summary>
public sealed partial class PlayerVisualRig : Node3D
{
    // Only the nodes ApplyPose touches are cached. Structural meshes (shorts pelvis, torso, head, gaze cue,
    // ring, pointer, joint spheres) are parented once by the factory and inherit transforms automatically.
    private readonly bool _isGoalkeeper;
    private readonly Node3D _bodyPivot;
    private readonly Node3D _torsoPivot;
    private readonly Node3D _headPivot;
    private readonly Node3D? _leftLegPivot;
    private readonly Node3D? _rightLegPivot;
    private readonly Node3D? _leftKneePivot;
    private readonly Node3D? _rightKneePivot;
    private readonly Node3D? _leftAnklePivot;
    private readonly Node3D? _rightAnklePivot;
    private readonly Node3D? _leftShoulderPivot;
    private readonly Node3D? _rightShoulderPivot;
    private readonly Node3D? _leftElbowPivot;
    private readonly Node3D? _rightElbowPivot;
    private readonly MeshInstance3D? _groundShadow;
    private readonly StandardMaterial3D? _shadowMaterial;
    private readonly float _shadowBaseAlpha;
    private readonly MeshInstance3D? _leftBoot;
    private readonly MeshInstance3D? _rightBoot;
    private readonly MeshInstance3D? _leftHand;
    private readonly MeshInstance3D? _rightHand;
    private readonly Label3D? _positionBadge;
    private readonly NVector3 _leftShoulderSocket;
    private readonly NVector3 _rightShoulderSocket;
    private readonly NVector3 _leftHipSocket;
    private readonly NVector3 _rightHipSocket;
    private readonly Vector3 _baseRigScale;

    /// <summary>
    /// Takes ownership of the already built and parented parts. Internal on purpose: <see cref="PlayerRigFactory"/>
    /// is the only place that knows which optional micro-parts a <see cref="PlayerVisualStyle"/> enabled, so a
    /// rig can never be assembled half-initialised from the scene code.
    /// </summary>
    internal PlayerVisualRig(in PlayerRigParts parts)
    {
        // Decal siblings first, then the body chain, matching the documented hierarchy order. Children are
        // added here (and nowhere else) so the rig's public surface stays "move me, don't rebuild me".
        if (parts.GroundShadow is not null) AddChild(parts.GroundShadow);
        if (parts.HumanRing is not null) AddChild(parts.HumanRing);
        if (parts.DirPointer is not null) AddChild(parts.DirPointer);
        AddChild(parts.BodyPivot);
        if (parts.PositionBadge is not null) AddChild(parts.PositionBadge);

        _isGoalkeeper = parts.IsGoalkeeper;
        _bodyPivot = parts.BodyPivot;
        _torsoPivot = parts.TorsoPivot;
        _headPivot = parts.HeadPivot;
        _leftLegPivot = parts.LeftLegPivot;
        _rightLegPivot = parts.RightLegPivot;
        _leftKneePivot = parts.LeftKneePivot;
        _rightKneePivot = parts.RightKneePivot;
        _leftAnklePivot = parts.LeftAnklePivot;
        _rightAnklePivot = parts.RightAnklePivot;
        _leftShoulderPivot = parts.LeftShoulderPivot;
        _rightShoulderPivot = parts.RightShoulderPivot;
        _leftElbowPivot = parts.LeftElbowPivot;
        _rightElbowPivot = parts.RightElbowPivot;
        _groundShadow = parts.GroundShadow;
        _shadowMaterial = parts.ShadowMaterial;
        _leftBoot = parts.LeftBoot;
        _rightBoot = parts.RightBoot;
        _leftHand = parts.LeftHand;
        _rightHand = parts.RightHand;
        _positionBadge = parts.PositionBadge;
        _leftShoulderSocket = parts.LeftShoulderSocket;
        _rightShoulderSocket = parts.RightShoulderSocket;
        _leftHipSocket = parts.LeftHipSocket;
        _rightHipSocket = parts.RightHipSocket;
        _baseRigScale = parts.BaseRigScale.LengthSquared() > 1e-4f ? parts.BaseRigScale : Vector3.One;
        _bodyPivot.Scale = _baseRigScale;

        // The resting alpha belongs to the shared shadow material definition; capturing it here keeps one
        // source of truth for "how dark is the disc" while the pose supplies only a 0..1 fade multiplier.
        _shadowBaseAlpha = parts.ShadowMaterial is null ? 1f : parts.ShadowMaterial.AlbedoColor.A;
    }

    /// <summary>Shows or hides the debug position/number badge attached to this player model.</summary>
    public void SetPositionBadgeVisible(bool visible)
    {
        if (_positionBadge is not null) _positionBadge.Visible = visible;
    }

    /// <summary>Updates the debug position/number badge text and tint directly on this player model.</summary>
    public void SetPositionBadge(string text, Color color)
    {
        if (_positionBadge is null) return;
        if (_positionBadge.Text != text) _positionBadge.Text = text;
        if (_positionBadge.Modulate != color) _positionBadge.Modulate = color;
    }

    /// <summary>
    /// Applies one frame of the solver's <see cref="PlayerPose"/> onto the cached hierarchy.
    ///
    /// <para>
    /// Allocation-free by construction: every write is a primitive or struct assignment, optional parts are
    /// null-guarded because a style may disable them at build time, and the root position/yaw plus each
    /// pivot offset come straight from the pose — the rig never invents motion of its own.
    /// </para>
    /// </summary>
    public void ApplyPose(in PlayerPose pose)
    {
        Position = ToGodot(pose.RootPosition);
        Rotation = new Vector3(0f, pose.RootYaw, 0f);

        _bodyPivot.Position = ToGodot(pose.BodyOffset);
        _bodyPivot.Rotation = ToGodot(pose.BodyRotation);
        _bodyPivot.Scale = new Vector3(
            _baseRigScale.X * pose.BodyScale.X,
            _baseRigScale.Y * pose.BodyScale.Y,
            _baseRigScale.Z * pose.BodyScale.Z);

        _torsoPivot.Rotation = ToGodot(pose.TorsoRotation);
        _headPivot.Rotation = ToGodot(pose.HeadRotation);

        bool isDiving = MathF.Abs(pose.BodyRotation.X) > 0.55f || MathF.Abs(pose.BodyRotation.Z) > 0.55f;
        float localBodyOffsetY = _baseRigScale.Y > 1e-4f ? pose.BodyOffset.Y / _baseRigScale.Y : pose.BodyOffset.Y;

        if (_leftLegPivot is not null && _leftKneePivot is not null)
        {
            ApplyArticulatedLeg(
                _leftLegPivot,
                _leftKneePivot,
                _leftAnklePivot,
                _leftHipSocket,
                pose.LeftFootLocal,
                RigDimensions.LeftFootRest,
                _leftHipSocket.Z,
                localBodyOffsetY,
                isDiving);
        }

        if (_rightLegPivot is not null && _rightKneePivot is not null)
        {
            ApplyArticulatedLeg(
                _rightLegPivot,
                _rightKneePivot,
                _rightAnklePivot,
                _rightHipSocket,
                pose.RightFootLocal,
                RigDimensions.RightFootRest,
                _rightHipSocket.Z,
                localBodyOffsetY,
                isDiving);
        }

        if (_leftBoot is not null) _leftBoot.Position = ToGodot(pose.LeftFootLocal);
        if (_rightBoot is not null) _rightBoot.Position = ToGodot(pose.RightFootLocal);

        if (_leftShoulderPivot is not null && _leftElbowPivot is not null &&
            _rightShoulderPivot is not null && _rightElbowPivot is not null)
        {
            LimbIkSolver.ComputeAthleticArmTargets(
                pose.LeftHandLocal,
                pose.RightHandLocal,
                _isGoalkeeper,
                out NVector3 leftTarget,
                out NVector3 rightTarget);

            ApplyArticulatedArm(
                _leftShoulderPivot,
                _leftElbowPivot,
                _leftShoulderSocket,
                leftTarget,
                LimbIkSolver.LeftElbowPoleHint,
                new NVector3(0f, 0f, -1f));

            ApplyArticulatedArm(
                _rightShoulderPivot,
                _rightElbowPivot,
                _rightShoulderSocket,
                rightTarget,
                LimbIkSolver.RightElbowPoleHint,
                new NVector3(0f, 0f, 1f));
        }

        // Legacy floating-hand styles (StrictFourPiece / WithBoots / NoLegs) position hands directly.
        if (_leftHand is not null) _leftHand.Position = ToGodot(pose.LeftHandLocal);
        if (_rightHand is not null) _rightHand.Position = ToGodot(pose.RightHandLocal);

        if (_groundShadow is not null)
        {
            float shadowScale = pose.ShadowScaleXZ;
            _groundShadow.Scale = new Vector3(shadowScale, 1f, shadowScale);

            if (_shadowMaterial is not null)
            {
                Color shadowColor = _shadowMaterial.AlbedoColor;
                shadowColor.A = _shadowBaseAlpha * Mathf.Clamp(pose.ShadowAlpha, 0f, 1f);
                _shadowMaterial.AlbedoColor = shadowColor;
            }
        }
    }

    private static void ApplyArticulatedLeg(
        Node3D hipPivot,
        Node3D kneePivot,
        Node3D? anklePivot,
        NVector3 hipSocket,
        NVector3 footLocal,
        NVector3 footRest,
        float hipSideZ,
        float bodyOffsetY,
        bool isDiving)
    {
        NVector3 ankleTarget = LimbIkSolver.ComputeAthleticAnkleTarget(
            footLocal,
            footRest,
            hipSideZ,
            bodyOffsetY,
            isDiving,
            out float groundClearance);

        LimbIkSolution ik = LimbIkSolver.SolveTwoBone(
            hipSocket,
            ankleTarget,
            RigDimensions.ThighBoneLength,
            RigDimensions.ShinBoneLength,
            LimbIkSolver.KneePoleHint,
            NVector3.UnitX);

        hipPivot.Position = ToGodot(hipSocket);
        hipPivot.Basis = new Basis(
            ToGodot(ik.UpperBasisX),
            ToGodot(ik.UpperBasisY),
            ToGodot(ik.UpperBasisZ));
        kneePivot.Rotation = new Vector3(0f, 0f, -ik.BendAngleRadians);

        if (anklePivot is not null)
        {
            float anklePitchZ = LimbIkSolver.ComputeAnklePitchZ(in ik, groundClearance, isDiving);
            anklePivot.Rotation = new Vector3(0f, 0f, anklePitchZ);
        }
    }

    private static void ApplyArticulatedArm(
        Node3D shoulderPivot,
        Node3D elbowPivot,
        NVector3 shoulderSocket,
        NVector3 handTarget,
        NVector3 poleHint,
        NVector3 fallbackPole)
    {
        LimbIkSolution ik = LimbIkSolver.SolveTwoBone(
            shoulderSocket,
            handTarget,
            RigDimensions.UpperArmBoneLength,
            RigDimensions.ForearmBoneLength,
            poleHint,
            fallbackPole);

        shoulderPivot.Basis = new Basis(
            ToGodot(ik.UpperBasisX),
            ToGodot(ik.UpperBasisY),
            ToGodot(ik.UpperBasisZ));
        elbowPivot.Rotation = new Vector3(0f, 0f, -ik.BendAngleRadians);
    }

    /// <summary>Converts the pure-C# presentation vector into Godot's vector. The axes are identical.</summary>
    private static Vector3 ToGodot(NVector3 value) => new(value.X, value.Y, value.Z);
}
