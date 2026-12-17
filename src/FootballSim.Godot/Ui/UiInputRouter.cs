using System;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Global autoload singleton that registers standard keyboard + gamepad UI actions once at boot,
/// tracks the active input device family (<see cref="InputDeviceTracker"/>), enforces modal focus
/// containment (<see cref="UiFocusManager"/>), and drives smooth Right-Stick scrolling.
/// </summary>
public partial class UiInputRouter : Node
{
    public const string ActionTabPrev = "ui_tab_prev";
    public const string ActionTabNext = "ui_tab_next";
    public const string ActionPause = "ui_pause";

    private const float UiStickDeadzone = 0.45f;
    private const float UiStickReleaseDeadzone = 0.30f;
    private const float StickInitialRepeatDelay = 0.36f;
    private const float StickRepeatInterval = 0.13f;

    private static bool _actionsRegistered;

    private string? _heldStickAction;
    private float _stickRepeatTimer;

    /// <summary>Active autoload instance, or <c>null</c> before boot.</summary>
    public static UiInputRouter? Instance { get; private set; }

    public override void _EnterTree()
    {
        Instance = this;
        ProcessMode = ProcessModeEnum.Always;
        EnsureUiActionsRegistered();
    }

    public override void _ExitTree()
    {
        if (ReferenceEquals(Instance, this))
        {
            Instance = null;
        }
    }

    public override void _Ready()
    {
        Viewport? viewport = GetViewport();
        if (viewport is not null)
        {
            viewport.GuiFocusChanged += OnGuiFocusChanged;
        }
    }

    public override void _Input(InputEvent @event)
    {
        InputDeviceTracker.ProcessInput(@event);

        // If a gamepad or keyboard navigation press occurs while no control has focus, recover focus
        // immediately and consume the event so pressing A/Enter only restores focus rather than
        // accidentally activating the newly focused button.
        if (IsDirectionalOrAcceptEvent(@event))
        {
            Viewport? viewport = GetViewport();
            if (viewport is not null && viewport.GuiGetFocusOwner() is null)
            {
                if (UiFocusManager.EnsureFocus(immediate: true))
                {
                    viewport.SetInputAsHandled();
                }
            }
        }
    }

    public override void _Process(double delta)
    {
        Viewport? viewport = GetViewport();
        ProcessLeftStickNavigation(delta, viewport);
        UiFocusManager.ProcessRightStickScroll(delta, viewport);
    }

    /// <summary>
    /// Idempotently registers all standard Godot UI actions and custom tab/pause actions with full
    /// keyboard + gamepad (D-pad, A/B, LB/RB, Start) bindings across all connected controllers.
    /// Left Stick cardinal menu navigation with repeat is driven directly by <see cref="ProcessLeftStickNavigation"/>.
    /// </summary>
    public static void EnsureUiActionsRegistered()
    {
        if (_actionsRegistered)
        {
            return;
        }

        _actionsRegistered = true;

        // Standard directional navigation (keyboard arrows + D-pad across all devices).
        // Remove raw JoypadMotion events from ui_up/down/left/right so our cardinal Left-Stick
        // repeater handles deadzone, dominant-axis locking, and hold-to-repeat without double-firing.
        EnsureAction("ui_up", UiStickDeadzone);
        RemoveJoyAxisEvents("ui_up", JoyAxis.LeftY);
        AddKey("ui_up", Key.Up);
        AddJoyButton("ui_up", JoyButton.DpadUp);

        EnsureAction("ui_down", UiStickDeadzone);
        RemoveJoyAxisEvents("ui_down", JoyAxis.LeftY);
        AddKey("ui_down", Key.Down);
        AddJoyButton("ui_down", JoyButton.DpadDown);

        EnsureAction("ui_left", UiStickDeadzone);
        RemoveJoyAxisEvents("ui_left", JoyAxis.LeftX);
        AddKey("ui_left", Key.Left);
        AddJoyButton("ui_left", JoyButton.DpadLeft);

        EnsureAction("ui_right", UiStickDeadzone);
        RemoveJoyAxisEvents("ui_right", JoyAxis.LeftX);
        AddKey("ui_right", Key.Right);
        AddJoyButton("ui_right", JoyButton.DpadRight);

        // Accept / Cancel.
        EnsureAction("ui_accept", 0.5f);
        AddKey("ui_accept", Key.Enter);
        AddKey("ui_accept", Key.KpEnter);
        AddKey("ui_accept", Key.Space);
        AddJoyButton("ui_accept", JoyButton.A);

        EnsureAction("ui_cancel", 0.5f);
        AddKey("ui_cancel", Key.Escape);
        AddJoyButton("ui_cancel", JoyButton.B);

        // Page navigation & shoulder tabs.
        EnsureAction("ui_page_up", 0.5f);
        AddKey("ui_page_up", Key.Pageup);
        AddJoyButton("ui_page_up", JoyButton.LeftShoulder);

        EnsureAction("ui_page_down", 0.5f);
        AddKey("ui_page_down", Key.Pagedown);
        AddJoyButton("ui_page_down", JoyButton.RightShoulder);

        EnsureAction(ActionTabPrev, 0.5f);
        AddKey(ActionTabPrev, Key.Q);
        AddJoyButton(ActionTabPrev, JoyButton.LeftShoulder);

        EnsureAction(ActionTabNext, 0.5f);
        AddKey(ActionTabNext, Key.E);
        AddJoyButton(ActionTabNext, JoyButton.RightShoulder);

        // Pause (Escape / Start).
        EnsureAction(ActionPause, 0.5f);
        AddKey(ActionPause, Key.Escape);
        AddJoyButton(ActionPause, JoyButton.Start);
    }

