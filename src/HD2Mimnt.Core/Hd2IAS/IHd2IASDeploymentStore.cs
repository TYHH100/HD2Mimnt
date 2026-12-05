namespace HD2Mimnt.Core.Hd2IAS;

/// <summary>
/// HD2IAS 托管安装的存储：负责互斥租约、已安装状态、缺失文件检查、回滚恢复与卸载。
/// 具体落位、日志与文件改写属基础设施实现，Application 只按语义调用。
/// </summary>
public interface IHd2IASDeploymentStore
{
    /// <summary>取得独占租约，阻止并发的安装/卸载/检查互相覆盖。</summary>
    Task<IDisposable> AcquireAsync(CancellationToken token = default);

    /// <summary>是否已有托管安装记录。</summary>
    Task<bool> IsInstalledAsync(string game, CancellationToken token = default);

    /// <summary>安装后被人为删除或改动的文件列表；为空表示安装完整。</summary>
    Task<IReadOnlyList<string>> GetMissingFilesAsync(string game, CancellationToken token = default);

    /// <summary>重放中断的日志，把磁盘恢复到可继续操作的状态。</summary>
    Task RecoverAsync(string game, CancellationToken token = default);

    /// <summary>按检查结果安装运行包，返回生成的 data 包信息。</summary>
    Task<Hd2IASGeneratedPackage> InstallAsync(string zipPath, string game, Hd2IASInspection inspection,
        byte[] source, IProgress<string>? progress, CancellationToken token);

    /// <summary>卸载托管安装，保留用户自行修改的文件。</summary>
    Task<Hd2IASUninstallResult> UninstallAsync(string game, IProgress<string>? progress,
        CancellationToken token = default);
}
