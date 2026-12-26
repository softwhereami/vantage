using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

internal sealed class UsagePane : UserControl
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly MainViewModel _model;
    private readonly StackPanel _sections = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _refresh = new() { Content = "REFRESH", Padding = new Thickness(7, 3, 7, 3), MinHeight = 25 };

    public UsagePane(MainViewModel model)
    {
        _model = model;
        var title = Label("LIMITS", strong: true);
        title.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        AutomationProperties.SetName(_refresh, "Refresh account limits");
        _refresh.SetResourceReference(StyleProperty, "QuietButton");
        var heading = Line(title, _refresh);
        var panel = new StackPanel { Margin = new Thickness(7, 4, 7, 7) };
        panel.Children.Add(heading);
        panel.Children.Add(_status);
        panel.Children.Add(_sections);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        _status.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        _refresh.Click += async (_, _) =>
        {
            _refresh.IsEnabled = false;
            try { await _model.RefreshAccountLimitsAsync(); }
            finally { _refresh.IsEnabled = true; }
        };
        PropertyChangedEventManager.AddHandler(model, OnUsageChanged, "");
        _clock.Tick += (_, _) => Draw();
        Loaded += (_, _) => _clock.Start();
        Unloaded += (_, _) => _clock.Stop();
        Draw();
    }

    private void OnUsageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.RecordedUsage) or nameof(MainViewModel.AccountUsage)
            or nameof(MainViewModel.AccountLimits)) Draw();
    }

    private bool _tokenDetails = true;

    internal void ShowTokenDetails(bool visible)
    {
        _tokenDetails = visible;
        Draw();
    }

    private void Draw()
    {
        var recorded = _model.RecordedUsage;
        var account = _model.AccountUsage;
        _status.Text = _model.AccountLimits.StartsWith("Account limits unavailable", StringComparison.Ordinal) ? _model.AccountLimits : "";
        _status.Visibility = _status.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _sections.Children.Clear();

        _sections.Children.Add(SectionHeader("CONTEXT WINDOW", ""));
        AddContext(recorded);
        _sections.Children.Add(SectionHeader(account is null ? "RECORDED LIMITS" : "ACCOUNT LIMITS", "% LEFT"));
        if ((account?.ObservedAt ?? recorded?.ObservedAt) is { } at)
            _sections.Children.Add(Label($"AS OF {at.LocalDateTime:dd MMM HH:mm}", muted: true));
        AddWindow("5-HOUR", account is null ? recorded?.FiveHour : account.FiveHour);
        AddWindow("WEEKLY", account is null ? recorded?.Weekly : account.Weekly);
        if (!_tokenDetails) return;
        _sections.Children.Add(SectionHeader("TOKEN COUNTS", "REPORTED"));
        AddTokens(recorded);
    }

    private void AddWindow(string name, RateWindow? window)
    {
        if (window is null || !double.IsFinite(window.UsedPercent))
        {
            var unavailable = Line(Label(name, strong: true), Label("UNAVAILABLE", muted: true));
            unavailable.Margin = new Thickness(0, 5, 0, 7);
            _sections.Children.Add(unavailable);
            return;
        }

        var left = Math.Clamp(100 - window.UsedPercent, 0, 100);
        var heading = Line(Label(name, strong: true), Label($"{left:0.#}% LEFT", strong: true));
        heading.Margin = new Thickness(0, 5, 0, 0);
        _sections.Children.Add(heading);
        _sections.Children.Add(Meter($"{name} limit remaining", left));
        if (window.ResetsAt is { } time)
        {
            var remaining = time - DateTimeOffset.Now;
            var status = remaining <= TimeSpan.Zero ? "Reset time passed · refresh for current limits"
                : $"RESET {time.LocalDateTime:dd MMM HH:mm} · {FormatRemaining(remaining)}";
            var reset = Label(status, muted: true);
            reset.ToolTip = time.LocalDateTime.ToString("F");
            reset.Margin = new Thickness(0, 0, 0, 6);
            _sections.Children.Add(reset);
        }
    }

    private static string FormatRemaining(TimeSpan remaining)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
        var days = minutes / 1440;
        var hours = minutes % 1440 / 60;
        var mins = minutes % 60;
        return days > 0 ? $"{days}d {hours}h" : hours > 0 ? $"{hours}h {mins}m" : $"{mins}m";
    }

    private void AddContext(UsageSnapshot? recorded)
    {
        double? fraction = null;
        if (recorded?.ContextWindowTokens is > 0 and var limit && recorded.LastContextTokens is >= 0 and var used)
            fraction = (double)used / limit;

        var scope = ContextScope(fraction);
        scope.Margin = new Thickness(0, 4, 0, 0);
        _sections.Children.Add(new Viewbox { Child = scope, StretchDirection = StretchDirection.DownOnly });
        var details = recorded?.ContextWindowTokens is > 0 and var size
            ? recorded.LastContextTokens is >= 0 and var usedTokens ? $"{usedTokens:N0} / {size:N0} TOKENS USED" : $"{size:N0} TOKEN WINDOW"
            : "CONTEXT DATA UNAVAILABLE";
        var detailText = Label(details, muted: true);
        detailText.HorizontalAlignment = HorizontalAlignment.Center;
        detailText.TextAlignment = TextAlignment.Center;
        detailText.Margin = new Thickness(0, 1, 0, 7);
        _sections.Children.Add(detailText);
    }

    private static Grid ContextScope(double? used)
    {
        const double size = 190;
        const double c = size / 2;
        const double outer = 80;
        var scope = new Grid { Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center,
            ClipToBounds = true };
        if (!SystemParameters.HighContrast) scope.SetResourceReference(Panel.BackgroundProperty, "CoordinateGrid");
        var canvas = new Canvas { Width = size, Height = size, IsHitTestVisible = false };
        scope.Children.Add(canvas);

        // The dial uses a 270-degree scale, with tick positions derived from the displayed percentage.
        var track = new System.Windows.Shapes.Path { Data = Arc(c, c, 69, 0, 1), StrokeThickness = 2 };
        track.SetResourceReference(Shape.StrokeProperty, "Line");
        canvas.Children.Add(track);
        if (used is > 0)
        {
            var active = new System.Windows.Shapes.Path { Data = Arc(c, c, 69, 0, Math.Min(used.Value, 1)), StrokeThickness = 5 };
            active.SetResourceReference(Shape.StrokeProperty, used >= .90 ? "Warning" : "Accent");
            canvas.Children.Add(active);
            var pointer = Polar(c, c, 69, Math.Min(used.Value, 1));
            var marker = new Rectangle { Width = 7, Height = 7 };
            marker.SetResourceReference(Shape.FillProperty, "Ink");
            Canvas.SetLeft(marker, pointer.X - 3.5);
            Canvas.SetTop(marker, pointer.Y - 3.5);
            canvas.Children.Add(marker);
        }
        var inner = new Ellipse { Width = 112, Height = 112, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 9, 3 } };
        inner.SetResourceReference(Shape.StrokeProperty, "Line");
        Canvas.SetLeft(inner, c - 56);
        Canvas.SetTop(inner, c - 56);
        canvas.Children.Add(inner);
        for (var i = 0; i <= 40; i++)
        {
            var value = i / 40d;
            var start = Polar(c, c, i % 10 == 0 ? outer - 7 : outer - 3, value);
            var end = Polar(c, c, outer, value);
            var tick = new System.Windows.Shapes.Line { X1 = start.X, Y1 = start.Y, X2 = end.X, Y2 = end.Y,
                StrokeThickness = i % 10 == 0 ? 1.3 : .7 };
            tick.SetResourceReference(Shape.StrokeProperty, "Muted");
            canvas.Children.Add(tick);
        }
        foreach (var (value, label) in new[] { (0d, "0"), (.25, "25"), (.5, "50"), (.75, "75"), (1d, "100") })
        {
            var position = Polar(c, c, 91, value);
            var mark = Label(label, muted: true);
            mark.FontSize = 10;
            mark.Width = 25;
            mark.TextAlignment = TextAlignment.Center;
            Canvas.SetLeft(mark, position.X - 12.5);
            Canvas.SetTop(mark, position.Y - 6);
            canvas.Children.Add(mark);
        }
        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var percentage = Label(used is null ? "--" : $"{used:P0}", strong: true);
        percentage.FontSize = 30;
        percentage.TextAlignment = TextAlignment.Center;
        percentage.SetResourceReference(TextBlock.ForegroundProperty, used >= .90 ? "Warning" : "Accent");
        center.Children.Add(percentage);
        var caption = Label(used is null ? "UNAVAILABLE" : "USED", muted: true);
        caption.FontSize = 11;
        caption.TextAlignment = TextAlignment.Center;
        center.Children.Add(caption);
        scope.Children.Add(center);
        var description = used is null ? "Context used unavailable" : $"{used:P1} of context used";
        scope.ToolTip = description;
        AutomationProperties.SetName(scope, description);
        return scope;
    }

    private static Point Polar(double x, double y, double radius, double value)
    {
        var angle = (135 + value * 270) * Math.PI / 180;
        return new Point(x + radius * Math.Cos(angle), y + radius * Math.Sin(angle));
    }

    private static Geometry Arc(double x, double y, double radius, double start, double end)
    {
        var figure = new PathFigure { StartPoint = Polar(x, y, radius, start), IsClosed = false };
        figure.Segments.Add(new ArcSegment(Polar(x, y, radius, end), new Size(radius, radius), 0,
            end - start > 2d / 3d, SweepDirection.Clockwise, true));
        return new PathGeometry(new[] { figure });
    }

    private void AddTokens(UsageSnapshot? recorded)
    {
        var counts = new (string Label, long? Value)[]
        {
            ("INPUT", recorded?.InputTokens), ("CACHED", recorded?.CachedInputTokens),
            ("OUTPUT", recorded?.OutputTokens), ("REASONING", recorded?.ReasoningTokens),
            ("TOTAL", recorded?.TotalReportedTokens)
        };
        var reported = counts.Where(count => count.Value.HasValue).ToArray();
        if (reported.Length == 0) _sections.Children.Add(Label("UNAVAILABLE", muted: true));
        foreach (var count in reported)
        {
            var total = count.Label == "TOTAL";
            var row = Line(Label(count.Label, strong: total, muted: !total), Label($"{count.Value:N0}", strong: total));
            row.Margin = new Thickness(0, 5, 0, 0);
            _sections.Children.Add(row);
        }
    }

    private static Border SectionHeader(string title, string caption)
    {
        var heading = Line(Label(title, strong: true), Label(caption, muted: true));
        var border = new Border { Child = heading, BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 0, 0, 4), Margin = new Thickness(0, 10, 0, 2) };
        border.SetResourceReference(Border.BorderBrushProperty, "Line");
        return border;
    }

    private static Grid Line(UIElement label, UIElement value)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(value, 1);
        row.Children.Add(label);
        row.Children.Add(value);
        return row;
    }

    private static ProgressBar Meter(string label, double left)
    {
        var meter = new ProgressBar { Maximum = 100, Value = Math.Clamp(left, 0, 100), Height = 9,
            Margin = new Thickness(0, 5, 0, 4), Focusable = false };
        meter.SetResourceReference(StyleProperty, "UsageMeter");
        if (left <= 10) meter.SetResourceReference(ProgressBar.ForegroundProperty, "Warning");
        AutomationProperties.SetName(meter, label);
        return meter;
    }

    private static TextBlock Label(string text, bool strong = false, bool muted = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal };
        block.SetResourceReference(TextBlock.FontFamilyProperty, "TechFont");
        block.SetResourceReference(TextBlock.ForegroundProperty, muted ? "Muted" : "Ink");
        return block;
    }
}

