using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace NyxRepair.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Mica on Windows 11, acrylic on Windows 10. Set here rather than in XAML because the
        // hint is a list, and the window falls back to a solid colour when neither is there.
        TransparencyLevelHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None];

        // The title bar is part of the window's own content now, so it needs its own dragging.
        // The double click is read from ClickCount because the move loop BeginMoveDrag starts
        // swallows the release, so a DoubleTapped handler would never fire.
        TitleBar.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                return;
            }

            if (e.ClickCount == 2)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }
            else
            {
                BeginMoveDrag(e);
            }
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActualTransparencyLevelProperty)
        {
            UpdateBackdrop();
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        UpdateBackdrop();
    }

    // Without a backdrop the translucent layers would sit on black.
    private void UpdateBackdrop() =>
        Root.Classes.Set("opaque", ActualTransparencyLevel == WindowTransparencyLevel.None);
}
