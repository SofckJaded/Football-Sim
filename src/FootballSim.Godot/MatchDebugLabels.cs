using System;
using System.Collections.Generic;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Screen-space debug text and compact pill callouts with fixed pixel size and local collision avoidance.
///
/// Labels are sorted by priority so critical callouts (pass ETAs, chosen decision pill, inspected player
/// vector) keep their exact anchor while secondary tags step aside into a compact 5-slot neighbourhood
/// instead of stacking into tall vertical towers across midfield.
/// </summary>
public partial class MatchDebugLabels : Control
{
    private const float PaddingX = 5f;
    private const float PaddingY = 2f;

    private static readonly Color StatusBg = new(0.024f, 0.040f, 0.058f, 0.72f);
    private static readonly Color StatusBorder = new(1f, 1f, 1f, 0.12f);
    private static readonly Color ShadowColour = new(0f, 0f, 0f, 0.85f);

    private readonly List<LabelItem> _labels = new();
    private readonly List<Rect2> _placed = new();
    private Font _font = null!;
    private bool _wantVisible;
    private string _status = string.Empty;

    private struct LabelItem
    {
        public Vector3 World;
        public string Text;
        public Color Colour;
        public int FontSize;
        public int Priority;
        public bool WithPill;
        public bool AnchorBelow;
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _font = GetThemeDefaultFont();
        Visible = _wantVisible;
    }

    /// <summary>Starts a frame: clears the queued label list.</summary>
    public void Begin() => _labels.Clear();

    /// <summary>
    /// Queues one screen-space label anchored at a world point.
    /// <paramref name="withPill"/> draws a compact dark translucent pill behind the text so multi-word
    /// decision readouts stay legible over turf and lines without needing large fonts.
    /// <paramref name="anchorBelow"/> places the label slightly below the anchor (used for under-foot
    /// action tags so they never collide with the position badge above the player's head).
    /// </summary>
    public void Add(
        Vector3 world,
        string text,
        Color colour,
        int fontSize,
        int priority = 10,
        bool withPill = false,
        bool anchorBelow = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        _labels.Add(new LabelItem
        {
            World = world,
            Text = text,
            Colour = colour,
            FontSize = fontSize,
            Priority = priority,
            WithPill = withPill,
            AnchorBelow = anchorBelow
        });
    }

    /// <summary>Top-center debug status bar (speed, pause, watched team, active layer flags).</summary>
    public void SetStatus(string status)
    {
        _status = status ?? string.Empty;
    }

    /// <summary>Finishes the frame and schedules a redraw.</summary>
    public void End()
    {
        Visible = _labels.Count > 0 || !string.IsNullOrEmpty(_status);
        if (!Visible) return;
        QueueRedraw();
    }

    /// <summary>Shows or hides the entire screen-space label layer.</summary>
    public void SetLayerVisible(bool visible)
    {
        _wantVisible = visible;
        if (visible) return;
        _labels.Clear();
        Visible = false;
    }

