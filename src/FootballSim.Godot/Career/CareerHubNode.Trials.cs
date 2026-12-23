using System;
using System.Collections.Generic;
using FootballSim.GodotClient.Ui;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.World;
using Godot;

namespace FootballSim.GodotClient;

public partial class CareerHubNode
{
    private const float TrialMatchHalfSeconds = 180f;

    private void BuildTrialMatchdayBanner(VBoxContainer parent)
    {
        if (!_session.HasPendingTrialMatch) return;

        _session.World.Clubs.TryGet(_session.PendingTrialClubId, out WorldClub? club);
        string clubName = club?.Name ?? ClubName(_session.PendingTrialClubId);

        var banner = new LiquidGlassPanel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        banner.SetPadding(20, 20, 16, 16);
        Color tint = club is not null ? UiPalette.FromRgb(club.PrimaryColor) : UiPalette.AccentGold;
        banner.SetAccentTints(tint, UiPalette.AccentGold, washStrength: 0.16f, topStripePx: 2f);
        parent.AddChild(banner);

        var row = CareerUi.Row(separation: 16);
        row.Alignment = BoxContainer.AlignmentMode.Center;
        banner.AddContent(row);

        row.AddChild(CareerUi.MakeClubBadge(club, 52));

        var col = CareerUi.Column(row, separation: 6);
        var title = new Label { Text = $"TRIAL MATCHDAY — {clubName.ToUpperInvariant()}" };
        UiTheme.ApplyDisplayFont(title, 22);
        title.AddThemeColorOverride("font_color", UiPalette.AccentGold);
        col.AddChild(title);

        CareerUi.BodyText(
            col,
            $"Trial scrimmage scheduled at {clubName}. Target rating 6.4+ for a squad contract, 7.2+ for a strong offer. Trial scrimmages do not count toward competitive stats.",
            12,
            UiPalette.TextPrimary);

        var actions = CareerUi.Row(col, separation: 10);
        CareerUi.MakeButton(actions, "Play Trial Match (Live)", PlayTrialMatchLive, CareerButtonStyle.Primary, iconName: "play", minHeight: 38f);
        CareerUi.MakeButton(actions, "Quick-Sim Trial", SimTrialMatch, CareerButtonStyle.Secondary, iconName: "whistle", minHeight: 38f);
    }

    private void BuildFreeAgentBoardSection(VBoxContainer parent)
    {
        if (_session.HumanPlayer.ClubId.IsValid || _session.HumanPlayer.IsRetired) return;

        VBoxContainer card = CareerUi.AddCard(parent, elevated: false, separation: 10);
        CareerUi.SectionHeader(card, "FREE AGENT & TRIALS BOARD", "whistle", 16);
        CareerUi.BodyText(
            card,
            "Clubs currently showing openings around your position. Apply directly for a trial (4-week cooldown per club) or advance week-by-week to train solo.",
            12,
            UiPalette.TextSecondary);

        IReadOnlyList<FreeAgentOpening> openings = _session.GetFreeAgentBoard();
        if (openings.Count == 0)
        {
            CareerUi.BodyText(card, "No club openings listed right now. Advance a week to refresh.", 12, UiPalette.TextMuted);
            return;
        }

        for (int index = 0; index < openings.Count; index++)
        {
            FreeAgentOpening opening = openings[index];
            ClubId capturedClub = opening.ClubId;
            _session.World.Clubs.TryGet(opening.ClubId, out WorldClub? club);

            var rowPanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            rowPanel.AddThemeStyleboxOverride("panel", index % 2 == 0 ? UiTheme.TableRowEven() : UiTheme.TableRowOdd());
            card.AddChild(rowPanel);

            var row = CareerUi.Row(rowPanel, separation: 10);
            row.Alignment = BoxContainer.AlignmentMode.Center;

            row.AddChild(CareerUi.MakeClubBadge(club, 32));
            row.AddChild(CareerUi.MakePill($"T{opening.Tier}", UiPalette.AccentPrimary, UiPalette.SurfacePressed, UiPalette.BorderStrong, tabular: true));

            var infoCol = CareerUi.Column(row, separation: 2);
            CareerUi.BodyText(infoCol, $"{opening.ClubName} ({opening.City})", 13, UiPalette.TextPrimary, bold: true);
            CareerUi.BodyText(infoCol, $"Reputation {opening.Reputation}  ·  Squad Need: {opening.NeedLevel}", 11, UiPalette.TextSecondary);

            string buttonLabel = opening.OnCooldown
                ? $"Cooldown ({opening.CooldownWeeksRemaining}w)"
                : "Apply for Trial";
            CareerUi.MakeButton(
                row,
                buttonLabel,
                () => ApplyForTrial(capturedClub),
                opening.OnCooldown ? CareerButtonStyle.Ghost : CareerButtonStyle.Secondary,
                enabled: !opening.OnCooldown && !_session.HasPendingTrialMatch,
                minHeight: 34f,
                minWidth: 138f);
        }
    }

