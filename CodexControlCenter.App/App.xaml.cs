using System;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using CodexControlCenter.Core;
using Forms = System.Windows.Forms;

namespace CodexControlCenter.App;

public partial class App : Application
{
    private Forms.NotifyIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private Mutex? instanceGuard;
    private EventWaitHandle? restoreSignal;
    private RegisteredWaitHandle? restoreWait;
    public Func<bool>? ShutdownGuard { get; set; }
    public Func<Task>? BeforeExitAsync { get; set; }
    private bool exiting;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrash(e.ExceptionObject as Exception);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--account-2", StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                // A direct --account-2 launch starts the isolated process before any
                // UI, terminals or Codex sessions are created.
                if(!CodexPaths.UseSecondaryProfile())
                {
                    var info=new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false};
                    CodexPaths.ConfigureOtherAccount(info);
                    if(e.Args.Contains("--start-minimized"))info.ArgumentList.Add("--start-minimized");
                    using var child=System.Diagnostics.Process.Start(info);
                    Shutdown();
                    return;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                MessageBox.Show("Could not open Account 2. " + error.Message, "Vantage");
                Shutdown();
                return;
            }
        }
        Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "FF080D10", EnvironmentVariableTarget.Process);
        using var user = WindowsIdentity.GetCurrent();
        var instanceName = $@"Local\CodexControlCenter.Workspace.{user.User?.Value}.{(CodexPaths.IsSecondaryProfile ? 2 : 1)}";
        restoreSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Restore");
        instanceGuard = new Mutex(true, instanceName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            restoreSignal.Set();
            Shutdown();
            return;
        }
        var window = new MainWindow();
        window.Title = $"Vantage · {CodexPaths.ProfileName}";
        MainWindow = window;
        restoreWait = ThreadPool.RegisterWaitForSingleObject(restoreSignal,
            (_, _) => Dispatcher.BeginInvoke(RestoreWindow), null, Timeout.Infinite, executeOnlyOnce: false);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Restore", null, (_, _) => Dispatcher.Invoke(RestoreWindow));
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(RequestExit));
        tray = new Forms.NotifyIcon
        {
            Icon = trayIcon = LoadTrayIcon(),
            Text = $"Vantage · {CodexPaths.ProfileName}",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.BalloonTipClicked += (_, _) => Dispatcher.Invoke(RestoreWindow);
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreWindow);
        window.Closing += (_, args) =>
        {
            if (!exiting)
            {
                args.Cancel = true;
                window.Hide();
            }
        };
        if (!Array.Exists(e.Args, a => string.Equals(a, "--start-minimized", StringComparison.OrdinalIgnoreCase)))
            window.Show();
    }

    public void RestoreWindow()
    {
        if (MainWindow is not { } window) return;
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    public async void RequestExit()
    {
        if (exiting) return;
        RestoreWindow();
        if (ShutdownGuard?.Invoke() == false) return;
        exiting = true;
        try
        {
            if (BeforeExitAsync is not null) await BeforeExitAsync();
        }
        finally { Shutdown(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        tray?.Dispose();
        trayIcon?.Dispose();
        restoreWait?.Unregister(null);
        restoreSignal?.Dispose();
        instanceGuard?.Dispose();
        base.OnExit(e);
    }

    internal void ShowSystemAlert(string category)
    {
        if (tray is not { Visible:true } || exiting) return;
        tray.ShowBalloonTip(5000, $"Vantage · {CodexPaths.ProfileName}",
            $"{category} · Open Alerts in Vantage to review.", Forms.ToolTipIcon.Info);
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        using var stream = GetResourceStream(new Uri("Assets/Workbench.ico", UriKind.Relative)).Stream;
        var size = Forms.SystemInformation.SmallIconSize;
        using var icon = new System.Drawing.Icon(stream, size.Width, size.Height);
        return (System.Drawing.Icon)icon.Clone();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrash(e.Exception);
    }

    private static void WriteCrash(Exception? exception)
    {
        try
        {
            Directory.CreateDirectory(CodexPaths.AppData);
            File.WriteAllText(Path.Combine(CodexPaths.AppData, "startup-error.log"),
                exception?.ToString() ?? "Unknown startup error");
        }
        catch { }
    }
}
