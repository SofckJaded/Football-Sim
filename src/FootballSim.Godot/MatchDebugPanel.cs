using System;
using Godot;
using FootballSim.AI;
using FootballSim.Core;

namespace FootballSim.GodotClient;

/// <summary>
/// Compact top-right AI Decision Inspector card (debug mode only).
///
/// Positioned directly below <see cref="FpsCounter"/> in the right corner so it never collides with
/// the FPS counter or the top-centre status pill. Shows the inspected player's tactical context, job
/// duty, gaze/memory state, top 4 utility candidates with value decomposition, and grouped refusals.
/// </summary>
public partial class MatchDebugPanel : Control
{
    private static readonly Color PanelBackground = new(0.022f, 0.036f, 0.054f, 0.92f);
    private static readonly Color PanelBorder = new(1f, 1f, 1f, 0.10f);
    private static readonly Color DividerColour = new(1f, 1f, 1f, 0.08f);
    private static readonly Color TitleColour = new(0.96f, 0.98f, 1f);
    private static readonly Color HomeBadgeColour = new(0.42f, 0.76f, 1.00f);
    private static readonly Color AwayBadgeColour = new(1.00f, 0.50f, 0.46f);
    private static readonly Color LockedColour = new(1.00f, 0.84f, 0.24f);
    private static readonly Color MutedColour = new(0.56f, 0.65f, 0.75f);
    private static readonly Color ChosenColour = new(0.24f, 0.98f, 0.48f);
    private static readonly Color RunnerUpColour = new(0.98f, 0.84f, 0.26f);
    private static readonly Color RejectedColour = new(0.99f, 0.38f, 0.38f);
    private static readonly Color DetailColour = new(0.72f, 0.80f, 0.88f);

    private const float RightMargin = 14f;
    private const float TopMargin = 40f; // Clears FpsCounter (14..36 px) cleanly
    private const float PanelWidth = 388f;
    private const float RowHeight = 14.5f;

    private Font _font = null!;
    private StyleBoxFlat _panelStyle = null!;
    private DecisionSnapshot? _snapshot;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _font = GetThemeDefaultFont();

