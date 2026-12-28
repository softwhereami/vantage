using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;

namespace CodexControlCenter.App;

/// <summary>Local measurements. No background polling occurs while this panel is hidden.</summary>
public sealed class HardwarePanel : UserControl
{
    private static readonly List<WeakReference<WebView2>> WebViews = [];
    internal static void TrackWebView(WebView2 view)
    {
        WebViews.RemoveAll(item => !item.TryGetTarget(out var current) || ReferenceEquals(current,view));
        WebViews.Add(new(view));
    }

    // Called only on the UI thread while the focused instruments are visible.
    internal static HashSet<int> WebViewProcessIds()
    {
        var ids = new HashSet<int>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        WebViews.RemoveAll(item => !item.TryGetTarget(out _));
        foreach (var weak in WebViews)
        {
            try
            {
                if (!weak.TryGetTarget(out var view) || view.CoreWebView2 is not { } web) continue;
                var environment = web.Environment;
                if (!folders.Add(environment.UserDataFolder)) continue;
                foreach (var info in environment.GetProcessInfos()) ids.Add(checked((int)info.ProcessId));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ExternalException or NotSupportedException or ArgumentException or OverflowException) { }
        }
        return ids;
    }

    private readonly StackPanel _content = new();
    private readonly DispatcherTimer _timer = new();
    private readonly Queue<(DateTimeOffset Time, double? Cpu, double? Ram, double? Gpu, double? AppGpu, double? Down, double? Up)> _history = new();
    private HardwareSampler? _sampler;
    private bool _focused;
    private bool _busy;
    private int _generation;
    private int _historySeconds = 60, _processRows = 5;
    private bool _cpu = true, _ram = true, _gpu = true, _network = true, _processes = true, _graphs = true;

    public HardwarePanel()
    {
        SetResourceReference(FontFamilyProperty, "TechFont");
        FontSize = 12;
        var scroll = new ScrollViewer
        {
            Content = _content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Content = scroll;
        _timer.Interval = TimeSpan.FromSeconds(2);
        _timer.Tick += async (_, _) => await SampleAsync();
        Loaded += (_, _) => UpdateSampling();
        Unloaded += (_, _) => StopSampling();
        IsVisibleChanged += (_, _) => UpdateSampling();
        Draw(null);
    }

    public void Configure(int intervalMs, int historySeconds, bool cpu, bool ram, bool gpu,
        bool network, bool processes, int processRows, bool graphs, bool focused = false)
    {
        if (_focused != focused) { StopSampling(); _focused = focused; }
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(intervalMs, 500, 30000));
        _historySeconds = Math.Clamp(historySeconds, 10, 600);
        _cpu = cpu;
        _ram = ram;
        _gpu = gpu;
        _network = network;
        _processes = processes;
        _processRows = Math.Clamp(processRows, 1, 15);
        _graphs = graphs;
        while (_history.Count > 0 && (DateTimeOffset.UtcNow - _history.Peek().Time).TotalSeconds > _historySeconds)
            _history.Dequeue();
        Draw(_last);
        UpdateSampling();
    }

    private HardwareSnapshot? _last;

    private void UpdateSampling()
    {
        if (!IsLoaded || !IsVisible || !(_cpu || _ram || _gpu || _network || _processes))
        {
            StopSampling();
            return;
        }
        if (_sampler is null) _sampler = new HardwareSampler();
        if (!_timer.IsEnabled) _timer.Start();
        _ = SampleAsync();
    }

    private void StopSampling()
    {
        _timer.Stop();
        _generation++;
        var retired = _sampler;
        _sampler = null;
        _last = null;
        _history.Clear();
        if (retired is not null) _ = Task.Run(retired.Dispose);
    }

    private async Task SampleAsync()
    {
        if (_busy || _sampler is not { } sampler || !IsVisible) return;
        _busy = true;
        int generation = _generation;
        var cpu = _cpu;
        var ram = _ram;
        var gpu = _gpu;
        var network = _network;
        var focused = _focused;
        var processes = _processes || focused;
        try
        {
            var browserIds = focused ? WebViewProcessIds() : null;
            var snapshot = await Task.Run(() => sampler.Sample(cpu && !focused, ram, gpu, network && !focused, processes, focused,browserIds));
            if (generation != _generation || !IsVisible) return;
            _last = snapshot;
            _history.Enqueue((snapshot.Time, snapshot.Cpu, snapshot.RamPercent, snapshot.Gpu, snapshot.AppGpu, snapshot.Down, snapshot.Up));
            while (_history.Count > 1 && (snapshot.Time - _history.Peek().Time).TotalSeconds > _historySeconds)
                _history.Dequeue();
            Draw(snapshot);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or NetworkInformationException or ExternalException)
        {
            if (generation == _generation) Draw(null);
        }
        finally { _busy = false; }
    }

