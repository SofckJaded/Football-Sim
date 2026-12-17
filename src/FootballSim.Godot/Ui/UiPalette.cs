using System;
using FootballSim.World.Data;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Single source of truth for the "Modern Broadcast Slate" design system: colour tokens, spacing scale,
/// corner radii, and WCAG-style luminance/contrast helpers used across all menus, career screens, and HUDs.
/// </summary>
public static class UiPalette
{
    // --- Canvas & Surfaces (Liquid Glass Broadcast) ---

    /// <summary>Base viewport canvas behind the layered backdrop (#05080F).</summary>
    public static readonly Color BgCanvas = new(0.020f, 0.031f, 0.059f, 1f);

    /// <summary>Top colour of the vertical backdrop gradient (#05080F).</summary>
    public static readonly Color BackdropTop = new(0.020f, 0.031f, 0.059f, 1f);

    /// <summary>Bottom colour of the vertical backdrop gradient (#0B1320).</summary>
    public static readonly Color BackdropBottom = new(0.043f, 0.075f, 0.125f, 1f);

    /// <summary>Primary frosted glass surface (#0D1420 @ 82% alpha).</summary>
    public static readonly Color SurfaceBase = new(0.051f, 0.078f, 0.125f, 0.82f);

    /// <summary>High-legibility obsidian glass surface for modals and overlays (#0B111C @ 96% alpha).</summary>
    public static readonly Color SurfaceSolid = new(0.043f, 0.067f, 0.110f, 0.96f);

    /// <summary>Elevated glass layer for cards, headers, and input fields (#131C2B @ 88% alpha).</summary>
    public static readonly Color SurfaceElevated = new(0.075f, 0.110f, 0.169f, 0.88f);

    /// <summary>Hovered / active glass highlight (#1C283B @ 94% alpha).</summary>
    public static readonly Color SurfaceHover = new(0.110f, 0.157f, 0.231f, 0.94f);

    /// <summary>Pressed / sunken surface state (#090E17 @ 96% alpha).</summary>
    public static readonly Color SurfacePressed = new(0.035f, 0.055f, 0.090f, 0.96f);

    /// <summary>Crisp specular liquid-white active highlight surface (#F2F6FA @ 96% alpha).</summary>
    public static readonly Color SurfaceActiveLight = new(0.949f, 0.965f, 0.980f, 0.96f);

    /// <summary>Subtle dark scrim behind modal dialogs.</summary>
    public static readonly Color ModalScrim = new(0.016f, 0.024f, 0.039f, 0.76f);

    // --- Borders ---

    /// <summary>Hairline dividers and subtle glass borders (#FFFFFF @ 9%).</summary>
    public static readonly Color BorderSubtle = new(1f, 1f, 1f, 0.09f);

    /// <summary>Specular glass borders, badges, and active dividers (#FFFFFF @ 20%).</summary>
    public static readonly Color BorderStrong = new(1f, 1f, 1f, 0.20f);

    // --- Accents ---

    /// <summary>Primary CTAs, active tab indicator, live status (#2EE58B).</summary>
    public static readonly Color AccentPrimary = new(0.180f, 0.898f, 0.545f, 1f);

    /// <summary>Hover state for primary CTAs (#42EE99).</summary>
    public static readonly Color AccentPrimaryHover = new(0.259f, 0.933f, 0.600f, 1f);

    /// <summary>Pressed state for primary CTAs (#22B86E).</summary>
    public static readonly Color AccentPrimaryPressed = new(0.133f, 0.722f, 0.431f, 1f);

    /// <summary>Unmistakable 2px focus ring + subtle glow for gamepad navigation (#58F2A6).</summary>
    public static readonly Color AccentFocus = new(0.345f, 0.949f, 0.651f, 1f);

    /// <summary>Trophies, OVR highlights, key milestones, captain/awards (#F5C451).</summary>
    public static readonly Color AccentGold = new(0.961f, 0.769f, 0.318f, 1f);

    // --- Typography ---

    /// <summary>Headings, scores, primary labels (#F2F6FA).</summary>
    public static readonly Color TextPrimary = new(0.949f, 0.965f, 0.980f, 1f);

    /// <summary>Subtitles, metadata, secondary stat labels (#9FB0C3).</summary>
    public static readonly Color TextSecondary = new(0.624f, 0.690f, 0.765f, 1f);

    /// <summary>Disabled states, captions, grid separators (#63758A).</summary>
    public static readonly Color TextMuted = new(0.388f, 0.459f, 0.541f, 1f);

    /// <summary>High-contrast dark text placed over bright accent buttons (#08130E).</summary>
    public static readonly Color TextOnAccent = new(0.031f, 0.075f, 0.055f, 1f);

    // --- Semantic States ---

    /// <summary>Wins, stamina high, positive form, promotion zone (#39D98A).</summary>
    public static readonly Color SemanticGood = new(0.224f, 0.851f, 0.541f, 1f);

    /// <summary>Draws, mid stamina, caution/yellow card (#F5B742).</summary>
    public static readonly Color SemanticWarn = new(0.961f, 0.718f, 0.259f, 1f);

    /// <summary>Losses, low stamina, red card, relegation zone, destructive confirm (#F05252).</summary>
    public static readonly Color SemanticDanger = new(0.941f, 0.322f, 0.322f, 1f);

