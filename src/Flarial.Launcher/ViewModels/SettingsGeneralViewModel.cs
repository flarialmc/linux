using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Flarial.Launcher.Controls.SegmentedBar;
using Flarial.Launcher.Management;
using Flarial.Launcher.Models;
using Flarial.Runtime.Identity;
using Flarial.Runtime.Unmanaged;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;

namespace Flarial.Launcher.ViewModels;

public sealed partial class SettingsGeneralViewModel : ViewModelBase
{
    [Reactive] string? _customDllPath = null;
    [Reactive] bool _customDllSelected = false;
    
    [Reactive] bool _loginActive = true;
    [Reactive] bool _loginAvailable = false;
    [Reactive] bool _accountAvailable = false;
    [Reactive] string _loginText = "Sign in";

    public AvaloniaList<SegmentItem> BuildTypes { get; }
    public AccountModel Account => _mainWindowViewModel._account;

    readonly SegmentItem _customItem = new() { Title = "Custom", Tag = BuildType.Custom };
    readonly SegmentItem _releaseItem = new() { Title = "Release", Tag = BuildType.Release };
    readonly SegmentItem _betaItem = new() { Title = "Beta", Tag = BuildType.Beta, IsEnabled = false };
    readonly SegmentItem _alphaV3Item = new() { Title = "Alpha (v3)", Tag = BuildType.AlphaV3, IsEnabled = false };

    internal bool HasBetaAccess
    {
        get;
        set
        {
            if ((SelectedBuild == _betaItem || SelectedBuild == _alphaV3Item) && !value)
                SelectedBuild = _releaseItem;
            _betaItem.IsEnabled = _alphaV3Item.IsEnabled = field = value;
        }
    }

