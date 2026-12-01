using System.Text.Json;
using System.Text.Json.Nodes;

namespace LensStudio.Core.Settings;

public sealed class VideoConfig
{
    public string CameraId { get; set; } = "0";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 30;
    public int BitrateKbps { get; set; } = 8000;
    public bool AdaptiveBitrate { get; set; } = true;
    public string Codec { get; set; } = "h264";

    public JsonObject ToMessage() => new()
    {
        ["type"] = "configure",
        ["cameraId"] = CameraId,
        ["width"] = Width,
        ["height"] = Height,
        ["fps"] = Fps,
        ["bitrate"] = BitrateKbps * 1000,
        ["adaptive"] = AdaptiveBitrate,
        ["codec"] = Codec
    };
}

public sealed class FilterSetting
{
    public bool On { get; set; }
    public double Value { get; set; }
}

/// <summary>Parametros do pipeline de imagem (processado na GPU do celular, ver GlPipeline.kt).</summary>
public sealed class ImageProfile
{
    public string Name { get; set; } = "Natural";
    public Dictionary<string, FilterSetting> Filters { get; set; } = DefaultFilters();
    public bool Mirror { get; set; }
    public int Rotation { get; set; }

    /// <summary>Valor neutro de cada filtro (filtro ligado no valor neutro nao altera a imagem).</summary>
    public static readonly IReadOnlyDictionary<string, (double min, double max, double neutral, string label)> Spec =
        new Dictionary<string, (double, double, double, string)>
        {
            ["brightness"] = (-0.5, 0.5, 0.0, "Brilho"),
            ["contrast"] = (0.5, 1.8, 1.0, "Contraste"),
            ["saturation"] = (0.0, 2.0, 1.0, "Saturacao"),
            ["sharpness"] = (0.0, 1.5, 0.0, "Nitidez"),
            ["temperature"] = (-1.0, 1.0, 0.0, "Temperatura"),
            ["tint"] = (-1.0, 1.0, 0.0, "Matiz (verde/magenta)"),
            ["exposure"] = (-2.0, 2.0, 0.0, "Exposicao (EV digital)"),
            ["gamma"] = (0.5, 2.0, 1.0, "Gama"),
            ["denoise"] = (0.0, 1.0, 0.0, "Reducao de ruido"),
        };

    public static Dictionary<string, FilterSetting> DefaultFilters() =>
        Spec.ToDictionary(kv => kv.Key, kv => new FilterSetting { On = false, Value = kv.Value.neutral });

    public static ImageProfile Preset(string name)
    {
        var p = new ImageProfile { Name = name };
        void Set(string k, double v) { p.Filters[k].On = true; p.Filters[k].Value = v; }
        switch (name)
        {
            case "Neutro":
                Set("contrast", 0.92); Set("saturation", 0.85);
                break;
            case "Vivido":
                Set("contrast", 1.15); Set("saturation", 1.35); Set("sharpness", 0.35);
                break;
            case "Natural":
            default:
                break;
        }
        return p;
    }

    public JsonObject ToMessage()
    {
        var filters = new JsonObject();
        foreach (var (k, f) in Filters)
            filters[k] = new JsonObject { ["on"] = f.On, ["value"] = f.Value };
        return new JsonObject { ["type"] = "filters", ["filters"] = filters, ["mirror"] = Mirror, ["rotation"] = Rotation };
    }

    public ImageProfile Clone() => JsonSerializer.Deserialize<ImageProfile>(JsonSerializer.Serialize(this))!;
}

public sealed class AudioConfig
{
    /// <summary>"phone" = usa o microfone do celular; "pc" = mantem o microfone do computador (nao recebe audio).</summary>
    public string Mode { get; set; } = "pc";
    public string Source { get; set; } = "mic";
    public double Gain { get; set; } = 1.0;
    public int SampleRate { get; set; } = 48000;
    public bool NoiseSuppression { get; set; } = true;
    public string? OutputDeviceName { get; set; }
    public double MonitorVolume { get; set; } = 1.0;

    public JsonObject ToMessage() => new()
    {
        ["type"] = "audio",
        ["enabled"] = Mode == "phone",
        ["source"] = Source,
        ["gain"] = Gain,
        ["sampleRate"] = SampleRate,
        ["noiseSuppression"] = NoiseSuppression
    };
}

public sealed class StudioSettings
{
    public string StudioId { get; set; } = Guid.NewGuid().ToString("N");
    public string StudioName { get; set; } = Environment.MachineName;
    public string? LastDeviceId { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public bool AutoStartStream { get; set; } = true;
    public bool VirtualCameraEnabled { get; set; } = true;
    public int VirtualCameraWidth { get; set; } = 1920;
    public int VirtualCameraHeight { get; set; } = 1080;
    public bool HardwareDecoding { get; set; } = true;
    public VideoConfig Video { get; set; } = new();
    public AudioConfig Audio { get; set; } = new();
    public ImageProfile Image { get; set; } = ImageProfile.Preset("Natural");
    public Dictionary<string, ImageProfile> SavedProfiles { get; set; } = new();

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static StudioSettings Load(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<StudioSettings>(File.ReadAllText(path), Opts) ?? new();
        }
        catch (Exception e) { Diagnostics.Log.E("Settings", "Configuracao corrompida, usando padrao", e); }
        return new StudioSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opts));
        File.Move(tmp, path, true);
    }
}
