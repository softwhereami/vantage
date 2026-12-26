using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed class ResourceInventoryPane : UserControl
{
    private sealed record Resource(string Name, string Location, string Description, string Policies)
    {
        public override string ToString() => Name;
    }

    private sealed record PolicyChoice(ResourcePolicy Policy, string Label);

    private sealed record SessionRow(SessionResource Resource)
    {
        public string Label => $"{Resource.Name} · {ResourceKind(Resource)}";
    }

    private static readonly PolicyChoice[] PolicyChoices =
    [
        new(ResourcePolicy.WhenNeeded, "When needed"),
        new(ResourcePolicy.Always, "Always"),
        new(ResourcePolicy.Once, "Once"),
        new(ResourcePolicy.Off, "Off")
    ];

    private readonly TextBlock sessionTitle = InspectorUi.Label("No session selected", 16);
    private readonly TextBlock catalogStatus = InspectorUi.Label("Select a session to load its skills and plugins.", 12, true);
    private readonly Button loadCatalog = new() { Content = "Load session skills/plugins", IsEnabled = false };
    private readonly Button reconnect = new() { Content = "Reconnect to apply skill changes", IsEnabled = false };
    private readonly ListBox sessionList = new() { DisplayMemberPath = nameof(SessionRow.Label) };
    private readonly StackPanel sessionDetails = new() { Margin = new Thickness(10, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock resourceName = InspectorUi.Label("", 15);
    private readonly TextBlock resourceAvailability = InspectorUi.Label("", 12, true);
    private readonly TextBlock resourceTarget = InspectorUi.Label("", 12, true);
    private readonly ComboBox policyPicker = new()
    {
        ItemsSource = PolicyChoices,
        DisplayMemberPath = nameof(PolicyChoice.Label),
        MaxWidth = 184,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock policyEffect = InspectorUi.Label("", 12, true);
    private SessionRow[] sessionRows = [];
    private string? boundTitle;
    private Func<SessionResource, ResourcePolicy>? sessionPolicy;
    private bool bindingSession;

    public event Action? SessionCatalogRequested;
    public event Action<SessionResource, ResourcePolicy>? PolicyChanged;
    public event Action? ReconnectRequested;

    private readonly TextBox search = new();
    private readonly ListBox list = new();
    private readonly StackPanel details = new();
    private readonly TextBlock status = InspectorUi.Label("Loading installed resources…", 12, true);
    private readonly Button scan = new() { Content = "↻", FontSize = 16, Padding = new Thickness(9, 1, 9, 1), ToolTip = "Refresh resources now" };
    private Resource[] resources = [];
    private bool scanning;

    public ResourceInventoryPane()
    {
        Background = InspectorUi.Background;
        Foreground = InspectorUi.Text;
        var root = new DockPanel { Margin = new Thickness(10) };
        Content = root;
        var title = InspectorUi.Label("Resources", 18);
        DockPanel.SetDock(title, Dock.Top);
        root.Children.Add(title);
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Session", Content = BuildSession() });
        tabs.Items.Add(new TabItem { Header = "Local inventory", Content = BuildInventory() });
        tabs.SelectedIndex = 0;
        root.Children.Add(tabs);
    }

    private DockPanel BuildInventory()
    {
        var root = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        InspectorUi.Apply(scan);
        AutomationProperties.SetName(scan, "Refresh resources now");
        scan.Click += (_, _) => RefreshInventory();
        var refresh = new DockPanel();
        DockPanel.SetDock(scan, Dock.Right);
        refresh.Children.Add(scan);
        refresh.Children.Add(status);
        header.Children.Add(refresh);
        InspectorUi.Apply(search);
        search.Margin = new Thickness(0, 8, 0, 8);
        search.ToolTip = "Search installed resources";
        AutomationProperties.SetName(search, "Search installed resources");
        search.TextChanged += (_, _) => Filter();
        header.Children.Add(search);
        InspectorUi.Apply(list);
        list.MaxHeight = 260;
        list.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(list, Dock.Top);
        root.Children.Add(list);
        list.SelectionChanged += (_, _) => ShowDetails();
        root.Children.Add(new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        return root;
    }

    private DockPanel BuildSession()
    {
        var root = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(sessionTitle);
        var actions = new WrapPanel();
        foreach (var button in new[] { loadCatalog, reconnect })
        {
            InspectorUi.Apply(button);
            button.Margin = new Thickness(0, 0, 6, 4);
            actions.Children.Add(button);
        }
        loadCatalog.Click += (_, _) =>
        {
            if (SessionCatalogRequested is not { } request) return;
            catalogStatus.Text = "Waiting for the session catalog…";
            request();
        };
        reconnect.Click += (_, _) => ReconnectRequested?.Invoke();
        header.Children.Add(actions);
        AutomationProperties.SetLiveSetting(catalogStatus, AutomationLiveSetting.Polite);
        header.Children.Add(catalogStatus);

        InspectorUi.Apply(sessionList);
        AutomationProperties.SetName(sessionList, "Session skills and plugins");
        sessionList.SelectionChanged += (_, _) => { if (!bindingSession) ShowSessionResource(); };

        InspectorUi.Apply(policyPicker);
        AutomationProperties.SetName(policyPicker, "Session resource policy");
        policyPicker.SelectionChanged += (_, _) =>
        {
            if (bindingSession || policyPicker.SelectedItem is not PolicyChoice choice ||
                sessionList.SelectedItem is not SessionRow row) return;
            ShowPolicyEffect(row.Resource, choice.Policy);
            PolicyChanged?.Invoke(row.Resource, choice.Policy);
        };
        var label = new Label { Content = "_Policy", Target = policyPicker, Padding = new Thickness(0, 6, 0, 3) };
        sessionDetails.Children.Add(resourceName);
        sessionDetails.Children.Add(label);
        sessionDetails.Children.Add(policyPicker);
        sessionDetails.Children.Add(policyEffect);
        sessionDetails.Children.Add(resourceAvailability);
        sessionDetails.Children.Add(resourceTarget);
        var editor = new Grid();
        editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        editor.Children.Add(sessionList);
        var selectedResource = new ScrollViewer { Content = sessionDetails, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(selectedResource, 1);
        editor.Children.Add(selectedResource);
        root.Children.Add(editor);
        return root;
    }

    public void BindSession(string? title, IReadOnlyList<SessionResource> resources, Func<SessionResource, ResourcePolicy> policy)
    {
        var previousResource = title == boundTitle ? (sessionList.SelectedItem as SessionRow)?.Resource : null;
        boundTitle = title;
        sessionPolicy = policy;
        bool active = !string.IsNullOrWhiteSpace(title);
        sessionTitle.Text = active ? title : "No session selected";
        var rows = active
            ? resources.OrderBy(resource => resource.Kind).ThenBy(resource => resource.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(resource => resource.Id, StringComparer.Ordinal).Select(resource => new SessionRow(resource)).ToArray()
            : [];
        loadCatalog.IsEnabled = active;
        int skills = rows.Count(row => IsSkill(row.Resource));
        reconnect.IsEnabled = active && skills > 0;
        catalogStatus.Text = !active ? "Select a session to load its skills and plugins."
            : rows.Length == 0 ? "No skills or plugins reported yet. Load the session catalog to check."
            : $"{skills} skills · {rows.Length - skills} plugins reported by this session.";
        bindingSession = true;
        try
        {
            if (!sessionRows.SequenceEqual(rows))
            {
                sessionRows = rows;
                sessionList.ItemsSource = rows;
                sessionList.SelectedItem = sessionRows.FirstOrDefault(row =>
                    row.Resource.Kind == previousResource?.Kind && row.Resource.Id == previousResource?.Id);
            }
            if (sessionList.SelectedItem is null || previousResource is null) sessionList.SelectedIndex = rows.Length > 0 ? 0 : -1;
        }
        finally { bindingSession = false; }
        sessionList.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSessionResource();
    }

    private void ShowSessionResource()
    {
        if (sessionList.SelectedItem is not SessionRow row || sessionPolicy is null)
        {
            sessionDetails.Visibility = Visibility.Collapsed;
            return;
        }

        sessionDetails.Visibility = Visibility.Visible;
        resourceName.Text = row.Resource.Name;
        resourceAvailability.Text = row.Resource.Enabled ? "Enabled in the session catalog." : "Disabled in the session catalog.";
        resourceTarget.Text = row.Resource.Target;
        resourceTarget.Visibility = string.IsNullOrWhiteSpace(row.Resource.Target) ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(policyPicker, $"Session policy for {row.Resource.Name}");
        var selectedPolicy = sessionPolicy(row.Resource);
        var choice = PolicyChoices.FirstOrDefault(choice => choice.Policy == selectedPolicy) ?? PolicyChoices[0];
        bindingSession = true;
        try { policyPicker.SelectedItem = choice; }
        finally { bindingSession = false; }
        ShowPolicyEffect(row.Resource, choice.Policy);
    }

    private void ShowPolicyEffect(SessionResource resource, ResourcePolicy policy) =>
        policyEffect.Text = (policy switch
        {
            ResourcePolicy.Always => "Adds this resource to each outgoing turn.",
            ResourcePolicy.Once => "Adds this resource to the next outgoing turn.",
            ResourcePolicy.Off when IsSkill(resource) => "Skill availability changes on reconnect.",
            ResourcePolicy.Off => "Plugin Off applies on the next send.",
            _ => "Default. Codex decides when to use this resource."
        }) + (!resource.Enabled && policy is ResourcePolicy.Always or ResourcePolicy.Once
            ? " Codex must report the resource as enabled first."
            : "");

    private static bool IsSkill(SessionResource resource) => resource.Kind == "skill";
    private static string ResourceKind(SessionResource resource) => IsSkill(resource) ? "Skill" : "Plugin";

    public async void RefreshInventory()
    {
        if (scanning) return;
        scanning = true;
        scan.IsEnabled = false;
        status.Text = "Scanning local directories…";
        try
        {
            var result = await Task.Run(Scan);
            resources = result.Resources;
            status.Text = $"{resources.Length} resources · local skills and profile policies" +
                (result.Warnings > 0 ? $" · {result.Warnings} directories or files unreadable" : "");
            Filter();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            status.Text = "Scan failed: " + ex.Message;
        }
        finally { scanning = false; scan.IsEnabled = true; }
    }

    private static (Resource[] Resources, int Warnings) Scan()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[] { Path.Combine(CodexPaths.Home, "skills"), Path.Combine(home, ".agents", "skills") };
        var found = new List<Resource>();
        int warnings = 0, visited = 0;
        var pending = new Stack<(string Path, int Depth)>();
        foreach (var root in roots) if (Directory.Exists(root)) pending.Push((root, 0));
        while (pending.Count > 0 && visited++ < 10000)
        {
            var (dir, depth) = pending.Pop();
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                var file = Path.Combine(dir, "SKILL.md");
                if (File.Exists(file))
                {
                    using var reader = File.OpenText(file);
                    string name = Path.GetFileName(dir), description = "";
                    if (reader.ReadLine()?.Trim() == "---")
                    {
                        for (int i = 0; i < 80 && reader.ReadLine() is string line; i++)
                        {
                            if (line.Trim() == "---") break;
                            if (line.StartsWith("name:", StringComparison.Ordinal)) name = line[5..].Trim().Trim('\'', '"');
                            if (line.StartsWith("description:", StringComparison.Ordinal)) description = line[12..].Trim().Trim('\'', '"');
                        }
                    }
                    found.Add(new Resource(name, file, description, ""));
                    continue;
                }
                if (depth < 8)
                    foreach (var child in Directory.EnumerateDirectories(dir)) pending.Push((child, depth + 1));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warnings++; }
        }
        if (pending.Count > 0) warnings++;
        var store = new AgentProfileStore(AgentProfileStore.DefaultPath);
        var profiles = store.Load();
        if (store.LoadError != null) warnings++;
        var policies = profiles.SelectMany(p => p.Resources.Select(r => (Profile: p.Name, Name: r.Key, Policy: r.Value)))
            .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in policies)
        {
            var policy = string.Join("\n", group.Select(r => $"{r.Profile}: {r.Policy}"));
            var matches = found.Where(r => string.Equals(r.Name, group.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0) found.Add(new Resource(group.Key, "", "", policy));
            else foreach (var match in matches)
                found[found.IndexOf(match)] = match with { Policies = policy };
        }
        return (found.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Location).ToArray(), warnings);
    }

    private void Filter()
    {
        var query = search.Text.Trim();
        var previous = list.SelectedItem as Resource;
        list.ItemsSource = resources.Where(r => (r.Name + " " + r.Location + " " + r.Description)
            .Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (list.Items.Count > 0)
            list.SelectedItem = list.Items.OfType<Resource>().FirstOrDefault(resource =>
                resource.Name == previous?.Name && resource.Location == previous?.Location) ?? list.Items[0];
        else ShowDetails();
    }

    private void ShowDetails()
    {
        details.Children.Clear();
        if (list.SelectedItem is not Resource r)
        {
            details.Children.Add(InspectorUi.Label("No matching resource selected.", 13, true));
            return;
        }
        details.Children.Add(InspectorUi.Label(r.Name, 15));
        details.Children.Add(InspectorUi.Label(r.Location.Length > 0 ? "Installed · skill" : "Configured policy · installation unverified"));
        if (r.Location.Length > 0) details.Children.Add(InspectorUi.Label(r.Location, 12, true));
        if (r.Description.Length > 0) details.Children.Add(InspectorUi.Label(r.Description));
        details.Children.Add(InspectorUi.Label("Profile policies", 14));
        details.Children.Add(InspectorUi.Label(r.Policies.Length > 0 ? r.Policies : "No matching profile policy", 12, true));
        details.Children.Add(InspectorUi.Label("Enabled, running, agent availability, context load and overhead: unknown.", 12, true));
        details.Children.Add(InspectorUi.Label("Edit policies in Agent Profiles.", 12, true));
    }
}
