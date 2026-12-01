using System.Text.Json;
using LensStudio.Core.Protocol;

namespace LensStudio.Core.Devices;

/// <summary>Protege a chave de pareamento em repouso (DPAPI no Windows; ver LensStudio/Devices/DpapiKeyProtector.cs).</summary>
public interface IKeyProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

public sealed class PlainKeyProtector : IKeyProtector
{
    public byte[] Protect(byte[] data) => data;
    public byte[] Unprotect(byte[] data) => data;
}

public sealed class KnownDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? LastHost { get; set; }
    public int LastPort { get; set; } = LensProtocol.StreamPort;
    public DateTime PairedAt { get; set; }
    public DateTime LastConnected { get; set; }
    public string ProtectedKey { get; set; } = "";
}

/// <summary>Historico de dispositivos pareados + armazenamento de chaves (ITrustStore).</summary>
public sealed class DeviceRegistry : ITrustStore
{
    private readonly string _path;
    private readonly IKeyProtector _protector;
    private readonly object _lock = new();
    private List<KnownDevice> _devices = new();

    public event Action? Changed;

    public DeviceRegistry(string path, IKeyProtector protector)
    {
        _path = path;
        _protector = protector;
        Load();
    }

    public IReadOnlyList<KnownDevice> All
    {
        get { lock (_lock) return _devices.OrderByDescending(d => d.LastConnected).ToList(); }
    }

    public KnownDevice? Find(string id)
    {
        lock (_lock) return _devices.FirstOrDefault(d => d.Id == id);
    }

    public byte[]? KeyFor(string peerId)
    {
        var d = Find(peerId);
        if (d == null || string.IsNullOrEmpty(d.ProtectedKey)) return null;
        try { return _protector.Unprotect(Convert.FromBase64String(d.ProtectedKey)); }
        catch { return null; }
    }

    public void Save(string peerId, string peerName, byte[] key)
    {
        lock (_lock)
        {
            var d = _devices.FirstOrDefault(x => x.Id == peerId);
            if (d == null) { d = new KnownDevice { Id = peerId }; _devices.Add(d); }
            d.Name = peerName;
            d.PairedAt = DateTime.Now;
            d.ProtectedKey = Convert.ToBase64String(_protector.Protect(key));
        }
        Persist();
    }

    public void Touch(string id, string host, int port)
    {
        lock (_lock)
        {
            var d = _devices.FirstOrDefault(x => x.Id == id);
            if (d == null) return;
            d.LastHost = host;
            d.LastPort = port;
            d.LastConnected = DateTime.Now;
        }
        Persist();
    }

    public void Forget(string id)
    {
        lock (_lock) _devices.RemoveAll(d => d.Id == id);
        Persist();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
                _devices = JsonSerializer.Deserialize<List<KnownDevice>>(File.ReadAllText(_path)) ?? new();
        }
        catch (Exception e)
        {
            Diagnostics.Log.E("Registry", "Falha ao ler historico de dispositivos", e);
            _devices = new();
        }
    }

    private void Persist()
    {
        string json;
        lock (_lock) json = JsonSerializer.Serialize(_devices, new JsonSerializerOptions { WriteIndented = true });
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _path, true);
        Changed?.Invoke();
    }
}
