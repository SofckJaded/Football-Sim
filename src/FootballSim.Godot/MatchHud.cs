using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.Core;
using FootballSim.GodotClient.Ui;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Rules;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Stage U4 Broadcast In-Match HUD:
/// <list type="bullet">
///   <item>Top-left broadcast scorebug with club kit colours, procedural crests, 3-letter codes, red-card pips, and accelerated 90' clock + added-time pill.</item>
///   <item>Bottom-corner player cards with club accent strip, shirt badge, surname/role, position pill, 6 px stamina bar, and dedicated horizontal power charge bar + modifier pill.</item>
///   <item>Broadcast GOAL! banner (club colour wipe + crest + scorer + accelerated minute), set-piece top-center pill, and device-aware SVG input prompt bar above the 2D radar.</item>
/// </list>
/// Strictly zero LINQ and zero per-frame heap allocations in <see cref="_Draw"/>.
/// </summary>
public partial class MatchHud : Control
{
    // --- Base geometry at 1.0x HUD scale (compact broadcast footprint) ---------------------------
    private const float BaseEdgeMargin = 14f;
    private const float BaseScoreboardHeight = 34f;
    private const float BaseCardWidth = 208f;
    private const float BaseCardHeight = 48f;

    // --- Pre-allocated lookup tables to avoid per-frame string allocations -----------------------
    private static readonly string[] PercentStrings = BuildRangeStrings(0, 100, "", "%");
    private static readonly string[] ScoreStrings = BuildRangeStrings(0, 99, "", "");
    private static readonly string[] ShirtStrings = BuildRangeStrings(0, 99, "#", "");

    private static readonly Color TopBevel = new(1f, 1f, 1f, 0.16f);
    private static readonly Color PowerLow = new(0.20f, 0.88f, 0.66f, 1f);
    private static readonly Color PowerMid = UiPalette.SemanticWarn;
    private static readonly Color PowerOvercharge = UiPalette.SemanticDanger;
    private static readonly Color TrackColor = new(1f, 1f, 1f, 0.13f);
    private static readonly Color ScoreBoxFill = new(0.024f, 0.038f, 0.064f, 0.96f);
    private static readonly Color AddedTimeFill = new(0.09f, 0.25f, 0.18f, 0.96f);

    private struct PromptItem
    {
        public InputPromptGlyph Glyph;
        public string Label;
    }

    private readonly PromptItem[] _promptItems = new PromptItem[6];
    private int _promptCount;

    /// <summary>When true, hides the static center-screen FULL TIME HUD banner (used when <see cref="PostMatchOverlay"/> is open).</summary>
    public bool SuppressFullTimeBanner { get; set; }

    /// <summary>When true, displays a persistent top-center status pill indicating a queued human substitution.</summary>
    public bool SubRequestedActive { get; set; }

    private string? _statusToastText;
    private float _statusToastRemainingSeconds;

    // --- Cached fonts & styles -------------------------------------------------------------------
    private Font _displayFont = null!;
    private Font _displaySemiBold = null!;
    private Font _displayTabular = null!;
    private Font _bodySemiBold = null!;
    private Font _bodyTabular = null!;

    private StyleBoxFlat _panelStyle = null!;
    private StyleBoxFlat _elevatedStyle = null!;
    private StyleBoxFlat _scoreBoxStyle = null!;
    private StyleBoxFlat _pillStyle = null!;
    private StyleBoxFlat _fillStyle = null!;
    private StyleBoxFlat _trackStyle = null!;

    // --- Club identity & player names ------------------------------------------------------------
    private string _homeName = "HOME";
    private string _awayName = "AWAY";
    private string _homeShortCode = "HOM";
    private string _awayShortCode = "AWY";
    private Color _homePrimary = UiPalette.GenericHomePrimary;
    private Color _homeSecondary = UiPalette.GenericHomeSecondary;
    private Color _awayPrimary = UiPalette.GenericAwayPrimary;
    private Color _awaySecondary = UiPalette.GenericAwaySecondary;
    private Texture2D? _homeCrestSmall;
    private Texture2D? _awayCrestSmall;
    private Texture2D? _homeCrestBanner;
    private Texture2D? _awayCrestBanner;
    private IReadOnlyDictionary<int, string>? _playerSurnames;

    // --- Live match state ------------------------------------------------------------------------
    private MatchPhase _phase = MatchPhase.PreKickoff;
    private MatchPeriod _period = MatchPeriod.FirstHalf;
    private StoppageSubPhase _stoppageSubPhase = StoppageSubPhase.None;
    private RestartKind _activeRestart = RestartKind.None;
    private bool _activeRestartIsOffside;
    private bool _canSkipStoppage;
    private bool _canTakeSetPiece;
    private bool _isHumanSetPieceTaker;
    private float _setPieceCurve01;
    private string _setPieceTakerLabel = string.Empty;
    private TeamId _restartTeam = TeamId.Home;
    private TeamId? _scoringTeam;
    private string _scorerLabel = string.Empty;
    private string _goalMinuteLabel = string.Empty;
    private int _lastGoalScorerId = -1;
    private int _lastGoalTotalScore = -1;
    private float _wipeTimer;
    private float _wipeDuration = 0.20f;
    private float _halfDurationSeconds = MatchSetupOptions.DefaultHalfDurationSeconds;
    private int _homeScore;
    private int _awayScore;
    private int _homeRedCards;
    private int _awayRedCards;

    // Cached accelerated clock strings (only regenerated when displayed second changes).
    private int _cachedRegSeconds = -1;
    private int _cachedAddedSeconds = -1;
    private string _mainClockText = "00:00";
    private string _addedClockText = string.Empty;
    private bool _hasAddedTime;
    private string _halfBadge = "1ST";

    private CardView _activeCard;
    private CardView _focusCard;
    private bool _hasActiveCard;
    private bool _hasFocusCard;
    private bool _humanControlActive;
    private float _chargedPower01;
    private bool _charging;
    private string _modifierBadge = string.Empty;

    // --- Verification / layout inspection accessors ----------------------------------------------
    public string DisplayedMainClock => _mainClockText;
    public string DisplayedAddedTime => _addedClockText;
    public string DisplayedHalfBadge => _halfBadge;
    public string HomeShortCode => _homeShortCode;
    public string AwayShortCode => _awayShortCode;
    public int HomeRedCardCount => _homeRedCards;
    public int AwayRedCardCount => _awayRedCards;
    public Rect2 LastScorebugRect { get; private set; }
    public Rect2 LastLeftCardRect { get; private set; }
    public Rect2 LastRightCardRect { get; private set; }
    public Rect2 LastPromptRect { get; private set; }

    /// <summary>
    /// Sets generic or club names while keeping default/existing kit colours (backward-compatible helper).
    /// </summary>
    public void SetTeamNames(string homeName, string awayName)
    {
        _homeName = string.IsNullOrWhiteSpace(homeName) ? "HOME" : homeName;
        _awayName = string.IsNullOrWhiteSpace(awayName) ? "AWAY" : awayName;
        _homeShortCode = DeriveShortCode(_homeName, "HOM");
        _awayShortCode = DeriveShortCode(_awayName, "AWY");
        RefreshCrestTextures(QuickMatchWorld.GenericClubId, QuickMatchWorld.GenericClubId);
    }

