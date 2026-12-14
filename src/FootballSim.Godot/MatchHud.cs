using System;
using Godot;
using FootballSim;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Rules;

namespace FootballSim.GodotClient;

/// <summary>
/// The in-match HUD: one compact scoreboard in the top-left corner and two equal player cards at the
/// bottom corners, drawn flat and aligned to a single 18 px margin grid.
///
/// The old wall of debug/control/context text is gone. The left card is always the controlled human
/// player while human control is active (number ring, position, stamina, charge); the right card shows
/// the ball carrier or nearest opponent. Both cards use exactly the same geometry, so the corners read
/// as a pair; the only asymmetric element is the charge ring around the active player's number, which is
/// where the old power bar lives (a ring does not need a second row and keeps the cards the same size).
/// </summary>
public partial class MatchHud : Control
{
    // --- palette ---------------------------------------------------------------------------------
    private static readonly Color PanelBackground = new(0.030f, 0.052f, 0.075f, 0.80f);
    private static readonly Color PanelBorder = new(1f, 1f, 1f, 0.070f);
    private static readonly Color TextPrimary = new(0.94f, 0.96f, 0.99f);
    private static readonly Color TextSecondary = new(0.70f, 0.78f, 0.86f);
    private static readonly Color TextMuted = new(0.45f, 0.53f, 0.61f);
    private static readonly Color Track = new(1f, 1f, 1f, 0.14f);
    private static readonly Color HomeAccent = new(0.34f, 0.63f, 1.00f);
    private static readonly Color AwayAccent = new(1.00f, 0.42f, 0.42f);
    private static readonly Color StaminaGood = new(0.40f, 0.86f, 0.58f);
    private static readonly Color StaminaMid = new(0.96f, 0.76f, 0.30f);
    private static readonly Color StaminaLow = new(0.95f, 0.36f, 0.36f);
    private static readonly Color PowerFill = new(0.55f, 0.85f, 1.00f);

    // --- geometry (all on the same 18 px margin) -------------------------------------------------
    private const float EdgeMargin = 18f;
    private const float ScoreboardWidth = 232f;
    private const float ScoreboardHeight = 42f;
    private const float CardWidth = 252f;
    private const float CardHeight = 58f;

    private Font _font = null!;
    private StyleBoxFlat _panelStyle = null!;
    private StyleBoxFlat _fillStyle = null!;
    private StyleBoxFlat _trackStyle = null!;

    private MatchPhase _phase = MatchPhase.PreKickoff;
    private StoppageSubPhase _stoppageSubPhase = StoppageSubPhase.None;
    private RestartKind _activeRestart = RestartKind.None;
    private bool _canSkipStoppage;
    private bool _canTakeSetPiece;
    private bool _isHumanSetPieceTaker;
    private float _setPieceCurve01;
    private string _setPieceTakerLabel = string.Empty;
    private TeamId _restartTeam = TeamId.Home;
    private TeamId? _scoringTeam;
    private string _scorerLabel = string.Empty;
    private float _wipeTimer;
    private float _wipeDuration = 0.20f;
    private float _clockSeconds;
    private int _homeScore;
    private int _awayScore;
    private CardView _activeCard;
    private CardView _focusCard;
    private bool _hasActiveCard;
    private bool _hasFocusCard;
    private bool _humanControlActive;
    private float _chargedPower01;
    private bool _charging;
    private string _modifierBadge = string.Empty;

    /// <summary>Home side's scoreboard label (the real club name in a career match, "HOME" otherwise).</summary>
    private string _homeLabel = "HOME";

    /// <summary>Away side's scoreboard label (the real club name in a career match, "AWAY" otherwise).</summary>
    private string _awayLabel = "AWAY";

    private string HomeLabel => _homeLabel.ToUpperInvariant();

    private string AwayLabel => _awayLabel.ToUpperInvariant();

