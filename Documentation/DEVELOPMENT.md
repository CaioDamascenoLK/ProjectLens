# Guia de desenvolvimento

- **Protocolo é espelhado** em Kotlin e C#. Qualquer mudança em `LensCrypto`/`SecureChannel` precisa ser feita nos dois lados e validada com `Tools/interop/run-interop.sh` (os vetores fixos em `InteropHarness.kt` e `LensStudio.Tests` precisam continuar iguais).
- Os arquivos `LensProtocol.kt`, `LensCrypto.kt`, `SecureChannel.kt`, `MediaPackets.kt` **não podem importar `android.*`** (são testados na JVM pura).
- `LensService` roda toda a orquestração num dispatcher de thread única; não chame câmera/encoder de outras threads.
- `GlPipeline.runSync` bloqueia até a thread GL executar; não chame de dentro de callbacks GL.
- No PC, `LensStudio.Core` não tem dependências (multiplataforma); `LensStudio.Media` não conhece WPF; a UI só assina eventos do `StudioEngine`.
- **Simulador**: `Tools/PhoneSimulator` fala o protocolo real; use para desenvolver o Studio sem celular.
- Nova mensagem de controle: documentar em `Shared/Protocol/PROTOCOL.md`, tratar em `LensService.handleControl`, expor em `StudioEngine`.
- Novo filtro: adicionar em `ImageProfile.Spec` (C#), `FilterParams` + shader (Kotlin) com o mesmo nome e faixa.
