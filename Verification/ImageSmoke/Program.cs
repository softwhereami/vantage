using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexControlCenter.App;
using CodexControlCenter.Core;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        var app = new Application();
        app.Resources["Ink"] = Brushes.Black;
        app.Resources["Muted"] = Brushes.Gray;
        app.Resources["Accent"] = Brushes.Blue;
        var path = Path.Combine(AppContext.BaseDirectory, "generated fixture.png");
        using (var stream = File.Create(path))
        {
            var pixels = Enumerable.Repeat((byte)210, 700 * 500 * 3).ToArray();
            var source = BitmapSource.Create(700, 500, 96, 96, PixelFormats.Rgb24, null, pixels, 700 * 3);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(source));
            png.Save(stream);
        }
        string? opened = null;
        string? revealed = null;
        var requests = 0;
        var message = new ConversationMessageBody
        {
            BodyText = "![synthetic image](<generated%20fixture.png>)\n\n![missing image](missing.png)\n\n![remote](https://example.invalid/fixture.png)",
            OpenLocalFile = (file, _) => opened = file,
            RevealLocalFile = file => revealed = file,
            ResolveImage = file => { requests++; return file == "generated fixture.png" ? path : null; }
        };
        var panel = new StackPanel { Children = { new Border { Height = 1600 }, message } };
        var scroll = new ScrollViewer { Name = "TranscriptScroll", Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var window = new Window { Width = 650, Height = 520, Content = scroll, ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        try
        {
            window.Show();
            Pump();
            var cards = message.Document.Blocks.OfType<Paragraph>()
                .SelectMany(p => p.Inlines.OfType<InlineUIContainer>()).Select(inline => (Button)inline.Child).ToArray();
            Check(cards.Length == 2 && requests == 0, "Offscreen thumbnails are deferred and remote URLs are not queued");
            // A document can be removed before WPF dispatches Unloaded.
            Exception? crash = null;
            app.DispatcherUnhandledException += (_, e) => { crash = e.Exception; e.Handled = true; };
            scroll.Content = null;
            Check(cards[0].IsLoaded && !scroll.IsAncestorOf(cards[0]), "Detached before Unloaded");
            cards[0].GetType().GetMethod("TryLoad", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cards[0], null);
            Pump();
            Check(crash is null && requests == 0, "Stale viewport ignored: " + crash?.Message);
            scroll.Content = panel;
            Pump();
            scroll.ScrollToEnd();
            for (var attempt = 0; attempt < 80 && cards[0].Content is not Image; attempt++)
            {
                Pump();
                Thread.Sleep(15);
            }
            Check(cards[0].Content is Image { Source: BitmapSource { PixelWidth: 480 } }, "Local image is decoded at thumbnail size");
            Check(cards[1].Content is TextBlock missing && missing.Text.Contains("unavailable locally"), "Missing attachment shows a placeholder");
            cards[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((MenuItem)cards[0].ContextMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(opened == "generated fixture.png" && revealed == opened, "Open and Explorer actions resolve the same decoded path");
            VerifyVault(app, path);
            VerifyLargeGraph();
        }
        finally
        {
            window.Close();
            File.Delete(path);
        }
    }

    private static void VerifyLargeGraph()
    {
        var graph = new VaultGraphView();
        var entries = new List<VaultEntry> { VaultWorkspace.Root };
        for (var branch = 0; branch < 100; branch++)
        {
            var name = $"domain{branch:000}";
            entries.Add(new(name, name, true));
            for (var file = 0; file < 50; file++) entries.Add(new($"{name}/note{file:000}.md", $"note{file:000}", false));
        }
        var timer = System.Diagnostics.Stopwatch.StartNew();
        graph.SetGraph(entries);
        timer.Stop();
        Console.WriteLine($"PASS Graph layout for {entries.Count} synthetic nodes in {timer.ElapsedMilliseconds} ms");
        var window = new Window { Width = 1050, Height = 640, Content = graph, ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        try { window.Show(); Pump(); graph.SetSelection("domain001/note001.md"); Pump(); }
        finally { window.Close(); }
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void VerifyVault(Application app, string image)
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/CodexControlCenter.App;component/WorkbenchTheme.xaml")
        });
        var folder = Directory.CreateTempSubdirectory("ccc-vault-preview-");
        try
        {
            File.Copy(image, Path.Combine(folder.FullName, "cover.png"));
            File.WriteAllText(Path.Combine(folder.FullName, "note.markdown"), "# Vault fixture\n\n![Cover](cover.png)");
            File.WriteAllText(Path.Combine(folder.FullName, "movie.mp4"), "non-playing fixture");
            Directory.CreateDirectory(Path.Combine(folder.FullName, "01_RAW"));
            Directory.CreateDirectory(Path.Combine(folder.FullName, "02_WIKI"));
            var lessons = Directory.CreateDirectory(Path.Combine(folder.FullName,"03_VAULT"));
            var raw = Path.Combine(folder.FullName, "01_RAW", "source.md");
            File.WriteAllText(raw, "Original evidence");
            var vault = (VaultPane)Activator.CreateInstance(typeof(VaultPane), BindingFlags.Instance | BindingFlags.NonPublic,
                null, [new VaultWorkspace(folder.FullName)], null)!;
            var events = new System.Collections.ObjectModel.ObservableCollection<ActivityEvent>();
            vault.BindActivity(events);
            vault.ActivityRecorded += (title,detail) => events.Insert(0,new(Guid.NewGuid().ToString(),"test","Vault",title,detail,DateTimeOffset.Now,null,"Vantage"));
            var window = new Window { Width = 1050, Height = 640, Content = vault, ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            try
            {
                window.Show();
                vault.OpenFromQuickFind("note.markdown");
                Pump();
                var markdown = (ConversationMessageBody)vault.FindName("MarkdownPreview");
                var source = (TextBox)vault.FindName("Preview");
                Check(markdown.IsVisible && markdown.Document.Blocks.Count > 0 && !source.IsVisible, "Vault Markdown opens in the rendered reader");
                ((Button)vault.FindName("MarkdownModeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(source.IsVisible && source.Text.StartsWith("# Vault fixture"), "Vault source toggle exposes the original Markdown");
                vault.OpenFromQuickFind("cover.png");
                var media = (ContentControl)vault.FindName("MediaPreview");
                for (var attempt = 0; attempt < 80 && media.Content is not Button { Content: Image }; attempt++)
                {
                    Pump();
                    Thread.Sleep(15);
                }
                Check(media.Content is Button { Content: Image }, "A Vault image loads in the reader");
                vault.OpenFromQuickFind("movie.mp4");
                Pump();
                var video = (DockPanel)media.Content;
                var player = (MediaElement)((Border)video.Children[1]).Child;
                Check(player.Source is null, "The Vault video player is idle until Play");
                vault.OpenFromQuickFind("note.markdown");
                Check(media.Content is null && player.Source is null, "Changing selection clears the Vault media player");
                for (var attempt = 0; attempt < 100 && ((TextBlock)vault.FindName("GraphInfo")).Text.StartsWith("Reading"); attempt++) { Pump(); Thread.Sleep(10); }
                vault.OpenFromQuickFind("01_RAW/source.md");
                var prepare = typeof(VaultPane).GetMethod("PrepareLearningDraft", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var save = typeof(VaultPane).GetMethod("SaveEdit", BindingFlags.Instance | BindingFlags.NonPublic)!;
                prepare.Invoke(vault, [vault, new RoutedEventArgs()]);
                for (var attempt = 0; attempt < 100 && source.IsReadOnly; attempt++) { Pump(); Thread.Sleep(10); }
                Check(!source.IsReadOnly && source.Text.Contains("../01_RAW/source.md"), "Sourced draft opens in the editor");
                source.Text = source.Text.Replace("Describe the finding here", "Reviewed finding");
                File.WriteAllText(raw, "Changed evidence");
                save.Invoke(vault, [vault, new RoutedEventArgs()]);
                Check(!source.IsReadOnly && ((TextBlock)vault.FindName("Status")).Text.Contains("source changed"), "Changed evidence blocks draft save");
                File.WriteAllText(raw, "Original evidence");
                save.Invoke(vault, [vault, new RoutedEventArgs()]);
                Check(Directory.GetFiles(Path.Combine(folder.FullName, "02_WIKI"), "*.md").Length == 1, "Reviewed draft saves once when its source is unchanged");
                Pump();
                var ledger = (ListBox)vault.FindName("VaultActivityList");
                var filter = (TextBox)vault.FindName("LedgerFilter");
                filter.Text = "Optimize";
                var evidence = ledger.Items.OfType<VaultLedgerEntry>().Single();
                Check(evidence.Layer=="WIKI" && evidence.Evidence.Contains("Source · 01_RAW/source.md"),
                    "Ledger links the saved WIKI note to its RAW evidence");
                var wiki = Directory.GetFiles(Path.Combine(folder.FullName,"02_WIKI"),"*.md").Single();
                var wikiText = File.ReadAllText(wiki);
                var scan = typeof(VaultPane).GetField("overviewScan",BindingFlags.Instance|BindingFlags.NonPublic)!;
                for (int i=0;i<150 && scan.GetValue(vault)!=null;i++) { Pump(); Thread.Sleep(10); }
                vault.OpenFromQuickFind(evidence.RelativePath!); Pump();
                prepare.Invoke(vault,[vault,new RoutedEventArgs()]);
                for (int i=0;i<150 && source.IsReadOnly;i++) { Pump(); Thread.Sleep(10); }
                var confirm = (CheckBox)vault.FindName("ConfirmLesson");
                Check(!source.IsReadOnly && confirm.IsVisible && source.Text.Contains("../01_RAW/source.md") && source.Text.Contains("../02_WIKI/"),
                    "Lesson draft retains both WIKI and RAW references");
                source.Text = source.Text.Replace("Describe the finding here","Fixture lesson");
                save.Invoke(vault,[vault,new RoutedEventArgs()]);
                Check(lessons.GetFiles("*.md").Length==0 && !source.IsReadOnly,"Unverified lesson cannot be saved");
                confirm.IsChecked = true;
                var complete = source.Text;
                source.Text = complete.Replace("../01_RAW/source.md","missing.md");
                Check(confirm.IsChecked == false,"Editing invalidates lesson confirmation");
                confirm.IsChecked = true;
                save.Invoke(vault,[vault,new RoutedEventArgs()]);
                Check(lessons.GetFiles("*.md").Length==0 && ((TextBlock)vault.FindName("Status")).Text.Contains("links"),
                    "Missing evidence blocks promotion despite confirmation");
                source.Text = complete;
                confirm.IsChecked = true;
                save.Invoke(vault,[vault,new RoutedEventArgs()]);
                Pump();
                filter.Text = "Learn";
                Check(lessons.GetFiles("*.md").Length==1 && File.ReadAllText(raw)=="Original evidence" &&
                    File.ReadAllText(wiki)==wikiText && ledger.Items.OfType<VaultLedgerEntry>().Any(x =>
                    x.Operation=="Learn" && x.Layer=="VAULT" && x.Evidence.Contains("Source · 01_RAW/source.md") &&
                    x.Evidence.Contains("Source · 02_WIKI/")), "Reviewed lesson preserves sources and records both links");
                var paused = (CheckBox)vault.FindName("PauseVaultActivity");
                paused.IsChecked = true;
                var previous = source.Text;
                events.Insert(0,new("read","test","FileRead","Read",raw+"\nprivate source body",DateTimeOffset.Now,"turn"));
                Pump();
                filter.Clear();
                Check(ledger.Items.OfType<VaultLedgerEntry>().All(e => e.Operation!="Read"), "Paused ledger freezes without navigating");
                paused.IsChecked = false; Pump();
                Check(ledger.Items.OfType<VaultLedgerEntry>().Any(e=>e.Operation=="Read" && e.Detail=="01_RAW/source.md") &&
                    previous == source.Text, "Resume shows a scoped read without changing the reader");
                paused.IsChecked = true;
                vault.ResetActivityScope();
                Check(ledger.Items.Count==0, "Session change clears paused Vault activity");
            }
            finally { window.Close(); }
        }
        finally
        {
            Directory.Delete(folder.FullName, recursive: true);
        }
    }

    private static void Check(bool passed, string label)
    {
        if (!passed) throw new InvalidOperationException(label);
        Console.WriteLine($"PASS {label}");
    }
}

