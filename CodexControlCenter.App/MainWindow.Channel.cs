using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private readonly DispatcherTimer _channelClock = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset? _displayedTurn;

    private void InitializeChannelClock()
    {
        if (SystemParameters.HighContrast)
        {
            ClockGrid.Background = ScopeGrid.Background = null;
        }
        _viewModel.ChatEvents.CollectionChanged += (_, _) => QueueScopeUpdate();
        ActivityScope.IsVisibleChanged += (_, _) =>
        {
            if (ActivityScope.IsVisible) QueueScopeUpdate();
        };
        _channelClock.Tick += (_, _) =>
        {
            UpdateChannelClock();
            if (ClockPulse.IsVisible && CanAnimate && Options.Transitions && !Options.GpuSaver)
                ClockPulse.BeginAnimation(OpacityProperty, new DoubleAnimation(.5, 1, TimeSpan.FromMilliseconds(380))
                    { FillBehavior = FillBehavior.Stop });
        };
        Closed += (_, _) => _channelClock.Stop();
        IsVisibleChanged += (_, _) => UpdateChannelClock();
        StateChanged += (_, _) => UpdateChannelClock();
    }

    private bool _scopeQueued;

    private void QueueScopeUpdate()
    {
        if (_scopeQueued) return;
        _scopeQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _scopeQueued = false;
            UpdateScope();
        }, DispatcherPriority.Background);
    }

    private void ScopeSizeChanged(object sender, SizeChangedEventArgs e) => QueueScopeUpdate();

    private void UpdateScope()
    {
        var events = _viewModel.ChatEvents;
        ScopeBlank.Visibility = events.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (events.Count == 0)
        {
            ActivityScope.Visibility = Visibility.Collapsed;
            return;
        }
        ActivityScope.Visibility = Visibility.Visible;
        if (!ActivityScope.IsVisible) return;
        const int minutes = 30;
        var interval = Math.Clamp(Options.EventMinutes, 1, 10);
        var bins = new int[minutes];
        var last = events.Max(entry => entry.Timestamp);
        foreach (var entry in events)
        {
            var age = (int)((last - entry.Timestamp).TotalMinutes / interval);
            if (age < minutes) bins[minutes - 1 - age]++;
        }
        var peak = bins.Max();
        var points = new PointCollection(minutes);
        for (var i = 0; i < bins.Length; i++)
            points.Add(new Point(i * PlotArea.ActualWidth / (minutes - 1),
                PlotArea.ActualHeight * (1 - bins[i] / (double)peak)));
        ScopePlot.Points = points;
        ScopeTotal.Text = bins.Sum().ToString("N0");
        ScopeStart.Text = last.AddMinutes(-minutes * interval).LocalDateTime.ToString("HH:mm");
        ScopeEnd.Text = last.LocalDateTime.ToString("HH:mm");
        ScopeScale.Text = $"{interval} MIN";
        ActivityScope.ToolTip = $"Loaded transcript events per {interval} min through {last.LocalDateTime:g} · peak {peak} per {interval} min";
    }

    private void UpdateChannelClock()
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            _channelClock.Stop();
            ChannelElapsed.Visibility = Visibility.Collapsed;
            return;
        }
        if (!_channelClock.IsEnabled) _channelClock.Start();
        var local = Options.UtcPrimary ? DateTimeOffset.UtcNow : DateTimeOffset.Now;
        TimeLabel.Text = Options.UtcPrimary ? "UNIVERSAL TIME" : "LOCAL TIME";
        UtcTime.Text = Options.UtcPrimary ? $"LOCAL {DateTimeOffset.Now:HH:mm:ss}" : $"UTC {DateTimeOffset.UtcNow:HH:mm:ss}";
        LocalClock.Text = local.ToString(Options.Seconds ? "HH:mm:ss" : "HH:mm");
        LocalZone.Text = local.ToString("'UTC'zzz");
        LocalDay.Text = local.ToString("ddd").ToUpperInvariant();
        LocalDate.Text = local.ToString("dd MMM yyyy").ToUpperInvariant();
        if (_viewModel.SelectedTurnObservedAt is not { } observed)
        {
            ChannelElapsed.Visibility = Visibility.Collapsed;
            return;
        }
        if (_displayedTurn != observed && _preferences.AmbientMotion &&
            CanAnimate)
            ChannelSignal.BeginAnimation(OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(340))
                { FillBehavior = FillBehavior.Stop });
        _displayedTurn = observed;
        var elapsed = DateTimeOffset.UtcNow - observed;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        ChannelElapsed.Text = $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
        ChannelElapsed.Visibility = Visibility.Visible;
    }
}
