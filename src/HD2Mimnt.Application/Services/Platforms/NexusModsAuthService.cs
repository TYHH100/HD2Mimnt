using System.Text.Json;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Platforms;

namespace HD2Mimnt.Application.Services;

/// <summary>共用认证状态、加密持久化和串行刷新；仅使用 OAuth 令牌。</summary>
public class NexusModsAuthService(IPlatformRegistry platforms, IPlatformCredentialStore? credentials = null,
    INexusModsOAuthClient? oauthClient = null, NexusModsOAuthOptions? options = null, TimeProvider? timeProvider = null)
{
    private const string OAuthPrefix = "hd2mimnt-oauth-v1:";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly NexusModsOAuthOptions _options = options ?? new();
    private NexusModsOAuthTokens? _tokens;
    private NexusModsOAuthTokens? _pendingRefresh;
    private int _revision;
    public event EventHandler? AuthenticationChanged;
    public bool IsOAuthSignedIn => _tokens != null;
    public string? UserName => _tokens?.UserName;
    public bool IsOAuthConfigured => !string.IsNullOrWhiteSpace(_options.ClientId);
    public string OAuthClientId => _options.ClientId;
    public string OAuthRedirectUri => _options.RedirectUri;

    private INexusModsAuthPlatform Platform =>
        platforms.GetPlatform("nexusmods") as INexusModsAuthPlatform
        ?? throw new InvalidOperationException("Nexus Mods 平台未注册。");
    public bool IsAuthenticated => Platform.IsAuthenticated;
    public NexusModsRateLimit RateLimit => Platform.RateLimit;
    public event EventHandler? RateLimitChanged
    {
        add => Platform.RateLimitChanged += value;
        remove => Platform.RateLimitChanged -= value;
    }
    public Task RefreshRateLimitAsync(CancellationToken cancellationToken = default)
        => Platform.RefreshRateLimitAsync(cancellationToken);

    public async Task LoginAsync(Action<Uri> openBrowser, CancellationToken cancellationToken = default)
    {
        if (oauthClient == null) throw new InvalidOperationException("OAuth 客户端未配置。");
        if (!await _loginGate.WaitAsync(0, cancellationToken))
            throw new InvalidOperationException("已有 N 网登录正在进行，请先取消或完成登录。");
        try
        {
            NexusModsOAuthOptions loginOptions;
            int revision;
            await _gate.WaitAsync(cancellationToken);
            try { loginOptions = _options; loginOptions.Validate(); revision = _revision; }
            finally { _gate.Release(); }
            var tokens = await oauthClient.LoginAsync(loginOptions, openBrowser, cancellationToken);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (revision != _revision) throw new OperationCanceledException("认证状态已更改，请重新登录。");
                await SaveTokensAsync(tokens, cancellationToken);
                ApplyTokens(tokens);
                _revision++;
            }
            finally { _gate.Release(); }
            AuthenticationChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { _loginGate.Release(); }
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (credentials != null) await credentials.DeleteApiKeyAsync("nexusmods", cancellationToken);
            ClearAuthentication();
            _revision++;
        }
        finally { _gate.Release(); }
        AuthenticationChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>启动与备份恢复：只恢复本机加密 OAuth 凭据，访问网络前按需刷新。</summary>
    public async Task RestoreCredentialsAsync(CancellationToken cancellationToken = default)
    {
        if (credentials == null) return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _revision++;
            var secret = await credentials.ReadApiKeyAsync("nexusmods", cancellationToken);
            if (secret == null) ClearAuthentication();
            else if (secret.StartsWith(OAuthPrefix, StringComparison.Ordinal))
            {
                var saved = JsonSerializer.Deserialize<SavedOAuthCredential>(secret[OAuthPrefix.Length..])
                    ?? throw new JsonException();
                if (saved.ClientId != _options.ClientId || saved.RedirectUri != _options.RedirectUri || oauthClient == null)
                    throw new InvalidOperationException("已保存的 N 网登录与当前应用配置不匹配，请重新登录。");
                if (string.IsNullOrWhiteSpace(saved.Tokens.AccessToken) || string.IsNullOrWhiteSpace(saved.Tokens.RefreshToken) ||
                    string.IsNullOrWhiteSpace(saved.Tokens.UserName) || string.IsNullOrWhiteSpace(saved.Tokens.UserId))
                    throw new JsonException();
                ApplyTokens(saved.Tokens);
            }
            else
            {
                // 旧版本保存的静态密钥不再受支持：清除遗留密文，不恢复为认证。
                await credentials.DeleteApiKeyAsync("nexusmods", cancellationToken);
                ClearAuthentication();
            }
        }
        catch { ClearAuthentication(); throw; }
        finally
        {
            _gate.Release();
            AuthenticationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ApplyTokens(NexusModsOAuthTokens tokens)
    {
        _tokens = tokens;
        _pendingRefresh = null;
        Platform.SetOAuthAuthentication(GetAccessTokenAsync);
    }

    private void ClearAuthentication()
    {
        _tokens = null;
        _pendingRefresh = null;
        Platform.ClearAuthentication();
    }

    private Task SaveTokensAsync(NexusModsOAuthTokens tokens, CancellationToken token)
        => credentials?.SaveApiKeyAsync("nexusmods", OAuthPrefix + JsonSerializer.Serialize(new SavedOAuthCredential
        { ClientId = _options.ClientId, RedirectUri = _options.RedirectUri, Tokens = tokens }), token) ?? Task.CompletedTask;

    private async Task<string> GetAccessTokenAsync(CancellationToken token)
    {
        var changed = false;
        await _gate.WaitAsync(token);
        try
        {
            if (_pendingRefresh is { } pending)
            {
                // 磁盘暂时失败后先补存旋转令牌，不能重复使用旧 Refresh Token。
                await SaveTokensAsync(pending, token);
                _tokens = pending;
                _pendingRefresh = null;
                changed = true;
            }
            var current = _tokens ?? throw new NexusModsOAuthException("N 网登录状态已更改，请重试操作。", true);
            if (current.ExpiresAt > _time.GetUtcNow().AddSeconds(60)) return current.AccessToken;
            try
            {
                var refreshed = await oauthClient!.RefreshAsync(_options, current, token);
                _pendingRefresh = refreshed;
                await SaveTokensAsync(refreshed, token);
                _tokens = refreshed;
                _pendingRefresh = null;
                changed = true;
                return refreshed.AccessToken;
            }
            catch (NexusModsOAuthException ex) when (ex.RequiresLogin)
            {
                ClearAuthentication();
                _revision++;
                changed = true;
                if (credentials != null) await credentials.DeleteApiKeyAsync("nexusmods", token);
                throw;
            }
        }
        finally
        {
            _gate.Release();
            if (changed) AuthenticationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class SavedOAuthCredential
    {
        public required string ClientId { get; init; }
        public required string RedirectUri { get; init; }
        public required NexusModsOAuthTokens Tokens { get; init; }
        public override string ToString() => "Nexus Mods OAuth credential [redacted]";
    }
}
