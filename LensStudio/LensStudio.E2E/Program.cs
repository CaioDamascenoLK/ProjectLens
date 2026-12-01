using System.Diagnostics;
using LensStudio.Core.Streaming;
using LensStudio.Media;
using LensStudio.Media.Processing;

if (args.Length < 2) { Console.WriteLine("uso: LensStudio.E2E <PhoneSimulator.dll> <arquivo.h264> [segundos=6]"); return 2; }
string simDll = args[0], h264 = args[1];
int seconds = args.Length > 2 ? int.Parse(args[2]) : 6;
const int port = 47931;
const string code = "55556666";
int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }

Process StartSim()
{
    var p = Process.Start(new ProcessStartInfo("dotnet", $"\"{simDll}\" \"{h264}\" {port} {code} 30") { RedirectStandardOutput = true })!;
    while (p.StandardOutput.ReadLine() is { } line) if (line == "READY") break;
    _ = Task.Run(async () => { while (await p.StandardOutput.ReadLineAsync() is { } l) Console.WriteLine("    [sim] " + l); });
    return p;
}

var dataDir = Path.Combine(Path.GetTempPath(), "lens-e2e-" + Guid.NewGuid().ToString("N")[..8]);
var sim = StartSim();
var engine = new StudioEngine(dataDir);
engine.Settings.VirtualCameraEnabled = false;
engine.Settings.AutoReconnect = true;
engine.Settings.VirtualCameraWidth = 1920;
engine.Settings.VirtualCameraHeight = 1080;
engine.Start();
Check(engine.MediaError == null, "FFmpeg carregado: " + (engine.MediaError ?? "ok"));

int frames = 0;
long centerSum = 0;
engine.FrameReady += f =>
{
    Interlocked.Increment(ref frames);
    int idx = (f.Height / 2) * f.Stride + (f.Width / 2) * 3;
    centerSum += f.Data[idx] + f.Data[idx + 1] + f.Data[idx + 2];
    engine.FrameConsumed();
};
StudioStats? last = null;
engine.StatsUpdated += s => last = s;

try
{
    await engine.ConnectAsync("127.0.0.1", port, null, code);
    Check(engine.Sessions.State == SessionState.Connected, "pareamento com o simulador");
    await Task.Delay(5000);
    static double SettledMb()
    {
        // Mede apos GC completo: sem isso o crescimento "preguicoso" do heap parece vazamento.
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        using var pr = Process.GetCurrentProcess();
        return pr.PrivateMemorySize64 / 1048576.0;
    }
    var memStart = SettledMb();
    var lat = new List<double>();
    engine.StatsUpdated += st => { if (st.LatencyMs is { } l) lock (lat) lat.Add(l); };
    for (int t = 5; t < seconds; t += 15)
    {
        await Task.Delay(Math.Min(15, seconds - t) * 1000);
        Console.WriteLine($"    t={Math.Min(t + 15, seconds)}s memoria privada apos GC={SettledMb():F0} MB, gerenciada={GC.GetTotalMemory(false) / 1048576.0:F1} MB");
    }
    var s = last!;
    lock (lat) if (lat.Count > 0) Console.WriteLine($"    latencia mediana {lat.OrderBy(x => x).ElementAt(lat.Count / 2):F1} ms, p95 {lat.OrderBy(x => x).ElementAt((int)(lat.Count * 0.95)):F1} ms, max {lat.Max():F1} ms em {lat.Count} amostras");
    var memEnd = SettledMb();
    Console.WriteLine($"    memoria privada apos GC: {memStart:F0} MB aos 5 s, {memEnd:F0} MB aos {seconds} s");
    Check(memEnd - memStart < 20, $"sem vazamento de memoria ({memEnd - memStart:+0;-0} MB)");
    Console.WriteLine($"    fps decod={s.DecodedFps} recebidos={s.ReceivedFps:F1} bitrate={s.BitrateKbps:F0} kbps latencia={s.LatencyMs:F1} ms rtt={s.RttMs:F2} ms res={s.Resolution} cpu={s.CpuPercent:F1}% mem={s.MemoryMb:F0} MB hw={s.HardwareDecoding}");
    Check(s.DecodedFps >= 25, $"decodifica ~30 fps (obtido {s.DecodedFps})");
    Check(s.Resolution == "1280x720", $"resolucao da fonte 1280x720 (obtido {s.Resolution})");
    Check(s.LatencyMs is > 0 and < 150, $"latencia de rede+decodificacao local < 150 ms (obtido {s.LatencyMs:F1})");
    Check(frames > seconds * 20 && centerSum > 0, $"quadros entregues ao preview com conteudo ({frames})");
    Check(s.DecodeErrors == 0, $"sem erros de decodificacao ({s.DecodeErrors})");

    // Reconexao automatica: derruba o "celular" e sobe de novo.
    Console.WriteLine("    derrubando o simulador...");
    sim.Kill();
    await sim.WaitForExitAsync();
    await Task.Delay(1500);
    Check(engine.Sessions.State is SessionState.Reconnecting, $"entra em reconexao ({engine.Sessions.State})");
    sim = StartSim();
    var sw = Stopwatch.StartNew();
    while (engine.Sessions.State != SessionState.Connected && sw.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100);
    Check(engine.Sessions.State == SessionState.Connected, $"reconectou sozinho com a chave guardada em {sw.ElapsedMilliseconds} ms");
    int before = frames;
    await Task.Delay(2000);
    Check(frames - before > 30, $"video voltou apos reconexao ({frames - before} quadros em 2 s)");
}
catch (Exception e)
{
    Check(false, "excecao: " + e);
}
finally
{
    await engine.DisposeAsync();
    try { sim.Kill(); } catch { }
}
Console.WriteLine(failures == 0 ? "\nE2E OK" : $"\nE2E com {failures} falha(s)");
return failures == 0 ? 0 : 1;
