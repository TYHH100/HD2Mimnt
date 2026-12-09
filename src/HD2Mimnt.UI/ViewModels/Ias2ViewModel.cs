using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>工具页「IAS 2.0 模型转换」：列出可转换的模型包，生成普通 HD2MM 模型并自动打 IAS2 标记。</summary>
public partial class Ias2ViewModel : ObservableObject
{
    private readonly IIas2ConversionService _service;
    private readonly NotificationService _notifications;
    private readonly SettingsService _settings;
    private readonly IIas2VariantPrompt? _variantPrompt;

    public Ias2ViewModel(IIas2ConversionService service, NotificationService notifications, SettingsService settings,
        IIas2VariantPrompt? variantPrompt = null)
    {
        _service = service;
        _notifications = notifications;
        _settings = settings;
        _variantPrompt = variantPrompt;
    }

    public ObservableCollection<Ias2CandidateItem> Candidates { get; } = new();

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = string.Empty;

    public event EventHandler? ConversionCompleted;

    public string SuggestedExportDirectory
        => _settings.GetSetting(SettingKeys.Hd2ClExportDirectory, string.Empty);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var candidates = await _service.GetCandidatesAsync();
            Candidates.Clear();
            foreach (var candidate in candidates)
                Candidates.Add(new Ias2CandidateItem(candidate));
            Status = Candidates.Count == 0
                ? "模组库中没有可转换的护甲模型。"
                : $"找到 {Candidates.Count} 个可转换的模型包。";
        }
        catch (Exception ex)
        {
            Status = "读取失败：" + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>手动指定骨骼包：模组没自带骨骼数据时，用户可以直接指向成品 .hd2irpack.zip。</summary>
    public void SetRigPack(Ias2CandidateItem? item, string? path)
    {
        if (item is null || string.IsNullOrWhiteSpace(path)) return;
        item.RigPack = path;
        Status = $"已为「{item.Name}」指定骨骼包：{path}";
    }

    [RelayCommand]
    private async Task ConvertAsync(Ias2CandidateItem? item)
    {
        if (item is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var (variant, canceled) = await Ias2VariantSelection.ResolveAsync(_service, _variantPrompt, item.ModId);
            if (canceled)
            {
                Status = "已取消转换。";
                return;
            }
            var progress = new Progress<string>(message => Status = message);
            var result = await _service.ConvertAsync(item.ModId, variant?.Folders, variant?.Name, item.RigPack, progress);
            Status = result.SourceDisabled
                ? $"已生成「{result.Name}」并加入当前配置；源模组已在当前配置中禁用。"
                : $"已生成「{result.Name}」并导入模组库；当前没有配置文件，源模组未改动。";
            if (result.Notes is { Count: > 0 }) Status += " 注意：" + string.Join("；", result.Notes);
            _notifications.ShowSuccess(Status, "IAS 2.0");
            ConversionCompleted?.Invoke(this, EventArgs.Empty);
            await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            Status = "转换已取消。";
        }
        catch (Exception ex)
        {
            Status = "转换失败：" + ex.Message;
            _notifications.ShowError(Status, "IAS 2.0");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ExportAsync(Ias2CandidateItem? item, string directory)
    {
        if (item is null || IsBusy) return;
        if (string.IsNullOrWhiteSpace(directory))
        {
            Status = "请选择导出目录。";
            return;
        }
        IsBusy = true;
        try
        {
            var (variant, canceled) = await Ias2VariantSelection.ResolveAsync(_service, _variantPrompt, item.ModId);
            if (canceled)
            {
                Status = "已取消导出。";
                return;
            }
            var progress = new Progress<string>(message => Status = message);
            var result = await _service.ExportAsync(item.ModId, directory, variant?.Folders, variant?.Name,
                item.RigPack, progress);
            try { await _settings.SetSettingAsync(SettingKeys.Hd2ClExportDirectory, directory); }
            catch { }
            Status = $"已导出「{result.Name}」：{result.ArchivePath}";
            if (result.Notes is { Count: > 0 }) Status += " 注意：" + string.Join("；", result.Notes);
            _notifications.ShowSuccess(Status, "IAS 2.0");
        }
        catch (OperationCanceledException)
        {
            Status = "导出已取消。";
        }
        catch (Exception ex)
        {
            Status = "导出失败：" + ex.Message;
            _notifications.ShowError(Status, "IAS 2.0");
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>一行可转换模型。<see cref="RigPack"/> 可在界面上手动指定，指定后即可转换。</summary>
public sealed partial class Ias2CandidateItem : ObservableObject
{
    public Ias2CandidateItem(Ias2Candidate candidate)
    {
        ModId = candidate.ModId;
        Name = candidate.Name;
        Path = candidate.Path;
        Kind = candidate.Kind;
        Detail = candidate.Detail;
        _rigPack = candidate.RigPack;
    }

    public Guid ModId { get; }

    public string Name { get; }

    public string Path { get; }

    public Ias2InputKind Kind { get; }

    public string KindLabel => Kind switch
    {
        Ias2InputKind.Ordinary => "普通替换",
        Ias2InputKind.RigPack => "IAS 骨骼包",
        Ias2InputKind.Model => "需配套骨骼包",
        Ias2InputKind.Ready => "已是成品",
        Ias2InputKind.Options => "需选择版本",
        _ => "不支持"
    };

    public string Detail { get; }

    /// <summary>骨骼包路径：自动识别或用户手动指定。</summary>
    [ObservableProperty]
    private string? _rigPack;

    /// <summary>没有自带骨骼包时界面显示「选择骨骼包」按钮。</summary>
    public bool NeedsRigPack => Kind is Ias2InputKind.Model or Ias2InputKind.RigPack;

    public bool CanConvert => Kind == Ias2InputKind.Ordinary || RigPack is not null;

    public string RigPackLabel => string.IsNullOrWhiteSpace(RigPack) ? "未指定骨骼包" : "骨骼包：" + RigPack;

    partial void OnRigPackChanged(string? value)
    {
        OnPropertyChanged(nameof(CanConvert));
        OnPropertyChanged(nameof(RigPackLabel));
    }
}
