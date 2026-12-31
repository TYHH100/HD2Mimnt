using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Application.Services.AI;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.Localization;
using System.Collections.ObjectModel;

namespace HD2Mimnt.UI.ViewModels;

public sealed record AiTargetLanguageChoice(string Code, string DisplayName);

public sealed record AiThinkingEffortChoice(string Value, string DisplayName);

/// <summary>服务配置下拉项：DisplayName 已含“使用中”后缀（若为活动配置）。</summary>
public sealed record AiProfileChoice(string Id, string DisplayName);

/// <summary>
/// 设置页“AI 服务”分类：支持保存多套服务配置（端点 + 密钥 + 模型），同一时间只有一套在使用。
/// 下拉框选中的是编辑目标；密钥仍由数据层按配置 Id 用 DPAPI 加密。
/// </summary>
public partial class AiTranslationSettingsViewModel : ObservableObject
{
    /// <summary>首个配置沿用历史固定 Id，保持旧数据（单配置时代）兼容。</summary>
    private const string DefaultConfigId = "default";

    private readonly IAIService _ai;
    private readonly IAIProviderConfigRepository _repository;
    private readonly SettingsService _settings;
    private List<AIProviderConfig> _configs = [];   // 最近一次加载的配置缓存（含解密后的密钥）
    private string _editingId = DefaultConfigId;    // 当前编辑目标（可能尚未保存）
    private string? _activeId;                      // 当前“使用中”的配置 Id
    private string? _savedApiKey;
    private string? _loadedProviderType;
    private bool _loading;
    private bool _suppressProfileLoad;

    [ObservableProperty] private string _providerType = nameof(AIProviderType.OpenAI);
    [ObservableProperty] private string _endpoint = string.Empty;
    [ObservableProperty] private string _model = string.Empty;
    [ObservableProperty] private string _apiKey = string.Empty;
    [ObservableProperty] private bool _hasSavedApiKey;
    [ObservableProperty] private bool _enableThinking;
    [ObservableProperty] private string _thinkingEffort = "medium";
    [ObservableProperty] private string _balanceText = string.Empty;
    [ObservableProperty] private string _configName = string.Empty;
    [ObservableProperty] private AiProfileChoice? _selectedProfile;
    [ObservableProperty] private AiTargetLanguageChoice _selectedTargetLanguage = TargetLanguages[0];
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _isBusy;

    public static IReadOnlyList<string> ProviderTypes { get; } =
    [
        nameof(AIProviderType.OpenAI),
        nameof(AIProviderType.Claude),
        nameof(AIProviderType.DeepSeek),
        nameof(AIProviderType.Agnes),
        nameof(AIProviderType.LocalLLM),
        nameof(AIProviderType.Custom)
    ];

    public static IReadOnlyList<AiTargetLanguageChoice> TargetLanguages { get; } = new[]
    {
        new AiTargetLanguageChoice("zh-CN", "简体中文"),
        new AiTargetLanguageChoice("zh-TW", "繁體中文"),
        new AiTargetLanguageChoice("en-US", "English"),
        new AiTargetLanguageChoice("ja-JP", "日本語"),
        new AiTargetLanguageChoice("ko-KR", "한국어")
    };

    public ObservableCollection<string> AvailableModels { get; } = new();

    public ObservableCollection<AiThinkingEffortChoice> ThinkingEfforts { get; } = new();

    public ObservableCollection<AiProfileChoice> Profiles { get; } = new();

    public bool ShowThinking => ParseProviderType() != AIProviderType.LocalLLM;

    public bool ShowThinkingEffort => EnableThinking && ThinkingEfforts.Count > 0;

    public bool ShowBalance => ProviderType == nameof(AIProviderType.DeepSeek);

    public bool CanActivateProfile => SelectedProfile != null && SelectedProfile.Id != _activeId;

    public string ApiKeyHint => HasSavedApiKey && IsSameProviderAsSaved
        ? UiLocalization.Current["Settings.AiTranslation.ApiKeySaved"]
        : UiLocalization.Current["Settings.AiTranslation.ApiKeyHint"];

    public AiTranslationSettingsViewModel(
        IAIService ai,
        IAIProviderConfigRepository repository,
        SettingsService settings)
    {
        _ai = ai;
        _repository = repository;
        _settings = settings;
        ApplyDefaults(ProviderType);
        UpdateThinkingChoices();
    }

