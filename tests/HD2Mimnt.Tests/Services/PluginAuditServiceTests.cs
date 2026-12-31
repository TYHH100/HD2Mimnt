using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.Services;

public class PluginAuditServiceTests
{
    private readonly Mock<IPluginAuditRepository> _repository = new();
    private readonly PluginAuditService _service;
    private PluginAuditEntry? _captured;

    public PluginAuditServiceTests()
    {
        _repository
            .Setup(r => r.AddAsync(It.IsAny<PluginAuditEntry>(), It.IsAny<CancellationToken>()))
            .Callback<PluginAuditEntry, CancellationToken>((entry, _) => _captured = entry)
            .Returns(Task.CompletedTask);
        _service = new PluginAuditService(_repository.Object, new PluginSecretGuard());
    }

    [Fact]
    public async Task RecordAsync_RedactsSummaryAndDetail_AndMarksRedacted()
    {
        var entry = new PluginAuditEntry
        {
            PluginId = "demo.plugin",
            Kind = PluginAuditKinds.Command,
            Action = "greet",
            Summary = "password=demoPassValue",
            DetailJson = "{\"apiKey\":\"demoKeyValue\",\"command\":\"greet\"}"
        };

        await _service.RecordAsync(entry);

        Assert.NotNull(_captured);
        Assert.True(_captured!.IsRedacted);
        Assert.False(_captured.IsSensitive);
        Assert.DoesNotContain("demoPassValue", _captured.Summary);
        Assert.DoesNotContain("demoKeyValue", _captured.DetailJson);
        Assert.Contains("greet", _captured.DetailJson);
        Assert.False(string.IsNullOrWhiteSpace(_captured.Id));
        Assert.Equal(_captured.Id, _captured.TraceId);
        Assert.NotEqual(default, _captured.StartedAt);
    }

    [Theory]
    [InlineData(PluginAuditKinds.Ai, "ai.complete")]
    [InlineData(PluginAuditKinds.Storage, "writeFile")]
    [InlineData(PluginAuditKinds.Config, "set")]
    [InlineData(PluginAuditKinds.Security, "security.violation")]
    [InlineData(PluginAuditKinds.Data, "mods.readFile")]
    [InlineData(PluginAuditKinds.Data, "compat.getCompatibilityResults")]
    public async Task RecordAsync_SensitiveOperations_AreAutoClassified(string kind, string action)
    {
        await _service.RecordAsync(new PluginAuditEntry
        {
            PluginId = "demo.plugin",
            Kind = kind,
            Action = action,
            Summary = "demo"
        });

        Assert.NotNull(_captured);
        Assert.True(_captured!.IsSensitive);
    }

    [Fact]
    public async Task RecordAsync_OrdinaryDataRead_IsNotSensitive()
    {
        await _service.RecordAsync(new PluginAuditEntry
        {
            PluginId = "demo.plugin",
            Kind = PluginAuditKinds.Data,
            Action = "mods.getInstalledMods",
            Summary = "读取已安装模组列表"
        });

        Assert.NotNull(_captured);
        Assert.False(_captured!.IsSensitive);
    }

    [Fact]
    public async Task RecordAsync_EmptyPluginId_SkipsWrite()
    {
        await _service.RecordAsync(new PluginAuditEntry { PluginId = "", Kind = PluginAuditKinds.Ui, Action = "page.open" });

        Assert.Null(_captured);
        _repository.Verify(r => r.AddAsync(It.IsAny<PluginAuditEntry>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecordAsync_RepositoryFailure_DoesNotThrow()
    {
        _repository
            .Setup(r => r.AddAsync(It.IsAny<PluginAuditEntry>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db locked"));

        var exception = await Record.ExceptionAsync(() => _service.RecordAsync(new PluginAuditEntry
        {
            PluginId = "demo.plugin",
            Kind = PluginAuditKinds.Command,
            Action = "greet"
        }));

        Assert.Null(exception);
    }

    [Fact]
    public async Task GetEntriesAndVerify_DelegateToRepository()
    {
        var entries = new List<PluginAuditEntry> { new() { PluginId = "demo.plugin", Kind = "command", Action = "greet" } };
        _repository.Setup(r => r.GetByPluginIdAsync("demo.plugin", 0, 0, default)).ReturnsAsync(entries);
        _repository.Setup(r => r.VerifyChainAsync("demo.plugin", default)).ReturnsAsync(PluginAuditIntegrity.Ok(1));

        var loaded = await _service.GetEntriesAsync("demo.plugin", 0);
        var integrity = await _service.VerifyIntegrityAsync("demo.plugin");

        Assert.Single(loaded);
        Assert.True(integrity.Valid);
        Assert.Equal(1, integrity.EntryCount);
    }
}
