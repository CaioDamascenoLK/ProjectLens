using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LensStudio.Core.Diagnostics;
using LensStudio.Core.Protocol;

namespace LensStudio.Core.Streaming;

/// <summary>
/// Estima o deslocamento entre o relogio do celular e o do PC via ping/pong
/// (NTP simplificado; usa a amostra de menor RTT da janela recente).
/// </summary>
public sealed class ClockSync
{
    private readonly object _lock = new();
    private readonly Queue<(long rtt, long offset)> _samples = new();

    public static long NowUs() => Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency;

    public long OffsetUs { get; private set; }
    public long RttUs { get; private set; }
    public bool HasSample { get; private set; }

    public void AddSample(long t0, long phoneUs, long t1)
    {
        long rtt = t1 - t0;
        long offset = phoneUs - (t0 + t1) / 2;
        lock (_lock)
        {
            _samples.Enqueue((rtt, offset));
            while (_samples.Count > 10) _samples.Dequeue();
            var best = _samples.MinBy(s => s.rtt);
            OffsetUs = best.offset;
            RttUs = best.rtt;
            HasSample = true;
        }
    }

    /// <summary>Converte um timestamp do celular para o relogio local do PC.</summary>
    public long PhoneToLocalUs(long phoneUs) => phoneUs - OffsetUs;
}

public sealed class LinkStats
{
    public double VideoFps { get; internal set; }
    public double BitrateBps { get; internal set; }
    public long TotalBytes { get; internal set; }
    public long VideoFrames { get; internal set; }
}

/// <summary>Uma sessao autenticada com um Lens Mobile: plano de controle (JSON) + plano de midia.</summary>
public sealed class LensConnection : IAsyncDisposable
{
    private readonly SecureChannel _channel;
    private readonly TcpClient _tcp;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private long _bytesWindow, _framesWindow;

    public string Host { get; }
    public int Port { get; }
    public string PeerId => _channel.PeerId;
    public string PeerName => _channel.PeerName;
    public bool NewlyPaired => _channel.NewlyPaired;
    public ClockSync Clock { get; } = new();
    public LinkStats Stats { get; } = new();

    public event Action<JsonObject>? ControlReceived;
    public event Action<VideoPacket>? VideoReceived;
    public event Action<AudioPacket>? AudioReceived;
    public event Action<Exception?>? Disconnected;

    private LensConnection(TcpClient tcp, SecureChannel channel, string host, int port)
    {
        _tcp = tcp;
        _channel = channel;
        Host = host;
        Port = port;
    }

    public static async Task<LensConnection> ConnectAsync(string host, int port, LocalIdentity identity, ITrustStore trust,
        string? expectedPeerId, string? pairingCode, CancellationToken ct = default)
    {
        var tcp = new TcpClient { NoDelay = true, ReceiveBufferSize = 4 * 1024 * 1024 };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await tcp.ConnectAsync(host, port, timeout.Token);
            var channel = await SecureChannel.ClientHandshakeAsync(tcp.GetStream(), identity, trust, expectedPeerId, pairingCode, timeout.Token);
            Log.I("Conexao", $"Sessao autenticada com {channel.PeerName} ({host}:{port}){(channel.NewlyPaired ? " - pareado agora" : "")}");
            return new LensConnection(tcp, channel, host, port);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public void Start()
    {
        _loop = Task.Run(RunAsync);
    }

    public Task SendControlAsync(JsonObject msg)
    {
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        return _channel.SendAsync(LensProtocol.FrameControl, bytes, _cts.Token);
    }

    public Task SendControlAsync(string type, Action<JsonObject>? fill = null)
    {
        var o = new JsonObject { ["type"] = type };
        fill?.Invoke(o);
        return SendControlAsync(o);
    }

    private async Task RunAsync()
    {
        Exception? error = null;
        var ping = Task.Run(PingLoop);
        var stats = Task.Run(StatsLoop);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var f = await _channel.ReceiveAsync(_cts.Token);
                Interlocked.Add(ref _bytesWindow, f.Payload.Length + 21);
                switch (f.Type)
                {
                    case LensProtocol.FrameControl:
                        HandleControl(f.Payload);
                        break;
                    case LensProtocol.FrameVideo:
                        Interlocked.Increment(ref _framesWindow);
                        VideoReceived?.Invoke(VideoPacket.Parse(f.Payload));
                        break;
                    case LensProtocol.FrameAudio:
                        AudioReceived?.Invoke(AudioPacket.Parse(f.Payload));
                        break;
                    default:
                        Log.W("Conexao", $"Tipo de frame desconhecido {f.Type}");
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            error = e;
            Log.W("Conexao", "Conexao perdida: " + e.Message);
        }
        finally
        {
            _cts.Cancel();
            try { _tcp.Dispose(); } catch { }
            Disconnected?.Invoke(error);
        }
    }

    private void HandleControl(byte[] payload)
    {
        JsonObject? msg;
        try { msg = JsonNode.Parse(Encoding.UTF8.GetString(payload)) as JsonObject; }
        catch (Exception e) { Log.W("Controle", "JSON invalido: " + e.Message); return; }
        if (msg == null) return;
        if ((string?)msg["type"] == "pong")
        {
            long t0 = (long?)msg["t"] ?? 0, phone = (long?)msg["phoneUs"] ?? 0;
            Clock.AddSample(t0, phone, ClockSync.NowUs());
            return;
        }
        ControlReceived?.Invoke(msg);
    }

    private async Task PingLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await SendControlAsync("ping", o => o["t"] = ClockSync.NowUs());
                await Task.Delay(Clock.HasSample ? 1000 : 200, _cts.Token);
            }
            catch { break; }
        }
    }

    private async Task StatsLoop()
    {
        var sw = Stopwatch.StartNew();
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(1000, _cts.Token); } catch { break; }
            double secs = sw.Elapsed.TotalSeconds;
            sw.Restart();
            long b = Interlocked.Exchange(ref _bytesWindow, 0);
            long f = Interlocked.Exchange(ref _framesWindow, 0);
            Stats.BitrateBps = b * 8 / secs;
            Stats.VideoFps = f / secs;
            Stats.TotalBytes += b;
            Stats.VideoFrames += f;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            try
            {
                using var t = new CancellationTokenSource(500);
                await _channel.SendAsync(LensProtocol.FrameControl, Encoding.UTF8.GetBytes("{\"type\":\"bye\"}"), t.Token);
            }
            catch { }
        }
        _cts.Cancel();
        try { _tcp.Dispose(); } catch { }
        if (_loop != null) { try { await _loop; } catch { } }
        _channel.Dispose();
    }
}
