using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Storage;

namespace HD2Mimnt.UI.Startup.Composition;

/// <summary>
/// 组合根共享状态：启动期确定的路径快照与诊断日志设置。
/// 各模块注册只读取这里的值，避免每处重复推导路径、或重复构造日志设置。
/// </summary>
internal sealed class AppComposition(StorageSettingsService storage)
{
    public StorageSettingsService Storage { get; } = storage;

    public StorageLocations Locations { get; } = storage.Current;

    public string AppDataPath => Locations.AppDataPath;

    public string DatabasePath => Locations.DatabasePath;

    public string ModsPath => Locations.ModsPath;

    public string ImageCachePath => Locations.ImageCachePath;

    public DiagnosticLogSettings Diagnostics { get; } = new();
}
