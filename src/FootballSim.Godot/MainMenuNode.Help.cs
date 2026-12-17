using System;
using System.Collections.Generic;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Stage U2 Controls &amp; Help page: <see cref="TabRail"/> with <c>Gamepad</c>, <c>Keyboard</c>,
/// <c>Match Guide</c>, and conditional <c>Debug Shortcuts</c> (visible only when
/// <see cref="GameSettings.ShowDeveloperTools"/> is true). Renders two-column visual binding cards
/// with SVG glyphs and supports smooth Right-Stick and D-pad scrolling.
/// </summary>
public partial class MainMenuNode
{
    private readonly record struct HelpBindingEntry(
        string Action,
        string InputLabel,
        Texture2D? Glyph = null);

    internal void OpenHelp()
    {
        _helpTab = InputDeviceTracker.ActiveDevice != InputDeviceFamily.KeyboardMouse || GamepadBindings.PrimaryDeviceId >= 0
            ? HelpTab.Gamepad
            : HelpTab.Keyboard;
        ShowHelp();
    }

    internal void ShowHelp()
    {
        CloseCaptureOverlaySilent();
        _backdrop.SetClubTint(null);

        // If developer tools were turned off, never stay on the hidden Debug Shortcuts tab.
        if (!GameSettings.ShowDeveloperTools && _helpTab == HelpTab.DebugShortcuts)
        {
            _helpTab = HelpTab.MatchGuide;
        }

        BeginPage(
            Page.Help,
            new FooterHintItem(InputPromptGlyph.TabPrev, "Prev Tab"),
            new FooterHintItem(InputPromptGlyph.TabNext, "Next Tab"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Back"));

        AddSubPageHeader(
            "CONTROLS & HELP",
            "Live reference reflecting your current bindings. Rebind any key or button in Settings.",
            ShowMainMenu);

        var tabs = new List<TabRailItem>
        {
            new("gamepad", "Gamepad", "play"),
            new("keyboard", "Keyboard", "contract"),
            new("match", "Match Guide", "ball")
        };
        if (GameSettings.ShowDeveloperTools)
        {
            tabs.Add(new TabRailItem("debug", "Debug Shortcuts", "wrench"));
        }

        int activeIndex = Math.Clamp((int)_helpTab, 0, tabs.Count - 1);
        var tabRail = new TabRail();
        tabRail.SetTabs(tabs, activeIndex);
        tabRail.TabChanged += index =>
        {
            _helpTab = (HelpTab)Math.Clamp(index, 0, tabs.Count - 1);
            ShowHelp();
        };
        _pageHost.AddChild(tabRail);
        _activeTabRail = tabRail;

        var scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        _pageHost.AddChild(scroll);
        UiFocusManager.SetPrimaryScrollHost(scroll);

        var content = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        content.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        scroll.AddChild(content);

        Control? firstSectionFocus = _helpTab switch
        {
            HelpTab.Gamepad => BuildGamepadHelp(content),
            HelpTab.Keyboard => BuildKeyboardHelp(content),
            HelpTab.MatchGuide => BuildMatchGuideHelp(content),
            HelpTab.DebugShortcuts => BuildDebugShortcutsHelp(content),
            _ => BuildGamepadHelp(content)
        };

        RegisterPageFocus(firstSectionFocus);
    }

    internal void SwitchHelpTab(HelpTab tab)
    {
        _helpTab = tab;
        ShowHelp();
    }

    // -------------------------------------------------------------------------
    // Tab 1 — Gamepad
    // -------------------------------------------------------------------------

    private Control? BuildGamepadHelp(VBoxContainer host)
    {
        InputDeviceFamily device = InputDeviceTracker.ActiveDevice == InputDeviceFamily.PlayStation
            ? InputDeviceFamily.PlayStation
            : InputDeviceFamily.Xbox;

        GamepadBindings pad = GameSettings.Gamepad;
        string L(GamepadAction a) => FormatGamepadBindingLabel(pad.Get(a), device);
        Texture2D? G(GamepadAction a) => TryGetGamepadBindingGlyph(pad.Get(a), device);
        Texture2D dpadGlyph = UiIcons.GetPrompt(InputPromptGlyph.Navigate, device);
        Texture2D rsGlyph = UiIcons.GetPrompt(InputPromptGlyph.Scroll, device);

        string pass = L(GamepadAction.Pass);
        string through = L(GamepadAction.ThroughPass);
        string cross = L(GamepadAction.Cross);
        string shoot = L(GamepadAction.Shoot);
        string tackle = L(GamepadAction.Tackle);
        string sprint = L(GamepadAction.Sprint);
        string shield = L(GamepadAction.Shield);
        string finesse = L(GamepadAction.CloseControl);
        string trigger = L(GamepadAction.HighModifier);
        string chip = L(GamepadAction.ChipShot);
        string chipCombo = string.Equals(chip, trigger, StringComparison.Ordinal)
            ? $"{trigger} + {shoot}"
            : $"{trigger} / {chip} + {shoot}";

        Control first = AddHelpSectionCard(host, "MOVEMENT & DRIBBLING", new HelpBindingEntry[]
        {
            new("Move / Aim", "Left Stick / D-Pad", dpadGlyph),
            new("Sprint", $"Hold {sprint}", G(GamepadAction.Sprint)),
            new("Knock-On (burst into space)", $"Double-tap {sprint} or RS Fwd", rsGlyph),
            new("Close Control Dribble", $"Hold {finesse}", G(GamepadAction.CloseControl)),
            new("Shield Ball", $"Hold {shield}", G(GamepadAction.Shield)),
            new("Body Feint", "RS Left / Right (steer LS to exit)", rsGlyph),
            new("Drag-Back / Cut-Back", "RS Back", rsGlyph),
            new("Fake Shot / Fake Cross", $"Tap {pass} while charging {shoot} / {cross}", G(GamepadAction.Pass))
        });

        AddHelpSectionCard(host, "PASSING & CROSSING", new HelpBindingEntry[]
        {
            new("Ground Pass", pass, G(GamepadAction.Pass)),
            new("Driven Ground Pass", $"{finesse} + {pass}", G(GamepadAction.Pass)),
            new("Give-and-Go (One-Two)", $"{trigger} + {pass}", G(GamepadAction.HighModifier)),
            new("Through Pass", through, G(GamepadAction.ThroughPass)),
            new("Lobbed Through Pass", $"{trigger} + {through}", G(GamepadAction.ThroughPass)),
            new("Threaded Through Pass", $"{finesse} + {through}", G(GamepadAction.ThroughPass)),
            new("Cross (on ball)", cross, G(GamepadAction.Cross)),
            new("Early / Lofted Cross", $"{trigger} + {cross}", G(GamepadAction.Cross)),
            new("Low / Driven Cross", $"{finesse} + {cross}", G(GamepadAction.Cross))
        });

        AddHelpSectionCard(host, "SHOOTING", new HelpBindingEntry[]
        {
            new("Normal Shot", $"{shoot} (hold to charge)", G(GamepadAction.Shoot)),
            new("Finesse (Curled) Shot", $"{finesse} + {shoot}", G(GamepadAction.CloseControl)),
            new("Chip Shot", chipCombo, G(GamepadAction.ChipShot)),
            new("Trivela (Outside-Foot) Shot", $"{shield} + {shoot}", G(GamepadAction.Shield)),
            new("Jump Header", "Any kick button on high ball", G(GamepadAction.Shoot))
        });

        AddHelpSectionCard(host, "TEAMMATES & DEFENDING", new HelpBindingEntry[]
        {
            new("Send Teammate on Run", $"Quick tap {trigger} (on ball)", G(GamepadAction.HighModifier)),
            new("Call Teammate Short", $"Quick tap {finesse} (on ball)", G(GamepadAction.CloseControl)),
            new("Call for Pass (off ball)", $"{pass} or {through}", G(GamepadAction.Pass)),
            new("Standing Tackle (off ball)", tackle, G(GamepadAction.Tackle)),
            new("Jockey", $"Hold {shield}", G(GamepadAction.Shield)),
            new("Running Jockey", $"Hold {shield} + {sprint}", G(GamepadAction.Shield))
        });

        return first;
    }

    // -------------------------------------------------------------------------
    // Tab 2 — Keyboard
    // -------------------------------------------------------------------------

    private Control? BuildKeyboardHelp(VBoxContainer host)
    {
        ControlBindings kb = GameSettings.Controls;
        string K(ControlAction a) => ControlBindings.KeyName(kb.Get(a));
        Texture2D arrowsGlyph = UiIcons.GetPrompt(InputPromptGlyph.Navigate, InputDeviceFamily.KeyboardMouse);
        Texture2D mouseGlyph = UiIcons.GetPrompt(InputPromptGlyph.Mouse, InputDeviceFamily.KeyboardMouse);
        Texture2D spaceGlyph = UiIcons.GetPrompt(InputPromptGlyph.Space, InputDeviceFamily.KeyboardMouse);

        string move = $"{K(ControlAction.MoveUp)}/{K(ControlAction.MoveLeft)}/{K(ControlAction.MoveDown)}/{K(ControlAction.MoveRight)} or Arrows";
        string sprint = K(ControlAction.Sprint);
        string pass = K(ControlAction.Pass);
        string through = K(ControlAction.ThroughPass);
        string cross = K(ControlAction.Cross);
        string shoot = K(ControlAction.Shoot);
        string chip = K(ControlAction.ChipShot);
        string tackle = K(ControlAction.Tackle);
        string shield = K(ControlAction.Shield);
        string finesse = K(ControlAction.CloseControl);
        string feint = K(ControlAction.Feint);
        string trigger = K(ControlAction.HighModifier);

        Control first = AddHelpSectionCard(host, "MOVEMENT & DRIBBLING", new HelpBindingEntry[]
        {
            new("Move", move, arrowsGlyph),
            new("Aim", "Move direction or Mouse cursor", mouseGlyph),
            new("Sprint", $"Hold {sprint}"),
            new("Knock-On (burst into space)", $"Double-tap {sprint} or {feint} + {sprint} + Fwd"),
            new("Close Control Dribble", $"Hold {finesse}"),
            new("Shield Ball", $"Hold {shield}"),
            new("Body Feint", $"{feint} + Side (neutral {feint} = auto)"),
            new("Drag-Back / Cut-Back", $"{feint} + Back"),
            new("Fake Shot / Fake Cross", $"Tap {pass} / {feint} while charging {shoot} / {cross}")
        });

        AddHelpSectionCard(host, "PASSING & CROSSING", new HelpBindingEntry[]
        {
            new("Ground Pass", $"{pass} / Left Click", kb.Get(ControlAction.Pass) == Key.Space ? spaceGlyph : mouseGlyph),
            new("Driven Ground Pass", $"{finesse} + {pass}"),
            new("Give-and-Go (One-Two)", $"{trigger} / Alt + {pass}"),
            new("Through Pass", through),
            new("Lobbed Through Pass", $"{trigger} / Alt + {through}"),
            new("Threaded Through Pass", $"{finesse} + {through}"),
            new("Cross", cross),
            new("Early / Lofted Cross", $"{trigger} / Alt + {cross}"),
            new("Low / Driven Cross", $"{finesse} + {cross}")
        });

        AddHelpSectionCard(host, "SHOOTING", new HelpBindingEntry[]
        {
            new("Normal Shot", $"{shoot} / Right Click (hold to charge)", mouseGlyph),
            new("Finesse (Curled) Shot", $"{finesse} + {shoot}"),
            new("Chip Shot", $"{trigger} / Alt / {chip} + {shoot}"),
            new("Trivela (Outside-Foot) Shot", $"{shield} + {shoot}"),
            new("Jump Header", "Any kick key on high ball")
        });

        AddHelpSectionCard(host, "TEAMMATES & DEFENDING", new HelpBindingEntry[]
        {
            new("Send Teammate on Run", $"Quick tap {trigger} / Alt (on ball)"),
            new("Call Teammate Short", $"Quick tap {finesse} (on ball)"),
            new("Call for Pass (off ball)", $"{pass} / {through} / Left Click", mouseGlyph),
            new("Standing Tackle", tackle),
            new("Jockey", $"Hold {shield}"),
            new("Running Jockey", $"Hold {shield} + {sprint}")
        });

        return first;
    }

    // -------------------------------------------------------------------------
    // Tab 3 — Match Guide
    // -------------------------------------------------------------------------

    private Control? BuildMatchGuideHelp(VBoxContainer host)
    {
        InputDeviceFamily device = InputDeviceTracker.ActiveDevice;
        Control first = AddHelpSectionCard(host, "CAMERA & MENUS", new HelpBindingEntry[]
        {
            new("Camera Zoom In / Out", "Mouse Wheel or = / -", UiIcons.GetPrompt(InputPromptGlyph.Mouse, InputDeviceFamily.KeyboardMouse)),
            new("Pause Match", device == InputDeviceFamily.KeyboardMouse ? "Esc" : "Start / Options", UiIcons.GetPrompt(InputPromptGlyph.Pause, device)),
            new("Menu Confirm", device == InputDeviceFamily.KeyboardMouse ? "Enter / Space" : "A / Cross", UiIcons.GetPrompt(InputPromptGlyph.Accept, device)),
            new("Menu Back", device == InputDeviceFamily.KeyboardMouse ? "Esc" : "B / Circle", UiIcons.GetPrompt(InputPromptGlyph.Cancel, device)),
            new("Switch Tabs", device == InputDeviceFamily.KeyboardMouse ? "Q / E" : "LB / RB (L1 / R1)", UiIcons.GetPrompt(InputPromptGlyph.TabNext, device)),
            new("Scroll Lists", device == InputDeviceFamily.KeyboardMouse ? "Mouse Wheel / Arrows" : "Right Stick Up / Down", UiIcons.GetPrompt(InputPromptGlyph.Scroll, device))
        });

        AddHelpSectionCard(host, "MATCHPLAY TIPS", new HelpBindingEntry[]
        {
            new("Power Charge", "Hold Pass, Cross, or Shoot longer for higher power & loft"),
            new("First-Time Touch", "Tap pass or shoot just before the ball arrives for instant release"),
            new("Off-Ball Positioning", "Hold your tactical lane and call for a pass when a lane opens"),
            new("Stamina Management", "Release Sprint when unpressed to preserve burst speed late in the half")
        });

        return first;
    }

    // -------------------------------------------------------------------------
    // Tab 4 — Debug Shortcuts (Only when GameSettings.ShowDeveloperTools == true)
    // -------------------------------------------------------------------------

    private Control? BuildDebugShortcutsHelp(VBoxContainer host)
    {
        Control first = AddHelpSectionCard(host, "AI DEBUG OVERLAY", new HelpBindingEntry[]
        {
            new("Toggle AI Debug Overlay", "F5"),
            new("Playback Speed (Slow / Pause / Fast)", "F1 / F2 / F3"),
            new("Switch Inspected Team", "F4"),
            new("Toggle Decision Rays", "F6"),
            new("Toggle Off-Ball Jobs", "F7"),
            new("Toggle Spatial Territory Grid", "F8"),
            new("Inspect Player", "Left Click on player", UiIcons.GetPrompt(InputPromptGlyph.Mouse, InputDeviceFamily.KeyboardMouse))
        });

        AddHelpSectionCard(host, "DEBUG SCENARIOS", new HelpBindingEntry[]
        {
            new("Reset Current Scenario", "F9"),
            new("Next Scenario Variant", "F10"),
            new("Save Scenario Report", "F11")
        });

        return first;
    }

    // -------------------------------------------------------------------------
    // Visual Two-Column Binding Card Builder
    // -------------------------------------------------------------------------

    private static Control AddHelpSectionCard(
        VBoxContainer host,
        string sectionTitle,
        IReadOnlyList<HelpBindingEntry> entries)
    {
        var card = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.All
        };
        card.AddThemeStyleboxOverride("panel", UiTheme.Card());
        host.AddChild(card);

        var stack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        card.AddChild(stack);

        var header = new Label { Text = sectionTitle };
        UiTheme.ApplyDisplayFont(header, 19);
        header.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        stack.AddChild(header);

        var grid = new GridContainer
        {
            Columns = 2,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        grid.AddThemeConstantOverride("h_separation", UiPalette.SpaceMd);
        grid.AddThemeConstantOverride("v_separation", UiPalette.SpaceXs + 2);
        stack.AddChild(grid);

        for (int i = 0; i < entries.Count; i++)
        {
            HelpBindingEntry entry = entries[i];
            var rowPanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            rowPanel.AddThemeStyleboxOverride("panel", (i / 2) % 2 == 0 ? UiTheme.TableRowEven() : UiTheme.TableRowOdd());
            grid.AddChild(rowPanel);

            var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
            rowPanel.AddChild(row);

            var actionLabel = new Label
            {
                Text = entry.Action,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center,
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            actionLabel.AddThemeFontOverride("font", UiTheme.BodyMedium);
            actionLabel.AddThemeFontSizeOverride("font_size", 13);
            actionLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
            row.AddChild(actionLabel);

            var badgeContainer = new PanelContainer
            {
                SizeFlagsVertical = SizeFlags.ShrinkCenter
            };
            badgeContainer.AddThemeStyleboxOverride(
                "panel",
                UiTheme.PillBadge(UiPalette.SurfaceElevated, UiPalette.BorderStrong));
            row.AddChild(badgeContainer);

            var badgeRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
            badgeRow.AddThemeConstantOverride("separation", 5);
            badgeContainer.AddChild(badgeRow);

            if (entry.Glyph is not null)
            {
                var glyphRect = new TextureRect
                {
                    Texture = entry.Glyph,
                    CustomMinimumSize = UiIcons.ComputePromptDisplaySize(entry.Glyph, targetHeight: 15f),
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    TextureFilter = TextureFilterEnum.LinearWithMipmaps,
                    SizeFlagsVertical = SizeFlags.ShrinkCenter,
                    Modulate = UiPalette.TextPrimary,
                    MouseFilter = MouseFilterEnum.Ignore
                };
                badgeRow.AddChild(glyphRect);
            }

            var inputLabel = new Label
            {
                Text = entry.InputLabel,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            inputLabel.AddThemeFontOverride("font", UiTheme.BodySemiBold);
            inputLabel.AddThemeFontSizeOverride("font_size", 12);
            inputLabel.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
            badgeRow.AddChild(inputLabel);
        }

        return card;
    }
}
