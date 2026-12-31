using System.Text.Json;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IPC;
using Moq;
using Xunit;
using PluginCommandDescriptor = HD2Mimnt.PluginSDK.PluginCommandDescriptor;
using PluginManifest = HD2Mimnt.PluginSDK.PluginManifest;
using PluginPermissionMode = HD2Mimnt.PluginSDK.PluginPermissionMode;

namespace HD2Mimnt.Tests.Services;

public class PluginServiceAuditTests : IDisposable
{
    private readonly Mock<IPluginRepository> _pluginRepo = new();
    private readonly Mock<IPluginPermissionRepository> _permissionRepo = new();
    private readonly Mock<IPluginExecutionRepository> _executionRepo = new();
    private readonly Mock<IPluginHostManager> _hostManager = new();
    private readonly CapturingAuditService _auditService = new();
    private readonly PluginAuditContext _auditContext = new();
    private readonly PluginService _service;
    private readonly string _tempManifestPath;

    public PluginServiceAuditTests()
    {
        _service = new PluginService(
            _pluginRepo.Object,
            _permissionRepo.Object,
            _executionRepo.Object,
            _hostManager.Object,
            auditService: _auditService,
            auditContext: _auditContext);

        _tempManifestPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "plugin.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_tempManifestPath)!);
    }