        _panelStyle = new StyleBoxFlat
        {
            BgColor = PanelBackground,
            BorderColor = PanelBorder,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1
        };
        _panelStyle.SetCornerRadiusAll(6);
        Visible = false;
    }

    internal void SetSnapshot(DecisionSnapshot? snapshot)
    {
        _snapshot = snapshot;
        Visible = snapshot is not null;
        if (snapshot is not null) QueueRedraw();
    }

    public override void _Draw()
    {
        if (_font is null || _snapshot is null) return;

        Vector2 viewport = Size;
        if (viewport.X < PanelWidth + RightMargin * 2f || viewport.Y < 200f) return;

        DecisionSnapshot s = _snapshot;
        int candidateRows = Mathf.Min(4, s.PanelRows.Count);
        int refusalRows = Mathf.Min(2, s.RefusalRows.Count);
        int totalRows = candidateRows + refusalRows;

        float headerHeight = 58f;
        float footerHeight = 18f;
        float height = headerHeight + MathF.Max(1, totalRows) * RowHeight + footerHeight;
        var panel = new Rect2(viewport.X - RightMargin - PanelWidth, TopMargin, PanelWidth, height);
        DrawStyleBox(_panelStyle, panel);

        float left = panel.Position.X;
        float right = panel.End.X;
        float top = panel.Position.Y;

        Color teamColour = s.Team == TeamId.Home ? HomeBadgeColour : AwayBadgeColour;
        DrawRect(new Rect2(left + 1f, top + 6f, 2.5f, height - 12f), teamColour);

        // --- Row 1: Identity + Mode --------------------------------------------------------------
        string teamTag = s.Team == TeamId.Home ? "H" : "A";
        string archTag = string.IsNullOrEmpty(s.ArchetypeLabel) ? string.Empty : $" · {s.ArchetypeLabel}";
        string header = $"#{s.ShirtNumber} {s.PositionCode} ({teamTag}{archTag}) → {s.Title}";
        DrawText(header, new Vector2(left + 10f, top + 5f), 10, TitleColour);

        string modeBadge = s.IsLockedSelection
            ? "LOCKED"
            : s.IsFrozenWindow
                ? $"FROZEN {s.SecondsLeft:F1}s"
                : "LIVE";
        Color modeColour = s.IsLockedSelection ? LockedColour : MutedColour;
        DrawTextRight(modeBadge, right - 9f, top + 6f, 8, modeColour);

        // --- Row 2: Tactical Context & Assigned Job ----------------------------------------------
        string dutyPrefix = s.IsTemporaryDuty
            ? $"TEMP {s.JobLabel}({s.ResponsibilitySourceLabel})"
            : s.JobLabel;
        string reasonSuffix = string.IsNullOrEmpty(s.JobReason) ? string.Empty : $" · {s.JobReason}";
        string contextLine = $"{s.PhaseLabel} · {s.TransitionLabel} · {dutyPrefix}{reasonSuffix}";
        DrawText(contextLine, new Vector2(left + 10f, top + 19f), 9, DetailColour);

        // --- Row 3: Perception, Gaze, Commitment & First Touch -----------------------------------
        string commitText = s.CommitmentSecondsLeft > 0.01f
            ? $"{s.CommittedAction}({s.CommitmentSecondsLeft:F1}s)"
            : "None";
        string touchText = string.IsNullOrEmpty(s.ReceptionPlanLabel) ? "None" : s.ReceptionPlanLabel;
        string perceptionLine =
            $"Gaze {s.HeadYawDegrees:+0;-0;0}° · Opp {s.KnownOpponents}/{s.TotalOpponents} ({s.OldestBeliefTicks}t) · " +
            $"Commit {commitText} · Touch {touchText}";
        DrawText(perceptionLine, new Vector2(left + 10f, top + 31f), 9, MutedColour);

        DrawRect(new Rect2(left + 10f, top + 44f, PanelWidth - 19f, 1f), DividerColour);

        // --- Column Headers ----------------------------------------------------------------------
        float colHeaderY = top + 46f;
        DrawText("RANK", new Vector2(left + 10f, colHeaderY), 8, MutedColour);
        DrawText("ACTION", new Vector2(left + 44f, colHeaderY), 8, MutedColour);
        DrawText("SCORE", new Vector2(left + 178f, colHeaderY), 8, MutedColour);
        DrawText("BREAKDOWN", new Vector2(left + 220f, colHeaderY), 8, MutedColour);

        // --- Ranked Candidates (Top 4) -----------------------------------------------------------
        float cursorY = top + headerHeight;
        for (int index = 0; index < candidateRows; index++)
        {
            DecisionOption option = s.PanelRows[index];
            Color colour = option.Chosen ? ChosenColour : RunnerUpColour;
            string rank = option.Chosen ? "[WIN]" : $"[{index + 1}]";
            string action = string.IsNullOrEmpty(option.VariantTag)
                ? option.ActionLabel
                : $"{option.ActionLabel} ({option.VariantTag})";
            string score = option.Score.ToString("F2");
            string detail = TermsText(option.Terms);

            DrawText(rank, new Vector2(left + 10f, cursorY), 9, colour);
            DrawText(action, new Vector2(left + 44f, cursorY), 9, colour);
            DrawText(score, new Vector2(left + 178f, cursorY), 9, colour);
            DrawText(detail, new Vector2(left + 220f, cursorY), 9, DetailColour);
            cursorY += RowHeight;
        }

        // --- Deduplicated Refusals ---------------------------------------------------------------
        for (int index = 0; index < refusalRows; index++)
        {
            GroupedRejection refusal = s.RefusalRows[index];
            string countSuffix = refusal.VariantCount > 1 ? $" ×{refusal.VariantCount}" : string.Empty;
            DrawText("[X]", new Vector2(left + 10f, cursorY), 9, RejectedColour);
            DrawText($"PASS {refusal.TargetLabel}", new Vector2(left + 44f, cursorY), 9, RejectedColour);
            DrawText("SKIP", new Vector2(left + 178f, cursorY), 9, RejectedColour);
            DrawText($"{refusal.SummaryReason}{countSuffix}", new Vector2(left + 220f, cursorY), 9, DetailColour);
            cursorY += RowHeight;
        }

        // --- Compact Controls Footer -------------------------------------------------------------
        float footerY = panel.End.Y - 14f;
        DrawRect(new Rect2(left + 10f, footerY - 3f, PanelWidth - 19f, 1f), DividerColour);
        DrawText(
            "LMB Inspect · F1-F3 Speed · F4 Team · F6 Rays · F7 Jobs · F8 Grid",
            new Vector2(left + 10f, footerY),
            8,
            MutedColour);
    }

    private static string TermsText(ValueTerms terms) =>
        terms.IsPresent
            ? $"P{terms.Probability01 * 100f:F0}% G{terms.Gain:F2} L{terms.Loss:F2} {terms.Preference:+0.00;-0.00;+0.00}"
            : "heuristic";

    private void DrawText(string text, Vector2 topLeft, int fontSize, Color color)
    {
        if (string.IsNullOrEmpty(text)) return;
        DrawString(_font, new Vector2(topLeft.X, topLeft.Y + _font.GetAscent(fontSize)), text,
            HorizontalAlignment.Left, -1f, fontSize, color);
    }

    private void DrawTextRight(string text, float rightX, float topY, int fontSize, Color color)
    {
        if (string.IsNullOrEmpty(text)) return;
        float width = _font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
        DrawString(_font, new Vector2(rightX - width, topY + _font.GetAscent(fontSize)), text,
            HorizontalAlignment.Left, -1f, fontSize, color);
    }
}
