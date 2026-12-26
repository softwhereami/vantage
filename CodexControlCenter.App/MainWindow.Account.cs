using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private CancellationTokenSource? _chatGptSignIn;
    private Task? _chatGptSignInTask;

    private void AccountMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        var account = new MenuItem { IsEnabled = false, DataContext = _viewModel };
        account.SetBinding(HeaderedItemsControl.HeaderProperty, new Binding(nameof(MainViewModel.ChatGptAccountLabel)));
        menu.Items.Add(account);
        if (_chatGptSignIn is { } ongoing) Add("Cancel sign-in", () => { ongoing.Cancel(); return Task.CompletedTask; });
        else
        {
            Add("Check saved sign-in", () => _viewModel.CheckSavedAccountAsync(reportStatus: true));
            Add("Sign in with ChatGPT…", () => SignInAsync(useDeviceCode: false));
            Add("Sign in with a device code…", () => SignInAsync(useDeviceCode: true));
        }
        menu.Items.Add(new Separator());
        Add(CodexPaths.IsSecondaryProfile ? "Switch to Account 1 window" : "Open Account 2 window", () =>
        {
            OpenOtherAccount();
            return Task.CompletedTask;
        });
        menu.IsOpen = true;
        _ = _viewModel.CheckSavedAccountAsync();

        void Add(string title, Func<Task> action)
        {
            var item = new MenuItem { Header = title };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
    }

    private void OpenOtherAccount()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) return;
        try
        {
            var info = new ProcessStartInfo(executable) { UseShellExecute = false };
            if (!CodexPaths.IsSecondaryProfile) info.ArgumentList.Add("--account-2");
            else if (CodexPaths.PrimaryHomeOverride is { } home) info.Environment["CODEX_HOME"] = home;
            else info.Environment.Remove("CODEX_HOME");
            using var process = Process.Start(info);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _viewModel.ReportStatus($"Could not open the other account. {error.Message}");
        }
    }

    private async void ChatGptAccount_Click(object sender, RoutedEventArgs e) => await SignInAsync(useDeviceCode: false);

    private async Task SignInAsync(bool useDeviceCode)
    {
        if (_chatGptSignIn is not null) return;
        if (_viewModel.IsSignedInWithChatGpt && !WorkbenchDialogChrome.Confirm(this, "ChatGPT account",
            $"Sign-in replaces the login for {CodexPaths.ProfileName}. Chats tied to the current login can require that same account to resume.", "Sign in again")) return;
        using var signIn = new CancellationTokenSource();
        _chatGptSignIn = signIn;
        Window? deviceWindow = null;
        try
        {
            _chatGptSignInTask = _viewModel.SignInWithChatGptAsync((uri, code) =>
            {
                if (code is null)
                {
                    using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    return;
                }
                var instructions = new TextBlock
                {
                    Text = $"Open this address in a private browser window, sign in to the account you want to use for {CodexPaths.ProfileName}, and enter the code.",
                    TextWrapping = TextWrapping.Wrap
                };
                var address = new TextBox { Text = uri.AbsoluteUri, IsReadOnly = true, Margin = new Thickness(0, 8, 0, 0) };
                var userCode = new TextBox { Text = code, IsReadOnly = true, FontSize = 19, Margin = new Thickness(0, 8, 0, 0) };
                deviceWindow = LocalDialog("Sign in with a device code", "", new StackPanel { Children = { instructions, address, userCode } });
                deviceWindow.Closed += (_, _) => { deviceWindow = null; signIn.Cancel(); };
                deviceWindow.Show();
            }, useDeviceCode, signIn.Token);
            await _chatGptSignInTask;
        }
        finally
        {
            deviceWindow?.Close();
            _chatGptSignIn = null;
            _chatGptSignInTask = null;
        }
    }
}
