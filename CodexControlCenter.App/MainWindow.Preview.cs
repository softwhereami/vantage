using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private FrameworkElement CreateWindowPreview()
    {
        var pane = new WindowPreviewPane(this);
        pane.MetricsRequested += report =>
        {
            if (_viewModel.SelectedSession is not { } chat) return;
            if (Confirm($"Attach these measured values to {chat.Name}?\n\n{report}") && _viewModel.SelectedSession?.Id == chat.Id && pane.IsCurrentReport(report))
                AttachExcerpt("Preview process measurements",report,"User-selected measurement interval");
        };
        void SessionChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainViewModel.SelectedSession)) pane.ClearTarget();
        }
        pane.Loaded += (_, _) => _viewModel.PropertyChanged += SessionChanged;
        pane.Unloaded += (_, _) => _viewModel.PropertyChanged -= SessionChanged;
        return pane;
    }
}

// A DWM thumbnail contains only the window explicitly chosen by the user.
// It is never saved, recorded, or made available to an agent.
internal sealed class WindowPreviewPane : DockPanel
{
    private readonly Window owner;
    private readonly ComboBox windows = new() { MinWidth = 220, MaxWidth = 400, DisplayMemberPath = nameof(WindowTarget.Label) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
    private readonly Border surface = new() { MinHeight = 150, Background = Brushes.Black, ClipToBounds = true };
    private readonly Button start = new() { Content = "Start preview", IsEnabled = false };
    private readonly Button stop = new() { Content = "Stop", IsEnabled = false };
    private readonly Button handoff = new() { Content = "Open selected window", IsEnabled = false };
    private readonly DispatcherTimer check = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly TextBlock metrics = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button attach = new() { Content = "Review metrics…", IsEnabled = false };
    private readonly ComboBox interval = new() { ItemsSource = new[] { "10 s", "30 s", "60 s" }, SelectedIndex = 1, MinWidth = 75 };
    private sealed record Sample(DateTimeOffset At,long Tick,TimeSpan Cpu,long Ram);
    private readonly List<Sample> samples = [];
    internal event Action<string>? MetricsRequested;
    private string? selectedExe;
    private WindowTarget? target;
    private IntPtr thumbnail;
    private bool layoutPending;

    internal WindowPreviewPane(Window owner)
    {
        this.owner = owner;
        var header = new StackPanel { Margin = new Thickness(8) };
        SetDock(header, Dock.Top); Children.Add(header);
        header.Children.Add(new TextBlock { Text = "LOCAL WINDOW PREVIEW", FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = "Choose a trusted test application and its window. Stop before it shows sensitive content. Preview is local and has no remote input.", TextWrapping = TextWrapping.Wrap });
        var controls = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        var choose = new Button { Content = "Choose application…", Margin = new Thickness(0, 0, 5, 3) };
        var refresh = new Button { Content = "Find windows", Margin = new Thickness(0, 0, 5, 3) };
        controls.Children.Add(choose); controls.Children.Add(refresh); controls.Children.Add(windows);
        controls.Children.Add(start); controls.Children.Add(stop); controls.Children.Add(handoff);
        controls.Children.Add(interval); controls.Children.Add(attach);
        attach.Click += (_,_) =>
        {
            if (target is null || !PreviewWindowNative.Matches(target)) { ClearTarget(); return; }
            UpdateMetrics();
            if (attach.IsEnabled) MetricsRequested?.Invoke(metrics.Text);
        };
        interval.SelectionChanged += (_,_) => UpdateMetrics();
        header.Children.Add(controls); header.Children.Add(status); header.Children.Add(metrics); Children.Add(surface);
        status.Text = "Idle. Choose an application to find its running windows.";
        choose.Click += (_, _) => ChooseApplication();
        refresh.Click += (_, _) => FindWindows();
        start.Click += (_, _) => StartPreview();
        stop.Click += (_, _) => StopPreview("Preview stopped.");
        handoff.Click += (_, _) => OpenTarget();
        windows.SelectionChanged += (_, _) => { if (thumbnail != IntPtr.Zero) StopPreview("Selection changed. Start the new preview when ready."); start.IsEnabled = windows.SelectedItem is WindowTarget; };
        check.Tick += (_, _) =>
        {
            if (target is null || !PreviewWindowNative.Matches(target)) StopPreview("The selected window closed or became unavailable. Use Find windows to reconnect, then review and start the new window.");
            else SampleProcess();
        };
        surface.SizeChanged += (_, _) => ScheduleLayout();
        LayoutUpdated += (_, _) => ScheduleLayout();
        IsVisibleChanged += (_, _) => { if (!IsVisible) StopPreview("Preview stopped while the pane was hidden."); };
        owner.StateChanged += OwnerStateChanged;
        Loaded += (_, _) => { owner.StateChanged -= OwnerStateChanged; owner.StateChanged += OwnerStateChanged; };
        Unloaded += (_, _) => { owner.StateChanged -= OwnerStateChanged; ClearTarget(); };
    }

    internal void ClearTarget()
    {
        StopPreview("Session changed. Choose an application for this chat.");
        windows.ItemsSource = null;
        selectedExe = null;
        start.IsEnabled = false;
    }

    private void OwnerStateChanged(object? sender, EventArgs e)
    {
        if (owner.WindowState == WindowState.Minimized) StopPreview("Preview stopped while Vantage was minimized.");
    }

    private void ChooseApplication()
    {
        StopPreview("Preview stopped.");
        var picker = new OpenFileDialog { Title = "Choose a trusted local test application", Filter = "Applications (*.exe)|*.exe", CheckFileExists = true };
        if (picker.ShowDialog(owner) != true) return;
        if (!PreviewWindowNative.IsAllowedExecutable(picker.FileName))
        { selectedExe = null; windows.ItemsSource = null; start.IsEnabled = false; status.Text = "This application is unavailable for preview. Choose a local test application outside Windows system folders."; return; }
        selectedExe = Path.GetFullPath(picker.FileName);
        FindWindows();
    }

    private void FindWindows()
    {
        StopPreview("Preview stopped.");
        if (selectedExe is null) { status.Text = "Choose a trusted application first."; return; }
        var matches = PreviewWindowNative.FindTargets(selectedExe);
        windows.ItemsSource = matches;
        windows.SelectedIndex = -1;
        start.IsEnabled = false;
        status.Text = matches.Count == 0 ? "No eligible window found. Start the application and try again." :
            $"{matches.Count} eligible window(s). Select one, then start the preview.";
    }

    private void StartPreview()
    {
        StopPreview("Preview stopped.");
        if (windows.SelectedItem is not WindowTarget candidate || !PreviewWindowNative.Matches(candidate))
        { status.Text = "The selected window is no longer available. Find windows again."; return; }
        var destination = new WindowInteropHelper(owner).Handle;
        if (destination == IntPtr.Zero || PreviewWindowNative.DwmRegisterThumbnail(destination, candidate.Handle, out thumbnail) != 0)
        { thumbnail = IntPtr.Zero; status.Text = "Windows could not create a live preview of this window."; return; }
        target = candidate; stop.IsEnabled = handoff.IsEnabled = true; start.IsEnabled = false;
        status.Text = "Live local preview. Input stays with the original window. Nothing is recorded.";
        SampleProcess(); check.Start(); UpdateThumbnail();
    }

    private void SampleProcess()
    {
        if (target is null) return;
        try
        {
            using var process = Process.GetProcessById(target.ProcessId);
            if (process.StartTime.ToUniversalTime() != target.StartedUtc) { ClearTarget(); return; }
            samples.Add(new(DateTimeOffset.UtcNow, Environment.TickCount64,process.TotalProcessorTime,process.WorkingSet64));
            if (samples.Count > 32) samples.RemoveAt(0);
            UpdateMetrics();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            samples.Clear(); attach.IsEnabled = false; metrics.Text = "Process metrics unavailable.";
        }
    }

    private void UpdateMetrics()
    {
        attach.IsEnabled = false;
        if (samples.Count < 2) { metrics.Text = samples.Count == 0 ? "" : "Measuring selected process…"; return; }
        int seconds = interval.SelectedIndex switch { 0 => 10, 1 => 30, _ => 60 };
        var last = samples[^1];
        var subset = samples.Where(s => last.Tick - s.Tick <= seconds * 1000).ToArray();
        var first = subset[0];
        var ms = last.Tick - first.Tick;
        if (ms < 1) { metrics.Text = "Waiting for another sample."; return; }
        double percent = (last.Cpu - first.Cpu).TotalMilliseconds * 100 / ms / Environment.ProcessorCount;
        metrics.Text = $"Selected local process only · {first.At:u} to {last.At:u} · {subset.Length} samples\n" +
            $"Mean CPU {percent:N1}% across logical processors · peak sampled working set {subset.Max(s => s.Ram)/1048576d:N1} MiB · frame time and response latency unknown";
        attach.IsEnabled = true;
    }

    internal bool IsCurrentReport(string report) =>
        target is not null && thumbnail != IntPtr.Zero && IsVisible && owner.WindowState != WindowState.Minimized &&
        PreviewWindowNative.Matches(target) && attach.IsEnabled && metrics.Text == report;

    private void OpenTarget()
    {
        if (target is null || !PreviewWindowNative.Matches(target)) { StopPreview("The selected window is no longer available."); return; }
        if (!PreviewWindowNative.SetForegroundWindow(target.Handle))
            status.Text = "Windows did not activate the selected window. Open it from the taskbar.";
    }

    private void StopPreview(string message)
    {
        check.Stop(); samples.Clear(); UpdateMetrics();
        if (thumbnail != IntPtr.Zero) { PreviewWindowNative.DwmUnregisterThumbnail(thumbnail); thumbnail = IntPtr.Zero; }
        target = null; stop.IsEnabled = handoff.IsEnabled = false;
        start.IsEnabled = windows.SelectedItem is WindowTarget;
        status.Text = message;
    }

    private void ScheduleLayout()
    {
        if (thumbnail == IntPtr.Zero || layoutPending) return;
        layoutPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => { layoutPending = false; UpdateThumbnail(); }));
    }

    private void UpdateThumbnail()
    {
        if (thumbnail == IntPtr.Zero) return;
        if (!IsVisible || !surface.IsVisible || owner.WindowState == WindowState.Minimized || surface.ActualWidth < 1 || surface.ActualHeight < 1)
        { PreviewWindowNative.SetVisible(thumbnail, false); return; }
        try
        {
            var origin = surface.TranslatePoint(new Point(), owner);
            var bounds = new Rect(origin, new Size(surface.ActualWidth, surface.ActualHeight));
            // Never draw outside the visible part of the pane or the containing window.
            for (DependencyObject? node = surface; node is Visual visual && node != owner; node = VisualTreeHelper.GetParent(node))
                if (node is FrameworkElement element && (element.ClipToBounds || element is ScrollViewer))
                    bounds.Intersect(new Rect(element.TranslatePoint(new Point(), owner), new Size(element.ActualWidth, element.ActualHeight)));
            bounds.Intersect(new Rect(0, 0, owner.ActualWidth, owner.ActualHeight));
            if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1) { PreviewWindowNative.SetVisible(thumbnail, false); return; }
            var source = PresentationSource.FromVisual(owner);
            if (source?.CompositionTarget is null) { PreviewWindowNative.SetVisible(thumbnail, false); return; }
            var matrix = source.CompositionTarget.TransformToDevice;
            var topLeft = matrix.Transform(bounds.TopLeft); var bottomRight = matrix.Transform(bounds.BottomRight);
            if (!PreviewWindowNative.SetBounds(thumbnail, (int)topLeft.X, (int)topLeft.Y, (int)bottomRight.X, (int)bottomRight.Y))
                StopPreview("Windows could not update the preview.");
        }
        catch (InvalidOperationException) { PreviewWindowNative.SetVisible(thumbnail, false); }
    }
}

