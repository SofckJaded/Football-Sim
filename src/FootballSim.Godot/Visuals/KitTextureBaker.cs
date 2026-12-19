using System;
using FootballSim.Presentation;
using Godot;

namespace FootballSim.GodotClient.Visuals;

/// <summary>
/// Pure-C# CPU texture baker that rasterizes a crisp <c>1024×512</c> RGBA8 jersey
/// <see cref="ImageTexture"/> per active player at match load or substitution spawn.
///
/// <para>
/// UV convention (verified against Godot's <see cref="CapsuleMesh"/> and shared with Stage V2 custom torso mesh):
/// horizontal <c>U ∈ [0, 1]</c> wraps around the torso (<c>U = 0.75</c> = front chest <c>+X</c>,
/// <c>U = 0.825</c> = player's left chest / heart side, <c>U = 0.25</c> = center back <c>-X</c>, with
/// <c>U</c> reading left-to-right on both front and back); vertical <c>V ∈ [0, 1]</c> runs collar (<c>0.0</c>)
/// to waist hem (<c>1.0</c>). The 2:1 aspect ratio matches the cylindrical torso wrap so crests and lettering
/// have near-square world-space texels.
/// </para>
/// </summary>
public static class KitTextureBaker
{
    public const int TextureWidth = 1024;
    public const int TextureHeight = 512;

    /// <summary>Normalized U coordinate of the center back (-X) on Godot CapsuleMesh/CylinderMesh.</summary>
    public const float BackCenterU = 0.25f;

    /// <summary>Normalized U coordinate of the center front (+X) on Godot CapsuleMesh/CylinderMesh.</summary>
    public const float FrontCenterU = 0.75f;

    /// <summary>Normalized U coordinate of the player's left chest (heart side) when facing +X.</summary>
    public const float LeftChestU = 0.822f;

    private const int MaxSurnameLength = 11;

    /// <summary>
    /// Rasterizes the shared team jersey base layer (pattern, collar/hem trim, high-res area-filtered
    /// club crest on the left-front chest, and optional contrast back panel) into a reusable RGBA8 buffer.
    /// Build once per team strip and pass into <see cref="BakeJerseyTextureFromBase"/> for each player.
    /// </summary>
    public static byte[] BakeTeamBasePixels(ClubKitRecipe recipe, Image? crestImage)
    {
        byte[] pixels = new byte[TextureWidth * TextureHeight * 4];

        // 1. Base jersey pattern + collar ring + bottom hem trim.
        RasterizePatternAndTrim(pixels, recipe);

        // 2. High-resolution club crest on player's left-front chest (U = 0.822, V = 0.31).
        // Compensate slightly for the capsule's ~1.25:1 horizontal-to-vertical UV stretch so the shield reads 1:1.
        if (crestImage is not null && !crestImage.IsEmpty())
        {
            const int crestW = 84;
            const int crestH = 74;
            int crestCenterX = (int)MathF.Round(TextureWidth * LeftChestU);
            int crestCenterY = (int)MathF.Round(TextureHeight * 0.31f);
            BlitResizedImageAreaFiltered(
                pixels,
                crestImage,
                crestCenterX - crestW / 2,
                crestCenterY - crestH / 2,
                crestW,
                crestH);
        }

        // Note: Do not stamp a rectangular cutout box over the back pattern — let stripes, hoops,
        // halves, and diagonal sashes flow unbroken 360° around the torso and rely on the bold
        // anti-aliased SDF outline in StampBackIdentity for contrast over multi-colour backs.
        return pixels;
    }

    /// <summary>
    /// Stamps a player's surname and athletic shirt number onto a copy of a pre-baked team base buffer
    /// (<see cref="BakeTeamBasePixels"/>) and uploads it as a mipmapped <see cref="ImageTexture"/>.
    /// </summary>
    public static ImageTexture BakeJerseyTextureFromBase(
        byte[] teamBasePixels,
        ClubKitRecipe recipe,
        int shirtNumber,
        string? surname)
    {
        ArgumentNullException.ThrowIfNull(teamBasePixels);
        byte[] pixels = new byte[teamBasePixels.Length];
        Buffer.BlockCopy(teamBasePixels, 0, pixels, 0, teamBasePixels.Length);

        StampBackIdentity(pixels, recipe, shirtNumber, surname);

        Image image = Image.CreateFromData(TextureWidth, TextureHeight, useMipmaps: false, Image.Format.Rgba8, pixels);
        image.GenerateMipmaps();
        return ImageTexture.CreateFromImage(image);
    }

