using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Tests.Platforms;

[CollectionDefinition("EnvironmentOverrides", DisableParallelization = true)]
public sealed class EnvironmentOverridesCollection;

[Collection("EnvironmentOverrides")]
public sealed class NexusModsOAuthOptionsTests
{
    [Fact]
    public void CreateApplicationDefault_EnvironmentOverridesApplyOnlyToDebugBuilds()
    {
        const string clientId = "hd2mimnt-env-override";
        const string redirectUri = "http://127.0.0.1:49999/oauth/nexus/callback/";
        var originalClientId = Environment.GetEnvironmentVariable("HD2MIMNT_NEXUS_CLIENT_ID");
        var originalRedirectUri = Environment.GetEnvironmentVariable("HD2MIMNT_NEXUS_REDIRECT_URI");
        try
        {
            Environment.SetEnvironmentVariable("HD2MIMNT_NEXUS_CLIENT_ID", clientId);
            Environment.SetEnvironmentVariable("HD2MIMNT_NEXUS_REDIRECT_URI", redirectUri);
            var options = NexusModsOAuthOptions.CreateApplicationDefault();
#if DEBUG
            Assert.Equal(clientId, options.ClientId);
            Assert.Equal(redirectUri, options.RedirectUri);
#else
            // Release 构建必须忽略开发环境变量，只使用代码内的发行配置。
            Assert.Equal(NexusModsOAuthOptions.DefaultClientId, options.ClientId);
            Assert.Equal(NexusModsOAuthOptions.DefaultRedirectUri, options.RedirectUri);
#endif
        }
        finally
        {
            Environment.SetEnvironmentVariable("HD2MIMNT_NEXUS_CLIENT_ID", originalClientId);
            Environment.SetEnvironmentVariable("HD2MIMNT_NEXUS_REDIRECT_URI", originalRedirectUri);
        }
    }

    [Theory]
    [InlineData("https://example.com/oauth/nexus/callback/")]
    [InlineData("http://localhost:47821/oauth/nexus/callback/")]
    [InlineData("http://127.0.0.1/oauth/nexus/callback/")]
    [InlineData("http://127.0.0.1:47821/oauth/nexus/callback")]
    [InlineData("http://127.0.0.1:47821/oauth/nexus/callback/?next=1")]
    [InlineData("http://127.0.0.1:47821/oauth/nexus/callback/#fragment")]
    [InlineData("http://user:pass@127.0.0.1:47821/oauth/nexus/callback/")]
    public void Validate_NonLoopbackOrMalformedRedirect_ShouldBeRejected(string redirectUri)
    {
        var options = new NexusModsOAuthOptions { ClientId = "hd2mimnt-test", RedirectUri = redirectUri };
        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }
}
