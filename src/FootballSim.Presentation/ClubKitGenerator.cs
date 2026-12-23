using System;

namespace FootballSim.Presentation;

/// <summary>
/// Godot-free 8-bit sRGB colour used by procedural kit recipes so kit generation and clash resolution
/// can be unit-tested in <c>FootballSim.Tests</c> without a Godot runtime dependency.
/// </summary>
public readonly record struct KitRgb(byte R, byte G, byte B)
{
    public float R01 => R / 255f;
    public float G01 => G / 255f;
    public float B01 => B / 255f;

    public static KitRgb FromFloats(float r, float g, float b) => new(
        (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255));

    /// <summary>Computes WCAG 2.1 relative luminance in [0, 1].</summary>
    public float RelativeLuminance()
    {
        float r = Linearize(R01);
        float g = Linearize(G01);
        float b = Linearize(B01);
        return 0.2126f * r + 0.7152f * g + 0.0722f * b;
    }

    /// <summary>Computes WCAG 2.1 contrast ratio in [1, 21] against <paramref name="other"/>.</summary>
    public float ContrastRatio(KitRgb other)
    {
        float l1 = RelativeLuminance();
        float l2 = other.RelativeLuminance();
        if (l1 < l2) (l1, l2) = (l2, l1);
        return (l1 + 0.05f) / (l2 + 0.05f);
    }

    /// <summary>Returns a darkened copy by <paramref name="amount"/> in [0, 1].</summary>
    public KitRgb Darken(float amount)
    {
        float scale = 1f - Math.Clamp(amount, 0f, 1f);
        return FromFloats(R01 * scale, G01 * scale, B01 * scale);
    }

    /// <summary>Returns a lightened copy blended toward white by <paramref name="amount"/> in [0, 1].</summary>
    public KitRgb Lighten(float amount)
    {
        float t = Math.Clamp(amount, 0f, 1f);
        return FromFloats(
            R01 + (1f - R01) * t,
            G01 + (1f - G01) * t,
            B01 + (1f - B01) * t);
    }

    /// <summary>Returns HSV hue (degrees in [0, 360)) and saturation in [0, 1].</summary>
    public void ToHueSaturation(out float hueDegrees, out float saturation)
    {
        float r = R01;
        float g = G01;
        float b = B01;
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float delta = max - min;

        saturation = max <= 1e-5f ? 0f : delta / max;
        if (delta <= 1e-5f)
        {
            hueDegrees = 0f;
            return;
        }

        float h;
        if (MathF.Abs(max - r) < 1e-5f)
            h = ((g - b) / delta) % 6f;
        else if (MathF.Abs(max - g) < 1e-5f)
            h = (b - r) / delta + 2f;
        else
            h = (r - g) / delta + 4f;

        h *= 60f;
        if (h < 0f) h += 360f;
        hueDegrees = h;
    }

    /// <summary>Shortest angular distance in degrees [0, 180] between two hues.</summary>
    public static float HueDistanceDegrees(KitRgb a, KitRgb b)
    {
        a.ToHueSaturation(out float ha, out _);
        b.ToHueSaturation(out float hb, out _);
        float diff = MathF.Abs(ha - hb);
        return diff > 180f ? 360f - diff : diff;
    }

    /// <summary>
    /// Redmean weighted perceptual sRGB colour distance normalized to [0, 1]. Distinguishes vivid
    /// complementary hues (e.g. royal blue vs crimson) that share similar WCAG greyscale luminance.
    /// </summary>
    public static float PerceptualDistance01(KitRgb a, KitRgb b)
    {
        float rMean = 0.5f * (a.R01 + b.R01);
        float dr = a.R01 - b.R01;
        float dg = a.G01 - b.G01;
        float db = a.B01 - b.B01;
        float sq = (2f + rMean) * dr * dr + 4f * dg * dg + (3f - rMean) * db * db;
        return MathF.Sqrt(sq) / 3f;
    }

    private static float Linearize(float c) =>
        c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
}

/// <summary>Procedural jersey layouts supported by <see cref="ClubKitGenerator"/>.</summary>
public enum KitPattern
{
    Solid = 0,
    VerticalStripes3 = 1,
    VerticalStripes5 = 2,
    HorizontalHoops = 3,
    VerticalHalves = 4,
    DiagonalSash = 5,
    ChestBand = 6,
    YokeAndSleeves = 7
}

