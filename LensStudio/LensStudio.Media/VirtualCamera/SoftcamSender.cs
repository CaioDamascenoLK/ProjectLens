using System.Runtime.InteropServices;
using LensStudio.Core.Diagnostics;

namespace LensStudio.Media.VirtualCamera;

/// <summary>
/// Webcam virtual real via softcam (https://github.com/tshino/softcam, MIT): um filtro
/// DirectShow registrado no sistema ("DirectShow Softcam") que aparece para OBS, Discord,
/// Zoom, Teams classico e navegadores baseados em Chromium.
///
/// O mesmo softcam.dll e usado pelo Lens Studio (API de envio) e pelos apps de camera
/// (filtro registrado com regsvr32). Ver VirtualCamera/README.md.
/// </summary>
public sealed class SoftcamSender : IDisposable
{
    private const string Dll = "softcam.dll";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr scCreateCamera(int width, int height, float framerate);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void scDeleteCamera(IntPtr camera);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void scSendFrame(IntPtr camera, byte* imageBits);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool scIsConnected(IntPtr camera);

    private IntPtr _cam;
    private readonly object _lock = new();

    public int Width { get; }
    public int Height { get; }
    public long FramesSent { get; private set; }

    private SoftcamSender(IntPtr cam, int w, int h)
    {
        _cam = cam;
        Width = w;
        Height = h;
    }

    /// <summary>Cria a camera virtual. Largura e altura devem ser multiplos de 4.</summary>
    public static SoftcamSender? TryCreate(int width, int height, out string? error)
    {
        error = null;
        width &= ~3;
        height &= ~3;
        try
        {
            // framerate 0 = cada quadro e entregue imediatamente (fonte em tempo real).
            var cam = scCreateCamera(width, height, 0f);
            if (cam == IntPtr.Zero)
            {
                error = "softcam recusou criar a camera (outra instancia do Lens Studio ou outro app ja esta usando).";
                return null;
            }
            Log.I("VirtualCam", $"Webcam virtual ativa: {width}x{height}");
            return new SoftcamSender(cam, width, height);
        }
        catch (DllNotFoundException)
        {
            error = "softcam.dll nao encontrado ao lado do LensStudio.exe. Veja VirtualCamera/README.md.";
        }
        catch (EntryPointNotFoundException e)
        {
            error = "softcam.dll incompativel: " + e.Message;
        }
        catch (BadImageFormatException)
        {
            error = "softcam.dll com arquitetura errada (use a versao x64).";
        }
        return null;
    }

    public bool IsConsumerConnected
    {
        get { lock (_lock) return _cam != IntPtr.Zero && scIsConnected(_cam); }
    }

    public unsafe void Send(byte[] bgr24)
    {
        if (bgr24.Length < Width * Height * 3) throw new ArgumentException("Quadro menor que a camera virtual");
        lock (_lock)
        {
            if (_cam == IntPtr.Zero) return;
            fixed (byte* p = bgr24) scSendFrame(_cam, p);
            FramesSent++;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_cam == IntPtr.Zero) return;
            scDeleteCamera(_cam);
            _cam = IntPtr.Zero;
        }
        Log.I("VirtualCam", "Webcam virtual encerrada");
    }
}
