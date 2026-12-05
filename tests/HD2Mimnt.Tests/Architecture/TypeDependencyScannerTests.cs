using System.Reflection;
using Xunit;

namespace HD2Mimnt.Tests.Architecture;

/// <summary>用一个覆盖全部引用形态的样例类型，验证扫描器不会漏报。</summary>
public class TypeDependencyScannerTests
{
    private const string Sample = "HD2Mimnt.Tests.Architecture.ScannerSample";
    private const string Contract = "HD2Mimnt.Tests.Architecture.IScannerSampleContract";
    private const string Marker = "HD2Mimnt.Tests.Architecture.ScannerSampleMarker";

    [Fact]
    public void Scan_SampleWithEveryReferenceKind_FindsAllDependencies_True()
    {
        var map = TypeDependencyScanner.Scan([typeof(ScannerSample), typeof(ScannerSampleBase)]);

        var dependencies = map.DependenciesOf(Sample);

        Assert.Equal(0, map.UnresolvedCount);
        Assert.Contains(Contract, dependencies); // 接口
        Assert.Contains(typeof(ScannerSampleBase).FullName!, dependencies); // 基类、字段、属性、签名、方法体、泛型实参、嵌套类型
        Assert.Contains(typeof(ScannerSampleAttribute).FullName!, dependencies); // 特性
        Assert.Contains("System.Collections.Generic.List", dependencies); // 泛型定义
    }

    [Fact]
    public void Scan_NestedAndGeneratedTypes_NestedAttributedToOwnerGeneratedSkipped_True()
    {
        var map = TypeDependencyScanner.Scan([typeof(ScannerSample)]);

        Assert.Contains(Sample, map.Types);
        Assert.DoesNotContain(map.Types, type => type.StartsWith("<", StringComparison.Ordinal));
        Assert.DoesNotContain(map.Types, type => type.Contains('+'));
    }
}

internal interface IScannerSampleContract;

internal class ScannerSampleBase
{
    public virtual int Number => 1;
}

internal class ScannerSampleAttribute : Attribute
{
    public Type? TargetType { get; set; }
}

internal sealed class ScannerSample : ScannerSampleBase, IScannerSampleContract
{
    private readonly ScannerSampleBase _field = new();
    private readonly List<ScannerSampleBase> _items = [new()];
    private readonly Dictionary<string, List<ScannerSampleBase>> _nestedGeneric = [];

    public ScannerSampleBase Property { get; set; } = new();
    public IReadOnlyList<ScannerSampleBase> Items => _items;

    public ScannerSampleBase Create(ScannerSampleBase input)
    {
        var local = new ScannerSampleBase();
        var copy = new List<ScannerSampleBase>(_items);
        var projection = new { Source = input };
        var nested = new Nested(local);
        Type type = typeof(ScannerSampleBase);
        object? boxed = local as object;
        var typed = boxed as ScannerSampleBase;
        var token = typeof(ScannerSample).GetField(nameof(_field), BindingFlags.NonPublic | BindingFlags.Instance);
        var value = token is not null ? (ScannerSampleBase)token.GetValue(this)! : input;
        _nestedGeneric["nested"].Add(projection.Source);

        if (typed is null || copy.Count == 0 || type != typeof(ScannerSampleBase)) return value;
        return nested.Value ?? value;
    }

    [ScannerSample(TargetType = typeof(ScannerSampleBase))]
    public void Marker()
    {
    }

    private sealed class Nested(ScannerSampleBase? value)
    {
        public ScannerSampleBase? Value { get; } = value;
    }
}
