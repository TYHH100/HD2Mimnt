using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// 配置编译期用的只读取值辅助。上游 Python 直接按字典键取值，
/// C# 侧 <see cref="IasValue"/> 只提供字面量构造，所以这里补上最小的读取入口。
/// </summary>
internal static class Ias2ValueExtensions
{
    /// <summary>取对象成员；成员不是数组或键不存在时返回 null。</summary>
    public static IasValue.Array? Obj(this IasValue value, string key)
        => value is IasValue.Object obj ? Find(obj, key) as IasValue.Array : null;

    /// <summary>取对象成员（任意类型）；键不存在时返回 null。</summary>
    public static IasValue? Member(this IasValue value, string key)
        => value is IasValue.Object obj ? Find(obj, key) : null;

    /// <summary>成员是否存在。标量成员（整数/布尔）用它判断，避免和 <see cref="Obj"/> 混淆。</summary>
    public static bool Has(this IasValue value, string key) => Member(value, key) is not null;

    private static IasValue? Find(IasValue.Object obj, string key)
    {
        foreach (var entry in obj.Entries)
            if (entry.Key == key) return entry.Value;
        return null;
    }

    /// <summary>对象成员表；非对象返回空表。</summary>
    public static IReadOnlyList<KeyValuePair<string, IasValue>> Entries(this IasValue value)
        => value is IasValue.Object obj ? obj.Entries : [];

    /// <summary>数组元素；非数组返回空表。</summary>
    public static IReadOnlyList<IasValue> Elements(this IasValue value)
        => value is IasValue.Array array ? array.Items : [];

    public static long Integer(this IasValue value)
        => value is IasValue.Integer number
            ? number.Value
            : throw new InvalidDataException("配置编译期望整数，实际为 " + value.GetType().Name + "。");
}
