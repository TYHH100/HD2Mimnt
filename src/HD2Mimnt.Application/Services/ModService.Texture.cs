using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Textures;

namespace HD2Mimnt.Application.Services;

public partial class ModService
{
    /// <summary>
    /// 串行化纹理改写并在成功后清空派生缓存。纹理服务本身负责备份、原子替换与失败回滚；
    /// 这里只负责模组元数据的一致性，避免判重与 GPU 统计读到改写前的哈希。
    /// </summary>
    internal async Task<TextureDownscaleResult> MutateTextureDownscaleAsync(Guid id,
        Func<Mod, CancellationToken, Task<TextureDownscaleResult>> downscale, CancellationToken token)
    {
        await _mutationGate.WaitAsync(token);
        try
        {
            var mod = await _modRepository.GetByIdAsync(id, token) ?? throw new KeyNotFoundException("模组已不存在。");
            var oldHash = mod.Hash;
            var oldFingerprint = mod.ContentFingerprint;
            var oldSize = mod.Size;
            var oldModified = mod.ModifiedAt;
            var oldTypes = mod.ResourceTypeIds;
            try
            {
                var result = await downscale(mod, token);
                mod.Hash = "";
                mod.ContentFingerprint = "";
                mod.ResourceTypeIds = null;
                mod.Size = Math.Max(0, mod.Size + result.PayloadBytesAfter - result.PayloadBytesBefore);
                mod.ModifiedAt = DateTime.UtcNow;
                await _modRepository.UpdateAsync(mod, CancellationToken.None);
                RaiseModsChanged();
                return result;
            }
            catch
            {
                mod.Hash = oldHash; mod.ContentFingerprint = oldFingerprint;
                mod.Size = oldSize; mod.ModifiedAt = oldModified; mod.ResourceTypeIds = oldTypes;
                throw;
            }
        }
        finally { _mutationGate.Release(); }
    }

    /// <summary>
    /// 批量改写版本：一次持有串行化闸门，按所有成功纹理的体积差更新模组元数据。
    /// 部分纹理失败时仍提交已成功的部分，失败详情由调用方展示。
    /// </summary>
    internal async Task<TextureDownscaleBatchResult> MutateTextureDownscaleBatchAsync(Guid id,
        Func<Mod, CancellationToken, Task<TextureDownscaleBatchResult>> downscale, CancellationToken token)
    {
        await _mutationGate.WaitAsync(token);
        try
        {
            var mod = await _modRepository.GetByIdAsync(id, token) ?? throw new KeyNotFoundException("模组已不存在。");
            var oldHash = mod.Hash;
            var oldFingerprint = mod.ContentFingerprint;
            var oldSize = mod.Size;
            var oldModified = mod.ModifiedAt;
            var oldTypes = mod.ResourceTypeIds;
            try
            {
                var result = await downscale(mod, token);
                if (result.Succeeded.Count == 0) return result;
                var delta = result.Succeeded.Sum(item => item.PayloadBytesAfter - item.PayloadBytesBefore);
                mod.Hash = "";
                mod.ContentFingerprint = "";
                mod.ResourceTypeIds = null;
                mod.Size = Math.Max(0, mod.Size + delta);
                mod.ModifiedAt = DateTime.UtcNow;
                await _modRepository.UpdateAsync(mod, CancellationToken.None);
                RaiseModsChanged();
                return result;
            }
            catch
            {
                mod.Hash = oldHash; mod.ContentFingerprint = oldFingerprint;
                mod.Size = oldSize; mod.ModifiedAt = oldModified; mod.ResourceTypeIds = oldTypes;
                throw;
            }
        }
        finally { _mutationGate.Release(); }
    }
}
