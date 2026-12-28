using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    internal record LayoutState(double Navigation, double Inspector, double Bottom, bool FilesOnly, string? Selected,
        string? InspectorSelection, string? BottomSelection, string[] OpenTabs,
        Dictionary<string, string> Docks, string[] Pinned, bool SystemVisible = false,
        Dictionary<string,WindowPlacement>? Floating = null);
    internal record WindowPlacement(double Left,double Top,double Width,double Height);
    private record SavedLayouts(string Startup, Dictionary<string, LayoutState> Layouts);
    private readonly Dictionary<string, TabItem> _modules = new(StringComparer.Ordinal);
    private readonly Dictionary<TabItem, string> _moduleNames = [];
    private readonly HashSet<TabItem> _workspacePages = [];
    private readonly Dictionary<TabItem, object> _pageContent = [];
    private readonly HashSet<TabItem> _pinnedModules = [];
    private readonly Stack<TabItem> _closedModules = [];
    private readonly Dictionary<TabItem, Window> _detached = [];
    private readonly Dictionary<TabItem,TabControl> _returnDock = [];
    private TabItem? _dragModule;
    private Point _dragOrigin;
    private double _navigationWidth = 236;
    private double _inspectorWidth = 254;
    private bool _showCompactInspector;
    private double _bottomHeight = 264;
    private LayoutState? _defaultLayout;
    private WindowState? _beforeFullscreen;
    private static string LayoutPath => Path.Combine(CodexPaths.AppData, "workbench-layout.json");

    private void InitializeLayout(bool restoreSaved)
    {
        Add("development", ConversationTab); Add("editor", EditorTab); Add("activity", ActivityTab);
        Add("context", ContextTab); Add("vault", VaultTab); Add("profiles", ProfilesTab);
        Add("plan", PlanTab); Add("sessions", SessionsTab);
        Add("bookmarks", SessionToolsTab); Add("history", HistorySearchTab);
        Add("git", GitTab); Add("resources", ResourcesTab); Add("detail", DetailTab);
        Add("terminal", TerminalTab); Add("diagnostics", DiagnosticsTab); Add("agents", AgentsTab);
        Add("widget-pins", WidgetInspectorTab);
        Add("usage", UsageTab); Add("resource-shelf", ResourcesInspectorTab);
        Add("operations", OperationsTab);
        Add("browser", BrowserTab); Add("virtual-machine", VirtualMachineTab);
        foreach (var page in new[] { ContextTab, PlanTab, SessionsTab, SessionToolsTab, HistorySearchTab, ResourcesTab })
        {
            CenterTabs.Items.Remove(page);
            _workspacePages.Add(page);
        }
        foreach (var dock in new[] { CenterTabs, InspectorTabs, BottomTabs }) WireDock(dock);
        CenterTabs.SelectedItem = ConversationTab;
        SyncCenterTabs();
        InspectorTabs.SelectedItem = UsageTab;
        ActivityList.IsVisibleChanged += (_, _) =>
        {
            if (ActivityList.IsVisible) ScheduleFollow();
            else PauseFollowing();
        };
        ActivityList.PreviewMouseDown += (_, _) => PauseFollowing();
        ActivityList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
                PauseFollowing();
        };
        SetInspectorWidth(_inspectorWidth);
        SizeChanged += (_, change) =>
        {
            AdaptWorkbenchWidth();
            if ((change.PreviousSize.Width < 1200) != (ActualWidth < 1200) || change.PreviousSize.Width == 0) RefreshStationKeys();
            ResizeDeck();
        };
        MarkDestination("development");
        _defaultLayout = CaptureLayout();
        if (restoreSaved && File.Exists(LayoutPath)) RestoreLayout(quiet: true);

        void Add(string key, TabItem tab)
        {
            _modules.Add(key, tab);
            _moduleNames.Add(tab, key);
            tab.ContextMenuOpening += (_, _) => tab.ContextMenu = CreateTabMenu(tab);
            tab.ContextMenu = CreateTabMenu(tab);
        }
    }

    private void EnsureModule(TabItem tab)
    {
        if (tab == GitTab) SourceControlGitHost.Content ??= CreateGitWorkspace();
        if (ModuleContent(tab) is not null) return;
        if (tab == ResourcesTab) tab.Content = CreateResourceDirectory();
        else if (tab == OperationsTab) tab.Content = CreateOperations();
        else if (tab == BrowserTab) tab.Content = CreateBrowserWorkspace();
        else if (tab == VirtualMachineTab) tab.Content = CreateVirtualMachineWorkspace();
        else if (tab == VaultTab) InitializeVault();
        else if (tab == ProfilesTab) InitializeProfiles();
        else if (tab == PlanTab) InitializePlan();
    }

    private void CenterTools_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        foreach (var tab in CenterTabs.Items.OfType<TabItem>().Where(t => !IsCoreTab(t)))
        {
            var item = new MenuItem { Header = WorkspaceName(_moduleNames[tab]), IsChecked = tab.IsSelected };
            item.Click += (_, _) => ShowTool(tab);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private bool IsCoreTab(TabItem tab) => tab == ConversationTab || tab == EditorTab || tab == ActivityTab;

    private void SyncCenterTabs()
    {
        foreach (var tab in CenterTabs.Items.OfType<TabItem>())
        {
            Grid.SetColumn(tab, tab == ConversationTab ? 0 : tab == EditorTab ? 1 : tab == ActivityTab ? 2 : 3);
            if (!IsCoreTab(tab)) tab.Visibility = ShowIf(tab.IsSelected);
        }
        SyncVaultIndex();
    }

    private void SyncVaultIndex()
    {
        if (VaultTab.Content is not VaultPane vault) return;
        bool active = CenterTabs.SelectedItem == VaultTab && CenterTabs.Items.Contains(VaultTab);
        if (active == (VaultIndexHost.Content != null)) return;
        vault.DockIndex(active ? VaultIndexHost : null);
        ProjectIndexHost.Visibility = ShowIf(!active);
        VaultIndexHost.Visibility = ShowIf(active);
        TreeKey.ToolTip = active ? "Vault branch index" : "Project files";
        if (active) ShowNavigation(true);
    }

    private TabControl? OwnerDock(TabItem tab)
    {
        if (_detached.TryGetValue(tab, out var window)) return window.Content as TabControl;
        return new[] { CenterTabs, InspectorTabs, BottomTabs }.FirstOrDefault(dock => dock.Items.Contains(tab));
    }

    private void ShowDockedModule(TabItem tab)
    {

        EnsureModule(tab);
        if (tab == PlanTab)
        {
            if (tab.Content is UIElement plan)
            {
                tab.Content = null;
                _pageContent[tab] = plan;
            }
            if (ModuleContent(tab) is UIElement goals) ShowNavigationTool(goals, "plan");
            return;
        }
        if (_workspacePages.Contains(tab))
        {
            if (!_pageContent.ContainsKey(tab) && tab.Content is { } content)
            {
                tab.Content = null;
                _pageContent.Add(tab, content);
            }
            ShowStandalone(ModuleContent(tab), _moduleNames[tab]);
            return;
        }
        if (tab != DetailTab || WorkspaceView.IsVisible) ShowDevelopment();
        tab.Visibility = Visibility.Visible;
        var dock = OwnerDock(tab);
        if (dock is null) return;
        if (dock == InspectorTabs)
        {
            _showCompactInspector = IsCompactWorkbench;
            SetInspectorWidth(UsageColumn.Width.Value > 0 ? UsageColumn.Width.Value : _inspectorWidth);
        }
        if (dock == BottomTabs && BottomDockRow.Height.Value == 0) SetBottomHeight(_bottomHeight);
        dock.SelectedItem = tab;
        if (dock == CenterTabs) SyncCenterTabs();
        if (tab == TerminalTab) _ = TerminalPaneControl.OpenAsync();
        if (tab == EditorTab)
        {
            MarkDestination("files");
            ScheduleEditorFollow();
        }
        if (tab == ConversationTab) MarkDestination("development");
        if (_detached.TryGetValue(tab, out var window)) window.Activate();
    }

    private object? ModuleContent(TabItem tab) => _pageContent.GetValueOrDefault(tab) ?? tab.Content;

    private void ShowStandalone(object? content, string destination)
    {
        if (content is null) return;
        if (!ReferenceEquals(WorkspaceView.Content, content)) CloseAgentTranscript();
        WorkspaceView.Content = content;
        DevelopmentView.Visibility = Visibility.Collapsed;
        WorkspaceView.Visibility = Visibility.Visible;
        MarkDestination(destination);
        StandaloneTitle.Text = WorkspaceName(destination);
    }

    private void ShowDevelopment()
    {
        CloseAgentTranscript();
        WorkspaceView.Visibility = Visibility.Collapsed;
        WorkspaceView.Content = null;
        DevelopmentView.Visibility = Visibility.Visible;
        MarkDestination(CenterTabs.SelectedItem is TabItem active && _moduleNames.TryGetValue(active, out var key)
            ? key : "development");
    }

    private void MarkDestination(string key)
    {
        WorkspaceSectionLabel.Text = WorkspaceName(key);
        if (IsLoaded && Options.Transitions && CanAnimate)
            FadeIn(WorkspaceView.IsVisible ? WorkspaceView : CenterTabs);
        var destination = key == "editor" ? "files" : key == "activity" ? "development" : key;
        foreach (var button in DestinationRail.Children.OfType<Button>())
        {
            var active = Equals(button.Tag, destination);
            System.Windows.Controls.Primitives.Selector.SetIsSelected(button, active);
            button.SetResourceReference(Control.BackgroundProperty, active ? "Selected" : "Canvas");
            button.SetResourceReference(Control.BorderBrushProperty, active ? "Accent" : "Line");
            button.SetResourceReference(Control.ForegroundProperty, active ? "Phosphor" : "Muted");
        }
        PositionRailLight(true);
    }

    private string WorkspaceName(string key) => key switch
    {
        "development" => "CONVERSATION",
        "files" or "editor" => "PROJECT EDITOR",
        "plan" => "GOALS & TASKS",
        "profiles" => "AGENT STUDIO",
        "git" => "SOURCE CONTROL",
        "browser" => "BROWSER",
        _ => _modules.GetValueOrDefault(key)?.Header?.ToString()?.ToUpperInvariant() ?? key.ToUpperInvariant()
    };

    private async void Module_Click(object sender, RoutedEventArgs e)
    {
            if (sender is not FrameworkElement { Tag: string key }) return;
        try
        {
            if (key.StartsWith("layout-", StringComparison.Ordinal))
            {
                ApplyPreset(key[7..]);
                return;
            }
            switch (key)
            {
                case "vault": ShowVault(); break;
                case "profiles": ShowProfiles(); break;
                case "plan": ShowPlan(); break;
                case "development":
                    ShowTool(ConversationTab);
                    if (Options.HomePane == "System") ShowSystem();
                    else ShowNavigation(filesOnly: false);
                    break;
                case "files":
                    ShowTool(EditorTab);
                    ShowNavigation(filesOnly: true);
                    break;
                case "navigation":
                    if (ExplorerColumn.Width.Value == 0 || SessionNavigation.Visibility == Visibility.Collapsed)
                        ShowNavigation(filesOnly: false);
                    else SetNavigationWidth(0);
                    break;
                case "inspector": ToggleInspectorRack(); break;
                case "bottom": SetBottomHeight(BottomDockRow.Height.Value > 0 ? 0 : _bottomHeight); break;
                case "monitor": Widget_Click(this, e); break;
                case "fullscreen": ToggleFullscreen(); break;
                case "reopen": ReopenModule(); break;
                case "code-search": await SearchProjectAsync(); break;
                case "fork": await ForkSelectedAsync(); break;
                case "checkpoints": Checkpoints_Click(); break;
                default: if (_modules.TryGetValue(key, out var tab)) ShowTool(tab); break;
            }
        }
        catch (Exception ex) { _viewModel.ReportStatus($"Could not open {key}: {ex.Message}"); }
    }

    private void ShowNavigation(bool filesOnly, bool reveal = true)
    {
        if (reveal && ExplorerColumn.Width.Value == 0) SetNavigationWidth(_navigationWidth);
        SelectSide(filesOnly ? "Tree" : "Chats");
        SidebarToolHost.Visibility = Visibility.Collapsed;
        SidebarToolHost.Content = null;
        SessionControls.Visibility = SessionNavigation.Visibility = filesOnly ? Visibility.Collapsed : Visibility.Visible;
        FileNavigation.Visibility = filesOnly ? Visibility.Visible : Visibility.Collapsed;
        SessionSidebar.Visibility = filesOnly ? Visibility.Collapsed : Visibility.Visible;
        AdaptWorkbenchWidth();
    }

    private void ShowNavigationTool(UIElement content, string destination)
    {
        if (ReferenceEquals(SidebarToolHost.Content, content) && SidebarToolHost.IsVisible)
        {
            ShowNavigation(filesOnly: CenterTabs.SelectedItem == EditorTab);
            MarkDestination(CenterTabs.SelectedItem == EditorTab ? "files" : "development");
            return;
        }
        ShowDevelopment();
        ShowNavigation(filesOnly: false);
        if (ExplorerColumn.Width.Value < 285) SetNavigationWidth(285);
        SelectSide("Tool");
        SessionControls.Visibility = SessionNavigation.Visibility = Visibility.Collapsed;
        SidebarToolHost.Content = content;
        SidebarToolHost.Visibility = Visibility.Visible;
        AdaptWorkbenchWidth();
        MarkDestination(destination);
    }

    private void SetNavigationWidth(double width) =>
        SetColumn(ExplorerColumn, ExplorerSplitterColumn, width, 164, ref _navigationWidth);

    private void SetInspectorWidth(double width)
    {
        SetColumn(UsageColumn, InspectorSplitterColumn, width, 190, ref _inspectorWidth);
        AdaptWorkbenchWidth();
    }

    private bool IsCompactWorkbench => ActualWidth is > 0 and < 1000;

    private void AdaptWorkbenchWidth()
    {
        const double compactLimit = 1120;
        var narrow = ActualWidth is > 0 and < compactLimit;
        var navigationLimit = SidebarToolHost.Visibility == Visibility.Visible ? 285 : Math.Max(164, ActualWidth * .195);
        ExplorerColumn.MaxWidth = narrow ? navigationLimit : double.PositiveInfinity;
        if (!IsCompactWorkbench) _showCompactInspector = false;
        var inspectorVisible = UsageColumn.Width.Value > 0 && (!IsCompactWorkbench || _showCompactInspector);
        UsageColumn.MinWidth = inspectorVisible ? 190 : 0;
        UsageColumn.MaxWidth = inspectorVisible
            ? narrow ? Math.Max(190, ActualWidth * .215) : double.PositiveInfinity
            : 0;
        InspectorSplitterColumn.Width = new GridLength(inspectorVisible ? 4 : 0);
        InspectorRack.Visibility = InspectorSplitter.Visibility = inspectorVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleInspectorRack()
    {
        if (DevelopmentView.Visibility != Visibility.Visible) ShowDevelopment();
        if (IsCompactWorkbench)
        {
            _showCompactInspector = InspectorRack.Visibility != Visibility.Visible;
            if (_showCompactInspector && UsageColumn.Width.Value == 0) SetInspectorWidth(_inspectorWidth);
            else AdaptWorkbenchWidth();
        }
        else SetInspectorWidth(UsageColumn.Width.Value > 0 ? 0 : _inspectorWidth);
    }

    private static void SetColumn(ColumnDefinition column, ColumnDefinition divider, double width, double minimum, ref double remembered)
    {
        if (column.Width.Value >= minimum) remembered = column.Width.Value;
        column.MinWidth = width > 0 ? minimum : 0;
        column.Width = new GridLength(width > 0 ? Math.Clamp(width, minimum, 490) : 0);
        divider.Width = new GridLength(width > 0 ? 4 : 0);
    }

    private void SetBottomHeight(double height)
    {
        if (BottomDockRow.Height.Value >= 105) _bottomHeight = BottomDockRow.Height.Value;
        BottomDockRow.MinHeight = height > 0 ? 105 : 0;
        BottomDockRow.Height = new GridLength(height > 0 ? Math.Clamp(height, 105, 420) : 0);
        BottomSplitterRow.Height = new GridLength(height > 0 ? 4 : 0);
        BottomPanel.Visibility = height > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResizeDeck();
    }

    private void HideBottomPanel_Click(object sender, RoutedEventArgs e) => SetBottomHeight(0);

    private void ToggleFullscreen()
    {
        if (_beforeFullscreen is { } previous)
        {
            WindowState = previous;
            MainTitleBar.Visibility = Visibility.Visible;
            _beforeFullscreen = null;
        }
        else
        {
            _beforeFullscreen = WindowState;
            MainTitleBar.Visibility = Visibility.Collapsed;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
    }

    private void WorkbenchStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Normal || _beforeFullscreen is null) return;
        MainTitleBar.Visibility = Visibility.Visible;
        _beforeFullscreen = null;
    }

    private void ApplyPreset(string preset)
    {
        switch (preset)
        {
            case "save": SaveLayout(); return;
            case "restore": RestoreLayout(); return;
            case "development":
                if (_defaultLayout is { } initial) ApplyLayout(initial);
                return;
        }
        SetNavigationWidth(preset == "conversation" ? 195 : 245);
        SetInspectorWidth(0);
        SetBottomHeight(0);
        ShowNavigation(preset == "code");
        switch (preset)
        {
            case "code": Place(EditorTab, CenterTabs); break;
            case "agents": Place(ProfilesTab, CenterTabs); Place(AgentsTab, InspectorTabs); break;
            case "vault": Place(VaultTab, CenterTabs); break;
            case "sessions": Place(SessionsTab, CenterTabs); Place(UsageTab, InspectorTabs); break;
            default: ShowTool(ConversationTab); if (preset == "conversation") ShowTool(AgentsTab); break;
        }

        void Place(TabItem tab, TabControl dock)
        {
            if (!_detached.ContainsKey(tab)) MoveModule(tab, dock, reveal: false);
            ShowTool(tab);
        }
    }

    private LayoutState CaptureLayout() => new(ExplorerColumn.Width.Value, UsageColumn.Width.Value, BottomDockRow.Height.Value,
        FileNavigation.Visibility == Visibility.Visible,
        SelectedKey(CenterTabs), SelectedKey(InspectorTabs), SelectedKey(BottomTabs),
        new[] { CenterTabs, InspectorTabs, BottomTabs }.SelectMany(x => x.Items.OfType<TabItem>()).Concat(_detached.Keys)
            .Where(x => x.Visibility == Visibility.Visible && _moduleNames.ContainsKey(x)).Select(x => _moduleNames[x]).ToArray(),
        _modules.ToDictionary(x => x.Key, x => (_returnDock.GetValueOrDefault(x.Value) ?? OwnerDock(x.Value)) == InspectorTabs
            ? "right" : (_returnDock.GetValueOrDefault(x.Value) ?? OwnerDock(x.Value)) == BottomTabs ? "bottom" : "center"),
        _pinnedModules.Select(x => _moduleNames[x]).ToArray(), SystemPanel.Visibility == Visibility.Visible,
        _detached.Where(x=>_moduleNames.ContainsKey(x.Key) && x.Value.IsLoaded && !x.Value.RestoreBounds.IsEmpty)
            .ToDictionary(x=>_moduleNames[x.Key],x=>
            {
                var b=x.Value.RestoreBounds;
                return new WindowPlacement(b.Left,b.Top,b.Width,b.Height);
            }));

    private string? SelectedKey(TabControl dock) =>
        dock.SelectedItem is TabItem tab ? _moduleNames.GetValueOrDefault(tab) : null;

    private void SaveLayout()
    {
        var temporary = LayoutPath + ".tmp";
        try
        {
            var saved = File.Exists(LayoutPath) ? ReadLayouts() : new SavedLayouts("", new(StringComparer.OrdinalIgnoreCase));
            var nameField = new TextBox { Text = saved.Startup.Length == 0 ? "My workspace" : saved.Startup, MaxLength = 60 };
            var dialog = LocalDialog("Save layout", "Save layout", new StackPanel
            {
                Children = { new TextBlock { Text = "Layout name", Margin = new Thickness(0, 0, 0, 5) }, nameField }
            });
            dialog.Loaded += (_, _) => { nameField.Focus(); nameField.SelectAll(); };
            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(nameField.Text)) return;
            var name = nameField.Text.Trim();
            if (saved.Layouts.Count >= 20 && !saved.Layouts.ContainsKey(name))
            {
                _viewModel.ReportStatus("Layout limit reached. Save over one of the 20 existing layouts.");
                return;
            }
            if (saved.Layouts.ContainsKey(name) && !Confirm($"Replace the saved layout “{name}”?")) return;
            saved.Layouts[name] = CaptureLayout();
            Directory.CreateDirectory(CodexPaths.AppData);
            File.WriteAllText(temporary, JsonSerializer.Serialize(saved with { Startup = name }));
            File.Move(temporary, LayoutPath, overwrite: true);
            _viewModel.ReportStatus($"Saved layout “{name}”.");
        }
        catch (Exception ex) { _viewModel.ReportStatus($"Layout not saved: {ex.Message}"); }
    }

    private static SavedLayouts ReadLayouts()
    {
        if (new FileInfo(LayoutPath).Length > 64_000) throw new InvalidDataException("Layout file is too large.");
        var json = File.ReadAllText(LayoutPath);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty(nameof(LayoutState.OpenTabs), out _)
            && JsonSerializer.Deserialize<LayoutState>(json) is { } prior)
            return new SavedLayouts("My workspace", new(StringComparer.OrdinalIgnoreCase) { ["My workspace"] = prior });
        var saved = JsonSerializer.Deserialize<SavedLayouts>(json);
        if (saved?.Layouts is null || string.IsNullOrWhiteSpace(saved.Startup))
            throw new InvalidDataException("Layout file is incomplete.");
        return saved with { Layouts = new(saved.Layouts, StringComparer.OrdinalIgnoreCase) };
    }

    private void RestoreLayout(bool quiet = false)
    {
        try
        {
            var saved = ReadLayouts();
            var name = saved.Startup;
            if (!quiet && saved.Layouts.Count > 1)
            {
                var names = new ListBox { Height = 175, ItemsSource = saved.Layouts.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray() };
                names.SelectedItem = name;
                var dialog = LocalDialog("Restore layout", "Restore", new StackPanel { Children = { names } });
                names.MouseDoubleClick += (_, _) => { if (names.SelectedItem is not null) dialog.DialogResult = true; };
                if (dialog.ShowDialog() != true || names.SelectedItem is not string selected) return;
                name = selected;
            }
            if (!saved.Layouts.TryGetValue(name, out var layout)) throw new InvalidDataException("The saved layout is missing.");
            ApplyLayout(layout);
            if (!quiet) _viewModel.ReportStatus($"Restored layout “{name}”.");
        }
        catch (Exception ex) { if (!quiet) _viewModel.ReportStatus($"No saved layout could be restored: {ex.Message}"); }
    }

    private void ApplyLayout(LayoutState layout)
    {
        if (layout.OpenTabs is null || layout.Docks is null || layout.Pinned is null) return;
        foreach(var detached in _detached.Values.ToArray()) detached.Close();
        foreach (var (key, target) in layout.Docks)
        {
            if (!_modules.TryGetValue(key, out var tab) || _detached.ContainsKey(tab)) continue;
            MoveModule(tab, target == "right" ? InspectorTabs : target == "bottom" ? BottomTabs : CenterTabs, reveal: false);
        }
        var open = layout.OpenTabs.ToHashSet(StringComparer.Ordinal);
        _pinnedModules.Clear();
        foreach (var (key, tab) in _modules)
        {
            if (key is "development" or "resource-shelf" || open.Contains(key)) tab.Visibility = Visibility.Visible;
            else tab.Visibility = Visibility.Collapsed;
            if (layout.Pinned.Contains(key, StringComparer.Ordinal)) _pinnedModules.Add(tab);
        }
        foreach (var (dock, key) in new[] { (CenterTabs, layout.Selected), (InspectorTabs, layout.InspectorSelection), (BottomTabs, layout.BottomSelection) })
        {
            var arranged = layout.OpenTabs.Select(id => _modules.GetValueOrDefault(id))
                .OfType<TabItem>().Where(dock.Items.Contains).Distinct().ToArray();
            for (var index = 0; index < arranged.Length; index++)
            {
                var tab = arranged[index];
                if (dock.Items.IndexOf(tab) == index) continue;
                dock.Items.Remove(tab);
                dock.Items.Insert(index, tab);
            }
            dock.SelectedItem = key is not null && _modules.TryGetValue(key, out var selected) && dock.Items.Contains(selected)
                ? selected : dock.Items.OfType<TabItem>().FirstOrDefault(x => x.Visibility == Visibility.Visible);
        }
        SetNavigationWidth(layout.Navigation); SetInspectorWidth(layout.Inspector); SetBottomHeight(layout.Bottom);
        _appliedLayout = true;
        ShowNavigation(layout.FilesOnly, reveal: false);
        if (layout.SystemVisible) SelectSide("System");
        if (UsageColumn.Width.Value > 0 && InspectorTabs.SelectedItem is TabItem active) EnsureModule(active);
        if (BottomDockRow.Height.Value > 0 && BottomTabs.SelectedItem is TabItem bottom) EnsureModule(bottom);
        if (CenterTabs.SelectedItem is TabItem workspace) EnsureModule(workspace);
        SyncCenterTabs();
        if(layout.Floating is {Count:>0} floating)
        {
            void RestoreFloating()
            {
                foreach(var (key,position) in floating)
                {
                    if(!open.Contains(key) || !_modules.TryGetValue(key,out var tab) || tab==ConversationTab ||
                        position==null || !double.IsFinite(position.Left) || !double.IsFinite(position.Top) ||
                        !double.IsFinite(position.Width) || !double.IsFinite(position.Height))continue;
                    EnsureModule(tab);
                    DetachModule(tab);
                    if(!_detached.TryGetValue(tab,out var child))continue;
                    child.Width=Math.Clamp(position.Width,child.MinWidth,Math.Max(child.MinWidth,SystemParameters.VirtualScreenWidth));
                    child.Height=Math.Clamp(position.Height,child.MinHeight,Math.Max(child.MinHeight,SystemParameters.VirtualScreenHeight));
                    var corner=new Rect(position.Left,position.Top,150,34);
                    if(System.Windows.Forms.Screen.AllScreens.Any(screen=>
                    {
                        var area=screen.WorkingArea;
                        var dpi=VisualTreeHelper.GetDpi(this);
                        return new Rect(area.Left/dpi.DpiScaleX,area.Top/dpi.DpiScaleY,area.Width/dpi.DpiScaleX,area.Height/dpi.DpiScaleY).Contains(corner);
                    }))
                    {child.Left=position.Left; child.Top=position.Top;}
                }
            }
            if(IsLoaded)RestoreFloating();
            else Dispatcher.InvokeAsync(()=>{if(IsVisible) RestoreFloating();},System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private ContextMenu CreateTabMenu(TabItem tab)
    {
        var menu = new ContextMenu();
        void Add(string title, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = title, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add(_pinnedModules.Contains(tab) ? "Unpin tab" : "Pin tab", () => ToggleModulePin(tab));
        Add("Close tab", () => CloseModule(tab), tab != ConversationTab && !_pinnedModules.Contains(tab));
        menu.Items.Add(new Separator());
        Add("Move to workspace", () => MoveModule(tab, CenterTabs), !_detached.ContainsKey(tab) && tab != ResourcesInspectorTab);
        Add("Move to inspector", () => MoveModule(tab, InspectorTabs), !_detached.ContainsKey(tab) && tab != ConversationTab && tab != TerminalTab && tab != EditorTab);
        Add("Move to bottom panel", () => MoveModule(tab, BottomTabs), !_detached.ContainsKey(tab) && tab != ConversationTab && tab != ResourcesInspectorTab && tab != EditorTab);
        Add("Open in separate window", () => DetachModule(tab), !_detached.ContainsKey(tab) && tab != ConversationTab);
        return menu;
    }

    private void ToggleModulePin(TabItem tab)
    {
        if (!_pinnedModules.Add(tab)) { _pinnedModules.Remove(tab); return; }
        if (OwnerDock(tab) is not { } dock || _detached.ContainsKey(tab)) return;
        var index = dock.Items.OfType<TabItem>().Count(x => x != tab && _pinnedModules.Contains(x));
        dock.Items.Remove(tab);
        dock.Items.Insert(index, tab);
        ShowTool(tab);
    }

    private void CloseModule(TabItem tab)
    {
        if (tab == ConversationTab || _pinnedModules.Contains(tab)) return;
        if (_detached.TryGetValue(tab, out var window)) window.Close();
        tab.Visibility = Visibility.Collapsed;
        _closedModules.Push(tab);
        if (OwnerDock(tab) is not { } dock || dock.SelectedItem != tab) return;
        dock.SelectedItem = dock.Items.OfType<TabItem>().FirstOrDefault(t => t.Visibility == Visibility.Visible);
        if (dock.SelectedItem is null && dock == InspectorTabs) SetInspectorWidth(0);
        if (dock.SelectedItem is null && dock == BottomTabs) SetBottomHeight(0);
    }

    private void ReopenModule()
    {
        while (_closedModules.TryPop(out var tab))
        {
            if (tab.Visibility != Visibility.Collapsed) continue;
            ShowTool(tab);
            break;
        }
    }

    private void MoveModule(TabItem tab, TabControl target, int? index = null, bool reveal = true)
    {
        if (_workspacePages.Contains(tab)) return;
        if ((tab == ConversationTab || tab == EditorTab) && target != CenterTabs) return;
        if (tab == ResourcesInspectorTab && target != InspectorTabs) return;
        if (tab == TerminalTab && target == InspectorTabs) return;
        if (OwnerDock(tab) is { } previous && (previous != target || index is not null))
        {
            var sourceIndex = previous.Items.IndexOf(tab);
            previous.Items.Remove(tab);
            if (index is { } proposed && previous == target && sourceIndex < proposed) index = proposed - 1;
            target.Items.Insert(Math.Clamp(index ?? target.Items.Count, 0, target.Items.Count), tab);
        }
        if (reveal) ShowTool(tab);
    }

    private void DetachModule(TabItem tab)
    {
        if (OwnerDock(tab) is not { } previous || _detached.ContainsKey(tab) || tab == ConversationTab) return;
        var index = previous.Items.IndexOf(tab);
        previous.Items.Remove(tab);
        tab.Visibility = Visibility.Visible;
        var dock = new TabControl();
        dock.Items.Add(tab);
        var window = new Window
        {
            Owner = this, Title = $"{tab.Header} · Vantage", Content = dock, DataContext = DataContext,
            Width = 860, Height = 630, MinWidth = 465, MinHeight = 350,
            Background = (Brush)FindResource("Canvas"), Foreground = (Brush)FindResource("Ink"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _detached.Add(tab, window);
        _returnDock[tab]=previous;
        window.Closed += (_, _) =>
        {
            dock.Items.Remove(tab);
            _detached.Remove(tab);
            _returnDock.Remove(tab);
            previous.Items.Insert(Math.Min(index, previous.Items.Count), tab);
            if (previous == CenterTabs) SyncCenterTabs();
        };
        window.Show();
    }

    private void WireDock(TabControl dock)
    {
        dock.AllowDrop = true;
        dock.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != dock || dock.Visibility != Visibility.Visible) return;
            if (dock.SelectedItem is TabItem selected) EnsureModule(selected);
            if (dock == CenterTabs) SyncCenterTabs();
            if (dock == CenterTabs && DevelopmentView.Visibility == Visibility.Visible &&
                dock.SelectedItem is TabItem active && _moduleNames.TryGetValue(active, out var key))
                MarkDestination(key);
            if (dock.SelectedItem == TerminalTab && IsLoaded) _ = TerminalPaneControl.OpenAsync();
            if (!dock.Items.Contains(ActivityTab)) return;
            if (ActivityTab.IsSelected) ScheduleFollow();
            else PauseFollowing();
        };
        dock.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragModule = HeaderAt(dock, e.OriginalSource as DependencyObject);
            _dragOrigin = e.GetPosition(dock);
        };
        dock.PreviewMouseMove += (_, e) =>
        {
            if (_dragModule is not { } tab || e.LeftButton != MouseButtonState.Pressed) return;
            var delta = e.GetPosition(dock) - _dragOrigin;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragModule = null;
            DragDrop.DoDragDrop(tab, new DataObject(typeof(TabItem), tab), DragDropEffects.Move);
        };
        dock.PreviewDragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(typeof(TabItem))) return;
            e.Effects = DragDropEffects.Move; e.Handled = true;
        };
        dock.PreviewDrop += (_, e) =>
        {
            if (!e.Data.GetDataPresent(typeof(TabItem)) || e.Data.GetData(typeof(TabItem)) is not TabItem tab || !_moduleNames.ContainsKey(tab)) return;
            var target = HeaderAt(dock, e.OriginalSource as DependencyObject);
            if (target != tab) MoveModule(tab, dock, target is null ? dock.Items.Count : dock.Items.IndexOf(target));
            e.Handled = true;
        };
        dock.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle || HeaderAt(dock, e.OriginalSource as DependencyObject) is not { } tab) return;
            CloseModule(tab); e.Handled = true;
        };
    }

    private static TabItem? HeaderAt(TabControl dock, DependencyObject? current)
    {
        while (current is Visual && current != dock)
        {
            if (current is TabItem tab && dock.Items.Contains(tab)) return tab;
            if (current is TextBoxBase || current is ButtonBase || current is ItemsPresenter) return null;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

}
