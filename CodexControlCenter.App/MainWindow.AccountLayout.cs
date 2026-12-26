using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CodexControlCenter.Core;
using Forms = System.Windows.Forms;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private bool _arrangingAccounts;

    private async void ArrangeAccounts_Click(object sender, RoutedEventArgs e) => await ArrangeAccountsAsync();

    private async Task ArrangeAccountsAsync()
    {
        if (_arrangingAccounts) return;
        _arrangingAccounts = true;
        try
        {
            var current = new WindowInteropHelper(this).Handle;
            var area = Forms.Screen.FromHandle(current).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            if (area.Width / 2 < MinWidth * dpi.DpiScaleX || area.Height < MinHeight * dpi.DpiScaleY)
            {
                _viewModel.ReportStatus("This display is too small to fit both account windows side by side.");
                return;
            }
            var other = FindOtherAccountWindow();
            if (other == 0)
            {
                OpenOtherAccount();
                var timeout = Stopwatch.StartNew();
                while (other == 0 && timeout.Elapsed < TimeSpan.FromSeconds(5))
                {
                    await Task.Delay(150);
                    other = FindOtherAccountWindow();
                }
            }
            if (other == 0) { _viewModel.ReportStatus("Could not find the other account window."); return; }

            if (_beforeFullscreen is not null) ToggleFullscreen();
            WindowState = WindowState.Normal;
            // The restore and resize requests are posted to the other window's thread in order.
            if (!ShowWindowAsync(other, RestoreWindowCommand))
            {
                _viewModel.ReportStatus("Windows could not restore the other account window.");
                return;
            }
            var left = CodexPaths.IsSecondaryProfile ? other : current;
            var right = CodexPaths.IsSecondaryProfile ? current : other;
            var half = area.Width / 2;
            if (!SetWindowPos(left, 0, area.Left, area.Top, half, area.Height, PlacementFlags) ||
                !SetWindowPos(right, 0, area.Left + half, area.Top, area.Width - half, area.Height, PlacementFlags))
                _viewModel.ReportStatus("Windows could not arrange both account windows.");
        }
        finally { _arrangingAccounts = false; }
    }

    private static nint FindOtherAccountWindow()
    {
        var title = CodexPaths.IsSecondaryProfile ? "Vantage · Account 1" : "Vantage · Account 2";
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName(current.ProcessName);
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.Id != current.Id && process.SessionId == current.SessionId && process.MainWindowTitle == title &&
                        string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                        return process.MainWindowHandle;
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
            return 0;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private const int RestoreWindowCommand = 9;
    private const uint PlacementFlags = 0x0004 | 0x0010 | 0x4000; // No Z-order change, no activation, and asynchronous across threads.

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
