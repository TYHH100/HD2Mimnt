using System.Globalization;
using System.Text.Json;
using HD2Mimnt.Application.Cli;
using HD2Mimnt.Application.Localization;
using HD2Mimnt.Application.Services;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.Tests.Services;

public sealed class McpSupportServiceTests
{
    [Fact]
    public void Constructor_ShouldBuildStdioClientConfigurationWithDataScope()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hd2mimnt-mcp-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var agentPath = Path.Combine(root, "HD2Mimnt.Agent.exe");
            File.WriteAllText(agentPath, string.Empty);
            var service = new McpSupportService(agentPath, root);

            Assert.True(service.IsAvailable);
            Assert.Equal(CliCommandCatalog.Build().Commands.Count, service.ToolCount);
            Assert.True(service.ConfirmationToolCount > 0);
            using var document = JsonDocument.Parse(service.ConfigurationJson);
            var server = document.RootElement.GetProperty("mcpServers").GetProperty("hd2mimnt");
            Assert.Equal(agentPath, server.GetProperty("command").GetString());
            Assert.Equal("mcp", server.GetProperty("args")[0].GetString());
            Assert.Equal(root, server.GetProperty("env").GetProperty("HD2MIMNT_DATA_PATH").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Constructor_WithoutDataScope_ShouldNotOverrideClientEnvironment()
    {
        var service = new McpSupportService(@"C:\Tools\HD2Mimnt.Agent.exe");

        Assert.False(service.IsAvailable);
        using var document = JsonDocument.Parse(service.ConfigurationJson);
        var server = document.RootElement.GetProperty("mcpServers").GetProperty("hd2mimnt");
        Assert.False(server.TryGetProperty("env", out _));
    }

    [Fact]
    public void Localization_ShouldProvideMcpPageInEverySupportedLanguage()
    {
        var catalog = new TranslationCatalog();
        foreach (var culture in new[] { "en-US", "zh-CN", "zh-TW" })
        {
            var info = CultureInfo.GetCultureInfo(culture);
            foreach (var key in new[]
                     {
                         "UI.McpSupport", "UI.McpSupportDescription", "UI.McpSupportConfigurationHint",
                         "UI.McpSupportConfirmationHint", "UI.McpSupportGuiHint", "UI.McpConfigurationCopied"
                     })
                Assert.NotEqual(key, catalog.GetString(key, info));
        }
    }

    [Fact]
    public void MoreViewModel_ShouldExposeMcpCategoryIndependently()
    {
        var viewModel = new MoreViewModel { SelectedCategory = "MCP 支持" };

        Assert.True(viewModel.IsMcpVisible);
        Assert.False(viewModel.IsPluginsVisible);
        Assert.Contains("MCP 支持", viewModel.Categories);
    }
}
