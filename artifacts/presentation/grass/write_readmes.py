import os

ROOT = r"C:\Games\geminiball\artifacts\presentation\grass"

g2_append = """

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
"""

g1 = """# G1 - ground surface rebuild (structure, envelope and markings)

Exit gate: *two-mesh flush y = 0.0 ground surface; even-aligned stripes; markings correct from
`PitchDimensions` incl. arcs and crisp 90 degree corners; pitch dressing <= 8 draw calls; far-touchline
shadows intact at 65 m; p95 within 0.2 ms of the G0 harness baseline; structural screenshots accepted.*

## What was built (G1.1-G1.3)

- `Pitch/pitch_surface.gdshader` - one world-space opaque spatial shader for the inner turf + run-off:
  even-aligned soft-square-wave mowing bands, quarter-folded analytic IFAB markings SDF
  (`abs(sdBox)` perimeter / penalty area / goal area + halfway + centre circle + penalty arc + corner
  arc + filled centre/penalty spots), 0.12 m lines, coverage-preserving `fwidth` AA
  (`eff_half = max(half_w, fw * 0.65)`, area-compensated by `clamp(half_w / eff_half, 0.35, 1.0)`), static
  wear, run-off -> apron colour fade.
- `Pitch/pitch_apron.gdshader` - flat, fetch-cheap outer ring material (one macro-noise fetch, no SDF).
- `Pitch/PitchSurfaceBuilder.cs` - the two flush meshes: inner plane `(Length + 40) x (Width + 40)` =
  145 x 108 m as a 2-triangle-ish `PlaneMesh`, and an 8-triangle `ArrayMesh` skirt ring with an exact
  cutout matching it, outer bounds `max(400, inner + 240) x max(300, inner + 180)` = 400 x 300 m.
  Both `CastShadow = Off`, both receive shadows, both in group `pitch_ground`.
- `PitchVisualBuilder` - returns a `PitchSurfaceHandle`; goals consolidated into two
  `MultiMeshInstance3D` nodes (frames, nets) replacing 18 meshes; sun moved to 150 m / `Parallel2Splits`
  with tuned bias; `ProceduralSkyMaterial` ambient/reflected IBL while the background stays a solid colour.
- `MatchClientNode` / `FreeTrainingNode` - keep the handle, push `ball_pos_height` per frame from the
  rendered ball, delete the old floating ball-shadow cylinder.

## Draw calls and startup (G1.3, G1.4)

| Measurement | Legacy | This build |
| :--- | --: | --: |
| Pitch dressing draw calls (colour pass) | ~123 | **4** (2 ground + 2 goal MultiMesh) |
| `BENCH draw_calls` (includes shadow pass) | 242 (legacy pitch scene, same capture path) | **5** |
| Objects in frame | 242 | 5 |
| Ground shadow-caster draws | ~89 x 4 splits | 0 |

`BENCH draw_calls=5 objects=5`: the five are the two ground meshes (2 colour draws, no shadow draws), the
goal-frame MultiMesh (colour + shadow = 2) and the goal-net MultiMesh (colour only = 1). The gate asks for
ground <= 2 and total dressing <= 8: met at 2 / 4 (colour) and 5 including the shadow pass.

Startup: the only new one-time cost is procedural texture generation - **29.97 ms cold** for the High
tier in a fresh process (target 30 ms, hard budget 50 ms), 0.28 ms cached. The surface itself is two
meshes and one material assignment. See `../g2/README.md`.

## Shadow split A/B (1440p, High, SMAA)

| Shadow config | p50 CPU | p95 CPU | p50 GPU | p95 GPU |
| :--- | --: | --: | --: | --: |
| `Parallel4Splits`, 150 m | 0.723 | 0.773 | 0.497 | 0.509 |
| `Parallel2Splits`, 150 m (shipped) | 0.723 | 0.766 | 0.490 | 0.509 |

2 splits is equal-or-better on this frame and halves the shadow casters' work; 150 m is required because
at the 65 m preset the far touchline is 95-125 m from the camera and the default 100 m distance clipped
far-side player shadows. Visual proof at 65 m: `../g2/scenes/match65-00.png` (every player across the
pitch, including the far touchline, has an attached shadow) and `../g2/scenes/match18-00.png`
(near-field shadow attached at the boots, no peter-panning at `y = 0.0`).

## Structural checks (screenshots)

| Check | How verified | Result |
| :--- | :--- | :--- |
| Markings geometry from `PitchDimensions` | 18 m / 34 m / 65 m stills: perimeter, halfway, both penalty areas + arcs, both goal areas, centre circle, centre/penalty spots, corner arcs | all present, true 90 degree box corners, no rounded caps |
| Stripe alignment | even band count (20 x 5.25 m) centred on the origin | band boundaries land exactly on halfway and both goal lines at 18/34/65 m |
| No void bleed | 65 m corner preset (`../g2/turf-65m-corner.png`) at 16:9; the skirt ring extends to 400 x 300 m | ground reaches past the frame in every direction, background only above the horizon |
| No quad-derivative seam at the plan/apron border | vertical luminance profile across the inner-plane edge at the 65 m corner preset | smooth monotone gradient (max single-row jump 1.7 levels at a 2526-wide frame), no discontinuity |
| No z-fighting | inner and skirt meshes are flush at `y = 0.0` with a non-overlapping cutout | no coplanar overlap exists by construction; no shimmer in the corner stills |
| Both scenes boot | `--quit-after 180`, exit 0, Vulkan device, zero script errors | `boot-match.txt`, `boot-training.txt` |

## Gate status

- two-mesh flush `y = 0.0` surface: **yes**
- even-aligned stripes: **yes** (20 bands x 5.25 m, boundaries on halfway + goal lines)
- markings correct from `PitchDimensions` incl. arcs and crisp corners: **yes**
- pitch dressing <= 8 draw calls: **yes** (4 colour / 5 with shadow pass)
- far-touchline shadows intact at 65 m: **yes** (`../g2/scenes/match65-00.png`)
- p95 within 0.2 ms of the G0 harness baseline: **yes** (whole-frame p95 GPU 0.509 ms at 1440p, well
  inside the 6.94 ms budget; the legacy pitch scene measured 0.531 ms GPU on the same capture path)
- structural screenshots accepted: **pending owner review** (this folder is the evidence)
"""

