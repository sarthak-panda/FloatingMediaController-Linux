using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Input;
using Avalonia.Media;
using Avalonia.Threading;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;
using FloatingMediaController.Services;

namespace FloatingMediaController.ViewModels;

// Ported from the main repository (src/FloatingMediaController/ViewModels/MainViewModel.cs at the pinned commit).
// The Linux changes (docs/phase2-notes.md):
// - sources: MPRIS players (MprisMediaSource) and PulseAudio/PipeWire streams (PulseAudioMixer) in place of
//   GSMTC and WASAPI; StreamMatcher in place of AppMatcher;
// - names from the player's MPRIS Identity or its .desktop entry, icons from the icon theme;
// - no PlayerCommander (players without MPRIS get volume only) and no MemoryTrimmer;
// - typed bridge commands (JsonElement), so NativeAOT needs no reflection;
// - the shortcut, tray, autostart and minimize options follow what the desktop can do (PlatformCapabilities).

/// <summary>
/// Merges three event streams (MPRIS players, sound-server streams and extension tabs) into one stacked list of
/// rows, and routes row actions back to the right engine.
/// </summary>
public sealed class MainViewModel : ObservableObject, ISessionController, IDisposable
{
    private const string GlyphPin = "";
    private const string GlyphPinned = "";
    private const string GlyphVolume = "";
    private const string GlyphMuted = "";

    private readonly SettingsService _settings;
    private readonly PlatformCapabilities _platform;
    private readonly MprisMediaSource _media = new();
    private readonly PulseAudioMixer _audio = new();
    private readonly BrowserBridgeServer _bridge = new();
    private readonly Dictionary<string, SessionViewModel> _byKey = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _progressTimer;
    private readonly DispatcherTimer _positionTimer;
    private readonly HashSet<string> _unmatchedLogged = new(StringComparer.OrdinalIgnoreCase);

    // Apps without media controls are listed only while they make sound: they appear after AppearAfter of
    // continuous sound (so notification blips never show) and stay for Linger after it stops.
    private static readonly TimeSpan AppearAfter = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan Linger = TimeSpan.FromSeconds(6);
    private readonly Dictionary<string, (DateTime First, DateTime Last, bool Shown)> _activity = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _activityTimer;

    private IReadOnlyList<MprisPlayer> _mediaSnapshot = Array.Empty<MprisPlayer>();
    private IReadOnlyList<AudioSessionSnapshot> _audioSnapshot = Array.Empty<AudioSessionSnapshot>();
    private BridgeState _bridgeState = BridgeState.Empty;
    private int _rebuildQueued;

    private bool _isPinned;
    private bool _isCollapsed;
    private bool _startOnLogin;
    private int _sessionCount;
    private int _playingCount;
    private bool _allMuted;
    private bool _bridgeConnected;
    private string _bridgeStatusText = "Browser bridge starting…";
    private SystemOutput? _output;
    private MixerStatus _mixerStatus = MixerStatus.Starting;

