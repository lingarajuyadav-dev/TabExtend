using System.Threading;
using System.Windows;

namespace TabExtend.Host.App;

public partial class App : Application
{
    private static Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(true, "Local\\TabExtendHostSingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("TabExtend Host is already running.", "TabExtend Host", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
