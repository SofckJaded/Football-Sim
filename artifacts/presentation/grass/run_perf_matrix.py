import subprocess, os, sys, time, glob

GODOT = r"C:\Games\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64.exe"
REPO = r"C:\Games\geminiball"
PROJ = os.path.join(REPO, "src", "FootballSim.Godot")
SCENE = "res://PitchBenchScene.tscn"
ROOT = os.path.join(REPO, "artifacts", "presentation", "grass")

RUNS = [
    # name, log subdir, resolution, extra user args
    ("aa-off-1440p",  "g2", "2560x1440", ["--aa", "off"]),
    ("aa-fxaa-1440p", "g2", "2560x1440", ["--aa", "fxaa"]),
    ("aa-smaa-1440p", "g2", "2560x1440", ["--aa", "smaa"]),
    ("aa-taa-1440p",  "g2", "2560x1440", ["--aa", "taa"]),
    ("tier-low-1440p",    "g3", "2560x1440", ["--tier", "0"]),
    ("tier-medium-1440p", "g3", "2560x1440", ["--tier", "1"]),
    ("tier-high-1440p",   "g3", "2560x1440", ["--tier", "2"]),
    ("shadows-4split-1440p", "g1", "2560x1440", ["--shadows", "4"]),
    ("shadows-2split-1440p", "g1", "2560x1440", ["--shadows", "2"]),
    ("high-720p",  "g3", "1280x720",  []),
    ("high-1080p", "g3", "1920x1080", []),
    ("high-1440p", "g3", "2560x1440", []),
    ("high-4k",    "g3", "3840x2160", []),
    ("medium-4k",  "g3", "3840x2160", ["--tier", "1"]),
]

only = sys.argv[1:] if len(sys.argv) > 1 else None
for name, sub, res, extra in RUNS:
    if only and name not in only:
        continue
    log = os.path.join(ROOT, sub, "bench-" + name + ".txt")
    os.makedirs(os.path.dirname(log), exist_ok=True)
    args = [GODOT, "--path", PROJ, "--scene", SCENE, "--resolution", res,
            "--position", "0,0", "--windowed", "--disable-vsync", "--"] + extra + ["--bench"]
    t0 = time.time()
    try:
        with open(log, "wb") as f:
            p = subprocess.run(args, stdout=f, stderr=subprocess.STDOUT, timeout=240)
        rc = p.returncode
    except subprocess.TimeoutExpired:
        rc = "TIMEOUT"
    dt = time.time() - t0
    summary = ""
    try:
        with open(log, "r", encoding="utf-8", errors="replace") as f:
            for line in f:
                if line.startswith("BENCH grass_increment") or line.startswith("BENCH aa="):
                    summary += " | " + line.strip()
    except Exception:
        pass
    print(f"RESULT {name} rc={rc} {dt:.0f}s{summary}", flush=True)

print("ALL DONE", flush=True)
