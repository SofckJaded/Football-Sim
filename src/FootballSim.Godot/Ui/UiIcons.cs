using System;
using System.Collections.Generic;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>Active input device family used to select matching prompt glyphs.</summary>
public enum InputDeviceFamily
{
    KeyboardMouse = 0,
    Xbox = 1,
    PlayStation = 2
}

/// <summary>Semantic input actions mapped to device-specific SVG prompt glyphs.</summary>
public enum InputPromptGlyph
{
    Accept,
    Cancel,
    Secondary,
    Tertiary,
    TabPrev,
    TabNext,
    TriggerLeft,
    TriggerRight,
    Pause,
    Navigate,
    Scroll,
    Mouse,
    Space,
    Tab
}

/// <summary>
/// Lazy-cached loader for the curated monochrome SVG UI icons (<c>res://Assets/Icons/</c>) and device-specific
/// input prompt glyphs (<c>res://Assets/Icons/Prompts/{Xbox,PlayStation,Keyboard}/</c>), with a safe fallback
/// texture for headless or missing-asset environments.
/// </summary>
public static class UiIcons
{
    private const string IconsRoot = "res://Assets/Icons/";
    private const string PromptsRoot = "res://Assets/Icons/Prompts/";

    /// <summary>All 26 curated UI/domain SVG icon names bundled under <c>Assets/Icons/</c>.</summary>
    public static readonly string[] KnownIconNames =
    {
        "ball", "calendar", "card-red", "card-yellow", "chevron-left", "chevron-right",
        "contract", "dumbbell", "exit", "filter", "help", "home", "mail", "play",
        "save", "search", "shield-fallback", "sliders", "sub-arrows", "table",
        "target", "trophy", "user", "users", "whistle", "wrench"
    };

    private static readonly Dictionary<string, Texture2D> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static Texture2D? _fallbackTexture;

    /// <summary>
    /// Returns the cached monochrome SVG icon for <paramref name="name"/> (with or without <c>.svg</c> suffix),
    /// or a safe fallback texture if unavailable.
    /// </summary>
    public static Texture2D GetIcon(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return FallbackTexture;
        }

