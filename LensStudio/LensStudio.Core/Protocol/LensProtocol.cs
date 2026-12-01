namespace LensStudio.Core.Protocol;

/// <summary>Constantes do protocolo Lens v1 (espelho de LensProtocol.kt). Ver Shared/Protocol/PROTOCOL.md.</summary>
public static class LensProtocol
{
    public const int Version = 1;
    public const int DiscoveryPort = 47800;
    public const int StreamPort = 47801;
    public const int MaxFrame = 8 * 1024 * 1024;

    public const byte ModePair = 1;
    public const byte ModeResume = 2;

    public const byte AuthMarker = 0xA1;
    public const byte ErrorMarker = 0xEE;

    public const int ErrUnknownPeer = 1;
    public const int ErrNotPairing = 2;
    public const int ErrBadAuth = 3;
    public const int ErrBusy = 4;
    public const int ErrVersion = 5;

    public const byte FrameControl = 1;
    public const byte FrameVideo = 2;
    public const byte FrameAudio = 3;

    public const byte VideoFlagKeyframe = 1;
    public const byte VideoFlagConfig = 2;

    public static readonly byte[] Magic = "LENS"u8.ToArray();

    public static string ErrorName(int code) => code switch
    {
        ErrUnknownPeer => "unknown_peer",
        ErrNotPairing => "not_pairing",
        ErrBadAuth => "bad_auth",
        ErrBusy => "busy",
        ErrVersion => "version",
        _ => $"error_{code}"
    };

    public static string ErrorMessagePt(int code) => code switch
    {
        ErrUnknownPeer => "O celular nao reconhece este PC. Pareie novamente com o codigo.",
        ErrNotPairing => "O celular nao esta em modo de pareamento. Toque em \"Parear\" no Lens Mobile.",
        ErrBadAuth => "Codigo de pareamento incorreto.",
        ErrBusy => "O celular ja esta transmitindo para outro computador.",
        ErrVersion => "Versoes incompativeis do protocolo.",
        _ => $"Erro {code}"
    };
}

public sealed class HandshakeException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}
