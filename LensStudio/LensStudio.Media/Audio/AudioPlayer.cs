using System.Runtime.InteropServices;
using LensStudio.Core.Diagnostics;
using LensStudio.Core.Protocol;
using NAudio.Wave;

namespace LensStudio.Media.Audio;

/// <summary>
/// Reproduz o audio PCM do celular em um dispositivo de saida do Windows.
/// Para usar como microfone em Discord/Zoom, escolha como saida um cabo de audio
/// virtual (ex.: "CABLE Input" do VB-CABLE) e selecione "CABLE Output" como microfone no app.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    private WaveOutEvent? _out;
    private BufferedWaveProvider? _buffer;
    private int _rate, _channels;
    private readonly object _lock = new();

    public string? DeviceName { get; private set; }
    public float Volume { get; set; } = 1f;
    /// <summary>Atraso alvo do buffer (jitter buffer).</summary>
    public TimeSpan TargetLatency { get; set; } = TimeSpan.FromMilliseconds(60);
    public long DroppedBlocks { get; private set; }
    public long LastPtsUs { get; private set; }

    // Enumeracao de saidas direto no winmm.dll: no NAudio 2.x a classe WaveOut (com DeviceCount e
    // GetCapabilities) fica no pacote NAudio.WinForms; aqui so usamos NAudio.WinMM (WaveOutEvent).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "waveOutGetDevCapsW")]
    private static extern int waveOutGetDevCaps(IntPtr deviceId, ref WaveOutCaps caps, int size);

    /// <summary>Nomes dos dispositivos de saida, na ordem dos indices usados por WaveOutEvent.DeviceNumber.</summary>
    public static IReadOnlyList<string> OutputDevices()
    {
        var list = new List<string>();
        int n = waveOutGetNumDevs();
        for (int i = 0; i < n; i++)
        {
            var caps = new WaveOutCaps();
            list.Add(waveOutGetDevCaps((IntPtr)i, ref caps, Marshal.SizeOf<WaveOutCaps>()) == 0 ? caps.szPname : $"Dispositivo {i}");
        }
        return list;
    }

    public void SetDevice(string? name)
    {
        lock (_lock)
        {
            DeviceName = name;
            Stop();
        }
    }

    public void Feed(AudioPacket p)
    {
        lock (_lock)
        {
            if (_out == null || p.SampleRate != _rate || p.Channels != _channels) Start(p.SampleRate, p.Channels);
            var buf = _buffer!;
            // Se o buffer passar de 4x o alvo (rede engasgou), descarta para nao acumular atraso.
            if (buf.BufferedDuration > TargetLatency * 4)
            {
                buf.ClearBuffer();
                DroppedBlocks++;
            }
            buf.AddSamples(p.Pcm.ToArray(), 0, p.Pcm.Length);
            _out!.Volume = Math.Clamp(Volume, 0f, 1f);
            if (_out.PlaybackState != PlaybackState.Playing && buf.BufferedDuration >= TargetLatency) _out.Play();
            LastPtsUs = p.PtsUs;
        }
    }

    public TimeSpan Buffered
    {
        get { lock (_lock) return _buffer?.BufferedDuration ?? TimeSpan.Zero; }
    }

    private void Start(int rate, int channels)
    {
        Stop();
        _rate = rate;
        _channels = channels;
        _buffer = new BufferedWaveProvider(new WaveFormat(rate, 16, channels))
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true
        };
        int device = -1; // -1 = dispositivo padrao do Windows (WAVE_MAPPER)
        if (DeviceName != null)
        {
            var names = OutputDevices();
            for (int i = 0; i < names.Count; i++)
                if (names[i] == DeviceName) device = i;
        }
        _out = new WaveOutEvent { DeviceNumber = device, DesiredLatency = 60, NumberOfBuffers = 3 };
        _out.Init(_buffer);
        Log.I("Audio", $"Reproducao {rate} Hz/{channels} canal(is) em {(DeviceName ?? "dispositivo padrao")}");
    }

    public void Stop()
    {
        lock (_lock)
        {
            try { _out?.Stop(); } catch { }
            _out?.Dispose();
            _out = null;
            _buffer = null;
        }
    }

    public void Dispose() => Stop();
}using System.Runtime.InteropServices;
using LensStudio.Core.Diagnostics;
using LensStudio.Core.Protocol;
using NAudio.Wave;

