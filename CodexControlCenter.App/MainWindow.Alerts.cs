using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed record Notice(string Chat,string Category,string Label,string Source,DateTimeOffset Time,
        string? Event,AppServerRequest? Request,int Count = 1);
    private readonly List<Notice> _notices = [];
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private Notice? _toast;
    private long _lastSystemAlert = -10000;

    private void InitializeAlerts()
    {
        _toastTimer.Tick += (_,_) => HideToast();
        Closed += (_,_) => HideToast();
        _viewModel.ObservationReceived += row =>
        {
            var failure = Operations.NeedsAttention(row);
            var completion = row.Kind == "TurnComplete" || row.Kind == "SubAgentActivity" && row.Title == "Subagent completed";
            if (!failure && !completion || row.Timestamp < DateTimeOffset.UtcNow.AddMinutes(-2)) return;
            var chat = _viewModel.OwnerOfThread(row.SessionId);
            if (chat is null) return;
            AddNotice(new(chat.Id, failure ? "Error" : "Complete", chat.Name, row.Source, row.Timestamp, row.Id,null));
        };
    }

    private void HideToast()
    {
        _toastTimer.Stop(); _toast = null; EventToast.Visibility = Visibility.Collapsed;
    }

    private void AddNotice(Notice notice)
    {
        bool grouped = false;
        if (notice.Request is null)
        {
            var old = _notices.FirstOrDefault(n => n.Chat == notice.Chat && n.Category == notice.Category && n.Request is null);
            if (old?.Event == notice.Event && old is not null) return;
            if (old is not null) { grouped = old == _toast; _notices.Remove(old); notice = notice with { Count = old.Count+1 }; }
        }
        _notices.Insert(0,notice);
        if (_notices.Count > 160 && _notices.LastOrDefault(n => n.Request is null) is { } last) _notices.Remove(last);
        if (grouped) _toast = notice;
        RefreshNotices();
        if (_preferences.QuietAlerts || notice.Category == "Complete" && !_preferences.CompletionAlerts ||
            notice.Category == "Error" && !_preferences.ErrorAlerts || _toast is { } recent &&
            recent.Chat == notice.Chat && recent.Category == notice.Category) return;
        if (_preferences.AlertSound)
        {
            try { System.Media.SystemSounds.Asterisk.Play(); }
            catch (Exception) { _viewModel.ReportStatus("Alert sound unavailable."); }
        }
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            if (_preferences.SystemAlerts && Environment.TickCount64 - _lastSystemAlert >= 10000 && Application.Current is App app)
            {
                _lastSystemAlert = Environment.TickCount64;
                try { app.ShowSystemAlert(notice.Category); }
                catch (Exception) { _viewModel.ReportStatus("Windows alert unavailable. Open Alerts to review."); }
            }
            return;
        }
        _toast = notice;
        ToastLabel.Text = $"{notice.Category}  /  {notice.Label}\n{notice.Time.LocalDateTime:T} · {notice.Source}  ↗";
        EventToast.SetResourceReference(BorderBrushProperty,notice.Category switch { "Error" => "Danger","Complete" => "Success",_ => "Warning" });
        EventToast.Visibility = Visibility.Visible;
        if (notice.Category == "Complete" && Options.Transitions && CanAnimate) FadeIn(EventToast);
        _toastTimer.Stop(); _toastTimer.Start();
    }

    private void RefreshNotices()
    {
        _notices.RemoveAll(n => n.Request is { } request && !_questions.Any(q => ReferenceEquals(q.Request,request)) &&
            !_approvals.Any(a => ReferenceEquals(a.Request,request)));
        if (_toast is not null && !_notices.Contains(_toast)) HideToast();
        AlertCenter.Content = _notices.Count == 0 ? "[ ALERTS ]" : $"[ ALERTS {_notices.Count} ]";
    }

    private void OpenToast_Click(object sender,RoutedEventArgs e) { if (_toast is { } n) OpenNotice(n); }
    private void OpenNotice(Notice n)
    {
        if (!_notices.Contains(n)) return;
        var chat = _viewModel.Sessions.FirstOrDefault(c => c.Id == n.Chat);
        if (chat is null) { _viewModel.ReportStatus("Chat outside the current list. Clear the session filter."); return; }
        _viewModel.SelectedSession = chat;
        if (_viewModel.SelectedSession?.Id != n.Chat) return;
        if (n.Request is not null)
        {
            ShowTool(ConversationTab); UpdateAttentionCount();
            if (_questions.FirstOrDefault(q => ReferenceEquals(q.Request,n.Request)) is { } question) QuestionList.SelectedItem = question;
            if (_approvals.FirstOrDefault(a => ReferenceEquals(a.Request,n.Request)) is { } approval) ApprovalList.SelectedItem = approval;
        }
        else if (n.Category=="Draft") ShowPromptQueue();
        else if (_viewModel.ActivityFeed.FirstOrDefault(row => row.Id == n.Event) is { } row)
        { _viewModel.SelectedEvent = row; ShowTool(DetailTab); }
        else ShowTool(ConversationTab);
        _notices.Remove(n); RefreshNotices();
    }

    private void AlertCenter_Click(object sender,RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = AlertCenter };
        foreach (var notice in _notices)
        {
            var item = new MenuItem { Header = $"{notice.Time.LocalDateTime:T}  {notice.Category}  /  {notice.Label}  ×{notice.Count}", ToolTip = notice.Source };
            item.Click += (_,_) => OpenNotice(notice);
            menu.Items.Add(item);
        }
        if(_notices.Any(n=>n.Request is null))
        {
            var clear = new MenuItem {Header="Dismiss notifications · keep pending requests"};
            clear.Click+=(_,_)=>{_notices.RemoveAll(n=>n.Request is null);RefreshNotices();};
            menu.Items.Add(clear);
        }
        var attention = new MenuItem { Header = "Review chat attention…" };
        attention.Click += (_,_) => OpenOperations("Attention");
        menu.Items.Add(attention);
        menu.IsOpen = true;
    }
}
