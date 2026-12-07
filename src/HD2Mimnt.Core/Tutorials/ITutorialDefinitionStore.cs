namespace HD2Mimnt.Core.Tutorials;

/// <summary>引导配置的本地存储端口：按主窗口数据目录下的一人一文件夹保存。</summary>
public interface ITutorialDefinitionStore
{
    /// <summary>配置所在目录，制作器会把该路径展示给开发者，方便直接投递文件。</summary>
    string DirectoryPath { get; }

    Task<IReadOnlyList<TutorialSummary>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>读取指定配置；不存在或内容无效时抛出 <see cref="InvalidDataException"/>。</summary>
    Task<TutorialDefinition> LoadAsync(string id, CancellationToken cancellationToken = default);

    Task SaveAsync(TutorialDefinition definition, CancellationToken cancellationToken = default);

    /// <summary>删除配置文件，返回是否确实删除了文件。</summary>
    Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default);
}
