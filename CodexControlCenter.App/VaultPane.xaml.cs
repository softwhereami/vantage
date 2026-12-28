using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CodexControlCenter.Core;
using Microsoft.Win32;
using ActivityEvent = CodexControlCenter.Core.ActivityEvent;

namespace CodexControlCenter.App;

public partial class VaultPane : UserControl
{
    private const int UndoLimit = 8;
    private readonly VaultWorkspace workspace;
    private readonly List<VaultUndoReceipt> undoHistory = [];
    private readonly Dictionary<string, TreeViewItem> treeItems = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<VaultEntry> overview = [];
    private VaultEntry selected = VaultWorkspace.Root;
    private VaultNote? editingNote;
    private VaultTextDocument? currentText;
    private string draftTextAtStart = "";
    private bool editingText;
    private string draftBranch = "";
    private double readerWidth = 335;
    private bool editing;
    private bool synchronizing;
    private bool busy;
    private CancellationTokenSource? overviewScan;
    private Window? draftOwner;
    private ObservableCollection<ActivityEvent>? activityFeed;
    private readonly HashSet<string> seenActivity = new(StringComparer.Ordinal);
    private bool activityUpdatePending;
    private VaultLearningPlan? learningDraft;
    private Dictionary<string, string>? learningSources;
    private sealed record MoreItems(TreeViewItem Branch, int Offset);

    public event Action<string>? AttachExcerptRequested;
    public event Action<string, string>? ActivityRecorded;
    public Func<IReadOnlyList<VaultMergeQuestion>, CancellationToken, Task<IReadOnlyDictionary<string, VaultMergeChoice>>>?
        RecommendMergeChoices { get; set; }

    public VaultPane() : this(VaultWorkspace.Default()) { }

    internal VaultPane(VaultWorkspace workspace)
    {
        this.workspace = workspace;
        InitializeComponent();
        VaultBody.SizeChanged += (_, _) => FitVault();
        VaultActivity.Expanded += (_, _) => FitVault();
        VaultActivity.Collapsed += (_, _) => FitVault();
        void Recheck(object sender,TextChangedEventArgs e)
        {
            if (ConfirmLesson.IsChecked == true) ConfirmLesson.IsChecked = false;
        }
        Preview.TextChanged += Recheck;
        TitleInput.TextChanged += Recheck;
        TagsInput.TextChanged += Recheck;
        Unloaded += (_, _) => overviewScan?.Cancel();
        KeyDown += (_, e) =>
        {
            if (e.Handled || e.Key != Key.Escape || editing || busy || selected.RelativePath.Length == 0) return;
            e.Handled = true;
            TryVaultAction(() => Reveal(""));
            Graph.Focus();
        };
        Graph.SleepChanged += _ => UpdateOrbitButton();
        Graph.NodeSelected += path => TryVaultAction(() => Reveal(path));
        Graph.NodeOpened += path => TryVaultAction(() =>
        {
            Reveal(path);
            OpenCurrent();
        });
        BuildExplorer();
        Present(workspace.Describe(""));
        Loaded += (_, _) =>
        {
            var owner = Window.GetWindow(this);
            if (!ReferenceEquals(draftOwner, owner))
            {
                if (draftOwner is not null)
                {
                    draftOwner.Closing -= ConfirmClosing;
                    draftOwner.Closed -= ClearUndoHistory;
                }
                draftOwner = owner;
                if (owner is not null)
                {
                    owner.Closing += ConfirmClosing;
                    owner.Closed += ClearUndoHistory;
                }
            }
            RefreshOverview();
        };
    }

    // Vault navigation is global. Session changes do not change the selected branch.
    public void SelectProject(string? directory) { }

    public void BindActivity(ObservableCollection<ActivityEvent> feed)
    {
        if (ReferenceEquals(activityFeed, feed)) return;
        if (activityFeed is not null) CollectionChangedEventManager.RemoveHandler(activityFeed, ActivityFeedChanged);
        activityFeed = feed;
        seenActivity.Clear();
        foreach (var item in feed) seenActivity.Add(item.Id);
        CollectionChangedEventManager.AddHandler(feed, ActivityFeedChanged);
        UpdateVaultActivity(highlightNew: false);
    }

