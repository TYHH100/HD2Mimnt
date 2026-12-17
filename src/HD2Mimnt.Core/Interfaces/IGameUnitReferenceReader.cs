using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Interfaces;

public interface IGameUnitReferenceReader
{
    /// <param name="gameDirectory">游戏安装根目录。</param>
    Task<GameUnitReferenceReport> ReadAsync(string gameDirectory, IReadOnlyCollection<ulong> resourceIds,
        CancellationToken cancellationToken = default);
    Task<GameUnitReferenceReport> ReadDetailedAsync(string gameDirectory, IReadOnlyCollection<ulong> resourceIds,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GameCompanionResult>> ReadCompanionsAsync(string gameDirectory,
        IReadOnlyList<GameCompanionRequest> requests, CancellationToken cancellationToken = default);

    /// <summary>
    /// 找出引用指定材质（或经官方材质引用指定贴图）的游戏原版 Unit，并返回其主数据与 GPU 载荷，
    /// 供模型预览在模组只替换贴图/材质时显示官方模型。支持多个匹配项时有界返回。
    /// </summary>
    Task<IReadOnlyList<GameModelReference>> ReadModelReferencesAsync(string gameDirectory,
        IReadOnlyCollection<ulong> materialIds, IReadOnlyCollection<ulong> textureIds,
        CancellationToken cancellationToken = default);
}
