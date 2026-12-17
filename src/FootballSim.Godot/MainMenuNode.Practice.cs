using System;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.Training;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Stage U2 Practice &amp; Drills page: card-based drill selector with icons, focus/difficulty tags,
/// concise descriptions, and immediate Start Drill CTAs.
/// </summary>
public partial class MainMenuNode
{
    internal void ShowPractice()
    {
        CloseCaptureOverlaySilent();
        _backdrop.SetClubTint(null);

        BeginPage(
            Page.Practice,
            new FooterHintItem(InputPromptGlyph.Navigate, "Navigate"),
            new FooterHintItem(InputPromptGlyph.Accept, "Start Drill"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Back"));

        AddSubPageHeader(
            "PRACTICE & DRILLS",
            "Open training pitch with instant respawn — sharpen shooting, dribbling, passing, and finishing.",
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

        Button? firstStartButton = null;
        for (int i = 0; i < TrainingDrillRegistry.All.Count; i++)
        {
            TrainingDrill drill = TrainingDrillRegistry.All[i];
            (Control card, Button startBtn) = BuildDrillCard(drill);
            grid.AddChild(card);

            if (firstStartButton is null && drill.IsAvailable)
            {
                firstStartButton = startBtn;
            }
        }

        // Subtle footer info strip for upcoming drill extensibility.
        var infoStrip = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        infoStrip.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        _pageHost.AddChild(infoStrip);

        var infoRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        infoRow.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        infoStrip.AddChild(infoRow);

        infoRow.AddChild(CreateIconBadge("ball", 20, UiPalette.AccentPrimary));

        var infoLabel = new Label
        {
            Text = "Score or send the ball out of bounds to respawn cleanly near the box. Press Pause at any time to return to the menu.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        infoLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        infoLabel.AddThemeFontSizeOverride("font_size", 13);
        infoLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        infoRow.AddChild(infoLabel);

        RegisterPageFocus(firstStartButton);
    }

    private (Control Card, Button StartButton) BuildDrillCard(TrainingDrill drill)
    {
        var card = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 210f)
        };
        card.AddThemeStyleboxOverride("panel", UiTheme.Card());

        var stack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        card.AddChild(stack);

        // Top row: Icon + Title + Availability badge
        var topRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        topRow.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        stack.AddChild(topRow);

        bool isGoalkeeperDrill = drill.Id.Contains("gk", StringComparison.OrdinalIgnoreCase);
        topRow.AddChild(CreateIconBadge(isGoalkeeperDrill ? "shield-fallback" : "target", 26, UiPalette.AccentPrimary));

        var title = new Label
        {
            Text = drill.Title.ToUpperInvariant(),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        };
        UiTheme.ApplyDisplayFont(title, 24);
        title.AddThemeColorOverride("font_color", drill.IsAvailable ? UiPalette.TextPrimary : UiPalette.TextMuted);
        topRow.AddChild(title);

        topRow.AddChild(drill.IsAvailable
            ? CreatePillBadge(
                "LIVE",
                UiPalette.WithAlpha(UiPalette.SemanticGood, 0.16f),
                UiPalette.WithAlpha(UiPalette.SemanticGood, 0.45f),
                UiPalette.SemanticGood)
            : CreatePillBadge("COMING SOON"));

        // Focus / Difficulty tag pills
        var tagsRow = new HBoxContainer();
        tagsRow.AddThemeConstantOverride("separation", UiPalette.SpaceXs + 2);
        stack.AddChild(tagsRow);

        foreach (string tag in DescribeDrillTags(drill))
        {
            tagsRow.AddChild(CreatePillBadge(tag));
        }

        // Concise description
        var desc = new Label
        {
            Text = DescribeDrillDetails(drill),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        desc.AddThemeFontOverride("font", UiTheme.BodyFont);
        desc.AddThemeFontSizeOverride("font_size", 14);
        desc.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        stack.AddChild(desc);

        // Immediate Start Drill CTA
        var actionRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        stack.AddChild(actionRow);

        TrainingDrill captured = drill;
        var startBtn = new Button
        {
            Text = drill.IsAvailable ? "Start Drill" : "Unavailable",
            Icon = UiIcons.GetIcon("play"),
            Disabled = !drill.IsAvailable,
            CustomMinimumSize = new Vector2(154f, 40f),
            FocusMode = drill.IsAvailable ? FocusModeEnum.All : FocusModeEnum.None
        };
        if (drill.IsAvailable)
        {
            UiTheme.ApplyPrimaryButton(startBtn);
        }
        else
        {
            UiTheme.ApplySecondaryButton(startBtn);
        }
        startBtn.Pressed += () => StartDrill(captured);
        actionRow.AddChild(startBtn);

        return (card, startBtn);
    }

    private static string[] DescribeDrillTags(TrainingDrill drill)
    {
        if (string.Equals(drill.Id, FreeTrainingDrill.DrillId, StringComparison.OrdinalIgnoreCase))
        {
            return new[] { "OPEN PITCH", "FINISHING", "DRIBBLING" };
        }

        if (string.Equals(drill.Id, FreeTrainingGoalkeeperDrill.DrillId, StringComparison.OrdinalIgnoreCase))
        {
            return new[] { "1v1 FINISHING", "LIVE KEEPER", "SHOT VARIETY" };
        }

        return new[] { "SKILL DRILL", "TRAINING" };
    }

    private static string DescribeDrillDetails(TrainingDrill drill)
    {
        if (string.Equals(drill.Id, FreeTrainingDrill.DrillId, StringComparison.OrdinalIgnoreCase))
        {
            return "Empty pitch with one controllable outfield player, ball, and goal. Ideal for practicing finesse shots, chips, knock-ons, body feints, and close control.";
        }

        if (string.Equals(drill.Id, FreeTrainingGoalkeeperDrill.DrillId, StringComparison.OrdinalIgnoreCase))
        {
            return "Face an active AI goalkeeper in open-pitch 1v1 finishing. Test placement, power curves, chips, and angle-closing reactions.";
        }

        return drill.Description;
    }

    private void StartDrill(TrainingDrill drill)
    {
        GameSession.PendingDrillId = drill.Id;
        GetTree().ChangeSceneToFile(GameSession.FreeTrainingScene);
    }
}