/// <summary>
/// Deterministic, contrast-safe procedural kit recipe for one team strip (outfield or goalkeeper).
/// </summary>
public readonly record struct ClubKitRecipe(
    int ClubId,
    string ClubName,
    KitPattern Pattern,
    KitRgb JerseyPrimary,
    KitRgb JerseySecondary,
    KitRgb Trim,
    KitRgb ShortsColor,
    KitRgb SocksColor,
    KitRgb SocksTurnoverColor,
    KitRgb BackPanelColor,
    KitRgb NumberColor,
    KitRgb NumberOutlineColor,
    bool UsesBackPanel,
    bool IsChangeStrip,
    bool IsGoalkeeper);

/// <summary>Resolved clash-free outfield and goalkeeper kits for a full match.</summary>
public readonly record struct MatchKitAssignment(
    ClubKitRecipe HomeOutfield,
    ClubKitRecipe AwayOutfield,
    ClubKitRecipe HomeGoalkeeper,
    ClubKitRecipe AwayGoalkeeper);

/// <summary>Pre-match strip selection mode for a club.</summary>
public enum KitSelectionMode : byte
{
    Auto = 0,
    Home = 1,
    Change = 2,
    Third = 3,
}

/// <summary>The three deterministic playable outfield strips for a club (Home, Change, Third).</summary>
public readonly record struct ClubKitOptions(
    ClubKitRecipe Home,
    ClubKitRecipe Change,
    ClubKitRecipe Third);

/// <summary>
/// Pure deterministic procedural kit generator and match kit-clash resolver.
/// Uses <c>SplitMix64(HashClubIdentity(clubId, name))</c> (mirroring <c>ClubCrestGenerator</c>) and never
/// touches any match-engine or world simulation RNG stream.
/// </summary>
public static class ClubKitGenerator
{
    /// <summary>Clean off-white used for change/third strips, shorts, and light contrast fallbacks.</summary>
    public static readonly KitRgb OffWhite = new(240, 242, 245);

    /// <summary>Third-strip bright white.</summary>
    public static readonly KitRgb ThirdWhite = new(242, 244, 247);

    /// <summary>Deep charcoal used for dark shorts, third strips, and dark contrast fallbacks.</summary>
    public static readonly KitRgb Charcoal = new(27, 30, 36);

    /// <summary>Third-strip dark slate charcoal.</summary>
    public static readonly KitRgb ThirdCharcoal = new(29, 34, 43);

    /// <summary>Reference pitch grass colour used when checking goalkeeper kit visibility.</summary>
    public static readonly KitRgb PitchTurf = new(46, 94, 46);

    /// <summary>Minimum WCAG contrast ratio required between Home and Away outfield primary colours.</summary>
    public const float MinOutfieldContrast = 2.0f;

    /// <summary>Minimum WCAG contrast ratio targeted for goalkeeper kits against both teams and turf.</summary>
    public const float MinKeeperContrast = 2.2f;

    private static readonly KitRgb PureWhite = new(255, 255, 255);
    private static readonly KitRgb InkBlack = new(0, 0, 0);
    private static readonly KitRgb AccentGold = new(235, 196, 72);

    /// <summary>Curated high-visibility goalkeeper strips (Primary, Secondary/Trim, Shorts).</summary>
    private static readonly (KitRgb Primary, KitRgb Secondary, KitRgb Shorts)[] KeeperPalette =
    {
        (new KitRgb(24, 168, 88),   new KitRgb(18, 42, 30),    new KitRgb(20, 32, 26)),   // Emerald
        (new KitRgb(236, 168, 22),  new KitRgb(32, 26, 16),    new KitRgb(26, 28, 34)),   // Amber-Gold
        (new KitRgb(38, 188, 236),  new KitRgb(18, 36, 56),    new KitRgb(20, 32, 46)),   // Neon-Sky
        (new KitRgb(216, 46, 138),  new KitRgb(244, 246, 250), new KitRgb(28, 22, 34)),   // Magenta
        (new KitRgb(38, 45, 54),    new KitRgb(184, 242, 40),  new KitRgb(24, 28, 34)),   // Charcoal-Lime
        (new KitRgb(126, 66, 228),  new KitRgb(244, 246, 250), new KitRgb(28, 24, 42)),   // Electric Violet
        (new KitRgb(242, 94, 42),   new KitRgb(26, 24, 28),    new KitRgb(28, 26, 30)),   // Signal Orange
    };

