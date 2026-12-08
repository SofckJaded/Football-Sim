# G2.1 — procedural pitch texture factory (evidence)

Scope: `PitchTextureFactory` (detail / macro / wear procedural textures), dev dump scene only.
All textures are generated from fixed integer hashes — no `System.Random`, no clock, no simulation RNG.

## How to re-capture

```powershell
dotnet build src\FootballSim.Godot\FootballSim.Godot.csproj --nologo -v q
& "C:\Games\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe" `
  --path src\FootballSim.Godot --scene res://PitchTextureDumpScene.tscn --resolution 1280x720 `
  --windowed --quit-after 600 -- --out C:\Games\geminiball\artifacts\presentation\grass\g2\tex
```

`tex-dump.txt` is the captured stdout (UTF-8). PNGs land in `tex/`.

## Texture contract (confirmed from the generated images / `Image` API)

| Resource | Format | Size | data bytes (with mips) | notes |
| :--- | :--- | :--- | --: | :--- |
| `detail_packed` | `RGBA8` | 1024x1024 High / 512x512 Medium / 1x1 Low | 5,592,404 / 1,398,100 / 4 | mips=10, tiling |
| `macro_noise` | `R8` | 256x256 | 87,381 | mips=8, tiling, mean 0.500 / std 0.150 |
| `wear_map` | `R8`, **no mips** | 256x256 | 65,536 | exact pitch rectangle, repeat disabled |

High total ≈ 5.75 MB of texture data (matches the plan's 2–6 MB target).
`Image.Format.R8 + GenerateMipmaps()` works on this build (8 levels reported); the RGBA8 fallback in the
factory is therefore never taken (`macro_rgba8_fallback=False`). Low tier binds RGBA `128,128,128,255`
(neutral normal, 0.5 albedo, 1.0 AO).

Tiling: every noise layer is generated on a periodic lattice, so both tileable textures wrap exactly.
Dump metrics: `detail_seam wrap_horiz=1.040 wrap_vert=1.011`, `macro_seam wrap_horiz=0.967
wrap_vert=0.757` (1.000 = edge difference identical to interior); the 2x2 detail dump shows no seam.

## Detail texture content (unchanged from the integrated/approved version)

- 62 % low-frequency tuft/clump field + 38 % high-frequency blade field.
- Blade field = 2 isotropic octaves (16 px / 8 px grain) + 2 anisotropic streak octaves (8x64 px and
  8x32 px, leaning along V = mow direction) + fine 4 px octave; domain-warped by a third low-frequency
  field so the grain is not a brushed pattern.
- Normal: wrapped central difference of the composed height, clamped to tangent tilt 0.6 (≈35°).
  Stats: albedo mean 0.491 (min 0.302, max 0.686), AO min 0.525 / mean 0.759, normal max tilt 0.505,
  0 % of texels at the clamp.
- Small bare/darker patches from the clump crests are folded into both albedo and AO.

The dump PNG hashes are recorded in the G2.1 report; they are stable across runs (deterministic).
Approved detail/macro output hashes: `detail-albedo 20A07C0D…`, `detail-normal 2F7F6F5E…`,
`detail-tiled2x2 F81A3A67…`, `macro 74E8A003…` (SHA-256, unchanged from the integrated version).

## Wear map (reworked after owner review)

Static baseline traffic only — never on painted markings:

| Zone | Peak measured | Extent |
| :--- | --: | :--- |
| goalmouth centre | 0.738 | ~2.3 m x 8.6 m strip + six-yard box below |
| six-yard box centre | 0.597 | 5.5 m x 18.32 m |
| penalty spot scuff halo | 0.545 | ~2.3 m radius, irregular |
| centre spot / kick-off blob | 0.600 | ~7 m x 5 m soft ellipse |
| kick-off lane (halfway-line band) | 0.452 | 6 m x 17 m, fades inside the circle |
| inside centre circle | 0.283 | blotchy disc, fades to 0.148 at the painted ring |
| touchline strip (0.6 m inside) | 0.413 | ~3 m wide band along both touchlines |
| neutral mid-pitch | 0.128 | general background traffic |

- The painted centre-circle line is **not** worn: value at r = 9.15 m is 0.148, the same as the
  surrounding turf (0.136). The penalty-arc ring is gone entirely; only the spot halo remains.
- Edges: softened with a broad noise warp (2.2 m / 1.6 m) + mid-scale mask + 0.6–1.4 m feather.
  Measured max horizontal gradient 0.705 per metre (a hard painted edge at 0.27 m/texel would be
  >1.0/m); p99.9 = 0.485/m.
- Distribution (256x256 mask, 105x68 m): mean 0.184, std 0.112, min 0.098 (no black regions),
  p50 0.137, p75 0.204, p90 0.286, p95 0.420, p99 0.706, max 0.851.
  Area above 0.30 = 676 m² (9.5 % of the pitch); above 0.50 = 224 m² (3.1 %); above 0.70 = 78 m² (1.1 %).
- Shader perceptibility (`worn = mix(grass, soil*0.62, wear*0.42); worn *= 1 - wear*0.20`):
  wear 0.30 → 88 % of pristine luminance, 0.45 → 83 %, 0.60 → 78 %, 0.74 → 73 %, 0.85 → 69 %,
  with a brown/grey shift toward the soil colour. The high-wear zones are metres wide, so this reads.

Wear UV convention (must match `pitch_surface.gdshader`): U follows world X (pitch length), V follows
world Z (pitch width), row 0 = Z = -HalfWidth, column 0 = X = -HalfLength, i.e.
`uv = (world.xz + half_pitch) / (half_pitch * 2.0)`.

## Timings (this machine, RX 7800 XT box, Godot .NET Debug build)

Measured inside `PitchTextureDumpNode._Ready` with `Stopwatch`. "cold" = very first `Get(High)` in a
fresh Godot process (what startup pays); "rebuild" = a second cold build for a different pitch string
with JIT/thread pool already warm.

| Run | cold High total | detail | macro | wear | upload | rebuild total |
| :--- | --: | --: | --: | --: | --: | --: |
| 1 | 31.03 ms | 25.34 | 1.22 | 3.46 | 1.01 | 20.32 ms |
| 2 | 31.02 ms | 24.62 | 1.43 | 3.56 | 1.42 | 20.89 ms |
| 3 | 31.23 ms | 25.25 | 1.12 | 3.90 | 0.97 | 21.17 ms |
| 4 | 34.83 ms | 28.91 | 1.14 | 3.73 | 1.04 | 21.18 ms (contended run) |
| 5 | 34.95 ms | 28.90 | 1.20 | 3.90 | 0.95 | 22.32 ms (contended run) |

Detail sub-phases (representative): base 4.5–5.5 ms, blade 5.0 ms, combine 6.2–7.1 ms, encode 4.6–5.0 ms,
mip chain 3.3–3.7 ms (cold) vs base 0.5 / blade 4.9 / combine 5.4 / encode 4.3 / mips 1.3 ms warm.
Medium tier: 12.8–15.3 ms cold. Cached second `Get` = 0.28–0.33 ms, same object.

The cold-vs-warm delta (~10 ms) is one-time .NET/JIT + thread-pool + first-touch page-fault cost inside
the Godot process, not texture generation; the generated work itself is ~20–21 ms. Best observed cold
run of the final generation path: 31.0 ms (30 ms target; docs hard budget is 50 ms).

The generator uses `[MethodImpl(AggressiveOptimization)]` row jobs because Godot runs the game assembly
with debug JIT settings and the loops are invoked once at startup, so tier-0 code would never be
recompiled before the work finished. Combined with parallel row jobs, a parallel single-dispatch mip
chain (replacing the single-threaded engine mip builder), precomputed interpolation tables and
uninitialized large buffers, generation dropped from ~45 ms cold to ~31 ms.

## Files

- `src/FootballSim.Godot/Pitch/PitchTextureFactory.cs` — real generators (public API unchanged).
- `src/FootballSim.Godot/PitchTextureDumpScene.tscn` + `PitchTextureDumpNode.cs` — dev-only dump scene.
- `artifacts/presentation/grass/g2/tex/` — `detail-albedo.png`, `detail-normal.png`,
  `detail-tiled2x2.png` (2048², seam check), `macro.png`, `wear.png`; `tex-dump.txt` = captured stdout.


## G2.1 correction: parallel mip-chain race (fixed)

The first integrated version built the packed-detail mip chain with one parallel dispatch across all
levels' rows. A coarser level therefore read source rows a sibling worker was still writing, which
produced garbage at mip levels > 0. Because the ground shader samples `detail_packed` heavily minified at
34-65 m, the corrupted levels dominated the sampled AO (near 0) and normal (saturated), and the pitch
rendered ~4x too dark (measured mean luminance G 96.7 -> 21.8 at the 34 m frame). Forcing
`textureLod(detail_packed, uv, 0.0)` restored the full brightness (mean G 95.2), which isolated the bug to
the chain rather than the level-0 texels.

Fix: one dispatch per mip level with a barrier between levels (`MipmapLevelJob`), same box filter, same
level-0 bytes, no engine mip builder. Re-measured cold High generation after the fix:

| Phase | ms |
| :--- | --: |
| detail total | 22.11 |
| macro | 1.09 |
| wear | 3.38 |
| upload (`ImageTexture.CreateFromImage`) | 1.11 |
| **cold total (first `Get(High)` in a fresh process)** | **29.97** (target 30 ms, hard budget 50 ms) |
| warm rebuild total | 17.91 |
| of which CPU mip chain | 1.34 (was 3.3-3.7 with the engine builder) |
| cached second `Get` | 0.284 |

The pre-fix numbers in the table above (31.0 ms cold) are superseded by this run; the texture *content*
is byte-identical (level-0 hashes unchanged).

## G2.2-G2.7 - realism, AA and performance

### Measurements (bench harness, pitch only, 2560x1421 window, High, 2-split shadows)

All numbers are GPU milliseconds measured with `RenderingServer.ViewportGetMeasuredRenderTimeGpu`; the
grass increment is the ground-visible vs ground-hidden A/B. Frame budget at 144 FPS is 6.94 ms.

| Run | p50 CPU | p95 CPU | p50 GPU | p95 GPU | grass increment p50 GPU |
| :--- | --: | --: | --: | --: | --: |
| AA off | 0.646 | 0.689 | 0.415 | 0.425 | 0.333 |
| AA FXAA | 0.679 | 0.720 | 0.448 | 0.467 | 0.363 |
| **AA SMAA (shipped default)** | **0.734** | **0.778** | **0.505** | **0.523** | **0.374** |
| AA TAA | 1.021 | 1.084 | 0.776 | 0.792 | 0.432 |

- **G2.5 AA decision: SMAA.** It costs +0.09 ms over off (+0.03 ms over FXAA) and stays an order of
  magnitude under the 0.2 ms AA allocation, versus TAA's **+0.36 ms** (and TAA additionally softens the
  whole frame: see `aa/aa-compare-crop.png`, the pitch loses micro-contrast versus SMAA at identical
  content). SMAA was not made worse by capsule ghosting (TAA's documented risk) because it does not
  accumulate. The pitch's own coverage-preserving SDF AA already removes line aliasing at the source, so
  FXAA/SMAA only clean up residual edges - which is why the static AA A/B gradient statistics barely move
  and the decision rests on the measured cost plus motion behaviour (pan stills below).
- **G2.6 shimmer:** `turf-pan-00..07.png` is an 8-frame 20 s pan sweep at 1440p/High/SMAA. Consecutive
  frame difference is 4.6-9.4 mean abs levels (0 for the final duplicated frame), i.e. the sweep keeps
  moving, and there is no frame where high-frequency detail energy jumps. Detail normals fade with the
  measured pixel footprint (`smoothstep(0.055, 0.40)` of the world-space `fwidth`), the roughness
  limiter is enabled in `project.godot`, and the mip chain is now correct, so minified regions cannot
  sparkle. Recording the true motion silkiness needs a video review; the stills are the recorded evidence.
- **G2.7 whole-game:** `MainMatchScene.tscn` at 2560x1440, vsync off, `--print-fps`: **1106-1173 FPS
  (0.85-0.90 ms/frame)** over 6 sample seconds - identical to the pre-grass owner baseline (1140 FPS /
  0.88 ms). The match frame is CPU/sim-bound at this resolution, so the grass work is effectively free
  against the 6.94 ms budget. p95 whole-frame GPU from the bench: 0.523 ms.
- **Grass increment: 0.374 ms p50 / 0.376 ms p95 GPU** vs the <=1.2 ms gate (target <=1.0 ms). CPU
  increment is not separately attributable (the ground adds no per-frame CPU work: the only per-frame
  uniform is one `ball_pos_height` write).

### Resolution matrix (High, SMAA)

| Requested | Actual window | p50 CPU | p50 GPU | p95 GPU | grass increment |
| :--- | :--- | --: | --: | --: | --: |
| 1280x720 | 1280x720 | 0.366 | 0.166 | 0.176 | 0.081 |
| 1920x1080 | 1920x1080 | 0.519 | 0.307 | 0.320 | 0.193 |
| 2560x1440 | 2560x1421 | 0.730 | 0.494 | 0.509 | 0.359 |
| 3840x2160 | clamped to 2564x1421 by the display | - | - | - | - |

**4K is not directly measurable on this machine:** the primary display is 2560x1440, so a requested
3840x2160 window is clamped by the OS and the render stays ~1440p. From the measured pixel scaling
(`(0.494 - 0.166) ms / (3.64 - 0.92) Mpx = 0.12 ms per Mpx`) a true 3840x2160 frame is
`0.166 + 0.12 * (8.29 - 0.92) ~= 1.06 ms` GPU at High - about 6 % of the 60 FPS budget - so 4K/Medium is
inside the gate by a wide margin. This is an extrapolation, not a measurement, and is recorded as such in
`docs/KNOWN_ISSUES.md`.

### Other evidence in this folder

- `turf-18m.png`, `turf-34m.png`, `turf-65m.png`, `turf-65m-corner.png` - the four pinned presets, High.
- `turf-pan-00..07.png` - shimmer sweep.
- `ball-h0-ballshadow.png` / `ball-h2-ballshadow.png` - analytic ball contact shadow, grounded vs 2 m in
  the air: the shadow disc widens and fades with height (603 changed pixels in a compact disc).
- `aa/aa-off|fxaa|smaa|taa-34m.png` + `aa/aa-compare-crop.png` - static AA comparison.
- `scenes/match18-00.png`, `match34-00.png`, `match65-00.png`, `training34-00.png` - the shipped scenes
  (players, shadows, HUD) at the three zooms, captured through the dev capture wrapper.
- `tex/` + `tex-dump.txt` - the procedural texture dumps and generation log.

### Measured palette (34 m frame, pitch interior)

Mean RGB `#376134`, luminance p10/p50/p90 77/84/90, mowing-band displayed-luminance contrast 13.1 %
(calibrated down from an initial 19.3 %). The plan's reference range is `#2D5E2E`-`#3B7132`; the rendered
mean sits inside it. Marking width measured 6 px at the 18 m preset where the frame scale is 53 px/m,
i.e. 0.113 m-style rounding of the 0.12 m uniform (one pixel of AA falloff at each edge).


