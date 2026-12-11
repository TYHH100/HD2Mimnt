namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// 可用个人 API Key 登录的平台。Application 通过它读取认证状态和切换密钥，
/// 不依赖具体平台适配器；密钥格式校验用 <see cref="Platforms.ApiKeyFormat.Validate"/>。
/// </summary>
public interface IApiKeyPlatform
{
    bool IsAuthenticated { get; }

    void SetApiKey(string apiKey);

    void ClearApiKey();
}
