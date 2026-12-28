using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CodexControlCenter.App;
using CodexControlCenter.Core;

internal static class Program
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static object? Call(object target, string method, params object?[] args) =>
        target.GetType().GetMethod(method, Private)!.Invoke(target, args);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--cancel-task", var ready])
        {
            File.WriteAllText(ready,Environment.ProcessId.ToString());
            Thread.Sleep(30000);
            return 5;
        }
        if (args is ["--recovery", var file, var chat])
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var model = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel), Private, null, [file], null)!;
            typeof(MainViewModel).GetField("_selectedSession", Private)!.SetValue(model, new SessionInfo(chat, "Recovery", "", "", "", default, default, false));
            model.PromptText = "interrupted draft";
            Wait(() => File.Exists(file));
            Console.WriteLine("persisted");
            Thread.Sleep(15000);
            return 5;
        }
        if (args.Contains("--delivery")) return DeliveryFixture();
        if (args.Contains("--fixture")) return ProtocolFixture(args.Contains("--interrupted"),args.Contains("--other-child"));
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/CodexControlCenter.App;component/WorkbenchTheme.xaml") });
        var temp = Directory.CreateTempSubdirectory("vantage-smoke-");
        try
        {
            var main = (MainWindow)Activator.CreateInstance(typeof(MainWindow), Private, null, [false], null)!;
            main.ShowInTaskbar = main.ShowActivated = false;
            main.Opacity = 0;
            var model = (MainViewModel)main.DataContext;
            VerifyPaneChoice(main,temp);
            var fixture = new SessionInfo("fixture", "Fixture", temp.FullName, "", "Fixture", default, default, false);
            typeof(MainViewModel).GetField("_selectedSession", Private)!.SetValue(model, fixture);
            main.Show();
            Pump();
            try
            {
                var field = (TextBox)main.FindName("PromptField");
                var hint = (TextBlock)main.FindName("PromptHint");
                var caret = field.GetRectFromCharacterIndex(0);
                var point = field.TranslatePoint(caret.TopLeft, hint);
                Check(Math.Abs(point.Y) <= 1 && Math.Abs(point.X) <= 1, $"Hint aligned with caret {point}");
                Check(((System.Windows.Controls.Primitives.UniformGrid)main.FindName("DestinationRail")).Children
                    .OfType<Button>().All(b => !string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetAcceleratorKey(b))),
                    "All destination buttons expose shortcuts");
                var nested = temp.CreateSubdirectory("child");
                var task = (Task)Call(main, "NavigateDisk", nested.FullName, null)!;
                Wait(() => task.IsCompleted);
                task.GetAwaiter().GetResult();
                Check(model.ProjectDirectory == temp.FullName && (string)((ScrollViewer)main.FindName("DiskPath")).ToolTip == nested.FullName,
                    "File strip browsing leaves the chat project unchanged");
                var context = (ContextPane)main.FindName("ContextWorkspace");
                context.SelectSession("fixture");
                Check(context.Attach("test.txt", "fixture", "test"), "Can attach local text");
                Check(model.ResumeFor("fixture").TextAttachments?.Length == 1, "Text attachment stored on correct chat");
                context.SelectSession("other");
                Check(context.DraftEntries.Count == 0, "Text attachments isolated");
                context.SelectSession("fixture");
                context.Detach(context.DraftEntries.Single().Id);
                Check(model.ResumeFor("fixture").TextAttachments?.Length == 0, "Text removal saved");
                foreach (var size in new[] { (1440,900), (1080,720), (880,540) })
                {
                    main.Width = size.Item1; main.Height = size.Item2; Pump();
                    var tabs = (TabControl)main.FindName("CenterTabs");
                    var prior = tabs.SelectedItem;
                    var follow = Guid.NewGuid();
                    Call(main, "ShowRequestedWorkspace", fixture.Id, WorkspaceAction.FollowEdits, follow);
                    Pump();
                    Check(ReferenceEquals(prior, tabs.SelectedItem), $"Hidden follow does not navigate at {size}");
                    Call(main, "FinishControlledFollow", fixture.Id, follow);
                    Check(ReferenceEquals(prior, tabs.SelectedItem), $"Follow completion preserves pane at {size}");
                }
                foreach (var count in new[] { 2,3,4,5,1 })
                {
                    Call(main,"SetPaneCount",count);
                    Pump();
                    Check(Descendants((Grid)main.FindName("ChatGrid")).OfType<ConversationPane>().Count() == 1 &&
                        model.SelectedSession?.Id == fixture.Id && (int)typeof(MainWindow).GetField("_paneCount",Private)!.GetValue(main)! == Math.Min(4,count),
                        $"Pane count {count} preserves recipient and rejects overflow");
                }
                var paste = typeof(MainWindow).GetMethod("ComposerPasteFormat", BindingFlags.NonPublic | BindingFlags.Static)!;
                var formats = new DataObject();
                formats.SetData(DataFormats.Bitmap, new System.Windows.Media.Imaging.WriteableBitmap(2,2,96,96,PixelFormats.Bgra32,null));
                Check((string?)paste.Invoke(null,[formats]) == DataFormats.Bitmap, "WPF bitmap paste recognized");
                formats.SetData(DataFormats.UnicodeText,"native paste");
                Check(paste.Invoke(null,[formats]) is null, "WPF mixed text preserves native paste");
                formats.SetData(DataFormats.FileDrop,new[] { "fixture.txt" });
                Check((string?)paste.Invoke(null,[formats]) == DataFormats.FileDrop, "WPF file drop takes priority");
                var drop = Path.Combine(temp.FullName, "drop.txt");
                File.WriteAllText(drop, "fixture drop");
                var pending = (Task)Call(main, "AttachSelectionAsync", fixture.Id, new[] { drop })!;
                Wait(() => pending.IsCompleted);
                pending.GetAwaiter().GetResult();
                Check(context.DraftEntries.Single().Text.Contains("fixture drop"), "File selection loads UTF-8 drop");
                context.Detach(context.DraftEntries.Single().Id);
                VerifyRecovery(temp, fixture);
                VerifyHandoff(temp);
                VerifyEvidence(temp);
                VerifyStopTask(temp);
                VerifyWidget(main);
                VerifyImageEditor(main);
                if (args.Contains("--video")) VerifyVideoRange(main,fixture,temp);
                VerifyMultiPane(main,model,fixture,temp);
                VerifyCheckpoints(main,model,temp);
                var stale = InterruptQuestion(main,model,fixture);
                VerifyQuestions(main, model, fixture,stale);
                if (args.Contains("--browser")) VerifyLivePage(main,model,fixture,temp);
                Check(model.ApplicationAiRequests == 0, "No model submissions from monitoring or forms");
                CheckDelivery(temp);
                VerifyInstruments(main);
            }
            finally { main.Close(); }
        }
        finally { temp.Delete(true); }
        return 0;
    }

    private static void VerifyInstruments(MainWindow main)
    {
        var hardware = (HardwarePanel)main.FindName("Hardware");
        var timer = (DispatcherTimer)typeof(HardwarePanel).GetField("_timer",Private)!.GetValue(hardware)!;
        hardware.Configure(500,10,true,true,false,false,true,3,false,true);
        Call(main,"ShowSystem"); Pump();
        Wait(() => timer.IsEnabled);
        Check(hardware.IsVisible,"Selected process instruments start when shown");
        hardware.Configure(500,10,false,false,true,false,false,3,true,true);
        var labels = Descendants(hardware).OfType<TextBlock>().Select(t => t.Text).ToArray();
        Check(labels.Contains("VANTAGE") && labels.Contains("SYSTEM") && labels.Contains("BUSIEST ENGINE"),
            "GPU instrument distinguishes app and system usage even in focused mode");
        Call(main,"SelectSide","Chats"); Pump();
        Check(!timer.IsEnabled,"Hidden instruments have no scheduled polling");
        Call(main,"ShowSystem"); Pump();
        Wait(() => timer.IsEnabled);
        main.WindowState = WindowState.Minimized; Pump();
        Check(!timer.IsEnabled && !hardware.IsVisible,"Minimizing stops the hardware timer");
    }

    private static void VerifyPaneChoice(MainWindow main, DirectoryInfo temp)
    {
        var file = Path.Combine(temp.FullName,"panes.dat");
        var count = typeof(MainWindow).GetField("_paneCount",Private)!;
        Check((int)count.GetValue(main)! == 2, "Default split uses two panes");
        Call(main,"RestorePaneLayout",file);
        var menu = (ContextMenu)Call(main,"PaneMenu")!;
        ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(File.Exists(file) && (int)count.GetValue(main)! == 1, "Single chat saves before opening a session");
        count.SetValue(main,2);
        Call(main,"RestorePaneLayout",file);
        Call(main,"DrawPanes");
        menu = (ContextMenu)Call(main,"PaneMenu")!;
        Check((int)count.GetValue(main)! == 1 && ((MenuItem)menu.Items[0]).IsChecked &&
            menu.Items.OfType<MenuItem>().Count(x => x.IsChecked) == 1 &&
            ((Button)main.FindName("PaneButton")).Content.ToString() == "PANES 1", "Single-chat choice restores with one checked menu item");
        File.WriteAllBytes(file,[1,2,3]);
        Call(main,"RestorePaneLayout",file);
        Call(main,"SetPaneCount",2);
        Check(File.ReadAllBytes(file).SequenceEqual(new byte[]{1,2,3}), "Unreadable layout is never overwritten");
    }

    private static void VerifyMultiPane(MainWindow main, MainViewModel model, SessionInfo session, DirectoryInfo root)
    {
        var store = new EventStore(Path.Combine(root.FullName,"fixture.sqlite"),sessionOnly:true);
        typeof(MainViewModel).GetField("_store",Private)!.SetValue(model,store);
        store.InitializeAsync().GetAwaiter().GetResult();
        var all = new[] { session,session with { Id="fixture-2", Name="Second" },session with { Id="fixture-3",Name="Third" },session with { Id="fixture-4",Name="Fourth" } };
        foreach (var chat in all)
        {
            model.Sessions.Add(chat);
            store.RecordLocalAsync(new(chat.Id + ":message",chat.Id,"UserMessage","User","Only " + chat.Id,DateTimeOffset.Now,null),default).GetAwaiter().GetResult();
        }
        main.Width = 1440; main.Height = 900; Pump();
        model.PromptText = "first draft";
        Call(main,"SetPaneCount",4);
        for (int i=1;i<4;i++) Call(main,"PutChat",i,all[i]);
        var grid = (Grid)main.FindName("ChatGrid");
        Pump();
        var events = (Dictionary<string,System.Collections.ObjectModel.ObservableCollection<ActivityEvent>>)typeof(MainWindow).GetField("_paneEvents",Private)!.GetValue(main)!;
        Wait(() => events.Count == 3 && events.Values.All(e => e.Count==1));
        Check(events.All(p => p.Value.Single().SessionId == p.Key) && Descendants(grid).OfType<ConversationPane>().Count()==4,
            "Four populated conversation surfaces isolate indexed messages");
        grid.MaxWidth = 480; Pump();
        Check(Descendants(grid).OfType<ConversationPane>().Count()==1 && model.SelectedSession == session &&
            model.PromptText == "first draft", "Compact width preserves one visible recipient");
        grid.MaxWidth = double.PositiveInfinity; Pump();
        Check(Descendants(grid).OfType<ConversationPane>().Count()==4,"Expanding the grid restores the four chats");
        Call(main,"PutChat",3,all[0]); Pump();
        Check(model.SelectedSession == session && model.PromptText == "first draft","Slot swap preserves composer recipient");
        Call(main,"SetPaneCount",1); Pump();
        Check(model.SelectedSession == session && model.PromptText == "first draft" &&
            Descendants(grid).OfType<ConversationPane>().Count()==1, "Collapsing four chats to one retains active recipient and draft");
        Call(main,"SetPaneCount",4); Pump();
        Wait(() => events.Count == 3 && events.Values.All(e => e.Count == 1));
        Check(Descendants(grid).OfType<ConversationPane>().Count()==4 && events.All(p => p.Value.Single().SessionId == p.Key),
            "Returning to four panes restores every other chat");
        var layout = Call(main,"CaptureProjectWorkspace",root.FullName)!;
        string projectJson = System.Text.Json.JsonSerializer.Serialize(layout);
        var savedWorkspace = System.Text.Json.JsonSerializer.Deserialize(projectJson,layout.GetType())!;
        Call(main,"SetPaneCount",1); Pump();
        Check(!(bool)Call(main,"ApplyProjectWorkspace",root.FullName+"-other",savedWorkspace)! &&
            Descendants(grid).OfType<ConversationPane>().Count() == 1,"Unrelated project layout cannot change the pane grid");
        model.Sessions.Remove(all[3]);
        Check((bool)Call(main,"ApplyProjectWorkspace",root.FullName,savedWorkspace)!,"Project layout restores on explicit request");
        Pump();
        var slots = (string?[])typeof(MainWindow).GetField("_slots",Private)!.GetValue(main)!;
        Check(!slots.Contains(all[3].Id) && slots.Contains(all[2].Id) && model.SelectedSession == session &&
            model.PromptText == "first draft", "Workspace skips missing chats and preserves the active draft");
        model.Sessions.Add(all[3]);
        Call(model,"StoreReaderPosition",all[2].Id,"fixture-3:message",74d);
        Check(model.ResumeFor(all[2].Id).TranscriptOffset == 74d && model.ResumeFor(session.Id).TranscriptOffset != 74d,
            "Inactive pane stores only its own scroll position");
        model.SelectedSession = all[1]; Pump();
        model.PromptText = "second draft";
        model.AccessMode = "Read only";
        model.SelectedSession = all[0]; Pump();
        Check(model.PromptText == "first draft" && model.ResumeFor(all[1].Id).Draft == "second draft" && model.AccessMode != "Read only",
            "Pane switching preserves independent drafts and access");
        var tabs = (TabControl)main.FindName("CenterTabs");
        var selected = tabs.SelectedItem;
        for (int i=0;i<5;i++) Call(model,"AddObservation",new ActivityEvent($"failure-{i}",session.Id,"Error","Failure","",DateTimeOffset.Now,"tested"),true);
        Pump();
        Check(((Button)main.FindName("AlertCenter")).Content.ToString() == "[ ALERTS 1 ]" && selected == tabs.SelectedItem, "Five errors group without changing tabs");
        Call(main,"OpenOperations","Tools"); Pump();
        Check(tabs.SelectedItem == main.FindName("OperationsTab"), "User opens dockable operations");
        Call(main,"OpenOperations","Execution"); Pump();
        var tree = Descendants((TabItem)main.FindName("OperationsTab")).OfType<TreeView>().FirstOrDefault()
            ?? Descendants(main).OfType<TreeView>().Single(x => System.Windows.Automation.AutomationProperties.GetName(x).StartsWith("Execution map"));
        Check(tree.Items.Count == 1 && ((TreeViewItem)tree.Items[0]).Items.Count == 1, "Recorded execution grouped by actual thread and turn");
        var rail = (Panel)main.FindName("DestinationRail");
        rail.Children.OfType<Button>().Single(b => b.Tag as string == "profiles").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        Check(rail.Children.OfType<Button>().All(b => Descendants(b).OfType<System.Windows.Shapes.Path>().Any() &&
            System.Windows.Automation.AutomationProperties.GetName(b).Length > 0),
            "All destination icons have accessible names");
        Check(((Border)main.FindName("RailLight")).IsVisible, "Active workspace has a rail indicator");
        var dashboard = Descendants(main).OfType<AgentProfilesPane>().Single(p => p.IsVisible);
        Check(tabs.SelectedItem == main.FindName("ProfilesTab") && ((Grid)main.FindName("DevelopmentView")).IsVisible &&
              ((FrameworkElement)dashboard.FindName("ParentHeader")).IsVisible &&
              ((FrameworkElement)dashboard.FindName("ActivityPanel")).IsVisible && model.ChildAgents.Count == 0,
              "AGENTS rail opens parent metrics in the main workspace without any agents");
        ((TabControl)main.FindName("InspectorTabs")).SelectedItem = main.FindName("AgentsTab");
        Pump();
        var inspector = (AgentStationPanel)main.FindName("InspectorAgents");
        Check(inspector.IsVisible && Descendants(inspector).OfType<Button>().Count() >= 3,
              "Telemetry AGENTS exposes Studio, template and execution actions without children");
        Descendants(inspector).OfType<Button>().Single(b => b.Tag as string == "new").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        Check(((FrameworkElement)dashboard.FindName("Editor")).IsVisible, "Inspector opens template creation in the main workspace");
        Call(dashboard,"CancelTemplate_Click",dashboard,new RoutedEventArgs());
        var vault = (VaultPane)Activator.CreateInstance(typeof(VaultPane), Private, null,
            [new VaultWorkspace(root.CreateSubdirectory("testVault").FullName)], null)!;
        ((TabItem)main.FindName("VaultTab")).Content = vault;
        void Navigate(string key)
        {
            rail.Children.OfType<Button>().Single(b => b.Tag as string == key).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        Navigate("vault");
        var graph = (VaultGraphView)vault.FindName("Graph");
        var previousMotion = Application.Current.Resources["AllowMotion"];
        Application.Current.Resources["AllowMotion"] = false;
        Pump();
        Check(!((Button)vault.FindName("OrbitButton")).IsEnabled &&
              !((System.Diagnostics.Stopwatch)typeof(VaultGraphView).GetField("orbitClock", Private)!.GetValue(graph)!).IsRunning,
              "Reduced motion stops Vault orbits and disables the pause control");
        Application.Current.Resources["AllowMotion"] = previousMotion;
        if (previousMotion is true)
        {
            graph.SetGraph([VaultWorkspace.Root, new VaultEntry("sample", "Sample", true)]);
            graph.Resources["GpuSaver"] = true;
            typeof(VaultGraphView).GetField("lastInput",Private)!.SetValue(graph,Environment.TickCount64 - 5000);
            Call(graph,"UpdateMotion");
            var orbitButton = (Button)vault.FindName("OrbitButton");
            var orbitSchedule = (DispatcherTimer)typeof(VaultGraphView).GetField("orbitTimer",Private)!.GetValue(graph)!;
            Check(orbitButton.Content is "Wake" && !orbitSchedule.IsEnabled, "GPU saver suspends idle Vault motion");
            orbitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(orbitButton.Content is "Pause", "Wake exits automatic sleep");
            graph.Resources.Remove("GpuSaver");
        }
        var index = (ContentControl)main.FindName("VaultIndexHost");
        var projects = (FrameworkElement)main.FindName("ProjectIndexHost");
        Check(vault.IsVisible && index.IsVisible && index.Content == vault.FindName("BranchIndex") && !projects.IsVisible,
            "Vault uses TREE for its branch index");
        Navigate("git");
        Check(tabs.SelectedItem == main.FindName("GitTab") && projects.IsVisible && index.Content == null &&
            tabs.Items.OfType<TabItem>().Count(t => t.Visibility == Visibility.Visible) == 4,
            "Git restores project files and reuses the fourth center tab");
        Call(main,"OpenOperations","Execution"); Pump();
        var child = session with { Id = Guid.NewGuid().ToString(), ParentThreadId = session.Id, IsSubagent=true, AgentRole="Verifier",AgentNickname="Example" };
        store.RecordLocalAsync(new("child-task",child.Id,"UserMessage","You","Check desktop layout",DateTimeOffset.Now,"first-turn"),default).GetAwaiter().GetResult();
        store.RecordLocalAsync(new("child-response",child.Id,"AgentMessage","Agent","result for first only",DateTimeOffset.Now,"first-turn"),default).GetAwaiter().GetResult();
        model.ChildAgents.Add(child);
        Call(model,"AddObservation",new ActivityEvent("assignment",session.Id,"SubAgentActivity","Subagent started",child.Id,DateTimeOffset.Now,"tested"),true);
        Pump();
        Call(main,"ShowProfiles"); Pump();
        var studio = Descendants(main).OfType<AgentProfilesPane>().Single(p => p.IsVisible);
        var observed = (ListBox)studio.FindName("ObservedAgents");
        Check(observed.Items.Count == 1, "Agent Studio displays the owning chat's observed child");
        observed.SelectedIndex=0; Pump();
        var taskSummary = (TextBlock)studio.FindName("TaskSummary");
        Wait(() => taskSummary.Text == "Check desktop layout");
        Check(((Canvas)studio.FindName("Network")).Children.OfType<Button>().Any(b => b.Tag as string == child.Id),
            "Agent dashboard loads the recorded request and the correct network node");
        var templates = (ListBox)studio.FindName("Profiles");
        int countBefore = templates.Items.Count;
        Call(studio,"New_Click",studio,new RoutedEventArgs());
        Call(studio,"CancelTemplate_Click",studio,new RoutedEventArgs());
        Check(templates.Items.Count == countBefore, "Canceling template creation leaves no placeholder");
        observed.SelectedIndex=0; Pump();
        Call(studio,"InspectWork_Click",studio,new RoutedEventArgs());
        Wait(() => ((TextBox)studio.FindName("WorkSummary")).Text.Contains("result for first only"));
        Check(((TextBox)studio.FindName("WorkSummary")).Text.Contains("Subagent started"), "Studio detail shares execution evidence");
        var profiles = new[] { new AgentProfile { Name="One" },new AgentProfile { Name="Two" } };
        Dispatcher.CurrentDispatcher.InvokeAsync(() =>
        {
            var dialog = main.OwnedWindows.OfType<Window>().Single(x => x.Title.StartsWith("Assign tasks"));
            var tasks = Descendants(dialog).OfType<TextBox>().Where(b => !b.IsReadOnly).ToArray();
            tasks[0].Text = "First task";
            tasks[1].Text = "Second task";
            dialog.DialogResult = true;
        },DispatcherPriority.ApplicationIdle);
        Check((bool)Call(main,"PrepareAgents",(object)profiles)! && model.ResumeFor(session.Id).Agents is { RequestedConcurrency: 1 } saved &&
            saved.Tasks[profiles[0].Id] == "First task" && saved.Tasks[profiles[1].Id] == "Second task" && model.ResumeFor(all[1].Id).Agents is null,
            "Studio assignments default to one concurrent agent and stay in the selected draft");
        Call(main,"ClearQueuedAgents_Click",main,new RoutedEventArgs());
        Check(model.ResumeFor(session.Id).Agents is null,"Unstage removes the plan without sending");
        Call(main,"OpenOperations","Execution"); Pump();
        tree = Descendants(main).OfType<TreeView>().Single(x => x.IsVisible && System.Windows.Automation.AutomationProperties.GetName(x).StartsWith("Execution map"));
        var node = ((TreeViewItem)tree.Items[0]).Items.OfType<TreeViewItem>().Single(x => x.Tag is MainViewModel.AgentActivityRow);
        node.IsSelected = true;
        var ops = (FrameworkElement)((TabItem)main.FindName("OperationsTab")).Content;
        var detail = Descendants(ops).OfType<TextBox>().Single(x => x.IsReadOnly && x.IsVisible);
        Wait(() => detail.Text.Contains("result for first only"));
        Check(detail.Text.Contains("Subagent started"), "Selected agent result and recorded status come from its own history");
        var nested = child with { Id="nested-agent",ParentThreadId=child.Id,AgentNickname="Nested" };
        var unrelated = nested with { Id="other-agent",ParentThreadId="another-root" };
        var catalog = typeof(MainViewModel).GetField("_discoveredSessions",Private)!;
        catalog.SetValue(model,new[] { nested,child,unrelated });
        Call(model,"RefreshChildAgents");
        Call(model,"AddObservation",new ActivityEvent("nested-start",child.Id,"SubAgentActivity","Nested running",nested.Id,DateTimeOffset.Now,"child-turn"),true);
        Call(model,"AddObservation",new ActivityEvent("wrong-sender",session.Id,"SubAgentActivity","Wrong parent",nested.Id,DateTimeOffset.Now.AddSeconds(1),"tested"),true);
        Call(model,"AddObservation",new ActivityEvent("nested-tool",nested.Id,"ToolCall","Nested check","password=fixture-secret",DateTimeOffset.Now,"nested-turn"),true);
        Call(model,"AddObservation",new ActivityEvent("other-tool",unrelated.Id,"ToolCall","Unrelated tool","",DateTimeOffset.Now,"other-turn"),true);
        Pump();
        var rootNode = tree.Items.OfType<TreeViewItem>().Single();
        var childNode = rootNode.Items.OfType<TreeViewItem>().Single(x => x.Tag is MainViewModel.AgentActivityRow);
        var leafNode = childNode.Items.OfType<TreeViewItem>().Single(x => x.Tag is MainViewModel.AgentActivityRow);
        Check(((MainViewModel.AgentActivityRow)leafNode.Tag).Status=="Nested running" && model.ChildAgents.Count == 2 &&
            !model.IsThreadInSelectedChat(nested.Id),"Nested status requires its actual parent and grants no chat scope");
        var tool = leafNode.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>().Single().Tag as Operation;
        Check(tool?.Thread == nested.Id && !tool.Evidence.Contains("fixture-secret") && !model.ActivityFeed.Any(x=>x.Id=="nested-tool"),
            "Nested tool is redacted and remains under the owning agent");
        var search = Descendants(ops).OfType<TextBox>().Single(x => System.Windows.Automation.AutomationProperties.GetName(x) == "Search operations");
        search.Text = "Nested check"; Pump();
        Check(((TreeViewItem)((TreeViewItem)tree.Items[0]).Items[0]).Items[0] is TreeViewItem { Tag:MainViewModel.AgentActivityRow },
            "Filtered tool retains the recorded parent chain");
        search.Text = ""; Pump();
        Call(main,"ShowProfiles"); Pump();
        var nestedButton = ((Canvas)studio.FindName("Network")).Children.OfType<Button>().Single(b => b.Tag as string == nested.Id);
        nestedButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
        Check(((TextBlock)studio.FindName("ObservedIdentity")).Text.Contains(nested.Id) && model.SelectedSession?.Id == session.Id,
            "Selecting a nested network node changes the inspector without retargeting the chat");
        Call(main,"OpenOperations","Execution"); Pump();
        catalog.SetValue(model,Array.Empty<SessionInfo>());
        var pause = Descendants(ops).OfType<CheckBox>().Single(x => x.Content?.ToString() == "Pause");
        pause.IsChecked = true;
        model.SelectedSession = all[1]; Pump();
        Check(pause.IsChecked == false && !detail.Text.Contains("result for first only") && tree.Items.Count == 0,
            "Changing chats clears paused operations and prior child details");
        Call(main,"ShowProfiles"); Pump();
        Check(observed.Items.Count == 0 && !((Canvas)studio.FindName("Network")).Children.OfType<Button>().Any(b => b.Tag is string) &&
            ((FrameworkElement)studio.FindName("ParentHeader")).IsVisible && taskSummary.Text != "Check desktop layout",
            "Chat switch restores parent overview without stale child activity");
        model.SelectedSession = all[0]; Pump();
        Call(main,"ShowTool",main.FindName("ConversationTab"));
        Call(main,"SetPaneCount",1); Pump();
        var conversation = (ConversationPane)typeof(MainWindow).GetField("_conversation",Private)!.GetValue(main)!;
        var action = (Action<ActivityEvent>)typeof(ConversationPane).GetField("EditAsNew",Private)!.GetValue(conversation)!;
        var original = new ActivityEvent("history",session.Id,"UserMessage","User","unchanged request",DateTimeOffset.UtcNow,"old-turn");
        model.PromptText = "existing draft";
        Dispatcher.CurrentDispatcher.InvokeAsync(() =>
        {
            var dialog = main.OwnedWindows.OfType<Window>().Single(x => x.Title.StartsWith("Edit as a new message"));
            var input = Descendants(dialog).OfType<TextBox>().Single(x => !x.IsReadOnly);
            input.Text = "edited version";
            dialog.DialogResult = true;
        },DispatcherPriority.ApplicationIdle);
        action(original);
        Check(original.Detail == "unchanged request" && model.PromptText.StartsWith("existing draft\n\nRevised request") &&
            model.PromptText.EndsWith("edited version"), "History revision appends a labeled draft without changing the original");
        model.PromptText = "";
        const string proposal = """
            Check this task
            ```control-center-widget
            {"version":1,"kind":"create-task","title":"Verify pane switching","target":"Workspace"}
            ```
            """;
        Call(model,"AddObservation",new ActivityEvent("card-fixture",session.Id,"AgentMessage","Agent",proposal,DateTimeOffset.Now,"card"),true);
        Pump();
        Button? CardButton() => Descendants(conversation).OfType<Button>().FirstOrDefault(x=>x.IsVisible && x.Content?.ToString()=="Pin");
        Wait(() => CardButton() != null);
        Check(Descendants(conversation).OfType<TextBlock>().Any(x=>x.Text == "Verify pane switching"), "Message displays its typed proposal inline");
        Call(main,"ToggleSessionWidgets_Click",main,new RoutedEventArgs()); Pump();
        Check(CardButton()==null,"Hide widgets also hides inline cards");
        Call(main,"ToggleSessionWidgets_Click",main,new RoutedEventArgs()); Pump();
        CardButton()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
        Check(model.WidgetState(session.Id,"inspector") != null && model.WidgetState(all[1].Id,"inspector")==null,
            "Inline pin uses the owning chat's inspector");
        Call(main,"ShowTool",main.FindName("ConversationTab")); Pump();
        var normalLayout=Call(main,"CaptureLayout")!;
        var operationsTab=(TabItem)main.FindName("OperationsTab");
        Call(main,"DetachModule",operationsTab); Pump();
        var windows=(Dictionary<TabItem,Window>)typeof(MainWindow).GetField("_detached",Private)!.GetValue(main)!;
        var oldWindow=windows[operationsTab];
        var savedLayout=Call(main,"CaptureLayout")!;
        Call(main,"ApplyLayout",savedLayout); Pump();
        Check(windows.TryGetValue(operationsTab,out var restoredWindow) && restoredWindow.IsVisible &&
            restoredWindow!=oldWindow && !oldWindow.IsVisible,"Detached tool restored in a new window");
        Call(main,"ApplyLayout",normalLayout); Pump();
        Check(!windows.ContainsKey(operationsTab),"Restoring docked layout closes the floating tool");
        Call(main,"ShowParty"); Pump();
        var party=(Window)typeof(MainWindow).GetField("_partyWindow",Private)!.GetValue(main)!;
        var controls=Descendants(party).OfType<Button>().ToArray();
        Check(controls.Single(b=>b.Content?.ToString()=="Host on this PC").IsEnabled &&
            !controls.Single(b=>b.Content?.ToString()=="Send to peer").IsEnabled &&
            Descendants(party).OfType<CheckBox>().Single(b=>b.Content?.ToString()=="Accept shared reading").IsChecked!=true,
            "Party starts offline with sharing disabled");
        party.Close(); Pump();
        Check(model.ApplicationAiRequests==0,"Monitoring and recipient changes use zero model turns");
    }

    private static void VerifyCheckpoints(MainWindow main, MainViewModel model, DirectoryInfo temp)
    {
        var root = temp.FullName;
        var file = Path.Combine(root,"restore.txt");
        var store = new FileCheckpointStore(Path.Combine(root,"checkpoints"));
        File.WriteAllText(file,"saved version");
        store.Create(root,"Fixture",[file]);
        File.WriteAllText(file,"disk version");
        var editor = (EditorPane)main.FindName("EditorPaneControl");
        var documents = (IList<EditorDocument>)typeof(EditorPane).GetField("_documents",Private)!.GetValue(editor)!;
        var document = new EditorDocument(new EditorFile(file,"disk version","",false,"\n"));
        var busy = typeof(MainViewModel).GetField("_utilityCalls",Private)!;
        var phase = 0;
        Exception? failure = null;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_,_) =>
        {
            var dialog = main.OwnedWindows.OfType<Window>().FirstOrDefault(x => x.Title=="File checkpoints");
            if (dialog is null) return;
            var child = dialog.OwnedWindows.OfType<Window>().FirstOrDefault(x => x.IsVisible);
            try
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"Checkpoint dialog step {phase}");
                Button ActionButton(string label) => Descendants(dialog).OfType<Button>().Single(x=>x.Content?.ToString()==label);
                void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                bool Shows(string text) => Descendants(dialog).OfType<TextBlock>().Any(x=>x.Text.Contains(text));
                if (child != null)
                {
                    var versions = Descendants(child).OfType<TextBox>().Where(x=>x.IsReadOnly).Select(x=>x.Text).ToArray();
                    Check(versions.Contains("saved version") && versions.Contains(phase==8 ? "external edit" : "disk version"),
                        $"Checkpoint comparison or confirmation shows both versions at step {phase}");
                    if (phase==1) { phase++; child.Close(); return; }
                    if (phase==3)
                    {
                        documents.Add(document);
                        phase++;
                        child.DialogResult = true;
                        return;
                    }
                    if (phase==5)
                    {
                        File.WriteAllText(file+".other","external edit");
                        File.Replace(file+".other",file,null);
                    }
                    phase++;
                    child.DialogResult = true;
                    return;
                }
                var files = Descendants(dialog).OfType<ListBox>().FirstOrDefault(x=>x.Items.Count==1 && x.Items[0] is CheckpointPreview);
                if (files is null || !files.IsEnabled) return;
                var restore = ActionButton("Restore selected file…");
                if (phase==0)
                {
                    Check(!restore.IsEnabled,"Restore is disabled until a changed file is selected");
                    files.SelectedIndex = 0;
                    documents.Add(document);
                    Click(restore);
                    Check(Shows("close the target") && restore.IsEnabled,"Editor tab blocks restore without closing the dialog");
                    documents.Remove(document);
                    var dirty = new EditorDocument(new EditorFile(file+".notes","draft","",false,"\n")) { IsDirty = true };
                    documents.Add(dirty);
                    Click(restore);
                    documents.Remove(dirty);
                    Check(restore.IsEnabled && File.ReadAllText(file)=="disk version","Unsaved editor changes block restore");
                    busy.SetValue(model,1);
                    Click(restore);
                    Check(restore.IsEnabled && File.ReadAllText(file)=="disk version","Active work blocks restore");
                    busy.SetValue(model,0);
                    phase++;
                    Click(ActionButton("Compare selected file…"));
                }
                else if (phase==2) { phase++; Click(restore); }
                else if (phase==4)
                {
                    Check(Shows("close the target") && store.List(root).Count==1,
                        "Opening the editor during confirmation stops the approved restore");
                    documents.Remove(document);
                    phase++;
                    Click(restore);
                }
                else if (phase==6)
                {
                    Check(Shows("comparison changed") && File.ReadAllText(file)=="external edit" && store.List(root).Count==1,
                        "External replacement during review cancels before recovery or overwrite");
                    phase++;
                    Click(ActionButton("Refresh"));
                }
                else if (phase==7)
                {
                    files.SelectedIndex = 0;
                    phase++;
                    Click(restore);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                timer.Stop();
                child?.Close();
                dialog.Close();
            }
        };
        timer.Start();
        try { Call(main,"ShowCheckpoints",store); }
        finally { timer.Stop(); documents.Remove(document); busy.SetValue(model,0); }
        if (failure != null) throw failure;
        var recovery = store.List(root).Single(x => x.Name.StartsWith("Before restore"));
        Check(phase==9 && File.ReadAllText(file)=="saved version" &&
            store.ReadComparison(root,recovery.Id,"restore.txt").SavedText=="external edit",
            "Refreshing and approving restores the target and keeps the latest reviewed version");
    }

    private static void VerifyLivePage(MainWindow main, MainViewModel model, SessionInfo session, DirectoryInfo temp)
    {
        var selected = typeof(MainViewModel).GetField("_selectedSession", Private)!;
        var first = session with { Id = Guid.NewGuid().ToString() };
        selected.SetValue(model,first);
        var tab = (TabControl)Call(main,"CreateBrowserWorkspace",temp.FullName)!;
        var host = new Window { Width=800, Height=540, ShowActivated=false, ShowInTaskbar=false, Opacity=0, Content=tab };
        host.Show();
        Microsoft.Web.WebView2.Wpf.WebView2? view = null;
        bool stopped = false, secondStopped = false;
        Microsoft.Web.WebView2.Wpf.WebView2? second = null;
        try
        {
            Wait(() => (view = Descendants(tab).OfType<Microsoft.Web.WebView2.Wpf.WebView2>().FirstOrDefault())?.CoreWebView2 != null);
            var web = view!.CoreWebView2!;
            web.Environment.BrowserProcessExited += (_,_) => stopped = true;
            Check(web.Environment.UserDataFolder.StartsWith(temp.FullName,StringComparison.OrdinalIgnoreCase) &&
                !web.Settings.AreHostObjectsAllowed && !web.Settings.IsWebMessageEnabled && !web.Settings.IsPasswordAutosaveEnabled,
                "Browser uses isolated chat profile without a host bridge or saved passwords");
            var browserProcesses = (HashSet<int>)typeof(HardwarePanel).GetMethod("WebViewProcessIds",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,null)!;
            Check(browserProcesses.Contains((int)web.BrowserProcessId) && !browserProcesses.Contains(Environment.ProcessId),
                "Focused instruments identify the browser from the registered WebView2 environment");
            var script = web.ExecuteScriptAsync("document.body.innerHTML='<button>Test</button>';document.querySelector('button').textContent");
            Wait(() => script.IsCompleted);
            Check(script.Result == "\"Test\"", "Embedded WebView2 responds to local fixture");
            var width = Descendants(tab).OfType<ComboBox>().Single(x => System.Windows.Automation.AutomationProperties.GetName(x) == "Viewport width");
            width.SelectedItem = "390"; Pump();
            Check(Math.Abs(view.ActualWidth - 390) < 1,"Responsive browser width preset");
            width.SelectedIndex = 0;
            var log = web.ExecuteScriptAsync("console.error('synthetic diagnostic')");
            Wait(() => log.IsCompleted && Descendants(tab).OfType<TextBlock>().Any(x => x.Text.Contains("console errors 1")));
            Check(true,"Console error counter receives native event");
            var pick = Descendants(tab).OfType<Button>().First(x => x.Content?.ToString() == "Pick element");
            pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => Descendants(tab).OfType<TextBlock>().Any(x => x.Text.Contains("Review pick.")));
            var result = web.ExecuteScriptAsync("document.querySelector('button').click();window.__vantagePick");
            Wait(() => result.IsCompleted);
            Check(result.Result.Contains("button:nth-child") && !result.Result.Contains("Test"),"Element selection contains location without field text");
            tab.Visibility = Visibility.Collapsed; Pump();
            selected.SetValue(model,session with {Id=Guid.NewGuid().ToString()});
            tab.Visibility = Visibility.Visible;
            Wait(() => (second = Descendants(tab).OfType<Microsoft.Web.WebView2.Wpf.WebView2>().FirstOrDefault())?.CoreWebView2 != null);
            var secondWeb = second!.CoreWebView2!;
            secondWeb.Environment.BrowserProcessExited += (_,_) => secondStopped = true;
            Check(!ReferenceEquals(second,view) && secondWeb.Environment.UserDataFolder != web.Environment.UserDataFolder &&
                secondWeb.Environment.UserDataFolder.StartsWith(temp.FullName,StringComparison.OrdinalIgnoreCase),
                "Two chats use distinct disposable browser profiles");
            tab.Visibility = Visibility.Collapsed; Pump();
            selected.SetValue(model,first);
            tab.Visibility = Visibility.Visible; Pump();
            Check(Descendants(tab).OfType<Microsoft.Web.WebView2.Wpf.WebView2>().Single() == view, "Returning to a chat preserves its live page");
            var blocked = false;
            web.NavigationStarting += (_,e) => blocked = e.Cancel;
            web.Navigate("file:///unused-fixture.html");
            Wait(() => blocked);
            Check(blocked,"Local file navigation blocked");
            var originalProfile=web.Environment.UserDataFolder;
            var originalView=view;
            Descendants(tab).OfType<Button>().Single(b=>b.Content?.ToString()=="Recover tab")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(()=> (view=Descendants(tab).OfType<Microsoft.Web.WebView2.Wpf.WebView2>().FirstOrDefault())?.CoreWebView2!=null &&
                view!=originalView);
            var recovered=view!.CoreWebView2!;
            stopped=false;
            recovered.Environment.BrowserProcessExited+=(_,_)=>stopped=true;
            Check(recovered.Environment.UserDataFolder==originalProfile && !recovered.Settings.IsWebMessageEnabled &&
                !recovered.Settings.AreHostObjectsAllowed,"Recover tab recreates the browser in the same protected profile");
        }
        finally
        {
            selected.SetValue(model,session);
            second?.Dispose(); view?.Dispose(); host.Close();
            if (view != null) Wait(() => stopped && (second is null || secondStopped));
        }
    }

    private static void VerifyVideoRange(MainWindow main,SessionInfo chat,DirectoryInfo temp)
    {
        // Uncompressed 128x72 BGR. Two seconds, no audio, no external codecs or owner media.
        var path = Path.Combine(temp.FullName,"focus.avi");
        using (var output = new BinaryWriter(File.Create(path)))
        {
            void Tag(string text) => output.Write(System.Text.Encoding.ASCII.GetBytes(text));
            void Fields(params int[] values) { foreach (var v in values) output.Write(v); }
            const int bytes = 128*72*3, movie = 4+20*(8+bytes);
            Tag("RIFF"); Fields(4 + 200 + 8 + movie); Tag("AVI ");
            Tag("LIST"); Fields(192); Tag("hdrl");
            Tag("avih"); Fields(56,100000,10*bytes,0,16,20,0,1,bytes,128,72,0,0,0,0);
            Tag("LIST"); Fields(116); Tag("strl");
            Tag("strh"); Fields(56); Tag("vidsDIB ");
            Fields(0,0,0,1,10,0,20,bytes,-1,0,0,128+(72<<16));
            Tag("strf"); Fields(40,40,128,72,1+(24<<16),0,bytes,0,0,0,0);
            Tag("LIST"); Fields(movie); Tag("movi");
            for (int i = 0; i < 20; i++)
            {
                Tag("00db"); Fields(bytes);
                for (int j=0; j<128*72; j++) { output.Write((byte)10); output.Write((byte)(i*10)); output.Write((byte)128); }
            }
        }
        var original = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path));
        var editor = (Window)Call(main,"NewVideoFocusWindow",chat.Id,path,null)!;
        T Field<T>(string key) => (T)editor.GetType().GetField(key,Private)!.GetValue(editor)!;
        editor.ShowActivated = false;
        editor.Opacity = 0;
        try
        {
            editor.Show();
            Wait(() => Field<Button>("save").IsEnabled);
            var left = Field<System.Windows.Controls.Primitives.Thumb>("left");
            var right = Field<System.Windows.Controls.Primitives.Thumb>("right");
            double span = Field<Canvas>("interval").ActualWidth - left.Width - right.Width;
            Check(span > 0 && Field<double>("from") == 0 && Math.Abs(Field<double>("to")-2) < .001,
                "Native video opens on the full two-second interval");
            void Drag(System.Windows.Controls.Primitives.Thumb handle,double delta) =>
                handle.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(delta,0)
                    { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragDeltaEvent });
            Drag(left,span/4);
            Drag(right,-span/4);
            Check(Math.Abs(Field<double>("from")-.5) < .001 && Math.Abs(Field<double>("to")-1.5) < .001,
                "Timeline handles independently trim both ends");
            Drag(left,span);
            Check(Field<double>("from") == Field<double>("to") && Canvas.GetLeft(left)+left.Width <= Canvas.GetLeft(right)+.01,
                "Timestamp selection keeps both handles accessible");
            Drag(left,-span);
            Drag(right,span);
            Check(Field<double>("from") == 0 && Field<double>("to") == 2,"Dragging clamps to source duration");
            Check(original.SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))),"Video selection preserves source bytes");
            // Simulate a changed timestamp without touching the file held by the player.
            var file = new FileInfo(path);
            var changed = new VideoFocusSelection(path,file.Length,file.LastWriteTimeUtc.AddMinutes(-1),2,0,2,"");
            Check(!(bool)typeof(MainWindow).GetMethod("VideoUnchanged",BindingFlags.Static|BindingFlags.NonPublic)!
                .Invoke(null,[changed])!,"Changed video metadata invalidates the draft reference");
            var copy = Path.Combine(temp.FullName,"fingerprint.avi");
            File.Copy(path,copy);
            var copied = new FileInfo(copy);
            var fingerprint = VideoFocusSelection.Fingerprint(copy,copied.Length,copied.LastWriteTimeUtc);
            var reference = new VideoFocusSelection(copy,copied.Length,copied.LastWriteTimeUtc,2,0,2,"") { ContentHash = fingerprint };
            var verify = typeof(MainWindow).GetMethod("VideoUnchangedAsync",BindingFlags.Static|BindingFlags.NonPublic)!;
            bool Verified(VideoFocusSelection selection)
            {
                var task = (Task<bool>)verify.Invoke(null,[selection])!;
                Wait(() => task.IsCompleted);
                return task.GetAwaiter().GetResult();
            }
            Check(Verified(reference) && !Verified(reference with { ContentHash = null }),"Video verification accepts the reviewed bytes and asks to review older references");
            var timestamp = copied.LastWriteTimeUtc;
            var edited = File.ReadAllBytes(copy);
            edited[^1] ^= 1;
            File.WriteAllBytes(copy,edited);
            File.SetLastWriteTimeUtc(copy,timestamp);
            Check(!Verified(reference),"Same-length video replacement with the old timestamp is detected before sending");
        }
        finally { editor.Close(); Pump(); }
    }

    private static void VerifyStopTask(DirectoryInfo temp)
    {
        var ready = Path.Combine(temp.FullName,"task-ready");
        using var cancel = new CancellationTokenSource();
        var result = GitService.RunProcessAsync(Environment.ProcessPath!,temp.FullName,["--cancel-task",ready],
            TimeSpan.FromSeconds(20),cancel.Token);
        Wait(() => File.Exists(ready) && new FileInfo(ready).Length > 0);
        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(ready)));
        cancel.Cancel();
        Wait(() => result.IsCompleted);
        Check(result.IsCanceled && child.WaitForExit(3000),"Stopping a project task terminates its isolated local process");
    }

    private static void VerifyEvidence(DirectoryInfo temp)
    {
        var db = Path.Combine(temp.FullName,"evidence.sqlite");
        ProtectedEvidence Cache(string profile) => (ProtectedEvidence)typeof(MainViewModel)
            .GetMethod("EvidenceFor",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[db,7,profile])!;
        var owner = Cache("A");
        var now = DateTimeOffset.UtcNow;
        var chat = Guid.NewGuid().ToString();
        var row = new ActivityEvent($"{chat}:local:{Guid.NewGuid():N}",chat,"Test","fixture-title-232","fixture-output-192 password=hidden",now,null,"Vantage") { ExitCode=3 };
        owner.Open(now,default);
        Check(owner.Save([row,row,row with {Kind="SideQuestion",Id=$"{chat}:local:{Guid.NewGuid():N}"},
            row with {Source="Codex session record",Id=$"{chat}:local:{Guid.NewGuid():N}"},
            row with {Timestamp=now.AddDays(-10),Id=$"{chat}:local:{Guid.NewGuid():N}"}],now,default)==1,
            "Protected cache admits only eligible recent local evidence and deduplicates");
        var raw = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(db));
        Check(!raw.Contains(chat) && !raw.Contains("fixture-output-192") && !raw.Contains("fixture-title-232"),
            "Protected evidence database omits plaintext session, title and detail");
        var other = Cache("B").Open(now,default);
        Check(other.Unreadable == 1 && other.Items.Count == 0, "A different profile cannot decode the protected cache");
        var restored = Cache("A").Open(now,default).Items.Single();
        Check(restored.ExitCode == 3 && restored.Detail.Contains("fixture-output-192") && !restored.Detail.Contains("hidden"),
            "Windows-protected evidence survives reopening and masks credential assignments");
        using var legacy = new EventStore(db);
        legacy.InitializeAsync().GetAwaiter().GetResult();
        var id = $"{chat}:local:{Guid.NewGuid():N}";
        legacy.RecordLocalAsync(row with {Id=id,Kind="Build"},default).GetAwaiter().GetResult();
        Check(owner.CopyRecent(now.AddSeconds(1),default)==1 && owner.CopyRecent(now.AddSeconds(1),default)==0,
            "Explicit legacy summary copy is idempotent");
        Check(owner.Open(now.AddSeconds(1),default).Items.Single(x => x.Id == id).ExitCode == 3,
            "Legacy failure evidence retains recorded exit code");
        Check(owner.Open(now.AddDays(8),default).Items.Count==0 && legacy.RecentAsync(chat).GetAwaiter().GetResult().Single().Id==id,
            "Cache expiry preserves legacy history");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private static void VerifyHandoff(DirectoryInfo temp)
    {
        string directory = temp.CreateSubdirectory("continuation").FullName;
        string config = Path.Combine(directory,"chat-continuations.json");
        string chat = Guid.NewGuid().ToString(), segment = Guid.NewGuid().ToString();
        MainViewModel Open() => (MainViewModel)Activator.CreateInstance(typeof(MainViewModel),Private,null,
            [Path.Combine(directory,"resume.dat")],null)!;
        var record = typeof(MainViewModel).GetNestedType("ChatContinuation",BindingFlags.NonPublic)!;
        object Chain(string text) => Activator.CreateInstance(record,new string[]{segment},text)!;
        const string secret = "test-only sensitive handoff";
        var original = JsonSerializer.Serialize(new Dictionary<string,object> { [chat] = Chain(secret) });
        File.WriteAllText(config,original);
        using (var legacy = Open())
        {
            Check((string)Call(legacy,"PendingHandoffText",chat)! == secret && File.ReadAllText(config)==original,
                "Opening a legacy handoff leaves the original unchanged");
            Call(legacy,"SaveContinuation",chat,Chain(secret));
        }
        var protectedText = File.ReadAllText(config);
        Check(!protectedText.Contains(secret),"Saving protects pending handoff text");
        using (var recovered = Open())
        {
            Check((string)Call(recovered,"PendingHandoffText",chat)! == secret &&
                (string)Call(recovered,"ActivePhysicalThread",chat)! == segment,
                "Handoff recovers the text for the original thread");
            bool rejected = false;
            try { Call(recovered,"SaveContinuation",Guid.NewGuid().ToString(),Chain("wrong")); }
            catch (TargetInvocationException e) when (e.InnerException is IOException) { rejected = true; }
            Check(rejected && File.ReadAllText(config)==protectedText,"A second owner cannot claim an existing continuation");
            Call(recovered,"MarkHandoffSent",chat);
        }
        using (var reopened = Open())
            Check((string)Call(reopened,"PendingHandoffText",chat)! == "" &&
                (string)Call(reopened,"ActivePhysicalThread",chat)! == segment,"Acknowledgment clears text and preserves the link");
        var altered = protectedText.Replace(segment,Guid.NewGuid().ToString());
        File.WriteAllText(config,altered);
        using var broken = Open();
        bool blocked = false;
        try { Call(broken,"SaveContinuation",chat,Chain("replacement")); }
        catch (TargetInvocationException e) when (e.InnerException is IOException) { blocked=true; }
        Check(blocked && File.ReadAllText(config)==altered && (string)Call(broken,"PendingHandoffText",chat)! == "",
            "Changed thread binding blocks handoff recovery and overwrite");
    }

    private static void VerifyRecovery(DirectoryInfo temp, SessionInfo fixture)
    {
        var file = Path.Combine(temp.FullName, "resume.dat");
        MainViewModel Fresh() => (MainViewModel)Activator.CreateInstance(typeof(MainViewModel), Private, null, [file], null)!;
        var crash = Guid.NewGuid().ToString();
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, ArgumentList = { "--recovery", file, crash } };
        using (var child = Process.Start(info)!)
        {
            var saved = child.StandardOutput.ReadLineAsync();
            try { Check(saved.Wait(10000) && saved.Result == "persisted", "Timed save before abrupt termination"); }
            finally { if (!child.HasExited) child.Kill(); child.WaitForExit(); }
        }
        using (var recovered = Fresh()) Check(recovered.ResumeFor(crash).Draft == "interrupted draft", "Draft recovered after process termination");
            var receipt=Guid.NewGuid();
            using(var queued=Fresh())
            {
                var recipient=fixture with {Id=crash};
                queued.Sessions.Add(recipient);
                var row=new MainViewModel.QueuedPrompt(receipt,"separate review request","Account 2",DateTimeOffset.Now);
                Check((string?)Call(queued,"QueueText",crash,row)=="Queued for review" &&
                    (string?)Call(queued,"QueueText",crash,row)=="Already queued","Cross-account delivery receipt prevents a duplicate");
                Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(row.Text),"Queue text is protected on disk");
            }
            using(var restoredQueue=Fresh())
            {
                var state=restoredQueue.ResumeFor(crash);
                Check(state.Queue?.Single().Id==receipt && state.Draft=="interrupted draft" &&
                    restoredQueue.ResumeFor(Guid.NewGuid().ToString()).Queue==null && restoredQueue.ApplicationAiRequests==0,
                    "Recipient queue survives reopen without replacing draft or submitting");
            }
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        var available = new[] { new CodexModel("vision", "Vision", ["medium", "high"]) { SupportsImages = true } };
        using (var first = Fresh())
        {
            typeof(MainViewModel).GetField("_selectedSession", Private)!.SetValue(first, fixture with { Id = a });
            first.SetDefaultAccess("Full access");
            first.AccessMode = "Read only";
            Call(first, "ApplyModels", (object)available);
            Call(first, "RestoreRecordedModel", a, new ActivityEvent("settings", a, "TurnSettings", "Settings",
                "Model: vision\nReasoning: medium", DateTimeOffset.UtcNow, "test"));
            Check(first.PromptModel == available[0] && first.PromptEffort == "medium", "Recorded settings seed a previously unconfigured chat");
            first.StoreTranscriptPosition(a, "message", 48);
            first.PromptEffort = "high";
            first.PromptText = "fixture draft";
            var role = new AgentProfile { Name="Review", Scope="tests" };
            first.SetAgentPlan(a,new AgentPlan([role], new() { [role.Id]="Verify only test fixtures" },1));
            first.StoreAttachments(a, [ContextEntry.Attach("fixture", "fixture data", "test")]);
            first.SetDraftImages(a, [new ComposerImage(Guid.NewGuid(), "image.png", 5, default, "fixture", 120, 60,
                [new FocusRegion(2, 3, 4, 5, "look")])]);
            Call(first, "InheritModel", b);
            Check(first.ResumeFor(b).ModelId is null, "New chats use runtime defaults without opt-in");
            first.LastUsedModel = true;
            Call(first, "InheritModel", b);
            Call(first, "FlushResume");
        }
        using var restored = Fresh();
        var snapshot = restored.ResumeFor(a);
        Check(snapshot.Agents is { } plan && plan.Tasks[plan.Profiles.Single().Id] == "Verify only test fixtures" && restored.ResumeFor(b).Agents is null,
            "Per-turn assignment and scope recover only in the encrypted target chat");
        Check(snapshot.TranscriptEnd == "message" && snapshot.TranscriptOffset == 48 && snapshot.Draft == "fixture draft" && snapshot.TextAttachments?.Single().Text == "fixture data"
            && snapshot.Images?.Single().Regions?.Single().X == 2, "Encrypted draft, attachment and image regions round trip");
        foreach (var id in new[] { a, b })
        {
            typeof(MainViewModel).GetField("_selectedSession", Private)!.SetValue(restored, fixture with { Id = id });
            restored.SetDefaultAccess("Full access");
            Call(restored, "ApplyModels", (object)available);
            Check(restored.PromptModel?.Id == "vision" && restored.PromptEffort == "high" &&
                restored.AccessMode == (id == a ? "Read only" : "Full access"), "Model inheritance and access isolation");
            Call(restored, "ApplyModels", (object)new[] { new CodexModel("fallback", "Fallback", []) });
            Check(restored.PromptModel?.Id == "" && restored.PromptEffort is null && restored.ResumeFor(id).ModelId == "vision",
                "Unavailable model fallback retains saved preference");
        }
    }

    private static void VerifyImageEditor(MainWindow main)
    {
        var type = typeof(MainWindow).Assembly.GetType("CodexControlCenter.App.ImageFocusWindow")!;
        var source = System.Windows.Media.Imaging.BitmapSource.Create(100, 50, 96, 96, PixelFormats.Bgr32, null, new byte[20000], 400);
        var region = new FocusRegion(20, 10, 40, 30, "fixture");
        var editor = (Window)Activator.CreateInstance(type, Private, null, [main, "test.png", source, new[] { region }], null)!;
        editor.ShowInTaskbar = false;
        editor.Opacity = 0;
        editor.Show();
        Pump();
        try
        {
            Call(editor, "Zoom", 1.25, new Point(150, 100));
            Call(editor, "Fit");
            var result = type.GetProperty("Result", Private)!;
            Check(((FocusRegion[])result.GetValue(editor)!).Single() == region, "Zoom and fit preserve pixel coordinates");
            Call(editor, "Remove");
            Check(((FocusRegion[])result.GetValue(editor)!).Length == 0, "Image focus removal");
        }
        finally { editor.Close(); }
    }

    private static void VerifyWidget(MainWindow main)
    {
        bool correct = false;
        main.Dispatcher.InvokeAsync(() =>
        {
            var dialog = main.OwnedWindows.OfType<Window>().First(w => w.Title == "Add session widget");
            var labels = Descendants(dialog).OfType<TextBlock>().Select(x => x.Text).ToArray();
            correct = labels.Contains("Add goal") && !labels.Any(x => x.Contains("WidgetType {"));
            dialog.Close();
        }, DispatcherPriority.ApplicationIdle);
        Call(main, "EditSessionWidget", "fixture", null);
        Check(correct, "Widget dropdown renders Add goal");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    private static int DeliveryFixture()
    {
        using var read = JsonDocument.Parse(Console.ReadLine()!);
        if (read.RootElement.GetProperty("method").GetString() != "account/read") return 11;
        Console.WriteLine(JsonSerializer.Serialize(new { id = read.RootElement.GetProperty("id"), result = new { account = (object?)null, requiresOpenaiAuth = false } }));
        using var model = JsonDocument.Parse(Console.ReadLine()!);
        if (model.RootElement.GetProperty("method").GetString() != "model/list") return 12;
        Console.WriteLine(JsonSerializer.Serialize(new { id = model.RootElement.GetProperty("id"), result = new { data = new[] {
            new { model="fixture", displayName="Fixture", supportedReasoningEfforts = new[] {new { reasoningEffort = "medium" }}, inputModalities = new[] {"text","image"} }
        } } }));
        using var turn = JsonDocument.Parse(Console.ReadLine()!);
        var root = turn.RootElement;
        if (root.GetProperty("method").GetString() != "turn/start") return 13;
        var payload = root.GetProperty("params");
        if (payload.GetProperty("threadId").GetString() != "delivery-target" ||
            payload.GetProperty("input").GetArrayLength() != 1 ||
            payload.GetProperty("input")[0].GetProperty("text").GetString() != "synthetic request" ||
            payload.GetProperty("sandboxPolicy").GetProperty("type").GetString() != "readOnly") return 14;
        // Drop the local pipe before returning a turn ID.
        return 0;
    }

    private static void CheckDelivery(DirectoryInfo temp)
    {
        var file = Path.Combine(temp.FullName,"delivery.dat");
        using var model = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel),Private,null,[file],null)!;
        // The local-draft source cannot create a real connection. No working directory means no resource scan.
        var session = new SessionInfo("delivery-target","Delivery","","","Local draft",default,default,false);
        var vm = typeof(MainViewModel);
        vm.GetField("_selectedSession",Private)!.SetValue(model,session);
        ((System.Collections.IDictionary)vm.GetField("_sessionRules",Private)!.GetValue(model)!).Clear();
        model.AccessMode = "Read only";
        model.PromptText = "synthetic request";
        var info = new ProcessStartInfo(Environment.ProcessPath!, "--delivery") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info)!;
        var connection = (CodexAppServerConnection)Activator.CreateInstance(typeof(CodexAppServerConnection), Private, null, [process], null)!;
        var controlType = vm.GetNestedType("SessionControl",BindingFlags.NonPublic)!;
        var control = Activator.CreateInstance(controlType,session,session.Id,connection,Array.Empty<string>(),0)!;
        controlType.GetField("Ready")!.SetValue(control,true);
        Call(model,"Register",control);
        var catalog = connection.ListModelsAsync();
        Wait(() => catalog.IsCompleted);
        Check(catalog.Result.Single() is { Id:"fixture", SupportsImages:true } && model.ApplicationAiRequests == 0,
            "Owned stdio catalog loads without a turn");
        bool TrySend(string id)
        {
            var request = model.SendPromptAsync(id,model.PromptText,model.PromptText);
            Wait(() => request.IsCompleted);
            return request.GetAwaiter().GetResult();
        }
        Check(!TrySend("wrong-target") && model.ApplicationAiRequests == 0, "Stale target rejected before submission");
        var accepted = TrySend(session.Id);
        Wait(() => process.HasExited);
        Check(!accepted && process.ExitCode == 0 && model.HasUnconfirmedTurn && model.PromptText == "synthetic request",
            "Synthetic read-only turn reached the selected local fixture and disconnect kept the draft");
        Check(!TrySend(session.Id) && model.ApplicationAiRequests == 1,"Uncertain delivery blocks duplicate submission");
        var pending = Call(model,"ReadPendingDelivery",session.Id)!;
        Check(pending != null && !(bool)Call(model,"AcknowledgeDelivery",pending)!,
            "An active uncertain connection cannot be cleared mid-request");
        using var reopened = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel),Private,null,[file],null)!;
        vm.GetField("_selectedSession",Private)!.SetValue(reopened,session);
        Check(Call(reopened,"ReadPendingDelivery",session.Id)!.Equals(pending) &&
            Call(reopened,"ReadPendingDelivery","other-session")==null &&
            !reopened.SendPromptAsync(session.Id,"retry","retry").GetAwaiter().GetResult() && reopened.ApplicationAiRequests==0,
            "A fresh instance blocks the uncertain request before reconnecting");
        vm.GetField("_selectedSession",Private)!.SetValue(reopened,session with {Id="wrong"});
        Check(!(bool)Call(reopened,"AcknowledgeDelivery",pending)!,"Another chat cannot clear delivery");
        vm.GetField("_selectedSession",Private)!.SetValue(reopened,session);
        Check((bool)Call(reopened,"AcknowledgeDelivery",pending)! && Call(reopened,"ReadPendingDelivery",session.Id)==null &&
            reopened.ApplicationAiRequests==0,"Explicit delivery review clears only the matching warning without submitting");
        var close = model.CloseAsync();
        Wait(() => close.IsCompleted);
        close.GetAwaiter().GetResult();
    }

    private static int ProtocolFixture(bool interrupted,bool otherChild)
    {
        // Local stdio only. The parent test verifies the original request and question IDs.
        var read = Console.ReadLine();
        using var rpc = JsonDocument.Parse(read!);
        if (rpc.RootElement.GetProperty("method").GetString() != "account/read") return 2;
        Console.WriteLine(JsonSerializer.Serialize(new { id = rpc.RootElement.GetProperty("id"), result = new { account = (object?)null, requiresOpenaiAuth = false } }));
        if (otherChild)
        {
            Console.WriteLine("""{"id":"request-17","method":"item/tool/requestUserInput","params":{"threadId":"other-child","itemId":"second","turnId":"other-turn","isBlocking":true,"questions":[{"header":"Other child","id":"value","question":"Second value?","isSecret":true,"options":null}]}}""");
            return Console.ReadLine() == "disconnect" ? 0 : 7;
        }
        if (interrupted)
        {
            Console.WriteLine("""{"id":"request-17","method":"item/tool/requestUserInput","params":{"threadId":"fixture-child","itemId":"orphan","turnId":"old-turn","isBlocking":true,"questions":[{"header":"Child","id":"value","question":"Child value?","isSecret":true,"options":null}]}}""");
            return Console.ReadLine() == "disconnect" ? 0 : 7;
        }
        Console.WriteLine("""{"id":"old","method":"item/tool/requestUserInput","params":{"threadId":"fixture","itemId":"old","turnId":"turn","isBlocking":true,"questions":[{"header":"Expired","id":"old","question":"Old?","isSecret":true,"options":null}]}}""");
        Console.WriteLine("""{"id":"request-17","method":"item/tool/requestUserInput","params":{"threadId":"fixture","itemId":"item","turnId":"turn","isBlocking":true,"questions":[{"header":"Choice","id":"color","question":"Which?","options":[{"label":"Blue","description":"A color"}]},{"header":"Value","id":"value","question":"Value?","isSecret":true,"options":null}]}}""");
        if (Console.ReadLine() != "expire") return 6;
        Console.WriteLine("""{"method":"serverRequest/resolved","params":{"requestId":"old"}}""");
        using var answer = JsonDocument.Parse(Console.ReadLine()!);
        var root = answer.RootElement;
        var data = root.GetProperty("result").GetProperty("answers");
        return root.GetProperty("id").GetString() == "request-17" && !root.TryGetProperty("method", out _)
            && data.GetProperty("color").GetProperty("answers")[0].GetString() == "Blue"
            && data.GetProperty("value").GetProperty("answers")[0].GetString() == "fixture-secret" ? 0 : 3;
    }

    private static AppServerRequest InterruptQuestion(MainWindow main, MainViewModel model, SessionInfo session)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!, "--fixture --interrupted") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info)!;
        var connection = (CodexAppServerConnection)Activator.CreateInstance(typeof(CodexAppServerConnection), Private, null, [process], null)!;
        var parentAgent = session with { Id="fixture-parent", ParentThreadId=session.Id,IsSubagent=true };
        var child = session with { Id="fixture-child",ParentThreadId=parentAgent.Id,IsSubagent=true };
        var catalog = typeof(MainViewModel).GetField("_discoveredSessions",Private)!;
        var original = catalog.GetValue(model);
        void Discover(params SessionInfo[] rows)
        {
            catalog.SetValue(model,rows);
            Call(model,"RefreshChildAgents");
            Pump();
        }
        Discover(child);
        try
        {
            AppServerRequest? request = null;
            connection.ApprovalRequested += row => request = row;
            var type = typeof(MainViewModel).GetNestedType("SessionControl", BindingFlags.NonPublic)!;
            Call(model,"Register",Activator.CreateInstance(type,session,session.Id,connection,Array.Empty<string>(),0)!);
            var panel = (Border)main.FindName("InlineQuestion");
            var body = (StackPanel)main.FindName("QuestionBody");
            Wait(() => request != null && connection.HasPendingRequests);
            Pump();
            Check(!panel.IsVisible && model.ChildAgents.Count == 0,"Unlinked child question waits for its parent");
            Discover(child,parentAgent);
            Wait(() => panel.IsVisible);
            Check(model.ChildAgentActivity.Single(x=>x.Session.Id == child.Id).Status == "Question pending",
                "Child blocker comes from its live pending request");
            var input = body.Children.OfType<PasswordBox>().Single();
            input.Password = "must-never-transfer";
            var peers = Enumerable.Range(0,120).Select(i => child with { Id = $"peer-{i}",
                ParentThreadId = i % 2 == 0 ? session.Id : "different-chat" }).ToArray();
            var resets = 0;
            void CountReset(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => resets++;
            model.ChildAgents.CollectionChanged += CountReset;
            Discover([..peers,child,parentAgent]);
            model.ChildAgents.CollectionChanged -= CountReset;
            Check(resets == 1 && model.ChildAgents.Count == 62 && ReferenceEquals(body.Children.OfType<PasswordBox>().Single(),input)
                && input.Password == "must-never-transfer","Concurrent branches refresh once and preserve an owned input");
            var other = model.Sessions.Single(x=>x.Id=="fixture-2");
            var otherParent = parentAgent with { Id="other-parent",ParentThreadId=other.Id };
            var otherChild = child with { Id="other-child", ParentThreadId=otherParent.Id };
            Discover(child,parentAgent,otherParent,otherChild);
            info.Arguments = "--fixture --other-child";
            using var second = Process.Start(info)!;
            var secondConnection = (CodexAppServerConnection)Activator.CreateInstance(typeof(CodexAppServerConnection),Private,null,[second],null)!;
            try
            {
                Call(model,"Register",Activator.CreateInstance(type,other,other.Id,secondConnection,Array.Empty<string>(),0)!);
                var inbox = (Button)main.FindName("RequestInbox");
                Wait(() => inbox.Content.ToString() == "[ PENDING 2 ]");
                model.SelectedSession = other;
                Pump();
                var otherInput = body.Children.OfType<PasswordBox>().Single();
                Check(otherInput.Password.Length==0 && model.ChildAgentActivity.Single(x=>x.Status=="Question pending").Session.Id==otherChild.Id,
                    "Two live chats reuse a request ID without sharing answers or blockers");
                otherInput.Password = "other-secret";
                model.SelectedSession = session;
                Pump();
                Check(body.Children.OfType<PasswordBox>().Single().Password=="must-never-transfer",
                    "Returning to the first owned request restores only that chat's input");
                second.StandardInput.WriteLine("disconnect");
                second.StandardInput.Flush();
                Wait(() => second.HasExited && inbox.Content.ToString() == "[ PENDING 1 ]");
                Check(second.ExitCode==0 && panel.IsVisible && connection.HasPendingRequests &&
                    model.ChildAgentActivity.Single(x=>x.Status=="Question pending").Session.Id==child.Id,
                    "Disconnecting the background chat leaves the foreground request intact");
            }
            finally { secondConnection.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            ((Button)main.FindName("QuestionNext")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Discover(child,parentAgent,parentAgent with {ParentThreadId="different-chat"});
            Check(!panel.IsVisible && model.ChildAgentActivity.Count == 0 && connection.HasPendingRequests,
                "Conflicting parent hides the reviewed child request without responding");
            Discover(parentAgent,child);
            Check(panel.IsVisible && body.Children.OfType<PasswordBox>().Single().Password.Length == 0,
                "Restoring ownership requires a fresh private answer");
            body.Children.OfType<PasswordBox>().Single().Password = "disconnect-secret";
            process.StandardInput.WriteLine("disconnect");
            process.StandardInput.Flush();
            Wait(() => process.HasExited && !panel.IsVisible && !connection.HasPendingRequests);
            Check(process.ExitCode == 0 && !body.Children.OfType<PasswordBox>().Any(), "Disconnect clears owned subagent form without submitting");
            Check(model.ChildAgentActivity.Single(x=>x.Session.Id == child.Id).Status != "Question pending",
                "Disconnect clears the child blocker");
            return request!;
        }
        finally
        {
            catalog.SetValue(model,original);
            Call(model,"RefreshChildAgents");
            DisposeFixture(connection);
        }
    }

    private static void VerifyQuestions(MainWindow main, MainViewModel model, SessionInfo session,AppServerRequest stale)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!, "--fixture") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info)!;
        var connection = (CodexAppServerConnection)Activator.CreateInstance(typeof(CodexAppServerConnection), Private, null, [process], null)!;
        try
        {
            var type = typeof(MainViewModel).GetNestedType("SessionControl", BindingFlags.NonPublic)!;
            var control = Activator.CreateInstance(type, session, session.Id, connection, Array.Empty<string>(), 0)!;
            Call(model, "Register", control);
            var panel = (Border)main.FindName("InlineQuestion");
            Wait(() => panel.IsVisible);
            main.Width = 880;
            main.Height = 540;
            Pump();
            var body = (StackPanel)main.FindName("QuestionBody");
            var next = (Button)main.FindName("QuestionNext");
            var back = (Button)main.FindName("QuestionBack");
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var choices = (ComboBox)main.FindName("QuestionList");
            Wait(() => choices.Items.Count == 2);
            Check(body.Children.OfType<PasswordBox>().Single().Password.Length == 0, "New connection starts with an empty private field");
            var rejected = false;
            try { connection.RespondUserInputAsync(stale,new Dictionary<string,string>{{"value","invalid"}}).GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && !connection.IsApprovalPending(stale) && choices.Items.Count == 2, "Reused request ID rejects answer from the prior connection");
            body.Children.OfType<PasswordBox>().Single().Password = "orphan";
            process.StandardInput.WriteLine("expire");
            process.StandardInput.Flush();
            Wait(() => choices.Items.Count == 1);
            Check(!body.Children.OfType<PasswordBox>().Any(), "Expired private question cleared during typing");
            body.Children.OfType<RadioButton>().Single().IsChecked = true;
            Click(next);
            body.Children.OfType<PasswordBox>().Single().Password = "fixture-secret";
            Click(back);
            Check(body.Children.OfType<RadioButton>().Single().IsChecked == true, "Question selection survives Back");
            Click(next);
            Click(next);
            Check(body.Children.OfType<TextBlock>().All(b => !b.Text.Contains("fixture-secret")), "Secret masked on review");
            Check(!process.HasExited && next.Content.ToString() == "Submit answers", "Review requires explicit submit");
            Click(next);
            Wait(() => process.HasExited && !panel.IsVisible);
            Check(process.ExitCode == 0 && !connection.HasPendingRequests, "Owned connection received original RPC ID and both answer IDs");
        }
        finally { DisposeFixture(connection); }
    }

    private static void DisposeFixture(CodexAppServerConnection connection)
    {
        // Let the protocol reader finish its dispatcher continuations during shutdown.
        var disposal = connection.DisposeAsync().AsTask();
        Wait(() => disposal.IsCompleted);
        disposal.GetAwaiter().GetResult();
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Wait(Func<bool> done)
    {
        for (int i = 0; i < 400 && !done(); i++) { Pump(); Thread.Sleep(15); }
        if (!done()) throw new TimeoutException();
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }
}
