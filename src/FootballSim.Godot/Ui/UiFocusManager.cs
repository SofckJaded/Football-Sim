using System;
using System.Collections.Generic;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Central focus-stack and right-stick scroll coordinator for keyboard/gamepad UI navigation.
/// Guarantees that modals trap focus and restore the exact prior focus owner on close, and that
/// gamepad users are never stranded with <c>null</c> focus after tab switches or list rebuilds.
/// </summary>
public static class UiFocusManager
{
    private sealed record ModalEntry(Control ModalRoot, Control? PreviousFocus);

    private const float RightStickDeadzone = 0.22f;
    private const float RightStickScrollSpeedPxPerSec = 560f;

    private static readonly List<ModalEntry> ModalStack = new();

    private static Control? _primaryRoot;
    private static Control? _primaryFocus;
    private static ScrollContainer? _primaryScrollHost;

    /// <summary>Number of currently active modals on the focus stack.</summary>
    public static int ModalDepth => ModalStack.Count;

    /// <summary>The topmost active modal root, or <c>null</c> when no modal is open.</summary>
    public static Control? ActiveModalRoot
    {
        get
        {
            PruneInvalidModals();
            return ModalStack.Count > 0 ? ModalStack[^1].ModalRoot : null;
        }
    }

    /// <summary>True when a menu screen or modal is actively registered with <see cref="UiFocusManager"/>.</summary>
    public static bool HasActiveScope =>
        ActiveModalRoot is not null ||
        (_primaryRoot is not null && GodotObject.IsInstanceValid(_primaryRoot) && _primaryRoot.IsInsideTree() && _primaryRoot.IsVisibleInTree());

    /// <summary>
    /// Registers the active screen's root container and optional preferred fallback focus target.
    /// Call when entering a screen or switching main pages.
    /// </summary>
    public static void SetPrimaryRoot(Control? root, Control? primaryFocus = null)
    {
        _primaryRoot = root;
        _primaryFocus = primaryFocus;
    }

    /// <summary>
    /// Registers a default <see cref="ScrollContainer"/> to be driven by the Right Stick when the
    /// currently focused control is not itself inside a <see cref="ScrollContainer"/>.
    /// </summary>
    public static void SetPrimaryScrollHost(ScrollContainer? scrollHost)
    {
        _primaryScrollHost = scrollHost;
    }

    /// <summary>Clears all tracked roots and modals (e.g. on scene change or in tests).</summary>
    public static void Reset()
    {
        ModalStack.Clear();
        _primaryRoot = null;
        _primaryFocus = null;
        _primaryScrollHost = null;
    }

    /// <summary>
    /// Pushes <paramref name="modalRoot"/> onto the focus stack, remembers the current focus owner,
    /// and focuses <paramref name="initialFocus"/> (or the first valid focusable control inside the modal)
    /// on the next frame.
    /// </summary>
    public static void PushModal(Control modalRoot, Control? initialFocus = null)
    {
        PruneInvalidModals();

        // Avoid duplicate push of the same modal instance.
        for (int i = ModalStack.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(ModalStack[i].ModalRoot, modalRoot))
            {
                ModalStack.RemoveAt(i);
            }
        }

        Control? previous = modalRoot.GetViewport()?.GuiGetFocusOwner();
        if (previous is not null && !GodotObject.IsInstanceValid(previous))
        {
            previous = null;
        }

        ModalStack.Add(new ModalEntry(modalRoot, previous));

