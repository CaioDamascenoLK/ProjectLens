using LensStudio.Core.Devices;
using LensStudio.Core.Diagnostics;
using LensStudio.Core.Protocol;

namespace LensStudio.Core.Streaming;

public enum SessionState { Idle, Connecting, Connected, Reconnecting, Failed }

/// <summary>Gerencia conexao, desconexao e reconexao automatica (com backoff) a um Lens Mobile.</summary>
public sealed class SessionManager
{
    private readonly LocalIdentity _identity;
    private readonly DeviceRegistry _registry;
    private readonly DiscoveryListener? _discovery;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _reconnectCts;
    private string? _targetId;

    public LensConnection? Current { get; private set; }
    public SessionState State { get; private set; } = SessionState.Idle;
    public bool AutoReconnect { get; set; } = true;

    public event Action<SessionState, string>? StateChanged;
    public event Action<LensConnection>? Opened;
    public event Action? Closed;

    public SessionManager(LocalIdentity identity, DeviceRegistry registry, DiscoveryListener? discovery)
    {
        _identity = identity;
        _registry = registry;
        _discovery = discovery;
    }

    private void SetState(SessionState s, string msg)
    {
        State = s;
        Log.I("Sessao", $"{s}: {msg}");
        StateChanged?.Invoke(s, msg);
    }

    /// <summary>Conecta. Com <paramref name="pairingCode"/> faz pareamento; sem ele, retoma com a chave guardada.</summary>
    public async Task ConnectAsync(string host, int port, string? deviceId, string? pairingCode, CancellationToken ct = default)
    {
        _reconnectCts?.Cancel();
        await DisconnectAsync();
        await _gate.WaitAsync(ct);
        try
        {
            SetState(SessionState.Connecting, $"Conectando a {host}:{port}...");
            var conn = await LensConnection.ConnectAsync(host, port, _identity, _registry, pairingCode == null ? deviceId : null, pairingCode, ct);
            Attach(conn);
        }
        catch (HandshakeException e)
        {
            SetState(SessionState.Failed, LensProtocol.ErrorMessagePt(e.Code));
            throw;
        }
        catch (Exception e)
        {
            SetState(SessionState.Failed, "Falha ao conectar: " + e.Message);
            throw;
        }
        finally { _gate.Release(); }
    }

    private void Attach(LensConnection conn)
    {
        Current = conn;
        _targetId = conn.PeerId;
        _registry.Touch(conn.PeerId, conn.Host, conn.Port);
        conn.Disconnected += err => OnDisconnected(conn, err);
        SetState(SessionState.Connected, $"Conectado a {conn.PeerName}");
        Opened?.Invoke(conn);
        conn.Start();
    }

    private void OnDisconnected(LensConnection conn, Exception? err)
    {
        if (!ReferenceEquals(Current, conn)) return;
        Current = null;
        Closed?.Invoke();
        if (err == null || !AutoReconnect || _targetId == null)
        {
            SetState(SessionState.Idle, "Desconectado");
            return;
        }
        _reconnectCts = new CancellationTokenSource();
        _ = ReconnectLoop(_targetId, _reconnectCts.Token);
    }

    private async Task ReconnectLoop(string deviceId, CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            attempt++;
            var delay = TimeSpan.FromMilliseconds(Math.Min(5000, 250 * Math.Pow(2, Math.Min(attempt, 5))));
            SetState(SessionState.Reconnecting, $"Reconectando (tentativa {attempt})...");
            try { await Task.Delay(delay, ct); } catch { return; }

            // Prefere o endereco anunciado agora (USB primeiro); senao, o ultimo endereco conhecido.
            var seen = _discovery?.Devices.FirstOrDefault(d => d.Id == deviceId);
            var known = _registry.Find(deviceId);
            string? host = seen?.Host ?? known?.LastHost;
            int port = seen?.Port ?? known?.LastPort ?? LensProtocol.StreamPort;
            if (host == null) continue;

            await _gate.WaitAsync(ct);
            try
            {
                var conn = await LensConnection.ConnectAsync(host, port, _identity, _registry, deviceId, null, ct);
                Attach(conn);
                return;
            }
            catch (HandshakeException e) when (e.Code is LensProtocol.ErrUnknownPeer or LensProtocol.ErrBadAuth)
            {
                SetState(SessionState.Failed, LensProtocol.ErrorMessagePt(e.Code));
                return;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Log.D("Sessao", "Tentativa falhou: " + e.Message); }
            finally { _gate.Release(); }
        }
    }

    public async Task DisconnectAsync()
    {
        _reconnectCts?.Cancel();
        _targetId = null;
        var c = Current;
        Current = null;
        if (c != null)
        {
            await c.DisposeAsync();
            Closed?.Invoke();
            SetState(SessionState.Idle, "Desconectado pelo usuario");
        }
    }
}
