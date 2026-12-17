using System;
using FootballSim.GodotClient.Ui;
using FootballSim.World.Players;
using FootballSim.World.World;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>Button visual tier for Career screens, delegating directly to <see cref="UiTheme"/>.</summary>
public enum CareerButtonStyle
{
    Primary,
    Secondary,
    Ghost,
    Danger
}

/// <summary>
/// Thin Career-domain widget builders on top of the shared <see cref="UiPalette"/> / <see cref="UiTheme"/>
/// "Liquid Glass Broadcast" design system. Contains zero legacy colors or ad-hoc chrome.
/// </summary>
public static class CareerUi
{
    /// <summary>Removes and frees all child nodes of <paramref name="parent"/>.</summary>
    public static void Clear(Node parent)
    {
        foreach (Node child in parent.GetChildren())
        {
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }

    /// <summary>Creates a horizontal container with standard broadcast spacing.</summary>
    public static HBoxContainer Row(Node? parent = null, int separation = UiPalette.SpaceSm)
    {
        var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", separation);
        parent?.AddChild(row);
        return row;
    }

    /// <summary>Creates a vertical container with standard broadcast spacing.</summary>
    public static VBoxContainer Column(Node? parent = null, int separation = UiPalette.SpaceSm)
    {
        var col = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        col.AddThemeConstantOverride("separation", separation);
        parent?.AddChild(col);
        return col;
    }

    /// <summary>Adds an uppercase broadcast display section heading with optional monochrome icon.</summary>
    public static HBoxContainer SectionHeader(Node parent, string text, string? iconName = null, int fontSize = 18)
    {
        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Begin
        };
        row.AddThemeConstantOverride("separation", 8);

        if (!string.IsNullOrWhiteSpace(iconName))
        {
            var icon = new TextureRect
            {
                Texture = UiIcons.GetIcon(iconName),
                CustomMinimumSize = new Vector2(16f, 16f),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                Modulate = UiPalette.AccentPrimary,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            row.AddChild(icon);
        }

        var label = new Label
        {
            Text = text.ToUpperInvariant(),
            VerticalAlignment = VerticalAlignment.Center
        };
        UiTheme.ApplyDisplayFont(label, fontSize);
        label.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        row.AddChild(label);

        var rule = new ColorRect
        {
            Color = UiPalette.BorderSubtle,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        row.AddChild(rule);

        parent.AddChild(row);
        return row;
    }

    /// <summary>Adds a wrapped Inter body paragraph.</summary>
    public static Label BodyText(Node parent, string text, int fontSize = 13, Color? color = null, bool bold = false)
    {
        var label = new Label
        {
            Text = text,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        label.AddThemeFontOverride("font", bold ? UiTheme.BodySemiBold : UiTheme.BodyFont);
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color ?? UiPalette.TextSecondary);
        parent.AddChild(label);
        return label;
    }

    /// <summary>Creates a styled broadcast card container and returns its inner vertical content stack.</summary>
    public static VBoxContainer AddCard(Node parent, bool elevated = false, int separation = 10)
    {
        var panel = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", elevated ? UiTheme.ElevatedCard() : UiTheme.Card());
        parent.AddChild(panel);

        var stack = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", separation);
        panel.AddChild(stack);
        return stack;
    }

    /// <summary>Creates a compact architectural pill badge (2px radius, neutral dark glass by default).</summary>
    public static Label MakePill(
        string text,
        Color? fgColor = null,
        Color? bgColor = null,
        Color? borderColor = null,
        bool tabular = false,
        int fontSize = 11)
    {
        var pill = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        pill.AddThemeFontOverride("font", tabular ? UiTheme.BodyTabularFont : UiTheme.BodySemiBold);
        pill.AddThemeFontSizeOverride("font_size", fontSize);
        pill.AddThemeColorOverride("font_color", fgColor ?? UiPalette.TextPrimary);
        pill.AddThemeStyleboxOverride(
            "normal",
            UiTheme.PillBadge(
                bgColor ?? UiPalette.SurfacePressed,
                borderColor ?? UiPalette.BorderStrong));
        return pill;
    }

    /// <summary>
    /// Creates a clean neutral dark-glass OVR badge with crisp gold tabular numerals
    /// (avoiding muddy olive-brown translucent gold fills over dark blue).
    /// </summary>
    public static PanelContainer MakeOvrBadge(int overall, int fontSize = 16, string prefix = "OVR ")
    {
        var box = new PanelContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        var style = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfacePressed,
            BorderColor = UiPalette.WithAlpha(UiPalette.AccentGold, 0.55f),
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 3,
            ContentMarginBottom = 3
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(UiPalette.RadiusPill);
        box.AddThemeStyleboxOverride("panel", style);

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("separation", 4);
        box.AddChild(row);

        if (!string.IsNullOrEmpty(prefix))
        {
            var tag = new Label
            {
                Text = prefix.Trim(),
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            tag.AddThemeFontOverride("font", UiTheme.BodySemiBold);
            tag.AddThemeFontSizeOverride("font_size", Math.Max(10, fontSize - 6));
            tag.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            row.AddChild(tag);
        }

        var num = new Label
        {
            Text = overall > 0 ? overall.ToString() : "—",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        UiTheme.ApplyDisplayFont(num, fontSize, tabular: true);
        num.AddThemeColorOverride("font_color", UiPalette.AccentGold);
        row.AddChild(num);

        return box;
    }

    /// <summary>Creates a semantic position pill (GK gold, DEF cool blue, MID emerald, FWD coral).</summary>
    public static Label MakePositionPill(string positionCode)
    {
        string code = string.IsNullOrWhiteSpace(positionCode) ? "—" : positionCode.Trim().ToUpperInvariant();
        Color accent = code switch
        {
            "GK" => UiPalette.AccentGold,
            "CB" or "LB" or "RB" or "LWB" or "RWB" => new Color(0.42f, 0.72f, 0.98f, 1f),
            "CDM" or "CM" or "CAM" or "LM" or "RM" => UiPalette.AccentPrimary,
            "LW" or "RW" or "ST" or "CF" => new Color(0.98f, 0.52f, 0.44f, 1f),
            _ => UiPalette.TextSecondary
        };

        return MakePill(
            code,
            fgColor: accent,
            bgColor: UiPalette.SurfacePressed,
            borderColor: UiPalette.WithAlpha(accent, 0.50f),
            fontSize: 11);
    }

    /// <summary>Creates a procedural club crest control or a clean neutral unattached shield.</summary>
    public static Control MakeClubBadge(WorldClub? club, int displaySize = 40)
    {
        if (club is null)
        {
            return MakeUnattachedBadge(displaySize);
        }

        var crest = new ClubCrestControl();
        crest.SetClub(
            club.Id.Value,
            club.Name,
            club.ShortCode,
            club.PrimaryColor,
            club.SecondaryColor,
            displaySize);
        return crest;
    }

    /// <summary>Creates a procedural club crest from save-slot sidecar metadata, or an unattached badge.</summary>
    public static Control MakeClubBadgeFromMeta(
        int clubId,
        string clubName,
        string shortCode,
        string primaryHex,
        string secondaryHex,
        int displaySize = 44)
    {
        if (clubId <= 0 || string.IsNullOrWhiteSpace(primaryHex))
        {
            return MakeUnattachedBadge(displaySize);
        }

        Color primary = Color.FromHtml(primaryHex);
        Color secondary = string.IsNullOrWhiteSpace(secondaryHex) ? UiPalette.TextPrimary : Color.FromHtml(secondaryHex);
        string code = string.IsNullOrWhiteSpace(shortCode)
            ? (clubName.Length >= 3 ? clubName[..3].ToUpperInvariant() : clubName.ToUpperInvariant())
            : shortCode;

        var crest = new ClubCrestControl();
        crest.SetClub(clubId, clubName, code, primary, secondary, displaySize);
        return crest;
    }

    /// <summary>Neutral monochrome shield badge for unattached / free-agent players.</summary>
    public static PanelContainer MakeUnattachedBadge(int displaySize = 40)
    {
        var box = new PanelContainer
        {
            CustomMinimumSize = new Vector2(displaySize, displaySize),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        var style = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfacePressed,
            BorderColor = UiPalette.BorderStrong,
            ContentMarginLeft = 6,
            ContentMarginRight = 6,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(UiPalette.RadiusMd);
        box.AddThemeStyleboxOverride("panel", style);

        var icon = new TextureRect
        {
            Texture = UiIcons.GetIcon("shield-fallback"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            Modulate = UiPalette.TextMuted,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        box.AddChild(icon);
        return box;
    }

    /// <summary>Adds a two-column key/value metadata row.</summary>
    public static HBoxContainer KeyValueRow(
        Node parent,
        string key,
        string value,
        Color? valueColor = null,
        bool tabularValue = false,
        float keyWidth = 148f)
    {
        var row = Row(parent, UiPalette.SpaceSm);

        var keyLabel = new Label
        {
            Text = key,
            CustomMinimumSize = new Vector2(keyWidth, 0f),
            VerticalAlignment = VerticalAlignment.Center
        };
        keyLabel.AddThemeFontOverride("font", UiTheme.BodyMedium);
        keyLabel.AddThemeFontSizeOverride("font_size", 13);
        keyLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        row.AddChild(keyLabel);

        var valLabel = new Label
        {
            Text = value,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        };
        valLabel.AddThemeFontOverride("font", tabularValue ? UiTheme.BodyTabularFont : UiTheme.BodySemiBold);
        valLabel.AddThemeFontSizeOverride("font_size", 13);
        valLabel.AddThemeColorOverride("font_color", valueColor ?? UiPalette.TextPrimary);
        row.AddChild(valLabel);

        return row;
    }

    /// <summary>Creates a styled button wired to <paramref name="onPressed"/> with full gamepad focus.</summary>
    public static Button MakeButton(
        Node parent,
        string text,
        Action onPressed,
        CareerButtonStyle style = CareerButtonStyle.Secondary,
        string? iconName = null,
        bool enabled = true,
        float minHeight = 36f,
        float minWidth = 0f)
    {
        var button = new Button
        {
            Text = text,
            Disabled = !enabled,
            FocusMode = Control.FocusModeEnum.All,
            CustomMinimumSize = new Vector2(minWidth, minHeight)
        };

        if (!string.IsNullOrWhiteSpace(iconName))
        {
            button.Icon = UiIcons.GetIcon(iconName);
            button.ExpandIcon = false;
            button.AddThemeConstantOverride("icon_max_width", 16);
            button.AddThemeConstantOverride("h_separation", 8);
        }

        switch (style)
        {
            case CareerButtonStyle.Primary:
                UiTheme.ApplyPrimaryButton(button);
                break;
            case CareerButtonStyle.Ghost:
                UiTheme.ApplyGhostButton(button);
                break;
            case CareerButtonStyle.Danger:
                UiTheme.ApplyDangerButton(button);
                break;
            default:
                UiTheme.ApplySecondaryButton(button);
                break;
        }

        button.Pressed += onPressed;
        parent.AddChild(button);
        return button;
    }

    /// <summary>Creates a crisp tabular cell label for league tables, squad rosters, and history ledgers.</summary>
    public static Label TableCell(
        string text,
        Color? color = null,
        bool tabular = false,
        bool header = false,
        HorizontalAlignment align = HorizontalAlignment.Left,
        float minWidth = 0f)
    {
        var label = new Label
        {
            Text = text,
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = minWidth > 0f,
            CustomMinimumSize = new Vector2(minWidth, 0f)
        };
        label.AddThemeFontOverride("font", header ? UiTheme.BodySemiBold : tabular ? UiTheme.BodyTabularFont : UiTheme.BodyFont);
        label.AddThemeFontSizeOverride("font_size", header ? 11 : 12);
        label.AddThemeColorOverride("font_color", color ?? (header ? UiPalette.TextSecondary : UiPalette.TextPrimary));
        return label;
    }

    /// <summary>Maps a <see cref="PlayerPosition"/> to a <see cref="PositionZonePreview"/> shirt number (1..11).</summary>
    public static int PositionToShirtSlot(PlayerPosition position) => position switch
    {
        PlayerPosition.GK => 1,
        PlayerPosition.RB => 2,
        PlayerPosition.LB => 3,
        PlayerPosition.CB => 4,
        PlayerPosition.CDM => 6,
        PlayerPosition.RW => 7,
        PlayerPosition.CM => 8,
        PlayerPosition.ST => 9,
        PlayerPosition.CAM => 10,
        PlayerPosition.LW => 11,
        _ => 9
    };
}
