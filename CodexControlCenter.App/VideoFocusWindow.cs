using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

internal sealed class VideoFocusWindow : Window
{
    private readonly string path;
    private readonly VideoFocusSelection? previous;
    private readonly Func<string, BitmapSource, bool> attachFrame;
    private readonly MediaElement media = new() { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, Stretch = Stretch.Uniform };
    private readonly Slider position = new();
    private readonly Canvas interval = new() { Height = 26, Margin = new Thickness(0,2,0,5), IsEnabled = false };
    private readonly Border band = new() { Height = 6 };
    private readonly Border marker = new() { Width = 2, Height = 24, IsHitTestVisible = false };
    private readonly Thumb left = new(), right = new();
    private double from, to;
    private readonly TextBox timestamp = new() { Width = 105, ToolTip = "Time in seconds" };
    private readonly TextBox note = new() { MaxLength = 500, MinWidth = 170, ToolTip = "Optional interval note" };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button save = new() { Content = "Save reference", IsEnabled = false };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private double duration;
    private FocusRegion[] boxes = [];
    private int pixelWidth, pixelHeight;
    private readonly TextBox fps = new() { Width = 64, ToolTip = "Enter the source frame rate. Seeking is approximate for variable-rate video." };
    private readonly System.IO.FileInfo original;
    private string? originalHash;
    private bool updating, playing, capturing, saving;
    internal VideoFocusSelection? Result { get; private set; }

