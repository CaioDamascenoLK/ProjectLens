<#
  Compila o APK de desenvolvimento do Lens Mobile e roda os testes JVM.
  Requer Android Studio (JDK 17 + Android SDK 35). Alternativa: abrir LensMobile no Android Studio.
#>
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location (Join-Path $root "LensMobile")
try {
    .\gradlew.bat test assembleDebug
    if ($LASTEXITCODE -ne 0) { throw "Build Android falhou" }
    $apk = "app\build\outputs\apk\debug\app-debug.apk"
    New-Item -ItemType Directory -Force -Path (Join-Path $root "dist") | Out-Null
    Copy-Item $apk (Join-Path $root "dist\LensMobile-debug.apk") -Force
    Write-Host "APK: dist\LensMobile-debug.apk"
    Write-Host "Instalar no celular conectado por USB (depuracao USB ligada): adb install -r dist\LensMobile-debug.apk"
} finally { Pop-Location }