        // Resolve the initial focus target inside the deferred callback so callers can safely invoke
        // Open() before adding the modal to the SceneTree or during a deferred layout rebuild.
        Callable.From(() =>
        {
            if (!GodotObject.IsInstanceValid(modalRoot) || !modalRoot.IsInsideTree() || !modalRoot.Visible)
            {
                return;
            }

            if (!ReferenceEquals(ActiveModalRoot, modalRoot))
            {
                return;
            }

            Control? target = IsFocusableControl(initialFocus) ? initialFocus : FindFirstFocusable(modalRoot);
            target?.GrabFocus();
        }).CallDeferred();
    }

    /// <summary>
    /// Pops <paramref name="modalRoot"/> from the focus stack and restores the prior focus owner
    /// (if still valid and visible), or falls back cleanly to the underlying modal or primary root.
    /// </summary>
    public static void PopModal(Control modalRoot)
    {
        PruneInvalidModals();

        ModalEntry? removed = null;
        for (int i = ModalStack.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(ModalStack[i].ModalRoot, modalRoot))
            {
                removed = ModalStack[i];
                ModalStack.RemoveAt(i);
                break;
            }
        }

        Control? underlyingModal = ActiveModalRoot;
        Control? previous = removed?.PreviousFocus;

        if (previous is not null &&
            IsFocusableControl(previous) &&
            (underlyingModal is null || IsWithin(previous, underlyingModal)))
        {
            FocusDeferred(previous);
            return;
        }

        if (underlyingModal is not null)
        {
            EnsureFocus(underlyingModal);
        }
        else if (_primaryFocus is not null && IsFocusableControl(_primaryFocus))
        {
            FocusDeferred(_primaryFocus);
        }
        else if (_primaryRoot is not null && GodotObject.IsInstanceValid(_primaryRoot))
        {
            EnsureFocus(_primaryRoot);
        }
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="control"/> is permitted to receive focus/shortcuts under
    /// the current modal stack (always <c>true</c> when no modal is open).
    /// </summary>
    public static bool IsAllowedInActiveModal(Control? control)
    {
        Control? modal = ActiveModalRoot;
        if (modal is null)
        {
            return true;
        }

        return control is not null && IsWithin(control, modal);
    }

    /// <summary>
    /// Ensures a valid control inside <paramref name="root"/> (or the active modal / primary screen)
    /// owns keyboard/gamepad focus. Never steals focus if a valid control inside the allowed scope
    /// is already focused.
    /// </summary>
    public static bool EnsureFocus(Control? root = null, bool immediate = false)
    {
        PruneInvalidModals();

        Control? scope = ActiveModalRoot ?? root ?? _primaryRoot;
        if (scope is null || !GodotObject.IsInstanceValid(scope) || !scope.IsInsideTree())
        {
            return false;
        }

        Control? current = scope.GetViewport()?.GuiGetFocusOwner();
        if (current is not null && IsFocusableControl(current) && IsWithin(current, scope))
        {
            return true;
        }

        Control? fallback = ActiveModalRoot is null && _primaryFocus is not null &&
                            IsFocusableControl(_primaryFocus) && IsWithin(_primaryFocus, scope)
            ? _primaryFocus
            : FindFirstFocusable(scope);

        if (fallback is null)
        {
            return false;
        }

        if (immediate)
        {
            fallback.GrabFocus();
        }
        else
        {
            FocusDeferred(fallback);
        }

        return true;
    }

    /// <summary>
    /// Enforces modal focus containment when a focus change lands outside the topmost modal.
    /// Called automatically by <see cref="UiInputRouter"/>.
    /// </summary>
    internal static void EnforceModalContainment(Viewport? viewport)
    {
        Control? modal = ActiveModalRoot;
        if (modal is null || viewport is null || !modal.IsInsideTree())
        {
            return;
        }

        Control? current = viewport.GuiGetFocusOwner();
        if (current is not null && IsFocusableControl(current) && IsWithin(current, modal))
        {
            return;
        }

        Control? target = FindFirstFocusable(modal);
        target?.GrabFocus();
    }

    /// <summary>
    /// Smoothly scrolls the active <see cref="ScrollContainer"/> using the gamepad Right Stick across
    /// any connected controller.
    /// </summary>
    public static void ProcessRightStickScroll(double delta, Viewport? viewport)
    {
        if (viewport is null || delta <= 0.0)
        {
            return;
        }

        Godot.Collections.Array<int> pads = Godot.Input.GetConnectedJoypads();
        if (pads.Count == 0)
        {
            return;
        }

        float rawX = 0f;
        float rawY = 0f;
        float bestMagSq = 0f;
        for (int i = 0; i < pads.Count; i++)
        {
            int padId = pads[i];
            float rx = Godot.Input.GetJoyAxis(padId, JoyAxis.RightX);
            float ry = Godot.Input.GetJoyAxis(padId, JoyAxis.RightY);
            float magSq = rx * rx + ry * ry;
            if (magSq > bestMagSq)
            {
                bestMagSq = magSq;
                rawX = rx;
                rawY = ry;
            }
        }

        float magY = MathF.Abs(rawY);
        float magX = MathF.Abs(rawX);
        if (magY < RightStickDeadzone && magX < RightStickDeadzone)
        {
            return;
        }

        ScrollContainer? host = ResolveScrollHost(viewport);
        if (host is null)
        {
            return;
        }

        float normY = magY >= RightStickDeadzone
            ? MathF.Sign(rawY) * MathF.Pow((magY - RightStickDeadzone) / (1f - RightStickDeadzone), 1.5f)
            : 0f;
        float normX = magX >= RightStickDeadzone
            ? MathF.Sign(rawX) * MathF.Pow((magX - RightStickDeadzone) / (1f - RightStickDeadzone), 1.5f)
            : 0f;

        float dt = (float)delta;
        ScrollTargetBy(host, normY * RightStickScrollSpeedPxPerSec * dt, normX * RightStickScrollSpeedPxPerSec * dt);
    }

    /// <summary>
    /// Ensures <paramref name="control"/> (plus a comfortable breathing margin for its surrounding row card)
    /// is scrolled into full view inside any ancestor <see cref="ScrollContainer"/> whenever focus changes.
    /// </summary>
    public static void EnsureControlVisibleInScroll(Control? control, float marginPx = 28f)
    {
        if (control is null || !GodotObject.IsInstanceValid(control) || !control.IsInsideTree() || !control.IsVisibleInTree())
        {
            return;
        }

        ScrollContainer? sc = FindAncestorScrollContainer(control);
        if (sc is null || !sc.IsVisibleInTree())
        {
            return;
        }

        ScrollControlIntoView(sc, control, marginPx);

        // Also run deferred on the next frame so newly rebuilt / resized layouts settle before final clamp.
        Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(sc) && sc.IsVisibleInTree() &&
                GodotObject.IsInstanceValid(control) && control.IsVisibleInTree() &&
                control.HasFocus())
            {
                ScrollControlIntoView(sc, control, marginPx);
            }
        }).CallDeferred();
    }

    private static void ScrollControlIntoView(ScrollContainer sc, Control control, float marginPx)
    {
        sc.EnsureControlVisible(control);

        if (sc.VerticalScrollMode == ScrollContainer.ScrollMode.Disabled)
        {
            return;
        }

        Rect2 viewRect = sc.GetGlobalRect();
        Rect2 ctrlRect = control.GetGlobalRect();
        if (viewRect.Size.Y <= 1f || ctrlRect.Size.Y <= 0f)
        {
            return;
        }

        float safeMargin = MathF.Min(marginPx, MathF.Max(0f, (viewRect.Size.Y - ctrlRect.Size.Y) * 0.45f));
        float overflowBottom = (ctrlRect.End.Y + safeMargin) - viewRect.End.Y;
        float overflowTop = viewRect.Position.Y - (ctrlRect.Position.Y - safeMargin);

        if (overflowBottom > 0.5f)
        {
            sc.ScrollVertical = Math.Max(0, sc.ScrollVertical + (int)MathF.Ceiling(overflowBottom));
        }
        else if (overflowTop > 0.5f)
        {
            sc.ScrollVertical = Math.Max(0, sc.ScrollVertical - (int)MathF.Ceiling(overflowTop));
        }
    }

    private static ScrollContainer? FindAncestorScrollContainer(Node node)
    {
        Node? cursor = node.GetParent();
        while (cursor is not null)
        {
            if (cursor is ScrollContainer sc)
            {
                return sc;
            }
            cursor = cursor.GetParent();
        }
        return null;
    }

    /// <summary>Applies a pixel delta to <paramref name="scroll"/> (clamped to >= 0).</summary>
    public static void ScrollTargetBy(ScrollContainer scroll, float deltaY, float deltaX = 0f)
    {
        if (!GodotObject.IsInstanceValid(scroll) || !scroll.IsVisibleInTree())
        {
            return;
        }

        if (MathF.Abs(deltaY) > 0.01f && scroll.VerticalScrollMode != ScrollContainer.ScrollMode.Disabled)
        {
            int nextY = Math.Max(0, scroll.ScrollVertical + (int)MathF.Round(deltaY));
            scroll.ScrollVertical = nextY;
        }

        if (MathF.Abs(deltaX) > 0.01f && scroll.HorizontalScrollMode != ScrollContainer.ScrollMode.Disabled)
        {
            int nextX = Math.Max(0, scroll.ScrollHorizontal + (int)MathF.Round(deltaX));
            scroll.ScrollHorizontal = nextX;
        }
    }

    /// <summary>Finds the best <see cref="ScrollContainer"/> to scroll for the current focus/modal state.</summary>
    public static ScrollContainer? ResolveScrollHost(Viewport? viewport)
    {
        Control? focusOwner = viewport?.GuiGetFocusOwner();
        if (focusOwner is not null && GodotObject.IsInstanceValid(focusOwner))
        {
            Node? cursor = focusOwner;
            while (cursor is not null)
            {
                if (cursor is ScrollContainer sc && sc.IsVisibleInTree() && IsAllowedInActiveModal(sc))
                {
                    return sc;
                }
                cursor = cursor.GetParent();
            }
        }

        Control? modal = ActiveModalRoot;
        if (modal is not null)
        {
            return FindFirstVisibleScrollContainer(modal);
        }

        if (_primaryScrollHost is not null &&
            GodotObject.IsInstanceValid(_primaryScrollHost) &&
            _primaryScrollHost.IsVisibleInTree())
        {
            return _primaryScrollHost;
        }

        if (_primaryRoot is not null && GodotObject.IsInstanceValid(_primaryRoot))
        {
            return FindFirstVisibleScrollContainer(_primaryRoot);
        }

        return null;
    }

    /// <summary>Depth-first search for the first visible, enabled, focusable control under <paramref name="root"/>.</summary>
    public static Control? FindFirstFocusable(Node root)
    {
        if (root is Control c && IsFocusableControl(c))
        {
            return c;
        }

        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            Node child = root.GetChild(i);
            if (child is Control childControl && !childControl.Visible)
            {
                continue;
            }

            Control? found = FindFirstFocusable(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static ScrollContainer? FindFirstVisibleScrollContainer(Node root)
    {
        if (root is ScrollContainer sc && sc.IsVisibleInTree())
        {
            return sc;
        }

        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            Node child = root.GetChild(i);
            if (child is Control childControl && !childControl.Visible)
            {
                continue;
            }

            ScrollContainer? found = FindFirstVisibleScrollContainer(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static bool IsFocusableControl(Control? control)
    {
        if (control is null || !GodotObject.IsInstanceValid(control) || !control.IsInsideTree() || !control.IsVisibleInTree())
        {
            return false;
        }

        if (control.FocusMode != Control.FocusModeEnum.All)
        {
            return false;
        }

        if (control is BaseButton button && button.Disabled)
        {
            return false;
        }

        return true;
    }

    private static bool IsWithin(Control control, Control container)
    {
        return ReferenceEquals(control, container) || container.IsAncestorOf(control);
    }

    private static void FocusDeferred(Control target)
    {
        if (!GodotObject.IsInstanceValid(target))
        {
            return;
        }

        Callable.From(() =>
        {
            if (IsFocusableControl(target))
            {
                target.GrabFocus();
            }
        }).CallDeferred();
    }

    private static void PruneInvalidModals()
    {
        for (int i = ModalStack.Count - 1; i >= 0; i--)
        {
            Control root = ModalStack[i].ModalRoot;
            if (!GodotObject.IsInstanceValid(root) || !root.IsInsideTree() || !root.Visible)
            {
                ModalStack.RemoveAt(i);
            }
        }
    }
}
