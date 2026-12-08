# Presentation baseline — pitch/grass work start (2026-11-23)

Engine: Godot `4.7.2.stable.mono.official.ed1daf0bf`, Vulkan 1.4, **Forward+**, AMD Radeon RX 7800 XT.
Project: `src/FootballSim.Godot`, scene `res://MainMatchScene.tscn` (match) / `res://FreeTrainingScene.tscn`.
Display: 2560x1440 primary at 180 Hz. Runs were windowed, **vsync disabled** (`--disable-vsync`), and the
window was **not foreground** during capture (Godot still reported >1000 FPS, so it was not throttled).

These numbers are the *pre-grass* baseline. They answer one question only: how much frame budget exists for a
realistic pitch before the 144 FPS (6.94 ms) target at 2560x1440 is threatened. They are not a visual review.

## Commands

```
"C:\Games\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64.exe" ^
  --path C:\Games\geminiball\src\FootballSim.Godot ^
  --scene res://MainMatchScene.tscn --resolution <W>x<H> --position 0,0 --windowed ^
  --disable-vsync --print-fps --quit-after <frames>
```

Raw stdout for each run is in the sibling `.txt` files; each file repeats its exact command line and the
window probe. `--print-fps` reports one aggregated "Project FPS" per second, so only min/median/max are
available here — no per-frame percentiles (R1 adds a per-frame harness).

## Results

| Scene | Window client | Samples | Min FPS | Median FPS | Max FPS | Median frame |
| :--- | :--- | --: | --: | --: | --: | --: |
| Match, 1280x720 | 1280x720 | 14 | 994 | 1240 | 1308 | 0.81 ms |
| Match, 1920x1080 | 1920x1080 | 16 | 877 | 1062 | 1295 | 0.94 ms |
| Match, 2560x1440 | 2560x1421 | 14 | 801 | 1140 | 1241 | 0.88 ms |
| Training, 2560x1440 | 2560x1421 | 11 | 995 | 1548 | 1634 | 0.65 ms |

Interpretation:

- At 1440p the current match scene costs **~0.88 ms of a 6.94 ms / 144 FPS frame**. Roughly **6 ms of
  headroom** exists at the target resolution before the frame budget is at risk. The frame is CPU/sim-bound
  today, not GPU-bound (720p and 1440p medians differ by less than the sample spread).
- The whole pitch is ~105 separate `MeshInstance3D` boxes (18 stripes + ~70 marking boxes/segments + goals +
  apron), all default shadow-casting; players add ~88 more meshes. Consolidating the pitch is therefore a
  draw-call win independent of any grass shader work.
- These FPS figures are the engine's aggregate counter, not a GPU timing. R1's per-frame harness measures
  real frame-time percentiles (p50/p95/p99 and 1% low) at fixed camera positions so before/after columns are
  comparable.

## Failed experiment (recorded, not used)

`--benchmark --benchmark-file ...` on `MainMatchScene.tscn` wrote only the **startup timing JSON** and then
did not exit; the run was killed after ~180 s. `benchmark-2560x1440.json` is that startup-only output and
must **not** be read as a frame benchmark. `benchmark-run-2560x1440.txt` records the attempt. The plain
`--disable-vsync --print-fps --quit-after` route above is the working procedure.

## Caveats

- Background (non-focused) window. Numbers are useful as a relative baseline; an interactive foreground run
  may differ slightly.
- Sample-to-sample variance is large (e.g. 801–1241 FPS at 1440p), typical for an uncapped loop with the
  Windows compositor and the 60 Hz simulation stepping in the same frame.
- The match scene was captured at the default camera framing (it follows the ball); zoom height was not
  scripted. R1's harness will pin camera positions so screenshots and timings are comparable.
- Hardware/software details beyond the two-line engine banner were not captured by the failed run; they are
  recorded in the plan's reference-hardware section.