    /// <summary>
    /// W7: replaces the generic HOME/AWAY scoreboard labels with the real club names (a career match). The
    /// quick-match path never calls it, so its HUD is byte-identical to before.
    /// </summary>
    /// <param name="homeName">Home club display name.</param>
    /// <param name="awayName">Away club display name.</param>
    public void SetTeamNames(string homeName, string awayName)
    {
        _homeLabel = string.IsNullOrWhiteSpace(homeName) ? "HOME" : homeName;
        _awayLabel = string.IsNullOrWhiteSpace(awayName) ? "AWAY" : awayName;
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _font = GetThemeDefaultFont();

        _panelStyle = new StyleBoxFlat
        {
            BorderColor = PanelBorder,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1
        };
        _panelStyle.SetCornerRadiusAll(7);

        _fillStyle = new StyleBoxFlat();
        _fillStyle.SetCornerRadiusAll(2);

        _trackStyle = new StyleBoxFlat { BgColor = Track };
        _trackStyle.SetCornerRadiusAll(2);
    }

    public void TriggerBroadcastWipe(float durationSeconds = 0.20f)
    {
        _wipeDuration = Mathf.Max(0.08f, durationSeconds);
        _wipeTimer = _wipeDuration;
        QueueRedraw();
    }

    public void AdvanceBroadcastWipe(float deltaSeconds)
    {
        if (_wipeTimer <= 0f) return;
        _wipeTimer = Mathf.Max(0f, _wipeTimer - Mathf.Max(0f, deltaSeconds));
        QueueRedraw();
    }

    public void Refresh(
        MatchRulesEngine rules,
        FootballerState? active,
        FootballerState? focus,
        HumanInputController? human,
        bool humanControlActive,
        bool activeIsBallCarrier,
        bool focusIsBallCarrier,
        FootballerState? setPieceTaker = null,
        FootballerState? goalScorer = null)
    {
        _phase = rules.Phase;
        _stoppageSubPhase = rules.SubPhase;
        _activeRestart = rules.ActiveRestart;
        _restartTeam = rules.RestartTeam;
        _scoringTeam = rules.LastGoalScoringTeam;
        _scorerLabel = goalScorer is not null
            ? $"#{goalScorer.ShirtNumber} {DescribeRoleLabel(goalScorer)}"
            : string.Empty;
        _canSkipStoppage = rules.IsInteractiveSkipReady;
        _clockSeconds = rules.MatchClockSeconds;
        _homeScore = rules.HomeScore;
        _awayScore = rules.AwayScore;

        _humanControlActive = humanControlActive && human is { IsSpectatorMode: false };
        _canTakeSetPiece = _humanControlActive && human is { LastCanTakeSetPiece: true };
        _isHumanSetPieceTaker = _humanControlActive && human is { IsInSetPieceControlMode: true };
        _setPieceCurve01 = _isHumanSetPieceTaker && human is not null ? human.SetPieceCurve01 : 0f;
        _setPieceTakerLabel = setPieceTaker is not null
            ? $"#{setPieceTaker.ShirtNumber} {DescribeRoleLabel(setPieceTaker)}"
            : string.Empty;
        _charging = _humanControlActive && human is { ChargingIntent: not KickIntentType.None };
        _chargedPower01 = _charging ? Mathf.Clamp(human!.ChargedPower01, 0f, 1f) : 0f;
        _modifierBadge = !_humanControlActive || human is null
            ? string.Empty
            : human.TriggerModifierHeld
                ? "LOB / CHIP"
                : human.ChipShotHeld
                    ? "CHIP"
                    : human.FinesseModifierHeld
                        ? "FINESSE / DRIVEN"
                        : human.ShieldHeld
                            ? "SHIELD / TRIVELA"
                            : string.Empty;

        _hasActiveCard = active is not null;
        if (active is not null)
        {
            string activeTag = _humanControlActive
                ? "YOU"
                : activeIsBallCarrier ? "BALL CARRIER" : "ACTIVE";
            _activeCard = CardView.From(active, activeTag);
        }

        _hasFocusCard = focus is not null;
        if (focus is not null)
        {
            string focusTag = focusIsBallCarrier
                ? "BALL CARRIER"
                : focus.Team != active?.Team ? "OPPONENT" : "TEAMMATE";
            _focusCard = CardView.From(focus, focusTag);
        }

        QueueRedraw();
    }

