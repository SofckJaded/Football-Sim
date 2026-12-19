using System;
using System.Numerics;

namespace FootballSim.Presentation;

/// <summary>
/// Solved 2-bone analytic inverse kinematics output in the limb's parent space (pelvis for legs,
/// torso for arms). Zero heap allocations; directly produces an orthonormal right-handed basis
/// for the upper bone pivot (whose geometry hangs along local <c>-Y</c>) and a single interior
/// bend angle for the child hinge pivot (knee or elbow) rotating about local <c>-Z</c>.
/// </summary>
public readonly struct LimbIkSolution
{
    /// <summary>Local <c>+X</c> column of the upper-bone basis (lies in the bend plane, pointing toward the pole).</summary>
    public Vector3 UpperBasisX { get; init; }

    /// <summary>Local <c>+Y</c> column of the upper-bone basis (points from joint back to root, so <c>-Y</c> runs down the bone).</summary>
    public Vector3 UpperBasisY { get; init; }

    /// <summary>Local <c>+Z</c> column of the upper-bone basis (hinge rotation axis, orthogonal to the bend plane).</summary>
    public Vector3 UpperBasisZ { get; init; }

    /// <summary>
    /// Interior hinge bend angle in radians <c>[0, pi]</c>. Applying <c>Rotation = (0, 0, -BendAngleRadians)</c>
    /// on the child joint pivot placed at <c>(0, -upperLength, 0)</c> aims the lower bone's <c>(0, -lowerLength, 0)</c>
    /// endpoint directly at <see cref="EndPosition"/>.
    /// </summary>
    public float BendAngleRadians { get; init; }

    /// <summary>Resolved middle joint position (knee or elbow) in parent space.</summary>
    public Vector3 JointPosition { get; init; }

    /// <summary>Resolved clamped end-effector position (ankle or wrist) in parent space.</summary>
    public Vector3 EndPosition { get; init; }

    /// <summary>Clamped distance from root socket to end-effector.</summary>
    public float ClampedDistance { get; init; }
}

/// <summary>
/// Pure-C#, Godot-free analytic 2-bone IK solver and athletic target mapper for the articulated
/// footballer rig (Hip → Knee → Ankle and Shoulder → Elbow → Wrist/Hand).
///
/// <para>
/// Every bone has a strictly fixed anatomical length — limbs never stretch or shrink when a solver
/// pose asks for an extreme reach (e.g. goalkeeper ready stance vs. full dive). Instead, out-of-range
/// targets clamp smoothly onto the anatomical reach sphere while closer targets bend naturally at the
/// knee or elbow along an anatomical pole vector.
/// </para>
/// </summary>
public static class LimbIkSolver
{
    /// <summary>
    /// Knee pole hint in pelvis space: points forward (<c>+X</c>) and slightly up (<c>+Y</c>) so even a
    /// high forward kick stays far from collinearity while standing straight projects cleanly to <c>+X</c>.
    /// </summary>
    public static readonly Vector3 KneePoleHint = Vector3.Normalize(new Vector3(0.94f, 0.34f, 0f));

    /// <summary>Left elbow pole hint in torso space: points backward (<c>-X</c>), slightly down, and outward (<c>-Z</c>).</summary>
    public static readonly Vector3 LeftElbowPoleHint = Vector3.Normalize(new Vector3(-0.84f, -0.28f, -0.46f));

    /// <summary>Right elbow pole hint in torso space: points backward (<c>-X</c>), slightly down, and outward (<c>+Z</c>).</summary>
    public static readonly Vector3 RightElbowPoleHint = Vector3.Normalize(new Vector3(-0.84f, -0.28f, 0.46f));