    /// <summary>
    /// Bakes a complete jersey texture (base pattern, collar/hem trim, chest crest, back contrast panel,
    /// surname, and athletic shirt number) into a GPU-ready <see cref="ImageTexture"/>.
    /// </summary>
    public static ImageTexture BakeJerseyTexture(
        ClubKitRecipe recipe,
        Image? crestImage,
        int shirtNumber,
        string? surname)
    {
        byte[] basePixels = BakeTeamBasePixels(recipe, crestImage);
        StampBackIdentity(basePixels, recipe, shirtNumber, surname);

        Image image = Image.CreateFromData(TextureWidth, TextureHeight, useMipmaps: false, Image.Format.Rgba8, basePixels);
        image.GenerateMipmaps();
        return ImageTexture.CreateFromImage(image);
    }

    /// <summary>Converts a Godot-free <see cref="KitRgb"/> into a Godot <see cref="Color"/>.</summary>
    public static Color ToGodotColor(KitRgb rgb, float alpha = 1f) =>
        new(rgb.R01, rgb.G01, rgb.B01, alpha);

    /// <summary>Converts a Godot <see cref="Color"/> into a Godot-free <see cref="KitRgb"/>.</summary>
    public static KitRgb FromGodotColor(Color color) =>
        KitRgb.FromFloats(color.R, color.G, color.B);

    // ---------------------------------------------------------------------------------------------
    // Back surname & shirt number stamping (centered on BACK at U = 0.25)
    // ---------------------------------------------------------------------------------------------

    private static void StampBackIdentity(byte[] pixels, ClubKitRecipe recipe, int shirtNumber, string? surname)
    {
        float backCenterX = TextureWidth * BackCenterU;
        string cleanName = SanitizeSurname(surname);
        bool hasSurname = cleanName.Length > 0;

        if (hasSurname)
        {
            float nameCenterY = TextureHeight * 0.275f;
            DrawVectorText(
                pixels,
                cleanName,
                backCenterX,
                nameCenterY,
                charWidth: cleanName.Length <= 6 ? 26f : (cleanName.Length <= 8 ? 22f : 18.5f),
                charHeight: 34f,
                letterGap: cleanName.Length <= 7 ? 7f : 5.5f,
                strokeRadius: 3.1f,
                outlineWidth: recipe.UsesBackPanel ? 3.4f : 2.5f,
                recipe.NumberColor,
                recipe.NumberOutlineColor);
        }

        int clampedNum = Math.Clamp(shirtNumber, 1, 99);
        string numText = clampedNum.ToString();
        bool twoDigits = numText.Length > 1;
        float numCenterY = TextureHeight * (hasSurname ? 0.575f : 0.50f);

        DrawVectorText(
            pixels,
            numText,
            backCenterX,
            numCenterY,
            charWidth: twoDigits ? 86f : 104f,
            charHeight: twoDigits ? 150f : 164f,
            letterGap: twoDigits ? 22f : 0f,
            strokeRadius: twoDigits ? 11.5f : 13.0f,
            outlineWidth: recipe.UsesBackPanel ? 6.2f : 4.5f,
            recipe.NumberColor,
            recipe.NumberOutlineColor);
    }

    // ---------------------------------------------------------------------------------------------
    // Pattern & trim rasterization
    // ---------------------------------------------------------------------------------------------

    private static void RasterizePatternAndTrim(byte[] pixels, ClubKitRecipe recipe)
    {
        KitRgb primary = recipe.JerseyPrimary;
        KitRgb secondary = recipe.JerseySecondary;
        KitRgb trim = recipe.Trim;
        KitPattern pattern = recipe.Pattern;

        for (int y = 0; y < TextureHeight; y++)
        {
            float v = (y + 0.5f) / TextureHeight;
            bool isCollar = v < 0.08f;
            bool isCollarSeam = !isCollar && v < 0.095f;
            bool isHem = v > 0.94f;
            bool isHemSeam = !isHem && v > 0.925f;

            for (int x = 0; x < TextureWidth; x++)
            {
                float u = (x + 0.5f) / TextureWidth;
                KitRgb color;

                if (isCollar || isHem)
                {
                    color = trim;
                }
                else
                {
                    color = SamplePattern(pattern, u, v, primary, secondary, trim);
                    if (isCollarSeam || isHemSeam)
                        color = Blend(color, trim, 0.35f);
                }

                // Subtle woven fabric vertical micro-shading near side seams (U = 0.0 / 0.5 / 1.0).
                float sideSeamDist = MathF.Min(MathF.Abs(u - 0.0f), MathF.Min(MathF.Abs(u - 0.5f), MathF.Abs(u - 1.0f)));
                if (sideSeamDist < 0.015f)
                    color = color.Darken(0.10f * (1f - sideSeamDist / 0.015f));

                SetPixel(pixels, x, y, color);
            }
        }
    }

