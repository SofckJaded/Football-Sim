using System;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Minimalist, zero-allocation 2D tactical pitch preview displaying Home vs. Away 11-player formations
/// in their real club kit colours with automatic kit-clash protection. Used on the Main Menu Matchday
/// showcase and reusable on Match Setup / Career Hub.
/// </summary>
public partial class TacticalPitchPreview : Control
{
    private static readonly Vector2[] Formation433 =
    {
        new(0.06f, 0.50f), // GK
        new(0.18f, 0.14f), new(0.16f, 0.38f), new(0.16f, 0.62f), new(0.18f, 0.86f), // DEF
        new(0.28f, 0.50f), new(0.32f, 0.27f), new(0.32f, 0.73f), // MID
        new(0.43f, 0.18f), new(0.45f, 0.50f), new(0.43f, 0.82f)  // FWD
    };

    private static readonly Vector2[] Formation4231 =
    {
        new(0.06f, 0.50f), // GK
        new(0.18f, 0.15f), new(0.16f, 0.39f), new(0.16f, 0.61f), new(0.18f, 0.85f), // DEF
        new(0.27f, 0.37f), new(0.27f, 0.63f), // CDM
        new(0.36f, 0.19f), new(0.37f, 0.50f), new(0.36f, 0.81f), // AM
        new(0.46f, 0.50f)  // ST
    };

    private static readonly Vector2[] Formation442 =
    {
        new(0.06f, 0.50f), // GK
        new(0.17f, 0.15f), new(0.15f, 0.38f), new(0.15f, 0.62f), new(0.17f, 0.85f), // DEF
        new(0.31f, 0.14f), new(0.29f, 0.39f), new(0.29f, 0.61f), new(0.31f, 0.86f), // MID
        new(0.44f, 0.37f), new(0.44f, 0.63f)  // FWD
    };

    private static readonly Vector2[] Formation352 =
    {
        new(0.06f, 0.50f), // GK
        new(0.16f, 0.26f), new(0.15f, 0.50f), new(0.16f, 0.74f), // CB
        new(0.30f, 0.11f), new(0.27f, 0.36f), new(0.32f, 0.50f), new(0.27f, 0.64f), new(0.30f, 0.89f), // MID/WB
        new(0.44f, 0.37f), new(0.44f, 0.63f)  // FWD
    };

    private Color _homeFill = UiPalette.GenericHomePrimary;
    private Color _homeTrim = UiPalette.GenericHomeSecondary;
    private Color _awayFill = UiPalette.GenericAwayPrimary;
    private Color _awayTrim = UiPalette.GenericAwaySecondary;
    private Vector2[] _homeShape = Formation433;
    private Vector2[] _awayShape = Formation4231;

