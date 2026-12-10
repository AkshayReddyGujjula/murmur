param(
    [string]$WavPath = "D:\murmur-dev\audio\user\take1.wav",
    [string]$ResultsDir = "D:\murmur-dev\results\transcribe-cpp",
    [double]$ShortStartSec = 1.2,
    [double]$ShortSliceSec = 10.0,
    [int]$Runs = 3,
    [int]$CpuThreads = 6,
    [switch]$OnlyShort,
    [switch]$OnlyFull,
    [string]$Filter = $null
)

$ErrorActionPreference = "Stop"
$env:TEMP = "D:\murmur-dev\tmp"
$env:TMP = "D:\murmur-dev\tmp"
New-Item -ItemType Directory -Force -Path $ResultsDir, "D:\murmur-dev\tmp" | Out-Null

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$benchExe = Join-Path $scriptDir "TranscribeBench.exe"
$vocabFile = Join-Path $scriptDir "vocab.txt"

if (-not (Test-Path $benchExe)) {
    throw "TranscribeBench.exe not found; run build.ps1 first."
}

function Wait-ForNoLocalAsrBench {
    while ($true) {
        $p = Get-Process LocalAsrBench* -ErrorAction SilentlyContinue
        if (-not $p) { return }
        $pids = ($p | ForEach-Object { $_.Id }) -join ","
        Write-Host ("[WAIT] LocalAsrBench running (PID=$pids) at $(Get-Date -Format 'HH:mm:ss'); polling in 30s...")
        Start-Sleep -Seconds 30
    }
}

function Get-RamStatus {
    $os = Get-CimInstance Win32_OperatingSystem
    $totalGB = $os.TotalVisibleMemorySize / 1MB
    $freeGB = $os.FreePhysicalMemory / 1MB
    $usedGB = $totalGB - $freeGB
    $usedPct = ($usedGB / $totalGB) * 100.0
    return [pscustomobject]@{
        TotalGB = $totalGB
        FreeGB  = $freeGB
        UsedGB  = $usedGB
        UsedPct = $usedPct
    }
}

function Get-GpuVramMiB {
    try {
        $line = & nvidia-smi --query-gpu=memory.used,memory.free,memory.total --format=csv,noheader,nounits 2>$null
        if ($line) { return $line.Trim() }
    } catch {}
    return "n/a"
}

$models = @{
    "parakeet-v2"      = "D:\murmur-dev\models\parakeet-tdt-0.6b-v2\parakeet-tdt-0.6b-v2-Q8_0.gguf"
    "parakeet-unified" = "D:\murmur-dev\models\parakeet-unified-en-0.6b\parakeet-unified-en-0.6b-Q8_0.gguf"
    "cohere-nano"      = "D:\murmur-dev\models\cohere-transcribe-2.0-nano\cohere-transcribe-2.0-nano-Q8_0.gguf"
    "cohere-2b"        = "D:\murmur-dev\models\cohere-transcribe-2.0\cohere-transcribe-2.0-Q8_0.gguf"
}

$jobs = @()