    private static KitRgb SamplePattern(
        KitPattern pattern,
        float u,
        float v,
        KitRgb primary,
        KitRgb secondary,
        KitRgb trim)
    {
        switch (pattern)
        {
            case KitPattern.Solid:
                return primary;

            case KitPattern.VerticalStripes3:
            {
                // 6 stripes around circumference (3 on front centered at U=0.75, 3 on back centered at U=0.25),
                // with clean stripe transitions aligned to the side seams (U=0.0 and U=0.5).
                int stripe = (int)MathF.Floor(u * 6f);
                return (stripe & 1) == 0 ? primary : secondary;
            }

            case KitPattern.VerticalStripes5:
            {
                // 10 stripes around circumference (5 on front, 5 on back), centered at U=0.75 and U=0.25.
                int stripe = (int)MathF.Floor(u * 10f);
                return (stripe & 1) == 0 ? primary : secondary;
            }

            case KitPattern.HorizontalHoops:
            {
                int hoop = (int)MathF.Floor((v - 0.08f) * 7.2f);
                return (hoop & 1) == 0 ? primary : secondary;
            }

            case KitPattern.VerticalHalves:
                // Split cleanly down center back (U=0.25) and center front (U=0.75).
                return (u >= 0.25f && u < 0.75f) ? secondary : primary;

            case KitPattern.DiagonalSash:
            {
                float d;
                if (u >= 0.5f)
                {
                    // Front sash (U ∈ [0.5, 1.0], centered at 0.75): left shoulder to right hip.
                    float fu = (u - FrontCenterU) * 2.1f;
                    float fv = (v - 0.50f) * 0.85f;
                    d = MathF.Abs(fu + fv);
                }
                else
                {
                    // Back sash (U ∈ [0.0, 0.5], centered at 0.25) mirroring shoulder-to-hip diagonal.
                    float bu = (BackCenterU - u) * 2.1f;
                    float bv = (v - 0.50f) * 0.85f;
                    d = MathF.Abs(bu + bv);
                }

                const float aa = 0.006f;
                if (d < 0.145f - aa) return secondary;
                if (d < 0.145f + aa) return Blend(secondary, trim, (d - (0.145f - aa)) / (2f * aa));
                if (d < 0.165f - aa) return trim;
                if (d < 0.165f + aa) return Blend(trim, primary, (d - (0.165f - aa)) / (2f * aa));
                return primary;
            }

            case KitPattern.ChestBand:
            {
                if (v >= 0.27f && v <= 0.45f) return secondary;
                if ((v >= 0.255f && v < 0.27f) || (v > 0.45f && v <= 0.465f)) return trim;
                return primary;
            }

            case KitPattern.YokeAndSleeves:
            {
                bool isYoke = v < 0.25f;
                bool isSidePanel = u < 0.08f || u > 0.92f || MathF.Abs(u - 0.50f) < 0.08f;
                if (isYoke || isSidePanel) return secondary;
                if (v < 0.268f) return trim;
                return primary;
            }

            default:
                return primary;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // High-quality area-averaged crest blitting (premultiplied alpha box filter)
    // ---------------------------------------------------------------------------------------------

    private static void BlitResizedImageAreaFiltered(
        byte[] pixels,
        Image src,
        int dstX,
        int dstY,
        int dstW,
        int dstH)
    {
        int srcW = src.GetWidth();
        int srcH = src.GetHeight();
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;

        // Ensure RGBA8 data access once rather than calling GetPixel per sample.
        Image rgba = src.GetFormat() == Image.Format.Rgba8 ? src : (Image)src.Duplicate();
        if (rgba.GetFormat() != Image.Format.Rgba8)
            rgba.Convert(Image.Format.Rgba8);

        byte[] srcData = rgba.GetData();
        float scaleX = (float)srcW / dstW;
        float scaleY = (float)srcH / dstH;

        for (int dy = 0; dy < dstH; dy++)
        {
            int py = dstY + dy;
            if (py < 0 || py >= TextureHeight) continue;

            float sy0 = dy * scaleY;
            float sy1 = (dy + 1) * scaleY;
            int iy0 = Math.Clamp((int)MathF.Floor(sy0), 0, srcH - 1);
            int iy1 = Math.Clamp((int)MathF.Ceiling(sy1) - 1, iy0, srcH - 1);

            for (int dx = 0; dx < dstW; dx++)
            {
                int px = dstX + dx;
                if (px < 0 || px >= TextureWidth) continue;

                float sx0 = dx * scaleX;
                float sx1 = (dx + 1) * scaleX;
                int ix0 = Math.Clamp((int)MathF.Floor(sx0), 0, srcW - 1);
                int ix1 = Math.Clamp((int)MathF.Ceiling(sx1) - 1, ix0, srcW - 1);

                float sumR = 0f;
                float sumG = 0f;
                float sumB = 0f;
                float sumA = 0f;
                float sumWeight = 0f;

                for (int sy = iy0; sy <= iy1; sy++)
                {
                    float wy = MathF.Min(sy + 1f, sy1) - MathF.Max(sy, sy0);
                    if (wy <= 0f) continue;
                    int rowBase = sy * srcW * 4;

                    for (int sx = ix0; sx <= ix1; sx++)
                    {
                        float wx = MathF.Min(sx + 1f, sx1) - MathF.Max(sx, sx0);
                        if (wx <= 0f) continue;

                        float w = wx * wy;
                        int sIdx = rowBase + sx * 4;
                        float a = srcData[sIdx + 3] / 255f;

                        // Premultiplied accumulation prevents dark fringe halos around shield edges.
                        sumR += (srcData[sIdx] / 255f) * a * w;
                        sumG += (srcData[sIdx + 1] / 255f) * a * w;
                        sumB += (srcData[sIdx + 2] / 255f) * a * w;
                        sumA += a * w;
                        sumWeight += w;
                    }
                }

                if (sumWeight <= 1e-6f) continue;
                float outA = sumA / sumWeight;
                if (outA <= 0.01f) continue;

                float invA = 1f / sumA;
                KitRgb rgb = KitRgb.FromFloats(sumR * invA, sumG * invA, sumB * invA);
                BlendPixel(pixels, px, py, rgb, outA);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Anti-aliased SDF vector typography for jersey numbers & surnames (crisp at 1024x512)
    // ---------------------------------------------------------------------------------------------

    private readonly record struct StrokeSeg(float X0, float Y0, float X1, float Y1);

    private static void DrawVectorText(
        byte[] pixels,
        string text,
        float centerX,
        float centerY,
        float charWidth,
        float charHeight,
        float letterGap,
        float strokeRadius,
        float outlineWidth,
        KitRgb fill,
        KitRgb outline)
    {
        if (string.IsNullOrEmpty(text)) return;

        float totalW = text.Length * charWidth + (text.Length - 1) * letterGap;
        float startX = centerX - totalW * 0.5f;
        float startY = centerY - charHeight * 0.5f;

        float outerRadius = strokeRadius + outlineWidth;
        const float aaFeather = 1.25f;
        int pad = (int)MathF.Ceiling(outerRadius + aaFeather + 1f);

        for (int i = 0; i < text.Length; i++)
        {
            StrokeSeg[] segs = GetVectorGlyph(text[i]);
            if (segs.Length == 0) continue;

            float gx = startX + i * (charWidth + letterGap);
            float gy = startY;

            int minX = Math.Max(0, (int)MathF.Floor(gx) - pad);
            int maxX = Math.Min(TextureWidth - 1, (int)MathF.Ceiling(gx + charWidth) + pad);
            int minY = Math.Max(0, (int)MathF.Floor(gy) - pad);
            int maxY = Math.Min(TextureHeight - 1, (int)MathF.Ceiling(gy + charHeight) + pad);

            for (int py = minY; py <= maxY; py++)
            {
                float fy = py + 0.5f;
                for (int px = minX; px <= maxX; px++)
                {
                    float fx = px + 0.5f;
                    float minDistSq = float.MaxValue;

                    for (int s = 0; s < segs.Length; s++)
                    {
                        StrokeSeg seg = segs[s];
                        float ax = gx + seg.X0 * charWidth;
                        float ay = gy + seg.Y0 * charHeight;
                        float bx = gx + seg.X1 * charWidth;
                        float by = gy + seg.Y1 * charHeight;
                        float dSq = PointToSegmentDistSq(fx, fy, ax, ay, bx, by);
                        if (dSq < minDistSq) minDistSq = dSq;
                    }

                    float dist = MathF.Sqrt(minDistSq);
                    if (dist >= outerRadius + aaFeather) continue;

                    float outlineAlpha = SmoothStep(outerRadius + aaFeather, outerRadius - aaFeather, dist);
                    float fillAlpha = SmoothStep(strokeRadius + aaFeather, strokeRadius - aaFeather, dist);

                    if (outlineAlpha > 0.005f)
                        BlendPixel(pixels, px, py, outline, outlineAlpha);
                    if (fillAlpha > 0.005f)
                        BlendPixel(pixels, px, py, fill, fillAlpha);
                }
            }
        }
    }

    private static float PointToSegmentDistSq(float px, float py, float ax, float ay, float bx, float by)
    {
        float abx = bx - ax;
        float aby = by - ay;
        float lenSq = abx * abx + aby * aby;
        float t = lenSq > 1e-6f
            ? Math.Clamp(((px - ax) * abx + (py - ay) * aby) / lenSq, 0f, 1f)
            : 0f;
        float dx = px - (ax + abx * t);
        float dy = py - (ay + aby * t);
        return dx * dx + dy * dy;
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static string SanitizeSurname(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string upper = raw.Trim().ToUpperInvariant();
        Span<char> buf = stackalloc char[MaxSurnameLength];
        int count = 0;
        for (int i = 0; i < upper.Length && count < MaxSurnameLength; i++)
        {
            char ch = upper[i];
            if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '\'')
            {
                buf[count++] = ch;
            }
        }
        return count > 0 ? new string(buf[..count]) : string.Empty;
    }

    // ---------------------------------------------------------------------------------------------
    // Low-level pixel helpers
    // ---------------------------------------------------------------------------------------------

    private static void FillRect(byte[] pixels, int x, int y, int w, int h, KitRgb color)
    {
        int x0 = Math.Max(0, x);
        int y0 = Math.Max(0, y);
        int x1 = Math.Min(TextureWidth, x + w);
        int y1 = Math.Min(TextureHeight, y + h);

        for (int py = y0; py < y1; py++)
        {
            int rowOffset = py * TextureWidth * 4;
            for (int px = x0; px < x1; px++)
            {
                int idx = rowOffset + px * 4;
                pixels[idx] = color.R;
                pixels[idx + 1] = color.G;
                pixels[idx + 2] = color.B;
                pixels[idx + 3] = 255;
            }
        }
    }

    private static void DrawRectBorder(byte[] pixels, int x, int y, int w, int h, KitRgb color, float alpha, int thickness = 1)
    {
        for (int t = 0; t < thickness; t++)
        {
            int bx = x + t;
            int by = y + t;
            int bw = w - t * 2;
            int bh = h - t * 2;
            if (bw <= 0 || bh <= 0) break;

            for (int px = bx; px < bx + bw; px++)
            {
                BlendPixel(pixels, px, by, color, alpha);
                BlendPixel(pixels, px, by + bh - 1, color, alpha);
            }
            for (int py = by + 1; py < by + bh - 1; py++)
            {
                BlendPixel(pixels, bx, py, color, alpha);
                BlendPixel(pixels, bx + bw - 1, py, color, alpha);
            }
        }
    }

    private static void SetPixel(byte[] pixels, int x, int y, KitRgb color)
    {
        int idx = (y * TextureWidth + x) * 4;
        pixels[idx] = color.R;
        pixels[idx + 1] = color.G;
        pixels[idx + 2] = color.B;
        pixels[idx + 3] = 255;
    }

    private static void BlendPixel(byte[] pixels, int x, int y, KitRgb src, float alpha)
    {
        if (x < 0 || x >= TextureWidth || y < 0 || y >= TextureHeight) return;
        float a = Math.Clamp(alpha, 0f, 1f);
        float invA = 1f - a;
        int idx = (y * TextureWidth + x) * 4;
        pixels[idx] = (byte)Math.Clamp((int)MathF.Round(src.R * a + pixels[idx] * invA), 0, 255);
        pixels[idx + 1] = (byte)Math.Clamp((int)MathF.Round(src.G * a + pixels[idx + 1] * invA), 0, 255);
        pixels[idx + 2] = (byte)Math.Clamp((int)MathF.Round(src.B * a + pixels[idx + 2] * invA), 0, 255);
        pixels[idx + 3] = 255;
    }

    private static KitRgb Blend(KitRgb a, KitRgb b, float t)
    {
        float inv = 1f - t;
        return new KitRgb(
            (byte)Math.Clamp((int)MathF.Round(a.R * inv + b.R * t), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(a.G * inv + b.G * t), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(a.B * inv + b.B * t), 0, 255));
    }

    // ---------------------------------------------------------------------------------------------
    // Athletic chamfered vector glyph definitions (normalized [0..1] x [0..1])
    // ---------------------------------------------------------------------------------------------

    private static StrokeSeg S(float x0, float y0, float x1, float y1) => new(x0, y0, x1, y1);

    private static readonly StrokeSeg[] EmptyGlyph = Array.Empty<StrokeSeg>();

    private static readonly StrokeSeg[] Glyph0 = { S(0.20f, 0.00f, 0.80f, 0.00f), S(0.80f, 0.00f, 0.96f, 0.14f), S(0.96f, 0.14f, 0.96f, 0.86f), S(0.96f, 0.86f, 0.80f, 1.00f), S(0.80f, 1.00f, 0.20f, 1.00f), S(0.20f, 1.00f, 0.04f, 0.86f), S(0.04f, 0.86f, 0.04f, 0.14f), S(0.04f, 0.14f, 0.20f, 0.00f) };
    private static readonly StrokeSeg[] Glyph1 = { S(0.24f, 0.18f, 0.56f, 0.00f), S(0.56f, 0.00f, 0.56f, 1.00f), S(0.18f, 1.00f, 0.88f, 1.00f) };
    private static readonly StrokeSeg[] Glyph2 = { S(0.08f, 0.18f, 0.24f, 0.00f), S(0.24f, 0.00f, 0.78f, 0.00f), S(0.78f, 0.00f, 0.94f, 0.16f), S(0.94f, 0.16f, 0.94f, 0.36f), S(0.94f, 0.36f, 0.06f, 0.96f), S(0.06f, 1.00f, 0.96f, 1.00f) };
    private static readonly StrokeSeg[] Glyph3 = { S(0.08f, 0.00f, 0.80f, 0.00f), S(0.80f, 0.00f, 0.94f, 0.14f), S(0.94f, 0.14f, 0.94f, 0.36f), S(0.94f, 0.36f, 0.76f, 0.48f), S(0.34f, 0.48f, 0.76f, 0.48f), S(0.76f, 0.48f, 0.96f, 0.62f), S(0.96f, 0.62f, 0.96f, 0.86f), S(0.96f, 0.86f, 0.80f, 1.00f), S(0.80f, 1.00f, 0.08f, 1.00f) };
    private static readonly StrokeSeg[] Glyph4 = { S(0.74f, 1.00f, 0.74f, 0.00f), S(0.74f, 0.00f, 0.04f, 0.64f), S(0.04f, 0.64f, 0.96f, 0.64f) };
    private static readonly StrokeSeg[] Glyph5 = { S(0.92f, 0.00f, 0.10f, 0.00f), S(0.10f, 0.00f, 0.08f, 0.44f), S(0.08f, 0.44f, 0.78f, 0.44f), S(0.78f, 0.44f, 0.96f, 0.58f), S(0.96f, 0.58f, 0.96f, 0.86f), S(0.96f, 0.86f, 0.78f, 1.00f), S(0.78f, 1.00f, 0.08f, 1.00f) };
    private static readonly StrokeSeg[] Glyph6 = { S(0.84f, 0.00f, 0.24f, 0.00f), S(0.24f, 0.00f, 0.06f, 0.18f), S(0.06f, 0.18f, 0.06f, 0.86f), S(0.06f, 0.86f, 0.22f, 1.00f), S(0.22f, 1.00f, 0.78f, 1.00f), S(0.78f, 1.00f, 0.94f, 0.86f), S(0.94f, 0.86f, 0.94f, 0.58f), S(0.94f, 0.58f, 0.78f, 0.46f), S(0.78f, 0.46f, 0.06f, 0.46f) };
    private static readonly StrokeSeg[] Glyph7 = { S(0.06f, 0.00f, 0.96f, 0.00f), S(0.96f, 0.00f, 0.34f, 1.00f) };
    private static readonly StrokeSeg[] Glyph8 = { S(0.20f, 0.00f, 0.80f, 0.00f), S(0.80f, 0.00f, 0.94f, 0.14f), S(0.94f, 0.14f, 0.94f, 0.38f), S(0.94f, 0.38f, 0.80f, 0.48f), S(0.20f, 0.48f, 0.80f, 0.48f), S(0.06f, 0.14f, 0.20f, 0.00f), S(0.06f, 0.14f, 0.06f, 0.38f), S(0.06f, 0.38f, 0.20f, 0.48f), S(0.20f, 0.48f, 0.04f, 0.62f), S(0.04f, 0.62f, 0.04f, 0.86f), S(0.04f, 0.86f, 0.20f, 1.00f), S(0.20f, 1.00f, 0.80f, 1.00f), S(0.80f, 1.00f, 0.96f, 0.86f), S(0.96f, 0.86f, 0.96f, 0.62f), S(0.96f, 0.62f, 0.80f, 0.48f) };
    private static readonly StrokeSeg[] Glyph9 = { S(0.16f, 1.00f, 0.78f, 1.00f), S(0.78f, 1.00f, 0.94f, 0.84f), S(0.94f, 0.84f, 0.94f, 0.14f), S(0.94f, 0.14f, 0.78f, 0.00f), S(0.78f, 0.00f, 0.22f, 0.00f), S(0.22f, 0.00f, 0.06f, 0.14f), S(0.06f, 0.14f, 0.06f, 0.42f), S(0.06f, 0.42f, 0.22f, 0.54f), S(0.22f, 0.54f, 0.94f, 0.54f) };

    private static readonly StrokeSeg[] GlyphA = { S(0.06f, 1.00f, 0.50f, 0.00f), S(0.50f, 0.00f, 0.94f, 1.00f), S(0.22f, 0.66f, 0.78f, 0.66f) };
    private static readonly StrokeSeg[] GlyphB = { S(0.10f, 0.00f, 0.10f, 1.00f), S(0.10f, 0.00f, 0.72f, 0.00f), S(0.72f, 0.00f, 0.90f, 0.14f), S(0.90f, 0.14f, 0.90f, 0.36f), S(0.90f, 0.36f, 0.72f, 0.48f), S(0.10f, 0.48f, 0.74f, 0.48f), S(0.74f, 0.48f, 0.94f, 0.62f), S(0.94f, 0.62f, 0.94f, 0.86f), S(0.94f, 0.86f, 0.74f, 1.00f), S(0.74f, 1.00f, 0.10f, 1.00f) };
    private static readonly StrokeSeg[] GlyphC = { S(0.92f, 0.16f, 0.76f, 0.00f), S(0.76f, 0.00f, 0.24f, 0.00f), S(0.24f, 0.00f, 0.08f, 0.16f), S(0.08f, 0.16f, 0.08f, 0.84f), S(0.08f, 0.84f, 0.24f, 1.00f), S(0.24f, 1.00f, 0.76f, 1.00f), S(0.76f, 1.00f, 0.92f, 0.84f) };
    private static readonly StrokeSeg[] GlyphD = { S(0.10f, 0.00f, 0.10f, 1.00f), S(0.10f, 0.00f, 0.68f, 0.00f), S(0.68f, 0.00f, 0.92f, 0.20f), S(0.92f, 0.20f, 0.92f, 0.80f), S(0.92f, 0.80f, 0.68f, 1.00f), S(0.68f, 1.00f, 0.10f, 1.00f) };
    private static readonly StrokeSeg[] GlyphE = { S(0.90f, 0.00f, 0.12f, 0.00f), S(0.12f, 0.00f, 0.12f, 1.00f), S(0.12f, 0.48f, 0.78f, 0.48f), S(0.12f, 1.00f, 0.90f, 1.00f) };
    private static readonly StrokeSeg[] GlyphF = { S(0.90f, 0.00f, 0.12f, 0.00f), S(0.12f, 0.00f, 0.12f, 1.00f), S(0.12f, 0.50f, 0.78f, 0.50f) };
    private static readonly StrokeSeg[] GlyphG = { S(0.92f, 0.16f, 0.76f, 0.00f), S(0.76f, 0.00f, 0.24f, 0.00f), S(0.24f, 0.00f, 0.08f, 0.16f), S(0.08f, 0.16f, 0.08f, 0.84f), S(0.08f, 0.84f, 0.24f, 1.00f), S(0.24f, 1.00f, 0.78f, 1.00f), S(0.78f, 1.00f, 0.92f, 0.84f), S(0.92f, 0.84f, 0.92f, 0.52f), S(0.92f, 0.52f, 0.54f, 0.52f) };
    private static readonly StrokeSeg[] GlyphH = { S(0.10f, 0.00f, 0.10f, 1.00f), S(0.90f, 0.00f, 0.90f, 1.00f), S(0.10f, 0.50f, 0.90f, 0.50f) };
    private static readonly StrokeSeg[] GlyphI = { S(0.22f, 0.00f, 0.78f, 0.00f), S(0.50f, 0.00f, 0.50f, 1.00f), S(0.22f, 1.00f, 0.78f, 1.00f) };
    private static readonly StrokeSeg[] GlyphJ = { S(0.24f, 0.00f, 0.86f, 0.00f), S(0.74f, 0.00f, 0.74f, 0.82f), S(0.74f, 0.82f, 0.56f, 1.00f), S(0.56f, 1.00f, 0.24f, 1.00f), S(0.24f, 1.00f, 0.08f, 0.82f) };
    private static readonly StrokeSeg[] GlyphK = { S(0.10f, 0.00f, 0.10f, 1.00f), S(0.92f, 0.00f, 0.14f, 0.54f), S(0.34f, 0.42f, 0.94f, 1.00f) };
    private static readonly StrokeSeg[] GlyphL = { S(0.12f, 0.00f, 0.12f, 1.00f), S(0.12f, 1.00f, 0.90f, 1.00f) };
    private static readonly StrokeSeg[] GlyphM = { S(0.06f, 1.00f, 0.06f, 0.00f), S(0.06f, 0.00f, 0.50f, 0.56f), S(0.50f, 0.56f, 0.94f, 0.00f), S(0.94f, 0.00f, 0.94f, 1.00f) };
    private static readonly StrokeSeg[] GlyphN = { S(0.10f, 1.00f, 0.10f, 0.00f), S(0.10f, 0.00f, 0.90f, 1.00f), S(0.90f, 1.00f, 0.90f, 0.00f) };
    private static readonly StrokeSeg[] GlyphO = Glyph0;
    private static readonly StrokeSeg[] GlyphP = { S(0.10f, 1.00f, 0.10f, 0.00f), S(0.10f, 0.00f, 0.76f, 0.00f), S(0.76f, 0.00f, 0.92f, 0.14f), S(0.92f, 0.14f, 0.92f, 0.40f), S(0.92f, 0.40f, 0.76f, 0.54f), S(0.76f, 0.54f, 0.10f, 0.54f) };
    private static readonly StrokeSeg[] GlyphQ = { S(0.20f, 0.00f, 0.80f, 0.00f), S(0.80f, 0.00f, 0.94f, 0.16f), S(0.94f, 0.16f, 0.94f, 0.82f), S(0.94f, 0.82f, 0.78f, 1.00f), S(0.78f, 1.00f, 0.20f, 1.00f), S(0.20f, 1.00f, 0.06f, 0.84f), S(0.06f, 0.84f, 0.06f, 0.16f), S(0.06f, 0.16f, 0.20f, 0.00f), S(0.58f, 0.70f, 0.96f, 1.02f) };
    private static readonly StrokeSeg[] GlyphR = { S(0.10f, 1.00f, 0.10f, 0.00f), S(0.10f, 0.00f, 0.76f, 0.00f), S(0.76f, 0.00f, 0.92f, 0.14f), S(0.92f, 0.14f, 0.92f, 0.40f), S(0.92f, 0.40f, 0.76f, 0.52f), S(0.76f, 0.52f, 0.10f, 0.52f), S(0.56f, 0.52f, 0.94f, 1.00f) };
    private static readonly StrokeSeg[] GlyphS = { S(0.92f, 0.14f, 0.76f, 0.00f), S(0.76f, 0.00f, 0.24f, 0.00f), S(0.24f, 0.00f, 0.08f, 0.14f), S(0.08f, 0.14f, 0.08f, 0.36f), S(0.08f, 0.36f, 0.24f, 0.48f), S(0.24f, 0.48f, 0.76f, 0.52f), S(0.76f, 0.52f, 0.92f, 0.64f), S(0.92f, 0.64f, 0.92f, 0.86f), S(0.92f, 0.86f, 0.76f, 1.00f), S(0.76f, 1.00f, 0.24f, 1.00f), S(0.24f, 1.00f, 0.08f, 0.86f) };
    private static readonly StrokeSeg[] GlyphT = { S(0.04f, 0.00f, 0.96f, 0.00f), S(0.50f, 0.00f, 0.50f, 1.00f) };
    private static readonly StrokeSeg[] GlyphU = { S(0.10f, 0.00f, 0.10f, 0.84f), S(0.10f, 0.84f, 0.26f, 1.00f), S(0.26f, 1.00f, 0.74f, 1.00f), S(0.74f, 1.00f, 0.90f, 0.84f), S(0.90f, 0.84f, 0.90f, 0.00f) };
    private static readonly StrokeSeg[] GlyphV = { S(0.06f, 0.00f, 0.50f, 1.00f), S(0.50f, 1.00f, 0.94f, 0.00f) };
    private static readonly StrokeSeg[] GlyphW = { S(0.04f, 0.00f, 0.24f, 1.00f), S(0.24f, 1.00f, 0.50f, 0.40f), S(0.50f, 0.40f, 0.76f, 1.00f), S(0.76f, 1.00f, 0.96f, 0.00f) };
    private static readonly StrokeSeg[] GlyphX = { S(0.08f, 0.00f, 0.92f, 1.00f), S(0.92f, 0.00f, 0.08f, 1.00f) };
    private static readonly StrokeSeg[] GlyphY = { S(0.06f, 0.00f, 0.50f, 0.50f), S(0.94f, 0.00f, 0.50f, 0.50f), S(0.50f, 0.50f, 0.50f, 1.00f) };
    private static readonly StrokeSeg[] GlyphZ = { S(0.08f, 0.00f, 0.92f, 0.00f), S(0.92f, 0.00f, 0.08f, 1.00f), S(0.08f, 1.00f, 0.92f, 1.00f) };
    private static readonly StrokeSeg[] GlyphDash = { S(0.20f, 0.50f, 0.80f, 0.50f) };
    private static readonly StrokeSeg[] GlyphApos = { S(0.50f, 0.00f, 0.46f, 0.28f) };

    private static StrokeSeg[] GetVectorGlyph(char c) => c switch
    {
        '0' => Glyph0, '1' => Glyph1, '2' => Glyph2, '3' => Glyph3, '4' => Glyph4,
        '5' => Glyph5, '6' => Glyph6, '7' => Glyph7, '8' => Glyph8, '9' => Glyph9,
        'A' => GlyphA, 'B' => GlyphB, 'C' => GlyphC, 'D' => GlyphD, 'E' => GlyphE,
        'F' => GlyphF, 'G' => GlyphG, 'H' => GlyphH, 'I' => GlyphI, 'J' => GlyphJ,
        'K' => GlyphK, 'L' => GlyphL, 'M' => GlyphM, 'N' => GlyphN, 'O' => GlyphO,
        'P' => GlyphP, 'Q' => GlyphQ, 'R' => GlyphR, 'S' => GlyphS, 'T' => GlyphT,
        'U' => GlyphU, 'V' => GlyphV, 'W' => GlyphW, 'X' => GlyphX, 'Y' => GlyphY,
        'Z' => GlyphZ, '-' => GlyphDash, '\'' => GlyphApos,
        _ => EmptyGlyph
    };
}
