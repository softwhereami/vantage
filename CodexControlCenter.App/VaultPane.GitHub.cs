using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class VaultPane
{
    private GitHubVaultStore? gitHubStore;

    public GitHubVaultStore? GitHubStore
    {
        get => gitHubStore;
        set
        {
            gitHubStore = value;
            UpdateGitHubActions();
        }
    }

    private sealed record ExportScope(string Path, string Label, string FileName);

    private void SignInToGitHub(object sender, RoutedEventArgs e)
    {
        if (EditingOrBusy() || GitHubStore is not { } gitHub) return;
        TryVaultAction(() =>
        {
            using var signIn = Process.Start(gitHub.SignInCommand());
            SetStatus("Complete GitHub sign-in in the terminal or browser.");
        });
    }

    private void ShowExportMenu(object sender, RoutedEventArgs e)
    {
        if (EditingOrBusy() || sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button };
        var zip = new MenuItem { Header = "ZIP archive…" };
        zip.Click += (_, _) => ExportArchive(sender, e);
        menu.Items.Add(zip);
        var remote = new MenuItem
        {
            Header = "Private GitHub repository…", IsEnabled = GitHubStore is not null,
            ToolTip = GitHubStore is null ? "GitHub CLI is required to publish a Vault snapshot." : null
        };
        remote.Click += (_, _) => PublishToGitHub();
        menu.Items.Add(remote);
        menu.IsOpen = true;
    }

    private ExportScope[] ExportScopes()
    {
        var whole = new ExportScope("", "Entire Vault", "Vault");
        if (selected.RelativePath.Length == 0 || selected.GitHubLink is not null) return [whole];
        var kind = selected.IsFolder ? "branch" : selected.Note is not null ? "note" : "file";
        var name = selected.IsFolder ? selected.Label : Path.GetFileNameWithoutExtension(selected.RelativePath);
        return [new(selected.RelativePath, $"Selected {kind} · {selected.Label}", name), whole];
    }

    private (ExportScope Scope, string Repository, bool LinkOnly)? PromptExport(bool github, ExportScope? selectedScope = null)
    {
        var root = new StackPanel { Margin = new Thickness(16, 12, 16, 16) };
        var scope = new ComboBox
        {
            ItemsSource = selectedScope is null ? ExportScopes() : new[] { selectedScope }, DisplayMemberPath = nameof(ExportScope.Label),
            SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 13)
        };
        root.Children.Add(Field("Export", scope));
        root.Children.Add(scope);
        var repository = new TextBox { MaxLength = 300, Margin = new Thickness(0, 0, 0, 9) };
        var linkOnly = new CheckBox
        {
            Content = "Keep only a link on this computer", IsChecked = selectedScope is not null,
            Margin = new Thickness(0, 2, 0, 4)
        };
        if (github)
        {
            root.Children.Add(Field("Private GitHub repository URL", repository));
            root.Children.Add(repository);
            root.Children.Add(linkOnly);
            root.Children.Add(new TextBlock
            {
                Text = "You’ll confirm local removal after GitHub verifies the upload.",
                Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            });
        }

        var accept = DialogAction(github ? "Publish snapshot" : "Choose ZIP location");
        accept.IsEnabled = !github;
        root.Children.Add(accept);
        var dialog = CreateVaultPrompt(github ? "Export Vault to GitHub" : "Export Vault ZIP", root);
        dialog.Width = 440;
        accept.Click += (_, _) => dialog.DialogResult = true;
        repository.TextChanged += (_, _) => accept.IsEnabled = Uri.TryCreate(repository.Text.Trim(), UriKind.Absolute, out var url) &&
            url.Scheme == "https" && url.Host == "github.com";
        dialog.Loaded += (_, _) =>
        {
            if (github) repository.Focus();
            else scope.Focus();
        };
        return dialog.ShowDialog() == true && scope.SelectedItem is ExportScope item
            ? (item, repository.Text.Trim(), linkOnly.IsChecked == true) : null;

        Label Field(string text, Control target) => new()
        {
            Content = text, Target = target, Padding = new Thickness(0, 3, 0, 4),
            Foreground = (Brush)FindResource("Ink")
        };
    }

    private async void PublishToGitHub(ExportScope? selectedScope = null)
    {
        if (EditingOrBusy() || GitHubStore is not { } github || PromptExport(github: true, selectedScope) is not { } input) return;
        busy = true;
        SetEditing(false);
        SetStatus("Preparing Vault snapshot…");
        VaultGitHubLink? published = null;
        try
        {
            using var snapshot = await Task.Run(() => workspace.PrepareLocalExport(input.Scope.Path));
            SetStatus("Publishing to the private GitHub repository…");
            published = await github.PublishAsync(input.Repository, snapshot.SourcePath);
            ActivityRecorded?.Invoke("Vault snapshot published to GitHub", published.Repository);
            if (!input.LinkOnly || snapshot.Skipped != 0 ||
                !Confirm($"GitHub verified the upload to {published.Repository}. Replace the local contents of {snapshot.Entry.Label} with a read-only GitHub link?",
                    "Replace local Vault contents", "Keep only the GitHub link"))
            {
                var skipped = snapshot.Skipped > 0 ? $" · {snapshot.Skipped} protected items excluded" : "";
                SetStatus($"Published to {published.Repository}. Local files kept{skipped}.");
                return;
            }

            SetStatus("Saving the link and removing verified local copies…");
            await Task.Run(() => workspace.KeepGitHubLinkOnly(snapshot, published));
            ReloadExplorer(snapshot.Entry.RelativePath);
            SetStatus($"Saved a GitHub link to {published.Repository}.");
            ActivityRecorded?.Invoke("Vault local contents replaced with link", snapshot.Entry.Label);
        }
        catch (Exception ex) when (IsVaultError(ex) || ex is InvalidOperationException or System.Text.Json.JsonException)
        {
            SetStatus(published is null ? ex.Message : $"Published to GitHub. {ex.Message}");
        }
        finally
        {
            busy = false;
            SetEditing(false);
        }
    }

    private void OpenGitHubLink(object sender, RoutedEventArgs e) => OpenSelectedGitHubLink();

    private void OpenSelectedGitHubLink()
    {
        if (EditingOrBusy() || selected.GitHubLink is not { } link) return;
        if (GitHubStore is not { } github || Window.GetWindow(this) is not { } owner)
        {
            SetStatus("GitHub CLI is required to open this linked item.");
            return;
        }
        new VaultGitHubLinkWindow(owner, github, link, selected.Label).ShowDialog();
    }

    private void UpdateGitHubActions()
    {
        GitHubSignInButton.IsEnabled = GitHubStore is not null && !busy && !editing;
        GitHubSignInButton.ToolTip = GitHubStore is null ? "Install GitHub CLI to sign in for Vault exports." : "Sign in with GitHub CLI.";
        OpenGitHubLinkButton.Visibility = Visible(selected.GitHubLink is not null);
        OpenGitHubLinkButton.IsEnabled = GitHubStore is not null && !busy && !editing;
    }
}
