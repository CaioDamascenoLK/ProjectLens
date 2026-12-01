using System.Buffers.Binary;

namespace LensStudio.Core.Protocol;

/// <summary>Frame de video H.264 Annex-B. PtsUs esta no relogio monotonic do celular.</summary>
public readonly record struct VideoPacket(byte Flags, long PtsUs, ReadOnlyMemory<byte> Data)
{
    public bool IsKeyframe => (Flags & LensProtocol.VideoFlagKeyframe) != 0;
    public bool IsConfig => (Flags & LensProtocol.VideoFlagConfig) != 0;

    public static VideoPacket Parse(byte[] p)
    {
        if (p.Length < 9) throw new IOException("Pacote de video curto");
        return new VideoPacket(p[0], BinaryPrimitives.ReadInt64BigEndian(p.AsSpan(1)), p.AsMemory(9));
    }

    public static byte[] Build(byte flags, long ptsUs, ReadOnlySpan<byte> data)
    {
        var b = new byte[9 + data.Length];
        b[0] = flags;
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(1), ptsUs);
        data.CopyTo(b.AsSpan(9));
        return b;
    }
}

/// <summary>Bloco de audio PCM s16le intercalado.</summary>
public readonly record struct AudioPacket(long PtsUs, int SampleRate, int Channels, ReadOnlyMemory<byte> Pcm)
{
    public static AudioPacket Parse(byte[] p)
    {
        if (p.Length < 13) throw new IOException("Pacote de audio curto");
        return new AudioPacket(
            BinaryPrimitives.ReadInt64BigEndian(p),
            BinaryPrimitives.ReadInt32BigEndian(p.AsSpan(8)),
            p[12],
            p.AsMemory(13));
    }

    public static byte[] Build(long ptsUs, int sampleRate, int channels, ReadOnlySpan<byte> pcm)
    {
        var b = new byte[13 + pcm.Length];
        BinaryPrimitives.WriteInt64BigEndian(b, ptsUs);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(8), sampleRate);
        b[12] = (byte)channels;
        pcm.CopyTo(b.AsSpan(13));
        return b;
    }
}