    /// <summary>
    /// Derives a deterministic club outfield kit recipe from club identity and primary/secondary colours.
    /// </summary>
    public static ClubKitRecipe DeriveRecipe(
        int clubId,
        string name,
        KitRgb primary,
        KitRgb secondary,
        bool isChangeStrip = false)
    {
        ulong hash = HashClubIdentity(clubId, name);
        ulong h1 = SplitMix64(hash);
        ulong h2 = SplitMix64(h1);
        ulong h3 = SplitMix64(h2);

        var pattern = (KitPattern)(h1 % 8UL);
        KitRgb safeSecondary = primary.ContrastRatio(secondary) >= 1.55f
            ? secondary
            : EnsureTrimContrast(primary, secondary, 2.2f);
        KitRgb trim = EnsureTrimContrast(primary, safeSecondary, 2.4f);

        KitRgb shorts = SelectShortsColor(primary, safeSecondary, h2);
        KitRgb socks = (h3 & 1UL) == 0UL ? primary : safeSecondary;
        KitRgb socksTurnover = EnsureTrimContrast(socks, socks == primary ? safeSecondary : primary, 2.0f);

        bool usesBackPanel = PatternNeedsBackPanel(pattern);
        KitRgb backPanelColor = primary;
        KitRgb numberColor = EnsureReadableText(backPanelColor, PureWhite, 4.5f);
        KitRgb numberOutline = numberColor.RelativeLuminance() > 0.45f ? InkBlack : PureWhite;

        return new ClubKitRecipe(
            ClubId: clubId,
            ClubName: name ?? string.Empty,
            Pattern: pattern,
            JerseyPrimary: primary,
            JerseySecondary: safeSecondary,
            Trim: trim,
            ShortsColor: shorts,
            SocksColor: socks,
            SocksTurnoverColor: socksTurnover,
            BackPanelColor: backPanelColor,
            NumberColor: numberColor,
            NumberOutlineColor: numberOutline,
            UsesBackPanel: usesBackPanel,
            IsChangeStrip: isChangeStrip,
            IsGoalkeeper: false);
    }

    /// <summary>
    /// Deterministically derives all three playable outfield strips (Home, Change, and Third) for a club
    /// so pre-match kit pickers can preview exact swatches and patterns before launch.
    /// </summary>
    public static ClubKitOptions DeriveClubKitOptions(
        int clubId,
        string name,
        KitRgb primary,
        KitRgb secondary)
    {
        ClubKitRecipe home = DeriveRecipe(clubId, name, primary, secondary, isChangeStrip: false);
        ClubKitRecipe change = DeriveRecipe(clubId, name, primary: secondary, secondary: primary, isChangeStrip: true);
        ClubKitRecipe third = BuildThirdStrip(clubId, name, primary, secondary, referenceLuminance: primary.RelativeLuminance());
        return new ClubKitOptions(home, change, third);
    }

