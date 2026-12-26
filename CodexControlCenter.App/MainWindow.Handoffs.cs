using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private static HandoffInbox InboxFor(bool secondary) => new(Path.Combine(CodexPaths.AppDataFor(secondary), "Handoffs"));

    private void QueueHandoff(string selection)
    {
        var chat = _viewingAgent ?? _viewModel.SelectedSession;
        if (chat is null || string.IsNullOrWhiteSpace(selection)) return;
        if (selection.Length > HandoffInbox.MaxExcerptLength)
        {
            _viewModel.ReportStatus("Select up to 24,000 characters for the handoff.");
            return;
        }

        var destination = new ComboBox
        {
            ItemsSource = new[] { "Account 1", "Account 2" },
            SelectedIndex = CodexPaths.IsSecondaryProfile ? 0 : 1, Margin = new Thickness(0, 4, 0, 10)
        };
        System.Windows.Automation.AutomationProperties.SetName(destination, "Destination account");
        var preview = new TextBox
        {
            Text = selection, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 210, MaxLength = HandoffInbox.MaxExcerptLength
        };
        System.Windows.Automation.AutomationProperties.SetName(preview, "Excerpt to share");
        var content = new StackPanel
        {
            Children = { new TextBlock { Text = "Destination account" }, destination, preview,
                new TextBlock { Text = "The recipient chooses a chat and reviews the excerpt before adding it to a draft.",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) } }
        };
        if (LocalDialog("Add to handoff inbox", "Add to inbox", content).ShowDialog() != true) return;
        if (destination.SelectedIndex < 0) return;
        try
        {
            var source = $"{CodexPaths.ProfileName} · {chat.Name[..Math.Min(chat.Name.Length, 200)]}";
            InboxFor(destination.SelectedIndex == 1).Add(source, preview.Text);
            _viewModel.ReportStatus($"Excerpt added to the {destination.SelectedItem} inbox.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
        { _viewModel.ReportStatus($"Could not save the handoff. {error.Message}"); }
    }

    private void HandoffInbox_Click(object sender, RoutedEventArgs e) => ShowHandoffInbox();

    private void ShowHandoffInbox()
    {
        var inbox = InboxFor(CodexPaths.IsSecondaryProfile);
        var messages = new ComboBox { Margin = new Thickness(0, 4, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(messages, "Incoming handoff");
        var preview = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 205
        };
        System.Windows.Automation.AutomationProperties.SetName(preview, "Incoming excerpt preview");
        var chats = new ComboBox { Margin = new Thickness(0, 4, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(chats, "Destination chat");
        foreach (var chat in _viewModel.Sessions.Where(chat => !chat.IsSubagent))
            chats.Items.Add(new ComboBoxItem
            {
                Content = $"{chat.Name} · {chat.Id[..Math.Min(chat.Id.Length, 8)]}",
                ToolTip = chat.WorkingDirectory,
                Tag = chat.Id
            });
        chats.SelectedItem = chats.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, _viewModel.SelectedSession?.Id));

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 7) };
        var add = new Button { Content = "Add to draft", IsDefault = true };
        var remove = new Button { Content = "Remove handoff", Margin = new Thickness(6, 0, 0, 0) };
        var refresh = new Button { Content = "Refresh", Margin = new Thickness(6, 0, 0, 0) };
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0), Children = { add, remove, refresh } };
        var content = new StackPanel { Children = { status, messages, preview,
            new TextBlock { Text = "Destination chat", Margin = new Thickness(0, 9, 0, 0) }, chats, buttons } };
        var window = LocalDialog($"{CodexPaths.ProfileName} handoff inbox", "", content);

        ChatHandoff? Selected() => (messages.SelectedItem as ComboBoxItem)?.Tag as ChatHandoff;
        void Update()
        {
            var selected = Selected();
            preview.Text = selected?.Excerpt ?? "";
            add.IsEnabled = selected is not null && chats.SelectedItem is not null;
            remove.IsEnabled = selected is not null;
        }

        void Reload()
        {
            var previous = Selected()?.Id;
            messages.Items.Clear();
            try
            {
                var (items, unreadable) = inbox.Read();
                foreach (var handoff in items)
                    messages.Items.Add(new ComboBoxItem { Content = handoff.Label, Tag = handoff });
                messages.SelectedItem = messages.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => ((ChatHandoff)item.Tag).Id == previous);
                if (messages.SelectedIndex < 0 && items.Length > 0) messages.SelectedIndex = 0;
                status.Text = unreadable > 0 ? $"{unreadable} handoff(s) could not be read."
                    : items.Length == 0 ? "No handoffs yet. Select text in a chat and open its right-click menu."
                    : chats.Items.Count == 0 ? "Create or open a chat in this account to use a handoff."
                    : "Review the excerpt, then choose the chat whose draft should receive it.";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { status.Text = "Could not read the inbox. " + error.Message; }
            Update();
        }

        messages.SelectionChanged += (_, _) => Update();
        chats.SelectionChanged += (_, _) => Update();
        refresh.Click += (_, _) => Reload();
        remove.Click += (_, _) =>
        {
            if (Selected() is not { } selected || !WorkbenchDialogChrome.Confirm(window, "Remove handoff",
                "Remove this excerpt from the inbox?", "Remove")) return;
            try { inbox.Remove(selected.Id); Reload(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { status.Text = "Could not remove the handoff. " + error.Message; }
        };
        add.Click += (_, _) =>
        {
            if (Selected() is not { } selected || chats.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            var chat = _viewModel.Sessions.FirstOrDefault(item => item.Id == id && !item.IsSubagent);
            if (chat is null) { status.Text = "That chat is no longer available. Reopen the inbox to choose another chat."; return; }
            _viewModel.SelectedSession = chat;
            if (_viewModel.SelectedSession?.Id != id) return;
            var draft = _viewModel.PromptText;
            _viewModel.PromptText = draft.Length == 0 ? selected.Excerpt : draft + "\n\n" + selected.Excerpt;
            window.DialogResult = true;
            ShowTool(ConversationTab);
            PromptField.Focus();
            PromptField.CaretIndex = PromptField.Text.Length;
            _viewModel.ReportStatus("Excerpt added to the draft for review.");
        };
        Reload();
        window.ShowDialog();
    }
}
