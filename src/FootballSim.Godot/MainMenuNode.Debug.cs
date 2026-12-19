using System;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Developer &amp; Diagnostics hub page opened from the Main Menu's "Debug" utility button.
/// Hosts the close-up 3D Model &amp; Kit Showcase (Stages V1–V4) alongside tactical AI test scenarios.
/// </summary>
public partial class MainMenuNode
{
    internal void ShowDebugMenu()
    {
        CloseCaptureOverlaySilent();
        CloseClubBrowserSilent();
        _backdrop.SetClubTint(UiPalette.AccentGold, UiPalette.AccentPrimary);

        BeginPage(
            Page.Debug,
            new FooterHintItem(InputPromptGlyph.Navigate, "Navigate"),
            new FooterHintItem(InputPromptGlyph.Accept, "Launch"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Back"));

        AddSubPageHeader(
            "DEBUG & DIAGNOSTICS",
            "Close-up visual inspection for player rigs & club kits (Stages V1–V4), plus isolated AI test scenarios.",
            ShowMainMenu);

        var scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        _pageHost.AddChild(scroll);
        UiFocusManager.SetPrimaryScrollHost(scroll);

        var grid = new GridContainer
        {
            Columns = 2,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        grid.AddThemeConstantOverride("h_separation", UiPalette.SpaceMd);
        grid.AddThemeConstantOverride("v_separation", UiPalette.SpaceMd);
        scroll.AddChild(grid);

        (Control showcaseCard, Button showcaseBtn) = BuildDebugScenarioCard(
            title: "MODEL & KIT SHOWCASE",
            badgeText: "STAGES V1–V4",
            badgeColor: UiPalette.AccentPrimary,
            iconName: "user",
            tags: new[] { "CLOSE-UP ORBIT", "CLUB KITS", "CLASH TEST", "HEIGHT & POSES" },
            description:
                "Interactive 360° close-up stage on stadium turf. Pick any Home & Away club, test automatic kit-clash resolution, inspect crests, numbers, surnames, rig silhouettes, hairstyles, heights, and live solver poses.",
            ctaText: "Open Showcase",
            onLaunch: StartModelShowcase);
        grid.AddChild(showcaseCard);

        (Control oneTwoCard, Button _) = BuildDebugScenarioCard(
            title: "ONE-TWO (2V1) SCENARIO",
            badgeText: "AI DIAGNOSTIC",
            badgeColor: UiPalette.AccentGold,
            iconName: "wrench",
            tags: new[] { "TIGHT SPACE", "GIVE & GO", "F5–F11 TOOLS" },
            description:
                "Isolated tight-space 2v1 combination scenario for inspecting give-and-go timing, into-space passing lanes, and defender commitment. Supports live variant switching (F10) and diagnostic report export (F11).",
            ctaText: "Launch Scenario",
            onLaunch: StartOneTwoDebugScenario);
        grid.AddChild(oneTwoCard);

        var infoStrip = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        infoStrip.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        _pageHost.AddChild(infoStrip);

        var infoRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        infoRow.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        infoStrip.AddChild(infoRow);

        infoRow.AddChild(CreateIconBadge("wrench", 20, UiPalette.AccentGold));

        var infoLabel = new Label
        {
            Text = "Developer tools can be hidden anytime under Settings → Display & HUD → Show Developer Tools. Inside Model Showcase, drag to orbit, scroll to zoom (1.8 m–34 m), press Space to spin, and Tab to hide the UI.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        infoLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        infoLabel.AddThemeFontSizeOverride("font_size", 13);
        infoLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        infoRow.AddChild(infoLabel);

        RegisterPageFocus(showcaseBtn);
    }

    private (Control Card, Button LaunchButton) BuildDebugScenarioCard(
        string title,
        string badgeText,
        Color badgeColor,
        string iconName,
        string[] tags,
        string description,
        string ctaText,
        Action onLaunch)
    {
        var card = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 230f)
        };
        card.AddThemeStyleboxOverride("panel", UiTheme.Card());

        var stack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        card.AddChild(stack);

        var topRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        topRow.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        stack.AddChild(topRow);

        topRow.AddChild(CreateIconBadge(iconName, 26, badgeColor));

        var titleLabel = new Label
        {
            Text = title,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        };
        UiTheme.ApplyDisplayFont(titleLabel, 24);
        titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        topRow.AddChild(titleLabel);

        topRow.AddChild(CreatePillBadge(
            badgeText,
            UiPalette.WithAlpha(badgeColor, 0.16f),
            UiPalette.WithAlpha(badgeColor, 0.45f),
            badgeColor));

        var tagsRow = new HBoxContainer();
        tagsRow.AddThemeConstantOverride("separation", UiPalette.SpaceXs + 2);
        stack.AddChild(tagsRow);

        for (int i = 0; i < tags.Length; i++)
        {
            tagsRow.AddChild(CreatePillBadge(tags[i]));
        }

        var descLabel = new Label
        {
            Text = description,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        descLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        descLabel.AddThemeFontSizeOverride("font_size", 14);
        descLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        stack.AddChild(descLabel);

        var actionRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        stack.AddChild(actionRow);

        var launchBtn = new Button
        {
            Text = ctaText,
            Icon = UiIcons.GetIcon("play"),
            CustomMinimumSize = new Vector2(170f, 40f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplyPrimaryButton(launchBtn);
        launchBtn.Pressed += onLaunch;
        actionRow.AddChild(launchBtn);

        return (card, launchBtn);
    }

    private void StartModelShowcase()
    {
        GameSession.PendingCareerMatch = null;
        GameSession.PendingQuickMatchTeams = null;
        GameSession.PendingScenarioKey = null;
        GetTree().ChangeSceneToFile(GameSession.ModelShowcaseScene);
    }
}
