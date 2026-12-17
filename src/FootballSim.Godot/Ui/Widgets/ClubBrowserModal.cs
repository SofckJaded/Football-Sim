using System;
using System.Collections.Generic;
using Godot;

namespace FootballSim.GodotClient.Ui.Widgets;

/// <summary>Sort ordering for <see cref="ClubBrowserModal"/>.</summary>
public enum ClubBrowserSortMode
{
    OverallDesc = 0,
    OverallAsc = 1,
    NameAsc = 2,
    NameDesc = 3
}

/// <summary>
/// Scalable, gamepad-native club browser modal designed to handle 1,000+ clubs effortlessly via
/// fixed-size pooled 2-column pagination, live division <see cref="TabRail"/> filtering (<c>LB/RB</c>),
/// keyboard search, and OVR / alphabetical sorting. Wired into <see cref="UiFocusManager"/> so focus
/// is trapped while open and restored to the exact caller control on close.
/// </summary>
public partial class ClubBrowserModal : Control
{
    /// <summary>Fixed number of pooled club cards rendered per page (6 rows x 2 columns).</summary>
    public const int PageSize = 12;

    private sealed class ClubCardSlot
    {
        public required Button Button { get; init; }
        public required ColorRect KitStripe { get; init; }
        public required ClubCrestControl Crest { get; init; }
        public required Label NameLabel { get; init; }
        public required Label MetaLabel { get; init; }
        public required Label TierLabel { get; init; }
        public required Label OvrLabel { get; init; }
        public required StyleBoxFlat NormalStyle { get; init; }
        public required StyleBoxFlat SelectedStyle { get; init; }
        public int ClubId { get; set; } = QuickMatchWorld.GenericClubId;
    }

    private readonly LiquidGlassPanel _panel;
    private readonly Label _titleLabel;
    private readonly Label _countBadge;
    private readonly Button _defaultButton;
    private readonly Button _closeButton;
    private readonly TabRail _divisionRail;
    private readonly LineEdit _searchInput;
    private readonly CycleSelector _sortSelector;
    private readonly GridContainer _grid;
    private readonly Label _emptyLabel;
    private readonly Button _prevPageButton;
    private readonly Button _nextPageButton;
    private readonly Label _pageInfoLabel;
    private readonly FooterHintBar _footer;

    private readonly ClubCardSlot[] _slots = new ClubCardSlot[PageSize];
    private readonly List<QuickMatchClubEntry> _sourceClubs = new();
    private readonly List<QuickMatchDivisionEntry> _divisions = new();
    private readonly List<QuickMatchClubEntry> _filtered = new();

    private bool _isOpen;
    private int _currentSelectedClubId = QuickMatchWorld.GenericClubId;
    private int _selectedTierFilter; // 0 = All divisions
    private ClubBrowserSortMode _sortMode = ClubBrowserSortMode.OverallDesc;
    private int _pageIndex;
    private int _visibleSlotCount;

    /// <summary>Raised when the user picks a club (or <see cref="QuickMatchWorld.GenericClubId"/> for Default).</summary>
    public event Action<int>? ClubSelected;

    /// <summary>Raised when the modal is dismissed without selecting a new club.</summary>
    public event Action? Cancelled;

    /// <summary>Whether the modal is currently visible and active on <see cref="UiFocusManager"/>.</summary>
    public bool IsOpen => _isOpen;

    /// <summary>Total number of clubs matching the current division + search filter.</summary>
    public int FilteredCount => _filtered.Count;

    /// <summary>Total number of pages for the current filter (at least 1).</summary>
    public int PageCount => Math.Max(1, (_filtered.Count + PageSize - 1) / PageSize);

    /// <summary>Zero-based current page index.</summary>
    public int CurrentPageIndex => _pageIndex;

    /// <summary>Number of visible club cards on the current page (at most <see cref="PageSize"/>).</summary>
    public int VisibleCardCount => _visibleSlotCount;

    /// <summary>Division filter <see cref="TabRail"/> (exposed for verification).</summary>
    public TabRail DivisionRail => _divisionRail;

    /// <summary>Search <see cref="LineEdit"/> (exposed for verification).</summary>
    public LineEdit SearchInput => _searchInput;

    /// <summary>Sort <see cref="CycleSelector"/> (exposed for verification).</summary>
    public CycleSelector SortSelector => _sortSelector;

    public ClubBrowserModal()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ProcessMode = ProcessModeEnum.Always;
        Visible = false;

