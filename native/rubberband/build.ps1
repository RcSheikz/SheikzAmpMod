# Builds native\rubberband\rbwrap.dll (x64) from Rubber Band v4.0.0 source + our small C wrapper.
# Needs: git, Visual Studio 2022 with the "Desktop development with C++" workload.
#
#   powershell -ExecutionPolicy Bypass -File native\rubberband\build.ps1
#
# The Rubber Band source is cloned into a temp folder (not into the repo).
param(
    [string]$SourceDir = (Join-Path $env:TEMP "rubberband-v4.0.0-src"),
    [string]$Tag = "v4.0.0"
)
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

if (-not (Test-Path $SourceDir)) {
    git clone --depth 1 --branch $Tag https://github.com/breakfastquay/rubberband.git $SourceDir
}

$vsdev = "C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\Tools\VsDevCmd.bat"
if (-not (Test-Path $vsdev)) { throw "VsDevCmd.bat not found - install Visual Studio 2022 C++ tools." }

$out = Join-Path $here "rbwrap.dll"
$obj = Join-Path $env:TEMP "rbwrap-obj"
New-Item -ItemType Directory -Force $obj | Out-Null

$cmd = "`"$vsdev`" -arch=x64 -no_logo && cl /nologo /O2 /LD /EHsc /std:c++17 /MT /DNDEBUG /DNOMINMAX " +
       "/I`"$SourceDir`" `"$here\rbwrap.cpp`" `"$SourceDir\single\RubberBandSingle.cpp`" " +
       "/Fo:`"$obj\\`" /Fe:`"$out`" /link /DLL"
cmd /c $cmd
if (-not (Test-Path $out)) { throw "Build failed." }
Write-Host "Built $out"
