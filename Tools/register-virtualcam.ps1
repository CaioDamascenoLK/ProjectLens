<#
  Registra (ou remove, com -Unregister) a webcam virtual do Lens Studio no Windows.
  Precisa de administrador. Registra o softcam.dll que fica ao lado do LensStudio.exe
  (ou em LensStudio\VirtualCamera\bin durante o desenvolvimento).
#>
param([string]$Dll, [switch]$Unregister)
$ErrorActionPreference = "Stop"
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argList = "-ExecutionPolicy Bypass -File `"$PSCommandPath`""
    if ($Dll) { $argList += " -Dll `"$Dll`"" }
    if ($Unregister) { $argList += " -Unregister" }
    Start-Process powershell -Verb RunAs -ArgumentList $argList
    exit
}
if (-not $Dll) {
    $root = Split-Path -Parent $PSScriptRoot
    $Dll = Join-Path $root "LensStudio\VirtualCamera\bin\softcam.dll"
}
if (-not (Test-Path $Dll)) { throw "softcam.dll nao encontrado em $Dll" }
$regArgs = @("/s")
if ($Unregister) { $regArgs += "/u" }
$regArgs += "`"$Dll`""
$p = Start-Process "$env:WINDIR\System32\regsvr32.exe" -ArgumentList $regArgs -Wait -PassThru
$code = $p.ExitCode
if ($code -ne 0) { throw "regsvr32 falhou ($code)" }
Write-Host ($(if ($Unregister) { "Webcam virtual removida." } else { "Webcam virtual registrada: $Dll" }))
Write-Host "Obs.: o registro guarda o CAMINHO da DLL. Se mover a pasta, registre de novo."