        var scrim = new ColorRect
        {
            Color = UiPalette.ModalScrim,
            MouseFilter = MouseFilterEnum.Stop
        };
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(scrim);

        var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);

        _panel = new LiquidGlassPanel
        {
            CustomMinimumSize = new Vector2(960f, 608f),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        _panel.SetPadding(0);
        _panel.SetGlassStyle(new Color(0.045f, 0.068f, 0.112f, 0.90f), blurLod: 3.0f, sheenStrength: 0.04f);
        center.AddChild(_panel);

        var rootStack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        rootStack.AddThemeConstantOverride("separation", 0);
        _panel.AddContent(rootStack);

        var bodyMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        bodyMargin.AddThemeConstantOverride("margin_left", 24);
        bodyMargin.AddThemeConstantOverride("margin_right", 24);
        bodyMargin.AddThemeConstantOverride("margin_top", 20);
        bodyMargin.AddThemeConstantOverride("margin_bottom", 14);
        rootStack.AddChild(bodyMargin);

        var body = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        body.AddThemeConstantOverride("separation", 10);
        bodyMargin.AddChild(body);

        // --- Header row ---
        var headerRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        headerRow.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        body.AddChild(headerRow);

        var accentBar = new ColorRect
        {
            Color = UiPalette.AccentPrimary,
            CustomMinimumSize = new Vector2(4f, 28f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        headerRow.AddChild(accentBar);

        _titleLabel = new Label { Text = "SELECT CLUB" };
        UiTheme.ApplyDisplayFont(_titleLabel, 26);
        _titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        headerRow.AddChild(_titleLabel);

        _countBadge = new Label
        {
            Text = "0 CLUBS",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _countBadge.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        _countBadge.AddThemeFontSizeOverride("font_size", 11);
        _countBadge.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        _countBadge.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(UiPalette.SurfaceElevated, UiPalette.BorderSubtle));
        headerRow.AddChild(_countBadge);

        headerRow.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        _defaultButton = new Button
        {
            Text = "Use Default",
            CustomMinimumSize = new Vector2(118f, 34f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(_defaultButton);
        _defaultButton.Pressed += () => SelectClubAndClose(QuickMatchWorld.GenericClubId);
        headerRow.AddChild(_defaultButton);

        _closeButton = new Button
        {
            Text = "Close",
            CustomMinimumSize = new Vector2(90f, 34f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplyGhostButton(_closeButton);
        _closeButton.Pressed += Cancel;
        headerRow.AddChild(_closeButton);

        // --- Division TabRail (LB/RB switching) ---
        _divisionRail = new TabRail();
        _divisionRail.TabChanged += OnDivisionTabChanged;
        body.AddChild(_divisionRail);

        // --- Filter / Sort toolbar ---
        var toolbar = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        toolbar.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        body.AddChild(toolbar);

        _searchInput = new LineEdit
        {
            PlaceholderText = "Search club name or 3-letter code…",
            ClearButtonEnabled = true,
            CustomMinimumSize = new Vector2(320f, 40f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.All
        };
        _searchInput.TextChanged += _ =>
        {
            _pageIndex = 0;
            RebuildFilteredAndRefresh(focusFirstCard: false);
        };
        _searchInput.FocusEntered += () => _divisionRail.HandleGlobalShortcuts = false;
        _searchInput.FocusExited += () => _divisionRail.HandleGlobalShortcuts = true;
        toolbar.AddChild(_searchInput);

        _sortSelector = new CycleSelector
        {
            Caption = "Sort",
            CustomMinimumSize = new Vector2(270f, 40f),
            SizeFlagsHorizontal = SizeFlags.ShrinkEnd
        };
        _sortSelector.SetItems(new[]
        {
            "OVR High → Low",
            "OVR Low → High",
            "Name A → Z",
            "Name Z → A"
        }, 0);
        _sortSelector.SelectedIndexChanged += idx =>
        {
            _sortMode = (ClubBrowserSortMode)Math.Clamp(idx, 0, 3);
            _pageIndex = 0;
            RebuildFilteredAndRefresh(focusFirstCard: false);
        };
        toolbar.AddChild(_sortSelector);

        // --- Pooled 2-column club grid ---
        var gridHost = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        gridHost.AddThemeConstantOverride("separation", 6);
        body.AddChild(gridHost);

        _grid = new GridContainer
        {
            Columns = 2,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _grid.AddThemeConstantOverride("h_separation", 10);
        _grid.AddThemeConstantOverride("v_separation", 8);
        gridHost.AddChild(_grid);

        for (int i = 0; i < PageSize; i++)
        {
            ClubCardSlot slot = BuildClubCardSlot(i);
            _slots[i] = slot;
            _grid.AddChild(slot.Button);
        }

        _emptyLabel = new Label
        {
            Visible = false,
            Text = "No clubs match the current filter. Clear search or switch divisions.",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _emptyLabel.AddThemeFontOverride("font", UiTheme.BodyMedium);
        _emptyLabel.AddThemeFontSizeOverride("font_size", 14);
        _emptyLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        gridHost.AddChild(_emptyLabel);

        // --- Pagination bar ---
        var pageRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        pageRow.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        body.AddChild(pageRow);

        _prevPageButton = new Button
        {
            Text = "Prev Page",
            Icon = UiIcons.GetIcon("chevron-left"),
            CustomMinimumSize = new Vector2(126f, 34f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(_prevPageButton);
        _prevPageButton.Pressed += PreviousPage;
        pageRow.AddChild(_prevPageButton);

        _pageInfoLabel = new Label
        {
            Text = "Page 1 / 1",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _pageInfoLabel.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        _pageInfoLabel.AddThemeFontSizeOverride("font_size", 13);
        _pageInfoLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        pageRow.AddChild(_pageInfoLabel);

        _nextPageButton = new Button
        {
            Text = "Next Page",
            Icon = UiIcons.GetIcon("chevron-right"),
            IconAlignment = HorizontalAlignment.Right,
            CustomMinimumSize = new Vector2(126f, 34f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(_nextPageButton);
        _nextPageButton.Pressed += NextPage;
        pageRow.AddChild(_nextPageButton);

        // --- Compact modal footer bar ---
        _footer = new FooterHintBar();
        _footer.SetCompactModalStyle(horizontalPadding: 24, centerHints: false);
        _footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Navigate, "Browse"),
            new FooterHintItem(InputPromptGlyph.Accept, "Select Club"),
            new FooterHintItem(InputPromptGlyph.TabPrev, "Prev Div"),
            new FooterHintItem(InputPromptGlyph.TabNext, "Next Div"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Back"));
        rootStack.AddChild(_footer);
    }

    public override void _Input(InputEvent @event)
    {
        if (!_isOpen || !Visible) return;
        if (!ReferenceEquals(UiFocusManager.ActiveModalRoot, this)) return;

        if (@event.IsActionPressed("ui_cancel", allowEcho: false))
        {
            Cancel();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        // Keyboard PageUp / PageDown flip pages directly (without colliding with LB/RB division tabs).
        if (@event is InputEventKey key && key.Pressed && !key.Echo)
        {
            if (key.Keycode == Key.Pageup)
            {
                PreviousPage();
                GetViewport()?.SetInputAsHandled();
            }
            else if (key.Keycode == Key.Pagedown)
            {
                NextPage();
                GetViewport()?.SetInputAsHandled();
            }
        }
    }

    /// <summary>
    /// Opens the browser modal for <paramref name="title"/> using the supplied clubs and divisions
    /// (defaults to <see cref="QuickMatchWorld.AllClubs"/> and <see cref="QuickMatchWorld.Divisions"/>).
    /// </summary>
    public void Open(
        string title,
        int currentClubId,
        int initialTierFilter = 0,
        Color? accentColor = null,
        IReadOnlyList<QuickMatchClubEntry>? clubs = null,
        IReadOnlyList<QuickMatchDivisionEntry>? divisions = null)
    {
        _titleLabel.Text = title.ToUpperInvariant();
        _currentSelectedClubId = currentClubId;
        _selectedTierFilter = Math.Max(0, initialTierFilter);
        _sortMode = ClubBrowserSortMode.OverallDesc;
        _sortSelector.Select(0, notify: false);
        _searchInput.Text = string.Empty;
        _divisionRail.HandleGlobalShortcuts = true;

        Color tint = accentColor ?? UiPalette.AccentPrimary;
        _panel.SetAccentTints(tint, UiPalette.AccentPrimary, washStrength: 0.14f, topStripePx: 2f);

        _sourceClubs.Clear();
        IReadOnlyList<QuickMatchClubEntry> srcClubs = clubs ?? QuickMatchWorld.AllClubs;
        for (int i = 0; i < srcClubs.Count; i++)
        {
            _sourceClubs.Add(srcClubs[i]);
        }

        _divisions.Clear();
        IReadOnlyList<QuickMatchDivisionEntry> srcDivs = divisions ?? QuickMatchWorld.Divisions;
        for (int i = 0; i < srcDivs.Count; i++)
        {
            _divisions.Add(srcDivs[i]);
        }

        RebuildDivisionTabs();
        RebuildFilteredList();

        // Jump straight to the page containing the currently selected club (if present in the filtered set).
        _pageIndex = 0;
        int selectedSlotIndex = 0;
        if (currentClubId > QuickMatchWorld.GenericClubId)
        {
            for (int i = 0; i < _filtered.Count; i++)
            {
                if (_filtered[i].ClubId == currentClubId)
                {
                    _pageIndex = i / PageSize;
                    selectedSlotIndex = i % PageSize;
                    break;
                }
            }
        }

        BindCurrentPage();

        Visible = true;
        _isOpen = true;
        MoveToFront();

        Control initialFocus = _visibleSlotCount > 0
            ? _slots[Math.Clamp(selectedSlotIndex, 0, _visibleSlotCount - 1)].Button
            : _defaultButton;
        UiFocusManager.PushModal(this, initialFocus);
    }

    /// <summary>Switches the active division filter programmatically (<c>0</c> = All).</summary>
    public void SetDivisionFilter(int tier)
    {
        int targetTab = 0;
        if (tier > 0)
        {
            for (int i = 0; i < _divisions.Count; i++)
            {
                if (_divisions[i].Tier == tier)
                {
                    targetTab = i + 1;
                    break;
                }
            }
        }

        _divisionRail.SelectTab(targetTab, notify: true);
    }

    /// <summary>Updates the search query programmatically (for tests/shortcuts).</summary>
    public void SetSearchText(string query)
    {
        _searchInput.Text = query ?? string.Empty;
        _pageIndex = 0;
        RebuildFilteredAndRefresh(focusFirstCard: false);
    }

    /// <summary>Updates the sort mode programmatically.</summary>
    public void SetSortMode(ClubBrowserSortMode mode)
    {
        _sortMode = mode;
        _sortSelector.Select((int)mode, notify: false);
        _pageIndex = 0;
        RebuildFilteredAndRefresh(focusFirstCard: false);
    }

    /// <summary>Flips to the previous page if available.</summary>
    public void PreviousPage()
    {
        if (_pageIndex <= 0) return;
        _pageIndex--;
        BindCurrentPage();
        FocusFirstVisibleCard();
    }

    /// <summary>Flips to the next page if available.</summary>
    public void NextPage()
    {
        if (_pageIndex + 1 >= PageCount) return;
        _pageIndex++;
        BindCurrentPage();
        FocusFirstVisibleCard();
    }

    /// <summary>Selects the club at <paramref name="slotIndex"/> on the current page (exposed for verification).</summary>
    public void ActivateVisibleSlot(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= _visibleSlotCount) return;
        SelectClubAndClose(_slots[slotIndex].ClubId);
    }

    /// <summary>Dismisses the modal without changing selection and restores prior focus.</summary>
    public void Cancel()
    {
        if (!_isOpen) return;
        CloseInternal();
        Cancelled?.Invoke();
    }

    private void SelectClubAndClose(int clubId)
    {
        if (!_isOpen) return;
        CloseInternal();
        ClubSelected?.Invoke(clubId);
    }

    private void CloseInternal()
    {
        _isOpen = false;
        _divisionRail.HandleGlobalShortcuts = true;
        // Pop before hiding so UiFocusManager.PruneInvalidModals() preserves PreviousFocus.
        UiFocusManager.PopModal(this);
        Visible = false;
    }

    private void RebuildDivisionTabs()
    {
        var items = new List<TabRailItem>(_divisions.Count + 1)
        {
            new("all", "All")
        };

        int activeTab = 0;
        for (int i = 0; i < _divisions.Count; i++)
        {
            QuickMatchDivisionEntry div = _divisions[i];
            string label = $"Div {div.Tier}";
            items.Add(new TabRailItem($"tier_{div.Tier}", label));
            if (div.Tier == _selectedTierFilter)
            {
                activeTab = i + 1;
            }
        }

        _divisionRail.SetTabs(items, activeTab);
    }

    private void OnDivisionTabChanged(int tabIndex)
    {
        _selectedTierFilter = tabIndex <= 0 || tabIndex - 1 >= _divisions.Count
            ? 0
            : _divisions[tabIndex - 1].Tier;
        _pageIndex = 0;
        RebuildFilteredAndRefresh(focusFirstCard: true);
    }

    private void RebuildFilteredAndRefresh(bool focusFirstCard)
    {
        RebuildFilteredList();
        BindCurrentPage();
        if (focusFirstCard)
        {
            FocusFirstVisibleCard();
        }
    }

    private void RebuildFilteredList()
    {
        _filtered.Clear();
        string query = _searchInput.Text.Trim();
        bool hasQuery = query.Length > 0;

        for (int i = 0; i < _sourceClubs.Count; i++)
        {
            QuickMatchClubEntry club = _sourceClubs[i];
            if (_selectedTierFilter > 0 && club.Tier != _selectedTierFilter)
            {
                continue;
            }

            if (hasQuery &&
                !club.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !club.ShortCode.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !club.TacticalStyle.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _filtered.Add(club);
        }

        _filtered.Sort(CompareClubs);
        _pageIndex = Math.Clamp(_pageIndex, 0, Math.Max(0, PageCount - 1));
    }

    private int CompareClubs(QuickMatchClubEntry a, QuickMatchClubEntry b) => _sortMode switch
    {
        ClubBrowserSortMode.OverallDesc =>
            b.SquadOverall != a.SquadOverall
                ? b.SquadOverall.CompareTo(a.SquadOverall)
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
        ClubBrowserSortMode.OverallAsc =>
            a.SquadOverall != b.SquadOverall
                ? a.SquadOverall.CompareTo(b.SquadOverall)
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
        ClubBrowserSortMode.NameDesc =>
            string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase),
        _ =>
            string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
    };

    private void BindCurrentPage()
    {
        int total = _filtered.Count;
        int start = _pageIndex * PageSize;
        int visible = Math.Clamp(total - start, 0, PageSize);
        _visibleSlotCount = visible;

        _countBadge.Text = total == 1 ? "1 CLUB" : $"{total} CLUBS";
        _grid.Visible = visible > 0;
        _emptyLabel.Visible = visible == 0;

        for (int i = 0; i < PageSize; i++)
        {
            ClubCardSlot slot = _slots[i];
            if (i >= visible)
            {
                slot.Button.Visible = false;
                slot.ClubId = QuickMatchWorld.GenericClubId;
                continue;
            }

            QuickMatchClubEntry club = _filtered[start + i];
            slot.ClubId = club.ClubId;
            slot.Button.Visible = true;
            slot.KitStripe.Color = UiPalette.FromRgb(club.PrimaryColor);
            slot.Crest.SetClub(club, displaySize: 28);
            slot.NameLabel.Text = club.Name;
            slot.MetaLabel.Text = $"{club.ShortCode} · {club.TacticalStyle}";
            slot.TierLabel.Text = $"DIV {club.Tier}";
            slot.OvrLabel.Text = $"{club.SquadOverall:0.0}";

            bool isSelected = club.ClubId == _currentSelectedClubId;
            slot.Button.AddThemeStyleboxOverride("normal", isSelected ? slot.SelectedStyle : slot.NormalStyle);
        }

        int totalPages = PageCount;
        _prevPageButton.Disabled = _pageIndex <= 0;
        _nextPageButton.Disabled = _pageIndex + 1 >= totalPages;

        if (total == 0)
        {
            _pageInfoLabel.Text = "No matching clubs";
        }
        else
        {
            int from = start + 1;
            int to = start + visible;
            _pageInfoLabel.Text = $"Showing {from}–{to} of {total}  ·  Page {_pageIndex + 1} / {totalPages}";
        }

        WireGridFocusNeighbors();
    }

    private void WireGridFocusNeighbors()
    {
        for (int i = 0; i < _visibleSlotCount; i++)
        {
            Button btn = _slots[i].Button;
            btn.FocusNeighborLeft = new NodePath();
            btn.FocusNeighborRight = new NodePath();
            btn.FocusNeighborTop = new NodePath();
            btn.FocusNeighborBottom = new NodePath();

            int col = i % 2;
            if (col == 0 && i + 1 < _visibleSlotCount)
            {
                btn.FocusNeighborRight = btn.GetPathTo(_slots[i + 1].Button);
            }
            else if (col == 1)
            {
                btn.FocusNeighborLeft = btn.GetPathTo(_slots[i - 1].Button);
            }

            if (i >= 2)
            {
                btn.FocusNeighborTop = btn.GetPathTo(_slots[i - 2].Button);
            }
            else
            {
                btn.FocusNeighborTop = btn.GetPathTo(col == 0 ? _searchInput : _sortSelector);
            }

            if (i + 2 < _visibleSlotCount)
            {
                btn.FocusNeighborBottom = btn.GetPathTo(_slots[i + 2].Button);
            }
            else
            {
                Button pageTarget = !_nextPageButton.Disabled
                    ? _nextPageButton
                    : (!_prevPageButton.Disabled ? _prevPageButton : _closeButton);
                btn.FocusNeighborBottom = btn.GetPathTo(pageTarget);
            }
        }
    }

    private void FocusFirstVisibleCard()
    {
        if (_visibleSlotCount > 0)
        {
            _slots[0].Button.GrabFocus();
        }
        else
        {
            _defaultButton.GrabFocus();
        }
    }

    private ClubCardSlot BuildClubCardSlot(int slotIndex)
    {
        var normalStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceElevated,
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = 0,
            ContentMarginRight = 10,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        normalStyle.SetBorderWidthAll(1);
        normalStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var selectedStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceHover, 0.96f),
            BorderColor = UiPalette.AccentPrimary,
            ContentMarginLeft = 0,
            ContentMarginRight = 10,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        selectedStyle.SetBorderWidthAll(1);
        selectedStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var hoverStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceHover,
            BorderColor = UiPalette.BorderStrong,
            ContentMarginLeft = 0,
            ContentMarginRight = 10,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        hoverStyle.SetBorderWidthAll(1);
        hoverStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        var button = new Button
        {
            Text = string.Empty,
            CustomMinimumSize = new Vector2(0f, 54f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.All,
            Visible = false
        };
        button.AddThemeStyleboxOverride("normal", normalStyle);
        button.AddThemeStyleboxOverride("hover", hoverStyle);
        button.AddThemeStyleboxOverride("pressed", selectedStyle);
        button.AddThemeStyleboxOverride("focus", UiTheme.FocusRing());

        var row = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        row.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        row.AddThemeConstantOverride("separation", 10);
        button.AddChild(row);

        var kitStripe = new ColorRect
        {
            Color = UiPalette.AccentPrimary,
            CustomMinimumSize = new Vector2(4f, 0f),
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        row.AddChild(kitStripe);

        var crest = new ClubCrestControl();
        row.AddChild(crest);

        var textCol = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        textCol.AddThemeConstantOverride("separation", 1);
        row.AddChild(textCol);

        var nameLabel = new Label
        {
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore
        };
        nameLabel.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        nameLabel.AddThemeFontSizeOverride("font_size", 14);
        nameLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        textCol.AddChild(nameLabel);

        var metaLabel = new Label
        {
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore
        };
        metaLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        metaLabel.AddThemeFontSizeOverride("font_size", 11);
        metaLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        textCol.AddChild(metaLabel);

        var tierLabel = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        tierLabel.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        tierLabel.AddThemeFontSizeOverride("font_size", 10);
        tierLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        tierLabel.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(UiPalette.WithAlpha(UiPalette.BgCanvas, 0.72f), UiPalette.BorderSubtle));
        row.AddChild(tierLabel);

        var ovrLabel = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CustomMinimumSize = new Vector2(44f, 26f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        ovrLabel.AddThemeFontOverride("font", UiTheme.DisplayTabularFont);
        ovrLabel.AddThemeFontSizeOverride("font_size", 18);
        ovrLabel.AddThemeColorOverride("font_color", UiPalette.AccentGold);
        ovrLabel.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(UiPalette.WithAlpha(UiPalette.BgCanvas, 0.78f), UiPalette.BorderSubtle));
        row.AddChild(ovrLabel);

        row.AddChild(new Control { CustomMinimumSize = new Vector2(8f, 0f), MouseFilter = MouseFilterEnum.Ignore });

        int capturedSlot = slotIndex;
        button.Pressed += () => ActivateVisibleSlot(capturedSlot);

        return new ClubCardSlot
        {
            Button = button,
            KitStripe = kitStripe,
            Crest = crest,
            NameLabel = nameLabel,
            MetaLabel = metaLabel,
            TierLabel = tierLabel,
            OvrLabel = ovrLabel,
            NormalStyle = normalStyle,
            SelectedStyle = selectedStyle
        };
    }
}