    public TacticalPitchPreview()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(360f, 176f);
        MouseFilter = MouseFilterEnum.Ignore;
    }

    /// <summary>Updates both sides' kit colours (with automatic clash guard) and tactical shapes.</summary>
    public void SetMatchup(
        Color homePrimary,
        Color homeSecondary,
        string? homeStyle,
        Color awayPrimary,
        Color awaySecondary,
        string? awayStyle)
    {
        _homeFill = homePrimary;
        _homeTrim = UiPalette.EnsureTrimContrast(homePrimary, homeSecondary, 2.2f);

        // Automatic kit-clash protection: if both clubs wear similar primary colours, swap Away to its change strip.
        if (UiPalette.AreColorsTooClose(homePrimary, awayPrimary))
        {
            Color altFill = !UiPalette.AreColorsTooClose(homePrimary, awaySecondary)
                ? awaySecondary
                : UiPalette.TextPrimary;
            _awayFill = altFill;
            _awayTrim = UiPalette.EnsureTrimContrast(altFill, awayPrimary, 2.4f);
        }
        else
        {
            _awayFill = awayPrimary;
            _awayTrim = UiPalette.EnsureTrimContrast(awayPrimary, awaySecondary, 2.2f);
        }

        _homeShape = PickFormation(homeStyle);
        _awayShape = PickFormation(awayStyle);
        QueueRedraw();
    }

    public override void _Draw()
    {
        Vector2 size = Size;
        if (size.X < 60f || size.Y < 40f)
        {
            return;
        }

        // Subtle dark obsidian-emerald glass pitch bed.
        var fullRect = new Rect2(Vector2.Zero, size);
        DrawRect(fullRect, new Color(0.045f, 0.082f, 0.088f, 0.62f));

        // 10 subtle alternating turf mowing stripes.
        const int stripeCount = 10;
        float stripeW = size.X / stripeCount;
        var stripeTint = new Color(0.18f, 0.65f, 0.42f, 0.032f);
        for (int i = 0; i < stripeCount; i += 2)
        {
            DrawRect(new Rect2(i * stripeW, 0f, stripeW, size.Y), stripeTint);
        }

        // Crisp 1px architectural pitch markings.
        float pad = 10f;
        var pitch = new Rect2(pad, pad, size.X - pad * 2f, size.Y - pad * 2f);
        var line = new Color(1f, 1f, 1f, 0.16f);
        var outerRim = new Color(1f, 1f, 1f, 0.11f);

        DrawRect(fullRect, outerRim, filled: false, width: 1f);
        DrawRect(pitch, line, filled: false, width: 1f);

        float midX = pitch.Position.X + pitch.Size.X * 0.5f;
        float midY = pitch.Position.Y + pitch.Size.Y * 0.5f;
        DrawLine(new Vector2(midX, pitch.Position.Y), new Vector2(midX, pitch.End.Y), line, 1f);

        float circleR = pitch.Size.Y * 0.21f;
        DrawArc(new Vector2(midX, midY), circleR, 0f, MathF.PI * 2f, 48, line, 1f, antialiased: true);
        DrawCircle(new Vector2(midX, midY), 2.2f, line);

        // Penalty & 6-yard boxes (both ends).
        float penW = pitch.Size.X * 0.15f;
        float penH = pitch.Size.Y * 0.56f;
        float sixW = pitch.Size.X * 0.055f;
        float sixH = pitch.Size.Y * 0.28f;

        DrawRect(new Rect2(pitch.Position.X, midY - penH * 0.5f, penW, penH), line, filled: false, width: 1f);
        DrawRect(new Rect2(pitch.Position.X, midY - sixH * 0.5f, sixW, sixH), line, filled: false, width: 1f);
        DrawRect(new Rect2(pitch.End.X - penW, midY - penH * 0.5f, penW, penH), line, filled: false, width: 1f);
        DrawRect(new Rect2(pitch.End.X - sixW, midY - sixH * 0.5f, sixW, sixH), line, filled: false, width: 1f);

        // Penalty arcs.
        float spotOffset = pitch.Size.X * 0.105f;
        DrawArc(new Vector2(pitch.Position.X + spotOffset, midY), circleR * 0.72f, -0.78f, 0.78f, 20, line, 1f, antialiased: true);
        DrawArc(new Vector2(pitch.End.X - spotOffset, midY), circleR * 0.72f, MathF.PI - 0.78f, MathF.PI + 0.78f, 20, line, 1f, antialiased: true);

        // Soft team territory glows on left/right halves.
        DrawRect(new Rect2(pitch.Position.X, pitch.Position.Y, pitch.Size.X * 0.5f, pitch.Size.Y),
            UiPalette.WithAlpha(_homeFill, 0.045f));
        DrawRect(new Rect2(midX, pitch.Position.Y, pitch.Size.X * 0.5f, pitch.Size.Y),
            UiPalette.WithAlpha(_awayFill, 0.045f));

        // 11 Home dots (left -> right) and 11 Away dots (mirrored right -> left).
        float dotR = Math.Clamp(pitch.Size.Y * 0.036f, 4.2f, 6.2f);
        for (int i = 0; i < _homeShape.Length; i++)
        {
            Vector2 p = _homeShape[i];
            var pos = new Vector2(
                pitch.Position.X + p.X * pitch.Size.X,
                pitch.Position.Y + p.Y * pitch.Size.Y);
            DrawPlayerMarker(pos, dotR, _homeFill, _homeTrim, isGoalkeeper: i == 0);
        }

        for (int i = 0; i < _awayShape.Length; i++)
        {
            Vector2 p = _awayShape[i];
            var pos = new Vector2(
                pitch.End.X - p.X * pitch.Size.X,
                pitch.Position.Y + (1f - p.Y) * pitch.Size.Y);
            DrawPlayerMarker(pos, dotR, _awayFill, _awayTrim, isGoalkeeper: i == 0);
        }

        // Centre kickoff ball dot.
        DrawCircle(new Vector2(midX, midY), 3.0f, Colors.White);
    }

    private void DrawPlayerMarker(Vector2 pos, float radius, Color fill, Color trim, bool isGoalkeeper)
    {
        // Subtle drop shadow for depth over the glass pitch.
        DrawCircle(pos + new Vector2(0f, 1.5f), radius + 1.2f, new Color(0f, 0f, 0f, 0.45f));

        Color body = isGoalkeeper ? UiPalette.AccentGold : fill;
        Color ring = isGoalkeeper ? UiPalette.BgCanvas : trim;
        DrawCircle(pos, radius, body);
        DrawArc(pos, radius, 0f, MathF.PI * 2f, 20, ring, 1.4f, antialiased: true);
    }

    private static Vector2[] PickFormation(string? style)
    {
        if (string.IsNullOrWhiteSpace(style))
        {
            return Formation433;
        }

        string lower = style.ToLowerInvariant();
        if (lower.Contains("gegen", StringComparison.Ordinal) || lower.Contains("press", StringComparison.Ordinal))
        {
            return Formation4231;
        }

        if (lower.Contains("counter", StringComparison.Ordinal) || lower.Contains("direct", StringComparison.Ordinal) ||
            lower.Contains("low-block", StringComparison.Ordinal) || lower.Contains("compact", StringComparison.Ordinal))
        {
            return Formation442;
        }

        if (lower.Contains("wing", StringComparison.Ordinal) || lower.Contains("wide", StringComparison.Ordinal))
        {
            return Formation352;
        }

        return Formation433;
    }
}
