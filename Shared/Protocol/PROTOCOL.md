# Protocolo Lens v1

Implementações de referência (mantidas em espelho e testadas uma contra a outra):

- Kotlin: `LensMobile/app/src/main/java/com/projectlens/mobile/streaming/` (`LensProtocol.kt`, `LensCrypto.kt`, `SecureChannel.kt`, `MediaPackets.kt`)
- C#: `LensStudio/LensStudio.Core/Protocol/`

O plano de controle (JSON) e o plano de mídia (H.264 e PCM) são separados por tipo de frame, mas trafegam no mesmo canal TCP cifrado. Isso garante ordem e uma única autenticação.

## 1. Portas

| Porta | Protocolo | Uso |
|---|---|---|
| 47800 | UDP | Beacons de descoberta (celular → broadcast) |
| 47801 | TCP | Sessão (celular escuta, PC conecta) |

## 2. Descoberta

A cada 1 s, o celular envia para o endereço de broadcast de **cada** interface IPv4 ativa (Wi-Fi, hotspot, USB tethering), excluindo dados móveis:

```json
{"svc":"lens","v":1,"id":"<uuid do celular>","name":"Galaxy A54","model":"SM-A546E","port":47801,"link":"wifi|usb"}
```

`link` é `usb` quando a interface se chama `rndis*`, `usb*` ou `ncm*`. O PC lista USB primeiro. Entradas somem após 5 s sem beacon.

## 3. Framing

Todo frame TCP: `[u32 big-endian tamanho][corpo]`, com tamanho máximo de 8 MiB.

## 4. Handshake (texto puro, autenticado)

```
PC  -> celular : HELLO_C
celular -> PC  : HELLO_S        (ou ERRO)
PC  -> celular : AUTH_C         (prova do cliente)
celular -> PC  : AUTH_S         (ou ERRO)
```

**HELLO** (binário):

```
"LENS" | u8 versão(1) | u8 modo (1=pair, 2=resume) | 16 bytes nonce |
u16 len + chave pública ECDH P-256 (SubjectPublicKeyInfo DER) |
u16 len + id (UTF-8) | u16 len + nome (UTF-8)
```

**AUTH**: `0xA1 | 32 bytes HMAC`. **ERRO**: `0xEE | u8 código` (1 peer desconhecido, 2 pareamento fechado, 3 prova inválida, 4 ocupado, 5 versão).

### Derivação de chaves

```
psk        = modo pair   ? SHA256("lens-pair:" + dígitos do código)
                         : chave de pareamento guardada (32 bytes)
transcript = SHA256(HELLO_C || HELLO_S)        (bytes exatos do fio)
okm        = HKDF-SHA256(salt = nonceC || nonceS,
                         ikm  = ECDH(x) || psk,
                         info = "lens v1 keys" || transcript, L = 160)
kC2S = okm[0:32]   kS2C = okm[32:64]   macC = okm[64:96]   macS = okm[96:128]   pairKey = okm[128:160]
AUTH_C = HMAC-SHA256(macC, "client")      AUTH_S = HMAC-SHA256(macS, "server")
```

- O servidor só responde AUTH_S depois de validar AUTH_C. Prova errada gera erro 3 e conta uma falha. Após 3 falhas o celular troca o código.
- No modo pair, os dois lados guardam `pairKey` associado ao id do outro. As conexões seguintes usam o modo resume sem código.
- ECDH efêmero em toda sessão: as chaves de sessão têm sigilo futuro em relação à chave de pareamento.

## 5. Sessão cifrada

Corpo de cada frame após o handshake: `AES-256-GCM(chave da direção, nonce, [u8 tipo][payload])`, com a tag de 16 bytes anexada ao final.
O nonce tem 12 bytes: 4 bytes zero seguidos de um contador u64 big-endian por direção, começando em 0. Frame adulterado, reordenado ou repetido falha na autenticação e encerra a sessão.

| Tipo | Conteúdo |
|---|---|
| 1 CONTROL | JSON UTF-8 |
| 2 VIDEO | `u8 flags (1=keyframe, 2=config SPS/PPS) | i64 ptsUs | H.264 Annex-B` |
| 3 AUDIO | `i64 ptsUs | u32 sampleRate | u8 canais | PCM s16le` |

`ptsUs` usa o relógio `elapsedRealtime` (BOOTTIME) do celular para vídeo **e** áudio, o que permite sincronizar A/V e medir latência.

## 6. Mensagens de controle

### PC → celular

| type | Campos | Efeito |
|---|---|---|
| `getCaps` | | Reenvia `caps` |
| `configure` | `cameraId, width, height, fps, bitrate, adaptive, codec` | Reabre câmera/encoder se necessário |
| `start` / `stop` | | Liga/desliga o encoder (o preview local continua) |
| `keyframe` | | Pede um quadro IDR |
| `control` | `values: {zoom, afMode, focusDistance, aeMode, iso, exposureNs, evIndex, awbMode, stabilization, ois, torch, noiseReduction, triggerAf}` | Atualização parcial dos controles da Camera2 |
| `filters` | `filters: {nome: {on, value}}, mirror, rotation` | Pipeline de GPU |
| `audio` | `enabled, source, gain, sampleRate, noiseSuppression` | Captura de microfone |
| `ping` | `t` (µs do PC) | Responde `pong` |
| `bye` | | Encerramento limpo |

Filtros: `brightness, contrast, saturation, sharpness, temperature, tint, exposure, gamma, denoise`. Faixas em `ImageProfile.Spec` (C#) e `FilterParams` (Kotlin).

### Celular → PC

| type | Conteúdo |
|---|---|
| `caps` | `device{...}`, `cameras[]` (capacidades reais da Camera2 + `profiles` validados com o encoder), `codecs`, `audioSources`, `sampleRates` |
| `state` | `streaming`, `config` (inclui `outputWidth/Height` e nome do encoder), `controls`, `filters`, `audio` |
| `stats` (1 Hz) | `fps, bitrate, targetBitrate, currentBitrate, dropped, queueBytes, audioLevel (dBFS), thermal` |
| `pong` | `t` ecoado + `phoneUs` (elapsedRealtime em µs) |
| `error` | `message` |

## 7. Sincronização de relógio e latência

O PC envia `ping` a cada 1 s. Com `t0`, `phoneUs` e `t1` (chegada do pong): `offset = phoneUs − (t0+t1)/2`. Usa-se a amostra de menor RTT das últimas 10.
Latência por quadro = `agora_PC − (ptsUs − offset)`, medida após a decodificação. Inclui captura (a partir do timestamp do sensor), GPU, codificação, rede e decodificação. A UI mostra a mediana dos últimos 60 quadros.

## 8. Controle de congestionamento

- Celular: fila de envio priorizada (controle > áudio > vídeo). Se o vídeo enfileirado passar de ~0,35 s do bitrate atual, quadros não-chave são descartados até o próximo keyframe (pedido automaticamente).
- Bitrate adaptativo: a cada 1 s, com descarte ou fila acima da metade do limite, o bitrate cai 30%. Após 4 s estáveis, sobe 15% até o máximo configurado.
- PC: se a fila de decodificação passar de 8 quadros, descarta até o próximo keyframe e pede um IDR.
