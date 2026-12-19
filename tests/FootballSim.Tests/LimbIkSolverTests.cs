using System;
using System.Numerics;
using FootballSim.Presentation;
using Xunit;

namespace FootballSim.Tests;

public sealed class LimbIkSolverTests
{
    [Fact]
    public void SolveTwoBone_PreservesExactBoneLengths_AndOrthonormalBasis_AcrossAllTargets()
    {
        Vector3 root = new(0f, 0.615f, 0.215f);
        float l1 = RigDimensions.UpperArmBoneLength;
        float l2 = RigDimensions.ForearmBoneLength;

        Vector3[] targets =
        {
            new(0.07f, 0.175f, 0.265f),    // relaxed idle
            new(0.32f, 0.28f, 0.30f),      // GK ready stance
            new(0.35f, 1.25f, 0.45f),      // overhead GK dive (beyond max reach)
            new(0.00f, 0.615f, 0.215f),    // degenerate zero-distance target
            new(-0.18f, 1.05f, 0.15f),     // throw-in behind head
            new(0.22f, 0.12f, 0.08f),      // free-kick wall tuck
            new(0.00f, 1.30f, 0.215f),     // straight overhead (+Y)
        };

        for (int i = 0; i < targets.Length; i++)
        {
            LimbIkSolution ik = LimbIkSolver.SolveTwoBone(
                root,
                targets[i],
                l1,
                l2,
                LimbIkSolver.RightElbowPoleHint,
                Vector3.UnitZ);

            // Exact fixed bone lengths (arms/legs can never stretch or shrink)
            float upperDist = Vector3.Distance(root, ik.JointPosition);
            float lowerDist = Vector3.Distance(ik.JointPosition, ik.EndPosition);
            Assert.InRange(upperDist, l1 - 1e-4f, l1 + 1e-4f);
            Assert.InRange(lowerDist, l2 - 1e-4f, l2 + 1e-4f);

            // Orthonormal right-handed basis (det == +1)
            Assert.InRange(ik.UpperBasisX.Length(), 0.999f, 1.001f);
            Assert.InRange(ik.UpperBasisY.Length(), 0.999f, 1.001f);
            Assert.InRange(ik.UpperBasisZ.Length(), 0.999f, 1.001f);
            Assert.True(MathF.Abs(Vector3.Dot(ik.UpperBasisX, ik.UpperBasisY)) < 1e-4f);
            Assert.True(MathF.Abs(Vector3.Dot(ik.UpperBasisY, ik.UpperBasisZ)) < 1e-4f);
            Assert.True(MathF.Abs(Vector3.Dot(ik.UpperBasisX, ik.UpperBasisZ)) < 1e-4f);
            float det = Vector3.Dot(Vector3.Cross(ik.UpperBasisX, ik.UpperBasisY), ik.UpperBasisZ);
            Assert.InRange(det, 0.999f, 1.001f);

            // Forward kinematics using Basis * RotZ(-bend) must land exactly on ik.EndPosition
            Vector3 localLower = new(
                -MathF.Sin(ik.BendAngleRadians) * l2,
                -MathF.Cos(ik.BendAngleRadians) * l2,
                0f);
            Vector3 fkEnd = root
                - ik.UpperBasisY * l1
                + ik.UpperBasisX * localLower.X
                + ik.UpperBasisY * localLower.Y
                + ik.UpperBasisZ * localLower.Z;

            Assert.True(
                Vector3.Distance(fkEnd, ik.EndPosition) < 1e-3f,
                $"Target[{i}] FK mismatch: {Vector3.Distance(fkEnd, ik.EndPosition):F5}");
        }
    }

