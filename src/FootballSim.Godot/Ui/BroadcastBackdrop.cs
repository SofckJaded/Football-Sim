using System;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Lightweight, zero-3D-overhead 2D layered broadcast backdrop replacing flat <see cref="ColorRect"/> backgrounds
/// on all non-match screens. Renders a deep vertical slate gradient, soft radial stadium spotlight blooms
/// (optionally tinted by active club colours), architectural 1px pitch-geometry watermarks, and subtle diagonal
/// broadcast light streaks with zero per-frame heap allocations.
/// </summary>
public partial class BroadcastBackdrop : Control
{
    private static ImageTexture? _radialBloomTexture;

    private readonly Vector2[] _gradientPoints = new Vector2[4];
    private readonly Color[] _gradientColors =
    {
        UiPalette.BackdropTop,
        UiPalette.BackdropTop,
        UiPalette.BackdropBottom,
        UiPalette.BackdropBottom
    };

    private readonly Vector2[] _streakQuad = new Vector2[4];
    private readonly Color[] _streakColors = new Color[4];

    private Color _primaryTint = UiPalette.AccentPrimary;
    private Color _secondaryTint = new(0.24f, 0.48f, 0.88f, 1f);
    private bool _hasCustomTint;
    private float _driftPhase;
    private bool _isHeadless;

    /// <summary>When true (default in windowed builds), gently drifts the spotlight blooms over time.</summary>
    public bool DriftEnabled { get; set; } = true;

