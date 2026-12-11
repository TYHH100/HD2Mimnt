namespace HD2Mimnt.Tests.Architecture;

/// <summary>
/// 类型级依赖图：键为最外层类型的完整名称，值为该类型（含嵌套类型）引用到的全部类型名。
/// 类型名已去掉泛型参数后缀（如 <c>List`1</c>），便于按命名空间前缀和具体类型匹配。
/// </summary>
internal sealed class TypeDependencyMap
{
    private readonly Dictionary<string, HashSet<string>> _dependencies = new(StringComparer.Ordinal);
    private readonly List<string> _unresolved = new();

    public IReadOnlyCollection<string> Types => _dependencies.Keys;

    public int UnresolvedCount => _unresolved.Count;

    public IReadOnlySet<string> DependenciesOf(string type)
    {
        return _dependencies.TryGetValue(type, out var set) ? set : new HashSet<string>(StringComparer.Ordinal);
    }

    public IReadOnlyList<string> Unresolved => _unresolved;

    public void Add(string owner, string dependency)
    {
        if (owner == dependency) return;

        if (!_dependencies.TryGetValue(owner, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _dependencies[owner] = set;
        }

        set.Add(dependency);
    }

    public void RecordUnresolved(string method, int token)
    {
        _unresolved.Add($"{method} (token 0x{token:X8})");
    }
}
