# G0 - baseline, harness and visual targets

Exit gate: *reproducible harness, baseline captured, reference checklist agreed, no simulation changes.*

## G0.1 - the bench harness (`PitchBenchScene.tscn` + `PitchBenchNode.cs`)

Dev-only scene, not reachable from the menu. It builds the shared pitch through
`PitchVisualBuilder.Build(this, new PitchDimensions(), -1f, 1f)` (no simulation, no players), pins the
broadcast camera on four presets and measures/captures the ground.

Presets: **18 m**, **34 m**, **65 m** (all focused on the pitch centre) and **65 m corner** (focus
`(52.5, 0, 34)` - the plan's 65 m corner-tracking framing). Camera is `BroadcastCamera.Create` + `SnapTo`,
i.e. the shipped 45-degree FOV / 27 m behind framing.

Modes (user args after `--`):

| Flag | Behaviour |
| :--- | :--- |
| `--bench` | 20 s sweep (4 presets x 5 s), 60 warm-up frames discarded per preset, CPU per-frame time from `Time.GetTicksUsec` and GPU time from `RenderingServer.ViewportSetMeasureRenderTime` + `ViewportGetMeasuredRenderTimeGpu`, p50/p95/p99/1 %-low; repeated with the ground hidden (grass-increment A/B); prints the `BENCH` summary block and quits |
| `--capture --out <dir> [--prefix p]` | saves `<p>-18m/34m/65m/65m-corner.png` |
| `--pan-capture --out <dir>` | 20 s continuous pan, saves 8 `<p>-pan-00..07.png` (shimmer test) |
| `--aa off\|fxaa\|smaa\|taa` | root-viewport AA for the run |
| `--shadows 2\|4` | PSSM splits, max distance pinned to 150 m |
| `--tier 0\|1\|2` | shader `quality_level` (Low/Medium/High) |
| `--ball-height <m>` | analytic ball contact-shadow height (0 = grounded, <0 off); with `--capture` also saves `<p>-ballshadow.png` |
| `--closeup --out <dir>` | near-field review stills at 1 m eye height, 1 m grazing, 1 m looking down and 0.35 m macro (close-up framing is out of the broadcast plan's scope; evidence in `../g2/closeup/`) |
| `--hide-ground` | A/B start with the ground hidden |
| `--help` | usage |
| (no args) | interactive HUD + keys: `1-4` presets, `A` AA cycle, `G` ground, `M` markings SDF, `T` tier, `S` shadow splits, `F1` summary, `Esc` quit |

GPU timing is enabled only in bench mode (it has a cost) and never in normal play.

Reproducibility check: two consecutive `--bench` runs at 1440p/High produced overall p95 CPU 0.794 ms and
0.78x ms (within the 15 % bound), overall GPU p95 0.521 ms both times. AMD power management at
sub-millisecond loads is the documented caveat: repeatability is a sanity bound, not a precision promise.

## G0.2 - baseline

The pre-grass baseline is the owner-captured `artifacts/presentation/baseline/` set (2026-11-23, same
machine, same engine): match 2560x1440 median **1140 FPS / 0.88 ms**, training 1548 FPS / 0.65 ms, with
~105 ground draw calls plus 18 goal meshes (~123 dressing draws, plus their shadow-caster passes).

A same-session legacy capture was recorded through the new harness' capture path before the surface was
replaced: `../spike/legacy-34m.png` (2526x1421). The full legacy preset grid was not re-captured: the
pre-grass look is already documented in the baseline folder, and the structural A/B that matters (draw
calls and the shader/geometry change) is measured in `../g1/` and `../README.md`.

Legacy measurements taken through the same viewport-capture code path on this machine
(`GrassSpikeNode`, deleted afterwards): legacy pitch scene at 1440p, AA off - **242 draw calls / 242
objects**, GPU-measured 0.531 ms. Post-rebuild equivalent (bench, High, SMAA): **5 draw calls / 5
objects**, GPU 0.506 ms with the ground visible (0.144 ms with it hidden). See `../g1/README.md`.

## G0.3 - visual reference and starting values

Reference material (metadata only; no binary stills are committed - the repository holds code, and the
plan is explicit that reference images are cited, not embedded):

| Reference | Use |
| :--- | :--- |
| Premier League daylight broadcast stills (daylight / partly sunny) | target read: slightly desaturated emerald, visible but not painted mowing bands, matte chalk lines |
| IFAB Law 1 - <https://www.theifab.com/laws/latest/the-field-of-play/> | 0.12 m marking width, pitch geometry, arcs |
| Football pitch dimensions - <https://en.wikipedia.org/wiki/Football_pitch> | even-band mowing width sanity |
| Groundsmanship / mowing stripes - <https://www.theguardian.com/football/2021/jun/15/silicon-valley-of-turf-uk-perfect-football-pitch> | band direction, band width 4-6 m |
| Rocket League pitch notes - <https://rocketleaguemoddingwiki.github.io/pages/tutorials/how_to_make_grass.html> | production reference: masks over a base plane, markings not geometry |
| Godot 3D antialiasing - <https://docs.godotengine.org/en/4.7/tutorials/3d/3d_antialiasing.html> | MSAA/alpha-scissor caveat behind the SMAA-not-TAA decision |

Starting palette and measured calibration (see `../g2/README.md` for the measurement method):

| Property | Plan target | This build (measured) |
| :--- | :--- | :--- |
| Turf colour range | `#2D5E2E` - `#3B7132` | mean `#376134` at 34 m framing |
| Mowing band contrast (displayed luminance) | ~6-8 % | 13.1 % (17.5 % before the G2 calibration pass) |
| Marking width | 0.12 m (IFAB) | 0.12 m, measured 6 px at 18 m (53 px/m) |
| Mowing band width | even count, `Length / (2*round(Length/11))` | 20 bands x 5.25 m on the 105 m pitch |
| Band alignment | boundaries on halfway + both goal lines | exact: even band count centred on the origin |

## G0.4 - pitch node budget

| Node | Before | After |
| :--- | --: | --: |
| Ground | 1 apron + 18 stripe boxes + ~70 marking boxes = ~89 meshes | 2 meshes (inner turf plane + 8-tri apron skirt ring) |
| Goals | 2 goals x 9 meshes = 18 meshes | 2 `MultiMeshInstance3D` (frames, nets) |
| Total pitch dressing draw calls | ~123 (plus ~105 shadow-pass draws) | **5** measured (`BENCH draw_calls=5 objects=5`) |

The fifth measured object is not a pitch mesh (the four are the two ground meshes and the two goal
`MultiMeshInstance3D`s); it is accounted for in `../g1/README.md`.
