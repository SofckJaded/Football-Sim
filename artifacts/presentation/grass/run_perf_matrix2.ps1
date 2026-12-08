# Perf / AA / tier / resolution matrix for docs/football-grass.md gates G2.5, G2.7, G3.3.
# Each run: PitchBenchScene (dev-only, no simulation) with --bench, output redirected with
# Start-Process (pipe redirection via PowerShell can deadlock on this machine).
$ErrorActionPreference = "Continue"
$repo = "C:\Games\geminiball"
Set-Location $repo
$g = "C:\Games\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64.exe"
$proj = Join-Path $repo "src\FootballSim.Godot"
$root = Join-Path $repo "artifacts\presentation\grass"

function Run-Bench([string]$name, [string]$log, [string[]]$extra) {
    if (Test-Path $log) { Remove-Item $log -Force }
    $args = @("--path", $proj, "--scene", "res://PitchBenchScene.tscn", "--position", "0,0",
              "--windowed", "--disable-vsync") + $extra + @("--", "--bench")
    $p = Start-Process -FilePath $g -ArgumentList $args -PassThru -RedirectStandardOutput $log `
         -RedirectStandardError ($log + ".err") -WindowStyle Normal
    if (-not $p.WaitForExit(120000)) {
        $p.Kill()
        Write-Host "RESULT $name TIMEOUT"
        return
    }
    Write-Host "RESULT $name exit=$($p.ExitCode)"
}

Run-Bench "aa-taa-1440p-retry" "$root\g2\bench-aa-taa-1440p.txt" @("--resolution", "2560x1440", "--aa", "taa")

Run-Bench "tier-low-1440p"    "$root\g3\bench-tier-low-1440p.txt"    @("--resolution", "2560x1440", "--tier", "0")
Run-Bench "tier-medium-1440p" "$root\g3\bench-tier-medium-1440p.txt" @("--resolution", "2560x1440", "--tier", "1")
Run-Bench "tier-high-1440p"   "$root\g3\bench-tier-high-1440p.txt"   @("--resolution", "2560x1440", "--tier", "2")

Run-Bench "shadows-4split-1440p" "$root\g1\bench-shadows-4split-1440p.txt" @("--resolution", "2560x1440", "--shadows", "4")
Run-Bench "shadows-2split-1440p" "$root\g1\bench-shadows-2split-1440p.txt" @("--resolution", "2560x1440", "--shadows", "2")

Run-Bench "high-720p"  "$root\g3\bench-high-720p.txt"  @("--resolution", "1280x720")
Run-Bench "high-1080p" "$root\g3\bench-high-1080p.txt" @("--resolution", "1920x1080")
Run-Bench "high-1440p" "$root\g3\bench-high-1440p.txt" @("--resolution", "2560x1440")
Run-Bench "high-4k"    "$root\g3\bench-high-4k.txt"    @("--resolution", "3840x2160")
Run-Bench "medium-4k"  "$root\g3\bench-medium-4k.txt"  @("--resolution", "3840x2160", "--tier", "1")

Write-Host "ALL DONE"
