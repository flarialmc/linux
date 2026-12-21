using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Flarial.Launcher.Management;
using Flarial.Runtime.Unmanaged;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace Flarial.Launcher.ViewModels;

public partial class SettingsAccountsViewModel : ViewModelBase
{
    [Reactive] bool _microsoftSignedIn;
    [Reactive] bool _microsoftBusy;
    [Reactive] string _microsoftText = "Not signed in";
    [Reactive] bool _xboxSignedIn;
    [Reactive] bool _xboxBusy;
    [Reactive] string _xboxText = "Not signed in";
    [Reactive] string _xboxProblem = "";

    public SettingsGeneralViewModel General { get; }

    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> MicrosoftSignIn { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> MicrosoftSignOut { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> XboxSignIn { get; }
    public ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid> XboxSignOut { get; }

    readonly MainWindowViewModel _main;
    static IAccountsService Service => AccountsService.Current;

    public SettingsAccountsViewModel(MainWindowViewModel main, SettingsGeneralViewModel general)
    {
        _main = main; General = general;
        MicrosoftSignIn = ReactiveCommand.CreateFromTask(OnMicrosoftSignInAsync);
        MicrosoftSignOut = ReactiveCommand.CreateFromTask(OnMicrosoftSignOutAsync);
        XboxSignIn = ReactiveCommand.CreateFromTask(OnXboxSignInAsync);
        XboxSignOut = ReactiveCommand.CreateFromTask(OnXboxSignOutAsync);
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        try
        {
            var ms = await Service.GetMicrosoftAsync(default);
            MicrosoftSignedIn = ms.SignedIn;
            MicrosoftText = ms.SignedIn ? ms.Gamertag ?? ms.Email ?? "Signed in" : "Not signed in";

            var xb = await Service.GetXboxAsync(default);
            XboxSignedIn = xb.SignedIn;
            XboxText = !xb.SignedIn ? "Not signed in" : xb.Gamertag ?? "Signed in";
            XboxProblem = xb.Problem ?? "";
        }
        catch { /* backend not ready: keep signed-out state */ }
    }

    async Task OnMicrosoftSignInAsync()
    {
        if (!await _main.EnsureDependenciesAsync()) return;
        MicrosoftBusy = true;
        string? failure = null;
        try
        {
            if (!await Service.SignInMicrosoftAsync(default))
                failure = "Microsoft sign-in didn't finish. If no sign-in window opened, see xodus.log in the launcher's logs folder.";
        }
        catch (Exception e) { failure = $"Microsoft sign-in failed: {e.Message}"; }
        await RefreshAsync(); MicrosoftBusy = false;
        if (failure is { }) _main.NotificationArea.Add(failure);
    }

    async Task OnMicrosoftSignOutAsync()
    {
        MicrosoftBusy = true;
        try { await Service.SignOutMicrosoftAsync(default); }
        catch (Exception e) { _main.NotificationArea.Add($"Microsoft sign-out failed: {e.Message}"); }
        await RefreshAsync(); MicrosoftBusy = false;
    }

    async Task OnXboxSignOutAsync()
    {
        XboxBusy = true;
        try { await Service.SignOutXboxAsync(default); } catch { }
        await RefreshAsync(); XboxBusy = false;
    }

    async Task OnXboxSignInAsync()
    {
        const string Title = "🎮 Xbox Live Sign In";
        XboxBusy = true;
        using CancellationTokenSource cts = new();
        try
        {
            var code = await Service.BeginXboxDeviceCodeAsync(cts.Token);
            XboxText = "Waiting for sign-in...";

            var poll = Service.PollXboxDeviceCodeAsync(cts.Token);

            // Re-show until the user cancels or the poll finishes; "Open Browser" copies the code and opens the page.
            while (!poll.IsCompleted)
            {
                var message = $"Open {code.VerificationUri} and enter this code:\n\n        {code.UserCode}\n\n• \"Open Browser\" copies the code and opens the page.\n• This dialog closes once you finish signing in.";
                var show = _main.ShowMessageBoxAsync(Title, message, ["Open Browser", "Cancel"]);

                // Close the dialog ourselves once the sign-in completes in the browser.
                if (await Task.WhenAny(show, poll) == poll)
                {
                    while (!show.IsCompleted)
                    {
                        if (_main.CurrentDialog is { Title: Title } dialog) dialog.Close("Done");
                        await Task.WhenAny(show, Task.Delay(100));
                    }
                }

                var key = await show;
                if (key == "Open Browser")
                {
                    if (Application.Current!.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } w } && w.Clipboard is { } cb)
                        await cb.SetTextAsync(code.UserCode);
                    NativeMethods.ShellExecute(code.VerificationUri);
                }
                else if (key == "Cancel") { cts.Cancel(); break; }
            }

            bool signedIn = false;
            try { signedIn = await poll; } catch (OperationCanceledException) { }

            if (!cts.IsCancellationRequested)
            {
                await RefreshAsync();
                _main.NotificationArea.Add(!signedIn
                    ? "Xbox Live sign-in didn't finish. The code may have expired, try again."
                    : XboxProblem.Length > 0
                        ? $"Signed in to Xbox Live, but Minecraft cannot sign in online yet: {XboxProblem}"
                        : $"Signed in to Xbox Live as {XboxText}.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { _main.NotificationArea.Add($"Xbox Live sign-in failed: {e.Message}"); }
        await RefreshAsync(); XboxBusy = false;
    }
}
