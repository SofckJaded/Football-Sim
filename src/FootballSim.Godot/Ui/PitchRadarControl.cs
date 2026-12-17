using System;
using System.Collections.Generic;
using FootballSim.Core;
using FootballSim.Locomotion;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Toggleable bottom-center 2D broadcast pitch radar displaying live player positions, goalkeepers,
/// ball, and the controlled human player's pulsing ring and facing chevron.
/// Designed for strict hot-path discipline: zero LINQ queries and zero per-frame heap allocations.
/// </summary>
public sealed partial class PitchRadarControl : Control
{
    /// <summary>Base radar width at 1.0x HUD scale.</summary>
    public const float BaseWidth = 172f;

    /// <summary>Base radar height at 1.0x HUD scale.</summary>
    public const float BaseHeight = 108f;

    /// <summary>Base bottom margin matching the HUD edge grid at 1.0x HUD scale.</summary>
    public const float BaseBottomMargin = 14f;

    private const float KitClashDistanceThreshold = 0.36f;
    private const int MaxRadarPlayers = 32;

    private struct RadarDot
    {
        public float NormX;
        public float NormZ;
        public float FacingX;
        public float FacingZ;
        public bool IsHome;
        public bool IsGoalkeeper;
        public bool IsHuman;
    }

    private readonly RadarDot[] _dots = new RadarDot[MaxRadarPlayers];
    private readonly Vector2[] _diamondScratch = new Vector2[4];
    private readonly Vector2[] _diamondOutlineScratch = new Vector2[5];
    private readonly Vector2[] _chevronScratch = new Vector2[3];

    private int _dotCount;
    private float _ballNormX = 0.5f;
    private float _ballNormZ = 0.5f;
    private bool _hasBall;
    private float _pulsePhase;

    private StyleBoxFlat _panelStyle = null!;

    private Color _homeFill = UiPalette.GenericHomePrimary;
    private Color _homeBorder = UiPalette.TextPrimary;
    private Color _awayFill = UiPalette.GenericAwayPrimary;
    private Color _awayBorder = UiPalette.TextPrimary;

    private static readonly Color PitchFill = new(0.055f, 0.098f, 0.118f, 0.78f);
    private static readonly Color PitchStripe = new(0.072f, 0.125f, 0.145f, 0.42f);
    private static readonly Color PitchLine = new(0.92f, 0.96f, 0.98f, 0.28f);
    private static readonly Color PitchGoalLine = new(0.92f, 0.96f, 0.98f, 0.52f);
    private static readonly Color TopBevel = new(1f, 1f, 1f, 0.16f);
    private static readonly Color BallCore = new(1f, 1f, 1f, 1f);
    private static readonly Color BallRing = UiPalette.AccentGold;
    private static readonly Color GkTrim = UiPalette.AccentGold;

    /// <summary>Number of active player dots currently buffered for rendering.</summary>
    public int ActiveDotCount => _dotCount;

    /// <summary>True when the kit-clash guard substituted the away radar fill colour.</summary>
    public bool KitClashFallbackActive { get; private set; }

    /// <summary>Effective fill colour used for away team dots after kit-clash guarding.</summary>
    public Color EffectiveAwayColor => _awayFill;

    /// <summary>True once a valid ball position has been pushed into the radar.</summary>
    public bool IsBallVisible => _hasBall;

    /// <summary>
    /// Computes the anchored bottom-center radar rectangle for the given viewport and HUD scale,
    /// shared with <see cref="MatchHud"/> so prompt pills sit cleanly above the radar without overlap.
    /// </summary>
    public static Rect2 ComputeRadarRect(Vector2 viewport, float hudScale)
    {
        float scale = Math.Clamp(hudScale, 0.75f, 1.35f);
        float w = MathF.Round(BaseWidth * scale);
        float h = MathF.Round(BaseHeight * scale);
        float margin = MathF.Round(BaseBottomMargin * scale);
        float x = MathF.Round((viewport.X - w) * 0.5f);
        float y = MathF.Round(viewport.Y - margin - h);
        return new Rect2(x, y, w, h);
    }

