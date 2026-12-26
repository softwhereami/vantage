using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

internal sealed class VaultGitHubLinkWindow : Window
{
    private const int MaxInlineBytes = 256 * 1024;
    private readonly GitHubVaultStore github;
    private readonly VaultGitHubLink link;
    private readonly Window workspaceOwner;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TreeView files = new() { Margin = new Thickness(0, 0, 10, 0), BorderThickness = new Thickness(0) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 7) };
    private readonly TextBlock path = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox preview = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly Button open = new()
    {
        Content = "Open in associated app", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Right
    };
    private int selectionVersion;
    private bool closed;

    public VaultGitHubLinkWindow(Window owner, GitHubVaultStore github, VaultGitHubLink link, string label)
    {
        workspaceOwner = owner;
        this.github = github;
        this.link = link;
        Owner = owner;
        Title = label + " on GitHub";
        Width = 795;
        Height = 520;
        MinWidth = 500;
        MinHeight = 370;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        preview.Background = (Brush)Application.Current.FindResource("Canvas");
        preview.Foreground = (Brush)Application.Current.FindResource("Ink");
        status.Foreground = (Brush)Application.Current.FindResource("Muted");
        AutomationProperties.SetName(preview, "Linked file preview");
        AutomationProperties.SetName(files, "Linked Vault tree");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        var layout = new DockPanel { Margin = new Thickness(13) };
        var repository = new TextBlock
        {
            Text = $"{link.Repository}  ·  {link.Commit[..Math.Min(link.Commit.Length, 8)]}",
            TextWrapping = TextWrapping.Wrap, Foreground = status.Foreground, Margin = new Thickness(0, 0, 0, 9)
        };
        DockPanel.SetDock(repository, Dock.Top);
        layout.Children.Add(repository);
        var panels = new Grid();
        panels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(215) });
        panels.ColumnDefinitions.Add(new ColumnDefinition());
        panels.Children.Add(files);
        var reader = new DockPanel();
        var header = new StackPanel { Children = { path, status } };
        DockPanel.SetDock(header, Dock.Top);
        reader.Children.Add(header);
        DockPanel.SetDock(open, Dock.Bottom);
        reader.Children.Add(open);
        reader.Children.Add(preview);
        Grid.SetColumn(reader, 1);
        panels.Children.Add(reader);
        layout.Children.Add(panels);
        WorkbenchDialogChrome.SetContent(this, layout);
        files.SelectedItemChanged += async (_, _) => await ReadSelected();
        open.Click += async (_, _) => await OpenSelected();
        Loaded += async (_, _) => await LoadFiles();
        Closed += (_, _) => { closed = true; lifetime.Cancel(); lifetime.Dispose(); };
    }

    private VaultGitHubFile? Selection => (files.SelectedItem as TreeViewItem)?.Tag as VaultGitHubFile;

    private async Task LoadFiles()
    {
        status.Text = "Reading the private GitHub snapshot…";
        try
        {
            var tree = await github.ListAsync(link, lifetime.Token);
            if (closed) return;
            var branches = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
            foreach (var file in tree.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
            {
                var parts = file.Path.Split('/');
                ItemCollection siblings = files.Items;
                string branch = "";
                foreach (var segment in parts.Take(parts.Length - 1))
                {
                    branch = branch.Length == 0 ? segment : branch + "/" + segment;
                    if (!branches.TryGetValue(branch, out var node))
                    {
                        node = new TreeViewItem { Header = segment };
                        siblings.Add(node);
                        branches.Add(branch, node);
                    }
                    siblings = node.Items;
                }
                siblings.Add(new TreeViewItem { Header = parts[^1], Tag = file, ToolTip = file.Path });
            }
            status.Text = tree.Count == 0 ? "This snapshot contains no files." : "Select a file to preview it.";
            if (!link.IsFolder && files.Items[0] is TreeViewItem fileItem) fileItem.IsSelected = true;
        }
        catch (Exception ex) when (IsRemoteError(ex))
        {
            if (!closed) status.Text = ex.Message;
        }
    }

    private async Task ReadSelected()
    {
        int version = ++selectionVersion;
        open.Visibility = preview.Visibility = Visibility.Collapsed;
        preview.Text = "";
        if (Selection is not { } file)
        {
            path.Text = "";
            status.Text = "Select a file to preview it.";
            return;
        }
        path.Text = file.Path;
        var entry = EntryFor(file);
        if (VaultWorkspace.HasAssociatedApp(entry))
        {
            status.Text = $"{file.Size:N0} bytes · Available in an associated app";
            open.Visibility = Visibility.Visible;
            return;
        }
        if (!VaultWorkspace.IsInlineText(entry) || file.Size > MaxInlineBytes)
        {
            status.Text = "Inline preview unavailable for this file.";
            return;
        }
        status.Text = "Loading file…";
        try
        {
            var data = await github.ReadAsync(link, file, lifetime.Token);
            if (closed || version != selectionVersion) return;
            preview.Text = VaultWorkspace.ReadGitHubPreview(file.Path, data);
            preview.Visibility = Visibility.Visible;
            status.Text = "Read-only snapshot";
        }
        catch (Exception ex) when (IsRemoteError(ex))
        {
            if (!closed && version == selectionVersion) status.Text = ex.Message;
        }
    }

    private async Task OpenSelected()
    {
        if (Selection is not { } file || !VaultWorkspace.HasAssociatedApp(EntryFor(file))) return;
        int version = selectionVersion;
        open.IsEnabled = false;
        status.Text = "Downloading a temporary copy…";
        DirectoryInfo? temporary = null;
        try
        {
            var data = await github.ReadAsync(link, file, lifetime.Token);
            if (closed || version != selectionVersion) return;
            temporary = Directory.CreateTempSubdirectory("codex-vault-linked-");
            var downloaded = Path.Combine(temporary.FullName, "Vault file" + Path.GetExtension(file.Path));
            await File.WriteAllBytesAsync(downloaded, data, lifetime.Token);
            if (closed || version != selectionVersion) return;
            if (OperatingSystem.IsWindows())
            {
                try { File.WriteAllText(downloaded + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            using var process = Process.Start(new ProcessStartInfo(downloaded) { UseShellExecute = true });
            var directory = temporary;
            workspaceOwner.Closed += (_, _) => CleanTemporary(directory, downloaded);
            temporary = null;
            status.Text = "Opened a temporary copy.";
        }
        catch (Exception ex) when (IsRemoteError(ex))
        {
            if (!closed && version == selectionVersion) status.Text = ex.Message;
        }
        finally
        {
            if (temporary is not null) CleanTemporary(temporary, Path.Combine(temporary.FullName, "Vault file" + Path.GetExtension(file.Path)));
            if (!closed) open.IsEnabled = true;
        }
    }

    private static VaultEntry EntryFor(VaultGitHubFile file) => new(file.Path, file.Path, false);

    private static void CleanTemporary(DirectoryInfo directory, string file)
    {
        try { File.Delete(file); directory.Delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsRemoteError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or OperationCanceledException or System.Text.Json.JsonException
        or System.ComponentModel.Win32Exception;
}
