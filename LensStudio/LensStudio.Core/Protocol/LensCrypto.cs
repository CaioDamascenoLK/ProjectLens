using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LensStudio.Core.Protocol;

/// <summary>Primitivas criptograficas (espelho de LensCrypto.kt).</summary>
public static class LensCrypto
{
    public static byte[] RandomBytes(int n) => RandomNumberGenerator.GetBytes(n);

    public static byte[] Sha256(params byte[][] parts)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in parts) h.AppendData(p);
        return h.GetHashAndReset();
    }

    public static byte[] Hmac(byte[] key, params byte[][] parts)
    {
        using var h = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        foreach (var p in parts) h.AppendData(p);
        return h.GetHashAndReset();
    }

    public static byte[] Hkdf(byte[] salt, byte[] ikm, byte[] info, int length)
    {
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        return HKDF.Expand(HashAlgorithmName.SHA256, prk, length, info);
    }

    public static bool ConstantTimeEquals(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);

    public static byte[] PairingPsk(string code)
    {
        var digits = new string(code.Where(char.IsAsciiDigit).ToArray());
        return Sha256(Encoding.UTF8.GetBytes("lens-pair:" + digits));
    }

    public static ECDiffieHellman NewEcdh() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public static byte[] Ecdh(ECDiffieHellman own, byte[] peerSpki)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerSpki, out _);
        return own.DeriveRawSecretAgreement(peer.PublicKey);
    }

    public sealed record SessionKeys(byte[] ClientToServer, byte[] ServerToClient, byte[] ClientMac, byte[] ServerMac, byte[] PairKey);

    public static SessionKeys DeriveSessionKeys(byte[] ecdhSecret, byte[] psk, byte[] clientNonce, byte[] serverNonce, byte[] transcriptHash)
    {
        var salt = clientNonce.Concat(serverNonce).ToArray();
        var ikm = ecdhSecret.Concat(psk).ToArray();
        var info = Encoding.UTF8.GetBytes("lens v1 keys").Concat(transcriptHash).ToArray();
        var okm = Hkdf(salt, ikm, info, 160);
        return new SessionKeys(okm[0..32], okm[32..64], okm[64..96], okm[96..128], okm[128..160]);
    }

    /// <summary>AES-256-GCM, nonce = 4 bytes zero + contador u64 big-endian; tag de 16 bytes anexada ao final.</summary>
    public sealed class FrameCipher(byte[] key) : IDisposable
    {
        private readonly AesGcm _gcm = new(key, 16);
        private ulong _counter;
        private readonly object _lock = new();

        public byte[] Encrypt(ReadOnlySpan<byte> plain)
        {
            var output = new byte[plain.Length + 16];
            lock (_lock)
            {
                Span<byte> nonce = stackalloc byte[12];
                NextNonce(nonce);
                _gcm.Encrypt(nonce, plain, output.AsSpan(0, plain.Length), output.AsSpan(plain.Length, 16));
            }
            return output;
        }

        public byte[] Decrypt(ReadOnlySpan<byte> cipher)
        {
            if (cipher.Length < 16) throw new CryptographicException("Frame curto demais");
            var plain = new byte[cipher.Length - 16];
            lock (_lock)
            {
                Span<byte> nonce = stackalloc byte[12];
                NextNonce(nonce);
                _gcm.Decrypt(nonce, cipher[..^16], cipher[^16..], plain);
            }
            return plain;
        }

        private void NextNonce(Span<byte> nonce)
        {
            nonce.Clear();
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _counter++);
        }

        public void Dispose() => _gcm.Dispose();
    }
}