    /// <summary>
    /// Resolves outfield and goalkeeper kits for both clubs in a match, supporting Auto clash resolution
    /// as well as single-side or dual-side manual strip overrides.
    /// </summary>
    public static MatchKitAssignment ResolveMatchKits(
        int homeClubId,
        string homeName,
        KitRgb homePrimary,
        KitRgb homeSecondary,
        int awayClubId,
        string awayName,
        KitRgb awayPrimary,
        KitRgb awaySecondary,
        KitSelectionMode homeChoice = KitSelectionMode.Auto,
        KitSelectionMode awayChoice = KitSelectionMode.Auto)
    {
        ClubKitOptions homeOptions = DeriveClubKitOptions(homeClubId, homeName, homePrimary, homeSecondary);
        ClubKitOptions awayOptions = DeriveClubKitOptions(awayClubId, awayName, awayPrimary, awaySecondary);

        ClubKitRecipe homeOutfield;
        ClubKitRecipe awayOutfield;

        if (homeChoice == KitSelectionMode.Auto && awayChoice == KitSelectionMode.Auto)
        {
            homeOutfield = homeOptions.Home;
            awayOutfield = ResolveAutoStripAgainst(
                awayOptions, homeOutfield, awayClubId, awayName, awayPrimary, awaySecondary);
        }
        else if (homeChoice != KitSelectionMode.Auto && awayChoice == KitSelectionMode.Auto)
        {
            homeOutfield = SelectStripOption(homeOptions, homeChoice);
            awayOutfield = ResolveAutoStripAgainst(
                awayOptions, homeOutfield, awayClubId, awayName, awayPrimary, awaySecondary);
        }
        else if (homeChoice == KitSelectionMode.Auto && awayChoice != KitSelectionMode.Auto)
        {
            awayOutfield = SelectStripOption(awayOptions, awayChoice);
            homeOutfield = ResolveAutoStripAgainst(
                homeOptions, awayOutfield, homeClubId, homeName, homePrimary, homeSecondary);
        }
        else
        {
            homeOutfield = SelectStripOption(homeOptions, homeChoice);
            awayOutfield = SelectStripOption(awayOptions, awayChoice);
        }

        ClubKitRecipe homeGk = SelectGoalkeeperKit(
            homeClubId,
            homeName,
            homeOutfield,
            awayOutfield,
            avoidIndex: -1,
            out int homeGkIdx);

        ClubKitRecipe awayGk = SelectGoalkeeperKit(
            awayClubId,
            awayName,
            homeOutfield,
            awayOutfield,
            avoidIndex: homeGkIdx,
            out _);

        return new MatchKitAssignment(homeOutfield, awayOutfield, homeGk, awayGk);
    }

    private static ClubKitRecipe SelectStripOption(ClubKitOptions options, KitSelectionMode mode) => mode switch
    {
        KitSelectionMode.Change => options.Change,
        KitSelectionMode.Third => options.Third,
        _ => options.Home,
    };

    private static ClubKitRecipe ResolveAutoStripAgainst(
        ClubKitOptions candidate,
        ClubKitRecipe opponent,
        int clubId,
        string name,
        KitRgb primary,
        KitRgb secondary)
    {
        if (!AreOutfieldKitsClashing(opponent, candidate.Home))
            return candidate.Home;

        if (!AreOutfieldKitsClashing(opponent, candidate.Change))
            return candidate.Change;

        // Try the club's deterministic third strip oriented against the opponent's luminance first.
        float oppLum = opponent.JerseyPrimary.RelativeLuminance();
        ClubKitRecipe third = BuildThirdStrip(clubId, name, primary, secondary, referenceLuminance: oppLum);
        if (!AreOutfieldKitsClashing(opponent, third))
            return third;

        // Flip base polarity (white <-> charcoal) if the first third strip still clashed.
        ClubKitRecipe altThird = BuildThirdStrip(
            clubId, name, primary, secondary, referenceLuminance: oppLum < 0.35f ? 0.85f : 0.05f);
        if (!AreOutfieldKitsClashing(opponent, altThird))
            return altThird;

        // Guaranteed high-contrast solid fallback against opponent primary & secondary.
        KitRgb fallbackBase = oppLum < 0.35f ? ThirdWhite : ThirdCharcoal;
        KitRgb fallbackAccent = fallbackBase.ContrastRatio(primary) >= 2.2f
            ? primary
            : (fallbackBase == ThirdWhite ? Charcoal : OffWhite);
        return DeriveRecipe(clubId, name, primary: fallbackBase, secondary: fallbackAccent, isChangeStrip: true) with
        {
            Pattern = KitPattern.Solid,
            UsesBackPanel = false
        };
    }

