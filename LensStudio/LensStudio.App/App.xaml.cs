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
        base.OnStartup(e);
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.E("App", "Erro na interface", e.Exception);
        MessageBox.Show(e.Exception.Message, "Lens Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