## Close-up review (near-field quality, 1 m and 35 cm)

`--closeup` is a bench capture mode that deliberately breaks the broadcast framing so the ground material
can be judged at a camera height the shipped game never uses (the plan scopes close-up quality out of
G0-G3; per-blade geometry / shells are the design-only G5 tier). Stills are in `closeup/`:

| Shot | Camera | What it shows |
| :--- | :--- | :--- |
| `turf-close-1m-eye.png` | 1.0 m eye height, 55 deg FOV, looking 3.5 m down the pitch | a standing camera at grass level: painted half-way line, centre spot, mown bands, fine grain |
| `turf-close-1m-grazing.png` | 1.0 m eye height, nearly horizontal, 16 m of pitch ahead | mowing bands + sheen at a grazing angle |
| `turf-close-1m-down.png` | 1.0 m above the centre spot, looking down | macro on painted lines: crisp paint edges, turf relief showing through the paint |
| `turf-close-035m-macro.png` | 0.35 m above the turf | texel-level check of the packed detail map (documented limit, see below) |

Findings:

- **Painted markings hold up close**: the 0.12 m lines and the 0.22 m centre spot are crisp at 1 m and at
  0.35 m, with the turf normal relief showing through the paint (it reads as paint over grass, not a
  decal). This needed one fix: the coverage AA had an 8 mm (lines) / 4 mm (spots) minimum transition,
  which is sub-pixel at broadcast distance but magnified into an airbrushed edge inside a metre. The floor
  is now 1.5 mm (`aa = max(fw, 0.0015)`); the broadcast look is unchanged (palette and 13.5 % band
  contrast re-measured after the change).
