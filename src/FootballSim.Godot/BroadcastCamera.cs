using System;
using Godot;
using FootballSim.Core;
using FootballSim.Rules;

namespace FootballSim.GodotClient;

/// <summary>
/// The single broadcast camera used by the match and every training drill, so practice framing is
/// identical to the match: a tall side-on view that follows the ball at a fixed offset, plus smooth
/// set-piece behind-the-taker and goal-aftermath framing (SP6).
///
/// Audit F22: the smoothing used a fixed 0.14 lerp per rendered frame, so the camera responded
/// differently at 30, 60 and 144 FPS. It now advances by elapsed time through
/// <see cref="CameraSmoothing"/>; the half-life is derived from the old 60 Hz weight, so the 60 FPS
/// feel is unchanged while the other frame rates match it.
/// </summary>
public static class BroadcastCamera
{
    public const float DefaultZoomHeight = 34f;
    public const float DistanceBehind = 27f;
    public const float MinZoomHeight = 18f;
    public const float MaxZoomHeight = 65f;
    private const float SetPieceHalfLifeSeconds = 0.16f;

    public static Camera3D Create(Node3D root, float zoomHeight)
    {
        var camera = new Camera3D
        {
            Position = new Vector3(0f, ClampZoomHeight(zoomHeight), DistanceBehind),
            Fov = 45f
        };
        root.AddChild(camera);
        return camera;
    }

    /// <summary>Clamps an inspector-supplied zoom height to the supported range.</summary>
    public static float ClampZoomHeight(float zoomHeight) =>
        float.IsFinite(zoomHeight)
            ? Mathf.Clamp(zoomHeight, MinZoomHeight, MaxZoomHeight)
            : DefaultZoomHeight;

    /// <summary>Follows the ball (match framing) for one frame of <paramref name="deltaSeconds"/>.</summary>
    public static void Follow(Camera3D camera, System.Numerics.Vector3 ballPosition, float zoomHeight, float deltaSeconds)
    {
        // Keep midfield motion smooth while clamping maximum framing lag relative to the ball so wide
        // touchline runs and byline box actions always stay comfortably inside viewport margins.
        float rawFocusX = ballPosition.X * 0.78f;
        float rawFocusZ = ballPosition.Z * 0.68f;
        float clampedX = Mathf.Clamp(rawFocusX, ballPosition.X - 9.5f, ballPosition.X + 9.5f);
        float clampedZ = Mathf.Clamp(rawFocusZ, ballPosition.Z - 7.5f, ballPosition.Z + 7.5f);
        Vector3 focus = new(
            Mathf.Clamp(clampedX, -44.0f, 44.0f),
            0f,
            Mathf.Clamp(clampedZ, -26.0f, 26.0f));
        SmoothTowards(camera, focus, zoomHeight, DistanceBehind, CameraSmoothing.MatchHalfLifeSeconds, deltaSeconds);
    }

    /// <summary>Same framing, but locked on a supplied point (used by practice to centre the player).</summary>
    public static void FollowCentered(Camera3D camera, Vector3 focus, float zoomHeight, float deltaSeconds) =>
        SmoothTowards(camera, focus, zoomHeight, DistanceBehind, CameraSmoothing.MatchHalfLifeSeconds, deltaSeconds);

    /// <summary>
    /// Gently zooms in on the scorer (or ball) during <see cref="StoppageSubPhase.Aftermath"/>
    /// following a goal, then smoothly yields back to broadcast framing during <see cref="StoppageSubPhase.TransitionJog"/>.
    /// </summary>
    public static void FollowGoalAftermath(
        Camera3D camera,
        System.Numerics.Vector3 focusPosition,
        float zoomHeight,
        float deltaSeconds)
    {
        float zoomedHeight = Mathf.Clamp(zoomHeight * 0.60f, MinZoomHeight, 22f);
        float zoomedBehind = DistanceBehind * 0.62f;
        Vector3 focus = new(focusPosition.X * 0.88f, 0.8f, focusPosition.Z * 0.82f);
        SmoothTowards(camera, focus, zoomedHeight, zoomedBehind, 0.22f, deltaSeconds);
    }

    /// <summary>
    /// Clean slightly zoomed broadcast view for throw-ins, kickoffs, or when the player toggles
    /// broadcast framing during a set piece.
    /// </summary>
    public static void FollowSetPieceBroadcast(
        Camera3D camera,
        System.Numerics.Vector3 spotPosition,
        float zoomHeight,
        float deltaSeconds)
    {
        float zoomedHeight = Mathf.Clamp(zoomHeight * 0.84f, MinZoomHeight, MaxZoomHeight);
        float zoomedBehind = DistanceBehind * 0.86f;
        Vector3 focus = new(spotPosition.X * 0.78f, 0f, spotPosition.Z * 0.68f);
        SmoothTowards(camera, focus, zoomedHeight, zoomedBehind, SetPieceHalfLifeSeconds, deltaSeconds);
    }