internal sealed record WindowTarget(IntPtr Handle, int ProcessId, DateTime StartedUtc, string Executable, string Label);

internal static class PreviewWindowNative
{
    private static readonly HashSet<string> BlockedNames = new(StringComparer.OrdinalIgnoreCase)
    { "explorer", "chrome", "msedge", "firefox", "brave", "opera", "1password", "keepass", "keepassxc", "bitwarden", "credentialui", "logonui", "taskmgr", "cmd", "powershell", "pwsh", "windowsterminal", "codexcontrolcenter.app" };
    private static readonly string[] SensitiveTitles = ["password", "passphrase", "sign in", "sign-in", "log in", "login", "credential", "authentication", "security key", "private key"];

    internal static bool IsAllowedExecutable(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            var system = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return MainWindow.IsSafeLocalFile(path) && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith(system, StringComparison.OrdinalIgnoreCase) && !BlockedNames.Contains(Path.GetFileNameWithoutExtension(path));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    internal static List<WindowTarget> FindTargets(string executable)
    {
        var targets = new List<WindowTarget>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || GetWindowTextLength(handle) <= 0) return true;
            GetWindowThreadProcessId(handle, out var id);
            if (id == 0 || id == Environment.ProcessId) return true;
            try
            {
                using var process = Process.GetProcessById((int)id);
                if (process.SessionId != Process.GetCurrentProcess().SessionId) return true;
                var path = process.MainModule?.FileName;
                if (path is null || !string.Equals(path, executable, StringComparison.OrdinalIgnoreCase) || !IsAllowedExecutable(path)) return true;
                var title = Title(handle);
                if (Sensitive(title) || !PermittedAffinity(handle)) return true;
                targets.Add(new WindowTarget(handle, (int)id, process.StartTime.ToUniversalTime(), path, title));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { }
            return true;
        }, IntPtr.Zero);
        return targets;
    }

    internal static bool Matches(WindowTarget target)
    {
        if (!IsWindow(target.Handle) || !IsWindowVisible(target.Handle) || Sensitive(Title(target.Handle)) || !PermittedAffinity(target.Handle)) return false;
        GetWindowThreadProcessId(target.Handle, out var id);
        if (id != target.ProcessId) return false;
        try
        {
            using var process = Process.GetProcessById(target.ProcessId);
            return process.SessionId == Process.GetCurrentProcess().SessionId && process.StartTime.ToUniversalTime() == target.StartedUtc &&
                string.Equals(process.MainModule?.FileName, target.Executable, StringComparison.OrdinalIgnoreCase) && IsAllowedExecutable(target.Executable);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { return false; }
    }

    private static bool Sensitive(string title) => string.IsNullOrWhiteSpace(title) || SensitiveTitles.Any(term => title.Contains(term, StringComparison.OrdinalIgnoreCase));
    private static bool PermittedAffinity(IntPtr window) => GetWindowDisplayAffinity(window, out var affinity) && affinity == 0;
    private static string Title(IntPtr window) { var buffer = new StringBuilder(512); GetWindowText(window, buffer, buffer.Capacity); return buffer.ToString(); }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct ThumbnailProperties
    {
        public uint Flags; public NativeRect Destination, Source; public byte Opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool Visible;
        [MarshalAs(UnmanagedType.Bool)] public bool ClientOnly;
    }
    internal static bool SetBounds(IntPtr thumbnail, int left, int top, int right, int bottom)
    {
        var p = new ThumbnailProperties { Flags = 0x1 | 0x8 | 0x10, Destination = new NativeRect { Left = left, Top = top, Right = right, Bottom = bottom }, Visible = true, ClientOnly = true };
        return DwmUpdateThumbnailProperties(thumbnail, ref p) == 0;
    }
    internal static void SetVisible(IntPtr thumbnail, bool visible) { var p = new ThumbnailProperties { Flags = 0x8, Visible = visible }; DwmUpdateThumbnailProperties(thumbnail, ref p); }
    private delegate bool EnumWindowsCallback(IntPtr handle, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr handle);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr handle, out uint affinity);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("dwmapi.dll")] internal static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
    [DllImport("dwmapi.dll")] internal static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref ThumbnailProperties properties);
}
