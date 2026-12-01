# Relatório de testes (v1.0.0-dev, 30/11/2026)

Ambiente de execução: Linux x64 (sandbox), .NET 8.0.134, Kotlin/JVM, FFmpeg 6.1 (libavcodec 60, com bindings FFmpeg.AutoGen 6.1 apenas para teste), decodificação por software.
**Este ambiente não tinha Android SDK, NuGet nem Windows.** Por isso o APK e o .exe **não foram gerados nem executados**. O que foi feito para reduzir o risco está listado abaixo.

## Executado e aprovado

| Suíte | Resultado |
|---|---|
| C# `LensStudio.Tests`: HKDF (RFC 5869), vetores AES-GCM e KDF idênticos ao Kotlin, rejeição de frame adulterado, Hello, pacotes de mídia, beacon, ClockSync, registro | 9/9 |
| Loopback C#↔C#: pareamento, troca de frames, retomada, código errado, pareamento fechado, PC desconhecido, chave divergente | 5/5 |
| **Interop real** C# (Studio) ↔ Kotlin (mesmos .kt do app, na JVM): pareamento, recepção de vídeo/áudio, eco de controle, retomada, código errado, cliente Kotlin ↔ servidor C# | 4/4 |
| JUnit `SecureChannelTest` (Kotlin) | 3/3 |
| **E2E** StudioEngine ↔ PhoneSimulator (H.264 1280x720@30 real, protocolo completo) | Todos os checks passaram |

E2E (120 s): 30 fps decodificados sem erros. Latência de captura→decodificação **mediana 7,9 ms, p95 8,9 ms, máx. 9,4 ms** (loopback, sem rede Wi-Fi e sem encoder do celular). RTT 0,2–0,6 ms. CPU 13–15% de um processo, 1280x720 em software. Após derrubar o "celular", entrou em *Reconectando* e **reconectou sozinho em ~2,0 s** com a chave guardada, e o vídeo voltou.

Estabilidade (~10 min contínuos): memória privada após GC de 284 MB → 288 MB, heap gerenciado estável em 24,5 MB. **Sem vazamento.** Nota: sem forçar o GC, o working set sobe ~125 MB em 2 min por coleta preguiçosa de LOH. Não é vazamento.

## Verificação estática (sem execução)

- Código Android inteiro compilado com kotlinc contra `android.jar` API 23 + coroutines: só sobraram erros de APIs mais novas que 23 (todas protegidas por `SDK_INT` e válidas no compileSdk 35). Nenhum erro de lógica ou tipo.
- Lens Studio Media: compilado contra o código-fonte do FFmpeg.AutoGen 9.0.1.1 (a versão real do pacote).
- WPF: code-behind compilado contra os assemblies de referência do WPF (gerados do repositório dotnet/wpf), com assinatura de todos os handlers da XAML checada. XAML validada por reflexão: elementos, atributos, propriedades anexadas, Setters e chaves de recurso.

## A validar no Galaxy A54 + PC (checklist)

1. Instalar o APK, tocar em Iniciar e conceder as permissões. O preview aparece?
2. PC encontra o celular (Wi-Fi). Pareia com o código. Reconecta sem código depois de fechar e abrir.
3. 1080p30: Diagnóstico → Copiar relatório e anotar fps, latência, descartes, CPU e decodificação GPU.
4. 1080p60 (se listado), 1440p e 4K: o que aparece na lista já foi validado pelo encoder do aparelho.
5. Todos os controles da aba Câmera (o A54 deve ter ISO/exposição manual, OIS e lanterna na traseira).
6. Filtros e perfis. Rotação 90° (vira retrato).
7. Áudio do celular → saída escolhida; nível; A/V skew na métrica "Descartes / A-V".
8. USB tethering: aparece como USB, latência menor.
9. Webcam virtual em OBS, Discord, Zoom, Chrome/Edge.
10. Estabilidade: 30 min a 1080p30, observando temperatura (o app avisa estado térmico ≥ 3) e memória.

Metas iniciais: 1080p30 estável e latência < 150 ms em LAN. **Só podem ser declaradas atingidas após esse checklist.**
