using System.Diagnostics;
using System.Runtime.InteropServices;
using LensStudio.Core.Devices;

namespace LensStudio.Media.Diagnostics;

/// <summary>Uso de CPU (%) e memoria do proprio processo.</summary>
public sealed class ProcessMetrics
{
    private readonly Process _proc = Process.GetCurrentProcess();
    private TimeSpan _lastCpu;
    private DateTime _lastWall = DateTime.UtcNow;

    public double CpuPercent { get; private set; }
    public long WorkingSetBytes { get; private set; }
    public long ManagedBytes { get; private set; }

    public void Sample()
    {
        _proc.Refresh();
        var now = DateTime.UtcNow;
        var cpu = _proc.TotalProcessorTime;
        double wall = (now - _lastWall).TotalMilliseconds;
        if (wall > 0 && _lastCpu != TimeSpan.Zero)
            CpuPercent = (cpu - _lastCpu).TotalMilliseconds / (wall * Environment.ProcessorCount) * 100.0;
        _lastCpu = cpu;
        _lastWall = now;
        WorkingSetBytes = _proc.WorkingSet64;
        ManagedBytes = GC.GetTotalMemory(false);
    }
}

/// <summary>Protege as chaves de pareamento com DPAPI (escopo do usuario do Windows).</summary>
public sealed class DpapiKeyProtector : IKeyProtector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    public byte[] Protect(byte[] data) => Run(data, true);
    public byte[] Unprotect(byte[] data) => Run(data, false);

    private static byte[] Run(byte[] data, bool protect)
    {
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = data.Length, pbData = handle.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref input, "LensStudio", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally { LocalFree(output.pbData); }
        }
        finally { handle.Free(); }
    }
}