    public void Dispose()
    {
        try
        {
            var directory = Path.GetDirectoryName(_tempManifestPath);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private async Task<Plugin> SeedPluginAsync(string pluginId, string command, string? requiredPermission = null)
    {
        var manifest = new PluginManifest
        {
            Id = pluginId,
            Name = "Audit Plugin",
            Version = "1.0.0",
            Assembly = "AuditPlugin.dll",
            EntryType = "AuditPlugin.Entry",
            PermissionMode = PluginPermissionMode.Sandbox,
            Commands = new List<PluginCommandDescriptor>
            {
                new() { Name = command, DisplayName = command, RequiredPermission = requiredPermission }
            },
            Events = new List<string> { "mod.imported" }
        };
        await File.WriteAllTextAsync(_tempManifestPath, JsonSerializer.Serialize(manifest));

        var plugin = new Plugin
        {
            Id = pluginId,
            Name = "Audit Plugin",
            Enabled = true,
            ManifestPath = _tempManifestPath,
            PermissionMode = "Sandbox"
        };
        _pluginRepo.Setup(r => r.GetByIdAsync(pluginId, It.IsAny<CancellationToken>())).ReturnsAsync(plugin);
        _executionRepo.Setup(r => r.AddAsync(It.IsAny<PluginExecutionHistory>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _executionRepo.Setup(r => r.UpdateAsync(It.IsAny<PluginExecutionHistory>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _pluginRepo.Setup(r => r.UpdateAsync(It.IsAny<Plugin>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _hostManager.Setup(h => h.StopPluginAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return plugin;
    }

    [Fact]
    public async Task ExecutePluginCommandAsync_RecordsSuccess_AndScopesTraceForChildCalls()
    {
        const string pluginId = "audit.command.plugin";
        await SeedPluginAsync(pluginId, "greet");

        string? traceDuringHostCall = null;
        _hostManager.Setup(h => h.GetRunningPlugins()).Returns(new List<PluginHostInfo>
        {
            new() { PluginId = pluginId, IsRunning = true }
        });
        _hostManager.Setup(h => h.ExecutePluginCommandAsync(pluginId, "greet", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                traceDuringHostCall = _auditContext.CurrentTraceId(pluginId);
                return PluginOperationResult.SuccessResult("ok");
            });

        var result = await _service.ExecutePluginCommandAsync(pluginId, "greet");

        Assert.True(result.Success);
        var entry = Assert.Single(_auditService.Entries);
        Assert.Equal(PluginAuditKinds.Command, entry.Kind);
        Assert.Equal("greet", entry.Action);
        Assert.Equal(PluginAuditStatuses.Success, entry.Status);
        Assert.Equal(entry.Id, entry.TraceId);
        Assert.Equal(entry.TraceId, traceDuringHostCall);
        Assert.Null(_auditContext.CurrentTraceId(pluginId));
    }

    [Fact]
    public async Task ExecutePluginCommandAsync_UiPayload_IsRecordedAsUiOperation()
    {
        const string pluginId = "audit.ui.plugin";
        await SeedPluginAsync(pluginId, "submit");

        _hostManager.Setup(h => h.GetRunningPlugins()).Returns(new List<PluginHostInfo>
        {
            new() { PluginId = pluginId, IsRunning = true }
        });
        const string arguments = "{\"name\":\"demo\",\"ui\":{\"actionId\":\"webView.invoke\"}}";
        _hostManager.Setup(h => h.ExecutePluginCommandAsync(pluginId, "submit", arguments, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.SuccessResult("done"));

        var result = await _service.ExecutePluginCommandAsync(pluginId, "submit", arguments);

        Assert.True(result.Success);
        var entry = Assert.Single(_auditService.Entries);
        Assert.Equal(PluginAuditKinds.Ui, entry.Kind);
        Assert.Contains("界面操作", entry.Summary);
        Assert.Contains("webView.invoke", entry.Summary);
        Assert.Contains("\"origin\":\"ui\"", entry.DetailJson);
    }

    [Fact]
    public async Task ExecutePluginCommandAsync_UndeclaredCommand_RecordsDenied()
    {
        const string pluginId = "audit.denied.plugin";
        await SeedPluginAsync(pluginId, "greet");

        var result = await _service.ExecutePluginCommandAsync(pluginId, "unlisted");

        Assert.False(result.Success);
        var entry = Assert.Single(_auditService.Entries);
        Assert.Equal(PluginAuditKinds.Command, entry.Kind);
        Assert.Equal("unlisted", entry.Action);
        Assert.Equal(PluginAuditStatuses.Denied, entry.Status);
        Assert.Contains("未声明", entry.Summary);
    }

    [Fact]
    public async Task ExecutePluginCommandAsync_MissingPermission_RecordsDenied()
    {
        const string pluginId = "audit.permission.plugin";
        await SeedPluginAsync(pluginId, "restricted", requiredPermission: "mods.read");
        _permissionRepo.Setup(r => r.GetByPluginIdAsync(pluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginPermission>());

        var result = await _service.ExecutePluginCommandAsync(pluginId, "restricted");

        Assert.False(result.Success);
        var entry = Assert.Single(_auditService.Entries);
        Assert.Equal(PluginAuditStatuses.Denied, entry.Status);
        Assert.Contains("缺少权限", entry.Summary);
    }

    [Fact]
    public async Task ExecutePluginCommandAsync_HostFailure_RecordsFailed()
    {
        const string pluginId = "audit.failed.plugin";
        await SeedPluginAsync(pluginId, "greet");
        _hostManager.Setup(h => h.GetRunningPlugins()).Returns(new List<PluginHostInfo>
        {
            new() { PluginId = pluginId, IsRunning = true }
        });
        _hostManager.Setup(h => h.ExecutePluginCommandAsync(pluginId, "greet", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.ErrorResult("boom"));

        var result = await _service.ExecutePluginCommandAsync(pluginId, "greet");

        Assert.False(result.Success);
        var entry = Assert.Single(_auditService.Entries);
        Assert.Equal(PluginAuditStatuses.Failed, entry.Status);
        Assert.Contains("boom", entry.Summary);
    }

    [Fact]
    public async Task ExecutePluginEventAsync_MissingEventPermission_RecordsDenied()
    {
        const string pluginId = "audit.event.plugin";
        await SeedPluginAsync(pluginId, "greet");
        _permissionRepo.Setup(r => r.GetByPluginIdAsync(pluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginPermission>());

        var result = await _service.ExecutePluginEventAsync(pluginId, "mod.imported", "{\"id\":\"1\"}");

        Assert.False(result.Success);
        var entry = Assert.Single(_auditService.Entries);
        Assert.Equal(PluginAuditKinds.Event, entry.Kind);
        Assert.Equal("mod.imported", entry.Action);
        Assert.Equal(PluginAuditStatuses.Denied, entry.Status);
    }

    [Fact]
    public async Task SetPermissionModeAsync_RecordsSecurityAudit()
    {
        const string pluginId = "audit.mode.plugin";
        var plugin = await SeedPluginAsync(pluginId, "greet");

        var result = await _service.SetPermissionModeAsync(pluginId, "FullAccess");

        Assert.True(result.Success);
        var entry = Assert.Single(_auditService.Entries);
        Assert.Equal(PluginAuditKinds.Security, entry.Kind);
        Assert.Equal("permission.mode", entry.Action);
        Assert.Equal(PluginAuditStatuses.Success, entry.Status);
        Assert.True(entry.IsSensitive);
        Assert.Contains("Sandbox", entry.Summary);
        Assert.Contains("FullAccess", entry.Summary);
        Assert.Equal("FullAccess", plugin.PermissionMode);
    }

    [Fact]
    public async Task RecordUiOperationAsync_RecordsUiEntry()
    {
        await _service.RecordUiOperationAsync(
            "audit.ui.entry",
            PluginAuditKinds.Theme,
            "theme.apply",
            "应用主题 Demo",
            "{\"theme\":\"Demo\"}");

        var entry = Assert.Single(_auditService.Entries);
        Assert.Equal(PluginAuditKinds.Theme, entry.Kind);
        Assert.Equal("theme.apply", entry.Action);
        Assert.Equal(PluginAuditStatuses.Success, entry.Status);
        Assert.Equal(entry.Id, entry.TraceId);
    }

    [Fact]
    public async Task AuditQueries_DelegateToAuditService()
    {
        _auditService.Entries.Add(new PluginAuditEntry
        {
            PluginId = "audit.query.plugin",
            Kind = PluginAuditKinds.Command,
            Action = "greet"
        });

        var entries = await _service.GetAuditEntriesAsync("audit.query.plugin", 0);
        var integrity = await _service.VerifyAuditIntegrityAsync("audit.query.plugin");

        Assert.Single(entries);
        Assert.True(integrity.Valid);
    }

    private sealed class CapturingAuditService : IPluginAuditService
    {
        public List<PluginAuditEntry> Entries { get; } = new();

        public Task RecordAsync(PluginAuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(entry.PluginId)) return Task.CompletedTask;
            if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(entry.TraceId)) entry.TraceId = entry.Id;
            Entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task<List<PluginAuditEntry>> GetEntriesAsync(string pluginId, int limit = 0, int offset = 0, CancellationToken cancellationToken = default)
        {
            var query = Entries.Where(e => e.PluginId == pluginId).Skip(offset);
            if (limit > 0) query = query.Take(limit);
            return Task.FromResult(query.ToList());
        }

        public Task<int> TrimAsync(string pluginId, int keepLatest, CancellationToken cancellationToken = default)
        {
            var list = Entries.Where(e => e.PluginId == pluginId).ToList();
            var removeCount = keepLatest <= 0 ? list.Count : Math.Max(0, list.Count - keepLatest);
            var removeIds = (keepLatest <= 0 ? list : list.Take(removeCount)).Select(e => e.Id).ToHashSet();
            Entries.RemoveAll(e => removeIds.Contains(e.Id));
            return Task.FromResult(removeCount);
        }

        public Task<PluginAuditIntegrity> VerifyIntegrityAsync(string pluginId, CancellationToken cancellationToken = default)
            => Task.FromResult(PluginAuditIntegrity.Ok(Entries.Count(e => e.PluginId == pluginId)));
    }
}