    public override void _Draw()
    {
        if (_font is null) return;

        Vector2 viewport = Size;
        _placed.Clear();

        Rect2 statusRect = DrawStatus(viewport);
        if (statusRect.Size.X > 0f) _placed.Add(statusRect);

        if (_labels.Count == 0) return;

        Camera3D? camera = GetViewport()?.GetCamera3D();
        if (camera is null) return;

        _labels.Sort((left, right) => right.Priority.CompareTo(left.Priority));

        foreach (LabelItem label in _labels)
        {
            if (camera.IsPositionBehind(label.World)) continue;
            Vector2 anchor = camera.UnprojectPosition(label.World);
            if (anchor.X < -80f || anchor.X > viewport.X + 80f ||
                anchor.Y < -40f || anchor.Y > viewport.Y + 40f) continue;

            string[] lines = label.Text.Split('\n');
            float lineHeight = label.FontSize + 2.5f;
            float width = 0f;
            for (int index = 0; index < lines.Length; index++)
                width = MathF.Max(width, _font.GetStringSize(lines[index], HorizontalAlignment.Left, -1f,
                    label.FontSize).X);

            float boxW = width + PaddingX * 2f;
            float boxH = lines.Length * lineHeight + PaddingY * 2f;
            float baseY = label.AnchorBelow ? anchor.Y + 4f : anchor.Y - boxH;
            var baseRect = new Rect2(anchor.X - boxW * 0.5f, baseY, boxW, boxH);

            // Compact 2-ring local offset search (cardinal + diagonal) with minimum-overlap fallback
            // so clustered role/action tags fan out cleanly rather than stacking directly on top of
            // each other at kickoff or in crowded box piles.
            Rect2 rect = ClampRect(baseRect, viewport);
            if (Overlaps(rect))
            {
                float stepY = boxH + 3f;
                float stepX = boxW * 0.58f + 6f;
                ReadOnlySpan<Vector2> offsets =
                [
                    new Vector2(0f, stepY),
                    new Vector2(0f, -stepY),
                    new Vector2(stepX, 0f),
                    new Vector2(-stepX, 0f),
                    new Vector2(stepX, stepY),
                    new Vector2(-stepX, stepY),
                    new Vector2(stepX, -stepY),
                    new Vector2(-stepX, -stepY),
                    new Vector2(0f, stepY * 2f),
                    new Vector2(0f, -stepY * 2f),
                    new Vector2(stepX * 1.65f, 0f),
                    new Vector2(-stepX * 1.65f, 0f)
                ];

                Rect2 bestFallback = rect;
                float bestOverlapArea = ComputeOverlapArea(rect);
                for (int i = 0; i < offsets.Length; i++)
                {
                    Rect2 candidate = ClampRect(
                        new Rect2(baseRect.Position + offsets[i], baseRect.Size), viewport);
                    if (!Overlaps(candidate))
                    {
                        rect = candidate;
                        bestOverlapArea = 0f;
                        break;
                    }

                    float overlapArea = ComputeOverlapArea(candidate);
                    if (overlapArea < bestOverlapArea)
                    {
                        bestOverlapArea = overlapArea;
                        bestFallback = candidate;
                    }
                }

                if (bestOverlapArea > 0f)
                    rect = bestFallback;
            }

            _placed.Add(rect);

            for (int index = 0; index < lines.Length; index++)
            {
                float lineWidth = _font.GetStringSize(lines[index], HorizontalAlignment.Left, -1f,
                    label.FontSize).X;
                float x = rect.Position.X + (rect.Size.X - lineWidth) * 0.5f;
                float baseline = rect.Position.Y + PaddingY + _font.GetAscent(label.FontSize) +
                                 index * lineHeight;
                var pos = new Vector2(x, baseline);

                // Crisp 1 px drop-shadow outline so bare text stays legible over turf and white pitch
                // lines without dark boxes blocking the field view.
                DrawString(_font, pos + new Vector2(1f, 1f), lines[index],
                    HorizontalAlignment.Left, -1f, label.FontSize, ShadowColour);
                if (label.WithPill)
                {
                    DrawString(_font, pos + new Vector2(-1f, 0f), lines[index],
                        HorizontalAlignment.Left, -1f, label.FontSize, ShadowColour);
                    DrawString(_font, pos + new Vector2(0f, -1f), lines[index],
                        HorizontalAlignment.Left, -1f, label.FontSize, ShadowColour);
                }

                DrawString(_font, pos, lines[index], HorizontalAlignment.Left, -1f,
                    label.FontSize, label.Colour);
            }
        }
    }

    private static Rect2 ClampRect(Rect2 rect, Vector2 viewport) => new(
        new Vector2(
            Mathf.Clamp(rect.Position.X, 2f, Mathf.Max(2f, viewport.X - rect.Size.X - 2f)),
            Mathf.Clamp(rect.Position.Y, 2f, Mathf.Max(2f, viewport.Y - rect.Size.Y - 2f))),
        rect.Size);

    /// <summary>Top-center status bar for debug time controls, watched team, and active layers.</summary>
    private Rect2 DrawStatus(Vector2 viewport)
    {
        if (string.IsNullOrEmpty(_status)) return default;

        const int fontSize = 11;
        float width = _font.GetStringSize(_status, HorizontalAlignment.Left, -1f, fontSize).X;
        float padX = 10f;
        float boxW = width + padX * 2f;
        float boxH = fontSize + 8f;
        var rect = new Rect2((viewport.X - boxW) * 0.5f, 10f, boxW, boxH);

        DrawRect(rect, StatusBg, filled: true);
        DrawRect(rect, StatusBorder, filled: false, width: 1f);

        var textPos = new Vector2(rect.Position.X + padX, rect.Position.Y + 4f + _font.GetAscent(fontSize));
        DrawString(_font, textPos, _status, HorizontalAlignment.Left, -1f, fontSize,
            new Color(0.93f, 0.97f, 1f, 0.96f));
        return rect;
    }

    private bool Overlaps(Rect2 rect)
    {
        for (int index = 0; index < _placed.Count; index++)
        {
            if (_placed[index].Intersects(rect)) return true;
        }

        return false;
    }

    private float ComputeOverlapArea(Rect2 rect)
    {
        float total = 0f;
        for (int index = 0; index < _placed.Count; index++)
        {
            Rect2 inter = _placed[index].Intersection(rect);
            if (inter.Size.X > 0f && inter.Size.Y > 0f)
                total += inter.Size.X * inter.Size.Y;
        }

        return total;
    }
}
