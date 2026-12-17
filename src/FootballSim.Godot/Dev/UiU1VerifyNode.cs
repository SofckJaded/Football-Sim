using System;
using System.Collections.Generic;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Headless verification check for Stage U1 (UiInputRouter autoload, InputDeviceTracker, UiFocusManager,
/// CycleSelector, TabRail, FooterHintBar, StatBar, ConfirmModal, right-stick scroll, and GameSettings
/// backward-compatible load/save round-trip). Run with:
/// <c>Godot.exe --headless --path src/FootballSim.Godot res://Dev/UiU1VerifyScene.tscn --quit-after 180</c>.
/// </summary>
public partial class UiU1VerifyNode : Node
{
    private int _failures;
    private int _phase;

    private Control? _root;
    private ScrollContainer? _scroll;
    private Button? _btnA;
    private Button? _btnB;
    private ConfirmModal? _modal;
    private int _confirmCount;
    private int _cancelCount;

    public override void _Ready()
    {
        Callable.From(RunSyncChecksAndSetupAsync).CallDeferred();
    }

    private void RunSyncChecksAndSetupAsync()
    {
        try
        {
            VerifyInputRouter();
            VerifyDeviceTracker();
            VerifyCycleSelector();
            VerifyTabRailAndFooter();
            VerifyStatBar();
            VerifySettingsRoundTrip();
            SetupFocusAndModalScene();
            _phase = 1;
        }
        catch (Exception ex)
        {
            GD.PrintErr($"U1_VERIFY EXCEPTION: {ex}");
            _failures++;
            Finish();
        }
    }

    public override void _Process(double delta)
    {
        if (_phase <= 0) return;

        try
        {
            switch (_phase)
            {
                case 1:
                    // Step 1: Verify initial focus on btnA, then open destructive modal.
                    Check(GetViewport().GuiGetFocusOwner() == _btnA, "Initial focus should be btnA");
                    _modal!.Open("Delete Save", "This cannot be undone.", "Delete", "Cancel", isDestructive: true);
                    Check(UiFocusManager.ModalDepth == 1, "ModalDepth should be 1 after Open");
                    _phase = 2;
                    break;

                case 2:
                    // Step 2: Deferred focus inside destructive modal must land on CancelButton.
                    Check(GetViewport().GuiGetFocusOwner() == _modal!.CancelButton,
                        $"Destructive ConfirmModal should focus CancelButton, got {GetViewport().GuiGetFocusOwner()?.Name}");

                    // Attempting to focus outside modal must be trapped back inside the modal.
                    _btnB!.GrabFocus();
                    Check(UiFocusManager.IsAllowedInActiveModal(GetViewport().GuiGetFocusOwner()),
                        "Focus escaped outside active modal");

                    // Cancel modal and expect focus restore on next frame.
                    _modal.Cancel();
                    Check(UiFocusManager.ModalDepth == 0, "ModalDepth should be 0 after Cancel");
                    Check(_cancelCount == 1, "Cancelled event should fire once");
                    _phase = 3;
                    break;

                case 3:
                    // Step 3: Prior focus (btnA) must be restored cleanly.
                    Check(GetViewport().GuiGetFocusOwner() == _btnA,
                        $"PopModal should restore btnA focus, got {GetViewport().GuiGetFocusOwner()?.Name}");

                    // Non-destructive modal should focus ConfirmButton by default.
                    _modal!.Open("Continue", "Proceed to match?", "Continue", "Back", isDestructive: false);
                    _phase = 4;
                    break;

                case 4:
                    Check(GetViewport().GuiGetFocusOwner() == _modal!.ConfirmButton,
                        $"Non-destructive ConfirmModal should focus ConfirmButton, got {GetViewport().GuiGetFocusOwner()?.Name}");
                    _modal.Confirm();
                    Check(_confirmCount == 1, "Confirmed event should fire once");
                    _phase = 5;
                    break;

                case 5:
                    // Step 5: Verify EnsureFocus recovery and ScrollContainer helper.
                    _btnA!.ReleaseFocus();
                    Check(GetViewport().GuiGetFocusOwner() is null, "Focus should be null after ReleaseFocus");
                    bool recovered = UiFocusManager.EnsureFocus(_root, immediate: true);
                    Check(recovered && GetViewport().GuiGetFocusOwner() is not null,
                        "EnsureFocus should recover from null focus");

                    ScrollContainer? host = UiFocusManager.ResolveScrollHost(GetViewport());
                    Check(host == _scroll, "ResolveScrollHost should find ancestor ScrollContainer");
                    UiFocusManager.ScrollTargetBy(_scroll!, 120f);
                    Check(_scroll!.ScrollVertical > 0, $"ScrollTargetBy should scroll vertically (got {_scroll.ScrollVertical})");

                    GD.Print("U1_VERIFY: Focus stack, modal containment, restore, EnsureFocus & scroll OK");
                    Finish();
                    break;
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"U1_VERIFY EXCEPTION (phase {_phase}): {ex}");
            _failures++;
            Finish();
        }
    }

    private void VerifyInputRouter()
    {
        Check(UiInputRouter.Instance is not null, "UiInputRouter autoload instance must exist");

        string[] requiredActions =
        {
            "ui_up", "ui_down", "ui_left", "ui_right", "ui_accept", "ui_cancel",
            "ui_page_up", "ui_page_down", UiInputRouter.ActionTabPrev,
            UiInputRouter.ActionTabNext, UiInputRouter.ActionPause
        };

        foreach (string action in requiredActions)
        {
            Check(InputMap.HasAction(action), $"Missing InputMap action '{action}'");
            var events = InputMap.ActionGetEvents(action);
            bool hasJoy = false;
            bool hasKey = false;
            foreach (InputEvent ev in events)
            {
                if (ev is InputEventJoypadButton or InputEventJoypadMotion) hasJoy = true;
                if (ev is InputEventKey) hasKey = true;
            }
            Check(hasKey && hasJoy, $"Action '{action}' must have both keyboard and joypad bindings");
        }

        // Verify FocusRing is outline-only and FocusRingHighContrast uses white border.
        Check(!UiTheme.FocusRing().DrawCenter, "FocusRing must have DrawCenter = false");
        Check(!UiTheme.FocusRingHighContrast().DrawCenter &&
              UiTheme.FocusRingHighContrast().BorderColor == UiPalette.TextPrimary,
            "FocusRingHighContrast must be outline-only white");

        GD.Print($"U1_VERIFY: UiInputRouter OK ({requiredActions.Length} actions verified)");
    }

    private void VerifyDeviceTracker()
    {
        InputDeviceTracker.SetDevice(InputDeviceFamily.KeyboardMouse);
        int changes = 0;
        Action<InputDeviceFamily> handler = _ => changes++;
        InputDeviceTracker.DeviceChanged += handler;

        try
        {
            // Stick jitter < 0.25f must be ignored.
            InputDeviceTracker.ProcessInput(new InputEventJoypadMotion { Axis = JoyAxis.LeftX, AxisValue = 0.12f });
            Check(InputDeviceTracker.ActiveDevice == InputDeviceFamily.KeyboardMouse && changes == 0,
                "Tiny stick jitter should not switch device");

            // Meaningful joypad press switches to gamepad.
            InputDeviceTracker.ProcessInput(new InputEventJoypadButton { ButtonIndex = JoyButton.A, Pressed = true });
            Check(InputDeviceTracker.ActiveDevice != InputDeviceFamily.KeyboardMouse && changes == 1,
                "Joypad button press should switch active device");

            // Classifier checks.
            Check(InputDeviceTracker.ClassifyGamepadName("DualSense Wireless Controller") == InputDeviceFamily.PlayStation,
                "DualSense should classify as PlayStation");
            Check(InputDeviceTracker.ClassifyGamepadName("Xbox Wireless Controller") == InputDeviceFamily.Xbox,
                "Xbox Wireless Controller should classify as Xbox");

            // Keyboard press switches back.
            InputDeviceTracker.ProcessInput(new InputEventKey { Keycode = Key.Enter, Pressed = true });
            Check(InputDeviceTracker.ActiveDevice == InputDeviceFamily.KeyboardMouse && changes == 2,
                "Keyboard press should switch back to KeyboardMouse");
        }
        finally
        {
            InputDeviceTracker.DeviceChanged -= handler;
        }

        GD.Print("U1_VERIFY: InputDeviceTracker OK");
    }

    private void VerifyCycleSelector()
    {
        var selector = new CycleSelector { Caption = "Half Length" };
        AddChild(selector);
        int changeCount = 0;
        int pickerCount = 0;
        selector.SelectedIndexChanged += _ => changeCount++;
        selector.PickerRequested += () => pickerCount++;

        selector.SetItems(new[] { "4 min", "6 min", "10 min" }, initialIndex: 0);
        Check(selector.SelectedIndex == 0 && selector.SelectedItem?.Label == "4 min", "Initial CycleSelector item");

        selector.SelectPrevious(); // wraps to 2
        Check(selector.SelectedIndex == 2 && changeCount == 1, "CycleSelector wrap-around previous");

        selector.SelectNext(); // wraps to 0
        Check(selector.SelectedIndex == 0 && changeCount == 2, "CycleSelector wrap-around next");

        selector.WrapAround = false;
        selector.SelectPrevious(); // stays at 0
        Check(selector.SelectedIndex == 0 && changeCount == 2, "CycleSelector non-wrap clamp");

        selector.Activate();
        Check(pickerCount == 1, "CycleSelector Activate should raise PickerRequested when subscribed");

        selector.QueueFree();
        GD.Print("U1_VERIFY: CycleSelector OK");
    }

    private void VerifyTabRailAndFooter()
    {
        var rail = new TabRail();
        AddChild(rail);
        int tabEvents = 0;
        rail.TabChanged += _ => tabEvents++;

        rail.SetTabs(new List<TabRailItem>
        {
            new("overview", "Overview", "home"),
            new("inbox", "Inbox", "mail", 3),
            new("table", "League", "table")
        });
        Check(rail.ActiveIndex == 0 && rail.ActiveTabId == "overview", "TabRail initial state");

        rail.SelectNext();
        Check(rail.ActiveIndex == 1 && rail.ActiveTabId == "inbox" && tabEvents == 1, "TabRail SelectNext");

        rail.SelectPrevious();
        rail.SelectPrevious(); // wraps to 2
        Check(rail.ActiveIndex == 2 && rail.ActiveTabId == "table", "TabRail wrap previous");

        rail.SetBadge(1, 12);

        var footer = new FooterHintBar();
        AddChild(footer);
        footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Back"),
            new FooterHintItem(InputPromptGlyph.TabNext, "Next Tab"));
        Check(footer.HintCount == 3, "FooterHintBar hint count");

        // Switch across all 3 device families to ensure live glyph swap never throws.
        InputDeviceTracker.SetDevice(InputDeviceFamily.Xbox);
        InputDeviceTracker.SetDevice(InputDeviceFamily.PlayStation);
        InputDeviceTracker.SetDevice(InputDeviceFamily.KeyboardMouse);

        rail.QueueFree();
        footer.QueueFree();
        GD.Print("U1_VERIFY: TabRail & FooterHintBar OK");
    }

    private void VerifyStatBar()
    {
        var bar = new StatBar { Title = "Familiarity", Segments = 5, ValueFormat = "0%" };
        AddChild(bar);

        bar.SetValue(25f, 100f);
        Check(MathF.Abs(bar.NormalizedValue - 0.25f) < 1e-4f, "StatBar low value");
        Check(bar.ResolveFillColor(bar.NormalizedValue) == UiPalette.SemanticDanger, "StatBar low color");

        bar.SetValue(55f, 100f);
        Check(bar.ResolveFillColor(bar.NormalizedValue) == UiPalette.SemanticWarn, "StatBar mid color");

        bar.SetValue(85f, 100f);
        Check(bar.ResolveFillColor(bar.NormalizedValue) == UiPalette.SemanticGood, "StatBar high color");

        bar.QueueFree();
        GD.Print("U1_VERIFY: StatBar OK");
    }

    private void VerifySettingsRoundTrip()
    {
        const string legacyPath = "user://u1_verify_legacy.cfg";
        const string roundTripPath = "user://u1_verify_roundtrip.cfg";

        // 1. Backward-compatible load of a v5 file without [ui] section.
        var legacy = new ConfigFile();
        legacy.SetValue("meta", "version", 5);
        legacy.SetValue("display", "width", 1600);
        legacy.SetValue("display", "height", 900);
        legacy.SetValue("match", "half_minutes", 6);
        legacy.SetValue("match", "debug_mode", true);
        legacy.SetValue("gamepad", GamepadAction.Shoot.ToString(), GamepadBinding.FromButton(JoyButton.Y).Serialize());
        Check(legacy.Save(legacyPath) == Error.Ok, "Save legacy v5 settings file");

        Check(GameSettings.LoadFrom(legacyPath), "LoadFrom legacy v5 file should succeed");
        Check(GameSettings.Resolution == new Vector2I(1600, 900), "Legacy resolution preserved");
        Check(GameSettings.ShowDeveloperTools == GameSettings.DefaultShowDeveloperTools, "Legacy ShowDeveloperTools default");
        Check(GameSettings.ShowPitchRadar == GameSettings.DefaultShowPitchRadar, "Legacy ShowPitchRadar default");
        Check(GameSettings.ShowFpsCounter == GameSettings.DefaultShowFpsCounter, "Legacy ShowFpsCounter default");
        Check(MathF.Abs(GameSettings.HudScale - GameSettings.DefaultHudScale) < 1e-4f, "Legacy HudScale default");
        Check(GameSettings.Gamepad.Get(GamepadAction.Shoot) == GamepadBinding.FromButton(JoyButton.Y),
            "Legacy v5 custom gamepad binding preserved");

        // 2. Enforce ShowDeveloperTools == false -> BuildMatchSetup().DebugMode forced false.
        GameSettings.SetDebugMode(true);
        GameSettings.SetShowDeveloperTools(false);
        GameSettings.SetShowPitchRadar(false);
        GameSettings.SetShowFpsCounter(false);
        GameSettings.SetHudScale(1.15f);
        Check(!GameSettings.BuildMatchSetup().DebugMode,
            "BuildMatchSetup().DebugMode must be false when ShowDeveloperTools is false");

        // 3. Save & reload round-trip.
        Check(GameSettings.SaveTo(roundTripPath) == Error.Ok, "SaveTo roundtrip file");
        GameSettings.SetShowDeveloperTools(true);
        GameSettings.SetShowPitchRadar(true);
        GameSettings.SetShowFpsCounter(true);
        GameSettings.SetHudScale(0.85f);

        Check(GameSettings.LoadFrom(roundTripPath), "LoadFrom roundtrip file");
        Check(!GameSettings.ShowDeveloperTools, "Roundtrip ShowDeveloperTools");
        Check(!GameSettings.ShowPitchRadar, "Roundtrip ShowPitchRadar");
        Check(!GameSettings.ShowFpsCounter, "Roundtrip ShowFpsCounter");
        Check(MathF.Abs(GameSettings.HudScale - 1.15f) < 1e-4f, "Roundtrip HudScale");

        // Clean up temp files.
        DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(legacyPath));
        DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(roundTripPath));

        GD.Print("U1_VERIFY: GameSettings legacy load, dev-toggle enforcement & round-trip OK");
    }

    private void SetupFocusAndModalScene()
    {
        UiFocusManager.Reset();

        _root = new Control();
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        UiTheme.ApplyTo(_root);
        AddChild(_root);

        _scroll = new ScrollContainer
        {
            Position = new Vector2(20f, 20f),
            Size = new Vector2(360f, 220f),
            CustomMinimumSize = new Vector2(360f, 220f)
        };
        _root.AddChild(_scroll);

        var content = new VBoxContainer { CustomMinimumSize = new Vector2(320f, 900f) };
        _scroll.AddChild(content);

        _btnA = new Button { Name = "BtnA", Text = "Button A", CustomMinimumSize = new Vector2(200f, 44f) };
        _btnB = new Button { Name = "BtnB", Text = "Button B", CustomMinimumSize = new Vector2(200f, 44f) };
        content.AddChild(_btnA);
        content.AddChild(_btnB);

        _modal = new ConfirmModal();
        _modal.Confirmed += () => _confirmCount++;
        _modal.Cancelled += () => _cancelCount++;
        _root.AddChild(_modal);

        UiFocusManager.SetPrimaryRoot(_root, _btnA);
        UiFocusManager.SetPrimaryScrollHost(_scroll);
        _btnA.GrabFocus();
    }

    private void Check(bool condition, string message)
    {
        if (!condition)
        {
            GD.PrintErr($"U1_VERIFY FAIL: {message}");
            _failures++;
        }
    }

    private void Finish()
    {
        _phase = 0;
        GD.Print(_failures == 0 ? "U1_VERIFY: ALL PASSED" : $"U1_VERIFY: FAILED ({_failures} errors)");
        GetTree().Quit(_failures == 0 ? 0 : 1);
    }
}
