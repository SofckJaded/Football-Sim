# G1 - ground surface rebuild (structure, envelope and markings)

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
