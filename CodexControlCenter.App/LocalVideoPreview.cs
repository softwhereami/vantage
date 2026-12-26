using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexControlCenter.App;

internal sealed class LocalVideoPreview : DockPanel
{
    private readonly Func<string> source;
    private readonly Action<string?> report;
    private readonly Button play = new() { Content = "Play", MinWidth = 66 };
    private readonly Button stop = new() { Content = "Stop", IsEnabled = false, Margin = new Thickness(5, 0, 0, 0) };
    private readonly MediaElement media = new()
    {
        LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, Stretch = Stretch.Uniform
    };
    private bool playing;

    internal LocalVideoPreview(Func<string> source, Action<string?> report)
    {
        this.source = source;
        this.report = report;
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
        controls.Children.Add(play);
        controls.Children.Add(stop);
        SetDock(controls, Dock.Bottom);
        Children.Add(controls);
        Children.Add(new Border { Background = Brushes.Black, Child = media });
        play.Click += (_, _) => TogglePlayback();
        stop.Click += (_, _) => Close();
        media.MediaEnded += (_, _) => Close();
        media.MediaFailed += (_, _) =>
        {
            if (media.Source is null) return;
            Close();
            report("Windows could not play this video. Check the file and its codec.");
        };
        Unloaded += (_, _) => Close();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Close(); };
    }

    internal void TogglePlayback()
    {
        if (playing)
        {
            media.Pause();
            playing = false;
            play.Content = "Play";
            return;
        }
        try
        {
            if (media.Source is null)
            {
                var path = source();
                if (!MainWindow.IsSafeLocalFile(path)) throw new IOException("This video is unavailable as a local file.");
                media.Source = new Uri(path);
            }
            media.Play();
            playing = true;
            play.Content = "Pause";
            stop.IsEnabled = true;
            report(null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Close();
            report(error.Message);
        }
    }

    internal void Close()
    {
        media.Close();
        media.Source = null;
        playing = false;
        play.Content = "Play";
        stop.IsEnabled = false;
    }
}
