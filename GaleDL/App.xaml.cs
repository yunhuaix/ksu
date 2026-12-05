using System.Windows;
using System.Threading;
using GaleDL.Services;

namespace GaleDL;

public partial class App : Application
{
    private Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, "ksu.SingleInstance.Mutex", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("ksu 已经在运行了，请查看任务栏或系统托盘。", "ksu",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