    internal VideoFocusWindow(Window owner, string path, VideoFocusSelection? previous, Func<string, BitmapSource, bool> attachFrame)
    {
        Owner = owner; this.path = path; this.previous = previous; this.attachFrame = attachFrame;
        original = new System.IO.FileInfo(path);
        original.Refresh();
        Title = System.IO.Path.GetFileName(path); ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(SystemParameters.WorkArea.Width, Math.Max(700, owner.ActualWidth - 36));
        Height = Math.Min(SystemParameters.WorkArea.Height, Math.Max(550, owner.ActualHeight - 36));
        MinWidth = 560; MinHeight = 460;
        var root = new DockPanel { Margin = new Thickness(10) };
        var bottom = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        var buttons = new WrapPanel();
        void Button(string label, Action action)
        {
            var b = new Button { Content = label, Margin = new Thickness(0, 2, 4, 2) };
            b.Click += (_, _) => action(); buttons.Children.Add(b);
        }
        Button("Play / pause", () => { if (playing) media.Pause(); else media.Play(); playing = !playing; });
        buttons.Children.Add(new TextBlock { Text = " FPS ", VerticalAlignment = VerticalAlignment.Center });
        buttons.Children.Add(fps);
        void Step(int direction)
        {
            if (double.TryParse(fps.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var rate) && rate is >= 1 and <= 1000)
                Seek(media.Position.TotalSeconds + direction / rate);
            else status.Text = "Enter the source frame rate (1–1000 FPS). The renderer seeks approximately.";
        }
        Button("− frame", () => Step(-1));
        Button("+ frame", () => Step(1));
        buttons.Children.Add(timestamp);
        Button("Go to seconds", () => { if (double.TryParse(timestamp.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) && double.IsFinite(t)) Seek(t); else status.Text = "Enter a valid time in seconds."; });
        Button("Select current time", () => { if (duration > 0) SelectRange(media.Position.TotalSeconds,media.Position.TotalSeconds); });
        Button("Edit range boxes", async () => await CaptureFrameAsync(true));
        Button("Attach still", async () => await CaptureFrameAsync(false));
        Button("Full range", () => { SelectRange(0,duration); });
        PreviewKeyDown += (_,e) => { if (e.Key == System.Windows.Input.Key.Escape) Close(); };
        media.MediaEnded += (_,_) => Seek(0);
        bottom.Children.Add(buttons);
        void Timeline(string label, Slider slider)
        {
            bottom.Children.Add(new TextBlock { Text = label });
            slider.Minimum = 0; slider.IsEnabled = false;
            slider.SetResourceReference(Slider.ForegroundProperty, "Accent");
            System.Windows.Automation.AutomationProperties.SetName(slider, label);
            bottom.Children.Add(slider);
        }
        Timeline("PLAYHEAD", position);
        bottom.Children.Add(new TextBlock { Text = "FOCUS RANGE   ·   Drag either end or use the arrow keys" });
        interval.SetResourceReference(BackgroundProperty,"Canvas");
        band.SetResourceReference(BackgroundProperty,"Accent");
        marker.SetResourceReference(BackgroundProperty,"Phosphor");
        interval.Children.Add(band);
        interval.Children.Add(marker);
        ConfigureHandle(left,true);
        ConfigureHandle(right,false);
        interval.SizeChanged += (_,_) => DrawRange();
        bottom.Children.Add(interval);
        System.Windows.Automation.AutomationProperties.SetName(timestamp,"Playhead in seconds");
        System.Windows.Automation.AutomationProperties.SetName(note,"Video focus note");
        System.Windows.Automation.AutomationProperties.SetName(fps,"Source frames per second");
        var row = new WrapPanel();
        row.Children.Add(new TextBlock { Text = "NOTE  ", VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(note); row.Children.Add(save);
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(4, 0, 0, 0) };
        cancel.Click += (_, _) => Close(); row.Children.Add(cancel); bottom.Children.Add(row);
        bottom.Children.Add(status);
        root.Children.Add(new Border { Child = media, Background = Brushes.Black });
        WorkbenchDialogChrome.SetContent(this, root);
        media.MediaOpened += (_, _) => Opened();
        media.MediaFailed += (_, _) => { status.Text = "Windows could not open this video or its codec. No reference was saved."; save.IsEnabled = false; };
        position.ValueChanged += (_, _) => { if (!updating) Seek(position.Value); };
        timer.Tick += (_, _) => { if (playing && duration > 0) UpdatePosition(); };
        save.Click += async (_, _) => await SaveAsync();
        Loaded += async (_, _) =>
        {
            try
            {
                status.Text = "Checking video…";
                if (!MainWindow.IsSafeLocalFile(path) || !original.Exists ||
                    previous is not null && (original.Length != previous.Length || original.LastWriteTimeUtc != previous.LastWriteUtc))
                    throw new System.IO.IOException("The video changed or is unavailable. Attach it again.");
                var hash = await Task.Run(() => VideoFocusSelection.Fingerprint(path, original.Length, original.LastWriteTimeUtc));
                if (!IsVisible) return;
                if (previous?.ContentHash is { } prior && !string.Equals(hash, prior, StringComparison.OrdinalIgnoreCase))
                    throw new System.IO.IOException("The video changed or is unavailable. Attach it again.");
                originalHash = hash;
                media.Source = new Uri(path); media.Play(); timer.Start();
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
            { if (IsVisible) status.Text = ex.Message; }
        };
        Closed += (_, _) => { timer.Stop(); media.Close(); };
    }

    private void Opened()
    {
        media.Pause(); playing = false;
        if (!media.NaturalDuration.HasTimeSpan || media.NaturalDuration.TimeSpan.TotalSeconds <= 0)
        { status.Text = "This video has no usable duration."; return; }
        duration = media.NaturalDuration.TimeSpan.TotalSeconds;
        boxes = previous?.Regions ?? [];
        pixelWidth = previous?.PixelWidth ?? 0; pixelHeight = previous?.PixelHeight ?? 0;
        updating = true;
        position.Maximum = duration; interval.IsEnabled = position.IsEnabled = true;
        SelectRange(previous?.StartSeconds ?? 0, previous?.EndSeconds ?? duration);
        note.Text = previous?.Note ?? "";
        updating = false; save.IsEnabled = true; UpdatePosition(); UpdateStatus();
    }

    private const double HandleWidth = 15;
    private double Span => Math.Max(1,interval.ActualWidth-2*HandleWidth);
    private void ConfigureHandle(Thumb handle, bool first)
    {
        handle.Width = HandleWidth;
        handle.Height = 24;
        handle.Focusable = true;
        handle.Cursor = Cursors.SizeWE;
        handle.SetResourceReference(BackgroundProperty,"Warning");
        handle.SetResourceReference(BorderBrushProperty,"Warning");
        System.Windows.Automation.AutomationProperties.SetName(handle,first ? "Range start" : "Range end");
        interval.Children.Add(handle);
        void Adjust(double value)
        {
            if (first) SelectRange(Math.Min(value,to),to);
            else SelectRange(from,Math.Max(value,from));
        }
        handle.DragDelta += (_,e) => Adjust((first ? from : to) + e.HorizontalChange / Span * duration);
        handle.KeyDown += (_,e) =>
        {
            double step = double.TryParse(fps.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var rate) &&
                rate is >= 1 and <= 1000 ? 1/rate : .1;
            if (e.Key == Key.Home) Adjust(0);
            else if (e.Key == Key.End) Adjust(duration);
            else if (e.Key == Key.Left || e.Key == Key.Right) Adjust((first ? from : to) + (e.Key == Key.Left ? -step : step));
            else return;
            e.Handled = true;
        };
    }

    private void SelectRange(double startSeconds, double endSeconds)
    {
        from = Math.Clamp(startSeconds,0,duration);
        to = Math.Clamp(endSeconds,from,duration);
        left.ToolTip = $"From {from:0.###} s";
        right.ToolTip = $"To {to:0.###} s";
        DrawRange();
        UpdateStatus();
    }

    private void DrawRange()
    {
        if (duration <= 0) return;
        double a = Span*from/duration, b = Span*to/duration;
        Canvas.SetLeft(left,a);
        Canvas.SetLeft(right,b+HandleWidth);
        Canvas.SetLeft(band,a+HandleWidth);
        Canvas.SetTop(band,9);
        band.Width = Math.Max(0,b-a);
        Canvas.SetLeft(marker,HandleWidth + Span*position.Value/duration - 1);
    }

    private void Seek(double seconds)
    {
        if (duration <= 0) return;
        media.Pause(); playing = false;
        media.Position = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, duration));
        UpdatePosition();
    }

