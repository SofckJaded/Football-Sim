using System;
using System.Collections.Generic;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Godot;

namespace FootballSim.GodotClient;

public partial class CareerHubNode
{
    private static readonly SquadRolePromise[] NegotiableRoles =
    {
        SquadRolePromise.YouthProspect,
        SquadRolePromise.Rotation,
        SquadRolePromise.FirstTeam,
        SquadRolePromise.KeyPlayer
    };

    private Control? _negotiationOverlay;
    private VBoxContainer? _negotiationBox;
    private LiquidGlassPanel? _negotiationPanel;
    private int _negotiationMessageId;
    private long _proposedWage;
    private int _proposedSeasons = 2;
    private SquadRolePromise _proposedRole = SquadRolePromise.Rotation;
    private string _negotiationFeedback = string.Empty;

    /// <summary>
    /// Renders the summary and action buttons for a negotiable inbox offer inside the Inbox detail pane.
    /// </summary>
    private void BuildNegotiableOfferActions(VBoxContainer parent, CareerInboxMessage message)
    {
        ContractNegotiationState state = _session.BeginNegotiation(message.Id);
        string wageText = state.IsAmateur ? "Amateur (£0/wk)" : $"£{state.CurrentClubWage:N0}/wk";
        string lengthText = state.CurrentClubSeasons == 1 ? "1 season" : $"{state.CurrentClubSeasons} seasons";
        string roleText = ContractNegotiationState.RoleLabel(state.CurrentClubRole);

        CareerUi.KeyValueRow(parent, "Current Terms", $"{wageText}  ·  {lengthText}  ·  {roleText}", UiPalette.AccentPrimary, tabularValue: true, keyWidth: 120f);
        if (!string.IsNullOrEmpty(state.ClubPriorityTag))
        {
            CareerUi.KeyValueRow(
                parent,
                "Club Stance",
                $"{state.ClubPriorityTag}  ·  Patience {state.Patience}%  ·  Round {state.Round}/{ContractNegotiationState.MaxRounds}",
                UiPalette.TextSecondary,
                tabularValue: true,
                keyWidth: 120f);
        }

        var actions = CareerUi.Row(parent, separation: 10);
        int capturedId = message.Id;
        string negotiateLabel = state.Round > 1
            ? $"Resume Negotiations (Rd {state.Round})"
            : "Enter Negotiations";

        CareerUi.MakeButton(
            actions,
            negotiateLabel,
            () => OpenNegotiationModal(capturedId),
            CareerButtonStyle.Primary,
            iconName: "contract",
            enabled: state.IsActive,
            minHeight: 40f);

        CareerUi.MakeButton(
            actions,
            "Accept As-Is",
            () => AnswerOffer(capturedId, accept: true),
            CareerButtonStyle.Secondary,
            minHeight: 40f);

        CareerUi.MakeButton(
            actions,
            "Decline",
            () => AnswerOffer(capturedId, accept: false),
            CareerButtonStyle.Danger,
            minHeight: 40f);
    }

    /// <summary>Opens the broadcast contract negotiation modal for the given offer or renewal message.</summary>
    private void OpenNegotiationModal(int messageId)
    {
        ContractNegotiationState state = _session.BeginNegotiation(messageId);
        _negotiationMessageId = messageId;
        _proposedWage = state.CurrentClubWage;
        _proposedSeasons = state.CurrentClubSeasons;
        _proposedRole = state.CurrentClubRole;
        _negotiationFeedback = string.Empty;

        RebuildNegotiationModal();
    }

    private void CloseNegotiationModal()
    {
        if (_negotiationOverlay is not null)
        {
            UiFocusManager.PopModal(_negotiationOverlay);
            _negotiationOverlay.QueueFree();
            _negotiationOverlay = null;
        }
        _negotiationBox = null;
        _negotiationPanel = null;
        _negotiationMessageId = 0;
        _negotiationFeedback = string.Empty;
    }

