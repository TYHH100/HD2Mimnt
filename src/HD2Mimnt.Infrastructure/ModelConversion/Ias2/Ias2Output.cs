using System.IO.Compression;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// 成品写出目标。转换后直接入库时写文件夹，省掉压缩再解压这一趟；导出压缩包时写 ZIP。
/// 两种形态的成员路径完全一致（<c>manifest.json</c> + <c>Addon/…</c>），入库逻辑不必区分。
/// </summary>
public abstract class Ias2Output : IDisposable
{
    /// <summary>写入一个成员，<paramref name="name"/> 用正斜杠分隔。</summary>
    public abstract void Write(string name, byte[] data, CancellationToken token);

    /// <summary>读取成员内容；不存在时返回 null。</summary>
    public abstract byte[]? Read(string name);

    public abstract void Dispose();

    /// <summary>创建用于写入的目标；<paramref name="asZip"/> 为 false 时 <paramref name="path"/> 是文件夹。</summary>
    public static Ias2Output Create(string path, bool asZip)
        => asZip ? new ZipOutput(path, read: false) : new FolderOutput(path);

    /// <summary>打开已经写好的目标用于校验。</summary>
    public static Ias2Output Open(string path, bool asZip)
        => asZip ? new ZipOutput(path, read: true) : new FolderOutput(path);

    private sealed class ZipOutput(string path, bool read) : Ias2Output
    {
        private readonly ZipArchive _archive = read
            ? ZipFile.OpenRead(path)
            : ZipFile.Open(Delete(path), ZipArchiveMode.Create);

        public override void Write(string name, byte[] data, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var entry = _archive.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = DateTimeOffset.Now;
            using var stream = entry.Open();
            stream.Write(data);
        }

        public override byte[]? Read(string name)
        {
            var entry = _archive.GetEntry(name);
            if (entry is null) return null;
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        public override void Dispose() => _archive.Dispose();

        private static string Delete(string path)
        {
            if (File.Exists(path)) File.Delete(path);
            return path;
        }
    }

    private sealed class FolderOutput(string path) : Ias2Output
    {
        public override void Write(string name, byte[] data, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var target = Resolve(name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
        }

        public override byte[]? Read(string name)
        {
            var target = Resolve(name);
            return File.Exists(target) ? File.ReadAllBytes(target) : null;
        }

        public override void Dispose()
        {
        }

        private string Resolve(string name)
        {
            var root = Path.GetFullPath(path);
            var target = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("成品成员路径越界：" + name);
            return target;
        }
    }
}
