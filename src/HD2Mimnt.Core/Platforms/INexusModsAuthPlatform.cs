using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Platforms;

/// <summary>
/// Nexus Mods 的认证与限速视图。主程序只通过该接口读写凭据状态与限速配额，
/// 具体的 OAuth 换取、请求头注入与限速解析由平台适配器实现。
/// </summary>
public interface INexusModsAuthPlatform
{
    /// <summary>当前是否持有可用的 OAuth 访问令牌。</summary>
    bool IsAuthenticated { get; }

    /// <summary>最近一次响应解析出的限速配额。</summary>
    NexusModsRateLimit RateLimit { get; }

    /// <summary>限速配额变化通知。</summary>
    event EventHandler? RateLimitChanged;

    /// <summary>写入 OAuth 令牌提供器（浏览器登录）。</summary>
    void SetOAuthAuthentication(Func<CancellationToken, Task<string>> tokenProvider);

    /// <summary>清除 OAuth 凭据，回到未登录状态。</summary>
    void ClearAuthentication();

    /// <summary>主动刷新限速配额。</summary>
    Task RefreshRateLimitAsync(CancellationToken cancellationToken = default);
}
