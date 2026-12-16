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
        this.FindControl<Border>("Frame")!.PointerPressed += Header_PointerPressed;
        AddHandler(ToggleButton.IsCheckedChangedEvent, Theme_Checked, RoutingStrategies.Bubble);
        this.FindControl<ItemsControl>("ThemeList")!.ContainerPrepared += (_, _) => Dispatcher.UIThread.Post(SyncThemeSelection);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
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