    public BroadcastBackdrop()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
    }

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;

        _isHeadless = string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);
        SetProcess(!_isHeadless && DriftEnabled);
        QueueRedraw();
    }

    public override void _Notification(int what)
    {
        if (what == NotificationResized)
        {
            QueueRedraw();
        }
        else if (what == NotificationApplicationFocusOut)
        {
            SetProcess(false);
        }
        else if (what == NotificationApplicationFocusIn)
        {
            SetProcess(!_isHeadless && DriftEnabled);
        }
    }

    /// <summary>
    /// Sets optional club-colour ambient tints for the top-right and bottom-left spotlight blooms.
    /// Pass <c>null</c> to restore the default broadcast slate/emerald accent wash.
    /// </summary>
    public void SetClubTint(Color? primary, Color? secondary = null)
    {
        if (primary is null && secondary is null)
        {
            _hasCustomTint = false;
            _primaryTint = UiPalette.AccentPrimary;
            _secondaryTint = new Color(0.24f, 0.48f, 0.88f, 1f);
        }
        else
        {
            _hasCustomTint = true;
            _primaryTint = primary ?? UiPalette.AccentPrimary;
            _secondaryTint = secondary ?? primary ?? UiPalette.AccentPrimary;
        }

        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (_isHeadless || !DriftEnabled || !IsVisibleInTree())
        {
            return;
        }

        _driftPhase = (_driftPhase + (float)delta * 0.14f) % (MathF.PI * 2f);
        QueueRedraw();
    }

    public override void _Draw()
    {
        Vector2 size = Size;
        if (size.X <= 1f || size.Y <= 1f)
        {
            return;
        }

        // 1. Deep vertical slate gradient (#0A0E14 -> #111824)
        _gradientPoints[0] = Vector2.Zero;
        _gradientPoints[1] = new Vector2(size.X, 0f);
        _gradientPoints[2] = size;
        _gradientPoints[3] = new Vector2(0f, size.Y);
        DrawPolygon(_gradientPoints, _gradientColors);

        // 2. Luminous stadium spotlight orbs (drifting softly so light refracts visibly through Liquid Glass panels)
        Texture2D bloom = GetRadialBloomTexture();
        float driftX = _isHeadless || !DriftEnabled ? 0f : MathF.Sin(_driftPhase) * size.X * 0.032f;
        float driftY = _isHeadless || !DriftEnabled ? 0f : MathF.Cos(_driftPhase * 0.7f) * size.Y * 0.025f;

        float primaryAlpha = _hasCustomTint ? 0.28f : 0.16f;
        float secondaryAlpha = _hasCustomTint ? 0.22f : 0.13f;

        float radiusA = MathF.Max(size.X, size.Y) * 0.68f;
        var rectA = new Rect2(
            size.X * 0.72f + driftX - radiusA * 0.5f,
            size.Y * 0.18f + driftY - radiusA * 0.5f,
            radiusA,
            radiusA);
        DrawTextureRect(bloom, rectA, tile: false, modulate: UiPalette.WithAlpha(_primaryTint, primaryAlpha));

        float radiusB = MathF.Max(size.X, size.Y) * 0.62f;
        var rectB = new Rect2(
            size.X * 0.88f - driftX * 0.8f - radiusB * 0.5f,
            size.Y * 0.76f - driftY * 0.8f - radiusB * 0.5f,
            radiusB,
            radiusB);
        DrawTextureRect(bloom, rectB, tile: false, modulate: UiPalette.WithAlpha(_secondaryTint, secondaryAlpha));

        // Soft cool overhead stadium wash on top-left to give depth behind the navigation rail
        float radiusC = MathF.Max(size.X, size.Y) * 0.54f;
        var rectC = new Rect2(
            size.X * 0.14f - driftX * 0.4f - radiusC * 0.5f,
            size.Y * 0.10f + driftY * 0.4f - radiusC * 0.5f,
            radiusC,
            radiusC);
        DrawTextureRect(bloom, rectC, tile: false, modulate: new Color(0.18f, 0.42f, 0.76f, 0.11f));

        // 3. Delicate angled floodlight rays
        DrawDiagonalStreak(size, 0.46f, 0.14f, 0.032f);
        DrawDiagonalStreak(size, 0.68f, 0.075f, 0.024f);

        // 4. Clean architectural pitch arcs (no graph-paper grid)
        DrawPitchWatermark(size);
    }

    private void DrawDiagonalStreak(Vector2 size, float startXRatio, float widthRatio, float alpha)
    {
        float x0 = size.X * startXRatio;
        float w = size.X * widthRatio;
        float slant = size.Y * 0.34f;

        _streakQuad[0] = new Vector2(x0, 0f);
        _streakQuad[1] = new Vector2(x0 + w, 0f);
        _streakQuad[2] = new Vector2(x0 + w - slant, size.Y);
        _streakQuad[3] = new Vector2(x0 - slant, size.Y);

        var topCol = new Color(1f, 1f, 1f, alpha);
        var botCol = new Color(1f, 1f, 1f, 0f);
        _streakColors[0] = topCol;
        _streakColors[1] = topCol;
        _streakColors[2] = botCol;
        _streakColors[3] = botCol;

        DrawPolygon(_streakQuad, _streakColors);
    }

    private void DrawPitchWatermark(Vector2 size)
    {
        var lineColor = new Color(1f, 1f, 1f, 0.045f);
        var accentLine = new Color(1f, 1f, 1f, 0.025f);

        // Halfway line & large stadium centre-circle motif behind the showcase area
        float halfX = size.X * 0.62f;
        DrawLine(new Vector2(halfX, 0f), new Vector2(halfX, size.Y), accentLine, 1f);

        float centerRadius = MathF.Min(size.X, size.Y) * 0.34f;
        var center = new Vector2(halfX, size.Y * 0.52f);
        DrawArc(center, centerRadius, 0f, MathF.PI * 2f, 96, lineColor, 1f, antialiased: true);
        DrawArc(center, centerRadius * 1.42f, -0.55f, 0.55f, 48, accentLine, 1f, antialiased: true);
        DrawCircle(center, 2.5f, lineColor);
    }

    private static ImageTexture GetRadialBloomTexture()
    {
        if (_radialBloomTexture is not null)
        {
            return _radialBloomTexture;
        }

        const int dim = 128;
        byte[] data = new byte[dim * dim * 4];
        float half = (dim - 1) * 0.5f;

        for (int y = 0; y < dim; y++)
        {
            float dy = (y - half) / half;
            for (int x = 0; x < dim; x++)
            {
                float dx = (x - half) / half;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                float t = Math.Clamp(1f - dist, 0f, 1f);
                // Smooth cubic falloff avoids any banding edge
                float alpha = t * t * (3f - 2f * t);

                int idx = (y * dim + x) * 4;
                data[idx] = 255;
                data[idx + 1] = 255;
                data[idx + 2] = 255;
                data[idx + 3] = (byte)Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255);
            }
        }

        Image image = Image.CreateFromData(dim, dim, useMipmaps: false, Image.Format.Rgba8, data);
        _radialBloomTexture = ImageTexture.CreateFromImage(image);
        return _radialBloomTexture;
    }
}
