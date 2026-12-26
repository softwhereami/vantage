using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CodexControlCenter.Core;
using Microsoft.Win32;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed record NextTurnAgentOptions(string Name, bool RetireStale);
    private readonly Dictionary<string, NextTurnAgentOptions> _nextTurnAgentOptions = [];

    private void NextTurnAgents_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is not { IsSubagent: false } chat) return;
        var current = _nextTurnAgentOptions.GetValueOrDefault(chat.Id);
        var name = new TextBox { Text = current?.Name ?? "", MaxLength = 100, Margin = new Thickness(0, 4, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(name, "Main agent name (optional)");
        var retire = new CheckBox { Content = "Retire unused or stale subagents before starting", IsChecked = current?.RetireStale == true };
        var form = new StackPanel();
        form.Children.Add(new TextBlock { Text = "Main agent name (optional)" });
        form.Children.Add(name);
        form.Children.Add(retire);
        var dialog = LocalDialog("Agents for the next turn", "Apply", form);
        dialog.Loaded += (_, _) => name.Focus();
        if (dialog.ShowDialog() != true) return;
        var value = name.Text.ReplaceLineEndings(" ").Trim();
        if (value.Length == 0 && retire.IsChecked != true) _nextTurnAgentOptions.Remove(chat.Id);
        else _nextTurnAgentOptions[chat.Id] = new NextTurnAgentOptions(value, retire.IsChecked == true);
        UpdateAttachmentsLabel();
        UpdateDraftPreview();
    }

    private enum DictationIconState { Idle, Recording, Cancel }
    private void SetDictationIcon(DictationIconState state)
    {
        DictationIdleIcon.Visibility = state == DictationIconState.Idle ? Visibility.Visible : Visibility.Collapsed;
        DictationRecordingIcon.Visibility = state == DictationIconState.Recording ? Visibility.Visible : Visibility.Collapsed;
        DictationCancelIcon.Visibility = state == DictationIconState.Cancel ? Visibility.Visible : Visibility.Collapsed;
    }

    private ContextMenu CreateWorkbenchMenu() => new() { FontFamily = FontFamily, FontSize = FontSize };

    private void DictationMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (MicrophoneButton.ContextMenu is not { } menu) return;
        menu.Items.Clear();

        var engine = new MenuItem { Header = "Engine", IsEnabled = _microphone?.IsListening != true };
        AddEngine("Automatic", LocalDictationEngine.Automatic);
        AddEngine("Windows speech", LocalDictationEngine.Windows);
        AddEngine(LocalDictation.IsWhisperInstalled ? "Local Whisper" : "Local Whisper (not installed)", LocalDictationEngine.Whisper);
        menu.Items.Add(engine);

        var language = new MenuItem { Header = "Language", IsEnabled = _microphone?.IsListening != true };
        AddLanguage("Automatic", null);
        var languages = LocalDictation.WindowsLanguages.GroupBy(item => item.TwoLetterISOLanguageName)
            .ToDictionary(group => group.Key, group => group.First().DisplayName, StringComparer.OrdinalIgnoreCase);
        languages.TryAdd("en", "English");
        languages.TryAdd("hu", "Hungarian");
        languages.TryAdd("sr", "Serbian");
        foreach (var (code, name) in languages.OrderBy(item => item.Value)) AddLanguage(name, code);
        menu.Items.Add(language);
        menu.Items.Add(new Separator());
        var folder = new MenuItem
        {
            Header = "Open local Whisper folder",
            ToolTip = "Place whisper-cli.exe, its runtime files, and a supported small or base model in this folder."
        };
        folder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(LocalDictation.WhisperFolder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LocalDictation.WhisperFolder)
                    { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { _viewModel.ReportStatus($"Could not open the local Whisper folder. {ex.Message}"); }
        };
        menu.Items.Add(folder);

        void AddEngine(string label, LocalDictationEngine provider)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = _preferences.DictationProvider == provider };
            item.Click += (_, _) => SaveDictationOptions(provider, _preferences.DictationLanguage);
            engine.Items.Add(item);
        }

        void AddLanguage(string label, string? code)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = _preferences.DictationLanguage == code };
            item.Click += (_, _) => SaveDictationOptions(_preferences.DictationProvider, code);
            language.Items.Add(item);
        }
    }

    private void SaveDictationOptions(LocalDictationEngine provider, string? language)
    {
        try { SavePreferences(_preferences with { DictationProvider = provider, DictationLanguage = language }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _viewModel.ReportStatus($"Could not save dictation settings. {ex.Message}"); }
    }

    private void ShowAttachmentMenu()
    {
        if (_viewModel.SelectedSession is null) { _viewModel.ReportStatus("Open a chat to add attachments."); return; }
        var menu = CreateWorkbenchMenu();
        menu.PlacementTarget = ContextButton;
        menu.Placement = PlacementMode.Top;
        menu.VerticalOffset = -4;
        var file = new MenuItem { Header = "Attach files…" };
        file.Click += async (_, _) => await PickAttachmentsAsync();
        var ask = new MenuItem { Header = "Ask on the side…" };
        ask.Click += SideQuestion_Click;
        menu.Items.Add(file);
        menu.Items.Add(new Separator());
        menu.Items.Add(ask);
        menu.IsOpen = true;
    }

    private async Task PickAttachmentsAsync()
    {
        if (_viewModel.SelectedSession is not { IsSubagent: false } chat) return;
        var picker = new OpenFileDialog { Title = "Attach images, video references or UTF-8 text files", CheckFileExists = true, Multiselect = true };
        if (_viewModel.ProjectDirectory is { } folder) picker.InitialDirectory = folder;
        if (picker.ShowDialog(this) == true) await AttachSelectionAsync(chat.Id, picker.FileNames);
    }

    private void Composer_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        var accepts = _viewModel.SelectedSession is { IsSubagent: false } && e.AllowedEffects.HasFlag(DragDropEffects.Copy);
        e.Effects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        ComposerSurface.SetResourceReference(Border.BorderBrushProperty, accepts ? "Accent" : "Line");
        e.Handled = true;
    }

    private void Composer_DragLeave(object sender, DragEventArgs e) =>
        ComposerSurface.SetResourceReference(Border.BorderBrushProperty, "Line");

    private async void Composer_Drop(object sender, DragEventArgs e)
    {
        ComposerSurface.SetResourceReference(Border.BorderBrushProperty, "Line");
        if (e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] paths) return;
        e.Handled = true;
        if (_viewModel.SelectedSession is { IsSubagent: false } chat) await AttachSelectionAsync(chat.Id, paths);
        else _viewModel.ReportStatus("Open a chat to add attachments.");
    }

    private async Task AttachSelectionAsync(string chat, string[] paths)
    {
        if (_viewModel.SelectedSession?.Id != chat) return;
        var selection = paths.Take(24).ToArray();
        var files = selection.Where(path => !IsImageFile(path) && !IsVideoFile(path)).ToArray();
        if (files.Length > 0) await AttachFilesAsync(chat, files);
        if (_viewModel.SelectedSession?.Id == chat) AddImageFiles(chat, selection.Where(IsImageFile));
        if (_viewModel.SelectedSession?.Id == chat)
            foreach (var path in selection.Where(IsVideoFile)) AddVideoReference(chat, path);
        if (paths.Length > selection.Length) _viewModel.ReportStatus("Only the first 24 files were considered.");
    }

    private async Task AttachFilesAsync(string chat, IReadOnlyList<string> paths)
    {
        var attached = 0;
        string? failure = null;
        var sizeLimit = ContextEngine.MaxEntryChars * 4L;
        var files = new EditorFileService();
        foreach (var path in paths.Take(24))
        {
            if (_viewModel.SelectedSession?.Id != chat)
            {
                _viewModel.ReportStatus("Chat changed. Remaining files weren’t attached.");
                return;
            }
            try
            {
                if (!IsSafeLocalFile(path)) throw new IOException("Select a regular local file.");
                var info = new FileInfo(path);
                if (info.Length > sizeLimit)
                {
                    failure ??= $"{info.Name} is too large. Select the part you need in the editor.";
                    continue;
                }

                var file = await files.OpenAsync(info.FullName);
                if (_viewModel.SelectedSession?.Id != chat)
                {
                    _viewModel.ReportStatus("Chat changed. Remaining files weren’t attached.");
                    return;
                }
                if (ContextWorkspace.Attach(info.Name, file.Text, "Text file attached by you")) attached++;
                else failure ??= $"{info.Name} could not be attached. Check the file size and attachment count.";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { failure ??= $"Could not attach {Path.GetFileName(path)}. {ex.Message}"; }
        }

        if (attached == 0)
        {
            if (failure is not null) _viewModel.ReportStatus(failure);
            return;
        }
        var message = attached == 1 ? "1 file attached to your next message." : $"{attached} files attached to your next message.";
        if (attached != paths.Count) message += " " + (failure ?? "Only 24 files can be attached at once.");
        _viewModel.ReportStatus(message);
    }

    private void OpenMessageReview_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is { } chat)
            ShowMessageReview(DraftWithAgents(_viewModel.PromptText, TemplatesForSelectedChat(),
                ObservedForSelectedChat(), _nextTurnAgentOptions.GetValueOrDefault(chat.Id)), false, out _);
    }

    private bool ShowMessageReview(string draft, bool sending, out ContextPreview resultPreview, bool includeResources = true)
    {
        ContextPreview PrepareReview() => ContextWorkspace.Prepare(WithImageRegions(draft, DraftImages(_viewModel.SelectedSession?.Id)));
        var current = PrepareReview();
        var cards = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var payload = new TextBox { IsReadOnly = true, Height = 144, TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var summary = new TextBlock { Margin = new Thickness(0, 4, 0, 8), TextWrapping = TextWrapping.Wrap };
        var stack = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = $"{CodexPaths.ProfileName}  /  {_viewModel.SelectedSession?.Name}  ·  {_viewModel.AccessMode}\n{_viewModel.SelectedSession?.Id}  ·  {_viewModel.PromptModel?.Name ?? "Runtime default"}  {_viewModel.PromptEffort}", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, FontSize = 15 },
                new ScrollViewer { Content = cards, MaxHeight = 210, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                summary, payload
            }
        };
        void Fill()
        {
            current = PrepareReview();
            var included = current.Decisions.Count(decision => decision.Included);
            var imageCount = DraftImages(_viewModel.SelectedSession?.Id).Length;
            summary.Text = $"Message preview · {included} text attachment(s) · {imageCount} image(s)";
            if (imageCount > 0)
                summary.Text += !includeResources ? "\nImages are available for new turns." :
                    _viewModel.PromptModel is { SupportsImages: true } model
                        ? $"\nImage input · {model.Name}"
                        : "\nUse Load models, then choose a model that advertises image input.";
            var resources = includeResources ? _viewModel.OutgoingResources(_viewModel.SelectedSession?.Id,
                WorkspaceIntent.FromPrompt(_viewModel.PromptText).Action) : [];
            if (resources.Count > 0) summary.Text += $"\nSkills and plugins: {string.Join(", ", resources.Select(item => item.Name))}";
            var changes = includeResources && _viewModel.SelectedSession is { } chat
                ? _viewModel.PrepareProjectPathChanges(chat.Id).Text : "";
            if (changes.Length > 0) summary.Text += "\nProject path changes included";
            payload.Text = current.OutboundText + (changes.Length == 0 ? "" : "\n\n" + changes);
        }
        var labels = new[] { "This message", "Every message", "If there’s room", "Off" };
        var policies = new[] { ContextPolicy.Once, ContextPolicy.Pin, ContextPolicy.Auto, ContextPolicy.Exclude };
        void BuildRows()
        {
            Fill();
            cards.Children.Clear();
            if (_viewModel.SelectedSession is { } chat)
                foreach (var image in DraftImages(chat.Id))
                    cards.Children.Add(ComposerImageCard(chat.Id, image, 96, () =>
                    {
                        RemoveDraftImage(chat.Id, image);
                        BuildRows();
                    }, BuildRows));
            foreach (var entry in ContextWorkspace.DraftEntries.ToArray())
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 3) };
                var remove = new Button { Content = "×", ToolTip = "Remove attachment", Margin = new Thickness(4, 0, 0, 0) };
                var decision = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                var picker = new ComboBox { Width = 146, ItemsSource = labels, SelectedIndex = Array.IndexOf(policies, entry.Policy) };
                System.Windows.Automation.AutomationProperties.SetName(picker, $"When to include {entry.Source}");
                DockPanel.SetDock(remove, Dock.Right);
                DockPanel.SetDock(picker, Dock.Right);
                row.Children.Add(remove); row.Children.Add(picker); row.Children.Add(decision);
                cards.Children.Add(row);
                void Describe()
                {
                    var actual = current.Decisions.FirstOrDefault(candidate => candidate.Entry.Id == entry.Id);
                    decision.Text = $"{entry.Source}\n{(actual?.Included == true ? "Included" : actual?.Reason ?? "Removed")}";
                }
                Describe();
                picker.SelectionChanged += (_, _) =>
                {
                    if (picker.SelectedIndex < 0) return;
                    ContextWorkspace.SetAttachmentPolicy(entry.Id, policies[picker.SelectedIndex]);
                    Fill();
                    foreach (var node in cards.Children.OfType<DockPanel>())
                        if (node.Tag is Action update) update();
                };
                row.Tag = (Action)Describe;
                remove.Click += (_, _) => { ContextWorkspace.Detach(entry.Id); BuildRows(); };
            }
        }
        BuildRows();
        var dialog = LocalDialog("Review message", sending ? "Send message" : "Done", stack);
        var result = dialog.ShowDialog() == true;
        resultPreview = current;
        return result;
    }
}
