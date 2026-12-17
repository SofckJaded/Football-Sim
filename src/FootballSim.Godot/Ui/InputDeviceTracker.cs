using System;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Tracks the most recently used input device family (<see cref="InputDeviceFamily.KeyboardMouse"/>,
/// <see cref="InputDeviceFamily.Xbox"/>, or <see cref="InputDeviceFamily.PlayStation"/>) so footer
/// hint bars, tab rails, and HUD prompts update their glyphs live without flickering on stick jitter.
/// </summary>
public static class InputDeviceTracker
{
    /// <summary>Minimum analog axis deflection required to switch the active device to gamepad.</summary>
    public const float AxisSwitchThreshold = 0.25f;

    /// <summary>Minimum mouse delta (px) required to switch the active device back to keyboard/mouse.</summary>
    public const float MouseMoveSwitchThresholdPx = 6f;

    /// <summary>Currently active input device family.</summary>
    public static InputDeviceFamily ActiveDevice { get; private set; } = InputDeviceFamily.KeyboardMouse;

    /// <summary>Raised whenever <see cref="ActiveDevice"/> changes.</summary>
    public static event Action<InputDeviceFamily>? DeviceChanged;

    /// <summary>
    /// Inspects a Godot <see cref="InputEvent"/> and updates <see cref="ActiveDevice"/> when the event
    /// represents meaningful user input.
    /// </summary>
    public static void ProcessInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventKey key when key.Pressed && !key.Echo:
                SetDevice(InputDeviceFamily.KeyboardMouse);
                break;

            case InputEventMouseButton mouseButton when mouseButton.Pressed:
                SetDevice(InputDeviceFamily.KeyboardMouse);
                break;

            case InputEventMouseMotion mouseMotion when mouseMotion.Relative.Length() >= MouseMoveSwitchThresholdPx:
                SetDevice(InputDeviceFamily.KeyboardMouse);
                break;

            case InputEventJoypadButton joyButton when joyButton.Pressed:
                SetDevice(DetectGamepadFamily(joyButton.Device));
                break;

            case InputEventJoypadMotion joyMotion when MathF.Abs(joyMotion.AxisValue) >= AxisSwitchThreshold:
                SetDevice(DetectGamepadFamily(joyMotion.Device));
                break;
        }
    }

    /// <summary>Explicitly sets <see cref="ActiveDevice"/> and notifies listeners if it changed.</summary>
    public static void SetDevice(InputDeviceFamily device)
    {
        if (ActiveDevice == device)
        {
            return;
        }

        ActiveDevice = device;
        DeviceChanged?.Invoke(device);
    }

    /// <summary>
    /// Classifies a connected controller by its OS device name into PlayStation or Xbox glyph sets.
    /// </summary>
    public static InputDeviceFamily DetectGamepadFamily(int deviceId)
    {
        string name = Godot.Input.GetJoyName(deviceId) ?? string.Empty;
        return ClassifyGamepadName(name);
    }

    /// <summary>Pure name-to-family classifier (testable without a physical controller).</summary>
    public static InputDeviceFamily ClassifyGamepadName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return InputDeviceFamily.Xbox;
        }

        string lower = deviceName.ToLowerInvariant();
        if (lower.Contains("xbox", StringComparison.Ordinal) ||
            lower.Contains("xinput", StringComparison.Ordinal) ||
            lower.Contains("microsoft", StringComparison.Ordinal))
        {
            return InputDeviceFamily.Xbox;
        }

        if (lower.Contains("playstation", StringComparison.Ordinal) ||
            lower.Contains("dualshock", StringComparison.Ordinal) ||
            lower.Contains("dualsense", StringComparison.Ordinal) ||
            lower.Contains("sony", StringComparison.Ordinal) ||
            lower.Contains("ps4", StringComparison.Ordinal) ||
            lower.Contains("ps5", StringComparison.Ordinal) ||
            lower.Contains("ps3", StringComparison.Ordinal) ||
            lower.Equals("wireless controller", StringComparison.Ordinal))
        {
            return InputDeviceFamily.PlayStation;
        }

        return InputDeviceFamily.Xbox;
    }
}
