using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;
using FloatingMediaController.ViewModels;
using FloatingMediaController.Views;

namespace FloatingMediaController;

/// <summary>
/// Port of the main repository's App.xaml.cs: start-up, close/hide/exit, the tray icon, and the single-instance
/// commands (--show, --toggle, --quit), which stand in for the Windows activation event and global hotkey.
/// </summary>
public partial class App : Application
{
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private SettingsService? _settings;
    private MainViewModel? _viewModel;
    private MainWindow? _window;
    private SettingsWindow? _settingsWindow;
    private TrayIcon? _tray;
    private bool _exiting;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // The windows and menus are see-through: sub-pixel (LCD) text drawn on them shows colour fringes over
        // light backgrounds and blur, so text is grey-scale anti-aliased. Popups are top levels of their own.
        Control.LoadedEvent.AddClassHandler<TopLevel>((topLevel, _) =>
            TextOptions.SetTextRenderingMode(topLevel, TextRenderingMode.Antialias));
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            // Exit, not ShutdownRequested: the latter is raised only when the session asks the app to end,
            // not by Shutdown() (Exit, --quit, the tray menu).
            desktop.Exit += (_, _) => OnExit();
            _ = StartAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task StartAsync()
    {
        try
        {
            var platform = await PlatformCapabilities.DetectAsync();
            _settings = SettingsService.Load();
            ThemeService.Translucent = platform.HasCompositor;
            ThemeService.Apply(_settings.Current.Theme);

            _viewModel = new MainViewModel(_settings, platform);
            _window = new MainWindow(_viewModel, _settings, platform);
            _window.Show();
            Log.Info("Widget window shown");

            _viewModel.CloseRequested += () =>
            {
                if (_viewModel.CloseToTray)
                {
                    HideToTray();
                    ExplainHidingOnce();
                }
                else
                {
                    ExitApp();
                }
            };
            _viewModel.ExitRequested += ExitApp;
            _viewModel.HideToTrayRequested += HideToTray;
            _viewModel.MinimizeRequested += () => _window?.MinimizeToTaskbar();
            _viewModel.SettingsRequested += ShowSettings;

            if (Program.Instance is { } instance)
                instance.CommandReceived += command => Dispatcher.UIThread.Post(() => OnCommand(command));

            if (Program.StartCommand == Platform.SingleInstance.Toggle)
                Log.Info("Started by --toggle: shown");

            await _viewModel.InitializeAsync();

            var shortcut = await CreateShortcutAsync(platform);
            if (shortcut is not null)
            {
                shortcut.Pressed += () => Dispatcher.UIThread.Post(() =>
                {
                    if (_viewModel?.IsRecordingHotkey == false)
                    {
                        Log.Info("Shortcut pressed");
                        OnHotkey();
                    }
                });
            }

            await _viewModel.AttachShortcutAsync(shortcut);
            Log.Info($"Global shortcut: {shortcut?.Name ?? "none (the --toggle command is shown in Settings)"}; {_viewModel.HotkeyStatus}");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Start-up failed");
            Console.Error.WriteLine($"Floating Media Controller could not start: {ex.Message}\nDetails: {Path.Combine(Log.Directory, "app.log")}");
            // Once the main loop runs: shutting down before it starts makes Avalonia throw.
            Dispatcher.UIThread.Post(() => _desktop?.Shutdown(1));
        }
    }

    /// <summary>
    /// The shortcut chain (plan §6.3): the GlobalShortcuts portal where the desktop offers it, else a key grab on
    /// X11 sessions, else none (Settings shows the --toggle command to bind). FMC_SHORTCUT=portal, x11 or none
    /// picks one, for tests and for a desktop whose portal misbehaves.
    /// </summary>
    private static async Task<IGlobalShortcut?> CreateShortcutAsync(PlatformCapabilities platform)
    {
        var forced = Environment.GetEnvironmentVariable("FMC_SHORTCUT")?.ToLowerInvariant();
        if (forced == "none")
            return null;
        if (forced != "x11" && await PortalShortcut.TryCreateAsync() is { } portal)
            return portal;
        if (forced == "x11" || platform.Desktop.SessionType == "x11")
            return XcbHotkey.TryCreate();
        return null;
    }

