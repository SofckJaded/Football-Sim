using System;
using Godot;

namespace FootballSim.GodotClient.Ui.Widgets;

/// <summary>
/// Smooth rounded progress, attribute, or familiarity bar with optional segmented tick marks,
/// semantic color ramp (danger -> warn -> good), and tabular value readout.
/// Replaces ASCII progress bars across Career Hub and Match Stats.
/// </summary>
public partial class StatBar : HBoxContainer
{
    private sealed partial class BarTrack : Control
    {
        private readonly StatBar _owner;
        private readonly StyleBoxFlat _trackStyle = new() { BgColor = UiPalette.SurfacePressed };
        private readonly StyleBoxFlat _fillStyle = new();

        public BarTrack(StatBar owner)
        {
            _owner = owner;
            SizeFlagsHorizontal = SizeFlags.ExpandFill;
            SizeFlagsVertical = SizeFlags.ShrinkCenter;
            CustomMinimumSize = new Vector2(80f, 10f);
            MouseFilter = MouseFilterEnum.Ignore;
        }

        public override void _Draw()
        {
            Vector2 size = Size;
            if (size.X <= 1f || size.Y <= 1f) return;

            int radius = (int)MathF.Round(MathF.Min(size.Y * 0.5f, 5f));
            float t = _owner.NormalizedValue;
            Color fill = _owner.ResolveFillColor(t);

            // Background track (zero per-frame allocations).
            _trackStyle.SetCornerRadiusAll(radius);
            DrawStyleBox(_trackStyle, new Rect2(Vector2.Zero, size));

            // Active fill.
            float fillWidth = size.X * t;
            if (fillWidth > 1f)
            {
                _fillStyle.BgColor = fill;
                _fillStyle.SetCornerRadiusAll(radius);
                DrawStyleBox(_fillStyle, new Rect2(Vector2.Zero, new Vector2(fillWidth, size.Y)));
            }

            // Optional segmented tick dividers.
            int segments = _owner.Segments;
            if (segments > 1)
            {
                Color divider = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.78f);
                for (int i = 1; i < segments; i++)
                {
                    float x = size.X * i / segments;
                    DrawLine(new Vector2(x, 0f), new Vector2(x, size.Y), divider, 1.5f);
                }
            }

            // Subtle outline.
            DrawRect(new Rect2(Vector2.Zero, size), UiPalette.BorderSubtle, filled: false, width: 1f);
        }
    }

    private readonly Label _titleLabel;
    private readonly BarTrack _track;
    private readonly Label _valueLabel;

    private float _value;
    private float _minValue;
    private float _maxValue = 100f;
    private int _segments;
    private Color? _customFillColor;
    private string _valueFormat = "0";
    private bool _showValueLabel = true;

    /// <summary>Optional left-side label (hidden when empty).</summary>
    public string Title
    {
        get => _titleLabel.Text;
        set
        {
            _titleLabel.Text = value ?? string.Empty;
            _titleLabel.Visible = !string.IsNullOrEmpty(_titleLabel.Text);
        }
    }

    /// <summary>Current bar value in [<see cref="MinValue"/>, <see cref="MaxValue"/>].</summary>
    public float Value
    {
        get => _value;
        set
        {
            _value = value;
            UpdateReadout();
        }
    }

    /// <summary>Lower bound of the bar range (default <c>0</c>).</summary>
    public float MinValue
    {
        get => _minValue;
        set
        {
            _minValue = value;
            UpdateReadout();
        }
    }

    /// <summary>Upper bound of the bar range (default <c>100</c>).</summary>
    public float MaxValue
    {
        get => _maxValue;
        set
        {
            _maxValue = value;
            UpdateReadout();
        }
    }

    /// <summary>Number of equal tick segments to draw across the bar (<c>0</c> or <c>1</c> = smooth).</summary>
    public int Segments
    {
        get => _segments;
        set
        {
            _segments = Math.Max(0, value);
            _track.QueueRedraw();
        }
    }

    /// <summary>Optional fixed fill color; when <c>null</c>, uses the semantic danger/warn/good ramp.</summary>
    public Color? CustomFillColor
    {
        get => _customFillColor;
        set
        {
            _customFillColor = value;
            _track.QueueRedraw();
        }
    }

    /// <summary>Numeric format string for the right-side readout (e.g. <c>"0"</c>, <c>"0%"</c>, <c>"0.0"</c>).</summary>
    public string ValueFormat
    {
        get => _valueFormat;
        set
        {
            _valueFormat = string.IsNullOrEmpty(value) ? "0" : value;
            UpdateReadout();
        }
    }

    /// <summary>Shows or hides the right-aligned tabular value label.</summary>
    public bool ShowValueLabel
    {
        get => _showValueLabel;
        set
        {
            _showValueLabel = value;
            _valueLabel.Visible = value;
        }
    }

    /// <summary>Bar thickness in pixels (default <c>10</c>).</summary>
    public float BarHeight
    {
        get => _track.CustomMinimumSize.Y;
        set => _track.CustomMinimumSize = new Vector2(_track.CustomMinimumSize.X, MathF.Max(4f, value));
    }

    /// <summary>Normalized fill ratio clamped to [0, 1].</summary>
    public float NormalizedValue
    {
        get
        {
            float span = _maxValue - _minValue;
            if (span <= 1e-6f) return 0f;
            return Math.Clamp((_value - _minValue) / span, 0f, 1f);
        }
    }

    public StatBar()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        Alignment = AlignmentMode.Center;
        MouseFilter = MouseFilterEnum.Ignore;
        AddThemeConstantOverride("separation", UiPalette.SpaceSm);

        _titleLabel = new Label
        {
            Visible = false,
            CustomMinimumSize = new Vector2(110f, 0f),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _titleLabel.AddThemeFontOverride("font", UiTheme.BodyMedium);
        _titleLabel.AddThemeFontSizeOverride("font_size", 13);
        _titleLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        AddChild(_titleLabel);

        _track = new BarTrack(this);
        AddChild(_track);

        _valueLabel = new Label
        {
            Text = "0",
            CustomMinimumSize = new Vector2(44f, 0f),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _valueLabel.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        _valueLabel.AddThemeFontSizeOverride("font_size", 13);
        _valueLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        AddChild(_valueLabel);
    }

    /// <summary>Convenience setter to update value, range, and optional custom text in one call.</summary>
    public void SetValue(float value, float maxValue = 100f, float minValue = 0f, string? customValueText = null)
    {
        _minValue = minValue;
        _maxValue = maxValue;
        _value = value;
        if (customValueText is not null)
        {
            _valueLabel.Text = customValueText;
            _track.QueueRedraw();
        }
        else
        {
            UpdateReadout();
        }
    }

    internal Color ResolveFillColor(float normalized)
    {
        if (_customFillColor.HasValue)
        {
            return _customFillColor.Value;
        }

        if (normalized >= 0.72f) return UiPalette.SemanticGood;
        if (normalized >= 0.42f) return UiPalette.SemanticWarn;
        return UiPalette.SemanticDanger;
    }

    private void UpdateReadout()
    {
        _valueLabel.Text = _valueFormat.EndsWith('%')
            ? $"{NormalizedValue * 100f:0}%"
            : _value.ToString(_valueFormat);
        _track.QueueRedraw();
    }
}
