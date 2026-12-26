using System.IO;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class ConversationPane : UserControl
{
    private static readonly HashSet<string> ActionKinds = new(StringComparer.Ordinal)
    {
        "CommandExecution", "FileChange", "SubAgentActivity", "ToolCall", "WebSearch",
        "ImageView", "UserImages", "FileRead", "ImageGeneration", "Plan", "Review", "Permission", "Error", "ContextCompaction", "McpToolCall", "SideQuestion"
    };

    private readonly ObservableCollection<TranscriptRow> _rows = [];
    private const int PageSize = 60;
    private ActivityEvent[] _events = [];
    private string? _pageEnd;
    private ObservableCollection<ActivityEvent>? _source;
    private Func<string, CancellationToken, Task<string?>>? _lookupDetails;
    private Action<string, int>? _openLocalFile;
    private Func<string, string?>? _resolvePreviewFile;
    private Action<ActivityEvent>? _viewChanges;
    private Action<ActivityEvent, RecordedFileChange>? _undoChange;
    private Action<string>? _handoffSelection;
    private Action<string>? _revealLocalFile;
    private TranscriptRow? _live;
    private CancellationTokenSource? _lookupLifetime;
    private bool _refreshQueued;
    private bool _followLatest = true;
    private bool _scrollQueued;
    private int _viewGeneration;
    private (string End, double Offset)? _restorePosition;
    public event Action<string?, double>? PositionChanged;

    public ConversationPane()
    {
        InitializeComponent();
        Transcript.ItemsSource = _rows;
        IsVisibleChanged += (_, _) => { if (IsVisible) FollowLatest(); };
    }

    public void Bind(ObservableCollection<ActivityEvent> events,
        Func<string, CancellationToken, Task<string?>>? lookupDetails = null,
        Action<string, int>? openLocalFile = null, Action<ActivityEvent>? viewChanges = null,
        Action<ActivityEvent, RecordedFileChange>? undoChange = null, Func<string, string?>? resolvePreviewFile = null,
        Action<string>? handoffSelection = null, Action<string>? revealLocalFile = null)
    {
        if (_source is not null)
            CollectionChangedEventManager.RemoveHandler(_source, EventsChanged);
        _source = events;
        _lookupDetails = lookupDetails;
        _openLocalFile = openLocalFile;
        _viewChanges = viewChanges;
        _undoChange = undoChange;
        _resolvePreviewFile = resolvePreviewFile;
        _handoffSelection = handoffSelection;
        _revealLocalFile = revealLocalFile;
        CollectionChangedEventManager.AddHandler(events, EventsChanged);
        ResetView();
    }

    private Dictionary<(string Thread,string Event),MainWindow.PendingWidget[]> _inline = [];
    private bool _showCards = true;
    internal event RoutedEventHandler? ReviewCard;
    internal event RoutedEventHandler? PinCard;
    private void ReviewCard_Click(object sender,RoutedEventArgs e) => ReviewCard?.Invoke(sender,e);
    private void PinCard_Click(object sender,RoutedEventArgs e) => PinCard?.Invoke(sender,e);

    internal void SetInlineWidgets(Dictionary<(string Thread,string Event),MainWindow.PendingWidget[]> cards)
    {
        _inline = cards;
        RefreshCards();
    }

    internal void ShowInlineWidgets(bool visible)
    {
        _showCards = visible;
        RefreshCards();
    }

    private void RefreshCards()
    {
        foreach (var row in _rows)
        {
            if (row.Event is not { Kind:"AgentMessage" } source) continue;
            row.SetCards(_showCards ? _inline.GetValueOrDefault((source.SessionId,source.Id)) : null);
        }
    }

    public event Action<ActivityEvent>? EditAsNew;
    private void EditAsNew_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu
            { PlacementTarget: ConversationMessageBody { DataContext: TranscriptRow { Event: { Kind: "UserMessage" } message } } })
            EditAsNew?.Invoke(message);
    }

    private void MessageMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu && menu.PlacementTarget is ConversationMessageBody body)
        {
            ((MenuItem)menu.Items[3]).Visibility = EditAsNew is not null && body.DataContext is TranscriptRow { Event.Kind: "UserMessage" }
                ? Visibility.Visible : Visibility.Collapsed;
            ((MenuItem)menu.Items[1]).IsEnabled = _handoffSelection is not null && !body.Selection.IsEmpty;
            ((MenuItem)menu.Items[2]).Visibility = body.SelectionAttachmentReveal is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void RevealSelectedAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu
            { PlacementTarget: ConversationMessageBody body })
            body.SelectionAttachmentReveal?.Invoke();
    }

    private void HandoffSelection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu
            { PlacementTarget: ConversationMessageBody body } && !body.Selection.IsEmpty)
            _handoffSelection?.Invoke(body.Selection.Text);
    }

    public void ResetView(string? end = null, double offset = 0)
    {
        _viewGeneration++;
        _restorePosition = end is null ? null : (end, offset);
        _lookupLifetime?.Cancel();
        _lookupLifetime?.Dispose();
        _lookupLifetime = null;
        _pageEnd = null;
        _events = [];
        _rows.Clear();
        _live = null;
        _followLatest = true;
        LatestButton.Visibility = Visibility.Collapsed;
        QueueRefresh();
    }

    public void SetLiveResponse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            if (_live is null) return;
            _rows.Remove(_live);
            _live = null;
        }
        else if (_live is null)
        {
            _live = new TranscriptRow(text, _openLocalFile);
            if (_pageEnd is null) _rows.Add(_live);
        }
        else
        {
            _live.SetLiveText(text);
        }
        UpdateEmptyState();
        FollowLatest();
    }

    private void EventsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.InvokeAsync(RefreshRows, DispatcherPriority.DataBind);
    }

    private void RefreshRows()
    {
        _refreshQueued = false;
        if (_source is null) return;

        _events = _source.Where(e => e.Kind is "UserMessage" or "AgentMessage" || ActionKinds.Contains(e.Kind))
            .DistinctBy(e => e.Id).ToArray();
        if (_restorePosition is { } position && _events.Any(x => x.Id == position.End))
        {
            _restorePosition = null;
            _pageEnd = position.End == _events[^1].Id ? null : position.End;
            _followLatest = false;
            var generation = _viewGeneration;
            Dispatcher.InvokeAsync(() =>
            {
                if (generation == _viewGeneration && !_followLatest)
                    TranscriptScroll.ScrollToVerticalOffset(position.Offset);
            }, DispatcherPriority.Loaded);
        }
        RenderPage();
    }

    private int PageEndIndex()
    {
        if (_pageEnd is null) return _events.Length;
        var index = Array.FindIndex(_events, item => item.Id == _pageEnd);
        if (index >= 0) return index + 1;
        _pageEnd = null;
        return _events.Length;
    }

    private void RenderPage()
    {
        var end = PageEndIndex();
        var start = Math.Max(0, end - PageSize);
        var events = _events.AsSpan(start, end - start).ToArray();
        EarlierMessages.Visibility = start > 0 ? Visibility.Visible : Visibility.Collapsed;
        LaterMessages.Visibility = _pageEnd is not null ? Visibility.Visible : Visibility.Collapsed;
        if (_pageEnd is not null) LatestButton.Visibility = Visibility.Visible;
        if (_live is not null && _pageEnd is not null) _rows.Remove(_live);
        var ids = events.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        for (var index = _rows.Count - 1; index >= 0; index--)
        {
            if (_rows[index].Event is { } old && !ids.Contains(old.Id))
                _rows.RemoveAt(index);
        }

        for (var index = 0; index < events.Length; index++)
        {
            var item = events[index];
            if (index < _rows.Count && _rows[index].Event == item) continue;
            var previous = -1;
            for (var candidate = index; candidate < _rows.Count; candidate++)
            {
                if (_rows[candidate].Event?.Id == item.Id)
                {
                    previous = candidate;
                    break;
                }
            }

            if (previous < 0)
                _rows.Insert(index, new TranscriptRow(item, _openLocalFile, _revealLocalFile, _resolvePreviewFile));
            else
            {
                if (previous != index) _rows.Move(previous, index);
                if (_rows[index].Event != item)
                    _rows[index] = new TranscriptRow(item, _openLocalFile, _revealLocalFile, _resolvePreviewFile);
            }
        }

        if (_live is not null && _pageEnd is null && !_rows.Contains(_live)) _rows.Add(_live);
        if (_inline.Count != 0) RefreshCards();
        UpdateEmptyState();
        FollowLatest();
    }

    private void UpdateEmptyState() => EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void EarlierMessages_Click(object sender, RoutedEventArgs e)
    {
        var end = Math.Max(0, PageEndIndex() - PageSize);
        if (end == 0) return;
        _pageEnd = _events[end - 1].Id;
        _followLatest = false;
        RenderPage();
        TranscriptScroll.ScrollToEnd();
    }

    private void LaterMessages_Click(object sender, RoutedEventArgs e)
    {
        var end = PageEndIndex() + PageSize;
        _pageEnd = end < _events.Length ? _events[end - 1].Id : null;
        _followLatest = false;
        RenderPage();
        TranscriptScroll.ScrollToHome();
    }

    private void Transcript_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource) || sender is not ScrollViewer viewer) return;
        if (_pageEnd is null && Math.Abs(e.ExtentHeightChange) < .5 &&
            Math.Abs(e.ViewportHeightChange) < .5 && Math.Abs(e.VerticalChange) >= .5)
            _followLatest = IsAtEnd(viewer);
        LatestButton.Visibility = _followLatest || _pageEnd is null && IsAtEnd(viewer) ? Visibility.Collapsed : Visibility.Visible;
        if (Math.Abs(e.ExtentHeightChange) >= .5 || Math.Abs(e.ViewportHeightChange) >= .5) FollowLatest();
        else if (Math.Abs(e.VerticalChange) >= .5 && _events.Length > 0 && IsVisible)
        {
            _restorePosition = null;
            PositionChanged?.Invoke(_followLatest ? null : _pageEnd ?? _events[^1].Id, _followLatest ? 0 : viewer.VerticalOffset);
        }
    }

    private static bool IsAtEnd(ScrollViewer viewer) => viewer.ScrollableHeight - viewer.VerticalOffset <= 24;

    private void FollowLatest()
    {
        if (!_followLatest || _scrollQueued || !IsVisible) return;
        _scrollQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _scrollQueued = false;
            if (_followLatest && IsVisible) TranscriptScroll.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private void Latest_Click(object sender, RoutedEventArgs e)
    {
        _pageEnd = null;
        _restorePosition = null;
        PositionChanged?.Invoke(null, 0);
        _followLatest = true;
        RenderPage();
        LatestButton.Visibility = Visibility.Collapsed;
        FollowLatest();
    }

    private void OpenChangedFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecordedFileChange file }) _openLocalFile?.Invoke(file.Path, file.Line);
    }

    private void ViewChanges_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TranscriptRow { Event: { } item } }) _viewChanges?.Invoke(item);
    }

    private void UndoChange_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TranscriptRow { Event: { } item, SingleUndo: { } file } })
            _undoChange?.Invoke(item, file);
    }

    private void MoreFiles_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TranscriptRow row }) row.ToggleFiles();
    }

    private async void ToggleRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TranscriptRow { Event: { } item } row }) return;
        _followLatest = false;
        row.Toggle();
        if (row.Expanded && item.Kind == "ImageView" && row.PreviewImage is null &&
            _resolvePreviewFile?.Invoke(item.Detail.Trim()) is { } imagePath &&
            Path.GetExtension(imagePath).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp")
            row.SetPreviewImage(imagePath, ConversationPreview.LoadImage(imagePath, 360));
        if (!row.Expanded || row.FullTextLoaded || _lookupDetails is null) return;

        _lookupLifetime ??= new CancellationTokenSource();
        var token = _lookupLifetime.Token;
        row.SetLoading(true);
        try
        {
            var full = await _lookupDetails(item.Id, token);
            if (!token.IsCancellationRequested) row.SetFullText(full ?? item.Detail);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) row.ReportError("Could not load the full recorded text.");
        }
        finally { row.SetLoading(false); }
    }

    private void OpenImagePreview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TranscriptRow { PreviewImagePath: { } path } })
            _openLocalFile?.Invoke(path, 1);
    }

    private void RevealImagePreview_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button { DataContext: TranscriptRow { PreviewImagePath: { } path } } && _revealLocalFile is { } reveal)
        {
            e.Handled = true;
            reveal(path);
        }
    }

    private sealed class TranscriptRow : INotifyPropertyChanged
    {
        private const int PreviewLength = 1400;
        private const int PreviewLines = 12;
        private readonly string _preview;
        private string _fullText;
        private bool _loading;

        public TranscriptRow(ActivityEvent activity, Action<string, int>? openLocalFile, Action<string>? revealLocalFile,
            Func<string, string?>? resolveImage)
        {
            Event = activity;
            OpenLocalFile = openLocalFile;
            RevealLocalFile = revealLocalFile;
            ResolveImage = resolveImage;
            Role = activity.Kind switch { "UserMessage" => "User", "AgentMessage" => "Assistant", _ => "Activity" };
            Changes = RecordedFileChange.From(activity);
            FullHeading = Changes.Count > 0 ? $"Edited {Changes.Count} {(Changes.Count == 1 ? "file" : "files")}" :
                Role switch { "User" => "You", "Assistant" => "Codex", _ => activity.Title };
            Heading = FullHeading.ReplaceLineEndings(" ");
            Time = activity.Timestamp.LocalDateTime.ToString("HH:mm:ss");
            FullTime = activity.Timestamp.LocalDateTime.ToString("f");
            _fullText = DisplayText(activity.Detail);
            _preview = MakePreview(_fullText);
            HasToggle = !HasChanges && activity.Kind != "UserImages" && (Role == "Activity" || _preview != _fullText);
        }

        public TranscriptRow(string liveText, Action<string, int>? openLocalFile)
        {
            Role = "Assistant";
            Heading = FullHeading = "Codex · Live";
            Time = FullTime = "";
            OpenLocalFile = openLocalFile;
            _preview = "";
            _fullText = liveText;
        }

        public System.Windows.Media.Imaging.BitmapSource? PreviewImage { get; private set; }
        public string? PreviewImagePath { get; private set; }
        public bool HasPreviewImage => Expanded && PreviewImage is not null;
        public bool IsLive => Event is null || Event.Source == "Codex live activity";
        public string SourceLabel => IsLive ? "LIVE" : "RECORDED";
        public bool IsActivity => Role == "Activity";
        public bool IsError => Event?.Kind == "Error" || Event?.ExitCode is not (null or 0);
        public string JournalSource => Role switch { "User" => "USER", "Assistant" => "CODEX", _ => "EVENT" };
        public void SetPreviewImage(string path, System.Windows.Media.Imaging.BitmapSource? image)
        {
            PreviewImagePath = path;
            PreviewImage = image;
            Notify(nameof(PreviewImage));
            Notify(nameof(HasPreviewImage));
        }
        public ActivityEvent? Event { get; }
        public Action<string, int>? OpenLocalFile { get; }
        public Action<string>? RevealLocalFile { get; }
        public Func<string, string?>? ResolveImage { get; }
        public string Role { get; }
        public MainWindow.PendingWidget[]? Cards { get; private set; }
        public void SetCards(MainWindow.PendingWidget[]? cards)
        {
            if (ReferenceEquals(Cards,cards)) return;
            Cards=cards;
            Notify(nameof(Cards));
        }
        public string Heading { get; }
        public string FullHeading { get; }
        public string Time { get; }
        public string FullTime { get; }
        public bool HasToggle { get; }
        private IReadOnlyList<RecordedFileChange> Changes { get; } = [];
        public bool HasChanges => Changes.Count > 0;
        public RecordedFileChange? SingleUndo => Changes is [{ CanPreviewUndo: true } file] ? file : null;
        public bool HasSingleUndo => SingleUndo is not null;
        public bool HasMoreFiles => Changes.Count > 3;
        public string TotalAdded => Changes.Sum(file => file.Added) is var total && total > 0 ? $"+{total}" : "";
        public string TotalRemoved => Changes.Sum(file => file.Removed) is var total && total > 0 ? $"-{total}" : "";
        public IEnumerable<RecordedFileChange> VisibleFiles => _allFiles ? Changes : Changes.Take(3);
        public string MoreFilesLabel => _allFiles ? "Show fewer files" :
            Changes.Count == 4 ? "Show 1 more file" : $"Show {Changes.Count - 3} more files";
        private bool _allFiles;

        public void ToggleFiles()
        {
            _allFiles = !_allFiles;
            Notify(nameof(VisibleFiles));
            Notify(nameof(MoreFilesLabel));
        }
        public bool Expanded { get; private set; }
        public bool FullTextLoaded { get; private set; }
        public bool CanToggleMode => !_loading;
        public string BodyText => Event is null || Event.Kind == "UserImages" || Expanded
            ? Role == "Activity" && FullTextLoaded && string.IsNullOrWhiteSpace(_fullText)
                ? "No additional details were recorded."
                : _fullText
            : Role == "Activity" && Event.Kind != "Error" ? "" : _preview;
        public ConversationMessageFormat BodyFormat => Event is null ? ConversationMessageFormat.Streaming
            : Role == "Activity" && Event.Kind != "UserImages" ? ConversationMessageFormat.Plain : ConversationMessageFormat.Markdown;
        public bool HasBody => !string.IsNullOrWhiteSpace(BodyText);
        public string LoadError { get; private set; } = "";
        public string ToggleLabel => _loading ? "Loading…" : Role == "Activity"
            ? Expanded ? "Hide details" : "View details"
            : Expanded ? "See less" : "See more";

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Toggle()
        {
            Expanded = !Expanded;
            LoadError = "";
            Notify(nameof(LoadError));
            Notify(nameof(ToggleLabel));
            NotifyBody();
        }

        public void SetLoading(bool loading)
        {
            _loading = loading;
            Notify(nameof(CanToggleMode));
            Notify(nameof(ToggleLabel));
        }

        public void SetFullText(string text)
        {
            FullTextLoaded = true;
            _fullText = DisplayText(text);
            NotifyBody();
        }

        private string DisplayText(string text) =>
            Role == "Assistant" ? SessionActionWidget.DisplayMessage(text) : text;

        public void SetLiveText(string text)
        {
            if (_fullText == text) return;
            _fullText = text;
            NotifyBody();
        }

        public void ReportError(string error)
        {
            LoadError = error;
            Notify(nameof(LoadError));
        }

        private void NotifyBody()
        {
            Notify(nameof(HasPreviewImage));
            Notify(nameof(BodyText));
            Notify(nameof(HasBody));
        }

        private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

        private static string MakePreview(string text)
        {
            var length = Math.Min(text.Length, PreviewLength);
            var lines = 0;
            for (var index = 0; index < length; index++)
            {
                if (text[index] == '\n' && ++lines == PreviewLines)
                {
                    length = index;
                    break;
                }
            }
            if (length == text.Length) return text;
            if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
            return text[..length].TrimEnd() + "…";
        }
    }
}