    private void BuildContractedMobilitySection(HBoxContainer parent)
    {
        if (!_session.HumanPlayer.ClubId.IsValid || _session.HumanPlayer.IsRetired) return;

        VBoxContainer card = CareerUi.AddCard(parent, elevated: false, separation: 10);
        CareerUi.SectionHeader(card, "CAREER MOBILITY", "contract", 16);

        string statusText = _session.HumanPlayer.Contract.IsOnLoan
            ? "Currently on loan."
            : _session.IsLoanListed && _session.IsTransferListed
                ? "Status: Loan-Listed & Transfer-Listed."
                : _session.IsLoanListed
                    ? "Status: Loan-Listed — clubs 1–2 tiers below are evaluating you."
                    : _session.IsTransferListed
                        ? "Status: Transfer-Listed — clubs have been alerted to your availability."
                        : "Request a loan for first-team minutes or ask to be transfer-listed (cooldown: once per half-season).";
        CareerUi.BodyText(card, statusText, 12, UiPalette.TextSecondary);

        var row = CareerUi.Row(card, separation: 8);
        CareerUi.MakeButton(
            row,
            _session.IsLoanListed ? "Loan-Listed" : "Request Loan Move",
            RequestLoanMove,
            _session.IsLoanListed ? CareerButtonStyle.Ghost : CareerButtonStyle.Secondary,
            enabled: _session.CanRequestLoanMove && !_session.IsLoanListed,
            minHeight: 36f);

        CareerUi.MakeButton(
            row,
            _session.IsTransferListed ? "Transfer-Listed" : "Request Transfer",
            RequestTransferListing,
            _session.IsTransferListed ? CareerButtonStyle.Ghost : CareerButtonStyle.Secondary,
            enabled: _session.CanRequestTransferListing && !_session.IsTransferListed,
            minHeight: 36f);
    }

    private void ApplyForTrial(ClubId clubId)
    {
        try
        {
            TrialApplicationResult result = _session.ApplyForTrial(clubId);
            _notice = result.Summary;
            if (result.Accepted && result.Invite is not null)
            {
                _selectedMessageId = result.Invite.Id;
                _tab = Tab.Inbox;
            }
            Autosave();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            _notice = exception.Message;
        }

        Refresh();
    }

    private void PlayTrialMatchLive()
    {
        if (!_session.HasPendingTrialMatch)
        {
            _notice = "No trial match is currently scheduled.";
            Refresh();
            return;
        }

        try
        {
            WorldMatchSetup setup = _session.PrepareHumanTrialMatchSetup(TrialMatchHalfSeconds);
            GameSession.PendingCareerMatch = setup;
            GameSession.PendingHomeKitMode = FootballSim.Presentation.KitSelectionMode.Auto;
            GameSession.PendingAwayKitMode = FootballSim.Presentation.KitSelectionMode.Auto;
            GetTree().ChangeSceneToFile(GameSession.MatchScene);
        }
        catch (InvalidOperationException exception)
        {
            _notice = exception.Message;
            Refresh();
        }
    }

    private void SimTrialMatch()
    {
        if (!_session.HasPendingTrialMatch)
        {
            _notice = "No trial match is currently scheduled.";
            Refresh();
            return;
        }

        try
        {
            TrialVerdict verdict = _session.ResolveTrialMatchViaQuickSim(TrialMatchHalfSeconds);
            _lastMatchSummary = $"{verdict.Headline} — {verdict.Explanation}";
            GameSession.LastCareerMatchSummary = _lastMatchSummary;
            _lastEvent = _session.PeekPendingEvent();
            _notice = verdict.OfferEarned
                ? "Trial passed! Check your Inbox to review the contract offer."
                : "Trial unsuccessful. Check your Inbox for the coaching report.";
            _tab = Tab.Inbox;
            Autosave();
        }
        catch (InvalidOperationException exception)
        {
            _notice = exception.Message;
        }

        Refresh();
    }

    private void RequestLoanMove()
    {
        bool ok = _session.RequestLoanMove();
        _notice = ok
            ? "Loan request submitted. Lower-tier clubs will evaluate you for a loan move."
            : "Loan request is currently unavailable (cooldown or already on loan).";
        if (ok) Autosave();
        Refresh();
    }

    private void RequestTransferListing()
    {
        bool ok = _session.RequestTransferListing();
        _notice = ok
            ? "Transfer listing confirmed. Interested clubs have been notified."
            : "Transfer request is currently unavailable (cooldown or on loan).";
        if (ok) Autosave();
        Refresh();
    }
}
