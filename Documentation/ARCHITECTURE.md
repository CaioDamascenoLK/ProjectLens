# Arquitetura do Project Lens

```
┌──────────────────────────── Lens Mobile (Android, Kotlin) ────────────────────────────┐
│ Camera2 ──► SurfaceTexture (OES) ──► GlPipeline (shader de ajustes, GPU) ─┬─► MediaCodec H.264 (Surface) ─┐
│   ▲ controles (zoom, foco, ISO...)                                         └─► preview na tela              │
│ AudioRecord ──► ganho/nível ──► PCM ─────────────────────────────────────────────────────┐              │
│ LensService (foreground, coroutines em thread única) orquestra tudo                       ▼              ▼
│ StreamServer ◄── SecureChannel (ECDH + PSK + AES-GCM) ◄── fila priorizada (controle > áudio > vídeo)      │
│ BeaconSender (UDP broadcast em Wi-Fi e USB tethering)                                                     │
└──────────────────────────────────────────────┬────────────────────────────────────────────────────────────┘
                                               │ TCP 47801 (LAN ou rede USB)
┌──────────────────────────── Lens Studio (Windows, C#/.NET 8) ─────────────────────────┐
│ LensStudio.Core   : protocolo, cripto, LensConnection, SessionManager (reconexão), Discovery,      │
│                     DeviceRegistry (chaves com DPAPI), StudioSettings, Log                          │
│ LensStudio.Media  : StudioEngine ─► H264Decoder (FFmpeg, D3D11VA → fallback CPU) ─► BGR24 ─┬─► SoftcamSender (webcam virtual)
│                     AudioPlayer (NAudio)                                                     └─► preview WPF
│ LensStudio.App    : interface WPF (tema escuro roxo/azul)                                              │
└────────────────────────────────────────────────────────────────────────────────────────┘
```

## Decisões técnicas e justificativas

### Transporte: TCP + canal cifrado próprio em vez de WebRTC

A especificação pedia WebRTC como transporte principal. Depois de avaliar, a v1 usa um protocolo próprio sobre TCP:

1. **Sem dupla codificação.** O MediaCodec produz H.264 Annex-B, que vai direto para o fio. Com WebRTC no Android, o caminho padrão (`org.webrtc`) recodifica a partir de `VideoFrame`s. Usar o encoder de hardware com controle de bitrate é possível, mas exige um `VideoEncoderFactory` customizado e aumenta a superfície de erro.
2. **Lado Windows.** Não existe biblioteca WebRTC .NET madura com decodificação H.264 por hardware e acesso aos quadros. SIPSorcery não decodifica H.264 nativamente, e o libwebrtc nativo exige uma build C++ grande.
3. **LAN e USB apenas.** Sem NAT, ICE/STUN/TURN não agrega nada. O requisito "não expor pela internet" fica mais simples de garantir.
4. **Latência.** Em LAN, TCP com `TCP_NODELAY`, fila com descarte até o keyframe e bitrate adaptativo mantém a latência baixa (medida: 8 ms de rede+decodificação no teste local; ver TEST-REPORT).

O custo é o head-of-line blocking do TCP em Wi-Fi ruim. A mitigação é o descarte por backlog e o bitrate adaptativo. A migração para WebRTC (ou um transporte UDP/QUIC) está registrada como evolução em LIMITATIONS.md. O plano de controle já é independente do transporte.

### Segurança

Usamos pareamento com código de 8 dígitos, ECDH P-256 efêmero, HKDF e AES-256-GCM por direção. O código nunca trafega: as duas pontas provam que o conhecem via HMAC sobre o transcript.
Limitação documentada: um atacante **ativo** presente na rede **durante o pareamento** poderia tentar descobrir o código offline (10⁸ possibilidades). A solução definitiva é um PAKE (SPAKE2/CPace), pendente. Depois do pareamento, a chave de 256 bits elimina esse vetor.
Chaves em repouso: Android Keystore (celular) e DPAPI (PC). Nenhuma transmissão começa sem o usuário tocar em "Iniciar" no celular, e um PC só entra se estiver pareado ou se a janela de pareamento estiver aberta.