    private static ClubKitRecipe BuildThirdStrip(
        int clubId,
        string name,
        KitRgb primary,
        KitRgb secondary,
        float referenceLuminance)
    {
        KitRgb thirdBase = referenceLuminance < 0.35f ? ThirdWhite : ThirdCharcoal;
        KitRgb thirdAccent = thirdBase.ContrastRatio(primary) >= 1.8f
            ? primary
            : EnsureTrimContrast(thirdBase, secondary, 2.4f);

        ClubKitRecipe thirdRaw = DeriveRecipe(
            clubId,
            name,
            primary: thirdBase,
            secondary: thirdAccent,
            isChangeStrip: true);

        // Keep third strips clean (Solid, DiagonalSash, ChestBand, or YokeAndSleeves) so the
        // base contrast against the opponent strip dominates the silhouette.
        KitPattern thirdPattern = thirdRaw.Pattern switch
        {
            KitPattern.Solid or KitPattern.DiagonalSash or KitPattern.ChestBand or KitPattern.YokeAndSleeves
                => thirdRaw.Pattern,
            _ => KitPattern.DiagonalSash
        };

        return thirdRaw with
        {
            Pattern = thirdPattern,
            UsesBackPanel = PatternNeedsBackPanel(thirdPattern)
        };
    }

    /// <summary>Default generic HOME vs AWAY kit assignment (used by Free Training and generic fixtures).</summary>
    public static MatchKitAssignment Generic() => ResolveMatchKits(
        homeClubId: -1,
        homeName: "HOME",
        homePrimary: new KitRgb(44, 102, 196),
        homeSecondary: new KitRgb(235, 240, 246),
        awayClubId: -2,
        awayName: "AWAY",
        awayPrimary: new KitRgb(206, 66, 78),
        awaySecondary: new KitRgb(235, 240, 246));

    /// <summary>
    /// Returns true if a jersey colour falls inside the chromatic green family (yellow-green through teal-green)
    /// that competes with grass turf from broadcast camera height.
    /// </summary>
    public static bool IsGreenFamily(KitRgb color)
    {
        color.ToHueSaturation(out float hue, out float sat);
        return sat >= 0.20f && hue >= 75f && hue <= 168f;
    }

    /// <summary>
    /// Returns true if two outfield kits are visually too close to tell apart cleanly from broadcast height.
    /// Rejects dual-green matchups regardless of luminance, tightens same-hue-family separation, and
    /// checks inverted primary/secondary conflicts on high-coverage patterned kits.
    /// </summary>
    public static bool AreOutfieldKitsClashing(ClubKitRecipe home, ClubKitRecipe away)
    {
        if (AreJerseyColorsClashing(home.JerseyPrimary, away.JerseyPrimary))
            return true;

        // High-coverage patterns (stripes, hoops, halves) present both primary and secondary at ~50/50 coverage,
        // so green/white stripes vs white/green stripes visually collide even when primaries differ.
        bool homeHighCov = IsHighCoveragePattern(home.Pattern);
        bool awayHighCov = IsHighCoveragePattern(away.Pattern);
        if (homeHighCov && awayHighCov)
        {
            if (AreJerseyColorsClashing(home.JerseyPrimary, away.JerseySecondary) &&
                AreJerseyColorsClashing(home.JerseySecondary, away.JerseyPrimary))
            {
                return true;
            }
        }
        else if (homeHighCov && IsGreenFamily(home.JerseySecondary) && IsGreenFamily(away.JerseyPrimary))
        {
            return true;
        }
        else if (awayHighCov && IsGreenFamily(away.JerseySecondary) && IsGreenFamily(home.JerseyPrimary))
        {
            return true;
        }

        return false;
    }

    private static bool AreJerseyColorsClashing(KitRgb a, KitRgb b)
    {
        // Never allow two green-family strips onto green turf simultaneously, regardless of luminance ratio.
        if (IsGreenFamily(a) && IsGreenFamily(b))
            return true;

        float contrast = a.ContrastRatio(b);
        float perceptual = KitRgb.PerceptualDistance01(a, b);

        if (perceptual < 0.26f && contrast < MinOutfieldContrast)
            return true;

        a.ToHueSaturation(out _, out float satA);
        b.ToHueSaturation(out _, out float satB);
        bool bothChromatic = satA >= 0.25f && satB >= 0.25f;

        if (bothChromatic)
        {
            float hueDist = KitRgb.HueDistanceDegrees(a, b);
            if (hueDist < 52f && contrast < 4.5f)
                return true;

            return perceptual < 0.32f && contrast < MinOutfieldContrast;
        }

        return contrast < MinOutfieldContrast;
    }

