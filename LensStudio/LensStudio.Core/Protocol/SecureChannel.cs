using System.Buffers.Binary;
using System.Text;

namespace LensStudio.Core.Protocol;

public interface ITrustStore
{
    byte[]? KeyFor(string peerId);
    void Save(string peerId, string peerName, byte[] key);
}

public sealed record LocalIdentity(string Id, string Name);

public readonly record struct Frame(byte Type, byte[] Payload);

/// <summary>
/// Canal autenticado e cifrado (espelho de SecureChannel.kt).
/// Fio: [u32 BE tamanho][corpo]; apos o handshake, corpo = AES-GCM([u8 tipo][payload]).
/// </summary>
public sealed class SecureChannel : IDisposable
{
    private readonly Stream _stream;
    private readonly LensCrypto.FrameCipher _send;
    private readonly LensCrypto.FrameCipher _recv;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public string PeerId { get; }
    public string PeerName { get; }
    public bool NewlyPaired { get; }

    private SecureChannel(Stream stream, byte[] sendKey, byte[] recvKey, string peerId, string peerName, bool newlyPaired)
    {
        _stream = stream;
        _send = new LensCrypto.FrameCipher(sendKey);
        _recv = new LensCrypto.FrameCipher(recvKey);
        PeerId = peerId;
        PeerName = peerName;
        NewlyPaired = newlyPaired;
    }

    public async Task SendAsync(byte type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var plain = new byte[1 + payload.Length];
        plain[0] = type;
        payload.Span.CopyTo(plain.AsSpan(1));
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A cifragem acontece sob o lock para que a ordem dos nonces seja a ordem no fio.
            var enc = _send.Encrypt(plain);
            await WriteRawAsync(_stream, enc, ct).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    public async Task<Frame> ReceiveAsync(CancellationToken ct = default)
    {
        var body = await ReadRawAsync(_stream, ct).ConfigureAwait(false);
        byte[] plain;
        try { plain = _recv.Decrypt(body); }
        catch (Exception e) { throw new IOException("Falha de autenticacao do frame", e); }
        if (plain.Length == 0) throw new IOException("Frame vazio");
        return new Frame(plain[0], plain[1..]);
    }

    public void Dispose()
    {
        _send.Dispose();
        _recv.Dispose();
        _stream.Dispose();
    }

    // ---------------------------------------------------------------- Hello

    public sealed record Hello(int Version, int Mode, byte[] Nonce, byte[] PublicKey, string Id, string Name)
    {
        public byte[] Encode()
        {
            using var ms = new MemoryStream();
            ms.Write(LensProtocol.Magic);
            ms.WriteByte((byte)Version);
            ms.WriteByte((byte)Mode);
            ms.Write(Nonce);
            WriteBlob(ms, PublicKey);
            WriteBlob(ms, Encoding.UTF8.GetBytes(Id));
            WriteBlob(ms, Encoding.UTF8.GetBytes(Name));
            return ms.ToArray();
        }

        public static Hello Decode(byte[] b)
        {
            var span = b.AsSpan();
            if (span.Length < 22 || !span[..4].SequenceEqual(LensProtocol.Magic)) throw new IOException("Magic invalido");
            int version = span[4], mode = span[5];
            var nonce = span.Slice(6, 16).ToArray();
            int pos = 22;
            var pub = ReadBlob(span, ref pos);
            var id = Encoding.UTF8.GetString(ReadBlob(span, ref pos));
            var name = Encoding.UTF8.GetString(ReadBlob(span, ref pos));
            return new Hello(version, mode, nonce, pub, id, name);
        }

        private static void WriteBlob(Stream s, byte[] b)
        {
            if (b.Length > 0xFFFF) throw new IOException("Campo grande demais");
            Span<byte> len = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)b.Length);
            s.Write(len);
            s.Write(b);
        }

