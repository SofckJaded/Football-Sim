using System;
using System.Collections.Generic;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.World.Data;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Headless verification check for Stage U3 (Matchday Lobby horizontal split layout, Home/Away
/// Division &amp; Club CycleSelectors, Swap/Randomize, PositionZonePreview, ShowDeveloperTools gating,
/// scalable ClubBrowserModal with 1,500-club stress test &amp; focus-stack restoration, and
/// QuickMatchTeamSetup metadata handoff). Run with:
/// <c>Godot.exe --headless --path src/FootballSim.Godot res://Dev/UiU3VerifyScene.tscn --quit-after 240</c>.
/// </summary>
public partial class UiU3VerifyNode : Node
{
    private MainMenuNode? _menu;
    private int _phase;
    private int _failures;
    private bool _originalDevTools;
    private int _originalHomeClubId;
    private int _originalAwayClubId;
    private int _originalPositionIndex;
    private int _originalHalfLength;

    public override void _Ready()
    {
        GameSettings.Load();
        _originalDevTools = GameSettings.ShowDeveloperTools;
        _originalHomeClubId = GameSettings.HomeClubId;
        _originalAwayClubId = GameSettings.AwayClubId;
        _originalPositionIndex = GameSettings.LastPositionIndex;
        _originalHalfLength = GameSettings.HalfLengthMinutes;

        GameSettings.SetShowDeveloperTools(true);

        _menu = new MainMenuNode();
        AddChild(_menu);
        _phase = 1;
    }

    public override void _Process(double delta)
    {
        if (_phase <= 0 || _menu is null) return;

        try
        {
            switch (_phase)
            {
                case 1:
                    _menu.ShowMatchSetup();
                    _phase = 2;
                    break;

                case 2:
                {
                    MatchSetupView? view = _menu.ActiveMatchSetupView;
                    Check(view is not null, "MatchSetupView must be mounted on MatchSetup page");
                    if (view is null) { Finish(); return; }

                    Check(!HasAnyOptionButton(_menu), "Matchday Lobby must contain zero OptionButtons");
                    Check(GetViewport().GuiGetFocusOwner() is not null, "Matchday Lobby must have valid initial focus");
                    Check(view.DebugSelector is not null, "DebugSelector must be visible when ShowDeveloperTools is true");

                    // Select Division 1 for Home and Division 2 for Away via CycleSelectors.
                    view.HomeDivisionSelector.Select(1, notify: true);
                    view.AwayDivisionSelector.Select(2, notify: true);
                    Check(view.HomeClubId > QuickMatchWorld.GenericClubId, "Home club should be a Div 1 world club");
                    Check(view.AwayClubId > QuickMatchWorld.GenericClubId, "Away club should be a Div 2 world club");

                    int homeBeforeSwap = view.HomeClubId;
                    int awayBeforeSwap = view.AwayClubId;
                    view.SwapSides();
                    Check(view.HomeClubId == awayBeforeSwap && view.AwayClubId == homeBeforeSwap,
                        "SwapSides must exchange Home and Away club IDs");

                    // Verify QuickMatchTeamSetup carries club IDs, short codes, and kit colors cleanly.
                    QuickMatchTeamSetup? teamSetup = view.BuildTeamSetup();
                    Check(teamSetup is not null, "BuildTeamSetup should return non-null for world clubs");
                    if (teamSetup is not null)
                    {
                        Check(teamSetup.HomeClubId == view.HomeClubId, "QuickMatchTeamSetup.HomeClubId must match");
                        Check(teamSetup.AwayClubId == view.AwayClubId, "QuickMatchTeamSetup.AwayClubId must match");
                        Check(!string.IsNullOrWhiteSpace(teamSetup.HomeShortCode), "HomeShortCode must be populated");
                        Check(!string.IsNullOrWhiteSpace(teamSetup.AwayShortCode), "AwayShortCode must be populated");
                        Check(teamSetup.HomePrimaryColor != default, "HomePrimaryColor must be populated");
                        Check(teamSetup.AwayPrimaryColor != default, "AwayPrimaryColor must be populated");
                    }

                    // Randomize must produce two distinct world clubs.
                    view.RandomizeMatchup();
                    Check(view.HomeClubId > QuickMatchWorld.GenericClubId &&
                          view.AwayClubId > QuickMatchWorld.GenericClubId &&
                          view.HomeClubId != view.AwayClubId,
                        "RandomizeMatchup must pick two distinct world clubs");

                    // Position & Half Length selectors + PositionZonePreview sync.
                    view.PositionSelector.Select(0, notify: true);
                    Check(view.PositionPreview.SelectedPlayerId is null, "Spectate Full AI must set PositionPreview to null");
                    view.PositionSelector.Select(9, notify: true);
                    Check(view.PositionPreview.SelectedPlayerId == 9, "Selecting Striker #9 must highlight shirt 9 on PositionPreview");
                    view.HalfLengthSelector.Select(3, notify: true);
                    Check(view.SelectedHalfLengthMinutes == MatchPresets.HalfLengthMinuteOptions[3],
                        "HalfLengthSelector must update SelectedHalfLengthMinutes");

                    // Open ClubBrowserModal via HomeClubSelector.Activate() (PickerRequested).
                    view.HomeClubSelector.GrabFocus();
                    view.HomeClubSelector.Activate();
                    _phase = 3;
                    break;
                }

                case 3:
                {
                    ClubBrowserModal? browser = _menu.ActiveClubBrowserModal;
                    Check(browser is not null && browser.IsOpen, "ClubBrowserModal must open from Club CycleSelector Accept");
                    Check(UiFocusManager.ModalDepth == 1, $"Expected ModalDepth 1, got {UiFocusManager.ModalDepth}");
                    Check(UiFocusManager.IsAllowedInActiveModal(GetViewport().GuiGetFocusOwner()),
                        "Focus owner must be inside ClubBrowserModal");

                    // Filter to Div 3, sort A-Z, pick first visible slot.
                    browser!.SetDivisionFilter(3);
                    browser.SetSortMode(ClubBrowserSortMode.NameAsc);
                    Check(browser.FilteredCount > 0, "Div 3 filter should return clubs");
                    browser.ActivateVisibleSlot(0);
                    _phase = 4;
                    break;
                }

                case 4:
                {
                    MatchSetupView? view = _menu.ActiveMatchSetupView!;
                    ClubBrowserModal? browser = _menu.ActiveClubBrowserModal!;
                    Check(!browser.IsOpen, "ClubBrowserModal must close after selecting a club");
                    Check(UiFocusManager.ModalDepth == 0, "ModalDepth must return to 0");
                    QuickMatchClubEntry? picked = QuickMatchWorld.FindClub(view.HomeClubId);
                    Check(picked is not null && picked.Tier == 3, "Home club should now be from Div 3");
                    Check(ReferenceEquals(GetViewport().GuiGetFocusOwner(), view.HomeClubSelector),
                        "Focus must restore to HomeClubSelector after browser closes");

                    // Open from AwayBrowseButton, then cancel and verify exact focus restoration.
                    view.AwayBrowseButton.GrabFocus();
                    view.AwayBrowseButton.EmitSignal(BaseButton.SignalName.Pressed);
                    _phase = 5;
                    break;
                }

                case 5:
                {
                    ClubBrowserModal? browser = _menu.ActiveClubBrowserModal!;
                    Check(browser.IsOpen, "ClubBrowserModal must open from AwayBrowseButton");
                    browser.Cancel();
                    _phase = 6;
                    break;
                }

                case 6:
                {
                    MatchSetupView? view = _menu.ActiveMatchSetupView!;
                    Control? owner = GetViewport().GuiGetFocusOwner();
                    Check(ReferenceEquals(owner, view.AwayBrowseButton),
                        $"Cancel must restore focus to exact AwayBrowseButton (actual: {owner?.GetType().Name ?? "null"} '{owner?.Name}')");

                    // 1,500-club scalability stress test on ClubBrowserModal.
                    VerifyClubBrowserScalability(_menu.ActiveClubBrowserModal!);

                    // Verify ShowDeveloperTools == false hides DebugSelector on Match Setup.
                    GameSettings.SetShowDeveloperTools(false);
                    _menu.ShowMatchSetup();
                    _phase = 7;
                    break;
                }

                case 7:
                {
                    MatchSetupView? view = _menu.ActiveMatchSetupView!;
                    Check(view.DebugSelector is null, "DebugSelector must be hidden when ShowDeveloperTools is false");
                    Check(!view.DebugModeEnabled, "DebugModeEnabled must be false when ShowDeveloperTools is false");
                    Finish();
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"U3_VERIFY EXCEPTION (phase {_phase}): {ex}");
            _failures++;
            Finish();
        }
    }

    private void VerifyClubBrowserScalability(ClubBrowserModal browser)
    {
        const int totalSynthetic = 1500;
        const int tierCount = 10;

        var syntheticDivs = new List<QuickMatchDivisionEntry>(tierCount);
        for (int t = 1; t <= tierCount; t++)
        {
            syntheticDivs.Add(new QuickMatchDivisionEntry(t, $"League {t}", $"Div {t}"));
        }

        var syntheticClubs = new List<QuickMatchClubEntry>(totalSynthetic);
        for (int i = 1; i <= totalSynthetic; i++)
        {
            int tier = ((i - 1) % tierCount) + 1;
            syntheticClubs.Add(new QuickMatchClubEntry(
                ClubId: 10000 + i,
                Tier: tier,
                Name: $"Synthetic FC {i:0000}",
                ShortCode: $"S{i % 100:00}",
                SquadOverall: 50f + (i % 40) + (i % 9) * 0.1f,
                TacticalStyle: i % 2 == 0 ? "Possession Control" : "Direct Counterattack",
                PrimaryColor: new RgbColor((byte)((i * 37) & 255), (byte)((i * 73) & 255), (byte)((i * 113) & 255)),
                SecondaryColor: new RgbColor(240, 244, 248)));
        }

        browser.Open("Stress Test 1500 Clubs", QuickMatchWorld.GenericClubId, 0, null, syntheticClubs, syntheticDivs);
        Check(browser.FilteredCount == totalSynthetic, $"Expected {totalSynthetic} filtered clubs, got {browser.FilteredCount}");
        Check(browser.PageCount == (totalSynthetic + ClubBrowserModal.PageSize - 1) / ClubBrowserModal.PageSize,
            $"Unexpected PageCount {browser.PageCount}");
        Check(browser.VisibleCardCount == ClubBrowserModal.PageSize,
            $"VisibleCardCount must stay bounded to PageSize ({ClubBrowserModal.PageSize}), got {browser.VisibleCardCount}");

        browser.NextPage();
        Check(browser.CurrentPageIndex == 1, "NextPage should advance to page 1");
        browser.PreviousPage();
        Check(browser.CurrentPageIndex == 0, "PreviousPage should return to page 0");

        browser.SetDivisionFilter(4);
        Check(browser.FilteredCount == totalSynthetic / tierCount,
            $"Expected {totalSynthetic / tierCount} clubs in Div 4, got {browser.FilteredCount}");

        browser.SetDivisionFilter(0);
        browser.SetSearchText("Synthetic FC 1234");
        Check(browser.FilteredCount == 1, $"Search for exact synthetic club should return 1 result, got {browser.FilteredCount}");

        browser.Cancel();
        GD.Print("U3_VERIFY: 1,500-club scalability stress test OK");
    }

    private static bool HasAnyOptionButton(Node root)
    {
        foreach (Node child in root.GetChildren())
        {
            if (child is OptionButton || HasAnyOptionButton(child))
            {
                return true;
            }
        }
        return false;
    }

    private void Check(bool condition, string message)
    {
        if (!condition)
        {
            _failures++;
            GD.PrintErr($"U3_VERIFY FAIL: {message}");
        }
    }

    private void Finish()
    {
        _phase = 0;

        // Restore original user settings cleanly.
        GameSettings.SetShowDeveloperTools(_originalDevTools);
        GameSettings.SetMatchClubs(_originalHomeClubId, _originalAwayClubId);
        GameSettings.SetLastPositionIndex(_originalPositionIndex);
        GameSettings.SetHalfLengthMinutes(_originalHalfLength);
        GameSettings.Save();

        if (_failures == 0)
        {
            GD.Print("U3_VERIFY_PASS: All Stage U3 checks succeeded.");
            GetTree().Quit(0);
        }
        else
        {
            GD.PrintErr($"U3_VERIFY_FAIL: {_failures} check(s) failed.");
            GetTree().Quit(1);
        }
    }
}
