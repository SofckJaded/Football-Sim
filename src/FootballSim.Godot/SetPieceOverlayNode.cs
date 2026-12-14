using System;
using Godot;
using FootballSim;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Rules;

namespace FootballSim.GodotClient;

/// <summary>
/// Lightweight single-draw-call 3D pitch overlay for set pieces (SP6).
/// Renders aiming reticles, dotted curved trajectory previews, and highlighted teammate rings
/// when the locked human is the taker in <see cref="StoppageSubPhase.Ready"/>, plus a subtle
/// anchor waypoint ring when an off-ball human is jogging to a set-piece slot.
/// </summary>
public sealed class SetPieceOverlayNode
{
    private const float GroundY = 0.045f;

    private static readonly Color ReticlePrimary = new(0.98f, 0.96f, 0.90f, 0.92f);
    private static readonly Color ReticleFill = new(0.38f, 0.80f, 1.00f, 0.24f);
    private static readonly Color ArcColor = new(0.60f, 0.88f, 1.00f, 0.78f);
    private static readonly Color OpenTargetColor = new(0.32f, 0.92f, 0.56f, 0.90f);
    private static readonly Color MarkedTargetColor = new(0.98f, 0.72f, 0.24f, 0.88f);
    private static readonly Color WaypointColor = new(0.45f, 0.82f, 1.00f, 0.58f);

    private readonly DebugMeshPainter _painter;

    public SetPieceOverlayNode(Node3D parent)
    {
        _painter = new DebugMeshPainter(parent, "SetPieceOverlay");
    }

    public void Refresh(MatchSimulationEngine engine, HumanInputController? human)
    {
        if (human is null || human.IsSpectatorMode)
        {
            _painter.Visible = false;
            return;
        }

        MatchRulesEngine rules = engine.Rules;
        StoppageSubPhase subPhase = rules.SubPhase;
        RestartKind restart = rules.ActiveRestart;

        if (subPhase == StoppageSubPhase.None || restart == RestartKind.None)
        {
            _painter.Visible = false;
            return;
        }

        // Human is the active taker in Ready: draw restart-specific aiming visuals.
        if (human.IsInSetPieceControlMode && subPhase == StoppageSubPhase.Ready)
        {
            _painter.Visible = true;
            _painter.Begin();

            System.Numerics.Vector3 spot = rules.RestartSpot;
            Vector3 spot3 = new(spot.X, GroundY, spot.Z);
            System.Numerics.Vector2 aim = human.SetPieceAimDirectionXZ;
            if (aim.LengthSquared() < 1e-4f) aim = new System.Numerics.Vector2(1f, 0f);
            else aim = System.Numerics.Vector2.Normalize(aim);

            switch (restart)
            {
                case RestartKind.CornerKick:
                    DrawCornerOrWideFreeKick(engine, human, spot3, aim, isCorner: true);
                    break;
                case RestartKind.FreeKick:
                case RestartKind.IndirectFreeKick:
                    DrawFreeKick(engine, human, spot3, aim);
                    break;
                case RestartKind.PenaltyKick:
                    DrawPenalty(engine, human, spot3, aim);
                    break;
                case RestartKind.ThrowIn:
                    DrawThrowIn(engine, human, spot3, aim);
                    break;
                case RestartKind.GoalKick:
                case RestartKind.Kickoff:
                    DrawDirectionalRestart(engine, human, spot3, aim, restart == RestartKind.GoalKick ? 14f : 8f);
                    break;
            }

            _painter.End();
            return;
        }

        // Off-ball human during TransitionJog or Ready: subtle assigned anchor waypoint ring.
        if ((subPhase == StoppageSubPhase.TransitionJog || subPhase == StoppageSubPhase.Ready)
            && rules.TryGetStoppageAnchor(human.LockedPlayerId, out System.Numerics.Vector3 anchor))
        {
            _painter.Visible = true;
            _painter.Begin();
            Vector3 anchor3 = new(anchor.X, GroundY, anchor.Z);
            _painter.Ring(anchor3, 0.72f, 0.10f, WaypointColor);
            _painter.Disc(anchor3, 0.20f, WaypointColor);
            _painter.End();
            return;
        }

        _painter.Visible = false;
    }

