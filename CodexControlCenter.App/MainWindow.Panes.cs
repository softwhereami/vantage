using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    internal sealed record PaneLayout(int Count, string?[] Slots, string Nickname, double Width, double Height, int Target = 0);
    private int _paneCount = 2, _targetSlot;
    private bool _focusChat;
    private string? _paneFile;
    private string?[] _slots = new string?[4];
    private string _nickname = CodexPaths.ProfileName;
    private double _paneWidth = .5, _paneHeight = .5;
    private int _movingSlot = -1;
    private CancellationTokenSource? _paneLoads;
    private readonly Dictionary<string, ObservableCollection<ActivityEvent>> _paneEvents = [];


    private void InitializePanes(bool persist)
    {
        RestorePaneLayout(persist ? Path.Combine(CodexPaths.AppData,"conversation-panes.dat") : null);
        DrawPanes();
        InitializeAccountBridge();
        _viewModel.ObservationReceived += row =>
        {
            var chat = _viewModel.OwnerOfThread(row.SessionId);
            if (chat is null || !_paneEvents.TryGetValue(chat.Id, out var list)) return;
            var existing = list.FirstOrDefault(item => item.Id == row.Id || item.Id == row.Id + ":started");
            if (existing is not null) list.Remove(existing);
            list.Add(row);
            if (list.Count > 150) list.RemoveAt(0);
        };
        _viewModel.HistoryChanged += id =>
        {
            var chat = _viewModel.OwnerOfThread(id);
            if (chat is not null && _paneEvents.ContainsKey(chat.Id) && _paneLoads is { } load)
                _ = LoadPaneAsync(chat.Id,load.Token);
        };
        ChatGrid.SizeChanged += (_, e) =>
        {
            if (_paneCount > 1 && (e.PreviousSize.Width < 530) != (e.NewSize.Width < 530)) DrawPanes();
        };
        Closed += (_,_) => _paneLoads?.Cancel();
    }

    private void RestorePaneLayout(string? file)
    {
        _paneFile = file;
        if (file is not null && File.Exists(file))
        {
            try
            {
                if (new FileInfo(file).Length > 8192) throw new InvalidDataException();
                var layout = JsonSerializer.Deserialize<PaneLayout>(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser));
                if (layout is not { Count: >= 1 and <= 4, Slots.Length: 4, Nickname.Length: <= 40 } ||
                    layout.Slots.Any(id => id is not null && !Guid.TryParse(id,out _) && !IsOtherKey(id)) ||
                    layout.Slots.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count() != layout.Slots.OfType<string>().Count() ||
                    layout.Target < 0 || layout.Target >= layout.Count) throw new InvalidDataException();
                _targetSlot = layout.Target; _slots = layout.Slots; _paneCount = layout.Count; _nickname = layout.Nickname;
                _paneWidth = Math.Clamp(layout.Width,.2,.8); _paneHeight = Math.Clamp(layout.Height,.2,.8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException)
            { _paneFile = null; _viewModel.ReportStatus("Could not restore conversation layout. Saved file left untouched."); }
        }
    }

    private void SavePanes()
    {
        if (_paneFile is not { } file) return;
        try
        {
            var layout = new PaneLayout(_paneCount,_slots,_nickname,_paneWidth,_paneHeight,_targetSlot);
            var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(layout),null,DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file + ".tmp", data);
            File.Move(file + ".tmp",file,true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        { _viewModel.ReportStatus("Could not save pane layout."); }
    }

    private void PaneMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = PaneMenu();
        menu.PlacementTarget = (Button)sender;
        menu.IsOpen = true;
    }

    private ContextMenu PaneMenu()
    {
        var menu = new ContextMenu();
        void Entry(string text,Action run)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_,_) => run();
            menu.Items.Add(item);
        }
        for (int i = 1; i <= 4; i++)
        {
            int count = i;
            var item = new MenuItem { Header = count == 1 ? "1 pane · single chat" : $"{count} panes",
                IsCheckable = true, IsChecked = count == _paneCount };
            item.Click += (_,_) => SetPaneCount(count);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        if (_paneCount > 1) Entry(_focusChat ? "Restore grid" : "Focus recipient", () => { _focusChat = !_focusChat; DrawPanes(); });
        Entry("Connect account panes…",ShowAccountBridge);
        Entry("Prompt queue…",ShowPromptQueue);
        Entry("Party · host or join…",ShowParty);
        Entry("Account nickname…", () =>
        {
            var name = new TextBox { Text = _nickname, MaxLength = 40 };
            if (LocalDialog(CodexPaths.ProfileName,"Save",new StackPanel { Children = { name } }).ShowDialog() != true) return;
            _nickname = string.IsNullOrWhiteSpace(name.Text) ? CodexPaths.ProfileName : name.Text.Trim();
            SavePanes(); DrawPanes();
        });
        return menu;
    }

    private void SetPaneCount(int count)
    {
        if (count is < 1 or > 4) return;
        _paneCount = count; _focusChat = false;
        if (_targetSlot >= count) SwapSlots(_targetSlot,0);
        SelectPaneRecipient();
        if (_viewModel.SelectedSession is null) SavePanes();
    }

    private void SelectPaneRecipient()
    {
        if (_viewModel.SelectedSession is { } chat)
        {
            int existing = Array.IndexOf(_slots,chat.Id);
            if (existing >= 0 && existing < _paneCount) _targetSlot = existing;
            else
            {
                if (existing >= 0) _slots[existing] = null;
                _slots[_targetSlot] = chat.Id;
            }
            SavePanes();
        }
        DrawPanes();
    }

    private void SwapSlots(int left, int right)
    {
        (_slots[left],_slots[right]) = (_slots[right],_slots[left]);
        if (left == _targetSlot) _targetSlot = right;
        else if (right == _targetSlot) _targetSlot = left;
    }

    private void PutChat(int slot, SessionInfo chat)
    {
        if (!_viewModel.Sessions.Any(x => x.Id == chat.Id) || chat.IsSubagent) return;
        var existing = Array.IndexOf(_slots, chat.Id);
        if (existing >= _paneCount) { _slots[existing] = null; existing = -1; }
        if (existing >= 0) SwapSlots(existing,slot);
        else if (_targetSlot == slot) { _viewModel.SelectedSession = chat; return; }
        else _slots[slot] = chat.Id;
        SavePanes(); DrawPanes();
    }

    private readonly Dictionary<string,int> _loadVersions = [];
    private async Task LoadPaneAsync(string id, CancellationToken token)
    {
        var version = _loadVersions[id] = _loadVersions.GetValueOrDefault(id) + 1;
        try
        {
            var history = await _viewModel.PaneHistoryAsync(id,token);
            if (token.IsCancellationRequested || _loadVersions.GetValueOrDefault(id) != version || !_paneEvents.TryGetValue(id,out var rows)) return;
            var combined = rows.Concat(history).DistinctBy(x => x.Id).OrderBy(x => x.Timestamp).TakeLast(150).ToArray();
            if (rows.SequenceEqual(combined)) return;
            rows.Clear(); foreach (var row in combined) rows.Add(row);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!token.IsCancellationRequested) _viewModel.ReportStatus("Pane history is unavailable. Select the chat to reconnect."); }
    }

    private void DrawPanes()
    {
        PaneButton.Content = $"PANES {_paneCount}";
        PaneButton.ToolTip = _paneCount == 1 ? "Single chat. Choose up to four conversation panes." :
            $"{_paneCount} conversations. Choose 1 pane to return to a single chat.";
        System.Windows.Automation.AutomationProperties.SetName(PaneButton, PaneButton.ToolTip.ToString());
        _paneLoads?.Cancel(); _paneLoads?.Dispose(); _paneLoads = new();
        _loadVersions.Clear(); _paneEvents.Clear(); _otherReaders.Clear();
        if (_conversation.Parent is DockPanel previous) previous.Children.Remove(_conversation);
        ChatGrid.Children.Clear(); ChatGrid.ColumnDefinitions.Clear(); ChatGrid.RowDefinitions.Clear();
        ConversationHost.Content = null;
        if (_paneCount == 1)
        {
            ChatGrid.Children.Add(ConversationHost); ConversationHost.Content = _conversation; return;
        }
        var compact = _focusChat || ChatGrid.ActualWidth < 530;
        static GridLength Star(double weight) => new(weight,GridUnitType.Star);
        void Place(UIElement element,int col,int row)
        {
            Grid.SetColumn(element,col); Grid.SetRow(element,row); ChatGrid.Children.Add(element);
        }
        if (!compact)
        {
            foreach (double width in new[]{ _paneWidth,0,1-_paneWidth })
                ChatGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(5) : Star(width), MinWidth = width == 0 ? 5 : 210 });
            if (_paneCount > 2)
            {
                foreach (double height in new[]{ _paneHeight,0,1-_paneHeight })
                    ChatGrid.RowDefinitions.Add(new RowDefinition { Height = height == 0 ? new GridLength(5) : Star(height) });
                var horizontal = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 5 };
                horizontal.DragCompleted += (_,_) => { _paneHeight = Math.Clamp(ChatGrid.RowDefinitions[0].ActualHeight / Math.Max(1,ChatGrid.ActualHeight - 5),.2,.8); SavePanes(); };
                Grid.SetColumnSpan(horizontal,3); Place(horizontal,0,1);
            }
            var vertical = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, VerticalAlignment = VerticalAlignment.Stretch, Width = 5 };
            vertical.DragCompleted += (_,_) => { _paneWidth = Math.Clamp(ChatGrid.ColumnDefinitions[0].ActualWidth / Math.Max(1,ChatGrid.ActualWidth - 5),.2,.8); SavePanes(); };
            if (_paneCount > 2) Grid.SetRowSpan(vertical,3);
            Place(vertical,1,0);
        }
        var tabs = new UniformGrid { Rows = 1 };
        for (int i = 0; i < _paneCount; i++)
        {
            int slot = i;
            bool selected = i == _targetSlot;
            var chat = selected ? _viewModel.SelectedSession : _viewModel.Sessions.FirstOrDefault(x => x.Id == _slots[slot]);
            var remoteKey = !selected && IsOtherKey(_slots[slot]) ? _slots[slot] : null;
            var remote = remoteKey is null ? null : _otherChats.GetValueOrDefault(remoteKey);
            var panel = new DockPanel();
            var frame = new Border { BorderThickness = new Thickness(selected ? 2 : 1), Child = panel, AllowDrop = true };
            void Highlight(bool hover) => frame.SetResourceReference(Border.BorderBrushProperty, hover ? "Warning" : selected ? "Accent" : "Line");
            Highlight(false);
            var header = new DockPanel();
            var pick = new Button { Content = "⌄", ToolTip = "Choose chat for pane " + (i+1) };
            pick.Click += (_,_) =>
            {
                var menu = new ContextMenu { PlacementTarget = pick };
                foreach (var candidate in _viewModel.Sessions.Where(x => !x.IsSubagent))
                {
                    var item = new MenuItem { Header = candidate.Name, ToolTip = candidate.Id };
                    item.Click += (_,_) => PutChat(slot,candidate);
                    menu.Items.Add(item);
                }
                if(!selected)
                {
                    foreach(var peer in _otherChats.Values)
                    {
                        var option=new MenuItem {Header=$"Account {peer.Profile} / {peer.Name}"};
                        option.Click+=(_,_)=>PinOther(slot,peer);
                        menu.Items.Add(option);
                    }
                    var connect=new MenuItem {Header="Connect account panes…"};
                    connect.Click+=(_,_)=>ShowAccountBridge();
                    menu.Items.Add(connect);
                }
                if (menu.Items.Count > 0) menu.IsOpen = true;
            };
            DockPanel.SetDock(pick,Dock.Right); header.Children.Add(pick);
            string label = (selected ? "TO  " : "") + _nickname + " / " + (chat?.Name ?? "Choose chat");
            if(remoteKey!=null) label=$"Account {OtherProfile} / {remote?.Name ?? "Disconnected"}";
            var title = new Button { Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = label + "\n" + chat?.Id, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            title.Click += (_,_) => { if (chat is not null && !selected && _viewModel.Sessions.Any(x => x.Id == chat.Id)) _viewModel.SelectedSession = chat; };
            if(remoteKey!=null) title.Click+=(_,_)=>{if(remote!=null) QueueForOther(remote); else ShowAccountBridge();};
            Point? from = null;
            title.PreviewMouseLeftButtonDown += (_,e) => from = e.GetPosition(title);
            title.PreviewMouseMove += (_,e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || from is null || (e.GetPosition(title)-from.Value).Length < 8) return;
                from = null; _movingSlot = slot;
                try { DragDrop.DoDragDrop(title,new DataObject("Vantage.Slot",slot),DragDropEffects.Move); }
                finally { _movingSlot = -1; }
            };
            header.Children.Add(title);
            void Target(UIElement zone)
            {
                zone.AllowDrop = true;
                zone.DragOver += (_,e) =>
                {
                    if (!IsInternalSessionDrop(e) && _movingSlot < 0) return;
                    Highlight(true); e.Effects = DragDropEffects.Move; e.Handled = true;
                };
                zone.DragLeave += (_,_) => Highlight(false);
                zone.Drop += (_,e) =>
                {
                    Highlight(false);
                    if (IsInternalSessionDrop(e) && _dragSession is { } dropped) PutChat(slot,dropped);
                    else if (_movingSlot >= 0 && _movingSlot < _paneCount)
                    { SwapSlots(_movingSlot,slot); SavePanes(); DrawPanes(); }
                    else return;
                    e.Handled = true;
                };
            }
            if (compact)
            {
                tabs.Children.Add(header); Target(header);
                if (!selected) continue;
                DockPanel.SetDock(tabs,Dock.Top); panel.Children.Add(tabs);
            }
            else { DockPanel.SetDock(header,Dock.Top); panel.Children.Add(header); Target(frame); }
            if (selected) panel.Children.Add(_conversation);
            else if (remoteKey!=null) panel.Children.Add(OtherChatReader(remoteKey));
            else if (chat is not null)
            {
                var reader = new ConversationPane();
                var events = _paneEvents[chat.Id] = [];
                reader.Bind(events);
                var state = _viewModel.ResumeFor(chat.Id);
                reader.ResetView(state.TranscriptEnd,state.TranscriptOffset);
                reader.PositionChanged += (end,offset) =>
                {
                    if (_paneEvents.GetValueOrDefault(chat.Id) == events && reader.IsVisible)
                        _viewModel.StoreReaderPosition(chat.Id,end,offset);
                };
                panel.Children.Add(reader); _ = LoadPaneAsync(chat.Id,_paneLoads.Token);
            }
            else
            {
                var empty = new Grid();
                empty.SetResourceReference(Panel.BackgroundProperty, "Hatching");
                var choose = new Button { Content = "+  Choose chat", HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, ToolTip = pick.ToolTip };
                choose.Click += (_, _) => pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                empty.Children.Add(choose);
                panel.Children.Add(empty);
            }
            if (i == 2 && _paneCount == 3 && !compact) Grid.SetColumnSpan(frame,3);
            Place(frame,compact ? 0 : i%2*2,compact ? 0 : i/2*2);
        }
    }
}
