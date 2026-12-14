using System;
using Godot;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.GodotClient;

public partial class CareerHubNode
{
    private Control? _negotiationOverlay;
    private int _negotiationMessageId;
    private long _proposedWage;
    private int _proposedSeasons = 2;
    private SquadRolePromise _proposedRole = SquadRolePromise.Rotation;
    private string _negotiationFeedback = string.Empty;

    /// <summary>
    /// Renders the Stage C4 summary and action buttons for a negotiable inbox offer
    /// (<see cref="TransferOfferMessage"/> or <see cref="ContractRenewalMessage"/>).
    /// </summary>
    private void BuildNegotiableOfferActions(CareerInboxMessage message)
    {
        ContractNegotiationState state = _session.BeginNegotiation(message.Id);
        string wageText = state.IsAmateur ? "Amateur (£0/wk)" : $"{state.CurrentClubWage:N0}/wk";
        string lengthText = state.CurrentClubSeasons == 1 ? "1 season" : $"{state.CurrentClubSeasons} seasons";
        string roleText = ContractNegotiationState.RoleLabel(state.CurrentClubRole);

        CareerUi.InfoRow(_content, "Current Terms", $"{wageText}  ·  {lengthText}  ·  {roleText}");
        if (!string.IsNullOrEmpty(state.ClubPriorityTag))
        {
            CareerUi.InfoRow(
                _content,
                "Club Stance",
                $"{state.ClubPriorityTag}  ·  Patience {state.Patience}%  ·  Round {state.Round}/{ContractNegotiationState.MaxRounds}");
        }

        HBoxContainer actions = CareerUi.Row(_content, separation: 10);
        int capturedId = message.Id;
        string negotiateLabel = state.Round > 1
            ? $"Resume Negotiations (Round {state.Round})"
            : "Enter Negotiations";

        CareerUi.Button(
            actions,
            negotiateLabel,
            () => OpenNegotiationModal(capturedId),
            primary: true,
            enabled: state.IsActive);

        CareerUi.Button(
            actions,
            "Accept As-Is",
            () => AnswerOffer(capturedId, accept: true));

        CareerUi.Button(
            actions,
            "Decline",
            () => AnswerOffer(capturedId, accept: false));
    }

