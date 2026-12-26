using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class ContextPane : UserControl
{
    private readonly Dictionary<string, ObservableCollection<ContextEntry>> drafts = new(StringComparer.Ordinal);
    private ObservableCollection<ContextEntry> current = [];
    private string? sessionId;
    private string prompt = "";
    private readonly Dictionary<string, AgentProfile> capsuleProfiles = new(StringComparer.Ordinal);
    public AgentProfile? CapsuleProfile
    {
        get => sessionId is not null ? capsuleProfiles.GetValueOrDefault(sessionId) : null;
        set
        {
            if (sessionId is null) return;
            if (value is null) capsuleProfiles.Remove(sessionId);
            else capsuleProfiles[sessionId] = value;
        }
    }
    public string CapsuleGoal { get; set; } = "";
    public IReadOnlyList<ContextEntry> DraftEntries => current;
    public event Action<int>? PendingCountChanged;

    public ContextPane()
    {
        InitializeComponent();
        Entries.ItemsSource = current;
        Depth.ItemsSource = Enum.GetValues<CapsuleDepth>();
        Depth.SelectedItem = CapsuleDepth.Balanced;
    }

    public event Action<string, ContextEntry[]>? AttachmentsChanged;

    public void SelectSession(string? id, ContextEntry[]? restored = null)
    {
        if (id == sessionId) return;
        if (sessionId is not null && current.Count == 0) drafts.Remove(sessionId);
        sessionId = id;
        if (id is null) current = [];
        else
        {
            if (!drafts.TryGetValue(id, out var existing))
            {
                existing = new ObservableCollection<ContextEntry>(restored ?? []);
                if (existing.Count > 0) drafts[id] = existing;
            }
            current = existing;
        }
        Entries.ItemsSource = current;
        RefreshPreview();
    }

    public void SetPrompt(string value)
    {
        prompt = value;
        if (IsVisible) RefreshPreview();
    }

    public bool Attach(string source, string text, string reason)
    {
        if (sessionId is null || string.IsNullOrWhiteSpace(text) || current.Count >= 24
            || text.Length > ContextEngine.MaxEntryChars) return false;
        if (!drafts.ContainsKey(sessionId))
        {
            if (drafts.Count >= 32) return false;
            drafts.Add(sessionId, current);
        }
        current.Add(ContextEntry.Attach(source, text, reason));
        AttachmentsChanged?.Invoke(sessionId, current.ToArray());
        RefreshPreview();
        return true;
    }

    public bool AttachVideo(VideoFocusSelection video)
    {
        if (!Attach(System.IO.Path.GetFileName(video.Path), video.Describe(), "Video reference selected by you")) return false;
        var index = current.Count - 1;
        current[index] = current[index] with { Video = video };
        if (sessionId is not null) AttachmentsChanged?.Invoke(sessionId, current.ToArray());
        RefreshPreview();
        return true;
    }

    public void SetVideo(Guid id, VideoFocusSelection video)
    {
        for (var index = 0; index < current.Count; index++)
        {
            if (current[index].Id != id || current[index].Video is null) continue;
            current[index] = current[index] with { Video = video, Text = video.Describe() };
            if (sessionId is not null) AttachmentsChanged?.Invoke(sessionId, current.ToArray());
            RefreshPreview();
            return;
        }
    }

    public ContextPreview Prepare(string input) =>
        ContextEngine.Prepare(input, current, Depth.SelectedItem is CapsuleDepth mode ? mode : CapsuleDepth.Balanced);

    public void Consume(string session, IReadOnlyList<ContextDecision> decisions)
    {
        if (!drafts.TryGetValue(session, out var entries)) return;
        foreach (var item in decisions.Where(x => x.ConsumeOnAcceptance))
            entries.Remove(item.Entry);
        if (entries.Count == 0 && !ReferenceEquals(entries, current)) drafts.Remove(session);
        AttachmentsChanged?.Invoke(session, entries.ToArray());
        if (ReferenceEquals(entries, current)) RefreshPreview();
    }

    public void RefreshPreview()
    {
        if (Payload is null) return;
        PendingCountChanged?.Invoke(current.Count);
        var preview = Prepare(prompt);
        Payload.Text = preview.OutboundText;
        var decisions = preview.Decisions.Select(d => $"{d.Entry.Source}: {(d.Included ? "attach" : "skip")} · {d.Reason}");
        Summary.Text = sessionId is null ? "Pick a chat first." : current.Count == 0 && string.IsNullOrWhiteSpace(prompt)
            ? "Your message preview will appear here."
            : $"Message preview · about {preview.EstimatedTokens:N0} tokens"
            + (preview.Decisions.Count == 0 ? "" : "\n" + string.Join("\n", decisions));
    }

    private void Refresh_Click(object sender, SelectionChangedEventArgs e) => RefreshPreview();

    private void Add_Click(object sender, RoutedEventArgs e)
        => PasteAttachment();

    public void PasteAttachment()
    {
        if (sessionId is null) { MessageBox.Show("Select a session first."); return; }
        var text = InputBox(185);
        var dialog = Dialog("Add text", "Attach to next message", new StackPanel
        {
            Children = { new TextBlock { Text = "Paste only the text the agent needs." }, text }
        });
        if (dialog.ShowDialog() == true && !Attach("Manual excerpt", text.Text, "Explicitly attached"))
            MessageBox.Show("The excerpt was empty or this draft is full.");
    }

    private void Policy_Click(object sender, RoutedEventArgs e)
    {
        if (Entries.SelectedItem is not ContextEntry item) return;
        var index = Entries.SelectedIndex;
        var options = new[] { "Next message only", "Keep attached", "Include when it fits", "Leave out" };
        var policies = new[] { ContextPolicy.Once, ContextPolicy.Pin, ContextPolicy.Auto, ContextPolicy.Exclude };
        var picker = new ComboBox { ItemsSource = options, SelectedIndex = Array.IndexOf(policies, item.Policy) };
        var dialog = Dialog("When to include this text", "Save", new StackPanel { Children = { picker } });
        if (dialog.ShowDialog() != true || picker.SelectedIndex < 0) return;
        SetAttachmentPolicy(item.Id, policies[picker.SelectedIndex]);
        Entries.SelectedIndex = index;
        RefreshPreview();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Entries.SelectedItem is ContextEntry item) Detach(item.Id);
    }

    public void SetAttachmentPolicy(Guid id, ContextPolicy policy)
    {
        for (var index = 0; index < current.Count; index++)
        {
            if (current[index].Id != id || current[index].Policy == policy) continue;
            current[index] = current[index] with { Policy = policy };
            if (sessionId is not null) AttachmentsChanged?.Invoke(sessionId, current.ToArray());
            RefreshPreview();
            return;
        }
    }

    public void Detach(Guid id)
    {
        if (current.FirstOrDefault(entry => entry.Id == id) is not { } entry) return;
        current.Remove(entry);
        if (sessionId is not null) AttachmentsChanged?.Invoke(sessionId, current.ToArray());
        RefreshPreview();
    }

    private void Capsule_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(prompt)) { MessageBox.Show("Write the task in the prompt first."); return; }
        var constraints = InputBox(60);
        var acceptance = InputBox(60);
        var protectedAreas = InputBox(44);
        var depth = new ComboBox { ItemsSource = Enum.GetValues<CapsuleDepth>(), SelectedItem = CapsuleDepth.Minimal };
        var request = Dialog("Simplify for agent", "Generate preview", new StackPanel
        {
            Children = { new TextBlock { Text = "Context depth" }, depth,
                new TextBlock { Text = "Constraints" }, constraints, new TextBlock { Text = "Acceptance and expected result" }, acceptance,
                new TextBlock { Text = "Areas to leave untouched" }, protectedAreas }
        });
        if (request.ShowDialog() != true) return;
        var profile = CapsuleProfile;
        var profileText = profile is null ? "" : string.Join("\n", new[]
        {
            "Apply only within the runner's actual permissions and budget.",
            profile.Name, $"Role: {profile.Role}", $"Lifetime: {profile.Lifetime}", profile.Persona,
            $"Model: {profile.Model}", $"Reasoning: {profile.Effort}", $"Requested scope: {profile.Scope}",
            $"Requested tools: {profile.Tools}", $"Requested Vault access: {profile.Vault}",
            $"Requested budget: {profile.Budget}", $"Environment: {profile.Environment}",
            $"Resource policies: {string.Join(", ", profile.Resources.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value}"))}"
        });
        var capsule = new TaskCapsule(prompt, CapsuleGoal, constraints.Text, acceptance.Text, "", protectedAreas.Text, profileText);
        var result = ContextEngine.Simplify(capsule, current, (CapsuleDepth)depth.SelectedItem);
        var exact = InputBox(275);
        exact.Text = result.OutboundText;
        var original = Prepare(prompt);
        var info = $"Draft {original.EstimatedTokens:N0} → capsule {result.EstimatedTokens:N0} estimated tokens"
            + $" · {result.Decisions.Count(x => x.Included)} excerpts";
        var preview = Dialog("Task capsule", "Copy edited capsule", new StackPanel
        {
            Children = { new TextBlock { Text = info }, exact }
        });
        if (preview.ShowDialog() != true) return;
        try
        {
            Clipboard.SetText(exact.Text);
            if (profile?.Lifetime.Equals("One task", StringComparison.OrdinalIgnoreCase) == true)
                CapsuleProfile = null;
        }
        catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show("Clipboard is busy. Try copying again."); }
    }

    private static TextBox InputBox(double height) => new()
    {
        AcceptsReturn = true, MaxLength = ContextEngine.MaxEntryChars, Height = height,
        TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private Window Dialog(string title, string action, StackPanel panel)
    {
        panel.Margin = new Thickness(12);
        var window = new Window
        {
            Owner = Window.GetWindow(this), Title = title, Width = 550, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 9, 0, 0) };
        var submit = new Button { Content = action, Padding = new Thickness(9, 4, 9, 4) };
        submit.Click += (_, _) => window.DialogResult = true;
        row.Children.Add(submit);
        panel.Children.Add(row);
        WorkbenchDialogChrome.SetContent(window, panel);
        return window;
    }
}
