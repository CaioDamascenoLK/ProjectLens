; Instalador do Lens Studio (Inno Setup 6). Gerado por Tools\build-windows.ps1.
#define AppVersion "1.0.0"

[Setup]
AppId={{8D1B6E2A-5C3F-4E7A-9B1D-2F4C6A8E0B13}
AppName=Lens Studio
AppVersion={#AppVersion}
AppPublisher=Project Lens
DefaultDirName={autopf}\Lens Studio
DefaultGroupName=Lens Studio
OutputDir=..\dist
OutputBaseFilename=LensStudio-Setup-{#AppVersion}
SetupIconFile=..\LensStudio\LensStudio.App\Assets\lens.ico
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Files]
Source: "..\dist\LensStudio\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\Lens Studio"; Filename: "{app}\LensStudio.exe"
Name: "{autodesktop}\Lens Studio"; Filename: "{app}\LensStudio.exe"

[Run]
; Webcam virtual (DirectShow) e regras de firewall somente para redes privadas.
Filename: "{sys}\regsvr32.exe"; Parameters: "/s ""{app}\softcam.dll"""; Flags: runhidden; Check: FileExists(ExpandConstant('{app}\softcam.dll'))
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""Lens Studio (descoberta)"" dir=in action=allow protocol=UDP localport=47800 profile=private"; Flags: runhidden
Filename: "{app}\LensStudio.exe"; Description: "Abrir o Lens Studio"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\regsvr32.exe"; Parameters: "/s /u ""{app}\softcam.dll"""; Flags: runhidden; RunOnceId: "UnregSoftcam"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Lens Studio (descoberta)"""; Flags: runhidden; RunOnceId: "DelFw"
