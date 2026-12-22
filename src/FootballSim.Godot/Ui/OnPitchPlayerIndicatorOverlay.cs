using System;
using System.Collections.Generic;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// FIFA / EA FC-style screen-space on-pitch player indicators projected from the 3D broadcast camera:
/// <list type="bullet">
///   <item><b>Controlled Human Player:</b> emerald inverted triangle cursor above the head, compact surname tag,
///   micro stamina bar, overhead power charge bar + modifier tag while charging, and an edge-of-screen
///   directional indicator if the player moves off-camera.</item>
///   <item><b>Ball Carrier (AI / Opponent / Spectator):</b> smaller club-tinted overhead triangle + compact
///   surname tag so the active ball carrier is immediately identifiable on the pitch.</item>
/// </list>
/// Zero LINQ and zero per-frame heap allocations in <see cref="_Draw"/>.
/// </summary>
public sealed partial class OnPitchPlayerIndicatorOverlay : Control
{
    private const float HeadOffsetY = 2.35f;
    private const float EdgeClampMargin = 34f;

    private static readonly Color PowerLow = new(0.20f, 0.88f, 0.66f, 1f);
    private static readonly Color PowerMid = UiPalette.SemanticWarn;
    private static readonly Color PowerOvercharge = UiPalette.SemanticDanger;
    private static readonly Color DarkOutline = new(0.02f, 0.03f, 0.06f, 0.92f);
    private static readonly Color TrackFill = new(0.03f, 0.05f, 0.09f, 0.84f);

    private readonly Vector2[] _triScratch = new Vector2[3];
    private readonly Vector2[] _triOutlineScratch = new Vector2[4];

    private Font _nameFont = null!;
    private Font _badgeFont = null!;
    private StyleBoxFlat _pillStyle = null!;
    private StyleBoxFlat _trackStyle = null!;
    private StyleBoxFlat _fillStyle = null!;

    private Color _homeColor = UiPalette.GenericHomePrimary;
    private Color _awayColor = UiPalette.GenericAwayPrimary;
    private IReadOnlyDictionary<int, string>? _playerSurnames;

    private bool _visibleInPhase;

    // Human player indicator state
    private bool _hasHuman;
    private Vector2 _humanScreenPos;
    private bool _humanBehindCamera;
    private bool _humanOffScreen;
    private string _humanName = string.Empty;
    private string _humanPosCode = string.Empty;
    private float _humanStamina01 = 1f;
    private float _humanMaxStamina01 = 1f;
    private bool _humanCharging;
    private float _humanPower01;
    private string _humanModifier = string.Empty;

    // Ball carrier / pass receiver / loose-ball contester indicator state (when different from human)
    private bool _hasCarrier;
    private bool _carrierHasBallControl;
    private Vector2 _carrierScreenPos;
    private bool _carrierIsHome;
    private string _carrierName = string.Empty;
    private string _carrierPosCode = string.Empty;

    /// <summary>True when a human overhead/edge indicator is currently active.</summary>
    public bool HasHumanIndicator => _visibleInPhase && _hasHuman;

    /// <summary>True when a ball-carrier overhead indicator is currently active.</summary>
    public bool HasCarrierIndicator => _visibleInPhase && _hasCarrier;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _nameFont = UiTheme.DisplaySemiBold;
        _badgeFont = UiTheme.BodySemiBold;

