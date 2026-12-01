using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LensStudio.Core.Devices;
using LensStudio.Core.Diagnostics;
using LensStudio.Core.Settings;
using LensStudio.Core.Streaming;
using LensStudio.Media;
using LensStudio.Media.Processing;

namespace LensStudio.App;

public partial class MainWindow : Window
{
    private readonly StudioEngine _engine;
    private bool _syncing = true;     // suprime eventos enquanto a UI e preenchida por codigo
    private bool _closingDone;
    private WriteableBitmap? _bitmap;
    private DateTime _lastFrame = DateTime.MinValue;
    private JsonObject? _activeCamera;
    private readonly Dictionary<string, (CheckBox check, Slider slider, TextBlock value)> _filterRows = new();
    private readonly Dictionary<string, DispatcherTimer> _debounce = new();
    private readonly Dictionary<string, FrameworkElement> _controlWidgets = new();

    private static readonly Dictionary<string, string> AfNames = new()
    {
        ["continuous"] = "Continuo (video)", ["auto"] = "Automatico (toque para focar)", ["manual"] = "Manual"
    };
    private static readonly Dictionary<string, string> AwbNames = new()
    {
        ["auto"] = "Automatico", ["incandescent"] = "Incandescente", ["fluorescent"] = "Fluorescente",
        ["warm_fluorescent"] = "Fluorescente quente", ["daylight"] = "Luz do dia", ["cloudy"] = "Nublado",
        ["twilight"] = "Crepusculo", ["shade"] = "Sombra"
    };
    private static readonly Dictionary<string, string> NrNames = new()
    {
        ["off"] = "Desligada", ["fast"] = "Rapida", ["high_quality"] = "Alta qualidade"
    };
    private static readonly Dictionary<string, string> AudioSourceNames = new()
    {
        ["mic"] = "Microfone padrao", ["camcorder"] = "Filmadora (otimizado p/ video)",
        ["voice_recognition"] = "Reconhecimento de voz", ["voice_communication"] = "Chamada (com cancelamento de eco)",
        ["unprocessed"] = "Sem processamento"
    };

    public MainWindow()
    {
        InitializeComponent();
        _engine = new StudioEngine();

        _engine.FrameReady += OnFrame;
        _engine.StatsUpdated += s => Dispatcher.BeginInvoke(() => ShowStats(s));
        _engine.CapsChanged += caps => Dispatcher.BeginInvoke(() => OnCaps(caps));
        _engine.PhoneStateChanged += st => Dispatcher.BeginInvoke(() => OnPhoneState(st));
        _engine.PhoneError += msg => Dispatcher.BeginInvoke(() => ConnectError.Text = "Celular: " + msg);
        _engine.Sessions.StateChanged += (st, msg) => Dispatcher.BeginInvoke(() => OnSessionState(st, msg));
        _engine.Discovery.DevicesChanged += () => Dispatcher.BeginInvoke(RefreshDiscovered);
        _engine.Registry.Changed += () => Dispatcher.BeginInvoke(RefreshKnown);
        Log.EntryAdded += e => Dispatcher.BeginInvoke(() =>
        {
            LogList.Items.Add(e.ToString());
            while (LogList.Items.Count > 500) LogList.Items.RemoveAt(0);
            LogList.ScrollIntoView(LogList.Items[^1]);
        });

        LoadSettingsIntoUi();
        BuildFilterRows();
        BuildCameraControls(null);

        _engine.Start();
        if (_engine.MediaError != null)
        {
            NoSignalHint.Text = _engine.MediaError;
            ConnectError.Text = _engine.MediaError;
        }
        VcamStatus.Text = _engine.Stats.VirtualCamera;
        RefreshKnown();

        // Atualiza a lista de dispositivos periodicamente (expiracao de beacons).
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        t.Tick += (_, _) => RefreshDiscovered();
        t.Start();
        _syncing = false;
        Closing += OnClosingWindow;
    }

    // =================================================================== preview e metricas

