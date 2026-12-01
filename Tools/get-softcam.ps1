<#
  Baixa e compila o softcam (https://github.com/tshino/softcam, licenca MIT), o filtro
  DirectShow usado como webcam virtual do Lens Studio, e copia softcam.dll para
  LensStudio\VirtualCamera\bin.

  Requer Visual Studio 2022 com "Desenvolvimento para desktop com C++" e Windows SDK.
  Depois rode Tools\register-virtualcam.ps1 (como administrador) UMA vez.
#>
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path $env:TEMP "lens-softcam"
$out = Join-Path $root "LensStudio\VirtualCamera\bin"

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "Visual Studio 2022 nao encontrado (vswhere.exe ausente)." }
$msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "MSBuild nao encontrado. Instale a carga 'Desenvolvimento para desktop com C++'." }

if (Test-Path $work) { Remove-Item -Recurse -Force $work }
Write-Host "Baixando softcam..."
Invoke-WebRequest "https://github.com/tshino/softcam/archive/refs/heads/main.zip" -OutFile "$work.zip" -UseBasicParsing
Expand-Archive "$work.zip" -DestinationPath $work -Force
$src = Get-ChildItem $work -Directory | Select-Object -First 1

Write-Host "Compilando softcam (Release x64)..."
# Compila so o projeto "softcam" (e suas dependencias BaseClasses/softcamcore). Os projetos de
# teste do softcam (core_tests, dll_tests) precisam de pacotes NuGet e nao sao necessarios.
& $msbuild (Join-Path $src.FullName "softcam.sln") /t:softcam /p:Configuration=Release /p:Platform=x64 /m /v:minimal
if ($LASTEXITCODE -ne 0) { throw "Falha ao compilar o softcam" }

$dll = Get-ChildItem $src.FullName -Recurse -Filter softcam.dll | Where-Object { $_.FullName -match "x64\\Release" } | Select-Object -First 1
if (-not $dll) { throw "softcam.dll nao foi gerado" }
New-Item -ItemType Directory -Force -Path $out | Out-Null
Copy-Item $dll.FullName $out -Force
Write-Host "softcam.dll copiado para $out"
Write-Host "Agora rode (como administrador): Tools\register-virtualcam.ps1"