    /// <summary>A command from another launch of the app (a desktop shortcut running --toggle, the launcher…).</summary>
    private void OnCommand(string command)
    {
        Log.Info($"Command: {command}");
        switch (command)
        {
            case Platform.SingleInstance.Show:
                RestoreWidget();
                break;
            case Platform.SingleInstance.Toggle:
                OnHotkey();
                break;
            case Platform.SingleInstance.Quit:
                ExitApp();
                break;
        }
    }

    /// <summary>What the global shortcut does on Windows, with the same state rules.</summary>
    private void OnHotkey()
    {
        if (_window is null || _viewModel is null)
            return;

        if (!_window.IsVisible || _window.IsMinimized)
        {
            Log.Info("Toggle: restore");
            RestoreWidget();
        }
        else if (_viewModel.ShowPill || !_viewModel.CanMinimize)
        {
            Log.Info("Toggle: glow");
            _window.Glow();
        }
        else
        {
            Log.Info("Toggle: minimize");
            _window.MinimizeToTaskbar();
        }
    }

    private void RestoreWidget()
    {
        if (_window is null)
            return;

        _window.Restore();
        HideTrayIcon();
    }

    private void HideToTray()
    {
        if (_window is null || _viewModel is null)
            return;

        if (!_viewModel.HasTray)
        {
            // No tray to come back from: minimizing is the closest safe thing.
            _window.MinimizeToTaskbar();
            return;
        }

        _settingsWindow?.Close();
        ShowTrayIcon();
        _window.SavePosition();
        _window.Hide();
        Log.Info("Widget hidden to the tray");
    }

    private void ExplainHidingOnce()
    {
        if (_settings is null || _settings.Current.CloseHintShown || _tray is null)
            return;

        // Windows shows a balloon here; a StatusNotifierItem has no balloons, so the tooltip carries the note.
        _settings.Current.CloseHintShown = true;
        _settings.Save();
        _tray.ToolTipText = "Floating Media Controller is still running. Click to bring it back; right-click › Exit to quit.";
    }

    private void ShowTrayIcon()
    {
        if (_tray is null)
        {
            var menu = new NativeMenu();
            var open = new NativeMenuItem("Show widget");
            open.Click += (_, _) => RestoreWidget();
            var exit = new NativeMenuItem("Exit");
            exit.Click += (_, _) => ExitApp();
            menu.Items.Add(open);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exit);

            using var icon = AssetLoader.Open(new Uri("avares://FloatingMediaController.Linux/Assets/icon.png"));
            _tray = new TrayIcon
            {
                Icon = new WindowIcon(icon),
                ToolTipText = "Floating Media Controller",
                Menu = menu,
            };
            _tray.Clicked += (_, _) => RestoreWidget();
            TrayIcon.SetIcons(this, new TrayIcons { _tray });
        }

        _tray.IsVisible = true;
    }

    private void HideTrayIcon()
    {
        if (_tray is not null)
            _tray.IsVisible = false;
    }

    private void ExitApp()
    {
        if (_exiting)
            return;

        _settingsWindow?.Close();
        _desktop?.Shutdown();
    }

    private void OnExit()
    {
        if (_exiting)
            return;

        _exiting = true;
        _window?.SavePosition();
        _tray?.Dispose();
        _viewModel?.Dispose();
        _settings?.Save();
        Log.Info("Exited");
    }

    private void ShowSettings()
    {
        if (_viewModel is null)
            return;

        if (_settingsWindow is { } open)
        {
            open.Activate();
            return;
        }

        var settings = new SettingsWindow(_viewModel);
        if (_window is not null)
            settings.PlaceNear(_window);

        settings.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = settings;
        settings.Show();
        settings.Activate();
    }
}
