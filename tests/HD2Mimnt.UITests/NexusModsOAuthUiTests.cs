using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.UITests;

public sealed partial class FluentAvaloniaUiTests
{
    [AvaloniaFact]
    public async Task Settings_Accounts_ShouldLoginShowLiveQuotaAndAyakaToolKeyStatusAndCancelOnLeaving()
    {
        using var handler = new BrowseContractHandler { IncludeQuota = true };
        var oauth = new TestOAuthClient();
        await using var scope = await UiScope.CreateAsync(nexusHandler: handler,
            nexusOAuthOptions: new() { ClientId = "registered-settings-client" }, nexusOAuthClient: oauth);
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        var settings = main.SettingsViewModel;
        var account = settings.NexusAccount!;
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 760 };
        var app = Avalonia.Application.Current!;
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            window.Show(); main.NavigateToSettingsCommand.Execute(null);
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); using var frame = window.CaptureRenderedFrame(); }
            Layout(); main.NotificationPanelViewModel.DismissAllToasts(); Layout();
            var view = window.GetVisualDescendants().OfType<SettingsView>().Single();
            var categories = view.FindControl<ListBox>("SettingsCategoryList")!;
            var item = categories.GetVisualDescendants().OfType<ListBoxItem>().Single(i => Equals(i.DataContext, "账号"));
            var target = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window)!.Value;
            window.MouseDown(target, MouseButton.Left); window.MouseUp(target, MouseButton.Left); Layout();
            Assert.True(settings.IsAccountCategoryVisible);
            // 账号分组默认折叠，先展开再验证配额提示与登录按钮。
            view.FindControl<FASettingsExpander>("NexusAccountSettings")!.IsExpanded = true; Layout();
            Assert.Empty(handler.Paths); // 打开账号页不消耗 API 请求。
            void Click(string name)
            {
                var button = view.FindControl<Button>(name)!;
                Layout(); button.BringIntoView(); Layout();
                Assert.True(button.IsEnabled);
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                Assert.Same(button, (window.InputHitTest(point) as Control)?.FindAncestorOfType<Button>(includeSelf: true));
                window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
            }
            Assert.Contains("未获取", view.FindControl<TextBlock>("NexusHourlyQuota")!.Text);
            Assert.Null(view.FindControl<TextBox>("SettingsNexusApiKeyInput"));
            Assert.Null(view.FindControl<Button>("SettingsNexusApplyKeyButton"));
            Assert.Null(view.FindControl<Button>("SettingsNexusClearKeyButton"));
            Assert.Null(view.FindControl<Button>("SettingsNexusOpenApiKeyPageButton"));
            Assert.Null(view.FindControl<TextBlock>("NexusAccountTestingHint"));
            Assert.False(view.FindControl<Button>("SettingsNexusRefreshQuotaButton")!.IsEffectivelyEnabled);
            Click("SettingsNexusLoginButton"); await account.Completion; Layout();
            Assert.True(account.IsSignedIn);
            Assert.True(main.BrowseModsViewModel!.Account!.IsSignedIn);
            Click("SettingsNexusRefreshQuotaButton"); await account.RefreshRateLimitCommand.ExecutionTask!; Layout();
            Assert.Contains("96 / 100", view.FindControl<TextBlock>("NexusHourlyQuota")!.Text);
            Assert.Contains("2488 / 2500", view.FindControl<TextBlock>("NexusDailyQuota")!.Text);
            Assert.Single(handler.Paths);
            Assert.Equal("/v1/users/validate.json", handler.Paths[0]);
            Assert.Equal("Bearer synthetic-access", handler.Authorizations.Last());
            Assert.All(handler.ApiKeys, Assert.Null);
            var ayaka = view.FindControl<FluentAvalonia.UI.Controls.FASettingsExpander>("AyakaAccountSettings")!;
            Assert.True(ayaka.IsEffectivelyVisible);
            ayaka.IsExpanded = true; Layout();
            Assert.Contains("尚未配置", view.FindControl<TextBlock>("SettingsAyakaStatus")!.Text);
            Assert.NotNull(view.FindControl<Button>("SettingsAyakaClearKeyButton")!.Command);
            var localization = scope.Services.GetRequiredService<ILocalizationService>();
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            foreach (var language in new[] { "zh-CN", "zh-TW", "en-US" })
            {
                app.RequestedThemeVariant = variant; await localization.SetLanguageAsync(language);
                window.Width = 960; window.Height = 600; Layout();
                Assert.Contains("96 / 100", view.FindControl<TextBlock>("NexusHourlyQuota")!.Text);
                Assert.Equal(localization["Nexus.Login"], view.FindControl<Button>("SettingsNexusLoginButton")!.Content);
                Assert.True(view.FindControl<Button>("SaveSettingsButton")!.IsEffectivelyVisible == false);
            }
            handler.DelayQuota = true;
            Click("SettingsNexusRefreshQuotaButton");
            settings.SelectedCategory = "游戏";
            await account.StopAsync();
            Assert.True(handler.QuotaCancelled);
            settings.SelectedCategory = "账号";
            handler.DelayQuota = false;
            handler.MembershipStatus = System.Net.HttpStatusCode.TooManyRequests;
            Click("SettingsNexusRefreshQuotaButton"); await account.RefreshRateLimitCommand.ExecutionTask!; Layout();
            Assert.Contains("0 / 100", view.FindControl<TextBlock>("NexusHourlyQuota")!.Text);
            Assert.Contains("0 / 2500", view.FindControl<TextBlock>("NexusDailyQuota")!.Text);
            Assert.Contains("429", ((HD2Mimnt.UI.Services.ModPlatformErrorMessage)account.RateLimitMessage).Localize());
            Assert.True(account.IsSignedIn);
            Assert.NotNull(scope.Services.GetRequiredService<NexusModsAuthService>().RateLimit.RetryAt);
            Click("SettingsNexusLogoutButton"); await account.Completion; Layout();
            Assert.False(main.BrowseModsViewModel.Account.IsSignedIn);
            Assert.Null(scope.Services.GetRequiredService<NexusModsAuthService>().RateLimit.DailyRemaining);
            oauth.WaitForCancel = true;
            Click("SettingsNexusLoginButton"); await oauth.Started.Task;
            main.NavigateToLibraryCommand.Execute(null);
            await account.Completion;
            Assert.False(account.IsBusy);
            Assert.False(account.IsSignedIn);
        }
        finally { await settings.StopAccountsAsync(); window.Close(); app.RequestedThemeVariant = originalTheme; }
    }

    [AvaloniaFact]
    public async Task DevTools_OAuthConfiguration_ShouldBeReadOnlyAndReflectLoginStatus()
    {
        using var handler = new BrowseContractHandler();
        var oauth = new TestOAuthClient();
        await using var scope = await UiScope.CreateAsync(nexusHandler: handler,
            nexusOAuthOptions: new() { ClientId = "registered-ui-client" }, nexusOAuthClient: oauth);
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        await main.NavigateToBrowseCommand.ExecuteAsync(null);
        var account = main.BrowseModsViewModel!.Account!;
        Assert.Equal("尚未登录 N 网。", account.Status);
        DevToolsWindow? opened = null;
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<DevToolsWindow>((sender, _) => opened = sender);
        main.OpenDevToolsCommand.Execute(null);
        var window = Assert.IsType<DevToolsWindow>(opened);
        try
        {
            void Layout()
            {
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
            }
            Layout();
            Assert.Null(window.FindControl<TextBox>("NexusOAuthClientIdInput"));
            Assert.Null(window.FindControl<Button>("ApplyNexusOAuthClientIdButton"));
            Assert.Equal(NexusModsOAuthOptions.DefaultRedirectUri, window.FindControl<TextBox>("NexusOAuthCallbackUri")!.Text);
            Assert.Equal("尚未登录 N 网。", ((DevToolsViewModel)window.DataContext!).NexusStatusMessage);
            var auth = scope.Services.GetRequiredService<NexusModsAuthService>();
            await main.SettingsViewModel.NexusAccount!.LoginCommand.ExecuteAsync(null);
            Assert.Equal("registered-ui-client", oauth.LastClientId);
            Assert.True(auth.IsOAuthSignedIn);
            await main.SettingsViewModel.NexusAccount!.LogoutCommand.ExecuteAsync(null);
            Assert.False(auth.IsAuthenticated);
            window.Close(); main.OpenDevToolsCommand.Execute(null);
            window = Assert.IsType<DevToolsWindow>(opened);
            Assert.Equal("尚未登录 N 网。", ((DevToolsViewModel)window.DataContext!).NexusStatusMessage);
            var localization = scope.Services.GetRequiredService<ILocalizationService>();
            var app = Avalonia.Application.Current!;
            var theme = app.RequestedThemeVariant;
            try
            {
                foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                foreach (var language in new[] { "zh-CN", "zh-TW", "en-US" })
                {
                    app.RequestedThemeVariant = variant;
                    await localization.SetLanguageAsync(language);
                    window.Width = 480; window.Height = 400;
                    Layout();
                    Assert.Equal(NexusModsOAuthOptions.DefaultRedirectUri, window.FindControl<TextBox>("NexusOAuthCallbackUri")!.Text);
                }
            }
            finally { app.RequestedThemeVariant = theme; }
        }
        finally { window.Close(); await main.BrowseModsViewModel!.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task BrowseAccount_ShouldOnlyShowStatusAndFollowSettingsLoginAndLogout()
    {
        using var handler = new BrowseContractHandler();
        var oauth = new TestOAuthClient();
        await using var scope = await UiScope.CreateAsync(nexusHandler: handler,
            nexusOAuthOptions: new() { ClientId = "hd2mimnt-test" }, nexusOAuthClient: oauth);
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        var auth = scope.Services.GetRequiredService<NexusModsAuthService>();
        Assert.Same(auth, scope.Services.GetRequiredService<NexusModsTestService>());
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 760 };
        var app = Avalonia.Application.Current!;
        var originalTheme = app.RequestedThemeVariant;
        try
        {
            window.Show();
            await main.NavigateToBrowseCommand.ExecuteAsync(null);
            void Layout()
            {
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
            }
            Layout(); main.NotificationPanelViewModel.DismissAllToasts(); Layout();
            var view = window.GetVisualDescendants().OfType<BrowseModsView>().Single();
            var account = main.BrowseModsViewModel!.Account!;
            var settingsAccount = main.SettingsViewModel.NexusAccount!;
            Assert.Null(view.FindControl<Button>("NexusLoginButton"));
            Assert.Null(view.FindControl<Button>("NexusLogoutButton"));
            Assert.Null(view.FindControl<Button>("NexusManageAuthorizationButton"));
            Assert.Null(view.FindControl<Button>("NexusCancelLoginButton"));
            Assert.Contains("尚未登录", view.FindControl<TextBlock>("NexusAccountStatus")!.Text);
            await settingsAccount.LoginCommand.ExecuteAsync(null);
            Layout();
            Assert.True(auth.IsOAuthSignedIn);
            Assert.True(account.IsSignedIn);
            Assert.Contains("Tester", view.FindControl<TextBlock>("NexusAccountStatus")!.Text);
            Assert.Single(scope.WebsiteLauncher.Urls);
            Assert.StartsWith("https://users.nexusmods.com/oauth/authorize", scope.WebsiteLauncher.Urls[0]);
            Assert.DoesNotContain("synthetic-refresh", System.Text.Json.JsonSerializer.Serialize(
                await scope.Services.GetRequiredService<SettingsService>().GetAllSettingsAsync()));
            await scope.Services.GetRequiredService<HD2Mimnt.Infrastructure.Platforms.NexusModsPlatformAdapter>().GetBrowseDetailsAsync("123");
            var localization = scope.Services.GetRequiredService<ILocalizationService>();
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            foreach (var language in new[] { "zh-CN", "zh-TW", "en-US" })
            {
                app.RequestedThemeVariant = theme;
                await localization.SetLanguageAsync(language);
                window.Width = 960; window.Height = 600;
                Layout();
                var status = view.FindControl<TextBlock>("NexusAccountStatus")!;
                Assert.True(status.Bounds.Width > 0);
                var point = status.TranslatePoint(new Point(status.Bounds.Width / 2, status.Bounds.Height / 2), window)!.Value;
                Assert.InRange(point.X, 0, window.ClientSize.Width);
                Assert.InRange(point.Y, 0, window.ClientSize.Height);
                Assert.Contains("Tester", view.FindControl<TextBlock>("NexusAccountStatus")!.Text);
                Assert.Equal(2, main.BrowseModsViewModel.Mods.Count);
            }
            settingsAccount.ManageAuthorizationCommand.Execute(null);
            Assert.Equal("https://users.nexusmods.com/oauth/authorized_applications", scope.WebsiteLauncher.Urls.Last());
            await settingsAccount.LogoutCommand.ExecuteAsync(null);
            Layout();
            Assert.False(account.IsSignedIn);
            Assert.Equal(localization["Nexus.SignedOut"], view.FindControl<TextBlock>("NexusAccountStatus")!.Text);
            Assert.False(auth.IsAuthenticated);
            Assert.Null(await scope.Services.GetRequiredService<IPlatformCredentialStore>().ReadApiKeyAsync("nexusmods"));
        }
        finally
        {
            await main.BrowseModsViewModel!.StopAsync();
            window.Close(); app.RequestedThemeVariant = originalTheme;
        }
    }

    [AvaloniaFact]
    public async Task NexusOAuth_PendingRegistration_ShouldShowReasonWithoutOpeningBrowserOrKeyEntry()
    {
        using var handler = new BrowseContractHandler();
        await using var scope = await UiScope.CreateAsync(nexusHandler: handler, nexusOAuthOptions: new());
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 760 };
        try
        {
            window.Show();
            await main.NavigateToBrowseCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
            main.NotificationPanelViewModel.DismissAllToasts();
            var account = main.BrowseModsViewModel!.Account!;
            Assert.Contains("申请中", account.Status);
            var settingsAccount = main.SettingsViewModel.NexusAccount!;
            await settingsAccount.LoginCommand.ExecuteAsync(null);
            Assert.Contains("Client ID", settingsAccount.Message);
            Assert.Empty(scope.WebsiteLauncher.Urls);
            Assert.False(account.HasAuthentication);
            Assert.False(account.IsSignedIn);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Settings_ShouldNotExposePersonalApiKeyAndRestoreEncryptedOAuthSession()
    {
        using var handler = new BrowseContractHandler();
        await using var scope = await UiScope.CreateAsync(nexusHandler: handler);
        var main = scope.Services.GetRequiredService<MainWindowViewModel>();
        await main.InitializeAsync();
        var auth = scope.Services.GetRequiredService<NexusModsAuthService>();
        var window = new MainWindow { DataContext = main, Width = 1100, Height = 760 };
        try
        {
            window.Show();
            main.NavigateToSettingsCommand.Execute(null);
            void Layout()
            {
                Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
            }
            Layout(); main.NotificationPanelViewModel.DismissAllToasts(); Layout();
            var view = window.GetVisualDescendants().OfType<SettingsView>().Single();
            var categories = view.FindControl<ListBox>("SettingsCategoryList")!;
            var item = categories.GetVisualDescendants().OfType<ListBoxItem>().Single(i => Equals(i.DataContext, "账号"));
            var target = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window)!.Value;
            window.MouseDown(target, MouseButton.Left); window.MouseUp(target, MouseButton.Left); Layout();
            Assert.True(main.SettingsViewModel.IsAccountCategoryVisible);
            view.FindControl<FASettingsExpander>("NexusAccountSettings")!.IsExpanded = true; Layout();
            Assert.Null(view.FindControl<TextBox>("SettingsNexusApiKeyInput"));
            Assert.Null(view.FindControl<Button>("SettingsNexusApplyKeyButton"));
            Assert.Null(view.FindControl<Button>("SettingsNexusClearKeyButton"));
            Assert.Null(view.FindControl<Button>("SettingsNexusOpenApiKeyPageButton"));
            Assert.Null(view.FindControl<TextBlock>("NexusAccountTestingHint"));
            var account = main.SettingsViewModel.NexusAccount!;
            await account.LoginCommand.ExecuteAsync(null);
            Layout();
            Assert.True(auth.IsOAuthSignedIn);
            Assert.True(auth.IsAuthenticated);
            var saved = await scope.Services.GetRequiredService<IPlatformCredentialStore>().ReadApiKeyAsync("nexusmods");
            Assert.StartsWith("hd2mimnt-oauth-v1:", saved);
            Assert.DoesNotContain("synthetic-access", System.Text.Json.JsonSerializer.Serialize(
                await scope.Services.GetRequiredService<SettingsService>().GetAllSettingsAsync()));
            // 模拟新启动：清空内存认证后由真实主窗口初始化恢复加密保存的 OAuth 凭据。
            scope.Services.GetRequiredService<HD2Mimnt.Infrastructure.Platforms.NexusModsPlatformAdapter>().ClearAuthentication();
            Assert.False(auth.IsAuthenticated);
            await main.InitializeAsync();
            Assert.True(auth.IsOAuthSignedIn);
            Assert.True(auth.IsAuthenticated);
            await account.LogoutCommand.ExecuteAsync(null);
            Assert.False(auth.IsAuthenticated);
            Assert.Null(await scope.Services.GetRequiredService<IPlatformCredentialStore>().ReadApiKeyAsync("nexusmods"));
        }
        finally { window.Close(); }
    }

    private sealed class TestOAuthClient : INexusModsOAuthClient
    {
        public bool WaitForCancel { get; set; }
        public string? LastClientId { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<NexusModsOAuthTokens> LoginAsync(NexusModsOAuthOptions options, Action<Uri> openBrowser,
            CancellationToken cancellationToken = default)
        {
            LastClientId = options.ClientId;
            openBrowser(new Uri("https://users.nexusmods.com/oauth/authorize?client_id=" + Uri.EscapeDataString(options.ClientId)));
            if (WaitForCancel)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return new() { AccessToken = "synthetic-access", RefreshToken = "synthetic-refresh",
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30), UserName = "Tester", UserId = "123" };
        }
        public Task<NexusModsOAuthTokens> RefreshAsync(NexusModsOAuthOptions options, NexusModsOAuthTokens tokens,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Refresh not expected");
    }
}