    public override void _Draw()
    {
        if (_font is null) return;

        Vector2 viewport = Size;
        if (viewport.X < 320f || viewport.Y < 200f) return;

        DrawScoreboard(new Vector2(EdgeMargin, EdgeMargin));

        float cardY = viewport.Y - EdgeMargin - CardHeight;
        if (_hasActiveCard)
        {
            DrawPlayerCard(new Rect2(EdgeMargin, cardY, CardWidth, CardHeight), _activeCard,
                mirror: false, showCharge: _humanControlActive);
        }

        if (_hasFocusCard)
        {
            DrawPlayerCard(new Rect2(viewport.X - EdgeMargin - CardWidth, cardY, CardWidth, CardHeight),
                _focusCard, mirror: true, showCharge: false);
        }

        DrawMatchBanner(viewport);
        DrawStoppageOverlay(viewport, cardY);
        DrawBroadcastWipe(viewport);
    }

    // ---------------------------------------------------------------------------------------------
    // Scoreboard
    // ---------------------------------------------------------------------------------------------

    private void DrawScoreboard(Vector2 topLeft)
    {
        float homeTextWidth = _font.GetStringSize(HomeLabel, HorizontalAlignment.Left, -1f, 8).X;
        float awayTextWidth = _font.GetStringSize(AwayLabel, HorizontalAlignment.Left, -1f, 8).X;
        float dividerOffset = Mathf.Max(82f, Mathf.Ceil(Mathf.Max(homeTextWidth, awayTextWidth)) + 30f);
        float centreWidth = ScoreboardWidth - 82f * 2f;
        float boardWidth = dividerOffset * 2f + centreWidth;

        var board = new Rect2(topLeft, new Vector2(boardWidth, ScoreboardHeight));
        DrawPanel(board);

        float left = board.Position.X;
        float top = board.Position.Y;
        float right = board.End.X;
        float dividerInset = 7f;

        DrawAccentBar(new Rect2(left + 11f, top + 6f, 2f, 30f), HomeAccent);
        DrawAccentBar(new Rect2(right - 13f, top + 6f, 2f, 30f), AwayAccent);

        Color divider = new(1f, 1f, 1f, 0.075f);
        DrawRect(new Rect2(left + dividerOffset, top + dividerInset, 1f, ScoreboardHeight - dividerInset * 2f), divider);
        DrawRect(new Rect2(right - dividerOffset, top + dividerInset, 1f, ScoreboardHeight - dividerInset * 2f), divider);

        DrawText(HomeLabel, new Vector2(left + 20f, top + 6f), 8, TextMuted);
        DrawText(_homeScore.ToString(), new Vector2(left + 20f, top + 15f), 20, TextPrimary);

        DrawTextRight(AwayLabel, new Vector2(right - 20f, top + 6f), 8, TextMuted);
        DrawTextRight(_awayScore.ToString(), new Vector2(right - 20f, top + 15f), 20, TextPrimary);

        string clock = FormatClock(_clockSeconds);
        DrawTextCentered(clock, new Vector2(left + dividerOffset, top + 10f), centreWidth, 14,
            _phase == MatchPhase.FullTime ? TextSecondary : TextPrimary);
        DrawTextCentered(PhaseLabel(_phase), new Vector2(left + dividerOffset, top + 27f), centreWidth, 7, TextMuted);
    }

    // ---------------------------------------------------------------------------------------------
    // Player cards
    // ---------------------------------------------------------------------------------------------

