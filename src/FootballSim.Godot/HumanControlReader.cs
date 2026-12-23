using System;
using Godot;
using FootballSim.Core;
using FootballSim.Input;

namespace FootballSim.GodotClient;

/// <summary>
/// Reads the live keyboard / mouse / gamepad state into a <see cref="HumanInputController"/>.
/// Shared by the match and the training scene so both honour the Settings key bindings.
/// </summary>
public sealed class HumanControlReader
{
    // Priority when more than one kick button is held: one charge at a time (audit F16).
    private static readonly (ControlAction Action, GamepadAction PadAction, KickIntentType Intent)[] KickButtons =
    {
        (ControlAction.Pass, GamepadAction.Pass, KickIntentType.GroundPass),
        (ControlAction.ThroughPass, GamepadAction.ThroughPass, KickIntentType.ThroughPass),
        (ControlAction.Cross, GamepadAction.Cross, KickIntentType.Cross),
        (ControlAction.Shoot, GamepadAction.Shoot, KickIntentType.Shot)
    };

    private bool _prevTackle;
    private bool _prevFeint;
    private bool _prevPass;
    private bool _prevSprint;
    private bool _prevTriggerMod;
    private bool _prevFinesseMod;
    private float _triggerHoldSeconds;
    private float _finesseHoldSeconds;
    private bool _triggerUsedWithKick;
    private bool _finesseUsedWithKick;
    private float _sprintDoubleTapWindow;
    private bool _rightStickArmed = true;
    private bool _suppressPassUntilRelease;
    private bool _suppressShootUntilRelease;
    private bool _suppressCrossUntilRelease;
    private bool _prevSkipHeld;
    private bool _prevTakeSetPieceHeld;

    private const float SprintDoubleTapMaxSeconds = 0.26f;
    private const float DirectiveTapMaxSeconds = 0.24f;
    private const float RightStickArmThreshold = 0.30f;
    private const float RightStickTriggerThreshold = 0.65f;

    /// <summary>Mouse aim is the active source only while the mouse has moved recently.</summary>
    public float MouseAimActivitySeconds { get; private set; }

