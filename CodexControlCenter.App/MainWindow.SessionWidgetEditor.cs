using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed record WidgetType(string Kind, string Label)
    {
        public override string ToString() => Label;
    }
    private static readonly string[] WidgetKinds =
    [
        "create-goal", "create-task", "complete-item", "skill-policy", "question", "check-files",
        "open-files", "artifact-locations", "checkpoint", "measurement", "test-reference", "review-filter",
        "checklist", "reproduction"
    ];

    private void EditSessionWidget(string chat, PendingWidget? pending)
    {
        if (_viewModel.SelectedSession?.Id != chat) return;
        var widget = pending?.Widget;
        var dialog = CreateWidgetDialog(pending is null ? "Add session widget" : "Edit session widget");
        var form = new StackPanel { Margin = new Thickness(16, 8, 16, 16) };
        var kind = new ComboBox { ItemsSource = WidgetKinds.Select(value => new WidgetType(value, WidgetKindLabel(value))),
            DisplayMemberPath = nameof(WidgetType.Label), SelectedValuePath = nameof(WidgetType.Kind),
            SelectedValue = widget?.Kind ?? "create-goal" };
        var title = new TextBox { MaxLength = 180, Text = widget?.Title ?? "" };
        var target = new TextBox { MaxLength = 512, Text = widget?.Target ?? "" };
        var text = MultilineWidgetField(widget?.Text, 1000);
        var policy = new ComboBox();
        var choices = MultilineWidgetField(widget is null ? "" : string.Join("\n", widget.Choices), 2410);
        var paths = MultilineWidgetField(widget is null ? "" : string.Join("\n", widget.Paths), 5130);
        AddField("Widget type", kind);
        AddField("Title", title);
        var targetLabel = AddField("Target", target);
        var textLabel = AddField("Details", text);
        var policyLabel = AddField("Skill policy", policy);
        var choicesLabel = AddField("Choices, one per line", choices);
        var pathsLabel = AddField("Project paths, one per line", paths);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        form.Children.Add(error);
        var save = new Button { Content = "Save widget", HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0), Style = (Style)FindResource("PrimaryButton") };
        form.Children.Add(save);
        WorkbenchDialogChrome.SetContent(dialog, new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        kind.SelectionChanged += (_, _) => UpdateFields();
        UpdateFields();
        string? manifest = null;
        save.Click += (_, _) =>
        {
            var fields = new Dictionary<string, object>
            {
                ["version"] = 1,
                ["kind"] = kind.SelectedValue as string ?? "",
                ["title"] = title.Text.Trim()
            };
            if (target.Visibility == Visibility.Visible) fields["target"] = target.Text.Trim();
            if (text.Visibility == Visibility.Visible) fields["text"] = text.Text.Trim();
            if (policy.Visibility == Visibility.Visible) fields["policy"] = policy.SelectedItem as string ?? "";
            if (choices.Visibility == Visibility.Visible) fields["choices"] = WidgetLines(choices.Text);
            if (paths.Visibility == Visibility.Visible) fields["paths"] = WidgetLines(paths.Text);
            var candidate = JsonSerializer.Serialize(fields);
            if (!SessionActionWidget.TryParse(candidate, out _))
            {
                error.Text = "Check the required fields, lengths, and number of entries.";
                return;
            }
            manifest = candidate;
            dialog.DialogResult = true;
        };

        if (dialog.ShowDialog() != true || manifest is null || _viewModel.SelectedSession?.Id != chat) return;
        var id = pending?.Id ?? Guid.NewGuid();
        if (pending is null)
        {
            _widgetsHidden = false;
            SessionWidgetScroll.ScrollToLeftEnd();
        }
        SaveWidgetChanges(chat, new(id, manifest, Hidden: false, pending?.IsManual ?? true));
        return;

        TextBlock AddField(string caption, FrameworkElement field)
        {
            var label = new TextBlock { Text = caption, Margin = new Thickness(0, 6, 0, 3) };
            System.Windows.Automation.AutomationProperties.SetLabeledBy(field, label);
            form.Children.Add(label);
            form.Children.Add(field);
            return label;
        }

        void UpdateFields()
        {
            var value = kind.SelectedValue as string;
            targetLabel.Text = value switch
            {
                "create-task" => "Goal title or ID",
                "complete-item" => "Plan item title or ID",
                "skill-policy" => "Skill ID",
                "review-filter" => "Review scope (turn or all)",
                "measurement" => "Recorded test ID (optional)",
                "checklist" => "Recorded test or diff ID (optional)",
                _ => "Recorded test ID"
            };
            choicesLabel.Text = value == "checklist" ? "Checklist items, one per line" : "Replies, one per line (2–6)";
            textLabel.Text = value == "reproduction" ? "Steps and inputs" : "Details";
            ShowField(targetLabel, target, value is "create-task" or "complete-item" or "skill-policy" or
                "test-reference" or "review-filter" or "reproduction" or "measurement" or "checklist");
            ShowField(textLabel, text, value is "checkpoint" or "measurement" or "reproduction");
            ShowField(policyLabel, policy, value is "skill-policy" or "complete-item");
            var availablePolicies = value == "complete-item" ? new[] { "completed", "reopen" }
                : new[] { "once", "always", "when-needed", "off" };
            var selectedPolicy = policy.SelectedItem as string ?? widget?.Policy;
            policyLabel.Text = value == "complete-item" ? "Completion" : "Skill policy";
            policy.ItemsSource = availablePolicies;
            policy.SelectedItem = availablePolicies.Contains(selectedPolicy) ? selectedPolicy : availablePolicies[0];
            ShowField(choicesLabel, choices, value is "question" or "checklist");
            ShowField(pathsLabel, paths, value is "check-files" or "open-files" or "artifact-locations" or "checklist" or "measurement");
            error.Text = "";
        }
    }

    private string? ShowWidgetQuestion(SessionActionWidget widget)
    {
        var dialog = CreateWidgetDialog("Choose a reply");
        var body = new StackPanel { Margin = new Thickness(16, 8, 16, 16) };
        body.Children.Add(new TextBlock { Text = widget.Title, TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        string? selection = null;
        foreach (var choice in widget.Choices)
        {
            var option = new Button { Content = new TextBlock { Text = choice, TextWrapping = TextWrapping.Wrap },
                HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4),
                Style = (Style)FindResource("QuietButton"), ToolTip = "Add this answer to your draft" };
            System.Windows.Automation.AutomationProperties.SetName(option, choice);
            option.Click += (_, _) =>
            {
                selection = choice;
                dialog.DialogResult = true;
            };
            body.Children.Add(option);
        }
        WorkbenchDialogChrome.SetContent(dialog, new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        return dialog.ShowDialog() == true ? selection : null;
    }

    private bool ConfirmSessionWidget(string title, string details, string action)
    {
        var dialog = CreateWidgetDialog(title);
        var panel = new DockPanel { Margin = new Thickness(16, 8, 16, 16) };
        var confirm = new Button { Content = action, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0), Style = (Style)FindResource("PrimaryButton") };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        DockPanel.SetDock(confirm, Dock.Bottom);
        panel.Children.Add(confirm);
        panel.Children.Add(new ScrollViewer { MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap } });
        WorkbenchDialogChrome.SetContent(dialog, panel);
        return dialog.ShowDialog() == true;
    }

    private Window CreateWidgetDialog(string title) => new()
    {
        Owner = IsVisible ? this : null, Title = title, Width = 460, MaxHeight = 650,
        ShowInTaskbar = false, SizeToContent = SizeToContent.Height,
        WindowStartupLocation = WindowStartupLocation.CenterOwner
    };

    private static TextBox MultilineWidgetField(string? text, int limit) => new()
    {
        Text = text ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        MinHeight = 72, MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxLength = limit
    };

    private static string[] WidgetLines(string text) =>
        text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static void ShowField(FrameworkElement label, FrameworkElement field, bool visible) =>
        label.Visibility = field.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
}