    private void OnGuiFocusChanged(Control? newOwner)
    {
        if (UiFocusManager.ModalDepth > 0 && !UiFocusManager.IsAllowedInActiveModal(newOwner))
        {
            UiFocusManager.EnforceModalContainment(GetViewport());
            return;
        }

        if (newOwner is not null)
        {
            UiFocusManager.EnsureControlVisibleInScroll(newOwner);
        }
    }

    private void ProcessLeftStickNavigation(double delta, Viewport? viewport)
    {
        if (viewport is null || delta <= 0.0)
        {
            _heldStickAction = null;
            return;
        }

        // Only drive Left Stick menu navigation when a UI scope or focus owner is active
        // (never during unpaused 3D match/training gameplay).
        Control? focusOwner = viewport.GuiGetFocusOwner();
        if (focusOwner is null && !UiFocusManager.HasActiveScope)
        {
            _heldStickAction = null;
            return;
        }

        Godot.Collections.Array<int> pads = Godot.Input.GetConnectedJoypads();
        if (pads.Count == 0)
        {
            _heldStickAction = null;
            return;
        }

        float bestX = 0f;
        float bestY = 0f;
        float bestMagSq = 0f;
        for (int i = 0; i < pads.Count; i++)
        {
            int padId = pads[i];
            float x = Godot.Input.GetJoyAxis(padId, JoyAxis.LeftX);
            float y = Godot.Input.GetJoyAxis(padId, JoyAxis.LeftY);
            float magSq = x * x + y * y;
            if (magSq > bestMagSq)
            {
                bestMagSq = magSq;
                bestX = x;
                bestY = y;
            }
        }

        float threshold = _heldStickAction is not null ? UiStickReleaseDeadzone : UiStickDeadzone;
        float absX = MathF.Abs(bestX);
        float absY = MathF.Abs(bestY);
        if (absX < threshold && absY < threshold)
        {
            _heldStickAction = null;
            _stickRepeatTimer = 0f;
            return;
        }

        // Cardinal dominant-axis lock prevents slight diagonals from accidentally cycling selectors.
        string action = absY >= absX
            ? (bestY < 0f ? "ui_up" : "ui_down")
            : (bestX < 0f ? "ui_left" : "ui_right");

        if (!string.Equals(action, _heldStickAction, StringComparison.Ordinal))
        {
            _heldStickAction = action;
            _stickRepeatTimer = StickInitialRepeatDelay;
            DispatchStickNavigation(viewport, action);
            return;
        }

        _stickRepeatTimer -= (float)delta;
        if (_stickRepeatTimer <= 0f)
        {
            _stickRepeatTimer = StickRepeatInterval;
            DispatchStickNavigation(viewport, action);
        }
    }

    private static void DispatchStickNavigation(Viewport viewport, string action)
    {
        if (viewport.GuiGetFocusOwner() is null)
        {
            UiFocusManager.EnsureFocus(immediate: true);
            return;
        }

        // Emit a clean press + release pair so Godot GUI navigation, CycleSelector, and HSlider
        // respond identically to D-pad taps without leaving Input.IsActionPressed stuck true.
        Godot.Input.ParseInputEvent(new InputEventAction
        {
            Action = action,
            Pressed = true,
            Strength = 1f
        });
        Godot.Input.ParseInputEvent(new InputEventAction
        {
            Action = action,
            Pressed = false,
            Strength = 0f
        });
    }

    private static bool IsDirectionalOrAcceptEvent(InputEvent @event)
    {
        if (@event is InputEventJoypadButton joy && joy.Pressed)
        {
            return joy.ButtonIndex is JoyButton.DpadUp or JoyButton.DpadDown or
                JoyButton.DpadLeft or JoyButton.DpadRight or JoyButton.A;
        }

        if (@event is InputEventJoypadMotion motion &&
            motion.Axis is JoyAxis.LeftX or JoyAxis.LeftY &&
            MathF.Abs(motion.AxisValue) >= UiStickDeadzone)
        {
            return true;
        }

        if (@event is InputEventKey key && key.Pressed && !key.Echo)
        {
            return key.Keycode is Key.Up or Key.Down or Key.Left or Key.Right or Key.Tab;
        }

        return false;
    }

    private static void EnsureAction(string action, float deadzone)
    {
        if (!InputMap.HasAction(action))
        {
            InputMap.AddAction(action, deadzone);
        }
        else
        {
            InputMap.ActionSetDeadzone(action, deadzone);
        }
    }

    private static void AddKey(string action, Key key)
    {
        foreach (InputEvent existing in InputMap.ActionGetEvents(action))
        {
            if (existing is InputEventKey k && k.Keycode == key)
            {
                return;
            }
        }

        InputMap.ActionAddEvent(action, new InputEventKey { Keycode = key });
    }

    private static void AddJoyButton(string action, JoyButton button)
    {
        foreach (InputEvent existing in InputMap.ActionGetEvents(action))
        {
            if (existing is InputEventJoypadButton b && b.ButtonIndex == button)
            {
                b.Device = -1;
                return;
            }
        }

        InputMap.ActionAddEvent(action, new InputEventJoypadButton
        {
            Device = -1,
            ButtonIndex = button
        });
    }

    private static void RemoveJoyAxisEvents(string action, JoyAxis axis)
    {
        if (!InputMap.HasAction(action)) return;

        var existing = InputMap.ActionGetEvents(action);
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i] is InputEventJoypadMotion m && m.Axis == axis)
            {
                InputMap.ActionEraseEvent(action, m);
            }
        }
    }
}
