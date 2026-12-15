using System.Net;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Platforms.AyakaMods;

namespace HD2Mimnt.Tests.Platforms;

/// <summary>2026-12-15 线上响应：版本对象不再包含 files[]，详情新增 description_parsed。</summary>
public sealed partial class AyakaModsPlatformTests
{
    private const string LiveMod = """{"mod":{"mod_id":4260,"game_id":119,"title":"HD2Runtime","username":"SkyeShade","version":"v0.40.1","last_update":1792422683,"download_count":18721,"can_download":false,"mod_type":"download","external_url":"https://github.com/SkyeShade/HD2Runtime","description":"[B]HD2Runtime[/B]\n[URL]https://hf-mod.com[/URL]","description_parsed":"<p>HD2Runtime &amp; runtime</p>\n<br />\n<h2 class=\"bbHeading\"><a class=\"u-anchorTarget\" name=\"-features\"></a>Features</h2>\n<ul><li>One &lt;test&gt;</li><li>Two</li></ul>","User":{"view_url":"https://ayakamods.com/members/skyeshade.400503/"}}}""";

    private const string LiveVersions = """{"versions":[{"can_download":false,"mod_id":4260,"mod_version_id":8922,"release_date":1792422683,"version_string":"v0.40.1","version_state":"visible","view_url":"https://ayakamods.com/mods/hd2runtime.4260/version/8922/"},{"can_download":false,"mod_id":4260,"mod_version_id":8348,"release_date":1792007250,"version_string":"v0.40.0","version_state":"visible","view_url":"https://ayakamods.com/mods/hd2runtime.4260/version/8348/"},{"can_download":false,"mod_id":4260,"mod_version_id":8000,"release_date":1791000000,"version_string":"v0.39.0","files":[]}]}""";

    [Fact]
    public async Task VersionsWithoutFiles_ShouldExposeVersionEntriesAndPlainTextDescription()
    {
        using var handler = new Handler(request => Json(request.RequestUri!.AbsolutePath.EndsWith("/versions/") ? LiveVersions : LiveMod));
        using var client = new HttpClient(handler);
        using var platform = new AyakaModsPlatformAdapter(client);
        platform.SetApiKey("test-key");

        var info = await platform.GetModInfoAsync("4260");
        Assert.Equal("HD2Runtime", info.Name);
        Assert.Equal("v0.40.1", info.Version);
        Assert.Equal("SkyeShade", info.Author);
        Assert.Equal("https://ayakamods.com/members/skyeshade.400503/", info.AuthorUrl);
        Assert.Equal("HD2Runtime & runtime\n\nFeatures\n\n- One <test>\n- Two", info.Description);

        var files = await platform.GetFilesAsync("4260");
        Assert.Equal(new[] { "ayaka-file:8922", "ayaka-file:8348", "ayaka-file:8000" }, files.Select(file => file.Id));
        Assert.Equal(new[] { "8922", "8348", "8000" }, files.Select(file => file.WebsiteFileId));
        Assert.Equal(new[] { "v0.40.1", "v0.40.0", "v0.39.0" }, files.Select(file => file.Version));
        Assert.All(files, file =>
        {
            Assert.Equal(file.Version, file.Name);
            Assert.Equal(file.Version, file.DisplayName);
            Assert.Equal("", file.FileName);
            Assert.Equal(0, file.Size);
            Assert.Equal("", file.DownloadUrl);
        });
        Assert.Equal("v0.40.0", Assert.Single(await platform.GetFilesAsync("4260", "v0.40.0")).Version);
        Assert.Equal(new[] { "v0.40.1", "v0.40.0", "v0.39.0" }, (await platform.GetVersionsAsync("4260")).Select(version => version.Version));
    }

    [Fact]
    public void DisplayName_ShouldPreferArchiveFileNameAndFallBackToEntryName()
    {
        var attachment = new PlatformModFile { Id = "ayaka-file:9:10", Name = "chosen.zip", FileName = @"C:\downloads\chosen.zip" };
        Assert.Equal("chosen.zip", attachment.DisplayName);
        var versionEntry = new PlatformModFile { Id = "ayaka-file:8922", Name = "v0.40.1", FileName = "" };
        Assert.Equal("v0.40.1", versionEntry.DisplayName);
    }

    [Fact]
    public async Task Download_VersionEntry_ShouldRequestVersionRouteWithoutFileParameter()
    {
        var root = Path.Combine(Path.GetTempPath(), "HD2Mimnt-Ayaka-" + Guid.NewGuid().ToString("N"));
        using var api = new Handler(request => Json(request.RequestUri!.AbsolutePath.EndsWith("/versions/") ? LiveVersions : LiveMod));
        using var download = new Handler(request =>
        {
            if (request.RequestUri!.Host == "ayakamods.com")
            {
                Assert.Equal("/api/mod-versions/8922/download", request.RequestUri.PathAndQuery);
                return new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://files.example.test/runtime.zip?signature=not-persisted") } };
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };
        });
        using var client = new HttpClient(api);
        using var platform = new AyakaModsPlatformAdapter(client, new Options(), root, root, download);
        platform.SetApiKey("test-key");
        try
        {
            await using (var stream = await platform.DownloadFileAsync("4260", "ayaka-file:8922"))
            {
                using var output = new MemoryStream();
                await stream.CopyToAsync(output);
                Assert.Equal(new byte[] { 1, 2, 3 }, output.ToArray());
            }
            Assert.Equal("test-key", download.Requests[0].Key);
            Assert.Null(download.Requests[1].Key);
            Assert.All(download.Requests, request => Assert.Null(request.Authorization));
            await Assert.ThrowsAsync<InvalidOperationException>(() => platform.DownloadFileAsync("4260", "ayaka-file:8922:999"));
            Assert.Equal(2, download.Requests.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
