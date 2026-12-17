using System;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Compact, zero-allocation 2D mini-pitch widget that highlights the selected player's role zone
/// (<c>#1 GK</c> through <c>#11 LW</c>) or displays a full-team AI spectate indicator when
/// <see cref="SelectedPlayerId"/> is <c>null</c>.
/// </summary>
public partial class PositionZonePreview : Control
{
    // Normalized (x = left->right attacking, y = top->bottom) coordinates indexed by shirt number 1..11.
    private static readonly Vector2[] ShirtSlots =
    {
        Vector2.Zero,            // unused 0
        new(0.09f, 0.50f),       // #1 GK
        new(0.27f, 0.84f),       // #2 RB
        new(0.27f, 0.16f),       // #3 LB
        new(0.23f, 0.62f),       // #4 CB
        new(0.23f, 0.38f),       // #5 CB
        new(0.42f, 0.50f),       // #6 DM
        new(0.75f, 0.82f),       // #7 RW
        new(0.56f, 0.34f),       // #8 CM
        new(0.85f, 0.50f),       // #9 ST
        new(0.64f, 0.64f),       // #10 AM
        new(0.75f, 0.18f)        // #11 LW
    };

    private int? _selectedPlayerId;
    private Color _teamTint = UiPalette.AccentPrimary;

    /// <summary>Currently highlighted shirt number (<c>1..11</c>), or <c>null</c> for full AI spectate.</summary>
    public int? SelectedPlayerId
    {
        get => _selectedPlayerId;
        set
        {
            if (_selectedPlayerId == value) return;
            _selectedPlayerId = value;
            QueueRedraw();
        }
    }

    public PositionZonePreview()
    {
        CustomMinimumSize = new Vector2(138f, 76f);
        SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        MouseFilter = MouseFilterEnum.Ignore;
    }

    /// <summary>Sets the highlighted role and optional home-team tint colour.</summary>
    public void SetSelection(int? playerId, Color? teamTint = null)
    {
        _selectedPlayerId = playerId;
        if (teamTint.HasValue)
        {
            _teamTint = teamTint.Value;
        }
        QueueRedraw();
    }

    public override void _Draw()
    {
        Vector2 size = Size;
        if (size.X < 40f || size.Y < 28f) return;

        var fullRect = new Rect2(Vector2.Zero, size);
        DrawRect(fullRect, new Color(0.045f, 0.088f, 0.092f, 0.84f));

        // Subtle turf bands.
        const int bands = 6;
        float bandW = size.X / bands;
        var bandTint = new Color(0.18f, 0.65f, 0.42f, 0.045f);
        for (int i = 0; i < bands; i += 2)
        {
            DrawRect(new Rect2(i * bandW, 0f, bandW, size.Y), bandTint);
        }

        // Architectural 1px pitch markings.
        const float pad = 5f;
        var pitch = new Rect2(pad, pad, size.X - pad * 2f, size.Y - pad * 2f);
        var line = new Color(1f, 1f, 1f, 0.18f);
        DrawRect(fullRect, UiPalette.BorderSubtle, filled: false, width: 1f);
        DrawRect(pitch, line, filled: false, width: 1f);

        float midX = pitch.Position.X + pitch.Size.X * 0.5f;
        float midY = pitch.Position.Y + pitch.Size.Y * 0.5f;
        DrawLine(new Vector2(midX, pitch.Position.Y), new Vector2(midX, pitch.End.Y), line, 1f);
        DrawArc(new Vector2(midX, midY), pitch.Size.Y * 0.22f, 0f, MathF.PI * 2f, 28, line, 1f, antialiased: true);

        float penW = pitch.Size.X * 0.16f;
        float penH = pitch.Size.Y * 0.56f;
        DrawRect(new Rect2(pitch.Position.X, midY - penH * 0.5f, penW, penH), line, filled: false, width: 1f);
        DrawRect(new Rect2(pitch.End.X - penW, midY - penH * 0.5f, penW, penH), line, filled: false, width: 1f);

        bool spectate = !_selectedPlayerId.HasValue;

        // Draw non-selected teammates first so the active marker sits cleanly on top.
        Color teammateColor = spectate
            ? UiPalette.WithAlpha(_teamTint, 0.82f)
            : new Color(1f, 1f, 1f, 0.24f);

        for (int shirt = 1; shirt < ShirtSlots.Length; shirt++)
        {
            if (_selectedPlayerId == shirt) continue;

            Vector2 pt = ToPitchPoint(pitch, ShirtSlots[shirt]);
            DrawCircle(pt, spectate ? 3.2f : 2.5f, teammateColor);
            if (spectate)
            {
                DrawArc(pt, 3.2f, 0f, MathF.PI * 2f, 12, new Color(1f, 1f, 1f, 0.45f), 1f, antialiased: true);
            }
        }

        if (_selectedPlayerId is int active && active >= 1 && active < ShirtSlots.Length)
        {
            Vector2 activePt = ToPitchPoint(pitch, ShirtSlots[active]);
            // Soft tactical role zone halo.
            DrawCircle(activePt, 14f, UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.14f));
            DrawArc(activePt, 14f, 0f, MathF.PI * 2f, 24, UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.35f), 1f, antialiased: true);

            // Crisp active role dot.
            DrawCircle(activePt, 4.8f, UiPalette.AccentPrimary);
            DrawArc(activePt, 4.8f, 0f, MathF.PI * 2f, 18, UiPalette.TextPrimary, 1.4f, antialiased: true);
        }
        else
        {
            // Spectate Full AI badge in centre circle.
            Font font = UiTheme.DisplaySemiBold;
            const int fontSize = 11;
            const string tag = "AI";
            Vector2 textSize = font.GetStringSize(tag, HorizontalAlignment.Center, -1, fontSize);
            DrawRect(
                new Rect2(midX - 13f, midY - 8f, 26f, 16f),
                UiPalette.WithAlpha(UiPalette.BgCanvas, 0.84f));
            DrawRect(
                new Rect2(midX - 13f, midY - 8f, 26f, 16f),
                UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.65f),
                filled: false,
                width: 1f);
            DrawString(
                font,
                new Vector2(midX - textSize.X * 0.5f, midY + textSize.Y * 0.32f),
                tag,
                HorizontalAlignment.Left,
                -1,
                fontSize,
                UiPalette.AccentPrimary);
        }
    }

    private static Vector2 ToPitchPoint(Rect2 pitch, Vector2 normalized) =>
        new(
            pitch.Position.X + normalized.X * pitch.Size.X,
            pitch.Position.Y + normalized.Y * pitch.Size.Y);
}
