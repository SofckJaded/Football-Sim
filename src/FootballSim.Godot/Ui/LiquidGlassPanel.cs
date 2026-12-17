using System;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Reusable "Liquid Glass Broadcast" container with sharp 2px architectural framing, single-pass
/// hardware-blurred frosted translucency, specular top-edge bevel, and optional dual-tone club
/// accent washes. Automatically falls back to a crisp dark-glass <see cref="StyleBoxFlat"/> in
/// headless verification runs.
/// </summary>
public partial class LiquidGlassPanel : PanelContainer
{
    private const string ShaderPath = "res://Ui/liquid_glass.gdshader";

    private static Shader? _cachedShader;
    private static bool _shaderAttempted;

    private readonly ColorRect _glassLayer;
    private readonly MarginContainer _contentMargin;
    private ShaderMaterial? _material;
    private bool _isHeadless;

    private Color _leftAccent = UiPalette.AccentPrimary;
    private Color _rightAccent = UiPalette.AccentPrimary;
    private float _washStrength = 0.17f;
    private float _topStripePx = 2f;
    private Color _tintColor = new(0.055f, 0.082f, 0.132f, 0.68f);
    private float _blurLod = 2.6f;
    private float _sheenStrength = 0.045f;

    /// <summary>Inner content margin container; add child layouts here or via <see cref="AddContent"/>.</summary>
    public MarginContainer ContentHost => _contentMargin;

    public LiquidGlassPanel()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;

        var fallbackStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceBase,
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = 0,
            ContentMarginRight = 0,
            ContentMarginTop = 0,
            ContentMarginBottom = 0
        };
        fallbackStyle.SetBorderWidthAll(1);
        fallbackStyle.SetCornerRadiusAll(UiPalette.RadiusMd);
        AddThemeStyleboxOverride("panel", fallbackStyle);

        _glassLayer = new ColorRect
        {
            Color = UiPalette.SurfaceBase,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _glassLayer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_glassLayer);

        _contentMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        SetPadding(0, 0, 0, 0);
        AddChild(_contentMargin);
    }

    public override void _Ready()
    {
        _isHeadless = string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);

        if (!_isHeadless)
        {
            Shader? shader = LoadShader();
            if (shader is not null)
            {
                _material = new ShaderMaterial { Shader = shader };
                _glassLayer.Material = _material;
                _glassLayer.Color = Colors.White;

                // Remove opaque fallback fill so the frosted glass shader owns the full surface cleanly.
                var transparentFrame = new StyleBoxEmpty();
                AddThemeStyleboxOverride("panel", transparentFrame);
                ApplyAllShaderParameters();
                SyncShaderSize();
            }
        }
    }

    public override void _Notification(int what)
    {
        if (what == NotificationResized)
        {
            SyncShaderSize();
        }
    }

    /// <summary>Sets the inner padding of <see cref="ContentHost"/> in pixels.</summary>
    public void SetPadding(int left, int right, int top, int bottom)
    {
        _contentMargin.AddThemeConstantOverride("margin_left", left);
        _contentMargin.AddThemeConstantOverride("margin_right", right);
        _contentMargin.AddThemeConstantOverride("margin_top", top);
        _contentMargin.AddThemeConstantOverride("margin_bottom", bottom);
    }

    /// <summary>Sets uniform inner padding on all four edges.</summary>
    public void SetPadding(int all) => SetPadding(all, all, all, all);

    /// <summary>Adds a child control directly into the glass panel's padded content area.</summary>
    public void AddContent(Control child)
    {
        _contentMargin.AddChild(child);
    }

    /// <summary>
    /// Configures the dual-tone ambient club glow and optional razor-sharp top accent stripe
    /// (drawn inside the glass shader so there is never any corner-clipping bleed).
    /// </summary>
    public void SetAccentTints(
        Color leftAccent,
        Color rightAccent,
        float washStrength = 0.17f,
        float topStripePx = 2f)
    {
        _leftAccent = leftAccent;
        _rightAccent = rightAccent;
        _washStrength = Math.Clamp(washStrength, 0f, 0.45f);
        _topStripePx = Math.Clamp(topStripePx, 0f, 6f);
        ApplyAllShaderParameters();
    }

    /// <summary>Adjusts glass opacity and blur intensity (higher tint alpha = darker/more legible).</summary>
    public void SetGlassStyle(Color tint, float blurLod = 2.6f, float sheenStrength = 0.045f)
    {
        _tintColor = tint;
        _blurLod = Math.Clamp(blurLod, 0f, 5f);
        _sheenStrength = Math.Clamp(sheenStrength, 0f, 0.15f);

        if (_material is null)
        {
            _glassLayer.Color = tint;
            return;
        }

        ApplyAllShaderParameters();
    }

    private void ApplyAllShaderParameters()
    {
        if (_material is null) return;
        _material.SetShaderParameter("left_accent", _leftAccent);
        _material.SetShaderParameter("right_accent", _rightAccent);
        _material.SetShaderParameter("accent_wash_strength", _washStrength);
        _material.SetShaderParameter("top_stripe_px", _topStripePx);
        _material.SetShaderParameter("tint_color", _tintColor);
        _material.SetShaderParameter("blur_lod", _blurLod);
        _material.SetShaderParameter("sheen_strength", _sheenStrength);
    }

    private void SyncShaderSize()
    {
        if (_material is null)
        {
            return;
        }

        Vector2 size = Size;
        if (size.X > 1f && size.Y > 1f)
        {
            _material.SetShaderParameter("panel_size", size);
        }
    }

    private static Shader? LoadShader()
    {
        if (_shaderAttempted)
        {
            return _cachedShader;
        }

        _shaderAttempted = true;
        if (ResourceLoader.Exists(ShaderPath))
        {
            _cachedShader = ResourceLoader.Load<Shader>(ShaderPath);
        }

        if (_cachedShader is null && FileAccess.FileExists(ShaderPath))
        {
            string code = FileAccess.GetFileAsString(ShaderPath);
            if (!string.IsNullOrWhiteSpace(code))
            {
                _cachedShader = new Shader { Code = code };
            }
        }

        return _cachedShader;
    }
}
