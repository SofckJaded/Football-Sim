import subprocess, os, sys, time

GODOT = r"C:\Games\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64.exe"
REPO = r"C:\Games\geminiball"
PROJ = os.path.join(REPO, "src", "FootballSim.Godot")
ROOT = os.path.join(REPO, "artifacts", "presentation", "grass")
W, H = "2560x1440", 0

def run(extra, scene="res://PitchBenchScene.tscn", log=None):
    args = [GODOT, "--path", PROJ, "--scene", scene, "--resolution", W,
            "--position", "0,0", "--windowed", "--disable-vsync", "--"] + extra
    t0 = time.time()
    p = subprocess.run(args, capture_output=True, timeout=300)
    rc = p.returncode
    out = (p.stdout or b"").decode("utf-8", "replace") + (p.stderr or b"").decode("utf-8", "replace")
    if log:
        os.makedirs(os.path.dirname(log), exist_ok=True)
        with open(log, "w", encoding="utf-8") as f:
            f.write(out)
    keep = [ln for ln in out.splitlines() if ln.startswith("CAPTURE") or ln.startswith("BENCH capture")]
    print(f"RUN {extra[0]} rc={rc} {time.time()-t0:.0f}s lines={len(keep)}", flush=True)
    for ln in keep[:8]:
        print("   " + ln.strip(), flush=True)
    if rc != 0:
        print("   !! stderr tail: " + out[-800:], flush=True)

what = sys.argv[1] if len(sys.argv) > 1 else "all"

if what in ("all", "bench"):
    # Structure / realism stills of the pitch at the four pinned presets (High, project AA = SMAA).
    run(["--capture", "--out", os.path.join(ROOT, "g2"), "--prefix", "turf"],
        log=os.path.join(ROOT, "g2", "capture-turf.txt"))
    # Shimmer test: 8 stills across the 20 s pan sweep.
    run(["--pan-capture", "--out", os.path.join(ROOT, "g2"), "--prefix", "turf"],
        log=os.path.join(ROOT, "g2", "capture-pan.txt"))
    # Analytic ball contact shadow height series.
    run(["--capture", "--out", os.path.join(ROOT, "g2"), "--prefix", "ball-h2", "--ball-height", "2.0",
         "--zoom", "18"], log=os.path.join(ROOT, "g2", "capture-ball-h2.txt"))
    run(["--capture", "--out", os.path.join(ROOT, "g2"), "--prefix", "ball-h0", "--ball-height", "0.05",
         "--zoom", "18"], log=os.path.join(ROOT, "g2", "capture-ball-h0.txt"))

if what in ("all", "aa"):
    for mode in ("off", "fxaa", "smaa", "taa"):
        run(["--capture", "--out", os.path.join(ROOT, "g2", "aa"), "--prefix", "aa-" + mode,
             "--zoom", "34", "--aa", mode],
            log=os.path.join(ROOT, "g2", "aa", "capture-aa-" + mode + ".txt"))

if what in ("all", "tier"):
    for tier, name in ((0, "low"), (1, "medium"), (2, "high")):
        run(["--capture", "--out", os.path.join(ROOT, "g3"), "--prefix", "tier-" + name,
             "--zoom", "34", "--tier", str(tier)],
            log=os.path.join(ROOT, "g3", "capture-tier-" + name + ".txt"))

if what in ("all", "scenes"):
    for scene, name, zoom in (
            ("res://MainMatchScene.tscn", "match18", "18"),
            ("res://MainMatchScene.tscn", "match34", "34"),
            ("res://MainMatchScene.tscn", "match65", "65"),
            ("res://FreeTrainingScene.tscn", "training34", "34")):
        run(["--target", scene, "--out", os.path.join(ROOT, "g2", "scenes"), "--name", name,
             "--zoom", zoom, "--count", "1", "--warmup", "300"],
            scene="res://PitchCaptureScene.tscn",
            log=os.path.join(ROOT, "g2", "scenes", "capture-" + name + ".txt"))

print("CAPTURES DONE", flush=True)