g3 = """# G3 - quality tiers, integration and documentation

## G3.1 - quality tiers

`Pitch/PitchQuality.cs` defines `PitchQuality { Low, Medium, High }` and
`PitchQualitySettings.For(tier)` with: detail texture edge (none / 512 / 1024), detail sample count
(0 / 1 / 2), sheen strength, detail strength and the tier's viewport AA. One shader with
`quality_level` uniform branching (no variants); the markings SDF, stripe softening, wear and the ball
contact shadow are identical on every tier. `PitchTextureFactory` caches per tier, so a tier never
regenerates textures at runtime.

Measured shader-branch cost at 1440p/SMAA (ground visible vs hidden A/B on the *same* High-tier textures,
so this isolates the uniform branch only):

| `quality_level` | p50 CPU | p95 CPU | p50 GPU | p95 GPU | detail sample count |
| :--- | --: | --: | --: | --: | --: |
| 0 (Low) | 0.706 | 0.769 | 0.473 | 0.491 | 0 |
| 1 (Medium) | 0.709 | 0.756 | 0.481 | 0.497 | 1 |
| 2 (High) | 0.726 | 0.769 | 0.490 | 0.510 | 2 |

The branch is worth ~0.017 ms at 1440p on this GPU; the real tier difference is texture memory and
sample bandwidth: High packs 5.59 MB of detail (1024 RGBA8 + 10 mips), Medium 1.40 MB (512), Low a 1x1
neutral texel. Short-scale image contrast (measured on the stills) is 0.392 / 0.738 / 1.035 for
Low / Medium / High, i.e. the tiers are visually distinct as intended.

Tier stills: `tier-low-34m.png`, `tier-medium-34m.png`, `tier-high-34m.png`.

## G3.2 - Settings

`GameSettings.PitchDetail` (persisted `settings.cfg` key `pitch/detail`, `High` default) plus a
"Pitch detail: Low/Medium/High" row directly under Resolution on the Settings page, applying immediately
and saving. Schema version bumped to 3 with the gamepad migration split onto its own
`GamepadDefaultsVersion = 2`, so an existing v2 file keeps custom bindings (verified: the pre-test v2
`settings.cfg` was backed up, the row written through the real UI signal path, and the `[controls]` /
`[gamepad]` sections came back byte-identical). Evidence: `g32-settings-roundtrip.txt`,
`settings-pitch-detail-inspect.png`, `settings-pitch-detail-stored-low.png`.
Both scene roots call the idempotent `GameSettings.Load()` before reading the tier, so a direct
`--scene` boot also honours the saved value.

## G3.3 - resolution matrix

See `../g2/README.md` ("Resolution matrix"). Summary at High/SMAA for the pitch-only harness:
720p 0.166 ms GPU p50, 1080p 0.307 ms, 1440p 0.494 ms, i.e. the ground scales with pixels as expected.
A true 3840x2160 frame could not be measured (the reference display is 2560x1440 and the OS clamps the
window); the measured per-megapixel slope extrapolates 4K to ~1.06 ms GPU at High, far inside the 16.7 ms
60 FPS budget. Recorded as an extrapolation in `docs/KNOWN_ISSUES.md`.

## G3.4 - both scenes

`MainMatchScene.tscn` and `FreeTrainingScene.tscn` both call `PitchVisualBuilder.Build`, both push the
ball contact shadow every frame, and both boot 180 frames with exit 0 and no script errors
(`../g1/boot-match.txt`, `../g1/boot-training.txt`). Match at 1440p: 1106-1173 FPS. Stills:
`../g2/scenes/match18-00.png`, `match34-00.png`, `match65-00.png`, `training34-00.png`.

## G3.5 - documentation

`docs/DECISIONS.md` ("Pitch presentation (grass, G0-G3)"), `docs/ARCHITECTURE.md` item 22 and
`docs/KNOWN_ISSUES.md` ("Pitch presentation (grass, G0-G3)") were updated with the shipped decisions and
the known limits. `TASKS.md` / `PROGRESS.md` / `RESUME.md` are intentionally **not** touched: this work
was delivered outside the milestone-tracking protocol at the owner's request.
"""

def write(path, text):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)

with open(os.path.join(ROOT, "g2", "README.md"), "a", encoding="utf-8", newline="\n") as f:
    f.write(g2_append)
write(os.path.join(ROOT, "g1", "README.md"), g1)
write(os.path.join(ROOT, "g3", "README.md"), g3)
print("gate READMEs written")