    [Fact]
    public void GoalkeeperArms_KeepFixedBoneLength_AndBendInReadyStance_ExtendOnDive()
    {
        float shoulderY = RigDimensions.ShoulderSocketY - RigDimensions.WaistHeight;
        Vector3 rightShoulder = new(0f, shoulderY, RigDimensions.ShoulderSocketSideOffset);
        float l1 = RigDimensions.UpperArmBoneLength;
        float l2 = RigDimensions.ForearmBoneLength;

        // Legacy GK ready stance (wide Z spread +0.34, forward +0.30, slight drop -0.05)
        Vector3 readyLeft = RigDimensions.LeftHandRest + new Vector3(0.30f, -0.05f, -0.34f);
        Vector3 readyRight = RigDimensions.RightHandRest + new Vector3(0.30f, -0.05f, 0.34f);

        LimbIkSolver.ComputeAthleticArmTargets(readyLeft, readyRight, isKeeper: true, out _, out Vector3 readyTargetR);
        LimbIkSolution readyIk = LimbIkSolver.SolveTwoBone(
            rightShoulder, readyTargetR, l1, l2, LimbIkSolver.RightElbowPoleHint, Vector3.UnitZ);

        // Full overhead dive reach
        Vector3 diveLeft = RigDimensions.LeftHandRest + new Vector3(0.20f, 0.65f, -0.18f);
        Vector3 diveRight = RigDimensions.RightHandRest + new Vector3(0.20f, 0.65f, 0.18f);

        LimbIkSolver.ComputeAthleticArmTargets(diveLeft, diveRight, isKeeper: true, out _, out Vector3 diveTargetR);
        LimbIkSolution diveIk = LimbIkSolver.SolveTwoBone(
            rightShoulder, diveTargetR, l1, l2, LimbIkSolver.RightElbowPoleHint, Vector3.UnitZ);

        // Bone lengths are strictly identical between ready stance and full dive (no stretching/shrinking)
        Assert.InRange(Vector3.Distance(rightShoulder, readyIk.JointPosition), l1 - 1e-4f, l1 + 1e-4f);
        Assert.InRange(Vector3.Distance(readyIk.JointPosition, readyIk.EndPosition), l2 - 1e-4f, l2 + 1e-4f);
        Assert.InRange(Vector3.Distance(rightShoulder, diveIk.JointPosition), l1 - 1e-4f, l1 + 1e-4f);
        Assert.InRange(Vector3.Distance(diveIk.JointPosition, diveIk.EndPosition), l2 - 1e-4f, l2 + 1e-4f);

        // Ready stance has a visible bent elbow; full dive straightens out for max reach
        Assert.True(readyIk.BendAngleRadians > 0.35f, $"Expected bent GK ready elbow, got {readyIk.BendAngleRadians:F2} rad");
        Assert.True(diveIk.BendAngleRadians < 0.25f, $"Expected extended GK dive arm, got {diveIk.BendAngleRadians:F2} rad");
        Assert.True(diveIk.ClampedDistance > readyIk.ClampedDistance);
    }

    [Fact]
    public void Legs_BendForwardOnCrouch_AndFoldOnTrailingRunningBackswing()
    {
        Vector3 hip = new(0f, RigDimensions.HipPivotY, RigDimensions.HipSideOffset);
        float l1 = RigDimensions.ThighBoneLength;
        float l2 = RigDimensions.ShinBoneLength;

        // 1. Standing idle vs crouched stance (BodyOffsetY = -0.14 m)
        Vector3 idleTarget = LimbIkSolver.ComputeAthleticAnkleTarget(
            RigDimensions.RightFootRest, RigDimensions.RightFootRest, RigDimensions.HipSideOffset,
            bodyOffsetY: 0f, isDiving: false, out _);
        Vector3 crouchTarget = LimbIkSolver.ComputeAthleticAnkleTarget(
            RigDimensions.RightFootRest, RigDimensions.RightFootRest, RigDimensions.HipSideOffset,
            bodyOffsetY: -0.14f, isDiving: false, out _);

        LimbIkSolution idleIk = LimbIkSolver.SolveTwoBone(hip, idleTarget, l1, l2, LimbIkSolver.KneePoleHint, Vector3.UnitX);
        LimbIkSolution crouchIk = LimbIkSolver.SolveTwoBone(hip, crouchTarget, l1, l2, LimbIkSolver.KneePoleHint, Vector3.UnitX);

        Assert.True(crouchIk.BendAngleRadians > idleIk.BendAngleRadians + 0.40f,
            $"Crouch should bend knee significantly (idle={idleIk.BendAngleRadians:F2}, crouch={crouchIk.BendAngleRadians:F2})");
        Assert.True(crouchIk.JointPosition.X > hip.X + 0.08f,
            "Knee must bend forward (+X) during crouch");

        // 2. Trailing running backswing folds knee so heel kicks up behind
        Vector3 backswingFoot = RigDimensions.RightFootRest + new Vector3(-0.34f, 0f, 0f);
        Vector3 backTarget = LimbIkSolver.ComputeAthleticAnkleTarget(
            backswingFoot, RigDimensions.RightFootRest, RigDimensions.HipSideOffset,
            bodyOffsetY: 0.03f, isDiving: false, out float clearance);
        LimbIkSolution backIk = LimbIkSolver.SolveTwoBone(hip, backTarget, l1, l2, LimbIkSolver.KneePoleHint, Vector3.UnitX);

        Assert.True(clearance > 0.08f, $"Expected heel kick lift on backswing, got {clearance:F3}");
        Assert.True(backIk.BendAngleRadians > 0.55f,
            $"Expected clear knee bend on running backswing, got {backIk.BendAngleRadians:F2} rad");
    }
}
