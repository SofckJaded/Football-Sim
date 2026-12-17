using FootballSim.GodotClient.Ui;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Small always-on FPS / frame-time readout for gameplay scenes (match and Free Training).
/// Styled with tabular Inter numerals inside a subtle translucent dark-slate pill in the top-right
/// corner, automatically respecting <see cref="GameSettings.ShowFpsCounter"/>.
/// </summary>
public sealed partial class FpsCounter : Label
{
    private const double RefreshSeconds = 0.25;
    private const float Width = 128f;
    private const float Height = 20f;
    private const float Margin = 12f;

    private double _elapsedSeconds;
    private double _accumulatedFrameSeconds;
    private int _frames;

    /// <summary>Creates the readout and adds it to the top-right of <paramref name="canvas"/>.</summary>
    public static FpsCounter Attach(CanvasLayer canvas)
    {
        var pillStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceSolid, 0.80f),
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = 8f,
            ContentMarginRight = 8f,
            ContentMarginTop = 2f,
            ContentMarginBottom = 2f
        };
        pillStyle.SetBorderWidthAll(1);
        pillStyle.SetCornerRadiusAll(UiPalette.RadiusSm);

        var counter = new FpsCounter
        {
            Text = "--- FPS  --.- ms",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(Width, Height),
            Size = new Vector2(Width, Height),
            Visible = GameSettings.ShowFpsCounter
        };
        counter.AddThemeStyleboxOverride("normal", pillStyle);
        counter.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        counter.AddThemeFontSizeOverride("font_size", 10);
        counter.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        canvas.AddChild(counter);

        // Fixed top-right footprint (14..36 px vertically, clearing MatchDebugPanel at 40 px).
        counter.SetAnchorsPreset(LayoutPreset.TopRight);
        counter.OffsetLeft = -Width - Margin;
        counter.OffsetRight = -Margin;
        counter.OffsetTop = Margin;
        counter.OffsetBottom = Margin + Height;
        return counter;
    }

    public override void _Process(double delta)
    {
        bool shouldShow = GameSettings.ShowFpsCounter;
        if (Visible != shouldShow)
        {
            Visible = shouldShow;
        }

        if (!shouldShow)
            return;

        _elapsedSeconds += delta;
        _accumulatedFrameSeconds += delta;
        _frames++;
        if (_elapsedSeconds < RefreshSeconds)
            return;

        double meanSeconds = _frames > 0 ? _accumulatedFrameSeconds / _frames : 0.0;
        double fps = meanSeconds > 1e-9 ? 1.0 / meanSeconds : 0.0;
        Text = fps >= 100.0
            ? $"{fps:0} FPS  {meanSeconds * 1000.0:0.0} ms"
            : $"{fps:0.0} FPS  {meanSeconds * 1000.0:0.0} ms";

        _elapsedSeconds = 0.0;
        _accumulatedFrameSeconds = 0.0;
        _frames = 0;
    }
}
