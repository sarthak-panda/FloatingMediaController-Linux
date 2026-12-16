using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Platform;
using FloatingMediaController.ViewModels;

namespace FloatingMediaController.Views;

/// <summary>Port of the main repository's MainWindow.xaml.cs: the widget window and its behaviour.</summary>
public partial class MainWindow : Window
{
    private const int WheelStep = 5;
    private const int NominalWidthDip = 368;

    private readonly MainViewModel _viewModel;
    private readonly SettingsService _settings;
    private readonly PlatformCapabilities _platform;
    private readonly DispatcherTimer _saveTimer;
    private readonly CompositorIpc? _ipc;
    private bool _restoring = true;

    // For the XAML loader and the previewer.
    public MainWindow()
        : this(null!, null!, PlatformCapabilities.Unknown)
    {
    }

    public MainWindow(MainViewModel viewModel, SettingsService settings, PlatformCapabilities platform)
    {
        AvaloniaXamlLoader.Load(this);
        _viewModel = viewModel;
        _settings = settings;
        _platform = platform;
        _ipc = CompositorIpc.Create(platform.Desktop);
        viewModel.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsPinned) && _ipc is not null && IsVisible)
            {
                try
                {
                    await _ipc.SetPinnedAsync(Environment.ProcessId, Title ?? string.Empty, viewModel.IsPinned);
                }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException or System.Text.Json.JsonException)
                {
                    Log.Info($"Pin: {_ipc.Name} unavailable ({ex.Message})");
                }
            }
        };
        DataContext = viewModel;

        if (!platform.HasCompositor)
            UseOpaqueLayout();
        else if (platform.CanBlur)
            SetUpAcrylic();

        // WM_CLASS and the UTILITY window type, set before the window is mapped, so window managers and
        // compositor rules (Hyprland, Sway, i3) can match and float it from the start.
        var x11 = X11.TrySetup(TryGetPlatformHandle(), "floating-media-controller", "FloatingMediaController");
        Log.Info($"Window: {x11}");

        foreach (var name in new[] { "PanelFrame", "PillFrame" })
            this.FindControl<Border>(name)!.PointerPressed += DragSurface_PointerPressed;

        this.FindControl<DockPanel>("OutputRow")!.PointerWheelChanged += OutputRow_PointerWheelChanged;
        this.FindControl<Button>("OutputDeviceButton")!.Click += OutputDevice_Click;

        // Rows are created from the data template: their events are caught here, as they bubble.
        AddHandler(PointerWheelChangedEvent, Row_PointerWheelChanged, RoutingStrategies.Bubble);
        AddHandler(Button.ClickEvent, RowDevice_Click, RoutingStrategies.Bubble);
        AddHandler(PointerPressedEvent, Progress_PointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, Progress_PointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, Progress_PointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);

        _saveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
        {
            _saveTimer!.Stop();
            SavePosition();
        });
        _saveTimer.Stop();

        PositionChanged += (_, _) =>
        {
            if (!_restoring && WindowState == WindowState.Normal)
                _saveTimer.Start(); // a drag moves the window in many steps: save once it rests
        };
        RestorePosition();
        Opened += OnOpened;
        Closing += (_, _) => SavePosition();
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        // Some window managers (GNOME, Sway) place a new window themselves and ignore the position it asked for
        // at map time; asking again once it is on screen restores it (Phase 0 findings). Tiling compositors
        // ignore it every time: there the compositor's IPC places and pins the window.
        await Task.Delay(300);
        var target = RestorePosition();
        await PlaceWithIpcAsync(target, firstTime: true);
        await Task.Delay(300);
        _restoring = false;
    }

    /// <summary>Asks a tiling compositor to float, place and pin the widget (no-op elsewhere).</summary>
    private async Task PlaceWithIpcAsync(PixelPoint? target, bool firstTime = false)
    {
        if (_ipc is null)
            return;
        try
        {
            var ok = await _ipc.PlaceAsync(Environment.ProcessId, Title ?? string.Empty, target?.X, target?.Y, _viewModel.IsPinned);
            if (firstTime || !ok)
                Log.Info($"Placement: {_ipc.Name} {(ok ? "placed the widget" : "could not place the widget")}");
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException or System.Text.Json.JsonException)
        {
            Log.Info($"Placement: {_ipc.Name} unavailable ({ex.Message})");
        }
    }

    /// <summary>
    /// Without a compositor, transparent pixels draw black: an opaque, square panel with no shadow margin,
    /// so the widget never shows black corners.
    /// </summary>
    private void UseOpaqueLayout()
    {
        TransparencyLevelHint = new[] { WindowTransparencyLevel.None };
        this.FindControl<Grid>("RootGrid")!.Margin = new Thickness(0);
        foreach (var name in new[] { "PanelPlate", "PillPlate", "PanelGlow", "PillGlow", "PanelFrame", "PillFrame" })
        {
            var border = this.FindControl<Border>(name)!;
            border.CornerRadius = new CornerRadius(0);
            border.BoxShadow = default;
        }

        Bind(BackgroundProperty, this.GetResourceObservable("PanelBrush"));
    }

    // ------------------------------------------------------------------ acrylic (KWin blur)

    private string[] PlateNames => new[] { "PanelPlate", "PillPlate" };

    /// <summary>
    /// KWin blurs behind the region in _KDE_NET_WM_BLUR_BEHIND_REGION: the visible plate's rounded shape,
    /// kept in step with its size, so the shadow margin and the corners stay clear.
    /// </summary>
    private void SetUpAcrylic()
    {
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.AcrylicBackdrop))
                ApplyAcrylic();
            else if (e.PropertyName is nameof(MainViewModel.ShowPanel) or nameof(MainViewModel.ShowPill))
                Dispatcher.UIThread.Post(UpdateBlurRegion, DispatcherPriority.Loaded); // after the layout pass
        };

        foreach (var name in PlateNames)
        {
            var plate = this.FindControl<Border>(name)!;
            plate.PropertyChanged += (_, e) =>
            {
                if (e.Property == BoundsProperty)
                    UpdateBlurRegion();
            };
        }

        Opened += (_, _) => ApplyAcrylic();
        ScalingChanged += (_, _) => UpdateBlurRegion();
    }

    private void ApplyAcrylic()
    {
        var on = _viewModel.AcrylicBackdrop;
        foreach (var name in PlateNames)
            this.FindControl<Border>(name)!.Bind(Border.BackgroundProperty, this.GetResourceObservable(on ? "AcrylicTintBrush" : "PanelBrush"));
        UpdateBlurRegion();
        Log.Info($"Acrylic: {(on ? "on" : "off")}");
    }

    private PixelRect? _blurBounds;

    private void UpdateBlurRegion()
    {
        if (!_platform.CanBlur || !IsVisible)
            return;

        PixelRect? bounds = null;
        var radius = 0.0;
        if (_viewModel.AcrylicBackdrop)
        {
            foreach (var name in PlateNames)
            {
                var plate = this.FindControl<Border>(name)!;
                if (!plate.IsEffectivelyVisible || plate.Bounds.Width <= 0 || plate.TranslatePoint(default, this) is not { } origin)
                    continue;

                bounds = PixelRect.FromRect(new Rect(origin, plate.Bounds.Size), RenderScaling);
                radius = plate.CornerRadius.TopLeft * RenderScaling;
                break;
            }
        }

        if (bounds == _blurBounds)
            return;

        _blurBounds = bounds;
        X11.SetBlurRegion(TryGetPlatformHandle(), bounds is { } b ? X11.RoundedRegion(b, (int)Math.Round(radius)) : null);
    }

    // ------------------------------------------------------------------ show, hide, minimize

    /// <summary>Minimized, as far as Avalonia knows.</summary>
    public bool IsMinimized => WindowState == WindowState.Minimized;

    /// <summary>
    /// Minimizes to a taskbar button (the widget normally has none); restoring it takes the button away again.
    /// Not offered on tiling compositors, which have no minimize.
    /// </summary>
    public void MinimizeToTaskbar()
    {
        if (IsMinimized || !_platform.CanMinimize)
            return;

        SavePosition();
        ShowInTaskbar = true;
        WindowState = WindowState.Minimized;
    }

    /// <summary>Brings the widget back from the taskbar, the tray or wherever it was hidden.</summary>
    public void Restore()
    {
        _restoring = true;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        ShowInTaskbar = false;
        var target = RestorePosition();
        _ = PlaceWithIpcAsync(target);
        Activate();
        DispatcherTimer.RunOnce(() => _restoring = false, TimeSpan.FromMilliseconds(400));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && WindowState == WindowState.Normal && ShowInTaskbar)
            ShowInTaskbar = false; // restored from its taskbar button: back to a plain widget
    }

    /// <summary>
    /// Briefly pulses an accent glow around the widget and raises it: "here it is", for --toggle while the widget
    /// is already on screen (collapsed to its pill, or on desktops without minimize).
    /// </summary>
    public void Glow()
    {
        var accent = ThemeService.Current.Accent;
        foreach (var name in new[] { "PanelGlow", "PillGlow" })
        {
            var glow = this.FindControl<Border>(name)!;
            if (_platform.HasCompositor)
                glow.BoxShadow = new BoxShadows(new BoxShadow { Blur = 18, Color = Color.FromArgb(0xE6, accent.R, accent.G, accent.B) });
            _ = Pulse(glow);
        }

        if (!_viewModel.IsPinned)
        {
            // Up, then back into the normal stacking order.
            Topmost = true;
            DispatcherTimer.RunOnce(() => Topmost = _viewModel.IsPinned, TimeSpan.FromMilliseconds(1500));
        }
    }

    private static Task Pulse(Animatable target)
    {
        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(1400),
            Easing = new LinearEasing(),
            FillMode = FillMode.None,
            Children =
            {
                Frame(0, 0), Frame(180, 1), Frame(520, 0.25), Frame(760, 1), Frame(1400, 0),
            },
        };
        return animation.RunAsync(target);

        static KeyFrame Frame(double ms, double opacity) => new()
        {
            Cue = new Cue(ms / 1400),
            Setters = { new Setter(OpacityProperty, opacity) },
        };
    }

    // ------------------------------------------------------------------ position

    /// <summary>Restores the saved position (physical pixels), clamped to a screen that still exists.</summary>
    private PixelPoint? RestorePosition()
    {
        var saved = _settings.Current;
        var screens = Screens.All;
        if (screens.Count == 0)
            return null;

        var scale = Screens.Primary?.Scaling ?? 1;
        var width = (int)(NominalWidthDip * scale);
        const int probeHeight = 60;

        PixelPoint target;
        if (saved.WindowX is int sx && saved.WindowY is int sy &&
            screens.FirstOrDefault(s => s.Bounds.Intersects(new PixelRect(sx, sy, width, probeHeight))) is { } screen)
        {
            var work = screen.WorkingArea;
            target = new PixelPoint(
                Math.Clamp(sx, work.X, Math.Max(work.X, work.Right - width)),
                Math.Clamp(sy, work.Y, Math.Max(work.Y, work.Bottom - probeHeight)));
        }
        else
        {
            // First run, or the saved screen is gone: top-right of the primary work area.
            var work = (Screens.Primary ?? screens[0]).WorkingArea;
            target = new PixelPoint(work.Right - width - 16, work.Y + 16);
        }

        if (Position != target)
            Position = target;
        return target;
    }

    public void SavePosition()
    {
        // A minimized window may report a place off screen: keep the one saved when it was minimized.
        if (!IsVisible || WindowState != WindowState.Normal)
            return;

        if (_settings.Current.WindowX == Position.X && _settings.Current.WindowY == Position.Y)
            return;

        _settings.Current.WindowX = Position.X;
        _settings.Current.WindowY = Position.Y;
        _settings.Save();
    }

    /// <summary>Drag the widget from any empty area; double-click the pill to expand it.</summary>
    private void DragSurface_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not (Border or StackPanel or DockPanel or TextBlock))
            return;

        if (e.ClickCount == 2 && _viewModel.ShowExpand)
        {
            _viewModel.IsCollapsed = false;
            return;
        }

        BeginMoveDrag(e);
        _restoring = false;
    }

    // ------------------------------------------------------------------ seeking

    // Hold the position while the bar is pressed or dragged, send it once on release. Slider handles the press
    // itself, so these are registered with handledEventsToo.
    private static Slider? ProgressSlider(object? source) =>
        (source as Visual)?.FindAncestorOfType<Slider>(includeSelf: true) is { } slider && slider.Classes.Contains("progress") ? slider : null;

    private void Progress_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ProgressSlider(e.Source) is { DataContext: SessionViewModel session })
            session.BeginSeek();
    }

    private void Progress_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (ProgressSlider(e.Source) is { DataContext: SessionViewModel session } slider)
            Dispatcher.UIThread.Post(() => session.CommitSeek(slider.Value)); // after the slider took the release
    }

    private void Progress_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Drag released outside the bar: still commit where the thumb was left.
        if (ProgressSlider(e.Source) is { DataContext: SessionViewModel session } slider)
            Dispatcher.UIThread.Post(() => session.CommitSeek(slider.Value));
    }

    // ------------------------------------------------------------------ wheel

    /// <summary>Mouse wheel over the output row nudges the system volume by 5%.</summary>
    private void OutputRow_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_viewModel.HasOutput && e.Delta.Y != 0)
        {
            _viewModel.MasterVolume += e.Delta.Y > 0 ? WheelStep : -WheelStep;
            e.Handled = true;
        }
    }

    /// <summary>Mouse wheel anywhere over a row nudges that row's volume by 5%.</summary>
    private void Row_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled || e.Delta.Y == 0)
            return;

        if ((e.Source as Visual)?.FindAncestorOfType<Grid>(includeSelf: true) is { } grid &&
            FindRow(grid) is { DataContext: SessionViewModel session } && session.HasVolume)
        {
            session.NudgeVolume(e.Delta.Y > 0 ? WheelStep : -WheelStep);
            e.Handled = true;
        }
    }

    private static Grid? FindRow(Grid? grid)
    {
        while (grid is not null && !grid.Classes.Contains("row"))
            grid = grid.FindAncestorOfType<Grid>();
        return grid;
    }

    // ------------------------------------------------------------------ output devices

    /// <summary>The output device's name: choose what everything plays on.</summary>
    private void OutputDevice_Click(object? sender, RoutedEventArgs e) =>
        OpenDeviceMenu((Control)sender!, "Play everything on", null, _viewModel.CurrentDeviceId, id => _viewModel.ChooseDefaultDevice(id!));

    /// <summary>A row's device button: choose what this app plays on.</summary>
    private void RowDevice_Click(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { DataContext: SessionViewModel session } button && button.Classes.Contains("rowDevice"))
        {
            e.Handled = true;
            OpenDeviceMenu(button, session.OutputOwner, "System default", _viewModel.DeviceOf(session), id => _viewModel.ChooseDevice(session, id));
        }
    }

    private void OpenDeviceMenu(Control anchor, string title, string? defaultEntry, string? current, Action<string?> choose)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        var items = new List<Control>
        {
            new MenuItem { Header = title, IsEnabled = false },
            new Separator(),
        };

        if (defaultEntry is not null)
            items.Add(Item(defaultEntry, null, false));

        foreach (var device in _viewModel.OutputDevices)
            items.Add(Item(device.Name, device.Id, device.Id == current));

        items.Add(new Separator());
        var settings = new MenuItem { Header = "Sound settings…" };
        settings.Click += (_, _) => _viewModel.OpenSoundSettings();
        items.Add(settings);

        menu.ItemsSource = items;
        menu.Open(anchor);

        MenuItem Item(string name, string? id, bool isCurrent)
        {
            // A text block, so an underscore in a device's name is not read as an access key.
            var item = new MenuItem { Header = new TextBlock { Text = name }, ToggleType = MenuItemToggleType.CheckBox, IsChecked = isCurrent };
            Avalonia.Automation.AutomationProperties.SetName(item, name);
            item.Click += (_, _) => choose(id);
            return item;
        }
    }
}
