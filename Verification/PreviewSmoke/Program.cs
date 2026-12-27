using System.IO;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

class Program
{
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [STAThread] static int Main(string[] args)
    {
        if (args.Length > 0) return Child(args[0]);
        var children = new List<Process>();
        int exit = 1;
        try
        {
            var exe = Environment.ProcessPath!;
            foreach (var mode in new[] { "normal", "sensitive", "protected" })
                children.Add(Process.Start(new ProcessStartInfo(exe, mode) { UseShellExecute = false, CreateNoWindow = true })!);
            var app = new Application();
            var host = new Window { Title = "Synthetic destination", Width = 400, Height = 300, ShowActivated = false };
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                try
                {
                    var assembly = typeof(CodexControlCenter.App.MainWindow).Assembly;
                    var native = assembly.GetType("CodexControlCenter.App.PreviewWindowNative")!;
                    var flags = BindingFlags.Static | BindingFlags.NonPublic;
                    object? Call(string name, params object?[] values) => native.GetMethod(name, flags)!.Invoke(null, values);
                    var list = (IList)Call("FindTargets", exe)!;
                    var ids = list.Cast<object>().Select(item => (int)item.GetType().GetProperty("ProcessId")!.GetValue(item)!).ToArray();
                    Console.WriteLine($"eligible={string.Join(',', ids)} expected={children[0].Id} denied={children[1].Id},{children[2].Id}");
                    if (ids.Length != 1 || ids[0] != children[0].Id) throw new Exception("Window selection filter failed");
                    var target = list[0]!;
                    if (!(bool)Call("Matches", target)!) throw new Exception("Live identity was rejected");
                    var handle = (IntPtr)target.GetType().GetProperty("Handle")!.GetValue(target)!;
                    var register = new object?[] { new WindowInteropHelper(host).Handle, handle, IntPtr.Zero };
                    if ((int)Call("DwmRegisterThumbnail", register)! != 0) throw new Exception("DWM registration failed");
                    var thumb = (IntPtr)register[2]!;
                    if (!(bool)Call("SetBounds", thumb, 0, 0, 200, 150)!) throw new Exception("DWM update failed");
                    Call("DwmUnregisterThumbnail", thumb);
                    var paneType = assembly.GetType("CodexControlCenter.App.WindowPreviewPane")!;
                    var pane = (FrameworkElement)Activator.CreateInstance(paneType, BindingFlags.Instance | BindingFlags.NonPublic, null, [host], null)!;
                    host.Content = pane; host.UpdateLayout();
                    if (!pane.IsVisible) throw new Exception("Pane was not loaded");
                    var picker = (ComboBox)paneType.GetField("windows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pane)!;
                    picker.ItemsSource = list; picker.SelectedItem = target;
                    var start = paneType.GetMethod("StartPreview", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var field = paneType.GetField("thumbnail", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    start.Invoke(pane, null);
                    if ((IntPtr)field.GetValue(pane)! == IntPtr.Zero) throw new Exception("Pane did not start preview");
                    Thread.Sleep(30);
                    paneType.GetMethod("SampleProcess", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pane,null);
                    var metrics = (TextBlock)paneType.GetField("metrics", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pane)!;
                    if (!metrics.Text.Contains("Mean CPU") || metrics.Text.Contains("Synthetic preview")) throw new Exception("Expected scoped metrics without window title");
                    var members = BindingFlags.Instance | BindingFlags.NonPublic;
                    var interval = (ComboBox)paneType.GetField("interval",members)!.GetValue(pane)!;
                    var review = (Button)paneType.GetField("attach",members)!.GetValue(pane)!;
                    string? received = null;
                    Action<string> handler = value => received = value;
                    paneType.GetEvent("MetricsRequested",members)!.GetAddMethod(true)!.Invoke(pane,[handler]);
                    foreach (var seconds in new[]{0,1,2})
                    {
                        interval.SelectedIndex = seconds;
                        received = null;
                        review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (received != metrics.Text || !received.Contains("response latency unknown") || received.Contains("Synthetic preview"))
                            throw new Exception("Incorrect process report sent for review");
                    }
                    Console.WriteLine("PASS all three interval choices forward only displayed process metrics to review");
                    var currentReport = paneType.GetMethod("IsCurrentReport",members)!;
                    if (!(bool)currentReport.Invoke(pane,[metrics.Text])!) throw new Exception("Live metrics were rejected");
                    var staleReport = metrics.Text;
                    paneType.GetMethod("ClearTarget",BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pane,null);
                    if ((bool)currentReport.Invoke(pane,[staleReport])!) throw new Exception("Stale metrics remained attachable after reset");
                    if (review.IsEnabled) throw new Exception("Metrics action stayed enabled after reset");
                    if ((IntPtr)field.GetValue(pane)! != IntPtr.Zero || picker.Items.Count != 0 || metrics.Text.Length != 0) throw new Exception("Chat change kept prior target");
                    picker.ItemsSource = list; picker.SelectedItem = target;
                    start.Invoke(pane,null);
                    if ((IntPtr)field.GetValue(pane)! == IntPtr.Zero) throw new Exception("Explicit reselection failed");
                    host.WindowState = WindowState.Minimized;
                    if ((IntPtr)field.GetValue(pane)! != IntPtr.Zero) throw new Exception("Pane failed to stop preview when minimized");
                    host.WindowState = WindowState.Normal;
                    start.Invoke(pane, null);
                    if ((IntPtr)field.GetValue(pane)! == IntPtr.Zero) throw new Exception("Pane did not restart preview");
                    pane.Visibility = Visibility.Collapsed;
                    if ((IntPtr)field.GetValue(pane)! != IntPtr.Zero) throw new Exception("Pane failed to stop preview when hidden");
                    children[0].Kill(); children[0].WaitForExit();
                    if ((bool)Call("Matches", target)!) throw new Exception("Closed window still matched");
                    Console.WriteLine("PASS filtering, identity, DWM registration/update/unregister, session reset, minimize/hide stop preview, closed target");
                    var temp = Directory.CreateTempSubdirectory("vantage-browser-action-");
                    var browser = new Microsoft.Web.WebView2.Wpf.WebView2();
                    try
                    {
                        host.WindowState = WindowState.Normal;
                        host.Content = browser;
                        var environment = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(userDataFolder:temp.FullName);
                        await browser.EnsureCoreWebView2Async(environment);
                        var web = browser.CoreWebView2;
                        await web.ExecuteScriptAsync("document.body.innerHTML='<button id=ok>Go</button><input id=secret value=private><button class=duplicate>A</button><button class=duplicate>B</button>';window.clicked=0;document.querySelector('#ok').onclick=()=>window.clicked++");
                        var scriptType = assembly.GetType("CodexControlCenter.App.BrowserActionScript")!;
                        var inspect = scriptType.GetMethod("Inspect",flags)!;
                        var apply = scriptType.GetMethod("Apply",flags)!;
                        async Task<string?> Inspect(string selector) => System.Text.Json.JsonSerializer.Deserialize<string>(
                            await web.ExecuteScriptAsync((string)inspect.Invoke(null,[selector])!));
                        var description = await Inspect("#ok");
                        if (description is null || !description.Contains("Go")) throw new Exception("Reviewed target was not described");
                        if (await Inspect("#secret") is not null || await Inspect(".duplicate") is not null ||
                            await Inspect("not-a-valid-[") is not null) throw new Exception("Unsafe or ambiguous target was accepted");
                        await web.ExecuteScriptAsync("document.querySelector('#ok').innerText='Changed'");
                        var stale = await web.ExecuteScriptAsync((string)apply.Invoke(null,["#ok",description,"click"])!);
                        if (stale != "\"changed\"") throw new Exception("Changed target was clicked");
                        description = await Inspect("#ok");
                        var accepted = await web.ExecuteScriptAsync((string)apply.Invoke(null,["#ok",description,"click"])!);
                        if (accepted != "\"ok\"" || await web.ExecuteScriptAsync("window.clicked") != "1")
                            throw new Exception("Reviewed action did not execute exactly once");
                        Console.WriteLine("PASS approved browser actions reject stale, ambiguous and private input targets");
                    }
                    finally { browser.Dispose(); try { temp.Delete(true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
                    exit = 0;
                }
                catch (Exception e) { Console.WriteLine(e); }
                host.Close();
            };
            host.Loaded += (_, _) => timer.Start();
            app.Run(host);
        }
        finally { foreach (var child in children) { if (!child.HasExited) child.Kill(); child.Dispose(); } }
        return exit;
    }
    static int Child(string mode)
    {
        var app = new Application();
        var window = new Window { Title = mode == "sensitive" ? "Password synthetic fixture" : "Synthetic preview fixture", Width = 280, Height = 180, ShowActivated = false, Content = new Border { Background = Brushes.Green } };
        if (mode == "protected") window.SourceInitialized += (_, _) => SetWindowDisplayAffinity(new WindowInteropHelper(window).Handle, 0x11);
        app.Run(window); return 0;
    }
}
