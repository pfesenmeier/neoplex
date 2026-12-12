using Microsoft.UI.Xaml;

namespace Neoplex.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log.Write($"unhandled: {e.Exception}");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var options = AppArguments.Parse(Environment.GetCommandLineArgs().Skip(1).ToArray());
        _window = new MainWindow(options);
        _window.Activate();
    }
}
