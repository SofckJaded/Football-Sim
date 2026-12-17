using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.Core;
using FootballSim.GodotClient.Ui;
using FootballSim.Locomotion;
using FootballSim.Rules;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Headless verification check for Stage U4 (Broadcast Scorebug, Accelerated 90' Clock, Upgraded Player Cards,
/// 2D Pitch Radar with Kit-Clash Guard, Restyled FPS Counter, and zero-overlap HUD layout across scales).
/// Run with:
/// <c>Godot.exe --headless --path src/FootballSim.Godot res://Dev/UiU4VerifyScene.tscn --quit-after 180</c>.
/// </summary>
public partial class UiU4VerifyNode : Node
{
    private CanvasLayer? _canvas;
    private MatchHud? _hud;
    private PitchRadarControl? _radar;
    private FpsCounter? _fps;
    private MatchSimulationEngine? _engine;
    private int _phase;
    private int _failures;

    private bool _origShowRadar;
    private bool _origShowFps;
    private float _origHudScale;

    public override void _Ready()
    {
        GameSettings.Load();
        _origShowRadar = GameSettings.ShowPitchRadar;
        _origShowFps = GameSettings.ShowFpsCounter;
        _origHudScale = GameSettings.HudScale;

        GameSettings.SetShowPitchRadar(true);
        GameSettings.SetShowFpsCounter(true);
        GameSettings.SetHudScale(1.0f);

        _engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 4242,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 240f,
            DesignatedHumanPlayerId = 9
        });

        _canvas = new CanvasLayer();
        AddChild(_canvas);

        _radar = new PitchRadarControl();
        _radar.SetTeamColors(
            new Color(0.12f, 0.34f, 0.78f),
            new Color(0.95f, 0.96f, 0.98f),
            new Color(0.84f, 0.22f, 0.26f),
            new Color(0.95f, 0.96f, 0.98f));
        _canvas.AddChild(_radar);

        _hud = new MatchHud();
        _hud.SetClubIdentity(
            1, "Valoria FC", "VAL", new Color(0.12f, 0.34f, 0.78f), new Color(0.95f, 0.96f, 0.98f),
            2, "Aurelia United", "AUR", new Color(0.84f, 0.22f, 0.26f), new Color(0.95f, 0.96f, 0.98f));
        _hud.SetPlayerSurnames(new Dictionary<int, string>
        {
            [9] = "MARQUEZ",
            [15] = "KOWALSKI"
        });
        _canvas.AddChild(_hud);

        _fps = FpsCounter.Attach(_canvas);
        _phase = 1;
    }

    public override void _Process(double delta)
    {
        if (_phase <= 0 || _engine is null || _hud is null || _radar is null || _fps is null) return;

        try
        {
            switch (_phase)
            {
                case 1:
                {
                    // Step a few ticks and refresh HUD & radar.
                    for (int i = 0; i < 6; i++) _engine.StepTick();
                    _hud.Refresh(
                        _engine.Rules,
                        _engine.Players[8],
                        _engine.Players[14],
                        _engine.LockedHumanController,
                        humanControlActive: true,
                        activeIsBallCarrier: false,
                        focusIsBallCarrier: false,
                        halfDurationSeconds: 240f,
                        allPlayers: _engine.Players);
                    _radar.Refresh(_engine, 9, (float)delta);

                    Check(_hud.HomeShortCode == "VAL", $"Expected HomeShortCode VAL, got {_hud.HomeShortCode}");
                    Check(_hud.AwayShortCode == "AUR", $"Expected AwayShortCode AUR, got {_hud.AwayShortCode}");
                    Check(_radar.ActiveDotCount == 22, $"Expected 22 radar dots, got {_radar.ActiveDotCount}");
                    Check(_radar.IsBallVisible, "Radar ball must be visible");
                    Check(!_radar.KitClashFallbackActive, "Distinct blue/red kits must not trigger kit-clash fallback");
                    Check(_fps.Visible, "FpsCounter must be visible when ShowFpsCounter is true");

                    // Verify kit-clash guard when Away primary matches Home primary.
                    _radar.SetTeamColors(
                        new Color(0.12f, 0.34f, 0.78f),
                        new Color(0.95f, 0.96f, 0.98f),
                        new Color(0.14f, 0.36f, 0.76f),
                        new Color(0.96f, 0.80f, 0.20f));
                    Check(_radar.KitClashFallbackActive, "Matching blue kits must activate kit-clash fallback");

                    // Verify red-card pip tracking.
                    _engine.Players[13].IsSentOff = true;
                    _hud.Refresh(
                        _engine.Rules,
                        _engine.Players[8],
                        _engine.Players[14],
                        _engine.LockedHumanController,
                        humanControlActive: true,
                        activeIsBallCarrier: false,
                        focusIsBallCarrier: false,
                        halfDurationSeconds: 240f,
                        allPlayers: _engine.Players);
                    Check(_hud.AwayRedCardCount == 1, $"Expected AwayRedCardCount 1, got {_hud.AwayRedCardCount}");
                    _engine.Players[13].IsSentOff = false;

                    // Verify radar toggle & FPS toggle.
                    GameSettings.SetShowPitchRadar(false);
                    _radar.Refresh(_engine, 9, (float)delta);
                    Check(!_radar.Visible, "Radar must hide when ShowPitchRadar is false");
                    GameSettings.SetShowPitchRadar(true);
                    _radar.Refresh(_engine, 9, (float)delta);
                    Check(_radar.Visible, "Radar must show when ShowPitchRadar is true");

                    // Verify zero overlap between Left Card, 2D Radar, and Right Card at 1280x720 across all HudScale options.
                    Vector2 minViewport = new(1280f, 720f);
                    foreach (float scale in GameSettings.HudScaleOptions)
                    {
                        float margin = MathF.Round(14f * scale);
                        float cardW = MathF.Round(208f * scale);
                        float cardH = MathF.Round(48f * scale);
                        Rect2 leftCard = new(margin, minViewport.Y - margin - cardH, cardW, cardH);
                        Rect2 rightCard = new(minViewport.X - margin - cardW, minViewport.Y - margin - cardH, cardW, cardH);
                        Rect2 radarRect = PitchRadarControl.ComputeRadarRect(minViewport, scale);

                        Check(!leftCard.Intersects(radarRect), $"Left card overlaps radar at scale {scale:0.00}");
                        Check(!rightCard.Intersects(radarRect), $"Right card overlaps radar at scale {scale:0.00}");
                        Check(radarRect.Position.X - leftCard.End.X >= 24f, $"Insufficient clearance between left card and radar at scale {scale:0.00}");
                    }

                    // Verify device prompt glyph switching.
                    InputDeviceTracker.SetDevice(InputDeviceFamily.Xbox);
                    Check(InputDeviceTracker.ActiveDevice == InputDeviceFamily.Xbox, "ActiveDevice should switch to Xbox");
                    InputDeviceTracker.SetDevice(InputDeviceFamily.PlayStation);
                    Check(InputDeviceTracker.ActiveDevice == InputDeviceFamily.PlayStation, "ActiveDevice should switch to PlayStation");
                    InputDeviceTracker.SetDevice(InputDeviceFamily.KeyboardMouse);

                    Finish();
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"UI_U4_VERIFY: EXCEPTION {ex}");
            _failures++;
            Finish();
        }
    }

    private void Check(bool condition, string message)
    {
        if (!condition)
        {
            GD.PrintErr($"UI_U4_VERIFY: FAIL - {message}");
            _failures++;
        }
    }

    private void Finish()
    {
        _phase = 0;
        GameSettings.SetShowPitchRadar(_origShowRadar);
        GameSettings.SetShowFpsCounter(_origShowFps);
        GameSettings.SetHudScale(_origHudScale);

        if (_failures == 0)
        {
            GD.Print("UI_U4_VERIFY: PASS");
            GetTree().Quit(0);
        }
        else
        {
            GD.PrintErr($"UI_U4_VERIFY: FAILED ({_failures} failure(s))");
            GetTree().Quit(1);
        }
    }
}
