using System.Text.Json.Nodes;
using System.Threading.Channels;
using LensStudio.Core.Devices;
using LensStudio.Core.Diagnostics;
using LensStudio.Core.Protocol;
using LensStudio.Core.Settings;
using LensStudio.Core.Streaming;
using LensStudio.Media.Audio;
using LensStudio.Media.Diagnostics;
using LensStudio.Media.Processing;
using LensStudio.Media.VirtualCamera;

namespace LensStudio.Media;

/// <summary>Instantaneo de metricas para a UI (atualizado 1x por segundo).</summary>
public sealed record StudioStats
{
    public string Connection { get; init; } = "Desconectado";
    public string? DeviceName { get; init; }
    public string Resolution { get; init; } = "-";
    public double DecodedFps { get; init; }
    public double ReceivedFps { get; init; }
    public double BitrateKbps { get; init; }
    public double? LatencyMs { get; init; }
    public double? RttMs { get; init; }
    public double CpuPercent { get; init; }
    public double MemoryMb { get; init; }
    public string VirtualCamera { get; init; } = "Desligada";
    public bool HardwareDecoding { get; init; }
    public long DroppedFrames { get; init; }
    public long DecodeErrors { get; init; }
    public double? PhoneAudioDb { get; init; }
    public double? AvSkewMs { get; init; }
    public int PhoneThermal { get; init; } = -1;
    public double PhoneBitrateKbps { get; init; }
    public double PhoneTargetKbps { get; init; }
}

/// <summary>
/// Orquestrador do Lens Studio: descoberta, sessao, decodificacao, webcam virtual,
/// audio e metricas. Independente de UI (a janela WPF so assina eventos).
/// </summary>
public sealed class StudioEngine : IAsyncDisposable
{
    public string DataDir { get; }
    public StudioSettings Settings { get; }
    public DeviceRegistry Registry { get; }
    public DiscoveryListener Discovery { get; } = new();
    public SessionManager Sessions { get; }

    public JsonObject? Caps { get; private set; }
    public JsonObject? PhoneState { get; private set; }
    public StudioStats Stats { get; private set; } = new();
    public string? MediaError { get; private set; }

    public event Action<FrameBuffer>? FrameReady;
    public event Action<StudioStats>? StatsUpdated;
    public event Action<JsonObject>? CapsChanged;
    public event Action<JsonObject>? PhoneStateChanged;
    public event Action<string>? PhoneError;

    private readonly ProcessMetrics _metrics = new();
    private readonly AudioPlayer _audio = new();
    private readonly CancellationTokenSource _cts = new();
    private Channel<VideoPacket>? _videoQueue;
    private Task? _decodeTask;
    private SoftcamSender? _vcam;
    private string _vcamStatus = "Desligada";
    private FrameBuffer[] _buffers = Array.Empty<FrameBuffer>();
    private int _bufIndex;
    private volatile bool _uiBusy;
    private long _lastFrameTicks;
    private long _droppedLocal;
    private long _decodedWindow;
    private readonly Queue<double> _latencies = new();
    private JsonObject? _phoneStats;
    private H264Decoder? _decoder;
    private string _resolution = "-";

    public StudioEngine(string? dataDir = null)
    {
        DataDir = dataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LensStudio");
        Directory.CreateDirectory(DataDir);
        Log.Init(Path.Combine(DataDir, "logs"));
        Settings = StudioSettings.Load(SettingsPath);
        IKeyProtector protector = OperatingSystem.IsWindows() ? new DpapiKeyProtector() : new PlainKeyProtector();
        Registry = new DeviceRegistry(Path.Combine(DataDir, "devices.json"), protector);
        Sessions = new SessionManager(new LocalIdentity(Settings.StudioId, Settings.StudioName), Registry, Discovery)
        {
            AutoReconnect = Settings.AutoReconnect
        };
        Sessions.Opened += OnOpened;
        Sessions.Closed += OnClosed;
    }

    private string SettingsPath => Path.Combine(DataDir, "settings.json");

    public void SaveSettings()
    {
        try { Settings.Save(SettingsPath); }
        catch (Exception e) { Log.E("Settings", "Falha ao salvar", e); }
    }