namespace LensStudio.Media.Audio;

/// <summary>
/// Reproduz o audio PCM do celular em um dispositivo de saida do Windows.
/// Para usar como microfone em Discord/Zoom, escolha como saida um cabo de audio
/// virtual (ex.: "CABLE Input" do VB-CABLE) e selecione "CABLE Output" como microfone no app.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    private WaveOutEvent? _out;
    private BufferedWaveProvider? _buffer;
    private int _rate, _channels;
    private readonly object _lock = new();

    public string? DeviceName { get; private set; }
    public float Volume { get; set; } = 1f;
    /// <summary>Atraso alvo do buffer (jitter buffer).</summary>
    public TimeSpan TargetLatency { get; set; } = TimeSpan.FromMilliseconds(60);
    public long DroppedBlocks { get; private set; }
    public long LastPtsUs { get; private set; }

    // Enumeracao de saidas direto no winmm.dll: no NAudio 2.x a classe WaveOut (com DeviceCount e
    // GetCapabilities) fica no pacote NAudio.WinForms; aqui so usamos NAudio.WinMM (WaveOutEvent).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "waveOutGetDevCapsW")]
    private static extern int waveOutGetDevCaps(IntPtr deviceId, ref WaveOutCaps caps, int size);

    /// <summary>Nomes dos dispositivos de saida, na ordem dos indices usados por WaveOutEvent.DeviceNumber.</summary>
    public static IReadOnlyList<string> OutputDevices()
    {
        var list = new List<string>();
        int n = waveOutGetNumDevs();
        for (int i = 0; i < n; i++)
        {
            var caps = new WaveOutCaps();
            list.Add(waveOutGetDevCaps((IntPtr)i, ref caps, Marshal.SizeOf<WaveOutCaps>()) == 0 ? caps.szPname : $"Dispositivo {i}");
        }
        return list;
    }

    public void SetDevice(string? name)
    {
        lock (_lock)
        {
            DeviceName = name;
            Stop();
        }
    }

    public void Feed(AudioPacket p)
    {
        lock (_lock)
        {
            if (_out == null || p.SampleRate != _rate || p.Channels != _channels) Start(p.SampleRate, p.Channels);
            var buf = _buffer!;
            // Se o buffer passar de 4x o alvo (rede engasgou), descarta para nao acumular atraso.
            if (buf.BufferedDuration > TargetLatency * 4)
            {
                buf.ClearBuffer();
                DroppedBlocks++;
            }
            buf.AddSamples(p.Pcm.ToArray(), 0, p.Pcm.Length);
            _out!.Volume = Math.Clamp(Volume, 0f, 1f);
            if (_out.PlaybackState != PlaybackState.Playing && buf.BufferedDuration >= TargetLatency) _out.Play();
            LastPtsUs = p.PtsUs;
        }
    }

    public TimeSpan Buffered
    {
        get { lock (_lock) return _buffer?.BufferedDuration ?? TimeSpan.Zero; }
    }

    private void Start(int rate, int channels)
    {
        Stop();
        _rate = rate;
        _channels = channels;
        _buffer = new BufferedWaveProvider(new WaveFormat(rate, 16, channels))
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true
        };
        int device = -1; // -1 = dispositivo padrao do Windows (WAVE_MAPPER)
        if (DeviceName != null)
        {
            var names = OutputDevices();
            for (int i = 0; i < names.Count; i++)
                if (names[i] == DeviceName) device = i;
        }
        _out = new WaveOutEvent { DeviceNumber = device, DesiredLatency = 60, NumberOfBuffers = 3 };
        _out.Init(_buffer);
        Log.I("Audio", $"Reproducao {rate} Hz/{channels} canal(is) em {(DeviceName ?? "dispositivo padrao")}");
    }

    public void Stop()
    {
        lock (_lock)
        {
            try { _out?.Stop(); } catch { }
            _out?.Dispose();
            _out = null;
            _buffer = null;
        }
    }

    public void Dispose() => Stop();
}