using System;
using System.Collections.Generic;
using System.Linq;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.Presentation;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Stage U6 Career Hub Dashboard: full-viewport broadcast layout with club-tinted <see cref="BroadcastBackdrop"/>,
/// persistent <see cref="LiquidGlassPanel"/> header bar, shoulder-switchable <see cref="TabRail"/>, six
/// redesigned broadcast tabs, and full keyboard/gamepad parity via <see cref="UiFocusManager"/>.
/// Drives the career strictly through <see cref="CareerSession"/>.
/// </summary>
public partial class CareerHubNode : Control
{
    private enum Tab
    {
        Overview,
        Player,
        Training,
        Competitions,
        Squad,
        Inbox
    }

    /// <summary>Simulated seconds per half when the career player's match is played in the 3D match scene.</summary>
    private const float CareerMatchHalfSeconds = 270f;

    private static readonly (string Id, string Label, string Icon)[] TabSpecs =
    {
        ("overview", "Overview", "home"),
        ("player", "Player", "user"),
        ("training", "Training", "dumbbell"),
        ("competitions", "Competitions", "table"),
        ("squad", "Squad", "users"),
        ("inbox", "Inbox", "mail")
    };

    private CareerSession _session = null!;
    private BroadcastBackdrop _backdrop = null!;
    private LiquidGlassPanel _headerBar = null!;
    private HBoxContainer _headerLeft = null!;
    private HBoxContainer _headerRight = null!;
    private TabRail _tabRail = null!;
    private PanelContainer _noticeBar = null!;
    private Label _noticeLabel = null!;
    private ScrollContainer _scroll = null!;
    private VBoxContainer _content = null!;
    private FooterHintBar _footer = null!;
    private ConfirmModal _confirmModal = null!;
    private Control? _benchOverlay;
    private Control? _kitSelectionOverlay;

    private Tab _tab = Tab.Overview;
    private int _selectedMessageId;
    private int _divisionTier;
    private string _notice = string.Empty;
    private string _lastMatchSummary = string.Empty;
    private CareerAdvanceResult? _lastEvent;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        UiTheme.ApplyTo(this);
        UiFocusManager.Reset();

        if (GameSession.ActiveCareer is not { } career)
        {
            Callable.From(() => GetTree().ChangeSceneToFile(GameSession.CareerEntryScene)).CallDeferred();
            return;
        }

