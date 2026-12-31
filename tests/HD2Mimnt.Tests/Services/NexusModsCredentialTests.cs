using HD2Mimnt.TestSupport;
using System.Security.Cryptography;
using System.Text;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Platforms;
using HD2Mimnt.Infrastructure.Repositories;
using Moq;

namespace HD2Mimnt.Tests.Services;

public sealed class NexusModsCredentialTests
{
    private static readonly NexusModsOAuthOptions Options = new() { ClientId = "hd2mimnt-test" };

    private static NexusModsTestService CreateService(IPlatformCredentialStore store, HttpClient client, INexusModsOAuthClient? oauth = null)
    {
        var registry = new PlatformRegistry();
        registry.RegisterPlatform(new NexusModsPlatformAdapter(client));
        return new(registry, store, oauth ?? new FakeOAuth(), Options);
    }

    [PlatformFact("Windows")]
    [Trait("Platform", "Windows")]
    public async Task Credentials_ShouldBeEncryptedRestoredAfterDatabaseReopenAndDeletedByLogout()
    {
        var root = Path.Combine(Path.GetTempPath(), "HD2Mimnt-Credentials-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "test.db");
        using var client = new HttpClient();
        try
        {
            using (var db = new HD2MimntDbContext(path))
            {
                await db.InitializeDatabaseAsync();
                var store = new PlatformCredentialStore(db);
                var auth = CreateService(store, client);
                await auth.LoginAsync(_ => { });
                Assert.True(auth.IsOAuthSignedIn);
                using var connection = await db.OpenConnectionAsync();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT ProtectedApiKey FROM PlatformCredentials";
                var ciphertext = Assert.IsType<byte[]>(await command.ExecuteScalarAsync());
                Assert.DoesNotContain("synthetic-access", Encoding.UTF8.GetString(ciphertext));
                command.CommandText = "SELECT COUNT(*) FROM PlatformCredentials";
                Assert.Equal(1L, await command.ExecuteScalarAsync());
                Assert.StartsWith("hd2mimnt-oauth-v1:", await store.ReadApiKeyAsync("nexusmods"));
            }
            Assert.DoesNotContain("synthetic-access", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)));
            using (var reopened = new HD2MimntDbContext(path))
            {
                await reopened.InitializeDatabaseAsync();
                var auth = CreateService(new PlatformCredentialStore(reopened), client);
                Assert.False(auth.IsAuthenticated);
                await auth.RestoreCredentialsAsync();
                Assert.True(auth.IsAuthenticated);
                Assert.True(auth.IsOAuthSignedIn);
                await auth.LogoutAsync();
                Assert.False(auth.IsAuthenticated);
                Assert.False(auth.IsOAuthSignedIn);
            }
            using var last = new HD2MimntDbContext(path);
            await last.InitializeDatabaseAsync();
            var finalAuth = CreateService(new PlatformCredentialStore(last), client);
            await finalAuth.RestoreCredentialsAsync();
            Assert.False(finalAuth.IsAuthenticated);
        }
        finally { Directory.Delete(root, true); }
    }

    [PlatformFact("Windows")]
    [Trait("Platform", "Windows")]
    public async Task CorruptedCredential_ShouldRejectRestoreAndAllowExplicitReplacement()
    {
        var root = Path.Combine(Path.GetTempPath(), "HD2Mimnt-Credentials-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var client = new HttpClient();
        try
        {
            using var db = new HD2MimntDbContext(Path.Combine(root, "test.db"));
            await db.InitializeDatabaseAsync();
            var store = new PlatformCredentialStore(db);
            var auth = CreateService(store, client);
            await auth.LoginAsync(_ => { });
            using var connection = await db.OpenConnectionAsync();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE PlatformCredentials SET ProtectedApiKey = X'010203'";
                await command.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAsync<CryptographicException>(() => auth.RestoreCredentialsAsync());
            Assert.False(auth.IsAuthenticated);
            Assert.False(auth.IsOAuthSignedIn);
            await auth.LoginAsync(_ => { });
            await auth.RestoreCredentialsAsync();
            Assert.True(auth.IsAuthenticated);
            Assert.StartsWith("hd2mimnt-oauth-v1:", await store.ReadApiKeyAsync("nexusmods"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PersistenceFailures_ShouldNotApplyUnauthenticatedStateOrDropExistingLogin()
    {
        using var handler = new CredentialHandler();
        using var client = new HttpClient(handler);
        var registry = new PlatformRegistry();
        var platform = new NexusModsPlatformAdapter(client);
        registry.RegisterPlatform(platform);

        var failingSave = new Mock<IPlatformCredentialStore>();
        failingSave.Setup(s => s.SaveApiKeyAsync("nexusmods", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Synthetic write failure"));
        var rejected = new NexusModsTestService(registry, failingSave.Object, new FakeOAuth(), Options);
        await Assert.ThrowsAsync<IOException>(() => rejected.LoginAsync(_ => { }));
        Assert.False(rejected.IsAuthenticated);

        var store = new Mock<IPlatformCredentialStore>();
        var auth = new NexusModsTestService(registry, store.Object, new FakeOAuth(), Options);
        await auth.LoginAsync(_ => { });
        store.Setup(s => s.DeleteApiKeyAsync("nexusmods", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Synthetic deletion failure"));
        await Assert.ThrowsAsync<IOException>(() => auth.LogoutAsync());
        Assert.True(auth.IsOAuthSignedIn);
        await platform.GetModInfoAsync("123");
        Assert.Equal("Bearer synthetic-access", handler.Authorization);
    }

    private static class FakeTokens
    {
        public static NexusModsOAuthTokens Create() => new()
        {
            AccessToken = "synthetic-access", RefreshToken = "synthetic-refresh",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30), UserName = "Tester", UserId = "123"
        };
    }

    private sealed class FakeOAuth : INexusModsOAuthClient
    {
        public Task<NexusModsOAuthTokens> LoginAsync(NexusModsOAuthOptions options, Action<Uri> openBrowser,
            CancellationToken cancellationToken = default) => Task.FromResult(FakeTokens.Create());
        public Task<NexusModsOAuthTokens> RefreshAsync(NexusModsOAuthOptions options, NexusModsOAuthTokens tokens,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Refresh not expected");
    }

    private sealed class CredentialHandler : HttpMessageHandler
    {
        public string? Authorization { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"id":"test-global-id","game_id":"553850","game_scoped_id":"123","name":"Test mod"}}""")
            });
        }
    }
}