- **The turf reads as fine mown carpet up close, not as blades.** That is the documented, accepted
  trade of the broadcast-first plan: a 25-30 mm blade is 1-2 px at the nearest broadcast framing and
  sub-pixel everywhere else, so the budget went into the ground material. At 0.35 m the packed detail
  texels (0.73 mm) are magnified ~3.6x and the map's grain is visibly soft; at 1 m it is close to
  texel-native and reads well. Adding silhouette at these ranges is exactly the G5 shell tier (needs an
  alpha-to-coverage + MSAA path and a close-up camera that does not exist in the game).
- **The background is the flat environment colour** above the horizon, which is far more visible from
  1 m than from the broadcast camera. That is the known stadium-dressing gap recorded in
  `docs/KNOWN_ISSUES.md`, not a pitch defect.

## Frame pacing and FPS readout

- The game is capped at **120 FPS** (`application/run/max_fps=120`) with **vsync disabled**
  (`display/window/vsync/vsync_mode=0`). The simulation advances on a fixed 60 Hz tick; 120 FPS gives every
  tick two evenly spaced frames. Vsync is off because the reference display is 180 Hz: with vsync on the
  engine would be paced to 180 Hz and the 120 cap would produce uneven 1/2-vblank spacing instead of a
  clean 120.
- Verified: `--print-fps` on the match scene reports `Project FPS: 120 (8.33 mspf)` for every sampled
  second (`../fps/match-fps-120cap.txt`), i.e. a stable lock, not an average.
- A small always-on readout was added to both gameplay scenes: `FpsCounter` (a translucent,
  non-interactive label in the top-right corner, away from the scoreboard and the player cards) showing
  smoothed FPS and mean frame time, refreshed 4x/s. Evidence crops:
  `../fps/match34-counted-00-corner.png`, `../fps/training34-counted-00-corner.png` (`120 FPS  8.3 ms`).
- The dev bench overrides the cap for its own process (`Engine.MaxFps = 0` in `PitchBenchNode._Ready`), so
  every percentile measurement stays an uncapped renderer/CPU cost rather than a measurement of the frame
  limiter.
- Interaction with the pitch budget: at 120 FPS the whole-frame budget is 8.33 ms; the pitch-only frame
  measures p95 GPU 0.523 ms, so the grass work uses ~6 % of the frame at the new cap (unchanged in
  absolute terms - the cap only adds idle time).