### Processamento de imagem na GPU do celular

Os filtros (brilho, contraste, saturação, nitidez, temperatura, matiz, exposição, gama, redução de ruído, espelho, rotação) rodam em um único fragment shader entre a câmera e o encoder. Vantagens: custo zero no PC, nenhuma cópia para a CPU e nenhum Bitmap. O vídeo que chega ao PC já está processado, então OBS e Discord recebem a mesma imagem do preview.

### Decodificação no PC

Usa FFmpeg (libavcodec) via FFmpeg.AutoGen, com D3D11VA (GPU) quando disponível e fallback para software. `thread_type = slice` e `LOW_DELAY` evitam o buffer de quadros. A saída é convertida uma única vez para BGR24 no tamanho da webcam virtual (com letterbox), e o mesmo buffer alimenta o preview e a câmera virtual.

### Webcam virtual

Usa o **softcam** (MIT), um filtro DirectShow registrado no sistema que aparece como "DirectShow Softcam" para OBS, Discord, Zoom, Teams clássico e navegadores Chromium. A alternativa nativa do Windows 11 (`MFCreateVirtualCamera`) exige uma DLL COM de *media source* carregada pelo Frame Server. É o caminho certo para o app Câmera do Windows e para o novo Teams, e fica como próxima etapa (ver LIMITATIONS.md). O componente está isolado em `LensStudio.Media/VirtualCamera`.

### Áudio

O PCM 16 bits mono é enviado sem compressão (~96 KB/s a 48 kHz, irrelevante em LAN). Assim não há codec nem latência extra. No PC, o NAudio reproduz no dispositivo escolhido. Para virar "microfone" em outros apps, o usuário escolhe um cabo virtual (VB-CABLE). Um driver de microfone virtual próprio fica fora do escopo da v1.

## Threads

| Componente | Threads |
|---|---|
| LensService | `lens-control` (coroutines, toda a orquestração), `lens-camera` (callbacks Camera2), `lens-gl` (EGL/render), `lens-encoder` (drain), `lens-audio`, `lens-send`, `lens-recv`, `lens-accept`, `lens-beacon` |
| StudioEngine | recepção (LensConnection), decodificação (Channel → H264Decoder), stats (1 Hz), quadro ocioso para a webcam virtual, UI (Dispatcher) |

## Estrutura do repositório

```
ProjectLens/
├── LensMobile/                 app Android (Gradle; um módulo "app" com os pacotes da spec)
│   └── app/src/main/java/com/projectlens/mobile/
│       ├── app/                MainActivity (UI)
│       ├── service/            LensService (orquestração em primeiro plano)
│       ├── camera/             CameraCapabilities, CameraController (Camera2)
│       ├── processing/         GlPipeline (EGL + shader)
│       ├── encoder/            VideoEncoder (MediaCodec)
│       ├── audio/              AudioCapture
│       ├── streaming/          protocolo, cripto, servidor, descoberta
│       └── settings/           LensSettings (prefs + Keystore)
├── LensStudio/
│   ├── LensStudio.Core/        protocolo/cripto/conexão/descoberta/config/log (sem dependências)
│   ├── LensStudio.Media/       StudioEngine, decoder, webcam virtual, áudio, métricas
│   ├── LensStudio.App/         WPF
│   ├── LensStudio.Tests/       testes do núcleo + interoperabilidade com o Kotlin
│   ├── LensStudio.E2E/         teste ponta a ponta do motor contra o simulador
│   └── VirtualCamera/          softcam.dll (gerado por Tools/get-softcam.ps1)
├── Shared/Protocol/PROTOCOL.md
├── Tools/                      scripts de build, simulador de celular, harness de interop
├── Installer/                  script Inno Setup
└── Documentation/
```

A spec sugeria pastas `capture/` e `Camera/` separadas. No Android, a captura é o próprio `CameraController` + `GlPipeline`, então `capture/` virou desnecessária. No PC, os controles de câmera são mensagens do protocolo e vivem em `StudioEngine` e na UI.