        _pillStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceSolid, 0.80f),
            BorderColor = UiPalette.BorderSubtle
        };
        _pillStyle.SetBorderWidthAll(1);
        _pillStyle.SetCornerRadiusAll(UiPalette.RadiusSm);

        _trackStyle = new StyleBoxFlat
        {
            BgColor = TrackFill,
            BorderColor = DarkOutline
        };
        _trackStyle.SetBorderWidthAll(1);
        _trackStyle.SetCornerRadiusAll(1);

        _fillStyle = new StyleBoxFlat
        {
            BgColor = PowerLow
        };
        _fillStyle.SetCornerRadiusAll(1);
    }

    public void SetTeamColors(Color homePrimary, Color awayPrimary)
    {
        _homeColor = EnsureBrightIndicator(homePrimary);
        _awayColor = EnsureBrightIndicator(awayPrimary);
    }

    public void SetPlayerSurnames(IReadOnlyDictionary<int, string>? surnames)
    {
        _playerSurnames = surnames;
    }

    /// <summary>
    /// Updates screen-space projections for the controlled human player and current ball carrier /
    /// pass receiver / nearest loose-ball contester.
    /// </summary>
    public void Refresh(
        Camera3D? camera,
        MatchPhase phase,
        FootballerState? humanPlayer,
        HumanInputController? humanController,
        bool humanControlActive,
        FootballerState? ballFocusPlayer,
        bool ballFocusHasControl,
        float interpolationAlpha)
    {
        _visibleInPhase = camera is not null && phase is not (MatchPhase.HalfTime or MatchPhase.FullTime);
        if (!_visibleInPhase || camera is null)
        {
            _hasHuman = false;
            _hasCarrier = false;
            QueueRedraw();
            return;
        }

        Vector2 viewport = Size;
        if (viewport.X < 320f || viewport.Y < 200f)
        {
            _hasHuman = false;
            _hasCarrier = false;
            return;
        }

        float alpha = Math.Clamp(interpolationAlpha, 0f, 1f);

        // 1. Controlled human player
        if (humanControlActive && humanPlayer is { IsActiveOnPitch: true })
        {
            Vector3 worldHead = InterpolatedHeadPosition(humanPlayer, alpha);
            _humanBehindCamera = camera.IsPositionBehind(worldHead);
            Vector2 projected = camera.UnprojectPosition(worldHead);
            if (_humanBehindCamera)
            {
                // Mirror across viewport centre when behind camera so edge arrow points accurately.
                projected = viewport - projected;
            }

            _humanOffScreen = _humanBehindCamera ||
                projected.X < EdgeClampMargin || projected.X > viewport.X - EdgeClampMargin ||
                projected.Y < EdgeClampMargin || projected.Y > viewport.Y - EdgeClampMargin;
            _humanScreenPos = projected;
            _humanName = ResolveName(humanPlayer);
            _humanPosCode = DescribePositionCode(humanPlayer);
            _humanStamina01 = Math.Clamp(humanPlayer.Stamina01, 0f, 1f);
            _humanMaxStamina01 = Math.Clamp(humanPlayer.MaxStamina01, _humanStamina01, 1f);
            _humanCharging = humanController is { ChargingIntent: not KickIntentType.None };
            _humanPower01 = _humanCharging && humanController is not null
                ? Math.Clamp(humanController.ChargedPower01, 0f, 1f)
                : 0f;
            _humanModifier = humanController is null ? string.Empty
                : humanController.TriggerModifierHeld ? "LOB"
                : humanController.ChipShotHeld ? "CHIP"
                : humanController.FinesseModifierHeld ? "FINESSE"
                : humanController.ShieldHeld ? "TRIVELA"
                : string.Empty;
            _hasHuman = true;
        }
        else
        {
            _hasHuman = false;
        }

        // 2. Ball carrier / pass receiver / loose-ball contester (only when different from human)
        if (ballFocusPlayer is { IsActiveOnPitch: true } && (!(_hasHuman && humanPlayer is not null && ballFocusPlayer.Id == humanPlayer.Id)))
        {
            Vector3 worldHead = InterpolatedHeadPosition(ballFocusPlayer, alpha);
            if (!camera.IsPositionBehind(worldHead))
            {
                Vector2 projected = camera.UnprojectPosition(worldHead);
                bool onScreen = projected.X >= 24f && projected.X <= viewport.X - 24f &&
                                projected.Y >= 24f && projected.Y <= viewport.Y - 24f;
                if (onScreen)
                {
                    _carrierScreenPos = projected;
                    _carrierIsHome = ballFocusPlayer.Team == TeamId.Home;
                    _carrierName = ResolveName(ballFocusPlayer);
                    _carrierPosCode = DescribePositionCode(ballFocusPlayer);
                    _carrierHasBallControl = ballFocusHasControl;
                    _hasCarrier = true;
                }
                else
                {
                    _hasCarrier = false;
                }
            }
            else
            {
                _hasCarrier = false;
            }
        }
        else
        {
            _hasCarrier = false;
        }

        QueueRedraw();
    }

    public override void _Draw()
    {
        if (!_visibleInPhase || _nameFont is null) return;

        float scale = Math.Clamp(GameSettings.HudScale, 0.75f, 1.35f);

        if (_hasCarrier)
        {
            DrawCarrierIndicator(scale);
        }

        if (_hasHuman)
        {
            if (_humanOffScreen)
            {
                DrawHumanOffScreenArrow(scale);
            }
            else
            {
                DrawHumanIndicator(scale);
            }
        }
    }

    private void DrawHumanIndicator(float scale)
    {
        Vector2 tip = _humanScreenPos;
        float triHalfW = MathF.Round(5.5f * scale);
        float triH = MathF.Round(7f * scale);

        // Inverted emerald triangle pointing directly down at the player's head.
        DrawInvertedTriangle(tip, triHalfW, triH, UiPalette.AccentPrimary);

        float cursorTopY = tip.Y - triH - MathF.Round(3f * scale);

        // Subtle overhead FIFA-style two-tier stamina micro-bar right above the triangle.
        float stamW = MathF.Round(30f * scale);
        float stamH = MathF.Max(2f, MathF.Round(2.5f * scale));
        Rect2 stamTrack = new(MathF.Round(tip.X - stamW * 0.5f), MathF.Round(cursorTopY - stamH), stamW, stamH);
        DrawRect(stamTrack, TrackFill);
        float stamMaxW = MathF.Round(stamW * _humanMaxStamina01);
        if (stamMaxW >= 1f)
        {
            DrawRect(new Rect2(stamTrack.Position.X, stamTrack.Position.Y, stamMaxW, stamH), new Color(0.85f, 0.89f, 0.94f, 0.32f));
        }
        Color stamColor = _humanStamina01 > 0.60f
            ? UiPalette.SemanticGood
            : _humanStamina01 > 0.30f
                ? UiPalette.SemanticWarn
                : UiPalette.SemanticDanger;
        float stamFillW = MathF.Round(stamW * _humanStamina01);
        if (stamFillW >= 1f)
        {
            DrawRect(new Rect2(stamTrack.Position.X, stamTrack.Position.Y, stamFillW, stamH), stamColor);
        }

        float stackTopY = stamTrack.Position.Y - MathF.Round(3f * scale);

        // Overhead FIFA power bar (only visible while charging a kick/pass).
        if (_humanCharging)
        {
            float pBarW = MathF.Round(42f * scale);
            float pBarH = MathF.Round(5f * scale);
            Rect2 pTrack = new(MathF.Round(tip.X - pBarW * 0.5f), MathF.Round(stackTopY - pBarH), pBarW, pBarH);
            DrawStyleBox(_trackStyle, pTrack);

            if (_humanPower01 > 0.01f)
            {
                float fillW = MathF.Round((pBarW - 2f) * _humanPower01);
                Color pColor = _humanPower01 < 0.60f
                    ? PowerLow.Lerp(PowerMid, _humanPower01 / 0.60f)
                    : _humanPower01 < 0.85f
                        ? PowerMid
                        : PowerMid.Lerp(PowerOvercharge, (_humanPower01 - 0.85f) / 0.15f);
                _fillStyle.BgColor = pColor;
                DrawStyleBox(_fillStyle, new Rect2(pTrack.Position.X + 1f, pTrack.Position.Y + 1f, fillW, pBarH - 2f));
            }

            if (!string.IsNullOrEmpty(_humanModifier))
            {
                int modFont = (int)MathF.Round(8f * scale);
                float modTextW = _badgeFont.GetStringSize(_humanModifier, HorizontalAlignment.Left, -1f, modFont).X;
                float modPillW = MathF.Round(modTextW + 8f * scale);
                float modPillH = MathF.Round(13f * scale);
                Rect2 modRect = new(pTrack.End.X + MathF.Round(4f * scale), pTrack.Position.Y - MathF.Round(4f * scale), modPillW, modPillH);
                _pillStyle.BorderColor = UiPalette.AccentGold;
                DrawStyleBox(_pillStyle, modRect);
                DrawCenteredText(_badgeFont, _humanModifier, modRect.GetCenter(), modFont, UiPalette.AccentGold);
            }

            stackTopY = pTrack.Position.Y - MathF.Round(3f * scale);
        }

        // Compact floating [POS] SURNAME tag above the stack.
        if (!string.IsNullOrEmpty(_humanName))
        {
            DrawNamePill(_humanPosCode, _humanName, new Vector2(tip.X, stackTopY), UiPalette.AccentPrimary, scale);
        }
    }

    private void DrawHumanOffScreenArrow(float scale)
    {
        Vector2 viewport = Size;
        Vector2 centre = viewport * 0.5f;
        Vector2 dir = (_humanScreenPos - centre).Normalized();
        if (dir.LengthSquared() < 1e-4f) dir = Vector2.Right;

        float halfW = viewport.X * 0.5f - EdgeClampMargin;
        float halfH = viewport.Y * 0.5f - EdgeClampMargin;
        float tx = MathF.Abs(dir.X) > 1e-4f ? halfW / MathF.Abs(dir.X) : float.MaxValue;
        float ty = MathF.Abs(dir.Y) > 1e-4f ? halfH / MathF.Abs(dir.Y) : float.MaxValue;
        Vector2 edgePos = centre + dir * MathF.Min(tx, ty);

        Vector2 perp = new(-dir.Y, dir.X);
        float len = MathF.Round(9f * scale);
        float wing = MathF.Round(6f * scale);

        _triScratch[0] = edgePos + dir * len;
        _triScratch[1] = edgePos - dir * (len * 0.4f) + perp * wing;
        _triScratch[2] = edgePos - dir * (len * 0.4f) - perp * wing;
        DrawColoredPolygon(_triScratch, UiPalette.AccentPrimary);

        _triOutlineScratch[0] = _triScratch[0];
        _triOutlineScratch[1] = _triScratch[1];
        _triOutlineScratch[2] = _triScratch[2];
        _triOutlineScratch[3] = _triScratch[0];
        DrawPolyline(_triOutlineScratch, DarkOutline, 1.3f, antialiased: true);
    }

    private void DrawCarrierIndicator(float scale)
    {
        Vector2 tip = _carrierScreenPos;
        Color accent = _carrierIsHome ? _homeColor : _awayColor;
        float triHalfW = MathF.Round(4.5f * scale);
        float triH = MathF.Round(5.5f * scale);

        // Solid triangle when controlling the ball; hollow/translucent triangle when receiving a pass or contesting a loose ball.
        if (_carrierHasBallControl)
        {
            DrawInvertedTriangle(tip, triHalfW, triH, accent);
        }
        else
        {
            DrawInvertedTriangle(tip, triHalfW, triH, UiPalette.WithAlpha(accent, 0.30f), accent);
        }

        if (!string.IsNullOrEmpty(_carrierName))
        {
            DrawNamePill(_carrierPosCode, _carrierName, new Vector2(tip.X, tip.Y - triH - MathF.Round(3f * scale)), accent, scale);
        }
    }

    private void DrawNamePill(string posCode, string name, Vector2 bottomCenter, Color borderAccent, float scale)
    {
        int nameFontSize = (int)MathF.Round(9.5f * scale);
        int posFontSize = (int)MathF.Round(7.5f * scale);
        float padH = MathF.Round(5f * scale);
        float posGap = MathF.Round(4f * scale);
        float pillH = MathF.Round(15f * scale);

        bool hasPos = !string.IsNullOrEmpty(posCode);
        float posBadgeW = hasPos ? MathF.Round(_badgeFont.GetStringSize(posCode, HorizontalAlignment.Left, -1f, posFontSize).X + 6f * scale) : 0f;
        float nameW = _nameFont.GetStringSize(name, HorizontalAlignment.Left, -1f, nameFontSize).X;
        float pillW = MathF.Round(padH * 2f + nameW + (hasPos ? posBadgeW + posGap : 0f));

        Rect2 rect = new(
            MathF.Round(bottomCenter.X - pillW * 0.5f),
            MathF.Round(bottomCenter.Y - pillH),
            pillW,
            pillH);

        _pillStyle.BorderColor = UiPalette.WithAlpha(borderAccent, 0.72f);
        DrawStyleBox(_pillStyle, rect);

        float x = rect.Position.X + padH;
        float cy = rect.Position.Y + pillH * 0.5f;

        if (hasPos)
        {
            float posH = MathF.Round(11f * scale);
            Rect2 posRect = new(x, MathF.Round(cy - posH * 0.5f), posBadgeW, posH);
            DrawRect(posRect, UiPalette.WithAlpha(borderAccent, 0.28f));
            DrawCenteredText(_badgeFont, posCode, posRect.GetCenter(), posFontSize, UiPalette.TextPrimary);
            x += posBadgeW + posGap;
        }

        float ascent = _nameFont.GetAscent(nameFontSize);
        float descent = _nameFont.GetDescent(nameFontSize);
        float baselineY = cy + (ascent - descent) * 0.5f;
        DrawString(_nameFont, new Vector2(x, baselineY), name, HorizontalAlignment.Left, -1f, nameFontSize, UiPalette.TextPrimary);
    }

    private void DrawInvertedTriangle(Vector2 tip, float halfW, float height, Color fill, Color? outlineColor = null)
    {
        _triScratch[0] = tip;
        _triScratch[1] = new Vector2(tip.X - halfW, tip.Y - height);
        _triScratch[2] = new Vector2(tip.X + halfW, tip.Y - height);
        DrawColoredPolygon(_triScratch, fill);

        _triOutlineScratch[0] = _triScratch[0];
        _triOutlineScratch[1] = _triScratch[1];
        _triOutlineScratch[2] = _triScratch[2];
        _triOutlineScratch[3] = _triScratch[0];
        DrawPolyline(_triOutlineScratch, outlineColor ?? DarkOutline, 1.3f, antialiased: true);
    }

    private void DrawCenteredText(Font font, string text, Vector2 centre, int fontSize, Color color)
    {
        float textWidth = font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
        float x = centre.X - textWidth * 0.5f;
        float ascent = font.GetAscent(fontSize);
        float descent = font.GetDescent(fontSize);
        float baselineY = centre.Y + (ascent - descent) * 0.5f;
        DrawString(font, new Vector2(x, baselineY), text, HorizontalAlignment.Left, -1f, fontSize, color);
    }

    private string ResolveName(FootballerState player)
    {
        if (_playerSurnames is not null &&
            _playerSurnames.TryGetValue(player.Id, out string? surname) &&
            !string.IsNullOrWhiteSpace(surname))
        {
            return surname;
        }

        return $"#{player.ShirtNumber}";
    }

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

    private static Vector3 InterpolatedHeadPosition(FootballerState player, float alpha)
    {
        float x = player.PreviousPosition.X + (player.Position.X - player.PreviousPosition.X) * alpha;
        float y = player.PreviousPosition.Y + (player.Position.Y - player.PreviousPosition.Y) * alpha;
        float z = player.PreviousPosition.Z + (player.Position.Z - player.PreviousPosition.Z) * alpha;
        return new Vector3(x, y + HeadOffsetY, z);
    }

    private static Color EnsureBrightIndicator(Color c)
    {
        float lum = UiPalette.RelativeLuminance(c);
        return lum < 0.14f ? c.Lerp(UiPalette.TextPrimary, 0.40f) : new Color(c.R, c.G, c.B, 1f);
    }
}
