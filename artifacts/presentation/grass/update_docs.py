import io

ROOT = r"C:\Games\geminiball\docs"

decisions = """

## Pitch presentation (grass, G0-G3)

Full plan: `docs/football-grass.md`. Everything below is presentation-only; no `src/FootballSim` file and
no `SimulationVersion` value changed.

- **The pitch is two flush `y = 0.0` meshes, not one plane with an in-shader apron early-out (G1.2).** The
  inner turf + run-off plane (`Pitch + 40 m` per axis) runs `pitch_surface.gdshader`; an 8-triangle
  `400 x 300 m` apron skirt ring runs a near-free flat material. Splitting the mesh keeps GPU 2x2 quad
  derivatives valid at the seam (an `if (in_pitch)` early-out breaks `fwidth`/implicit-LOD there) and keeps
  the heavy shader off outer pixels. Both meshes are non-overlapping at `y = 0.0`, so there is no overdraw
  and no z-fighting; the inner mesh fades its last 6 m to the apron colour so the shared edge is invisible.
- **Ground meshes never cast shadows and always receive them (G1.3).** `CastShadow = Off` takes ~105 legacy
  ground draws out of the shadow pass; the shader deliberately does not use `shadows_disabled`.
- **Markings are a quarter-folded analytic SDF, not geometry and not a texture (G1.1).** Because the IFAB
  layout is symmetric about both pitch axes, folding world XZ into one quadrant expresses the whole set in
  ~7 `abs(sdBox)`/arc primitives with true 90-degree corners (perimeter, halfway, penalty area, goal area,
  centre circle, penalty arc, corner arc) plus filled centre/penalty spots. Line width is 0.12 m (IFAB;
  the legacy boxes used 0.14 m). AA is coverage-preserving
  (`eff_half = max(half_w, fw * 0.65)`, area-compensated by `clamp(half_w / eff_half, 0.35, 1.0)`) so far
  touchlines stay legible instead of fading out at 65 m zoom.
- **All pitch textures are generated procedurally at startup and cached per (pitch, tier) (G2.1).** No
  binary art is added to the repository. One packed `RGBA8` detail map (`RG` normal XY, `B` micro albedo,
  `A` micro AO) is sampled at two world scales on High and one on Medium, so two texture fetches replace
  four; `R8` macro variation and an unmipped `R8` wear mask complete the set (~2-6 MB VRAM).
- **Stripe sheen is a per-band blade tilt folded into the shaded normal plus a world-space view term
  (G2.2).** The tilt is applied in world space and converted to view space before writing `NORMAL`; the
  sheen term uses `CAMERA_POSITION_WORLD - world_pos` (never view-space `VIEW` against a world axis). The
  shader stays on isotropic GGX: no `ANISOTROPY`, no `ANISOTROPY_FLOW` (180-degree symmetric), no
  `BACKLIGHT` (zero on an upward-facing ground under an overhead sun).
- **Mowing bands are an even-count soft square wave, not a `floor` parity.** Band width is
  `Length / (2 * round(Length / 11))` (20 bands / 5.25 m on the default 105 m pitch), so boundaries always
  land cleanly on halfway and both goal lines; the wave is feathered by at least one pixel (`fwidth`) so
  pans and grazing views cannot alias. Detail UVs are decorrelated per band by a zero-cost offset instead
  of a second fetch.
- **Sky IBL comes from a lightweight `ProceduralSkyMaterial`, while the visible background stays the solid
  dark colour (G2.4).** Mown bands need real sky grazing reflection to read as turf instead of paint;
  ambient and reflected light come from the sky, `BackgroundMode` is still `Color` until a later
  stadium-dressing milestone. The sun moved from -52 to -36 degrees pitch for stronger stripe separation
  and clearer grounded player shadows.
- **Directional shadows are 150 m with two PSSM splits (G1.3).** At 65 m zoom the far touchline is
  95-125 m from the camera, so the default 100 m distance cut far-side shadows; two splits also halve the
  shadow-pass cost versus the default four.
- **The ball contact shadow is analytic inside the pitch shader (G2.2).** `ball_pos_height` holds the
  sun-projected ground point and the ball height; radius grows and opacity falls with height. The old
  floating black cylinder is deleted, so the ball reads as airborne from one shader uniform and zero extra
  draw calls.
- **AA defaults to SMAA plus the engine's screen-space roughness limiter (G2.5).** Coverage-preserving SDF
  AA, feathered stripes and the detail-fade roughness compensation keep the pan clean without TAA's
  ~0.8 ms cost or capsule ghosting; TAA stays a bench-harness A/B only. The tier owns the viewport mode
  (High = SMAA, Medium = FXAA, Low = off), applied on scene build, never per frame.
- **Quality tiers are one shader with uniform branching; no shader variants (G3.1).** `quality_level`
  switches detail sample count and texture resolution only - the markings SDF, stripe softening and ball
  contact shadow are identical on every tier. `PitchTextureFactory` caches per tier so switching never
  regenerates at runtime; the tier is a persisted Settings row (`pitch/detail`) read when the scene builds.
- **Pitch dressing is four draw calls.** Two ground meshes plus two `MultiMeshInstance3D` nodes (all goal
  frames; all net panels) replace the old ~105 ground boxes and 18 goal meshes.
"""