    /// <summary>Hover state for destructive action buttons (#F46B6B).</summary>
    public static readonly Color SemanticDangerHover = new(0.957f, 0.420f, 0.420f, 1f);

    // --- Generic Team Fallbacks ---

    /// <summary>Fallback primary colour for generic Home side (slate-blue).</summary>
    public static readonly Color GenericHomePrimary = new(0.173f, 0.400f, 0.769f, 1f);

    /// <summary>Fallback secondary colour for generic Home side.</summary>
    public static readonly Color GenericHomeSecondary = new(0.922f, 0.941f, 0.965f, 1f);

    /// <summary>Fallback primary colour for generic Away side (crimson).</summary>
    public static readonly Color GenericAwayPrimary = new(0.808f, 0.259f, 0.306f, 1f);

    /// <summary>Fallback secondary colour for generic Away side.</summary>
    public static readonly Color GenericAwaySecondary = new(0.922f, 0.941f, 0.965f, 1f);

    // --- Spacing Tokens (px) ---

    public const int SpaceXs = 4;
    public const int SpaceSm = 8;
    public const int SpaceMd = 16;
    public const int SpaceLg = 24;
    public const int SpaceXl = 32;

    // --- Corner Radii (px) — Sharp Architectural Broadcast Framing (2px max) ---

    public const int RadiusSm = 2;
    public const int RadiusMd = 2;
    public const int RadiusLg = 2;
    public const int RadiusPill = 2;

    // --- Colour & Contrast Helpers ---

    /// <summary>Converts a Godot-free <see cref="RgbColor"/> into a Godot <see cref="Color"/>.</summary>
    public static Color FromRgb(RgbColor rgb, float alpha = 1f) =>
        new(rgb.R / 255f, rgb.G / 255f, rgb.B / 255f, alpha);

    /// <summary>Returns a copy of <paramref name="color"/> with the specified alpha channel.</summary>
    public static Color WithAlpha(Color color, float alpha) =>
        new(color.R, color.G, color.B, Math.Clamp(alpha, 0f, 1f));

    /// <summary>Computes WCAG 2.1 relative luminance in [0, 1].</summary>
    public static float RelativeLuminance(Color color)
    {
        float r = LinearizeChannel(color.R);
        float g = LinearizeChannel(color.G);
        float b = LinearizeChannel(color.B);
        return 0.2126f * r + 0.7152f * g + 0.0722f * b;
    }

    /// <summary>Computes WCAG 2.1 contrast ratio in [1, 21] between two opaque colours.</summary>
    public static float ContrastRatio(Color a, Color b)
    {
        float l1 = RelativeLuminance(a);
        float l2 = RelativeLuminance(b);
        if (l1 < l2) (l1, l2) = (l2, l1);
        return (l1 + 0.05f) / (l2 + 0.05f);
    }

    /// <summary>
    /// Returns <paramref name="preferred"/> if it meets <paramref name="minContrast"/> against
    /// <paramref name="background"/>; otherwise chooses the highest-contrast candidate from light/dark slate
    /// (and gold as a metallic fallback when appropriate).
    /// </summary>
    public static Color EnsureReadableText(Color background, Color preferred, float minContrast = 4.5f)
    {
        if (ContrastRatio(background, preferred) >= minContrast)
        {
            return preferred;
        }

        Color light = TextPrimary;
        Color dark = BgCanvas;
        return ContrastRatio(background, light) >= ContrastRatio(background, dark) ? light : dark;
    }

    /// <summary>
    /// Ensures a trim/accent colour is visually distinct from <paramref name="background"/>, falling back to
    /// light, gold, or dark slate when club colour pairs have low contrast (e.g., yellow/white or navy/black).
    /// </summary>
    public static Color EnsureTrimContrast(Color background, Color preferred, float minContrast = 2.6f)
    {
        if (ContrastRatio(background, preferred) >= minContrast)
        {
            return preferred;
        }

        float lightContrast = ContrastRatio(background, TextPrimary);
        float goldContrast = ContrastRatio(background, AccentGold);
        float darkContrast = ContrastRatio(background, BgCanvas);

        if (lightContrast >= minContrast && lightContrast >= darkContrast)
        {
            return TextPrimary;
        }

        if (goldContrast >= minContrast && goldContrast >= darkContrast)
        {
            return AccentGold;
        }

        return lightContrast >= darkContrast ? TextPrimary : darkContrast >= goldContrast ? BgCanvas : AccentGold;
    }

    /// <summary>
    /// Returns <c>true</c> when two kit colours are perceptually too close to distinguish reliably on a
    /// tactical pitch or radar (for example two red/maroon sides).
    /// </summary>
    public static bool AreColorsTooClose(Color a, Color b)
    {
        float dr = a.R - b.R;
        float dg = a.G - b.G;
        float db = a.B - b.B;
        float rgbDist = MathF.Sqrt(dr * dr * 0.30f + dg * dg * 0.59f + db * db * 0.11f);
        float contrast = ContrastRatio(a, b);
        return rgbDist < 0.24f && contrast < 1.85f;
    }

    private static float LinearizeChannel(float channel)
    {
        float c = Math.Clamp(channel, 0f, 1f);
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }
}
