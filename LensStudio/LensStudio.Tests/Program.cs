using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LensStudio.Core.Devices;
using LensStudio.Core.Protocol;
using LensStudio.Core.Streaming;

// Executor de testes minimalista. Uso:
//   dotnet run                      -> testes unitarios + loopback C#<->C#
//   INTEROP_JAR=/caminho/interop.jar dotnet run   -> inclui interoperabilidade com o nucleo Kotlin do Lens Mobile

int passed = 0, failed = 0;
async Task T(string name, Func<Task> body)
{
    try { await body(); passed++; Console.WriteLine($"  PASS  {name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"  FAIL  {name}: {e.GetType().Name}: {e.Message}"); }
}
void Eq<TV>(TV expected, TV actual, string what)
{
    if (!EqualityComparer<TV>.Default.Equals(expected, actual)) throw new Exception($"{what}: esperado {expected}, obtido {actual}");
}
void True(bool c, string what) { if (!c) throw new Exception(what); }
async Task Throws<TE>(Func<Task> f, Func<TE, bool>? pred = null) where TE : Exception
{
    try { await f(); }
    catch (TE e) when (pred == null || pred(e)) { return; }
    throw new Exception($"esperava {typeof(TE).Name}");
}

static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

Console.WriteLine("== Unitarios ==");

await T("HKDF RFC5869 caso 1", () =>
{
    var okm = LensCrypto.Hkdf(Convert.FromHexString("000102030405060708090a0b0c"), Enumerable.Repeat((byte)0x0b, 22).ToArray(),
        Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9"), 42);
    Eq("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865", Hex(okm), "okm");
    return Task.CompletedTask;
});

await T("Vetor AES-GCM identico ao Kotlin", () =>
{
    using var c = new LensCrypto.FrameCipher(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
    Eq("62d9dbad13730e15e825fb83bbd401a809244499", Hex(c.Encrypt("lens"u8)), "gcm");
    return Task.CompletedTask;
});

await T("Vetor de derivacao de chaves identico ao Kotlin", () =>
{
    var k = LensCrypto.DeriveSessionKeys(Enumerable.Repeat((byte)1, 32).ToArray(), LensCrypto.PairingPsk("1234 5678"),
        Enumerable.Repeat((byte)2, 16).ToArray(), Enumerable.Repeat((byte)3, 16).ToArray(), Enumerable.Repeat((byte)4, 32).ToArray());
    Eq("34952663a625d74ba1b3c44d6e565d6ab4909a30ad5829354dc6910c67f1029da63db8b219bfcf5daeb8469caa44b9a2680da8892b0783b423975e90d5bbb740",
        Hex(k.ClientToServer) + Hex(k.PairKey), "kdf");
    return Task.CompletedTask;
});

await T("GCM rejeita frame adulterado", () =>
{
    var key = LensCrypto.RandomBytes(32);
    using var a = new LensCrypto.FrameCipher(key);
    using var b = new LensCrypto.FrameCipher(key);
    var enc = a.Encrypt("abc"u8);
    enc[1] ^= 1;
    try { b.Decrypt(enc); throw new Exception("aceitou frame adulterado"); }
    catch (System.Security.Cryptography.CryptographicException) { }
    return Task.CompletedTask;
});

await T("Hello encode/decode", () =>
{
    var h = new SecureChannel.Hello(1, 2, LensCrypto.RandomBytes(16), LensCrypto.RandomBytes(91), "id-çã", "Galaxy A54");
    var d = SecureChannel.Hello.Decode(h.Encode());
    Eq(h.Id, d.Id, "id"); Eq(h.Name, d.Name, "name"); Eq(Hex(h.Nonce), Hex(d.Nonce), "nonce"); Eq(Hex(h.PublicKey), Hex(d.PublicKey), "pub");
    return Task.CompletedTask;
});

await T("Pacotes de midia", () =>
{
    var v = VideoPacket.Parse(VideoPacket.Build(3, -42, new byte[] { 9, 8 }));
    True(v.IsKeyframe && v.IsConfig && v.PtsUs == -42 && v.Data.Length == 2, "video");
    var a = AudioPacket.Parse(AudioPacket.Build(77, 44100, 2, new byte[] { 1, 2, 3, 4 }));
    True(a.PtsUs == 77 && a.SampleRate == 44100 && a.Channels == 2 && a.Pcm.Length == 4, "audio");
    return Task.CompletedTask;
});

await T("Beacon de descoberta", () =>
{
    var d = DiscoveryListener.Parse("{\"svc\":\"lens\",\"v\":1,\"id\":\"abc\",\"name\":\"A54\",\"port\":47801,\"link\":\"usb\"}"u8.ToArray(), "192.168.42.129");
    True(d != null && d.IsUsb && d.Host == "192.168.42.129" && d.Port == 47801, "beacon valido");
    True(DiscoveryListener.Parse("{\"svc\":\"outro\"}"u8.ToArray(), "x") == null, "beacon estranho ignorado");
    return Task.CompletedTask;
});

await T("ClockSync escolhe menor RTT", () =>
{
    var c = new ClockSync();
    c.AddSample(1000, 50_000 + 1500, 2000);   // rtt 1000, offset 50000
    c.AddSample(3000, 999_999, 9000);         // rtt 6000 (ruidoso)
    Eq(50_000L, c.OffsetUs, "offset");
    Eq(100L, c.PhoneToLocalUs(50_100), "conversao");
    return Task.CompletedTask;
});

await T("Registro persiste chaves", () =>
{
    var path = Path.Combine(Path.GetTempPath(), "lens-reg-" + Guid.NewGuid() + ".json");
    var r = new DeviceRegistry(path, new PlainKeyProtector());
    r.Save("dev1", "A54", new byte[] { 1, 2, 3 });
    r.Touch("dev1", "10.0.0.5", 47801);
    var r2 = new DeviceRegistry(path, new PlainKeyProtector());
    Eq("010203", Hex(r2.KeyFor("dev1")!), "key");
    Eq("10.0.0.5", r2.Find("dev1")!.LastHost, "host");
    File.Delete(path);
    return Task.CompletedTask;
});

Console.WriteLine("== Loopback C# <-> C# ==");


async Task<(SecureChannel? server, Exception? serverErr, SecureChannel client)> Pair(MemTrust st, MemTrust ct, string? serverCode, string? clientCode, string? expected)
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var serverTask = Task.Run(async () =>
    {
        var s = await listener.AcceptTcpClientAsync();
        return await SecureChannel.ServerHandshakeAsync(s.GetStream(), new LocalIdentity("phone", "Phone"), st, () => serverCode);
    });
    var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, port);
    try
    {
        var client = await SecureChannel.ClientHandshakeAsync(tcp.GetStream(), new LocalIdentity("studio", "Studio"), ct, expected, clientCode);
        return (await serverTask, null, client);
    }
    finally { listener.Stop(); }
}

await T("Pareamento + troca de frames + retomada", async () =>
{
    var st = new MemTrust(); var ct = new MemTrust();
    var (srv, _, cli) = await Pair(st, ct, "48151623", "4815 1623", null);
    True(cli.NewlyPaired && srv!.NewlyPaired, "pareado");
    Eq(Hex(st.Keys["studio"]), Hex(ct.Keys["phone"]), "chave de longo prazo igual nos dois lados");
    await cli.SendAsync(LensProtocol.FrameControl, "{\"type\":\"ping\"}"u8.ToArray());
    var f = await srv.ReceiveAsync();
    Eq("{\"type\":\"ping\"}", Encoding.UTF8.GetString(f.Payload), "payload");
    await srv.SendAsync(LensProtocol.FrameVideo, VideoPacket.Build(1, 5, new byte[1000]));
    Eq((byte)LensProtocol.FrameVideo, (await cli.ReceiveAsync()).Type, "tipo");
    var (srv2, _, cli2) = await Pair(st, ct, null, null, "phone");
    True(!cli2.NewlyPaired, "retomada sem codigo");
});

await T("Codigo errado e recusado", async () =>
{
    await Throws<HandshakeException>(() => Pair(new MemTrust(), new MemTrust(), "11111111", "22222222", null), e => e.Code == LensProtocol.ErrBadAuth);
});

await T("Pareamento fechado e recusado", async () =>
{
    await Throws<HandshakeException>(() => Pair(new MemTrust(), new MemTrust(), null, "22222222", null), e => e.Code == LensProtocol.ErrNotPairing);
});

await T("Retomada com PC desconhecido e recusada", async () =>
{
    var ct = new MemTrust(); ct.Keys["phone"] = new byte[32];
    await Throws<HandshakeException>(() => Pair(new MemTrust(), ct, "1", null, "phone"), e => e.Code == LensProtocol.ErrUnknownPeer);
});

await T("Chave guardada diferente e recusada", async () =>
{
    var st = new MemTrust(); st.Keys["studio"] = LensCrypto.RandomBytes(32);
    var ct = new MemTrust(); ct.Keys["phone"] = LensCrypto.RandomBytes(32);
    await Throws<HandshakeException>(() => Pair(st, ct, null, null, "phone"), e => e.Code == LensProtocol.ErrBadAuth);
});

var jar = Environment.GetEnvironmentVariable("INTEROP_JAR");
if (jar != null)
{
    Console.WriteLine("== Interoperabilidade C# (Lens Studio) <-> Kotlin (Lens Mobile) ==");
    int port = 47911;
    var psi = new ProcessStartInfo("java", $"-jar {jar} server {port} 13572468") { RedirectStandardOutput = true, RedirectStandardError = true };
    using var proc = Process.Start(psi)!;
    var output = new StringBuilder();
    var ready = new TaskCompletionSource();
    proc.OutputDataReceived += (_, e) => { if (e.Data == null) return; lock (output) output.AppendLine(e.Data); if (e.Data == "READY") ready.TrySetResult(); };
    proc.BeginOutputReadLine();
    proc.BeginErrorReadLine();
    await Task.WhenAny(ready.Task, Task.Delay(15000));
    var trust = new MemTrust();
    var id = new LocalIdentity("studio-cs", "C# Studio");
    try
    {
        await T("C# pareia com servidor Kotlin e recebe midia", async () =>
        {
            await using var conn = await LensConnection.ConnectAsync("127.0.0.1", port, id, trust, null, "1357-2468");
            var gotVideo = new TaskCompletionSource<VideoPacket>();
            var gotAudio = new TaskCompletionSource<AudioPacket>();
            var gotCtl = new TaskCompletionSource<JsonObject>();
            conn.VideoReceived += v => gotVideo.TrySetResult(v);
            conn.AudioReceived += a => gotAudio.TrySetResult(a);
            conn.ControlReceived += c => { if ((string?)c["type"] == "hello-echo") gotCtl.TrySetResult(c); };
            conn.Start();
            await conn.SendControlAsync("hello-echo", o => o["x"] = 1);
            var v = await gotVideo.Task.WaitAsync(TimeSpan.FromSeconds(5));
            True(v.IsKeyframe && v.PtsUs == 123456789L && v.Data.Length == 8, "video kotlin");
            var a = await gotAudio.Task.WaitAsync(TimeSpan.FromSeconds(5));
            True(a.SampleRate == 48000 && a.Channels == 1 && a.PtsUs == 987654321L, "audio kotlin");
            var c = await gotCtl.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Eq(1, (int)c["x"]!, "eco de controle");
            // pong do servidor Kotlin e um eco de "ping": valida ida e volta continua
            await Task.Delay(600);
        });
        await T("C# retoma sessao com chave derivada pelo Kotlin", async () =>
        {
            await using var conn = await LensConnection.ConnectAsync("127.0.0.1", port, id, trust, "phone-kt", null);
            True(!conn.NewlyPaired, "retomada");
        });
        await T("Servidor Kotlin recusa codigo errado", async () =>
        {
            await Throws<HandshakeException>(() => LensConnection.ConnectAsync("127.0.0.1", port, id, new MemTrust(), null, "00000000"),
                e => e.Code == LensProtocol.ErrBadAuth);
        });
        await T("Cliente Kotlin pareia e retoma com servidor C#", async () =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int p2 = ((IPEndPoint)listener.LocalEndpoint).Port;
            var st = new MemTrust();
            var server = Task.Run(async () =>
            {
                for (int i = 0; i < 2; i++)
                {
                    using var s = await listener.AcceptTcpClientAsync();
                    using var ch = await SecureChannel.ServerHandshakeAsync(s.GetStream(), new LocalIdentity("phone-cs", "C# Phone"), st, () => "24682468");
                    var f = await ch.ReceiveAsync();
                    await ch.SendAsync(f.Type, f.Payload);
                }
            });
            var kpsi = new ProcessStartInfo("java", $"-jar {jar} client 127.0.0.1 {p2} 24682468") { RedirectStandardOutput = true, RedirectStandardError = true };
            using var kp = Process.Start(kpsi)!;
            var kout = await kp.StandardOutput.ReadToEndAsync();
            await kp.WaitForExitAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(10));
            listener.Stop();
            True(kout.Contains("CLIENT got type=1 {\"type\":\"ping\"}") && kout.Contains("CLIENT resumed got {\"type\":\"resume\"}"), "saida kotlin: " + kout);
        });
    }
    finally
    {
        try { proc.Kill(); } catch { }
        lock (output) Console.WriteLine("  [log servidor Kotlin]\n    " + output.ToString().Trim().Replace("\n", "\n    "));
    }
}

Console.WriteLine($"\nResultado: {passed} passaram, {failed} falharam");
return failed == 0 ? 0 : 1;

sealed class MemTrust : ITrustStore
{
    public readonly Dictionary<string, byte[]> Keys = new();
    public byte[]? KeyFor(string id) { lock (Keys) return Keys.GetValueOrDefault(id); }
    public void Save(string id, string name, byte[] key) { lock (Keys) Keys[id] = key; }
}
