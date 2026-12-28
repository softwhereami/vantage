using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed record StationOptions(
        string Scheme = "Endurance", string Face = "Consolas", int TypeSize = 15, bool Mono = false,
        bool Timestamps = true, bool Grid = true, bool Scanlines = false, bool Boot = true,
        bool Transitions = true, bool Sound = false, bool Clock = true, bool Seconds = true,
        bool UtcPrimary = false, bool SecondClock = true, bool Keys = true, bool KeyHints = true,
        bool Menu = false, bool Deck = true, bool Agents = true, bool Files = true,
        string HomePane = "System", int DeckSize = 128, int EventMinutes = 1,
        bool Cpu = true, bool Ram = true, bool Gpu = true, bool Network = true, bool Processes = true,
        bool Graphs = true, int ProcessRows = 4, int SampleMs = 1500, int History = 60,
        int ShellSize = 14, int Scrollback = 3000, bool Blink = true, string Cursor = "block",
        bool CommandKeys = true, bool CtrlEnter = false, int AgentSeconds = 2,
        bool AlwaysOnTop = false, int PromptHeight = 150, bool Details = true, bool Mirror = false,
        bool Recent = true, bool Trace = true, bool TranscriptTools = true, bool ProcessFocus = false,
        bool IconsOnly = false, bool SingleAccent = false, bool ReduceMotion = false, bool GpuSaver = false,
        int VaultCameraFps = 90);

    private static readonly StationOptions Defaults = new();
    private StationOptions Options => _preferences.Station ?? Defaults;
    private StationOptions? _appliedOptions;
    private bool _appliedLayout;
    private bool _deckEnabled;
    private bool _deckManual;
    private bool _deckWasShown;
    private double _deckRequested;
    private bool _commandFilling;
    private IInputElement? _beforeCommand;
    private readonly Stack<string> _diskBack = new(), _diskForward = new();
    private bool _followProject = true;
    private ProjectNode? _disk;
    private int _diskRequest;
    private bool CanAnimate => !Options.ReduceMotion && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
    private static Visibility ShowIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private static readonly (string Key, string Title, string Tip)[] Stations =
    [
        ("development","CODEX","Conversation"), ("files","FILES","Editor and file tree"),
        ("code-search","FIND","Search project"), ("plan","TASKS","Goals and tasks"),
        ("profiles","AGENTS","Agent studio"), ("vault","VAULT","Knowledge vault"),
        ("git","GIT","Source control"), ("browser","WEB","Browser"),
        ("virtual-machine","VM","Cloud desktop"), ("context","CONTEXT","Attachments and context"),
        ("terminal","SHELL","Terminal"), ("monitor","MONITOR","Live monitor")
    ];

    private void InitializeStation()
    {
        for (var i = 0; i < Stations.Length; i++)
        {
            var item = Stations[i];
            var button = new Button { Tag = item.Key, Style = (Style)FindResource("RailButton"),
                ToolTip = item.Tip + "   Alt+" + KeyLegend(i) };
            button.Click += Module_Click;
            DestinationRail.Children.Add(button);
        }
        DestinationRail.SizeChanged += (_, _) => PositionRailLight(false);
        MarkDestination("development");
        SetDiskFollow(true);
        _viewModel.ProjectRoots.CollectionChanged += (_, _) => { if (_followProject) ResetDirectory(); };
        _viewModel.ChildAgentActivity.CollectionChanged += (_, _) =>
            NoAgents.Visibility = ShowIf(_viewModel.ChildAgentActivity.Count == 0);
        InstrumentDeck.IsVisibleChanged += (_, _) =>
        {
            if (InstrumentDeck.IsVisible && _disk is null) Dispatcher.InvokeAsync(ResetDirectory);
        };
        DeckSplitter.DragCompleted += (_, _) => _deckRequested = DeckHeight.ActualHeight;
        StateChanged += (_, _) => Hardware.Visibility = ShowIf(WindowState != WindowState.Minimized);
        PreviewMouseDown += (_, _) =>
        {
            BootPanel.Visibility = Visibility.Collapsed;
            if (ConsolePrompt.IsVisible && !ConsolePrompt.IsMouseOver && !CommandButton.IsMouseOver) CloseCommand(false);
        };
    }

    private void PositionRailLight(bool animate)
    {
        var active = DestinationRail.Children.OfType<Button>().FirstOrDefault(System.Windows.Controls.Primitives.Selector.GetIsSelected);
        if (active is null || DestinationRail.Visibility != Visibility.Visible || DestinationRail.ActualWidth <= 0)
        {
            RailLight.Visibility = Visibility.Collapsed;
            return;
        }
        double cell = DestinationRail.ActualWidth / Stations.Length;
        var movement = (TranslateTransform)RailLight.RenderTransform;
        double from = movement.X;
        double to = DestinationRail.Children.IndexOf(active) * cell + 2;
        RailLight.Width = Math.Max(0, cell - 4);
        movement.BeginAnimation(TranslateTransform.XProperty, null);
        movement.X = to;
        if (animate && RailLight.IsVisible && CanAnimate && Options.Transitions && Math.Abs(to - from) > 1)
            movement.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(155))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        RailLight.Visibility = Visibility.Visible;
    }

    private static string KeyLegend(int index) => "1234567890-="[index].ToString();

    private void ApplyStation()
    {
        var o = Options;
        ApplyScheme(o);
        TranscriptTools.Visibility = ShowIf(o.TranscriptTools);
        DevelopmentView.FlowDirection = o.Mirror ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        foreach (UIElement panel in DevelopmentView.Children)
            if (panel is FrameworkElement child && child is not GridSplitter) child.FlowDirection = FlowDirection.LeftToRight;
        Topmost = o.AlwaysOnTop;
        ClockPanel.Visibility = ShowIf(o.Clock);
        UtcTime.Visibility = ShowIf(o.SecondClock);
        DestinationRail.Visibility = ShowIf(o.Keys);
        PositionRailLight(false);
        Scanlines.Visibility = ShowIf(o.Scanlines && !SystemParameters.HighContrast);
        PromptField.MaxHeight = Math.Clamp(o.PromptHeight, 60, 250);
        PromptField.ToolTip = o.CtrlEnter ? "Ctrl+Enter to send · Enter for a new line" : "Enter to send · Shift+Enter for a new line";
        UpdateComposer();
        _agentTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(o.AgentSeconds, 1, 60));
        if (_appliedOptions?.Menu != o.Menu) MenuStrip.Visibility = ShowIf(o.Menu);
        if (_appliedOptions?.Deck != o.Deck || _appliedOptions?.DeckSize != o.DeckSize)
        {
            _deckManual = false;
            _deckEnabled = o.Deck;
            _deckRequested = Math.Clamp(o.DeckSize, 100, 240);
        }
        if (!o.Files) { SetDiskFollow(true); _disk = null; _diskRequest++; DiskItems.ItemsSource = null; }
        FileStrip.Visibility = ShowIf(o.Files);
        if (_appliedOptions?.HomePane != o.HomePane && (!_appliedLayout || _appliedOptions is not null))
        {
            if (o.HomePane == "System") SelectSide("System");
            else ShowNavigation(o.HomePane == "Tree", reveal: false);
        }
        RefreshStationKeys();
        ConfigureHardware(o);
        ResizeDeck();
        if (o.Files && _appliedOptions?.Files != true) ResetDirectory();
        UpdateChannelClock();
        QueueScopeUpdate();
        _appliedOptions = o;
    }

    private static Geometry StationIcon(string key)
    {
        var icon = Geometry.Parse(key switch
        {
            "development" => "M1,2 H15 V12 H8 L4,15 V12 H1 Z M4,5 L6,7 L4,9 M8,9 H12",
            "files" => "M1,4 V2 H6 L8,4 H14 V6 M1,4 V14 H13 L15,6 H3 L1,14",
            "code-search" => "M11,6 A5,5 0 1 1 1,6 A5,5 0 1 1 11,6 M10,10 L15,15",
            "plan" => "M1,4 L3,6 L6,2 M8,4 H15 M1,10 H5 V14 H1 Z M8,12 H15",
            "profiles" => "M5,1 H11 V6 H5 Z M8,6 V9 M3,11 V9 H13 V11 M1,11 H5 V15 H1 Z M11,11 H15 V15 H11 Z",
            "vault" => "M15,8 A7,7 0 1 1 1,8 A7,7 0 1 1 15,8 M10,8 A2,2 0 1 1 6,8 A2,2 0 1 1 10,8 M10,1 H14 V5 H10 Z",
            "git" => "M5,3 A2,2 0 1 1 1,3 A2,2 0 1 1 5,3 M5,13 A2,2 0 1 1 1,13 A2,2 0 1 1 5,13 M3,5 V11 M3,10 C3,6 12,10 12,5 M14,3 A2,2 0 1 1 10,3 A2,2 0 1 1 14,3",
            "browser" => "M15,8 A7,7 0 1 1 1,8 A7,7 0 1 1 15,8 M1,8 H15 M8,1 Q2,8 8,15 Q14,8 8,1",
            "virtual-machine" => "M1,2 H15 V12 H1 Z M8,12 V15 M5,15 H11",
            "context" => "M1,5 L8,1 L15,5 L8,9 Z M1,8 L8,12 L15,8 M1,11 L8,15 L15,11",
            "terminal" => "M2,3 L7,8 L2,13 M8,13 H15",
            _ => "M0,8 H4 L6,2 L9,14 L12,8 H16"
        });
        icon.Freeze();
        return icon;
    }

    private void RefreshStationKeys()
    {
        var o = Options;
        var narrow = ActualWidth is > 0 and < 1200;
        for (var i = 0; i < Stations.Length; i++)
        {
            var button = (Button)DestinationRail.Children[i];
            button.ToolTip = Stations[i].Tip + (o.CommandKeys ? "   Alt+" + KeyLegend(i) : "");
            System.Windows.Automation.AutomationProperties.SetAcceleratorKey(button, o.CommandKeys ? "Alt+" + KeyLegend(i) : "");
            System.Windows.Automation.AutomationProperties.SetName(button, Stations[i].Tip);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            var glyph = new System.Windows.Shapes.Path { Data = StationIcon(Stations[i].Key), Width = 16, Height = 16,
                StrokeThickness = 1.3, StrokeLineJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center };
            glyph.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground") { Source = button });
            row.Children.Add(glyph);
            if (!o.IconsOnly)
            {
                row.Children.Add(new TextBlock { Text = Stations[i].Title, Margin = new Thickness(5,0,0,0),
                    VerticalAlignment = VerticalAlignment.Center, FontSize = narrow ? 11 : 12 });
                if (o.KeyHints && o.CommandKeys && !narrow)
                    row.Children.Add(new TextBlock { Text = KeyLegend(i), FontSize = 10, Opacity = .78,
                        Margin = new Thickness(6,0,0,0), VerticalAlignment = VerticalAlignment.Top });
            }
            button.Content = row;
        }
    }

    private void ConfigureHardware(StationOptions o) =>
        Hardware.Configure(o.SampleMs, o.History, o.Cpu, o.Ram, o.Gpu, o.Network, o.Processes, o.ProcessRows, o.Graphs, o.ProcessFocus);

    private void SelectSide(string pane)
    {
        SystemPanel.Visibility = ShowIf(pane == "System");
        NavigationBody.Visibility = ShowIf(pane != "System");
        foreach (var (button, name) in new[] { (SystemKey, "System"), (ChannelsKey, "Chats"), (TreeKey, "Tree") })
        {
            button.SetResourceReference(BackgroundProperty, pane == name ? "Phosphor" : "Canvas");
            button.SetResourceReference(ForegroundProperty, pane == name ? "Canvas" : "Muted");
        }
    }

    private void ShowSystem()
    {
        ShowDevelopment();
        if (ExplorerColumn.Width.Value == 0) SetNavigationWidth(_navigationWidth);
        ShowNavigation(false);
        SelectSide("System");
    }

    private void System_Click(object sender, RoutedEventArgs e) => ShowSystem();
    private void Channels_Click(object sender, RoutedEventArgs e)
    {
        ShowDevelopment();
        ShowNavigation(false);
        SessionQuery.Focus();
    }
    private void Tree_Click(object sender, RoutedEventArgs e) { ShowDevelopment(); ShowNavigation(true); }
    private void Recent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SessionInfo session })
        {
            _viewModel.SelectedSession = session;
            ShowTool(ConversationTab);
        }
    }

    private void ToggleDeck()
    {
        _deckManual = true;
        _deckEnabled = InstrumentDeck.Visibility != Visibility.Visible;
        ResizeDeck();
    }

    private void ResizeDeck()
    {
        if (ActualHeight < 1) return;
        BottomDockRow.MaxHeight = Math.Clamp(ActualHeight - 330, 185, 420);
        var o = Options;
        var show = _deckEnabled && (_deckManual || ActualHeight - BottomDockRow.Height.Value >= 710) && (o.Files || o.Agents || o.Recent || o.Trace);
        if (_deckWasShown && !show) _deckRequested = DeckHeight.Height.Value;
        _deckWasShown = show;
        DeckHeight.MinHeight = show ? 96 : 0;
        DeckHeight.MaxHeight = show ? Math.Clamp(ActualHeight - 560, 96, 270) : 0;
        DeckHeight.Height = new GridLength(show ? _deckRequested : 0);
        DeckGap.Height = new GridLength(show ? 5 : 0);
        InstrumentDeck.Visibility = DeckSplitter.Visibility = ShowIf(show);
        var space = ActualWidth - (o.Trace ? 250 : 0) - (o.Recent ? 230 : 0);
        bool agents = o.Agents && (!o.Files || space >= 650);
        RecentBank.Visibility = ShowIf(o.Recent);
        AgentBank.Visibility = ShowIf(agents);
        TraceBank.Visibility = ShowIf(o.Trace);
        // Give spare space to the remaining panels when the file strip is hidden.
        var fluid = new GridLength(1, GridUnitType.Star);
        RecentWidth.Width = !o.Recent ? new GridLength(0) : o.Files ? new GridLength(230) : fluid;
        FileWidth.Width = o.Files ? fluid : new GridLength(0);
        AgentWidth.Width = !agents ? new GridLength(0) : o.Files ? new GridLength(220) : fluid;
        TraceWidth.Width = !o.Trace ? new GridLength(0) : o.Files ? new GridLength(250) : fluid;
    }

    private void ResetDirectory()
    {
        _diskBack.Clear();
        _diskForward.Clear();
        DiskBack.IsEnabled = DiskForward.IsEnabled = false;
        _disk = null;
        _diskRequest++;
        DiskItems.ItemsSource = null;
        DiskCrumbs.Children.Clear();
        DiskPath.ToolTip = null;
        DiskState.Text = "Choose a project folder";
        DiskState.Visibility = Visibility.Visible;
        if (Options.Files && InstrumentDeck.IsVisible && _viewModel.ProjectRoots.FirstOrDefault() is { } root)
            _ = ShowDirectoryAsync(root);
    }

    private async Task ShowDirectoryAsync(ProjectNode folder, bool refresh = false)
    {
        var request = ++_diskRequest;
        _disk = folder;
        DiskBack.IsEnabled = _diskBack.Count > 0;
        DiskForward.IsEnabled = _diskForward.Count > 0;
        DiskCrumbs.Children.Clear();
        for (var part = new DirectoryInfo(folder.FullPath); part is not null; part = part.Parent)
        {
            var target = part.FullName;
            var crumb = new Button { Content = part.Name + (part.FullName == folder.FullPath ? "" : " ›"),
                Padding = new Thickness(3, 0, 3, 0), ToolTip = target, Style = (Style)FindResource("StatusButton") };
            crumb.Click += async (_, _) => await NavigateDisk(target);
            DiskCrumbs.Children.Insert(0, crumb);
        }
        _ = Dispatcher.InvokeAsync(DiskPath.ScrollToRightEnd, System.Windows.Threading.DispatcherPriority.Loaded);
        DiskPath.ToolTip = folder.FullPath;
        DiskState.Visibility = Visibility.Visible;
        DiskState.Text = "Reading directory…";
        DiskItems.ItemsSource = null;
        try
        {
            await folder.LoadChildrenAsync(refresh);
            if (request != _diskRequest) return;
            DiskItems.ItemsSource = folder.Children;
            DiskState.Text = "Empty directory";
            DiskState.Visibility = ShowIf(folder.Children.Count == 0);
        }
        catch (IOException ex)
        {
            if (request != _diskRequest) return;
            DiskState.Text = "Directory unavailable";
            _viewModel.ReportStatus(ex.Message);
        }
    }

    private void SetDiskFollow(bool follow)
    {
        _followProject = follow;
        DiskFollow.Content = follow ? "FOLLOW ●" : "FOLLOW ○";
        DiskFollow.SetResourceReference(ForegroundProperty, follow ? "Accent" : "Muted");
        DiskFollow.ToolTip = follow ? "Following active project · click to pause" : "Return to active project and follow it";
    }

    private void DiskHome_Click(object sender, RoutedEventArgs e)
    {
        SetDiskFollow(!_followProject);
        if (_followProject) ResetDirectory();
    }

    private async void PickDiskFolder(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Browse locally · chat project stays unchanged" };
        if (_disk is not null) picker.InitialDirectory = _disk.FullPath;
        if (picker.ShowDialog(this) == true) await NavigateDisk(picker.FolderName);
    }

    private async Task NavigateDisk(string path, Stack<string>? history = null)
    {
        if (!IsSafeLocalPath(path) || !Directory.Exists(path))
        {
            _viewModel.ReportStatus("Choose an accessible local folder without redirects.");
            return;
        }
        if (path.Equals(_disk?.FullPath, StringComparison.OrdinalIgnoreCase)) return;
        if (_disk is not null) (history ?? _diskBack).Push(_disk.FullPath);
        if (history is null) _diskForward.Clear();
        SetDiskFollow(false);
        await ShowDirectoryAsync(new ProjectNode(path, true));
    }

    private async void DiskBack_Click(object sender, RoutedEventArgs e)
    {
        if (_diskBack.TryPop(out var path)) await NavigateDisk(path, _diskForward);
        DiskBack.IsEnabled = _diskBack.Count > 0;
    }

    private async void DiskForward_Click(object sender, RoutedEventArgs e)
    {
        if (_diskForward.TryPop(out var path)) await NavigateDisk(path, _diskBack);
        DiskForward.IsEnabled = _diskForward.Count > 0;
    }

    private async void DiskUp_Click(object sender, RoutedEventArgs e)
    {
        if (_disk is not null && Directory.GetParent(_disk.FullPath) is { } parent) await NavigateDisk(parent.FullName);
    }
    private async void DiskRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_disk is not null) await ShowDirectoryAsync(_disk, true);
    }
    private async void DiskItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProjectNode item } || item.IsPlaceholder) return;
        if (item.IsDirectory) await NavigateDisk(item.FullPath);
        else if (TryProjectFile(item.FullPath, _viewModel.ProjectDirectory, out _)) await OpenLocalMediaAsync(item.FullPath);
        else RevealSafeLocalFile(item.FullPath);
    }

    private void Menu_Click(object sender, RoutedEventArgs e) =>
        MenuStrip.Visibility = ShowIf(MenuStrip.Visibility != Visibility.Visible);

    private async Task NewShellCommandAsync()
    {
        var first = TerminalPaneControl.ShellCount == 0;
        ShowTool(TerminalTab);
        if (!first) await TerminalPaneControl.NewShellAsync();
    }

    private bool HandleStationKey(KeyEventArgs e)
    {
        BootPanel.Visibility = Visibility.Collapsed;
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control && Keyboard.FocusedElement is not PasswordBox)
        {
            e.Handled = true;
            Command_Click(this, e);
        }
        else if (ConsolePrompt.IsVisible) return true;
        else if (e.Key == Key.F8 && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat) Settings_Click(this, e);
        }
        else if (Options.CommandKeys && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            int index = key switch
            {
                >= Key.D1 and <= Key.D9 => key - Key.D1,
                Key.D0 => 9, Key.OemMinus => 10, Key.OemPlus => 11, _ => -1
            };
            if (index < 0) return false;
            e.Handled = true;
            if (!e.IsRepeat) Module_Click(DestinationRail.Children[index], e);
        }
        return e.Handled;
    }

    private void Command_Click(object sender, RoutedEventArgs e)
    {
        if (ConsolePrompt.IsVisible) { CloseCommand(); return; }
        _beforeCommand = Keyboard.FocusedElement;
        // WebView2 owns a native window which would otherwise cover an in-window overlay.
        if (EditorPaneControl.IsVisible) EditorPaneControl.Visibility = Visibility.Hidden;
        if (TerminalPaneControl.IsVisible) TerminalPaneControl.Visibility = Visibility.Hidden;
        ConsolePrompt.Visibility = Visibility.Visible;
        CommandText.Clear();
        FilterCommands(this, null);
        CommandText.Focus();
    }

    private void CloseCommand(bool restore = true)
    {
        ConsolePrompt.Visibility = Visibility.Collapsed;
        if (EditorPaneControl.Visibility == Visibility.Hidden) EditorPaneControl.Visibility = Visibility.Visible;
        if (TerminalPaneControl.Visibility == Visibility.Hidden) TerminalPaneControl.Visibility = Visibility.Visible;
        if (restore && _beforeCommand is UIElement { IsVisible: true } prior) prior.Focus();
        _beforeCommand = null;
    }

    private void FilterCommands(object sender, TextChangedEventArgs? e)
    {
        if (Suggestions is null || _commandFilling) return;
        string term = CommandText.Text.Trim();
        Suggestions.ItemsSource = LocalCommands().Where(c => c.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || c.Shortcut.Contains(term, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.Name.StartsWith(term, StringComparison.OrdinalIgnoreCase))
            .ThenBy(c => c.Name.Length).ToList();
        if (Suggestions.Items.Count > 0)
        {
            Suggestions.SelectedIndex = 0;
            Suggestions.ScrollIntoView(Suggestions.SelectedItem);
        }
    }

    private void Command_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; CloseCommand(); return; }
        if (Suggestions.Items.Count == 0) return;
        if (e.Key is Key.Down or Key.Up)
        {
            e.Handled = true;
            Suggestions.SelectedIndex = (Suggestions.SelectedIndex + Suggestions.Items.Count + (e.Key == Key.Down ? 1 : -1)) % Suggestions.Items.Count;
            Suggestions.ScrollIntoView(Suggestions.SelectedItem);
        }
        else if (e.Key == Key.Tab && Suggestions.SelectedItem is PaletteEntry entry)
        {
            e.Handled = true;
            _commandFilling = true;
            CommandText.Text = entry.Name;
            CommandText.CaretIndex = CommandText.Text.Length;
            _commandFilling = false;
        }
        else if (e.Key == Key.Enter) { e.Handled = true; if (!e.IsRepeat) RunSelectedCommand(); }
    }

    private void CommandSelected(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Suggestions, e.OriginalSource as DependencyObject) is ListBoxItem)
            RunSelectedCommand();
    }

    private void RunSelectedCommand()
    {
        if (Suggestions.SelectedItem is not PaletteEntry selected) return;
        CloseCommand();
        if (Options.Sound) System.Media.SystemSounds.Beep.Play();
        _ = InvokeFinderEntryAsync(selected);
    }

    private static void FadeIn(UIElement element) =>
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(.68, 1, TimeSpan.FromMilliseconds(145))
            { FillBehavior = FillBehavior.Stop });

    private async void StartInstruments()
    {
        if (!Options.Boot || !CanAnimate || !IsVisible) return;
        BootPanel.Visibility = Visibility.Visible;
        BootProgress.Value = 0;
        BootText.Text = $"LOCAL  /  {DateTimeOffset.Now:HH:mm:ss zzz}\n";
        foreach (var line in new[] { $"DISPLAY  /  {(Options.Scheme ?? Defaults.Scheme).ToUpperInvariant()}",
            $"PROCESSORS  /  {Environment.ProcessorCount} LOGICAL", $"COMMANDS  /  {LocalCommands().Length} AVAILABLE" })
        {
            await Task.Delay(170);
            if (!BootPanel.IsVisible) return;
            BootProgress.Value++;
            BootText.Text += line + "\n";
        }
        await Task.Delay(290);
        BootPanel.Visibility = Visibility.Collapsed;
    }
}
