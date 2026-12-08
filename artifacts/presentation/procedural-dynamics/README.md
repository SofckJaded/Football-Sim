# Procedural model dynamics — verification evidence (2026-11-26)

Delivered feature: `docs/PROCEDURAL_MODEL_DYNAMICS_PLAN.md` phases **P0–P6** (implementation notes in §10 of that
document). Engine: Godot `4.7.2.stable.mono.official.ed1daf0bf`, Vulkan 1.4, Forward+, AMD Radeon RX 7800 XT.
Project: `src/FootballSim.Godot`, scenes `res://MainMatchScene.tscn` / `res://FreeTrainingScene.tscn`.

All files here are UTF-8 text captured from the real application and test run (per `AGENTS.md` §2.2).

## What the evidence covers

| File | What it proves |
| :--- | :--- |
| `match-run.txt` | The 11v11 match scene boots and runs 900 frames with the articulated rigs and every dynamics stage live (no engine, script or Godot error lines). |
| `training-run.txt` | The free-training scene boots and runs 600 frames on the shared rig/factory path (the duplicated flat-mesh builder is gone). |
| `match-fps-2560x1440.txt` | Frame budget at 2560×1440: 922–1112 FPS (median 1099) versus the 2026-11-23 pre-grass baseline of 801–1241 FPS (median 1140) — presentation cost is inside run-to-run variance, so the 144 FPS budget is untouched. |
| `player-dynamics-tests.txt` | The 41 new presentation-physics tests (spring stability / NaN / pause / teleport / determinism + plan-spec behaviour gates for locomotion, kicks, headers, jumping, tackles, stumbles, keeper dives, keeper touches and head scanning). |
| `full-suite.txt` | The complete test suite after the change: **1417/1417 passed**, including all 1376 pre-existing simulation tests unchanged — the determinism/behaviour proof that the visual layer cannot affect the simulation. |

## Reproduce

```powershell
dotnet build FootballSimulation.sln -c Debug
dotnet test tests\FootballSim.Tests\FootballSim.Tests.csproj --nologo

& "C:\Games\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe" `
  --path C:\Games\geminiball\src\FootballSim.Godot --scene res://MainMatchScene.tscn `
  --resolution 1280x720 --windowed --disable-vsync --quit-after 900
```

Notes:

- These numbers are only comparable with other runs of the same build. The change is presentation-only, so
  `SimulationVersion` was deliberately not bumped (no simulation behaviour changed, as proven by the suite).
- The ground shadow, human ring and facing tick are parented to the rig root, which stays on the Y=0 plane, so
  they remain flat on the grass while a player is airborne.
- First visual-review feedback (2026-11-26) was applied and re-verified: the animated floating boots are off by default (the original rigid leg cylinder is kept — rigid legs plus independently swinging feet looked out of place), and every body lean/bank is halved through one BodyLeanScale so a full sprint reads ~9 deg instead of ~16 deg. Both are gated by tests and both remain style/tuning presets.
- Second review round (2026-11-26) also fixed the keeper get-up blend short-circuit, centralised teleport/reset state for every stage (a reset while diving no longer replays a get-up), per-contact keeper event de-duplication, head-pitch composition/scaling, per-hand anti-phase arm swing and the shoulder-bump sign convention; each has a dedicated gate in the presentation test file.
- Keeper dives were additionally previewed with a temporary pose-preview scene (built, captured, then deleted;
  no such file is part of the repository). The three height tiers were confirmed to leave the keeper's torso
  just above the turf instead of clipping through it.
