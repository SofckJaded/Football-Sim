using System.Collections.Generic;
using FootballSim.Presentation;
using Xunit;

namespace FootballSim.Tests;

public sealed class ClubKitGeneratorTests
{
    [Fact]
    public void DeriveRecipe_IsDeterministic_AndCoversMultiplePatterns()
    {
        var primary = new KitRgb(198, 28, 38);
        var secondary = new KitRgb(242, 244, 248);

        ClubKitRecipe first = ClubKitGenerator.DeriveRecipe(42, "Northbridge United", primary, secondary);
        ClubKitRecipe second = ClubKitGenerator.DeriveRecipe(42, "Northbridge United", primary, secondary);
        ClubKitRecipe caseInsensitive = ClubKitGenerator.DeriveRecipe(42, "NORTHBRIDGE UNITED", primary, secondary);

        Assert.Equal(first, second);
        Assert.Equal(first, caseInsensitive with { ClubName = first.ClubName });

        var seenPatterns = new HashSet<KitPattern>();
        for (int clubId = 1; clubId <= 64; clubId++)
        {
            ClubKitRecipe r = ClubKitGenerator.DeriveRecipe(clubId, $"Club {clubId}", primary, secondary);
            seenPatterns.Add(r.Pattern);
            Assert.True(r.BackPanelColor.ContrastRatio(r.NumberColor) >= 4.5f);
            Assert.True(r.JerseyPrimary.ContrastRatio(r.ShortsColor) >= 1.65f);
        }

        Assert.Equal(8, seenPatterns.Count);
    }

    [Fact]
    public void ResolveMatchKits_ResolvesIdenticalRedVsRedClash_UsingAwayChangeStrip()
    {
        var red = new KitRgb(204, 26, 36);
        var white = new KitRgb(244, 246, 250);

        MatchKitAssignment kits = ClubKitGenerator.ResolveMatchKits(
            homeClubId: 1, homeName: "Red Rovers", homePrimary: red, homeSecondary: white,
            awayClubId: 2, awayName: "Crimson Athletic", awayPrimary: red, awaySecondary: white);

        Assert.False(kits.HomeOutfield.IsChangeStrip);
        Assert.True(kits.AwayOutfield.IsChangeStrip);
        Assert.True(
            kits.HomeOutfield.JerseyPrimary.ContrastRatio(kits.AwayOutfield.JerseyPrimary) >= ClubKitGenerator.MinOutfieldContrast,
            $"Expected >= {ClubKitGenerator.MinOutfieldContrast}, got {kits.HomeOutfield.JerseyPrimary.ContrastRatio(kits.AwayOutfield.JerseyPrimary):F2}");
    }

    [Fact]
    public void ResolveMatchKits_FallsBackToThirdStrip_WhenChangeStripAlsoClashes()
    {
        var darkRed = new KitRgb(145, 22, 32);
        var maroon = new KitRgb(120, 18, 28);

        MatchKitAssignment kits = ClubKitGenerator.ResolveMatchKits(
            homeClubId: 10, homeName: "Maroon FC", homePrimary: darkRed, homeSecondary: maroon,
            awayClubId: 11, awayName: "Garnet Town", awayPrimary: darkRed, awaySecondary: maroon);

        Assert.True(kits.AwayOutfield.IsChangeStrip);
        Assert.Equal(ClubKitGenerator.ThirdWhite, kits.AwayOutfield.JerseyPrimary);
        Assert.True(kits.HomeOutfield.JerseyPrimary.ContrastRatio(kits.AwayOutfield.JerseyPrimary) >= 4.0f);

        // Against a bright white home strip, third strip should pick charcoal.
        var white = new KitRgb(245, 246, 248);
        var cream = new KitRgb(236, 238, 228);
        MatchKitAssignment lightClash = ClubKitGenerator.ResolveMatchKits(
            homeClubId: 12, homeName: "Albion White", homePrimary: white, homeSecondary: cream,
            awayClubId: 13, awayName: "Ivory City", awayPrimary: white, awaySecondary: cream);

        Assert.True(lightClash.AwayOutfield.IsChangeStrip);
        Assert.Equal(ClubKitGenerator.ThirdCharcoal, lightClash.AwayOutfield.JerseyPrimary);
        Assert.True(lightClash.HomeOutfield.JerseyPrimary.ContrastRatio(lightClash.AwayOutfield.JerseyPrimary) >= 10.0f);
    }

