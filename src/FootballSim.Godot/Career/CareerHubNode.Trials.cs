using System;
using System.Collections.Generic;
using Godot;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Core;

namespace FootballSim.GodotClient;

public partial class CareerHubNode
{
    private const float TrialMatchHalfSeconds = 180f; // 2x3 min live playable scrimmage (~20-min equivalent)

    private void BuildTrialMatchdayBanner()
    {
        if (!_session.HasPendingTrialMatch) return;

        string clubName = ClubName(_session.PendingTrialClubId);
        CareerUi.Heading(_content, $"TRIAL MATCHDAY — {clubName}", 15);
        CareerUi.Paragraph(
            _content,
            $"You have a trial scrimmage scheduled at {clubName}. Impress the coaches (rating 6.4+ for a squad " +
            "contract, 7.2+ for a strong offer). Trial scrimmages do not count toward competitive career stats.",
            12, CareerUi.Accent);

        HBoxContainer row = CareerUi.Row(_content, separation: 10);
        CareerUi.Button(row, "Play Trial Match (Live)", PlayTrialMatchLive, primary: true);
        CareerUi.Button(row, "Quick-Sim Trial", SimTrialMatch);
        CareerUi.Spacer(_content);
    }

    private void BuildFreeAgentBoardSection()
    {
        if (_session.HumanPlayer.ClubId.IsValid || _session.HumanPlayer.IsRetired) return;

        CareerUi.Heading(_content, "FREE AGENT & TRIALS BOARD", 15);
        CareerUi.Paragraph(
            _content,
            "Clubs currently showing openings around your position. Apply directly for a trial (4-week cooldown per club) " +
            "or advance week-by-week to train individually while clubs scout you.",
            12, CareerUi.MutedColor);

        IReadOnlyList<FreeAgentOpening> openings = _session.GetFreeAgentBoard();
        if (openings.Count == 0)
        {
            CareerUi.Paragraph(_content, "No club openings listed right now. Advance a week to refresh.", 12, CareerUi.MutedColor);
            return;
        }

        for (int index = 0; index < openings.Count; index++)
        {
            FreeAgentOpening opening = openings[index];
            ClubId capturedClub = opening.ClubId;

            HBoxContainer row = CareerUi.Row(_content, separation: 10);
            var info = new Label
            {
                Text = $"T{opening.Tier}  {opening.ClubName} ({opening.City})  ·  Rep {opening.Reputation}  ·  Need: {opening.NeedLevel}",
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center
            };
            info.AddThemeFontSizeOverride("font_size", 12);
            info.AddThemeColorOverride("font_color", CareerUi.TextColor);
            row.AddChild(info);

            string buttonLabel = opening.OnCooldown
                ? $"Cooldown ({opening.CooldownWeeksRemaining}w)"
                : "Apply for Trial";
            CareerUi.Button(
                row,
                buttonLabel,
                () => ApplyForTrial(capturedClub),
                enabled: !opening.OnCooldown && !_session.HasPendingTrialMatch);
        }
    }

    private void BuildContractedMobilitySection()
    {
        if (!_session.HumanPlayer.ClubId.IsValid || _session.HumanPlayer.IsRetired) return;

        CareerUi.Heading(_content, "CAREER MOBILITY", 15);
        string statusText = _session.HumanPlayer.Contract.IsOnLoan
            ? "Currently on loan."
            : _session.IsLoanListed && _session.IsTransferListed
                ? "Status: Loan-Listed & Transfer-Listed."
                : _session.IsLoanListed
                    ? "Status: Loan-Listed — clubs 1–2 tiers below are evaluating you."
                    : _session.IsTransferListed
                        ? "Status: Transfer-Listed — clubs have been alerted to your availability."
                        : "Request a loan for first-team minutes or ask to be transfer-listed (cooldown: once per half-season).";
        CareerUi.Paragraph(_content, statusText, 12, CareerUi.MutedColor);

        HBoxContainer row = CareerUi.Row(_content, separation: 10);
        CareerUi.Button(
            row,
            _session.IsLoanListed ? "Loan-Listed" : "Request Loan Move",
            RequestLoanMove,
            enabled: _session.CanRequestLoanMove && !_session.IsLoanListed);
        CareerUi.Button(
            row,
            _session.IsTransferListed ? "Transfer-Listed" : "Request Transfer Listing",
            RequestTransferListing,
            enabled: _session.CanRequestTransferListing && !_session.IsTransferListed);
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
            _lastEvent = null;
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
