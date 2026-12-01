<#
  Build completo do Lens Studio para Windows:
   1. baixa o FFmpeg se faltar;
   2. roda os testes do nucleo (protocolo, cripto, loopback);
   3. publica o executavel em dist\LensStudio (inclui runtime .NET: nao precisa instalar nada);
   4. gera o instalador se o Inno Setup 6 estiver instalado.
#>
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$studio = Join-Path $root "LensStudio"
if (-not (Test-Path (Join-Path $studio "ffmpeg\avcodec*.dll"))) { & (Join-Path $PSScriptRoot "get-ffmpeg.ps1") }

Write-Host "== Testes do nucleo =="
dotnet run --project (Join-Path $studio "LensStudio.Tests") -c Release
if ($LASTEXITCODE -ne 0) { throw "Testes falharam" }

Write-Host "== Publicando =="
$dist = Join-Path $root "dist\LensStudio"
dotnet publish (Join-Path $studio "LensStudio.App\LensStudio.App.csproj") -c Release -r win-x64 --self-contained true -o $dist
if ($LASTEXITCODE -ne 0) { throw "Publicacao falhou" }
$softcam = Join-Path $studio "VirtualCamera\bin\softcam.dll"
if (Test-Path $softcam) { Copy-Item $softcam $dist -Force } else { Write-Warning "softcam.dll ausente: rode Tools\get-softcam.ps1 para ter a webcam virtual." }
Copy-Item (Join-Path $PSScriptRoot "register-virtualcam.ps1") $dist -Force
Write-Host "Executavel: $dist\LensStudio.exe"

$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
if (Test-Path $iscc) {
    & $iscc (Join-Path $root "Installer\LensStudio.iss")
    Write-Host "Instalador gerado em dist\"
} else {
    Write-Host "Inno Setup 6 nao encontrado: instalador nao gerado (o executavel em dist\LensStudio funciona sozinho)."
}