    private TextBlock Label(string text, string resource = "Muted", int size = 11)
    {
        var element = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
        element.SetResourceReference(TextBlock.ForegroundProperty, resource);
        return element;
    }

    private void Draw(HardwareSnapshot? sample)
    {
        _content.Children.Clear();
        _content.Children.Add(Heading(_focused ? "FOCUSED PROCESSES" : "SYSTEM", sample is null ? "WAITING" : sample.Time.LocalDateTime.ToString("HH:mm:ss")));
        if (_cpu)
            AddMetric("CPU", sample?.Cpu is double cpu ? $"{cpu:0.0}%" : "--", "TOTAL UTILIZATION",
                _history.Select(x => x.Cpu), 100, "Accent");
        if (_ram)
        {
            var capacity = sample?.MemoryTotal is ulong total && sample.MemoryUsed is ulong used
                ? $"{used / 1073741824d:0.0} / {total / 1073741824d:0.0} GiB" : "UNAVAILABLE";
            AddMetric("MEMORY", sample?.RamPercent is double ram ? $"{ram:0.0}%" : "--", capacity,
                _history.Select(x => x.Ram), 100, "Accent");
        }
        if (_gpu)
        {
            static string Percent(double? value) => value is double v ? $"{v:0.0}%" : "--";
            _content.Children.Add(Heading("GPU", "BUSIEST ENGINE"));
            var app = Row("VANTAGE", Percent(sample?.AppGpu), "Accent");
            ToolTipService.SetToolTip(app, "This Vantage process only. Separate WebView and Codex processes are excluded.");
            _content.Children.Add(app);
            _content.Children.Add(Row("SYSTEM", Percent(sample?.Gpu), "Warning"));
            AddTrace(_history.Select(x => x.AppGpu), 100, "Accent", _history.Select(x => x.Gpu));
        }
        if (_network && !_focused)
        {
            var down = sample?.Down is double d ? FormatRate(d) : "--";
            var up = sample?.Up is double u ? FormatRate(u) : "--";
            var all = _history.Select(x => x.Down).Concat(_history.Select(x => x.Up)).Where(x => x.HasValue).Select(x => x!.Value).ToArray();
            var scale = all.Length == 0 ? 1 : Math.Max(1, all.Max());
            AddMetric("NETWORK", $"↓ {down}", $"↑ {up}  ·  ALL ACTIVE INTERFACES",
                _history.Select(x => x.Down), scale, "Accent", _history.Select(x => x.Up));
        }
        if (_processes)
        {
            _content.Children.Add(Heading("TOP PROCESSES", "CPU / RAM"));
            if (sample?.Processes is not { Count: > 0 } list)
                _content.Children.Add(Row("Waiting for process data", "--", "Muted"));
            else
                foreach (var process in list.Take(_processRows))
                    _content.Children.Add(Row(process.Name, $"{(process.Cpu is double value ? value.ToString("0.0", CultureInfo.InvariantCulture) + "%" : "--")}  {process.Memory / 1048576d:0}M", "Ink"));
        }
        if (!(_cpu || _ram || _gpu || _network || _processes))
            _content.Children.Add(Label("All instruments disabled", "Muted", 12));
    }

    private Border Heading(string title, string right)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = Label(title, "Phosphor", 12);
        left.FontWeight = FontWeights.SemiBold;
        var value = Label(right, "Muted", 10);
        Grid.SetColumn(value, 1);
        grid.Children.Add(left);
        grid.Children.Add(value);
        var border = new Border { Child = grid, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(0, 5, 0, 2) };
        border.SetResourceReference(Border.BorderBrushProperty, "FrameLine");
        return border;
    }

    private UIElement Row(string name, string value, string color)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = Label(name, color, 11);
        left.ToolTip = name;
        var right = Label(value, "Phosphor", 11);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private void AddMetric(string title, string value, string detail, IEnumerable<double?> values,
        double scale, string brush, IEnumerable<double?>? second = null)
    {
        _content.Children.Add(Heading(title, value));
        var description = Label(detail, "Muted", 10);
        description.Margin = new Thickness(0, 1, 0, 3);
        _content.Children.Add(description);
        AddTrace(values, scale, brush, second);
    }

    private void AddTrace(IEnumerable<double?> values, double scale, string brush, IEnumerable<double?>? second)
    {
        if (!_graphs) return;
        var chart = new InstrumentTrace(values.ToArray(), second?.ToArray(), _history.Select(x => x.Time).ToArray(), _historySeconds, scale, brush) { Height = 42, Margin = new Thickness(0, 1, 0, 5) };
        chart.ToolTip = $"{_historySeconds}s maximum history · gaps mean no reading";
        _content.Children.Add(chart);
    }

    private static string FormatRate(double rate) => rate >= 1048576 ? $"{rate / 1048576:0.0} MiB/s" :
        rate >= 1024 ? $"{rate / 1024:0.0} KiB/s" : $"{rate:0} B/s";
}

