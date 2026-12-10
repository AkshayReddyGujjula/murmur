param(
    [string]$EvalMdPath = "D:\GitHub\murmur\tools\spikes\eval\take1.md",
    [string]$ResultsDir = "D:\murmur-dev\results\transcribe-cpp",
    [string]$SingleText = $null,
    [string]$OutJson = $null
)

$ErrorActionPreference = "Stop"

# Parse take1.md references and term checklist
$lines = Get-Content -Path $EvalMdPath -Encoding UTF8
function Get-SectionLine([string[]]$allLines, [string]$headerPrefix) {
    for ($i = 0; $i -lt $allLines.Length; $i++) {
        if ($allLines[$i].StartsWith($headerPrefix)) {
            for ($j = $i + 1; $j -lt $allLines.Length; $j++) {
                $t = $allLines[$j].Trim()
                if ($t.Length -gt 0 -and -not $t.StartsWith("#")) {
                    return $t
                }
            }
        }
    }
    throw "Section not found: $headerPrefix"
}

$verbatimRef = Get-SectionLine $lines "## Verbatim reference"
$cleanRef = Get-SectionLine $lines "## Clean reference"
$termLine = Get-SectionLine $lines "## Term checklist"
$terms = @($termLine -split ', ' | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })

# Normalization:
# - Raw normalization: lowercase, replace punctuation separators (./-:@;,) with spaces, strip remaining punctuation except intra-word apostrophes -> wait: strip all punctuation (keep [a-z0-9']? No, compare consistently by stripping apostrophes too? Actually let's check: in take1.md, "i'll" is in both verbatim & clean ref, so keeping apostrophe inside words or stripping it consistently works identically. We replace separator chars with space, strip other punctuation, collapse spaces).
# Wait: "16,000" -> if comma is replaced with space it becomes "16 000"! Better: remove commas between digits FIRST ("16,000" -> "16000"), then replace punctuation separators with space!
function Normalize-Text([string]$text, [bool]$mapNumbers) {
    if ($null -eq $text) { return @() }
    $s = $text.ToLowerInvariant()
    # Normalize curly quotes / dashes
    $s = $s -replace "[\u2018\u2019]", "'"
    $s = $s -replace "[\u201C\u201D]", '"'
    $s = $s -replace "[\u2013\u2014]", " "
    # Join thousands-separated numbers like 16,000 or 4,096 before stripping punctuation
    $s = [regex]::Replace($s, '(?<=\d),(?=\d{3}\b)', '')

    if ($mapNumbers) {
        # Map spoken number forms <-> canonical digit forms for the numbers in take1.md
        # Order matters: longest phrases first!
        $s = [regex]::Replace($s, '\bfour thousand and ninety[\s-]+six\b', '4096')
        $s = [regex]::Replace($s, '\bfour thousand ninety[\s-]+six\b', '4096')
        $s = [regex]::Replace($s, '\bsixteen thousand\b', '16000')
        $s = [regex]::Replace($s, '\bsixteen sixty\b', '1660')
        $s = [regex]::Replace($s, '\bthree thousand\b', '3000')
        $s = [regex]::Replace($s, '\bthree hundred\b', '300')
        # Also handle "dot" / "at" in filenames/emails? Prompt specifically asks:
        # "convert digits? — no, compare as-is but ALSO report a version where you map digits<->words for the numbers in the script, document"
        # So map ONLY numbers here, keeping the mapping strictly documented and faithful!
    }

    # Replace separators (hyphen, slash, dot, colon, @) with space so "sherpa-onnx" -> "sherpa onnx", "Next.js" -> "next js", "localhost:3000" -> "localhost 3000"
    $s = [regex]::Replace($s, '[-/.:@_]', ' ')
    # Strip remaining punctuation (keep letters, digits, apostrophe, whitespace)
    $s = [regex]::Replace($s, "[^a-z0-9'\s]", ' ')
    # Collapse whitespace
    $s = [regex]::Replace($s, '\s+', ' ').Trim()
    if ($s.Length -eq 0) { return @() }
    return @($s -split ' ')
}

function Compute-Wer([string[]]$refWords, [string[]]$hypWords) {
    $n = $refWords.Length
    $m = $hypWords.Length
    if ($n -eq 0) { return [pscustomobject]@{ Wer = 0.0; Sub = 0; Del = 0; Ins = 0; Dist = 0; RefLen = 0; HypLen = $m } }

    # DP table using flat Int32 array for speed in PowerShell
    $cols = $m + 1
    $dp = New-Object 'int[]' (($n + 1) * $cols)
    for ($i = 0; $i -le $n; $i++) { $dp[$i * $cols] = $i }
    for ($j = 0; $j -le $m; $j++) { $dp[$j] = $j }

    for ($i = 1; $i -le $n; $i++) {
        $rw = $refWords[$i - 1]
        $row = $i * $cols
        $prevRow = ($i - 1) * $cols
        for ($j = 1; $j -le $m; $j++) {
            $cost = if ($rw -ceq $hypWords[$j - 1]) { 0 } else { 1 }
            $sub = $dp[$prevRow + $j - 1] + $cost
            $del = $dp[$prevRow + $j] + 1
            $ins = $dp[$row + $j - 1] + 1
            $best = $sub
            if ($del -lt $best) { $best = $del }
            if ($ins -lt $best) { $best = $ins }
            $dp[$row + $j] = $best
        }
    }

    # Backtrace S/D/I
    $i = $n; $j = $m; $S = 0; $D = 0; $Icnt = 0
    while ($i -gt 0 -or $j -gt 0) {
        if ($i -gt 0 -and $j -gt 0) {
            $cost = if ($refWords[$i - 1] -ceq $hypWords[$j - 1]) { 0 } else { 1 }
            if ($dp[$i * $cols + $j] -eq $dp[($i - 1) * $cols + $j - 1] + $cost) {
                if ($cost -eq 1) { $S++ }
                $i--; $j--; continue
            }
        }
        if ($i -gt 0 -and $dp[$i * $cols + $j] -eq $dp[($i - 1) * $cols + $j] + 1) {
            $D++; $i--
        } else {
            $Icnt++; $j--
        }
    }
    $dist = $dp[$n * $cols + $m]
    return [pscustomobject]@{
        Wer    = [math]::Round(($dist / [double]$n) * 100.0, 2)
        Sub    = $S
        Del    = $D
        Ins    = $Icnt
        Dist   = $dist
        RefLen = $n
        HypLen = $m
    }
}