        private static byte[] ReadBlob(ReadOnlySpan<byte> s, ref int pos)
        {
            if (pos + 2 > s.Length) throw new IOException("Hello truncado");
            int n = BinaryPrimitives.ReadUInt16BigEndian(s[pos..]);
            pos += 2;
            if (pos + n > s.Length) throw new IOException("Hello truncado");
            var r = s.Slice(pos, n).ToArray();
            pos += n;
            return r;
        }
    }

    // ---------------------------------------------------------------- framing

    public static async Task<byte[]> ReadRawAsync(Stream s, CancellationToken ct)
    {
        var hdr = new byte[4];
        try { await s.ReadExactlyAsync(hdr, ct).ConfigureAwait(false); }
        catch (EndOfStreamException e) { throw new IOException("Conexao encerrada", e); }
        int len = BinaryPrimitives.ReadInt32BigEndian(hdr);
        if (len < 0 || len > LensProtocol.MaxFrame) throw new IOException($"Tamanho de frame invalido: {len}");
        var body = new byte[len];
        await s.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return body;
    }

    public static async Task WriteRawAsync(Stream s, byte[] body, CancellationToken ct)
    {
        var buf = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(buf, body.Length);
        body.CopyTo(buf, 4);
        await s.WriteAsync(buf, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    private static readonly byte[] ClientLabel = "client"u8.ToArray();
    private static readonly byte[] ServerLabel = "server"u8.ToArray();

    private static void ThrowIfError(byte[] b)
    {
        if (b.Length == 2 && b[0] == LensProtocol.ErrorMarker)
            throw new HandshakeException(b[1], "Par recusou: " + LensProtocol.ErrorName(b[1]));
    }

    private static byte[] AuthMessage(byte[] mac)
    {
        var b = new byte[33];
        b[0] = LensProtocol.AuthMarker;
        mac.CopyTo(b, 1);
        return b;
    }

    private static async Task<byte[]> ReadAuthAsync(Stream s, CancellationToken ct)
    {
        var b = await ReadRawAsync(s, ct).ConfigureAwait(false);
        ThrowIfError(b);
        if (b.Length != 33 || b[0] != LensProtocol.AuthMarker) throw new IOException("Mensagem de auth invalida");
        return b[1..];
    }

    private static Task SendErrorAsync(Stream s, int code, CancellationToken ct) =>
        WriteRawAsync(s, [LensProtocol.ErrorMarker, (byte)code], ct);

    /// <summary>
    /// Handshake do cliente (Lens Studio). Se <paramref name="pairingCode"/> for nulo, retoma
    /// usando a chave guardada para <paramref name="expectedPeerId"/>.
    /// </summary>
    public static async Task<SecureChannel> ClientHandshakeAsync(Stream stream, LocalIdentity identity, ITrustStore trust,
        string? expectedPeerId, string? pairingCode, CancellationToken ct = default)
    {
        byte[]? storedKey = pairingCode == null && expectedPeerId != null ? trust.KeyFor(expectedPeerId) : null;
        byte mode = pairingCode != null ? LensProtocol.ModePair : LensProtocol.ModeResume;
        if (mode == LensProtocol.ModeResume && storedKey == null)
            throw new HandshakeException(LensProtocol.ErrUnknownPeer, "Dispositivo nao pareado");

        using var ecdh = LensCrypto.NewEcdh();
        var helloC = new Hello(LensProtocol.Version, mode, LensCrypto.RandomBytes(16), ecdh.ExportSubjectPublicKeyInfo(), identity.Id, identity.Name);
        var helloCBytes = helloC.Encode();
        await WriteRawAsync(stream, helloCBytes, ct).ConfigureAwait(false);

        var helloSBytes = await ReadRawAsync(stream, ct).ConfigureAwait(false);
        ThrowIfError(helloSBytes);
        var helloS = Hello.Decode(helloSBytes);
        if (expectedPeerId != null && helloS.Id != expectedPeerId) throw new IOException("Identidade do celular inesperada");
        var psk = mode == LensProtocol.ModePair ? LensCrypto.PairingPsk(pairingCode!) : storedKey!;

        var secret = LensCrypto.Ecdh(ecdh, helloS.PublicKey);
        var transcript = LensCrypto.Sha256(helloCBytes, helloSBytes);
        var keys = LensCrypto.DeriveSessionKeys(secret, psk, helloC.Nonce, helloS.Nonce, transcript);
        await WriteRawAsync(stream, AuthMessage(LensCrypto.Hmac(keys.ClientMac, ClientLabel)), ct).ConfigureAwait(false);
        var serverMac = await ReadAuthAsync(stream, ct).ConfigureAwait(false);
        if (!LensCrypto.ConstantTimeEquals(serverMac, LensCrypto.Hmac(keys.ServerMac, ServerLabel)))
            throw new HandshakeException(LensProtocol.ErrBadAuth, "Prova do celular invalida");
        if (mode == LensProtocol.ModePair) trust.Save(helloS.Id, helloS.Name, keys.PairKey);
        return new SecureChannel(stream, keys.ClientToServer, keys.ServerToClient, helloS.Id, helloS.Name, mode == LensProtocol.ModePair);
    }

    /// <summary>Handshake do servidor. Usado pelo simulador de testes (o servidor de producao e o celular).</summary>
    public static async Task<SecureChannel> ServerHandshakeAsync(Stream stream, LocalIdentity identity, ITrustStore trust,
        Func<string?> pairingCode, CancellationToken ct = default)
    {
        var helloCBytes = await ReadRawAsync(stream, ct).ConfigureAwait(false);
        var helloC = Hello.Decode(helloCBytes);
        if (helloC.Version != LensProtocol.Version)
        {
            await SendErrorAsync(stream, LensProtocol.ErrVersion, ct);
            throw new HandshakeException(LensProtocol.ErrVersion, "Versao incompativel");
        }
        byte[] psk;
        if (helloC.Mode == LensProtocol.ModeResume)
        {
            var k = trust.KeyFor(helloC.Id);
            if (k == null) { await SendErrorAsync(stream, LensProtocol.ErrUnknownPeer, ct); throw new HandshakeException(LensProtocol.ErrUnknownPeer, "Par desconhecido"); }
            psk = k;
        }
        else
        {
            var code = pairingCode();
            if (code == null) { await SendErrorAsync(stream, LensProtocol.ErrNotPairing, ct); throw new HandshakeException(LensProtocol.ErrNotPairing, "Pareamento inativo"); }
            psk = LensCrypto.PairingPsk(code);
        }
        using var ecdh = LensCrypto.NewEcdh();
        var helloS = new Hello(LensProtocol.Version, helloC.Mode, LensCrypto.RandomBytes(16), ecdh.ExportSubjectPublicKeyInfo(), identity.Id, identity.Name);
        var helloSBytes = helloS.Encode();
        await WriteRawAsync(stream, helloSBytes, ct).ConfigureAwait(false);
        var secret = LensCrypto.Ecdh(ecdh, helloC.PublicKey);
        var keys = LensCrypto.DeriveSessionKeys(secret, psk, helloC.Nonce, helloS.Nonce, LensCrypto.Sha256(helloCBytes, helloSBytes));
        var clientMac = await ReadAuthAsync(stream, ct).ConfigureAwait(false);
        if (!LensCrypto.ConstantTimeEquals(clientMac, LensCrypto.Hmac(keys.ClientMac, ClientLabel)))
        {
            await SendErrorAsync(stream, LensProtocol.ErrBadAuth, ct);
            throw new HandshakeException(LensProtocol.ErrBadAuth, "Prova do cliente invalida");
        }
        await WriteRawAsync(stream, AuthMessage(LensCrypto.Hmac(keys.ServerMac, ServerLabel)), ct).ConfigureAwait(false);
        bool paired = helloC.Mode == LensProtocol.ModePair;
        if (paired) trust.Save(helloC.Id, helloC.Name, keys.PairKey);
        return new SecureChannel(stream, keys.ServerToClient, keys.ClientToServer, helloC.Id, helloC.Name, paired);
    }
}
