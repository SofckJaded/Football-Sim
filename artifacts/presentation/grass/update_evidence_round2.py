import os

ROOT = r"C:\Games\geminiball\artifacts\presentation\grass"

g2_add = """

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
"""

g0_add = """
"""

# --- append the close-up + pacing section to the g2 README
with open(os.path.join(ROOT, "g2", "README.md"), "a", encoding="utf-8", newline="\n") as f:
    f.write(g2_add)

# --- g0 README: document the new --closeup flag in the harness table
p = os.path.join(ROOT, "g0", "README.md")
s = open(p, encoding="utf-8").read()
old = "| `--hide-ground` | A/B start with the ground hidden |"
new = ("| `--closeup --out <dir>` | near-field review stills at 1 m eye height, 1 m grazing, 1 m looking down and "
       "0.35 m macro (close-up framing is out of the broadcast plan's scope; evidence in `../g2/closeup/`) |\n"
       "| `--hide-ground` | A/B start with the ground hidden |")
assert old in s
open(p, "w", encoding="utf-8", newline="\n").write(s.replace(old, new))

# --- top-level evidence README: add the two new sections to the index
p = os.path.join(ROOT, "README.md")
s = open(p, encoding="utf-8").read()
old = """Supporting scripts kept with the evidence:"""
new = """Close-up review (1 m / 0.35 m, a camera height the shipped game does not use) and the frame pacing + FPS
readout evidence live in `g2/README.md` ("Close-up review", "Frame pacing and FPS readout") with stills in
`g2/closeup/` and `fps/`. The shipped game is capped at 120 FPS (`application/run/max_fps`) with vsync off,
and both gameplay scenes show a small top-right FPS/frame-time readout.

Supporting scripts kept with the evidence:"""
assert old in s
open(p, "w", encoding="utf-8", newline="\n").write(s.replace(old, new))
print("evidence docs updated")
