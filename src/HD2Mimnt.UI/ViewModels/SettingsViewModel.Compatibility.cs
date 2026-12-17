using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.UI.Localization;

namespace HD2Mimnt.UI.ViewModels;

public partial class SettingsViewModel
{
    private readonly ModCompatibilityService? _compatibilityService;
    private CancellationTokenSource? _compatibilityDataOperation;
    private GameReferenceCacheStatus? _compatibilityDataStatus;
    private ArmorSetIndexSnapshot? _armorSetIndexStatus;
    private bool _compatibilityDataStopping;
    [ObservableProperty] private bool _isCompatibilityDataBusy;
    [ObservableProperty] private string _compatibilityDataProgress = string.Empty;
    [ObservableProperty] private string _compatibilityDataMessage = string.Empty;
    public Task CompatibilityDataTask { get; private set; } = Task.CompletedTask;
    public string CompatibilityDataStatusText
    {
        get
        {
            var loc = _localization ?? UiLocalization.Current;
            if (_compatibilityDataStatus is not { } status) return loc["Settings.Compatibility.Data.NotLoaded"];
            var text = loc["Settings.Compatibility.Data.State." + status.State];
            return status.BuiltAtUtc is { } built
                ? loc.Format("Settings.Compatibility.Data.Status", text, built.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    status.PackageCount, status.UnitCount, status.CachePath)
                : string.Join(Environment.NewLine, new[] { text, status.Error, status.CachePath }.Where(s => !string.IsNullOrWhiteSpace(s)));
        }
    }

    public string ArmorIndexStatusText
    {
        get
        {
            var loc = _localization ?? UiLocalization.Current;
            if (_armorSetIndexStatus is not { } snapshot) return loc["Settings.Compatibility.ArmorIndex.NotLoaded"];
            var setCount = snapshot.Index.Sets.Count;
            var state = setCount == 0
                ? snapshot.UpdateError is null ? "Missing" : "Unavailable"
                : "Ready";
            var text = loc.Format("Settings.Compatibility.ArmorIndex.Status",
                loc["Settings.Compatibility.ArmorIndex.State." + state],
                snapshot.UpdatedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "-",
                setCount,
                snapshot.Index.UnitCount,
                snapshot.CachePath);
            return string.IsNullOrWhiteSpace(snapshot.UpdateError)
                ? text
                : text + Environment.NewLine + snapshot.UpdateError;
        }
    }

    public Task RefreshCompatibilityDataStatusAsync() => RunCompatibilityDataAsync(async token =>
    {
        _compatibilityDataStatus = await _compatibilityService!.GetGameDataStatusAsync(token);
        _armorSetIndexStatus = await _compatibilityService.GetArmorSetIndexAsync(false, token);
        OnPropertyChanged(nameof(CompatibilityDataStatusText));
        OnPropertyChanged(nameof(ArmorIndexStatusText));
    });

    public Task UpdateStaleCompatibilityDataAsync() => RunCompatibilityDataAsync(async token =>
    {
        var status = await _compatibilityService!.GetGameDataStatusAsync(token);
        _compatibilityDataStatus = status.State == GameReferenceCacheState.Stale
            ? await _compatibilityService.RefreshGameDataIfStaleAsync(DataProgress(token), token)
            : status;
        _armorSetIndexStatus = await _compatibilityService.GetArmorSetIndexAsync(false, token);
        OnPropertyChanged(nameof(CompatibilityDataStatusText));
        OnPropertyChanged(nameof(ArmorIndexStatusText));
    });

    [RelayCommand] private Task BuildCompatibilityDataAsync() => RunCompatibilityDataAsync(async token =>
    {
        _compatibilityDataStatus = await _compatibilityService!.BuildGameDataAsync(true, DataProgress(token), token);
        OnPropertyChanged(nameof(CompatibilityDataStatusText));
        CompatibilityDataMessage = (_localization ?? UiLocalization.Current)["Settings.Compatibility.Data.Built"];
    });

    [RelayCommand] private Task RefreshCompatibilityNamesAsync() => RunCompatibilityDataAsync(async token =>
    {
        var names = await Task.Run(() => _compatibilityService!.RefreshResourceNamesAsync(token), token);
        CompatibilityDataMessage = names.UpdateError ?? (_localization ?? UiLocalization.Current).Format(
            "Settings.Compatibility.Data.NamesUpdated", names.Resources.Count, names.Archives.Count);
    });

    [RelayCommand] private Task RefreshArmorSetIndexAsync() => RunCompatibilityDataAsync(async token =>
    {
        var snapshot = await _compatibilityService!.GetArmorSetIndexAsync(true, token);
        _armorSetIndexStatus = snapshot;
        OnPropertyChanged(nameof(ArmorIndexStatusText));
        CompatibilityDataMessage = snapshot.UpdateError ?? (_localization ?? UiLocalization.Current).Format(
            "Settings.Compatibility.Data.ArmorUpdated", snapshot.Index.Sets.Count, snapshot.Index.UnitCount);
    });

    private IProgress<GameReferenceBuildProgress> DataProgress(CancellationToken token)
        => new Progress<GameReferenceBuildProgress>(progress =>
        {
            if (!token.IsCancellationRequested && _compatibilityDataOperation?.Token == token && IsCompatibilityDataBusy)
                CompatibilityDataProgress = $"{progress.Completed:N0} / {progress.Total:N0}";
        });

    private Task RunCompatibilityDataAsync(Func<CancellationToken, Task> action)
    {
        if (_compatibilityService is null || _compatibilityDataStopping || IsCompatibilityDataBusy) return CompatibilityDataTask;
        return CompatibilityDataTask = RunCoreAsync();
        async Task RunCoreAsync()
        {
            using var operation = new CancellationTokenSource();
            _compatibilityDataOperation = operation; IsCompatibilityDataBusy = true;
            CompatibilityDataMessage = string.Empty; CompatibilityDataProgress = string.Empty;
            try { await action(operation.Token); }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            { CompatibilityDataMessage = (_localization ?? UiLocalization.Current)["Compatibility.Canceled"]; }
            catch (Exception ex)
            {
                CompatibilityDataMessage = ex.Message;
                _compatibilityDataStatus = null;
                _armorSetIndexStatus = null;
                OnPropertyChanged(nameof(CompatibilityDataStatusText));
                OnPropertyChanged(nameof(ArmorIndexStatusText));
            }
            finally { _compatibilityDataOperation = null; IsCompatibilityDataBusy = false; CompatibilityDataProgress = string.Empty; }
        }
    }

    [RelayCommand] private void CancelCompatibilityData() => _compatibilityDataOperation?.Cancel();
    public async Task StopCompatibilityDataAsync()
    {
        _compatibilityDataStopping = true;
        try { CancelCompatibilityData(); await CompatibilityDataTask; }
        finally { _compatibilityDataStopping = false; }
    }
}
