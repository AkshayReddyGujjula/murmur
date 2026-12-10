$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $scriptDir 'AppRoutingProbe.cs'
$outDir = 'D:\murmur-dev\tmp\routing'
if (-not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Path $outDir | Out-Null
}
$outExe = Join-Path $outDir 'AppRoutingProbe.exe'

& $csc /nologo /platform:x64 /langversion:5 /target:exe /optimize- /debug+ "/out:$outExe" $src
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}
Write-Output "Built: $outExe"