if (-not $OnlyShort) {
    # Full take1.wav (~81s) matrix
    $jobs += @(
        @{ Id="full_parakeet-v2_vulkan";            Model="parakeet-v2";      Backend="vulkan"; Style="default";  Vocab=$false; Chunk=30; Slice=0; ProjGB=0.7 },
        @{ Id="full_parakeet-v2_vulkan_vocab";      Model="parakeet-v2";      Backend="vulkan"; Style="default";  Vocab=$true;  Chunk=30; Slice=0; ProjGB=0.7 },
        @{ Id="full_parakeet-v2_cpu";               Model="parakeet-v2";      Backend="cpu";    Style="default";  Vocab=$false; Chunk=30; Slice=0; ProjGB=1.2 },

        @{ Id="full_parakeet-unified_vulkan";       Model="parakeet-unified"; Backend="vulkan"; Style="default";  Vocab=$false; Chunk=30; Slice=0; ProjGB=0.7 },
        @{ Id="full_parakeet-unified_vulkan_vocab"; Model="parakeet-unified"; Backend="vulkan"; Style="default";  Vocab=$true;  Chunk=30; Slice=0; ProjGB=0.7 },
        @{ Id="full_parakeet-unified_cpu";          Model="parakeet-unified"; Backend="cpu";    Style="default";  Vocab=$false; Chunk=30; Slice=0; ProjGB=1.2 },

        @{ Id="full_cohere-nano_vulkan_verbatim";   Model="cohere-nano";      Backend="vulkan"; Style="verbatim"; Vocab=$false; Chunk=35; Slice=0; ProjGB=0.7 },
        @{ Id="full_cohere-nano_vulkan_clean";      Model="cohere-nano";      Backend="vulkan"; Style="clean";    Vocab=$false; Chunk=35; Slice=0; ProjGB=0.7 },
        @{ Id="full_cohere-nano_cpu_verbatim";      Model="cohere-nano";      Backend="cpu";    Style="verbatim"; Vocab=$false; Chunk=35; Slice=0; ProjGB=1.0 },
        @{ Id="full_cohere-nano_cpu_clean";         Model="cohere-nano";      Backend="cpu";    Style="clean";    Vocab=$false; Chunk=35; Slice=0; ProjGB=1.0 },

        @{ Id="full_cohere-2b_vulkan_verbatim";     Model="cohere-2b";        Backend="vulkan"; Style="verbatim"; Vocab=$false; Chunk=35; Slice=0; ProjGB=1.0 },
        @{ Id="full_cohere-2b_vulkan_clean";        Model="cohere-2b";        Backend="vulkan"; Style="clean";    Vocab=$false; Chunk=35; Slice=0; ProjGB=1.0 },
        @{ Id="full_cohere-2b_cpu_verbatim";        Model="cohere-2b";        Backend="cpu";    Style="verbatim"; Vocab=$false; Chunk=35; Slice=0; ProjGB=2.8 },
        @{ Id="full_cohere-2b_cpu_clean";           Model="cohere-2b";        Backend="cpu";    Style="clean";    Vocab=$false; Chunk=35; Slice=0; ProjGB=2.8 }
    )
}

if (-not $OnlyFull) {
    # Short-utterance slice (~5-10s) latency runs
    $jobs += @(
        @{ Id="short_parakeet-v2_vulkan";           Model="parakeet-v2";      Backend="vulkan"; Style="default";  Vocab=$false; Chunk=30; Slice=$ShortSliceSec; ProjGB=0.7 },
        @{ Id="short_parakeet-v2_cpu";              Model="parakeet-v2";      Backend="cpu";    Style="default";  Vocab=$false; Chunk=30; Slice=$ShortSliceSec; ProjGB=1.2 },

        @{ Id="short_parakeet-unified_vulkan";      Model="parakeet-unified"; Backend="vulkan"; Style="default";  Vocab=$false; Chunk=30; Slice=$ShortSliceSec; ProjGB=0.7 },
        @{ Id="short_parakeet-unified_cpu";         Model="parakeet-unified"; Backend="cpu";    Style="default";  Vocab=$false; Chunk=30; Slice=$ShortSliceSec; ProjGB=1.2 },

        @{ Id="short_cohere-nano_vulkan_verbatim";  Model="cohere-nano";      Backend="vulkan"; Style="verbatim"; Vocab=$false; Chunk=35; Slice=$ShortSliceSec; ProjGB=0.7 },
        @{ Id="short_cohere-nano_vulkan_clean";     Model="cohere-nano";      Backend="vulkan"; Style="clean";    Vocab=$false; Chunk=35; Slice=$ShortSliceSec; ProjGB=0.7 },
        @{ Id="short_cohere-nano_cpu_verbatim";     Model="cohere-nano";      Backend="cpu";    Style="verbatim"; Vocab=$false; Chunk=35; Slice=$ShortSliceSec; ProjGB=1.0 },
        @{ Id="short_cohere-nano_cpu_clean";        Model="cohere-nano";      Backend="cpu";    Style="clean";    Vocab=$false; Chunk=35; Slice=$ShortSliceSec; ProjGB=1.0 },

        @{ Id="short_cohere-2b_vulkan_verbatim";    Model="cohere-2b";        Backend="vulkan"; Style="verbatim"; Vocab=$false; Chunk=35; Slice=$ShortSliceSec; ProjGB=1.0 },
        @{ Id="short_cohere-2b_vulkan_clean";       Model="cohere-2b";        Backend="vulkan"; Style="clean";    Vocab=$false; Chunk=35; Slice=$ShortSliceSec; ProjGB=1.0 },
        @{ Id="short_cohere-2b_cpu_verbatim";       Model="cohere-2b";        Backend="cpu";    Style="verbatim"; Vocab=$false; Chunk=35; Slice=$ShortSliceSec; ProjGB=2.8 },
        @{ Id="short_cohere-2b_cpu_clean";          Model="cohere-2b";        Backend="cpu";    Style="clean";    Vocab=$false; Chunk=35; Slice=$ShortSliceSec; ProjGB=2.8 }
    )
}

