using System.Text.Json.Nodes;

namespace HD2Mimnt.Core.Hd2IAS;

/// <summary>上游生成器工具链的定位结果：生成器目录、Python 入口、资源目录与请求模板。</summary>
public sealed record IasGeneratorTools(string GeneratorDir, string PythonExe, string AssetsDir, JsonObject RequestTemplate);

/// <summary>配套落盘的事务结果：写入、删除、保留数量与事务日志路径。</summary>
public sealed record IasCompanionApplied(int Written, int Deleted, int Preserved, string TransactionPath);

/// <summary>
/// HD2IAS armor 配套的上游工具链：解包签名生成器、执行 Python 生成、按上游事务语义落盘。
/// 进程启动、证书/签名校验与游戏运行中检测都属基础设施细节，Application 只编排步骤与进度。
/// </summary>
public interface IIasCompanionToolchain
{
    /// <summary>解包上游生成器与资源（按 zip 哈希缓存在 cacheRoot 下）。</summary>
    IasGeneratorTools PrepareTools(string externalRoot, string cacheRoot);

    /// <summary>执行上游签名生成器，产出 package 目录。</summary>
    Task RunGeneratorAsync(IasGeneratorTools tools, JsonObject request, string requestPath,
        IProgress<string>? progress, CancellationToken token);

    /// <summary>把生成的配套文件按事务语义落盘到运行时目录。</summary>
    Task<IasCompanionApplied> ApplyAsync(string gamePath, string runtimeRoot, string backupRoot, string packageDir,
        IReadOnlySet<string> retainedTargets, IReadOnlyList<string> obsoleteFiles,
        IProgress<string>? progress, CancellationToken token);

    /// <summary>deployment.json 的 receipt 中已登记的 armor 组件节点；未登记返回 null。</summary>
    JsonObject? FindArmorComponent(JsonObject receipt);
}
