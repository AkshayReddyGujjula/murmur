$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}
$outExe = Join-Path $dir "TranscribeBench.exe"
$src1 = Join-Path $dir "TranscribeNative.cs"
$src2 = Join-Path $dir "Program.cs"

Write-Host "Compiling TranscribeBench.exe with $csc..."
& $csc /nologo /platform:x64 /optimize+ /warn:4 /target:exe "/out:$outExe" $src1 $src2
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}
Write-Host "Built: $outExe"
