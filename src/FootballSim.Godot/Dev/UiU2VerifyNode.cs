using System;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Headless verification check for Stage U2 (Main Menu split layout, Practice &amp; Drills cards,
/// 3-tab Settings, 4-tab Controls &amp; Help, ShowDeveloperTools live toggle, zero OptionButtons,
/// gamepad/keyboard focus continuity, and BorderlessFullscreen persistence). Run with:
/// <c>Godot.exe --headless --path src/FootballSim.Godot res://Dev/UiU2VerifyScene.tscn --quit-after 240</c>.
/// </summary>
public partial class UiU2VerifyNode : Node
{
    private MainMenuNode? _menu;
    private int _phase;
    private int _failures;
    private bool _originalDevTools;
    private bool _originalBorderless;

    public override void _Ready()
    {
        GameSettings.Load();
        _originalDevTools = GameSettings.ShowDeveloperTools;
        _originalBorderless = GameSettings.BorderlessFullscreen;

        _menu = new MainMenuNode();
        AddChild(_menu);
        _phase = 1;
    }

    public override void _Process(double delta)
    {
        if (_phase <= 0 || _menu is null) return;

        try
        {
            switch (_phase)
            {
                case 1:
                    // Main Menu initial focus & dev tools visibility.
                    Check(_menu.CurrentPage == MainMenuNode.Page.Main, "Should start on Main page");
                    Check(GetViewport().GuiGetFocusOwner() is not null, "Main Menu should have initial focus");
                    Check(!HasAnyOptionButton(_menu), "Main Menu must contain zero OptionButtons");
                    Check(_menu.HasVisibleDebugScenarioButton == GameSettings.ShowDeveloperTools,
                        "Debug scenario button visibility must match GameSettings.ShowDeveloperTools");

                    // Open Practice & Drills.
                    _menu.ShowPractice();
                    _phase = 2;
                    break;

                case 2:
                    Check(_menu.CurrentPage == MainMenuNode.Page.Practice, "Should be on Practice page");
                    Check(GetViewport().GuiGetFocusOwner() is not null, "Practice page should have valid focus");
                    Check(!HasAnyOptionButton(_menu), "Practice page must contain zero OptionButtons");

                    // Open Settings (Display & HUD).
                    _menu.SwitchSettingsTab(MainMenuNode.SettingsTab.DisplayAndHud);
                    _phase = 3;
                    break;

                case 3:
                    Check(_menu.CurrentPage == MainMenuNode.Page.Settings, "Should be on Settings page");
                    Check(_menu.ActiveTabRail is not null && _menu.ActiveTabRail.TabCount == 3,
                        $"Settings TabRail should have 3 tabs, got {_menu.ActiveTabRail?.TabCount}");
                    Check(GetViewport().GuiGetFocusOwner() is not null, "Settings Display tab should have valid focus");
                    Check(!HasAnyOptionButton(_menu), "Settings Display tab must contain zero OptionButtons");

                    // Toggle ShowDeveloperTools OFF via the live CycleSelector.
                    Check(_menu.DeveloperToolsSelector is not null, "DeveloperToolsSelector must exist on Display & HUD tab");
                    _menu.DeveloperToolsSelector!.Select(0, notify: true);
                    Check(!GameSettings.ShowDeveloperTools, "ShowDeveloperTools should be false after selecting Off");

                    // Verify Main Menu hides Debug Scenarios immediately.
                    _menu.ShowMainMenu();
                    _phase = 4;
                    break;

                case 4:
                    Check(!_menu.HasVisibleDebugScenarioButton,
                        "Debug Scenarios button must be hidden immediately when ShowDeveloperTools is false");

                    // Verify Controls & Help hides Debug Shortcuts tab immediately (3 tabs).
                    _menu.ShowHelp();
                    _phase = 5;
                    break;

                case 5:
                    Check(_menu.CurrentPage == MainMenuNode.Page.Help, "Should be on Help page");
                    Check(_menu.ActiveTabRail is not null && _menu.ActiveTabRail.TabCount == 3,
                        $"Help TabRail should have 3 tabs when dev tools OFF, got {_menu.ActiveTabRail?.TabCount}");
                    Check(GetViewport().GuiGetFocusOwner() is not null, "Help page should have valid focus");

                    // Switch back to Settings and toggle ShowDeveloperTools ON.
                    _menu.SwitchSettingsTab(MainMenuNode.SettingsTab.DisplayAndHud);
                    _phase = 6;
                    break;

                case 6:
                    Check(_menu.DeveloperToolsSelector is not null, "DeveloperToolsSelector must exist");
                    _menu.DeveloperToolsSelector!.Select(1, notify: true);
                    Check(GameSettings.ShowDeveloperTools, "ShowDeveloperTools should be true after selecting On");

                    // Verify Main Menu restores Debug Scenarios immediately.
                    _menu.ShowMainMenu();
                    _phase = 7;
                    break;

                case 7:
                    Check(_menu.HasVisibleDebugScenarioButton,
                        "Debug Scenarios button must be restored immediately when ShowDeveloperTools is true");

                    // Verify Controls & Help restores Debug Shortcuts tab (4 tabs).
                    _menu.SwitchHelpTab(MainMenuNode.HelpTab.DebugShortcuts);
                    _phase = 8;
                    break;

                case 8:
                    Check(_menu.ActiveTabRail is not null && _menu.ActiveTabRail.TabCount == 4,
                        $"Help TabRail should have 4 tabs when dev tools ON, got {_menu.ActiveTabRail?.TabCount}");
                    Check(_menu.CurrentHelpTab == MainMenuNode.HelpTab.DebugShortcuts,
                        "Should be able to select DebugShortcuts tab when dev tools ON");
                    Check(GetViewport().GuiGetFocusOwner() is not null, "DebugShortcuts tab should have valid focus");

                    // Exercise live device switching on Help Gamepad tab + Scroll host.
                    InputDeviceTracker.SetDevice(InputDeviceFamily.PlayStation);
                    _menu.SwitchHelpTab(MainMenuNode.HelpTab.Gamepad);
                    _phase = 9;
                    break;

                case 9:
                    Check(GetViewport().GuiGetFocusOwner() is not null, "Help Gamepad tab should have valid focus");
                    ScrollContainer? helpScroll = UiFocusManager.ResolveScrollHost(GetViewport());
                    Check(helpScroll is not null, "Help page should register a primary ScrollContainer");

                    // Exercise Settings Keyboard & Gamepad tabs.
                    _menu.SwitchSettingsTab(MainMenuNode.SettingsTab.Keyboard);
                    _phase = 10;
                    break;

                case 10:
                    Check(GetViewport().GuiGetFocusOwner() is not null, "Settings Keyboard tab should have valid focus");
                    _menu.SwitchSettingsTab(MainMenuNode.SettingsTab.Gamepad);
                    _phase = 11;
                    break;

                case 11:
                    Check(GetViewport().GuiGetFocusOwner() is not null, "Settings Gamepad tab should have valid focus");

                    // Exercise Match Setup (zero OptionButtons, valid focus).
                    _menu.ShowMatchSetup();
                    _phase = 12;
                    break;

                case 12:
                    Check(_menu.CurrentPage == MainMenuNode.Page.MatchSetup, "Should be on MatchSetup page");
                    Check(GetViewport().GuiGetFocusOwner() is not null, "MatchSetup page should have valid focus");
                    Check(!HasAnyOptionButton(_menu), "MatchSetup page must contain zero OptionButtons");

                    VerifyBorderlessSettingRoundTrip();
                    Finish();
                    break;
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"U2_VERIFY EXCEPTION (phase {_phase}): {ex}");
            _failures++;
            Finish();
        }
    }

    private void VerifyBorderlessSettingRoundTrip()
    {
        const string tempPath = "user://u2_verify_settings.cfg";
        GameSettings.SetBorderlessFullscreen(true);
        Check(GameSettings.SaveTo(tempPath) == Error.Ok, "SaveTo temp settings file should succeed");

        GameSettings.SetBorderlessFullscreen(false);
        Check(GameSettings.LoadFrom(tempPath), "LoadFrom temp settings file should succeed");
        Check(GameSettings.BorderlessFullscreen, "BorderlessFullscreen should round-trip as true");

        // Restore original user settings state.
        GameSettings.SetShowDeveloperTools(_originalDevTools);
        GameSettings.SetBorderlessFullscreen(_originalBorderless);
        GameSettings.Save();

        if (FileAccess.FileExists(tempPath))
        {
            DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(tempPath));
        }

        GD.Print("U2_VERIFY: BorderlessFullscreen & settings round-trip OK");
    }

    private static bool HasAnyOptionButton(Node root)
    {
        foreach (Node child in root.GetChildren())
        {
            if (child is OptionButton) return true;
            if (HasAnyOptionButton(child)) return true;
        }
        return false;
    }

    private void Check(bool condition, string message)
    {
        if (!condition)
        {
            _failures++;
            GD.PrintErr($"U2_VERIFY FAIL: {message}");
        }
    }

    private void Finish()
    {
        _phase = 0;
        if (_failures == 0)
        {
            GD.Print("U2_VERIFY PASS: All Stage U2 checks succeeded.");
            GetTree().Quit(0);
        }
        else
        {
            GD.PrintErr($"U2_VERIFY FAILED with {_failures} error(s).");
            GetTree().Quit(1);
        }
    }
}