    public void Start()
    {
        Log.I("Studio", $"Lens Studio iniciado ({Settings.StudioName}, dados em {DataDir})");
        MediaError = FfmpegLoader.Load();
        if (MediaError != null) Log.E("Studio", MediaError);
        AllocateBuffers();
        try { Discovery.Start(); }
        catch (Exception e) { Log.E("Discovery", "Nao foi possivel escutar a porta UDP (firewall?)", e); }
        if (Settings.VirtualCameraEnabled) SetVirtualCamera(true);
        _ = Task.Run(StatsLoop);
        _ = Task.Run(IdleFrameLoop);

        // Reconexao automatica ao ultimo dispositivo assim que ele aparecer na rede.
        if (Settings.AutoReconnect && Settings.LastDeviceId != null)
        {
            var id = Settings.LastDeviceId;
            Action? handler = null;
            handler = () =>
            {
                var d = Discovery.Devices.FirstOrDefault(x => x.Id == id);
                if (d == null || Sessions.State != SessionState.Idle || Registry.KeyFor(id) == null) return;
                Discovery.DevicesChanged -= handler;
                _ = ConnectAsync(d.Host, d.Port, d.Id, null);
            };
            Discovery.DevicesChanged += handler;
        }
    }

    private void AllocateBuffers()
    {
        int w = Settings.VirtualCameraWidth & ~3, h = Settings.VirtualCameraHeight & ~3;
        _buffers = new[] { new FrameBuffer(w, h), new FrameBuffer(w, h), new FrameBuffer(w, h) };
    }

    // ------------------------------------------------------------------ conexao

    public async Task ConnectAsync(string host, int port, string? deviceId, string? pairingCode)
    {
        try
        {
            await Sessions.ConnectAsync(host, port, deviceId, pairingCode);
        }
        catch (Exception e)
        {
            Log.W("Studio", "Conexao falhou: " + e.Message);
            throw;
        }
    }

    public Task DisconnectAsync() => Sessions.DisconnectAsync();

