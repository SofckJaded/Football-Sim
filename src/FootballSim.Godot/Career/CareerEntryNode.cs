using System;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.World.Career;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Stage U6 Career Entry screen: full-viewport <see cref="BroadcastBackdrop"/>, save-slot cards with
/// procedural club crests, position pills, gold OVR badges, <see cref="ConfirmModal"/> delete confirmation,
/// prominent New Career card, and full keyboard/gamepad parity via <see cref="UiFocusManager"/>.
/// </summary>
public partial class CareerEntryNode : Control
{
    private BroadcastBackdrop _backdrop = null!;
    private ScrollContainer _scroll = null!;
    private VBoxContainer _body = null!;
    private Label _errorBanner = null!;
    private ConfirmModal _confirmModal = null!;
    private FooterHintBar _footer = null!;
    private int? _pendingDeleteSlot;
    private string _errorMessage = string.Empty;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        UiTheme.ApplyTo(this);
        UiFocusManager.Reset();

        BuildShell();
        RebuildContent();
    }

    public override void _ExitTree()
    {
        UiFocusManager.Reset();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_confirmModal.IsOpen || UiFocusManager.ModalDepth > 0)
        {
            return;
        }

        if (@event.IsActionPressed("ui_cancel", allowEcho: false))
        {
            GameSession.ReturnToMainMenu(GetTree());
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void BuildShell()
    {
        _backdrop = new BroadcastBackdrop();
        AddChild(_backdrop);

        var rootStack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        rootStack.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        rootStack.AddThemeConstantOverride("separation", 0);
        AddChild(rootStack);

        var outerMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        outerMargin.AddThemeConstantOverride("margin_left", 44);
        outerMargin.AddThemeConstantOverride("margin_right", 44);
        outerMargin.AddThemeConstantOverride("margin_top", 28);
        outerMargin.AddThemeConstantOverride("margin_bottom", 20);
        rootStack.AddChild(outerMargin);

        var shell = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        shell.AddThemeConstantOverride("separation", 16);
        outerMargin.AddChild(shell);

        // Top broadcast header bar.
        var headerRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Begin
        };
        headerRow.AddThemeConstantOverride("separation", 16);
        shell.AddChild(headerRow);

        var titleCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        titleCol.AddThemeConstantOverride("separation", 2);
        headerRow.AddChild(titleCol);

        var titleLabel = new Label { Text = "CAREER MODE" };
        UiTheme.ApplyDisplayFont(titleLabel, 36);
        titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        titleCol.AddChild(titleLabel);

        CareerUi.BodyText(
            titleCol,
            "One player, one club at a time, one living world of 108 clubs across six divisions.",
            13,
            UiPalette.TextSecondary);

        CareerUi.MakeButton(
            headerRow,
            "Main Menu",
            () => GameSession.ReturnToMainMenu(GetTree()),
            CareerButtonStyle.Ghost,
            iconName: "chevron-left",
            minHeight: 38f,
            minWidth: 132f);

        _errorBanner = new Label
        {
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _errorBanner.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        _errorBanner.AddThemeFontSizeOverride("font_size", 13);
        _errorBanner.AddThemeColorOverride("font_color", UiPalette.SemanticDanger);
        shell.AddChild(_errorBanner);

        _scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        shell.AddChild(_scroll);

        _body = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _body.AddThemeConstantOverride("separation", 16);
        _scroll.AddChild(_body);

        _footer = new FooterHintBar();
        _footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Navigate, "Navigate"),
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Main Menu"));
        rootStack.AddChild(_footer);

        _confirmModal = new ConfirmModal();
        _confirmModal.Confirmed += OnConfirmDelete;
        _confirmModal.Cancelled += () => _pendingDeleteSlot = null;
        AddChild(_confirmModal);
    }

    private void RebuildContent()
    {
        CareerUi.Clear(_body);

        _errorBanner.Visible = !string.IsNullOrWhiteSpace(_errorMessage);
        _errorBanner.Text = _errorMessage;

        Control? firstFocus = null;

        // 1. Active in-memory session banner (if user backed out from Career Hub).
        if (GameSession.HasActiveCareer && GameSession.ActiveCareer is { } active)
        {
            var resumeCard = new LiquidGlassPanel
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ShrinkBegin
            };
            resumeCard.SetPadding(20, 20, 16, 16);
            Color tint = active.HumanClub is { } club
                ? UiPalette.FromRgb(club.PrimaryColor)
                : UiPalette.AccentPrimary;
            Color tint2 = active.HumanClub is { } club2
                ? UiPalette.FromRgb(club2.SecondaryColor)
                : UiPalette.AccentPrimary;
            resumeCard.SetAccentTints(tint, tint2, washStrength: 0.16f, topStripePx: 2f);
            _body.AddChild(resumeCard);

            var row = CareerUi.Row(separation: 16);
            row.Alignment = BoxContainer.AlignmentMode.Center;
            resumeCard.AddContent(row);

            row.AddChild(CareerUi.MakeClubBadge(active.HumanClub, 52));

            var infoCol = CareerUi.Column(row, separation: 4);
            var topLine = CareerUi.Row(infoCol, separation: 8);
            topLine.AddChild(CareerUi.MakePill("LOADED SESSION", UiPalette.TextOnAccent, UiPalette.AccentPrimary, UiPalette.AccentPrimary));
            topLine.AddChild(CareerUi.MakePositionPill(active.HumanPlayer.PrimaryPosition.ToString()));
            int ovr = Math.Clamp((int)MathF.Round(active.HumanPlayer.Attributes.MeanCurrent(), MidpointRounding.AwayFromZero), 1, 99);
            topLine.AddChild(CareerUi.MakeOvrBadge(ovr, fontSize: 14));

            var nameLabel = new Label { Text = active.HumanPlayer.DisplayName };
            UiTheme.ApplyDisplayFont(nameLabel, 24);
            nameLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
            infoCol.AddChild(nameLabel);

            string clubLine = active.HumanClub is { } c
                ? $"{c.Name}  ·  {active.World.LeagueForTier(c.Tier).Name}  ·  Season {active.Season}, Week {active.Date.Week}"
                : $"Free Agent (Unattached)  ·  Season {active.Season}, Week {active.Date.Week}";
            CareerUi.BodyText(infoCol, clubLine, 13, UiPalette.TextSecondary);

            Button resumeBtn = CareerUi.MakeButton(
                row,
                "Resume Career",
                () => GetTree().ChangeSceneToFile(GameSession.CareerHubScene),
                CareerButtonStyle.Primary,
                iconName: "play",
                minHeight: 42f,
                minWidth: 170f);
            firstFocus ??= resumeBtn;
        }

        // 2. Prominent New Career card.
        var newCard = new LiquidGlassPanel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        newCard.SetPadding(20, 20, 18, 18);
        newCard.SetAccentTints(UiPalette.AccentPrimary, new Color(0.24f, 0.56f, 0.92f, 1f), washStrength: 0.14f, topStripePx: 2f);
        _body.AddChild(newCard);

        var newRow = CareerUi.Row(separation: 16);
        newRow.Alignment = BoxContainer.AlignmentMode.Center;
        newCard.AddContent(newRow);

        var iconBox = new PanelContainer
        {
            CustomMinimumSize = new Vector2(52f, 52f),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        iconBox.AddThemeStyleboxOverride("panel", UiTheme.PillBadge(UiPalette.SurfacePressed, UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.45f)));
        var trophyIcon = new TextureRect
        {
            Texture = UiIcons.GetIcon("trophy"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize = new Vector2(26f, 26f),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            Modulate = UiPalette.AccentPrimary,
            MouseFilter = MouseFilterEnum.Ignore
        };
        iconBox.AddChild(trophyIcon);
        newRow.AddChild(iconBox);

        var newTextCol = CareerUi.Column(newRow, separation: 3);
        var newTitle = new Label { Text = "START NEW CAREER" };
        UiTheme.ApplyDisplayFont(newTitle, 24);
        newTitle.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        newTextCol.AddChild(newTitle);
        CareerUi.BodyText(
            newTextCol,
            "Create a new footballer in Authentic (hidden potential) or Custom mode. Choose your position, age, and academy or free-agent backstory.",
            13,
            UiPalette.TextSecondary);

        int? latestSlot = CareerSaveFiles.LatestSlot();
        Button newBtn = CareerUi.MakeButton(
            newRow,
            "New Career",
            () => GetTree().ChangeSceneToFile(GameSession.CareerCreationScene),
            latestSlot is null && !GameSession.HasActiveCareer ? CareerButtonStyle.Primary : CareerButtonStyle.Secondary,
            iconName: "trophy",
            minHeight: 42f,
            minWidth: 170f);
        if (latestSlot is null)
        {
            firstFocus ??= newBtn;
        }

        // 3. Save slots section.
        CareerUi.SectionHeader(_body, "SAVE SLOTS", "save");

        bool anySave = false;
        for (int slot = 0; slot <= CareerSaveFiles.SlotCount; slot++)
        {
            CareerSaveInfo? info = CareerSaveFiles.Info(slot);
            bool isLatest = latestSlot == slot;
            if (info is not null)
            {
                anySave = true;
                Control loadBtn = AddOccupiedSlotCard(info, isLatest);
                if (isLatest)
                {
                    firstFocus ??= loadBtn;
                }
            }
            else
            {
                AddEmptySlotCard(slot);
            }
        }

        if (!anySave)
        {
            CareerUi.BodyText(
                _body,
                "No saved careers yet. Start a new career above — progress autosaves automatically and can be saved to slots 1–3 from the Career Hub.",
                13,
                UiPalette.TextMuted);
        }

        UiFocusManager.SetPrimaryRoot(this, firstFocus ?? newBtn);
        UiFocusManager.SetPrimaryScrollHost(_scroll);
        UiFocusManager.EnsureFocus(this, immediate: false);
    }

    private Button AddOccupiedSlotCard(CareerSaveInfo info, bool isLatest)
    {
        var card = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        card.AddThemeStyleboxOverride("panel", isLatest ? UiTheme.ElevatedCard() : UiTheme.Card());
        _body.AddChild(card);

        var row = CareerUi.Row(card, separation: 16);
        row.Alignment = BoxContainer.AlignmentMode.Center;

        // Club crest (or unattached shield).
        row.AddChild(CareerUi.MakeClubBadgeFromMeta(
            info.ClubId,
            info.ClubName,
            info.ClubShortCode,
            info.ClubPrimaryHex,
            info.ClubSecondaryHex,
            displaySize: 48));

        // Player & club metadata.
        var infoCol = CareerUi.Column(row, separation: 4);

        var badgeRow = CareerUi.Row(infoCol, separation: 8);
        string slotName = info.Slot == CareerSaveFiles.AutosaveSlot ? "AUTOSAVE" : $"SLOT {info.Slot}";
        badgeRow.AddChild(CareerUi.MakePill(
            slotName,
            fgColor: isLatest ? UiPalette.TextOnAccent : UiPalette.TextSecondary,
            bgColor: isLatest ? UiPalette.AccentPrimary : UiPalette.SurfacePressed,
            borderColor: isLatest ? UiPalette.AccentPrimary : UiPalette.BorderStrong));
        if (isLatest)
        {
            badgeRow.AddChild(CareerUi.MakePill("LATEST", UiPalette.AccentPrimary, UiPalette.SurfacePressed, UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.5f)));
        }
        if (!string.IsNullOrWhiteSpace(info.Position))
        {
            badgeRow.AddChild(CareerUi.MakePositionPill(info.Position));
        }
        if (info.Overall > 0)
        {
            badgeRow.AddChild(CareerUi.MakeOvrBadge(info.Overall, fontSize: 13));
        }

        var nameLabel = new Label { Text = info.PlayerName };
        UiTheme.ApplyDisplayFont(nameLabel, 22);
        nameLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        infoCol.AddChild(nameLabel);

        string divPart = string.IsNullOrWhiteSpace(info.DivisionName) ? string.Empty : $" ({info.DivisionName})";
        string metaLine =
            $"{info.ClubName}{divPart}  ·  Season {info.Season}, Week {info.Week}  ·  " +
            $"Saved {info.SavedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        var metaLabel = new Label
        {
            Text = metaLine,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        metaLabel.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        metaLabel.AddThemeFontSizeOverride("font_size", 12);
        metaLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        infoCol.AddChild(metaLabel);

        // Actions.
        var actions = new HBoxContainer { SizeFlagsVertical = SizeFlags.ShrinkCenter };
        actions.AddThemeConstantOverride("separation", 8);
        row.AddChild(actions);

        int capturedSlot = info.Slot;
        Button loadBtn = CareerUi.MakeButton(
            actions,
            isLatest ? "Continue" : "Load",
            () => LoadSlot(capturedSlot),
            isLatest ? CareerButtonStyle.Primary : CareerButtonStyle.Secondary,
            iconName: "play",
            minHeight: 38f,
            minWidth: 118f);

        CareerUi.MakeButton(
            actions,
            "Delete",
            () => PromptDeleteSlot(info),
            CareerButtonStyle.Danger,
            minHeight: 38f,
            minWidth: 92f);

        return loadBtn;
    }

    private void AddEmptySlotCard(int slot)
    {
        var card = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        card.AddThemeStyleboxOverride("panel", UiTheme.Card());
        _body.AddChild(card);

        var row = CareerUi.Row(card, separation: 12);
        row.Alignment = BoxContainer.AlignmentMode.Center;

        string slotName = slot == CareerSaveFiles.AutosaveSlot ? "AUTOSAVE" : $"SLOT {slot}";
        row.AddChild(CareerUi.MakePill(slotName, UiPalette.TextMuted, UiPalette.SurfacePressed, UiPalette.BorderSubtle));

        CareerUi.BodyText(row, "Empty save slot", 13, UiPalette.TextMuted);
    }

    private void LoadSlot(int slot)
    {
        CareerSession? session = CareerSaveFiles.TryLoad(slot, out string error);
        if (session is null)
        {
            _errorMessage = string.IsNullOrWhiteSpace(error) ? "The save could not be loaded." : error;
            RebuildContent();
            return;
        }

        _errorMessage = string.Empty;
        GameSession.ActiveCareer = session;
        GameSession.PendingCareerMatch = null;
        GameSession.LastCareerMatchSummary = string.Empty;
        GameSession.LastCareerAdvanceEvent = null;
        GetTree().ChangeSceneToFile(GameSession.CareerHubScene);
    }

    private void PromptDeleteSlot(CareerSaveInfo info)
    {
        _pendingDeleteSlot = info.Slot;
        string slotLabel = info.Slot == CareerSaveFiles.AutosaveSlot ? "Autosave" : $"Slot {info.Slot}";
        _confirmModal.Open(
            "Delete Career Save?",
            $"Permanently delete {slotLabel} ({info.PlayerName} — {info.ClubName}, Season {info.Season} Week {info.Week})? This cannot be undone.",
            confirmLabel: "Delete Save",
            cancelLabel: "Keep Save",
            isDestructive: true);
    }

    private void OnConfirmDelete()
    {
        if (_pendingDeleteSlot is int slot)
        {
            CareerSaveFiles.Delete(slot);
            _pendingDeleteSlot = null;
            _errorMessage = string.Empty;
            RebuildContent();
        }
    }
}
