using System.Windows;

namespace Mosaica.UI.Wpf.RuntimeHarness;

internal sealed class App : Application
{
    internal App()
    {
        // Window.Close() must not tear down the dispatcher while MainWindow's
        // Closed handler is awaiting WpfMapControl/owner disposal.  The
        // handler performs Application.Shutdown only after that barrier.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        var supervisor = new WpfHarnessSupervisor(args);
        return supervisor.Run();
    }
}
