using System;
using FootballSim.World.Data;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Lightweight reusable widget that displays a cached procedural club crest from <see cref="ClubCrestGenerator"/>
/// at a crisp square size without allocating per-frame resources. For large display sizes (&gt;= 64px), overlays
/// crisp vector <see cref="UiTheme.DisplayFont"/> monogram typography over the crest banner band.
/// </summary>
public partial class ClubCrestControl : TextureRect
{
    private const int VectorMonogramMinSize = 64;

    private readonly Label _monogramLabel;

    public ClubCrestControl()
    {
        ExpandMode = ExpandModeEnum.IgnoreSize;
        StretchMode = StretchModeEnum.KeepAspectCentered;
        TextureFilter = TextureFilterEnum.LinearWithMipmaps;
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;

        _monogramLabel = new Label
        {
            Visible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            ClipText = true,
            AnchorLeft = 0.16f,
            AnchorRight = 0.84f,
            AnchorTop = 0.43f,
            AnchorBottom = 0.67f,
            OffsetLeft = 0f,
            OffsetRight = 0f,
            OffsetTop = 0f,
            OffsetBottom = 0f
        };
        _monogramLabel.AddThemeFontOverride("font", UiTheme.DisplayFont);
        AddChild(_monogramLabel);
    }

    /// <summary>Binds this widget to a club using Godot <see cref="Color"/> kit colours.</summary>
    public void SetClub(
        int clubId,
        string name,
        string shortCode,
        Color primary,
        Color secondary,
        int displaySize = 40)
    {
        CustomMinimumSize = new Vector2(displaySize, displaySize);
        if (clubId <= QuickMatchWorld.GenericClubId)
        {
            SetGeneric(isAway: false, displaySize);
            return;
        }

        int rasterSize = Math.Max(128, displaySize * 2);
        Texture = ClubCrestGenerator.GetCrest(clubId, name, shortCode, primary, secondary, rasterSize);

        CrestRecipe recipe = ClubCrestGenerator.DeriveRecipe(clubId, name, shortCode, primary, secondary);
        ApplyVectorMonogram(recipe, displaySize);
    }

    /// <summary>Binds this widget to a club using Godot-free <see cref="RgbColor"/> kit colours.</summary>
    public void SetClub(
        int clubId,
        string name,
        string shortCode,
        RgbColor primary,
        RgbColor secondary,
        int displaySize = 40) =>
        SetClub(clubId, name, shortCode, UiPalette.FromRgb(primary), UiPalette.FromRgb(secondary), displaySize);

    /// <summary>Binds this widget directly to a <see cref="QuickMatchClubEntry"/>.</summary>
    public void SetClub(QuickMatchClubEntry entry, int displaySize = 40) =>
        SetClub(entry.ClubId, entry.Name, entry.ShortCode, entry.PrimaryColor, entry.SecondaryColor, displaySize);

    /// <summary>Displays the generic Home or Away fallback shield.</summary>
    public void SetGeneric(bool isAway, int displaySize = 40)
    {
        CustomMinimumSize = new Vector2(displaySize, displaySize);
        int rasterSize = Math.Max(128, displaySize * 2);
        Texture = ClubCrestGenerator.GetGenericCrest(isAway, rasterSize);

        CrestRecipe recipe = isAway
            ? ClubCrestGenerator.DeriveRecipe(-2, "AWAY_GENERIC", "AWY", UiPalette.GenericAwayPrimary, UiPalette.GenericAwaySecondary)
            : ClubCrestGenerator.DeriveRecipe(-1, "HOME_GENERIC", "HOM", UiPalette.GenericHomePrimary, UiPalette.GenericHomeSecondary);
        ApplyVectorMonogram(recipe, displaySize);
    }

    private void ApplyVectorMonogram(CrestRecipe recipe, int displaySize)
    {
        if (displaySize < VectorMonogramMinSize || string.IsNullOrEmpty(recipe.ShortCode))
        {
            _monogramLabel.Visible = false;
            return;
        }

        float scaleFactor = recipe.Shape == CrestShieldShape.SplitDiamond ? 0.145f : 0.175f;
        int fontSize = Math.Clamp((int)MathF.Round(displaySize * scaleFactor), 10, 28);
        _monogramLabel.Text = recipe.ShortCode;
        _monogramLabel.AddThemeFontSizeOverride("font_size", fontSize);
        _monogramLabel.AddThemeColorOverride("font_color", recipe.MonogramFg);
        _monogramLabel.Visible = true;
    }
}
