$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vsPath = & $vswhere -latest -products * -property installationPath
if (-not $vsPath) { throw "Visual Studio 2022 not found" }

$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"
$srcDir = $PSScriptRoot
$outDir = Join-Path (Split-Path -Parent $srcDir) "SinmaiDualSide\Assets"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$outDll = Join-Path $outDir "SinmaiDualSide.AudioBridge.dll"
$objDir = Join-Path $srcDir "obj"
New-Item -ItemType Directory -Force -Path $objDir | Out-Null

$cmd = "`"$vcvars`" && cl /nologo /utf-8 /LD /O2 /MT /W4 /WX /EHsc /std:c++17 /Fo`"$objDir\\`" `"$srcDir\AudioBridge.cpp`" /Fe`"$outDll`" /link /OPT:REF /OPT:ICF /PDB:`"$objDir\SinmaiDualSide.AudioBridge.pdb`" /IMPLIB:`"$objDir\SinmaiDualSide.AudioBridge.lib`""
cmd /c $cmd
if ($LASTEXITCODE -ne 0) { throw "AudioBridge native build failed ($LASTEXITCODE)" }
$fi = Get-Item $outDll
Write-Host "Built $outDll ($($fi.Length) bytes)"