    /// <summary>
    /// Angled behind-the-taker framing for human-controlled corners, free kicks, and penalties.
    /// </summary>
    public static void FollowSetPieceBehindTaker(
        Camera3D camera,
        System.Numerics.Vector3 spotPosition,
        System.Numerics.Vector2 aimDirectionXZ,
        RestartKind restartKind,
        float deltaSeconds,
        ref Vector3 smoothedLookTarget)
    {
        ComputeBehindTakerPose(spotPosition, aimDirectionXZ, restartKind, out Vector3 desiredPos, out Vector3 desiredLook);

        System.Numerics.Vector3 currentPos = new(camera.Position.X, camera.Position.Y, camera.Position.Z);
        System.Numerics.Vector3 targetPos = new(desiredPos.X, desiredPos.Y, desiredPos.Z);
        System.Numerics.Vector3 nextPos = CameraSmoothing.Step(currentPos, targetPos, SetPieceHalfLifeSeconds, deltaSeconds);
        camera.Position = new Vector3(nextPos.X, nextPos.Y, nextPos.Z);

        System.Numerics.Vector3 curLook = new(smoothedLookTarget.X, smoothedLookTarget.Y, smoothedLookTarget.Z);
        System.Numerics.Vector3 tgtLook = new(desiredLook.X, desiredLook.Y, desiredLook.Z);
        System.Numerics.Vector3 nextLook = CameraSmoothing.Step(curLook, tgtLook, SetPieceHalfLifeSeconds, deltaSeconds);
        smoothedLookTarget = new Vector3(nextLook.X, nextLook.Y, nextLook.Z);

        if (camera.Position.DistanceSquaredTo(smoothedLookTarget) > 0.01f)
            camera.LookAt(smoothedLookTarget, Vector3.Up);
    }

    /// <summary>Snaps directly to the behind-the-taker camera pose (used across skip wipes).</summary>
    public static void SnapToSetPieceBehindTaker(
        Camera3D camera,
        System.Numerics.Vector3 spotPosition,
        System.Numerics.Vector2 aimDirectionXZ,
        RestartKind restartKind,
        out Vector3 lookTarget)
    {
        ComputeBehindTakerPose(spotPosition, aimDirectionXZ, restartKind, out Vector3 desiredPos, out lookTarget);
        camera.Position = desiredPos;
        if (camera.Position.DistanceSquaredTo(lookTarget) > 0.01f)
            camera.LookAt(lookTarget, Vector3.Up);
    }

    /// <summary>Places the camera on a focus point immediately (scene start, no glide-in).</summary>
    public static void SnapTo(Camera3D camera, Vector3 focus, float zoomHeight)
    {
        camera.Position = new Vector3(focus.X, focus.Y + ClampZoomHeight(zoomHeight), focus.Z + DistanceBehind);
        camera.LookAt(focus, Vector3.Up);
    }

    private static void ComputeBehindTakerPose(
        System.Numerics.Vector3 spotPosition,
        System.Numerics.Vector2 aimDirectionXZ,
        RestartKind restartKind,
        out Vector3 cameraPos,
        out Vector3 lookTarget)
    {
        float len = aimDirectionXZ.Length();
        System.Numerics.Vector2 dir = len > 1e-4f
            ? aimDirectionXZ / len
            : new System.Numerics.Vector2(1f, 0f);

        float backDist;
        float height;
        float lookForward;
        float lookY;
        switch (restartKind)
        {
            case RestartKind.PenaltyKick:
                backDist = 7.2f;
                height = 2.8f;
                lookForward = 12.5f;
                lookY = 1.35f;
                break;
            case RestartKind.CornerKick:
                backDist = 9.5f;
                height = 6.8f;
                lookForward = 24f;
                lookY = 1.0f;
                break;
            default: // FreeKick / IndirectFreeKick
                backDist = 8.6f;
                height = 4.2f;
                lookForward = 22f;
                lookY = 1.2f;
                break;
        }

        cameraPos = new Vector3(
            spotPosition.X - dir.X * backDist,
            height,
            spotPosition.Z - dir.Y * backDist);
        lookTarget = new Vector3(
            spotPosition.X + dir.X * lookForward,
            lookY,
            spotPosition.Z + dir.Y * lookForward);
    }

    private static void SmoothTowards(
        Camera3D camera,
        Vector3 focus,
        float zoomHeight,
        float distanceBehind,
        float halfLifeSeconds,
        float deltaSeconds)
    {
        float clampedHeight = ClampZoomHeight(zoomHeight);
        Vector3 desired = new(focus.X, focus.Y + clampedHeight, focus.Z + distanceBehind);
        System.Numerics.Vector3 current = new(camera.Position.X, camera.Position.Y, camera.Position.Z);
        System.Numerics.Vector3 target = new(desired.X, desired.Y, desired.Z);
        System.Numerics.Vector3 smoothed = CameraSmoothing.Step(
            current, target, halfLifeSeconds, deltaSeconds);

        camera.Position = new Vector3(smoothed.X, smoothed.Y, smoothed.Z);

        // Aim from the SMOOTHED position at the focus it implies, not at the raw frame focus.
        // Rotation used to snap to the raw ball position every frame while only the position was
        // smoothed; a contested ball (whose contacts nudge it by a fraction of a metre) therefore
        // re-aimed the camera repeatedly and visibly shook the view whenever two players got close.
        Vector3 lookTarget = new(
            smoothed.X,
            smoothed.Y - clampedHeight,
            smoothed.Z - distanceBehind);
        camera.LookAt(lookTarget, Vector3.Up);
    }
}
