using System;
using System.Collections.Generic;
using FootballSim.World.Data;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>Shield silhouettes supported by <see cref="ClubCrestGenerator"/>.</summary>
public enum CrestShieldShape
{
    ClassicHeater = 0,
    ModernRounded = 1,
    PointedGothic = 2,
    SwissBadge = 3,
    CircularRoundel = 4,
    HexagonalCrest = 5,
    BannerTop = 6,
    SplitDiamond = 7
}

/// <summary>Heraldic field patterns supported by <see cref="ClubCrestGenerator"/>.</summary>
public enum CrestPattern
{
    VerticalStripes3 = 0,
    VerticalStripes5 = 1,
    HorizontalHoops = 2,
    VerticalHalves = 3,
    HorizontalHalves = 4,
    DiagonalSashLR = 5,
    DiagonalSashRL = 6,
    Quarters = 7,
    Chevron = 8,
    InvertedChevron = 9,
    CenterPale = 10,
    NordicCross = 11
}

/// <summary>Minimal geometric centerpiece emblem drawn above or instead of the monogram.</summary>
public enum CrestEmblem
{
    None = 0,
    Star = 1,
    Crown = 2,
    DiamondPip = 3,
    TripleBar = 4
}

/// <summary>Deterministic visual recipe derived for a single club.</summary>
public readonly record struct CrestRecipe(
    int ClubId,
    string ShortCode,
    CrestShieldShape Shape,
    CrestPattern Pattern,
    CrestEmblem Emblem,
    Color Primary,
    Color Secondary,
    Color Trim,
    Color MonogramBg,
    Color MonogramFg);

/// <summary>
/// Deterministic, supersampled procedural club crest generator capable of rendering thousands of visually
/// distinct, contrast-safe club badges with zero manual art per club. Rasterizes once per
/// <c>(ClubId, SizeBucket, Colors)</c> into a bounded LRU <see cref="ImageTexture"/> cache.
/// </summary>
public static class ClubCrestGenerator
{
    /// <summary>Maximum number of rasterized crest textures retained simultaneously in the LRU cache.</summary>
    public const int MaxCacheEntries = 256;

    /// <summary>Supported discrete rasterization size buckets (pixels).</summary>
    public static readonly int[] SizeBuckets = { 24, 40, 72, 128, 256 };

    private readonly record struct CrestCacheKey(int ClubId, int SizeBucket, uint StyleHash);

    private sealed class CacheEntry
    {
        public CrestCacheKey Key;
        public ImageTexture Texture = null!;
    }

    private static readonly Dictionary<CrestCacheKey, LinkedListNode<CacheEntry>> CacheMap = new(MaxCacheEntries);
    private static readonly LinkedList<CacheEntry> LruList = new();
    private static readonly object CacheLock = new();

    /// <summary>Current number of cached crest textures (always &lt;= <see cref="MaxCacheEntries"/>).</summary>
    public static int CacheCount
    {
        get
        {
            lock (CacheLock) return CacheMap.Count;
        }
    }

    /// <summary>Clears all cached crest textures.</summary>
    public static void ClearCache()
    {
        lock (CacheLock)
        {
            CacheMap.Clear();
            LruList.Clear();
        }
    }

    /// <summary>Snaps an arbitrary requested display size in pixels to the nearest discrete cache bucket.</summary>
    public static int SelectSizeBucket(int requestedSize)
    {
        if (requestedSize <= 28) return 24;
        if (requestedSize <= 52) return 40;
        if (requestedSize <= 96) return 72;
        if (requestedSize <= 160) return 128;
        return 256;
    }