    public void Read(
        HumanInputController? human,
        float dt,
        System.Numerics.Vector2? mouseAimPoint = null,
        bool? allowInteractiveSkip = null)
    {
        if (human is null || human.IsSpectatorMode) return;

        ControlBindings bindings = GameSettings.Controls;
        GamepadBindings pad = GameSettings.Gamepad;
        int padId = GamepadBindings.PrimaryDeviceId;
        bool hasPad = padId >= 0;

        float moveX = 0f;
        float moveZ = 0f;

        if (Held(bindings.Get(ControlAction.MoveRight)) || Godot.Input.IsPhysicalKeyPressed(Key.Right)) moveX += 1f;
        if (Held(bindings.Get(ControlAction.MoveLeft)) || Godot.Input.IsPhysicalKeyPressed(Key.Left)) moveX -= 1f;
        if (Held(bindings.Get(ControlAction.MoveDown)) || Godot.Input.IsPhysicalKeyPressed(Key.Down)) moveZ += 1f;
        if (Held(bindings.Get(ControlAction.MoveUp)) || Godot.Input.IsPhysicalKeyPressed(Key.Up)) moveZ -= 1f;

        if (hasPad)
        {
            Vector2 joy = new(
                Godot.Input.GetJoyAxis(padId, JoyAxis.LeftX),
                Godot.Input.GetJoyAxis(padId, JoyAxis.LeftY));
            if (joy.Length() > 0.25f)
            {
                moveX += joy.X;
                moveZ += joy.Y;
            }

            if (Godot.Input.IsJoyButtonPressed(padId, JoyButton.DpadUp)) moveZ -= 1f;
            if (Godot.Input.IsJoyButtonPressed(padId, JoyButton.DpadDown)) moveZ += 1f;
            if (Godot.Input.IsJoyButtonPressed(padId, JoyButton.DpadLeft)) moveX -= 1f;
            if (Godot.Input.IsJoyButtonPressed(padId, JoyButton.DpadRight)) moveX += 1f;
        }

        var moveVec = new System.Numerics.Vector2(moveX, moveZ);
        if (moveVec.LengthSquared() > 1f)
            moveVec = System.Numerics.Vector2.Normalize(moveVec);

        human.MoveStickXZ = moveVec;

        // Aim is the movement direction (left stick / WASD). The right stick is not an aim input.
        // Cursor raycast is only offered when no gamepad is connected, so a pad player's aim never
        // jumps to wherever the cursor happens to be.
        human.AimPointXZ = hasPad ? null : mouseAimPoint;
        if (human.AimPointXZ.HasValue)
            MouseAimActivitySeconds = 2.0f;
        else
            MouseAimActivitySeconds = MathF.Max(0f, MouseAimActivitySeconds - dt);

        bool sprintHeld = Held(bindings.Get(ControlAction.Sprint)) || (hasPad && pad.IsHeld(GamepadAction.Sprint, padId));
        human.SprintHeld = sprintHeld;

        // FIFA Classic modifiers:
        // LB / L1 (Q / Alt) = TriggerModifier (Chip + Shoot, Lob + Through, One-Two + Pass, Early Cross, Tap = Send Run)
        // RB / R1 (Z)       = FinesseModifier (Finesse + Shoot, Driven + Pass, Threaded + Through, Low Cross, Hold = Close Control, Tap = Call Short)
        // LT / L2 (Ctrl)    = Shield / Jockey / Trivela (+ Shoot)
        // RT / R2 (Shift)   = Sprint / Running Jockey / Double-tap Knock-On
        // During set-piece control mode, Q/E are reserved for manual curve spin so Q must not force Chip/Loft.
        Key highModKey = bindings.Get(ControlAction.HighModifier);
        bool highModKeyAllowed = !human.IsInSetPieceControlMode || highModKey != Key.Q;
        bool triggerModHeld = (highModKeyAllowed && Held(highModKey)) ||
                              Godot.Input.IsPhysicalKeyPressed(Key.Alt) ||
                              (hasPad && pad.IsHeld(GamepadAction.HighModifier, padId));
        human.TriggerModifierHeld = triggerModHeld;

        human.ChipShotHeld = Held(bindings.Get(ControlAction.ChipShot)) ||
                             (hasPad && pad.IsHeld(GamepadAction.ChipShot, padId));

        bool finesseModHeld = Held(bindings.Get(ControlAction.CloseControl)) ||
                              (hasPad && pad.IsHeld(GamepadAction.CloseControl, padId));
        human.FinesseModifierHeld = finesseModHeld;
        human.CloseControlHeld = finesseModHeld;

        bool shieldHeld = Held(bindings.Get(ControlAction.Shield)) || (hasPad && pad.IsHeld(GamepadAction.Shield, padId));
        human.ShieldHeld = shieldHeld;

        bool feintHeld = Held(bindings.Get(ControlAction.Feint));
        bool passHeld = Held(bindings.Get(ControlAction.Pass)) ||
                        Godot.Input.IsMouseButtonPressed(MouseButton.Left) ||
                        (hasPad && pad.IsHeld(GamepadAction.Pass, padId));

        // Stage SP5: Skip stoppage (Space / Enter / Gamepad A or Start) and Take Set Piece opt-in
        // (Tab / T / Gamepad Select or Y) during Aftermath / TransitionJog.
        bool skipHeld = Godot.Input.IsPhysicalKeyPressed(Key.Space) ||
                        Godot.Input.IsPhysicalKeyPressed(Key.Enter) ||
                        (hasPad && (Godot.Input.IsJoyButtonPressed(padId, JoyButton.A) ||
                                    Godot.Input.IsJoyButtonPressed(padId, JoyButton.Start)));
        bool takeSetPieceHeld = Godot.Input.IsPhysicalKeyPressed(Key.Tab) ||
                                Godot.Input.IsPhysicalKeyPressed(Key.T) ||
                                (hasPad && (Godot.Input.IsJoyButtonPressed(padId, JoyButton.Back) ||
                                            Godot.Input.IsJoyButtonPressed(padId, JoyButton.Y)));

        bool canSkip = allowInteractiveSkip ?? human.LastCanSkipStoppage;
        if (canSkip && skipHeld && !_prevSkipHeld)
        {
            human.RequestSkipStoppage();
            if (passHeld) _suppressPassUntilRelease = true;
        }
        if (human.LastCanTakeSetPiece && takeSetPieceHeld && !_prevTakeSetPieceHeld)
        {
            human.RequestTakeSetPiece();
        }
        _prevSkipHeld = skipHeld;
        _prevTakeSetPieceHeld = takeSetPieceHeld;

        // Stage SP5: Set-piece curve & elevation adjustments when human is in set-piece control mode.
        if (human.IsInSetPieceControlMode)
        {
            float curveDelta = 0f;
            if (Godot.Input.IsPhysicalKeyPressed(Key.Q)) curveDelta -= 1.6f * dt;
            if (Godot.Input.IsPhysicalKeyPressed(Key.E)) curveDelta += 1.6f * dt;
            if (hasPad)
            {
                float rx = Godot.Input.GetJoyAxis(padId, JoyAxis.RightX);
                float ry = Godot.Input.GetJoyAxis(padId, JoyAxis.RightY);
                if (MathF.Abs(rx) > 0.22f) curveDelta += rx * 1.8f * dt;
                if (MathF.Abs(ry) > 0.22f) human.AdjustSetPieceElevation(-ry * 1.4f * dt);
            }
            if (MathF.Abs(curveDelta) > 1e-5f)
                human.AdjustSetPieceCurve(curveDelta);
        }

        Key throughKey = bindings.Get(ControlAction.ThroughPass);
        bool throughKeyAllowed = !human.IsInSetPieceControlMode || throughKey != Key.E;
        bool throughHeld = (throughKeyAllowed && Held(throughKey)) ||
                           (hasPad && pad.IsHeld(GamepadAction.ThroughPass, padId));

        // Cross and Tackle share the gamepad X button by default: X crosses on the ball,
        // calls for a lofted pass when a teammate has possession, and tackles when out of possession.
        bool hasBallAtFeet = human.HasBallAtFeet;
        bool canCrossOrCallLofted = hasBallAtFeet || human.TeamHasPossession;
        bool crossHeld = Held(bindings.Get(ControlAction.Cross)) ||
                         (hasPad && pad.IsHeld(GamepadAction.Cross, padId) && canCrossOrCallLofted);

        bool shootHeld = Held(bindings.Get(ControlAction.Shoot)) ||
                         Godot.Input.IsMouseButtonPressed(MouseButton.Right) ||
                         (hasPad && pad.IsHeld(GamepadAction.Shoot, padId));

        bool tackleHeld = Held(bindings.Get(ControlAction.Tackle)) ||
                          (hasPad && pad.IsHeld(GamepadAction.Tackle, padId) && !canCrossOrCallLofted);

        if (!passHeld) _suppressPassUntilRelease = false;
        if (!shootHeld) _suppressShootUntilRelease = false;
        if (!crossHeld) _suppressCrossUntilRelease = false;

        bool passJustPressed = passHeld && !_prevPass;
        bool feintJustPressed = feintHeld && !_prevFeint;
        bool sprintJustPressed = sprintHeld && !_prevSprint;

        // FIFA Classic Fake Shot / Fake Cross: tapping Pass (A/Space/LMB) or Feint (X) while
        // charging Shoot (B/F/RMB) or Cross (X/C) cancels the charge cleanly into a body feint / scoop stop.
        // LT (Shield/Trivela) is deliberately NOT a cancel key so LT + Shoot executes a Trivela cleanly.
        if (!human.IsInSetPieceControlMode &&
            human.ChargingIntent is KickIntentType.Shot or KickIntentType.Cross &&
            (passJustPressed || feintJustPressed))
        {
            if (human.CancelChargeToFeint())
            {
                if (passHeld) _suppressPassUntilRelease = true;
                if (shootHeld) _suppressShootUntilRelease = true;
                if (crossHeld) _suppressCrossUntilRelease = true;
            }
        }

        // Audit F16: one active charge. A second held kick button is ignored while another is
        // charging; a release only fires the button that owns the charge (unless cancelled by a fake shot).
        HandleKickButton(human, passHeld && !_suppressPassUntilRelease, KickIntentType.GroundPass, dt);
        HandleKickButton(human, throughHeld, KickIntentType.ThroughPass, dt);
        HandleKickButton(human, crossHeld && !_suppressCrossUntilRelease, KickIntentType.Cross, dt);
        HandleKickButton(human, shootHeld && !_suppressShootUntilRelease, KickIntentType.Shot, dt);

        bool anyKickActivity = passHeld || throughHeld || crossHeld || shootHeld ||
                               human.ChargingIntent != KickIntentType.None;

        // FIFA Classic LB tap = Send Teammate Run; RB tap = Call Teammate Short (when released quickly without a kick).
        if (triggerModHeld)
        {
            if (!_prevTriggerMod)
            {
                _triggerHoldSeconds = 0f;
                _triggerUsedWithKick = false;
            }
            _triggerHoldSeconds += dt;
            if (anyKickActivity) _triggerUsedWithKick = true;
        }
        else if (_prevTriggerMod)
        {
            if (!_triggerUsedWithKick && !anyKickActivity && _triggerHoldSeconds <= DirectiveTapMaxSeconds)
                human.RequestTeammateRun();
            _triggerHoldSeconds = 0f;
            _triggerUsedWithKick = false;
        }

        if (finesseModHeld)
        {
            if (!_prevFinesseMod)
            {
                _finesseHoldSeconds = 0f;
                _finesseUsedWithKick = false;
            }
            _finesseHoldSeconds += dt;
            if (anyKickActivity) _finesseUsedWithKick = true;
        }
        else if (_prevFinesseMod)
        {
            if (!_finesseUsedWithKick && !anyKickActivity && _finesseHoldSeconds <= DirectiveTapMaxSeconds)
                human.RequestTeammateShort();
            _finesseHoldSeconds = 0f;
            _finesseUsedWithKick = false;
        }

        // FIFA Double-Tap Sprint (RT / Shift) Knock-On into open grass.
        _sprintDoubleTapWindow = MathF.Max(0f, _sprintDoubleTapWindow - dt);
        if (sprintJustPressed)
        {
            if (_sprintDoubleTapWindow > 0f && hasBallAtFeet)
            {
                System.Numerics.Vector2 knockDir = moveVec.LengthSquared() > 0.04f
                    ? System.Numerics.Vector2.Normalize(moveVec)
                    : human.LastSelfFacingXZ;
                human.QueueDribbleMove(DribbleKind.KnockOn, knockDir);
                _sprintDoubleTapWindow = 0f;
            }
            else
            {
                _sprintDoubleTapWindow = SprintDoubleTapMaxSeconds;
            }
        }

        // FIFA Right Stick flick (Gamepad): +/-90 deg = Body Feint, 180 deg = Drag-Back/Cut-Back, Forward = Knock-On.
        if (hasPad && !human.IsInSetPieceControlMode)
        {
            System.Numerics.Vector2 rs = new(
                Godot.Input.GetJoyAxis(padId, JoyAxis.RightX),
                Godot.Input.GetJoyAxis(padId, JoyAxis.RightY));
            float rsLen = rs.Length();
            if (rsLen < RightStickArmThreshold)
            {
                _rightStickArmed = true;
            }
            else if (_rightStickArmed && rsLen >= RightStickTriggerThreshold)
            {
                _rightStickArmed = false;
                QueueDirectionalSkillMove(human, rs / rsLen, moveVec, isKeyboardDirectionalSteer: false);
            }
        }

        // Keyboard Feint (X): X + Shift + forward = knock-on, X + forward (no Shift) = auto-feint,
        // X + side = feint opposite & cut to side, X + back = cut-back, neutral X = auto-feint.
        if (feintJustPressed && !_suppressShootUntilRelease && !_suppressCrossUntilRelease)
        {
            if (moveVec.LengthSquared() > 0.04f)
            {
                System.Numerics.Vector2 dir = System.Numerics.Vector2.Normalize(moveVec);
                System.Numerics.Vector2 refFwd = human.LastSelfFacingXZ.LengthSquared() > 1e-4f
                    ? System.Numerics.Vector2.Normalize(human.LastSelfFacingXZ)
                    : dir;
                float dot = System.Numerics.Vector2.Dot(refFwd, dir);
                if (dot >= 0.65f)
                {
                    if (sprintHeld)
                        human.QueueDribbleMove(DribbleKind.KnockOn, dir);
                    else
                        human.QueueAutoFeint();
                }
                else
                {
                    QueueDirectionalSkillMove(human, dir, moveVec, isKeyboardDirectionalSteer: true);
                }
            }
            else
            {
                human.QueueAutoFeint();
            }
        }

        if (tackleHeld && !_prevTackle) human.QueueTackle();
        _prevTackle = tackleHeld;
        _prevFeint = feintHeld;
        _prevPass = passHeld;
        _prevSprint = sprintHeld;
        _prevTriggerMod = triggerModHeld;
        _prevFinesseMod = finesseModHeld;
    }