    public SegmentItem? SelectedBuild
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            OnBuildChanged(field);
        }
    }

    public bool PerformanceMode
    {
        get;
        set
        {
            _settings.PerformanceMode = value;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    }

    public bool AutomaticUpdates
    {
        get;
        set
        {
            _settings.AutomaticUpdates = value;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    }

    static readonly FilePickerOpenOptions s_options = new()
    {
        FileTypeFilter = [new("Dynamic Link Libraries") { Patterns = ["*.dll"] }]
    };

    public ReactiveCommand<RxVoid, RxVoid> Open { get; }
    public ReactiveCommand<RxVoid, RxVoid> Login { get; }
    public ReactiveCommand<RxVoid, RxVoid> Logout { get; }
    public ReactiveCommand<RxVoid, RxVoid> OpenClientFolder { get; }
    public ReactiveCommand<RxVoid, RxVoid> OpenLauncherFolder { get; }
    public ReactiveCommand<RxVoid, RxVoid> OpenInstallationFolder { get; }
    public ReactiveCommand<RxVoid, RxVoid> OpenDataFolder { get; }
    public ReactiveCommand<RxVoid, RxVoid> ImportResourcePack { get; }
    public ReactiveCommand<RxVoid, RxVoid> ImportWorld { get; }
    public ReactiveCommand<RxVoid, RxVoid> ImportAddon { get; }
    public ReactiveCommand<RxVoid, RxVoid> ImportTemplate { get; }

    static readonly FilePickerOpenOptions s_resourcePackOptions = new()
    {
        AllowMultiple = true,
        FileTypeFilter = [new("Minecraft Packs") { Patterns = ["*.mcpack", "*.zip"] }]
    };

    static readonly FilePickerOpenOptions s_worldOptions = new()
    {
        AllowMultiple = true,
        FileTypeFilter = [new("Minecraft Worlds") { Patterns = ["*.mcworld"] }]
    };

    static readonly FilePickerOpenOptions s_addonOptions = new()
    {
        AllowMultiple = true,
        FileTypeFilter = [new("Minecraft Add-Ons") { Patterns = ["*.mcaddon"] }]
    };

    static readonly FilePickerOpenOptions s_templateOptions = new()
    {
        AllowMultiple = true,
        FileTypeFilter = [new("Minecraft Templates") { Patterns = ["*.mctemplate"] }]
    };

    async Task ImportAsync(FilePickerOpenOptions options)
    {
        var application = Application.Current!;
        var lifetime = (IClassicDesktopStyleApplicationLifetime)application.ApplicationLifetime!;
        var files = await lifetime.MainWindow!.StorageProvider.OpenFilePickerAsync(options);

        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is not { } path)
            {
                _mainWindowViewModel.NotificationArea.Add("Save the file locally before importing it.");
                continue;
            }

            try
            {
                var summary = await Task.Run(() => Flarial.Runtime.Linux.GameContent.Import(path));
                _mainWindowViewModel.NotificationArea.Add(summary);
            }
            catch (Exception exception)
            {
                _mainWindowViewModel.NotificationArea.Add(exception.Message);
            }
        }
    }

    async Task OnOpenAsync()
    {
        var application = Application.Current!;
        var lifetime = (IClassicDesktopStyleApplicationLifetime)application.ApplicationLifetime!;
        var files = await lifetime.MainWindow!.StorageProvider.OpenFilePickerAsync(s_options);

        if (files.Any())
        {
            var path = files[0].TryGetLocalPath()!;
            CustomDllPath = _settings.CustomDllPath = path;
        }
    }

    void OnOpenLauncherFolder() => NativeMethods.ShellExecute(".");

    void OnOpenClientFolder() => NativeMethods.ShellExecute(Flarial.Runtime.Linux.LinuxPlatform.ClientDirectory);

    void OnOpenInstallationFolder() => NativeMethods.ShellExecute(Flarial.Runtime.Linux.GameContent.InstallationDirectory);

    void OnOpenDataFolder() => NativeMethods.ShellExecute(Flarial.Runtime.Linux.GameContent.DataDirectory);

    readonly AppSettings _settings;
    readonly MainWindowViewModel _mainWindowViewModel;

    public SettingsGeneralViewModel(MainWindowViewModel mainWindowViewModel)
    {
        _mainWindowViewModel = mainWindowViewModel;
        _settings = ((App)Application.Current!).Settings;

        BuildTypes = [_releaseItem, _betaItem, _alphaV3Item, _customItem];

        switch (_settings.BuildType)
        {
            case BuildType.Beta:
                SelectedBuild = _betaItem;
                break;

            case BuildType.AlphaV3:
                SelectedBuild = _alphaV3Item;
                break;

            case BuildType.Release:
                SelectedBuild = _releaseItem;
                break;

            case BuildType.Custom:
                SelectedBuild = _customItem;
                CustomDllSelected = true;
                break;
        }

        CustomDllPath = _settings.CustomDllPath;
        PerformanceMode = _settings.PerformanceMode;
        AutomaticUpdates = _settings.AutomaticUpdates;

        Open = ReactiveCommand.CreateFromTask(OnOpenAsync);
        Login = ReactiveCommand.CreateFromTask(OnLoginAsync);
        Logout = ReactiveCommand.CreateFromTask(OnLogoutAsync);
        OpenClientFolder = ReactiveCommand.Create(OnOpenClientFolder);
        OpenLauncherFolder = ReactiveCommand.Create(OnOpenLauncherFolder);
        OpenInstallationFolder = ReactiveCommand.Create(OnOpenInstallationFolder);
        OpenDataFolder = ReactiveCommand.Create(OnOpenDataFolder);
        ImportResourcePack = ReactiveCommand.CreateFromTask(() => ImportAsync(s_resourcePackOptions));
        ImportWorld = ReactiveCommand.CreateFromTask(() => ImportAsync(s_worldOptions));
        ImportAddon = ReactiveCommand.CreateFromTask(() => ImportAsync(s_addonOptions));
        ImportTemplate = ReactiveCommand.CreateFromTask(() => ImportAsync(s_templateOptions));
    }

    async Task OnLoginAsync()
    {
        LoginAvailable = false;
        LoginText = "Signing in...";

        try
        {
            if (!await AccountManager.AuthenticateAsync())
            {
                await OnLogoutAsync();
                return;
            }

            await LoginAsync();
        }
        catch (Exception)
        {
            LoginAvailable = true;
            _mainWindowViewModel.NotificationArea.Add("Discord sign-in failed. Check your connection and try again.");
        }
        finally { LoginText = "Sign in"; }
    }

    internal async Task LoginAsync()
    {
        LoginAvailable = false;
        LoginText = "Signing in...";

        try
        {
            if (await AccountManager.LoginAsync() is not { } account)
            {
                await OnLogoutAsync();
                return;
            }

            HasBetaAccess = account.HasBetaAccess;
            AccountAvailable = true;

            Account.Login(account);
        }
        finally { LoginText = "Sign in"; }
    }

    async Task OnLogoutAsync()
    {
        HasBetaAccess = false;
        await AccountManager.LogoutAsync();

        Account.Logout();
        LoginAvailable = true;
        AccountAvailable = false;
    }

    private void OnBuildChanged(SegmentItem? item)
    {
        if (item == null) return;
        var buildType = (BuildType)item.Tag!;

        _settings.BuildType = buildType;
        CustomDllSelected = buildType is BuildType.Custom;
    }
}