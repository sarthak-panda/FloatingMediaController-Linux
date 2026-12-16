using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.ViewModels;

namespace FloatingMediaController.Views;

/// <summary>Settings panel: appearance, sources, window behaviour and the global shortcut.</summary>
public partial class SettingsWindow : Window
{
    private readonly MainViewModel _viewModel;

    // For the XAML loader and the previewer.
    public SettingsWindow()
        : this(null!)
    {
    }

    public SettingsWindow(MainViewModel viewModel)
    {
        AvaloniaXamlLoader.Load(this);
        _viewModel = viewModel;
        DataContext = viewModel;

        if (viewModel is not null && !viewModel.Platform.HasCompositor)
        {
            TransparencyLevelHint = new[] { WindowTransparencyLevel.None };
            this.FindControl<Grid>("RootGrid")!.Margin = new Thickness(0);
            foreach (var name in new[] { "Plate", "Frame" })
            {
                var border = this.FindControl<Border>(name)!;
                border.CornerRadius = new CornerRadius(0);
                border.BoxShadow = default;
            }

            Bind(BackgroundProperty, this.GetResourceObservable("MenuBrush"));
        }

        this.FindControl<Button>("CloseButton")!.Click += (_, _) => Close();
        this.FindControl<Button>("CopyButton")!.Click += Copy_Click;
        this.FindControl<Button>("ChangeButton")!.Click += ChangeHotkey_Click;
        this.FindControl<Button>("ClearButton")!.Click += ClearHotkey_Click;
        this.FindControl<Button>("ConfigureShortcutButton")!.Click += (_, _) => _ = _viewModel.ConfigureShortcutAsync();
        AddHandler(KeyDownEvent, Capture_KeyDown, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => EndCapture(null);
        Closed += (_, _) => EndCapture(null);
        this.FindControl<Border>("Frame")!.PointerPressed += Header_PointerPressed;
        AddHandler(ToggleButton.IsCheckedChangedEvent, Theme_Checked, RoutingStrategies.Bubble);
        this.FindControl<ItemsControl>("ThemeList")!.ContainerPrepared += (_, _) => Dispatcher.UIThread.Post(SyncThemeSelection);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_capturing)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    /// <summary>Opens next to the widget, on whichever side has room, inside the same screen's work area.</summary>
    public void PlaceNear(Window widget)
    {
        var scale = widget.RenderScaling;
        var width = (int)(Width * scale);
        var screen = widget.Screens.ScreenFromWindow(widget) ?? widget.Screens.Primary;
        if (screen is null)
            return;

        var work = screen.WorkingArea;
        MaxHeight = Math.Max(200, work.Height / scale - 16);
        if (widget.IsVisible && widget.WindowState == WindowState.Normal)
        {
            // Beside the widget, flipping to its left at the right edge.
            var right = widget.Position.X + (int)(widget.Bounds.Width * scale);
            var x = right - 6 + width <= work.Right ? right - 6 : Math.Max(work.X, widget.Position.X - width + 6);
            var y = Math.Max(work.Y, Math.Min(widget.Position.Y, work.Bottom - (int)(Math.Min(660, MaxHeight) * scale)));
            Position = new PixelPoint(x, y);
        }
        else
        {
            Position = new PixelPoint(work.Right - width - 16, work.Y + 16);
        }
    }

    private void Header_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is Border or StackPanel or DockPanel or TextBlock && e.Source is not SelectableTextBlock)
            BeginMoveDrag(e);
    }

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(_viewModel.ToggleCommand);
                var label = this.FindControl<TextBlock>("CopyLabel")!;
                label.Text = "Copied";
                DispatcherTimer.RunOnce(() => label.Text = "Copy", TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Copying the shortcut command failed");
        }
    }

    // ---------------------------------------------------------------- shortcut

    private bool _capturing;

    private async void ChangeHotkey_Click(object? sender, RoutedEventArgs e)
    {
        if (_capturing)
        {
            EndCapture(null);
            return;
        }

        _capturing = true;
        this.FindControl<Button>("ChangeButton")!.Content = "Cancel";
        ShowCapture("Press the new shortcut…  (Esc to cancel)");
        this.FindControl<Border>("HotkeyBox")!.Bind(Border.BorderBrushProperty, this.GetResourceObservable("AccentBrush"));
        Focus();
        await _viewModel.BeginHotkeyCaptureAsync();
    }

    private void ClearHotkey_Click(object? sender, RoutedEventArgs e)
    {
        if (_capturing)
            EndCapture(null, apply: false);
        _ = _viewModel.TrySetHotkeyAsync(null);
    }

    private void Capture_KeyDown(object? sender, KeyEventArgs e)
    {
        if (!_capturing)
            return;

        e.Handled = true;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            EndCapture(null);
            return;
        }

        if (Hotkey.IsModifierKey(e.Key))
        {
            // Show what is held so far ("Ctrl+Alt+…"), as on Windows.
            ShowCapture(Hotkey.HeldText(e.KeyModifiers | ModifierOf(e.Key)) + "…");
            return;
        }

        if (Hotkey.FromKeyPress(e.Key, e.KeyModifiers) is { } chosen)
            EndCapture(chosen);
        else
            _viewModel.ReportHotkey($"{e.Key} can't be used in a shortcut.", failed: true);
    }

    /// <summary>Shows the recording text in place of the shortcut (null: the shortcut again).</summary>
    private void ShowCapture(string? text)
    {
        var capture = this.FindControl<TextBlock>("CaptureLabel")!;
        capture.Text = text;
        capture.IsVisible = text is not null;
        this.FindControl<TextBlock>("HotkeyLabel")!.IsVisible = text is null;
    }

    private static KeyModifiers ModifierOf(Key key) => key switch
    {
        Key.LeftCtrl or Key.RightCtrl => KeyModifiers.Control,
        Key.LeftAlt or Key.RightAlt => KeyModifiers.Alt,
        Key.LeftShift or Key.RightShift => KeyModifiers.Shift,
        Key.LWin or Key.RWin => KeyModifiers.Meta,
        _ => KeyModifiers.None,
    };

    /// <summary>Stops recording; <paramref name="chosen"/> is tried, or the previous shortcut comes back.</summary>
    private void EndCapture(Hotkey? chosen, bool apply = true)
    {
        if (!_capturing)
            return;

        _capturing = false;
        this.FindControl<Button>("ChangeButton")!.Content = "Change";
        ShowCapture(null);
        this.FindControl<Border>("HotkeyBox")!.Bind(Border.BorderBrushProperty, this.GetResourceObservable("PanelBorderBrush"));
        if (apply)
            _ = _viewModel.EndHotkeyCaptureAsync(chosen);
    }

    // ---------------------------------------------------------------- themes

    private void SyncThemeSelection()
    {
        foreach (var radio in this.FindControl<ItemsControl>("ThemeList")!.GetRealizedContainers()
                     .Select(c => c.FindDescendantOfType<RadioButton>(includeSelf: true)).OfType<RadioButton>())
        {
            if (radio.DataContext is ThemeDefinition theme)
                radio.IsChecked = theme.Name == _viewModel.SelectedTheme.Name;
        }
    }

    // Checked, not Click: a swatch chosen with the keyboard or a screen reader must apply the theme too.
    private void Theme_Checked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is RadioButton { IsChecked: true, DataContext: ThemeDefinition theme } && theme.Name != _viewModel.SelectedTheme.Name)
            _viewModel.SelectedTheme = theme;
    }
}