    /// <summary>
    /// Derives a pure, deterministic <see cref="CrestRecipe"/> from club identity and kit colours without
    /// touching any match-engine RNG stream.
    /// </summary>
    public static CrestRecipe DeriveRecipe(int clubId, string name, string shortCode, Color primary, Color secondary)
    {
        ulong hash = HashClubIdentity(clubId, name);
        ulong h1 = SplitMix64(hash);
        ulong h2 = SplitMix64(h1);
        ulong h3 = SplitMix64(h2);

        var shape = (CrestShieldShape)(h1 % 8UL);
        var pattern = (CrestPattern)(h2 % 12UL);
        var emblem = (CrestEmblem)(h3 % 5UL);

        // Ensure primary and secondary have enough separation for the pattern to read clearly.
        Color safeSecondary = UiPalette.ContrastRatio(primary, secondary) >= 1.55f
            ? secondary
            : UiPalette.EnsureTrimContrast(primary, secondary, 2.2f);

        Color trim = UiPalette.EnsureTrimContrast(primary, safeSecondary, 2.6f);

        // Backing plate for monogram uses a deep slate/primary mix so text always passes WCAG AA (>= 4.5).
        Color monoBg = primary.Darkened(0.55f);
        monoBg.A = 1f;
        if (UiPalette.RelativeLuminance(monoBg) > 0.25f)
        {
            monoBg = UiPalette.BgCanvas;
        }
        Color monoFg = UiPalette.EnsureReadableText(monoBg, UiPalette.TextPrimary, 4.5f);

        string code = NormalizeShortCode(shortCode, name);
        return new CrestRecipe(clubId, code, shape, pattern, emblem, primary, safeSecondary, trim, monoBg, monoFg);
    }

