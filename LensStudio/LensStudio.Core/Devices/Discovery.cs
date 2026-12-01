using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LensStudio.Core.Diagnostics;
using LensStudio.Core.Protocol;

namespace LensStudio.Core.Devices;

public sealed record DiscoveredDevice(string Id, string Name, string Model, string Host, int Port, string Link, DateTime LastSeen)
{
    public bool IsUsb => Link == "usb";
    public string Display => $"{Name}  ({(IsUsb ? "USB" : "Wi-Fi")} {Host})";
}

/// <summary>
/// Escuta os beacons UDP enviados pelo Lens Mobile (porta 47800) em todas as interfaces,
/// incluindo a interface de rede criada pelo USB Tethering.
/// </summary>
public sealed class DiscoveryListener : IDisposable
{
    private readonly ConcurrentDictionary<string, DiscoveredDevice> _devices = new();
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;

    public event Action? DevicesChanged;

    public IReadOnlyList<DiscoveredDevice> Devices =>
        _devices.Values.Where(d => DateTime.Now - d.LastSeen < TimeSpan.FromSeconds(5))
            .OrderByDescending(d => d.IsUsb).ThenBy(d => d.Name).ToList();

    public void Start(int port = LensProtocol.DiscoveryPort)
    {
        _cts = new CancellationTokenSource();
        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        _ = Task.Run(() => ReceiveLoop(_cts.Token));
        _ = Task.Run(() => ExpireLoop(_cts.Token));
        Log.I("Discovery", $"Escutando beacons na porta UDP {port}");
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await _udp!.ReceiveAsync(ct);
                var d = Parse(r.Buffer, r.RemoteEndPoint.Address.ToString());
                if (d == null) continue;
                var key = d.Id + "|" + d.Link + "|" + d.Host;
                bool isNew = !_devices.ContainsKey(key);
                _devices[key] = d;
                if (isNew) { Log.I("Discovery", $"Encontrado {d.Display}"); DevicesChanged?.Invoke(); }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception e) { Log.W("Discovery", "Beacon invalido: " + e.Message); }
        }
    }

    private async Task ExpireLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(2000, ct); } catch { break; }
            var stale = _devices.Where(kv => DateTime.Now - kv.Value.LastSeen > TimeSpan.FromSeconds(6)).Select(kv => kv.Key).ToList();
            if (stale.Count == 0) continue;
            foreach (var k in stale) _devices.TryRemove(k, out _);
            DevicesChanged?.Invoke();
        }
    }

    /// <summary>Formato do beacon: JSON {"svc":"lens","v":1,"id","name","model","port","link":"wifi|usb"}.</summary>
    public static DiscoveredDevice? Parse(byte[] data, string fromHost)
    {
        if (data.Length > 2048) return null;
        var node = JsonNode.Parse(Encoding.UTF8.GetString(data)) as JsonObject;
        if (node == null || (string?)node["svc"] != "lens") return null;
        if ((int?)node["v"] != LensProtocol.Version) return null;
        var id = (string?)node["id"];
        if (string.IsNullOrWhiteSpace(id)) return null;
        return new DiscoveredDevice(
            id,
            (string?)node["name"] ?? "Android",
            (string?)node["model"] ?? "",
            fromHost,
            (int?)node["port"] ?? LensProtocol.StreamPort,
            (string?)node["link"] ?? "wifi",
            DateTime.Now);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _udp?.Dispose();
    }
}