    private void DrawCornerOrWideFreeKick(
        MatchSimulationEngine engine,
        HumanInputController human,
        Vector3 spot3,
        System.Numerics.Vector2 aim,
        bool isCorner)
    {
        float power = MathF.Max(0.45f, human.ChargedPower01);
        Vector3 target3 = ResolveTargetPoint(human, spot3, aim, isCorner ? 16f + 16f * power : 18f + 16f * power);

        // Ground landing ring + center cross.
        _painter.Disc(target3, 1.45f, ReticleFill);
        _painter.Ring(target3, 1.55f, 0.14f, ReticlePrimary);
        _painter.Cross(target3, 0.45f, 0.08f, ReticlePrimary);

        // Dotted curved trajectory preview reflecting SetPieceCurve01 & SetPieceElevation01.
        DrawCurvedArcPreview(spot3, target3, human.SetPieceCurve01, 0.55f + 0.45f * human.SetPieceElevation01);

        // Highlight short-corner / highlighted teammate.
        DrawHighlightedTeammateRing(engine, human);
    }

    private void DrawFreeKick(
        MatchSimulationEngine engine,
        HumanInputController human,
        Vector3 spot3,
        System.Numerics.Vector2 aim)
    {
        // Determine whether this is direct shooting range or wide delivery range (half-aware).
        float homeDirX = engine.Rules.GetHomeAttackDirectionX();
        float attackDirX = engine.Rules.RestartTeam == TeamId.Home ? homeDirX : -homeDirX;
        float oppGoalX = attackDirX * engine.Pitch.HalfLength;
        float distToGoal = MathF.Sqrt(
            (oppGoalX - spot3.X) * (oppGoalX - spot3.X) + spot3.Z * spot3.Z);

        if (distToGoal > 30f || MathF.Abs(spot3.Z) > 20f)
        {
            DrawCornerOrWideFreeKick(engine, human, spot3, aim, isCorner: false);
            return;
        }

        float arrowLength = MathF.Min(distToGoal, 14f + 10f * human.ChargedPower01);
        Vector3 tip = new(spot3.X + aim.X * arrowLength, GroundY, spot3.Z + aim.Y * arrowLength);

        // Subtle aiming arrow + curl preview arc toward goal.
        _painter.Arrow(spot3, tip, 0.12f, ReticlePrimary);
        DrawCurvedArcPreview(spot3, tip, human.SetPieceCurve01, 0.25f + 0.35f * human.SetPieceElevation01);
        DrawHighlightedTeammateRing(engine, human);
    }

    private void DrawPenalty(
        MatchSimulationEngine engine,
        HumanInputController human,
        Vector3 spot3,
        System.Numerics.Vector2 aim)
    {
        float homeDirX = engine.Rules.GetHomeAttackDirectionX();
        float attackDirX = engine.Rules.RestartTeam == TeamId.Home ? homeDirX : -homeDirX;
        float oppGoalX = attackDirX * engine.Pitch.HalfLength;
        float targetZ = human.SetPieceTargetPointXZ.HasValue
            ? Mathf.Clamp(human.SetPieceTargetPointXZ.Value.Y, -3.5f, 3.5f)
            : Mathf.Clamp(aim.Y * 4.5f, -3.4f, 3.4f);
        float targetY = 0.45f + 1.65f * Mathf.Clamp(human.ChargedPower01 * 0.75f + human.SetPieceElevation01 * 0.25f, 0f, 1f);

        Vector3 groundGoalPoint = new(oppGoalX, GroundY, targetZ);
        Vector3 goalReticle = new(oppGoalX - attackDirX * 0.12f, targetY, targetZ);

        _painter.DashedLine(spot3, groundGoalPoint, 0.08f, ArcColor, dashLength: 0.65f, gapLength: 0.45f);
        _painter.Ring(groundGoalPoint, 0.55f, 0.10f, ReticlePrimary);

        // Vertical post indicator up to target height on the goal plane.
        _painter.Line(groundGoalPoint, goalReticle, 0.06f, ArcColor);
        _painter.Cross(new Vector3(goalReticle.X, GroundY, goalReticle.Z), 0.35f, 0.08f, OpenTargetColor);
    }

    private void DrawThrowIn(
        MatchSimulationEngine engine,
        HumanInputController human,
        Vector3 spot3,
        System.Numerics.Vector2 aim)
    {
        float length = 6.5f + 8.5f * human.ChargedPower01;
        Vector3 tip = new(spot3.X + aim.X * length, GroundY, spot3.Z + aim.Y * length);
        _painter.Arrow(spot3, tip, 0.14f, ReticlePrimary);

        DrawHighlightedTeammateRing(engine, human);
    }