known = """

## Pitch presentation (grass, G0-G3)

Plan and acceptance criteria: `docs/football-grass.md`. Evidence: `artifacts/presentation/grass/`.

- **Stadium dressing does not exist, so the horizon is the flat background colour.** The ground reaches
  ~200 m (400 x 300 m apron skirt ring) which covers the 65 m / 21:9 corner envelope, but with no stands,
  sky backdrop or boards the far edge of the world is a solid dark colour. This is the stated
  stadium-dressing follow-up, not a pitch defect. At the 18 m zoom the void is visible above the horizon.
- **The apron skirt ring is a flat two-colour material with one macro-noise fetch.** Beyond the 20 m mown
  run-off it is deliberately cheap rather than detailed; it reads as surrounding ground, not as a second
  pitch.
- **No shell or blade geometry, and none is planned for the broadcast camera.** At 18-65 m a 25-30 mm blade
  is 1-2 px at the very nearest turf and sub-pixel elsewhere, so the pitch is ground material. A near-field
  shell tier is design-only (plan G5) and requires a close-up camera, alpha-to-coverage and MSAA 2x.
- **The wear mask is static.** Goalmouths, six-yard boxes, centre-circle traffic, penalty spots and
  touchline strips are baked once at startup. There is no event-stamped wear, no slide-streak decal and no
  per-boot footprint: plan stage G4 (interaction and wear) is deliberately not shipped yet. Notably the
  simulation has **no slide-tackle state** to hang a slide streak on, so G4.1 must record that before any
  decal work.
- **The ball contact shadow is an analytic disc, not a shadow-mapped one.** It is soft, height-attenuated
  and sun-offset by the caller, but it has no occlusion from other geometry and no penumbra shape from the
  sun. It replaces the old floating cylinder, which double-shadowed and could not read height.
- **Mowing bands are a uniform procedural square wave.** They are not driven by mow direction changes,
  groundskeeper patterns (checks, diamonds, arcs) or real blade lay; only straight bands are supported.
- **TAA is not enabled.** SMAA plus coverage-preserving SDF AA and the roughness-limiter compensation was
  the chosen default; if a future review shows residual pan shimmer, TAA is a measured A/B in the bench
  harness and would need the whole-game capsule-ghosting caveat recorded here.
- **The pitch material assumes a flat ground plane at `y = 0.0`.** Any future slope, crown or turf
  deformation invalidates the world-space normal construction (it normalises an assumed +Y) and the ball
  contact shadow projection.
- **Sun angle, shadow bias and shadow normal bias are tuned for the shipped -36/+28 degree sun.** Changing
  the sun elevation without re-checking `ShadowBias`/`ShadowNormalBias` will detach or double player shadows
  at the boots, because the ground is exactly at `y = 0.0` and the pitch cast no shadows before this work.
- **Goal nets are still simple translucent boxes.** They were consolidated to one draw call each
  (MultiMesh) but the geometry and material are unchanged from the pre-grass build.
- **4K is supported but not the target.** The tuning point is 2560x1440 @ 144+ FPS on the reference
  hardware; Low/Medium tiers exist for higher resolutions and integrated GPUs but the 4K matrix is
  measured, not promised.
"""

arch = """

22. **Pitch presentation surface (grass, G0-G3):** `PitchVisualBuilder.Build` (shared by `MatchClientNode` and `FreeTrainingNode`) creates the environment, the procedural ground and the goals, and returns a `PitchSurfaceHandle` the scene keeps. The ground is two flush `y = 0.0` meshes built by `PitchSurfaceBuilder` (`src/FootballSim.Godot/Pitch/`): an inner turf + run-off plane running `Pitch/pitch_surface.gdshader` and an 8-triangle `400 x 300 m` apron skirt ring running `Pitch/pitch_apron.gdshader`. The surface shader is world-space and pitch-dimension driven: even-aligned soft mowing bands, a quarter-folded analytic IFAB markings SDF with coverage-preserving AA, static wear, packed procedural detail sampled at one or two scales, canopy macro variation, per-band blade-tilt sheen with a world-space view term, matte painted lines and an analytic ball contact shadow. All textures are generated at startup by `PitchTextureFactory` (deterministic, cached per pitch/tier, no binary art in the repo) and tiered by `PitchQuality` / `PitchQualitySettings` (one shader, uniform branching; the tier also owns the viewport AA mode). Both ground meshes have `CastShadow = Off` and receive shadows; the goals are two `MultiMeshInstance3D` draws. The scenes push only `ball_pos_height` per frame. Presentation only: no simulation state, randomness or `SimulationVersion` value is touched, and `GameSettings.PitchDetail` (persisted `pitch/detail`) selects the tier at scene build.
"""

def append(path, text):
    with open(path, "a", encoding="utf-8", newline="\n") as f:
        f.write(text)

append(ROOT + r"\DECISIONS.md", decisions)
append(ROOT + r"\KNOWN_ISSUES.md", known)
append(ROOT + r"\ARCHITECTURE.md", arch)
print("docs updated")
