using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using Microsoft.Extensions.Logging;
using HD2Mimnt.Core.NativeCompanion;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// MDL3 原生伴生组件（签名原生桥、config.json 与用户目录）的安装门面。
/// 数据根按包版本选择：3.0 起为 %ProgramData%\MDL3，2.x 仍为 %LOCALAPPDATA%\MDL3。
/// 只接管 MDL3 加载器角色的模组；伴生载荷来自包内 BUILD.json，不执行官方 install.ps1 / MDL3Setup.exe。
/// </summary>
public class Mdl3CompanionService
{
    private readonly IMdl3CompanionInstaller _installer;
    private readonly IEacCertificateInstaller _eacCertificates;
    private readonly ILogger<Mdl3CompanionService>? _logger;

    /// <summary>安装器与证书补装由宿主注入：落位目录、签名校验和证书存储都属基础设施实现。</summary>
    public Mdl3CompanionService(IMdl3CompanionInstaller installer, IEacCertificateInstaller eacCertificates,
        ILogger<Mdl3CompanionService>? logger = null)
    {
        _installer = installer;
        _eacCertificates = eacCertificates;
        _logger = logger;
    }

    /// <summary>包内是否存在可安装的伴生载荷（BUILD.json + 源 DLL）；MDL 2.x 等旧包返回 false。</summary>
    public bool HasCompanionPayload(Mod mod) => CompanionBuildReader.Read(mod.Path) != null;

    public CompanionStatus GetStatus(Mod mod) => _installer.GetStatus(mod.Path);

    /// <summary>确保伴生组件已安装；已是目标状态时静默跳过（无进度、结果不带消息）。游戏运行中或签名/哈希校验失败时抛出异常。
    /// 先按官方 EAC Fix Kit 语义补装签名链中间 CA 证书（已装则静默跳过）：缺中间 CA 会让签名链校验失败进而拒绝整个安装；
    /// 证书安装失败只附加警告，不阻断伴生文件本身。</summary>
    public Task<CompanionOperationResult> EnsureInstalledAsync(Mod mod, string gamePath,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? certificateNote = null;
        try
        {
            var certificateResult = _eacCertificates.EnsureInstalled(mod.Path,
                message => progress?.Report(message), cancellationToken);
            certificateNote = certificateResult.Message;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "MDL3 EAC 信任证书安装失败: {ModId}", mod.Id);
            certificateNote = $"EAC 信任证书安装失败：{ex.Message}";
        }

        var result = _installer.Install(mod.Path, gamePath, progress: message => progress?.Report(message),
            cancellationToken: cancellationToken);
        if (result.Success && !string.IsNullOrEmpty(certificateNote))
            result = result with
            {
                Message = string.IsNullOrEmpty(result.Message)
                    ? certificateNote
                    : $"{result.Message}；{certificateNote}"
            };
        return Task.FromResult(result);
    }

    /// <summary>移除伴生组件；文件被外部修改时保留并返回失败结果，不抛异常。</summary>
    public Task<CompanionOperationResult> RemoveAsync(Mod mod,
        CancellationToken cancellationToken = default)
    {
        var result = _installer.Remove(mod.Path, cancellationToken: cancellationToken);
        if (!result.Success) _logger?.LogWarning("MDL3 伴生组件移除被拒绝: {Message}", result.Message);
        return Task.FromResult(result);
    }
}
