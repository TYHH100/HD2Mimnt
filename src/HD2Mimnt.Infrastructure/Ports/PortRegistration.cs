using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.NativeCompanion;
using HD2Mimnt.Infrastructure.Archive;
using HD2Mimnt.Infrastructure.NativeCompanion;
using Microsoft.Extensions.DependencyInjection;

namespace HD2Mimnt.Infrastructure.Ports;

/// <summary>
/// Core 端口的默认实现注册。只包含不依赖宿主上下文（路径、设置库）的适配器；
/// 需要宿主上下文的端口（如离线快照根目录）仍由各宿主自行注册。
/// </summary>
public static class PortRegistration
{
    public static IServiceCollection AddInfrastructurePorts(this IServiceCollection services)
    {
        services.AddSingleton<IArchivePasswordProtector, DpapiArchivePasswordProtector>();
        services.AddSingleton<IPasswordArchiveExtractor, SharpCompressArchiveExtractor>();
        services.AddSingleton<IArchiveWriter, SevenZipArchiveWriterAdapter>();
        services.AddSingleton<ILuaExtractor, LuaExtractorAdapter>();
        services.AddSingleton<IHd2ClArtifactBuilder, Hd2ClArtifactBuilderAdapter>();
        services.AddSingleton<IHd2ClVariantPlanner, Hd2ClVariantPlannerAdapter>();
        services.AddSingleton<IPatchResourceInspector, PatchResourceInspectorAdapter>();
        services.AddSingleton<ITextureDownscaler, TextureDownscalerAdapter>();
        services.AddSingleton<ISoundFixBackupStore, SoundFixBackupStoreAdapter>();
        // 伴生组件安装器：签名校验器可选，缺省用基础设施自带的实现。
        services.AddSingleton<IMdl3CompanionInstaller>(sp => new Mdl3CompanionInstaller(
            sp.GetService<IAuthenticodeVerifier>() ?? new AuthenticodeVerifier()));
        services.AddSingleton<IEacCertificateInstaller, EacCertificateInstaller>();
        services.AddSingleton<IIasCompanionToolchain, IasCompanionToolchainAdapter>();
        return services;
    }
}