    /// <summary>Opens the interactive contract negotiation modal for the given offer or renewal message.</summary>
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
            _negotiationOverlay.QueueFree();
            _negotiationOverlay = null;
        }
        _negotiationMessageId = 0;
        _negotiationFeedback = string.Empty;
    }

    private void RebuildNegotiationModal()
    {
        if (_negotiationOverlay is not null)
        {
            _negotiationOverlay.QueueFree();
            _negotiationOverlay = null;
        }

        CareerInboxMessage? message = _session.Inbox.Get(_negotiationMessageId);
        if (message is null) return;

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

        _negotiationOverlay = CreateOverlay(out VBoxContainer box);

        // Header + priority tag + round status.
        CareerUi.Heading(box, $"{kindLabel} — {clubTitle}", 17);
        string statusBadge = state.Status switch
        {
            NegotiationStatus.FinalOffer => "FINAL OFFER",
            NegotiationStatus.Accepted => "DEAL AGREED",
            NegotiationStatus.Collapsed => "TALKS COLLAPSED",
            _ => $"Round {state.Round} of {ContractNegotiationState.MaxRounds}"
        };
        Color statusColor = state.Status switch
        {
            NegotiationStatus.FinalOffer => CareerUi.WarnColor,
            NegotiationStatus.Accepted => CareerUi.GoodColor,
            NegotiationStatus.Collapsed => CareerUi.WarnColor,
            _ => CareerUi.Accent
        };
        CareerUi.Paragraph(
            box,
            $"{statusBadge}   ·   Club Stance: {state.ClubPriorityTag}",
            13,
            statusColor);

        // Patience meter with mood label.
        BuildPatienceBar(box, state.Patience);

        // Club's latest response quote.
        if (!string.IsNullOrEmpty(state.LastClubReply))
        {
            var quotePanel = new PanelContainer();
            var quoteStyle = new StyleBoxFlat
            {
                BgColor = new Color(0.08f, 0.14f, 0.10f, 0.95f),
                BorderColor = new Color(0.22f, 0.45f, 0.30f),
                BorderWidthLeft = 3,
                BorderWidthTop = 1,
                BorderWidthRight = 1,
                BorderWidthBottom = 1,
                ContentMarginLeft = 12,
                ContentMarginRight = 12,
                ContentMarginTop = 8,
                ContentMarginBottom = 8
            };
            quoteStyle.SetCornerRadiusAll(8);
            quotePanel.AddThemeStyleboxOverride("panel", quoteStyle);
            box.AddChild(quotePanel);
            CareerUi.Paragraph(quotePanel, state.LastClubReply, 13, CareerUi.TextColor);
        }

        // Current terms on the table.
        string currentWage = state.IsAmateur ? "Amateur (£0/wk)" : $"{state.CurrentClubWage:N0}/wk";
        string currentLength = state.CurrentClubSeasons == 1 ? "1 season" : $"{state.CurrentClubSeasons} seasons";
        CareerUi.InfoRow(
            box,
            "On the Table",
            $"{currentWage}   ·   {currentLength}   ·   {ContractNegotiationState.RoleLabel(state.CurrentClubRole)}",
            labelWidth: 130f);

        box.AddChild(new HSeparator());

        if (state.IsActive)
        {
            // Interactive proposal controls.
            CareerUi.Heading(box, "YOUR PROPOSAL", 14);

            // Quick-pitch strategy presets so negotiations feel fun and tactical in one click.
            HBoxContainer presetRow = CareerUi.Row(box, separation: 6);
            var presetLabel = new Label
            {
                Text = "Quick Pitch",
                CustomMinimumSize = new Vector2(130f, 0f),
                VerticalAlignment = VerticalAlignment.Center
            };
            presetLabel.AddThemeFontSizeOverride("font_size", 13);
            presetLabel.AddThemeColorOverride("font_color", CareerUi.MutedColor);
            presetRow.AddChild(presetLabel);

            long baseStep = Math.Max(25L, state.WageStep);
            if (!state.IsAmateur)
            {
                CareerUi.Button(presetRow, "Push Wage", () =>
                {
                    _proposedWage = state.CurrentClubWage + baseStep * 2;
                    _proposedSeasons = state.CurrentClubSeasons;
                    _proposedRole = state.CurrentClubRole;
                    RebuildNegotiationModal();
                });
            }

            if (state.CurrentClubRole < SquadRolePromise.KeyPlayer)
            {
                SquadRolePromise nextRole = state.CurrentClubRole + 1;
                CareerUi.Button(presetRow, "Trade for Role", () =>
                {
                    _proposedWage = state.IsAmateur ? 0L : Math.Max(baseStep, state.CurrentClubWage - baseStep);
                    _proposedSeasons = Math.Min(ContractNegotiationEngine.AbsoluteMaxSeasons, Math.Max(state.CurrentClubSeasons, state.PreferredMaxSeasons));
                    _proposedRole = nextRole;
                    RebuildNegotiationModal();
                });
            }

            CareerUi.Button(presetRow, "Short Deal (1 yr)", () =>
            {
                _proposedWage = state.CurrentClubWage;
                _proposedSeasons = 1;
                _proposedRole = state.CurrentClubRole;
                RebuildNegotiationModal();
            });

            if (!state.IsAmateur)
            {
                CareerUi.Button(presetRow, "Long-Term + Raise", () =>
                {
                    _proposedWage = state.CurrentClubWage + baseStep;
                    _proposedSeasons = Math.Min(ContractNegotiationEngine.AbsoluteMaxSeasons, Math.Max(state.CurrentClubSeasons + 1, 3));
                    _proposedRole = state.CurrentClubRole;
                    RebuildNegotiationModal();
                });
            }

            // 1. Weekly Wage control (or clean Amateur banner).
            if (state.IsAmateur)
            {
                CareerUi.InfoRow(
                    box,
                    "Weekly Wage",
                    "Amateur (£0/wk — Expenses Only) · Focus on Length & Squad Role",
                    labelWidth: 130f);
            }
            else
            {
                long step = Math.Max(25L, state.WageStep);
                long pctStep = Math.Max(step, RoundToWageStep((long)Math.Round(Math.Max(state.CurrentClubWage, step) * 0.10), step));
                string diffTag = _proposedWage == state.CurrentClubWage
                    ? " (matches offer)"
                    : _proposedWage > state.CurrentClubWage
                        ? $" (+{_proposedWage - state.CurrentClubWage:N0})"
                        : $" (-{state.CurrentClubWage - _proposedWage:N0} discount)";

                CareerUi.InfoRow(box, "Weekly Wage", $"{_proposedWage:N0}/wk{diffTag}", labelWidth: 130f);

                HBoxContainer wageRow = CareerUi.Row(box, separation: 6);
                CareerUi.Button(wageRow, $"-{pctStep:N0}", () => AdjustProposedWage(-pctStep, step));
                CareerUi.Button(wageRow, $"-{step:N0}", () => AdjustProposedWage(-step, step));
                CareerUi.Button(wageRow, "Match Club", () =>
                {
                    _proposedWage = state.CurrentClubWage;
                    RebuildNegotiationModal();
                });
                CareerUi.Button(wageRow, $"+{step:N0}", () => AdjustProposedWage(step, step));
                CareerUi.Button(wageRow, $"+{pctStep:N0}", () => AdjustProposedWage(pctStep, step));
            }

            // 2. Contract Length pills (1..5 seasons).
            HBoxContainer lengthRow = CareerUi.Row(box, separation: 6);
            var lengthLabel = new Label
            {
                Text = "Contract Length",
                CustomMinimumSize = new Vector2(130f, 0f),
                VerticalAlignment = VerticalAlignment.Center
            };
            lengthLabel.AddThemeFontSizeOverride("font_size", 13);
            lengthLabel.AddThemeColorOverride("font_color", CareerUi.MutedColor);
            lengthRow.AddChild(lengthLabel);

            for (int yr = ContractNegotiationEngine.AbsoluteMinSeasons; yr <= ContractNegotiationEngine.AbsoluteMaxSeasons; yr++)
            {
                int capturedYr = yr;
                CareerUi.Button(
                    lengthRow,
                    yr == 1 ? "1 yr" : $"{yr} yrs",
                    () =>
                    {
                        _proposedSeasons = capturedYr;
                        RebuildNegotiationModal();
                    },
                    primary: _proposedSeasons == capturedYr);
            }

            // 3. Squad Role Promise pills.
            HBoxContainer roleRow = CareerUi.Row(box, separation: 6);
            var roleLabel = new Label
            {
                Text = "Squad Role",
                CustomMinimumSize = new Vector2(130f, 0f),
                VerticalAlignment = VerticalAlignment.Center
            };
            roleLabel.AddThemeFontSizeOverride("font_size", 13);
            roleLabel.AddThemeColorOverride("font_color", CareerUi.MutedColor);
            roleRow.AddChild(roleLabel);

            SquadRolePromise[] roles =
            {
                SquadRolePromise.YouthProspect,
                SquadRolePromise.Rotation,
                SquadRolePromise.FirstTeam,
                SquadRolePromise.KeyPlayer
            };
            for (int i = 0; i < roles.Length; i++)
            {
                SquadRolePromise capturedRole = roles[i];
                CareerUi.Button(
                    roleRow,
                    ContractNegotiationState.RoleLabel(capturedRole),
                    () =>
                    {
                        _proposedRole = capturedRole;
                        RebuildNegotiationModal();
                    },
                    primary: _proposedRole == capturedRole);
            }

            // 4. Live Agent Intuition preview bar (zero RNG).
            ProposalPreview preview = _session.PreviewCounterOffer(
                _negotiationMessageId, _proposedWage, _proposedSeasons, _proposedRole);
            Color previewColor = preview.Tone switch
            {
                ProposalTone.LikelyAccepted => CareerUi.GoodColor,
                ProposalTone.FairCounter => CareerUi.Accent,
                ProposalTone.AmbitiousPush => new Color(0.95f, 0.80f, 0.42f),
                _ => CareerUi.WarnColor
            };
            CareerUi.Paragraph(box, $"Agent Read: [{preview.Label}]  {preview.Hint}", 12, previewColor);
        }

        if (!string.IsNullOrEmpty(_negotiationFeedback))
        {
            CareerUi.Paragraph(box, _negotiationFeedback, 12, CareerUi.Accent);
        }

        box.AddChild(new HSeparator());

        // Bottom actions.
        HBoxContainer footer = CareerUi.Row(box, separation: 10);
        if (state.IsActive)
        {
            bool proposalMatchesTable =
                (state.IsAmateur || _proposedWage == state.CurrentClubWage) &&
                _proposedSeasons == state.CurrentClubSeasons &&
                _proposedRole == state.CurrentClubRole;

            CareerUi.Button(
                footer,
                "Accept Current Terms",
                AcceptNegotiationTerms,
                primary: proposalMatchesTable);

            CareerUi.Button(
                footer,
                "Submit Counter-Offer",
                SubmitNegotiationCounter,
                primary: !proposalMatchesTable,
                enabled: !proposalMatchesTable);

            CareerUi.Button(footer, "Walk Away", WalkAwayNegotiation);
            CareerUi.Button(footer, "Pause & Close", () =>
            {
                CloseNegotiationModal();
                Refresh();
            });
        }
        else
        {
            CareerUi.Button(footer, "Close", () =>
            {
                CloseNegotiationModal();
                Refresh();
            }, primary: true);
        }
    }

    private void AdjustProposedWage(long delta, long step)
    {
        long next = Math.Max(0L, _proposedWage + delta);
        _proposedWage = RoundToWageStep(next, step);
        RebuildNegotiationModal();
    }

    private static long RoundToWageStep(long value, long step)
    {
        if (value <= 0L) return 0L;
        if (step <= 1L) return value;
        return (long)Math.Round((double)value / step) * step;
    }

    private void AcceptNegotiationTerms()
    {
        int messageId = _negotiationMessageId;
        bool signed = _session.AcceptCurrentOfferTerms(messageId);
        CloseNegotiationModal();
        _notice = signed
            ? "Contract signed! Welcome to your new terms."
            : "That offer could not be signed.";
        if (signed) _lastEvent = null;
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
                _lastEvent = null;
                Autosave();
                Refresh();
                return;
            }

            if (result.Status == NegotiationStatus.Collapsed)
            {
                _negotiationFeedback = "Talks collapsed — the club withdrew their offer for this window.";
                _lastEvent = null;
                Autosave();
                RebuildNegotiationModal();
                return;
            }

            // Sync sliders/pills to the club's updated counter so the player can iterate smoothly.
            _proposedWage = result.State.CurrentClubWage;
            _proposedSeasons = result.State.CurrentClubSeasons;
            _proposedRole = result.State.CurrentClubRole;
            _negotiationFeedback = result.PatienceDelta >= 0
                ? $"Club appreciated the compromise (+{result.PatienceDelta} patience)."
                : $"Club countered ({result.PatienceDelta} patience).";
            Autosave();
            RebuildNegotiationModal();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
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
        _lastEvent = null;
        Autosave();
        Refresh();
    }

    private static void BuildPatienceBar(VBoxContainer parent, int patience)
    {
        int clamped = Math.Clamp(patience, 0, 100);
        string mood = clamped switch
        {
            >= 70 => "Eager",
            >= 45 => "Open",
            >= 21 => "Cautious",
            > 0 => "Final Warning",
            _ => "Out of Patience"
        };
        Color barColor = clamped switch
        {
            >= 60 => CareerUi.GoodColor,
            >= 30 => new Color(0.95f, 0.78f, 0.35f),
            _ => CareerUi.WarnColor
        };

        HBoxContainer row = CareerUi.Row(parent, separation: 10);
        var label = new Label
        {
            Text = $"Club Patience: {clamped}% ({mood})",
            CustomMinimumSize = new Vector2(220f, 0f),
            VerticalAlignment = VerticalAlignment.Center
        };
        label.AddThemeFontSizeOverride("font_size", 12);
        label.AddThemeColorOverride("font_color", barColor);
        row.AddChild(label);

        var bar = new ProgressBar
        {
            MinValue = 0,
            MaxValue = 100,
            Value = clamped,
            ShowPercentage = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(180f, 14f)
        };
        var fillStyle = new StyleBoxFlat { BgColor = barColor };
        fillStyle.SetCornerRadiusAll(5);
        bar.AddThemeStyleboxOverride("fill", fillStyle);
        row.AddChild(bar);
    }

    /// <summary>
    /// Adds a concise contract &amp; lifetime earnings summary row in the Player tab.
    /// </summary>
    private void BuildContractSummarySection()
    {
        var human = _session.HumanPlayer;
        string role = ContractNegotiationState.RoleLabel(human.Contract.RolePromise);
        string contractText = human.ClubId.IsValid
            ? (human.Contract.WeeklyWage > 0L
                ? $"{human.Contract.WeeklyWage:N0}/wk  ·  {role}  ·  ends S{human.Contract.EndSeason}"
                : $"Amateur (£0/wk)  ·  {role}  ·  ends S{human.Contract.EndSeason}")
            : "Unattached (Free Agent)";

        CareerUi.InfoRow(_content, "Contract", contractText);
        CareerUi.InfoRow(_content, "Lifetime Earnings", $"£{_session.LifetimeEarnings:N0}");
    }
}
