using Microsoft.UI.Xaml;
using Neoplex.Core.Nvim;

namespace Neoplex.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log.Write($"unhandled: {e.Exception}");
        // Bridges and keep-alives end with Neoplex; their pipes close anyway, this is just tidier.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => HostBridges.Shared.Shutdown();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var options = AppArguments.Parse(Environment.GetCommandLineArgs().Skip(1).ToArray());
        _window = new MainWindow(options);
        _window.Activate();
    }
}
