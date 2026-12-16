using System.Text.Json;
using System.Text.Json.Serialization;
using FloatingMediaController.Platform;

namespace FloatingMediaController.Infrastructure;

/// <summary>The main repository's AppSettings, with the same names and defaults, so a file reads the same on both.</summary>
public sealed class AppSettings
{
    /// <summary>Window left edge in physical (device) pixels.</summary>
    public int? WindowX { get; set; }

    /// <summary>Window top edge in physical (device) pixels.</summary>
    public int? WindowY { get; set; }

    public bool IsPinned { get; set; } = true;

    public bool IsCollapsed { get; set; }

    public int BridgePort { get; set; } = 47321;

    /// <summary>Blur behind the widget where the compositor offers it (KDE). Phase 4.</summary>
    public bool AcrylicBackdrop { get; set; }

    /// <summary>Colour theme name (see <see cref="ThemeService.All"/>).</summary>
    public string Theme { get; set; } = ThemeService.DefaultTheme;

    /// <summary>Opacity of the whole widget, 0.3–1.</summary>
    public double Opacity { get; set; } = 1.0;

    /// <summary>Show album art / video thumbnails; when off, rows show the source's own icon (site or app).</summary>
    public bool ShowThumbnails { get; set; } = true;

    /// <summary>Also list apps that play sound without media controls (calls, games, VMs…), while they do.</summary>
    public bool ShowOtherApps { get; set; } = true;

    /// <summary>Global shortcut ("Ctrl+Alt+M"); empty for none.</summary>
    public string Hotkey { get; set; } = "Ctrl+Alt+M";

    /// <summary>
    /// The close button hides the widget to the tray instead of exiting. Null until chosen: the default then
    /// depends on whether the desktop has a tray at all (stock GNOME has none, and ✕ would strand the widget).
    /// </summary>
    public bool? CloseToTray { get; set; }

    /// <summary>The "still running" note was shown the first time the close button hid the widget.</summary>
    public bool CloseHintShown { get; set; }

    public int SettingsVersion { get; set; } = 1;
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJson : JsonSerializerContext;

/// <summary>Loads and saves settings.json in $XDG_CONFIG_HOME/FloatingMediaController.</summary>
public sealed class SettingsService
{
    private readonly string _directory;
    private readonly object _saveGate = new();
    private Timer? _saveTimer;

    private SettingsService(string directory) => _directory = directory;

    public static string DefaultDirectory => XdgPaths.Config;

    public string FilePath => Path.Combine(_directory, "settings.json");

    public AppSettings Current { get; private set; } = new();

    public static SettingsService Load(string? directory = null)
    {
        var service = new SettingsService(directory ?? DefaultDirectory);
        try
        {
            if (File.Exists(service.FilePath))
                service.Current = JsonSerializer.Deserialize(File.ReadAllText(service.FilePath), SettingsJson.Default.AppSettings) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Settings load failed; using defaults");
        }

        var s = service.Current;
        if (s.BridgePort is < 1024 or > 65535)
            s.BridgePort = 47321;
        if (double.IsNaN(s.Opacity) || s.Opacity is < 0.3 or > 1)
            s.Opacity = Math.Clamp(double.IsNaN(s.Opacity) ? 1 : s.Opacity, 0.3, 1);
        s.Theme = ThemeService.Find(s.Theme).Name;
        s.Hotkey ??= string.Empty;
        return service;
    }

    /// <summary>Saves shortly after the last call: for values that change continuously (a slider being dragged).</summary>
    public void SaveSoon()
    {
        _saveTimer ??= new Timer(_ => Save());
        _saveTimer.Change(400, Timeout.Infinite);
    }

    public void Save()
    {
        lock (_saveGate)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(Current, SettingsJson.Default.AppSettings));
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Settings save failed");
            }
        }
    }
}