    private void DrawPlayerCard(Rect2 card, in CardView view, bool mirror, bool showCharge)
    {
        DrawPanel(card);

        float accentX = mirror ? card.End.X - 10f : card.Position.X + 8f;
        DrawAccentBar(new Rect2(accentX, card.Position.Y + 9f, 2f, card.Size.Y - 18f), view.TeamAccent);

        // Number ring: faint track on both cards so the corners stay identical; the active human's
        // charge fills it. The old power bar was the only asymmetric row in the HUD.
        float ringRadius = 17.5f;
        var ringCentre = new Vector2(
            mirror ? card.End.X - 34f : card.Position.X + 34f,
            card.Position.Y + 29f);
        DrawArc(ringCentre, ringRadius, -Mathf.Pi * 0.5f, Mathf.Pi * 1.5f, 42,
            new Color(1f, 1f, 1f, 0.10f), 2f, true);
        if (showCharge && _charging && _chargedPower01 > 0.001f)
        {
            DrawArc(ringCentre, ringRadius, -Mathf.Pi * 0.5f,
                -Mathf.Pi * 0.5f + Mathf.Pi * 2f * _chargedPower01, 42,
                PowerFill, 2f, true);
        }

        DrawTextCenteredAt($"#{view.ShirtNumber}", ringCentre, 17, TextPrimary);

        float roleX = mirror ? card.End.X - 56f : card.Position.X + 58f;
        if (mirror)
        {
            DrawTextRight(view.RoleLabel, new Vector2(roleX, card.Position.Y + 10f), 9, TextSecondary);
            DrawTextRight(view.TeamLabel, new Vector2(roleX, card.Position.Y + 23f), 7, TextMuted);
            DrawText(view.Tag, new Vector2(card.Position.X + 14f, card.Position.Y + 9f), 7,
                view.IsHuman ? HomeAccent : TextMuted);
            if (showCharge && !string.IsNullOrEmpty(_modifierBadge))
                DrawText(_modifierBadge, new Vector2(card.Position.X + 14f, card.Position.Y + 18f), 7, PowerFill);
        }
        else
        {
            DrawText(view.RoleLabel, new Vector2(roleX, card.Position.Y + 10f), 9, TextSecondary);
            DrawText(view.TeamLabel, new Vector2(roleX, card.Position.Y + 23f), 7, TextMuted);
            DrawTextRight(view.Tag, new Vector2(card.End.X - 14f, card.Position.Y + 9f), 7,
                view.IsHuman ? HomeAccent : TextMuted);
            if (showCharge && !string.IsNullOrEmpty(_modifierBadge))
                DrawTextRight(_modifierBadge, new Vector2(card.End.X - 14f, card.Position.Y + 18f), 7, PowerFill);
        }

        float stamina = Mathf.Clamp(view.Stamina01, 0f, 1f);
        Color staminaColor = stamina > 0.6f ? StaminaGood : stamina > 0.3f ? StaminaMid : StaminaLow;
        DrawStaminaBar(card, mirror, stamina, staminaColor);
    }

    private void DrawStaminaBar(Rect2 card, bool mirror, float stamina, Color fill)
    {
        float labelY = card.Position.Y + 35f;
        float barY = card.Position.Y + 45f;
        float barLeft = card.Position.X + 58f;
        float barWidth = card.Size.X - 58f - 14f;
        string percent = $"{Mathf.RoundToInt(stamina * 100f)}%";

        if (mirror)
        {
            DrawTextRight("STAMINA", new Vector2(card.End.X - 56f, labelY), 7, TextMuted);
            DrawText(percent, new Vector2(card.Position.X + 14f, labelY), 7, TextMuted);
        }
        else
        {
            DrawText("STAMINA", new Vector2(card.Position.X + 58f, labelY), 7, TextMuted);
            DrawTextRight(percent, new Vector2(card.End.X - 14f, labelY), 7, TextMuted);
        }

        var bar = new Rect2(barLeft, barY, barWidth, 3f);
        DrawStyleBox(_trackStyle, bar);

        float fillWidth = Mathf.Round(barWidth * stamina);
        if (fillWidth < 1f) return;

        _fillStyle.BgColor = fill;
        var fillRect = mirror
            ? new Rect2(bar.End.X - fillWidth, bar.Position.Y, fillWidth, bar.Size.Y)
            : new Rect2(bar.Position, new Vector2(fillWidth, bar.Size.Y));
        DrawStyleBox(_fillStyle, fillRect);
    }

    // ---------------------------------------------------------------------------------------------
    // Match phase banner
    // ---------------------------------------------------------------------------------------------

