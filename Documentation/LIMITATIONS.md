# Limitações conhecidas e pendências

## Não validado
- **APK e .exe não foram compilados neste ambiente** (sem acesso ao Android SDK/NuGet). O código foi verificado por compilação parcial e testes (ver TEST-REPORT). Primeira build no Android Studio/Visual Studio pode exigir ajustes pequenos.

## Decisões com impacto
- **WebRTC não usado na v1**: transporte é TCP + canal cifrado próprio (justificativa em ARCHITECTURE.md). Em Wi-Fi com perda alta, TCP pode gerar picos de latência; mitigado por descarte até keyframe e bitrate adaptativo. Pendente: transporte UDP/QUIC ou WebRTC.
- **Webcam virtual DirectShow (softcam)**: funciona em OBS, Discord, Zoom, Teams clássico e Chromium. **Não aparece** no app Câmera do Windows nem em apps só-Media Foundation (novo Teams pode não listar). Pendente: media source para `MFCreateVirtualCamera` (Windows 11).
- **Microfone virtual**: o áudio sai em um dispositivo de reprodução; para virar microfone usa-se um cabo virtual (VB-CABLE). Driver próprio pendente.
- **H.265**: não implementado (só H.264), conforme a spec ("possibilidade futura").
- **Pareamento**: código de 8 dígitos sem PAKE; atacante ativo na LAN *durante o pareamento* poderia tentar força bruta offline. Pendente: SPAKE2/CPace. Após parear, chave de 256 bits.
- **Lentes físicas**: só as câmeras expostas em `getCameraIdList`; ultra-wide do A54 pode estar disponível como zoom < 1x na câmera lógica, depende da Samsung.
- **QR Code**: não implementado; pareamento é por código numérico.
- **Redução de ruído** do pipeline GPU é um blur simples ponderado; a do ISP (Camera2 NR) é a principal.
- **Sincronização A/V**: timestamps no mesmo relógio e medição de skew existem; o atraso automático do áudio para casar com o vídeo ainda não é aplicado (jitter buffer fixo de 60 ms).
- **ADB**: não necessário. Alternativa USB além do tethering (adb reverse) não implementada.
- **Android 16**: o app mira targetSdk 35; ao subir para 36 verificar regras novas de rede local.
