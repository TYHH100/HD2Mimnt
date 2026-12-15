namespace HD2Mimnt.Core.Entities;

/// <summary>公开应用配置，可以随开源代码发布；桌面应用不使用 Client Secret。</summary>
public sealed record NexusModsOAuthOptions
{
    // 正式公开应用注册获批后填入分配的 Client ID；未获批前留空，Validate() 阻止登录。
    public const string DefaultClientId = "";
    // 必须与向 Nexus Mods 登记的回调地址逐字一致（含末尾 /）。
    public const string DefaultRedirectUri = "http://127.0.0.1:47821/oauth/nexus/callback/";
    public string ClientId { get; init; } = "";
    public string RedirectUri { get; init; } = DefaultRedirectUri;

    /// <summary>
    /// 发行构建固定使用代码中的公开配置与登记回调地址。
    /// 仅 Debug 构建允许用环境变量覆盖，便于开发与自动化测试。
    /// </summary>
    public static NexusModsOAuthOptions CreateApplicationDefault()
    {
#if DEBUG
        var clientId = Environment.GetEnvironmentVariable("HD2MIMNT_NEXUS_CLIENT_ID")?.Trim();
        var redirectUri = Environment.GetEnvironmentVariable("HD2MIMNT_NEXUS_REDIRECT_URI")?.Trim();
        return new()
        {
            ClientId = string.IsNullOrEmpty(clientId) ? DefaultClientId : clientId,
            RedirectUri = string.IsNullOrEmpty(redirectUri) ? DefaultRedirectUri : redirectUri
        };
#else
        return new();
#endif
    }

    public Uri Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId) || ClientId.Any(char.IsControl))
            throw new InvalidOperationException("尚未配置 Nexus Mods OAuth Client ID，请在应用注册获批后配置。");
        if (!Uri.TryCreate(RedirectUri, UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            uri.Host != "127.0.0.1" || uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || !uri.AbsolutePath.EndsWith('/'))
            throw new InvalidOperationException("OAuth 回调必须是带端口、以 / 结尾的 http://127.0.0.1/ 本机地址。");
        return uri;
    }
}