    [Fact]
    public void ResolveMatchKits_PreservesHomeAndAwayStrips_WhenColorsContrastWell()
    {
        var royalBlue = new KitRgb(26, 78, 198);
        var brightYellow = new KitRgb(242, 206, 36);
        var white = new KitRgb(244, 246, 250);
        var navy = new KitRgb(20, 32, 68);

        MatchKitAssignment kits = ClubKitGenerator.ResolveMatchKits(
            homeClubId: 20, homeName: "Royal City", homePrimary: royalBlue, homeSecondary: white,
            awayClubId: 21, awayName: "Canary United", awayPrimary: brightYellow, awaySecondary: navy);

        Assert.False(kits.HomeOutfield.IsChangeStrip);
        Assert.False(kits.AwayOutfield.IsChangeStrip);
        Assert.Equal(royalBlue, kits.HomeOutfield.JerseyPrimary);
        Assert.Equal(brightYellow, kits.AwayOutfield.JerseyPrimary);

        // Generic Blue vs Crimson Red shares similar greyscale luminance but has 138° hue separation:
        // must NOT trigger a false clash.
        MatchKitAssignment generic = ClubKitGenerator.Generic();
        Assert.False(generic.HomeOutfield.IsChangeStrip);
        Assert.False(generic.AwayOutfield.IsChangeStrip);
    }

    [Fact]
    public void ResolveMatchKits_GoalkeepersContrastAgainstBothOutfieldTeamsAndTurf()
    {
        KitRgb[] palette =
        {
            new(204, 26, 36),   // Red
            new(26, 78, 198),   // Royal Blue
            new(24, 146, 68),   // Club Green
            new(242, 206, 36),  // Yellow
            new(242, 244, 248), // White
            new(24, 28, 34),    // Black
            new(44, 178, 228),  // Sky Blue
        };

        for (int i = 0; i < palette.Length; i++)
        {
            for (int j = 0; j < palette.Length; j++)
            {
                MatchKitAssignment kits = ClubKitGenerator.ResolveMatchKits(
                    homeClubId: 100 + i, homeName: $"Home{i}", homePrimary: palette[i], homeSecondary: new KitRgb(240, 242, 245),
                    awayClubId: 200 + j, awayName: $"Away{j}", awayPrimary: palette[j], awaySecondary: new KitRgb(28, 32, 38));

                Assert.False(ClubKitGenerator.AreOutfieldKitsClashing(kits.HomeOutfield, kits.AwayOutfield));
                Assert.True(kits.HomeGoalkeeper.IsGoalkeeper);
                Assert.True(kits.AwayGoalkeeper.IsGoalkeeper);
                Assert.NotEqual(kits.HomeGoalkeeper.JerseyPrimary, kits.AwayGoalkeeper.JerseyPrimary);

                Assert.True(kits.HomeGoalkeeper.BackPanelColor.ContrastRatio(kits.HomeGoalkeeper.NumberColor) >= 4.5f);
                Assert.True(kits.AwayGoalkeeper.BackPanelColor.ContrastRatio(kits.AwayGoalkeeper.NumberColor) >= 4.5f);
            }
        }
    }

    [Fact]
    public void DeriveRecipe_SetsBackPanelGuard_OnMultiColorPatternsOnly()
    {
        var primary = new KitRgb(30, 80, 180);
        var secondary = new KitRgb(240, 242, 245);

        for (int clubId = 1; clubId <= 64; clubId++)
        {
            ClubKitRecipe r = ClubKitGenerator.DeriveRecipe(clubId, $"Club{clubId}", primary, secondary);
            bool expectedPanel = r.Pattern is
                KitPattern.VerticalStripes3 or
                KitPattern.VerticalStripes5 or
                KitPattern.HorizontalHoops or
                KitPattern.VerticalHalves or
                KitPattern.DiagonalSash;
            Assert.Equal(expectedPanel, r.UsesBackPanel);
        }
    }

