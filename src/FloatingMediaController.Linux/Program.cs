using Avalonia;
using Avalonia.Media;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;

namespace FloatingMediaController;

internal static class Program
{
    private const string Usage =
        """
        Floating Media Controller: every playing tab and app, in one floating widget.

        Usage: floating-media-controller [command]

          (none)      start the widget, or show the running one
          --show      show the running widget (start it if it is not running)
          --toggle    what the global shortcut does: minimize the widget when it is on screen, bring it
                      back when it is hidden, make it glow when it is collapsed to its pill. Bind it to a
                      key where the desktop does not let the app set its own shortcut (Settings says).
          --quit      quit the running widget
          --version   print the version
        """;

    /// <summary>Set when this copy owns the single-instance lock; the app listens on it.</summary>
    internal static SingleInstance? Instance { get; private set; }

    /// <summary>The command this launch was started with, applied once the window exists.</summary>
    internal static string StartCommand { get; private set; } = SingleInstance.Show;

    [STAThread]
    public static int Main(string[] args)
    {
        string command;
        switch (args.FirstOrDefault())
        {
            case null or "--show" or "show":
                command = SingleInstance.Show;
                break;
            case "--toggle" or "toggle":
                command = SingleInstance.Toggle;
                break;
            case "--quit" or "quit":
                command = SingleInstance.Quit;
                break;
            case "--version":
                Console.WriteLine(typeof(Program).Assembly.GetName().Version?.ToString(3));
                return 0;
            case "-h" or "--help":
                Console.WriteLine(Usage);
                return 0;
            default:
                Console.Error.WriteLine($"Unknown argument: {args[0]}\n\n{Usage}");
                return 2;
        }

        Instance = SingleInstance.TryAcquire();
        if (Instance is null)
        {
            // Another copy runs: pass it the command.
            var delivered = SingleInstance.SendAsync(command).GetAwaiter().GetResult();
            if (!delivered)
                Console.Error.WriteLine("Floating Media Controller is running but did not answer.");
            return delivered ? 0 : 1;
        }

        if (command == SingleInstance.Quit)
        {
            Instance.Dispose();
            return 0; // nothing was running
        }

        StartCommand = command;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error(e.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };

        Log.Info($"Starting {typeof(Program).Assembly.GetName().Version?.ToString(3)}");
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        }
        finally
        {
            Instance.Dispose();
        }
    }

    // Also used by the Avalonia previewer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { WmClass = "FloatingMediaController" })
            // The bundled font as the default, so the widget starts on a system with no fonts installed
            // (a minimal Arch install or container); system fonts are still used as fallbacks.
            .With(new FontManagerOptions { DefaultFamilyName = "avares://FloatingMediaController.Linux/Assets/Fonts#Selawik" })
            .LogToTrace();
}
