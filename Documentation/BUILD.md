# Instalação e compilação

## Dependências

| Componente | Dependência | Por quê |
|---|---|---|
| Lens Mobile | Android Studio (JDK 17, SDK 35), AGP 8.7.3, Kotlin 2.1, `kotlinx-coroutines-android` 1.9 | Única lib de runtime. O resto usa a plataforma (Camera2, MediaCodec, EGL, AudioRecord, JCA) |
| Lens Studio | .NET 8 SDK, Visual Studio 2022 (ou `dotnet` CLI) | WPF |
| | `FFmpeg.AutoGen` 9.0.1.1 + DLLs FFmpeg 9.0.1 (GyanD, LGPL/GPL) | Decodificação H.264 madura, com D3D11VA |
| | `NAudio.WinMM` 2.2.1 (MIT) | Saída de áudio |
| | softcam (MIT), compilado de fonte | Webcam virtual DirectShow |

> Se `FFmpeg.AutoGen 9.0.1.1` não existir no NuGet quando você restaurar, use a versão 9.x mais recente e rode `Tools\get-ffmpeg.ps1 -Version <mesma versão>`. **As duas versões precisam casar.**

## Lens Mobile (APK)

1. Abra a pasta `LensMobile` no Android Studio. Ele baixa o Gradle 8.11.1 e o SDK. Aceite eventuais sugestões de atualização do AGP.
2. Ative a **depuração USB** no A54 (Configurações → Sobre o telefone → toque 7× em "Número da versão" → Opções do desenvolvedor).
3. Clique em Run, ou rode `Tools\build-android.ps1` (gera `dist\LensMobile-debug.apk` e roda os testes JVM).
4. Testes no aparelho: `gradlew connectedAndroidTest` (descoberta de câmeras e encoder 720p).

## Lens Studio (Windows)

Rode no PowerShell, na raiz do projeto:

```powershell
Tools\get-ffmpeg.ps1          # DLLs do FFmpeg -> LensStudio\ffmpeg
Tools\get-softcam.ps1         # compila softcam.dll (requer VS 2022 com C++)
Tools\register-virtualcam.ps1 # registra a webcam virtual (pede administrador, uma vez)
Tools\build-windows.ps1       # testes + dist\LensStudio\LensStudio.exe (+ instalador se houver Inno Setup 6)
```

Para desenvolver, abra `LensStudio\LensStudio.sln` e defina **LensStudio.App** como projeto de inicialização.

Firewall: na primeira execução, o Windows pergunta sobre o acesso à rede. Permita em **redes privadas**, para receber os beacons UDP 47800. O instalador já cria essa regra.

## Testes

```powershell
dotnet run --project LensStudio\LensStudio.Tests -c Release           # núcleo
# E2E (sem celular): gere um vídeo e rode contra o simulador
ffmpeg -f lavfi -i testsrc2=size=1280x720:rate=30 -t 10 -c:v libx264 -preset veryfast -tune zerolatency -x264-params aud=1:keyint=60 -bsf:v h264_mp4toannexb -f h264 teste.h264
dotnet build Tools\PhoneSimulator -c Release
dotnet run --project LensStudio\LensStudio.E2E -c Release -- Tools\PhoneSimulator\bin\Release\net8.0\PhoneSimulator.dll teste.h264 60
```

Linux, macOS ou WSL: `Tools/interop/run-interop.sh` compila o núcleo Kotlin e roda a interoperabilidade com o C#.
