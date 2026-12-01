<#
  Baixa as DLLs compartilhadas do FFmpeg compativeis com o pacote FFmpeg.AutoGen usado
  pelo Lens Studio e as coloca em LensStudio\ffmpeg (copiadas para a pasta do .exe no build).

  A versao do FFmpeg PRECISA casar com a versao do pacote FFmpeg.AutoGen
  (LensStudio.Media.csproj). Padrao: 9.0.1 <-> FFmpeg.AutoGen 9.0.1.1.

  Uso:  powershell -ExecutionPolicy Bypass -File Tools\get-ffmpeg.ps1 [-Version 9.0.1]
#>
param([string]$Version = "9.0.1")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dest = Join-Path $root "LensStudio\ffmpeg"
$tmp = Join-Path $env:TEMP "lens-ffmpeg-$Version"
$zip = "$tmp.zip"
$url = "https://github.com/GyanD/codexffmpeg/releases/download/$Version/ffmpeg-$Version-full_build-shared.zip"

Write-Host "Baixando FFmpeg $Version ..."
Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
Expand-Archive -Path $zip -DestinationPath $tmp -Force
$bin = Get-ChildItem -Path $tmp -Recurse -Directory -Filter bin | Select-Object -First 1
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item "$($bin.FullName)\*.dll" $dest -Force
Remove-Item -Recurse -Force $tmp, $zip
Write-Host "DLLs do FFmpeg copiadas para $dest"
Get-ChildItem $dest -Filter "avcodec*.dll" | ForEach-Object { Write-Host "  $($_.Name)" }
