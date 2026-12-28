using System.IO;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;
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
            VerifyVaultMergeReview();
            VerifyOrbits();
            VerifyStarfield();
            VerifyCameraBudget();
            VerifyLargeGraph();
        }
        finally
        {
            window.Close();
            File.Delete(path);
        }
    }

    private static void VerifyCameraBudget()
    {
        var accept = typeof(VaultGraphView).GetMethod("TakeCameraFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (int limit in new[] { 30, 60, 72, 90, 120, 144 })
        {
            var graph = new VaultGraphView();
            graph.Resources["GpuSaver"] = limit == 30;
            if (limit != 90) graph.Resources["VaultCameraFps"] = limit == 30 ? 144 : limit;
            bool Frame(double seconds) => (bool)accept.Invoke(graph, [TimeSpan.FromSeconds(seconds)])!;
            int frames = Enumerable.Range(0, 1000).Count(i => Frame(i / 1000d));
            Check(frames == limit, $"Camera honors the {limit} FPS limit with high-frequency mouse input");
            Check(Frame(5) && !Frame(5.001), $"Camera skips missed frames after a stall at {limit} FPS");
        }
    }

    private static void VerifyStarfield()
    {
        var project = typeof(VaultGraphView).GetMethod("ProjectStar", BindingFlags.NonPublic | BindingFlags.Static)!;
        Point? At(Vector3 star, float yaw = 0, float pan = 0, double distance = 3.5) =>
            (Point?)project.Invoke(null, [star, Matrix4x4.CreateRotationY(yaw), new Vector3(pan, 0, 0),
                distance, 800d, new Size(800, 600)]);
        Vector3 near = new(0, 0, -100), far = new(0, 0, -400);
        Check(At(near) == new Point(400, 300) && At(-near) is null,
            "Star projection rejects points behind the camera");
        Check(At(near, pan: 1)!.Value.X < At(far, pan: 1)!.Value.X && At(far, pan: 1)!.Value.X < 400,
            "Near stars shift more than distant stars during a pan");
        var offAxis = new Vector3(15, 0, -200);
        Check((At(offAxis, (float)Math.Tau)!.Value - At(offAxis)!.Value).Length < .001 &&
            (At(near, MathF.PI - .0001f) is null && At(near, -MathF.PI + .0001f) is null) &&
            (At(-near, MathF.PI)!.Value - At(-near, -MathF.PI)!.Value).Length < .001,
            "Full rotations and the yaw boundary preserve the starfield");
        Check(Math.Abs(At(offAxis, distance: .05)!.Value.X - At(offAxis)!.Value.X) < 2,
            "Zooming from the overview into a branch keeps distant stars stable");
    }

    private static void VerifyOrbits()
    {
        var graph = new VaultGraphView();
        graph.SetGraph([VaultWorkspace.Root, new("A/B/n.md", "n", false), new("A/B", "B", true), new("A", "A", true)]);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var positions = (Dictionary<string, System.Numerics.Vector3>)typeof(VaultGraphView)
            .GetField("positions", flags)!.GetValue(graph)!;
        var planet = positions["A"];
        var moon = positions["A/B"] - planet;
        var note = positions["A/B/n.md"] - positions["A/B"];
        typeof(VaultGraphView).GetMethod("PositionAt", flags)!.Invoke(graph, [10d]);
        Check(positions[""] == System.Numerics.Vector3.Zero && planet != positions["A"] &&
            Math.Abs(positions["A"].Length() - planet.Length()) < .001, "Branch moves around a fixed Vault sun");
        var moved = positions["A/B"] - positions["A"];
        Check(moon != moved && Math.Abs(moved.Length() - moon.Length()) < .001 &&
            Math.Abs((positions["A/B/n.md"] - positions["A/B"]).Length() - note.Length()) < .001,
            "Nested folders and notes stay on their own parent rings");

        var sample = new List<VaultEntry> { VaultWorkspace.Root };
        var categories = Enumerable.Range(0, 6).Select(i => $"category{i}").ToArray();
        foreach (var category in categories)
        {
            sample.Add(new(category, category, true));
            for (int i = 0; i < 3; i++)
            {
                var folder = $"{category}/group{i}";
                sample.Add(new(folder, folder, true));
                for (int n = 0; n < (i == 0 ? 24 : 5); n++)
                    sample.Add(new($"{folder}/{n}.md", $"note{n}", false));
            }
        }
        graph.SetGraph(sample);
        Check(categories.Select(path => MathF.Round(positions[path].Length())).Distinct().Count() == categories.Length,
            "Every main category has a dedicated orbit beyond four categories");
        var files = sample.Where(item => !item.IsFolder).ToArray();
        float minimum = float.MaxValue;
        for (int t = 0; t < 240; t += 5)
        {
            typeof(VaultGraphView).GetMethod("PositionAt", flags)!.Invoke(graph, [(double)t]);
            for (int i = 0; i < files.Length; i++)
                for (int j = 0; j < i; j++)
                    minimum = Math.Min(minimum, System.Numerics.Vector3.Distance(
                        positions[files[i].RelativePath], positions[files[j].RelativePath]));
        }
        Check(minimum > 17.9f, "File points stay separated across multiple rings and moving subcategories");
        Check(positions.Values.Any(point => Math.Abs(point.Y) > 1), "Orbits extend out of the ground plane");
        graph.Measure(new Size(800, 600));
        graph.Arrange(new Rect(0, 0, 800, 600));
        Point CenterOf(string path)
        {
            graph.UpdateLayout();
            var bitmap = new RenderTargetBitmap(800, 600, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(graph);
            var nodes = (Array)typeof(VaultGraphView).GetField("projection", flags)!.GetValue(graph)!;
            var node = nodes.Cast<object>().Single(item =>
                ((VaultEntry)item.GetType().GetProperty("Entry")!.GetValue(item)!).RelativePath == path);
            return (Point)node.GetType().GetProperty("Center")!.GetValue(node)!;
        }
        var background = (DrawingVisual)VisualTreeHelper.GetChild(graph, 0);
        var objects = (DrawingVisual)VisualTreeHelper.GetChild(graph, 1);
        var initial = CenterOf("category5");
        static IEnumerable<StreamGeometry> Rings(DrawingGroup group)
        {
            foreach (var item in group.Children)
            {
                if (item is DrawingGroup nested)
                    foreach (var ring in Rings(nested)) yield return ring;
                if (item is GeometryDrawing { Geometry: StreamGeometry geometry }) yield return geometry;
            }
        }
        var firstRing = Rings(background.Drawing).First();
        typeof(VaultGraphView).GetMethod("PositionAt", flags)!.Invoke(graph, [245d]);
        typeof(VaultGraphView).GetMethod("DrawScene", flags)!.Invoke(graph, null);
        Check((initial - CenterOf("category5")).Length > .1 && objects.Drawing.Children.Count > 0,
            "Moving layer advances the Vault projection");
        Check(ReferenceEquals(firstRing, Rings(background.Drawing).First()),
            "Camera-stationary orbits retain the projected ring geometry");
        var dragging = typeof(VaultGraphView).GetField("orbiting", flags)!;
        dragging.SetValue(graph, true);
        var start = CenterOf("");
        for (int i = 0; i < 100; i++)
            typeof(VaultGraphView).GetMethod("Pan", flags)!.Invoke(graph, [new Vector(.5, -.25)]);
        var end = CenterOf("");
        Check((end - start - new Vector(50, -25)).Length < .01, "Fast pan preserves all accumulated input");
        var previewRing = Rings(background.Drawing).Last();
        dragging.SetValue(graph, false);
        graph.InvalidateVisual();
        Check((CenterOf("") - end).Length < .01 && !ReferenceEquals(previewRing, Rings(background.Drawing).Last()),
              "Release restores full ring detail without shifting the view");
        graph.SetSelection("category5");
        graph.FrameSelection();
        var center = new Point(400, 300);
        Check((CenterOf("category5") - center).Length < .01, "Perspective framing centers the selected system");
        typeof(VaultGraphView).GetMethod("Rotate", flags)!.Invoke(graph, [1.3, 1.2]);
        var delta = new Vector(73, -42);
        typeof(VaultGraphView).GetMethod("Pan", flags)!.Invoke(graph, [delta]);
        Check((CenterOf("category5") - center - delta).Length < .01, "Pan follows screen axes after rotation");
        graph.ResetView();
        Check((CenterOf("") - center).Length < .01, "Reset restores the sun after a pan");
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
        var deep = new List<VaultEntry> { VaultWorkspace.Root };
        var prefix = "";
        for (var level = 0; level < 1000; level++)
        {
            prefix = prefix.Length == 0 ? "a" : prefix + "/a";
            deep.Add(new(prefix, "a", true));
        }
        graph.SetGraph(deep);
        var positions = (System.Collections.IDictionary)typeof(VaultGraphView)
            .GetField("positions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(graph)!;
        Check(positions.Count == deep.Count, "Deep Vault branches are all laid out without recursive traversal");
    }

    private static void VerifyVaultMergeReview()
    {
        var folder = Directory.CreateTempSubdirectory("vantage-vault-merge-");
        try
        {
            var local = folder.CreateSubdirectory("local");
            var incoming = folder.CreateSubdirectory("incoming");
            foreach (var name in new[] { "a.md", "b.md", "c.md" })
            {
                File.WriteAllText(Path.Combine(local.FullName, name), "local " + name);
                File.WriteAllText(Path.Combine(incoming.FullName, name), "imported " + name);
            }
            var archive = Path.Combine(folder.FullName, "source.zip");
            new VaultWorkspace(incoming.FullName).ExportArchive(archive);
            var vault = new VaultWorkspace(local.FullName);
            using var plan = vault.PlanArchiveMerge(archive);
            var owner = new Window { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            owner.Show();
            var type = typeof(VaultPane).Assembly.GetType("CodexControlCenter.App.VaultMergeReviewWindow")!;
            var review = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, [owner, plan, null], null)!;
            try
            {
                review.Show(); Pump();
                var resolution = (ComboBox)type.GetField("resolution", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(review)!;
                var bulk = (Button)type.GetField("importRemaining", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(review)!;
                var apply = (Button)type.GetField("apply", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(review)!;
                resolution.SelectedIndex = 0;
                bulk.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var choices = (IReadOnlyDictionary<string, VaultMergeChoice>)type.GetProperty("Choices")!.GetValue(review)!;
                Check(choices.Count == 3 && choices.Values.Count(x => x == VaultMergeChoice.KeepLocal) == 1 &&
                    choices.Values.Count(x => x == VaultMergeChoice.UseImported) == 2 && apply.IsEnabled,
                    "Batch conflict choices preserve individual review and require explicit application");
                Check(File.ReadAllText(Path.Combine(local.FullName, "b.md")) == "local b.md", "Review alone leaves Vault files unchanged");
                var target = plan.Conflicts.First(c => choices[c.Id] == VaultMergeChoice.UseImported).LocalPath;
                File.WriteAllText(Path.Combine(local.FullName, target), "new local change");
                try { vault.ApplyArchiveMerge(plan, choices); throw new InvalidOperationException("Changed Vault was accepted"); }
                catch (IOException) { }
                Check(File.ReadAllText(Path.Combine(local.FullName, target)) == "new local change",
                    "Batch merge refuses an intervening local change");
            }
            finally { review.Close(); owner.Close(); }
        }
        finally { folder.Delete(true); }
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
                var patch = System.Text.Json.JsonSerializer.SerializeToElement(new { threadId="test", turnId="turn",
                    item=new { type="fileChange", id="multi", status="completed", changes=new[] {
                        new { path=raw, diff="private diff" }, new { path=wiki, diff="private content" } } } });
                events.Insert(0,LiveActivityParser.Parse("item/completed",patch,DateTimeOffset.Now)!);
                Pump();
                var writes = ledger.Items.OfType<VaultLedgerEntry>().Where(x=>x.Id=="test:item:multi").ToArray();
                Check(writes.Length==2 && writes.All(x=>!x.Evidence.Contains("private")), "Both paths from one live patch appear without diff bodies");
                ledger.SelectedItem = writes[1];
                filter.Text = "Recorded file change";
                Check(ledger.Items.Count==2 && Equals(ledger.SelectedItem,writes[1]) && previous==source.Text,
                    "Filtering preserves the second path of a patch without navigating");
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
