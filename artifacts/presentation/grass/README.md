# Pitch presentation (grass) - evidence

Plan: `docs/football-grass.md` (G0-G3 implemented; G4 interaction/wear is a staged follow-up and not shipped).
Engine: Godot `4.7.2.stable.mono.official.ed1daf0bf`, Vulkan 1.4, Forward+, AMD Radeon RX 7800 XT,
Windows. All numbers below are presentation-only: no `src/FootballSim` file and no `SimulationVersion`
value changed, so the whole existing test suite stays green and every replay/headless artifact is
unchanged.

This directory holds the measurements and stills for the plan's exit gates. Each `gN/` folder is one
gate; `README` sections below say what each run proves and the exact command that produced it.

## What changed (one paragraph)

`PitchVisualBuilder` no longer builds ~105 ground boxes (apron + 18 stripe boxes + ~70 marking boxes) and
18 goal meshes. The ground is now **two flush `y = 0.0` meshes**: an inner turf + run-off plane running one
world-space spatial shader (`Pitch/pitch_surface.gdshader`: even-aligned soft mowing bands, quarter-folded
analytic IFAB markings SDF with coverage-preserving AA, static wear, packed procedural detail, macro
variation, per-band blade-tilt sheen with a world-space view term, matte painted lines, analytic ball
contact shadow) and an 8-triangle `400 x 300 m` apron skirt ring (`Pitch/pitch_apron.gdshader`). All
textures are generated procedurally at startup by `PitchTextureFactory` (deterministic, cached per
pitch/tier, no binary art in the repo). Goals are two `MultiMeshInstance3D` draws (all frames; all nets).
Directional shadows moved from the default 100 m / 4 splits to 150 m / 2 splits, the sun moved from -52 to
-36 degrees pitch, and the environment gained a lightweight `ProceduralSkyMaterial` for ambient/reflected
IBL while the visible background stays the solid dark colour. Quality tiers are one shader with uniform
branching (`PitchQuality` / `PitchQualitySettings`), selected by the persisted Settings row
`pitch/detail` (High default).

Draw calls for the whole pitch dressing: **~105 ground + 18 goal meshes -> 4** (2 ground + 2 goal
`MultiMeshInstance3D`).

## Headline numbers (match scene, 2560x1440, vsync off)

| Metric | Pre-grass baseline (2026-11-23) | This build |
| :--- | --: | --: |
| Match median FPS (engine aggregate, 2560x1440) | 1140 (0.88 ms) | 1106-1173 (0.85-0.90 ms) |
| Pitch-only frame, High + SMAA (bench, 1440p) | legacy pitch: 0.531 ms GPU | p50 CPU 0.734 ms, **p50 GPU 0.505 ms**, p95 GPU 0.523 ms |
| Grass increment (ground visible vs hidden) | n/a | **0.374 ms p50 / 0.376 ms p95 GPU** (gate <= 1.2 ms) |
| Pitch dressing draw calls | ~123 (plus ~89 shadow draws) | **4 colour / 5 including the shadow pass** |
| Pitch texture VRAM | n/a | **~5.75 MB** High (1.40 MB Medium, ~0 MB Low) |
| One-time texture generation | n/a | **29.97 ms** cold High (budget 50 ms), 0.28 ms cached |

The match frame was and still is CPU/sim-bound at 1440p, so the surface is free against the 6.94 ms /
144 FPS budget. AA comparison at 1440p: off 0.415 ms, FXAA 0.448, **SMAA 0.505 (shipped)**, TAA 0.776
GPU p50. Full tables, stills and caveats: `g0/`, `g1/`, `g2/`, `g3/`.

## Evidence layout

- `g0/` - bench harness baseline: per-frame p50/p95/p99 + 1% low CPU/GPU at the four pinned camera
  presets (18 / 34 / 65 m / 65 m corner), draw calls, grass-increment A/B (ground visible vs hidden).
  Run: `PitchBenchScene.tscn -- --bench`.
- `g1/` - structural gate: two-mesh ground, even-aligned stripes, markings geometry from
  `PitchDimensions` (incl. penalty/corner arcs), no void bleed / quad-derivative seam / z-fighting, shadow
  and draw-call cleanup, both scenes boot 180 frames.
- `g2/` - realism gate: procedural texture dumps + generation timings + VRAM, three-zoom stills, pan
  stills (shimmer test), ball contact shadow height series, AA A/B matrix, p50/p95/p99 + grass increment.
- `g3/` - quality tiers, resolution matrix, Settings round-trip, both scenes onboarding.

Close-up review (1 m / 0.35 m, a camera height the shipped game does not use) and the frame pacing + FPS
readout evidence live in `g2/README.md` ("Close-up review", "Frame pacing and FPS readout") with stills in
`g2/closeup/` and `fps/`. The shipped game is capped at 120 FPS (`application/run/max_fps`) with vsync off,
and both gameplay scenes show a small top-right FPS/frame-time readout.

Supporting scripts kept with the evidence: `run_perf_matrix.py` (bench matrix driver),
`run_captures.py` (still/pan/AA/tier captures), `write_readmes.py`, `update_docs.py`. Threading note: the
matrix was run once with a clean GPU (no overlapping Godot processes); early overlapping runs were
discarded.

## Commands

```powershell
# Build
dotnet build src\FootballSim.Godot\FootballSim.Godot.csproj --nologo -v q

# Bench (pitch only, no simulation): 20 s sweep, p50/p95/p99 CPU+GPU, draw calls, ground A/B
$g="C:\Games\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64.exe"
& $g --path src\FootballSim.Godot --scene res://PitchBenchScene.tscn --resolution 2560x1440 `
     --position 0,0 --windowed --disable-vsync -- --bench

# Fixed-camera stills from the bench
& $g --path src\FootballSim.Godot --scene res://PitchBenchScene.tscn --resolution 2560x1440 `
     --position 0,0 --windowed --disable-vsync -- --capture --out artifacts\presentation\grass\g2 --prefix turf

# Rendered stills of the shipped scenes (dev-only capture wrapper; no scene or project change)
& $g --path src\FootballSim.Godot --scene res://PitchCaptureScene.tscn --resolution 2560x1440 `
     --position 0,0 --windowed --disable-vsync -- --target res://MainMatchScene.tscn `
     --out artifacts\presentation\grass\g2 --name match65 --zoom 65 --count 1 --warmup 300

# Boot checks (exit 0, Vulkan device, no script errors)
& $g --path src\FootballSim.Godot --scene res://MainMatchScene.tscn --quit-after 180
& $g --path src\FootballSim.Godot --scene res://FreeTrainingScene.tscn --quit-after 180
```

Notes:
- Godot's windowed client area is 2526x1421 for a 2560x1440 request on this machine (same as the
  pre-grass baseline capture), because the window frame is included in the requested size. Stills state
  the actual capture size in their log line.
- The capture wrapper instantiates the shipped scene as a child; it changes no project setting and no
  scene, and is deleted from normal play paths (it is only reachable by naming `res://PitchCaptureScene.tscn`).
- AMD power management at sub-millisecond loads swings frame time 15-25 % between identical runs, so
  repeatability is a sanity bound, not a precision promise; every table below states whether it repeated.