    /// <summary>
    /// Configures full club identity (IDs, names, 3-letter codes, kit colours, and cached procedural crests).
    /// </summary>
    public void SetClubIdentity(
        int homeClubId,
        string homeName,
        string homeShortCode,
        Color homePrimary,
        Color homeSecondary,
        int awayClubId,
        string awayName,
        string awayShortCode,
        Color awayPrimary,
        Color awaySecondary)
    {
        _homeName = string.IsNullOrWhiteSpace(homeName) ? "HOME" : homeName;
        _awayName = string.IsNullOrWhiteSpace(awayName) ? "AWAY" : awayName;
        _homeShortCode = string.IsNullOrWhiteSpace(homeShortCode)
            ? DeriveShortCode(_homeName, "HOM")
            : homeShortCode.Trim().ToUpperInvariant();
        _awayShortCode = string.IsNullOrWhiteSpace(awayShortCode)
            ? DeriveShortCode(_awayName, "AWY")
            : awayShortCode.Trim().ToUpperInvariant();
        _homePrimary = homePrimary;
        _homeSecondary = homeSecondary;
        _awayPrimary = awayPrimary;
        _awaySecondary = awaySecondary;

        RefreshCrestTextures(homeClubId, awayClubId);
        QueueRedraw();
    }

    /// <summary>
    /// Supplies optional engine-player-id to surname mappings (used in Career and world-club Quick Matches).
    /// Generic matches omit this and fall back cleanly to tactical role names.
    /// </summary>
    public void SetPlayerSurnames(IReadOnlyDictionary<int, string>? surnames)
    {
        _playerSurnames = surnames;
    }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _displayFont = UiTheme.DisplayFont;
        _displaySemiBold = UiTheme.DisplaySemiBold;
        _displayTabular = UiTheme.DisplayTabularFont;
        _bodySemiBold = UiTheme.BodySemiBold;
        _bodyTabular = UiTheme.BodyTabularFont;

        _panelStyle = MakeHudBox(UiPalette.WithAlpha(UiPalette.SurfaceSolid, 0.90f), UiPalette.BorderStrong, 1, UiPalette.RadiusSm);
        _elevatedStyle = MakeHudBox(UiPalette.WithAlpha(UiPalette.SurfaceElevated, 0.94f), UiPalette.BorderSubtle, 1, UiPalette.RadiusSm);
        _scoreBoxStyle = MakeHudBox(ScoreBoxFill, UiPalette.BorderSubtle, 1, UiPalette.RadiusSm);
        _pillStyle = MakeHudBox(UiPalette.SurfaceElevated, UiPalette.BorderStrong, 1, UiPalette.RadiusSm);
        _fillStyle = MakeHudBox(UiPalette.AccentPrimary, Colors.Transparent, 0, UiPalette.RadiusSm);
        _trackStyle = MakeHudBox(TrackColor, Colors.Transparent, 0, UiPalette.RadiusSm);

        if (_homeCrestSmall is null || _awayCrestSmall is null)
        {
            RefreshCrestTextures(QuickMatchWorld.GenericClubId, QuickMatchWorld.GenericClubId);
        }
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