    private void OnFrame(FrameBuffer f)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            try
            {
                if (_bitmap == null || _bitmap.PixelWidth != f.Width || _bitmap.PixelHeight != f.Height)
                {
                    _bitmap = new WriteableBitmap(f.Width, f.Height, 96, 96, PixelFormats.Bgr24, null);
                    Preview.Source = _bitmap;
                }
                _bitmap.WritePixels(new Int32Rect(0, 0, f.Width, f.Height), f.Data, f.Stride, 0);
                _lastFrame = DateTime.UtcNow;
                NoSignal.Visibility = Visibility.Collapsed;
            }
            finally
            {
                _engine.FrameConsumed();
            }
        });
    }

    private void ShowStats(StudioStats s)
    {
        MRes.Text = s.Resolution;
        MFps.Text = s.DeviceName == null ? "-" : $"{s.DecodedFps:F0}";
        MBitrate.Text = s.DeviceName == null ? "-" : s.BitrateKbps >= 1000 ? $"{s.BitrateKbps / 1000:F1} Mbps" : $"{s.BitrateKbps:F0} kbps";
        MLatency.Text = s.LatencyMs is { } l ? $"{l:F0} ms" : "-";
        MRtt.Text = s.RttMs is { } r ? $"{r:F1} ms" : "-";
        MCpu.Text = $"{s.CpuPercent:F1} %";
        MMem.Text = $"{s.MemoryMb:F0} MB";
        MVcam.Text = s.VirtualCamera;
        VcamStatus.Text = s.VirtualCamera;
        MDecoder.Text = s.DeviceName == null ? "-" : s.HardwareDecoding ? "GPU (D3D11VA)" : "CPU";
        MDrops.Text = s.DeviceName == null ? "-" : $"{s.DroppedFrames}" + (s.AvSkewMs is { } k ? $" / {k:+0;-0} ms" : "");
        if (s.PhoneAudioDb is { } db) LevelBar.Value = Math.Max(-60, db);
        if (DateTime.UtcNow - _lastFrame > TimeSpan.FromSeconds(2)) NoSignal.Visibility = Visibility.Visible;
        if (s.PhoneThermal >= 3) ConnectError.Text = "Aviso: o celular esta esquentando (estado termico " + s.PhoneThermal + "). Considere reduzir resolucao/FPS.";
    }

    private void OnSessionState(SessionState st, string msg)
    {
        StatusText.Text = st switch
        {
            SessionState.Connected => "Conectado",
            SessionState.Connecting => "Conectando...",
            SessionState.Reconnecting => "Reconectando...",
            SessionState.Failed => "Falhou",
            _ => "Desconectado"
        };
        StatusDot.Fill = (Brush)FindResource(st switch
        {
            SessionState.Connected => "Ok",
            SessionState.Connecting or SessionState.Reconnecting => "Warn",
            SessionState.Failed => "Danger",
            _ => "Muted"
        });
        var c = _engine.Sessions.Current;
        DeviceText.Text = c != null ? $"{c.PeerName} - {c.Host}" : "Nenhum dispositivo conectado";
        if (st == SessionState.Failed) ConnectError.Text = msg;
        if (st == SessionState.Connected) { ConnectError.Text = ""; CodeBox.Text = ""; }
    }

    // =================================================================== conexao

    private void RefreshDiscovered()
    {
        var selected = (DiscoveredList.SelectedItem as DiscoveredDevice)?.Id;
        var list = _engine.Discovery.Devices;
        DiscoveredList.ItemsSource = list;
        if (selected != null) DiscoveredList.SelectedItem = list.FirstOrDefault(d => d.Id == selected);
    }

    private void RefreshKnown()
    {
        KnownList.Items.Clear();
        foreach (var d in _engine.Registry.All)
            KnownList.Items.Add(new ListBoxItem { Content = $"{d.Name}   (ultimo: {d.LastHost ?? "?"}, {d.LastConnected:dd/MM HH:mm})", Tag = d });
    }

    private async void ConnectBtn_Click(object sender, RoutedEventArgs e)
    {
        ConnectError.Text = "";
        string? host; int port; string? id = null;
        if (DiscoveredList.SelectedItem is DiscoveredDevice d)
        {
            host = d.Host; port = d.Port; id = d.Id;
        }
        else
        {
            host = HostBox.Text.Trim();
            if (!int.TryParse(PortBox.Text, out port)) port = 47801;
        }
        if (string.IsNullOrEmpty(host)) { ConnectError.Text = "Escolha um dispositivo da lista ou digite o IP do celular."; return; }

        var code = new string(CodeBox.Text.Where(char.IsAsciiDigit).ToArray());
        bool known = id != null && _engine.Registry.KeyFor(id) != null;
        if (code.Length == 0 && !known)
        {
            if (id == null)
            {
                // IP manual sem codigo: tenta retomar com algum dispositivo ja pareado nesse endereco.
                var k = _engine.Registry.All.FirstOrDefault(x => x.LastHost == host);
                if (k != null) id = k.Id;
            }
            if (id == null || _engine.Registry.KeyFor(id) == null)
            {
                ConnectError.Text = "Primeira conexao: digite o codigo de 8 digitos exibido no Lens Mobile (toque em Parear).";
                return;
            }
        }
        if (code.Length != 0 && code.Length != 8) { ConnectError.Text = "O codigo tem 8 digitos."; return; }

        ConnectBtn.IsEnabled = false;
        try { await _engine.ConnectAsync(host, port, id, code.Length == 8 ? code : null); }
        catch (Exception ex) { ConnectError.Text = ex.Message; }
        finally { ConnectBtn.IsEnabled = true; }
    }

    private async void DisconnectBtn_Click(object sender, RoutedEventArgs e) => await _engine.DisconnectAsync();

    private async void ConnectKnown_Click(object sender, RoutedEventArgs e)
    {
        if ((KnownList.SelectedItem as ListBoxItem)?.Tag is not KnownDevice k) return;
        var seen = _engine.Discovery.Devices.FirstOrDefault(x => x.Id == k.Id);
        var host = seen?.Host ?? k.LastHost;
        if (host == null) { ConnectError.Text = "Endereco desconhecido; aguarde o celular aparecer na lista."; return; }
        try { await _engine.ConnectAsync(host, seen?.Port ?? k.LastPort, k.Id, null); }
        catch (Exception ex) { ConnectError.Text = ex.Message; }
    }

    private void ForgetKnown_Click(object sender, RoutedEventArgs e)
    {
        if ((KnownList.SelectedItem as ListBoxItem)?.Tag is not KnownDevice k) return;
        if (MessageBox.Show($"Esquecer {k.Name}? Sera preciso parear de novo.", "Lens Studio", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            _engine.Registry.Forget(k.Id);
    }

    private async void StartStream_Click(object sender, RoutedEventArgs e) => await _engine.StartStream();
    private async void StopStream_Click(object sender, RoutedEventArgs e) => await _engine.StopStream();
    private async void Keyframe_Click(object sender, RoutedEventArgs e) => await _engine.RequestKeyframe();

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var s = _engine.Settings;
        s.AutoReconnect = AutoReconnectCheck.IsChecked == true;
        s.AutoStartStream = AutoStartCheck.IsChecked == true;
        s.HardwareDecoding = HwDecodeCheck.IsChecked == true;
        _engine.Sessions.AutoReconnect = s.AutoReconnect;
        _engine.SaveSettings();
    }

    // =================================================================== capacidades e estado do celular

    private void OnCaps(JsonObject caps)
    {
        _syncing = true;
        try
        {
            CameraCombo.Items.Clear();
            foreach (var cam in caps["cameras"]?.AsArray() ?? new JsonArray())
            {
                if (cam is not JsonObject o) continue;
                CameraCombo.Items.Add(new ComboBoxItem { Content = (string?)o["label"] ?? (string?)o["id"], Tag = o });
            }
            var current = _engine.Settings.Video.CameraId;
            CameraCombo.SelectedItem = CameraCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string?)((JsonObject)i.Tag)["id"] == current)
                                       ?? CameraCombo.Items.Cast<ComboBoxItem>().FirstOrDefault();
            PopulateResolutions();

            AudioSourceCombo.Items.Clear();
            foreach (var src in caps["audioSources"]?.AsArray() ?? new JsonArray())
            {
                var key = (string?)src ?? "mic";
                AudioSourceCombo.Items.Add(new ComboBoxItem { Content = AudioSourceNames.GetValueOrDefault(key, key), Tag = key });
            }
            SelectByTag(AudioSourceCombo, _engine.Settings.Audio.Source);
            SampleRateCombo.Items.Clear();
            foreach (var r in caps["sampleRates"]?.AsArray() ?? new JsonArray { 48000 })
                SampleRateCombo.Items.Add(new ComboBoxItem { Content = $"{(int)r!} Hz", Tag = (int)r! });
            SelectByTag(SampleRateCombo, _engine.Settings.Audio.SampleRate);

            var dev = caps["device"] as JsonObject;
            PhoneInfo.Text = dev == null ? "" :
                $"Celular: {(string?)dev["manufacturer"]} {(string?)dev["model"]}, Android {(string?)dev["android"]} (API {(int?)dev["sdk"]})";
        }
        finally { _syncing = false; }
    }

    private void OnPhoneState(JsonObject st)
    {
        _syncing = true;
        try
        {
            if (st["config"] is JsonObject cfg)
            {
                var camId = (string?)cfg["cameraId"];
                _activeCamera = CameraCombo.Items.Cast<ComboBoxItem>().Select(i => (JsonObject)i.Tag).FirstOrDefault(o => (string?)o["id"] == camId);
                EncoderText.Text = $"No celular: {(int?)cfg["outputWidth"]}x{(int?)cfg["outputHeight"]} @ {(int?)cfg["fps"]} fps, " +
                                   $"{((int?)cfg["bitrate"] ?? 0) / 1000} kbps, encoder {(string?)cfg["encoder"] ?? "parado"}" +
                                   ((bool?)st["streaming"] == true ? " (transmitindo)" : " (parado)");
            }
            if (_controlWidgets.Count == 0 || !ReferenceEquals(_controlWidgets.GetValueOrDefault("__cam")?.Tag, _activeCamera))
                BuildCameraControls(_activeCamera);
            if (st["controls"] is JsonObject ctl) ApplyControlValues(ctl);
        }
        finally { _syncing = false; }
    }

    // =================================================================== aba Camera

    private void CameraCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        // Trocar de camera aplica na hora (resolucao/FPS mais proximos que a nova camera suporta).
        PopulateResolutions();
        ApplyCapture_Click(sender, e);
    }

    private void PopulateResolutions()
    {
        ResolutionCombo.Items.Clear();
        if ((CameraCombo.SelectedItem as ComboBoxItem)?.Tag is not JsonObject cam) return;
        var profiles = cam["profiles"]?.AsArray();
        if (profiles != null && profiles.Count > 0)
        {
            foreach (var p in profiles.OfType<JsonObject>())
            {
                int w = (int)p["width"]!, h = (int)p["height"]!;
                ResolutionCombo.Items.Add(new ComboBoxItem { Content = $"{w}x{h}  ({ProfileName(h)})", Tag = p });
            }
        }
        else
        {
            foreach (var s in (cam["sizes"]?.AsArray() ?? new JsonArray()).OfType<JsonArray>().Take(20))
            {
                var p = new JsonObject { ["width"] = (int)s[0]!, ["height"] = (int)s[1]!, ["fps"] = new JsonArray(24, 30) };
                ResolutionCombo.Items.Add(new ComboBoxItem { Content = $"{(int)s[0]!}x{(int)s[1]!}", Tag = p });
            }
        }
        var v = _engine.Settings.Video;
        ResolutionCombo.SelectedItem = ResolutionCombo.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(i => (int)((JsonObject)i.Tag)["width"]! == v.Width && (int)((JsonObject)i.Tag)["height"]! == v.Height)
            ?? ResolutionCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (int)((JsonObject)i.Tag)["height"]! == 1080)
            ?? ResolutionCombo.Items.Cast<ComboBoxItem>().FirstOrDefault();
        PopulateFps();
    }

    private static string ProfileName(int h) => h switch { 480 => "480p", 720 => "720p", 1080 => "1080p", 1440 => "1440p", 2160 => "4K", _ => $"{h}p" };

    private void ResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => PopulateFps();

    private void PopulateFps()
    {
        FpsCombo.Items.Clear();
        if ((ResolutionCombo.SelectedItem as ComboBoxItem)?.Tag is not JsonObject p) return;
        foreach (var f in p["fps"]?.AsArray() ?? new JsonArray())
            FpsCombo.Items.Add(new ComboBoxItem { Content = $"{(int)f!} fps", Tag = (int)f! });
        SelectByTag(FpsCombo, _engine.Settings.Video.Fps);
        if (FpsCombo.SelectedIndex < 0 && FpsCombo.Items.Count > 0) FpsCombo.SelectedIndex = Math.Min(1, FpsCombo.Items.Count - 1);
    }

    private void BitrateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BitrateLabel != null) BitrateLabel.Text = $"Bitrate maximo: {BitrateSlider.Value / 1000:F1} Mbps";
    }

    private async void ApplyCapture_Click(object sender, RoutedEventArgs e)
    {
        var v = _engine.Settings.Video;
        if ((CameraCombo.SelectedItem as ComboBoxItem)?.Tag is JsonObject cam) v.CameraId = (string?)cam["id"] ?? v.CameraId;
        if ((ResolutionCombo.SelectedItem as ComboBoxItem)?.Tag is JsonObject p) { v.Width = (int)p["width"]!; v.Height = (int)p["height"]!; }
        if ((FpsCombo.SelectedItem as ComboBoxItem)?.Tag is int fps) v.Fps = fps;
        v.BitrateKbps = (int)BitrateSlider.Value;
        v.AdaptiveBitrate = AdaptiveCheck.IsChecked == true;
        await _engine.ApplyVideoConfig();
    }

    /// <summary>Monta os controles do sensor com base nas capacidades REAIS da camera ativa.</summary>
    private void BuildCameraControls(JsonObject? cam)
    {
        CameraControlsPanel.Children.Clear();
        _controlWidgets.Clear();
        _controlWidgets["__cam"] = new FrameworkElement { Tag = cam };
        if (cam == null)
        {
            CameraControlsPanel.Children.Add(new TextBlock { Text = "Conecte um celular para ver os controles.", Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 8, 0, 0) });
            return;
        }

        var zr = cam["zoomRange"]?.AsArray();
        double zMin = (double?)zr?[0] ?? 1, zMax = (double?)zr?[1] ?? 1;
        AddSlider("zoom", "Zoom", zMin, zMax, 1, v => $"{v:F1}x", zMax > zMin);

        var af = (cam["afModes"]?.AsArray() ?? new JsonArray()).Select(x => (string)x!).ToList();
        AddCombo("afMode", "Foco", af.Select(k => (k, AfNames.GetValueOrDefault(k, k))), af.Count > 0);
        var focusBtn = new Button { Content = "Focar agora", HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = af.Contains("auto") };
        focusBtn.Click += async (_, _) => await _engine.SetCameraControl("triggerAf", true);
        CameraControlsPanel.Children.Add(focusBtn);
        double minFocus = (double?)cam["minFocusDistance"] ?? 0;
        AddSlider("focusDistance", "Distancia de foco (0 = infinito, max = mais perto)", 0, Math.Max(minFocus, 0.01), 0, v => $"{v:F2} dioptrias", minFocus > 0 && af.Contains("manual"));

        bool manual = (bool?)cam["manualSensor"] == true;
        AddCombo("aeMode", "Exposicao", manual ? new[] { ("auto", "Automatica"), ("manual", "Manual (ISO + tempo)") } : new[] { ("auto", "Automatica") }, true);
        var iso = cam["isoRange"] as JsonArray;
        AddSlider("iso", "ISO", (double?)iso?[0] ?? 100, (double?)iso?[1] ?? 100, 100, v => $"{v:F0}", manual && iso != null);
        var exp = cam["exposureRange"] as JsonArray;
        // Tempo de exposicao em escala logaritmica (log10 ns).
        double eMin = Math.Log10(Math.Max(1000, (double?)exp?[0] ?? 1e6)), eMax = Math.Log10(Math.Min(1e9, (double?)exp?[1] ?? 1e8));
        AddSlider("exposureNs", "Tempo de exposicao", eMin, eMax, 7.2, v => { double s = Math.Pow(10, v) / 1e9; return s >= 0.25 ? $"{s:F2} s" : $"1/{1 / s:F0} s"; }, manual && exp != null, log: true);

        var ev = cam["evRange"]?.AsArray();
        double evStep = (double?)cam["evStep"] ?? 0;
        int evMin = (int?)ev?[0] ?? 0, evMax = (int?)ev?[1] ?? 0;
        AddSlider("evIndex", "Compensacao de exposicao", evMin, evMax, 0, v => $"{v * evStep:+0.0;-0.0;0} EV", evMax > evMin, integer: true);

        var awb = (cam["awbModes"]?.AsArray() ?? new JsonArray()).Select(x => (string)x!).ToList();
        AddCombo("awbMode", "Balanco de branco", awb.Select(k => (k, AwbNames.GetValueOrDefault(k, k))), awb.Count > 0);

        var nr = (cam["noiseReductionModes"]?.AsArray() ?? new JsonArray()).Select(x => (string)x!).ToList();
        AddCombo("noiseReduction", "Reducao de ruido (ISP)", nr.Select(k => (k, NrNames.GetValueOrDefault(k, k))), nr.Count > 0);

        AddToggle("stabilization", "Estabilizacao eletronica (EIS)", (bool?)cam["videoStabilization"] == true);
        AddToggle("ois", "Estabilizacao optica (OIS)", (bool?)cam["ois"] == true);
        AddToggle("torch", "Lanterna", (bool?)cam["flash"] == true);
    }

    private void AddSlider(string key, string label, double min, double max, double initial, Func<double, string> fmt, bool enabled, bool log = false, bool integer = false)
    {
        var header = new DockPanel();
        var title = new TextBlock { Text = label, Style = (Style)FindResource("Label") };
        var val = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 12, Margin = new Thickness(0, 8, 0, 3), HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(val, Dock.Right);
        header.Children.Add(val);
        header.Children.Add(title);
        var slider = new Slider { Minimum = min, Maximum = Math.Max(max, min + 1e-6), Value = Math.Clamp(initial, min, max), IsEnabled = enabled, Tag = log };
        if (integer) { slider.TickFrequency = 1; slider.IsSnapToTickEnabled = true; }
        val.Text = enabled ? fmt(slider.Value) : "nao suportado";
        slider.ValueChanged += (_, _) =>
        {
            val.Text = fmt(slider.Value);
            if (_syncing) return;
            JsonNode value = log ? (long)Math.Pow(10, slider.Value) : integer ? (int)Math.Round(slider.Value) : (JsonNode)slider.Value;
            Debounced(key, () => _engine.SetCameraControl(key, value));
        };
        CameraControlsPanel.Children.Add(header);
        CameraControlsPanel.Children.Add(slider);
        _controlWidgets[key] = slider;
    }

    private void AddCombo(string key, string label, IEnumerable<(string key, string text)> items, bool enabled)
    {
        CameraControlsPanel.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Label") });
        var combo = new ComboBox { IsEnabled = enabled };
        foreach (var (k, t) in items) combo.Items.Add(new ComboBoxItem { Content = t, Tag = k });
        combo.SelectionChanged += async (_, _) =>
        {
            if (_syncing || (combo.SelectedItem as ComboBoxItem)?.Tag is not string v) return;
            await _engine.SetCameraControl(key, v);
        };
        CameraControlsPanel.Children.Add(combo);
        _controlWidgets[key] = combo;
    }

    private void AddToggle(string key, string label, bool enabled)
    {
        var check = new CheckBox { Content = enabled ? label : label + " (nao suportado)", IsEnabled = enabled };
        RoutedEventHandler h = async (_, _) =>
        {
            if (_syncing) return;
            await _engine.SetCameraControl(key, check.IsChecked == true);
        };
        check.Checked += h;
        check.Unchecked += h;
        CameraControlsPanel.Children.Add(check);
        _controlWidgets[key] = check;
    }

    /// <summary>Sincroniza os widgets com os valores efetivos informados pelo celular.</summary>
    private void ApplyControlValues(JsonObject ctl)
    {
        foreach (var (key, node) in ctl)
        {
            if (node == null || !_controlWidgets.TryGetValue(key, out var w)) continue;
            switch (w)
            {
                case Slider s when s.Tag is true:
                    s.Value = Math.Log10(Math.Max(1, (double)node));
                    break;
                case Slider s:
                    s.Value = (double)node;
                    break;
                case ComboBox c:
                    SelectByTag(c, (string)node!);
                    break;
                case CheckBox cb:
                    cb.IsChecked = (bool)node;
                    break;
            }
        }
        bool afManual = (string?)ctl["afMode"] == "manual";
        if (_controlWidgets.GetValueOrDefault("focusDistance") is Slider fd) fd.Opacity = afManual ? 1 : 0.5;
        bool aeManual = (string?)ctl["aeMode"] == "manual";
        foreach (var k in new[] { "iso", "exposureNs" })
            if (_controlWidgets.GetValueOrDefault(k) is Slider s) s.Opacity = aeManual ? 1 : 0.5;
        if (_controlWidgets.GetValueOrDefault("evIndex") is Slider ev) ev.Opacity = aeManual ? 0.5 : 1;
    }

    private void Debounced(string key, Func<Task> action)
    {
        if (!_debounce.TryGetValue(key, out var t))
        {
            t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _debounce[key] = t;
        }
        t.Stop();
        t.Tag = action;
        t.Tick -= DebounceTick;
        t.Tick += DebounceTick;
        t.Start();
    }

    private async void DebounceTick(object? sender, EventArgs e)
    {
        var t = (DispatcherTimer)sender!;
        t.Stop();
        if (t.Tag is Func<Task> a)
        {
            try { await a(); } catch (Exception ex) { Log.W("UI", ex.Message); }
        }
    }

    // =================================================================== aba Imagem

    private void BuildFilterRows()
    {
        FiltersPanel.Children.Clear();
        _filterRows.Clear();
        foreach (var (key, spec) in ImageProfile.Spec)
        {
            var header = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var value = new TextBlock { Foreground = (Brush)FindResource("Muted"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(value, Dock.Right);
            var check = new CheckBox { Content = spec.label, Margin = new Thickness(0, 2, 0, 2) };
            header.Children.Add(value);
            header.Children.Add(check);
            var slider = new Slider { Minimum = spec.min, Maximum = spec.max, Value = spec.neutral, TickFrequency = (spec.max - spec.min) / 100, IsSnapToTickEnabled = true };
            void changed()
            {
                value.Text = slider.Value.ToString("0.00");
                slider.Opacity = check.IsChecked == true ? 1 : 0.45;
                if (_syncing) return;
                var f = _engine.Settings.Image.Filters[key];
                f.On = check.IsChecked == true;
                f.Value = slider.Value;
                MarkCustomProfile();
                Debounced("filters", () => _engine.ApplyImageProfile());
            }
            slider.ValueChanged += (_, _) =>
            {
                if (!_syncing && check.IsChecked != true) { _syncing = true; check.IsChecked = true; _syncing = false; }
                changed();
            };
            check.Checked += (_, _) => changed();
            check.Unchecked += (_, _) => changed();
            FiltersPanel.Children.Add(header);
            FiltersPanel.Children.Add(slider);
            _filterRows[key] = (check, slider, value);
        }
        ShowImageProfile();
    }

    private void ShowImageProfile()
    {
        bool prev = _syncing;
        _syncing = true;
        var img = _engine.Settings.Image;
        foreach (var (key, (check, slider, value)) in _filterRows)
        {
            var f = img.Filters.GetValueOrDefault(key) ?? new FilterSetting { Value = ImageProfile.Spec[key].neutral };
            check.IsChecked = f.On;
            slider.Value = f.Value;
            value.Text = f.Value.ToString("0.00");
            slider.Opacity = f.On ? 1 : 0.45;
        }
        MirrorCheck.IsChecked = img.Mirror;
        SelectByTag(RotationCombo, img.Rotation.ToString());
        RefreshProfileCombo(img.Name);
        _syncing = prev;
    }

    private void RefreshProfileCombo(string selected)
    {
        ProfileCombo.Items.Clear();
        foreach (var n in new[] { "Natural", "Neutro", "Vivido", "Personalizado" })
            ProfileCombo.Items.Add(new ComboBoxItem { Content = n, Tag = n });
        foreach (var n in _engine.Settings.SavedProfiles.Keys)
            ProfileCombo.Items.Add(new ComboBoxItem { Content = "Salvo: " + n, Tag = "saved:" + n });
        SelectByTag(ProfileCombo, _engine.Settings.SavedProfiles.ContainsKey(selected) ? "saved:" + selected : selected);
        if (ProfileCombo.SelectedIndex < 0) SelectByTag(ProfileCombo, "Personalizado");
    }

    private void MarkCustomProfile()
    {
        if (_engine.Settings.Image.Name == "Personalizado") return;
        _engine.Settings.Image.Name = "Personalizado";
        bool prev = _syncing; _syncing = true;
        SelectByTag(ProfileCombo, "Personalizado");
        _syncing = prev;
    }

    private async void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || (ProfileCombo.SelectedItem as ComboBoxItem)?.Tag is not string tag || tag == "Personalizado") return;
        var cur = _engine.Settings.Image;
        ImageProfile next = tag.StartsWith("saved:") && _engine.Settings.SavedProfiles.TryGetValue(tag[6..], out var saved)
            ? saved.Clone()
            : ImageProfile.Preset(tag);
        if (!tag.StartsWith("saved:")) { next.Mirror = cur.Mirror; next.Rotation = cur.Rotation; }
        _engine.Settings.Image = next;
        ShowImageProfile();
        await _engine.ApplyImageProfile();
    }

    private async void Geometry_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var img = _engine.Settings.Image;
        img.Mirror = MirrorCheck.IsChecked == true;
        if ((RotationCombo.SelectedItem as ComboBoxItem)?.Tag is string r) img.Rotation = int.Parse(r);
        await _engine.ApplyImageProfile();
    }

    private void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        var name = ProfileNameBox.Text.Trim();
        if (name.Length == 0) return;
        var p = _engine.Settings.Image.Clone();
        p.Name = name;
        _engine.Settings.SavedProfiles[name] = p;
        _engine.Settings.Image.Name = name;
        _engine.SaveSettings();
        ProfileNameBox.Text = "";
        bool prev = _syncing; _syncing = true;
        RefreshProfileCombo(name);
        _syncing = prev;
    }

    private async void ResetImage_Click(object sender, RoutedEventArgs e)
    {
        _engine.Settings.Image = ImageProfile.Preset("Natural");
        ShowImageProfile();
        await _engine.ApplyImageProfile();
    }

    // =================================================================== aba Audio

    private void AudioMode_Changed(object sender, RoutedEventArgs e)
    {
        if (PhoneAudioPanel != null) PhoneAudioPanel.IsEnabled = AudioPhoneRadio.IsChecked == true;
    }

    private void GainSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (GainLabel != null) GainLabel.Text = $"Ganho: {GainSlider.Value:F1}x";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeLabel != null) VolumeLabel.Text = $"Volume de monitoramento: {VolumeSlider.Value * 100:F0}%";
    }

    private async void ApplyAudio_Click(object sender, RoutedEventArgs e)
    {
        var a = _engine.Settings.Audio;
        a.Mode = AudioPhoneRadio.IsChecked == true ? "phone" : "pc";
        if ((AudioSourceCombo.SelectedItem as ComboBoxItem)?.Tag is string src) a.Source = src;
        if ((SampleRateCombo.SelectedItem as ComboBoxItem)?.Tag is int rate) a.SampleRate = rate;
        a.Gain = GainSlider.Value;
        a.NoiseSuppression = NoiseCheck.IsChecked == true;
        a.OutputDeviceName = (AudioOutCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        a.MonitorVolume = VolumeSlider.Value;
        await _engine.ApplyAudio();
    }

    // =================================================================== aba Diagnostico

    private void Vcam_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        _engine.SetVirtualCamera(VcamCheck.IsChecked == true);
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(_engine.DataDir, "logs");
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        var s = _engine.Stats;
        var sb = new StringBuilder();
        sb.AppendLine($"Lens Studio {typeof(MainWindow).Assembly.GetName().Version} - {DateTime.Now}");
        sb.AppendLine($"Windows {Environment.OSVersion.Version}, {Environment.ProcessorCount} nucleos");
        sb.AppendLine($"Estado: {s.Connection} {s.DeviceName}");
        sb.AppendLine($"Resolucao {s.Resolution}, {s.DecodedFps} fps decod., {s.ReceivedFps:F1} fps recebidos, {s.BitrateKbps:F0} kbps");
        sb.AppendLine($"Latencia {s.LatencyMs:F1} ms, RTT {s.RttMs:F2} ms, descartes {s.DroppedFrames}, erros de decod. {s.DecodeErrors}");
        sb.AppendLine($"Celular: bitrate {s.PhoneBitrateKbps:F0} kbps (alvo atual {s.PhoneTargetKbps:F0}), termico {s.PhoneThermal}");
        sb.AppendLine($"CPU {s.CpuPercent:F1}%, memoria {s.MemoryMb:F0} MB, decoder {(s.HardwareDecoding ? "GPU" : "CPU")}, webcam virtual: {s.VirtualCamera}");
        sb.AppendLine(PhoneInfo.Text);
        sb.AppendLine("--- log recente ---");
        foreach (var l in Log.Snapshot().TakeLast(80)) sb.AppendLine(l.ToString());
        Clipboard.SetText(sb.ToString());
    }

    // =================================================================== util

    private void LoadSettingsIntoUi()
    {
        var s = _engine.Settings;
        AutoReconnectCheck.IsChecked = s.AutoReconnect;
        AutoStartCheck.IsChecked = s.AutoStartStream;
        HwDecodeCheck.IsChecked = s.HardwareDecoding;
        VcamCheck.IsChecked = s.VirtualCameraEnabled;
        BitrateSlider.Value = s.Video.BitrateKbps;
        BitrateLabel.Text = $"Bitrate maximo: {s.Video.BitrateKbps / 1000.0:F1} Mbps";
        AdaptiveCheck.IsChecked = s.Video.AdaptiveBitrate;
        AudioPhoneRadio.IsChecked = s.Audio.Mode == "phone";
        AudioPcRadio.IsChecked = s.Audio.Mode != "phone";
        PhoneAudioPanel.IsEnabled = s.Audio.Mode == "phone";
        GainSlider.Value = s.Audio.Gain;
        GainLabel.Text = $"Ganho: {s.Audio.Gain:F1}x";
        NoiseCheck.IsChecked = s.Audio.NoiseSuppression;
        VolumeSlider.Value = s.Audio.MonitorVolume;
        AudioSourceCombo.Items.Add(new ComboBoxItem { Content = AudioSourceNames["mic"], Tag = "mic" });
        AudioSourceCombo.SelectedIndex = 0;
        SampleRateCombo.Items.Add(new ComboBoxItem { Content = $"{s.Audio.SampleRate} Hz", Tag = s.Audio.SampleRate });
        SampleRateCombo.SelectedIndex = 0;
        AudioOutCombo.Items.Add(new ComboBoxItem { Content = "(dispositivo padrao do Windows)", Tag = null });
        foreach (var d in _engine.AudioOutputs()) AudioOutCombo.Items.Add(new ComboBoxItem { Content = d, Tag = d });
        AudioOutCombo.SelectedItem = AudioOutCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (i.Tag as string) == s.Audio.OutputDeviceName) ?? AudioOutCombo.Items[0];
    }

    private static void SelectByTag(ComboBox combo, object? tag)
    {
        combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, tag));
    }

    private async void OnClosingWindow(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closingDone) return;
        e.Cancel = true;
        IsEnabled = false;
        try { await _engine.DisposeAsync(); }
        catch (Exception ex) { Log.E("App", "Erro ao encerrar", ex); }
        _closingDone = true;
        Close();
    }
}