internal sealed class InstrumentTrace(double?[] first, double?[]? second, DateTimeOffset[] times, int historySeconds, double scale, string color) : FrameworkElement
{
    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (ActualWidth <= 1 || ActualHeight <= 1) return;
        var line = new Pen((Brush)FindResource("Line"), 1);
        for (var i = 0; i <= 4; i++)
        {
            var x = i * ActualWidth / 4;
            drawing.DrawLine(line, new Point(x, 0), new Point(x, ActualHeight));
        }
        for (var i = 0; i <= 2; i++)
        {
            var y = i * ActualHeight / 2;
            drawing.DrawLine(line, new Point(0, y), new Point(ActualWidth, y));
        }
        Plot(first, color);
        if (second is not null) Plot(second, "Warning");

        void Plot(double?[] values, string key)
        {
            if (values.Length < 2 || values.Length != times.Length) return;
            var pen = new Pen((Brush)FindResource(key), 1.3);
            for (var i = 1; i < values.Length; i++)
            {
                if (values[i - 1] is not double a || values[i] is not double b) continue;
                var latest = times[^1];
                var x1 = (1 - Math.Clamp((latest - times[i - 1]).TotalSeconds / historySeconds, 0, 1)) * ActualWidth;
                var x2 = (1 - Math.Clamp((latest - times[i]).TotalSeconds / historySeconds, 0, 1)) * ActualWidth;
                var y1 = (1 - Math.Clamp(a / Math.Max(1, scale), 0, 1)) * (ActualHeight - 2) + 1;
                var y2 = (1 - Math.Clamp(b / Math.Max(1, scale), 0, 1)) * (ActualHeight - 2) + 1;
                drawing.DrawLine(pen, new Point(x1, y1), new Point(x2, y2));
            }
        }
    }
}

internal sealed record HardwareProcess(string Name, double? Cpu, long Memory);
internal sealed record HardwareSnapshot(DateTimeOffset Time, double? Cpu, double? RamPercent, ulong? MemoryTotal,
    ulong? MemoryUsed, double? Gpu, double? AppGpu, double? Down, double? Up, IReadOnlyList<HardwareProcess> Processes);

internal sealed class HardwareSampler : IDisposable
{
    private readonly object _sync = new();
    private (ulong Idle, ulong Kernel, ulong User)? _lastCpu;
    private (long Tick, Dictionary<string, (long Down, long Up)> Counters)? _lastNetwork;
    private (long Tick, Dictionary<int, (long Start, TimeSpan Time)> Counters)? _lastProcesses;
    private IntPtr _gpuQuery, _gpuCounter;
    private bool _gpuAttempted, _disposed;

