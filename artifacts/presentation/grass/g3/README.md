# G3 - quality tiers, integration and documentation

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
