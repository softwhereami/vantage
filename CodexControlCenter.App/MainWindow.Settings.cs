using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private void Settings_Click(object sender, RoutedEventArgs e) => BuildSettings().ShowDialog();

    private Window BuildSettings()
    {
        var staged = _preferences with { MonitorOnly = _viewModel.MonitorOnly, FollowFiles = FollowFiles.IsChecked == true };
        var o = Options;
        var paneCount = _paneCount;
        var startup = WindowsStartup.IsEnabled;
        var startupOriginal = startup;
        var window = new Window
        {
            Title = "SYSTEM  /  CONFIGURATION", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(900, ActualWidth - 26), Height = Math.Min(650, ActualHeight - 26),
            MinWidth = 690, MinHeight = 426, ShowInTaskbar = false,
            FontFamily = (FontFamily)FindResource("TechFont"), FontSize = 13
        };
        var root = new DockPanel { Margin = new Thickness(14,12,14,12) };
        var top = new DockPanel { Margin = new Thickness(0,0,0,10) };
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12,0,4,0) };
        count.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        DockPanel.SetDock(count, Dock.Right);
        top.Children.Add(count);
        top.Children.Add(new TextBlock { Text = "FILTER  /  CTRL+F   ", VerticalAlignment = VerticalAlignment.Center });
        var search = new TextBox { Name = "SettingsSearch", Height = 32, Padding = new Thickness(6,4,6,4), FontFamily = window.FontFamily };
        AutomationProperties.SetName(search, "Search all settings");
        top.Children.Add(search);

        var foot = new DockPanel { Margin = new Thickness(0,11,0,0) };
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(foot);
        Button KeyButton(string text, RoutedEventHandler click, bool primary = false)
        {
            var key = new Button { Content = text, Margin = new Thickness(4,0,0,0), Padding = new Thickness(10,5,10,5) };
            if (primary) key.SetResourceReference(StyleProperty, "PrimaryButton");
            key.Click += click;
            DockPanel.SetDock(key, Dock.Right);
            foot.Children.Add(key);
            return key;
        }

        var message = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        message.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        KeyButton("SAVE", (_, _) =>
        {
            try
            {
                var result = staged with { Station = o };
                SavePreferences(result);
                ApplyPreferences();
                if (paneCount != _paneCount) SetPaneCount(paneCount);
                if (startup != startupOriginal) WindowsStartup.SetEnabled(startup);
                window.DialogResult = true;
            }
            catch (Exception ex)
            {
                message.Text = "Check preferences and startup settings. " + ex.Message;
                message.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
            }
        }, true);
        KeyButton("CANCEL", (_, _) => window.DialogResult = false);

        var nav = new DockPanel { Width = 175, Margin = new Thickness(0,0,14,0) };
        DockPanel.SetDock(nav, Dock.Left);
        root.Children.Add(nav);
        var links = new StackPanel();
        DockPanel.SetDock(links, Dock.Bottom);
        nav.Children.Add(links);
        foreach (var name in new[] { "LIVE MONITOR", "DIAGNOSTICS" })
        {
            var button = new Button { Content = name + "  ↗", Margin = new Thickness(0,5,0,0), ToolTip = "Open without saving settings" };
            button.Click += (_, _) =>
            {
                window.DialogResult = false;
                if (name == "LIVE MONITOR") Widget_Click(this, new RoutedEventArgs());
                else { ShowTool(DiagnosticsTab); Diagnostics_Click(this, new RoutedEventArgs()); }
            };
            links.Children.Add(button);
        }
        string[] groups = ["DISPLAY", "WORKSPACE", "INSTRUMENTS", "CONVERSATION", "SHELL", "MOTION & SOUND", "AUTOMATION", "ALL"];
        var basic = new CheckBox { Content = "Basic only", Margin = new Thickness(4,4,0,8), ToolTip = "Uncheck to show advanced settings. Search always includes all settings." };
        DockPanel.SetDock(basic,Dock.Top); nav.Children.Add(basic);
        var sections = new ListBox { ItemsSource = groups, SelectedIndex = 0, Name = "SettingsGroups" };
        AutomationProperties.SetName(sections, "Settings group");
        ScrollViewer.SetHorizontalScrollBarVisibility(sections, ScrollBarVisibility.Disabled);
        nav.Children.Add(sections);
        var rows = new StackPanel();
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = rows };
        var frame = new ConsoleFrame { BorderThickness = new Thickness(1), Padding = new Thickness(12,5,10,8), Child = scroll };
        frame.SetResourceReference(Border.BorderBrushProperty, "FrameLine");
        root.Children.Add(frame);

        int group = 0;
        var catalog = new List<(int Group, string Keywords, Border View)>();
        void Row(string name, string hint, Control input)
        {
            var line = new DockPanel();
            input.VerticalAlignment = VerticalAlignment.Center;
            input.Margin = new Thickness(8,0,0,0);
            input.ToolTip = hint;
            AutomationProperties.SetName(input, name);
            DockPanel.SetDock(input, Dock.Right);
            line.Children.Add(input);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontSize = 14 });
            var help = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0,3,0,0) };
            help.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            labels.Children.Add(help);
            line.Children.Add(labels);
            var rule = new Border { BorderThickness = new Thickness(0,1,0,0), Padding = new Thickness(2,9,5,9), Child = line };
            rule.SetResourceReference(Border.BorderBrushProperty, "Line");
            catalog.Add((group, $"{groups[group]} {name} {hint}", rule));
        }

        void FilterRows()
        {
            // Reuse the controls on every search keystroke and preserve unsaved values across sections.
            rows.Children.Clear();
            var term = search.Text.Trim();
            int visible = 0, previous = -1;
            foreach (var item in catalog)
            {
                if (term.Length == 0 && basic.IsChecked == true &&
                    !new[] { "Instrument palette", "GPU saver", "Single accent", "Icons only", "Reduce motion", "Terminal typeface", "Always on top", "Windows startup", "Top processes", "Focus CPU", "Message size", "Conversation panes", "Review attachments", "Shell text", "Transitions", "Default project access", "Monitor only", "Quiet alerts", "Last used model", "Keep monitor on top" }.Any(x => item.Keywords.Contains(x,StringComparison.Ordinal))) continue;
                if (term.Length > 0 ? !item.Keywords.Contains(term, StringComparison.OrdinalIgnoreCase)
                    : sections.SelectedIndex != item.Group && sections.SelectedIndex != groups.Length - 1) continue;
                if (previous != item.Group)
                {
                    previous = item.Group;
                    var heading = new TextBlock { Text = $"//  {groups[item.Group]}", Margin = new Thickness(2,10,0,8), FontWeight = FontWeights.Bold };
                    heading.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
                    rows.Children.Add(heading);
                }
                rows.Children.Add(item.View);
                visible++;
            }
            count.Text = $"{visible:00} / {catalog.Count:00}  SETTINGS";
            if (visible == 0) rows.Children.Add(new TextBlock { Text = "No settings match this filter.", Margin = new Thickness(4,14,0,0) });
            scroll.ScrollToTop();
        }
        basic.Click += (_,_) => FilterRows();
        void Switch(string name, string hint, bool value, Action<bool> change)
        {
            var control = new ToggleButton { IsChecked = value, Width = 78, Content = value ? "●  ON" : "○ OFF" };
            void Update()
            {
                var enabled = control.IsChecked == true;
                control.Content = enabled ? "●  ON" : "○ OFF";
                control.SetResourceReference(ForegroundProperty, enabled ? "Accent" : "Muted");
                change(enabled);
            }
            control.SetResourceReference(ForegroundProperty, value ? "Accent" : "Muted");
            control.Click += (_, _) => Update();
            Row(name, hint, control);
        }
        void Pick<T>(string name, string hint, T value, T[] choices, Action<T> change)
        {
            var control = new ComboBox { Width = 154, ItemsSource = choices, SelectedItem = value };
            if (control.SelectedIndex < 0) control.SelectedIndex = 0;
            control.SelectionChanged += (_, _) => { if (control.SelectedItem is T selected) change(selected); };
            Row(name, hint, control);
        }

        void DrawRows()
        {
            rows.Children.Clear();
            catalog.Clear();
            group = 0;
            Pick("Instrument palette", "Base colors for panels, text, graphs and shell.", o.Scheme, Displays.Keys.ToArray(), x => o = o with { Scheme = x });
            Pick("Accent override", "Console follows the selected instrument palette.", staged.AccentPalette, AppAccentPalette.Choices.Select(p => p.Name).ToArray(), x => staged = staged with { AccentPalette = x });
            Pick("Terminal typeface", "Panel labels, readouts and monospaced messages.", o.Face, ["Consolas","Cascadia Mono","Lucida Console","Courier New"], x => o = o with { Face = x });
            Switch("Single accent", "Use the active accent for status and instrument colors.", o.SingleAccent, x => o = o with { SingleAccent = x });
            Switch("Coordinate grid", "Show dots, blueprint guides and background textures.", o.Grid, x => o = o with { Grid = x });
            Switch("Scanlines", "A faint horizontal texture on the console.", o.Scanlines, x => o = o with { Scanlines = x });
            Switch("Primary clock", "Display the clock above the system readings.", o.Clock, x => o = o with { Clock = x });
            Switch("UTC primary time", "Swap the local and UTC clocks.", o.UtcPrimary, x => o = o with { UtcPrimary = x });
            Switch("Show seconds", "Include seconds in the primary clock.", o.Seconds, x => o = o with { Seconds = x });
            Switch("Second clock", "Display the other time zone in the footer.", o.SecondClock, x => o = o with { SecondClock = x });
            group++;
            Pick("Home panel", "Select the left panel on startup. Saved layouts take priority.", o.HomePane, ["System","Chats","Tree"], x => o = o with { HomePane = x });
            Switch("Always on top", "Keep the main window above other applications.", o.AlwaysOnTop, x => o = o with { AlwaysOnTop = x });
            Switch("Display menu at startup", "The menu remains accessible from the footer.", o.Menu, x => o = o with { Menu = x });
            Switch("Module keys", "Show the bottom row of destination switches.", o.Keys, x => o = o with { Keys = x });
            Switch("Icons only", "Keep destination names in tooltips.", o.IconsOnly, x => o = o with { IconsOnly = x });
            Switch("Shortcut labels", "Print the Alt key combinations on each switch.", o.KeyHints, x => o = o with { KeyHints = x });
            Switch("Alt shortcuts", "Alt with 1 through 0, minus or equals switches modules.", o.CommandKeys, x => o = o with { CommandKeys = x });
            Switch("Mirror side panels", "Place hardware on the right and Codex telemetry on the left.", o.Mirror, x => o = o with { Mirror = x });
            Switch("Lower instruments", "Show the lower row when the window is tall enough.", o.Deck, x => o = o with { Deck = x });
            Pick("Lower row height", "Initial height in Windows display units. Drag the divider to resize.", o.DeckSize, [108,128,160,192,228], x => o = o with { DeckSize = x });
            Switch("Filesystem strip", "Browse the working directory in the lower row.", o.Files, x => o = o with { Files = x });
            Switch("Channel shortcuts", "Show recent sessions in the lower row.", o.Recent, x => o = o with { Recent = x });
            Switch("Event trace", "Show the channel activity plot in the lower row.", o.Trace, x => o = o with { Trace = x });
            Switch("Agent strip", "Show individual subagent status when width allows.", o.Agents, x => o = o with { Agents = x });
            group++;
            Pick("Sampling interval · ms", "Time between local hardware readings.", o.SampleMs, [500,1000,1500,2000,5000,10000], x => o = o with { SampleMs = x });
            Pick("Graph history · seconds", "Maximum visible hardware history.", o.History, [15,30,60,120,300,600], x => o = o with { History = x });
            Switch("CPU load", "Total processor use.", o.Cpu, x => o = o with { Cpu = x });
            Switch("Physical memory", "Used and available RAM.", o.Ram, x => o = o with { Ram = x });
            Pick("Vault camera · FPS", "Higher limits use more GPU while moving. Vaults over 1,000 nodes cap at 60 FPS. GPU saver caps at 30.", o.VaultCameraFps, [60,72,90,120,144], x => o = o with { VaultCameraFps = x });
            Switch("GPU saver", "Limit camera movement to 30 FPS, pause idle orbits after four seconds and disable the footer pulse. Click Wake to resume.", o.GpuSaver, x => o = o with { GpuSaver = x });
            Switch("GPU engine", "Compare the busiest GPU engine for Vantage with the system peak.", o.Gpu, x => o = o with { Gpu = x });
            Switch("Network traffic", "Upload and download across active interfaces.", o.Network, x => o = o with { Network = x });
            Switch("Focus CPU and memory", "This Vantage process, Codex processes in this Windows session, and the app’s reported WebView2 environments.", o.ProcessFocus, x => o = o with { ProcessFocus = x });
            Switch("Top processes", "List local process names, CPU and working memory.", o.Processes, x => o = o with { Processes = x });
            Pick("Process rows", "Maximum number of processes to list.", o.ProcessRows, [3,4,5,8,10,15], x => o = o with { ProcessRows = x });
            Switch("History traces", "Draw graphs below hardware readings.", o.Graphs, x => o = o with { Graphs = x });
            Pick("Event interval · minutes", "Time per point in the channel event trace.", o.EventMinutes, [1,2,5,10], x => o = o with { EventMinutes = x });
            Switch("Token breakdown", "Include individual counts below the usage dial.", o.Details, x => o = o with { Details = x });
            Pick("Agent refresh · seconds", "How often to check an open agent transcript.", o.AgentSeconds, [1,2,5,10,30], x => o = o with { AgentSeconds = x });
            group++;
            Pick("Conversation panes", "Choose 1 for a single chat or 2 to 4 for a shared composer. Saved for this account.", paneCount, [1,2,3,4], x => paneCount = x);
            Switch("Transcript tools", "Show the widget, catch-up and history controls.", o.TranscriptTools, x => o = o with { TranscriptTools = x });
            Switch("Terminal text", "Use the terminal typeface for messages. Off selects Segoe UI.", o.Mono, x => o = o with { Mono = x });
            Pick("Message size", "Text size in the session log.", o.TypeSize, [12,13,14,15,16,17,18,20], x => o = o with { TypeSize = x });
            Switch("Message timestamps", "Show the local time beside each source.", o.Timestamps, x => o = o with { Timestamps = x });
            Switch("Ctrl+Enter to send", "When enabled, Enter adds a new line.", o.CtrlEnter, x => o = o with { CtrlEnter = x });
            Pick("Maximum prompt height", "Scroll taller drafts inside the prompt.", o.PromptHeight, [75,100,150,200,240], x => o = o with { PromptHeight = x });
            Switch("Review attachments", "Review messages with attachments before sending.", staged.ReviewAttachments, x => staged = staged with { ReviewAttachments = x });
            group++;
            Pick("Shell text size", "Applies to existing and new shells.", o.ShellSize, [10,12,13,14,15,16,18,20,24], x => o = o with { ShellSize = x });
            Pick("Scrollback lines", "History kept per shell. Reducing this discards older lines.", o.Scrollback, [500,1000,3000,5000,10000,25000], x => o = o with { Scrollback = x });
            Pick("Cursor shape", "Choose the active terminal cursor.", o.Cursor, ["block","bar","underline"], x => o = o with { Cursor = x });
            Switch("Blink cursor", "Respect the Windows animation preference.", o.Blink, x => o = o with { Blink = x });
            group++;
            Switch("Startup sequence", "Brief local system readout. Press any key to skip.", o.Boot, x => o = o with { Boot = x });
            Switch("Reduce motion", "Stop automatic orbits, pulses and interface animations.", o.ReduceMotion, x => o = o with { ReduceMotion = x });
            Switch("Workspace transitions", "Short fades on hover and workspace changes.", o.Transitions, x => o = o with { Transitions = x });
            Switch("Turn pulses", "Pulse the channel light once when a turn starts.", staged.AmbientMotion, x => staged = staged with { AmbientMotion = x });
            Switch("Command sound", "Play a Windows cue when launching a local command.", o.Sound, x => o = o with { Sound = x });
            group++;
            Switch("Windows startup", "Start in the system tray at sign-in.", startup, x => startup = x);
            Pick("Default project access", "Applies to chats without an explicit access choice. Full access requires confirmation before sending.",
                staged.DefaultAccess, ["Read only","Project access","Full access"], x => staged = staged with { DefaultAccess = x });
            Switch("Connect on open", "Connect when you open a chat.", staged.AutoConnect, x => staged = staged with { AutoConnect = x });
            Switch("Monitor only", "Disable model requests from Vantage.", staged.MonitorOnly, x => staged = staged with { MonitorOnly = x });
            Switch("Separate GitHub CLI profile", "Use a Vantage account-specific CLI configuration for source control. Existing Git credentials and Vault are separate. Sign in again after switching.", staged.SeparateGitHub, x => staged = staged with { SeparateGitHub = x });
            Switch("In-memory session index", "After restart, rebuild search from available logs in memory only. Prior disk index stays intact and its index-only events are unavailable. Annotations and bookmarks still persist.", staged.TemporaryIndex, x => staged = staged with { TemporaryIndex = x });
            Switch("Dictation spacing", "Opt in to removing extra spaces before punctuation in prose. Leave off for code.", staged.DictationCleanup, x => staged = staged with { DictationCleanup = x });
            Pick("Protected local evidence · days", "Optional with the in-memory index after restart. 0 disables new copies. Keep up to 2,000 Windows-protected local build, test, Git, review, conflict and checkpoint summaries. Expired cache entries are removed on use. Prior disk history stays intact.", staged.EvidenceDays, [0,7,30,90], x => staged = staged with { EvidenceDays = x });
            Switch("Last used model", "Use the last chosen model and effort for new chats without a project preset. Off uses the runtime default.", staged.LastUsedModel, x => staged = staged with { LastUsedModel = x });
            Switch("Completion alerts", "Group confirmed completions by chat.", staged.CompletionAlerts, x => staged = staged with { CompletionAlerts = x });
            Switch("Failure alerts", "Show recorded errors and nonzero exits.", staged.ErrorAlerts, x => staged = staged with { ErrorAlerts = x });
            Switch("Windows notifications", "When hidden or minimized, show the account and alert category only. Windows controls delivery and notification sounds.", staged.SystemAlerts, x => staged = staged with { SystemAlerts = x });
            Switch("Alert sound", "Play the Windows information sound with a visible in-app alert.", staged.AlertSound, x => staged = staged with { AlertSound = x });
            Switch("Quiet alerts", "Keep attention items in the inbox without inline alerts.", staged.QuietAlerts, x => staged = staged with { QuietAlerts = x });
            Switch("Continue long chats", "At 85% context use, review the handoff before sending in a new thread.", staged.AutoContinue, x => staged = staged with { AutoContinue = x });
            Switch("Follow edited files", "Open changed files while the editor is visible.", staged.FollowFiles, x => staged = staged with { FollowFiles = x });
            Switch("Keep monitor on top", "Float the live monitor above other windows.", staged.MonitorOnTop, x => staged = staged with { MonitorOnTop = x });
            Switch("Keep Firefox preview", "Retain the preview while switching views.", staged.KeepBrowserOpen, x => staged = staged with { KeepBrowserOpen = x });
            Pick("Resource refresh · minutes", "Choose 0 for manual refresh.", staged.ResourceMinutes, [0,1,5,15,60], x => staged = staged with { ResourceMinutes = x });
            FilterRows();
        }

        KeyButton("RESET CONSOLE", (_, _) =>
        {
            o = Defaults;
            staged = staged with { AccentPalette = "Console" };
            DrawRows();
            message.Text = "Console defaults staged. Connection and account settings are unchanged.";
        });
        foot.Children.Add(message);
        sections.SelectionChanged += (_, _) => { if (search.Text.Length != 0) search.Clear(); else FilterRows(); };
        search.TextChanged += (_, _) => FilterRows();
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                search.Focus();
                search.SelectAll();
            }
        };
        message.Text = "F11 switches fullscreen in the workspace.";
        DrawRows();
        WorkbenchDialogChrome.SetContent(window, root);
        return window;
    }
}
