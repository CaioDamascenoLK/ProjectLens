# Project Lens

Transforma um celular Android em webcam para Windows.

- **Lens Mobile** (Android, Kotlin): Camera2, processamento de imagem na GPU (OpenGL ES), H.264 por hardware (MediaCodec), microfone, servidor seguro e descoberta automática por Wi-Fi e USB.
- **Lens Studio** (Windows, C#/.NET 8/WPF): descoberta, pareamento, decodificação H.264 (FFmpeg com D3D11VA), preview, controles remotos da câmera, perfis de imagem, áudio, métricas e **webcam virtual** (DirectShow via softcam) para OBS, Discord, Zoom e navegadores.

## Começo rápido

1. **Celular:** instale o APK (veja [BUILD.md](Documentation/BUILD.md)), abra o Lens Mobile e toque em **Iniciar**. Na primeira vez, o código de pareamento de 8 dígitos aparece sozinho na tela (depois, use **Parear**).
2. **PC:** abra o Lens Studio. O celular aparece em *Conexão → Dispositivos na rede*. Selecione-o, digite o código e clique em **Conectar**.
3. Nas próximas vezes, a conexão é automática e sem código.
4. Em OBS, Discord ou Zoom, escolha a câmera **"DirectShow Softcam"**.

USB: ligue o cabo e ative **Ancoragem USB** no celular. O dispositivo aparece marcado como USB.

## Status

| Recurso | Implementado | Validado aqui | Falta validar no aparelho |
|---|---|---|---|
| Protocolo, pareamento, AES-GCM, retomada | ✅ | ✅ 18 testes C#, 3 JUnit, interop Kotlin↔C# | ✔ no A54 |
| Descoberta UDP (Wi-Fi/USB) | ✅ | ✅ parser e simulador | ✔ |
| Camera2: lentes, resolução, FPS, zoom, foco, ISO, exposição, EV, WB, EIS/OIS, lanterna, NR | ✅ | typecheck | ✔ |
| Pipeline GPU (9 filtros, espelho, rotação) | ✅ | typecheck | ✔ |
| Encoder H.264, bitrate adaptativo, keyframes | ✅ | typecheck, teste instrumentado escrito | ✔ |
| Áudio (fontes, ganho, nível, NS, A/V pts) | ✅ | simulador | ✔ |
| Decodificação + preview + latência + reconexão | ✅ | ✅ E2E: 30 fps, ~8 ms, reconexão em 2 s, 10 min sem vazamento | ✔ D3D11VA |
| Webcam virtual (softcam) | ✅ | compila | ✔ |
| Interface WPF | ✅ | código e XAML verificados por compilação/reflexão | ✔ |

Detalhes em [TEST-REPORT.md](Documentation/TEST-REPORT.md) e [LIMITATIONS.md](Documentation/LIMITATIONS.md).

## Documentação

- [Arquitetura e decisões](Documentation/ARCHITECTURE.md)
- [Protocolo](Shared/Protocol/PROTOCOL.md)
- [Instalação e compilação](Documentation/BUILD.md)
- [Relatório de testes](Documentation/TEST-REPORT.md)
- [Limitações e pendências](Documentation/LIMITATIONS.md)
- [Diagnóstico](Documentation/DIAGNOSTICS.md)
- [Guia de desenvolvimento](Documentation/DEVELOPMENT.md)
