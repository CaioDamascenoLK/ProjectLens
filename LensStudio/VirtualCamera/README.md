# Webcam virtual

O Lens Studio publica o vídeo via **softcam** (https://github.com/tshino/softcam, MIT): um filtro DirectShow que aparece como **"DirectShow Softcam"**.

1. `Tools\get-softcam.ps1` → compila e coloca `softcam.dll` em `VirtualCamera\bin` (copiado ao lado do `LensStudio.exe` no build).
2. `Tools\register-virtualcam.ps1` (administrador, uma vez). O registro guarda o caminho absoluto da DLL: se mover a pasta, registre de novo. O instalador faz isso sozinho.
3. Para apps 32 bits, compile também Win32 e registre a DLL de 32 bits.

O Lens Studio envia quadros BGR24 no tamanho configurado (padrão 1920x1080, com letterbox). Sem sinal, envia um quadro escuro a 5 fps.
Substituto futuro: media source Media Foundation para `MFCreateVirtualCamera` (ver LIMITATIONS.md).