    private void DrawDirectionalRestart(
        MatchSimulationEngine engine,
        HumanInputController human,
        Vector3 spot3,
        System.Numerics.Vector2 aim,
        float baseLength)
    {
        float length = baseLength + 10f * human.ChargedPower01;
        Vector3 tip = new(spot3.X + aim.X * length, GroundY, spot3.Z + aim.Y * length);
        _painter.Arrow(spot3, tip, 0.12f, ReticlePrimary);
        DrawHighlightedTeammateRing(engine, human);
    }

    private void DrawCurvedArcPreview(Vector3 start, Vector3 end, float curve01, float heightScale)
    {
        Vector3 delta = end - start;
        float dist = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
        if (dist < 1f) return;

        // Perpendicular XZ vector for lateral Magnus bend preview.
        float invDist = 1f / dist;
        float perpX = -delta.Z * invDist;
        float perpZ = delta.X * invDist;
        float maxLateralBend = curve01 * MathF.Min(dist * 0.22f, 4.8f);
        float maxArcHeight = MathF.Min(dist * 0.16f, 4.5f) * heightScale;

        const int segments = 14;
        for (int i = 0; i < segments; i += 2)
        {
            float t0 = i / (float)segments;
            float t1 = MathF.Min(1f, (i + 1) / (float)segments);
            Vector3 p0 = SampleArc(start, end, perpX, perpZ, maxLateralBend, maxArcHeight, t0);
            Vector3 p1 = SampleArc(start, end, perpX, perpZ, maxLateralBend, maxArcHeight, t1);
            _painter.Line(p0, p1, 0.08f, ArcColor);
        }
    }

    private static Vector3 SampleArc(
        Vector3 start,
        Vector3 end,
        float perpX,
        float perpZ,
        float maxLateralBend,
        float maxArcHeight,
        float t)
    {
        float parabolic = 4f * t * (1f - t);
        float x = Mathf.Lerp(start.X, end.X, t) + perpX * maxLateralBend * parabolic;
        float z = Mathf.Lerp(start.Z, end.Z, t) + perpZ * maxLateralBend * parabolic;
        // Ground-projected dotted preview with subtle lift so it remains readable from both cameras.
        float y = GroundY + maxArcHeight * 0.35f * parabolic;
        return new Vector3(x, y, z);
    }

    private void DrawHighlightedTeammateRing(MatchSimulationEngine engine, HumanInputController human)
    {
        int? targetId = human.SetPieceHighlightedTeammateId;
        if (!targetId.HasValue) return;

        FootballerState? mate = null;
        for (int i = 0; i < engine.Players.Count; i++)
        {
            if (engine.Players[i].Id == targetId.Value)
            {
                mate = engine.Players[i];
                break;
            }
        }
        if (mate is null || !mate.IsActiveOnPitch) return;

        // Open (green) vs marked (amber) based on nearest opponent proximity.
        float nearestOppDistSq = float.MaxValue;
        for (int i = 0; i < engine.Players.Count; i++)
        {
            FootballerState other = engine.Players[i];
            if (!other.IsActiveOnPitch || other.Team == mate.Team) continue;
            float dx = other.Position.X - mate.Position.X;
            float dz = other.Position.Z - mate.Position.Z;
            float dSq = dx * dx + dz * dz;
            if (dSq < nearestOppDistSq) nearestOppDistSq = dSq;
        }

        Color ringColor = nearestOppDistSq >= 9.0f ? OpenTargetColor : MarkedTargetColor;
        Vector3 matePos = new(mate.Position.X, GroundY, mate.Position.Z);
        _painter.Ring(matePos, 0.85f, 0.13f, ringColor);
    }

    private static Vector3 ResolveTargetPoint(
        HumanInputController human,
        Vector3 spot3,
        System.Numerics.Vector2 aim,
        float fallbackDistance)
    {
        if (human.SetPieceTargetPointXZ.HasValue)
        {
            System.Numerics.Vector2 pt = human.SetPieceTargetPointXZ.Value;
            return new Vector3(pt.X, GroundY, pt.Y);
        }

        return new Vector3(spot3.X + aim.X * fallbackDistance, GroundY, spot3.Z + aim.Y * fallbackDistance);
    }
}
