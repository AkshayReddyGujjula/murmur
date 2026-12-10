# Builds the throwaway local-ASR spike with the .NET Framework x64 csc (same flags as scripts/build.mjs).
# Output: build/spikes/LocalAsr/LocalAsrBench.exe (build/ is git-ignored). Run with --runtime <sherpa lib dir>.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Resolve-Path (Join-Path $here '..\..\..')
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "Windows .NET Framework x64 compiler is required: $csc" }
$out = Join-Path $root 'build\spikes\LocalAsr'
New-Item -ItemType Directory -Force $out | Out-Null
& $csc /nologo /target:exe /platform:x64 /codepage:65001 /warnaserror+ /optimize+ "/out:$(Join-Path $out 'LocalAsrBench.exe')" `
    (Join-Path $here 'SherpaNative.cs') (Join-Path $here 'LocalAsrBench.cs')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Built $(Join-Path $out 'LocalAsrBench.exe')"
