using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed class PendingQuestion(CodexAppServerConnection connection, AppServerRequest request, UserInputRequest form)
    {
        public CodexAppServerConnection Connection { get; } = connection;
        public AppServerRequest Request { get; } = request;
        public UserInputRequest Form { get; } = form;
        public Dictionary<string, string> Answers { get; } = new(StringComparer.Ordinal);
        public int Page { get; set; }
        public bool Sending { get; set; }
        public string Title => (Form.IsBlocking ? "Answer needed" : "Question") + " · " + Form.Questions[0].Header;
    }

    private readonly Queue<(string Chat, string Summary)> _answerHistory = new();

    private void ShowAnswerHistory(object sender, RoutedEventArgs e)
    {
        var history = _answerHistory.Where(x => x.Chat == _viewModel.SelectedSession?.Id).Reverse().Select(x => x.Summary);
        var text = new TextBox { Text = string.Join("\n\n", history.DefaultIfEmpty("No replies sent in this window.")),
            IsReadOnly = true, MaxHeight = 290, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
        LocalDialog("Submitted answers · current chat", "Close", new StackPanel { Children = { text } }).ShowDialog();
    }

    private readonly List<PendingQuestion> _questions = [];
    private PendingQuestion? _visibleQuestion;
    private FrameworkElement? _answerInput;
    private string? _answerChoice;

    private void AddQuestion(CodexAppServerConnection connection, AppServerRequest request, UserInputRequest form)
    {
        _questions.Add(new(connection, request, form));
        if (_viewModel.RequestOwner(connection) is { } owner)
            AddNotice(new(owner.Id,"Question",owner.Name,"Codex",DateTimeOffset.Now,null,request));
        WatchRequests(connection);
        UpdateQuestions();
    }

    private readonly HashSet<CodexAppServerConnection> _requestSources = [];
    private void WatchRequests(CodexAppServerConnection connection)
    {
        if (!_requestSources.Add(connection)) return;
        connection.NotificationReceived += OnQuestionNotification;
        connection.Disconnected += OnQuestionDisconnected;
    }

    private void OnQuestionNotification(string method, System.Text.Json.JsonElement parameters)
    {
        if (method == "serverRequest/resolved") Dispatcher.BeginInvoke(RemoveResolvedApprovals);
    }

    private void OnQuestionDisconnected() => Dispatcher.BeginInvoke(RemoveResolvedApprovals);

    private bool IsSelectedQuestion(PendingQuestion question) =>
        _viewModel.OwnsSelectedConnection(question.Connection) &&
        (_viewModel.IsThreadInSelectedChat(question.Form.ThreadId) || _viewModel.IsSelectedAgent(question.Form.ThreadId));

    private void UpdateQuestions()
    {
        foreach (var stale in _questions.Where(q => !q.Connection.IsApprovalPending(q.Request)).ToArray())
        {
            if (ReferenceEquals(stale, _visibleQuestion)) _visibleQuestion = null;
            stale.Answers.Clear();
            _questions.Remove(stale);
        }
        foreach (var source in _requestSources.Where(c => !c.HasPendingRequests).ToArray())
        {
            source.NotificationReceived -= OnQuestionNotification;
            source.Disconnected -= OnQuestionDisconnected;
            _requestSources.Remove(source);
        }
        RefreshNotices();
        var count = _questions.Count + _approvals.Count(x => x.Connection.IsApprovalPending(x.Request));
        RequestInbox.Content = $"[ PENDING {count} ]";
        RequestInbox.Visibility = ShowIf(count > 0);
        RequestScroll.MaxHeight = Math.Clamp(ActualHeight * .31, 146, 300);
        var pending = _questions.Where(IsSelectedQuestion).ToArray();
        // Losing a verified parent chain invalidates the review, including
        // private answers. Returning to a different chat is just navigation.
        foreach (var question in _questions.Where(q => _viewModel.OwnsSelectedConnection(q.Connection) && !pending.Contains(q)))
        {
            if (ReferenceEquals(question, _visibleQuestion)) _visibleQuestion = null;
            question.Answers.Clear();
            question.Page = 0;
        }
        _viewModel.UpdateAgentDecisions(pending.Select(q => q.Form.ThreadId),
            PendingApprovalsForSelectedChat().Select(a => a.ThreadId!).Distinct());
        var current = QuestionList.SelectedItem as PendingQuestion;
        if (QuestionList.Items.Cast<PendingQuestion>().SequenceEqual(pending) && current is not null) return;
        QuestionList.ItemsSource = pending;
        QuestionList.SelectedItem = pending.Contains(current) ? current : pending.FirstOrDefault();
        InlineQuestion.Visibility = pending.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!ReferenceEquals(_visibleQuestion, QuestionList.SelectedItem) || pending.Length == 0 && QuestionBody.Children.Count > 0) RenderQuestion();
    }

    private void RequestInbox_Click(object sender, RoutedEventArgs e)
    {
        RemoveResolvedApprovals();
        var menu = new ContextMenu { PlacementTarget = RequestInbox, Placement = PlacementMode.Top };
        foreach (var q in _questions)
            Add(q.Connection, q.Request, q.Title, () => { QuestionList.SelectedItem = q; InlineQuestion.BringIntoView(); QuestionList.Focus(); });
        foreach (var a in _approvals)
            Add(a.Connection, a.Request, a.Title, () => { ApprovalList.SelectedItem = a; InlineApproval.BringIntoView(); ApprovalList.Focus(); });
        if (menu.Items.Count > 0) menu.IsOpen = true;

        void Add(CodexAppServerConnection connection, AppServerRequest request, string label, Action focus)
        {
            if (_viewModel.RequestOwner(connection) is not { } owner) return;
            var item = new MenuItem { Header = $"{owner.Name}  /  {label}", ToolTip = owner.Id };
            item.Click += (_, _) =>
            {
                if (!connection.IsApprovalPending(request) || _viewModel.RequestOwner(connection)?.Id != owner.Id)
                { RemoveResolvedApprovals(); return; }
                _viewModel.SelectedSession = owner;
                ShowTool(ConversationTab);
                UpdateAttentionCount();
                focus();
            };
            menu.Items.Add(item);
        }
    }

    private void QuestionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SaveQuestionAnswer();
        RenderQuestion();
    }

    private void SaveQuestionAnswer()
    {
        if (_visibleQuestion is not { } state || state.Page >= state.Form.Questions.Count) return;
        var q = state.Form.Questions[state.Page];
        var text = _answerChoice ?? (_answerInput as TextBox)?.Text ?? (_answerInput as PasswordBox)?.Password ?? "";
        if (string.IsNullOrWhiteSpace(text)) state.Answers.Remove(q.Id);
        else state.Answers[q.Id] = text;
    }

    private void RenderQuestion()
    {
        _visibleQuestion = QuestionList.SelectedItem as PendingQuestion;
        QuestionBody.Children.Clear();
        QuestionScroll.ScrollToHome();
        _answerInput = null;
        _answerChoice = null;
        if (_visibleQuestion is not { } state) return;
        var review = state.Page == state.Form.Questions.Count;
        QuestionPosition.Text = review ? "Review answers" : $"Question {state.Page + 1} of {state.Form.Questions.Count}";
        QuestionBack.IsEnabled = state.Page > 0 && !state.Sending;
        QuestionNext.IsEnabled = !state.Sending;
        QuestionNext.Content = review ? "Submit answers" : state.Page == state.Form.Questions.Count - 1 ? "Review" : "Next";
        if (review)
        {
            foreach (var q in state.Form.Questions)
                QuestionBody.Children.Add(new TextBlock { Text = q.Header + " · " + (q.IsSecret ? "••••••" : state.Answers.GetValueOrDefault(q.Id, "Unanswered")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
            return;
        }
        var question = state.Form.Questions[state.Page];
        QuestionBody.Children.Add(new TextBlock { Text = question.Header, FontWeight = FontWeights.SemiBold });
        QuestionBody.Children.Add(new TextBlock { Text = question.Question, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 5) });
        var saved = state.Answers.GetValueOrDefault(question.Id, "");
        if (question.Options.Count > 0)
        {
            var group = Guid.NewGuid().ToString("N");
            foreach (var option in question.Options)
            {
                var button = new RadioButton { GroupName = group, Content = new TextBlock { Text = option.Label + (string.IsNullOrWhiteSpace(option.Description) ? "" : " — " + option.Description), TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 2, 0, 2), IsChecked = saved == option.Label };
                button.Checked += (_, _) => { _answerChoice = option.Label; if (_answerInput is not null) _answerInput.IsEnabled = false; };
                QuestionBody.Children.Add(button);
                if (button.IsChecked == true) _answerChoice = option.Label;
            }
            if (!question.IsOther) return;
            var other = new RadioButton { GroupName = group, Content = "Other", Margin = new Thickness(0, 2, 0, 2), IsChecked = !string.IsNullOrEmpty(saved) && !question.Options.Any(o => o.Label == saved) };
            other.Checked += (_, _) => { _answerChoice = null; if (_answerInput is not null) _answerInput.IsEnabled = true; };
            QuestionBody.Children.Add(other);
            _answerInput = MakeInput(question.IsSecret, other.IsChecked == true ? saved : "");
            _answerInput.IsEnabled = other.IsChecked == true;
        }
        else _answerInput = MakeInput(question.IsSecret, saved);
        QuestionBody.Children.Add(_answerInput);
    }

    private static FrameworkElement MakeInput(bool secret, string value) => secret
        ? new PasswordBox { Password = value, MinWidth = 180, Margin = new Thickness(0, 3, 0, 0) }
        : new TextBox { Text = value, MinWidth = 180, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };

    private void QuestionBack_Click(object sender, RoutedEventArgs e)
    {
        SaveQuestionAnswer();
        if (_visibleQuestion is { Page: > 0 } state) { state.Page--; RenderQuestion(); }
    }

    private async void QuestionNext_Click(object sender, RoutedEventArgs e)
    {
        if (_visibleQuestion is not { Sending: false } state) return;
        if (!IsSelectedQuestion(state) || !state.Connection.IsApprovalPending(state.Request)) { UpdateQuestions(); return; }
        SaveQuestionAnswer();
        if (state.Page < state.Form.Questions.Count)
        {
            if (!state.Answers.ContainsKey(state.Form.Questions[state.Page].Id)) { _viewModel.ReportStatus("Answer this question before continuing."); return; }
            state.Page++;
            RenderQuestion();
            return;
        }
        state.Sending = true;
        RenderQuestion();
        try
        {
            var chat = _viewModel.SelectedSession?.Id;
            var summary = string.Join("\n", state.Form.Questions.Select(q =>
                q.IsSecret ? "Private answer · hidden" : $"{q.Header} · {state.Answers[q.Id]}"));
            await state.Connection.RespondUserInputAsync(state.Request, state.Answers);
            if (chat is not null)
            {
                while (_answerHistory.Count >= 32) _answerHistory.Dequeue();
                _answerHistory.Enqueue((chat, $"{DateTime.Now:T} · {state.Form.ThreadId}\n" + summary[..Math.Min(summary.Length, 1500)]));
            }
            _viewModel.ReportStatus("Answers submitted to the original request.");
        }
        catch (Exception) { _viewModel.ReportStatus("The answer could not be delivered. Check the session before trying again."); }
        finally { state.Answers.Clear(); UpdateQuestions(); }
    }
}