    [Fact]
    public void AreOutfieldKitsClashing_RejectsDualGreenMatchups_RegardlessOfLuminanceOrHueSpread()
    {
        var forestGreen = new KitRgb(14, 72, 34);     // dark green (~141°)
        var limeGreen = new KitRgb(138, 224, 52);     // bright yellow-green (~90°)
        var yellowGreen = new KitRgb(166, 214, 34);   // yellow-green (~76°)
        var tealGreen = new KitRgb(20, 168, 128);     // teal-green (~164°)
        var white = new KitRgb(242, 244, 248);
        var charcoal = new KitRgb(26, 30, 36);

        Assert.True(ClubKitGenerator.IsGreenFamily(forestGreen));
        Assert.True(ClubKitGenerator.IsGreenFamily(limeGreen));
        Assert.True(ClubKitGenerator.IsGreenFamily(yellowGreen));
        Assert.True(ClubKitGenerator.IsGreenFamily(tealGreen));

        ClubKitRecipe forest = ClubKitGenerator.DeriveRecipe(301, "Forest FC", forestGreen, white);
        ClubKitRecipe lime = ClubKitGenerator.DeriveRecipe(302, "Lime Rovers", limeGreen, charcoal);
        Assert.True(ClubKitGenerator.AreOutfieldKitsClashing(forest, lime));

        ClubKitRecipe yellowG = ClubKitGenerator.DeriveRecipe(303, "Chartreuse United", yellowGreen, charcoal);
        ClubKitRecipe tealG = ClubKitGenerator.DeriveRecipe(304, "Teal Athletic", tealGreen, white);
        Assert.True(ClubKitGenerator.AreOutfieldKitsClashing(yellowG, tealG));

        // Auto resolution must switch away off green onto a non-green Change or Third strip.
        MatchKitAssignment resolved1 = ClubKitGenerator.ResolveMatchKits(
            301, "Forest FC", forestGreen, white,
            302, "Lime Rovers", limeGreen, charcoal);
        Assert.False(ClubKitGenerator.AreOutfieldKitsClashing(resolved1.HomeOutfield, resolved1.AwayOutfield));
        Assert.True(resolved1.AwayOutfield.IsChangeStrip);
        Assert.False(ClubKitGenerator.IsGreenFamily(resolved1.AwayOutfield.JerseyPrimary));

        MatchKitAssignment resolved2 = ClubKitGenerator.ResolveMatchKits(
            303, "Chartreuse United", yellowGreen, charcoal,
            304, "Teal Athletic", tealGreen, white);
        Assert.False(ClubKitGenerator.AreOutfieldKitsClashing(resolved2.HomeOutfield, resolved2.AwayOutfield));
        Assert.True(resolved2.AwayOutfield.IsChangeStrip);
        Assert.False(ClubKitGenerator.IsGreenFamily(resolved2.AwayOutfield.JerseyPrimary));
    }

    [Fact]
    public void AreOutfieldKitsClashing_DetectsInvertedHighCoverageStripedKits()
    {
        var green = new KitRgb(24, 138, 62);
        var white = new KitRgb(242, 244, 248);

        ClubKitRecipe greenWhiteStripes = ClubKitGenerator.DeriveRecipe(401, "Celtic Albion", green, white) with
        {
            Pattern = KitPattern.VerticalStripes3
        };
        ClubKitRecipe whiteGreenStripes = ClubKitGenerator.DeriveRecipe(402, "Albion Rovers", white, green) with
        {
            Pattern = KitPattern.HorizontalHoops
        };

        Assert.True(ClubKitGenerator.AreOutfieldKitsClashing(greenWhiteStripes, whiteGreenStripes));

        // Find two club IDs that naturally produce high-coverage patterns and confirm ResolveMatchKits resolves cleanly.
        int homeStripedId = -1;
        int awayStripedId = -1;
        for (int id = 1; id <= 100 && (homeStripedId < 0 || awayStripedId < 0); id++)
        {
            KitPattern p = ClubKitGenerator.DeriveRecipe(id, $"StripedClub{id}", green, white).Pattern;
            if (p is KitPattern.VerticalStripes3 or KitPattern.VerticalStripes5 or KitPattern.HorizontalHoops or KitPattern.VerticalHalves)
            {
                if (homeStripedId < 0) homeStripedId = id;
                else awayStripedId = id;
            }
        }

        Assert.True(homeStripedId > 0 && awayStripedId > 0);
        MatchKitAssignment resolved = ClubKitGenerator.ResolveMatchKits(
            homeStripedId, $"StripedClub{homeStripedId}", green, white,
            awayStripedId, $"StripedClub{awayStripedId}", white, green);
        Assert.False(ClubKitGenerator.AreOutfieldKitsClashing(resolved.HomeOutfield, resolved.AwayOutfield));
    }

