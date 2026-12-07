# CharmCLI (Voxelight): makes the release zip  dist\CharmCLI-<version>-win-x64.zip  (+ .sha256) - a self-contained build (no .NET install
# needed) WITHOUT Oodle (oo2core_*.dll: Voxelight never ships it; CharmCLI loads the user's copy, -oodle). Also used by the GitHub workflow.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$cli = [regex]::Match((Get-Content 'Charm\VoxelightCli.cs' -Raw), 'CliVersion = "(\d+)"').Groups[1].Value
$charm = if ($env:CHARM_VERSION) { $env:CHARM_VERSION } else { '3.3.8' }
$ver = "$charm-cli$cli"
$out = Join-Path $root 'dist\CharmCLI'
$zip = Join-Path $root "dist\CharmCLI-$ver-win-x64.zip"
Write-Host "CharmCLI $ver -> $zip"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force (Split-Path $zip) | Out-Null
dotnet publish Charm\Charm.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
# no Oodle, no stray state from a development run
Get-ChildItem $out -Recurse -Filter 'oo2core*.dll' | Remove-Item -Force
foreach ($d in 'PackagePathsCaches', 'hlsl_temp', 'Logs') { if (Test-Path (Join-Path $out $d)) { Remove-Item (Join-Path $out $d) -Recurse -Force } }
if (Test-Path (Join-Path $out 'config.json')) { Remove-Item (Join-Path $out 'config.json') -Force }
if (-not (Test-Path (Join-Path $out 'Charm.exe'))) { throw 'no Charm.exe in the publish folder' }
# 2026-12-07 (Voxelight sandbox test on a fresh Windows: "Unable to load DLL 'ThirdParty/FbxWrapperNative' or one of its dependencies"):
# FbxWrapperNative, DirectXTexNetImpl, assimp and librevorb need the Visual C++ runtime, which a fresh Windows does not have (most gaming PCs do).
# Its DLLs go next to Charm.exe and into ThirdParty\ (Microsoft allows this "app-local" copy), taken from Visual Studio's redistributable folder.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio (C++ tools) not found: the Visual C++ runtime DLLs cannot be added' }
$crt = Get-ChildItem (Join-Path $vs 'VC\Redist\MSVC\*\x64\Microsoft.VC14*.CRT') -Directory -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
$omp = Get-ChildItem (Join-Path $vs 'VC\Redist\MSVC\*\x64\Microsoft.VC14*.OpenMP') -Directory -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
if (-not $crt -or -not $omp) { throw "Visual C++ redistributable folders not found under $vs\VC\Redist\MSVC" }
$rt = @((Join-Path $crt.FullName 'msvcp140.dll'), (Join-Path $crt.FullName 'vcruntime140.dll'), (Join-Path $crt.FullName 'vcruntime140_1.dll'), (Join-Path $omp.FullName 'vcomp140.dll'))
foreach ($f in $rt) {
  if (-not (Test-Path $f)) { throw "missing $f" }
  Copy-Item $f $out -Force; Copy-Item $f (Join-Path $out 'ThirdParty') -Force
}
Write-Host "Visual C++ runtime added from $($crt.FullName)"
if (Get-ChildItem $out -Recurse -Filter 'oo2core*' ) { throw 'Oodle is still in the publish folder' }
# source and licence (GPLv3: the zip says where its source is)
Copy-Item 'LICENSE' (Join-Path $out 'LICENSE.txt') -ErrorAction SilentlyContinue
Set-Content (Join-Path $out 'CHARMCLI_README.txt') "CharmCLI $ver - Voxelight's copy of Charm (MontagueM/Charm, GPLv3) without a window.`r`nSource: the CharmCLI repository (branch voxelight-cli).`r`nOodle (oo2core_*_win64.dll) is NOT included: it comes with the game / with Charm."
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip -CompressionLevel Optimal
$h = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
Set-Content "$zip.sha256" "$h *$(Split-Path $zip -Leaf)" -Encoding ascii
$mb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "OK: $zip ($mb MB)  sha256 $h"
