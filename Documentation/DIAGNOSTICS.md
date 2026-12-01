# Diagnóstico

- **Logs do PC:** `%APPDATA%\LensStudio\logs\lens-AAAAMMDD.log` (botão "Abrir pasta de logs"). "Copiar relatório" junta métricas + últimas 80 linhas.
- **Logs do celular:** `adb logcat -s LensService LensServer LensSession LensCamera LensEncoder LensGl LensAudio LensBeacon`.
- **Configurações/chaves do PC:** `%APPDATA%\LensStudio\settings.json`, `devices.json` (chaves protegidas por DPAPI).

| Sintoma | Causa provável | Ação |
|---|---|---|
| Celular não aparece na lista | Firewall bloqueando UDP 47800, rede "Pública", isolamento de clientes no roteador | Permitir em rede privada; usar IP manual (aparece no celular) |
| "Codigo de pareamento incorreto" | Código expirou (5 min) ou foi trocado após 3 erros | Tocar em Parear de novo |
| "O celular nao reconhece este PC" | Confiança apagada no celular | Parear novamente |
| "DLLs do FFmpeg nao encontradas" | Falta `Tools\get-ffmpeg.ps1` | Rodar e recompilar |
| Webcam virtual "Erro: softcam.dll..." | DLL ausente ou não registrada | `get-softcam.ps1` + `register-virtualcam.ps1` |
| Apps não listam a câmera | App usa só Media Foundation | Ver LIMITATIONS |
| Descartes subindo / latência alta | Wi-Fi congestionado (2,4 GHz) | 5 GHz ou USB; reduzir bitrate/resolução |
| Decodificação "CPU" | Driver sem D3D11VA ou opção desligada | Atualizar driver NVIDIA; marcar opção e reconectar |
| Aviso térmico | Celular quente | Reduzir FPS/resolução, tirar capinha |