    private void RebuildNegotiationModal()
    {
        CareerInboxMessage? message = _session.Inbox.Get(_negotiationMessageId);
        if (message is null)
        {
            CloseNegotiationModal();
            return;
        }

        ContractNegotiationState state = _session.BeginNegotiation(_negotiationMessageId);
        ClubId clubId = message switch
        {
            TransferOfferMessage t => t.ToClubId,
            ContractRenewalMessage r => r.ClubId,
            _ => ClubId.None
        };
        WorldClub? club = clubId.IsValid && _session.World.Clubs.TryGet(clubId, out WorldClub? found) ? found : null;
        string clubTitle = club is not null ? $"{club.Name} (Tier {club.Tier})" : ClubName(clubId);
        string kindLabel = message is ContractRenewalMessage ? "CONTRACT RENEWAL" : "CONTRACT NEGOTIATION";

        bool isNewModal =
            _negotiationOverlay is null ||
            !GodotObject.IsInstanceValid(_negotiationOverlay) ||
            _negotiationBox is null ||
            !GodotObject.IsInstanceValid(_negotiationBox) ||
            _negotiationPanel is null ||
            !GodotObject.IsInstanceValid(_negotiationPanel);

        if (isNewModal)
        {
            _negotiationOverlay = CreateModalOverlay(out _negotiationBox, out _negotiationPanel, minWidth: 700f);
        }
        else
        {
            // Rebuild content in place while keeping the modal pushed on UiFocusManager to prevent focus flicker.
            CareerUi.Clear(_negotiationBox!);
        }

        VBoxContainer box = _negotiationBox!;
        LiquidGlassPanel panel = _negotiationPanel!;
        if (club is not null)
        {
            panel.SetAccentTints(
                UiPalette.FromRgb(club.PrimaryColor),
                UiPalette.FromRgb(club.SecondaryColor),
                washStrength: 0.16f,
                topStripePx: 2f);
        }
        else
        {
            panel.SetAccentTints(UiPalette.AccentPrimary, UiPalette.AccentGold, washStrength: 0.14f, topStripePx: 2f);
        }

        // Header with Club Crest, Title, Status pill, and Club Stance.
        var headerRow = CareerUi.Row(box, separation: 14);
        headerRow.Alignment = BoxContainer.AlignmentMode.Center;
        headerRow.AddChild(CareerUi.MakeClubBadge(club, 48));

        var titleCol = CareerUi.Column(headerRow, separation: 4);
        var titleLbl = new Label { Text = $"{kindLabel} — {clubTitle.ToUpperInvariant()}" };
        UiTheme.ApplyDisplayFont(titleLbl, 24);
        titleLbl.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        titleCol.AddChild(titleLbl);

        string statusBadge = state.Status switch
        {
            NegotiationStatus.FinalOffer => "FINAL OFFER",
            NegotiationStatus.Accepted => "DEAL AGREED",
            NegotiationStatus.Collapsed => "TALKS COLLAPSED",
            _ => $"ROUND {state.Round} OF {ContractNegotiationState.MaxRounds}"
        };
        Color statusColor = state.Status switch
        {
            NegotiationStatus.FinalOffer => UiPalette.SemanticWarn,
            NegotiationStatus.Accepted => UiPalette.SemanticGood,
            NegotiationStatus.Collapsed => UiPalette.SemanticDanger,
            _ => UiPalette.AccentPrimary
        };

        var pills = CareerUi.Row(titleCol, separation: 8);
        pills.AddChild(CareerUi.MakePill(statusBadge, statusColor, UiPalette.SurfacePressed, UiPalette.WithAlpha(statusColor, 0.55f), tabular: true));
        if (!string.IsNullOrEmpty(state.ClubPriorityTag))
        {
            pills.AddChild(CareerUi.MakePill($"STANCE: {state.ClubPriorityTag.ToUpperInvariant()}", UiPalette.TextSecondary, UiPalette.SurfacePressed, UiPalette.BorderStrong));
        }

        // Segmented Club Patience Meter.
        int clampedPatience = Math.Clamp(state.Patience, 0, 100);
        string mood = clampedPatience switch
        {
            >= 70 => "Eager",
            >= 45 => "Open",
            >= 21 => "Cautious",
            > 0 => "Final Warning",
            _ => "Out of Patience"
        };
        var patienceBar = new StatBar
        {
            Title = $"Club Patience ({mood})",
            MinValue = 0f,
            MaxValue = 100f,
            Value = clampedPatience,
            ValueFormat = "0'%'",
            Segments = 10,
            BarHeight = 10f
        };
        box.AddChild(patienceBar);

        // Club's latest response quote.
        if (!string.IsNullOrEmpty(state.LastClubReply))
        {
            var quotePanel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            StyleBoxFlat quoteStyle = (StyleBoxFlat)UiTheme.ElevatedCard().Duplicate();
            quoteStyle.BorderWidthLeft = 3;
            quoteStyle.BorderColor = UiPalette.AccentPrimary;
            quotePanel.AddThemeStyleboxOverride("panel", quoteStyle);
            box.AddChild(quotePanel);
            CareerUi.BodyText(quotePanel, $"\"{state.LastClubReply}\"", 13, UiPalette.TextPrimary);
        }

        // Current terms on the table.
        string currentWage = state.IsAmateur ? "Amateur (£0/wk)" : $"£{state.CurrentClubWage:N0}/wk";
        string currentLength = state.CurrentClubSeasons == 1 ? "1 season" : $"{state.CurrentClubSeasons} seasons";
        CareerUi.KeyValueRow(
            box,
            "On the Table",
            $"{currentWage}   ·   {currentLength}   ·   {ContractNegotiationState.RoleLabel(state.CurrentClubRole)}",
            UiPalette.AccentGold,
            tabularValue: true,
            keyWidth: 120f);

        Control? initialFocus = null;

        if (state.IsActive)
        {
            // Quick-Pitch tactical presets.
            var presetRow = CareerUi.Row(box, separation: 8);
            presetRow.Alignment = BoxContainer.AlignmentMode.Center;
            var presetLbl = new Label
            {
                Text = "QUICK PITCH",
                CustomMinimumSize = new Vector2(110f, 0f),
                VerticalAlignment = VerticalAlignment.Center
            };
            UiTheme.ApplyDisplayFont(presetLbl, 13);
            presetLbl.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            presetRow.AddChild(presetLbl);

            long baseStep = Math.Max(25L, state.WageStep);
            if (!state.IsAmateur)
            {
                CareerUi.MakeButton(presetRow, "Push Wage", () =>
                {
                    _proposedWage = state.CurrentClubWage + baseStep * 2;
                    _proposedSeasons = state.CurrentClubSeasons;
                    _proposedRole = state.CurrentClubRole;
                    RebuildNegotiationModal();
                }, CareerButtonStyle.Ghost, minHeight: 30f);
            }

            if (state.CurrentClubRole < SquadRolePromise.KeyPlayer)
            {
                SquadRolePromise nextRole = state.CurrentClubRole + 1;
                CareerUi.MakeButton(presetRow, "Trade for Role", () =>
                {
                    _proposedWage = state.IsAmateur ? 0L : Math.Max(baseStep, state.CurrentClubWage - baseStep);
                    _proposedSeasons = Math.Min(ContractNegotiationEngine.AbsoluteMaxSeasons, Math.Max(state.CurrentClubSeasons, state.PreferredMaxSeasons));
                    _proposedRole = nextRole;
                    RebuildNegotiationModal();
                }, CareerButtonStyle.Ghost, minHeight: 30f);
            }

            CareerUi.MakeButton(presetRow, "Short Deal (1 yr)", () =>
            {
                _proposedWage = state.CurrentClubWage;
                _proposedSeasons = 1;
                _proposedRole = state.CurrentClubRole;
                RebuildNegotiationModal();
            }, CareerButtonStyle.Ghost, minHeight: 30f);

            if (!state.IsAmateur)
            {
                CareerUi.MakeButton(presetRow, "Long-Term + Raise", () =>
                {
                    _proposedWage = state.CurrentClubWage + baseStep;
                    _proposedSeasons = Math.Min(ContractNegotiationEngine.AbsoluteMaxSeasons, Math.Max(state.CurrentClubSeasons + 1, 3));
                    _proposedRole = state.CurrentClubRole;
                    RebuildNegotiationModal();
                }, CareerButtonStyle.Ghost, minHeight: 30f);
            }

            // 1. Wage CycleSelector (D-pad Left/Right friendly) or Amateur banner.
            if (state.IsAmateur)
            {
                CareerUi.KeyValueRow(
                    box,
                    "Weekly Wage",
                    "Amateur (£0/wk — Expenses Only) · Focus on Length & Squad Role",
                    UiPalette.TextSecondary,
                    keyWidth: 120f);
            }
            else
            {
                long step = Math.Max(25L, state.WageStep);
                var wageValues = BuildWageStepperOptions(state.CurrentClubWage, _proposedWage, step);
                var wageOptions = new List<CycleOption>(wageValues.Count);
                int wageIdx = 0;
                for (int i = 0; i < wageValues.Count; i++)
                {
                    long w = wageValues[i];
                    if (w == _proposedWage) wageIdx = i;
                    string delta = w == state.CurrentClubWage
                        ? "Matches offer"
                        : w > state.CurrentClubWage
                            ? $"+£{w - state.CurrentClubWage:N0} above offer"
                            : $"-£{state.CurrentClubWage - w:N0} discount";
                    wageOptions.Add(new CycleOption($"£{w:N0}/wk", delta));
                }

                var wageSelector = new CycleSelector { Caption = "Weekly Wage", WrapAround = false };
                wageSelector.SetItems(wageOptions, wageIdx);
                wageSelector.SelectedIndexChanged += idx =>
                {
                    _proposedWage = wageValues[Math.Clamp(idx, 0, wageValues.Count - 1)];
                    RebuildNegotiationModal();
                };
                box.AddChild(wageSelector);
                initialFocus ??= wageSelector;
            }

            // 2. Contract Length CycleSelector (1..5 seasons).
            var lengthOptions = new List<CycleOption>();
            int lengthIdx = 0;
            for (int yr = ContractNegotiationEngine.AbsoluteMinSeasons; yr <= ContractNegotiationEngine.AbsoluteMaxSeasons; yr++)
            {
                string lbl = yr == 1 ? "1 Season" : $"{yr} Seasons";
                string sub = yr == state.CurrentClubSeasons ? "Matches offer" : string.Empty;
                if (yr == _proposedSeasons) lengthIdx = lengthOptions.Count;
                lengthOptions.Add(new CycleOption(lbl, sub));
            }
            var lengthSelector = new CycleSelector { Caption = "Contract Length", WrapAround = false };
            lengthSelector.SetItems(lengthOptions, lengthIdx);
            lengthSelector.SelectedIndexChanged += idx =>
            {
                _proposedSeasons = ContractNegotiationEngine.AbsoluteMinSeasons + idx;
                RebuildNegotiationModal();
            };
            box.AddChild(lengthSelector);
            initialFocus ??= lengthSelector;

            // 3. Squad Role CycleSelector.
            var roleOptions = new List<CycleOption>(NegotiableRoles.Length);
            int roleIdx = 0;
            for (int i = 0; i < NegotiableRoles.Length; i++)
            {
                SquadRolePromise role = NegotiableRoles[i];
                if (role == _proposedRole) roleIdx = i;
                string sub = role == state.CurrentClubRole ? "Matches offer" : string.Empty;
                roleOptions.Add(new CycleOption(ContractNegotiationState.RoleLabel(role), sub));
            }
            var roleSelector = new CycleSelector { Caption = "Squad Role", WrapAround = false };
            roleSelector.SetItems(roleOptions, roleIdx);
            roleSelector.SelectedIndexChanged += idx =>
            {
                _proposedRole = NegotiableRoles[Math.Clamp(idx, 0, NegotiableRoles.Length - 1)];
                RebuildNegotiationModal();
            };
            box.AddChild(roleSelector);

            // 4. Live Agent Intuition Read (zero RNG).
            ProposalPreview preview = _session.PreviewCounterOffer(
                _negotiationMessageId, _proposedWage, _proposedSeasons, _proposedRole);
            Color previewColor = preview.Tone switch
            {
                ProposalTone.LikelyAccepted => UiPalette.SemanticGood,
                ProposalTone.FairCounter => UiPalette.AccentPrimary,
                ProposalTone.AmbitiousPush => UiPalette.AccentGold,
                _ => UiPalette.SemanticDanger
            };

            var readRow = CareerUi.Row(box, separation: 8);
            readRow.Alignment = BoxContainer.AlignmentMode.Center;
            readRow.AddChild(CareerUi.MakePill(
                $"AGENT READ: {preview.Label.ToUpperInvariant()}",
                previewColor,
                UiPalette.SurfacePressed,
                UiPalette.WithAlpha(previewColor, 0.55f)));
            CareerUi.BodyText(readRow, preview.Hint, 12, previewColor);
        }

        if (!string.IsNullOrEmpty(_negotiationFeedback))
        {
            CareerUi.BodyText(box, _negotiationFeedback, 13, UiPalette.AccentPrimary, bold: true);
        }

        // Bottom actions.
        var footerRow = CareerUi.Row(box, separation: 10);
        footerRow.Alignment = BoxContainer.AlignmentMode.End;

        if (state.IsActive)
        {
            bool proposalMatchesTable =
                (state.IsAmateur || _proposedWage == state.CurrentClubWage) &&
                _proposedSeasons == state.CurrentClubSeasons &&
                _proposedRole == state.CurrentClubRole;

            CareerUi.MakeButton(footerRow, "Pause & Close", () =>
            {
                CloseNegotiationModal();
                Refresh();
            }, CareerButtonStyle.Ghost, minHeight: 38f);

            CareerUi.MakeButton(footerRow, "Walk Away", WalkAwayNegotiation, CareerButtonStyle.Danger, minHeight: 38f);

            Button acceptBtn = CareerUi.MakeButton(
                footerRow,
                "Accept Current Terms",
                AcceptNegotiationTerms,
                proposalMatchesTable ? CareerButtonStyle.Primary : CareerButtonStyle.Secondary,
                minHeight: 38f);

            Button counterBtn = CareerUi.MakeButton(
                footerRow,
                "Submit Counter-Offer",
                SubmitNegotiationCounter,
                !proposalMatchesTable ? CareerButtonStyle.Primary : CareerButtonStyle.Secondary,
                enabled: !proposalMatchesTable,
                minHeight: 38f);

            initialFocus ??= proposalMatchesTable ? acceptBtn : counterBtn;
        }
        else
        {
            Button closeBtn = CareerUi.MakeButton(footerRow, "Close", () =>
            {
                CloseNegotiationModal();
                Refresh();
            }, CareerButtonStyle.Primary, minHeight: 38f);
            initialFocus = closeBtn;
        }

        var hintBar = new FooterHintBar();
        hintBar.SetCompactModalStyle(horizontalPadding: 4, centerHints: false);
        hintBar.SetHints(
            new FooterHintItem(InputPromptGlyph.Navigate, "Adjust Terms"),
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Close"));
        box.AddChild(hintBar);

        if (isNewModal)
        {
            UiFocusManager.PushModal(_negotiationOverlay!, initialFocus);
        }
        else
        {
            Control? focusTarget = initialFocus ?? UiFocusManager.FindFirstFocusable(_negotiationOverlay!);
            if (focusTarget is not null)
            {
                Callable.From(() =>
                {
                    if (GodotObject.IsInstanceValid(focusTarget) &&
                        focusTarget.IsInsideTree() &&
                        focusTarget.IsVisibleInTree())
                    {
                        focusTarget.GrabFocus();
                    }
                }).CallDeferred();
            }
        }
    }

    private static List<long> BuildWageStepperOptions(long tableWage, long proposedWage, long step)
    {
        long minWage = Math.Max(step, tableWage - step * 4);
        long maxWage = Math.Max(tableWage + step * 10, proposedWage + step * 2);

        var values = new List<long>();
        for (long w = minWage; w <= maxWage; w += step)
        {
            values.Add(w);
        }

        if (!values.Contains(tableWage))
        {
            values.Add(tableWage);
        }
        if (!values.Contains(proposedWage) && proposedWage >= 0)
        {
            values.Add(proposedWage);
        }

        values.Sort();
        return values;
    }

    private void AcceptNegotiationTerms()
    {
        int messageId = _negotiationMessageId;
        bool signed = _session.AcceptCurrentOfferTerms(messageId);
        CloseNegotiationModal();
        _notice = signed
            ? "Contract signed! Welcome to your new terms."
            : "That offer could not be signed.";
        if (signed) _lastEvent = _session.PeekPendingEvent();
        Autosave();
        Refresh();
    }

    private void SubmitNegotiationCounter()
    {
        try
        {
            NegotiationStepResult result = _session.SubmitCounterOffer(
                _negotiationMessageId, _proposedWage, _proposedSeasons, _proposedRole);

            if (result.DealSigned)
            {
                CloseNegotiationModal();
                _notice = "Club accepted your counter-offer — contract signed!";
                _lastEvent = _session.PeekPendingEvent();
                Autosave();
                Refresh();
                return;
            }

            if (result.Status == NegotiationStatus.Collapsed)
            {
                _negotiationFeedback = "Talks collapsed — the club withdrew their offer for this window.";
                _lastEvent = _session.PeekPendingEvent();
                Autosave();
                RebuildNegotiationModal();
                return;
            }

            _proposedWage = result.State.CurrentClubWage;
            _proposedSeasons = result.State.CurrentClubSeasons;
            _proposedRole = result.State.CurrentClubRole;
            _negotiationFeedback = result.PatienceDelta >= 0
                ? $"Club appreciated the compromise (+{result.PatienceDelta} patience)."
                : $"Club countered ({result.PatienceDelta} patience).";
            Autosave();
            RebuildNegotiationModal();
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
        {
            _negotiationFeedback = exception.Message;
            RebuildNegotiationModal();
        }
    }

    private void WalkAwayNegotiation()
    {
        int messageId = _negotiationMessageId;
        _session.WalkAwayFromNegotiation(messageId);
        CloseNegotiationModal();
        _notice = "You walked away from negotiations.";
        _lastEvent = _session.PeekPendingEvent();
        Autosave();
        Refresh();
    }

    /// <summary>Adds a concise contract &amp; lifetime earnings summary inside the Player tab.</summary>
    private void BuildContractSummarySection(VBoxContainer parent)
    {
        var human = _session.HumanPlayer;
        string role = ContractNegotiationState.RoleLabel(human.Contract.RolePromise);
        string contractText = human.ClubId.IsValid
            ? (human.Contract.WeeklyWage > 0L
                ? $"£{human.Contract.WeeklyWage:N0}/wk  ·  {role}  ·  ends S{human.Contract.EndSeason}"
                : $"Amateur (£0/wk)  ·  {role}  ·  ends S{human.Contract.EndSeason}")
            : "Unattached (Free Agent)";

        CareerUi.KeyValueRow(parent, "Contract", contractText, UiPalette.TextPrimary, tabularValue: true, keyWidth: 124f);
        CareerUi.KeyValueRow(parent, "Lifetime Earnings", $"£{_session.LifetimeEarnings:N0}", UiPalette.AccentGold, tabularValue: true, keyWidth: 124f);
    }
}