$skipped = @()
$failed = @()

foreach ($job in $jobs) {
    if ($Filter -and ($job.Id -notlike "*$Filter*")) { continue }

    Wait-ForNoLocalAsrBench

    $ram = Get-RamStatus
    $projPct = (($ram.UsedGB + $job.ProjGB) / $ram.TotalGB) * 100.0
    $vram = Get-GpuVramMiB
    Write-Host ("`n=== JOB: {0} === RAM: {1:F1}% used ({2:F2}GB free), projected={3:F1}% (+{4:F1}GB), VRAM(used,free,tot)={5}" -f $job.Id, $ram.UsedPct, $ram.FreeGB, $projPct, $job.ProjGB, $vram)

    if ($projPct -gt 88.0) {
        Write-Host ("[SKIP] Projected RAM {0:F1}% > 88.0% safety ceiling! Skipping {1}." -f $projPct, $job.Id)
        $skipped += [pscustomobject]@{ Id=$job.Id; Reason=("Projected RAM {0:F1}% > 88%" -f $projPct); FreeGB=[math]::Round($ram.FreeGB,2) }
        continue
    }

    $jsonPath = Join-Path $ResultsDir ($job.Id + ".json")
    $modelPath = $models[$job.Model]
    $cliArgs = @(
        "--model", $modelPath,
        "--backend", $job.Backend,
        "--threads", $CpuThreads.ToString(),
        "--wav", $WavPath,
        "--style", $job.Style,
        "--chunk-seconds", $job.Chunk.ToString(),
        "--runs", $Runs.ToString(),
        "--quiet-native",
        "--json-out", $jsonPath
    )
    if ($job.Vocab) {
        $cliArgs += @("--vocab", $vocabFile)
    }
    if ($job.Slice -gt 0) {
        $cliArgs += @("--start-seconds", $ShortStartSec.ToString([Globalization.CultureInfo]::InvariantCulture), "--slice-seconds", $job.Slice.ToString([Globalization.CultureInfo]::InvariantCulture))
    }

    & $benchExe @cliArgs
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        Write-Host ("[FAIL] {0} exited with code {1}" -f $job.Id, $code)
        $failed += [pscustomobject]@{ Id=$job.Id; ExitCode=$code }
    }
    Start-Sleep -Seconds 2
}

Write-Host "`n=== MATRIX COMPLETE ==="
Write-Host ("Skipped: {0}, Failed: {1}" -f $skipped.Count, $failed.Count)
if ($skipped.Count -gt 0) { $skipped | Format-Table -AutoSize }
if ($failed.Count -gt 0) { $failed | Format-Table -AutoSize }
