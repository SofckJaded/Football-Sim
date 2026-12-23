using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Stage U3 Match Setup ("Matchday Lobby") host inside <see cref="MainMenuNode"/>:
/// mounts the horizontal <see cref="MatchSetupView"/> split layout and the scalable
/// <see cref="ClubBrowserModal"/> overlay, synchronizes backdrop club tints, and hands off
/// <see cref="QuickMatchTeamSetup"/> (club IDs, short codes, kit colours, lineups, profiles)
/// to <see cref="MatchClientNode"/> on Kick Off.
/// </summary>
public partial class MainMenuNode
{
    private MatchSetupView? _matchSetupView;
    private ClubBrowserModal? _clubBrowserModal;
    private bool _clubBrowserTargetIsHome;

    /// <summary>Active Matchday Lobby view when on <see cref="Page.MatchSetup"/> (exposed for verification).</summary>
    internal MatchSetupView? ActiveMatchSetupView =>
        _page == Page.MatchSetup && _matchSetupView is not null && GodotObject.IsInstanceValid(_matchSetupView)
            ? _matchSetupView
            : null;

    /// <summary>Reusable scalable Club Browser modal (exposed for verification).</summary>
    internal ClubBrowserModal? ActiveClubBrowserModal =>
        _clubBrowserModal is not null && GodotObject.IsInstanceValid(_clubBrowserModal)
            ? _clubBrowserModal
            : null;

    internal void ShowMatchSetup()
    {
        CloseCaptureOverlaySilent();
        CloseClubBrowserSilent();

        BeginPage(
            Page.MatchSetup,
            new FooterHintItem(InputPromptGlyph.Navigate, "Navigate / Cycle"),
            new FooterHintItem(InputPromptGlyph.Accept, "Select / Browse"),
            new FooterHintItem(InputPromptGlyph.Secondary, "Randomize"),
            new FooterHintItem(InputPromptGlyph.Tertiary, "Swap Sides"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Back"));

        AddSubPageHeader(
            "MATCHDAY SETUP",
            "Choose Home & Away clubs across Divisions 1–6, inspect tactics & cohesion, and lock your match role.",
            ShowMainMenu);

        EnsureClubBrowserModal();

        var view = new MatchSetupView();
        _matchSetupView = view;

        view.ClubTintsChanged += (homePrimary, awayPrimary) => _backdrop.SetClubTint(homePrimary, awayPrimary);
        view.BrowseClubsRequested += OpenClubBrowserForSide;
        view.BackRequested += ShowMainMenu;
        view.KickOffRequested += LaunchQuickMatchFromView;

        _pageHost.AddChild(view);

        // Sync initial backdrop tint immediately after subscription.
        QuickMatchSideSummary homeSummary = QuickMatchWorld.GetSideSummary(view.HomeClubId, isHome: true);
        QuickMatchSideSummary awaySummary = QuickMatchWorld.GetSideSummary(view.AwayClubId, isHome: false);
        _backdrop.SetClubTint(
            UiPalette.FromRgb(homeSummary.PrimaryColor),
            UiPalette.FromRgb(awaySummary.PrimaryColor));

        RegisterPageFocus(view.InitialFocusControl);
    }

    private void EnsureClubBrowserModal()
    {
        if (_clubBrowserModal is not null && GodotObject.IsInstanceValid(_clubBrowserModal))
        {
            return;
        }

        _clubBrowserModal = new ClubBrowserModal();
        _clubBrowserModal.ClubSelected += clubId =>
        {
            if (_matchSetupView is null || !GodotObject.IsInstanceValid(_matchSetupView)) return;

            if (_clubBrowserTargetIsHome)
            {
                _matchSetupView.SetHomeClub(clubId);
            }
            else
            {
                _matchSetupView.SetAwayClub(clubId);
            }
        };
        AddChild(_clubBrowserModal);
    }

    private void OpenClubBrowserForSide(bool isHome, int currentClubId, int currentTier, Color accentColor)
    {
        EnsureClubBrowserModal();
        _clubBrowserTargetIsHome = isHome;
        _clubBrowserModal!.Open(
            isHome ? "Select Home Club" : "Select Away Club",
            currentClubId,
            initialTierFilter: currentTier,
            accentColor: accentColor);
    }

    private void CloseClubBrowserSilent()
    {
        if (_clubBrowserModal is not null && GodotObject.IsInstanceValid(_clubBrowserModal) && _clubBrowserModal.IsOpen)
        {
            _clubBrowserModal.Cancel();
        }
    }

    private void LaunchQuickMatchFromView()
    {
        if (_matchSetupView is null || !GodotObject.IsInstanceValid(_matchSetupView)) return;

        _matchSetupView.PersistSelectionsToSettings();

        GameSession.PendingScenarioKey = null;
        GameSession.PendingCareerMatch = null;
        GameSession.PendingQuickMatchTeams = _matchSetupView.BuildTeamSetup();
        GameSession.PendingHomeKitMode = _matchSetupView.HomeKitMode;
        GameSession.PendingAwayKitMode = _matchSetupView.AwayKitMode;
        GameSession.PendingMatch = GameSettings.BuildMatchSetup();

        GetTree().ChangeSceneToFile(GameSession.MatchScene);
    }
}
