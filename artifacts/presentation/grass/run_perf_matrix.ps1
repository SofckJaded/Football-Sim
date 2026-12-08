# Perf / AA / tier / resolution matrix for docs/football-grass.md gates G2.5, G2.7, G3.3.
# Runs the dev-only PitchBenchScene (no simulation) and writes UTF-8 logs under
# artifacts/presentation/grass/.  One line per run: "RESULT <name> exit=<code>".
$ErrorActionPreference = "Continue"
$repo = "C:\Games\geminiball"
Set-Location $repo
$g = "C:\Games\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64.exe"
$proj = "src\FootballSim.Godot"
$scene = "res://PitchBenchScene.tscn"
$root = "artifacts\presentation\grass"
New-Item -ItemType Directory -Force -Path "$root\g2", "$root\g3" | Out-Null

function Run-Bench([string]$name, [string]$log, [string[]]$extra) {
    $argList = @("--path", $proj, "--scene", $scene, "--position", "0,0", "--windowed",
                 "--disable-vsync") + $extra + @("--", "--bench")
    & $g @argList 2>&1 | Out-File "$log" -Encoding utf8
    Write-Host "RESULT $name exit=$LASTEXITCODE"
}

# AA A/B at the target resolution (default High tier, 2-split shadows).
Run-Bench "aa-off-1440p"  "$root\g2\bench-aa-off-1440p.txt"  @("--resolution", "2560x1440", "--aa", "off")
Run-Bench "aa-fxaa-1440p" "$root\g2\bench-aa-fxaa-1440p.txt" @("--resolution", "2560x1440", "--aa", "fxaa")
Run-Bench "aa-smaa-1440p" "$root\g2\bench-aa-smaa-1440p.txt" @("--resolution", "2560x1440", "--aa", "smaa")
Run-Bench "aa-taa-1440p"  "$root\g2\bench-aa-taa-1440p.txt"  @("--resolution", "2560x1440", "--aa", "taa")

# Quality tiers at the target resolution (SMAA).
Run-Bench "tier-low-1440p"    "$root\g3\bench-tier-low-1440p.txt"    @("--resolution", "2560x1440", "--tier", "0")
Run-Bench "tier-medium-1440p" "$root\g3\bench-tier-medium-1440p.txt" @("--resolution", "2560x1440", "--tier", "1")
Run-Bench "tier-high-1440p"   "$root\g3\bench-tier-high-1440p.txt"   @("--resolution", "2560x1440", "--tier", "2")

# Shadow split A/B at the target resolution (SMAA, High).
Run-Bench "shadows-4split-1440p" "$root\g1\bench-shadows-4split-1440p.txt" @("--resolution", "2560x1440", "--shadows", "4")
Run-Bench "shadows-2split-1440p" "$root\g1\bench-shadows-2split-1440p.txt" @("--resolution", "2560x1440", "--shadows", "2")

# Resolution matrix (SMAA, High).
Run-Bench "high-720p"  "$root\g3\bench-high-720p.txt"  @("--resolution", "1280x720")
Run-Bench "high-1080p" "$root\g3\bench-high-1080p.txt" @("--resolution", "1920x1080")
Run-Bench "high-1440p" "$root\g3\bench-high-1440p.txt" @("--resolution", "2560x1440")
Run-Bench "high-4k"    "$root\g3\bench-high-4k.txt"    @("--resolution", "3840x2160")
Run-Bench "medium-4k"  "$root\g3\bench-medium-4k.txt"  @("--resolution", "3840x2160", "--tier", "1")

Write-Host "ALL DONE"
