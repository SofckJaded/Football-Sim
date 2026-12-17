using System;
using Godot;

namespace FootballSim.GodotClient.Ui.Widgets;

/// <summary>
/// Reusable confirmation dialog (Delete Save, Abandon Match, Exit Game, Walk Away) wired through
/// <see cref="UiFocusManager"/> so focus is trapped inside the modal, restored cleanly on close, and
/// defaults safely to Cancel for destructive actions.
/// </summary>
public partial class ConfirmModal : Control
{
    private readonly LiquidGlassPanel _panel;
    private readonly Label _titleLabel;
    private readonly Label _messageLabel;
    private readonly Button _cancelButton;
    private readonly Button _confirmButton;
    private readonly FooterHintBar _footer;

    private bool _isOpen;
    private bool _isDestructive;

    /// <summary>Raised when the user confirms the dialog.</summary>
    public event Action? Confirmed;

    /// <summary>Raised when the user cancels or presses Back/Escape.</summary>
    public event Action? Cancelled;

    /// <summary>Whether the modal is currently visible and active on <see cref="UiFocusManager"/>.</summary>
    public bool IsOpen => _isOpen;

    /// <summary>The cancel button (exposed for focus inspection and tests).</summary>
    public Button CancelButton => _cancelButton;

    /// <summary>The confirm button (exposed for focus inspection and tests).</summary>
    public Button ConfirmButton => _confirmButton;

    public ConfirmModal()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ProcessMode = ProcessModeEnum.Always;
        Visible = false;

        // Dim scrim blocking pointer clicks behind the modal.
        var scrim = new ColorRect
        {
            Color = UiPalette.ModalScrim,
            MouseFilter = MouseFilterEnum.Stop
        };
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(scrim);

        var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        _panel = new LiquidGlassPanel
        {
            CustomMinimumSize = new Vector2(460f, 0f),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        _panel.SetPadding(0);
        _panel.SetGlassStyle(new Color(0.045f, 0.068f, 0.112f, 0.86f), blurLod: 3.0f, sheenStrength: 0.04f);
        center.AddChild(_panel);

        var rootStack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        rootStack.AddThemeConstantOverride("separation", 0);
        _panel.AddContent(rootStack);

        var bodyMargin = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        bodyMargin.AddThemeConstantOverride("margin_left", 28);
        bodyMargin.AddThemeConstantOverride("margin_right", 28);
        bodyMargin.AddThemeConstantOverride("margin_top", 24);
        bodyMargin.AddThemeConstantOverride("margin_bottom", 22);
        rootStack.AddChild(bodyMargin);

        var stack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", 10);
        bodyMargin.AddChild(stack);

        _titleLabel = new Label
        {
            Text = "CONFIRM",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        UiTheme.ApplyDisplayFont(_titleLabel, 28);
        _titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        stack.AddChild(_titleLabel);

        _messageLabel = new Label
        {
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(404f, 0f)
        };
        _messageLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        _messageLabel.AddThemeFontSizeOverride("font_size", 14);
        _messageLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        stack.AddChild(_messageLabel);

        stack.AddChild(new Control { CustomMinimumSize = new Vector2(0f, 10f) });

        var actions = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.End
        };
        actions.AddThemeConstantOverride("separation", 10);
        stack.AddChild(actions);

        _cancelButton = new Button
        {
            Text = "Cancel",
            CustomMinimumSize = new Vector2(124f, 38f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(_cancelButton);
        _cancelButton.Pressed += Cancel;
        actions.AddChild(_cancelButton);

        _confirmButton = new Button
        {
            Text = "Confirm",
            CustomMinimumSize = new Vector2(132f, 38f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplyPrimaryButton(_confirmButton);
        _confirmButton.Pressed += Confirm;
        actions.AddChild(_confirmButton);

        // Edge-to-edge modal footer strip aligned with body left margin (28px).
        _footer = new FooterHintBar();
        _footer.SetCompactModalStyle(horizontalPadding: 28, centerHints: false);
        _footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Cancel"));
        rootStack.AddChild(_footer);
    }

    public override void _Ready()
    {
        _cancelButton.FocusNeighborRight = _cancelButton.GetPathTo(_confirmButton);
        _cancelButton.FocusNeighborLeft = _cancelButton.GetPathTo(_confirmButton);
        _confirmButton.FocusNeighborLeft = _confirmButton.GetPathTo(_cancelButton);
        _confirmButton.FocusNeighborRight = _confirmButton.GetPathTo(_cancelButton);
    }

    public override void _Input(InputEvent @event)
    {
        if (!_isOpen || !Visible || !ReferenceEquals(UiFocusManager.ActiveModalRoot, this)) return;

        if (@event.IsActionPressed("ui_cancel", allowEcho: false))
        {
            Cancel();
            GetViewport()?.SetInputAsHandled();
        }
    }

    /// <summary>
    /// Opens the modal with the given title, message, and button labels, pushing it onto
    /// <see cref="UiFocusManager"/>. For destructive actions, focuses Cancel by default.
    /// </summary>
    public void Open(
        string title,
        string message,
        string confirmLabel = "Confirm",
        string cancelLabel = "Cancel",
        bool isDestructive = false)
    {
        _isDestructive = isDestructive;
        _titleLabel.Text = title.ToUpperInvariant();
        _messageLabel.Text = message;
        _confirmButton.Text = confirmLabel;
        _cancelButton.Text = cancelLabel;

        if (_isDestructive)
        {
            UiTheme.ApplyDangerButton(_confirmButton);
            _panel.SetAccentTints(UiPalette.SemanticDanger, UiPalette.SemanticDanger, washStrength: 0.14f, topStripePx: 2f);
        }
        else
        {
            UiTheme.ApplyPrimaryButton(_confirmButton);
            _panel.SetAccentTints(UiPalette.AccentPrimary, UiPalette.AccentPrimary, washStrength: 0.14f, topStripePx: 2f);
        }

        Visible = true;
        _isOpen = true;

        Control initialFocus = _isDestructive ? _cancelButton : _confirmButton;
        UiFocusManager.PushModal(this, initialFocus);
    }

    /// <summary>Closes the modal without firing <see cref="Confirmed"/> or <see cref="Cancelled"/>.</summary>
    public void CloseSilent()
    {
        if (!_isOpen) return;
        _isOpen = false;
        Visible = false;
        UiFocusManager.PopModal(this);
    }

    /// <summary>Confirms and closes the modal.</summary>
    public void Confirm()
    {
        if (!_isOpen) return;
        CloseSilent();
        Confirmed?.Invoke();
    }

    /// <summary>Cancels and closes the modal.</summary>
    public void Cancel()
    {
        if (!_isOpen) return;
        CloseSilent();
        Cancelled?.Invoke();
    }
}