    private void ActivityFeedChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (activityUpdatePending) return;
        activityUpdatePending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            activityUpdatePending = false;
            UpdateVaultActivity(highlightNew: true);
        }));
    }

    private void VaultActivityPauseChanged(object sender, RoutedEventArgs e) => UpdateVaultActivity(highlightNew: false);

    private VaultLedgerEntry[] ledger = [];
    private string? pendingHighlight;
    public void ResetActivityScope()
    {
        ledger = [];
        seenActivity.Clear();
        pendingHighlight = null;
        LedgerFilter.Clear();
        FilterLedger(this,new RoutedEventArgs());
    }

    private void UpdateVaultActivity(bool highlightNew)
    {
        if (activityFeed is null || VaultActivityList is null || PauseVaultActivity?.IsChecked == true) return;
        var entries = activityFeed.Where(e => e.Kind is "Vault" or "FileRead" or "FileChange")
            .SelectMany(e => VaultLedgerEntry.Entries(e,workspace.RootDirectory))
            .Take(150).ToArray();
        if (entries.SequenceEqual(ledger)) return;
        if (highlightNew && entries.FirstOrDefault(item => !seenActivity.Contains(item.Id)) is { RelativePath: { } path } newest &&
            (DateTimeOffset.UtcNow - newest.Timestamp).Duration() < TimeSpan.FromSeconds(4))
        {
            if (overview.Any(entry => string.Equals(entry.RelativePath,path,StringComparison.OrdinalIgnoreCase)))
                Graph.Highlight(path);
            else if (newest.Operation is "Write" or "Optimize" or "Learn") pendingHighlight = path;
        }
        seenActivity.Clear();
        foreach (var item in entries) seenActivity.Add(item.Id);
        ledger = entries;
        FilterLedger(this,new RoutedEventArgs());
    }

    private void FilterLedger(object sender,RoutedEventArgs e)
    {
        if (LedgerFilter is null || VaultActivityList is null || LedgerTotals is null) return;
        var query = LedgerFilter.Text.Trim();
        var shown = query.Length == 0 ? ledger : ledger.Where(item =>
            $"{item.Operation} {item.Layer} {item.Evidence}".Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
        var prior = VaultActivityList.SelectedItem as VaultLedgerEntry;
        VaultActivityList.ItemsSource = shown;
        if (prior is not null) VaultActivityList.SelectedItem = shown.FirstOrDefault(item => item.Id == prior.Id && item.RelativePath == prior.RelativePath);
        LedgerTotals.Text = $"{shown.Length} entries · {shown.Count(x => x.Operation == "Read")} recorded reads · " +
            $"{shown.Count(x => x.Operation is "Write" or "Optimize" or "Learn")} writes · {shown.Count(x=>x.Operation=="Learn")} lessons saved";
    }

    private void LedgerEvidence_Click(object sender,RoutedEventArgs e)
    {
        if (VaultActivityList.SelectedItem is not VaultLedgerEntry item) { SetStatus("Select a recorded event first."); return; }
        var content = new TextBox { Text=item.Evidence,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,MaxHeight=330 };
        var dialog = new Window { Title="Recorded Vault evidence",Owner=Window.GetWindow(this),Width=480,
            SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false };
        WorkbenchDialogChrome.SetContent(dialog,new StackPanel { Margin=new Thickness(12), Children={content} });
        dialog.ShowDialog();
    }

    private void LedgerOpen_Click(object sender,RoutedEventArgs e)
    {
        if (VaultActivityList.SelectedItem is not VaultLedgerEntry {RelativePath:{ } path} ||
            !overview.Any(x => x.RelativePath.Equals(path,StringComparison.OrdinalIgnoreCase) && !x.IsFolder && x.GitHubLink is null))
        { SetStatus("Select a recorded path available in this local Vault."); return; }
        OpenFromQuickFind(path);
    }

    public void OpenFromQuickFind(string id)
    {
        if (EditingOrBusy()) return;
        TryVaultAction(() =>
        {
            if (Guid.TryParseExact(id, "N", out _)) id += ".md";
            Reveal(id);
        });
    }

    private string Destination => selected.IsFolder ? selected.RelativePath : selected.ParentPath;

    private async void VaultSearch_Click(object sender, RoutedEventArgs e)
    {
        var query = VaultQuery.Text.Trim();
        if (query.Length == 0) { ShowVaultTree(); return; }
        if (!VaultSearchButton.IsEnabled || EditingOrBusy()) return;
        VaultSearchButton.IsEnabled = false;
        try
        {
            var matches = await Task.Run(() => VaultStore.Search(workspace.BrowseNotes(), query).Take(80).ToArray());
            if (VaultQuery.Text.Trim() != query || editing || busy) return;
            VaultSearchResults.ItemsSource = matches;
            VaultSearchResults.Visibility = matches.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Explorer.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (matches.Length > 0) VaultSearchResults.SelectedIndex = 0;
            SetStatus(matches.Length == 0 ? "No matching notes." : $"Matches for “{query}” · Enter to open");
        }
        catch (Exception ex) when (IsVaultError(ex)) { SetStatus(ex.Message); }
        finally { VaultSearchButton.IsEnabled = true; }
    }

    private void ShowVaultTree()
    {
        VaultSearchResults.Visibility = Visibility.Collapsed;
        VaultResultPreviewPanel.Visibility = Visibility.Collapsed;
        Explorer.Visibility = Visibility.Visible;
        SetStatus("");
    }

    private void VaultSearchResult_Selected(object sender, SelectionChangedEventArgs e)
    {
        VaultResultPreview.Text = "";
        AttachResultButton.IsEnabled = false;
        if (VaultSearchResults.SelectedItem is not VaultNote note) return;
        try
        {
            var entry = workspace.Describe(note.Id, includeNoteBody: true);
            var body = entry.Note?.Body ?? workspace.ReadText(entry);
            VaultResultPreview.Text = body[..Math.Min(body.Length, 24000)];
            VaultResultPreviewPanel.Visibility = Visibility.Visible;
            AttachResultButton.IsEnabled = !string.IsNullOrWhiteSpace(VaultResultPreview.Text);
        }
        catch (Exception ex) when (IsVaultError(ex)) { SetStatus(ex.Message); }
    }

    private void AttachSearchResult(object sender, RoutedEventArgs e)
    {
        if (VaultSearchResults.SelectedItem is not VaultNote note) return;
        var excerpt = VaultResultPreview.SelectedText;
        if (string.IsNullOrWhiteSpace(excerpt)) excerpt = VaultResultPreview.Text;
        if (string.IsNullOrWhiteSpace(excerpt)) return;
        if (!note.Curated && !Confirm("Attach this uncurated excerpt as context?", "Attach excerpt", "Attach")) return;
        AttachExcerptRequested?.Invoke(excerpt);
        ActivityRecorded?.Invoke("Vault excerpt attached", note.Title);
    }

    private void VaultSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; VaultSearch_Click(sender, e); }
        else if (e.Key == Key.Escape) { e.Handled = true; VaultQuery.Clear(); ShowVaultTree(); }
    }

    private void VaultSearchResult_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; OpenSearchResult(sender, e); }
        else if (e.Key == Key.Escape) { e.Handled = true; VaultQuery.Clear(); ShowVaultTree(); }
    }

    private void OpenSearchResult(object sender, RoutedEventArgs e)
    {
        if (VaultSearchResults.SelectedItem is not VaultNote note || EditingOrBusy()) return;
        ShowVaultTree();
        OpenFromQuickFind(note.Id);
    }

    private void BuildExplorer()
    {
        synchronizing = true;
        try
        {
            Explorer.Items.Clear();
            treeItems.Clear();
            var root = CreateTreeItem(workspace.Describe(""));
            Explorer.Items.Add(root);
            root.IsExpanded = true;
            root.IsSelected = true;
        }
        finally { synchronizing = false; }
    }

    private TreeViewItem CreateTreeItem(VaultEntry entry)
    {
        var item = new TreeViewItem { Header = entry.Label, Tag = entry, ToolTip = DisplayPath(entry.RelativePath) };
        treeItems.Add(entry.RelativePath, item);
        if (entry.IsFolder)
        {
            item.Items.Add(new TreeViewItem { Header = "Loading…", IsEnabled = false });
            item.Expanded += (_, e) =>
            {
                if (e.OriginalSource != item || item.Items.Count != 1 || item.Items[0] is not TreeViewItem { Tag: null }) return;
                item.Items.Clear();
                LoadTreePage(item, 0);
            };
        }
        return item;
    }

    private void LoadTreePage(TreeViewItem branch, int offset)
    {
        var parent = (VaultEntry)branch.Tag;
        try
        {
            var page = workspace.ReadChildren(parent.RelativePath, offset);
            foreach (var entry in page.Entries)
                if (!treeItems.ContainsKey(entry.RelativePath)) branch.Items.Add(CreateTreeItem(entry));
            if (page.NextOffset is int next)
                branch.Items.Add(new TreeViewItem { Header = "Show more…", Tag = new MoreItems(branch, next),
                    ToolTip = "Press Enter or double-click to load the next files." });
        }
        catch (Exception ex) when (IsVaultError(ex))
        {
            branch.Items.Add(new TreeViewItem { Header = "Branch unavailable", IsEnabled = false });
            SetStatus(ex.Message);
        }
    }

    private void Reveal(string path)
    {
        var entry = workspace.Describe(path, includeNoteBody: true);
        var item = treeItems[""];
        synchronizing = true;
        try
        {
            var current = "";
            if (path.Length != 0)
            {
                foreach (var part in path.Split('/'))
                {
                    item.IsExpanded = true;
                    current = current.Length == 0 ? part : current + "/" + part;
                    if (!treeItems.TryGetValue(current, out var child))
                    {
                        child = CreateTreeItem(string.Equals(current, path, StringComparison.OrdinalIgnoreCase) ? entry : workspace.Describe(current));
                        item.Items.Insert(0, child);
                    }
                    item = child;
                }
            }
            item.Header = entry.Label;
            item.Tag = entry;
            item.IsSelected = true;
            item.BringIntoView();
        }
        finally { synchronizing = false; }
        if (entry.IsFolder) item.IsExpanded = true;
        Present(entry);
    }

    private void SelectFromExplorer(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (synchronizing || editing || busy || e.NewValue is not TreeViewItem { Tag: VaultEntry entry }) return;
        TryVaultAction(() =>
        {
            Present(entry.IsFolder ? entry : workspace.Describe(entry.RelativePath, includeNoteBody: true));
        });
    }

    private void OpenFromExplorer(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        var item = FindTreeItem(source);
        if (item is null || !ReferenceEquals(item, Explorer.SelectedItem) || item.Tag is VaultEntry { IsFolder: true }) return;
        ActivateTreeItem(item);
        e.Handled = true;
    }

    private static TreeViewItem? FindTreeItem(DependencyObject source)
    {
        for (DependencyObject? current = source; current is not null;)
        {
            if (current is TreeViewItem item) return item;
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void ExplorerKeyDown(object sender, KeyEventArgs e)
    {
        if (Explorer.SelectedItem is not TreeViewItem item) return;
        if (e.Key == Key.F2 && item.Tag is VaultEntry)
        {
            RenameSelected(sender, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Delete && item.Tag is VaultEntry { IsFolder: true, RelativePath.Length: > 0 })
        {
            DeleteBranch(sender, e);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        ActivateTreeItem(item);
        e.Handled = true;
    }

    private void ActivateTreeItem(TreeViewItem item)
    {
        if (item.Tag is MoreItems more)
        {
            more.Branch.Items.Remove(item);
            LoadTreePage(more.Branch, more.Offset);
            if (more.Branch.Items.OfType<TreeViewItem>().LastOrDefault(child => child.Tag is VaultEntry) is { } file)
            {
                file.IsSelected = true;
                file.Focus();
            }
        }
        else if (item.Tag is VaultEntry entry)
        {
            if (entry.IsFolder && entry.GitHubLink is not null) OpenSelectedGitHubLink();
            else if (entry.IsFolder) item.IsExpanded = !item.IsExpanded;
            else TryVaultAction(() =>
            {
                if (!string.Equals(entry.RelativePath, selected.RelativePath, StringComparison.OrdinalIgnoreCase))
                    Reveal(entry.RelativePath);
                OpenCurrent();
            });
        }
    }

    private async void RefreshOverview()
    {
        overviewScan?.Cancel();
        using var scan = new CancellationTokenSource();
        overviewScan = scan;
        var timer = Stopwatch.StartNew();
        try
        {
            var items = await Task.Run(() => workspace.ReadHierarchy(scan.Token), scan.Token);
            await Dispatcher.InvokeAsync(() =>
            {
                if (scan.IsCancellationRequested) return;
                overview = items;
                var scanMs = timer.ElapsedMilliseconds;
                timer.Restart();
                UpdateGraph();
                GraphInfo.Text = $"{items.Count:N0} nodes  ·  Scan {scanMs:N0} ms  ·  Layout {timer.ElapsedMilliseconds:N0} ms";
            });
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
        catch (Exception ex) when (IsVaultError(ex)) { await Dispatcher.InvokeAsync(() => SetStatus(ex.Message)); }
        finally { await Dispatcher.InvokeAsync(() => { if (ReferenceEquals(overviewScan, scan)) overviewScan = null; }); }
    }

    private void UpdateGraph()
    {
        if (overview.Count == 0) return;
        Graph.SetGraph(overview);
        if (pendingHighlight is { } highlight && PauseVaultActivity.IsChecked != true &&
            overview.Any(x=>x.RelativePath.Equals(highlight,StringComparison.OrdinalIgnoreCase))) Graph.Highlight(highlight);
        pendingHighlight = null;
        Graph.SetSelection(selected.RelativePath);
        UpdateReferences();
        var documents = overview.Where(entry => !entry.IsFolder && entry.GitHubLink is null).ToArray();
        RawCount.Text = $"RAW {documents.Count(entry => VaultGraph.LayerOfPath(entry.RelativePath) == "RAW")}";
        WikiCount.Text = $"WIKI {documents.Count(entry => VaultGraph.LayerOfPath(entry.RelativePath) == "WIKI")}";
        VaultCount.Text = $"VAULT {documents.Count(entry => VaultGraph.LayerOfPath(entry.RelativePath) == "VAULT")}";
    }

    private void Present(VaultEntry entry)
    {
        selected = entry;
        Graph.SetReferences([]);
        ClearFilePreview();
        currentText = null;
        Graph.SetSelection(entry.RelativePath);
        UpdateBranchPath();
        SetStatus("");
        if (entry.IsFolder)
        {
            ShowReader(false);
            return;
        }

        ShowReader(true);
        EntryTitle.Text = entry.Label;
        var note = entry.Note;
        var layer = VaultGraph.LayerOfPath(entry.RelativePath);
        EntryInfo.Text = note is null ? (layer ?? "UNCLASSIFIED") + " · FILE\n" + DisplayPath(entry.RelativePath) :
            (layer is null ? "VAULT NOTE" : layer + " · VAULT NOTE") + (note.Curated ? " · CURATED" : "") +
            (note.Tags.Length == 0 ? "" : "\n" + string.Join(", ", note.Tags)) + "\n" + DisplayPath(entry.RelativePath);
        EntryInfo.ToolTip = DisplayPath(entry.RelativePath);
        var inline = entry.GitHubLink is null && VaultWorkspace.IsInlineText(entry);
        var external = entry.GitHubLink is null && VaultWorkspace.HasAssociatedApp(entry);
        Preview.Text = "";
        Preview.Visibility = Visible(inline);
        EditButton.Visibility = Visible(inline);
        EditButton.Content = note is null ? "Edit text" : "Edit note";
        PromoteButton.Visibility = Visible(note is { Curated: false });
        AttachButton.Visibility = Visible(inline);
        SaveButton.Visibility = CancelButton.Visibility = Visibility.Collapsed;
        OpenButton.Visibility = Visible(external);
        if (inline)
        {
            try
            {
                if (note is null) currentText = workspace.ReadTextDocument(entry);
                Preview.Text = note?.Body ?? currentText?.Text ?? "";
                if (VaultWorkspace.IsMarkdown(entry)) ShowMarkdown(entry);
            }
            catch (Exception ex) when (IsVaultError(ex))
            {
                Preview.Visibility = EditButton.Visibility = AttachButton.Visibility = Visibility.Collapsed;
                SetStatus(ex.Message);
            }
        }
        else if (entry.GitHubLink is { } linked)
            EntryInfo.Text = "Read-only GitHub snapshot · " + linked.Repository;
        else if (VaultWorkspace.IsImage(entry) || VaultWorkspace.IsVideo(entry)) ShowMedia(entry);
        else if (!external) SetStatus("This file has no preview.");
        UpdateReferences();
        ActivityRecorded?.Invoke("Vault item selected", entry.RelativePath);
    }

    private void UpdateReferences()
    {
        if (selected.IsFolder || !VaultWorkspace.IsMarkdown(selected) || selected.GitHubLink is not null || editing)
        {
            Graph.SetReferences([]);
            return;
        }
        Graph.SetReferences(VaultGraph.ReferencesFrom(selected, Preview.Text, overview));
    }

    private void UpdateBranchPath()
    {
        BranchPath.Text = DisplayPath(Destination) + (selected.GitHubLink is null ? "" : "  ·  GitHub");
        BranchPath.ToolTip = BranchPath.Text;
        NewBranchButton.Content = Destination.Length == 0 ? "+ Branch" : "+ Subbranch";
        DeleteBranchButton.Visibility = Visible(selected.IsFolder && selected.RelativePath.Length != 0 && selected.GitHubLink is null);
        RenameButton.Visibility = Visible(selected.RelativePath.Length != 0 && selected.GitHubLink is null);
        UpdateGitHubActions();
        RenameButton.IsEnabled = DeleteBranchButton.IsEnabled = !editing && !busy;
    }

    private ContentControl? indexHost;

    internal void DockIndex(ContentControl? host)
    {
        if (host == indexHost) return;
        if (indexHost != null)
        {
            indexHost.Content = null;
            BranchIndex.PreviewKeyDown -= Vault_PreviewKeyDown;
            BranchIndex.PreviewDrop -= DropFile;
        }
        else VaultBody.Children.Remove(BranchIndex);
        indexHost = host;
        IndexColumn.MinWidth = host == null ? 126 : 0;
        IndexColumn.Width = new GridLength(host == null ? 190 : 0);
        IndexDivider.Width = new GridLength(host == null ? 4 : 0);
        IndexSplitter.Visibility = Visible(host == null);
        if (host == null) VaultBody.Children.Add(BranchIndex);
        else
        {
            host.Content = BranchIndex;
            BranchIndex.AllowDrop = true;
            BranchIndex.PreviewKeyDown += Vault_PreviewKeyDown;
            BranchIndex.PreviewDrop += DropFile;
        }
        FitVault();
    }

    private void CloseReader_Click(object sender, RoutedEventArgs e)
    {
        if (!EditingOrBusy()) TryVaultAction(() => Reveal(Destination));
    }

    private void FitVault()
    {
        bool reading = Reader.Visibility == Visibility.Visible;
        double available = VaultBody.ActualWidth - IndexColumn.Width.Value - IndexDivider.Width.Value;
        bool single = reading && (available < 700 || (editing && VaultBody.ActualHeight < 360));
        MapFrame.Visibility = Visible(!single);
        MapColumn.Width = single ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ReaderSplitter.Visibility = Visible(reading && !single);
        GraphFooter.MaxHeight = Math.Max(68, VaultBody.ActualHeight * .56);
        ReaderColumn.MinWidth = reading && !single ? 245 : 0;
        ReaderColumn.Width = single ? new GridLength(1, GridUnitType.Star) :
            new GridLength(reading ? Math.Min(readerWidth, available * .46) : 0);
        CameraHint.Visibility = Visible(VaultBody.ActualHeight > 450 && !VaultActivity.IsExpanded);
        GraphInfo.Visibility = Visible(VaultBody.ActualHeight > 365 && !VaultActivity.IsExpanded);
    }

    private void ShowReader(bool show)
    {
        if (Reader.Visibility == Visibility.Visible && ReaderColumn.Width.IsAbsolute && ReaderColumn.ActualWidth >= 245)
            readerWidth = ReaderColumn.ActualWidth;
        Reader.Visibility = Visible(show);
        FitVault();
    }

    private void NewBranch(object sender, RoutedEventArgs e)
    {
        var branch = Destination;
        var useGitHub = GitHubStore is null ? null : new CheckBox
        { Content = "Store on GitHub", Margin = new Thickness(0, 0, 0, 10) };
        var name = PromptName(branch.Length == 0 ? "New branch" : "New nested branch",
            "Branch name", DisplayPath(branch), "", "Create", useGitHub);
        if (name is null) return;
        TryVaultAction(() =>
        {
            var entry = TrackChange(workspace.CreateBranchWithUndo(branch, name));
            Reveal(entry.RelativePath);
            RefreshOverview();
            SetStatus($"Created {entry.Label}.");
            ActivityRecorded?.Invoke("Vault branch created", DisplayPath(entry.RelativePath));
            if (useGitHub?.IsChecked == true) PublishToGitHub(new ExportScope(entry.RelativePath, entry.Label, entry.Label));
        });
    }

    private void RenameSelected(object sender, RoutedEventArgs e)
    {
        if (EditingOrBusy() || selected.RelativePath.Length == 0 || selected.GitHubLink is not null) return;
        if (selected.Note is { } note)
        {
            BeginNoteEdit(note, rename: true);
            return;
        }

        var entry = selected;
        var oldName = entry.IsFolder ? entry.Label : Path.GetFileNameWithoutExtension(entry.RelativePath);
        var extension = entry.IsFolder ? "" : Path.GetExtension(entry.RelativePath);
        var context = DisplayPath(entry.ParentPath);
        if (extension.Length > 0) context += $"\nThe {extension} extension is kept.";
        var name = PromptName(entry.IsFolder ? "Rename branch" : "Rename file",
            entry.IsFolder ? "Branch name" : "File name", context, oldName, "Rename");
        if (name is null) return;
        TryVaultAction(() =>
        {
            var renamed = TrackChange(workspace.RenameWithUndo(entry, name));
            if (entry.RelativePath == renamed.RelativePath) return;
            ReloadExplorer(renamed.RelativePath);
            SetStatus($"Renamed to {renamed.Label}.");
            ActivityRecorded?.Invoke("Vault item renamed", DisplayPath(renamed.RelativePath));
        });
    }

    private void DeleteBranch(object sender, RoutedEventArgs e)
    {
        var entry = selected;
        if (EditingOrBusy() || !entry.IsFolder || entry.RelativePath.Length == 0 || entry.GitHubLink is not null) return;
        if (!Confirm($"Move {entry.Label} and its contents to Vault Recovery? Undo restores the branch.",
            "Delete branch", "Move to recovery")) return;
        TryVaultAction(() =>
        {
            TrackUndo(workspace.DeleteBranch(entry.RelativePath));
            ReloadExplorer(entry.ParentPath);
            SetStatus($"Moved {entry.Label} to Vault Recovery.");
            ActivityRecorded?.Invoke("Vault branch moved to recovery", DisplayPath(entry.RelativePath));
        });
    }

    private void Vault_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (editing || busy || undoHistory.Count == 0 || Keyboard.FocusedElement is TextBox { IsReadOnly: false } ||
            e.Key != Key.Z || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        UndoVault(sender, e);
    }

    private async void UndoVault(object sender, RoutedEventArgs e)
    {
        if (EditingOrBusy() || undoHistory.Count == 0) return;
        var receipt = undoHistory[^1];
        busy = true;
        SetEditing(false);
        SetStatus($"Undoing {receipt.Description.ToLowerInvariant()}…");
        try
        {
            await Task.Run(receipt.Undo);
            undoHistory.RemoveAt(undoHistory.Count - 1);
            var path = receipt.SelectionPath ?? selected.RelativePath;
            ReloadExplorer(path);
            SetStatus($"{receipt.Description} undone.");
            ActivityRecorded?.Invoke("Vault change undone", receipt.Description);
        }
        catch (Exception ex) when (IsVaultError(ex)) { SetStatus(ex.Message); }
        finally
        {
            busy = false;
            SetEditing(false);
        }
    }

    private VaultEntry TrackChange(VaultRecordedChange change)
    {
        TrackUndo(change.Undo);
        return change.Entry;
    }

    private void TrackUndo(VaultUndoReceipt? receipt)
    {
        if (receipt is null) return;
        undoHistory.Add(receipt);
        if (undoHistory.Count > UndoLimit)
        {
            undoHistory[0].Dispose();
            undoHistory.RemoveAt(0);
        }
        UpdateUndoButton();
    }

    private void UpdateUndoButton()
    {
        UndoButton.IsEnabled = undoHistory.Count > 0 && !editing && !busy;
        UndoButton.ToolTip = undoHistory.Count == 0 ? "No recent Vault changes"
            : $"Undo {undoHistory[^1].Description.ToLowerInvariant()} (Ctrl+Z)";
    }

    private void ClearUndoHistory(object? sender, EventArgs e)
    {
        foreach (var receipt in undoHistory) receipt.Dispose();
        undoHistory.Clear();
    }

    private string? PromptName(string title, string label, string path, string initial, string action, UIElement? extra = null)
    {
        var content = new StackPanel { Margin = new Thickness(16, 12, 16, 16) };
        var name = new TextBox { Text = initial, Margin = new Thickness(0, 0, 0, 12), MaxLength = 255 };
        var accept = DialogAction(action);
        accept.IsDefault = true;
        content.Children.Add(new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 0, 6) });
        content.Children.Add(new Label { Content = label, Target = name, Padding = new Thickness(0, 3, 0, 3),
            Foreground = (Brush)FindResource("Ink") });
        content.Children.Add(name);
        if (extra is not null) content.Children.Add(extra);
        content.Children.Add(accept);
        var dialog = CreateVaultPrompt(title, content);
        accept.IsEnabled = !string.IsNullOrWhiteSpace(initial);
        name.TextChanged += (_, _) => accept.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        accept.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        return dialog.ShowDialog() == true ? name.Text : null;
    }

    private Window CreateVaultPrompt(string title, UIElement content)
    {
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Title = title, Width = 390, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        WorkbenchDialogChrome.SetContent(dialog, content);
        return dialog;
    }

    private Button DialogAction(string action) => new()
    {
        Content = action, MinWidth = 82, HorizontalAlignment = HorizontalAlignment.Right,
        Style = (Style)FindResource("PrimaryButton")
    };

    private void NewNote(object sender, RoutedEventArgs e) => BeginNoteEdit(null);

    private async void PrepareLearningDraft(object sender, RoutedEventArgs e)
    {
        if (EditingOrBusy()) return;
        try
        {
            var source = selected;
            var sourceText = Preview.Text;
            var graph = overview;
            var plan = VaultLearningPlan.Prepare(source, sourceText, graph);
            busy = true;
            SetEditing(false);
            SetStatus("Checking related notes and source evidence…");
            var check = await Task.Run(() => FindRelatedLearningNotes(plan, source, graph));
            await Dispatcher.InvokeAsync(() =>
            {
            if (check.Skipped > 0)
            {
                SetStatus($"Could not inspect {check.Skipped} existing notes. Review the destination before retrying.");
                return;
            }
            if (check.Paths.Count > 0 && !Confirm($"These notes already reference this source:\n\n{string.Join("\n", check.Paths.Take(5))}" +
                (check.Paths.Count > 5 ? $"\n…and {check.Paths.Count - 5} more" : "") +
                "\n\nReview those notes first. Create a separate draft anyway?", "Related notes", "Create separate draft")) return;
            var snapshots = plan.Sources.ToDictionary(path => path, ReadLearningSource, StringComparer.OrdinalIgnoreCase);
            if (snapshots[source.RelativePath] != sourceText)
                throw new IOException("The selected source changed. Reload it before preparing a draft.");
            busy = false;
            BeginNoteEdit(null);
            learningDraft = plan;
            learningSources = snapshots;
            draftBranch = plan.Destination;
            var lesson = VaultGraph.LayerOfPath(source.RelativePath) == "WIKI";
            ConfirmLesson.Visibility = Visible(lesson);
            ConfirmLesson.IsChecked = false;
            SaveButton.Content = lesson ? "Save reviewed lesson" : "Save WIKI finding";
            EntryTitle.Text = lesson ? "Review lesson and RAW evidence" : "Review learning draft";
            EntryInfo.Text = DisplayPath(draftBranch) + " · New note";
            TitleInput.Text = plan.Title;
            Preview.Text = plan.Body;
            SetStatus("Edit the draft, check its evidence, then save. No source notes will be changed.");
            });
        }
        catch (Exception ex) when (IsVaultError(ex)) { await Dispatcher.InvokeAsync(() => SetStatus(ex.Message)); }
        finally
        {
            await Dispatcher.InvokeAsync(() => { if (busy) { busy = false; SetEditing(false); } });
        }
    }

    private (List<string> Paths, int Skipped) FindRelatedLearningNotes(VaultLearningPlan plan, VaultEntry source, IReadOnlyList<VaultEntry> graph)
    {
        var matches = new List<string>();
        var skipped = 0;
        var name = Path.GetFileNameWithoutExtension(source.RelativePath);
        foreach (var candidate in graph.Where(entry => !entry.IsFolder && entry.GitHubLink is null && VaultWorkspace.IsMarkdown(entry) &&
                     entry.RelativePath.StartsWith(plan.Destination + "/", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var body = ReadLearningSource(candidate.RelativePath);
                if (!body.Contains(name, StringComparison.OrdinalIgnoreCase) &&
                    !body.Contains(Uri.EscapeDataString(name), StringComparison.OrdinalIgnoreCase)) continue;
                if (VaultGraph.ReferencesFrom(candidate, body, graph).Any(edge => edge.To.Equals(source.RelativePath, StringComparison.OrdinalIgnoreCase)))
                    matches.Add(candidate.RelativePath);
            }
            catch (Exception ex) when (IsVaultError(ex)) { skipped++; }
        }
        return (matches, skipped);
    }

    private string ReadLearningSource(string path)
    {
        var entry = workspace.Describe(path, includeNoteBody: true);
        if (entry.IsFolder || entry.GitHubLink is not null || !VaultWorkspace.IsMarkdown(entry))
            throw new IOException("A learning source is unavailable as local Markdown.");
        return entry.Note?.Body ?? workspace.ReadText(entry);
    }

    private void EditSelected(object sender, RoutedEventArgs e)
    {
        if (selected.Note is { } note) BeginNoteEdit(note);
        else if (currentText is not null)
        {
            draftTextAtStart = Preview.Text;
            SetEditing(true, plainText: true);
            Preview.Focus();
        }
    }

    private void BeginNoteEdit(VaultNote? note, bool rename = false)
    {
        learningDraft = null;
        learningSources = null;
        draftBranch = Destination;
        editingNote = note;
        ShowReader(true);
        EntryTitle.Text = note is null ? "New note" : rename ? "Rename note" : "Edit note";
        EntryInfo.Text = DisplayPath(draftBranch);
        TitleInput.Text = note?.Title ?? "";
        TagsInput.Text = note is null ? "" : string.Join(", ", note.Tags);
        Preview.Text = note?.Body ?? "";
        draftTextAtStart = Preview.Text;
        SetEditing(true);
        if (note is null || rename)
        {
            TitleInput.Focus();
            TitleInput.SelectAll();
        }
        else Preview.Focus();
    }

    private void SetEditing(bool value, bool plainText = false)
    {
        editing = value;
        editingText = value && plainText;
        IndexActions.IsEnabled = CloseReaderButton.IsEnabled = !editing && !busy;
        if (editing) MoreActions.IsChecked = false;
        WorkspaceActions.Visibility = CloseReaderButton.Visibility = Visible(!editing);
        EntryInfo.Visibility = Visible(!editing || plainText);
        FitVault();
        WorkspaceActions.IsEnabled = Explorer.IsEnabled = Graph.IsEnabled = VaultSearchResults.IsEnabled = !editing && !busy;
        RenameButton.IsEnabled = DeleteBranchButton.IsEnabled = !editing && !busy;
        ReaderActions.IsEnabled = !busy;
        UpdateUndoButton();
        UpdateGitHubActions();
        SaveButton.Visibility = CancelButton.Visibility = Visible(value);
        ConfirmLesson.Visibility = Visibility.Collapsed;
        ConfirmLesson.IsChecked = false;
        SaveButton.Content = "Save";
        NoteFields.Visibility = Visible(value && !plainText);
        Preview.IsReadOnly = !value;
        if (value)
        {
            ClearFilePreview();
            Preview.Visibility = Visibility.Visible;
            EditButton.Visibility = AttachButton.Visibility = PromoteButton.Visibility = OpenButton.Visibility = Visibility.Collapsed;
            SetStatus("");
        }
    }

    private void Reader_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!editing) return;
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SaveEdit(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelEdit(sender, e);
        }
    }

    private void SaveEdit(object sender, RoutedEventArgs e)
    {
        if (!editing) return;
        TryVaultAction(() =>
        {
            if (learningDraft is { } plan && learningSources is { } snapshots)
            {
                if (Preview.Text == plan.Body || Preview.Text.Contains("Describe the finding here",StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Edit and review the draft before saving it.");
                if (VaultGraph.LayerOfPath(plan.Sources[0]) == "WIKI" && ConfirmLesson.IsChecked != true)
                    throw new IOException("Check the WIKI and RAW evidence before confirming this lesson.");
                foreach (var (path, content) in snapshots)
                    if (ReadLearningSource(path) != content)
                        throw new IOException("A source changed while you were reviewing the draft. Copy the draft, then prepare it again.");
                var draftEntry = new VaultEntry(plan.Destination + "/draft.md", "Draft", false);
                var linked = VaultGraph.ReferencesFrom(draftEntry, Preview.Text, overview).Select(edge => edge.To)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (plan.Sources.Any(path => !linked.Contains(path)))
                    throw new IOException("Keep the source and RAW evidence links in the draft.");
            }
            var learning = learningDraft;
            bool plainText = editingText;
            var change = plainText && currentText is { } original
                ? workspace.SaveTextWithUndo(original, Preview.Text == draftTextAtStart ? original.Text : Preview.Text)
                : workspace.SaveNoteWithUndo(draftBranch, editingNote, TitleInput.Text, TagsInput.Text,
                    Preview.Text == draftTextAtStart ? editingNote?.Body ?? "" : Preview.Text);
            var entry = TrackChange(change);
            SetEditing(false);
            learningDraft = null;
            learningSources = null;
            Reveal(entry.RelativePath);
            if (!plainText) RefreshOverview();
            SetStatus(plainText ? "Text saved." : "Note saved.");
            if (learning is not null)
            {
                var layer = VaultGraph.LayerOfPath(entry.RelativePath);
                ActivityRecorded?.Invoke(layer == "VAULT" ? "Vault lesson saved" : "Vault WIKI draft saved",
                    entry.RelativePath + "\n" + string.Join("\n",learning.Sources.Select(path => "Source · " + path)));
            }
            else ActivityRecorded?.Invoke(plainText ? "Vault text saved" : "Vault note saved", entry.RelativePath);
        });
    }

    private void CancelEdit(object sender, RoutedEventArgs e)
    {
        if (HasUnsavedChanges() && !Confirm("Discard your changes?", "Discard changes", "Discard")) return;
        SetEditing(false);
        learningDraft = null;
        learningSources = null;
        TryVaultAction(() => Reveal(selected.RelativePath));
    }

    private bool HasUnsavedChanges() => editing && (Preview.Text != draftTextAtStart ||
        !editingText && (TitleInput.Text != (editingNote?.Title ?? "") ||
            TagsInput.Text != (editingNote is null ? "" : string.Join(", ", editingNote.Tags))));

    private void ConfirmClosing(object? sender, CancelEventArgs e)
    {
        if (e.Cancel) return;
        if (busy)
        {
            SetStatus("Wait for the current Vault operation to finish.");
            e.Cancel = true;
            return;
        }
        if (HasUnsavedChanges() && !Confirm("Close the window and discard your Vault changes?", "Unsaved Vault changes", "Discard and close"))
            e.Cancel = true;
    }

    private async void ExportArchive(object sender, RoutedEventArgs e)
    {
        if (EditingOrBusy() || PromptExport(github: false) is not { } input) return;
        var picker = new SaveFileDialog
        {
            Title = "Export Vault", FileName = input.Scope.FileName + ".zip", Filter = "ZIP archive|*.zip",
            DefaultExt = ".zip", AddExtension = true, OverwritePrompt = false
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        bool replaceExisting = File.Exists(picker.FileName);
        if (replaceExisting && !Confirm("Replace the existing Vault ZIP?", "Replace archive", "Replace ZIP")) return;
        busy = true;
        SetEditing(false);
        SetStatus("Exporting Vault…");
        try
        {
            var result = await Task.Run(() => workspace.ExportSelectionArchive(picker.FileName, input.Scope.Path, replaceExisting));
            var skipped = result.Skipped > 0 ? $" · {result.Skipped} protected items skipped" : "";
            SetStatus($"Exported {result.Files} files and {result.Branches} branches{skipped}.");
            ActivityRecorded?.Invoke("Vault ZIP exported", $"{result.Files} files, {result.Branches} branches");
        }
        catch (Exception ex) when (IsVaultError(ex)) { SetStatus(ex.Message); }
        finally
        {
            busy = false;
            SetEditing(false);
        }
    }

    private async void MergeArchive(object sender, RoutedEventArgs e)
    {
        if (EditingOrBusy()) return;
        var picker = new OpenFileDialog
        {
            Title = "Review Vault ZIP", Filter = "ZIP archive|*.zip", CheckFileExists = true, DereferenceLinks = false
        };
        var owner = Window.GetWindow(this);
        if (owner is null || picker.ShowDialog(owner) != true) return;
        busy = true;
        SetEditing(false);
        SetStatus("Checking the archive and the local Vault…");
        try
        {
            using var plan = await Task.Run(() => workspace.PlanArchiveMerge(picker.FileName));
            IReadOnlyDictionary<string, VaultMergeChoice> choices = new Dictionary<string, VaultMergeChoice>();
            if (plan.Conflicts.Count > 0)
            {
                var review = new VaultMergeReviewWindow(owner, plan, RecommendMergeChoices);
                if (review.ShowDialog() != true)
                {
                    SetStatus("Vault merge canceled.");
                    return;
                }
                choices = review.Choices;
            }
            SetStatus("Applying the Vault merge…");
            var completed = await Task.Run(() => workspace.ApplyArchiveMergeWithUndo(plan, choices));
            TrackUndo(completed.Undo);
            var result = completed.Result;
            ReloadExplorer(selected.RelativePath);
            SetStatus($"Vault merged · {result.FilesAdded} files added · {result.BranchesAdded} branches added · {result.FilesReplaced} replaced · " +
                $"{result.KeptLocal} kept local · {result.Identical} already present");
            ActivityRecorded?.Invoke("Vault ZIP merged", $"{result.FilesAdded} files added, {result.FilesReplaced} replaced");
        }
        catch (Exception ex) when (IsVaultError(ex)) { SetStatus(ex.Message); }
        finally
        {
            busy = false;
            SetEditing(false);
        }
    }

    private async void ImportFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Import into Vault", Filter = "All files|*.*",
            CheckFileExists = true, DereferenceLinks = false };
        if (picker.ShowDialog(Window.GetWindow(this)) == true) await ImportPathAsync(picker.FileName);
    }

    private async void DropFile(object sender, DragEventArgs e)
    {
        if (EditingOrBusy() || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths || !File.Exists(paths[0])) return;
        e.Handled = true;
        await ImportPathAsync(paths[0]);
    }

    private async Task ImportPathAsync(string path)
    {
        if (EditingOrBusy()) return;
        var branch = Destination;
        busy = true;
        SetEditing(false);
        SetStatus("Importing " + Path.GetFileName(path) + "…");
        try
        {
            var change = await Task.Run(() => workspace.ImportWithUndo(branch, path));
            var entry = TrackChange(change);
            Reveal(entry.RelativePath);
            RefreshOverview();
            SetStatus($"Imported {entry.Label}.");
            ActivityRecorded?.Invoke("Vault file imported", DisplayPath(entry.RelativePath));
        }
        catch (Exception ex) when (IsVaultError(ex)) { SetStatus(ex.Message); }
        finally
        {
            busy = false;
            SetEditing(false);
        }
    }

    private void OpenCurrent()
    {
        if (selected.GitHubLink is not null) OpenSelectedGitHubLink();
        else if (VaultWorkspace.IsImage(selected) && MediaPreview.Content is not null) OpenVaultImage(selected);
        else if (MediaPreview.Content is LocalVideoPreview video) video.TogglePlayback();
        else if (MarkdownScroll.Visibility == Visibility.Visible) MarkdownPreview.Focus();
        else if (!selected.IsFolder && VaultWorkspace.HasAssociatedApp(selected)) OpenAttachment();
        else if (!selected.IsFolder && Preview.Visibility == Visibility.Visible) Preview.Focus();
    }

    private void OpenAttachment(object sender, RoutedEventArgs e) => OpenAttachment();
    private void OpenAttachment() => TryVaultAction(() =>
    {
        using var process = Process.Start(new ProcessStartInfo(workspace.PathForAssociatedApp(selected))
        {
            UseShellExecute = true
        });
        ActivityRecorded?.Invoke("Vault file opened", selected.RelativePath);
    });

    private void Attach(object sender, RoutedEventArgs e)
    {
        var excerpt = MarkdownScroll.Visibility == Visibility.Visible ? MarkdownPreview.Selection.Text : Preview.SelectedText;
        if (string.IsNullOrWhiteSpace(excerpt))
        {
            SetStatus("Select text in this file first.");
            return;
        }
        if (selected.Note is not { Curated: true } && !Confirm("Attach this uncurated excerpt as context?", "Attach excerpt", "Attach")) return;
        AttachExcerptRequested?.Invoke(excerpt);
        ActivityRecorded?.Invoke("Vault excerpt attached", selected.Label);
    }

    private void Promote(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Mark this note as curated for trusted context?", "Promote note", "Promote")) return;
        TryVaultAction(() =>
        {
            var entry = TrackChange(workspace.PromoteNoteWithUndo(selected));
            Present(entry);
            SetStatus("Note promoted.");
            ActivityRecorded?.Invoke("Vault note marked curated", entry.RelativePath);
        });
    }

    private void ReloadVault(object sender, RoutedEventArgs e) => ReloadExplorer(selected.RelativePath);

    private void ReloadExplorer(string path)
    {
        ShowVaultTree();
        overview = [];
        BuildExplorer();
        Present(workspace.Describe(""));
        TryVaultAction(() => Reveal(path));
        RefreshOverview();
    }

    private bool orbitsPaused;

    private void ToggleOrbits(object sender, RoutedEventArgs e)
    {
        orbitsPaused = !Graph.Sleeping && !orbitsPaused;
        Graph.PauseOrbits(orbitsPaused);
        UpdateOrbitButton();
    }

    private void UpdateOrbitButton()
    {
        OrbitButton.Content = Graph.Sleeping ? "Wake" : orbitsPaused ? "Resume" : "Pause";
        OrbitButton.ToolTip = Graph.Sleeping
            ? "GPU saver paused idle orbits. Click to wake for four seconds."
            : "Pause or resume orbits. Hovering also pauses motion.";
    }

    private void FrameGraph(object sender, RoutedEventArgs e)
    {
        Graph.FrameSelection();
        Graph.Focus();
    }

    private void ResetGraph(object sender, RoutedEventArgs e) => Graph.ResetView();
    private bool EditingOrBusy()
    {
        if (editing) SetStatus("Save or cancel the current edit first.");
        if (busy) SetStatus("Wait for the current Vault operation to finish.");
        return editing || busy;
    }

    private bool Confirm(string message, string title, string action)
    {
        var body = new StackPanel { Margin = new Thickness(16, 12, 16, 16) };
        body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
        var accept = DialogAction(action);
        body.Children.Add(accept);
        var dialog = CreateVaultPrompt(title, body);
        accept.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true;
    }

    private void TryVaultAction(Action action)
    {
        try { action(); }
        catch (Exception ex) when (IsVaultError(ex)) { SetStatus(ex.Message); }
    }

    private void SetStatus(string message)
    {
        Status.Text = message;
        Status.Visibility = Visible(message.Length > 0);
    }

    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static string DisplayPath(string path) => path.Length == 0 ? "Vault" : "Vault / " + path.Replace("/", " / ");
    private static bool IsVaultError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or Win32Exception;
}