    partial void OnProviderTypeChanged(string value)
    {
        OnPropertyChanged(nameof(ShowBalance));
        OnPropertyChanged(nameof(ApiKeyHint));
        if (_loading) return;
        ApplyDefaults(value);
        UpdateThinkingChoices();
        ResetProbeResults();
    }

    partial void OnHasSavedApiKeyChanged(bool value) => OnPropertyChanged(nameof(ApiKeyHint));

    partial void OnEnableThinkingChanged(bool value) => OnPropertyChanged(nameof(ShowThinkingEffort));

    partial void OnSelectedProfileChanged(AiProfileChoice? value)
    {
        if (_loading || _suppressProfileLoad || value == null) return;
        if (value.Id == _editingId) return;
        LoadEditingProfile(value.Id);
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        _loading = true;
        IsBusy = true;
        try
        {
            _configs = await _repository.GetAllAsync(cancellationToken);
            _activeId = _configs.FirstOrDefault(config => config.IsEnabled)?.Id;
            _editingId = _activeId
                         ?? _configs.FirstOrDefault()?.Id
                         ?? DefaultConfigId;
            LoadEditingProfile(_editingId);
            RebuildProfileChoices();

            var code = _settings.GetSetting(
                SettingKeys.AiTranslationTargetLanguage, OptionTranslationService.DefaultTargetLanguage);
            SelectedTargetLanguage = TargetLanguages.FirstOrDefault(
                language => language.Code.Equals(code, StringComparison.OrdinalIgnoreCase)) ?? TargetLanguages[0];
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            _loading = false;
            IsBusy = false;
        }
    }

    public async Task<bool> SaveAsync(CancellationToken cancellationToken = default)
    {
        if (!ValidateEndpoint())
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            StatusMessage = UiLocalization.Current["Settings.AiTranslation.InvalidModel"];
            return false;
        }

        var type = ParseProviderType();
        ThinkingEffort = NormalizeThinkingEffort(type, ThinkingEffort);
        if (RequiresApiKey(type) && string.IsNullOrWhiteSpace(ResolveApiKey()))
        {
            StatusMessage = UiLocalization.Current["Settings.AiTranslation.MissingApiKey"];
            return false;
        }

