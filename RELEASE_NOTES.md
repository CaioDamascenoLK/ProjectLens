## Project Lens v1.1.0

### Corrigido
- **FPS caindo com o app em segundo plano.**
  - **Lens Studio (PC):** sai do "modo de eficiência" que o Windows 11 aplica a janelas minimizadas, roda com prioridade acima do normal e decodifica numa thread dedicada.
  - **Lens Mobile (celular):** as threads de câmera, GPU, encoder, envio e áudio agora usam prioridade de vídeo. Na primeira vez em que você toca em Iniciar, o app pede para rodar sem restrição de bateria. Aceite para o FPS não cair com a tela apagada.
- Proporção da imagem corrigida (não fica mais achatada com o celular em pé).
- Trocar a câmera pelo PC agora aplica na hora.

### Como instalar
- **Celular:** baixe `LensMobile-v1.1.0.apk`. **Só desta vez**, desinstale a versão anterior antes, porque o APK passou a ter uma assinatura fixa. Depois, é só parear de novo com o código. Da próxima versão em diante, a atualização instala por cima e mantém o pareamento.
- **PC:** extraia `LensStudio-v1.1.0-win-x64.zip` numa pasta fixa e abra o `LensStudio.exe`. Se mudar a pasta de lugar, rode `register-virtualcam.ps1` de novo para a webcam virtual.