        _session = career;
        _divisionTier = Math.Clamp(_session.HumanClub?.Tier ?? 6, 1, 6);
        _lastEvent = ResolveInitialEvent();
        ApplyEventTabRouting(_lastEvent, autosaveOnRollover: false);
        BuildShell();
        Refresh();
    }

    private CareerAdvanceResult? ResolveInitialEvent()
    {
        CareerAdvanceResult? carried = GameSession.LastCareerAdvanceEvent;
        GameSession.LastCareerAdvanceEvent = null;

        if (carried is not null && carried.Date == _session.Date &&
            carried.Kind is CareerEventKind.SeasonRolledOver or CareerEventKind.CareerOver or CareerEventKind.NeedsClub)
        {
            return carried;
        }

        return _session.PeekPendingEvent()
            ?? (carried is not null && carried.Date == _session.Date ? carried : null);
    }

    private void ApplyEventTabRouting(CareerAdvanceResult? ev, bool autosaveOnRollover)
    {
        if (ev is null) return;

        if (ev.Kind == CareerEventKind.InboxAction && ev.Message is { } message)
        {
            _selectedMessageId = message.Id;
            _tab = Tab.Inbox;
        }
        else if (ev.Kind == CareerEventKind.SeasonRolledOver)
        {
            if (autosaveOnRollover) Autosave();
        }
        else if (ev.Kind is CareerEventKind.HumanMatchday or CareerEventKind.TrialMatchday)
        {
            _tab = Tab.Overview;
        }
    }

    public override void _ExitTree()
    {
        UiFocusManager.Reset();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_confirmModal.IsOpen)
        {
            return;
        }

        if (UiFocusManager.ModalDepth > 0)
        {
            if (@event.IsActionPressed("ui_cancel", allowEcho: false))
            {
                if (_kitSelectionOverlay is not null && ReferenceEquals(UiFocusManager.ActiveModalRoot, _kitSelectionOverlay))
                {
                    CloseKitSelectionPopup(discardMatch: true);
                    Refresh();
                    GetViewport()?.SetInputAsHandled();
                }
                else if (_benchOverlay is not null && ReferenceEquals(UiFocusManager.ActiveModalRoot, _benchOverlay))
                {
                    CloseBenchPopup(discardMatch: true);
                    Refresh();
                    GetViewport()?.SetInputAsHandled();
                }
                else if (_negotiationOverlay is not null && ReferenceEquals(UiFocusManager.ActiveModalRoot, _negotiationOverlay))
                {
                    CloseNegotiationModal();
                    Refresh();
                    GetViewport()?.SetInputAsHandled();
                }
            }
            return;
        }

        if (@event.IsActionPressed("ui_cancel", allowEcho: false))
        {
            if (_tab != Tab.Overview)
            {
                _tab = Tab.Overview;
                Refresh();
            }
            else
            {
                PromptReturnToMainMenu();
            }

            GetViewport()?.SetInputAsHandled();
        }
    }

    private void PromptReturnToMainMenu()
    {
        _confirmModal.Open(
            "Return to Main Menu",
            "Autosave your career progress and return to the Main Menu?",
            confirmLabel: "Main Menu",
            cancelLabel: "Stay in Hub",
            isDestructive: false);
    }

    // ---------------------------------------------------------------------------------------------
    // Shell layout and refresh.
    // ---------------------------------------------------------------------------------------------

    private void BuildShell()
    {
        _backdrop = new BroadcastBackdrop();
        AddChild(_backdrop);

        var rootStack = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        rootStack.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        rootStack.AddThemeConstantOverride("separation", 0);
        AddChild(rootStack);

        var outerMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        outerMargin.AddThemeConstantOverride("margin_left", 32);
        outerMargin.AddThemeConstantOverride("margin_right", 32);
        outerMargin.AddThemeConstantOverride("margin_top", 18);
        outerMargin.AddThemeConstantOverride("margin_bottom", 12);
        rootStack.AddChild(outerMargin);

        var shell = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        shell.AddThemeConstantOverride("separation", 12);
        outerMargin.AddChild(shell);

        // 1. Persistent Broadcast Header Bar.
        _headerBar = new LiquidGlassPanel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        _headerBar.SetPadding(18, 18, 12, 12);
        shell.AddChild(_headerBar);

        var headerRow = CareerUi.Row(separation: 16);
        headerRow.Alignment = BoxContainer.AlignmentMode.Center;
        _headerBar.AddContent(headerRow);

        _headerLeft = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Begin
        };
        _headerLeft.AddThemeConstantOverride("separation", 14);
        headerRow.AddChild(_headerLeft);

        _headerRight = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ShrinkEnd,
            Alignment = BoxContainer.AlignmentMode.End
        };
        _headerRight.AddThemeConstantOverride("separation", 8);
        headerRow.AddChild(_headerRight);

        // 2. Persistent TabRail (LB / RB or Q / E).
        _tabRail = new TabRail();
        var items = new List<TabRailItem>(TabSpecs.Length);
        for (int i = 0; i < TabSpecs.Length; i++)
        {
            items.Add(new TabRailItem(TabSpecs[i].Id, TabSpecs[i].Label, TabSpecs[i].Icon));
        }
        _tabRail.SetTabs(items, (int)_tab);
        _tabRail.TabChanged += index =>
        {
            _tab = (Tab)Math.Clamp(index, 0, TabSpecs.Length - 1);
            _notice = string.Empty;
            Refresh();
        };
        shell.AddChild(_tabRail);

        // 3. Optional live notice banner.
        _noticeBar = new PanelContainer
        {
            Visible = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _noticeBar.AddThemeStyleboxOverride(
            "panel",
            UiTheme.PillBadge(UiPalette.SurfaceElevated, UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.50f)));
        shell.AddChild(_noticeBar);

        _noticeLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _noticeLabel.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        _noticeLabel.AddThemeFontSizeOverride("font_size", 13);
        _noticeLabel.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        _noticeBar.AddChild(_noticeLabel);

        // 4. Main scrollable content host.
        _scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        shell.AddChild(_scroll);

        _content = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _content.AddThemeConstantOverride("separation", 16);
        _scroll.AddChild(_content);

        // 5. Persistent FooterHintBar & exit confirmation modal.
        _footer = new FooterHintBar();
        UpdateFooterHints();
        rootStack.AddChild(_footer);

        _confirmModal = new ConfirmModal();
        _confirmModal.Confirmed += () =>
        {
            Autosave();
            GameSession.ReturnToMainMenu(GetTree());
        };
        AddChild(_confirmModal);
    }

    private void UpdateFooterHints()
    {
        _footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Navigate, "Navigate"),
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.TabPrev, "Prev Tab"),
            new FooterHintItem(InputPromptGlyph.TabNext, "Next Tab"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll"),
            new FooterHintItem(InputPromptGlyph.Cancel, _tab == Tab.Overview ? "Main Menu" : "Overview"));
    }

    private void Refresh()
    {
        if (!IsInsideTree()) return;

        UpdateClubTheme();
        RebuildHeaderBar();
        UpdateFooterHints();

        _tabRail.SelectTab((int)_tab, notify: false);
        _tabRail.SetBadge((int)Tab.Inbox, _session.Inbox.UnreadCount);

        bool hasNotice = !string.IsNullOrWhiteSpace(_notice);
        _noticeBar.Visible = hasNotice;
        _noticeLabel.Text = hasNotice ? _notice : string.Empty;

        CareerUi.Clear(_content);
        _scroll.ScrollVertical = 0;

        switch (_tab)
        {
            case Tab.Overview:
                BuildOverview();
                break;
            case Tab.Player:
                BuildPlayer();
                break;
            case Tab.Training:
                BuildTraining();
                break;
            case Tab.Competitions:
                BuildCompetitions();
                break;
            case Tab.Squad:
                BuildSquad();
                break;
            default:
                BuildInbox();
                break;
        }

        if (UiFocusManager.ModalDepth == 0)
        {
            Control? firstFocus = UiFocusManager.FindFirstFocusable(_content);
            UiFocusManager.SetPrimaryRoot(this, firstFocus);
            UiFocusManager.SetPrimaryScrollHost(_scroll);
            UiFocusManager.EnsureFocus(this, immediate: false);
        }
    }

    private void UpdateClubTheme()
    {
        if (_session.HumanClub is { } club)
        {
            Color primary = UiPalette.FromRgb(club.PrimaryColor);
            Color secondary = UiPalette.FromRgb(club.SecondaryColor);
            _backdrop.SetClubTint(primary, secondary);
            _headerBar.SetAccentTints(primary, secondary, washStrength: 0.16f, topStripePx: 2f);
        }
        else
        {
            _backdrop.SetClubTint(null);
            _headerBar.SetAccentTints(UiPalette.BorderStrong, UiPalette.BorderSubtle, washStrength: 0.08f, topStripePx: 2f);
        }
    }

    private void RebuildHeaderBar()
    {
        CareerUi.Clear(_headerLeft);
        CareerUi.Clear(_headerRight);

        WorldPlayer human = _session.HumanPlayer;
        WorldClub? club = _session.HumanClub;
        int ovr = Math.Clamp((int)MathF.Round(human.Attributes.MeanCurrent(), MidpointRounding.AwayFromZero), 1, 99);

        _headerLeft.AddChild(CareerUi.MakeClubBadge(club, 44));

        var identityCol = CareerUi.Column(_headerLeft, separation: 3);
        var topLine = CareerUi.Row(identityCol, separation: 8);
        topLine.Alignment = BoxContainer.AlignmentMode.Begin;

        var nameLabel = new Label { Text = human.DisplayName.ToUpperInvariant() };
        UiTheme.ApplyDisplayFont(nameLabel, 24);
        nameLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        topLine.AddChild(nameLabel);

        topLine.AddChild(CareerUi.MakePositionPill(human.PrimaryPosition.ToString()));
        topLine.AddChild(CareerUi.MakeOvrBadge(ovr, fontSize: 15));

        string clubLine = club is null
            ? "Unattached Free Agent"
            : $"{club.Name}  ·  {_session.World.LeagueForTier(club.Tier).Name} (Tier {club.Tier})";
        CareerUi.BodyText(identityCol, clubLine, 12, UiPalette.TextSecondary);

        // Right-side status pills + quick Save & Main Menu buttons.
        _headerRight.AddChild(CareerUi.MakePill(
            $"S{_session.Season} · WK {_session.Date.Week}",
            fgColor: UiPalette.TextPrimary,
            bgColor: UiPalette.SurfacePressed,
            borderColor: UiPalette.BorderStrong,
            tabular: true,
            fontSize: 12));

        _headerRight.AddChild(CareerUi.MakePill(
            _session.SquadStatus.ToUpperInvariant(),
            fgColor: UiPalette.AccentPrimary,
            bgColor: UiPalette.SurfacePressed,
            borderColor: UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.45f),
            fontSize: 11));

        CareerUi.MakeButton(
            _headerRight,
            "Save",
            SaveToSlotOne,
            CareerButtonStyle.Secondary,
            iconName: "save",
            minHeight: 34f,
            minWidth: 92f);

        CareerUi.MakeButton(
            _headerRight,
            "Main Menu",
            () =>
            {
                Autosave();
                GameSession.ReturnToMainMenu(GetTree());
            },
            CareerButtonStyle.Ghost,
            iconName: "exit",
            minHeight: 34f,
            minWidth: 118f);
    }

    private void SaveToSlotOne()
    {
        try
        {
            CareerSaveFiles.Save(_session, 1);
            _notice = "Saved career to Slot 1.";
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.IO.IOException or
            UnauthorizedAccessException)
        {
            _notice = $"Save failed: {exception.Message}";
        }

        Refresh();
    }

    // ---------------------------------------------------------------------------------------------
    // Tab 1: Overview (2-column broadcast dashboard).
    // ---------------------------------------------------------------------------------------------

    private void BuildOverview()
    {
        var grid = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        grid.AddThemeConstantOverride("separation", 18);
        _content.AddChild(grid);

        var leftCol = CareerUi.Column(grid, separation: 14);
        leftCol.SizeFlagsStretchRatio = 1.45f;

        var rightCol = CareerUi.Column(grid, separation: 14);
        rightCol.SizeFlagsStretchRatio = 1.0f;

        // LEFT: Trial banner (if pending) + Next Fixture / Matchday Hero Card + Free Agent Board (if unattached).
        BuildTrialMatchdayBanner(leftCol);
        BuildMatchdayHeroCard(leftCol);

        if (!_session.HumanPlayer.ClubId.IsValid)
        {
            BuildFreeAgentBoardSection(leftCol);
        }

        // RIGHT: Season Snapshot + Recent Form Strip + Latest News & Match Feed.
        BuildSeasonSnapshotCard(rightCol);
        BuildRecentFormCard(rightCol);
        BuildNewsFeedCard(rightCol);
    }

    private void BuildMatchdayHeroCard(VBoxContainer parent)
    {
        bool isPostMatch = _session.HasUnfinishedMatchday;
        bool hasFixture = !isPostMatch &&
                          _session.HumanFixturesThisWeek().Count > 0 &&
                          _session.HumanPlayer.IsAvailableForSelection;
        bool awaitingMatch = !isPostMatch && _lastEvent?.Kind == CareerEventKind.HumanMatchday;
        WorldFixture? next = _session.NextFixture();

        var hero = new LiquidGlassPanel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        hero.SetPadding(22, 22, 18, 18);

        if (next is not null &&
            _session.World.Clubs.TryGet(next.HomeClubId, out WorldClub? homeClub) && homeClub is not null &&
            _session.World.Clubs.TryGet(next.AwayClubId, out WorldClub? awayClub) && awayClub is not null)
        {
            hero.SetAccentTints(
                UiPalette.FromRgb(homeClub.PrimaryColor),
                UiPalette.FromRgb(awayClub.PrimaryColor),
                washStrength: 0.16f,
                topStripePx: 2f);
        }
        else
        {
            hero.SetAccentTints(UiPalette.AccentPrimary, UiPalette.BorderStrong, washStrength: 0.12f, topStripePx: 2f);
        }
        parent.AddChild(hero);

        var stack = CareerUi.Column(separation: 14);
        hero.AddContent(stack);

        var topRow = CareerUi.Row(stack, separation: 8);
        topRow.Alignment = BoxContainer.AlignmentMode.Begin;

        var kicker = new Label
        {
            Text = awaitingMatch
                ? "MATCHDAY READY"
                : isPostMatch
                    ? "POST-MATCH RECOVERY"
                    : "NEXT FIXTURE"
        };
        UiTheme.ApplyDisplayFont(kicker, 14);
        kicker.AddThemeColorOverride(
            "font_color",
            awaitingMatch
                ? UiPalette.AccentPrimary
                : isPostMatch
                    ? UiPalette.AccentGold
                    : UiPalette.TextSecondary);
        topRow.AddChild(kicker);

        topRow.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        if (next is not null)
        {
            topRow.AddChild(CareerUi.MakePill(
                isPostMatch ? $"NEXT: WEEK {next.Week}" : $"WEEK {next.Week}",
                UiPalette.TextPrimary,
                UiPalette.SurfacePressed,
                UiPalette.BorderStrong,
                tabular: true));
        }

        topRow.AddChild(CareerUi.MakePill(
            _session.SquadStatus.ToUpperInvariant(),
            UiPalette.AccentPrimary,
            UiPalette.SurfacePressed,
            UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.45f)));

        if (next is not null)
        {
            _session.World.Clubs.TryGet(next.HomeClubId, out WorldClub? home);
            _session.World.Clubs.TryGet(next.AwayClubId, out WorldClub? away);

            var matchup = CareerUi.Row(stack, separation: 16);
            matchup.Alignment = BoxContainer.AlignmentMode.Center;

            // Home side.
            var homeCol = CareerUi.Column(matchup, separation: 6);
            homeCol.Alignment = BoxContainer.AlignmentMode.Center;
            homeCol.AddChild(CareerUi.MakeClubBadge(home, 56));
            var homeName = new Label
            {
                Text = home?.Name ?? ClubName(next.HomeClubId),
                HorizontalAlignment = HorizontalAlignment.Center,
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            UiTheme.ApplyDisplayFont(homeName, 20);
            homeName.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
            homeCol.AddChild(homeName);

            // VS center column.
            var vsCol = new VBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                CustomMinimumSize = new Vector2(80f, 0f)
            };
            vsCol.AddThemeConstantOverride("separation", 4);
            matchup.AddChild(vsCol);

            var vsLabel = new Label
            {
                Text = "VS",
                HorizontalAlignment = HorizontalAlignment.Center
            };
            UiTheme.ApplyDisplayFont(vsLabel, 28);
            vsLabel.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
            vsCol.AddChild(vsLabel);

            if (home is not null)
            {
                var venueLabel = new Label
                {
                    Text = home.Stadium,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    AutowrapMode = TextServer.AutowrapMode.WordSmart
                };
                venueLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
                venueLabel.AddThemeFontSizeOverride("font_size", 11);
                venueLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
                vsCol.AddChild(venueLabel);
            }

            // Away side.
            var awayCol = CareerUi.Column(matchup, separation: 6);
            awayCol.Alignment = BoxContainer.AlignmentMode.Center;
            awayCol.AddChild(CareerUi.MakeClubBadge(away, 56));
            var awayName = new Label
            {
                Text = away?.Name ?? ClubName(next.AwayClubId),
                HorizontalAlignment = HorizontalAlignment.Center,
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            UiTheme.ApplyDisplayFont(awayName, 20);
            awayName.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
            awayCol.AddChild(awayName);
        }
        else
        {
            CareerUi.BodyText(
                stack,
                _session.HumanPlayer.ClubId.IsValid
                    ? "No fixture scheduled (season rollover or off-season)."
                    : "You are currently unattached. Advance week-by-week to train solo or apply for a club trial below.",
                13,
                UiPalette.TextSecondary);
        }

        // Action buttons.
        var actions = CareerUi.Row(stack, separation: 10);
        CareerUi.MakeButton(
            actions,
            "Advance Week",
            AdvanceWeek,
            awaitingMatch && hasFixture ? CareerButtonStyle.Secondary : CareerButtonStyle.Primary,
            iconName: "calendar",
            enabled: !(awaitingMatch && hasFixture),
            minHeight: 42f);

        CareerUi.MakeButton(
            actions,
            "Play Match",
            PlayMatchLive,
            awaitingMatch && hasFixture ? CareerButtonStyle.Primary : CareerButtonStyle.Secondary,
            iconName: "play",
            enabled: awaitingMatch && hasFixture,
            minHeight: 42f);

        CareerUi.MakeButton(
            actions,
            "Sim Match",
            SimMatch,
            CareerButtonStyle.Secondary,
            iconName: "whistle",
            enabled: awaitingMatch && hasFixture,
            minHeight: 42f);

        string helperText = isPostMatch
            ? "Matchday complete — check your stats, condition, or training focus, then Advance Week to train, recover, and move to the next fixture."
            : awaitingMatch
                ? "Play Match launches the 3D match engine; Sim Match resolves the fixture immediately."
                : hasFixture
                    ? "Advance the calendar until the clock stops on your matchday, then Play or Sim."
                    : "Advance the calendar to train, recover condition, and move toward your next event.";
        if (!string.IsNullOrEmpty(helperText))
        {
            CareerUi.BodyText(stack, helperText, 12, UiPalette.TextMuted);
        }
    }

    private void BuildSeasonSnapshotCard(VBoxContainer parent)
    {
        VBoxContainer card = CareerUi.AddCard(parent, elevated: false, separation: 12);
        CareerUi.SectionHeader(card, "SEASON SNAPSHOT", "trophy", 16);

        var stats = _session.HumanPlayer.CurrentSeason;
        var tiles = CareerUi.Row(card, separation: 8);
        AddStatTile(tiles, "APPS", stats.Appearances.ToString(), UiPalette.TextPrimary);
        AddStatTile(tiles, "GOALS", stats.Goals.ToString(), UiPalette.AccentPrimary);
        AddStatTile(tiles, "ASSISTS", stats.Assists.ToString(), UiPalette.AccentFocus);
        AddStatTile(
            tiles,
            "AVG RTG",
            stats.Appearances > 0 ? $"{stats.AverageRating:0.00}" : "—",
            UiPalette.AccentGold);

        if (_session.HumanClub is { } club)
        {
            IReadOnlyList<LeagueTableRow> table = _session.CurrentLeagueTable();
            int pos = 0;
            for (int i = 0; i < table.Count; i++)
            {
                if (table[i].ClubId == club.Id)
                {
                    pos = i + 1;
                    break;
                }
            }

            if (pos > 0)
            {
                LeagueTableRow row = table[pos - 1];
                CareerUi.KeyValueRow(
                    card,
                    "League Standing",
                    $"#{pos} of {table.Count}  ·  {row.Points} pts (W{row.Won} D{row.Drawn} L{row.Lost})",
                    UiPalette.TextPrimary,
                    tabularValue: true,
                    keyWidth: 124f);
            }
        }

        CareerUi.KeyValueRow(card, "Training Focus", _session.TrainingFocus.ToString(), UiPalette.AccentPrimary, keyWidth: 124f);
    }

    private static void AddStatTile(HBoxContainer parent, string label, string value, Color valueColor)
    {
        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        parent.AddChild(panel);

        var col = CareerUi.Column(panel, separation: 2);
        col.Alignment = BoxContainer.AlignmentMode.Center;

        var val = new Label { Text = value, HorizontalAlignment = HorizontalAlignment.Center };
        UiTheme.ApplyDisplayFont(val, 24, tabular: true);
        val.AddThemeColorOverride("font_color", valueColor);
        col.AddChild(val);

        var lbl = new Label { Text = label, HorizontalAlignment = HorizontalAlignment.Center };
        lbl.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        lbl.AddThemeFontSizeOverride("font_size", 10);
        lbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        col.AddChild(lbl);
    }

    private void BuildRecentFormCard(VBoxContainer parent)
    {
        VBoxContainer card = CareerUi.AddCard(parent, elevated: false, separation: 10);
        CareerUi.SectionHeader(card, "RECENT FORM", "target", 16);

        IReadOnlyList<MatchAppearance> appearances = _session.HumanPlayer.Form.Appearances;
        if (appearances.Count == 0)
        {
            CareerUi.BodyText(card, "No competitive appearances yet this season.", 12, UiPalette.TextMuted);
        }
        else
        {
            var strip = CareerUi.Row(card, separation: 8);
            int start = Math.Max(0, appearances.Count - 5);
            for (int i = start; i < appearances.Count; i++)
            {
                float r = appearances[i].Rating;
                Color c = r >= 7.5f ? UiPalette.SemanticGood
                    : r >= 6.5f ? UiPalette.AccentGold
                    : UiPalette.SemanticDanger;
                Label pill = CareerUi.MakePill(
                    $"{r:0.0}",
                    fgColor: c,
                    bgColor: UiPalette.SurfacePressed,
                    borderColor: UiPalette.WithAlpha(c, 0.55f),
                    tabular: true,
                    fontSize: 13);
                pill.CustomMinimumSize = new Vector2(46f, 28f);
                strip.AddChild(pill);
            }
        }

        var condBar = new StatBar
        {
            Title = "Condition",
            MinValue = 0f,
            MaxValue = 100f,
            Value = _session.HumanPlayer.Condition01 * 100f,
            ValueFormat = "0'%'",
            BarHeight = 8f
        };
        card.AddChild(condBar);

        var formBar = new StatBar
        {
            Title = "Match Form",
            MinValue = 0f,
            MaxValue = 100f,
            Value = _session.HumanPlayer.Form.Form01() * 100f,
            ValueFormat = "0'%'",
            BarHeight = 8f
        };
        card.AddChild(formBar);
    }

    private void BuildNewsFeedCard(VBoxContainer parent)
    {
        VBoxContainer card = CareerUi.AddCard(parent, elevated: false, separation: 8);
        CareerUi.SectionHeader(card, "LATEST FEED", "mail", 16);

        CareerUi.BodyText(card, DescribeLastEvent(), 13, UiPalette.TextPrimary);

        string lastMatch = !string.IsNullOrEmpty(GameSession.LastCareerMatchSummary)
            ? GameSession.LastCareerMatchSummary
            : _lastMatchSummary;
        if (!string.IsNullOrEmpty(lastMatch))
        {
            var divider = new ColorRect
            {
                Color = UiPalette.BorderSubtle,
                CustomMinimumSize = new Vector2(0f, 1f),
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore
            };
            card.AddChild(divider);
            CareerUi.BodyText(card, $"Last Match: {lastMatch}", 12, UiPalette.SemanticGood);
        }
    }

    private string DescribeLastEvent()
    {
        if (_session.HasUnfinishedMatchday)
        {
            return "Matchday complete — adjust your training focus or check your inbox, then click Advance Week to train and recover.";
        }

        return _lastEvent switch
        {
            { Kind: CareerEventKind.HumanMatchday } result => $"Your matchday: {result.Fixture}.",
            { Kind: CareerEventKind.TrialMatchday } result => $"Trial scrimmage scheduled at {result.TrialClubName}.",
            { Kind: CareerEventKind.InboxAction } result => $"An inbox message needs an answer: {result.Message?.Subject}.",
            { Kind: CareerEventKind.NeedsClub } => "You are unattached: train solo, check the Free Agent Board, or advance.",
            { Kind: CareerEventKind.SeasonRolledOver } result =>
                $"Season {result.SeasonSummary?.Season} is complete — the world has rolled over into Season {_session.Season}.",
            { Kind: CareerEventKind.CareerOver } => "Your career is over.",
            _ => "Ready. Advance the calendar when you are."
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Tab 2: My Player & Career History.
    // ---------------------------------------------------------------------------------------------

    private void BuildPlayer()
    {
        PlayerPublicView view = _session.GetPlayerPublicView();
        WorldPlayer human = _session.HumanPlayer;

        // Top 2-column profile & contract/coach summary.
        var topRow = CareerUi.Row(_content, separation: 16);

        VBoxContainer profileCard = CareerUi.AddCard(topRow, elevated: false, separation: 8);
        CareerUi.SectionHeader(profileCard, "PLAYER PROFILE", "user", 16);
        CareerUi.KeyValueRow(profileCard, "Bio", $"Age {view.Age}  ·  {human.HeightCm} cm  ·  {view.PreferredFoot}", keyWidth: 132f);
        CareerUi.KeyValueRow(
            profileCard,
            "Primary Position",
            PositionGraph.DisplayName(human.PrimaryPosition) +
            (human.RetrainingTarget is { } activeTarget
                ? $"  ·  Retraining {activeTarget} ({human.FamiliarityOf(activeTarget):0}%)"
                : string.Empty),
            UiPalette.AccentPrimary,
            keyWidth: 132f);
        CareerUi.KeyValueRow(
            profileCard,
            "Emergent Role",
            view.PrimaryRole + (view.SecondaryRoles.Count > 0 ? $", {string.Join(", ", view.SecondaryRoles)}" : string.Empty),
            keyWidth: 132f);
        CareerUi.KeyValueRow(
            profileCard,
            "Playing Style",
            view.StyleTags.Count == 0 ? "Developing" : string.Join(", ", view.StyleTags),
            keyWidth: 132f);
        CareerUi.KeyValueRow(
            profileCard,
            "Visibility",
            $"{view.Visibility01 * 100f:0}% scouted",
            tabularValue: true,
            keyWidth: 132f);

        VBoxContainer rightProfile = CareerUi.Column(topRow, separation: 12);
        VBoxContainer coachCard = CareerUi.AddCard(rightProfile, elevated: false, separation: 6);
        CareerUi.SectionHeader(coachCard, "COACH REPORT", "whistle", 16);
        CareerUi.BodyText(coachCard, view.CoachReport.Text, 13, UiPalette.TextPrimary);

        VBoxContainer contractCard = CareerUi.AddCard(rightProfile, elevated: false, separation: 6);
        CareerUi.SectionHeader(contractCard, "CONTRACT & EARNINGS", "contract", 16);
        BuildContractSummarySection(contractCard);

        // Grouped Attribute Bars (2-column grid of cards).
        CareerUi.SectionHeader(_content, "ATTRIBUTES", "sliders", 18);
        bool showPotential = _session.Config.Mode == CareerCreationMode.Custom &&
                             _session.Config.ShowHiddenPotential;

        var attrGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        attrGrid.AddThemeConstantOverride("h_separation", 14);
        attrGrid.AddThemeConstantOverride("v_separation", 14);
        _content.AddChild(attrGrid);

        foreach (PublicAttributeGroup group in view.AttributeGroups)
        {
            VBoxContainer groupCard = CareerUi.AddCard(attrGrid, elevated: false, separation: 6);
            Color groupColor = ResolveAttributeGroupColor(group.Label);

            var groupTitle = new Label { Text = group.Label.ToUpperInvariant() };
            UiTheme.ApplyDisplayFont(groupTitle, 16);
            groupTitle.AddThemeColorOverride("font_color", groupColor);
            groupCard.AddChild(groupTitle);

            foreach (PublicAttributeView attr in group.Attributes)
            {
                var attrRow = CareerUi.Row(groupCard, separation: 8);
                attrRow.Alignment = BoxContainer.AlignmentMode.Center;

                var bar = new StatBar
                {
                    Title = attr.Label,
                    MinValue = 0f,
                    MaxValue = 99f,
                    Value = attr.Current,
                    ValueFormat = "0",
                    BarHeight = 7f,
                    CustomFillColor = groupColor
                };
                attrRow.AddChild(bar);

                if (showPotential)
                {
                    int ceiling = Math.Clamp(
                        (int)MathF.Round(human.Attributes.Ceiling(attr.Id), MidpointRounding.AwayFromZero),
                        1, 99);
                    attrRow.AddChild(CareerUi.MakePill(
                        $"MAX {ceiling}",
                        UiPalette.AccentGold,
                        UiPalette.SurfacePressed,
                        UiPalette.WithAlpha(UiPalette.AccentGold, 0.45f),
                        tabular: true,
                        fontSize: 10));
                }

                Color trendColor = attr.TrendArrow == "^"
                    ? UiPalette.SemanticGood
                    : attr.TrendArrow == "v" ? UiPalette.SemanticDanger : UiPalette.TextMuted;
                var trend = new Label
                {
                    Text = attr.TrendArrow,
                    CustomMinimumSize = new Vector2(16f, 0f),
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                trend.AddThemeFontOverride("font", UiTheme.BodyBold);
                trend.AddThemeFontSizeOverride("font_size", 12);
                trend.AddThemeColorOverride("font_color", trendColor);
                attrRow.AddChild(trend);
            }
        }

        // Position Familiarity + Emergent Role Suitability (visual StatBars).
        var famRoleRow = CareerUi.Row(_content, separation: 16);

        VBoxContainer famCard = CareerUi.AddCard(famRoleRow, elevated: false, separation: 8);
        CareerUi.SectionHeader(famCard, "POSITION FAMILIARITY", "target", 16);
        foreach (PlayerPosition pos in PositionGraph.All)
        {
            float familiarity = human.FamiliarityOf(pos);
            bool isPrimary = pos == human.PrimaryPosition;
            bool isTarget = human.RetrainingTarget == pos;
            if (!isPrimary && !isTarget && familiarity < 1f) continue;

            string tag = isPrimary ? " (Primary)" : isTarget ? " (Retraining)" : string.Empty;
            var bar = new StatBar
            {
                Title = $"{pos}{tag}",
                MinValue = 0f,
                MaxValue = 100f,
                Value = familiarity,
                ValueFormat = "0'%'",
                Segments = 10,
                BarHeight = 8f,
                CustomFillColor = isPrimary ? UiPalette.AccentPrimary : isTarget ? UiPalette.AccentGold : null
            };
            famCard.AddChild(bar);
        }

        VBoxContainer roleCard = CareerUi.AddCard(famRoleRow, elevated: false, separation: 8);
        CareerUi.SectionHeader(roleCard, "EMERGENT ROLE SUITABILITY", "user", 16);
        foreach (RoleSuitability suitability in view.RoleSuitabilities)
        {
            var bar = new StatBar
            {
                Title = suitability.Role.ToString(),
                MinValue = 0f,
                MaxValue = 100f,
                Value = suitability.Score,
                ValueFormat = "0",
                BarHeight = 8f
            };
            roleCard.AddChild(bar);
        }

        // Career Stint Ledger (History partial).
        BuildCareerHistorySection();
    }

    private static Color ResolveAttributeGroupColor(string label)
    {
        if (label.Contains("Physical", StringComparison.OrdinalIgnoreCase)) return new Color(0.98f, 0.56f, 0.36f, 1f);
        if (label.Contains("Technical", StringComparison.OrdinalIgnoreCase)) return UiPalette.AccentPrimary;
        if (label.Contains("Mental", StringComparison.OrdinalIgnoreCase)) return new Color(0.42f, 0.72f, 0.98f, 1f);
        if (label.Contains("Goal", StringComparison.OrdinalIgnoreCase)) return UiPalette.AccentGold;
        return UiPalette.AccentPrimary;
    }

    // ---------------------------------------------------------------------------------------------
    // Tab 3: Training & Retraining.
    // ---------------------------------------------------------------------------------------------

    private void BuildTraining()
    {
        BuildPositionRetrainingSection();

        CareerUi.SectionHeader(_content, "WEEKLY TRAINING FOCUS", "dumbbell", 18);
        CareerUi.BodyText(
            _content,
            $"Current focus: {_session.TrainingFocus}. One focus applies to the whole week; match minutes accelerate growth and physical work carries trade-offs.",
            13,
            UiPalette.TextSecondary);

        var focusGrid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        focusGrid.AddThemeConstantOverride("h_separation", 14);
        focusGrid.AddThemeConstantOverride("v_separation", 14);
        _content.AddChild(focusGrid);

        foreach (TrainingFocusDescription description in TrainingPlanner.DescribeAll())
        {
            TrainingFocusDescription captured = description;
            bool active = _session.TrainingFocus == description.Focus;

            VBoxContainer card = CareerUi.AddCard(focusGrid, elevated: active, separation: 8);

            var top = CareerUi.Row(card, separation: 8);
            top.Alignment = BoxContainer.AlignmentMode.Center;
            var title = new Label
            {
                Text = description.Label.ToUpperInvariant(),
                SizeFlagsHorizontal = SizeFlags.ExpandFill
            };
            UiTheme.ApplyDisplayFont(title, 18);
            title.AddThemeColorOverride("font_color", active ? UiPalette.AccentPrimary : UiPalette.TextPrimary);
            top.AddChild(title);

            if (active)
            {
                top.AddChild(CareerUi.MakePill("ACTIVE", UiPalette.TextOnAccent, UiPalette.AccentPrimary, UiPalette.AccentPrimary));
            }

            CareerUi.BodyText(card, description.Summary, 12, UiPalette.TextSecondary);

            if (description.BoostedLabels.Count > 0)
            {
                CareerUi.BodyText(card, $"Boosts: {string.Join(", ", description.BoostedLabels)}", 12, UiPalette.SemanticGood);
            }

            if (description.TradeOffNote.Length > 0)
            {
                CareerUi.BodyText(card, $"Trade-off: {description.TradeOffNote}", 12, UiPalette.SemanticWarn);
            }

            CareerUi.MakeButton(
                card,
                active ? "Current Weekly Focus" : $"Select {description.Label}",
                () =>
                {
                    _session.SetTrainingFocus(captured.Focus);
                    _notice = $"Training focus set to {captured.Label}.";
                    Refresh();
                },
                active ? CareerButtonStyle.Ghost : CareerButtonStyle.Secondary,
                enabled: !active,
                minHeight: 34f);
        }
    }

    private void BuildPositionRetrainingSection()
    {
        WorldPlayer human = _session.HumanPlayer;
        VBoxContainer card = CareerUi.AddCard(_content, elevated: false, separation: 10);
        CareerUi.SectionHeader(card, "POSITION & RETRAINING", "target", 18);

        var headerRow = CareerUi.Row(card, separation: 10);
        headerRow.Alignment = BoxContainer.AlignmentMode.Center;
        headerRow.AddChild(CareerUi.MakePositionPill(human.PrimaryPosition.ToString()));
        CareerUi.BodyText(
            headerRow,
            $"Primary Position: {PositionGraph.DisplayName(human.PrimaryPosition)}",
            14,
            UiPalette.TextPrimary,
            bold: true);

        if (human.RetrainingTarget is { } activeTarget)
        {
            headerRow.AddChild(CareerUi.MakePill(
                $"RETRAINING {activeTarget} ({human.FamiliarityOf(activeTarget):0}%)",
                UiPalette.AccentGold,
                UiPalette.SurfacePressed,
                UiPalette.WithAlpha(UiPalette.AccentGold, 0.50f),
                tabular: true));
            CareerUi.MakeButton(
                headerRow,
                "Stop Retraining",
                () =>
                {
                    _session.SetRetrainingTarget(null);
                    _notice = "Position retraining stopped.";
                    Refresh();
                },
                CareerButtonStyle.Ghost,
                minHeight: 32f);
        }

        IReadOnlyList<PlayerPosition> adjacent = PositionGraph.AdjacentOf(human.PrimaryPosition);
        if (adjacent.Count == 0)
        {
            CareerUi.BodyText(card, "Goalkeepers cannot retrain into outfield positions.", 12, UiPalette.TextMuted);
            return;
        }

        CareerUi.BodyText(
            card,
            $"Retrain into an adjacent position alongside your weekly focus. Reach {CareerSession.RetrainingMasteryThreshold:0}% familiarity to switch your primary position.",
            12,
            UiPalette.TextSecondary);

        foreach (PlayerPosition candidate in adjacent)
        {
            PlayerPosition captured = candidate;
            float familiarity = human.FamiliarityOf(candidate);
            bool isTarget = human.RetrainingTarget == candidate;
            bool canConfirm = _session.CanConfirmPositionChange(candidate);

            var rowPanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            rowPanel.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
            card.AddChild(rowPanel);

            var row = CareerUi.Row(rowPanel, separation: 12);
            row.Alignment = BoxContainer.AlignmentMode.Center;

            row.AddChild(CareerUi.MakePositionPill(candidate.ToString()));

            var bar = new StatBar
            {
                Title = $"{PositionGraph.DisplayName(candidate)} ({PositionGraph.FlankOf(candidate)})",
                MinValue = 0f,
                MaxValue = 100f,
                Value = familiarity,
                ValueFormat = "0'%'",
                Segments = 10,
                BarHeight = 9f,
                CustomFillColor = canConfirm ? UiPalette.SemanticGood : isTarget ? UiPalette.AccentGold : null
            };
            row.AddChild(bar);

            CareerUi.MakeButton(
                row,
                isTarget ? "Active Target" : $"Retrain {candidate}",
                () =>
                {
                    _session.SetRetrainingTarget(captured);
                    _notice = $"Now retraining toward {PositionGraph.DisplayName(captured)}.";
                    Refresh();
                },
                isTarget ? CareerButtonStyle.Ghost : CareerButtonStyle.Secondary,
                enabled: !isTarget,
                minHeight: 34f,
                minWidth: 126f);

            if (canConfirm)
            {
                CareerUi.MakeButton(
                    row,
                    $"Confirm {candidate}",
                    () =>
                    {
                        _session.ConfirmPositionChange(captured);
                        _notice = $"Primary position changed to {PositionGraph.DisplayName(captured)}.";
                        Refresh();
                    },
                    CareerButtonStyle.Primary,
                    minHeight: 34f,
                    minWidth: 132f);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Tab 4: Competitions (Division CycleSelector + Broadcast League Table + Cup/Scorers).
    // ---------------------------------------------------------------------------------------------

    private void BuildCompetitions()
    {
        var divisionItems = new List<CycleOption>(6);
        for (int tier = 1; tier <= 6; tier++)
        {
            WorldLeague div = _session.World.LeagueForTier(tier);
            divisionItems.Add(new CycleOption(div.Name, $"Tier {tier}"));
        }

        var selector = new CycleSelector { Caption = "Division" };
        selector.SetItems(divisionItems, Math.Clamp(_divisionTier - 1, 0, 5));
        selector.SelectedIndexChanged += idx =>
        {
            _divisionTier = Math.Clamp(idx + 1, 1, 6);
            Refresh();
        };
        _content.AddChild(selector);

        WorldLeague league = _session.World.LeagueForTier(_divisionTier);
        IReadOnlyList<LeagueTableRow> table = StandingsCalculator.Calculate(league);

        // League Table Card.
        VBoxContainer tableCard = CareerUi.AddCard(_content, elevated: false, separation: 4);
        CareerUi.SectionHeader(tableCard, $"{league.Name} STANDINGS", "table", 18);

        // Header row.
        var headerPanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        headerPanel.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        tableCard.AddChild(headerPanel);
        var hdr = CareerUi.Row(headerPanel, separation: 8);
        hdr.AddChild(CareerUi.TableCell("#", header: true, align: HorizontalAlignment.Center, minWidth: 28f));
        hdr.AddChild(new Control { CustomMinimumSize = new Vector2(24f, 0f) });
        Label clubHdr = CareerUi.TableCell("CLUB", header: true);
        clubHdr.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        hdr.AddChild(clubHdr);
        foreach (string col in new[] { "P", "W", "D", "L", "GD", "PTS" })
        {
            hdr.AddChild(CareerUi.TableCell(col, header: true, align: HorizontalAlignment.Right, minWidth: 38f));
        }

        ClubId humanClubId = _session.HumanPlayer.ClubId;
        for (int i = 0; i < table.Count; i++)
        {
            LeagueTableRow row = table[i];
            int rank = i + 1;
            bool isHumanClub = humanClubId.IsValid && row.ClubId == humanClubId;
            bool isPromo = _divisionTier > 1 && rank <= 2;
            bool isTitle = _divisionTier == 1 && rank == 1;
            bool isReleg = _divisionTier < 6 && rank > table.Count - 3;

            var rowPanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            StyleBoxFlat rowStyle = isHumanClub
                ? UiTheme.TableRowHighlight()
                : (i % 2 == 0 ? UiTheme.TableRowEven() : UiTheme.TableRowOdd());

            if (isTitle || isPromo || isReleg)
            {
                rowStyle = (StyleBoxFlat)rowStyle.Duplicate();
                rowStyle.BorderWidthLeft = 3;
                rowStyle.BorderColor = isTitle ? UiPalette.AccentGold
                    : isPromo ? UiPalette.SemanticGood
                    : UiPalette.SemanticDanger;
            }

            rowPanel.AddThemeStyleboxOverride("panel", rowStyle);
            tableCard.AddChild(rowPanel);

            var r = CareerUi.Row(rowPanel, separation: 8);
            r.Alignment = BoxContainer.AlignmentMode.Center;

            Color rankColor = isTitle ? UiPalette.AccentGold
                : isPromo ? UiPalette.SemanticGood
                : isReleg ? UiPalette.SemanticDanger
                : UiPalette.TextSecondary;
            r.AddChild(CareerUi.TableCell(rank.ToString(), rankColor, tabular: true, align: HorizontalAlignment.Center, minWidth: 28f));

            _session.World.Clubs.TryGet(row.ClubId, out WorldClub? club);
            r.AddChild(CareerUi.MakeClubBadge(club, 22));

            Label nameCell = CareerUi.TableCell(
                club?.Name ?? ClubName(row.ClubId),
                isHumanClub ? UiPalette.AccentPrimary : UiPalette.TextPrimary);
            nameCell.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            if (isHumanClub) nameCell.AddThemeFontOverride("font", UiTheme.BodySemiBold);
            r.AddChild(nameCell);

            int gd = row.GoalsFor - row.GoalsAgainst;
            string gdText = gd > 0 ? $"+{gd}" : gd.ToString();
            r.AddChild(CareerUi.TableCell(row.Played.ToString(), tabular: true, align: HorizontalAlignment.Right, minWidth: 38f));
            r.AddChild(CareerUi.TableCell(row.Won.ToString(), tabular: true, align: HorizontalAlignment.Right, minWidth: 38f));
            r.AddChild(CareerUi.TableCell(row.Drawn.ToString(), tabular: true, align: HorizontalAlignment.Right, minWidth: 38f));
            r.AddChild(CareerUi.TableCell(row.Lost.ToString(), tabular: true, align: HorizontalAlignment.Right, minWidth: 38f));
            r.AddChild(CareerUi.TableCell(gdText, gd > 0 ? UiPalette.SemanticGood : gd < 0 ? UiPalette.SemanticDanger : UiPalette.TextSecondary, tabular: true, align: HorizontalAlignment.Right, minWidth: 38f));
            r.AddChild(CareerUi.TableCell(row.Points.ToString(), UiPalette.AccentPrimary, tabular: true, align: HorizontalAlignment.Right, minWidth: 38f));
        }

        // Bottom 2-column grid: Top Scorers + Recent Results / Cup.
        var bottomRow = CareerUi.Row(_content, separation: 16);

        VBoxContainer scorersCard = CareerUi.AddCard(bottomRow, elevated: false, separation: 6);
        CareerUi.SectionHeader(scorersCard, "TOP SCORERS", "ball", 16);
        IReadOnlyList<string> scorers = TopScorersOf(league, 8);
        if (scorers.Count == 0)
        {
            CareerUi.BodyText(scorersCard, "No goals scored yet this season.", 12, UiPalette.TextMuted);
        }
        else
        {
            foreach (string line in scorers)
            {
                CareerUi.BodyText(scorersCard, line, 12, UiPalette.TextPrimary);
            }
        }

        VBoxContainer rightCol = CareerUi.Column(bottomRow, separation: 14);
        VBoxContainer resultsCard = CareerUi.AddCard(rightCol, elevated: false, separation: 6);
        CareerUi.SectionHeader(resultsCard, "RECENT RESULTS", "calendar", 16);
        int shown = 0;
        for (int i = league.Fixtures.Count - 1; i >= 0 && shown < 6; i--)
        {
            WorldFixture fx = league.Fixtures[i];
            if (!fx.IsPlayed) continue;
            CareerUi.BodyText(
                resultsCard,
                $"Wk {fx.Week}: {ClubName(fx.HomeClubId)} {fx.HomeGoals}–{fx.AwayGoals} {ClubName(fx.AwayClubId)}",
                12,
                UiPalette.TextPrimary);
            shown++;
        }
        if (shown == 0)
        {
            CareerUi.BodyText(resultsCard, "No matches played yet.", 12, UiPalette.TextMuted);
        }

        VBoxContainer cupCard = CareerUi.AddCard(rightCol, elevated: false, separation: 6);
        CareerUi.SectionHeader(cupCard, "DOMESTIC CUP", "trophy", 16);
        CupRoundBracket? round = _session.World.Cup.CurrentRound;
        if (round is null)
        {
            CareerUi.BodyText(cupCard, "No cup round drawn yet.", 12, UiPalette.TextMuted);
        }
        else
        {
            CareerUi.BodyText(
                cupCard,
                $"{_session.World.Cup.Name} — {round.Round} (Week {round.Week}), {round.Ties.Count} ties, {round.Byes.Count} byes.",
                12,
                UiPalette.TextSecondary);
            int maxTies = Math.Min(round.Ties.Count, 12);
            for (int i = 0; i < maxTies; i++)
            {
                WorldFixture tie = round.Ties[i].Fixture;
                string score = tie.IsPlayed
                    ? $" — {tie.HomeGoals}–{tie.AwayGoals}" +
                      (tie.HomePenaltyGoals + tie.AwayPenaltyGoals > 0
                          ? $" (pens {tie.HomePenaltyGoals}–{tie.AwayPenaltyGoals})"
                          : string.Empty)
                    : string.Empty;
                CareerUi.BodyText(cupCard, $"{ClubName(tie.HomeClubId)} v {ClubName(tie.AwayClubId)}{score}", 12, UiPalette.TextPrimary);
            }
        }
    }

    private IReadOnlyList<string> TopScorersOf(WorldLeague league, int maximum)
    {
        var scorers = new List<(PlayerId PlayerId, int Goals, ClubId ClubId)>();
        foreach (ClubId clubId in league.Clubs)
        {
            WorldClub club = _session.World.Clubs[clubId];
            foreach (PlayerId playerId in club.Squad)
            {
                WorldPlayer player = _session.World.Players[playerId];
                if (player.CurrentSeason.Goals <= 0) continue;
                scorers.Add((playerId, player.CurrentSeason.Goals, clubId));
            }
        }

        scorers.Sort(static (left, right) =>
        {
            int byGoals = right.Goals.CompareTo(left.Goals);
            return byGoals != 0 ? byGoals : left.PlayerId.Value.CompareTo(right.PlayerId.Value);
        });

        var lines = new List<string>(Math.Min(maximum, scorers.Count));
        for (int index = 0; index < scorers.Count && index < maximum; index++)
        {
            WorldPlayer player = _session.World.Players[scorers[index].PlayerId];
            lines.Add(
                $"{index + 1}. {player.DisplayName} ({ClubName(scorers[index].ClubId)}) — {scorers[index].Goals} goals");
        }

        return lines;
    }

    // ---------------------------------------------------------------------------------------------
    // Tab 5: Squad & Club (grouped by GK / DEF / MID / FWD with role pills & OVR badges).
    // ---------------------------------------------------------------------------------------------

    private void BuildSquad()
    {
        WorldClub? club = _session.HumanClub;
        if (club is null)
        {
            VBoxContainer infoCard = CareerUi.AddCard(_content, elevated: false, separation: 8);
            CareerUi.SectionHeader(infoCard, "UNATTACHED FREE AGENT", "users", 18);
            CareerUi.BodyText(
                infoCard,
                "You are currently without a club. Use the Free Agent & Trials Board below to apply for trials.",
                13,
                UiPalette.SemanticWarn);
            BuildFreeAgentBoardSection(_content);
            return;
        }

        // Club Overview + Mobility 2-column row.
        var topRow = CareerUi.Row(_content, separation: 16);

        VBoxContainer clubCard = CareerUi.AddCard(topRow, elevated: false, separation: 8);
        CareerUi.SectionHeader(clubCard, $"{club.Name} ({club.ShortCode})", "home", 16);
        CareerUi.KeyValueRow(clubCard, "Division", _session.World.LeagueForTier(club.Tier).Name, keyWidth: 118f);
        CareerUi.KeyValueRow(clubCard, "Stadium", $"{club.Stadium}, {club.City} ({club.Capacity:N0})", keyWidth: 118f);
        CareerUi.KeyValueRow(
            clubCard,
            "Finances",
            $"Balance £{club.Finances.Balance:N0} · Wages £{club.Finances.WeeklyWageBill:N0}/£{club.Finances.WeeklyWageBudget:N0}",
            tabularValue: true,
            keyWidth: 118f);
        CareerUi.KeyValueRow(
            clubCard,
            "Facilities",
            $"Coaching {club.Facilities.CoachingQuality01:0.00} · Medical {club.Facilities.MedicalQuality01:0.00} · Youth {club.Facilities.YouthQuality01:0.00}",
            tabularValue: true,
            keyWidth: 118f);

        if (_session.World.Managers.TryGet(club.ManagerId, out WorldManager? manager) && manager is not null)
        {
            CareerUi.KeyValueRow(
                clubCard,
                "Manager",
                $"{manager.DisplayName} — {manager.TacticalProfile.Name} ({manager.Formation}, {manager.BoardConfidence01 * 100f:0}% board)",
                keyWidth: 118f);
        }

        BuildContractedMobilitySection(topRow);

        // Grouped Squad Roster.
        CareerUi.SectionHeader(_content, "FIRST-TEAM SQUAD", "users", 18);
        SelectedLineup lineup = SquadSelector.Select(_session.World, club);

        var groups = new Dictionary<string, List<WorldPlayer>>
        {
            ["GK"] = new(),
            ["DEF"] = new(),
            ["MID"] = new(),
            ["FWD"] = new()
        };

        foreach (PlayerId pid in club.Squad)
        {
            WorldPlayer p = _session.World.Players[pid];
            if (p.IsRetired) continue;
            string grp = p.PrimaryPosition switch
            {
                PlayerPosition.GK => "GK",
                PlayerPosition.CB or PlayerPosition.LB or PlayerPosition.RB => "DEF",
                PlayerPosition.CDM or PlayerPosition.CM or PlayerPosition.CAM => "MID",
                _ => "FWD"
            };
            groups[grp].Add(p);
        }

        foreach (string grpKey in new[] { "GK", "DEF", "MID", "FWD" })
        {
            List<WorldPlayer> list = groups[grpKey];
            if (list.Count == 0) continue;

            list.Sort((a, b) => b.Attributes.MeanCurrent().CompareTo(a.Attributes.MeanCurrent()));

            VBoxContainer grpCard = CareerUi.AddCard(_content, elevated: false, separation: 4);
            var grpLabel = new Label { Text = $"{grpKey} ({list.Count})" };
            UiTheme.ApplyDisplayFont(grpLabel, 15);
            grpLabel.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
            grpCard.AddChild(grpLabel);

            for (int i = 0; i < list.Count; i++)
            {
                WorldPlayer p = list[i];
                bool isHuman = p.Id == _session.HumanPlayerId;
                string status = lineup.StartingXI.Contains(p.Id)
                    ? "XI"
                    : lineup.Bench.Contains(p.Id) ? "BENCH" : p.IsAvailableForSelection ? "SQUAD" : "OUT";

                var rowPanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
                rowPanel.AddThemeStyleboxOverride(
                    "panel",
                    isHuman ? UiTheme.TableRowHighlight() : (i % 2 == 0 ? UiTheme.TableRowEven() : UiTheme.TableRowOdd()));
                grpCard.AddChild(rowPanel);

                var row = CareerUi.Row(rowPanel, separation: 10);
                row.Alignment = BoxContainer.AlignmentMode.Center;

                row.AddChild(CareerUi.MakePositionPill(p.PrimaryPosition.ToString()));

                Label nameLbl = CareerUi.TableCell(
                    isHuman ? $"{p.DisplayName} (YOU)" : p.DisplayName,
                    isHuman ? UiPalette.AccentPrimary : UiPalette.TextPrimary);
                nameLbl.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                if (isHuman) nameLbl.AddThemeFontOverride("font", UiTheme.BodySemiBold);
                row.AddChild(nameLbl);

                string roleText = isHuman
                    ? IdentityEvaluator.Evaluate(p).PrimaryRole.ToString()
                    : SquadSelector.SquadStatusOf(_session.World, club, p.Id);
                row.AddChild(CareerUi.TableCell(roleText, UiPalette.TextSecondary, minWidth: 120f));
                row.AddChild(CareerUi.TableCell($"Age {p.Age}", UiPalette.TextSecondary, tabular: true, align: HorizontalAlignment.Right, minWidth: 52f));
                row.AddChild(CareerUi.TableCell($"{p.HeightCm} cm", UiPalette.TextSecondary, tabular: true, align: HorizontalAlignment.Right, minWidth: 54f));
                row.AddChild(CareerUi.TableCell($"Cond {p.Condition01 * 100f:0}%", UiPalette.TextSecondary, tabular: true, align: HorizontalAlignment.Right, minWidth: 74f));
                row.AddChild(CareerUi.TableCell($"Form {p.Form.Form01() * 100f:0}%", UiPalette.TextSecondary, tabular: true, align: HorizontalAlignment.Right, minWidth: 74f));

                int ovr = Math.Clamp((int)MathF.Round(p.Attributes.MeanCurrent(), MidpointRounding.AwayFromZero), 1, 99);
                row.AddChild(CareerUi.MakeOvrBadge(ovr, fontSize: 13, prefix: string.Empty));

                Color statusColor = status == "XI" ? UiPalette.SemanticGood
                    : status == "BENCH" ? UiPalette.AccentGold
                    : status == "OUT" ? UiPalette.SemanticDanger
                    : UiPalette.TextSecondary;
                row.AddChild(CareerUi.MakePill(
                    status,
                    statusColor,
                    UiPalette.SurfacePressed,
                    UiPalette.WithAlpha(statusColor, 0.45f),
                    fontSize: 10));
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Tab 6: Inbox & Offers (Split-pane selectable list + detail pane).
    // ---------------------------------------------------------------------------------------------

    private void BuildInbox()
    {
        var topBar = CareerUi.Row(_content, separation: 12);
        topBar.Alignment = BoxContainer.AlignmentMode.Center;
        CareerUi.BodyText(
            topBar,
            $"{_session.Inbox.UnreadCount} unread of {_session.Inbox.Count} messages. Pending offers must be answered before the clock can advance.",
            13,
            UiPalette.TextSecondary);

        if (!_session.HumanPlayer.ClubId.IsValid)
        {
            CareerUi.MakeButton(
                topBar,
                "Request Amateur Trial",
                RequestTrial,
                CareerButtonStyle.Primary,
                iconName: "whistle",
                enabled: !_session.HasPendingTrialMatch,
                minHeight: 36f);
        }

        IReadOnlyList<CareerInboxMessage> messages = _session.Inbox.Messages;
        if (messages.Count == 0)
        {
            VBoxContainer empty = CareerUi.AddCard(_content, elevated: false, separation: 8);
            CareerUi.BodyText(empty, "Your inbox is empty.", 13, UiPalette.TextMuted);
            return;
        }

        // Auto-select latest message if none selected.
        if (_selectedMessageId == 0 || _session.Inbox.Get(_selectedMessageId) is null)
        {
            _selectedMessageId = messages[^1].Id;
        }

        var split = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        split.AddThemeConstantOverride("separation", 16);
        _content.AddChild(split);

        // Left pane: message list.
        VBoxContainer listCard = CareerUi.AddCard(split, elevated: false, separation: 6);
        listCard.SizeFlagsStretchRatio = 0.95f;
        CareerUi.SectionHeader(listCard, "MESSAGES", "mail", 15);

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            CareerInboxMessage msg = messages[i];
            int capturedId = msg.Id;
            bool isSelected = msg.Id == _selectedMessageId;
            bool unread = !msg.IsRead && !msg.IsResolved;

            string icon = msg switch
            {
                TransferOfferMessage or ContractRenewalMessage => "contract",
                TrialInviteMessage => "whistle",
                CoachReportMessage => "user",
                _ => "mail"
            };
            string prefix = unread ? "● " : msg.IsResolved ? "✓ " : string.Empty;

            Button btn = CareerUi.MakeButton(
                listCard,
                $"{prefix}{msg.Subject}  (Wk {msg.Week})",
                () =>
                {
                    _selectedMessageId = capturedId;
                    _session.Inbox.MarkRead(capturedId);
                    _notice = string.Empty;
                    Refresh();
                },
                isSelected ? CareerButtonStyle.Primary : CareerButtonStyle.Secondary,
                iconName: icon,
                minHeight: 38f);
            btn.Alignment = HorizontalAlignment.Left;
            btn.ClipText = true;
        }

        // Right pane: selected message detail.
        VBoxContainer detailCard = CareerUi.AddCard(split, elevated: true, separation: 12);
        detailCard.SizeFlagsStretchRatio = 1.35f;

        if (_session.Inbox.Get(_selectedMessageId) is { } selected)
        {
            var subj = new Label
            {
                Text = selected.Subject.ToUpperInvariant(),
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            UiTheme.ApplyDisplayFont(subj, 22);
            subj.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
            detailCard.AddChild(subj);

            bool awaiting = selected.IsAwaitingResponse(_session.Season, _session.Date.Week);
            string statusText = selected.IsResolved
                ? "ANSWERED"
                : awaiting
                    ? $"AWAITING ANSWER (EXPIRES WK {selected.ExpiresWeek})"
                    : "INFORMATIONAL";
            Color statusCol = selected.IsResolved
                ? UiPalette.TextMuted
                : awaiting ? UiPalette.AccentGold : UiPalette.TextSecondary;

            var metaRow = CareerUi.Row(detailCard, separation: 8);
            metaRow.AddChild(CareerUi.MakePill($"SEASON {selected.Season} · WK {selected.Week}", UiPalette.TextSecondary, UiPalette.SurfacePressed, UiPalette.BorderStrong, tabular: true));
            metaRow.AddChild(CareerUi.MakePill(statusText, statusCol, UiPalette.SurfacePressed, UiPalette.WithAlpha(statusCol, 0.50f)));

            CareerUi.BodyText(detailCard, selected.Body, 14, UiPalette.TextPrimary);

            if (selected is CoachReportMessage report)
            {
                CareerUi.KeyValueRow(detailCard, "Verdict", report.Summary, UiPalette.AccentPrimary, keyWidth: 100f);
            }

            if (awaiting)
            {
                if (selected is TransferOfferMessage or ContractRenewalMessage)
                {
                    BuildNegotiableOfferActions(detailCard, selected);
                }
                else
                {
                    var actions = CareerUi.Row(detailCard, separation: 10);
                    int capturedId = selected.Id;
                    CareerUi.MakeButton(actions, "Accept", () => AnswerOffer(capturedId, accept: true), CareerButtonStyle.Primary, iconName: "play", minHeight: 40f);
                    CareerUi.MakeButton(actions, "Decline", () => AnswerOffer(capturedId, accept: false), CareerButtonStyle.Danger, minHeight: 40f);
                }
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Actions & Bench Modal.
    // ---------------------------------------------------------------------------------------------

    private void AdvanceWeek()
    {
        try
        {
            _lastEvent = _session.AdvanceToNextEventOrMatchday();
            _notice = string.Empty;
            ApplyEventTabRouting(_lastEvent, autosaveOnRollover: true);
            Refresh();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            _notice = exception.Message;
            Refresh();
        }
    }

    private void SimMatch()
    {
        try
        {
            IReadOnlyList<CareerMatchResult> results = _session.ResolveHumanMatchViaQuickSim();
            _lastMatchSummary = results.Count == 0
                ? string.Empty
                : "Simulated: " + string.Join(" | ", results.Select(result => result.ToString()));
            GameSession.LastCareerMatchSummary = _lastMatchSummary;
            _session.ApplyMatchdayResults();
            _lastEvent = null;
            _tab = Tab.Overview;
            Autosave();
            Refresh();
        }
        catch (InvalidOperationException exception)
        {
            _notice = exception.Message;
            Refresh();
        }
    }

    private void PlayMatchLive()
    {
        if (_lastEvent?.Kind != CareerEventKind.HumanMatchday)
        {
            _notice = "Advance to your matchday first.";
            Refresh();
            return;
        }

        try
        {
            WorldMatchSetup setup = _session.PrepareHumanLiveMatchSetup(CareerMatchHalfSeconds);
            if (setup.HumanEnginePlayerId is null)
            {
                ShowBenchPopup(setup);
                return;
            }

            ShowMatchdayKitPopup(setup);
        }
        catch (InvalidOperationException exception)
        {
            _notice = exception.Message;
            Refresh();
        }
    }

    private void ShowMatchdayKitPopup(WorldMatchSetup setup)
    {
        CloseKitSelectionPopup(discardMatch: false);

        Control overlay = CreateModalOverlay(out VBoxContainer box, out LiquidGlassPanel panel, minWidth: 620f);
        panel.SetAccentTints(
            UiPalette.FromRgb(setup.HomePrimaryColor),
            UiPalette.FromRgb(setup.AwayPrimaryColor),
            washStrength: 0.14f,
            topStripePx: 2f);
        _kitSelectionOverlay = overlay;

        var heading = new Label { Text = "MATCHDAY KIT SELECTION" };
        UiTheme.ApplyDisplayFont(heading, 26);
        heading.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        box.AddChild(heading);

        CareerUi.BodyText(
            box,
            $"{setup.HomeClubName} vs {setup.AwayClubName} — Leave on Auto for clash-free strips or override either side manually.",
            13,
            UiPalette.TextSecondary);

        KitSelectionMode homeMode = KitSelectionMode.Auto;
        KitSelectionMode awayMode = KitSelectionMode.Auto;
        AddKitSelectionStrip(box, setup, (h, a) =>
        {
            homeMode = h;
            awayMode = a;
        });

        var actions = CareerUi.Row(box, separation: 10);
        Button kickOffBtn = CareerUi.MakeButton(
            actions,
            "Kick Off",
            () =>
            {
                CloseKitSelectionPopup(discardMatch: false);
                GameSession.PendingHomeKitMode = homeMode;
                GameSession.PendingAwayKitMode = awayMode;
                GameSession.PendingCareerMatch = setup;
                GetTree().ChangeSceneToFile(GameSession.MatchScene);
            },
            CareerButtonStyle.Primary,
            iconName: "play",
            minHeight: 42f);

        CareerUi.MakeButton(
            actions,
            "Back",
            () =>
            {
                CloseKitSelectionPopup(discardMatch: true);
                Refresh();
            },
            CareerButtonStyle.Ghost,
            minHeight: 42f);

        UiFocusManager.PushModal(overlay, kickOffBtn);
    }

    private void CloseKitSelectionPopup(bool discardMatch)
    {
        if (_kitSelectionOverlay is not null)
        {
            UiFocusManager.PopModal(_kitSelectionOverlay);
            _kitSelectionOverlay.QueueFree();
            _kitSelectionOverlay = null;
        }

        if (discardMatch)
        {
            _session.DiscardLiveMatch();
        }
    }

    private void ShowBenchPopup(WorldMatchSetup setup)
    {
        CloseBenchPopup(discardMatch: false);

        Control overlay = CreateModalOverlay(out VBoxContainer box, out LiquidGlassPanel panel, minWidth: 620f);
        panel.SetAccentTints(UiPalette.AccentGold, UiPalette.AccentPrimary, washStrength: 0.14f, topStripePx: 2f);
        _benchOverlay = overlay;

        var heading = new Label { Text = "STARTING ON THE BENCH" };
        UiTheme.ApplyDisplayFont(heading, 26);
        heading.AddThemeColorOverride("font_color", UiPalette.AccentGold);
        box.AddChild(heading);

        string match = $"{setup.HomeClubName} v {setup.AwayClubName}";
        CareerUi.BodyText(
            box,
            $"The manager has named you on the substitutes' bench for {match}. Enter the live match to fast-sim until you're called off the bench (or watch from the touchline), or quick-sim the full fixture.",
            13,
            UiPalette.TextSecondary);

        KitSelectionMode homeMode = KitSelectionMode.Auto;
        KitSelectionMode awayMode = KitSelectionMode.Auto;
        AddKitSelectionStrip(box, setup, (h, a) =>
        {
            homeMode = h;
            awayMode = a;
        });

        var actions = CareerUi.Row(box, separation: 10);
        Button startBenchBtn = CareerUi.MakeButton(
            actions,
            "Start Match on Bench",
            () =>
            {
                CloseBenchPopup(discardMatch: false);
                GameSession.PendingHomeKitMode = homeMode;
                GameSession.PendingAwayKitMode = awayMode;
                GameSession.PendingCareerMatch = setup;
                GetTree().ChangeSceneToFile(GameSession.MatchScene);
            },
            CareerButtonStyle.Primary,
            iconName: "play",
            minHeight: 40f);

        CareerUi.MakeButton(
            actions,
            "Quick-Sim Match",
            () =>
            {
                CloseBenchPopup(discardMatch: true);
                SimMatch();
            },
            CareerButtonStyle.Secondary,
            iconName: "whistle",
            minHeight: 40f);

        CareerUi.MakeButton(
            actions,
            "Back",
            () =>
            {
                CloseBenchPopup(discardMatch: true);
                Refresh();
            },
            CareerButtonStyle.Ghost,
            minHeight: 40f);

        UiFocusManager.PushModal(overlay, startBenchBtn);
    }

    private void CloseBenchPopup(bool discardMatch)
    {
        if (_benchOverlay is not null)
        {
            UiFocusManager.PopModal(_benchOverlay);
            _benchOverlay.QueueFree();
            _benchOverlay = null;
        }

        if (discardMatch)
        {
            _session.DiscardLiveMatch();
        }
    }

    private static void AddKitSelectionStrip(
        VBoxContainer parent,
        WorldMatchSetup setup,
        Action<KitSelectionMode, KitSelectionMode> onChanged)
    {
        var stripCol = CareerUi.Column(separation: 8);
        parent.AddChild(stripCol);

        var row = CareerUi.Row(stripCol, separation: 14);
        row.SizeFlagsHorizontal = SizeFlags.ExpandFill;

        CycleSelector homeSelector = BuildClubKitPickerColumn(
            row, $"HOME · {setup.HomeShortCode}", out ColorRect homePrim, out ColorRect homeSec, out Label homeTag);
        CycleSelector awaySelector = BuildClubKitPickerColumn(
            row, $"AWAY · {setup.AwayShortCode}", out ColorRect awayPrim, out ColorRect awaySec, out Label awayTag);

        var clashWarn = new Label
        {
            Text = "Warning: Selected strips clash on the pitch.",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visible = false
        };
        clashWarn.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        clashWarn.AddThemeFontSizeOverride("font_size", 12);
        clashWarn.AddThemeColorOverride("font_color", UiPalette.SemanticWarn);
        stripCol.AddChild(clashWarn);

        void SyncPreview()
        {
            KitSelectionMode hMode = homeSelector.SelectedItem?.Value is KitSelectionMode hm ? hm : KitSelectionMode.Auto;
            KitSelectionMode aMode = awaySelector.SelectedItem?.Value is KitSelectionMode am ? am : KitSelectionMode.Auto;
            onChanged(hMode, aMode);

            MatchKitAssignment kits = ClubKitGenerator.ResolveMatchKits(
                homeClubId: setup.HomeClubId.Value,
                homeName: setup.HomeClubName,
                homePrimary: new KitRgb(setup.HomePrimaryColor.R, setup.HomePrimaryColor.G, setup.HomePrimaryColor.B),
                homeSecondary: new KitRgb(setup.HomeSecondaryColor.R, setup.HomeSecondaryColor.G, setup.HomeSecondaryColor.B),
                awayClubId: setup.AwayClubId.Value,
                awayName: setup.AwayClubName,
                awayPrimary: new KitRgb(setup.AwayPrimaryColor.R, setup.AwayPrimaryColor.G, setup.AwayPrimaryColor.B),
                awaySecondary: new KitRgb(setup.AwaySecondaryColor.R, setup.AwaySecondaryColor.G, setup.AwaySecondaryColor.B),
                homeChoice: hMode,
                awayChoice: aMode);

            ApplyKitSwatch(homePrim, homeSec, homeTag, kits.HomeOutfield, hMode);
            ApplyKitSwatch(awayPrim, awaySec, awayTag, kits.AwayOutfield, aMode);
            clashWarn.Visible = ClubKitGenerator.AreOutfieldKitsClashing(kits.HomeOutfield, kits.AwayOutfield);
        }

        homeSelector.SelectedIndexChanged += _ => SyncPreview();
        awaySelector.SelectedIndexChanged += _ => SyncPreview();
        SyncPreview();
    }

    private static CycleSelector BuildClubKitPickerColumn(
        HBoxContainer parent,
        string caption,
        out ColorRect primarySwatch,
        out ColorRect secondarySwatch,
        out Label resolvedLabel)
    {
        var col = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        col.AddThemeConstantOverride("separation", 6);
        parent.AddChild(col);

        var selector = new CycleSelector
        {
            Caption = caption,
            CustomMinimumSize = new Vector2(0f, 40f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        selector.SetItems(new[]
        {
            new CycleOption("Auto", KitSelectionMode.Auto),
            new CycleOption("Home", KitSelectionMode.Home),
            new CycleOption("Change", KitSelectionMode.Change),
            new CycleOption("Third", KitSelectionMode.Third),
        }, 0);
        col.AddChild(selector);

        var swatchRow = new HBoxContainer { CustomMinimumSize = new Vector2(0f, 18f) };
        swatchRow.AddThemeConstantOverride("separation", 4);
        col.AddChild(swatchRow);

        primarySwatch = new ColorRect
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 18f)
        };
        secondarySwatch = new ColorRect
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 18f)
        };
        swatchRow.AddChild(primarySwatch);
        swatchRow.AddChild(secondarySwatch);

        resolvedLabel = new Label
        {
            Text = "AUTO · HOME",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        resolvedLabel.AddThemeFontOverride("font", UiTheme.BodyMedium);
        resolvedLabel.AddThemeFontSizeOverride("font_size", 11);
        resolvedLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        col.AddChild(resolvedLabel);

        return selector;
    }

    private static void ApplyKitSwatch(
        ColorRect primarySwatch,
        ColorRect secondarySwatch,
        Label resolvedLabel,
        ClubKitRecipe recipe,
        KitSelectionMode mode)
    {
        primarySwatch.Color = new Color(recipe.JerseyPrimary.R / 255f, recipe.JerseyPrimary.G / 255f, recipe.JerseyPrimary.B / 255f);
        secondarySwatch.Color = new Color(recipe.JerseySecondary.R / 255f, recipe.JerseySecondary.G / 255f, recipe.JerseySecondary.B / 255f);
        resolvedLabel.Text = mode == KitSelectionMode.Auto
            ? (recipe.IsChangeStrip ? "AUTO · ALT" : "AUTO · HOME")
            : mode.ToString().ToUpperInvariant();
    }

    /// <summary>Builds a Liquid Glass broadcast modal overlay with scrim and returns its content stack.</summary>
    private Control CreateModalOverlay(out VBoxContainer box, out LiquidGlassPanel panel, float minWidth = 640f)
    {
        var overlay = new Control
        {
            MouseFilter = MouseFilterEnum.Stop,
            ProcessMode = ProcessModeEnum.Always
        };
        overlay.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(overlay);

        var scrim = new ColorRect
        {
            Color = UiPalette.ModalScrim,
            MouseFilter = MouseFilterEnum.Stop
        };
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        overlay.AddChild(scrim);

        var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        overlay.AddChild(center);

        panel = new LiquidGlassPanel
        {
            CustomMinimumSize = new Vector2(minWidth, 0f),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        panel.SetPadding(24, 24, 20, 20);
        panel.SetGlassStyle(new Color(0.045f, 0.068f, 0.112f, 0.90f), blurLod: 3.0f, sheenStrength: 0.04f);
        center.AddChild(panel);

        box = CareerUi.Column(separation: 12);
        panel.AddContent(box);
        return overlay;
    }

    private void AnswerOffer(int messageId, bool accept)
    {
        bool answered = _session.RespondToOffer(messageId, accept);
        _notice = answered
            ? (accept ? "Offer accepted." : "Offer declined.")
            : "That offer can no longer be answered.";
        if (answered) _lastEvent = _session.PeekPendingEvent();
        Autosave();
        Refresh();
    }

    private void RequestTrial()
    {
        try
        {
            CareerInboxMessage invite = _session.RequestAmateurTrial();
            _selectedMessageId = invite.Id;
            _tab = Tab.Inbox;
            _notice = "A trial invite is waiting: accept it to schedule your trial scrimmage.";
        }
        catch (InvalidOperationException exception)
        {
            _notice = exception.Message;
        }

        Refresh();
    }

    private void Autosave()
    {
        if (!CareerSaveFiles.TryAutosave(_session, out string error) && error.Length > 0)
        {
            _notice = error;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Dev-only boot check support (preserved for CareerBootCheckScene.tscn).
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Development-only: rebuilds every hub panel once so the headless boot check exercises all six
    /// screens plus Stage C1-C5 / U6 UI paths (retraining, career history filters, negotiation modal).
    /// </summary>
    public void BootCheckExercisePanels()
    {
        Tab original = _tab;
        for (int index = 0; index < TabSpecs.Length; index++)
        {
            _tab = (Tab)index;
            Refresh();
            GD.Print($"CAREER_BOOT: panel {TabSpecs[index].Label} ok");
        }

        PlayerPosition? originalRetrain = _session.HumanPlayer.RetrainingTarget;
        IReadOnlyList<PlayerPosition> adjacent = PositionGraph.AdjacentOf(_session.HumanPlayer.PrimaryPosition);
        if (adjacent.Count > 0)
        {
            _session.SetRetrainingTarget(adjacent[0]);
            _tab = Tab.Training;
            Refresh();
            GD.Print($"CAREER_BOOT: retraining ui ok target={adjacent[0]}");
            _session.SetRetrainingTarget(originalRetrain);
        }

        CompetitionBucket originalFilter = _historyFilter;
        _tab = Tab.Player;
        for (int i = 0; i < HistoryFilterOptions.Length; i++)
        {
            (CompetitionBucket bucket, string label) = HistoryFilterOptions[i];
            _historyFilter = bucket;
            Refresh();
            GD.Print($"CAREER_BOOT: history filter {label} ok");
        }
        _historyFilter = originalFilter;

        CareerInboxMessage? negotiable = _session.Inbox.Messages.FirstOrDefault(
            m => !m.IsResolved && m is TransferOfferMessage or ContractRenewalMessage);
        if (negotiable is not null)
        {
            OpenNegotiationModal(negotiable.Id);
            CloseNegotiationModal();
            GD.Print($"CAREER_BOOT: negotiation modal ok id={negotiable.Id}");
        }

        _tab = original;
        Refresh();
    }

    private string ClubName(ClubId clubId) =>
        _session.World.Clubs.TryGet(clubId, out WorldClub? club) && club is not null ? club.Name : "—";
}