    /// <summary>Returns a cached procedural crest texture for a world club.</summary>
    public static ImageTexture GetCrest(
        int clubId,
        string name,
        string shortCode,
        Color primary,
        Color secondary,
        int requestedSize = 40)
    {
        int bucket = SelectSizeBucket(requestedSize);
        string code = NormalizeShortCode(shortCode, name);
        uint styleHash = ComputeStyleHash(name, code, primary, secondary);
        var key = new CrestCacheKey(clubId, bucket, styleHash);

        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(key, out LinkedListNode<CacheEntry>? node))
            {
                LruList.Remove(node);
                LruList.AddFirst(node);
                return node.Value.Texture;
            }
        }

        CrestRecipe recipe = DeriveRecipe(clubId, name, code, primary, secondary);
        ImageTexture texture = RasterizeCrest(recipe, bucket);

        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(key, out LinkedListNode<CacheEntry>? existing))
            {
                LruList.Remove(existing);
                LruList.AddFirst(existing);
                return existing.Value.Texture;
            }

            var entry = new CacheEntry { Key = key, Texture = texture };
            var newNode = new LinkedListNode<CacheEntry>(entry);
            LruList.AddFirst(newNode);
            CacheMap[key] = newNode;

            while (CacheMap.Count > MaxCacheEntries && LruList.Last is not null)
            {
                LinkedListNode<CacheEntry> oldest = LruList.Last;
                LruList.RemoveLast();
                CacheMap.Remove(oldest.Value.Key);
            }
        }

        return texture;
    }

    /// <summary>Overload accepting Godot-free <see cref="RgbColor"/> values.</summary>
    public static ImageTexture GetCrest(
        int clubId,
        string name,
        string shortCode,
        RgbColor primary,
        RgbColor secondary,
        int requestedSize = 40) =>
        GetCrest(clubId, name, shortCode, UiPalette.FromRgb(primary), UiPalette.FromRgb(secondary), requestedSize);

    /// <summary>
    /// Returns the generic fallback crest for <see cref="QuickMatchWorld.GenericClubId"/>:
    /// slate/blue "HOM" shield or slate/crimson "AWY" shield.
    /// </summary>
    public static ImageTexture GetGenericCrest(bool isAway, int requestedSize = 40)
    {
        if (isAway)
        {
            return GetCrest(
                clubId: -2,
                name: "AWAY_GENERIC",
                shortCode: "AWY",
                primary: UiPalette.GenericAwayPrimary,
                secondary: UiPalette.GenericAwaySecondary,
                requestedSize: requestedSize);
        }

        return GetCrest(
            clubId: -1,
            name: "HOME_GENERIC",
            shortCode: "HOM",
            primary: UiPalette.GenericHomePrimary,
            secondary: UiPalette.GenericHomeSecondary,
            requestedSize: requestedSize);
    }

    // --- Supersampled Rasterizer ---

    private static ImageTexture RasterizeCrest(CrestRecipe recipe, int size)
    {
        int ss = size * 2; // 2x supersampling
        byte[] hiRes = new byte[ss * ss * 4];

        float borderOuter = 0.042f;
        float borderTrim = 0.102f;
        float aaWidth = 2.2f / ss;

        for (int py = 0; py < ss; py++)
        {
            float ny = (py + 0.5f) / ss * 2f - 1f; // [-1, 1]
            for (int px = 0; px < ss; px++)
            {
                float nx = (px + 0.5f) / ss * 2f - 1f; // [-1, 1]
                float dist = EvaluateShieldSdf(recipe.Shape, nx, ny);

                if (dist > aaWidth)
                {
                    continue; // transparent outside
                }

                float coverage = SmoothStep(aaWidth, -aaWidth, dist);

                // Smoothly anti-aliased heraldic field pattern
                float patternMix = EvaluatePatternCoverage(recipe.Pattern, nx, ny, aaWidth);
                Color fieldColor = recipe.Primary.Lerp(recipe.Secondary, patternMix);

                // Subtle inner shadow just inside the trim border
                if (dist < -borderTrim && dist > -borderTrim - 0.055f)
                {
                    float shadowT = SmoothStep(-borderTrim - 0.055f, -borderTrim, dist);
                    fieldColor = fieldColor.Darkened(0.16f * shadowT);
                }

                // Smoothly anti-aliased top emblem pip (drawn in upper chest area)
                if (recipe.Emblem != CrestEmblem.None && dist < -borderTrim - 0.02f)
                {
                    float emblemMix = EvaluateEmblemCoverage(recipe.Emblem, nx, ny + 0.44f, aaWidth);
                    if (emblemMix > 0f)
                    {
                        fieldColor = fieldColor.Lerp(recipe.Trim, emblemMix);
                    }
                }

                // Smoothly blend field -> metallic trim -> crisp dark outer rim
                float trimMix = SmoothStep(-borderTrim - aaWidth, -borderTrim + aaWidth, dist);
                Color pixel = fieldColor.Lerp(recipe.Trim, trimMix);

                float rimMix = SmoothStep(-borderOuter - aaWidth, -borderOuter + aaWidth, dist);
                pixel = pixel.Lerp(UiPalette.BgCanvas, rimMix);

                // Subtle top-down broadcast sheen + diagonal highlight
                float sheen = Math.Clamp((0.35f - ny) * 0.16f + (0.25f - nx) * 0.05f, -0.08f, 0.15f);
                if (sheen > 0f)
                {
                    pixel = pixel.Lightened(sheen);
                }
                else if (sheen < 0f)
                {
                    pixel = pixel.Darkened(-sheen);
                }

                int idx = (py * ss + px) * 4;
                hiRes[idx] = ToByte(pixel.R);
                hiRes[idx + 1] = ToByte(pixel.G);
                hiRes[idx + 2] = ToByte(pixel.B);
                hiRes[idx + 3] = ToByte(coverage);
            }
        }

        // Draw centerpiece monogram band on buckets >= 40px; bitmap glyphs are only baked for < 64px
        // because large crests (>= 64px) render crisp Barlow Condensed vector text in ClubCrestControl.
        if (size >= 40 && recipe.ShortCode.Length > 0)
        {
            OverlayMonogram(hiRes, ss, recipe, bakeBitmapGlyphs: size < 64);
        }

        // 2x2 box-filter downsample into target bucket
        byte[] output = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            int sy = y * 2;
            for (int x = 0; x < size; x++)
            {
                int sx = x * 2;
                int i00 = (sy * ss + sx) * 4;
                int i10 = (sy * ss + sx + 1) * 4;
                int i01 = ((sy + 1) * ss + sx) * 4;
                int i11 = ((sy + 1) * ss + sx + 1) * 4;

                int aSum = hiRes[i00 + 3] + hiRes[i10 + 3] + hiRes[i01 + 3] + hiRes[i11 + 3];
                int outIdx = (y * size + x) * 4;
                if (aSum == 0)
                {
                    continue;
                }

                // Alpha-weighted average prevents dark fringes on transparent edges
                int rSum = hiRes[i00] * hiRes[i00 + 3] + hiRes[i10] * hiRes[i10 + 3] +
                           hiRes[i01] * hiRes[i01 + 3] + hiRes[i11] * hiRes[i11 + 3];
                int gSum = hiRes[i00 + 1] * hiRes[i00 + 3] + hiRes[i10 + 1] * hiRes[i10 + 3] +
                           hiRes[i01 + 1] * hiRes[i01 + 3] + hiRes[i11 + 1] * hiRes[i11 + 3];
                int bSum = hiRes[i00 + 2] * hiRes[i00 + 3] + hiRes[i10 + 2] * hiRes[i10 + 3] +
                           hiRes[i01 + 2] * hiRes[i01 + 3] + hiRes[i11 + 2] * hiRes[i11 + 3];

                output[outIdx] = (byte)(rSum / aSum);
                output[outIdx + 1] = (byte)(gSum / aSum);
                output[outIdx + 2] = (byte)(bSum / aSum);
                output[outIdx + 3] = (byte)(aSum >> 2);
            }
        }

        Image image = Image.CreateFromData(size, size, useMipmaps: false, Image.Format.Rgba8, output);
        image.GenerateMipmaps();
        return ImageTexture.CreateFromImage(image);
    }

    /// <summary>
    /// Signed distance field for each of the 8 shield silhouettes (negative inside, 0 on boundary, positive outside).
    /// Coordinates are normalized to [-1, 1] with y = -1 at top and y = +1 at bottom.
    /// </summary>
    private static float EvaluateShieldSdf(CrestShieldShape shape, float x, float y)
    {
        float ax = MathF.Abs(x);
        switch (shape)
        {
            case CrestShieldShape.CircularRoundel:
                return MathF.Sqrt(x * x + y * y) - 0.86f;

            case CrestShieldShape.HexagonalCrest:
            {
                // Vertical-sided regular-ish hexagon
                float dSide = ax - 0.78f;
                float dSlope = ax * 0.50f + MathF.Abs(y) * 0.866f - 0.80f;
                return MathF.Max(dSide, dSlope);
            }

            case CrestShieldShape.SplitDiamond:
            {
                float d = ax / 0.78f + MathF.Abs(y) / 0.90f - 1f;
                return d * 0.56f;
            }

            case CrestShieldShape.ModernRounded:
            {
                float top = -0.84f - y;
                if (y <= 0.10f)
                {
                    return MathF.Max(top, ax - 0.78f);
                }
                float dy = (y - 0.10f) / 0.76f;
                float dx = ax / 0.78f;
                return (MathF.Sqrt(dx * dx + dy * dy) - 1f) * 0.76f;
            }

            case CrestShieldShape.PointedGothic:
            {
                float topArch = -0.80f + ax * ax * 0.14f - y;
                float side = CurvedSideDistance(ax, y, yStart: -0.10f, span: 1.00f, baseWidth: 0.78f, power: 1.45f);
                float bottom = y - 0.90f;
                return MathF.Max(MathF.Max(topArch, side), bottom);
            }

            case CrestShieldShape.SwissBadge:
            {
                float top = -0.84f - y;
                float side;
                if (y < 0.05f)
                {
                    float upperWidth = 0.82f - MathF.Max(0f, -0.50f - y) * 0.16f;
                    float slope = y < -0.50f ? 0.16f : 0f;
                    side = (ax - upperWidth) / MathF.Sqrt(1f + slope * slope);
                }
                else
                {
                    side = CurvedSideDistance(ax, y, yStart: 0.05f, span: 0.85f, baseWidth: 0.82f, power: 1.55f);
                }
                float bottom = y - 0.90f;
                return MathF.Max(MathF.Max(top, side), bottom);
            }

            case CrestShieldShape.BannerTop:
            {
                float notch = ax < 0.35f ? -0.88f : -0.78f;
                float top = notch - y;
                float side = CurvedSideDistance(ax, y, yStart: 0.08f, span: 0.82f, baseWidth: 0.80f, power: 1.60f);
                float bottom = y - 0.90f;
                return MathF.Max(MathF.Max(top, side), bottom);
            }

            case CrestShieldShape.ClassicHeater:
            default:
            {
                float top = -0.84f - y;
                float side = CurvedSideDistance(ax, y, yStart: 0.0f, span: 0.90f, baseWidth: 0.80f, power: 1.75f);
                float bottom = y - 0.90f;
                return MathF.Max(MathF.Max(top, side), bottom);
            }
        }
    }

    /// <summary>
    /// Computes an approximate perpendicular SDF to the curved lower shield edge <c>x = W * (1 - u^p)</c>
    /// by normalizing the horizontal distance with <c>1 / sqrt(1 + (dx/dy)^2)</c> so outer rims and
    /// metallic trim stay uniform in width all the way down to the bottom point.
    /// </summary>
    private static float CurvedSideDistance(float ax, float y, float yStart, float span, float baseWidth, float power)
    {
        if (y <= yStart)
        {
            return ax - baseWidth;
        }

        float u = Math.Clamp((y - yStart) / span, 0f, 1f);
        float widthAtY = baseWidth * Math.Clamp(1f - MathF.Pow(u, power), 0f, 1f);
        float slope = u > 1e-4f
            ? (baseWidth * power / span) * MathF.Pow(u, power - 1f)
            : 0f;
        return (ax - widthAtY) / MathF.Sqrt(1f + slope * slope);
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float denom = edge1 - edge0;
        if (MathF.Abs(denom) < 1e-6f) return x >= edge1 ? 1f : 0f;
        float t = Math.Clamp((x - edge0) / denom, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float StripeCoverage(float coord, float frequency, float aa)
    {
        // Repeating alternating stripes with smooth anti-aliased transitions along every band edge.
        float p = (coord + 1.0f) * frequency;
        float frac = p - MathF.Floor(p);
        float edge = Math.Clamp(aa * frequency * 1.15f, 0.01f, 0.25f);
        int band = (int)MathF.Floor(p);
        bool odd = (band & 1) == 1;
        float nearLow = SmoothStep(0f, edge, frac);
        float nearHigh = SmoothStep(1f, 1f - edge, frac);
        float inner = MathF.Min(nearLow, nearHigh);
        return odd ? 0.5f + 0.5f * inner : 0.5f - 0.5f * inner;
    }

    private static float EvaluatePatternCoverage(CrestPattern pattern, float x, float y, float aa)
    {
        float ax = MathF.Abs(x);
        switch (pattern)
        {
            case CrestPattern.VerticalStripes3:
                return SmoothStep(0.27f + aa, 0.27f - aa, ax);

            case CrestPattern.VerticalStripes5:
                return StripeCoverage(x, 3.1f, aa);

            case CrestPattern.HorizontalHoops:
                return StripeCoverage(y, 3.0f, aa);

            case CrestPattern.VerticalHalves:
                return SmoothStep(-aa, aa, x);

            case CrestPattern.HorizontalHalves:
                return SmoothStep(-aa, aa, y);

            case CrestPattern.DiagonalSashLR:
            {
                // Perpendicular distance to line x - 0.85*y = 0
                float perp = MathF.Abs(x - y * 0.85f) / 1.3124f;
                return SmoothStep(0.20f + aa, 0.20f - aa, perp);
            }

            case CrestPattern.DiagonalSashRL:
            {
                float perp = MathF.Abs(x + y * 0.85f) / 1.3124f;
                return SmoothStep(0.20f + aa, 0.20f - aa, perp);
            }

            case CrestPattern.Quarters:
            {
                float sx = SmoothStep(-aa, aa, x);
                float sy = SmoothStep(-aa, aa, y);
                return sx * (1f - sy) + (1f - sx) * sy;
            }

            case CrestPattern.Chevron:
            {
                float perp = MathF.Abs(y - (0.28f - ax * 0.72f)) / 1.2322f;
                return SmoothStep(0.16f + aa, 0.16f - aa, perp);
            }

            case CrestPattern.InvertedChevron:
            {
                float perp = MathF.Abs(y - (-0.18f + ax * 0.72f)) / 1.2322f;
                return SmoothStep(0.16f + aa, 0.16f - aa, perp);
            }

            case CrestPattern.CenterPale:
            {
                float center = SmoothStep(0.24f + aa, 0.24f - aa, ax);
                float outer = SmoothStep(0.62f - aa, 0.62f + aa, ax);
                return MathF.Max(center, outer);
            }

            case CrestPattern.NordicCross:
            {
                float vBar = SmoothStep(0.17f + aa, 0.17f - aa, ax);
                float hBar = SmoothStep(0.17f + aa, 0.17f - aa, MathF.Abs(y + 0.08f));
                return MathF.Max(vBar, hBar);
            }

            default:
                return 0f;
        }
    }

    private static float EvaluateEmblemCoverage(CrestEmblem emblem, float x, float y, float aa)
    {
        float ax = MathF.Abs(x);
        float ay = MathF.Abs(y);
        switch (emblem)
        {
            case CrestEmblem.Star:
            {
                float dDiamond = (ax + ay - 0.125f) * 0.7071f;
                float dVert = MathF.Max(ax - 0.032f, ay - 0.150f);
                float dHoriz = MathF.Max(ay - 0.032f, ax - 0.150f);
                float d = MathF.Min(dDiamond, MathF.Min(dVert, dHoriz));
                return SmoothStep(aa, -aa, d);
            }

            case CrestEmblem.Crown:
            {
                float dBase = MathF.Max(ax - 0.145f, MathF.Abs(y - 0.042f) - 0.036f);
                float dCenterPeak = MathF.Max(ax - 0.034f, MathF.Max(-0.075f - y, y - 0.04f));
                float dSidePeak = MathF.Max(MathF.Abs(ax - 0.115f) - 0.030f, MathF.Max(-0.065f - y, y - 0.04f));
                float d = MathF.Min(dBase, MathF.Min(dCenterPeak, dSidePeak));
                return SmoothStep(aa, -aa, d);
            }

            case CrestEmblem.DiamondPip:
            {
                float d = (ax * 1.15f + ay - 0.125f) * 0.66f;
                return SmoothStep(aa, -aa, d);
            }

            case CrestEmblem.TripleBar:
            {
                float dMid = MathF.Max(ax - 0.032f, ay - 0.088f);
                float dSide = MathF.Max(MathF.Abs(ax - 0.105f) - 0.025f, ay - 0.072f);
                float d = MathF.Min(dMid, dSide);
                return SmoothStep(aa, -aa, d);
            }

            default:
                return 0f;
        }
    }

    private static void OverlayMonogram(byte[] hiRes, int ss, CrestRecipe recipe, bool bakeBitmapGlyphs)
    {
        // Horizontal banner pill across the crest center-lower chest
        int bandTop = (int)(ss * 0.43f);
        int bandBot = (int)(ss * 0.67f);
        int bandLeft = (int)(ss * 0.19f);
        int bandRight = (int)(ss * 0.81f);

        byte bgR = ToByte(recipe.MonogramBg.R);
        byte bgG = ToByte(recipe.MonogramBg.G);
        byte bgB = ToByte(recipe.MonogramBg.B);
        byte trimR = ToByte(recipe.Trim.R);
        byte trimG = ToByte(recipe.Trim.G);
        byte trimB = ToByte(recipe.Trim.B);

        int borderPx = Math.Max(2, ss / 48);

        for (int py = bandTop; py < bandBot; py++)
        {
            float ny = (py + 0.5f) / ss * 2f - 1f;
            bool isBorderRow = py < bandTop + borderPx || py >= bandBot - borderPx;
            for (int px = bandLeft; px < bandRight; px++)
            {
                float nx = (px + 0.5f) / ss * 2f - 1f;
                // Clip cleanly inside the shield's inner trim
                if (EvaluateShieldSdf(recipe.Shape, nx, ny) > -0.105f)
                {
                    continue;
                }

                int idx = (py * ss + px) * 4;
                if (hiRes[idx + 3] == 0) continue;

                if (isBorderRow)
                {
                    hiRes[idx] = trimR;
                    hiRes[idx + 1] = trimG;
                    hiRes[idx + 2] = trimB;
                }
                else
                {
                    hiRes[idx] = bgR;
                    hiRes[idx + 1] = bgG;
                    hiRes[idx + 2] = bgB;
                }
            }
        }

        if (!bakeBitmapGlyphs)
        {
            return;
        }

        // Rasterize crisp 5x7 geometric glyphs for the 2-3 character short code, clamped to the
        // narrowest inner shield width at the bottom of the banner so SplitDiamond never clips.
        string code = recipe.ShortCode;
        int glyphCount = Math.Min(code.Length, 3);
        int innerH = bandBot - bandTop - borderPx * 2;
        float nyBot = (bandBot - borderPx + 0.5f) / ss * 2f - 1f;
        int maxInnerWidthPx = MeasureInnerWidthPx(recipe.Shape, ss, nyBot) - borderPx * 2;

        int scale = Math.Max(1, (innerH - 4) / 7);
        while (scale > 1)
        {
            int testGap = Math.Max(2, scale);
            int testTotalW = glyphCount * (5 * scale) + (glyphCount - 1) * testGap;
            if (testTotalW <= maxInnerWidthPx) break;
            scale--;
        }

        int charW = 5 * scale;
        int charH = 7 * scale;
        int gap = Math.Max(1, Math.Min(scale, Math.Max(1, (maxInnerWidthPx - glyphCount * charW) / Math.Max(1, glyphCount - 1))));
        int totalW = glyphCount * charW + (glyphCount - 1) * gap;

        int startX = (ss - totalW) / 2;
        int startY = bandTop + borderPx + (innerH - charH) / 2;

        byte fgR = ToByte(recipe.MonogramFg.R);
        byte fgG = ToByte(recipe.MonogramFg.G);
        byte fgB = ToByte(recipe.MonogramFg.B);

        for (int c = 0; c < glyphCount; c++)
        {
            ReadOnlySpan<byte> rows = GetGlyph5x7(code[c]);
            int gx0 = startX + c * (charW + gap);
            for (int r = 0; r < 7; r++)
            {
                byte bits = rows[r];
                for (int col = 0; col < 5; col++)
                {
                    if ((bits & (1 << (4 - col))) == 0) continue;

                    int px0 = gx0 + col * scale;
                    int py0 = startY + r * scale;
                    for (int dy = 0; dy < scale; dy++)
                    {
                        int py = py0 + dy;
                        if (py < 0 || py >= ss) continue;
                        for (int dx = 0; dx < scale; dx++)
                        {
                            int px = px0 + dx;
                            if (px < 0 || px >= ss) continue;
                            int idx = (py * ss + px) * 4;
                            if (hiRes[idx + 3] == 0) continue;
                            hiRes[idx] = fgR;
                            hiRes[idx + 1] = fgG;
                            hiRes[idx + 2] = fgB;
                        }
                    }
                }
            }
        }
    }

    // --- Hashing & Helpers ---

    private static int MeasureInnerWidthPx(CrestShieldShape shape, int ss, float ny)
    {
        int half = ss / 2;
        int innerHalf = 0;
        for (int dx = 0; dx < half; dx++)
        {
            float nx = (half + dx + 0.5f) / ss * 2f - 1f;
            if (EvaluateShieldSdf(shape, nx, ny) <= -0.115f)
            {
                innerHalf = dx + 1;
            }
            else
            {
                break;
            }
        }
        return innerHalf * 2;
    }

    private static ulong HashClubIdentity(int clubId, string name)
    {
        ulong hash = 14695981039346656037UL;
        hash ^= (ulong)(uint)clubId;
        hash *= 1099511628211UL;

        if (!string.IsNullOrEmpty(name))
        {
            for (int i = 0; i < name.Length; i++)
            {
                hash ^= char.ToUpperInvariant(name[i]);
                hash *= 1099511628211UL;
            }
        }

        return hash;
    }

    private static ulong SplitMix64(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    private static uint ComputeStyleHash(string name, string code, Color primary, Color secondary)
    {
        unchecked
        {
            uint h = 2166136261u;
            h = (h ^ (uint)ToByte(primary.R)) * 16777619u;
            h = (h ^ (uint)ToByte(primary.G)) * 16777619u;
            h = (h ^ (uint)ToByte(primary.B)) * 16777619u;
            h = (h ^ (uint)ToByte(secondary.R)) * 16777619u;
            h = (h ^ (uint)ToByte(secondary.G)) * 16777619u;
            h = (h ^ (uint)ToByte(secondary.B)) * 16777619u;
            for (int i = 0; i < code.Length; i++)
            {
                h = (h ^ code[i]) * 16777619u;
            }
            if (!string.IsNullOrEmpty(name))
            {
                for (int i = 0; i < name.Length; i++)
                {
                    h = (h ^ char.ToUpperInvariant(name[i])) * 16777619u;
                }
            }
            return h;
        }
    }

    private static string NormalizeShortCode(string shortCode, string fallbackName)
    {
        string source = !string.IsNullOrWhiteSpace(shortCode) ? shortCode : fallbackName;
        if (string.IsNullOrWhiteSpace(source)) return "FC";

        Span<char> buffer = stackalloc char[3];
        int count = 0;
        for (int i = 0; i < source.Length && count < 3; i++)
        {
            char ch = char.ToUpperInvariant(source[i]);
            if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
            {
                buffer[count++] = ch;
            }
        }

        return count > 0 ? new string(buffer[..count]) : "FC";
    }

    private static byte ToByte(float value) => (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);

    /// <summary>Compact 5x7 uppercase alphanumeric bitmap font for crisp monogram rasterization.</summary>
    private static ReadOnlySpan<byte> GetGlyph5x7(char c) => c switch
    {
        'A' => new byte[] { 0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
        'B' => new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E },
        'C' => new byte[] { 0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E },
        'D' => new byte[] { 0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C },
        'E' => new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F },
        'F' => new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10 },
        'G' => new byte[] { 0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0E },
        'H' => new byte[] { 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
        'I' => new byte[] { 0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E },
        'J' => new byte[] { 0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C },
        'K' => new byte[] { 0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11 },
        'L' => new byte[] { 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F },
        'M' => new byte[] { 0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11 },
        'N' => new byte[] { 0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11 },
        'O' => new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
        'P' => new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10 },
        'Q' => new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D },
        'R' => new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11 },
        'S' => new byte[] { 0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E },
        'T' => new byte[] { 0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 },
        'U' => new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
        'V' => new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04 },
        'W' => new byte[] { 0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11 },
        'X' => new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11 },
        'Y' => new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04 },
        'Z' => new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F },
        '0' => new byte[] { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E },
        '1' => new byte[] { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E },
        '2' => new byte[] { 0x0E, 0x11, 0x01, 0x06, 0x08, 0x10, 0x1F },
        '3' => new byte[] { 0x1E, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1E },
        '4' => new byte[] { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 },
        '5' => new byte[] { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E },
        '6' => new byte[] { 0x0E, 0x10, 0x1E, 0x11, 0x11, 0x11, 0x0E },
        '7' => new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 },
        '8' => new byte[] { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E },
        '9' => new byte[] { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C },
        _ => new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }
    };
}
