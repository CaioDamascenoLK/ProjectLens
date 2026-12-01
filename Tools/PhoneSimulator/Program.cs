using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LensStudio.Core.Protocol;
using LensStudio.Core.Streaming;

// Uso: PhoneSimulator <arquivo.h264 Annex-B com AUD> [porta] [codigo] [fps]
// Gere o arquivo com:
//   ffmpeg -f lavfi -i testsrc2=size=1280x720:rate=30 -t 10 -c:v libx264 -preset veryfast -tune zerolatency
//          -x264-params aud=1:keyint=60 -bsf:v h264_mp4toannexb -f h264 teste.h264
if (args.Length < 1) { Console.WriteLine("uso: PhoneSimulator <arquivo.h264> [porta=47801] [codigo=12345678] [fps=30]"); return 1; }
var file = args[0];
int port = args.Length > 1 ? int.Parse(args[1]) : LensProtocol.StreamPort;
string code = args.Length > 2 ? args[2] : "12345678";
int fps = args.Length > 3 ? int.Parse(args[3]) : 30;

var units = SplitAccessUnits(File.ReadAllBytes(file));
Console.WriteLine($"{units.Count} access units carregados; porta {port}; codigo {code}");
var trust = new MemTrust(Path.Combine(Path.GetTempPath(), "lens-sim-trust.json"));
var identity = new LocalIdentity("simulator-phone", "Simulador");

// Beacon de descoberta
_ = Task.Run(async () =>
{
    using var udp = new UdpClient { EnableBroadcast = true };
    var msg = Encoding.UTF8.GetBytes(new JsonObject { ["svc"] = "lens", ["v"] = 1, ["id"] = identity.Id, ["name"] = identity.Name, ["model"] = "sim", ["port"] = port, ["link"] = "wifi" }.ToJsonString());
    while (true)
    {
        try { await udp.SendAsync(msg, new IPEndPoint(IPAddress.Broadcast, LensProtocol.DiscoveryPort)); } catch { }
        await Task.Delay(1000);
    }
});

var listener = new TcpListener(IPAddress.Any, port);
listener.Start();
Console.WriteLine("READY");
while (true)
{
    var tcp = await listener.AcceptTcpClientAsync();
    tcp.NoDelay = true;
    _ = Task.Run(() => Serve(tcp));
}

async Task Serve(TcpClient tcp)
{
    try
    {
        using var ch = await SecureChannel.ServerHandshakeAsync(tcp.GetStream(), identity, trust, () => code);
        Console.WriteLine($"Sessao com {ch.PeerName} (pareado agora: {ch.NewlyPaired})");
        bool streaming = false;
        var cts = new CancellationTokenSource();
        await Send(ch, new JsonObject { ["type"] = "caps", ["device"] = new JsonObject { ["name"] = "Simulador", ["model"] = "sim" }, ["cameras"] = new JsonArray() });
        var reader = Task.Run(async () =>
        {
            while (true)
            {
                var f = await ch.ReceiveAsync();
                if (f.Type != LensProtocol.FrameControl) continue;
                var m = JsonNode.Parse(f.Payload)!.AsObject();
                switch ((string?)m["type"])
                {
                    case "ping":
                        await Send(ch, new JsonObject { ["type"] = "pong", ["t"] = (long)m["t"]!, ["phoneUs"] = ClockSync.NowUs() });
                        break;
                    case "start": streaming = true; break;
                    case "stop": streaming = false; break;
                    case "bye": cts.Cancel(); return;
                }
            }
        });
        int i = 0;
        var tick = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / fps));
        // Audio sintetico: tom de 440 Hz em blocos de 10 ms.
        var audio = Task.Run(async () =>
        {
            int n = 0;
            while (!cts.IsCancellationRequested && !reader.IsCompleted)
            {
                await Task.Delay(10);
                var pcm = new byte[480 * 2];
                for (int s = 0; s < 480; s++)
                {
                    short v = (short)(Math.Sin(2 * Math.PI * 440 * (n + s) / 48000.0) * 3000);
                    pcm[2 * s] = (byte)v; pcm[2 * s + 1] = (byte)(v >> 8);
                }
                n += 480;
                if (streaming) await ch.SendAsync(LensProtocol.FrameAudio, AudioPacket.Build(ClockSync.NowUs(), 48000, 1, pcm));
            }
        });
        while (await tick.WaitForNextTickAsync() && !reader.IsCompleted && !cts.IsCancellationRequested)
        {
            if (!streaming) continue;
            var au = units[i % units.Count];
            byte flags = (byte)(HasNal(au, 5) ? LensProtocol.VideoFlagKeyframe : 0);
            await ch.SendAsync(LensProtocol.FrameVideo, VideoPacket.Build(flags, ClockSync.NowUs(), au));
            i++;
            if (i % fps == 0) await Send(ch, new JsonObject { ["type"] = "stats", ["fps"] = fps, ["bitrate"] = 0, ["dropped"] = 0, ["audioLevel"] = -20.0 });
        }
    }
    catch (Exception e) { Console.WriteLine("Sessao encerrada: " + e.Message); }
    finally { tcp.Dispose(); }
}

static Task Send(SecureChannel ch, JsonObject o) => ch.SendAsync(LensProtocol.FrameControl, Encoding.UTF8.GetBytes(o.ToJsonString()));

// Divide o fluxo Annex-B em access units usando os NALs AUD (tipo 9).
static List<byte[]> SplitAccessUnits(byte[] data)
{
    var starts = new List<int>();
    for (int i = 0; i + 4 < data.Length; i++)
    {
        if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 && (data[i + 3] & 0x1F) == 9)
            starts.Add(i > 0 && data[i - 1] == 0 ? i - 1 : i);
    }
    var units = new List<byte[]>();
    for (int k = 0; k < starts.Count; k++)
    {
        int end = k + 1 < starts.Count ? starts[k + 1] : data.Length;
        units.Add(data[starts[k]..end]);
    }
    if (units.Count == 0) throw new InvalidDataException("Nenhum AUD encontrado: gere o arquivo com -x264-params aud=1");
    return units;
}

static bool HasNal(byte[] au, int type)
{
    for (int i = 0; i + 3 < au.Length; i++)
        if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1 && (au[i + 3] & 0x1F) == type) return true;
    return false;
}

sealed class MemTrust(string path) : ITrustStore
{
    private readonly Dictionary<string, string> _keys = File.Exists(path)
        ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new() : new();
    public byte[]? KeyFor(string id) { lock (_keys) return _keys.TryGetValue(id, out var k) ? Convert.FromBase64String(k) : null; }
    public void Save(string id, string name, byte[] key)
    {
        lock (_keys) { _keys[id] = Convert.ToBase64String(key); File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(_keys)); }
    }
}