        IsBusy = true;
        try
        {
            var existing = await _repository.GetByIdAsync(_editingId, cancellationToken);
            if (existing == null)
            {
                var config = new AIProviderConfig
                {
                    Id = _editingId,
                    Name = ResolveProfileName(),
                    Type = type,
                    ApiEndpoint = Endpoint.Trim(),
                    ApiKey = ApiKey.Trim(),
                    Model = Model.Trim(),
                    // 无活动配置时新保存的配置立即启用；否则保持禁用，由“设为使用中”切换。
                    IsEnabled = _activeId == null || _activeId == _editingId,
                    MaxTokens = 4000,
                    Temperature = 0.2,
                    EnableThinking = EnableThinking,
                    ThinkingEffort = ThinkingEffort,
                    CreatedAt = DateTime.UtcNow
                };
                await _repository.AddAsync(config, cancellationToken);
                _configs.RemoveAll(item => item.Id == _editingId);
                _configs.Add(config);
                if (config.IsEnabled)
                {
                    _activeId = _editingId;
                }
            }
            else
            {
                existing.Name = ResolveProfileName();
                existing.Type = type;
                existing.ApiEndpoint = Endpoint.Trim();
                existing.Model = Model.Trim();
                existing.Temperature = 0.2;
                existing.EnableThinking = EnableThinking;
                existing.ThinkingEffort = ThinkingEffort;
                // IsEnabled 保留库中的值：编辑非活动配置不会把它顶成活动配置。
                if (!string.IsNullOrWhiteSpace(ApiKey))
                    existing.ApiKey = ApiKey.Trim();
                await _repository.UpdateAsync(existing, cancellationToken);
                var index = _configs.FindIndex(item => item.Id == _editingId);
                if (index >= 0)
                {
                    _configs[index] = existing;
                }
            }

            if (_activeId == _editingId || _activeId == null)
            {
                await _repository.SetActiveProviderAsync(_editingId, cancellationToken);
                _activeId = _editingId;
            }

            await _settings.SetSettingAsync(
                SettingKeys.AiTranslationTargetLanguage, SelectedTargetLanguage.Code);

            if (!string.IsNullOrWhiteSpace(ApiKey))
            {
                _savedApiKey = ApiKey.Trim();
                HasSavedApiKey = true;
                ApiKey = string.Empty;
            }

            _loadedProviderType = ProviderType;
            OnPropertyChanged(nameof(ApiKeyHint));
            RebuildProfileChoices();
            StatusMessage = UiLocalization.Current["Settings.AiTranslation.Saved"];
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        if (!await SaveAsync())
            return;

        IsBusy = true;
        try
        {
            // 测试当前编辑目标而不是活动配置，否则编辑非活动配置时会测错对象。
            var result = await _ai.TestConnectionDetailedAsync(BuildProbeConfig());
            if (!result.Success)
            {
                StatusMessage = string.IsNullOrWhiteSpace(result.Error)
                    ? UiLocalization.Current["Settings.AiTranslation.TestFailed"]
                    : result.Error;
                return;
            }

            StatusMessage = UiLocalization.Current["Settings.AiTranslation.TestSucceeded"];
            await FetchModelsCoreAsync(updateStatus: false);
            await RefreshBalanceCoreAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = UiLocalization.Current.Format("Settings.AiTranslation.TestFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task FetchModelsAsync()
    {
        if (!ValidateEndpoint())
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ResolveApiKey()))
        {
            StatusMessage = UiLocalization.Current["Settings.AiTranslation.MissingApiKey"];
            return;
        }

        IsBusy = true;
        try
        {
            await FetchModelsCoreAsync(updateStatus: true);
        }
        catch (Exception ex)
        {
            StatusMessage = UiLocalization.Current.Format("Settings.AiTranslation.FetchModelsFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshBalanceAsync()
    {
        if (!ShowBalance)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ResolveApiKey()))
        {
            StatusMessage = UiLocalization.Current["Settings.AiTranslation.MissingApiKey"];
            return;
        }

        IsBusy = true;
        try
        {
            await RefreshBalanceCoreAsync();
        }
        catch (Exception ex)
        {
            BalanceText = UiLocalization.Current.Format("Settings.AiTranslation.BalanceFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void NewProfile()
    {
        var id = "profile-" + Guid.NewGuid().ToString("N");
        _suppressProfileLoad = true;
        try
        {
            _editingId = id;
            LoadEditingProfile(id);
            RebuildProfileChoices();
        }
        finally
        {
            _suppressProfileLoad = false;
        }
    }

    [RelayCommand]
    private async Task DeleteProfileAsync()
    {
        var target = SelectedProfile;
        if (target == null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var displayName = target.DisplayName;
            await _repository.DeleteAsync(target.Id);
            _configs.RemoveAll(item => item.Id == target.Id);

            // 删除的是使用中的配置：回退到剩余的启用配置或第一个配置。
            if (_activeId == target.Id)
            {
                _activeId = _configs.FirstOrDefault(config => config.IsEnabled)?.Id
                            ?? _configs.FirstOrDefault()?.Id;
                if (_activeId != null)
                {
                    await _repository.SetActiveProviderAsync(_activeId);
                }
            }

            _editingId = _activeId
                         ?? _configs.FirstOrDefault()?.Id
                         ?? DefaultConfigId;
            LoadEditingProfile(_editingId);
            RebuildProfileChoices();
            StatusMessage = UiLocalization.Current.Format("Settings.AiTranslation.ProfileDeleted", displayName);
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ActivateProfileAsync()
    {
        if (SelectedProfile == null)
        {
            return;
        }

        if (!await SaveAsync())
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _repository.SetActiveProviderAsync(_editingId);
            _activeId = _editingId;
            RebuildProfileChoices();
            StatusMessage = UiLocalization.Current.Format(
                "Settings.AiTranslation.ProfileActivated", ConfigName);
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        IsBusy = true;
        try
        {
            // 恢复默认清空全部配置；DeleteAsync 同时清理各配置的 DPAPI 凭据。
            foreach (var config in _configs)
            {
                await _repository.DeleteAsync(config.Id, cancellationToken);
            }

            await _settings.SetSettingAsync(
                SettingKeys.AiTranslationTargetLanguage, OptionTranslationService.DefaultTargetLanguage);
            _configs.Clear();
            _activeId = null;
            _editingId = DefaultConfigId;
            _loading = true;
            ProviderType = nameof(AIProviderType.OpenAI);
            SelectedTargetLanguage = TargetLanguages[0];
            ApiKey = string.Empty;
            HasSavedApiKey = false;
            EnableThinking = false;
            ThinkingEffort = "medium";
            _savedApiKey = null;
            _loadedProviderType = null;
            _loading = false;
            LoadEditingProfile(DefaultConfigId);
            RebuildProfileChoices();
            OnPropertyChanged(nameof(ShowBalance));
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            _loading = false;
            IsBusy = false;
        }
    }

    /// <summary>把编辑目标载入界面字段；缓存中不存在时视为新建（未保存）配置。</summary>
    private void LoadEditingProfile(string id)
    {
        _loading = true;
        try
        {
            _editingId = id;
            var config = _configs.FirstOrDefault(item => item.Id == id);
            if (config != null)
            {
                ConfigName = config.Name;
                ProviderType = config.Type.ToString();
                Endpoint = config.ApiEndpoint;
                Model = config.Model ?? string.Empty;
                EnableThinking = config.EnableThinking;
                ThinkingEffort = config.ThinkingEffort;
                _savedApiKey = config.ApiKey;
                _loadedProviderType = config.Type.ToString();
                HasSavedApiKey = !string.IsNullOrWhiteSpace(config.ApiKey);
            }
            else
            {
                ConfigName = UiLocalization.Current.Format(
                    "Settings.AiTranslation.ProfileDefaultName", _configs.Count + 1);
                ProviderType = nameof(AIProviderType.OpenAI);
                ApplyDefaults(ProviderType);
                EnableThinking = false;
                ThinkingEffort = "medium";
                _savedApiKey = null;
                _loadedProviderType = null;
                HasSavedApiKey = false;
            }

            ApiKey = string.Empty;
            UpdateThinkingChoices();
            ResetProbeResults();
            OnPropertyChanged(nameof(ShowBalance));
            OnPropertyChanged(nameof(ApiKeyHint));
            OnPropertyChanged(nameof(CanActivateProfile));

            if (!string.IsNullOrWhiteSpace(_savedApiKey))
            {
                _ = RefreshProbeDataQuietlyAsync();
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private void RebuildProfileChoices()
    {
        _suppressProfileLoad = true;
        try
        {
            Profiles.Clear();
            foreach (var config in _configs)
            {
                Profiles.Add(new AiProfileChoice(
                    config.Id, BuildDisplayName(config.Name, config.Id == _activeId)));
            }

            // 正在编辑尚未保存的配置时补一个下拉项，保证选中项与编辑目标一致。
            if (Profiles.All(choice => choice.Id != _editingId))
            {
                Profiles.Add(new AiProfileChoice(
                    _editingId, BuildDisplayName(ResolveProfileName(), isActive: false)));
            }

            SelectedProfile = Profiles.FirstOrDefault(choice => choice.Id == _editingId)
                              ?? Profiles.FirstOrDefault();
            OnPropertyChanged(nameof(CanActivateProfile));
        }
        finally
        {
            _suppressProfileLoad = false;
        }
    }

    /// <summary>配置名为空时用“配置 N”兜底（N 为现有配置数 + 1，仅用于展示，允许重名）。</summary>
    private string ResolveProfileName()
        => string.IsNullOrWhiteSpace(ConfigName)
            ? UiLocalization.Current.Format(
                "Settings.AiTranslation.ProfileDefaultName", _configs.Count + 1)
            : ConfigName.Trim();

    private string BuildDisplayName(string name, bool isActive)
        => isActive
            ? UiLocalization.Current.Format("Settings.AiTranslation.ProfileActive", name)
            : name;

    private async Task FetchModelsCoreAsync(bool updateStatus)
    {
        var result = await _ai.ListModelsAsync(BuildProbeConfig());
        if (!result.Success)
        {
            if (updateStatus)
            {
                StatusMessage = string.IsNullOrWhiteSpace(result.Error)
                    ? UiLocalization.Current["Settings.AiTranslation.FetchModelsFailed"]
                    : result.Error;
            }

            return;
        }

        SetAvailableModels(result.Models.Select(model => model.Id));
        if (string.IsNullOrWhiteSpace(Model) && AvailableModels.Count > 0)
        {
            Model = AvailableModels[0];
        }

        if (updateStatus)
        {
            StatusMessage = AvailableModels.Count == 0
                ? UiLocalization.Current["Settings.AiTranslation.ModelsEmpty"]
                : UiLocalization.Current.Format("Settings.AiTranslation.ModelsFetched", AvailableModels.Count);
        }
    }

    private async Task RefreshBalanceCoreAsync()
    {
        if (!ShowBalance)
        {
            return;
        }

        var result = await _ai.GetBalanceAsync(BuildProbeConfig());
        if (!result.Success)
        {
            BalanceText = string.IsNullOrWhiteSpace(result.Error)
                ? UiLocalization.Current["Settings.AiTranslation.BalanceFailed"]
                : result.Error;
            return;
        }

        var localization = UiLocalization.Current;
        var lines = result.BalanceInfos
            .Select(info => localization.Format(
                "Settings.AiTranslation.BalanceLine",
                info.Currency,
                info.TotalBalance,
                info.GrantedBalance,
                info.ToppedUpBalance))
            .ToArray();

        var text = lines.Length == 0
            ? localization["Settings.AiTranslation.BalanceEmpty"]
            : string.Join("；", lines);
        if (!result.IsAvailable)
        {
            text = $"{text} · {localization["Settings.AiTranslation.BalanceInsufficient"]}";
        }

        BalanceText = text;
    }

    /// <summary>页面加载后静默补齐模型列表和余额；失败时不打断用户。</summary>
    private async Task RefreshProbeDataQuietlyAsync()
    {
        var provider = ProviderType;
        try
        {
            var models = await _ai.ListModelsAsync(BuildProbeConfig());
            if (provider == ProviderType && models.Success)
            {
                SetAvailableModels(models.Models.Select(model => model.Id));
            }

            if (provider == ProviderType && ShowBalance)
            {
                await RefreshBalanceCoreAsync();
            }
        }
        catch
        {
            // 静默刷新失败；用户仍可手动点击“获取模型”或“刷新”。
        }
    }

    private void SetAvailableModels(IEnumerable<string> models)
    {
        var current = Model;
        AvailableModels.Clear();
        foreach (var id in models
                     .Where(id => !string.IsNullOrWhiteSpace(id))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AvailableModels.Add(id);
        }

        // 当前模型可能不在服务返回的列表里（自定义/别名），保留它以便下拉框能显示选中值。
        if (!string.IsNullOrWhiteSpace(current)
            && !AvailableModels.Any(id => id.Equals(current, StringComparison.OrdinalIgnoreCase)))
        {
            AvailableModels.Insert(0, current);
        }

        // 可编辑 ComboBox 在列表清空/重灌时会重置选中项并把空文本经绑定写回 Model；
        // 重新断言一次，防止用户已填或刚获取的模型名被冲掉。
        if (!string.Equals(Model, current, StringComparison.Ordinal))
        {
            Model = current;
        }
    }

    private void ResetProbeResults()
    {
        var current = Model;
        AvailableModels.Clear();
        BalanceText = string.Empty;
        if (!string.Equals(Model, current, StringComparison.Ordinal))
        {
            Model = current;
        }
    }

    private AIProviderConfig BuildProbeConfig()
    {
        return new AIProviderConfig
        {
            Id = _editingId,
            Name = ConfigName,
            Type = ParseProviderType(),
            ApiEndpoint = Endpoint.Trim(),
            ApiKey = ResolveApiKey(),
            Model = Model.Trim(),
            IsEnabled = true,
            MaxTokens = 4000,
            Temperature = 0.2,
            EnableThinking = EnableThinking,
            ThinkingEffort = ThinkingEffort,
            CreatedAt = DateTime.UtcNow
        };
    }

    private bool IsSameProviderAsSaved
        => _loadedProviderType == null
           || string.Equals(ProviderType, _loadedProviderType, StringComparison.Ordinal);

    /// <summary>切换提供商后不复用旧提供商保存的密钥，避免把 A 服务的 Key 发给 B 服务。</summary>
    private string? ResolveApiKey()
        => !string.IsNullOrWhiteSpace(ApiKey) ? ApiKey.Trim() : (IsSameProviderAsSaved ? _savedApiKey : null);

    private AIProviderType ParseProviderType()
        => Enum.TryParse<AIProviderType>(ProviderType, out var parsed) ? parsed : AIProviderType.OpenAI;

    private static bool RequiresApiKey(AIProviderType type)
        => type is AIProviderType.OpenAI or AIProviderType.Claude or AIProviderType.DeepSeek or AIProviderType.Agnes;

    private bool ValidateEndpoint()
    {
        if (!Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            StatusMessage = UiLocalization.Current["Settings.AiTranslation.InvalidEndpoint"];
            return false;
        }

        // API 密钥随请求头出网：明文 http 只留给本地模型端点（Ollama 等回环地址），
        // 远端 http 端点会让密钥明文出网，与下载链路的 HTTPS 基线不一致。
        if (endpoint.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(endpoint.Host))
        {
            StatusMessage = UiLocalization.Current["Settings.AiTranslation.InvalidEndpoint"];
            return false;
        }

        return true;
    }

    private static bool IsLoopbackHost(string host) =>
        host is "localhost" or "127.0.0.1" or "::1" or "[::1]"
        || (System.Net.IPAddress.TryParse(host, out var ip) &&
            (System.Net.IPAddress.Loopback.Equals(ip) || System.Net.IPAddress.IPv6Loopback.Equals(ip)));

    private void UpdateThinkingChoices()
    {
        var provider = ParseProviderType();
        var values = provider switch
        {
            AIProviderType.DeepSeek => new[] { "low", "high", "max" },
            // Agnes 思考只有开关，文档未定义 effort 档位。
            AIProviderType.LocalLLM or AIProviderType.Agnes => Array.Empty<string>(),
            _ => new[] { "low", "medium", "high" }
        };

        ThinkingEfforts.Clear();
        foreach (var value in values)
        {
            var key = value switch
            {
                "low" => "Settings.AiTranslation.ThinkingEffort.Low",
                "high" => "Settings.AiTranslation.ThinkingEffort.High",
                "max" => "Settings.AiTranslation.ThinkingEffort.Max",
                _ => "Settings.AiTranslation.ThinkingEffort.Medium"
            };
            ThinkingEfforts.Add(new AiThinkingEffortChoice(value, UiLocalization.Current[key]));
        }

        var normalized = NormalizeThinkingEffort(provider, ThinkingEffort);
        if (!string.Equals(normalized, ThinkingEffort, StringComparison.Ordinal))
        {
            ThinkingEffort = normalized;
        }

        OnPropertyChanged(nameof(ShowThinking));
        OnPropertyChanged(nameof(ShowThinkingEffort));
    }

    private static string NormalizeThinkingEffort(AIProviderType provider, string? effort)
    {
        var value = (effort ?? string.Empty).Trim().ToLowerInvariant();
        return provider switch
        {
            AIProviderType.DeepSeek => value switch
            {
                "low" or "minimal" => "low",
                "max" or "ultra" => "max",
                _ => "high"
            },
            AIProviderType.LocalLLM or AIProviderType.Agnes => "medium",
            _ => value switch
            {
                "low" or "minimal" => "low",
                "high" or "max" or "xhigh" or "ultra" => "high",
                _ => "medium"
            }
        };
    }

    private void ApplyDefaults(string providerType)
    {
        switch (providerType)
        {
            case nameof(AIProviderType.Claude):
                Endpoint = "https://api.anthropic.com/v1/messages";
                Model = "claude-3-5-sonnet-20241022";
                break;
            case nameof(AIProviderType.DeepSeek):
                Endpoint = "https://api.deepseek.com/chat/completions";
                Model = "deepseek-flash";
                break;
            case nameof(AIProviderType.Agnes):
                Endpoint = "https://apihub.agnes-ai.com/v1/chat/completions";
                Model = "agnes-3.0-flash";
                break;
            case nameof(AIProviderType.LocalLLM):
                Endpoint = "http://127.0.0.1:11434/api/generate";
                Model = "llama3.1";
                break;
            case nameof(AIProviderType.Custom):
                if (string.IsNullOrWhiteSpace(Endpoint))
                {
                    Endpoint = "https://api.openai.com/v1/chat/completions";
                    Model = "gpt-4o-mini";
                }
                break;
            default:
                Endpoint = "https://api.openai.com/v1/chat/completions";
                Model = "gpt-4o-mini";
                break;
        }
    }
}