    private void DrawMatchBanner(Vector2 viewport)
    {
        string scoreSubtitle = $"{HomeLabel}  {_homeScore}  –  {_awayScore}  {AwayLabel}";
        if (_phase == MatchPhase.FullTime)
        {
            float subtitleWidth = _font.GetStringSize(scoreSubtitle, HorizontalAlignment.Left, -1f, 11).X;
            float bannerWidth = Mathf.Max(340f, Mathf.Ceil(subtitleWidth) + 48f);
            DrawBanner(viewport, new Vector2(bannerWidth, 102f), "FULL TIME",
                scoreSubtitle, "ESC  ·  MAIN MENU", 24, 11);
            return;
        }

        if (_phase == MatchPhase.HalfTime)
        {
            float subtitleWidth = _font.GetStringSize(scoreSubtitle, HorizontalAlignment.Left, -1f, 10).X;
            float bannerWidth = Mathf.Max(248f, Mathf.Ceil(subtitleWidth) + 48f);
            DrawBanner(viewport, new Vector2(bannerWidth, 62f), "HALF TIME",
                scoreSubtitle, string.Empty, 18, 10);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Set-piece banner, contextual prompt bar & broadcast skip wipe (SP6)
    // ---------------------------------------------------------------------------------------------

    private void DrawStoppageOverlay(Vector2 viewport, float cardY)
    {
        if (_phase is MatchPhase.FullTime or MatchPhase.HalfTime) return;
        if (_stoppageSubPhase == StoppageSubPhase.None) return;

        // Top-center stoppage banner (GOAL!, CORNER KICK, THROW-IN, FREE KICK, PENALTY, GOAL KICK).
        string title = _phase == MatchPhase.GoalScored
            ? "GOAL!"
            : _activeRestart switch
            {
                RestartKind.CornerKick => "CORNER KICK",
                RestartKind.ThrowIn => "THROW-IN",
                RestartKind.FreeKick => "FREE KICK",
                RestartKind.IndirectFreeKick => "INDIRECT FREE KICK",
                RestartKind.PenaltyKick => "PENALTY KICK",
                RestartKind.GoalKick => "GOAL KICK",
                RestartKind.Kickoff => "KICK-OFF",
                _ => PhaseLabel(_phase)
            };

        string teamTag = _restartTeam == TeamId.Home ? HomeLabel : AwayLabel;
        string goalScoreline = $"{HomeLabel}  {_homeScore}  –  {_awayScore}  {AwayLabel}";
        string subtitle = _phase == MatchPhase.GoalScored
            ? (string.IsNullOrEmpty(_scorerLabel) ? goalScoreline : $"{goalScoreline}  ·  {_scorerLabel}")
            : string.IsNullOrEmpty(_setPieceTakerLabel)
                ? teamTag
                : $"{teamTag}  ·  {_setPieceTakerLabel}";

        float titleW = _font.GetStringSize(title, HorizontalAlignment.Left, -1f, 13).X;
        float subW = _font.GetStringSize(subtitle, HorizontalAlignment.Left, -1f, 9).X;
        float bannerW = Mathf.Max(210f, Mathf.Ceil(Mathf.Max(titleW, subW)) + 44f);
        float bannerH = 44f;
        var bannerRect = new Rect2((viewport.X - bannerW) * 0.5f, EdgeMargin, bannerW, bannerH);
        DrawPanel(bannerRect);
        TeamId bannerTeam = _phase == MatchPhase.GoalScored
            ? (_scoringTeam ?? (_restartTeam == TeamId.Home ? TeamId.Away : TeamId.Home))
            : _restartTeam;
        Color accent = bannerTeam == TeamId.Home ? HomeAccent : AwayAccent;
        DrawAccentBar(new Rect2(bannerRect.Position.X, bannerRect.Position.Y, bannerRect.Size.X, 3f), accent);
        DrawTextCentered(title, new Vector2(bannerRect.Position.X, bannerRect.Position.Y + 7f), bannerW, 13, TextPrimary);
        DrawTextCentered(subtitle, new Vector2(bannerRect.Position.X, bannerRect.Position.Y + 25f), bannerW, 9, TextSecondary);

        // Bottom-right contextual prompt bar (positioned cleanly above the right player card).
        string prompt = BuildStoppagePrompt();
        if (string.IsNullOrEmpty(prompt)) return;

        float promptTextW = _font.GetStringSize(prompt, HorizontalAlignment.Left, -1f, 9).X;
        float promptW = Mathf.Max(210f, Mathf.Ceil(promptTextW) + 28f);
        float promptH = 26f;
        float promptX = viewport.X - EdgeMargin - promptW;
        float promptY = cardY - 8f - promptH;
        var promptRect = new Rect2(promptX, promptY, promptW, promptH);
        DrawPanel(promptRect);
        DrawTextCentered(prompt, new Vector2(promptRect.Position.X, promptRect.Position.Y + 7f), promptW, 9, TextPrimary);
    }

    private string BuildStoppagePrompt()
    {
        if (!_humanControlActive)
        {
            return _canSkipStoppage ? "[Space / A] Skip" : string.Empty;
        }

        if (_stoppageSubPhase is StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog)
        {
            if (_canSkipStoppage && _canTakeSetPiece)
                return "[Space / A] Skip  ·  [Tab / T] Take Set Piece";
            if (_canSkipStoppage)
                return "[Space / A] Skip";
            if (_canTakeSetPiece)
                return "[Tab / T] Take Set Piece";
            return string.Empty;
        }

        if (_stoppageSubPhase == StoppageSubPhase.Ready)
        {
            if (_isHumanSetPieceTaker)
            {
                string curveHint = Mathf.Abs(_setPieceCurve01) > 0.05f
                    ? $" (Curve {(_setPieceCurve01 > 0f ? "+" : "")}{_setPieceCurve01 * 100f:0}%)"
                    : string.Empty;
                return _activeRestart switch
                {
                    RestartKind.CornerKick => $"Corner: Aim · [Cross] Whipped · [Pass] Short · [Q/E] Spin{curveHint} · [B] Cam",
                    RestartKind.FreeKick => $"Free Kick: Aim · [Shot] Direct · [Cross] Box · [Pass] Short · [Q/E] Spin{curveHint} · [B] Cam",
                    RestartKind.IndirectFreeKick => $"Indirect FK: Aim · [Cross] Delivery · [Pass] Layoff · [Q/E] Spin{curveHint} · [B] Cam",
                    RestartKind.PenaltyKick => "Penalty: Aim Goal · [Shot] Strike · [Finesse] Curl · [Chip] Panenka · [B] Cam",
                    RestartKind.ThrowIn => "Throw-In: Aim · [Pass] Short Throw · [Cross] Long Throw · [Call] Signal",
                    RestartKind.GoalKick => "Goal Kick: Aim · [Pass] Short Build-Up · [Cross] Long Distribution",
                    RestartKind.Kickoff => "Kick-Off: Aim Teammate · [Pass] Start Play",
                    _ => string.Empty
                };
            }

            return _activeRestart is RestartKind.CornerKick or RestartKind.ThrowIn or RestartKind.FreeKick or RestartKind.IndirectFreeKick
                ? "[Call] Request Delivery  ·  Hold Assigned Position"
                : string.Empty;
        }

        return string.Empty;
    }

    private void DrawBroadcastWipe(Vector2 viewport)
    {
        if (_wipeTimer <= 0f || _wipeDuration <= 0f) return;
        float progress = 1f - Mathf.Clamp(_wipeTimer / _wipeDuration, 0f, 1f);
        // Smooth dark fade-in then fade-out peaking at 0.88 alpha in the middle of the 0.20 s cut.
        float alpha = Mathf.Sin(progress * Mathf.Pi) * 0.88f;
        DrawRect(new Rect2(Vector2.Zero, viewport), new Color(0.02f, 0.03f, 0.05f, alpha));
    }

    private void DrawBanner(Vector2 viewport, Vector2 size, string title, string subtitle, string hint,
        int titleSize, int subtitleSize)
    {
        var rect = new Rect2((viewport - size) * 0.5f, size);
        DrawPanel(rect);

        float width = rect.Size.X;
        DrawTextCentered(title, new Vector2(rect.Position.X, rect.Position.Y + 16f), width, titleSize, TextPrimary);

        if (!string.IsNullOrEmpty(subtitle))
        {
            DrawTextCentered(subtitle, new Vector2(rect.Position.X, rect.Position.Y + 16f + titleSize + 10f),
                width, subtitleSize, TextSecondary);
        }

        if (!string.IsNullOrEmpty(hint))
        {
            DrawTextCentered(hint, new Vector2(rect.Position.X, rect.End.Y - 20f), width, 7, TextMuted);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Drawing helpers
    // ---------------------------------------------------------------------------------------------

    private void DrawPanel(Rect2 rect)
    {
        _panelStyle.BgColor = PanelBackground;
        _panelStyle.BorderColor = PanelBorder;
        DrawStyleBox(_panelStyle, rect);
    }

    private void DrawAccentBar(Rect2 rect, Color color) => DrawRect(rect, color);

    private void DrawText(string text, Vector2 topLeft, int fontSize, Color color) =>
        DrawString(_font, new Vector2(topLeft.X, topLeft.Y + _font.GetAscent(fontSize)), text,
            HorizontalAlignment.Left, -1f, fontSize, color);

    private void DrawTextRight(string text, Vector2 topRight, int fontSize, Color color)
    {
        float width = _font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
        DrawString(_font, new Vector2(topRight.X - width, topRight.Y + _font.GetAscent(fontSize)), text,
            HorizontalAlignment.Left, -1f, fontSize, color);
    }

    private void DrawTextCentered(string text, Vector2 topLeft, float width, int fontSize, Color color)
    {
        float textWidth = _font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
        float x = topLeft.X + (width - textWidth) * 0.5f;
        DrawString(_font, new Vector2(x, topLeft.Y + _font.GetAscent(fontSize)), text,
            HorizontalAlignment.Left, -1f, fontSize, color);
    }

    private void DrawTextCenteredAt(string text, Vector2 centre, int fontSize, Color color)
    {
        float textWidth = _font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
        float x = centre.X - textWidth * 0.5f;
        float ascent = _font.GetAscent(fontSize);
        float descent = _font.GetDescent(fontSize);
        float baselineY = centre.Y + (ascent - descent) * 0.5f;
        DrawString(_font, new Vector2(x, baselineY), text, HorizontalAlignment.Left, -1f, fontSize, color);
    }

    // ---------------------------------------------------------------------------------------------
    // Formatting
    // ---------------------------------------------------------------------------------------------

    private static string FormatClock(float seconds)
    {
        int total = Mathf.Max(0, Mathf.FloorToInt(seconds));
        return $"{total / 60:D2}:{total % 60:D2}";
    }

    private static string PhaseLabel(MatchPhase phase) => phase switch
    {
        MatchPhase.PreKickoff => "KICK-OFF",
        MatchPhase.FirstHalf => "FIRST HALF",
        MatchPhase.HalfTime => "HALF TIME",
        MatchPhase.SecondHalf => "SECOND HALF",
        MatchPhase.GoalScored => "GOAL",
        MatchPhase.ThrowIn => "THROW-IN",
        MatchPhase.GoalKick => "GOAL KICK",
        MatchPhase.CornerKick => "CORNER",
        MatchPhase.FreeKick => "FREE KICK",
        MatchPhase.PenaltyKick => "PENALTY",
        MatchPhase.FullTime => "FULL TIME",
        _ => phase.ToString().ToUpperInvariant()
    };

    private static string DescribeRoleLabel(FootballerState player)
    {
        if (player.Team == TeamId.Home && player.ShirtNumber >= 1 && player.ShirtNumber <= 11)
        {
            MatchPositionOption option = MatchPositions.Find(player.ShirtNumber);
            if (option.PlayerId == player.ShirtNumber) return option.Label.ToUpperInvariant();
        }

        return player.Role switch
        {
            TacticalRole.Goalkeeper => "GOALKEEPER",
            TacticalRole.CenterBack => "CENTRE BACK",
            TacticalRole.FullBack => "FULL BACK",
            TacticalRole.DefensiveMidfielder => "DEFENSIVE MID",
            TacticalRole.CentralMidfielder => "CENTRAL MID",
            TacticalRole.Winger => "WINGER",
            TacticalRole.Striker => "STRIKER",
            _ => player.Role.ToString().ToUpperInvariant()
        };
    }

    private readonly record struct CardView(
        int ShirtNumber,
        string RoleLabel,
        string TeamLabel,
        Color TeamAccent,
        float Stamina01,
        string Tag,
        bool IsHuman)
    {
        public static CardView From(FootballerState player, string tag) => new(
            player.ShirtNumber,
            DescribeRoleLabel(player),
            player.Team == TeamId.Home ? "HOME" : "AWAY",
            player.Team == TeamId.Home ? HomeAccent : AwayAccent,
            player.Stamina01,
            tag,
            tag == "YOU");
    }
}