    [Fact]
    public void ResolveMatchKits_HonoursAutoSingleManualAndDualManualSelections_WithClashFreeKeepers()
    {
        var red = new KitRgb(204, 26, 36);
        var white = new KitRgb(242, 244, 248);
        var blue = new KitRgb(26, 78, 198);
        var yellow = new KitRgb(242, 206, 36);

        ClubKitOptions homeOpts = ClubKitGenerator.DeriveClubKitOptions(501, "Redbridge", red, white);
        ClubKitOptions awayOpts = ClubKitGenerator.DeriveClubKitOptions(502, "Bluehaven", blue, yellow);

        // 1. Auto + Auto: distinct colours keep Home strips.
        MatchKitAssignment autoAuto = ClubKitGenerator.ResolveMatchKits(
            501, "Redbridge", red, white,
            502, "Bluehaven", blue, yellow,
            KitSelectionMode.Auto, KitSelectionMode.Auto);
        Assert.Equal(homeOpts.Home, autoAuto.HomeOutfield);
        Assert.Equal(awayOpts.Home, autoAuto.AwayOutfield);

        // 2. Manual Home (Change = white) + Auto Away (primary red/white vs white/red): Away auto-resolves off clash.
        MatchKitAssignment manualHomeAutoAway = ClubKitGenerator.ResolveMatchKits(
            501, "Redbridge", red, white,
            503, "Whitechapel", white, red,
            KitSelectionMode.Change, KitSelectionMode.Auto);
        Assert.Equal(homeOpts.Change, manualHomeAutoAway.HomeOutfield);
        Assert.False(ClubKitGenerator.AreOutfieldKitsClashing(
            manualHomeAutoAway.HomeOutfield, manualHomeAutoAway.AwayOutfield));

        // 3. Auto Home + Manual Away (Change = red against home red): Home auto-resolves off clash.
        MatchKitAssignment autoHomeManualAway = ClubKitGenerator.ResolveMatchKits(
            501, "Redbridge", red, white,
            503, "Whitechapel", white, red,
            KitSelectionMode.Auto, KitSelectionMode.Change);
        ClubKitOptions away503Opts = ClubKitGenerator.DeriveClubKitOptions(503, "Whitechapel", white, red);
        Assert.Equal(away503Opts.Change, autoHomeManualAway.AwayOutfield);
        Assert.False(ClubKitGenerator.AreOutfieldKitsClashing(
            autoHomeManualAway.HomeOutfield, autoHomeManualAway.AwayOutfield));

        // 4. Dual manual: both choices are honoured verbatim (even if clashing), while GKs stay clash-free and distinct.
        MatchKitAssignment dualManual = ClubKitGenerator.ResolveMatchKits(
            501, "Redbridge", red, white,
            503, "Whitechapel", white, red,
            KitSelectionMode.Home, KitSelectionMode.Change);
        Assert.Equal(homeOpts.Home, dualManual.HomeOutfield);
        Assert.Equal(away503Opts.Change, dualManual.AwayOutfield);
        Assert.True(dualManual.HomeGoalkeeper.IsGoalkeeper);
        Assert.True(dualManual.AwayGoalkeeper.IsGoalkeeper);
        Assert.NotEqual(dualManual.HomeGoalkeeper.JerseyPrimary, dualManual.AwayGoalkeeper.JerseyPrimary);
        Assert.True(dualManual.HomeGoalkeeper.BackPanelColor.ContrastRatio(dualManual.HomeGoalkeeper.NumberColor) >= 4.5f);
        Assert.True(dualManual.AwayGoalkeeper.BackPanelColor.ContrastRatio(dualManual.AwayGoalkeeper.NumberColor) >= 4.5f);

        // 5. Third strip manual selection matches DeriveClubKitOptions.Third.
        MatchKitAssignment thirdManual = ClubKitGenerator.ResolveMatchKits(
            501, "Redbridge", red, white,
            502, "Bluehaven", blue, yellow,
            KitSelectionMode.Third, KitSelectionMode.Third);
        Assert.Equal(homeOpts.Third, thirdManual.HomeOutfield);
        Assert.Equal(awayOpts.Third, thirdManual.AwayOutfield);
    }
}