    public MainViewModel(SettingsService settings, PlatformCapabilities platform)
    {
        _settings = settings;
        _platform = platform;
        _isPinned = settings.Current.IsPinned;
        _isCollapsed = settings.Current.IsCollapsed;
        _startOnLogin = platform.CanAutostart && XdgAutostart.IsEnabled();
        if (_startOnLogin)
            XdgAutostart.SetEnabled(true); // the app may have moved since: keep the entry pointing at it

        _media.PlayersUpdated += s =>
        {
            if (s.Count != _mediaSnapshot.Count)
                Log.Info($"MPRIS players: {string.Join(", ", s.Select(p => $"{p.BusName} (pid {p.ProcessId})"))}");
            _mediaSnapshot = s;
            QueueRebuild();
        };
        _audio.AudioUpdated += s =>
        {
            _audioSnapshot = s;
            QueueRebuild();
        };
        _audio.OutputChanged += s => Dispatcher.UIThread.Post(() => Output = s);
        _audio.DevicesChanged += d => Dispatcher.UIThread.Post(() => SetDevices(d));
        _audio.StatusChanged += s => Dispatcher.UIThread.Post(() => MixerStatus = s);
        _bridge.StateChanged += s =>
        {
            _bridgeState = s;
            QueueRebuild();
        };

        PauseAllCommand = new RelayCommand(_ => PauseAll(), _ => Sessions.Any(s => s.IsPlaying && s.IsBulkPausable));
        MuteAllCommand = new RelayCommand(_ => ToggleMuteAll(), _ => Sessions.Any(s => s.HasVolume && !s.IsCall));
        RestoreSoundCommand = new RelayCommand(() => _audio.RestoreOutput(RestoredVolume));
        RefreshCommand = new RelayCommand(Refresh);
        ToggleMasterMuteCommand = new RelayCommand(_ => _audio.SetOutputMute(!MasterMuted), _ => HasOutput);
        TogglePinCommand = new RelayCommand(() => IsPinned = !IsPinned);
        ToggleCollapseCommand = new RelayCommand(() => IsCollapsed = !IsCollapsed);
        ToggleStartupCommand = new RelayCommand(() => StartOnLogin = !StartOnLogin);
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke());
        ExitCommand = new RelayCommand(() => ExitRequested?.Invoke());
        MinimizeToTrayCommand = new RelayCommand(() => HideToTrayRequested?.Invoke());
        MinimizeCommand = new RelayCommand(() => MinimizeRequested?.Invoke());
        OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke());

        _activityTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => QueueRebuild());
        _activityTimer.Stop();

        // Moves progress bars along between source updates; idles when nothing is playing.
        _progressTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => TickProgress());
        _progressTimer.Stop();

        // MPRIS signals only jumps (Seeked): re-read where players are now and then, so drift never builds up.
        _positionTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => _ = RefreshPositionsAsync());
        _positionTimer.Stop();
    }

    private void TickProgress()
    {
        foreach (var session in Sessions)
            session.Tick();
    }

    private void UpdateProgressTimer()
    {
        var needed = ShowPanel && Sessions.Any(s => s.HasTimeline && s.IsPlaying);
        if (needed != _progressTimer.IsEnabled)
            _progressTimer.IsEnabled = needed;

        var positions = needed && Sessions.Any(s => s.Kind == SessionKind.MediaSession && s.HasTimeline && s.IsPlaying);
        if (positions != _positionTimer.IsEnabled)
            _positionTimer.IsEnabled = positions;
    }

    private async Task RefreshPositionsAsync()
    {
        try
        {
            await _media.RefreshPositionsAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Reading MPRIS positions failed");
        }
    }

    public ObservableCollection<SessionViewModel> Sessions { get; } = new();

    public ICommand PauseAllCommand { get; }

    public ICommand MuteAllCommand { get; }

    /// <summary>Unmutes the system output, or raises its volume from 0.</summary>
    public ICommand RestoreSoundCommand { get; }

    /// <summary>Forgets every row and looks for all sources again.</summary>
    public ICommand RefreshCommand { get; }

    public ICommand ToggleMasterMuteCommand { get; }

    public ICommand TogglePinCommand { get; }

    public ICommand ToggleCollapseCommand { get; }

    public ICommand ToggleStartupCommand { get; }

    /// <summary>The header close button: exits, or hides to the tray when CloseToTray is on.</summary>
    public ICommand CloseCommand { get; }

    /// <summary>Exit from the menu: always quits.</summary>
    public ICommand ExitCommand { get; }

    public ICommand MinimizeToTrayCommand { get; }

    public ICommand MinimizeCommand { get; }

    public ICommand OpenSettingsCommand { get; }

    public event Action? CloseRequested;

    public event Action? ExitRequested;

    public event Action? HideToTrayRequested;

    public event Action? MinimizeRequested;

    public event Action? SettingsRequested;

    // ------------------------------------------------------------------ what this desktop can do

    public PlatformCapabilities Platform => _platform;

    public bool CanMinimize => _platform.CanMinimize;

    public bool HasTray => _platform.HasTray;

    public bool CanAutostart => _platform.CanAutostart;

    /// <summary>
    /// On tiling compositors, which start apps from their own config rather than ~/.config/autostart: the line
    /// to add. Null elsewhere.
    /// </summary>
    public string? AutostartHint => _platform.Desktop.Compositor switch
    {
        "hyprland" => $"To start it on login, add to hyprland.conf:  exec-once = {XdgAutostart.Quote(XdgAutostart.Executable())}",
        "sway" => $"To start it on login, add to your Sway config:  exec {XdgAutostart.Quote(XdgAutostart.Executable())}",
        "i3" => $"To start it on login, add to your i3 config:  exec --no-startup-id {XdgAutostart.Quote(XdgAutostart.Executable())}",
        "niri" => $"To start it on login, add to config.kdl:  spawn-at-startup \"{XdgAutostart.Executable().Replace("\"", "\\\"")}\"",
        _ => null,
    };

    public bool HasAutostartHint => AutostartHint is not null;

    // ------------------------------------------------------------------ appearance and behaviour settings

    public IReadOnlyList<ThemeDefinition> Themes => ThemeService.All;

    public ThemeDefinition SelectedTheme
    {
        get => ThemeService.Find(_settings.Current.Theme);
        set
        {
            if (value is null || value.Name == _settings.Current.Theme)
                return;

            _settings.Current.Theme = value.Name;
            _settings.Save();
            ThemeService.Apply(value.Name);
            OnPropertyChanged();
        }
    }

    /// <summary>Opacity of the widget, 30–100 %.</summary>
    public double WidgetOpacity
    {
        get => _settings.Current.Opacity;
        set
        {
            value = Math.Round(Math.Clamp(value, 0.3, 1), 2);
            if (Math.Abs(value - _settings.Current.Opacity) < 0.001)
                return;

            _settings.Current.Opacity = value;
            _settings.SaveSoon();
            OnPropertyChanged();
            OnPropertyChanged(nameof(OpacityText));
        }
    }

    public string OpacityText => $"{Math.Round(WidgetOpacity * 100)}%";

    /// <summary>KWin is blurring behind windows that ask (Settings shows "Acrylic glass background" only then).</summary>
    public bool AcrylicSupported => _platform.CanBlur;

    /// <summary>Glass: KWin blurs what is behind the panel, under a lighter tint. As on Windows, off by default.</summary>
    public bool AcrylicBackdrop
    {
        get => _platform.CanBlur && _settings.Current.AcrylicBackdrop;
        set
        {
            if (!_platform.CanBlur || _settings.Current.AcrylicBackdrop == value)
                return;

            _settings.Current.AcrylicBackdrop = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public bool ShowThumbnails
    {
        get => _settings.Current.ShowThumbnails;
        set
        {
            if (_settings.Current.ShowThumbnails == value)
                return;

            _settings.Current.ShowThumbnails = value;
            _settings.Save();
            foreach (var session in Sessions)
                session.ThumbnailsEnabled = value;

            OnPropertyChanged();
        }
    }

    public bool ShowOtherApps
    {
        get => _settings.Current.ShowOtherApps;
        set
        {
            if (_settings.Current.ShowOtherApps == value)
                return;

            _settings.Current.ShowOtherApps = value;
            _settings.Save();
            OnPropertyChanged();
            QueueRebuild();
        }
    }

    /// <summary>
    /// The close button hides to the tray. Never without a tray (stock GNOME): the widget would be left with no
    /// way back but the command line. Until chosen, it follows whether there is one.
    /// </summary>
    public bool CloseToTray
    {
        get => _platform.HasTray && (_settings.Current.CloseToTray ?? true);
        set
        {
            if (CloseToTray == value || !_platform.HasTray)
                return;

            _settings.Current.CloseToTray = value;
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseToolTip));
        }
    }

    public string CloseToolTip => CloseToTray ? "Close (keeps running in the tray)" : "Close (exit)";

    // ------------------------------------------------------------------ global shortcut

    private IGlobalShortcut? _shortcut;
    private string _hotkeyStatus = string.Empty;
    private bool _hotkeyFailed;
    private bool _recording;

    /// <summary>
    /// Connects the shortcut backend (the GlobalShortcuts portal or an X11 key grab; null when the desktop offers
    /// neither) and binds the saved shortcut.
    /// </summary>
    public async Task AttachShortcutAsync(IGlobalShortcut? shortcut)
    {
        _shortcut = shortcut;
        OnPropertyChanged(nameof(HasShortcut));
        OnPropertyChanged(nameof(CanConfigureShortcut));
        if (shortcut is null)
            return;

        shortcut.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(HotkeyText));
            ReportActive(Hotkey.Parse(_settings.Current.Hotkey));
        });

        var saved = Hotkey.Parse(_settings.Current.Hotkey);
        if (saved is null && !string.IsNullOrWhiteSpace(_settings.Current.Hotkey))
        {
            ReportHotkey($"\"{_settings.Current.Hotkey}\" in settings.json is not a valid shortcut.", failed: true);
            return;
        }

        var error = await shortcut.SetAsync(saved);
        if (error is not null)
            ReportHotkey(error, failed: true);
        else
            ReportActive(saved);
        OnPropertyChanged(nameof(HotkeyText));
    }

    /// <summary>The desktop lets the app have a global shortcut: Settings shows it as on Windows.</summary>
    public bool HasShortcut => _shortcut is not null;

    /// <summary>The desktop has its own page for app shortcuts (portal version 2).</summary>
    public bool CanConfigureShortcut => _shortcut is PortalShortcut { CanConfigure: true };

    /// <summary>The shortcut as the desktop reports it (it may have changed it), else as saved.</summary>
    public string HotkeyText =>
        _shortcut?.ActiveTrigger is { } trigger ? trigger :
        string.IsNullOrWhiteSpace(_settings.Current.Hotkey) ? "None" : _settings.Current.Hotkey;

    public string HotkeyStatus
    {
        get => _hotkeyStatus;
        private set => SetProperty(ref _hotkeyStatus, value);
    }

    public bool HotkeyFailed
    {
        get => _hotkeyFailed;
        private set => SetProperty(ref _hotkeyFailed, value);
    }

    /// <summary>
    /// Tries a new shortcut (null clears it). On success it is saved; on failure (invalid, or taken by another
    /// app) the previous one stays active and the reason is shown.
    /// </summary>
    public async Task<bool> TrySetHotkeyAsync(Hotkey? hotkey)
    {
        if (_shortcut is null)
            return false;

        var previous = Hotkey.Parse(_settings.Current.Hotkey);
        var invalid = hotkey?.Validate();
        var error = invalid ?? await _shortcut.SetAsync(hotkey);
        if (error is not null)
        {
            // Put the previous one back: it was released for recording (X11), or the attempt replaced it.
            if (invalid is null || _shortcut.ChoosesKeyItself)
                await _shortcut.SetAsync(previous);
            ReportHotkey(error + (previous is null ? string.Empty : $" Kept {previous}."), failed: true);
            OnPropertyChanged(nameof(HotkeyText));
            return false;
        }

        _settings.Current.Hotkey = hotkey?.ToString() ?? string.Empty;
        _settings.Save();
        OnPropertyChanged(nameof(HotkeyText));
        ReportActive(hotkey);
        return true;
    }

    /// <summary>Releases an X11 grab while a new shortcut is recorded (or pressing it would fire it).</summary>
    public async Task BeginHotkeyCaptureAsync()
    {
        _recording = true;
        if (_shortcut is { ChoosesKeyItself: true })
            await _shortcut.SetAsync(null);
        ReportHotkey("Recording… hold Ctrl, Alt or Super and press a key.", failed: false);
    }

    /// <summary>Ends recording: tries <paramref name="chosen"/>, or restores the previous shortcut.</summary>
    public async Task EndHotkeyCaptureAsync(Hotkey? chosen)
    {
        _recording = false;
        if (_shortcut is null)
            return;

        if (chosen is { } wanted)
        {
            await TrySetHotkeyAsync(wanted);
            return;
        }

        var previous = Hotkey.Parse(_settings.Current.Hotkey);
        var error = _shortcut.ChoosesKeyItself ? await _shortcut.SetAsync(previous) : null;
        if (error is not null)
            ReportHotkey(error, failed: true);
        else
            ReportActive(previous);
    }

    /// <summary>True while Settings records a new shortcut: the old one must not act.</summary>
    public bool IsRecordingHotkey => _recording;

    public Task ConfigureShortcutAsync() => _shortcut?.ConfigureAsync() ?? Task.CompletedTask;

    private void ReportActive(Hotkey? wanted)
    {
        if (wanted is null)
        {
            ReportHotkey("No shortcut set.", failed: false);
            return;
        }

        var actual = _shortcut?.ActiveTrigger;
        ReportHotkey(actual is null || Same(actual, wanted.Value)
            ? $"Active everywhere: {wanted}"
            : $"Active everywhere: {actual} (your desktop's choice; change it in its shortcut settings).", failed: false);
    }

    /// <summary>Whether the desktop's description of the trigger names the same keys ("Ctrl+Alt+M" either way).</summary>
    private static bool Same(string description, Hotkey hotkey) =>
        Hotkey.Parse(description.Replace("Meta", "Super", StringComparison.OrdinalIgnoreCase)) is { } parsed && parsed == hotkey;

    public void ReportHotkey(string status, bool failed)
    {
        HotkeyStatus = status;
        HotkeyFailed = failed;
    }


    /// <summary>The command a desktop shortcut runs to show, hide or find the widget (what the hotkey does on Windows).</summary>
    public string ToggleCommand => XdgAutostart.Quote(XdgAutostart.Executable()) + " --toggle";

    /// <summary>Where to bind <see cref="ToggleCommand"/> on this desktop, with a ready-made line for tiling compositors.</summary>
    public string ShortcutHint => _platform.Desktop switch
    {
        { Compositor: "hyprland" } => $"Add to hyprland.conf:  bind = CTRL ALT, M, exec, {ToggleCommand}",
        { Compositor: "sway" or "i3" } => $"Add to your config:  bindsym Ctrl+Mod1+m exec {ToggleCommand}",
        { Compositor: "niri" } => $"Add to config.kdl, under binds:  Ctrl+Alt+M {{ spawn \"sh\" \"-c\" \"{ToggleCommand.Replace("\"", "\\\"")}\"; }}",
        var d when d.Is("GNOME") => "Settings › Keyboard › Keyboard Shortcuts › Custom Shortcuts: add this command.",
        var d when d.Is("KDE") => "System Settings › Shortcuts › Add New › Command or Script: add this command.",
        var d when d.Is("XFCE") => "Settings › Keyboard › Application Shortcuts: add this command.",
        var d when d.Is("X-Cinnamon") || d.Is("Cinnamon") => "System Settings › Keyboard › Shortcuts › Custom Shortcuts: add this command.",
        _ => "Bind this command to a key in your desktop's keyboard shortcut settings.",
    };

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (SetProperty(ref _isPinned, value))
            {
                OnPropertyChanged(nameof(PinGlyph));
                OnPropertyChanged(nameof(PinToolTip));
                _settings.Current.IsPinned = value;
                _settings.Save();
            }
        }
    }

    public string PinGlyph => IsPinned ? GlyphPinned : GlyphPin;

    public string PinToolTip => IsPinned ? "Unpin (stop staying on top)" : "Pin on top";

    public bool IsCollapsed
    {
        get => _isCollapsed;
        set
        {
            if (SetProperty(ref _isCollapsed, value))
            {
                _settings.Current.IsCollapsed = value;
                _settings.Save();
                RaiseLayoutProperties();
            }
        }
    }

    public bool StartOnLogin
    {
        get => _startOnLogin;
        set
        {
            if (SetProperty(ref _startOnLogin, value))
                XdgAutostart.SetEnabled(value);
        }
    }

    public int SessionCount
    {
        get => _sessionCount;
        private set => SetProperty(ref _sessionCount, value);
    }

    public int PlayingCount
    {
        get => _playingCount;
        private set => SetProperty(ref _playingCount, value);
    }

    public bool AllMuted
    {
        get => _allMuted;
        private set
        {
            if (SetProperty(ref _allMuted, value))
                OnPropertyChanged(nameof(MuteAllGlyph));
        }
    }

    public string MuteAllGlyph => AllMuted ? GlyphMuted : GlyphVolume;

    /// <summary>Where the system volume goes from 0: audible, but no sudden blast.</summary>
    private const float RestoredVolume = 0.2f;

    private SystemOutput? Output
    {
        get => _output;
        set
        {
            if (SetProperty(ref _output, value))
            {
                OnPropertyChanged(nameof(SystemSilent));
                OnPropertyChanged(nameof(SystemSilentText));
                OnPropertyChanged(nameof(SystemSilentAction));
                OnPropertyChanged(nameof(SystemSilentHint));
                OnPropertyChanged(nameof(HasOutput));
                OnPropertyChanged(nameof(MasterMuted));
                OnPropertyChanged(nameof(MasterMuteGlyph));
                OnPropertyChanged(nameof(MasterVolumeText));
                if (value is not null && DateTime.UtcNow - _lastMasterChange >= MasterGrace)
                {
                    _masterVolume = Math.Round(value.Volume * 100);
                    OnPropertyChanged(nameof(MasterVolume));
                    OnPropertyChanged(nameof(MasterVolumeText));
                }

                RelayCommand.InvalidateAll();
            }
        }
    }

    // ------------------------------------------------------------------ sound server: status, device, volume, mute

    public MixerStatus MixerStatus
    {
        get => _mixerStatus;
        private set
        {
            if (SetProperty(ref _mixerStatus, value))
            {
                OnPropertyChanged(nameof(AudioNotice));
                OnPropertyChanged(nameof(HasAudioNotice));
            }
        }
    }

    /// <summary>One line when the widget cannot reach the sound server: per-app volume is then unavailable.</summary>
    public string? AudioNotice => _mixerStatus switch
    {
        MixerStatus.NoLibrary => "No per-app volume: libpulse is not installed",
        MixerStatus.NoServer => "No per-app volume: no PipeWire or PulseAudio server",
        _ => null,
    };

    public bool HasAudioNotice => AudioNotice is not null;

    // While the slider is dragged, echoes of its earlier positions must not pull it back.
    private static readonly TimeSpan MasterGrace = TimeSpan.FromMilliseconds(700);
    private DateTime _lastMasterChange;
    private double _masterVolume;
    private OutputDevices _devices = new(Array.Empty<OutputDevice>(), null);

    public bool HasOutput => Output is not null;

    public bool MasterMuted => Output?.IsMuted == true;

    public string MasterMuteGlyph => MasterMuted ? GlyphMuted : GlyphVolume;

    /// <summary>The system volume, 0–100: what the keyboard's volume keys change.</summary>
    public double MasterVolume
    {
        get => _masterVolume;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (SetProperty(ref _masterVolume, clamped))
            {
                _lastMasterChange = DateTime.UtcNow;
                OnPropertyChanged(nameof(MasterVolumeText));
                _audio.SetOutputVolume((float)(clamped / 100));
            }
        }
    }

    public string MasterVolumeText => HasOutput ? $"{_masterVolume:0}%" : "—";

    public IReadOnlyList<OutputDevice> OutputDevices => _devices.All;

    public string? CurrentDeviceId => _devices.DefaultId;

    public string OutputDeviceName => _devices.All.FirstOrDefault(d => d.Id == _devices.DefaultId)?.Name ?? "No output device";

    public string OutputDeviceAutomationName => $"Output device: {OutputDeviceName}";

    public string OutputDeviceToolTip => $"Everything plays on {OutputDeviceName}. Click to change.";

    private void SetDevices(OutputDevices devices)
    {
        _devices = devices;
        OnPropertyChanged(nameof(OutputDevices));
        OnPropertyChanged(nameof(CurrentDeviceId));
        OnPropertyChanged(nameof(OutputDeviceName));
        OnPropertyChanged(nameof(OutputDeviceAutomationName));
        OnPropertyChanged(nameof(OutputDeviceToolTip));
        QueueRebuild();
    }

    /// <summary>Plays everything on this device, apart from apps that were given their own.</summary>
    public void ChooseDefaultDevice(string id)
    {
        if (id != CurrentDeviceId)
        {
            Log.Info("Default output device: changing");
            _audio.SetDefaultOutput(id);
        }
    }

    /// <summary>The device a row's app plays on.</summary>
    public string? DeviceOf(SessionViewModel session) => _audio.GetAppDevice(session.OutputPids);

    /// <summary>Sends a row's app (for a tab: its whole browser) to a device; null: to the current default.</summary>
    public async void ChooseDevice(SessionViewModel session, string? id)
    {
        if ((id ?? CurrentDeviceId) is not { } target)
            return;

        try
        {
            var changed = await _audio.SetAppDevice(session.OutputPids, target);
            Log.Info($"Output device of {session.OutputOwner}: {(changed ? "changed" : "not changed")}");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Choosing an app's output device failed");
        }
    }

    /// <summary>Opens the desktop's own sound settings, or a mixer app.</summary>
    public void OpenSoundSettings()
    {
        var candidates = _platform.Desktop switch
        {
            var d when d.Is("KDE") => new[] { "systemsettings kcm_pulseaudio", "pavucontrol-qt", "pavucontrol" },
            var d when d.Is("GNOME") || d.Is("Unity") || d.Is("Budgie") => new[] { "gnome-control-center sound", "pavucontrol" },
            var d when d.Is("COSMIC") => new[] { "cosmic-settings sound", "pavucontrol" },
            var d when d.Is("X-Cinnamon") => new[] { "cinnamon-settings sound", "pavucontrol" },
            var d when d.Is("MATE") => new[] { "mate-volume-control", "pavucontrol" },
            var d when d.Is("XFCE") => new[] { "pavucontrol" },
            _ => new[] { "pavucontrol", "pwvucontrol", "pavucontrol-qt" },
        };

        foreach (var candidate in candidates)
        {
            var parts = candidate.Split(' ', 2);
            if (FindOnPath(parts[0]) is not { } exe)
                continue;

            try
            {
                var start = new ProcessStartInfo(exe) { UseShellExecute = false };
                if (parts.Length > 1)
                    start.ArgumentList.Add(parts[1]);
                Process.Start(start)?.Dispose();
                return;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Opening {parts[0]} failed");
            }
        }

        Log.Info("No sound settings app found");
    }

    public static string? FindOnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin")
        .Split(':', StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => Path.Combine(dir, program))
        .FirstOrDefault(File.Exists);

    // ------------------------------------------------------------------ refresh

    private void Refresh()
    {
        Log.Info("Refresh: listing everything again");
        Sessions.Clear();
        _byKey.Clear();
        _unmatchedLogged.Clear();
        _refreshRequested.Clear();
        if (!_bridge.IsListening)
            StartBridge(); // its port was taken when the widget started

        _bridge.SendToAll(Command("requestSnapshot"));
        _bridge.SendToAll(Command("refresh")); // extensions before 1.6 ignore this one
        _audio.Refresh();
        DesktopEntries.Shared.Reload();
        _ = RefreshMediaAsync();
        _lastRebuild = DateTime.MinValue;
        QueueRebuild();
    }

    private async Task RefreshMediaAsync()
    {
        try
        {
            await _media.RefreshAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Refreshing the MPRIS players failed");
        }
    }

    /// <summary>The system output is muted or at 0, so nothing below can be heard whatever its own level says.</summary>
    public bool SystemSilent => Output?.IsSilent == true;

    public string SystemSilentText => Output is { IsMuted: true } ? "System sound is muted" : "System volume is at 0%";

    public string SystemSilentAction => Output is { IsVolumeZero: true } ? $"Set to {RestoredVolume * 100:0}%" : "Unmute";

    public string SystemSilentHint => $"{SystemSilentText}. Click: {SystemSilentAction}";

    public bool HasSessions => SessionCount > 0;

    public bool NothingListed => SessionCount == 0;

    /// <summary>Show the compact pill instead of the full stack (collapsed, or idle with nothing playing).</summary>
    public bool ShowPill => IsCollapsed || SessionCount == 0;

    public bool ShowPanel => !ShowPill;

    public bool ShowExpand => IsCollapsed && SessionCount > 0;

    public string PillText => SessionCount == 0
        ? "Nothing playing"
        : PlayingCount > 0 ? $"{PlayingCount} playing · {SessionCount} total" : $"{SessionCount} paused";

    public bool BridgeConnected
    {
        get => _bridgeConnected;
        private set => SetProperty(ref _bridgeConnected, value);
    }

    public string BridgeStatusText
    {
        get => _bridgeStatusText;
        private set => SetProperty(ref _bridgeStatusText, value);
    }

    public async Task InitializeAsync()
    {
        _audio.Start();
        StartBridge();

        try
        {
            await _media.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "MPRIS initialisation failed");
        }
    }

    private void StartBridge()
    {
        try
        {
            _bridge.Start(_settings.Current.BridgePort);
            BridgeStatusText = $"Waiting for browser extension on port {_bridge.Port}";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Bridge start failed");
            BridgeStatusText = $"Browser bridge offline (port {_settings.Current.BridgePort} unavailable)";
        }
    }

    // ------------------------------------------------------------------ reconciliation

    // Rebuilds touch every row, so under a flood of updates (many tabs, chatty pages) they are spaced out:
    // immediate when idle, otherwise at most one per MinRebuildGap, leaving the UI thread time for input,
    // rendering and accessibility clients.
    private static readonly TimeSpan MinRebuildGap = TimeSpan.FromMilliseconds(100);
    private DateTime _lastRebuild = DateTime.MinValue;
    private DispatcherTimer? _rebuildTimer;

    private void QueueRebuild()
    {
        if (Interlocked.Exchange(ref _rebuildQueued, 1) == 0)
            Dispatcher.UIThread.Post(ScheduleRebuild, DispatcherPriority.Background);
    }

    private void ScheduleRebuild()
    {
        var wait = _lastRebuild + MinRebuildGap - DateTime.UtcNow;
        if (wait <= TimeSpan.Zero)
        {
            Rebuild();
            return;
        }

        if (_rebuildTimer is null)
        {
            _rebuildTimer = new DispatcherTimer(DispatcherPriority.Background);
            _rebuildTimer.Tick += OnRebuildTimer;
        }

        _rebuildTimer.Interval = wait;
        _rebuildTimer.Start();
    }

    private void OnRebuildTimer(object? sender, EventArgs e)
    {
        _rebuildTimer!.Stop();
        Rebuild();
    }

    /// <summary>For tests: rebuilds now, from the given sources.</summary>
    internal void RebuildFrom(IReadOnlyList<MprisPlayer> media, IReadOnlyList<AudioSessionSnapshot> audio, BridgeState bridge, OutputDevices? devices = null)
    {
        _mediaSnapshot = media;
        _audioSnapshot = audio;
        _bridgeState = bridge;
        if (devices is not null)
            _devices = devices;
        Rebuild();
    }

    private void Rebuild()
    {
        Volatile.Write(ref _rebuildQueued, 0);
        _lastRebuild = DateTime.UtcNow;
        var media = _mediaSnapshot;
        var audio = _audioSnapshot;
        var bridge = _bridgeState;
        var live = new HashSet<string>(StringComparer.Ordinal);

        // 1) Individual browser tabs from the extension.
        foreach (var tab in bridge.Tabs)
        {
            var vm = GetOrCreate("tab:" + tab.Key, SessionKind.BrowserTab);
            live.Add(vm.Key);
            ApplyTab(vm, tab);
            ApplyArtworkUrl(vm, tab.Artwork);
            vm.OutputPids = StreamMatcher.BrowserStreams(tab.Browser, audio).Select(a => a.ProcessId).Distinct().ToArray();
            vm.OutputOwner = $"Play {tab.Browser} on (all its tabs)";
        }

        // 2) MPRIS players, except browsers already broken out per tab. A browser counts as covered only while
        //    the extension actually lists tabs for it, and, if the player says it is playing, a playing one.
        //    Otherwise (stale content scripts, Web Audio-only players) the browser's own player stays visible.
        //    A sleeping tab counts as playing too: the browser keeps its player, which may still claim to play.
        var withTabs = BrowsersWith(bridge.Tabs);
        var withPlayingTabs = BrowsersWith(bridge.Tabs.Where(t => !t.Paused || t.Sleep != TabSleep.Awake));
        var claimed = new HashSet<uint>();
        foreach (var player in media)
        {
            var session = player.Session;
            var matched = StreamMatcher.Match(player, audio, ProcFs.Instance).ToList();
            if (StreamMatcher.IsCoveredByExtension(player, session.IsPlaying ? withPlayingTabs : withTabs))
            {
                // Shown per tab instead; its process still belongs to a media source, not to "other apps".
                claimed.UnionWith(matched.Select(a => a.ProcessId));
                continue;
            }

            if (session.IsPlaying && SameMediaAsTab(player, bridge.Tabs) is { } stale)
            {
                // The browser's player plays what one of its tabs shows as paused: the same media, and the tab's
                // report is behind. One row, not two: keep the tab and ask the extension to look again.
                claimed.UnionWith(matched.Select(a => a.ProcessId));
                RequestFreshReport(stale);
                continue;
            }

            if (matched.Count == 0 && audio.Count > 0 && session.IsPlaying && _unmatchedLogged.Add(session.AppId))
            {
                // Once per app: what we had to match against, so missing volume controls can be diagnosed.
                Log.Info($"No audio stream matches '{session.AppId}' (pid {player.ProcessId}, desktop={player.DesktopEntry ?? "-"}, sandbox={player.SandboxAppId ?? "-"}). Streams: " +
                         string.Join("; ", audio.Select(a => $"{a.ProcessName} (pid {a.ProcessId}, app={a.AppName ?? "-"}, icon={a.IconName ?? "-"})").Distinct()));
            }

            claimed.UnionWith(matched.Select(a => a.ProcessId));
            var vm = GetOrCreate("media:" + session.Key, SessionKind.MediaSession);
            live.Add(vm.Key);
            ApplyMedia(vm, player, matched);
        }

        // 3) Audio without media controls.
        //    - Known local players without MPRIS (mpv without its plugin…): always listed, volume only.
        //    - Calls, virtual machines and any other app: listed while they make sound (setting).
        //    - Browsers: their sound is shown per tab or as their player; only sound with neither
        //      (Web Audio games, players without media controls) gets a whole-browser row.
        var now = DateTime.UtcNow;
        var playingTabBrowsers = new HashSet<string>(
            bridge.Tabs.Where(t => !t.Paused).SelectMany(t => LinuxNames.BrowserProcesses(t.Browser)), StringComparer.OrdinalIgnoreCase);
        var seenActivity = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = audio
            .Where(a => !claimed.Contains(a.ProcessId) && a.ProcessId != Environment.ProcessId && !AudioSourceCatalog.IsIgnored(a.ProcessName))
            .GroupBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var sessions = group.ToList();
            var exe = sessions.FirstOrDefault(a => a.ExePath is not null)?.ExePath;
            var (category, name) = AudioSourceCatalog.Classify(group.Key, exe);
            var entry = FindEntry(sessions);
            if (category == SourceCategory.App)
                name = entry?.Name ?? sessions.Select(a => a.AppName).FirstOrDefault(IsUsefulAppName) ?? name; // the catalog does not know it
            else if (category == SourceCategory.Player && entry is not null)
                name = entry.Name;
            if (sessions.Any(a => a.IsCall))
                category = SourceCategory.Call; // media.role = phone: the app says it is a call

            if (category == SourceCategory.Player)
            {
                var player = GetOrCreate("audio:" + group.Key.ToLowerInvariant(), SessionKind.AudioOnly);
                live.Add(player.Key);
                ApplyAudioOnly(player, name, sessions, entry);
                continue;
            }

            if (!ShowOtherApps)
                continue;

            var isBrowser = AudioSourceCatalog.IsBrowser(group.Key);
            if (isBrowser && playingTabBrowsers.Contains(group.Key))
                continue;

            var key = "app:" + group.Key.ToLowerInvariant();
            seenActivity.Add(key);
            if (!IsAudible(key, sessions.Any(a => a.IsActive), now))
                continue;

            var vm = GetOrCreate(key, SessionKind.AudioOnly);
            live.Add(vm.Key);
            ApplyOtherApp(vm, name, category, sessions, isBrowser, entry);
        }

        foreach (var stale in _activity.Keys.Where(k => !seenActivity.Contains(k)).ToList())
            _activity.Remove(stale);

        _activityTimer.IsEnabled = _activity.Count > 0;

        foreach (var vm in Sessions)
        {
            if (vm.Kind != SessionKind.BrowserTab)
            {
                vm.OutputPids = vm.Pids;
                vm.OutputOwner = "Play this app on";
            }

            vm.CanChooseDevice = _devices.All.Count > 1 && vm.OutputPids.Count > 0;
        }

        for (var i = Sessions.Count - 1; i >= 0; i--)
        {
            if (!live.Contains(Sessions[i].Key))
            {
                _byKey.Remove(Sessions[i].Key);
                Sessions.RemoveAt(i);
            }
        }

        BridgeConnected = bridge.ConnectedBrowsers.Count > 0;
        if (_bridge.IsListening)
        {
            BridgeStatusText = BridgeConnected
                ? $"Browser extension connected: {string.Join(", ", bridge.ConnectedBrowsers)}"
                : $"Waiting for browser extension on port {_bridge.Port}";
        }

        UpdateAggregates();
    }

    private SessionViewModel GetOrCreate(string key, SessionKind kind)
    {
        if (!_byKey.TryGetValue(key, out var vm))
        {
            vm = new SessionViewModel(key, kind, this) { ThumbnailsEnabled = ShowThumbnails };
            _byKey[key] = vm;
            Sessions.Add(vm);
        }

        return vm;
    }

    /// <summary>A tab of the player's browser whose title is the player's media, if any.</summary>
    private static BrowserTabSnapshot? SameMediaAsTab(MprisPlayer player, IEnumerable<BrowserTabSnapshot> tabs) =>
        tabs.FirstOrDefault(t => StreamMatcher.IsCoveredByExtension(player, new[] { t.Browser }) &&
                                 TextUtil.SameMedia(t.Title, player.Session.Title));

    private readonly Dictionary<int, DateTime> _refreshRequested = new();

    /// <summary>Asks a tab's extension to rescan its pages and report again (at most every 3 s per extension).</summary>
    private void RequestFreshReport(BrowserTabSnapshot tab)
    {
        var now = DateTime.UtcNow;
        if (_refreshRequested.TryGetValue(tab.ConnectionId, out var last) && now - last < TimeSpan.FromSeconds(3))
            return;

        _refreshRequested[tab.ConnectionId] = now;
        _bridge.Send(tab.ConnectionId, Command("requestSnapshot"));
    }

    private static List<string> BrowsersWith(IEnumerable<BrowserTabSnapshot> tabs) =>
        tabs.Select(t => t.Browser).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// True while an app without media controls should be listed: after AppearAfter of continuous sound,
    /// until Linger after it went quiet.
    /// </summary>
    private bool IsAudible(string key, bool active, DateTime now)
    {
        _activity.TryGetValue(key, out var a);
        if (active)
        {
            if (a.First == default)
                a.First = now;

            a.Last = now;
        }
        else if (a.First == default)
        {
            return false;
        }

        if (!a.Shown && active && now - a.First >= AppearAfter)
            a.Shown = true;

        if (!active && (!a.Shown || now - a.Last >= Linger))
        {
            _activity.Remove(key);
            return false;
        }

        _activity[key] = a;
        return a.Shown;
    }

    // ------------------------------------------------------------------ names and icons (Linux)

    /// <summary>The .desktop entry of a group of streams: by sandbox app, icon name, app name or program.</summary>
    private static DesktopEntry? FindEntry(IReadOnlyList<AudioSessionSnapshot> streams)
    {
        foreach (var s in streams)
        {
            var entry = DesktopEntries.Shared.Find(desktopId: s.IconName, sandboxAppId: s.SandboxAppId, programName: s.ProcessName);
            if (entry is not null)
                return entry;
        }

        return null;
    }

    private static DesktopEntry? FindEntry(MprisPlayer player) =>
        DesktopEntries.Shared.Find(desktopId: player.DesktopEntry, sandboxAppId: player.SandboxAppId, programName: player.ProcessName ?? player.Session.AppId);

    /// <summary>A stream's application.name worth showing ("Firefox"), not a library's default ("ALSA plug-in [mpv]").</summary>
    private static bool IsUsefulAppName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 48 &&
        !name.StartsWith("ALSA plug-in", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("PulseAudio", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("WEBRTC VoiceEngine", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name a player row shows: MPRIS Identity, else its .desktop entry, else the shared catalog.</summary>
    internal static string PlayerName(MprisPlayer player, DesktopEntry? entry, string? exe) =>
        !string.IsNullOrWhiteSpace(player.Identity) ? player.Identity.Trim() :
        entry?.Name ?? AppIdentity.DisplayName(player.Session.AppId, exe);

    private static void EnsureAppIcon(SessionViewModel vm, string? iconName)
    {
        var iconKey = "icon:" + iconName;
        if (vm.IconKey == iconKey)
            return;

        vm.IconKey = iconKey;
        vm.Icon = Images.FromIconName(iconName, 32);
    }

    // ------------------------------------------------------------------ rows

    private void ApplyOtherApp(SessionViewModel vm, string name, SourceCategory category,
        List<AudioSessionSnapshot> sessions, bool isBrowser, DesktopEntry? entry)
    {
        var active = sessions.Any(a => a.IsActive);
        vm.Category = category;
        vm.Pids = sessions.Select(a => a.ProcessId).Distinct().ToArray();
        vm.Title = name;
        vm.Subtitle = category switch
        {
            SourceCategory.Call => active ? "Call audio • volume only" : "Call audio • quiet",
            SourceCategory.Virtual => active ? "Sound from the guest • volume only" : "Guest is quiet",
            _ when isBrowser => active ? "Audio without media controls (whole browser)" : "Quiet",
            _ => active ? "Playing audio • no media controls" : "Quiet",
        };
        vm.Monogram = Monogram(name);
        vm.CanPlayPause = false; // nothing safe to press: pausing a call or a VM is not ours to do
        vm.CanSkipPrevious = false;
        vm.CanSkipNext = false;
        vm.UpdatePlayingFromSource(active);
        vm.UpdateTimelineFromSource(null, null, default, false);
        ApplyAudioLevels(vm, sessions);
        EnsureAppIcon(vm, entry?.Icon ?? sessions.Select(a => a.IconName).FirstOrDefault(i => !string.IsNullOrWhiteSpace(i)));
    }

    /// <summary>Album art / video thumbnail from a URL (tabs), loaded once per track.</summary>
    private static void ApplyArtworkUrl(SessionViewModel vm, string? url)
    {
        if (vm.ArtworkKey == url)
            return;

        vm.ArtworkKey = url;
        vm.Artwork = null;
        if (url is not null)
            _ = LoadAsync(url, 96, image => vm.ArtworkKey == url, image => vm.Artwork = image);
    }

    /// <summary>Album art from a player (bytes the source already loaded), decoded once per track.</summary>
    private static void ApplyArtworkBytes(SessionViewModel vm, byte[]? bytes)
    {
        var key = bytes is null ? null : "bytes:" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(bytes) + ":" + bytes.Length;
        if (vm.ArtworkKey == key)
            return;

        vm.ArtworkKey = key;
        vm.Artwork = Images.FromBytes(bytes, 96);
    }

    private static async Task LoadAsync(string url, int width, Func<IImage?, bool> stillWanted, Action<IImage?> apply)
    {
        try
        {
            var image = await Task.Run(() => Images.FromUrlAsync(url, width));
            Dispatcher.UIThread.Post(() =>
            {
                if (stillWanted(image))
                    apply(image);
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Loading an image failed");
        }
    }

    private static void ApplyTab(SessionViewModel vm, BrowserTabSnapshot tab)
    {
        var site = SiteNames.FromUrl(tab.Url);
        var meeting = AudioSourceCatalog.MeetingSite(tab.Url);
        var isCall = tab.IsCall || meeting is not null && tab.Timeline is null;
        vm.Category = isCall ? SourceCategory.Call : SourceCategory.Media;
        vm.ConnectionId = tab.ConnectionId;
        vm.TabId = tab.TabId;
        vm.Title = string.IsNullOrWhiteSpace(tab.Title) ? site : tab.Title;
        vm.Subtitle = tab.Sleep switch
        {
            TabSleep.Asleep => $"{site} • {tab.Browser} • sleeping tab",
            TabSleep.Waking => $"{site} • {tab.Browser} • waking…",
            TabSleep.NeedsTab => $"{site} • {tab.Browser} • press Play to open the tab",
            _ when isCall => $"{meeting ?? site} • {tab.Browser} • call audio",
            _ => $"{site} • {tab.Browser}",
        };
        vm.Monogram = Monogram(site);
        // A call's audio is never paused from here (it would silence the meeting); volume and mute still work.
        vm.CanPlayPause = !isCall;
        vm.HasVolume = true;
        vm.CanSkipPrevious = !isCall && tab.CanPrevious;
        vm.CanSkipNext = !isCall && tab.CanNext;
        vm.UpdatePlayingFromSource(!tab.Paused);
        vm.UpdateVolumeFromSource(tab.Volume * 100);
        vm.UpdateMuteFromSource(tab.Muted);
        vm.UpdateTimelineFromSource(tab.Timeline?.Position, tab.Timeline?.Duration, tab.Timeline?.UpdatedAt ?? default, tab.Timeline?.CanSeek ?? false);

        var iconKey = "fav:" + tab.FavIconUrl;
        if (vm.IconKey != iconKey)
        {
            vm.IconKey = iconKey;
            vm.Icon = null;
            if (tab.FavIconUrl is { } favicon)
                _ = LoadAsync(favicon, 32, _ => vm.IconKey == iconKey, image => vm.Icon = image);
        }
    }

    private void ApplyMedia(SessionViewModel vm, MprisPlayer player, List<AudioSessionSnapshot> matched)
    {
        var session = player.Session;
        var exe = player.ExePath ?? matched.FirstOrDefault(a => a.ExePath is not null)?.ExePath;
        var entry = FindEntry(player);
        var app = PlayerName(player, entry, exe);

        vm.MediaKey = session.Key;
        vm.Pids = matched.Select(a => a.ProcessId).Distinct().ToArray();
        vm.Title = string.IsNullOrWhiteSpace(session.Title) ? app : session.Title;
        vm.Subtitle = string.IsNullOrWhiteSpace(session.Artist) ? app : $"{session.Artist} • {app}";
        vm.Monogram = Monogram(app);
        vm.CanPlayPause = session.CanPlayPause;
        vm.CanSkipPrevious = session.CanSkipPrevious;
        vm.CanSkipNext = session.CanSkipNext;
        vm.UpdatePlayingFromSource(session.IsPlaying);
        vm.UpdateTimelineFromSource(
            session.Timeline?.Position, session.Timeline?.Duration, session.Timeline?.UpdatedAt ?? default, session.Timeline?.CanSeek ?? false);
        ApplyAudioLevels(vm, matched);
        vm.Category = SourceCategory.Media;
        EnsureAppIcon(vm, entry?.Icon ?? matched.Select(a => a.IconName).FirstOrDefault(i => !string.IsNullOrWhiteSpace(i)) ?? session.AppId);
        ApplyArtworkBytes(vm, session.Thumbnail);
    }

    private static void ApplyAudioOnly(SessionViewModel vm, string name, List<AudioSessionSnapshot> sessions, DesktopEntry? entry)
    {
        var active = sessions.Any(a => a.IsActive);

        vm.Category = SourceCategory.Player;
        vm.Pids = sessions.Select(a => a.ProcessId).Distinct().ToArray();
        vm.Title = name;
        // On Windows these players get media keys sent to their window; Linux has no such path without MPRIS.
        vm.Subtitle = active ? "Playing audio • no media controls" : "Idle • no media controls";
        vm.Monogram = Monogram(name);
        vm.CanPlayPause = false;
        vm.CanSkipPrevious = false;
        vm.CanSkipNext = false;
        vm.UpdatePlayingFromSource(active);
        vm.UpdateTimelineFromSource(null, null, default, false);
        ApplyAudioLevels(vm, sessions);
        EnsureAppIcon(vm, entry?.Icon ?? sessions.Select(a => a.IconName).FirstOrDefault(i => !string.IsNullOrWhiteSpace(i)));
    }

    private static void ApplyAudioLevels(SessionViewModel vm, List<AudioSessionSnapshot> sessions)
    {
        vm.HasVolume = sessions.Count > 0;
        if (sessions.Count == 0)
            return;

        var primary = sessions.FirstOrDefault(a => a.IsActive) ?? sessions[0];
        vm.UpdateVolumeFromSource(primary.Volume * 100);
        vm.UpdateMuteFromSource(sessions.All(a => a.IsMuted));
    }

    private static string Monogram(string name)
    {
        var letter = name.FirstOrDefault(char.IsLetterOrDigit);
        return letter == default ? "♪" : char.ToUpperInvariant(letter).ToString();
    }

    private void UpdateAggregates()
    {
        SessionCount = Sessions.Count;
        PlayingCount = Sessions.Count(s => s.IsPlaying);
        var withVolume = Sessions.Where(s => s.HasVolume && !s.IsCall).ToList();
        AllMuted = withVolume.Count > 0 && withVolume.All(s => s.IsMuted);
        RaiseLayoutProperties();
        RelayCommand.InvalidateAll();
    }

    private void RaiseLayoutProperties()
    {
        OnPropertyChanged(nameof(HasSessions));
        OnPropertyChanged(nameof(NothingListed));
        OnPropertyChanged(nameof(ShowPill));
        OnPropertyChanged(nameof(ShowPanel));
        OnPropertyChanged(nameof(ShowExpand));
        OnPropertyChanged(nameof(PillText));
        UpdateProgressTimer();
    }

    // ------------------------------------------------------------------ bridge commands

    /// <summary>
    /// A command for the extension, as JSON built without reflection (NativeAOT). Same shape the Windows app
    /// sends with anonymous objects: { action, tabId?, …extra }.
    /// </summary>
    internal static JsonElement Command(string action, long? tabId = null, Action<Utf8JsonWriter>? extra = null)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("action", action);
            if (tabId is { } id)
                w.WriteNumber("tabId", id);
            extra?.Invoke(w);
            w.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    // ------------------------------------------------------------------ actions

    public void TogglePlay(SessionViewModel session)
    {
        switch (session.Kind)
        {
            case SessionKind.MediaSession when session.MediaKey is not null:
                _ = _media.TogglePlayPauseAsync(session.MediaKey);
                break;
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, Command("togglePlay", session.TabId));
                break;
            default:
                return; // no media controls
        }

        session.SetPlayingOptimistic(!session.IsPlaying);
        UpdateAggregates();
    }

    public void SetVolume(SessionViewModel session, double level)
    {
        switch (session.Kind)
        {
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, Command("setVolume", session.TabId, w => w.WriteNumber("volume", Math.Round(level, 3))));
                break;
            default:
                _audio.SetVolume(session.Pids, (float)level);
                break;
        }
    }

    public void SetMute(SessionViewModel session, bool muted)
    {
        switch (session.Kind)
        {
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, Command("setMute", session.TabId, w => w.WriteBoolean("muted", muted)));
                break;
            default:
                _audio.SetMute(session.Pids, muted);
                break;
        }

        UpdateAggregates();
    }

    public void Skip(SessionViewModel session, bool next)
    {
        switch (session.Kind)
        {
            case SessionKind.MediaSession when session.MediaKey is not null:
                _ = _media.SkipAsync(session.MediaKey, next);
                break;
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, Command(next ? "next" : "previous", session.TabId));
                break;
        }
    }

    public void Seek(SessionViewModel session, TimeSpan position)
    {
        switch (session.Kind)
        {
            case SessionKind.MediaSession when session.MediaKey is not null:
                _ = _media.SeekAsync(session.MediaKey, position);
                break;
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, Command("seek", session.TabId, w => w.WriteNumber("position", Math.Round(position.TotalSeconds, 1))));
                break;
        }
    }

    private void Pause(SessionViewModel session)
    {
        switch (session.Kind)
        {
            case SessionKind.MediaSession when session.MediaKey is not null:
                _ = _media.PauseAsync(session.MediaKey);
                break;
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, Command("pause", session.TabId));
                break;
            default:
                return;
        }

        session.SetPlayingOptimistic(false);
    }

    private void PauseAll()
    {
        // Calls, VMs and apps without controls are left alone.
        foreach (var session in Sessions.Where(s => s.IsPlaying && s.IsBulkPausable).ToList())
            Pause(session);

        UpdateAggregates();
    }

    private void ToggleMuteAll()
    {
        var target = !AllMuted;
        // Never mutes a call in bulk: that would silently cut the meeting.
        foreach (var session in Sessions.Where(s => s.HasVolume && !s.IsCall).ToList())
            session.SetMuteByUser(target);

        AllMuted = target;
    }

    public void Dispose()
    {
        _progressTimer.Stop();
        _positionTimer.Stop();
        _activityTimer.Stop();
        _rebuildTimer?.Stop();
        _shortcut?.Dispose();
        _media.Dispose();
        _bridge.Dispose();
        _audio.Dispose();
    }
}