    private void UpdatePosition()
    {
        updating = true; position.Value = Math.Clamp(media.Position.TotalSeconds, 0, duration);
        if (!timestamp.IsKeyboardFocusWithin) timestamp.Text = position.Value.ToString("0.###", CultureInfo.InvariantCulture);
        DrawRange();
        updating = false;
    }

    private void UpdateStatus() => status.Text = duration <= 0 ? "Opening video…" :
        $"{boxes.Length} static boxes · Range {from:0.###}–{to:0.###} s of {duration:0.###} s. The video is not transmitted. A still must be attached separately and reviewed.";

    private async Task<bool> OriginalUnchangedAsync()
    {
        if (originalHash is null || !MainWindow.IsSafeLocalFile(path)) return false;
        var hash = await Task.Run(() => VideoFocusSelection.Fingerprint(path, original.Length, original.LastWriteTimeUtc));
        return string.Equals(hash, originalHash, StringComparison.OrdinalIgnoreCase) && MainWindow.IsSafeLocalFile(path);
    }

    private async Task SaveAsync()
    {
        if (saving || capturing) return;
        saving = true;
        save.IsEnabled = false;
        try
        {
            status.Text = "Checking video…";
            if (!await OriginalUnchangedAsync())
                throw new System.IO.IOException("The video changed or is unavailable. Attach it again.");
            if (!IsVisible) return;
            var selection = new VideoFocusSelection(path, original.Length, original.LastWriteTimeUtc, duration, from, to, note.Text, pixelWidth, pixelHeight, boxes, originalHash);
            _ = selection.Describe();
            Result = selection;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        { status.Text = ex.Message; }
        finally { saving = false; if (IsVisible) save.IsEnabled = true; }
    }

    private async Task CaptureFrameAsync(bool editBoxes)
    {
        if (capturing || saving || duration <= 0 || !MainWindow.IsSafeLocalFile(path)) return;
        media.Pause(); playing = false;
        capturing = true;
        var requested = media.Position;
        var player = new MediaPlayer { Volume = 0 };
        try
        {
            status.Text = "Preparing still…";
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            player.MediaOpened += (_, _) => opened.TrySetResult(true);
            player.MediaFailed += (_, _) => opened.TrySetResult(false);
            player.Open(new Uri(path)); player.Play();
            if (await Task.WhenAny(opened.Task, Task.Delay(5000)) != opened.Task || !await opened.Task)
            { status.Text = "Windows could not open this video for still extraction."; return; }
            player.Position = requested; player.Pause();
            // WPF decodes the sought image asynchronously. The preview below requires explicit review.
            await Task.Delay(800);
            if (!IsVisible) return;
            var w = player.NaturalVideoWidth;
            var h = player.NaturalVideoHeight;
            if (w <= 0 || h <= 0 || (long)w * h > ConversationPreview.MaxPixels)
            { status.Text = "This video frame has unsupported dimensions."; return; }
            var drawing = new DrawingVisual();
            using (var dc = drawing.RenderOpen())
                dc.DrawVideo(player, new Rect(0, 0, w, h));
            var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            var pixels = new byte[w * h * 4]; bitmap.CopyPixels(pixels, w * 4, 0);
            if (!Enumerable.Range(0, w * h).Any(i => pixels[i * 4 + 3] > 0 &&
                (pixels[i * 4] > 4 || pixels[i * 4 + 1] > 4 || pixels[i * 4 + 2] > 4)))
            { status.Text = "The video renderer returned a blank frame. Try another time or codec."; return; }
            if (!await OriginalUnchangedAsync() || !IsVisible)
            { status.Text = "Video changed during review. Attach it again."; return; }
            bitmap.Freeze();
            if (editBoxes)
            {
                if (boxes.Length > 0 && (w != pixelWidth || h != pixelHeight))
                { status.Text = "Frame dimensions changed. Attach the video again."; return; }
                var regionEditor = new ImageFocusWindow(this, "Static boxes for the selected interval",bitmap,boxes);
                if (regionEditor.ShowDialog() == true)
                {
                    boxes = regionEditor.Result;
                    pixelWidth = w; pixelHeight = h;
                }
                UpdateStatus();
                return;
            }
            var check = new ImageFocusWindow(this, "Review captured still", bitmap);
            check.ShowDialog();
            if (!WorkbenchDialogChrome.Confirm(this, "Attach captured still", "Attach the displayed still as an image? Verify it shows the intended moment. Video seeking may be approximate.", "Attach still")) return;
            if (!await OriginalUnchangedAsync() || !IsVisible)
            { status.Text = "Video changed during review. Attach it again."; return; }
            status.Text = attachFrame($"{System.IO.Path.GetFileName(path)} near {requested.TotalSeconds:0.###} s.png", bitmap)
                ? "Still attached as an image. Open its thumbnail to add spatial focus regions."
                : "The still could not be attached. Check the chat and attachment limit.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.IO.IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        { status.Text = "The video renderer could not capture this frame."; }
        finally { player.Close(); capturing = false; }
    }
}