    private void OnOpened(LensConnection conn)
    {
        Settings.LastDeviceId = conn.PeerId;
        SaveSettings();
        _videoQueue = Channel.CreateBounded<VideoPacket>(new BoundedChannelOptions(120) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        var queue = _videoQueue;
        var decodeDone = new TaskCompletionSource();
        var decodeThread = new Thread(() =>
        {
            try { DecodeLoop(queue, conn).GetAwaiter().GetResult(); }
            catch (Exception e) { Log.E("Decoder", "Thread de decodificacao terminou com erro", e); }
            finally { decodeDone.TrySetResult(); }
        })
        { Name = "lens-decode", IsBackground = true, Priority = ThreadPriority.AboveNormal };
        decodeThread.Start();
        _decodeTask = decodeDone.Task;
        conn.VideoReceived += v =>
        {
            if (!queue.Writer.TryWrite(v)) Interlocked.Increment(ref _droppedLocal);
        };
        conn.AudioReceived += a =>
        {
            if (Settings.Audio.Mode == "phone") _audio.Feed(a);
        };
        conn.ControlReceived += OnControl;
        _ = Task.Run(async () =>
        {
            try
            {
                await conn.SendControlAsync(Settings.Video.ToMessage());
                await conn.SendControlAsync(Settings.Image.ToMessage());
                await conn.SendControlAsync(Settings.Audio.ToMessage());
                if (Settings.AutoStartStream) await conn.SendControlAsync("start");
            }
            catch (Exception e) { Log.W("Studio", "Falha ao enviar configuracao inicial: " + e.Message); }
        });
    }

    private void OnClosed()
    {
        _videoQueue?.Writer.TryComplete();
        _videoQueue = null;
        _audio.Stop();
        _phoneStats = null;
        _resolution = "-";
    }

    private void OnControl(JsonObject msg)
    {
        switch ((string?)msg["type"])
        {
            case "caps":
                Caps = msg;
                CapsChanged?.Invoke(msg);
                break;
            case "state":
                PhoneState = msg;
                PhoneStateChanged?.Invoke(msg);
                break;
            case "stats":
                _phoneStats = msg;
                break;
            case "error":
                var text = (string?)msg["message"] ?? "erro desconhecido";
                Log.W("Celular", text);
                PhoneError?.Invoke(text);
                break;
        }
    }

    // ------------------------------------------------------------------ comandos (UI -> celular)

    private Task Send(JsonObject msg)
    {
        var c = Sessions.Current;
        return c == null ? Task.CompletedTask : c.SendControlAsync(msg);
    }

    public Task ApplyVideoConfig()
    {
        SaveSettings();
        return Send(Settings.Video.ToMessage());
    }

    public Task ApplyImageProfile()
    {
        SaveSettings();
        return Send(Settings.Image.ToMessage());
    }

    public Task ApplyAudio()
    {
        SaveSettings();
        _audio.SetDevice(Settings.Audio.OutputDeviceName);
        _audio.Volume = (float)Settings.Audio.MonitorVolume;
        if (Settings.Audio.Mode != "phone") _audio.Stop();
        return Send(Settings.Audio.ToMessage());
    }

    public Task SetCameraControl(string key, JsonNode? value) =>
        Send(new JsonObject { ["type"] = "control", ["values"] = new JsonObject { [key] = value } });

    public Task StartStream() => Send(new JsonObject { ["type"] = "start" });
    public Task StopStream() => Send(new JsonObject { ["type"] = "stop" });
    public Task RequestKeyframe() => Send(new JsonObject { ["type"] = "keyframe" });
    public Task RefreshCaps() => Send(new JsonObject { ["type"] = "getCaps" });

    // ------------------------------------------------------------------ webcam virtual

    public void SetVirtualCamera(bool enabled)
    {
        Settings.VirtualCameraEnabled = enabled;
        SaveSettings();
        _vcam?.Dispose();
        _vcam = null;
        if (!enabled) { _vcamStatus = "Desligada"; return; }
        _vcam = SoftcamSender.TryCreate(_buffers[0].Width, _buffers[0].Height, out var err);
        _vcamStatus = _vcam != null ? "Ativa" : "Erro: " + err;
        if (err != null) Log.E("VirtualCam", err);
    }

    public IReadOnlyList<string> AudioOutputs()
    {
        try { return AudioPlayer.OutputDevices(); }
        catch (Exception e) { Log.W("Audio", e.Message); return Array.Empty<string>(); }
    }

    // ------------------------------------------------------------------ decodificacao

    /// <summary>
    /// Laco de decodificacao SINCRONO, rodando na thread dedicada "lens-decode" (prioridade alta).
    /// Antes era async: depois de cada await ele voltava num thread do pool, que o Windows
    /// rebaixa quando a janela esta minimizada.
    /// </summary>
    private Task DecodeLoop(Channel<VideoPacket> queue, LensConnection conn)
    {
        if (MediaError != null) return Task.CompletedTask;
        H264Decoder decoder;
        try { decoder = new H264Decoder(_buffers[0].Width, _buffers[0].Height, Settings.HardwareDecoding); }
        catch (Exception e)
        {
            Log.E("Decoder", "Falha ao criar decoder com hardware, tentando software", e);
            try { decoder = new H264Decoder(_buffers[0].Width, _buffers[0].Height, false); }
            catch (Exception e2) { MediaError = "Decoder indisponivel: " + e2.Message; Log.E("Decoder", MediaError); return Task.CompletedTask; }
        }
        _decoder = decoder;
        bool waitingKey = true;
        long lastKeyRequest = 0;
        try
        {
            var reader = queue.Reader;
            while (reader.WaitToReadAsync(_cts.Token).AsTask().GetAwaiter().GetResult())
            while (reader.TryRead(out var pkt))
            {
                // Atraso acumulado: descarta ate o proximo keyframe para voltar ao tempo real.
                if (queue.Reader.Count > 8 && !pkt.IsKeyframe && !pkt.IsConfig)
                {
                    if (!waitingKey)
                    {
                        waitingKey = true;
                        Log.W("Decoder", $"Fila de video com {queue.Reader.Count} quadros: descartando ate o proximo keyframe");
                    }
                }
                if (waitingKey && !pkt.IsKeyframe && !pkt.IsConfig)
                {
                    Interlocked.Increment(ref _droppedLocal);
                    if (Environment.TickCount64 - lastKeyRequest > 1000)
                    {
                        lastKeyRequest = Environment.TickCount64;
                        _ = conn.SendControlAsync("keyframe");
                    }
                    continue;
                }
                if (pkt.IsKeyframe) waitingKey = false;

                var target = _buffers[_bufIndex];
                bool produced;
                try { produced = decoder.Decode(pkt.Data.Span, pkt.PtsUs, target); }
                catch (Exception e) { Log.E("Decoder", "Excecao ao decodificar", e); continue; }
                if (!produced) continue;

                Interlocked.Increment(ref _decodedWindow);
                Interlocked.Exchange(ref _lastFrameTicks, Environment.TickCount64);
                _resolution = $"{target.SourceWidth}x{target.SourceHeight}";
                if (conn.Clock.HasSample)
                {
                    double lat = (ClockSync.NowUs() - conn.Clock.PhoneToLocalUs(target.PtsUs)) / 1000.0;
                    lock (_latencies)
                    {
                        _latencies.Enqueue(lat);
                        while (_latencies.Count > 60) _latencies.Dequeue();
                    }
                }
                try { _vcam?.Send(target.Data); } catch (Exception e) { Log.W("VirtualCam", e.Message); }
                if (!_uiBusy)
                {
                    _uiBusy = true;
                    FrameReady?.Invoke(target);
                }
                _bufIndex = (_bufIndex + 1) % _buffers.Length;
            }
        }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
        finally
        {
            _decoder = null;
            decoder.Dispose();
        }
        return Task.CompletedTask;
    }

    /// <summary>A UI chama apos copiar o quadro para a tela (controle de fluxo do preview).</summary>
    public void FrameConsumed() => _uiBusy = false;

    /// <summary>Sem sinal: envia um quadro escuro a 5 fps para os apps nao congelarem a ultima imagem.</summary>
    private async Task IdleFrameLoop()
    {
        var idle = new FrameBuffer(_buffers[0].Width, _buffers[0].Height);
        for (int i = 0; i < idle.Data.Length; i += 3) { idle.Data[i] = 30; idle.Data[i + 1] = 16; idle.Data[i + 2] = 22; }
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(200, _cts.Token); } catch { break; }
            if (Environment.TickCount64 - Interlocked.Read(ref _lastFrameTicks) < 1500) continue;
            try { _vcam?.Send(idle.Data); } catch { }
        }
    }

    // ------------------------------------------------------------------ metricas

    private async Task StatsLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(1000, _cts.Token); } catch { break; }
            _metrics.Sample();
            var conn = Sessions.Current;
            double? lat = null;
            lock (_latencies) if (_latencies.Count > 0) lat = _latencies.OrderBy(x => x).ElementAt(_latencies.Count / 2);
            long decoded = Interlocked.Exchange(ref _decodedWindow, 0);
            var ps = _phoneStats;
            double? skew = null;
            if (conn != null && Settings.Audio.Mode == "phone" && _audio.LastPtsUs != 0 && _buffers.Length > 0)
            {
                // Diferenca entre o audio tocando agora e o ultimo quadro exibido (ambos no relogio do celular).
                long audioPlaying = _audio.LastPtsUs - (long)_audio.Buffered.TotalMicroseconds;
                long lastVideo = _buffers[(_bufIndex + _buffers.Length - 1) % _buffers.Length].PtsUs;
                if (lastVideo != 0) skew = (audioPlaying - lastVideo) / 1000.0;
            }
            if (_vcam != null) _vcamStatus = _vcam.IsConsumerConnected ? "Ativa - em uso" : "Ativa - sem apps conectados";
            Stats = new StudioStats
            {
                Connection = Sessions.State switch
                {
                    SessionState.Connected => "Conectado",
                    SessionState.Connecting => "Conectando",
                    SessionState.Reconnecting => "Reconectando",
                    SessionState.Failed => "Falhou",
                    _ => "Desconectado"
                },
                DeviceName = conn?.PeerName,
                Resolution = conn != null ? _resolution : "-",
                DecodedFps = decoded,
                ReceivedFps = conn?.Stats.VideoFps ?? 0,
                BitrateKbps = (conn?.Stats.BitrateBps ?? 0) / 1000,
                LatencyMs = conn != null ? lat : null,
                RttMs = conn?.Clock.HasSample == true ? conn.Clock.RttUs / 1000.0 : null,
                CpuPercent = _metrics.CpuPercent,
                MemoryMb = _metrics.WorkingSetBytes / 1048576.0,
                VirtualCamera = _vcamStatus,
                HardwareDecoding = _decoder?.HardwareAccelerated ?? false,
                DroppedFrames = Interlocked.Read(ref _droppedLocal) + ((long?)ps?["dropped"] ?? 0),
                DecodeErrors = _decoder?.DecodeErrors ?? 0,
                PhoneAudioDb = (double?)ps?["audioLevel"],
                AvSkewMs = skew,
                PhoneThermal = (int?)ps?["thermal"] ?? -1,
                PhoneBitrateKbps = ((double?)ps?["bitrate"] ?? 0) / 1000,
                PhoneTargetKbps = ((double?)ps?["currentBitrate"] ?? 0) / 1000
            };
            StatsUpdated?.Invoke(Stats);
        }
    }

    public async ValueTask DisposeAsync()
    {
        SaveSettings();
        await Sessions.DisconnectAsync();
        _cts.Cancel();
        if (_decodeTask != null) { try { await _decodeTask; } catch { } }
        _vcam?.Dispose();
        _audio.Dispose();
        Discovery.Dispose();
    }
}