    private static void QueueDirectionalSkillMove(
        HumanInputController human,
        System.Numerics.Vector2 flickDir,
        System.Numerics.Vector2 moveStick,
        bool isKeyboardDirectionalSteer)
    {
        System.Numerics.Vector2 refForward = human.LastSelfFacingXZ.LengthSquared() > 1e-4f
            ? System.Numerics.Vector2.Normalize(human.LastSelfFacingXZ)
            : (moveStick.LengthSquared() > 0.04f
                ? System.Numerics.Vector2.Normalize(moveStick)
                : new System.Numerics.Vector2(1f, 0f));

        float dot = System.Numerics.Vector2.Dot(refForward, flickDir);
        if (dot >= 0.65f)
        {
            human.QueueDribbleMove(DribbleKind.KnockOn, flickDir);
            return;
        }

        if (dot <= -0.55f)
        {
            human.QueueDribbleMove(DribbleKind.CutBack, flickDir);
            return;
        }

        float cross = refForward.X * flickDir.Y - refForward.Y * flickDir.X;
        if (isKeyboardDirectionalSteer)
        {
            // Keyboard X + steering direction: sell opposite side and exit along pressed key.
            DribbleKind kind = cross >= 0f ? DribbleKind.BodyFeintLeft : DribbleKind.BodyFeintRight;
            human.QueueDribbleMove(kind, flickDir);
        }
        else
        {
            // FIFA Right Stick flick: flick right -> drop shoulder right (BodyFeintRight).
            // Only override the default opposite-side exit when Left Stick is actively steered >= ~28 deg
            // off the current travel line; holding forward leaves exitDir zero so the feint cuts opposite.
            DribbleKind kind = cross >= 0f ? DribbleKind.BodyFeintRight : DribbleKind.BodyFeintLeft;
            System.Numerics.Vector2 exitDir = System.Numerics.Vector2.Zero;
            if (moveStick.LengthSquared() > 0.09f)
            {
                System.Numerics.Vector2 normMove = System.Numerics.Vector2.Normalize(moveStick);
                if (System.Numerics.Vector2.Dot(normMove, refForward) < 0.88f)
                    exitDir = normMove;
            }
            human.QueueDribbleMove(kind, exitDir);
        }
    }