    internal static (ulong Total, ulong Used)? PhysicalMemory()
    {
        var state = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref state) && state.TotalPhysical > 0
            ? (state.TotalPhysical, state.TotalPhysical - Math.Min(state.AvailablePhysical, state.TotalPhysical)) : null;
    }

    public HardwareSnapshot Sample(bool cpu, bool ram, bool gpu, bool network, bool processes, bool focused = false,IReadOnlySet<int>? browserIds = null)
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HardwareSampler));
            double? cpuValue = null, memoryPercent = null, down = null, up = null;
            ulong? memoryTotal = null, memoryUsed = null;
            var tick = Stopwatch.GetTimestamp();
            if (cpu && GetSystemTimes(out var idle, out var kernel, out var user))
            {
                if (_lastCpu is { } previous && kernel >= previous.Kernel && user >= previous.User && idle >= previous.Idle)
                {
                    var total = (kernel - previous.Kernel) + (user - previous.User);
                    if (total > 0) cpuValue = Math.Clamp((1d - (idle - previous.Idle) / (double)total) * 100, 0, 100);
                }
                _lastCpu = (idle, kernel, user);
            }
            if (ram && PhysicalMemory() is { } memory)
            {
                memoryTotal = memory.Total;
                memoryUsed = memory.Used;
                memoryPercent = memoryUsed * 100d / memoryTotal;
            }
            if (network)
            {
                var current = new Dictionary<string, (long Down, long Up)>();
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    try
                    {
                        var stats = nic.GetIPStatistics();
                        current[nic.Id] = (stats.BytesReceived, stats.BytesSent);
                    }
                    catch (NetworkInformationException) { }
                }
                if (_lastNetwork is { } previous)
                {
                    var seconds = (tick - previous.Tick) / (double)Stopwatch.Frequency;
                    if (seconds > 0)
                    {
                        down = up = 0;
                        foreach (var (key, value) in current)
                        {
                            if (!previous.Counters.TryGetValue(key, out var before)) continue;
                            down += Math.Max(0, value.Down - before.Down) / seconds;
                            up += Math.Max(0, value.Up - before.Up) / seconds;
                        }
                    }
                }
                _lastNetwork = (tick, current);
            }
            var rows = new List<HardwareProcess>();
            if (processes)
            {
                var current = new Dictionary<int, (long Start, TimeSpan Time)>();
                using var self = Process.GetCurrentProcess();
                foreach (var process in Process.GetProcesses())
                {
                    using (process)
                    {
                        try
                        {
                            var id = process.Id;
                            if (id == 0) continue;
                            if (focused && (process.SessionId != self.SessionId ||
                                (id != self.Id && !process.ProcessName.Equals("codex",StringComparison.OrdinalIgnoreCase) &&
                                !(browserIds?.Contains(id) == true && process.ProcessName.Equals("msedgewebview2",StringComparison.OrdinalIgnoreCase))))) continue;
                            var start = process.StartTime.ToUniversalTime().Ticks;
                            var time = process.TotalProcessorTime;
                            current[id] = (start, time);
                            double? percent = null;
                            if (_lastProcesses is { } previous && previous.Counters.TryGetValue(id, out var before) && before.Start == start)
                            {
                                var seconds = (tick - previous.Tick) / (double)Stopwatch.Frequency;
                                if (seconds > 0) percent = Math.Clamp((time - before.Time).TotalSeconds / seconds / Environment.ProcessorCount * 100, 0, 100);
                            }
                            rows.Add(new HardwareProcess(process.ProcessName, percent, process.WorkingSet64));
                        }
                        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException) { }
                    }
                }
                _lastProcesses = (tick, current);
            }
            if (focused)
            {
                cpuValue = rows.Any(r => r.Cpu.HasValue) ? rows.Sum(r => r.Cpu ?? 0) : null;
                memoryUsed = (ulong)rows.Sum(r => r.Memory);
                memoryPercent = memoryTotal is > 0 ? 100d * memoryUsed / memoryTotal : null;
            }
            var (gpuValue, appGpuValue) = gpu ? ReadGpu() : default;
            return new HardwareSnapshot(DateTimeOffset.UtcNow, cpuValue, memoryPercent, memoryTotal, memoryUsed, gpuValue, appGpuValue, down, up,
                rows.OrderByDescending(x => x.Cpu ?? -1).ThenByDescending(x => x.Memory).Take(15).ToArray());
        }
    }

    // PDH exposes per-process GPU engine counters. Aggregate processes sharing the same engine,
    // then display the busiest engine to avoid presenting a sum across independent engines as GPU utilization.
    private (double? SystemPeak, double? AppPeak) ReadGpu()
    {
        if (!_gpuAttempted)
        {
            _gpuAttempted = true;
            if (PdhOpenQuery(null, IntPtr.Zero, out _gpuQuery) != 0) return default;
            if (PdhAddEnglishCounter(_gpuQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _gpuCounter) != 0)
            {
                PdhCloseQuery(_gpuQuery);
                _gpuQuery = IntPtr.Zero;
                return default;
            }
        }
        if (_gpuQuery == IntPtr.Zero || PdhCollectQueryData(_gpuQuery) != 0) return default;
        uint size = 0, count = 0;
        PdhGetFormattedCounterArray(_gpuCounter, 0x00000200, ref size, ref count, IntPtr.Zero);
        if (size == 0 || size > 16_000_000) return default;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(_gpuCounter, 0x00000200, ref size, ref count, buffer) != 0) return default;
            var groups = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var own = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var prefix = $"pid_{Environment.ProcessId}_";
            var stride = Marshal.SizeOf<CounterItem>();
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(IntPtr.Add(buffer, (int)i * stride));
                if (item.Status is not (0 or 1) || !double.IsFinite(item.Value)) continue;
                var name = Marshal.PtrToStringUni(item.Name);
                if (string.IsNullOrWhiteSpace(name)) continue;
                var marker = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
                var engine = marker >= 0 ? name[marker..] : name;
                var usage = Math.Max(0, item.Value);
                groups[engine] = groups.GetValueOrDefault(engine) + usage;
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    own[engine] = own.GetValueOrDefault(engine) + usage;
            }
            static double? Peak(Dictionary<string, double> engines) =>
                engines.Count == 0 ? null : Math.Min(100, engines.Values.Max());
            return (Peak(groups), Peak(own));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_gpuQuery != IntPtr.Zero) PdhCloseQuery(_gpuQuery);
            _gpuQuery = _gpuCounter = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem { public IntPtr Name; public uint Status; public double Value; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus state);
    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, ref uint count, IntPtr items);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