function Score-Transcript([string]$hyp) {
    $vRefRaw = Normalize-Text $verbatimRef $false
    $vHypRaw = Normalize-Text $hyp $false
    $vWerRaw = Compute-Wer $vRefRaw $vHypRaw

    $vRefNum = Normalize-Text $verbatimRef $true
    $vHypNum = Normalize-Text $hyp $true
    $vWerNum = Compute-Wer $vRefNum $vHypNum

    $cRefRaw = Normalize-Text $cleanRef $false
    $cHypRaw = Normalize-Text $hyp $false
    $cWerRaw = Compute-Wer $cRefRaw $cHypRaw

    $cRefNum = Normalize-Text $cleanRef $true
    $cHypNum = Normalize-Text $hyp $true
    $cWerNum = Compute-Wer $cRefNum $cHypNum

    $hits = @()
    $misses = @()
    foreach ($t in $terms) {
        if ($hyp.Contains($t)) {
            $hits += $t
        } else {
            $misses += $t
        }
    }

    return [pscustomobject]@{
        VerbatimWerRaw    = $vWerRaw.Wer
        VerbatimWerNumMap = $vWerNum.Wer
        VerbatimDetail    = "S=$($vWerRaw.Sub) D=$($vWerRaw.Del) I=$($vWerRaw.Ins) N=$($vWerRaw.RefLen)"
        CleanWerRaw       = $cWerRaw.Wer
        CleanWerNumMap    = $cWerNum.Wer
        CleanDetail       = "S=$($cWerRaw.Sub) D=$($cWerRaw.Del) I=$($cWerRaw.Ins) N=$($cWerRaw.RefLen)"
        TermHits          = $hits.Count
        TermTotal         = $terms.Count
        MatchedTerms      = $hits
        MissedTerms       = $misses
    }
}

if ($SingleText) {
    $res = Score-Transcript $SingleText
    $res | ConvertTo-Json -Depth 4
    exit 0
}

$files = Get-ChildItem -Path $ResultsDir -Filter "*.json" -ErrorAction SilentlyContinue | Sort-Object Name
if (-not $files -or $files.Count -eq 0) {
    Write-Host "No result JSON files found in $ResultsDir"
    exit 0
}

$scored = @()
foreach ($f in $files) {
    $j = Get-Content -Path $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($j.audioSec -lt 60.0) { continue } # Only score full take1 runs (~81s)
    $s = Score-Transcript $j.transcript
    $row = [pscustomobject]@{
        File              = $f.Name
        Model             = $j.modelFile
        Backend           = $j.backendActual
        Style             = $j.style
        VocabCount        = $j.vocabCount
        LoadMs            = [math]::Round($j.loadWallMs, 1)
        WarmupMs          = [math]::Round($j.warmupMs, 1)
        WarmMeanMs        = [math]::Round($j.warmMeanMs, 1)
        Rtf               = [math]::Round($j.warmRtf, 4)
        PeakPrivMiB       = [math]::Round($j.peakPrivateMiB, 1)
        PeakWsMiB         = [math]::Round($j.peakWorkingSetMiB, 1)
        VramDeltaMiB      = [math]::Round($j.vramDeltaMiB, 1)
        RepFlag           = $j.repetitionDetected
        Errors            = $j.errorCount
        Truncated         = $j.anyTruncated
        VerbatimWerRaw    = $s.VerbatimWerRaw
        VerbatimWerNumMap = $s.VerbatimWerNumMap
        CleanWerRaw       = $s.CleanWerRaw
        CleanWerNumMap    = $s.CleanWerNumMap
        TermHits          = "$($s.TermHits)/$($s.TermTotal)"
        MatchedTerms      = ($s.MatchedTerms -join ", ")
        MissedTerms       = ($s.MissedTerms -join ", ")
        Transcript        = $j.transcript
    }
    $scored += $row
}

$scored | Select-Object File, Backend, Style, VocabCount, LoadMs, WarmMeanMs, Rtf, PeakPrivMiB, VramDeltaMiB, VerbatimWerRaw, VerbatimWerNumMap, CleanWerRaw, CleanWerNumMap, TermHits, RepFlag | Format-Table -AutoSize
if ($OutJson) {
    $scored | ConvertTo-Json -Depth 5 | Set-Content -Path $OutJson -Encoding UTF8
    Write-Host "Saved scored JSON: $OutJson"
}