    /// <summary>
    /// Help text generated from the live bindings, so the HUD can never drift from the actual keys.
    /// </summary>
    public static string DescribeControls()
    {
        ControlBindings keyboard = GameSettings.Controls;
        string keys =
            $"Pass {ControlBindings.KeyName(keyboard.Get(ControlAction.Pass))} · " +
            $"Through {ControlBindings.KeyName(keyboard.Get(ControlAction.ThroughPass))} · " +
            $"Cross {ControlBindings.KeyName(keyboard.Get(ControlAction.Cross))} · " +
            $"Shoot {ControlBindings.KeyName(keyboard.Get(ControlAction.Shoot))} · " +
            $"Chip {ControlBindings.KeyName(keyboard.Get(ControlAction.ChipShot))} · " +
            $"Tackle {ControlBindings.KeyName(keyboard.Get(ControlAction.Tackle))} · " +
            $"Lob/Chip/1-2 {ControlBindings.KeyName(keyboard.Get(ControlAction.HighModifier))} · " +
            $"Finesse/Driven/CloseCtrl {ControlBindings.KeyName(keyboard.Get(ControlAction.CloseControl))} · " +
            $"Shield/Jockey/Trivela {ControlBindings.KeyName(keyboard.Get(ControlAction.Shield))} · " +
            $"Sprint {ControlBindings.KeyName(keyboard.Get(ControlAction.Sprint))} · " +
            $"Feint {ControlBindings.KeyName(keyboard.Get(ControlAction.Feint))}";

        string padText = GamepadBindings.PrimaryDeviceId >= 0
            ? "   |   " + GameSettings.Gamepad.Describe()
            : "   |   (no gamepad connected)";

        return keys + padText;
    }

