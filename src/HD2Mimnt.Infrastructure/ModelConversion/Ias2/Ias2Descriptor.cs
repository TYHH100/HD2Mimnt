using System.Text;
using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// 生成模型入口 Lua：首行声明 addon 路径，descriptor 按 schema=1 交给前置注册。
/// 前置（IAS 2.0 引导包）负责穿戴识别、显隐、重定向与预览驱动。
/// </summary>
public static class Ias2Descriptor
{
    private const string Template = """
        -- HD2-Addon: {0}
        local bus=require("mods/lc/ias_appearance/registry")
        local model={1}
        assert(type(bus.modelSchema)=="number" and bus.modelSchema>=model.schema,"IAS model descriptor requires an updated solver")
        return bus.register(model)
        """;

    public static string RenderOwner(string entry, string author, string version, IasValue model,
        IasValue routes, IasValue operations, IasValue profiles, IasValue nativeMenu)
    {
        var descriptor = IasValue.Obj(
            ("schema", IasValue.Of(1L)),
            ("rig", IasValue.Of("legacy")),
            ("model", model),
            ("routes", routes),
            ("operations", operations),
            ("profiles", profiles),
            ("nativeMenu", nativeMenu),
            ("GAIT_RIG", IasValue.Obj()),
            ("authorGrips", IasValue.Obj()),
            ("nativeGrips", IasValue.Obj()),
            ("author", IasValue.Of(author)),
            ("version", IasValue.Of(version)));
        return string.Format(Template, entry, IasLua.Literal(descriptor));
    }

    /// <summary>上游 descriptor：把正文包成带启用/更新/停用生命周期的 addon 描述表。</summary>
    public static byte[] Wrap(string source, string name, string author, string version)
    {
        var newline = source.IndexOf('\n');
        if (newline < 0 || !source.StartsWith("-- HD2-Addon: ", StringComparison.Ordinal))
            throw new InvalidDataException("模型入口缺少 addon 头。");
        var heading = source[..newline];
        var body = source[(newline + 1)..];
        var metadata = "{name=" + Quote(name) + ",author=" + Quote(author) + ",version=" + Quote(version) + "}";
        var text = heading + "\nlocal function createAddon()\n" + body + "\nend\nlocal descriptor=" + metadata + """
            local addon
            function descriptor.on_enable(ctx)
                addon=addon or createAddon()
                addon.on_enable(ctx)
                descriptor.on_update=addon.on_update
                descriptor.on_disable=addon.on_disable
            end
            function descriptor.on_update(...) if addon then return addon.on_update(...) end end
            function descriptor.on_disable(...) if addon then return addon.on_disable(...) end end
            return descriptor
            """;
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>上游按 UTF-8 字节逐个写成三位十进制转义，避免中文和引号改变 Lua 源码。</summary>
    private static string Quote(string value)
    {
        var builder = new StringBuilder("\"");
        foreach (var item in Encoding.UTF8.GetBytes(value))
            builder.Append('\\').Append(item.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
        return builder.Append('"').ToString();
    }
}
