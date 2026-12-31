using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.ViewModels;
using Moq;

namespace HD2Mimnt.Tests.ViewModels;

/// <summary>
/// AI 服务设置页多配置（多套端点 + 密钥 + 模型）行为的单元测试。
/// </summary>
public sealed class AiTranslationSettingsViewModelTests : IDisposable
{
    private readonly string _rootDirectory;
    private readonly FakeProviderConfigRepository _repository = new();
    private readonly Mock<IAIService> _ai = new();
    private readonly AiTranslationSettingsViewModel _viewModel;

    public AiTranslationSettingsViewModelTests()
    {
        _rootDirectory = Path.Combine(Path.GetTempPath(), $"hd2mimnt-ai-profiles-{Guid.NewGuid():N}");
        _ai.Setup(service => service.ListModelsAsync(
                It.IsAny<AIProviderConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AIProviderModelsResult { Success = false, Error = "skip" });
        _ai.Setup(service => service.TestConnectionDetailedAsync(
                It.IsAny<AIProviderConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AIResponse { Success = true, Content = "OK" });
        _viewModel = new AiTranslationSettingsViewModel(
            _ai.Object, _repository, new SettingsService(_rootDirectory));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    [Fact]
    public async Task LoadAsync_WithoutConfigs_ShowsBlankEditableProfile()
    {
        await _viewModel.LoadAsync();

        Assert.Empty(_repository.Items);
        Assert.NotNull(_viewModel.SelectedProfile);
        Assert.Equal("default", _viewModel.SelectedProfile!.Id);
        Assert.Equal("https://api.openai.com/v1/chat/completions", _viewModel.Endpoint);
        Assert.Equal("gpt-4o-mini", _viewModel.Model);
        Assert.True(_viewModel.CanActivateProfile);
    }

    [Fact]
    public async Task SaveAsync_WithoutExistingConfigs_CreatesAndActivatesDefault()
    {
        await _viewModel.LoadAsync();
        FillValidFields(apiKey: "key-1");

        var saved = await _viewModel.SaveAsync();

        Assert.True(saved);
        var config = Assert.Single(_repository.Items);
        Assert.Equal("default", config.Id);
        Assert.True(config.IsEnabled);
        Assert.Equal("key-1", config.ApiKey);
        Assert.False(_viewModel.CanActivateProfile);
    }

    [Fact]
    public async Task SaveAsync_SecondProfile_DoesNotChangeActiveProfile()
    {
        SeedConfig("default", "profile-a", isEnabled: true, model: "model-a", apiKey: "key-a");
        await _viewModel.LoadAsync();

        _viewModel.NewProfileCommand.Execute(null);
        FillValidFields(apiKey: "key-b");
        _viewModel.Model = "model-b";

        var saved = await _viewModel.SaveAsync();

        Assert.True(saved);
        Assert.Equal(2, _repository.Items.Count);
        Assert.True(_repository.Items.Single(item => item.Id == "default").IsEnabled);
        Assert.False(_repository.Items.Single(item => item.Id != "default").IsEnabled);
    }

    [Fact]
    public async Task ActivateProfileAsync_SavesAndSwitchesActiveProfile()
    {
        SeedConfig("default", "profile-a", isEnabled: true, model: "model-a", apiKey: "key-a");
        await _viewModel.LoadAsync();

        _viewModel.NewProfileCommand.Execute(null);
        FillValidFields(apiKey: "key-b");
        _viewModel.Model = "model-b";
        await _viewModel.SaveAsync();

        await _viewModel.ActivateProfileCommand.ExecuteAsync(null);

        var active = _repository.Items.Single(item => item.IsEnabled);
        Assert.NotEqual("default", active.Id);
        Assert.Equal("model-b", active.Model);
        Assert.Equal("key-b", active.ApiKey);
        // 活动配置的“设为使用中”按钮应随之失效
        Assert.False(_viewModel.CanActivateProfile);
    }

    [Fact]
    public async Task DeleteProfileAsync_WhenActiveDeleted_FallsBackToRemainingConfig()
    {
        SeedConfig("default", "profile-a", isEnabled: true, model: "model-a", apiKey: "key-a");
        SeedConfig("profile-2", "profile-b", isEnabled: false, model: "model-b", apiKey: "key-b");
        await _viewModel.LoadAsync();

        _viewModel.SelectedProfile = _viewModel.Profiles.Single(choice => choice.Id == "profile-2");
        await _viewModel.DeleteProfileCommand.ExecuteAsync(null);

        var remaining = Assert.Single(_repository.Items);
        Assert.Equal("default", remaining.Id);
        Assert.True(remaining.IsEnabled);
        Assert.Equal("default", _viewModel.SelectedProfile!.Id);
        Assert.Equal("model-a", _viewModel.Model);
    }

    [Fact]
    public async Task DeleteProfileAsync_WhenLastDeleted_ReturnsToBlankEditableProfile()
    {
        SeedConfig("default", "profile-a", isEnabled: true, model: "model-a", apiKey: "key-a");
        await _viewModel.LoadAsync();

        await _viewModel.DeleteProfileCommand.ExecuteAsync(null);

        Assert.Empty(_repository.Items);
        Assert.Equal("default", _viewModel.SelectedProfile!.Id);
        Assert.Equal("gpt-4o-mini", _viewModel.Model);
    }

    [Fact]
    public async Task NewProfileCommand_GeneratesDistinctUnsavedProfile()
    {
        SeedConfig("default", "profile-a", isEnabled: true, model: "model-a", apiKey: "key-a");
        await _viewModel.LoadAsync();

        _viewModel.NewProfileCommand.Execute(null);

        Assert.Equal(2, _viewModel.Profiles.Count);
        Assert.NotNull(_viewModel.SelectedProfile);
        Assert.NotEqual("default", _viewModel.SelectedProfile!.Id);
        Assert.DoesNotContain(_viewModel.SelectedProfile.Id, _repository.Items.Select(item => item.Id));
    }

    private void FillValidFields(string apiKey)
    {
        _viewModel.Endpoint = "https://api.example.com/v1/chat/completions";
        _viewModel.Model = "model-x";
        _viewModel.ApiKey = apiKey;
    }

    private void SeedConfig(string id, string name, bool isEnabled, string model, string apiKey)
    {
        _repository.Items.Add(new AIProviderConfig
        {
            Id = id,
            Name = name,
            Type = HD2Mimnt.Core.Enums.AIProviderType.OpenAI,
            ApiEndpoint = "https://api.example.com/v1/chat/completions",
            ApiKey = apiKey,
            Model = model,
            IsEnabled = isEnabled,
            MaxTokens = 4000,
            Temperature = 0.2,
            CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>内存版配置仓库，行为与 AIProviderConfigRepository 对齐（SetActive 互斥启用）。</summary>
    private sealed class FakeProviderConfigRepository : IAIProviderConfigRepository
    {
        public List<AIProviderConfig> Items { get; } = [];

        public Task<AIProviderConfig?> GetActiveProviderAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Items.FirstOrDefault(item => item.IsEnabled));

        public Task<List<AIProviderConfig>> GetAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Items.ToList());

        public Task<AIProviderConfig?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(Items.FirstOrDefault(item => item.Id == id));

        public Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult(Items.Any(item => item.Id == id));

        public Task AddAsync(AIProviderConfig config, CancellationToken cancellationToken = default)
        {
            Items.Add(config);
            return Task.CompletedTask;
        }

        public Task UpdateAsync(AIProviderConfig config, CancellationToken cancellationToken = default)
        {
            var index = Items.FindIndex(item => item.Id == config.Id);
            if (index >= 0)
            {
                Items[index] = config;
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
        {
            Items.RemoveAll(item => item.Id == id);
            return Task.CompletedTask;
        }

        public Task SetActiveProviderAsync(string id, CancellationToken cancellationToken = default)
        {
            foreach (var item in Items)
            {
                item.IsEnabled = item.Id == id;
            }

            return Task.CompletedTask;
        }

        public Task<int> MigrateAllPlainKeysAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(0);
    }
}