    private static bool IsHighCoveragePattern(KitPattern pattern) => pattern is
        KitPattern.VerticalStripes3 or
        KitPattern.VerticalStripes5 or
        KitPattern.HorizontalHoops or
        KitPattern.VerticalHalves;

    private static bool PatternNeedsBackPanel(KitPattern pattern) => pattern is
        KitPattern.VerticalStripes3 or
        KitPattern.VerticalStripes5 or
        KitPattern.HorizontalHoops or
        KitPattern.VerticalHalves or
        KitPattern.DiagonalSash;

    private static KitRgb SelectShortsColor(KitRgb primary, KitRgb secondary, ulong hash)
    {
        KitRgb darkPrimary = primary.Darken(0.55f);
        if (darkPrimary.RelativeLuminance() > 0.14f)
            darkPrimary = Charcoal;

        // Candidate order chosen deterministically from club hash, then validated for contrast against jersey.
        KitRgb c0, c1, c2;
        switch (hash % 3UL)
        {
            case 0:
                c0 = secondary;
                c1 = OffWhite;
                c2 = darkPrimary;
                break;
            case 1:
                c0 = OffWhite;
                c1 = secondary;
                c2 = darkPrimary;
                break;
            default:
                c0 = darkPrimary;
                c1 = secondary;
                c2 = OffWhite;
                break;
        }

        if (primary.ContrastRatio(c0) >= 1.65f) return c0;
        if (primary.ContrastRatio(c1) >= 1.65f) return c1;
        if (primary.ContrastRatio(c2) >= 1.65f) return c2;
        return primary.RelativeLuminance() > 0.40f ? Charcoal : OffWhite;
    }

    private static ClubKitRecipe SelectGoalkeeperKit(
        int clubId,
        string name,
        ClubKitRecipe homeOutfield,
        ClubKitRecipe awayOutfield,
        int avoidIndex,
        out int chosenIndex)
    {
        KitRgb homePrimary = homeOutfield.JerseyPrimary;
        KitRgb awayPrimary = awayOutfield.JerseyPrimary;
        bool homeHasVisibleSecondary = homeOutfield.Pattern != KitPattern.Solid;
        bool awayHasVisibleSecondary = awayOutfield.Pattern != KitPattern.Solid;

        ulong h = SplitMix64(HashClubIdentity(clubId, name) ^ 0x474B_4B49_5453_0001UL);
        int start = (int)(h % (ulong)KeeperPalette.Length);

        int bestIdx = -1;
        float bestScore = float.NegativeInfinity;

        for (int offset = 0; offset < KeeperPalette.Length; offset++)
        {
            int idx = (start + offset) % KeeperPalette.Length;
            if (idx == avoidIndex) continue;

            KitRgb candidate = KeeperPalette[idx].Primary;
            float cHome = candidate.ContrastRatio(homePrimary);
            float cAway = candidate.ContrastRatio(awayPrimary);
            float cTurf = candidate.ContrastRatio(PitchTurf);
            float minC = MathF.Min(cHome, MathF.Min(cAway, cTurf));

            bool primaryClash = IsKeeperColorClash(candidate, homePrimary) ||
                                IsKeeperColorClash(candidate, awayPrimary);
            bool secondaryClash = (homeHasVisibleSecondary && IsKeeperColorClash(candidate, homeOutfield.JerseySecondary)) ||
                                  (awayHasVisibleSecondary && IsKeeperColorClash(candidate, awayOutfield.JerseySecondary));
            bool turfClash = IsCloseHueClash(candidate, PitchTurf);

            if (minC >= MinKeeperContrast && !primaryClash && !secondaryClash && !turfClash)
            {
                chosenIndex = idx;
                return BuildKeeperRecipe(clubId, name, KeeperPalette[idx]);
            }

            // Rank fallback candidates: strictly prioritize zero primary outfield clashes first, then
            // secondary outfield separation, turf visibility, and luminance/perceptual distance.
            float minPerceptual = MathF.Min(
                KitRgb.PerceptualDistance01(candidate, homePrimary),
                KitRgb.PerceptualDistance01(candidate, awayPrimary));
            float score = minC + minPerceptual * 2.5f;
            if (primaryClash) score -= 4.0f;
            if (secondaryClash) score -= 1.0f;
            if (turfClash) score -= 0.8f;

            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = idx;
            }
        }

