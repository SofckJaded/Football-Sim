using System;
using System.Collections.Generic;
using FootballSim.GodotClient.Ui;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Headless verification check for Stage U0 (UI design system, fonts, SVG icons, 2D backdrop, and
/// procedural club crests). Run with:
/// <c>Godot.exe --headless --path src/FootballSim.Godot res://Dev/UiU0VerifyScene.tscn --quit-after 180</c>.
/// </summary>
public partial class UiU0VerifyNode : Node
{
    public override void _Ready()
    {
        Callable.From(RunVerification).CallDeferred();
    }

    private void RunVerification()
    {
        SceneTree tree = GetTree();
        int failures = 0;

        try
        {
            // 1. UiTheme + bundled fonts
            Theme theme = UiTheme.Default;
            if (theme is null || UiTheme.DisplayFont is null || UiTheme.DisplaySemiBold is null ||
                UiTheme.DisplayTabularFont is null || UiTheme.BodyFont is null ||
                UiTheme.BodyMedium is null || UiTheme.BodySemiBold is null ||
                UiTheme.BodyBold is null || UiTheme.BodyTabularFont is null)
            {
                GD.PrintErr("U0_VERIFY FAIL: UiTheme or one of its fonts is null.");
                failures++;
            }
            else if (UiTheme.DisplayFont == ThemeDB.FallbackFont || UiTheme.BodyFont == ThemeDB.FallbackFont)
            {
                GD.PrintErr("U0_VERIFY FAIL: Bundled fonts fell back to ThemeDB.FallbackFont.");
                failures++;
            }
            else
            {
                // Touch every stylebox factory
                _ = UiTheme.Card();
                _ = UiTheme.ElevatedCard();
                _ = UiTheme.ModalPanel();
                _ = UiTheme.FocusRing();
                _ = UiTheme.PrimaryButton();
                _ = UiTheme.SecondaryButton();
                _ = UiTheme.GhostButton();
                _ = UiTheme.DangerButton();
                _ = UiTheme.TabActive();
                _ = UiTheme.TabInactive();
                _ = UiTheme.PillBadge();
                _ = UiTheme.TableRowEven();
                _ = UiTheme.TableRowOdd();
                _ = UiTheme.TableRowHighlight();
                GD.Print("U0_VERIFY: UiTheme + 6 bundled fonts + 2 tabular variations + styleboxes OK");
            }

            // 2. UiIcons (all 26 icons + all prompt glyphs across 3 devices)
            int missingIcons = 0;
            foreach (string iconName in UiIcons.KnownIconNames)
            {
                if (!UiIcons.TryLoadIcon(iconName, out Texture2D? tex) || tex is null || tex.GetWidth() <= 0)
                {
                    GD.PrintErr($"U0_VERIFY FAIL: Missing or empty icon '{iconName}'.");
                    missingIcons++;
                }
            }

            int missingPrompts = 0;
            InputDeviceFamily[] devices = { InputDeviceFamily.KeyboardMouse, InputDeviceFamily.Xbox, InputDeviceFamily.PlayStation };
            InputPromptGlyph[] glyphs = Enum.GetValues<InputPromptGlyph>();
            foreach (InputDeviceFamily device in devices)
            {
                foreach (InputPromptGlyph glyph in glyphs)
                {
                    if (!UiIcons.TryLoadPrompt(glyph, device, out Texture2D? tex) || tex is null || tex.GetWidth() <= 0)
                    {
                        GD.PrintErr($"U0_VERIFY FAIL: Missing prompt glyph {device}/{glyph}.");
                        missingPrompts++;
                    }
                }
            }

            if (missingIcons == 0 && missingPrompts == 0)
            {
                GD.Print($"U0_VERIFY: UiIcons OK ({UiIcons.KnownIconNames.Length} icons, {devices.Length * glyphs.Length} device prompts)");
            }
            else
            {
                failures += missingIcons + missingPrompts;
            }

            // 3. BroadcastBackdrop instantiation
            var backdrop = new BroadcastBackdrop { DriftEnabled = false };
            AddChild(backdrop);
            backdrop.SetClubTint(UiPalette.AccentPrimary, UiPalette.AccentGold);
            backdrop.SetClubTint(null);
            GD.Print("U0_VERIFY: BroadcastBackdrop OK");

            // 4. All 108 default world clubs -> deterministic, distinct, contrast-safe crests
            if (!QuickMatchWorld.TryEnsureLoaded(out string worldError))
            {
                GD.PrintErr($"U0_VERIFY FAIL: QuickMatchWorld failed to load: {worldError}");
                failures++;
            }
            else
            {
                ClubCrestGenerator.ClearCache();
                int clubCount = 0;
                int contrastFailures = 0;
                var distinctRecipes = new HashSet<(CrestShieldShape, CrestPattern, CrestEmblem)>();
                var crestControl = new ClubCrestControl();
                AddChild(crestControl);

                foreach (QuickMatchDivisionEntry div in QuickMatchWorld.Divisions)
                {
                    foreach (QuickMatchClubEntry club in QuickMatchWorld.ClubsInTier(div.Tier))
                    {
                        clubCount++;
                        Color p = UiPalette.FromRgb(club.PrimaryColor);
                        Color s = UiPalette.FromRgb(club.SecondaryColor);
                        CrestRecipe r1 = ClubCrestGenerator.DeriveRecipe(club.ClubId, club.Name, club.ShortCode, p, s);
                        CrestRecipe r2 = ClubCrestGenerator.DeriveRecipe(club.ClubId, club.Name, club.ShortCode, p, s);
                        if (r1 != r2)
                        {
                            GD.PrintErr($"U0_VERIFY FAIL: Non-deterministic recipe for club {club.ClubId}.");
                            failures++;
                        }

                        if (UiPalette.ContrastRatio(r1.MonogramBg, r1.MonogramFg) < 4.5f)
                        {
                            contrastFailures++;
                        }

                        distinctRecipes.Add((r1.Shape, r1.Pattern, r1.Emblem));
                        ImageTexture tex = ClubCrestGenerator.GetCrest(club.ClubId, club.Name, club.ShortCode, p, s, 40);
                        if (tex is null || tex.GetWidth() != 40 || tex.GetHeight() != 40)
                        {
                            GD.PrintErr($"U0_VERIFY FAIL: Invalid crest texture for club {club.ClubId}.");
                            failures++;
                        }

                        if (clubCount == 1)
                        {
                            crestControl.SetClub(club, 72);
                        }
                    }
                }

                // Generic Home/Away crests
                ImageTexture genericHome = ClubCrestGenerator.GetGenericCrest(isAway: false, 40);
                ImageTexture genericAway = ClubCrestGenerator.GetGenericCrest(isAway: true, 40);
                if (genericHome is null || genericAway is null || ReferenceEquals(genericHome, genericAway))
                {
                    GD.PrintErr("U0_VERIFY FAIL: Generic crests invalid.");
                    failures++;
                }

                if (contrastFailures > 0 || clubCount < 108 || distinctRecipes.Count < 40)
                {
                    GD.PrintErr($"U0_VERIFY FAIL: clubs={clubCount} distinct={distinctRecipes.Count} contrastFailures={contrastFailures}");
                    failures++;
                }
                else
                {
                    GD.Print($"U0_VERIFY: 108-club crest pass OK (clubs={clubCount}, distinctLayouts={distinctRecipes.Count}, cache={ClubCrestGenerator.CacheCount})");
                }
            }

            // 5. Stress test across 2,000 synthetic club IDs with bounded LRU cache
            ClubCrestGenerator.ClearCache();
            int maxObservedCache = 0;
            for (int id = 1; id <= 2000; id++)
            {
                var p = Color.FromHsv((id * 0.6180339f) % 1f, 0.72f, 0.78f);
                var s = Color.FromHsv(((id * 0.6180339f) + 0.5f) % 1f, 0.45f, 0.94f);
                ImageTexture tex = ClubCrestGenerator.GetCrest(id, $"Synthetic FC {id}", $"S{id % 100:00}", p, s, 24);
                if (tex.GetWidth() != 24)
                {
                    failures++;
                    break;
                }
                int count = ClubCrestGenerator.CacheCount;
                if (count > maxObservedCache) maxObservedCache = count;
                if (count > ClubCrestGenerator.MaxCacheEntries)
                {
                    GD.PrintErr($"U0_VERIFY FAIL: Cache exceeded limit ({count} > {ClubCrestGenerator.MaxCacheEntries}).");
                    failures++;
                    break;
                }
            }

            GD.Print($"U0_VERIFY: 2,000-club stress test OK (maxCache={maxObservedCache}/{ClubCrestGenerator.MaxCacheEntries})");
            GD.Print(failures == 0 ? "U0_VERIFY: ALL PASSED" : $"U0_VERIFY: FAILED ({failures} errors)");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"U0_VERIFY EXCEPTION: {ex}");
            failures++;
        }
        finally
        {
            tree.Quit(failures == 0 ? 0 : 1);
        }
    }
}
