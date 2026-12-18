using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using LensStudio.Core.Diagnostics;

namespace LensStudio.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.E("App", "Excecao nao tratada", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.E("App", "Task com excecao nao observada", args.Exception);
            args.SetObserved();
        };
        KeepFullSpeedInBackground();
        base.OnStartup(e);
    }

    // ---------------------------------------------------------------------------------------
    // No Windows 11, um app minimizado ou atras de outras janelas entra em "Power Throttling"
    // (EcoQoS): roda nos nucleos de eficiencia em clock baixo e tem a resolucao de timer
    // ignorada. Para um app de video em tempo real isso derruba o FPS. Aqui o Lens Studio
    // pede para ficar fora disso, sobe a prioridade do processo e fixa o timer em 1 ms.
    // ---------------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    private const int ProcessPowerThrottling = 4;
    private const uint ThrottleExecutionSpeed = 0x1;
    private const uint ThrottleIgnoreTimerResolution = 0x4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottlingState info, int size);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint ms);

    private static void KeepFullSpeedInBackground()
    {
        try
        {
            var state = new PowerThrottlingState
            {
                Version = 1,
                // Controla as duas politicas e deixa ambas DESLIGADAS (StateMask = 0).
                ControlMask = ThrottleExecutionSpeed | ThrottleIgnoreTimerResolution,
                StateMask = 0
            };
            bool ok = SetProcessInformation(Process.GetCurrentProcess().Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottlingState>());
            Log.I("App", ok ? "Power throttling desativado para o Lens Studio" : $"Nao foi possivel desativar o power throttling (erro {Marshal.GetLastWin32Error()})");
        }
        catch (Exception ex) { Log.W("App", "Power throttling: " + ex.Message); }
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; }
        catch (Exception ex) { Log.W("App", "Prioridade: " + ex.Message); }
        try { timeBeginPeriod(1); } catch { }
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.E("App", "Erro na interface", e.Exception);
        MessageBox.Show(e.Exception.Message, "Lens Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