    public void ShowStatusToast(string message, float durationSeconds = 4.5f)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _statusToastText = message;
        _statusToastRemainingSeconds = Mathf.Max(0.5f, durationSeconds);
        QueueRedraw();
    }

    public void AdvanceStatusToast(float deltaSeconds)
    {
        if (_statusToastRemainingSeconds <= 0f) return;
        _statusToastRemainingSeconds = Mathf.Max(0f, _statusToastRemainingSeconds - Mathf.Max(0f, deltaSeconds));
        if (_statusToastRemainingSeconds <= 0f)
        {
            _statusToastText = null;
        }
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
        FootballerState? goalScorer = null,
        float halfDurationSeconds = MatchSetupOptions.DefaultHalfDurationSeconds,
        IReadOnlyList<FootballerState>? allPlayers = null)
    {
        _phase = rules.Phase;
        _period = rules.Period;
        _stoppageSubPhase = rules.SubPhase;
        _activeRestart = rules.ActiveRestart;
        _activeRestartIsOffside = rules.ActiveRestartIsOffside;
        _restartTeam = rules.RestartTeam;
        _scoringTeam = rules.LastGoalScoringTeam;
        _canSkipStoppage = rules.IsInteractiveSkipReady;
        _halfDurationSeconds = halfDurationSeconds > 1f ? halfDurationSeconds : MatchSetupOptions.DefaultHalfDurationSeconds;
        _homeScore = rules.HomeScore;
        _awayScore = rules.AwayScore;

        // Accelerated 90-minute broadcast clock (zero allocations when second hasn't changed).
        MatchDisplayClock.EvaluateNumeric(
            rules.MatchClockSeconds,
            _halfDurationSeconds,
            _period,
            _phase,
            out int regSeconds,
            out int addedSeconds,
            out bool hasAdded,
            out _,
            out string halfBadge);

        _halfBadge = halfBadge;
        _hasAddedTime = hasAdded;
        if (regSeconds != _cachedRegSeconds)
        {
            _cachedRegSeconds = regSeconds;
            _mainClockText = MatchDisplayClock.FormatMmSs(regSeconds);
        }

        if (hasAdded)
        {
            if (addedSeconds != _cachedAddedSeconds)
            {
                _cachedAddedSeconds = addedSeconds;
                _addedClockText = $"+{MatchDisplayClock.FormatMmSs(addedSeconds)}";
            }
        }
        else
        {
            _cachedAddedSeconds = -1;
            _addedClockText = string.Empty;
        }

        // Count red cards per team without allocations.
        int homeReds = 0;
        int awayReds = 0;
        if (allPlayers is not null)
        {
            for (int i = 0; i < allPlayers.Count; i++)
            {
                FootballerState p = allPlayers[i];
                if (!p.IsSentOff) continue;
                if (p.Team == TeamId.Home) homeReds++;
                else awayReds++;
            }
        }
        _homeRedCards = homeReds;
        _awayRedCards = awayReds;

        // Cache goal scorer string & minute only when a new goal occurs.
        int totalScore = _homeScore + _awayScore;
        int scorerId = goalScorer?.Id ?? -1;
        if (_phase == MatchPhase.GoalScored && (totalScore != _lastGoalTotalScore || scorerId != _lastGoalScorerId))
        {
            _lastGoalTotalScore = totalScore;
            _lastGoalScorerId = scorerId;
            _goalMinuteLabel = MatchDisplayClock.FormatMatchMinute(rules.MatchClockSeconds, _halfDurationSeconds, _period, _phase);
            _scorerLabel = goalScorer is not null
                ? $"{FormatShirt(goalScorer.ShirtNumber)} {ResolvePlayerDisplayName(goalScorer)}"
                : string.Empty;
        }
        else if (_phase != MatchPhase.GoalScored)
        {
            _lastGoalScorerId = -1;
        }

        _humanControlActive = humanControlActive && human is { IsSpectatorMode: false };
        _canTakeSetPiece = _humanControlActive && human is { LastCanTakeSetPiece: true };
        _isHumanSetPieceTaker = _humanControlActive && human is { IsInSetPieceControlMode: true };
        _setPieceCurve01 = _isHumanSetPieceTaker && human is not null ? human.SetPieceCurve01 : 0f;
        _setPieceTakerLabel = setPieceTaker is not null
            ? $"{FormatShirt(setPieceTaker.ShirtNumber)} {ResolvePlayerDisplayName(setPieceTaker)}"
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
                            ? "TRIVELA / SHIELD"
                            : string.Empty;

        _hasActiveCard = active is not null;
        if (active is not null)
        {
            string activeTag = _humanControlActive
                ? "YOU"
                : activeIsBallCarrier ? "POSSESSION" : "ACTIVE";
            _activeCard = new CardView(
                active.Team,
                active.ShirtNumber,
                ResolvePlayerDisplayName(active),
                DescribePositionCode(active),
                activeTag,
                active.Stamina01,
                active.MaxStamina01);
        }

        _hasFocusCard = focus is not null;
        if (focus is not null)
        {
            string focusTag = focusIsBallCarrier
                ? "POSSESSION"
                : focus.Team != active?.Team ? "OPPONENT" : "TEAMMATE";
            _focusCard = new CardView(
                focus.Team,
                focus.ShirtNumber,
                ResolvePlayerDisplayName(focus),
                DescribePositionCode(focus),
                focusTag,
                focus.Stamina01,
                focus.MaxStamina01);
        }

        PopulateStoppagePromptItems();
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (_displayFont is null || _panelStyle is null) return;

        Vector2 viewport = Size;
        if (viewport.X < 320f || viewport.Y < 200f) return;

        float scale = Math.Clamp(GameSettings.HudScale, 0.75f, 1.35f);
        float margin = MathF.Round(BaseEdgeMargin * scale);

        DrawScorebug(new Vector2(margin, margin), scale);

        float cardW = MathF.Round(BaseCardWidth * scale);
        float cardH = MathF.Round(BaseCardHeight * scale);
        float cardY = MathF.Round(viewport.Y - margin - cardH);

        if (_hasActiveCard)
        {
            Rect2 leftRect = new(margin, cardY, cardW, cardH);
            LastLeftCardRect = leftRect;
            DrawPlayerCard(leftRect, in _activeCard, mirror: false, showPowerBar: _humanControlActive, scale);
        }
        else
        {
            LastLeftCardRect = default;
        }

        if (_hasFocusCard)
        {
            Rect2 rightRect = new(MathF.Round(viewport.X - margin - cardW), cardY, cardW, cardH);
            LastRightCardRect = rightRect;
            DrawPlayerCard(rightRect, in _focusCard, mirror: true, showPowerBar: false, scale);
        }
        else
        {
            LastRightCardRect = default;
        }

        DrawMatchBanner(viewport, scale);
        DrawStoppageOverlay(viewport, cardY, scale);
        DrawStatusPill(viewport, scale);
        DrawBroadcastWipe(viewport);
    }

    // ---------------------------------------------------------------------------------------------
    // 1. Broadcast Scorebug (Top-Left)
    // ---------------------------------------------------------------------------------------------

    private void DrawScorebug(Vector2 topLeft, float scale)
    {
        float h = MathF.Round(BaseScoreboardHeight * scale);
        float barW = MathF.Max(3f, MathF.Round(3.5f * scale));
        float crestSize = MathF.Round(18f * scale);
        float codeFontSize = MathF.Round(12f * scale);
        float scoreFontSize = MathF.Round(16f * scale);
        float clockFontSize = MathF.Round(14f * scale);
        float badgeFontSize = MathF.Round(9f * scale);
        float gap = MathF.Round(5f * scale);
        float scoreBoxW = MathF.Round(24f * scale);
        float scoreBoxH = MathF.Round(24f * scale);
        float dashW = MathF.Round(10f * scale);

        float codeW = MathF.Round(30f * scale);
        float homeSectionW = barW + gap + crestSize + gap * 0.6f + codeW + gap * 0.5f;
        float awaySectionW = gap * 0.5f + codeW + gap * 0.6f + crestSize + gap + barW;
        float scoreSectionW = scoreBoxW * 2f + dashW;
        float clockSectionW = MathF.Round(84f * scale);
        float mainW = MathF.Round(homeSectionW + scoreSectionW + awaySectionW + clockSectionW + gap);

        Rect2 board = new(topLeft, new Vector2(mainW, h));
        DrawStyleBox(_panelStyle, board);
        DrawTopBevel(board);

        float x = board.Position.X;
        float y = board.Position.Y;
        float cy = y + h * 0.5f;

        // Home kit stripe
        DrawRect(new Rect2(x + 1f, y + 1f, barW, h - 2f), _homePrimary);
        x += barW + gap;

        // Home mini crest
        if (_homeCrestSmall is not null)
        {
            DrawTextureRect(_homeCrestSmall, new Rect2(x, cy - crestSize * 0.5f, crestSize, crestSize), tile: false);
        }
        x += crestSize + gap * 0.7f;

        // Home 3-letter code + red-card pips underneath
        float codeCenterY = _homeRedCards > 0 ? cy - 2.5f * scale : cy;
        DrawTextCenteredAt(_displaySemiBold, _homeShortCode, new Vector2(x + codeW * 0.5f, codeCenterY), (int)codeFontSize, UiPalette.TextPrimary);
        if (_homeRedCards > 0)
        {
            DrawRedCardPips(x + codeW * 0.5f, y + h - 7f * scale, _homeRedCards, scale);
        }
        x += codeW + gap * 0.5f;

        // Home score box
        Rect2 homeScoreRect = new(x, cy - scoreBoxH * 0.5f, scoreBoxW, scoreBoxH);
        DrawStyleBox(_scoreBoxStyle, homeScoreRect);
        DrawTextCenteredAt(_displayTabular, FormatScore(_homeScore), homeScoreRect.GetCenter(), (int)scoreFontSize, UiPalette.TextPrimary);
        x += scoreBoxW;

        // Dash separator
        DrawTextCenteredAt(_displayFont, "–", new Vector2(x + dashW * 0.5f, cy), (int)(12f * scale), UiPalette.TextMuted);
        x += dashW;

        // Away score box
        Rect2 awayScoreRect = new(x, cy - scoreBoxH * 0.5f, scoreBoxW, scoreBoxH);
        DrawStyleBox(_scoreBoxStyle, awayScoreRect);
        DrawTextCenteredAt(_displayTabular, FormatScore(_awayScore), awayScoreRect.GetCenter(), (int)scoreFontSize, UiPalette.TextPrimary);
        x += scoreBoxW + gap * 0.5f;

        // Away 3-letter code + red-card pips underneath
        float awayCodeCenterY = _awayRedCards > 0 ? cy - 2.5f * scale : cy;
        DrawTextCenteredAt(_displaySemiBold, _awayShortCode, new Vector2(x + codeW * 0.5f, awayCodeCenterY), (int)codeFontSize, UiPalette.TextPrimary);
        if (_awayRedCards > 0)
        {
            DrawRedCardPips(x + codeW * 0.5f, y + h - 7f * scale, _awayRedCards, scale);
        }
        x += codeW + gap * 0.6f;

        // Away mini crest
        if (_awayCrestSmall is not null)
        {
            DrawTextureRect(_awayCrestSmall, new Rect2(x, cy - crestSize * 0.5f, crestSize, crestSize), tile: false);
        }
        x += crestSize + gap;

        // Away kit stripe
        DrawRect(new Rect2(x, y + 1f, barW, h - 2f), _awayPrimary);
        x += barW + gap * 0.5f;

        // Vertical divider before clock compartment
        DrawRect(new Rect2(x, y + 5f * scale, 1f, h - 10f * scale), UiPalette.BorderStrong);
        x += gap * 0.7f;

        // Clock compartment: Half Pill + Tabular MM:SS
        float pillW = MathF.Round(24f * scale);
        float pillH = MathF.Round(15f * scale);
        Rect2 halfPill = new(x, cy - pillH * 0.5f, pillW, pillH);
        _pillStyle.BgColor = _phase is MatchPhase.HalfTime or MatchPhase.FullTime
            ? UiPalette.WithAlpha(UiPalette.AccentGold, 0.22f)
            : UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.16f);
        _pillStyle.BorderColor = _phase is MatchPhase.HalfTime or MatchPhase.FullTime
            ? UiPalette.AccentGold
            : UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.55f);
        DrawStyleBox(_pillStyle, halfPill);
        Color badgeColor = _phase is MatchPhase.HalfTime or MatchPhase.FullTime
            ? UiPalette.AccentGold
            : UiPalette.AccentPrimary;
        DrawTextCenteredAt(_bodySemiBold, _halfBadge, halfPill.GetCenter(), (int)badgeFontSize, badgeColor);

        float clockCenterX = halfPill.End.X + (board.End.X - halfPill.End.X) * 0.5f;
        DrawTextCenteredAt(_displayTabular, _mainClockText, new Vector2(clockCenterX, cy), (int)clockFontSize, UiPalette.TextPrimary);

        Rect2 totalRect = board;

        // Slim Added-Time pill sliding out to the right of the clock during stoppage time.
        if (_hasAddedTime && _addedClockText.Length > 0)
        {
            float addedW = MathF.Round(46f * scale);
            Rect2 addedRect = new(board.End.X + MathF.Round(4f * scale), y + MathF.Round(4f * scale), addedW, h - MathF.Round(8f * scale));
            _pillStyle.BgColor = AddedTimeFill;
            _pillStyle.BorderColor = UiPalette.AccentPrimary;
            DrawStyleBox(_pillStyle, addedRect);
            DrawTextCenteredAt(_displayTabular, _addedClockText, addedRect.GetCenter(), (int)MathF.Round(11f * scale), UiPalette.AccentPrimary);
            totalRect = board.Merge(addedRect);
        }

        LastScorebugRect = totalRect;
    }

    private void DrawRedCardPips(float centerX, float y, int count, float scale)
    {
        int clamped = Math.Min(count, 4);
        float pipW = MathF.Max(3f, MathF.Round(4f * scale));
        float pipH = MathF.Max(5f, MathF.Round(6f * scale));
        float pipGap = MathF.Max(2f, MathF.Round(2.5f * scale));
        float totalW = clamped * pipW + (clamped - 1) * pipGap;
        float startX = centerX - totalW * 0.5f;

        for (int i = 0; i < clamped; i++)
        {
            DrawRect(new Rect2(startX + i * (pipW + pipGap), y, pipW, pipH), UiPalette.SemanticDanger);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 2. Upgraded Bottom Player Cards
    // ---------------------------------------------------------------------------------------------

    private void DrawPlayerCard(Rect2 card, in CardView view, bool mirror, bool showPowerBar, float scale)
    {
        DrawStyleBox(_panelStyle, card);
        DrawTopBevel(card);

        Color clubAccent = view.Team == TeamId.Home ? _homePrimary : _awayPrimary;
        float stripW = MathF.Max(3f, MathF.Round(4f * scale));

        // Club colour vertical accent strip on the outer edge.
        Rect2 accentStrip = mirror
            ? new Rect2(card.End.X - 1f - stripW, card.Position.Y + 1f, stripW, card.Size.Y - 2f)
            : new Rect2(card.Position.X + 1f, card.Position.Y + 1f, stripW, card.Size.Y - 2f);
        DrawRect(accentStrip, clubAccent);

        // Dedicated horizontal power charge bar integrated along the top edge of the human player card.
        float contentTopOffset = 0f;
        if (showPowerBar)
        {
            float powerH = MathF.Round(4f * scale);
            float powerX = card.Position.X + stripW + 1f;
            float powerW = card.Size.X - stripW - 2f;
            Rect2 powerTrack = new(powerX, card.Position.Y + 1f, powerW, powerH);
            DrawStyleBox(_trackStyle, powerTrack);

            if (_charging && _chargedPower01 > 0.01f)
            {
                float fillW = MathF.Round(powerW * _chargedPower01);
                Color powerColor = _chargedPower01 < 0.60f
                    ? PowerLow.Lerp(PowerMid, _chargedPower01 / 0.60f)
                    : _chargedPower01 < 0.85f
                        ? PowerMid
                        : PowerMid.Lerp(PowerOvercharge, (_chargedPower01 - 0.85f) / 0.15f);
                _fillStyle.BgColor = powerColor;
                DrawStyleBox(_fillStyle, new Rect2(powerX, card.Position.Y + 1f, fillW, powerH));
            }

            contentTopOffset = powerH + 1f * scale;

            // Active modifier pill above the left card when held.
            if (!string.IsNullOrEmpty(_modifierBadge))
            {
                int modFont = (int)MathF.Round(9f * scale);
                float textW = _bodySemiBold.GetStringSize(_modifierBadge, HorizontalAlignment.Left, -1f, modFont).X;
                float pillW = MathF.Round(textW + 14f * scale);
                float pillH = MathF.Round(17f * scale);
                Rect2 modRect = new(card.Position.X, card.Position.Y - pillH - MathF.Round(4f * scale), pillW, pillH);
                _pillStyle.BgColor = UiPalette.WithAlpha(UiPalette.SurfaceSolid, 0.94f);
                _pillStyle.BorderColor = UiPalette.AccentGold;
                DrawStyleBox(_pillStyle, modRect);
                DrawTextCenteredAt(_bodySemiBold, _modifierBadge, modRect.GetCenter(), modFont, UiPalette.AccentGold);
            }
        }

        // Shirt number badge.
        float badgeSize = MathF.Round(30f * scale);
        float padH = MathF.Round(8f * scale);
        float badgeY = card.Position.Y + contentTopOffset + (card.Size.Y - contentTopOffset - badgeSize) * 0.5f;
        float badgeX = mirror
            ? card.End.X - stripW - padH - badgeSize
            : card.Position.X + stripW + padH;
        Rect2 badgeRect = new(badgeX, badgeY, badgeSize, badgeSize);
        DrawStyleBox(_elevatedStyle, badgeRect);
        DrawTextCenteredAt(
            _displayFont,
            FormatShirt(view.ShirtNumber),
            badgeRect.GetCenter(),
            (int)MathF.Round(14f * scale),
            UiPalette.TextPrimary);

        // Text & stamina column bounds.
        float innerLeft = mirror ? card.Position.X + padH : badgeRect.End.X + MathF.Round(8f * scale);
        float innerRight = mirror ? badgeRect.Position.X - MathF.Round(8f * scale) : card.End.X - padH;
        float innerWidth = MathF.Max(40f, innerRight - innerLeft);

        float topRowY = card.Position.Y + contentTopOffset + MathF.Round(5f * scale);
        int nameFont = (int)MathF.Round(12f * scale);
        int tagFont = (int)MathF.Round(9f * scale);

        // Position pill + Player surname on row 1.
        float posPillW = MathF.Round(24f * scale);
        float posPillH = MathF.Round(14f * scale);
        Rect2 posPill = mirror
            ? new Rect2(innerRight - posPillW, topRowY + 1f * scale, posPillW, posPillH)
            : new Rect2(innerLeft, topRowY + 1f * scale, posPillW, posPillH);
        _pillStyle.BgColor = UiPalette.WithAlpha(clubAccent, 0.22f);
        _pillStyle.BorderColor = UiPalette.WithAlpha(clubAccent, 0.70f);
        DrawStyleBox(_pillStyle, posPill);
        DrawTextCenteredAt(_bodySemiBold, view.PositionCode, posPill.GetCenter(), (int)MathF.Round(8f * scale), UiPalette.TextPrimary);

        if (mirror)
        {
            DrawTextRight(_displaySemiBold, view.DisplayName, new Vector2(posPill.Position.X - 5f * scale, topRowY), nameFont, UiPalette.TextPrimary);
        }
        else
        {
            DrawText(_displaySemiBold, view.DisplayName, new Vector2(posPill.End.X + 5f * scale, topRowY), nameFont, UiPalette.TextPrimary);
        }

        // Row 2: Tag (YOU / POSSESSION / OPPONENT) + Tabular Stamina %.
        float midRowY = topRowY + MathF.Round(15f * scale);
        float stamina01 = Mathf.Clamp(view.Stamina01, 0f, 1f);
        int staminaPct = Mathf.Clamp(Mathf.RoundToInt(stamina01 * 100f), 0, 100);
        Color staminaColor = stamina01 > 0.60f
            ? UiPalette.SemanticGood
            : stamina01 > 0.30f
                ? UiPalette.SemanticWarn
                : UiPalette.SemanticDanger;
        Color tagColor = view.Tag == "YOU" ? UiPalette.AccentPrimary : UiPalette.TextSecondary;

        if (mirror)
        {
            DrawTextRight(_bodySemiBold, view.Tag, new Vector2(innerRight, midRowY), tagFont, tagColor);
            DrawText(_bodyTabular, PercentStrings[staminaPct], new Vector2(innerLeft, midRowY), tagFont, staminaColor);
        }
        else
        {
            DrawText(_bodySemiBold, view.Tag, new Vector2(innerLeft, midRowY), tagFont, tagColor);
            DrawTextRight(_bodyTabular, PercentStrings[staminaPct], new Vector2(innerRight, midRowY), tagFont, staminaColor);
        }

        // Row 3: Sleek 4.5px FIFA-style two-tier stamina bar:
        // dark track = permanently lost fatigue, translucent white = recoverable headroom up to MaxStamina01,
        // active color = current short-term sprint energy (Stamina01).
        float maxStamina01 = Mathf.Clamp(view.MaxStamina01, stamina01, 1f);
        float barH = MathF.Max(3f, MathF.Round(4.5f * scale));
        float barY = card.End.Y - MathF.Round(6f * scale) - barH;
        Rect2 barRect = new(innerLeft, barY, innerWidth, barH);
        DrawStyleBox(_trackStyle, barRect);

        float maxFillW = MathF.Round(innerWidth * maxStamina01);
        if (maxFillW >= 1f)
        {
            _fillStyle.BgColor = new Color(0.85f, 0.89f, 0.94f, 0.30f);
            Rect2 maxRect = mirror
                ? new Rect2(barRect.End.X - maxFillW, barRect.Position.Y, maxFillW, barH)
                : new Rect2(barRect.Position.X, barRect.Position.Y, maxFillW, barH);
            DrawStyleBox(_fillStyle, maxRect);
        }

        float staminaFillW = MathF.Round(innerWidth * stamina01);
        if (staminaFillW >= 1f)
        {
            _fillStyle.BgColor = staminaColor;
            Rect2 fillRect = mirror
                ? new Rect2(barRect.End.X - staminaFillW, barRect.Position.Y, staminaFillW, barH)
                : new Rect2(barRect.Position.X, barRect.Position.Y, staminaFillW, barH);
            DrawStyleBox(_fillStyle, fillRect);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 3. Half-Time / Full-Time Broadcast Banners
    // ---------------------------------------------------------------------------------------------

    private void DrawMatchBanner(Vector2 viewport, float scale)
    {
        if (_phase is not (MatchPhase.FullTime or MatchPhase.HalfTime)) return;

        bool isFullTime = _phase == MatchPhase.FullTime;
        if (isFullTime && SuppressFullTimeBanner) return;
        string title = isFullTime ? "FULL TIME" : "HALF TIME";
        string scoreText = $"{_homeShortCode}  {FormatScore(_homeScore)}  –  {FormatScore(_awayScore)}  {_awayShortCode}";

        float bannerW = MathF.Round(360f * scale);
        float bannerH = MathF.Round((isFullTime ? 114f : 86f) * scale);
        Rect2 rect = new(
            MathF.Round((viewport.X - bannerW) * 0.5f),
            MathF.Round((viewport.Y - bannerH) * 0.5f),
            bannerW,
            bannerH);

        DrawStyleBox(_panelStyle, rect);
        DrawTopBevel(rect);
        DrawRect(new Rect2(rect.Position.X + 1f, rect.Position.Y + 1f, rect.Size.X - 2f, MathF.Round(3f * scale)), UiPalette.AccentPrimary);

        // Home & Away crests flanking the title/score.
        float crestSize = MathF.Round(34f * scale);
        float crestY = rect.Position.Y + MathF.Round(18f * scale);
        if (_homeCrestBanner is not null)
        {
            DrawTextureRect(_homeCrestBanner, new Rect2(rect.Position.X + MathF.Round(18f * scale), crestY, crestSize, crestSize), tile: false);
        }
        if (_awayCrestBanner is not null)
        {
            DrawTextureRect(_awayCrestBanner, new Rect2(rect.End.X - MathF.Round(18f * scale) - crestSize, crestY, crestSize, crestSize), tile: false);
        }

        DrawTextCentered(_displayFont, title, new Vector2(rect.Position.X, rect.Position.Y + MathF.Round(14f * scale)), bannerW, (int)MathF.Round(26f * scale), UiPalette.TextPrimary);
        DrawTextCentered(_displayTabular, scoreText, new Vector2(rect.Position.X, rect.Position.Y + MathF.Round(48f * scale)), bannerW, (int)MathF.Round(18f * scale), UiPalette.TextSecondary);

        if (isFullTime)
        {
            // Dynamic device-aware glyph prompt (never hardcoded "ESC · MAIN MENU").
            DrawSingleGlyphHintCentered(
                InputPromptGlyph.Pause,
                "Continue",
                new Vector2(rect.Position.X + bannerW * 0.5f, rect.End.Y - MathF.Round(18f * scale)),
                scale);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 4. GOAL! Banner, Set-Piece Top-Center Pill & Device-Aware Prompt Bar Above Radar
    // ---------------------------------------------------------------------------------------------

    private void DrawStoppageOverlay(Vector2 viewport, float cardY, float scale)
    {
        if (_phase is MatchPhase.FullTime or MatchPhase.HalfTime)
        {
            LastPromptRect = default;
            return;
        }

        if (_stoppageSubPhase == StoppageSubPhase.None)
        {
            LastPromptRect = default;
            return;
        }

        if (_phase == MatchPhase.GoalScored)
        {
            DrawGoalBanner(viewport, scale);
        }
        else
        {
            DrawSetPieceBanner(viewport, scale);
        }

        DrawDynamicPromptBar(viewport, cardY, scale);
    }

    private void DrawGoalBanner(Vector2 viewport, float scale)
    {
        TeamId scoringTeam = _scoringTeam ?? (_restartTeam == TeamId.Home ? TeamId.Away : TeamId.Home);
        bool isHome = scoringTeam == TeamId.Home;
        Color clubColor = isHome ? _homePrimary : _awayPrimary;
        Texture2D? crest = isHome ? _homeCrestBanner : _awayCrestBanner;

        float bannerW = MathF.Round(390f * scale);
        float bannerH = MathF.Round(66f * scale);
        float topY = MathF.Round(BaseEdgeMargin * scale);
        Rect2 rect = new(MathF.Round((viewport.X - bannerW) * 0.5f), topY, bannerW, bannerH);

        DrawStyleBox(_panelStyle, rect);
        DrawTopBevel(rect);

        // Club-colored left diagonal wipe + top accent stripe.
        float wipeW = MathF.Round(76f * scale);
        DrawRect(new Rect2(rect.Position.X + 1f, rect.Position.Y + 1f, wipeW, bannerH - 2f), UiPalette.WithAlpha(clubColor, 0.28f));
        DrawRect(new Rect2(rect.Position.X + 1f, rect.Position.Y + 1f, MathF.Round(5f * scale), bannerH - 2f), clubColor);
        DrawRect(new Rect2(rect.Position.X + 1f, rect.Position.Y + 1f, bannerW - 2f, MathF.Round(3f * scale)), clubColor);

        float crestSize = MathF.Round(40f * scale);
        if (crest is not null)
        {
            DrawTextureRect(
                crest,
                new Rect2(rect.Position.X + MathF.Round(18f * scale), rect.Position.Y + (bannerH - crestSize) * 0.5f, crestSize, crestSize),
                tile: false);
        }

        float textX = rect.Position.X + wipeW + MathF.Round(12f * scale);
        DrawText(_displayFont, "GOAL!", new Vector2(textX, rect.Position.Y + MathF.Round(8f * scale)), (int)MathF.Round(24f * scale), UiPalette.TextPrimary);

        // Minute pill next to GOAL!
        if (!string.IsNullOrEmpty(_goalMinuteLabel))
        {
            int minFont = (int)MathF.Round(13f * scale);
            float pillW = MathF.Round(44f * scale);
            float pillH = MathF.Round(20f * scale);
            Rect2 minPill = new(textX + MathF.Round(64f * scale), rect.Position.Y + MathF.Round(11f * scale), pillW, pillH);
            _pillStyle.BgColor = UiPalette.WithAlpha(clubColor, 0.28f);
            _pillStyle.BorderColor = clubColor;
            DrawStyleBox(_pillStyle, minPill);
            DrawTextCenteredAt(_displayTabular, _goalMinuteLabel, minPill.GetCenter(), minFont, UiPalette.TextPrimary);
        }

        // Scorer name on row 2
        if (!string.IsNullOrEmpty(_scorerLabel))
        {
            DrawText(_bodySemiBold, _scorerLabel, new Vector2(textX, rect.Position.Y + MathF.Round(39f * scale)), (int)MathF.Round(12f * scale), UiPalette.TextSecondary);
        }

        // Updated scoreline on the right side of the banner
        string scoreline = $"{_homeShortCode} {FormatScore(_homeScore)}–{FormatScore(_awayScore)} {_awayShortCode}";
        DrawTextRight(_displayTabular, scoreline, new Vector2(rect.End.X - MathF.Round(14f * scale), rect.Position.Y + MathF.Round(12f * scale)), (int)MathF.Round(16f * scale), UiPalette.TextPrimary);
    }

    private void DrawSetPieceBanner(Vector2 viewport, float scale)
    {
        string title = _activeRestart switch
        {
            RestartKind.CornerKick => "CORNER KICK",
            RestartKind.ThrowIn => "THROW-IN",
            RestartKind.FreeKick => "FREE KICK",
            RestartKind.IndirectFreeKick => _activeRestartIsOffside ? "OFFSIDE · INDIRECT FREE KICK" : "INDIRECT FREE KICK",
            RestartKind.PenaltyKick => "PENALTY KICK",
            RestartKind.GoalKick => "GOAL KICK",
            RestartKind.Kickoff => "KICK-OFF",
            _ => PhaseLabel(_phase)
        };

        bool isHome = _restartTeam == TeamId.Home;
        Color accent = isHome ? _homePrimary : _awayPrimary;
        Texture2D? crest = isHome ? _homeCrestSmall : _awayCrestSmall;
        string clubCode = isHome ? _homeShortCode : _awayShortCode;
        string subtitle = string.IsNullOrEmpty(_setPieceTakerLabel)
            ? clubCode
            : $"{clubCode}  ·  {_setPieceTakerLabel}";

        int titleFont = (int)MathF.Round(16f * scale);
        int subFont = (int)MathF.Round(11f * scale);
        float titleW = _displayFont.GetStringSize(title, HorizontalAlignment.Left, -1f, titleFont).X;
        float subW = _bodySemiBold.GetStringSize(subtitle, HorizontalAlignment.Left, -1f, subFont).X;
        float crestSize = MathF.Round(24f * scale);
        float bannerW = MathF.Round(MathF.Max(236f * scale, MathF.Max(titleW, subW) + crestSize + 44f * scale));
        float bannerH = MathF.Round(46f * scale);

        Rect2 rect = new(
            MathF.Round((viewport.X - bannerW) * 0.5f),
            MathF.Round(BaseEdgeMargin * scale),
            bannerW,
            bannerH);

        DrawStyleBox(_panelStyle, rect);
        DrawTopBevel(rect);
        DrawRect(new Rect2(rect.Position.X + 1f, rect.Position.Y + 1f, bannerW - 2f, MathF.Round(3f * scale)), accent);

        if (crest is not null)
        {
            DrawTextureRect(
                crest,
                new Rect2(rect.Position.X + MathF.Round(12f * scale), rect.Position.Y + (bannerH - crestSize) * 0.5f + 1f, crestSize, crestSize),
                tile: false);
        }

        float textLeft = rect.Position.X + crestSize + MathF.Round(20f * scale);
        float textW = rect.End.X - textLeft - MathF.Round(12f * scale);
        DrawTextCentered(_displayFont, title, new Vector2(textLeft, rect.Position.Y + MathF.Round(7f * scale)), textW, titleFont, UiPalette.TextPrimary);
        DrawTextCentered(_bodySemiBold, subtitle, new Vector2(textLeft, rect.Position.Y + MathF.Round(26f * scale)), textW, subFont, UiPalette.TextSecondary);
    }

    private void DrawStatusPill(Vector2 viewport, float scale)
    {
        string? label = _statusToastRemainingSeconds > 0f && !string.IsNullOrEmpty(_statusToastText)
            ? _statusToastText
            : SubRequestedActive
                ? "SUB REQUESTED — NEXT STOPPAGE"
                : null;
        if (string.IsNullOrEmpty(label)) return;

        int fontSize = (int)MathF.Round(11f * scale);
        float textW = _displayFont.GetStringSize(label, HorizontalAlignment.Left, -1f, fontSize).X;
        float padX = MathF.Round(16f * scale);
        float pillW = MathF.Round(MathF.Max(190f * scale, textW + padX * 2f));
        float pillH = MathF.Round(28f * scale);

        float topY = _stoppageSubPhase != StoppageSubPhase.None
            ? MathF.Round((BaseEdgeMargin + 54f) * scale)
            : MathF.Round(BaseEdgeMargin * scale);

        Rect2 rect = new(
            MathF.Round((viewport.X - pillW) * 0.5f),
            topY,
            pillW,
            pillH);

        DrawStyleBox(_panelStyle, rect);
        DrawTopBevel(rect);
        DrawRect(
            new Rect2(rect.Position.X + 1f, rect.Position.Y + 1f, pillW - 2f, MathF.Round(2.5f * scale)),
            UiPalette.SemanticWarn);
        DrawTextCentered(
            _displayFont,
            label,
            new Vector2(rect.Position.X, rect.Position.Y + MathF.Round(7f * scale)),
            pillW,
            fontSize,
            UiPalette.TextPrimary);
    }

    private void DrawDynamicPromptBar(Vector2 viewport, float cardY, float scale)
    {
        if (_promptCount <= 0)
        {
            LastPromptRect = default;
            return;
        }

        InputDeviceFamily device = InputDeviceTracker.ActiveDevice;
        int labelFont = (int)MathF.Round(11f * scale);
        float glyphH = MathF.Round(18f * scale);
        float itemGap = MathF.Round(14f * scale);
        float glyphTextGap = MathF.Round(6f * scale);
        float padH = MathF.Round(14f * scale);
        float pillH = MathF.Round(28f * scale);

        // Measure total width without allocations.
        float contentW = 0f;
        for (int i = 0; i < _promptCount; i++)
        {
            Texture2D glyphTex = UiIcons.GetPrompt(_promptItems[i].Glyph, device);
            Vector2 glyphSize = UiIcons.ComputePromptDisplaySize(glyphTex, glyphH);
            float labelW = _bodySemiBold.GetStringSize(_promptItems[i].Label, HorizontalAlignment.Left, -1f, labelFont).X;
            contentW += glyphSize.X + glyphTextGap + labelW;
            if (i < _promptCount - 1) contentW += itemGap;
        }

        float pillW = MathF.Round(contentW + padH * 2f);
        float anchorBottomY = GameSettings.ShowPitchRadar
            ? PitchRadarControl.ComputeRadarRect(viewport, scale).Position.Y - MathF.Round(8f * scale)
            : cardY - MathF.Round(8f * scale);

        Rect2 rect = new(
            MathF.Round((viewport.X - pillW) * 0.5f),
            MathF.Round(anchorBottomY - pillH),
            pillW,
            pillH);

        LastPromptRect = rect;
        DrawStyleBox(_panelStyle, rect);
        DrawTopBevel(rect);

        float x = rect.Position.X + padH;
        float cy = rect.Position.Y + pillH * 0.5f;
        for (int i = 0; i < _promptCount; i++)
        {
            Texture2D glyphTex = UiIcons.GetPrompt(_promptItems[i].Glyph, device);
            Vector2 glyphSize = UiIcons.ComputePromptDisplaySize(glyphTex, glyphH);
            DrawTextureRect(glyphTex, new Rect2(x, cy - glyphSize.Y * 0.5f, glyphSize.X, glyphSize.Y), tile: false);
            x += glyphSize.X + glyphTextGap;

            float ascent = _bodySemiBold.GetAscent(labelFont);
            float descent = _bodySemiBold.GetDescent(labelFont);
            float baselineY = cy + (ascent - descent) * 0.5f;
            DrawString(_bodySemiBold, new Vector2(x, baselineY), _promptItems[i].Label, HorizontalAlignment.Left, -1f, labelFont, UiPalette.TextPrimary);
            x += _bodySemiBold.GetStringSize(_promptItems[i].Label, HorizontalAlignment.Left, -1f, labelFont).X + itemGap;
        }
    }

    private void PopulateStoppagePromptItems()
    {
        _promptCount = 0;
        if (_stoppageSubPhase == StoppageSubPhase.None || _phase is MatchPhase.HalfTime or MatchPhase.FullTime)
        {
            return;
        }

        if (!_humanControlActive)
        {
            if (_canSkipStoppage) AddPrompt(InputPromptGlyph.Accept, "Skip");
            return;
        }

        if (_stoppageSubPhase is StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog)
        {
            if (_canSkipStoppage) AddPrompt(InputPromptGlyph.Accept, "Skip");
            if (_canTakeSetPiece) AddPrompt(InputPromptGlyph.Tab, "Take Set Piece");
            return;
        }

        if (_stoppageSubPhase == StoppageSubPhase.Ready)
        {
            if (_isHumanSetPieceTaker)
            {
                switch (_activeRestart)
                {
                    case RestartKind.CornerKick:
                        AddPrompt(InputPromptGlyph.Secondary, "Whipped");
                        AddPrompt(InputPromptGlyph.Accept, "Short");
                        AddPrompt(InputPromptGlyph.TabPrev, "Curve");
                        AddPrompt(InputPromptGlyph.Cancel, "Camera");
                        break;
                    case RestartKind.FreeKick:
                        AddPrompt(InputPromptGlyph.Secondary, "Strike");
                        AddPrompt(InputPromptGlyph.Accept, "Short");
                        AddPrompt(InputPromptGlyph.TabPrev, "Curve");
                        AddPrompt(InputPromptGlyph.Cancel, "Camera");
                        break;
                    case RestartKind.IndirectFreeKick:
                        AddPrompt(InputPromptGlyph.Secondary, "Delivery");
                        AddPrompt(InputPromptGlyph.Accept, "Layoff");
                        AddPrompt(InputPromptGlyph.TabPrev, "Curve");
                        break;
                    case RestartKind.PenaltyKick:
                        AddPrompt(InputPromptGlyph.Secondary, "Strike");
                        AddPrompt(InputPromptGlyph.TriggerRight, "Finesse");
                        AddPrompt(InputPromptGlyph.TriggerLeft, "Chip");
                        AddPrompt(InputPromptGlyph.Cancel, "Camera");
                        break;
                    case RestartKind.ThrowIn:
                        AddPrompt(InputPromptGlyph.Accept, "Short Throw");
                        AddPrompt(InputPromptGlyph.Secondary, "Long Throw");
                        break;
                    case RestartKind.GoalKick:
                        AddPrompt(InputPromptGlyph.Accept, "Short");
                        AddPrompt(InputPromptGlyph.Secondary, "Long Kick");
                        break;
                    case RestartKind.Kickoff:
                        AddPrompt(InputPromptGlyph.Accept, "Start Play");
                        break;
                }
            }
            else if (_activeRestart is RestartKind.CornerKick or RestartKind.ThrowIn or RestartKind.FreeKick or RestartKind.IndirectFreeKick)
            {
                AddPrompt(InputPromptGlyph.Accept, "Call for Delivery");
            }
        }
    }

    private void AddPrompt(InputPromptGlyph glyph, string label)
    {
        if (_promptCount >= _promptItems.Length) return;
        _promptItems[_promptCount++] = new PromptItem { Glyph = glyph, Label = label };
    }

    private void DrawSingleGlyphHintCentered(InputPromptGlyph glyph, string label, Vector2 center, float scale)
    {
        InputDeviceFamily device = InputDeviceTracker.ActiveDevice;
        int font = (int)MathF.Round(11f * scale);
        float glyphH = MathF.Round(18f * scale);
        float gap = MathF.Round(6f * scale);

        Texture2D tex = UiIcons.GetPrompt(glyph, device);
        Vector2 glyphSize = UiIcons.ComputePromptDisplaySize(tex, glyphH);
        float textW = _bodySemiBold.GetStringSize(label, HorizontalAlignment.Left, -1f, font).X;
        float totalW = glyphSize.X + gap + textW;
        float startX = center.X - totalW * 0.5f;

        DrawTextureRect(tex, new Rect2(startX, center.Y - glyphSize.Y * 0.5f, glyphSize.X, glyphSize.Y), tile: false);
        float ascent = _bodySemiBold.GetAscent(font);
        float descent = _bodySemiBold.GetDescent(font);
        float baselineY = center.Y + (ascent - descent) * 0.5f;
        DrawString(_bodySemiBold, new Vector2(startX + glyphSize.X + gap, baselineY), label, HorizontalAlignment.Left, -1f, font, UiPalette.TextSecondary);
    }

    private void DrawBroadcastWipe(Vector2 viewport)
    {
        if (_wipeTimer <= 0f || _wipeDuration <= 0f) return;
        float progress = 1f - Mathf.Clamp(_wipeTimer / _wipeDuration, 0f, 1f);
        float alpha = Mathf.Sin(progress * Mathf.Pi) * 0.88f;
        DrawRect(new Rect2(Vector2.Zero, viewport), new Color(0.02f, 0.03f, 0.05f, alpha));
    }

    // ---------------------------------------------------------------------------------------------
    // Drawing & formatting helpers
    // ---------------------------------------------------------------------------------------------

    private void DrawTopBevel(Rect2 rect)
    {
        DrawLine(
            new Vector2(rect.Position.X + 1f, rect.Position.Y + 1f),
            new Vector2(rect.End.X - 1f, rect.Position.Y + 1f),
            TopBevel,
            1f);
    }

    private void DrawText(Font font, string text, Vector2 topLeft, int fontSize, Color color) =>
        DrawString(font, new Vector2(topLeft.X, topLeft.Y + font.GetAscent(fontSize)), text,
            HorizontalAlignment.Left, -1f, fontSize, color);

    private void DrawTextRight(Font font, string text, Vector2 topRight, int fontSize, Color color)
    {
        float width = font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
        DrawString(font, new Vector2(topRight.X - width, topRight.Y + font.GetAscent(fontSize)), text,
            HorizontalAlignment.Left, -1f, fontSize, color);
    }

    private void DrawTextCentered(Font font, string text, Vector2 topLeft, float width, int fontSize, Color color)
    {
        float textWidth = font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
        float x = topLeft.X + (width - textWidth) * 0.5f;
        DrawString(font, new Vector2(x, topLeft.Y + font.GetAscent(fontSize)), text,
            HorizontalAlignment.Left, -1f, fontSize, color);
    }

    private void DrawTextCenteredAt(Font font, string text, Vector2 centre, int fontSize, Color color)
    {
        float textWidth = font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
        float x = centre.X - textWidth * 0.5f;
        float ascent = font.GetAscent(fontSize);
        float descent = font.GetDescent(fontSize);
        float baselineY = centre.Y + (ascent - descent) * 0.5f;
        DrawString(font, new Vector2(x, baselineY), text, HorizontalAlignment.Left, -1f, fontSize, color);
    }

    private void RefreshCrestTextures(int homeClubId, int awayClubId)
    {
        _homeCrestSmall = homeClubId > QuickMatchWorld.GenericClubId
            ? ClubCrestGenerator.GetCrest(homeClubId, _homeName, _homeShortCode, _homePrimary, _homeSecondary, 24)
            : ClubCrestGenerator.GetGenericCrest(isAway: false, requestedSize: 24);
        _awayCrestSmall = awayClubId > QuickMatchWorld.GenericClubId
            ? ClubCrestGenerator.GetCrest(awayClubId, _awayName, _awayShortCode, _awayPrimary, _awaySecondary, 24)
            : ClubCrestGenerator.GetGenericCrest(isAway: true, requestedSize: 24);

        _homeCrestBanner = homeClubId > QuickMatchWorld.GenericClubId
            ? ClubCrestGenerator.GetCrest(homeClubId, _homeName, _homeShortCode, _homePrimary, _homeSecondary, 40)
            : ClubCrestGenerator.GetGenericCrest(isAway: false, requestedSize: 40);
        _awayCrestBanner = awayClubId > QuickMatchWorld.GenericClubId
            ? ClubCrestGenerator.GetCrest(awayClubId, _awayName, _awayShortCode, _awayPrimary, _awaySecondary, 40)
            : ClubCrestGenerator.GetGenericCrest(isAway: true, requestedSize: 40);
    }

    private string ResolvePlayerDisplayName(FootballerState player)
    {
        if (_playerSurnames is not null && _playerSurnames.TryGetValue(player.Id, out string? surname) && !string.IsNullOrWhiteSpace(surname))
        {
            return surname;
        }

        return DescribeRoleLabel(player);
    }

    private static string FormatScore(int score) =>
        (uint)score < (uint)ScoreStrings.Length ? ScoreStrings[score] : score.ToString();

    private static string FormatShirt(int shirt) =>
        (uint)shirt < (uint)ShirtStrings.Length ? ShirtStrings[shirt] : $"#{shirt}";

    private static string DeriveShortCode(string name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        string trimmed = name.Trim().ToUpperInvariant();
        return trimmed.Length <= 3 ? trimmed : trimmed[..3];
    }

    private static StyleBoxFlat MakeHudBox(Color bg, Color border, int borderW, int radius)
    {
        var box = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border
        };
        box.SetBorderWidthAll(borderW);
        box.SetCornerRadiusAll(radius);
        return box;
    }

    private static string[] BuildRangeStrings(int min, int max, string prefix, string suffix)
    {
        var arr = new string[max - min + 1];
        for (int i = min; i <= max; i++)
        {
            arr[i - min] = $"{prefix}{i}{suffix}";
        }
        return arr;
    }

    private static string PhaseLabel(MatchPhase phase) => phase switch
    {
        MatchPhase.PreKickoff => "KICK-OFF",
        MatchPhase.FirstHalf => "1ST HALF",
        MatchPhase.HalfTime => "HALF TIME",
        MatchPhase.SecondHalf => "2ND HALF",
        MatchPhase.FullTime => "FULL TIME",
        MatchPhase.GoalScored => "GOAL",
        MatchPhase.ThrowIn => "THROW-IN",
        MatchPhase.GoalKick => "GOAL KICK",
        MatchPhase.CornerKick => "CORNER",
        MatchPhase.FreeKick => "FREE KICK",
        MatchPhase.PenaltyKick => "PENALTY",
        _ => "LIVE"
    };

    private static string DescribePositionCode(FootballerState player) => player.Role switch
    {
        TacticalRole.Goalkeeper => "GK",
        TacticalRole.CenterBack => "CB",
        TacticalRole.FullBack => player.ShirtNumber == 3 ? "LB" : player.ShirtNumber == 2 ? "RB" : "FB",
        TacticalRole.DefensiveMidfielder => "CDM",
        TacticalRole.CentralMidfielder => "CM",
        TacticalRole.Winger => player.ShirtNumber == 11 ? "LW" : player.ShirtNumber == 7 ? "RW" : "WG",
        TacticalRole.Striker => "ST",
        _ => "PL"
    };

    private static string DescribeRoleLabel(FootballerState player) => player.Role switch
    {
        TacticalRole.Goalkeeper => "GOALKEEPER",
        TacticalRole.CenterBack => "CENTRE-BACK",
        TacticalRole.FullBack => player.ShirtNumber == 3 ? "LEFT-BACK" : player.ShirtNumber == 2 ? "RIGHT-BACK" : "FULL-BACK",
        TacticalRole.DefensiveMidfielder => "DEF. MID",
        TacticalRole.CentralMidfielder => "MIDFIELDER",
        TacticalRole.Winger => player.ShirtNumber == 11 ? "LEFT WINGER" : player.ShirtNumber == 7 ? "RIGHT WINGER" : "WINGER",
        TacticalRole.Striker => "STRIKER",
        _ => "PLAYER"
    };

    private readonly record struct CardView(
        TeamId Team,
        int ShirtNumber,
        string DisplayName,
        string PositionCode,
        string Tag,
        float Stamina01,
        float MaxStamina01);
}