        string normalized = NormalizeName(name);
        string path = $"{IconsRoot}{normalized}.svg";
        return LoadCached(path, allowFallback: true)!;
    }

    /// <summary>
    /// Attempts to load a named icon without falling back to the placeholder texture.
    /// Useful for startup verification and tests.
    /// </summary>
    public static bool TryLoadIcon(string name, out Texture2D? texture)
    {
        texture = null;
        if (string.IsNullOrWhiteSpace(name)) return false;

        string normalized = NormalizeName(name);
        string path = $"{IconsRoot}{normalized}.svg";
        texture = LoadCached(path, allowFallback: false);
        return texture is not null;
    }

    /// <summary>Returns the device-appropriate SVG glyph for a semantic <see cref="InputPromptGlyph"/>.</summary>
    public static Texture2D GetPrompt(InputPromptGlyph glyph, InputDeviceFamily device)
    {
        string folder = DeviceFolder(device);
        string file = PromptFileName(glyph, device);
        return LoadCached($"{PromptsRoot}{folder}/{file}.svg", allowFallback: true)!;
    }

    /// <summary>Returns a specific prompt SVG glyph by device family and raw filename (without <c>.svg</c>).</summary>
    public static Texture2D GetPromptByName(InputDeviceFamily device, string glyphName)
    {
        if (string.IsNullOrWhiteSpace(glyphName))
        {
            return FallbackTexture;
        }

        string folder = DeviceFolder(device);
        string normalized = NormalizeName(glyphName);
        return LoadCached($"{PromptsRoot}{folder}/{normalized}.svg", allowFallback: true)!;
    }

    /// <summary>Attempts to load a specific prompt SVG without falling back to the placeholder.</summary>
    public static bool TryLoadPrompt(InputPromptGlyph glyph, InputDeviceFamily device, out Texture2D? texture)
    {
        string folder = DeviceFolder(device);
        string file = PromptFileName(glyph, device);
        texture = LoadCached($"{PromptsRoot}{folder}/{file}.svg", allowFallback: false);
        return texture is not null;
    }

    /// <summary>Clears the texture cache.</summary>
    public static void ClearCache()
    {
        Cache.Clear();
    }

    /// <summary>
    /// Computes an aspect-preserving display size for a prompt glyph texture given <paramref name="targetHeight"/>,
    /// so wide keycaps (<c>Enter</c>, <c>Esc</c>, <c>Space</c>, <c>LB/RB</c>) never squash into a square box.
    /// </summary>
    public static Vector2 ComputePromptDisplaySize(Texture2D? texture, float targetHeight = 20f)
    {
        if (texture is null)
        {
            return new Vector2(targetHeight, targetHeight);
        }

        float h = texture.GetHeight();
        float w = texture.GetWidth();
        if (h <= 0f || w <= 0f)
        {
            return new Vector2(targetHeight, targetHeight);
        }

        float aspect = Math.Clamp(w / h, 0.85f, 2.2f);
        return new Vector2(MathF.Round(targetHeight * aspect), targetHeight);
    }

    private static Texture2D FallbackTexture => _fallbackTexture ??= CreateFallbackTexture();

    private static Texture2D? LoadCached(string resPath, bool allowFallback)
    {
        if (Cache.TryGetValue(resPath, out Texture2D? cached))
        {
            return cached;
        }

        Texture2D? loaded = null;

        // Decode SVGs directly at 4x HiDPI resolution with mipmaps so icons and keyboard/controller
        // glyphs stay razor-sharp from 720p up to 1440p/4K (Godot's default .import rasterizes at 1x).
        if (resPath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) && FileAccess.FileExists(resPath))
        {
            byte[] bytes = FileAccess.GetFileAsBytes(resPath);
            if (bytes.Length > 0)
            {
                var image = new Image();
                Error err = image.LoadSvgFromBuffer(bytes, scale: 4.0f);
                if (err == Error.Ok && !image.IsEmpty())
                {
                    image.GenerateMipmaps();
                    loaded = ImageTexture.CreateFromImage(image);
                }
            }
        }

        if (loaded is null && ResourceLoader.Exists(resPath))
        {
            loaded = ResourceLoader.Load<Texture2D>(resPath);
        }

        if (loaded is not null)
        {
            Cache[resPath] = loaded;
            return loaded;
        }

        return allowFallback ? FallbackTexture : null;
    }

    private static string DeviceFolder(InputDeviceFamily device) => device switch
    {
        InputDeviceFamily.Xbox => "Xbox",
        InputDeviceFamily.PlayStation => "PlayStation",
        _ => "Keyboard"
    };

    private static string PromptFileName(InputPromptGlyph glyph, InputDeviceFamily device) => (device, glyph) switch
    {
        (InputDeviceFamily.Xbox, InputPromptGlyph.Accept) => "a",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Cancel) => "b",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Secondary) => "x",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Tertiary) => "y",
        (InputDeviceFamily.Xbox, InputPromptGlyph.TabPrev) => "lb",
        (InputDeviceFamily.Xbox, InputPromptGlyph.TabNext) => "rb",
        (InputDeviceFamily.Xbox, InputPromptGlyph.TriggerLeft) => "lt",
        (InputDeviceFamily.Xbox, InputPromptGlyph.TriggerRight) => "rt",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Pause) => "start",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Navigate) => "dpad",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Scroll) => "rs",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Mouse) => "rs",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Space) => "a",
        (InputDeviceFamily.Xbox, InputPromptGlyph.Tab) => "rb",

        (InputDeviceFamily.PlayStation, InputPromptGlyph.Accept) => "cross",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Cancel) => "circle",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Secondary) => "square",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Tertiary) => "triangle",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.TabPrev) => "l1",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.TabNext) => "r1",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.TriggerLeft) => "l2",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.TriggerRight) => "r2",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Pause) => "options",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Navigate) => "dpad",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Scroll) => "rs",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Mouse) => "rs",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Space) => "cross",
        (InputDeviceFamily.PlayStation, InputPromptGlyph.Tab) => "r1",

        (_, InputPromptGlyph.Accept) => "enter",
        (_, InputPromptGlyph.Cancel) => "esc",
        (_, InputPromptGlyph.Secondary) => "space",
        (_, InputPromptGlyph.Tertiary) => "tab",
        (_, InputPromptGlyph.TabPrev) => "q",
        (_, InputPromptGlyph.TabNext) => "e",
        (_, InputPromptGlyph.TriggerLeft) => "q",
        (_, InputPromptGlyph.TriggerRight) => "e",
        (_, InputPromptGlyph.Pause) => "esc",
        (_, InputPromptGlyph.Navigate) => "arrows",
        (_, InputPromptGlyph.Scroll) => "mouse",
        (_, InputPromptGlyph.Mouse) => "mouse",
        (_, InputPromptGlyph.Space) => "space",
        (_, InputPromptGlyph.Tab) => "tab",
        _ => "enter"
    };

    private static string NormalizeName(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }
        return trimmed;
    }

    private static Texture2D CreateFallbackTexture()
    {
        const int size = 16;
        var image = Image.CreateEmpty(size, size, useMipmaps: false, Image.Format.Rgba8);
        image.Fill(new Color(0f, 0f, 0f, 0f));

        // Clean minimal hollow square so missing icons remain unobtrusive and tintable.
        var fg = new Color(1f, 1f, 1f, 0.85f);
        for (int i = 2; i < size - 2; i++)
        {
            image.SetPixel(i, 2, fg);
            image.SetPixel(i, size - 3, fg);
            image.SetPixel(2, i, fg);
            image.SetPixel(size - 3, i, fg);
        }

        return ImageTexture.CreateFromImage(image);
    }
}