    private static void HandleKickButton(
        HumanInputController human,
        bool isHeld,
        KickIntentType intent,
        float dt)
    {
        if (isHeld)
        {
            // The controller keeps one charge; a second held button is ignored until it is released.
            human.UpdateButtonCharge(intent, dt);
        }
        else if (human.ChargingIntent == intent)
        {
            human.ReleaseChargedKick(intent, MathF.Max(0.22f, human.ChargedPower01));
        }
    }

    private static bool Held(Key key) =>
        key != Key.None && Godot.Input.IsPhysicalKeyPressed(key);
}

/// <summary>
/// Turns the mouse cursor into a pitch point for aiming (audit F16). The camera ray is intersected
/// with the ball-height ground plane, so the aim is a real world position rather than a screen guess.
/// </summary>
public static class MouseAim
{
    public static System.Numerics.Vector2? TryGetPitchPoint(Camera3D? camera, float planeY = 0.11f)
    {
        if (camera is null || !camera.IsInsideTree()) return null;

        Vector2 screen = camera.GetViewport().GetMousePosition();
        Vector3 origin = camera.ProjectRayOrigin(screen);
        Vector3 direction = camera.ProjectRayNormal(screen);
        if (MathF.Abs(direction.Y) < 1e-4f) return null;

        float t = (planeY - origin.Y) / direction.Y;
        if (t <= 0f) return null;

        Vector3 hit = origin + direction * t;
        return new System.Numerics.Vector2(hit.X, hit.Z);
    }

    /// <summary>True while the mouse should be treated as the active aim device.</summary>
    public static bool HasRecentMotion() =>
        Godot.Input.GetLastMouseVelocity().LengthSquared() > 4f;
}