    /// <summary>
    /// Resolves an away radar fill colour that remains clearly distinct from both
    /// <paramref name="homePrimary"/> and <paramref name="homeSecondary"/>.
    /// </summary>
    public static Color ResolveAwayRadarColor(
        Color homePrimary,
        Color awayPrimary,
        Color awaySecondary,
        out bool fallbackUsed,
        Color? homeSecondary = null)
    {
        if (PerceptualColorDistance(homePrimary, awayPrimary) >= KitClashDistanceThreshold)
        {
            fallbackUsed = false;
            return EnsureVisibleOnDarkPitch(awayPrimary);
        }

        fallbackUsed = true;
        bool secondaryDistinctFromHome =
            PerceptualColorDistance(homePrimary, awaySecondary) >= KitClashDistanceThreshold &&
            (!homeSecondary.HasValue || PerceptualColorDistance(homeSecondary.Value, awaySecondary) >= 0.28f);

        if (secondaryDistinctFromHome)
        {
            return EnsureVisibleOnDarkPitch(awaySecondary);
        }

        // High-contrast fallback: crisp white if home is dark/saturated, sky-blue or crimson if home is light.
        float homeLum = UiPalette.RelativeLuminance(homePrimary);
        return homeLum > 0.55f ? new Color(0.24f, 0.72f, 1.0f, 1f) : UiPalette.TextPrimary;
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _panelStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceBase, 0.86f),
            BorderColor = UiPalette.BorderStrong,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1
        };
        _panelStyle.SetCornerRadiusAll(UiPalette.RadiusSm);
    }

    /// <summary>Configures Home and Away kit colours with automatic kit-clash protection.</summary>
    public void SetTeamColors(Color homePrimary, Color homeSecondary, Color awayPrimary, Color awaySecondary)
    {
        _homeFill = EnsureVisibleOnDarkPitch(homePrimary);
        _homeBorder = ChooseDotBorder(_homeFill, homeSecondary);

        _awayFill = ResolveAwayRadarColor(_homeFill, awayPrimary, awaySecondary, out bool fallbackUsed, homeSecondary);
        KitClashFallbackActive = fallbackUsed;
        _awayBorder = ChooseDotBorder(_awayFill, fallbackUsed ? UiPalette.BgCanvas : awaySecondary);
        QueueRedraw();
    }

    /// <summary>
    /// Snapshots live player and ball positions into the pre-allocated radar buffer without heap allocations.
    /// </summary>
    public void Refresh(MatchSimulationEngine engine, int? humanPlayerId, float deltaSeconds)
    {
        bool shouldShow = GameSettings.ShowPitchRadar;
        if (Visible != shouldShow)
        {
            Visible = shouldShow;
        }

        if (!shouldShow)
        {
            return;
        }

        _pulsePhase += MathF.Max(0f, deltaSeconds) * 4.2f;
        if (_pulsePhase > MathF.Tau)
        {
            _pulsePhase -= MathF.Tau;
        }

        PitchDimensions pitch = engine.Pitch;
        float invLength = pitch.Length > 0.01f ? 1f / pitch.Length : 1f / 105f;
        float invWidth = pitch.Width > 0.01f ? 1f / pitch.Width : 1f / 68f;
        float halfL = pitch.HalfLength;
        float halfW = pitch.HalfWidth;

        IReadOnlyList<FootballerState> players = engine.Players;
        int count = 0;
        for (int i = 0; i < players.Count && count < MaxRadarPlayers; i++)
        {
            FootballerState player = players[i];
            if (!player.IsActiveOnPitch) continue;

            float nx = Math.Clamp((player.Position.X + halfL) * invLength, 0f, 1f);
            float nz = Math.Clamp((player.Position.Z + halfW) * invWidth, 0f, 1f);

            float fx = player.FacingXZ.X;
            float fz = player.FacingXZ.Y;
            float flenSq = fx * fx + fz * fz;
            if (flenSq > 1e-4f)
            {
                float invLen = 1f / MathF.Sqrt(flenSq);
                fx *= invLen;
                fz *= invLen;
            }
            else
            {
                fx = player.Team == TeamId.Home ? 1f : -1f;
                fz = 0f;
            }

            _dots[count] = new RadarDot
            {
                NormX = nx,
                NormZ = nz,
                FacingX = fx,
                FacingZ = fz,
                IsHome = player.Team == TeamId.Home,
                IsGoalkeeper = player.Role == TacticalRole.Goalkeeper,
                IsHuman = humanPlayerId.HasValue && player.Id == humanPlayerId.Value
            };
            count++;
        }

        _dotCount = count;
        _ballNormX = Math.Clamp((engine.Ball.Position.X + halfL) * invLength, 0f, 1f);
        _ballNormZ = Math.Clamp((engine.Ball.Position.Z + halfW) * invWidth, 0f, 1f);
        _hasBall = true;

        QueueRedraw();
    }

    public override void _Draw()
    {
        if (!Visible || _panelStyle is null) return;

        Vector2 viewport = Size;
        if (viewport.X < 480f || viewport.Y < 260f) return;

        float scale = GameSettings.HudScale;
        Rect2 outer = ComputeRadarRect(viewport, scale);

        // Outer glass frame + crisp 1px top specular bevel.
        DrawStyleBox(_panelStyle, outer);
        DrawLine(
            new Vector2(outer.Position.X + 1f, outer.Position.Y + 1f),
            new Vector2(outer.End.X - 1f, outer.Position.Y + 1f),
            TopBevel,
            1f);

        float pad = MathF.Round(7f * scale);
        Rect2 pitchRect = new(
            outer.Position.X + pad,
            outer.Position.Y + pad,
            outer.Size.X - pad * 2f,
            outer.Size.Y - pad * 2f);

        DrawPitchMarkings(pitchRect, scale);
        DrawEntities(pitchRect, scale);
    }

    private void DrawPitchMarkings(Rect2 rect, float scale)
    {
        DrawRect(rect, PitchFill);

        // Subtle alternating mowing stripes for crisp broadcast depth.
        const int stripeCount = 8;
        float stripeW = rect.Size.X / stripeCount;
        for (int i = 0; i < stripeCount; i += 2)
        {
            DrawRect(new Rect2(rect.Position.X + i * stripeW, rect.Position.Y, stripeW, rect.Size.Y), PitchStripe);
        }

        float lineW = MathF.Max(1f, MathF.Round(1f * scale));
        float left = rect.Position.X;
        float top = rect.Position.Y;
        float right = rect.End.X;
        float bottom = rect.End.Y;
        float midX = left + rect.Size.X * 0.5f;
        float midY = top + rect.Size.Y * 0.5f;

        // Touchlines & goal lines.
        DrawRect(rect, PitchLine, filled: false, width: lineW);

        // Halfway line & centre circle.
        DrawLine(new Vector2(midX, top), new Vector2(midX, bottom), PitchLine, lineW);
        float centreRadius = rect.Size.Y * (9.15f / 68f);
        DrawArc(new Vector2(midX, midY), centreRadius, 0f, MathF.Tau, 28, PitchLine, lineW, antialiased: true);
        DrawCircle(new Vector2(midX, midY), MathF.Max(1.3f, 1.5f * scale), PitchLine);

        // Penalty areas (16.5m x 40.32m on 105m x 68m pitch).
        float penW = rect.Size.X * (16.5f / 105f);
        float penH = rect.Size.Y * (40.32f / 68f);
        float penY = midY - penH * 0.5f;
        DrawRect(new Rect2(left, penY, penW, penH), PitchLine, filled: false, width: lineW);
        DrawRect(new Rect2(right - penW, penY, penW, penH), PitchLine, filled: false, width: lineW);

        // 6-yard boxes (5.5m x 18.32m).
        float sixW = rect.Size.X * (5.5f / 105f);
        float sixH = rect.Size.Y * (18.32f / 68f);
        float sixY = midY - sixH * 0.5f;
        DrawRect(new Rect2(left, sixY, sixW, sixH), PitchLine, filled: false, width: lineW);
        DrawRect(new Rect2(right - sixW, sixY, sixW, sixH), PitchLine, filled: false, width: lineW);

        // Goal mouths (7.32m).
        float goalH = rect.Size.Y * (7.32f / 68f);
        float goalY = midY - goalH * 0.5f;
        float goalDepth = MathF.Max(2f, 2.5f * scale);
        DrawRect(new Rect2(left - goalDepth, goalY, goalDepth, goalH), PitchGoalLine, filled: false, width: lineW);
        DrawRect(new Rect2(right, goalY, goalDepth, goalH), PitchGoalLine, filled: false, width: lineW);
    }

    private void DrawEntities(Rect2 pitchRect, float scale)
    {
        float dotRadius = 3.2f * scale;
        float gkRadius = 4.0f * scale;
        float borderW = MathF.Max(1f, 1.1f * scale);
        int humanIndex = -1;

        // First pass: non-human players so the controlled human marker always renders cleanly on top.
        for (int i = 0; i < _dotCount; i++)
        {
            if (_dots[i].IsHuman)
            {
                humanIndex = i;
                continue;
            }

            DrawPlayerDot(pitchRect, in _dots[i], dotRadius, gkRadius, borderW);
        }

        // Second pass: controlled human player with pulsing emerald ring + facing chevron.
        if (humanIndex >= 0)
        {
            ref readonly RadarDot human = ref _dots[humanIndex];
            Vector2 pos = MapToPitch(pitchRect, human.NormX, human.NormZ);

            float pulse01 = 0.5f + 0.5f * MathF.Sin(_pulsePhase);
            float ringRadius = dotRadius + (2.6f + pulse01 * 2.2f) * scale;
            Color ringColor = UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.55f + pulse01 * 0.35f);
            DrawArc(pos, ringRadius, 0f, MathF.Tau, 20, ringColor, MathF.Max(1.3f, 1.5f * scale), antialiased: true);

            // Directional facing chevron ahead of the human dot.
            Vector2 dir = new(human.FacingX, human.FacingZ);
            Vector2 perp = new(-dir.Y, dir.X);
            float tipDist = dotRadius + 5.2f * scale;
            float baseDist = dotRadius + 2.4f * scale;
            float wing = 2.6f * scale;

            _chevronScratch[0] = pos + dir * baseDist + perp * wing;
            _chevronScratch[1] = pos + dir * tipDist;
            _chevronScratch[2] = pos + dir * baseDist - perp * wing;
            DrawPolyline(_chevronScratch, UiPalette.AccentPrimary, MathF.Max(1.3f, 1.5f * scale), antialiased: true);

            DrawPlayerDot(pitchRect, in human, dotRadius * 1.12f, gkRadius * 1.08f, borderW);
        }

        // Ball on top of all player dots.
        if (_hasBall)
        {
            Vector2 ballPos = MapToPitch(pitchRect, _ballNormX, _ballNormZ);
            float ballRadius = 2.6f * scale;
            DrawCircle(ballPos, ballRadius + 1.4f * scale, UiPalette.WithAlpha(BallRing, 0.85f));
            DrawCircle(ballPos, ballRadius, BallCore);
        }
    }

    private void DrawPlayerDot(Rect2 pitchRect, in RadarDot dot, float dotRadius, float gkRadius, float borderW)
    {
        Vector2 pos = MapToPitch(pitchRect, dot.NormX, dot.NormZ);
        Color fill = dot.IsHome ? _homeFill : _awayFill;
        Color border = dot.IsHome ? _homeBorder : _awayBorder;

        if (dot.IsGoalkeeper)
        {
            _diamondScratch[0] = new Vector2(pos.X, pos.Y - gkRadius);
            _diamondScratch[1] = new Vector2(pos.X + gkRadius, pos.Y);
            _diamondScratch[2] = new Vector2(pos.X, pos.Y + gkRadius);
            _diamondScratch[3] = new Vector2(pos.X - gkRadius, pos.Y);
            DrawColoredPolygon(_diamondScratch, fill);

            _diamondOutlineScratch[0] = _diamondScratch[0];
            _diamondOutlineScratch[1] = _diamondScratch[1];
            _diamondOutlineScratch[2] = _diamondScratch[2];
            _diamondOutlineScratch[3] = _diamondScratch[3];
            _diamondOutlineScratch[4] = _diamondScratch[0];
            DrawPolyline(_diamondOutlineScratch, GkTrim, borderW, antialiased: true);
            return;
        }

        DrawCircle(pos, dotRadius, fill);
        DrawArc(pos, dotRadius, 0f, MathF.Tau, 14, border, borderW, antialiased: true);
    }

    private static Vector2 MapToPitch(Rect2 pitchRect, float normX, float normZ) =>
        new(pitchRect.Position.X + normX * pitchRect.Size.X, pitchRect.Position.Y + normZ * pitchRect.Size.Y);

    private static float PerceptualColorDistance(Color a, Color b)
    {
        float dr = a.R - b.R;
        float dg = a.G - b.G;
        float db = a.B - b.B;
        // Weighted RGB distance (approximates human luminance sensitivity without trig/allocs).
        return MathF.Sqrt(0.30f * dr * dr + 0.59f * dg * dg + 0.11f * db * db);
    }

    private static Color EnsureVisibleOnDarkPitch(Color color)
    {
        float lum = UiPalette.RelativeLuminance(color);
        if (lum >= 0.06f) return new Color(color.R, color.G, color.B, 1f);
        // Lift very dark navy/black kits slightly so dots remain legible against the slate pitch.
        return color.Lerp(UiPalette.TextSecondary, 0.35f);
    }

    private static Color ChooseDotBorder(Color fill, Color secondary)
    {
        Color opaqueSecondary = new(secondary.R, secondary.G, secondary.B, 1f);
        if (UiPalette.ContrastRatio(fill, opaqueSecondary) >= 2.6f)
        {
            return opaqueSecondary;
        }

        return UiPalette.RelativeLuminance(fill) > 0.45f
            ? UiPalette.BgCanvas
            : UiPalette.TextPrimary;
    }
}
