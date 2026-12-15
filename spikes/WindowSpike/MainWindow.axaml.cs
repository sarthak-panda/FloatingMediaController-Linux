using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace WindowSpike;

/// <summary>
/// Phase 0 window spike. Arguments:
///   --x N --y N        position to request (the widget restores its last position this way)
///   --report FILE      write a JSON report of what the platform actually gave us
///   --exit-after S     quit after S seconds
/// </summary>
public partial class MainWindow : Window
{
    private readonly Dictionary<string, string> _args;
    private readonly List<string> _positions = new();
    private readonly string? _x11Setup;

    public MainWindow() : this(Array.Empty<string>()) { }

    public MainWindow(string[] args)
    {
        _args = ParseArgs(args);
        AvaloniaXamlLoader.Load(this);
        DataContext = new SampleWidget();

        // Set WM_CLASS and the window type before the window is mapped, so window managers
        // and compositor rules (Hyprland, Sway, i3) can match and float it from the start.
        _x11Setup = X11.TrySetup(TryGetPlatformHandle(), "floating-media-controller", "FloatingMediaController");

        if (_args.TryGetValue("x", out var xs) && _args.TryGetValue("y", out var ys))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(int.Parse(xs), int.Parse(ys));
        }

        this.FindControl<Border>("PanelFrame")!.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            Console.Error.WriteLine($"[spike] pointer pressed at {e.GetPosition(this)}, starting move drag");
            BeginMoveDrag(e);
        };
        this.FindControl<Button>("CloseButton")!.Click += (_, _) => Hide();
        PositionChanged += (_, e) => _positions.Add($"{e.Point.X},{e.Point.Y}");
        Opened += OnOpened;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        // Some compositors (Sway, GNOME) place a new window themselves and ignore the position it asked
        // for at map time. Asking again once it is on screen is how the widget gets its saved place back.
        if (_args.TryGetValue("x", out var rx) && _args.TryGetValue("y", out var ry))
        {
            await Task.Delay(300);
            Position = new PixelPoint(int.Parse(rx), int.Parse(ry));
        }
        await Task.Delay(1500); // let the window manager settle the window first
        var report = BuildReport();
        Console.Error.WriteLine($"[spike] {report["windowing"]} · transparency {report["actualTransparency"]} · compositor {report["x11Compositor"]}");

        if (_args.TryGetValue("report", out var path))
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            // Keep updating the report so a later drag shows up in "positionsSeen".
            DispatcherTimer.Run(() =>
            {
                File.WriteAllText(path, JsonSerializer.Serialize(BuildReport(), new JsonSerializerOptions { WriteIndented = true }));
                return true;
            }, TimeSpan.FromMilliseconds(500));
        }
        if (_args.TryGetValue("exit-after", out var s))
        {
            await Task.Delay(TimeSpan.FromSeconds(double.Parse(s)));
            Close();
        }
    }

    private Dictionary<string, object?> BuildReport()
    {
        var handle = TryGetPlatformHandle();
        var screen = Screens.ScreenFromWindow(this);
        return new()
        {
            ["windowing"] = handle?.HandleDescriptor ?? "?",
            ["requestedPosition"] = _args.TryGetValue("x", out var x) ? $"{x},{_args["y"]}" : null,
            ["actualPosition"] = $"{Position.X},{Position.Y}",
            ["positionsSeen"] = _positions.ToArray(),
            ["clientSize"] = $"{ClientSize.Width}x{ClientSize.Height}",
            ["renderScaling"] = RenderScaling,
            ["actualTransparency"] = ActualTransparencyLevel.ToString(),
            ["topmost"] = Topmost,
            ["screen"] = screen == null ? null : $"{screen.Bounds} scale {screen.Scaling}",
            ["screens"] = Screens.All.Count,
            ["x11Setup"] = _x11Setup,
            ["x11Compositor"] = X11.HasCompositor(),
            ["x11WindowManager"] = X11.WindowManagerName(),
            ["env"] = new Dictionary<string, string?>
            {
                ["XDG_SESSION_TYPE"] = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"),
                ["XDG_CURRENT_DESKTOP"] = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"),
                ["WAYLAND_DISPLAY"] = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
                ["DISPLAY"] = Environment.GetEnvironmentVariable("DISPLAY"),
            },
        };
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var d = new Dictionary<string, string>();
        for (int i = 0; i + 1 < args.Length; i += 2)
            if (args[i].StartsWith("--")) d[args[i][2..]] = args[i + 1];
        return d;
    }
}
