using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using CodexControlCenter.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed class LivePage
    {
        public WebView2 View { get; set; } = new();
        public bool Failed;
        public string Label { get; set; } = "New tab";
        public int Requests, Errors, ConsoleErrors;
        public override string ToString() => Label;
    }

    private FrameworkElement CreateVirtualMachineWorkspace() => new TabControl
    {
        Items = { new TabItem { Header = "Local window / VM client", Content = CreateWindowPreview() },
                  new TabItem { Header = "Cloud desktop", Content = CreateCloudFallback() } }
    };

    private FrameworkElement CreateBrowserWorkspace(string? fixtureRoot = null)
    {
        var tabs = new TabControl();
        var manual = new TabItem { Header = "LIVE  /  MANUAL" };
        var fallback = new TabItem { Header = "Firefox MCP  /  snapshots" };
        tabs.Items.Add(manual); tabs.Items.Add(fallback);
        tabs.SelectionChanged += (_,e) => { if (e.Source == tabs && fallback.IsSelected) fallback.Content ??= CreateFirefoxWorkspace(); };
        var panel = new DockPanel { Margin = new Thickness(8) };
        manual.Content = panel;
        var title = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,5) };
        title.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
        var strip = new WrapPanel();
        var bar = new DockPanel { Margin = new Thickness(0,5,0,5) };
        var address = new TextBox { MaxLength = 2048, ToolTip = "HTTP or HTTPS. Dedicated chat profile." };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,4,0,0) };
        var list = new ComboBox { Width = 142 };
        var host = new ContentControl { ClipToBounds = true, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var viewport = new ComboBox { ItemsSource = new[] { "Fit", "390", "768", "1280" }, SelectedIndex = 0, Width = 78 };
        AutomationProperties.SetName(address,"Web address");
        AutomationProperties.SetName(list,"Browser tabs");
        AutomationProperties.SetName(viewport,"Viewport width");
        foreach (var top in new FrameworkElement[] { title,strip,bar }) { DockPanel.SetDock(top,Dock.Top); panel.Children.Add(top); }
        DockPanel.SetDock(status,Dock.Bottom); panel.Children.Add(status); panel.Children.Add(host);
        var sessions = new Dictionary<string,List<LivePage>>();
        var active = new Dictionary<string,LivePage>();
        string? owner = null;
        LivePage? Current() => owner is not null && _viewModel.SelectedSession?.Id == owner ? active.GetValueOrDefault(owner) : null;
        void Counts(LivePage page)
        {
            if (page == Current() && panel.IsVisible)
                status.Text = $"Manual control  ·  responses {page.Requests}  ·  HTTP errors {page.Errors}  ·  console errors {page.ConsoleErrors}";
        }
        async Task SelectPage(LivePage page)
        {
            if (owner is not { } id || !sessions[id].Contains(page)) return;
            active[id] = page;
            host.Content = page.View; Counts(page);
            var view = page.View;
            address.Text = view.Source?.ToString() ?? "";
            if (view.CoreWebView2 is not null || page.Label == "Initializing…") return;
            page.Label = "Initializing…";
            try
            {
                var profile = Path.Combine(fixtureRoot ?? CodexPaths.AppData,"BrowserProfiles",Guid.Parse(id).ToString("N"));
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder:profile,
                    options:new CoreWebView2EnvironmentOptions { ExclusiveUserDataFolderAccess = true });
                if (!sessions[id].Contains(page)) return;
                await view.EnsureCoreWebView2Async(env);
                HardwarePanel.TrackWebView(view);
                var web = view.CoreWebView2 ?? throw new InvalidOperationException();
                web.Settings.AreHostObjectsAllowed = false;
                web.Settings.IsWebMessageEnabled = false;
                web.Settings.IsPasswordAutosaveEnabled = false;
                web.Settings.IsGeneralAutofillEnabled = false;
                web.Settings.AreDefaultScriptDialogsEnabled = false;
                web.Settings.AreDevToolsEnabled = false;
                web.ScriptDialogOpening += (_,_) => { };
                web.PermissionRequested += (_,e) => { e.State = CoreWebView2PermissionState.Deny; e.SavesInProfile = false; };
                web.NewWindowRequested += (_,e) => e.Handled = true;
                web.DownloadStarting += (_,e) => e.Cancel = true;
                web.LaunchingExternalUriScheme += (_,e) => e.Cancel = true;
                web.NavigationStarting += (sender,e) =>
                {
                    if (!TryBrowserAddress(e.Uri,out _)) e.Cancel = true;
                    page.Requests = page.Errors = page.ConsoleErrors = 0;
                };
                web.NavigationCompleted += (_,e) =>
                {
                    if (Current() != page) return;
                    address.Text = web.Source;
                    page.Label = Uri.TryCreate(web.Source,UriKind.Absolute,out var target) ? target.Host : "New tab";
                    list.Items.Refresh();
                    if (!e.IsSuccess) status.Text = $"Navigation failed · {e.WebErrorStatus}";
                    else Counts(page);
                };
                web.WebResourceResponseReceived += (_,e) =>
                {
                    page.Requests++; if (e.Response.StatusCode >= 400) page.Errors++;
                    if (page.Requests <= 10 || page.Requests % 10 == 0 || e.Response.StatusCode >= 400) Counts(page);
                };
                web.ProcessFailed += (_,e) =>
                {
                    if (page.View != view) return;
                    if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or
                        CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                    {
                        page.Failed = true;
                        if (page == Current()) status.Text = "Browser process stopped or is unresponsive. Choose Recover tab to restart it.";
                    }
                };
                page.Label = "New tab";
                if (Current() == page) { list.Items.Refresh(); Counts(page); }
                var receiver = web.GetDevToolsProtocolEventReceiver("Runtime.consoleAPICalled");
                receiver.DevToolsProtocolEventReceived += (_,e) =>
                {
                    using var json = JsonDocument.Parse(e.ParameterObjectAsJson);
                    if (json.RootElement.TryGetProperty("type",out var type) && type.GetString() == "error")
                    { page.ConsoleErrors++; Counts(page); }
                };
                await web.CallDevToolsProtocolMethodAsync("Runtime.enable","{}");
            }
            catch (Exception)
            {
                page.Label = "Unavailable";
                if (Current() == page) status.Text = "Browser or diagnostics unavailable. Retry with a new tab or choose Firefox MCP.";
            }
        }
        void AddTab()
        {
            if (owner is not { } id) return;
            if (sessions.Values.Sum(x => x.Count) >= 12) { status.Text = "Close a tab first. Twelve live tabs are open."; return; }
            var page = new LivePage(); sessions[id].Add(page);
            list.ItemsSource = sessions[id].ToArray(); list.SelectedItem = page;
        }
        void Bind()
        {
            var session = _viewModel.SelectedSession;
            if (owner is not null && session?.Id == owner && host.Content is not null) return;
            owner = null; host.Content = null; list.ItemsSource = null; address.Clear(); status.Text = "";
            title.Text = "Open a local chat to browse.";
            if (!panel.IsVisible || session is null || !Guid.TryParse(session.Id,out _) || session.IsSubagent) return;
            owner = session.Id;
            title.Text = $"{CodexPaths.ProfileName}  /  {session.Name} · manual only · popups, permissions and downloads blocked";
            if (!sessions.TryGetValue(owner,out var pages)) sessions[owner] = pages = [];
            if (pages.Count == 0) AddTab();
            else { list.ItemsSource = pages.ToArray(); list.SelectedItem = active.GetValueOrDefault(owner) ?? pages[0]; }
        }
        list.SelectionChanged += async (_,_) => { if (list.SelectedItem is LivePage page) await SelectPage(page); };
        panel.IsVisibleChanged += (_,_) => { if (panel.IsVisible) Bind(); };
        _viewModel.PropertyChanged += (_,e) => { if (e.PropertyName == nameof(MainViewModel.SelectedSession)) Bind(); };
        Closed += (_,_) => { owner = null; foreach (var page in sessions.Values.SelectMany(p => p)) page.View.Dispose(); };
        void Navigate()
        {
            if (Current()?.View.CoreWebView2 is not { } web) return;
            var input = address.Text.Trim();
            if (!input.Contains("://")) input = "https://" + input;
            if (!TryBrowserAddress(input,out var uri)) { status.Text = "Enter a valid HTTP or HTTPS address."; return; }
            try { web.Navigate(uri.AbsoluteUri); } catch { status.Text = "Navigation unavailable. Open a new tab."; }
        }
        Button Key(string label, Action action)
        {
            var b = new Button { Content = label, Margin = new Thickness(2,0,2,0) };
            b.Click += (_,_) => { try { action(); } catch { status.Text = "Browser action unavailable."; } };
            return b;
        }
        strip.Children.Add(list); strip.Children.Add(Key("+",AddTab));
        strip.Children.Add(Key("Close", () =>
        {
            if (Current() is not { } page || owner is not { } id) return;
            host.Content = null; sessions[id].Remove(page); active.Remove(id); page.View.Dispose();
            list.ItemsSource = sessions[id].ToArray(); address.Clear(); status.Text = "Open a new tab to browse.";
            if (sessions[id].Count > 0) list.SelectedIndex = 0;
        }));
        var recover = Key("Recover tab", () => { });
        recover.ToolTip = "Recreate the selected failed tab in its existing chat profile.";
        recover.Click += async (_,_) =>
        {
            if (Current() is not { } page || owner is not { } id || page.Label == "Initializing…") return;
            var prior = page.View;
            var target = address.Text.Trim();
            host.Content = null;
            page.View = new WebView2();
            page.Label = "New tab";
            page.Failed = false;
            try { prior.Dispose(); }
            catch (Exception) { status.Text = "Browser recovery is unavailable. Close and reopen this tab."; return; }
            await SelectPage(page);
            if (owner != id || Current() != page || !panel.IsVisible) return;
            if (TryBrowserAddress(target,out var uri) && page.View.CoreWebView2 is { } replacement)
            {
                try { replacement.Navigate(uri.AbsoluteUri); }
                catch (Exception) { status.Text = "Tab recreated. Enter an address to browse."; }
            }
            else status.Text = page.View.CoreWebView2 is null ? "Recovery unavailable. Try a new tab." : "Tab recreated. Enter an address to browse.";
        };
        strip.Children.Add(recover);
        strip.Children.Add(viewport);
        viewport.SelectionChanged += (_,_) => host.Width = int.TryParse(viewport.SelectedItem as string,out var width) ? width : double.NaN;
        var shot = Key("Capture", () => { });
        shot.ToolTip = "Attach visible page to the selected draft. Review private content first.";
        shot.Click += async (_,_) =>
        {
            if (Current() is not { } page || page.View.CoreWebView2 is not { } web || owner is not { } id ||
                !Confirm("Save the current page image in this chat draft? Check for personal or secret information first.")) return;
            try
            {
                using var data = new MemoryStream();
                await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,data);
                if (Current() != page || !panel.IsVisible) return;
                data.Position = 0;
                var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = data; image.EndInit(); image.Freeze();
                if (SaveComposerImage(id,"Browser capture",image)) status.Text = "Image in draft. Select its thumbnail to annotate.";
            }
            catch { status.Text = "Page capture unavailable."; }
        };
        strip.Children.Add(shot);
        var inspect = Key("Pick element", () => { });
        inspect.Click += async (_,_) =>
        {
            if (Current() is not { } page || page.View.CoreWebView2 is not { } web) return;
            try
            {
                const string pick = """
                    (()=>{window.__vantagePick=null;document.addEventListener('click',e=>{
                      e.preventDefault();e.stopImmediatePropagation();const a=e.target;
                      if(!(a instanceof Element)||a.closest('input,textarea,[contenteditable],select'))return;
                      const r=a.getBoundingClientRect();let p=[],n=a;
                      while(n && p.length<6){p.unshift(n.localName+':nth-child('+(Array.from(n.parentNode?.children||[]).indexOf(n)+1)+')');n=n.parentElement}
                      window.__vantagePick=[p.join(' > '),...[r.x,r.y,r.width,r.height].map(Math.round)].join(' ');
                    },{once:true,capture:true});})()
                    """;
                await web.ExecuteScriptAsync(pick);
                if (Current() == page) status.Text = "Click a non-input element, then choose Review pick.";
            }
            catch { status.Text = "Element selection unavailable."; }
        };
        strip.Children.Add(inspect);
        var review = Key("Review pick", () => { });
        review.Click += async (_,_) =>
        {
            if (Current() is not { } page || page.View.CoreWebView2 is not { } web) return;
            try
            {
                var value = JsonSerializer.Deserialize<string>(await web.ExecuteScriptAsync("window.__vantagePick"));
                if (Current() != page || !panel.IsVisible) return;
                if (value is null || value.Length > 400 || !System.Text.RegularExpressions.Regex.IsMatch(value,
                    @"\A[a-z0-9-]+:nth-child\(\d+\)( > [a-z0-9-]+:nth-child\(\d+\)){0,5}( -?\d+){4}\z"))
                { status.Text = "Pick a supported element first."; return; }
                if (Confirm($"Attach this page-supplied selector and x/y/width/height to the draft?\n{value}") && Current() == page)
                    AttachExcerpt("Browser element",value,"Untrusted page selection · CSS pixels");
            }
            catch { status.Text = "Element selection unavailable."; }
        };
        strip.Children.Add(review);
        var proposed = Key("Review page action…", () => { });
        proposed.ToolTip = "Review a proposed click or scroll before running it in this tab.";
        proposed.Click += async (_,_) =>
        {
            if (Current() is not { } page || page.View.CoreWebView2 is not { } web || owner is not { } id ||
                !TryBrowserAddress(web.Source,out var original)) { status.Text = "Open an HTTP page first."; return; }
            var selector = new TextBox { MaxLength=400,Margin=new Thickness(0,5,0,5) };
            AutomationProperties.SetName(selector,"CSS selector for the page action");
            var choice = new ComboBox { ItemsSource=new[] { "Scroll into view", "Click" },SelectedIndex=0 };
            AutomationProperties.SetName(choice,"Proposed page action");
            var form = new StackPanel { Children = {
                new TextBlock { Text="Paste a CSS selector from the agent. Page content is untrusted. Clicking can change data on the website.",TextWrapping=TextWrapping.Wrap },
                selector,choice } };
            if (LocalDialog("Review page action","Inspect target",form).ShowDialog()!=true) return;
            if (Current()!=page || owner!=id || !panel.IsVisible || web.Source!=original.AbsoluteUri) return;
            try
            {
                string? description = JsonSerializer.Deserialize<string>(await web.ExecuteScriptAsync(
                    BrowserActionScript.Inspect(selector.Text.Trim())));
                if (Current()!=page || owner!=id || !panel.IsVisible || web.Source!=original.AbsoluteUri) return;
                if (string.IsNullOrEmpty(description)) { status.Text="No unique, visible non-input target found."; return; }
                var action = choice.SelectedIndex==1 ? "click" : "scroll";
                if (!Confirm($"On {original.Host}, {action} this page-supplied target?\n\n{description}")) return;
                if (Current()!=page || owner!=id || !panel.IsVisible || web.Source!=original.AbsoluteUri) return;
                var applied=JsonSerializer.Deserialize<string>(await web.ExecuteScriptAsync(
                    BrowserActionScript.Apply(selector.Text.Trim(),description,action)));
                if (Current()==page) status.Text=applied=="ok" ? "Reviewed action completed." : "Page changed. Inspect the target again.";
            }
            catch (Exception) { if (Current()==page) status.Text="Page action unavailable."; }
        };
        strip.Children.Add(proposed);
        foreach (var b in new[] { Key("Back",()=> { if (Current()?.View is { CanGoBack:true } view) view.GoBack(); }),
            Key("Forward",()=> { if (Current()?.View is { CanGoForward:true } view) view.GoForward(); }),
            Key("Reload",()=>Current()?.View.Reload()) }) bar.Children.Add(b);
        var go = Key("Go",Navigate); DockPanel.SetDock(go,Dock.Right); bar.Children.Add(go); bar.Children.Add(address);
        address.KeyDown += (_,e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; Navigate(); } };
        return tabs;
    }
}
