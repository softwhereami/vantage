using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CodexControlCenter.Core;
using Microsoft.Win32;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private readonly WrapPanel _pluginShelf = new();
    private readonly WrapPanel _skillShelf = new();
    private readonly TextBlock _resourceStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 10) };
    private readonly ListBox _resourceList = new();
    private readonly TextBlock _resourceTitle = new() { FontSize = 21, FontWeight = FontWeights.SemiBold };
    private readonly StackPanel _skillInstallRow = new() { Margin = new Thickness(0, 8, 0, 9) };
    private readonly TextBox _resourceFilter = new() { MaxLength = 120 };
    private string _resourceKind = "skill";
    private string? _resourceLoadingFor;
    private bool _installingSkill;

    private void InitializeResourceShelf()
    {
        var panel = new StackPanel { Margin = new Thickness(8, 4, 8, 10) };
        ResourcesShelfHost.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _resourceStatus.SetResourceReference(ForegroundProperty, "Muted");
        panel.Children.Add(_resourceStatus);
        AddGroup("Plugins", "plugin", _pluginShelf);
        AddGroup("Skills", "skill", _skillShelf);
        BindSessionResources();

        void AddGroup(string name, string kind, WrapPanel shelf)
        {
            var heading = new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 5, 0, 5) };
            panel.Children.Add(heading);
            panel.Children.Add(shelf);
            var more = new Button { Content = "View all " + name.ToLowerInvariant(), HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 3, 0, 9), Style = (Style)FindResource("QuietButton") };
            more.Click += async (_, _) => { _resourceKind = kind; ShowTool(ResourcesTab); BindSessionResources(); await ReloadSessionResourcesAsync(); };
            panel.Children.Add(more);
        }
    }

    private FrameworkElement CreateResourceDirectory()
    {
        var page = new DockPanel { Margin = new Thickness(18), MaxWidth = 720 };
        var header = new StackPanel();
        var back = new Button { Content = "‹ Chat", HorizontalAlignment = HorizontalAlignment.Left, Style = (Style)FindResource("QuietButton") };
        back.Click += (_, _) => ShowTool(ConversationTab);
        header.Children.Add(back);
        header.Children.Add(_resourceTitle);
        header.Children.Add(new TextBlock { Text = "Choose resources for the selected chat and its project. The default is Don’t use.", TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 9), Foreground = (Brush)FindResource("Muted") });
        header.Children.Add(_skillInstallRow);
        var apply = new Button { Content = "Reconnect to apply skill rules", HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 0, 8), Style = (Style)FindResource("QuietButton") };
        apply.Click += async (_, _) => await _viewModel.ApplySkillBlocksAsync();
        header.Children.Add(apply);
        header.Children.Add(_resourceFilter);
        AutomationProperties.SetName(_resourceFilter, "Filter resources by name");
        _resourceFilter.ToolTip = "Filter resources by name";
        _resourceFilter.TextChanged += (_, _) => FillResourceDirectory();
        _resourceList.SelectionMode = SelectionMode.Single;
        _resourceList.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_resourceList, source) is ListBoxItem row
                && row.Tag is SessionResourceRule rule) ShowResourcePolicy(row, rule);
        };
        _resourceList.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || _resourceList.SelectedItem is not ListBoxItem { Tag: SessionResourceRule rule } row) return;
            e.Handled = true;
            ShowResourcePolicy(row, rule);
        };
        DockPanel.SetDock(header, Dock.Top);
        page.Children.Add(header);
        page.Children.Add(_resourceList);
        InitializeSkillInstaller();
        FillResourceDirectory();
        return page;
    }

    private void BindSessionResources()
    {
        if (ResourcesShelfHost.Content is null) return;
        var chat = _viewModel.SelectedSession;
        var rows = _viewModel.RulesForSession(chat?.Id);
        if (string.IsNullOrEmpty(_resourceLoadingFor))
            _resourceStatus.Text = chat is null ? "Open a chat to choose its resources." : rows.Count == 0 ? "No resources found for this chat." : chat.Name;
        FillShelf(_pluginShelf, "plugin");
        FillShelf(_skillShelf, "skill");
        FillResourceDirectory();
        UpdateAttachmentsLabel();

        void FillShelf(WrapPanel shelf, string kind)
        {
            shelf.Children.Clear();
            foreach (var rule in rows.Where(rule => rule.Resource.Kind == kind)
                .OrderByDescending(rule => kind == "skill" ? _viewModel.SentSkillUsage(rule.Resource.Id) : 0)
                .ThenBy(rule => rule.Policy == ResourcePolicy.Off)
                .ThenBy(rule => rule.Resource.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(rule => rule.Resource.Id, StringComparer.Ordinal).Take(4))
            {
                var button = new Button { Content = new TextBlock { Text = rule.Resource.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 78 }, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(8, 3, 8, 3),
                    ToolTip = $"{rule.Resource.Name} · {CurrentPolicyLabel(rule)}", Style = (Style)FindResource("QuietButton") };
                if (rule.Policy != ResourcePolicy.Off) button.Background = (Brush)FindResource("Selected");
                button.Click += (_, _) => ShowResourcePolicy(button, rule);
                shelf.Children.Add(button);
            }
        }
    }

    private void FillResourceDirectory()
    {
        if (_resourceList.Parent is null) return;
        var filter = _resourceFilter.Text.Trim();
        _resourceTitle.Text = _resourceKind == "skill" ? "Skills" : "Plugins";
        _skillInstallRow.Visibility = _resourceKind == "skill" ? Visibility.Visible : Visibility.Collapsed;
        _resourceList.Items.Clear();
        foreach (var rule in _viewModel.RulesForSession(_viewModel.SelectedSession?.Id).Where(rule => rule.Resource.Kind == _resourceKind
            && (rule.Resource.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                rule.Resource.Target.Contains(filter,StringComparison.OrdinalIgnoreCase))).OrderBy(rule => rule.Resource.Name))
        {
            var content = new DockPanel { Margin = new Thickness(3, 3, 3, 3) };
            var policy = new TextBlock { Text = CurrentPolicyLabel(rule) + "  ▾", Foreground = (Brush)FindResource("Muted"),
                Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(policy, Dock.Right);
            content.Children.Add(policy);
            content.Children.Add(new TextBlock { Text = rule.Resource.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            var info = new StackPanel();
            info.Children.Add(content);
            string source = $"{_viewModel.ResourceAvailability(rule.Resource)} · {Operations.Safe(rule.Resource.Target,420)}";
            var subtitle = new TextBlock { Text = source, ToolTip = source, TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(3,0,3,3), Foreground = (Brush)FindResource("Muted") };
            info.Children.Add(subtitle);
            _resourceList.Items.Add(new ListBoxItem { Content = info, Tag = rule, ToolTip = rule.Resource.Name + "\n" + source,
                HorizontalContentAlignment = HorizontalAlignment.Stretch });
        }
    }

    private void ShowResourcePolicy(FrameworkElement target, SessionResourceRule rule)
    {
        if (_viewModel.SelectedSession is not { } chat) return;
        var originalDirectory = _viewModel.ProjectDirectory;
        var menu = CreateWorkbenchMenu();
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        foreach (var choice in new[] { ResourcePolicy.Once, ResourcePolicy.Always, ResourcePolicy.WhenNeeded, ResourcePolicy.Off })
        {
            var item = new MenuItem { Header = PolicyLabel(choice), IsCheckable = true, IsChecked = rule.Policy == choice && (choice != ResourcePolicy.WhenNeeded || _viewModel.ResourceScope(rule.Resource) == "all chats"),
                IsEnabled = rule.Resource.Enabled || choice == ResourcePolicy.Off };
            item.Click += (_, _) =>
            {
                if (_viewModel.SelectedSession?.Id != chat.Id || originalDirectory != _viewModel.ProjectDirectory) return;
                if (choice != ResourcePolicy.Off && (!ReviewResource(rule.Resource, PolicyLabel(choice)) || _viewModel.SelectedSession?.Id != chat.Id ||
                    originalDirectory != _viewModel.ProjectDirectory)) return;
                if (_viewModel.SetResourcePolicy(chat.Id, rule.Resource, choice))
                    _viewModel.ReportStatus($"{rule.Resource.Name} · {PolicyLabel(choice)}");
                BindSessionResources();
            };
            menu.Items.Add(item);
        }
        var local = new MenuItem { Header = "When needed in this chat", IsCheckable = true,
            IsChecked = rule.Policy == ResourcePolicy.WhenNeeded && _viewModel.ResourceScope(rule.Resource) == "chat", IsEnabled = rule.Resource.Enabled };
        local.Click += (_,_) =>
        {
            if (_viewModel.SelectedSession?.Id != chat.Id || originalDirectory != _viewModel.ProjectDirectory ||
                !ReviewResource(rule.Resource,"When needed in this chat") || originalDirectory != _viewModel.ProjectDirectory ||
                _viewModel.SelectedSession?.Id != chat.Id) return;
            if (_viewModel.SetChatResourcePolicy(chat.Id,rule.Resource,ResourcePolicy.WhenNeeded)) BindSessionResources();
        };
        menu.Items.Add(local);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Project", IsEnabled = false });
        foreach (var (label, choice) in new[]
        {
            ("Allow when needed in this project", ResourcePolicy.WhenNeeded),
            ("Turn off for this project", ResourcePolicy.Off)
        })
        {
            var item = new MenuItem { Header = label, IsCheckable = true,
                IsChecked = _viewModel.ResourceScope(rule.Resource) == "project" && rule.Policy == choice,
                IsEnabled = _viewModel.ProjectDirectory is not null && (rule.Resource.Enabled || choice == ResourcePolicy.Off) };
            item.Click += (_, _) =>
            {
                if (_viewModel.SelectedSession?.Id != chat.Id || originalDirectory != _viewModel.ProjectDirectory) return;
                var project = _viewModel.ProjectDirectory;
                if (choice != ResourcePolicy.Off && (!ReviewResource(rule.Resource, $"{label} · {project}") ||
                    _viewModel.SelectedSession?.Id != chat.Id || _viewModel.ProjectDirectory != project)) return;
                if (_viewModel.SetProjectResourcePolicy(chat.Id, rule.Resource, choice))
                    _viewModel.ReportStatus($"{rule.Resource.Name} · {label}");
                BindSessionResources();
            };
            menu.Items.Add(item);
        }
        var scope=_viewModel.ResourceScope(rule.Resource);
        if (scope!="default")
        {
            menu.Items.Add(new Separator());
            var inherit=new MenuItem {Header=$"Remove saved rule · {scope}"};
            inherit.Click+=(_,_)=>
            {
                if(!Confirm($"Remove the {scope} rule for {rule.Resource.Name}? A wider rule may become active. Use Off to block this chat instead.") ||
                    _viewModel.SelectedSession?.Id!=chat.Id || originalDirectory!=_viewModel.ProjectDirectory ||
                    _viewModel.ResourceScope(rule.Resource)!=scope) return;
                if (_viewModel.RemoveResourceOverride(chat.Id,rule.Resource,scope))
                {
                    BindSessionResources();
                    _viewModel.ReportStatus($"{rule.Resource.Name} · now using {_viewModel.ResourceScope(rule.Resource)} policy");
                }
            };
            menu.Items.Add(inherit);
        }
        target.ContextMenu = menu;
        menu.Closed += (_, _) => target.ContextMenu = null;
        menu.IsOpen = true;
    }

    private bool ReviewResource(SessionResource resource, string scope) =>
        Confirm($"{resource.Kind} · {resource.Name}\nRuntime target · {Operations.Safe(resource.Target, 420)}\n" +
            $"{_viewModel.ResourceAvailability(resource)}\nAccount · {CodexPaths.ProfileName} · {_viewModel.SelectedSession?.Name}\nScope · {scope}\nPublisher identity and contents are not verified by Vantage. Apply this policy?");

    private string CurrentPolicyLabel(SessionResourceRule rule) => rule.Policy == ResourcePolicy.WhenNeeded
        ? "When needed · " + _viewModel.ResourceScope(rule.Resource) : PolicyLabel(rule.Policy);

    private static string PolicyLabel(ResourcePolicy policy) => policy switch
    {
        ResourcePolicy.Once => "Use once",
        ResourcePolicy.Always => "Always in this chat",
        ResourcePolicy.WhenNeeded => "When needed in all chats",
        _ => "Don’t use"
    };

    private bool ResourceViewIsVisible() => ResourcesShelfHost.IsVisible || ReferenceEquals(WorkspaceView.Content, ModuleContent(ResourcesTab)) && WorkspaceView.IsVisible;

    private async Task ReloadSessionResourcesAsync(bool force = false)
    {
        if (_viewModel.SelectedSession is not { } chat || _viewModel.ProjectDirectory is not { } folder || _resourceLoadingFor == chat.Id) return;
        _resourceLoadingFor = chat.Id;
        if (_viewModel.RulesForSession(chat.Id).Count == 0) _resourceStatus.Text = "Reading installed resources…";
        try
        {
            var result = await _viewModel.LoadSessionResourcesAsync(chat.Id, folder, force);
            if (_viewModel.SelectedSession?.Id == chat.Id && result.Unavailable is { } warning) _viewModel.ReportStatus(warning);
        }
        catch (Exception error) { _viewModel.ReportStatus($"Could not load resources: {error.Message}"); }
        finally
        {
            if (_resourceLoadingFor == chat.Id) _resourceLoadingFor = null;
            if (_viewModel.SelectedSession?.Id == chat.Id) BindSessionResources();
        }
    }

    private void InitializeSkillInstaller()
    {
        var field = new TextBox { MinWidth = 190, MaxLength = 600, ToolTip = "Paste a GitHub repository URL or choose a local skill" };
        AutomationProperties.SetName(field, "GitHub skill URL");
        var inputs = new DockPanel { AllowDrop = true };
        var add = new Button { Content = "+", ToolTip = "Choose local ZIP or SKILL.md", Margin = new Thickness(0, 0, 5, 0) };
        AutomationProperties.SetName(add, "Choose a local skill");
        var install = new Button { Content = "Install", Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(add, Dock.Left);
        DockPanel.SetDock(install, Dock.Right);
        inputs.Children.Add(add);
        inputs.Children.Add(install);
        inputs.Children.Add(field);
        _skillInstallRow.Children.Add(inputs);
        var hint = new TextBlock { Text = "Paste a GitHub URL or drop a ZIP, folder, or SKILL.md here.", TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0), Foreground = (Brush)FindResource("Muted") };
        _skillInstallRow.Children.Add(hint);
        var bundledPath = System.IO.Path.Combine(AppContext.BaseDirectory, "BundledSkills", "codex-control-center-vault", "SKILL.md");
        var vault = new Button { Content = "Install Vault skill", HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 5, 0, 0), Style = (Style)FindResource("QuietButton"),
            IsEnabled = File.Exists(bundledPath), ToolTip = "Install the bundled Vantage Vault skill" };
        var installedVaultPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agents", "skills", "codex-control-center-vault", "SKILL.md");
        if (File.Exists(installedVaultPath))
        {
            var matches = File.Exists(bundledPath) && File.ReadAllBytes(installedVaultPath).AsSpan()
                .SequenceEqual(File.ReadAllBytes(bundledPath));
            vault.Content = matches ? "Vault skill installed" : "Vault skill already installed";
            vault.IsEnabled = false;
            vault.ToolTip = $"Installed at {installedVaultPath}";
            hint.Text = matches ? $"Vault skill installed at {installedVaultPath}" : $"Installed Vault skill differs from the bundle: {installedVaultPath}";
        }
        vault.Click += async (_, _) => await InstallSkillAsync(bundledPath, remote: false, hint);
        var workspace = System.IO.Path.Combine(AppContext.BaseDirectory, "BundledSkills", "Workspace");
        var workflows = new Button { Content = "Install workspace skills", HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 5, 0, 0), Style = (Style)FindResource("QuietButton"),
            IsEnabled = Directory.Exists(workspace), ToolTip = "Install the optional Follow and Review skills" };
        workflows.Click += async (_, _) => await InstallSkillAsync(workspace, remote: false, hint);
        _skillInstallRow.Children.Add(new WrapPanel { Children = { vault, workflows } });
        install.Click += async (_, _) => { if (field.Text.Trim() is { Length: > 0 } url) await InstallSkillAsync(url, remote: true, hint); };
        field.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); } };
        add.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Choose a skill", Filter = "Skill ZIP or SKILL.md|*.zip;SKILL.md", CheckFileExists = true };
            if (picker.ShowDialog(this) == true) await InstallSkillAsync(picker.FileName, remote: false, hint);
        };
        inputs.PreviewDragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        };
        inputs.PreviewDrop += async (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths) return;
            e.Handled = true;
            await InstallSkillAsync(paths[0], remote: false, hint);
        };
    }

    private async Task InstallSkillAsync(string input, bool remote, TextBlock status)
    {
        if (_installingSkill) return;
        _installingSkill = true;
        status.Text = "Reading skill package…";
        try
        {
            var recipient = _viewModel.SelectedSession?.Id;
            var directory = _viewModel.ProjectDirectory;
            bool Review(SkillPackageReview package) => Dispatcher.Invoke(() =>
            {
                bool Current() => IsActive && _viewModel.SelectedSession?.Id == recipient &&
                    _viewModel.ProjectDirectory == directory && _skillInstallRow.IsVisible;
                if (!Current()) return false;
                var inventory = new TextBox { IsReadOnly = true, Height = Math.Clamp(ActualHeight - 365,100,310),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Text = string.Join("\n",package.Files.Select(x => $"{x.Path}   ·   {x.Bytes:N0} bytes   ·   {x.Sha256}")) };
                AutomationProperties.SetName(inventory,"Package files and SHA-256 checksums");
                var form = new StackPanel { Children = {
                    new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
                        $"From {package.Source}\nInstall {package.Files.Count} files into {package.Destination}\n" +
                        "This folder is shared by tools running as your Windows user. Publisher unverified. Review the files and SHA-256 checksums. Installation does not activate a Vantage policy." },
                    inventory } };
                return LocalDialog("Review skill installation","Install reviewed files",form).ShowDialog() == true &&
                    _viewModel.SelectedSession?.Id == recipient && _viewModel.ProjectDirectory == directory;
            });
            var names = await Task.Run(() => SkillPackageInstaller.InstallAsync(input, remote, Review));
            if (names.Count == 0) { status.Text = "Installation cancelled. No skills were added."; return; }
            status.Text = "Installed " + string.Join(", ", names) + ". Default policy is Don’t use.";
            await ReloadSessionResourcesAsync(force: true);
        }
        catch (Exception error) { status.Text = $"Could not install: {error.Message}"; }
        finally { _installingSkill = false; }
    }
}


