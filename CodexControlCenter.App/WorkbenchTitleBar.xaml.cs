using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Shell;

namespace CodexControlCenter.App;

public partial class WorkbenchTitleBar
{
    private readonly WindowChrome _chrome = new()
    {
        CaptionHeight = 29,
        ResizeBorderThickness = new Thickness(6, 5, 6, 6),
        GlassFrameThickness = new Thickness(0),
        CornerRadius = new CornerRadius(0),
        UseAeroCaptionButtons = false
    };

    private Window? _owner;

    public WorkbenchTitleBar()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_owner is not null || Window.GetWindow(this) is not { } window) return;
            _owner = window;
            window.StateChanged += OwnerStateChanged;
            UpdateChrome();
            UpdateCaptionButtons();
        };
        Unloaded += (_, _) =>
        {
            if (_owner is not { } window) return;
            window.StateChanged -= OwnerStateChanged;
            _owner = null;
        };
        IsVisibleChanged += (_, _) => UpdateChrome();
    }

    private void UpdateChrome()
    {
        if (_owner is not { } owner) return;
        var chrome = Visibility == Visibility.Visible ? _chrome : null;
        if (!ReferenceEquals(chrome, WindowChrome.GetWindowChrome(owner)))
            WindowChrome.SetWindowChrome(owner, chrome);
    }

    private void OwnerStateChanged(object? sender, EventArgs e) => UpdateCaptionButtons();

    private void UpdateCaptionButtons()
    {
        if (_owner is not { } owner) return;
        var maximized = owner.WindowState == WindowState.Maximized;
        MaximizeGlyph.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        RestoreGlyph.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
        MaximizeButton.IsEnabled = owner.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
        MinimizeButton.IsEnabled = owner.ResizeMode != ResizeMode.NoResize;
        var action = maximized ? "Restore" : "Maximize";
        MaximizeButton.ToolTip = action;
        AutomationProperties.SetName(MaximizeButton, action);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is { } owner) SystemCommands.MinimizeWindow(owner);
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is not { } owner) return;
        if (owner.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(owner);
        else SystemCommands.MaximizeWindow(owner);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is { } owner) SystemCommands.CloseWindow(owner);
    }

    private void SystemMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is not { } owner || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return;
        var corner = SystemMenuButton.PointToScreen(new Point(0, SystemMenuButton.ActualHeight));
        SystemCommands.ShowSystemMenu(owner, target.TransformFromDevice.Transform(corner));
    }
}
