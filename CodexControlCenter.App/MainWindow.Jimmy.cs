using System.IO;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private void Jimmy_Click(object sender, RoutedEventArgs e) => ShowJimmy();

    private void ShowJimmy()
    {
        var local = new HandoffInbox(Path.Combine(CodexPaths.AppData, "Jimmy"));
        var list = new ComboBox { DisplayMemberPath = "Label", Margin = new Thickness(0,6,0,6) };
        var field = new TextBox { Height = 140, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
            MaxLength = 18000, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,5,0,5) };
        var actions = new WrapPanel();
        var form = new StackPanel { Children = {
            new TextBlock { Text = "Offline · copy a reviewed task to your Dot manually. Paste its reply below, including the task ID. Sender identity cannot be verified. No content is sent automatically.", TextWrapping = TextWrapping.Wrap },
            list, field, info, actions } };
        var dialog = LocalDialog("Jimmy  /  local task handoff", "Close",form);
        void Load()
        {
            var (items, unreadable) = local.Read();
            list.ItemsSource = items;
            if (unreadable != 0) info.Text = $"{unreadable} local item(s) could not be read.";
        }
        void Key(string label,Action action)
        {
            var b = new Button { Content = label, Margin = new Thickness(0,3,4,0) };
            b.Click += (_,_) => { try { action(); } catch (Exception) { info.Text = "Could not complete that local action."; } };
            actions.Children.Add(b);
        }
        list.SelectionChanged += (_,_) => { if (list.SelectedItem is ChatHandoff item) field.Text = item.Excerpt; };
        Key("New",() => { list.SelectedItem = null; field.Clear(); info.Text = "Type a task without credentials or private attachments."; });
        Key("Prepare",() =>
        {
            var text = SessionExporter.Redact(field.Text.Trim());
            if (text.Length == 0) return;
            var id = Guid.NewGuid().ToString("N");
            var body = $"Task {id}\n{text}\n\nStart your response with the line REPLY {id}.";
            local.Add("Task " + id, body);
            Load(); list.SelectedIndex = 0; field.Text = body;
            info.Text = "Check the full text before copying. This is a local draft.";
        });
        Key("Copy task",() =>
        {
            if (list.SelectedItem is not ChatHandoff task || !task.From.StartsWith("Task ") || task.Excerpt != field.Text)
            { info.Text = "Choose a prepared task first."; return; }
            Clipboard.SetText(task.Excerpt); info.Text = "Copied. Paste in your Dot chat, then replace the text here with its reply.";
        });
        Key("Import reply",() =>
        {
            var history = local.Read().Items;
            if (!ManualReply.TryMatch(field.Text,history.Select(x => x.From),out var task,out var body))
            { info.Text = "Expected REPLY and an existing task ID on the first line, followed by a response."; return; }
            var from = "Unverified reply " + task;
            if (history.Any(x => x.From == from && x.Excerpt == body)) { info.Text = "Already imported."; return; }
            local.Add(from,body); Load(); list.SelectedIndex = 0; info.Text = "Saved locally as unverified. No commands executed.";
        });
        Key("Remove",() =>
        {
            if (list.SelectedItem is not ChatHandoff record || !Confirm("Remove this local handoff?")) return;
            local.Remove(record.Id); field.Clear(); Load();
        });
        try { Load(); dialog.ShowDialog(); }
        catch (Exception) { _viewModel.ReportStatus("The manual handoff inbox is unavailable."); }
    }
}