        chosenIndex = bestIdx >= 0 ? bestIdx : 0;
        return BuildKeeperRecipe(clubId, name, KeeperPalette[chosenIndex]);
    }

    /// <summary>
    /// Stricter colour-family clash check for goalkeeper kits against outfield kits (e.g. prevents
    /// Amber-Gold or Signal Orange GK strips from pairing with orange/yellow outfield kits).
    /// </summary>
    public static bool IsKeeperColorClash(KitRgb keeper, KitRgb outfield)
    {
        float contrast = keeper.ContrastRatio(outfield);
        float perceptual = KitRgb.PerceptualDistance01(keeper, outfield);
        if (perceptual < 0.30f && contrast < 2.6f)
            return true;

        keeper.ToHueSaturation(out _, out float satK);
        outfield.ToHueSaturation(out _, out float satO);
        if (satK < 0.25f || satO < 0.25f)
            return contrast < 2.2f;

        float hueDist = KitRgb.HueDistanceDegrees(keeper, outfield);
        if (hueDist < 52f && contrast < 3.5f)
            return true;

        return perceptual < 0.24f;
    }

    private static bool IsCloseHueClash(KitRgb a, KitRgb b)
    {
        a.ToHueSaturation(out _, out float satA);
        b.ToHueSaturation(out _, out float satB);
        if (satA < 0.25f || satB < 0.25f)
            return a.ContrastRatio(b) < 2.0f;

        return KitRgb.HueDistanceDegrees(a, b) < 40f && a.ContrastRatio(b) < 3.0f;
    }

    private static ClubKitRecipe BuildKeeperRecipe(
        int clubId,
        string name,
        (KitRgb Primary, KitRgb Secondary, KitRgb Shorts) palette)
    {
        KitRgb numberColor = EnsureReadableText(palette.Primary, PureWhite, 4.5f);
        KitRgb numberOutline = numberColor.RelativeLuminance() > 0.45f ? InkBlack : PureWhite;

        return new ClubKitRecipe(
            ClubId: clubId,
            ClubName: name ?? string.Empty,
            Pattern: KitPattern.YokeAndSleeves,
            JerseyPrimary: palette.Primary,
            JerseySecondary: palette.Secondary,
            Trim: palette.Secondary,
            ShortsColor: palette.Shorts,
            SocksColor: palette.Primary,
            SocksTurnoverColor: palette.Secondary,
            BackPanelColor: palette.Primary,
            NumberColor: numberColor,
            NumberOutlineColor: numberOutline,
            UsesBackPanel: false,
            IsChangeStrip: false,
            IsGoalkeeper: true);
    }

    /// <summary>
    /// Returns <paramref name="preferred"/> if it meets <paramref name="minContrast"/> against
    /// <paramref name="background"/>; otherwise chooses pure white or ink black (highest contrast).
    /// </summary>
    public static KitRgb EnsureReadableText(KitRgb background, KitRgb preferred, float minContrast = 4.5f)
    {
        if (background.ContrastRatio(preferred) >= minContrast)
            return preferred;

        return background.ContrastRatio(PureWhite) >= background.ContrastRatio(InkBlack)
            ? PureWhite
            : InkBlack;
    }

    private static KitRgb EnsureTrimContrast(KitRgb background, KitRgb preferred, float minContrast)
    {
        if (background.ContrastRatio(preferred) >= minContrast)
            return preferred;

        float lightC = background.ContrastRatio(OffWhite);
        float goldC = background.ContrastRatio(AccentGold);
        float darkC = background.ContrastRatio(Charcoal);

        if (lightC >= minContrast && lightC >= darkC) return OffWhite;
        if (goldC >= minContrast && goldC >= darkC) return AccentGold;
        return lightC >= darkC ? OffWhite : darkC >= goldC ? Charcoal : AccentGold;
    }

    private static ulong HashClubIdentity(int clubId, string? name)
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
}
