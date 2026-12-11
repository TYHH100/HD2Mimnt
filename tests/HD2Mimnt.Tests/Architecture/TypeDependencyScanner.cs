using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace HD2Mimnt.Tests.Architecture;

/// <summary>
/// 用反射 + IL 解析统计程序集内每个顶层类型引用到的全部类型，覆盖基类、接口、字段、属性、方法签名、
/// 自定义特性和方法体内的 Type/Method/Field/Token 操作数。只读取元数据，不执行任何被扫描类型的代码。
/// 模块级编译器生成类型（匿名类型、闭包等，名称以 &lt; 开头）无法归属到业务类型，统一跳过。
/// </summary>
internal static class TypeDependencyScanner
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<ushort, OperandType> Operands = BuildOperandTable();

    public static TypeDependencyMap Scan(IEnumerable<Assembly> assemblies)
    {
        var map = new TypeDependencyMap();
        foreach (var assembly in assemblies)
        {
            Scan(GetTypes(assembly, map), map);
        }

        return map;
    }

    public static TypeDependencyMap Scan(IEnumerable<Type> types)
    {
        var map = new TypeDependencyMap();
        Scan(types, map);
        return map;
    }

    private static void Scan(IEnumerable<Type> types, TypeDependencyMap map)
    {
        foreach (var type in types)
        {
            ScanType(type, map);
        }
    }

    private static Type[] GetTypes(Assembly assembly, TypeDependencyMap map)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            foreach (var loaderException in ex.LoaderExceptions.Where(e => e is not null))
            {
                map.RecordUnresolved($"{assembly.GetName().Name} 类型加载失败", 0);
            }

            return ex.Types.OfType<Type>().ToArray();
        }
    }

    private static void ScanType(Type type, TypeDependencyMap map)
    {
        var owner = GetOwner(type);
        if (owner is null) return;

        void Add(Type? dependency) => AddType(dependency, owner, map);

        Add(type.BaseType);
        foreach (var interfaceType in type.GetInterfaces()) Add(interfaceType);
        foreach (var field in type.GetFields(Declared)) Add(field.FieldType);
        foreach (var property in type.GetProperties(Declared))
        {
            Add(property.PropertyType);
            foreach (var parameter in property.GetIndexParameters()) Add(parameter.ParameterType);
        }

        foreach (var eventInfo in type.GetEvents(Declared)) Add(eventInfo.EventHandlerType);
        foreach (var method in type.GetMethods(Declared))
        {
            Add(method.ReturnType);
            foreach (var parameter in method.GetParameters()) Add(parameter.ParameterType);
            ScanMethodBody(method, owner, map);
        }

        AddAttributes(type, owner, map);
        foreach (var method in type.GetMethods(Declared)) AddAttributes(method, owner, map);
        foreach (var field in type.GetFields(Declared)) AddAttributes(field, owner, map);
    }

    private static string? GetOwner(Type type)
    {
        var outermost = type;
        while (outermost.DeclaringType is not null) outermost = outermost.DeclaringType;

        // 模块级编译器生成类型：匿名类型、<PrivateImplementationDetails> 等无法归属到业务类型。
        if (outermost.Name.StartsWith('<')) return null;

        return GetName(outermost.IsGenericType ? outermost.GetGenericTypeDefinition() : outermost);
    }

    private static void ScanMethodBody(MethodBase method, string owner, TypeDependencyMap map)
    {
        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var il = body?.GetILAsByteArray();
        if (il is null) return;

        var declaringType = method.DeclaringType;
        var typeArguments = declaringType is { IsGenericTypeDefinition: true } ? declaringType.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethodDefinition ? method.GetGenericArguments() : null;
        var position = 0;

        void Add(Type? dependency) => AddType(dependency, owner, map);

        void AddMethod(MethodBase? resolved)
        {
            if (resolved is null) return;
            Add(resolved.DeclaringType);
            if (resolved is MethodInfo { ReturnType: var returnType } methodInfo)
            {
                Add(returnType);
                foreach (var parameter in methodInfo.GetParameters()) Add(parameter.ParameterType);
                if (methodInfo.IsGenericMethod && !methodInfo.IsGenericMethodDefinition)
                {
                    foreach (var argument in methodInfo.GetGenericArguments()) Add(argument);
                }
            }
        }

        void TryResolve(Action resolve)
        {
            try
            {
                resolve();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or MissingMemberException or TypeLoadException)
            {
                map.RecordUnresolved($"{owner}.{method.Name}", BitConverter.ToInt32(il, position));
            }
        }

        while (position < il.Length)
        {
            var first = il[position++];
            var code = first == 0xFE ? (ushort)(0xFE00 | il[position++]) : first;
            if (!Operands.TryGetValue(code, out var operand))
            {
                throw new BadImageFormatException($"无法识别的 IL 操作码 0x{code:X2}（{owner}.{method.Name}）");
            }

            switch (operand)
            {
                case OperandType.InlineType:
                    TryResolve(() => Add(method.Module.ResolveType(Token(), typeArguments, methodArguments)));
                    position += 4;
                    continue;
                case OperandType.InlineMethod:
                    TryResolve(() => AddMethod(method.Module.ResolveMethod(Token(), typeArguments, methodArguments)));
                    position += 4;
                    continue;
                case OperandType.InlineField:
                    TryResolve(() =>
                    {
                        var field = method.Module.ResolveField(Token(), typeArguments, methodArguments);
                        if (field is null) return;
                        Add(field.FieldType);
                        Add(field.DeclaringType);
                    });
                    position += 4;
                    continue;
                case OperandType.InlineTok:
                    var token = Token();
                    var table = (byte)(token >> 24);
                    TryResolve(() =>
                    {
                        switch (table)
                        {
                            case 0x04: // FieldDef
                                var field = method.Module.ResolveField(token, typeArguments, methodArguments);
                                if (field is null) return;
                                Add(field.FieldType);
                                Add(field.DeclaringType);
                                break;
                            case 0x01 or 0x02 or 0x1B: // TypeRef / TypeDef / TypeSpec
                                Add(method.Module.ResolveType(token, typeArguments, methodArguments));
                                break;
                            case 0x06 or 0x0A or 0x2B: // MethodDef / MemberRef / MethodSpec
                                AddMethod(method.Module.ResolveMethod(token, typeArguments, methodArguments));
                                break;
                        }
                    });
                    position += 4;
                    continue;
                case OperandType.InlineSwitch:
                    position += 4 + 4 * BitConverter.ToInt32(il, position);
                    continue;
            }

            position += operand switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                _ => 4,
            };
        }

        int Token() => BitConverter.ToInt32(il, position);
    }

    private static void AddAttributes(MemberInfo member, string owner, TypeDependencyMap map)
    {
        IList<CustomAttributeData> attributes;
        try
        {
            attributes = CustomAttributeData.GetCustomAttributes(member);
        }
        catch (ArgumentException)
        {
            return;
        }

        foreach (var attribute in attributes)
        {
            AddType(attribute.AttributeType, owner, map);
            foreach (var argument in attribute.ConstructorArguments) AddConstant(argument, owner, map);
            foreach (var named in attribute.NamedArguments) AddConstant(named.TypedValue, owner, map);
        }
    }

    private static void AddConstant(CustomAttributeTypedArgument argument, string owner, TypeDependencyMap map)
    {
        AddType(argument.ArgumentType, owner, map);
        if (argument.Value is Type type) AddType(type, owner, map);
        if (argument.Value is IEnumerable<CustomAttributeTypedArgument> elements)
        {
            foreach (var element in elements) AddConstant(element, owner, map);
        }
    }

    private static void AddType(Type? type, string owner, TypeDependencyMap map)
    {
        while (true)
        {
            if (type is null || type.IsGenericParameter) return;
            if (type.IsByRef || type.IsPointer) { type = type.GetElementType(); continue; }
            if (type.IsArray) { type = type.GetElementType(); continue; }
            break;
        }

        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        map.Add(owner, GetName(definition));

        if (!type.IsGenericType) return;
        foreach (var argument in type.GetGenericArguments()) AddType(argument, owner, map);
    }

    private static string GetName(Type definition)
    {
        var name = definition.Name;
        var cut = name.IndexOf('`');
        if (cut >= 0) name = name[..cut];

        for (var outer = definition.DeclaringType; outer is not null; outer = outer.DeclaringType)
        {
            var outerName = outer.Name;
            cut = outerName.IndexOf('`');
            if (cut >= 0) outerName = outerName[..cut];
            name = outerName + "+" + name;
        }

        return string.IsNullOrEmpty(definition.Namespace) ? name : definition.Namespace + "." + name;
    }

    private static Dictionary<ushort, OperandType> BuildOperandTable()
    {
        // .NET Core 上 OpCode.Value 是内部紧凑编号而非真实 IL 字节；真实编码只存在于 ILOpCode 枚举，
        // 操作数类型只存在于 OpCodes。两者按名称（去掉下划线、忽略大小写）关联。
        var operandTypes = new Dictionary<string, OperandType>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            // OpCode.Name 是助记符（ldarg.0），字段名才与 ILOpCode 成员名一致（Ldarg_0）。
            var opCode = (OpCode)field.GetValue(null)!;
            operandTypes[field.Name.Replace("_", string.Empty)] = opCode.OperandType;
        }

        // ILOpCode 成员名与 OpCodes 字段名不一致的少数情况（Tail 是 C# 关键字，字段名为 Tailcall）。
        var fieldAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Tail"] = "Tailcall" };

        var table = new Dictionary<ushort, OperandType>();
        foreach (var name in Enum.GetNames<ILOpCode>())
        {
            var fieldName = fieldAliases.GetValueOrDefault(name, name).Replace("_", string.Empty);
            if (!operandTypes.TryGetValue(fieldName, out var operand))
            {
                throw new InvalidOperationException($"ILOpCode.{name} 没有对应的 OpCodes 字段，无法确定操作数类型。");
            }

            table[(ushort)Enum.Parse<ILOpCode>(name)] = operand;
            operandTypes.Remove(fieldName);
        }

        // OpCodes 里剩余的字段只能是没有独立编码的前缀占位（Prefix*）或历史别名（Brnull / Brzero）。
        var leftovers = operandTypes.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
        var unexpected = leftovers.Where(name =>
            !name.StartsWith("Prefix", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("Brnull", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("Brzero", StringComparison.OrdinalIgnoreCase)).ToList();
        if (unexpected.Count > 0)
        {
            throw new InvalidOperationException($"以下 OpCodes 字段没有对应的 ILOpCode 编码：{string.Join(", ", unexpected)}");
        }

        return table;
    }
}