    /// <summary>
    /// Exact closed-form 2-bone IK solver. Computes an orthonormal right-handed upper-bone basis and the
    /// exact hinge bend angle so <c>JointPosition</c> is at distance <paramref name="upperLength"/> from
    /// <paramref name="root"/> and <c>EndPosition</c> is at distance <paramref name="lowerLength"/> from
    /// <c>JointPosition</c>.
    /// </summary>
    public static LimbIkSolution SolveTwoBone(
        Vector3 root,
        Vector3 target,
        float upperLength,
        float lowerLength,
        Vector3 poleHint,
        Vector3 fallbackPole)
    {
        float l1 = MathF.Max(1e-3f, upperLength);
        float l2 = MathF.Max(1e-3f, lowerLength);

        float minReach = MathF.Abs(l1 - l2) + 0.04f;
        float maxReach = (l1 + l2) * 0.996f;
        if (minReach > maxReach) minReach = maxReach * 0.5f;

        Vector3 delta = target - root;
        float rawDistSq = delta.LengthSquared();
        Vector3 dir;
        float d;

        if (rawDistSq < 1e-8f || !float.IsFinite(rawDistSq))
        {
            dir = new Vector3(0f, -1f, 0f);
            d = minReach;
        }
        else
        {
            float rawDist = MathF.Sqrt(rawDistSq);
            dir = delta / rawDist;
            d = Math.Clamp(rawDist, minReach, maxReach);
        }

        // Law of cosines for shoulder/hip deflection alpha and interior knee/elbow bend beta.
        float cosAlpha = Math.Clamp((l1 * l1 + d * d - l2 * l2) / (2f * l1 * d), -1f, 1f);
        float sinAlpha = MathF.Sqrt(MathF.Max(0f, 1f - cosAlpha * cosAlpha));

        float cosBeta = Math.Clamp((d * d - l1 * l1 - l2 * l2) / (2f * l1 * l2), -1f, 1f);
        float bendAngle = MathF.Acos(cosBeta);

        // Project pole hint orthogonal to dir so the bend plane is well-defined across all directions.
        Vector3 bend = poleHint - dir * Vector3.Dot(poleHint, dir);
        if (bend.LengthSquared() < 1e-5f)
            bend = fallbackPole - dir * Vector3.Dot(fallbackPole, dir);
        if (bend.LengthSquared() < 1e-5f)
        {
            Vector3 cardinal = MathF.Abs(dir.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
            bend = cardinal - dir * Vector3.Dot(cardinal, dir);
        }
        bend = Vector3.Normalize(bend);

        // Upper bone unit vector u1 = dir * cos(alpha) + bend * sin(alpha).
        // Exact orthonormal basis with zero singularity even when alpha = 90 deg:
        //   bY = -u1 = -dir * cos(alpha) - bend * sin(alpha)  (so local -Y runs down the upper bone)
        //   bX =  bend * cos(alpha) - dir * sin(alpha)        (unit length, orthogonal to bY, in bend plane)
        //   bZ =  cross(bX, bY)                               (right-handed hinge axis)
        Vector3 u1 = dir * cosAlpha + bend * sinAlpha;
        Vector3 bY = -u1;
        Vector3 bX = bend * cosAlpha - dir * sinAlpha;
        Vector3 bZ = Vector3.Cross(bX, bY);

        // Re-normalize defensively to eliminate accumulated floating-point drift.
        bY = Vector3.Normalize(bY);
        bZ = Vector3.Normalize(bZ);
        bX = Vector3.Cross(bY, bZ);

        Vector3 jointPos = root + u1 * l1;
        Vector3 endPos = root + dir * d;

        return new LimbIkSolution
        {
            UpperBasisX = bX,
            UpperBasisY = bY,
            UpperBasisZ = bZ,
            BendAngleRadians = bendAngle,
            JointPosition = jointPos,
            EndPosition = endPos,
            ClampedDistance = d
        };
    }

    /// <summary>
    /// Converts the solver's legacy foot pose into an athletic ankle target in <c>LowerPivot</c> space:
    /// <list type="bullet">
    /// <item><description>Absorbs negative <paramref name="bodyOffsetY"/> crouches (GK ready stance, shielding, braking, landing) by bending the knees while keeping boots planted on the grass.</description></item>
    /// <item><description>Adds realistic trailing heel-kick lift when the leg swings behind the hip (<c>dx &lt; 0</c>), turning stiff straight-leg pendulums into a natural running gait.</description></item>
    /// <item><description>Adds a gentle knee-drive tuck on forward swing while allowing full straight-leg extension on hard kick follow-throughs.</description></item>
    /// </list>
    /// </summary>
    public static Vector3 ComputeAthleticAnkleTarget(
        Vector3 footLocal,
        Vector3 footRest,
        float hipSideZ,
        float bodyOffsetY,
        bool isDiving,
        out float groundClearance)
    {
        float dx = footLocal.X - footRest.X;
        float dy = footLocal.Y - footRest.Y;
        float dz = footLocal.Z - footRest.Z;

        // Crouch absorption: when BodyPivot dips below Y = 0 (and the player is standing, not diving),
        // lift the local ankle target to counter the dip so boots stay planted while knees bend forward.
        float crouchCompensation = (!isDiving && bodyOffsetY < 0f)
            ? Math.Clamp(-bodyOffsetY * 0.85f, 0f, 0.22f)
            : 0f;

        // Trailing backswing heel-kick: in real running, pushing off behind the hip folds the knee so
        // the heel lifts cleanly behind the glutes instead of dragging a stiff straight pole.
        float backswingHeelLift = dx < -0.02f
            ? MathF.Min(0.20f, (-dx - 0.02f) * 0.44f)
            : 0f;

        // Forward swing knee-drive: gently tucks the shin during a running stride, fading out during
        // high-amplitude kick follow-throughs (dx > 0.42 m) so shots whip cleanly into extension.
        float kickExtensionFade = 1f - Math.Clamp((dx - 0.36f) / 0.24f, 0f, 1f);
        float forwardDriveLift = dx > 0.02f
            ? MathF.Min(0.11f, (dx - 0.02f) * 0.20f) * kickExtensionFade
            : 0f;

        // Slightly compact extreme stride horizontal reach so the foot arcs naturally under the hip.
        float targetX = dx * 0.88f;
        float dynamicLift = MathF.Max(0f, dy) + backswingHeelLift + forwardDriveLift;
        float targetY = RigDimensions.AnkleRestY + crouchCompensation + dynamicLift;
        float targetZ = hipSideZ + dz * 0.65f;

        groundClearance = dynamicLift;
        return new Vector3(targetX, targetY, targetZ);
    }

    /// <summary>
    /// Computes a grounded ankle pitch (rotation about the knee/ankle local <c>+Z</c> hinge axis) so
    /// planted boots rest flat on the turf during crouches and stances, while lifted/swinging boots relax
    /// naturally with toes pointing cleanly along the stride or kick arc.
    /// </summary>
    public static float ComputeAnklePitchZ(in LimbIkSolution legIk, float groundClearance, bool isDiving)
    {
        Vector3 shin = legIk.EndPosition - legIk.JointPosition;
        float shinLenSq = shin.LengthSquared();
        if (shinLenSq < 1e-6f) return 0f;

        // Sagittal angle of the shin relative to straight down (0, -1, 0):
        // positive when shin points forward (+X), negative when shin trails backward (-X).
        float shinPitchZ = MathF.Atan2(shin.X, -shin.Y);
        float flatOnGroundPitch = Math.Clamp(-shinPitchZ, -0.75f, 0.75f);

        if (isDiving)
            return Math.Clamp(-0.22f, -0.45f, 0.45f); // toes pointed cleanly during dive

        float plantedBlend = 1f - Math.Clamp(groundClearance / 0.09f, 0f, 1f);
        float airborneRelaxedPitch = Math.Clamp(-shinPitchZ * 0.28f - 0.14f, -0.55f, 0.45f);
        return airborneRelaxedPitch + (flatOnGroundPitch - airborneRelaxedPitch) * plantedBlend;
    }

    /// <summary>
    /// Maps the solver's paired hand offsets (which combine symmetric <c>HandReach</c> and anti-phase
    /// running swing) onto natural athletic wrist targets in <c>TorsoPivot</c> space:
    /// <list type="bullet">
    /// <item><description>Keeps idle arms relaxed near the hips with a subtle elbow bend instead of a wide A-pose.</description></item>
    /// <item><description>Converts anti-phase running swing into a bent-elbow athletic arm pump.</description></item>
    /// <item><description>Pulls goalkeeper ready-stance gloves into a compact chest/waist guard box while letting dives and celebrations extend cleanly to full fixed arm length.</description></item>
    /// </list>
    /// </summary>
    public static void ComputeAthleticArmTargets(
        Vector3 leftHandLocal,
        Vector3 rightHandLocal,
        bool isKeeper,
        out Vector3 leftTarget,
        out Vector3 rightTarget)
    {
        Vector3 leftDelta = leftHandLocal - RigDimensions.LeftHandRest;
        Vector3 rightDelta = rightHandLocal - RigDimensions.RightHandRest;

        // Exact algebraic decomposition of PlayerDynamicsSolver.ComposePose's symmetric reach + anti-phase swing.
        float symX = 0.5f * (leftDelta.X + rightDelta.X);
        float symY = 0.5f * (leftDelta.Y + rightDelta.Y);
        float symSpreadZ = 0.5f * (rightDelta.Z - leftDelta.Z); // + outward spread, - inward tuck

        float leftSwing = leftDelta.X - symX;
        float rightSwing = rightDelta.X - symX;

        // Compact excessive outward spread (legacy floating-sphere GK ready stance pushed Z out to +/-0.72 m)
        // while preserving inward tuck (e.g. free-kick wall protection).
        float mappedSpreadZ = symSpreadZ >= 0f
            ? symSpreadZ * (isKeeper ? 0.18f : 0.45f)
            : symSpreadZ * 0.85f;

        // Goalkeeper ready stance lifts the gloves smoothly into a compact bent-elbow waist/chest guard
        // when hands are forward and low, fading out cleanly when reaching overhead during dives/claims.
        float gkGuardLift = 0f;
        float gkGuardPullInX = 0f;
        if (isKeeper && symX > 0.12f && symY < 0.22f)
        {
            float guard01 = Math.Clamp((symX - 0.12f) / 0.18f, 0f, 1f) *
                            (1f - Math.Clamp((symY - 0.02f) / 0.20f, 0f, 1f));
            gkGuardLift = 0.21f * guard01;
            gkGuardPullInX = -0.10f * guard01;
        }

        leftTarget = BuildOneArmTarget(
            RigDimensions.AthleticLeftHandRest,
            symX + gkGuardPullInX,
            symY + gkGuardLift,
            mappedSpreadZ,
            leftSwing,
            isLeft: true);

        rightTarget = BuildOneArmTarget(
            RigDimensions.AthleticRightHandRest,
            symX + gkGuardPullInX,
            symY + gkGuardLift,
            mappedSpreadZ,
            rightSwing,
            isLeft: false);
    }

    private static Vector3 BuildOneArmTarget(
        Vector3 athleticRest,
        float symX,
        float symY,
        float mappedSpreadZ,
        float runSwingX,
        bool isLeft)
    {
        float sideSign = isLeft ? -1f : 1f;

        // Amplify running swing slightly and fold the elbow upward during the forward drive phase.
        float swingForward = runSwingX * 2.15f;
        float absSwing = MathF.Abs(runSwingX);
        float pumpLiftY = absSwing * 0.70f + MathF.Max(0f, runSwingX) * 0.95f;
        float pumpTuckZ = -MathF.Max(0f, runSwingX) * 0.30f; // hand swings slightly toward centerline on forward drive

        float x = athleticRest.X + symX * 0.88f + swingForward;
        // Overhead reaches (GK dives, claims, throw-ins, celebrations) start from a lower relaxed
        // athletic hand rest than the legacy floating sphere, so scale upward reach stronger to hit full extension.
        float yScale = symY > 0f ? 1.45f : 1.05f;
        float y = athleticRest.Y + symY * yScale + pumpLiftY;
        float z = athleticRest.Z + sideSign * (mappedSpreadZ + pumpTuckZ);

        return new Vector3(x, y, z);
    }
}
