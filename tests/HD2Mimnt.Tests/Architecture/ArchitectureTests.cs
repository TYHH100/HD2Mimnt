using System.Reflection;
using System.Text;
using Xunit;

namespace HD2Mimnt.Tests.Architecture;

public class ArchitectureTests
{
    private static readonly string[] Modules =
    [
        ArchitectureRules.Core,
        ArchitectureRules.Infrastructure,
        ArchitectureRules.Application,
        ArchitectureRules.Ui,
        ArchitectureRules.PluginSdk,
        ArchitectureRules.PluginHost,
        ArchitectureRules.PluginLua,
        ArchitectureRules.Worker,
        ArchitectureRules.Agent,
        ArchitectureRules.Cli,
    ];

    private static readonly Lazy<TypeDependencyMap> Map = new(
        () => TypeDependencyScanner.Scan(Modules.Select(Load)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>验证扫描器覆盖完整：存在解析失败的令牌时，规则结论不可信。</summary>
    [Fact]
    public void Scan_ResolvesEveryReferencedToken_True()
    {
        var unresolved = Map.Value.Unresolved;

        Assert.True(unresolved.Count == 0, "以下成员的引用令牌无法解析，扫描结果不完整：" + Environment.NewLine + string.Join(Environment.NewLine, unresolved));
    }

    [Fact]
    public void Scan_CoversEveryModule_True()
    {
        foreach (var module in Modules)
        {
            Assert.Contains(Map.Value.Types, type => type.StartsWith(module + ".", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Core_Dependencies_NeverLeaveCoreAndSdk_True()
    {
        var violations = FindViolations(ArchitectureRules.Core,
            dependency => dependency.StartsWith("HD2Mimnt.", StringComparison.Ordinal)
                           && !ArchitectureRules.IsInAny(dependency, ArchitectureRules.Core, ArchitectureRules.PluginSdk));

        Assert.Empty(violations);
    }

    [Fact]
    public void PluginSdk_Dependencies_NeverLeaveSdk_True()
    {
        var violations = FindViolations(ArchitectureRules.PluginSdk,
            dependency => dependency.StartsWith("HD2Mimnt.", StringComparison.Ordinal)
                          && !ArchitectureRules.IsInAny(dependency, ArchitectureRules.PluginSdk));

        Assert.Empty(violations);
    }

    [Fact]
    public void Infrastructure_Dependencies_NeverReachUpperLayers_True()
    {
        var violations = FindViolations(ArchitectureRules.Infrastructure,
            dependency => ArchitectureRules.IsInAny(
                dependency,
                ArchitectureRules.Application,
                ArchitectureRules.Ui,
                ArchitectureRules.PluginHost,
                ArchitectureRules.PluginLua,
                ArchitectureRules.Worker,
                ArchitectureRules.Agent,
                ArchitectureRules.Cli));

        Assert.Empty(violations);
    }

    [Fact]
    public void Application_Dependencies_NeverReachUiOrProcessHosts_True()
    {
        var violations = FindViolations(ArchitectureRules.Application,
            dependency => ArchitectureRules.IsInAny(
                dependency,
                ArchitectureRules.Ui,
                ArchitectureRules.PluginHost,
                ArchitectureRules.PluginLua,
                ArchitectureRules.Worker,
                ArchitectureRules.Agent,
                ArchitectureRules.Cli));

        Assert.Empty(violations);
    }

    /// <summary>插件宿主进程不应携带管理器的业务服务与数据访问实现。</summary>
    [Fact]
    public void PluginHost_Dependencies_NeverReachManagerInternals_True()
    {
        var violations = FindViolations(ArchitectureRules.PluginHost,
            dependency => ArchitectureRules.IsInAny(
                dependency,
                ArchitectureRules.Infrastructure,
                ArchitectureRules.Application,
                ArchitectureRules.Ui,
                ArchitectureRules.Worker,
                ArchitectureRules.Agent,
                ArchitectureRules.Cli));

        Assert.Empty(violations);
    }

    [Fact]
    public void ProcessHosts_Dependencies_NeverReachUi_True()
    {
        foreach (var host in new[] { ArchitectureRules.Worker, ArchitectureRules.Agent, ArchitectureRules.Cli })
        {
            var violations = FindViolations(host, dependency => ArchitectureRules.IsIn(dependency, ArchitectureRules.Ui));

            Assert.True(violations.Count == 0, Format(host, violations));
        }
    }

    [Fact]
    public void Application_InfrastructureReferences_MatchBaseline_True()
    {
        var actual = TypesReferencing(ArchitectureRules.Application, ArchitectureRules.Infrastructure);

        AssertMatchesBaseline(
            $"{ArchitectureRules.Application} 中引用 {ArchitectureRules.Infrastructure} 的类型",
            actual,
            ArchitectureRules.Infrastructure,
            ArchitectureRules.ApplicationTypesReferencingInfrastructure);
    }

    [Fact]
    public void Ui_InfrastructureReferences_MatchBaseline_True()
    {
        // 组合根（App 与 Startup/Composition 下的注册扩展）需要注册各层实现，属于永久豁免。
        var actual = TypesReferencing(ArchitectureRules.Ui, ArchitectureRules.Infrastructure)
            .Where(type => !ArchitectureRules.IsCompositionRoot(type))
            .ToHashSet(StringComparer.Ordinal);

        AssertMatchesBaseline(
            $"{ArchitectureRules.Ui} 中引用 {ArchitectureRules.Infrastructure} 的类型（不含组合根）",
            actual,
            ArchitectureRules.Infrastructure,
            ArchitectureRules.UiTypesReferencingInfrastructure);
    }

    /// <summary>View / ViewModel 不直接访问 SQLite 或 DbContext（AGENTS.md 强制规则）。</summary>
    [Fact]
    public void Ui_NonCompositionTypes_NeverAccessDatabase_True()
    {
        var violations = FindViolations(
            ArchitectureRules.Ui,
            ArchitectureRules.IsDataAccess,
            type => !ArchitectureRules.IsCompositionRoot(type));

        Assert.True(violations.Count == 0, Format(ArchitectureRules.Ui, violations));
    }

    /// <summary>
    /// 平台守卫（L-33）：DllImport/LibraryImport 与 Microsoft.Win32.Registry 只能出现在白名单类型中，
    /// 防止新增裸调用在 Linux 上直接 DllNotFoundException/PlatformNotSupportedException。
    /// </summary>
    [Fact]
    public void WindowsNativeApis_OnlyInWhitelistedTypes_True()
    {
        static bool IsWindowsNativeApi(string dependency)
        {
            return dependency is "System.Runtime.InteropServices.DllImportAttribute"
                       or "System.Runtime.InteropServices.LibraryImportAttribute"
                   || dependency.StartsWith("Microsoft.Win32.Registry", StringComparison.Ordinal);
        }

        var actual = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var module in Modules)
        {
            foreach (var type in Map.Value.Types.Where(type => ArchitectureRules.IsIn(type, module)))
            {
                var hits = Map.Value.DependenciesOf(type)
                    .Where(IsWindowsNativeApi)
                    .Order(StringComparer.Ordinal)
                    .ToList();
                if (hits.Count > 0) actual[type] = hits;
            }
        }

        var allowed = ArchitectureRules.WindowsNativeApiTypes.ToHashSet(StringComparer.Ordinal);
        var added = actual.Keys.Where(type => !allowed.Contains(type)).Order(StringComparer.Ordinal).ToList();
        var removed = allowed.Where(type => !actual.ContainsKey(type)).Order(StringComparer.Ordinal).ToList();
        if (added.Count == 0 && removed.Count == 0) return;

        var builder = new StringBuilder();
        builder.AppendLine("Windows 原生 API（DllImport/LibraryImport/Microsoft.Win32.Registry）只能出现在白名单类型中。");
        builder.AppendLine($"  新增未登记类型 {added.Count} 个：{string.Join(", ", added)}");
        builder.AppendLine($"  白名单中已无调用、可移除 {removed.Count} 个：{string.Join(", ", removed)}");
        builder.AppendLine("新增调用前先确认入口有 OperatingSystem.IsWindows() 守卫（或只由带判定的调用方触达），");
        builder.AppendLine("再登记到 ArchitectureRules.WindowsNativeApiTypes；当前全部调用点：");
        foreach (var (type, dependencies) in actual.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            builder.AppendLine($"  {type} -> {string.Join(", ", dependencies)}");
        }

        Assert.Fail(builder.ToString());
    }

    private static Assembly Load(string name)
    {
        var assembly = Assembly.Load(new AssemblyName(name));
        Assert.Equal(name, assembly.GetName().Name);
        return assembly;
    }

    private static HashSet<string> TypesReferencing(string module, string referencedModule)
    {
        return Map.Value.Types
            .Where(type => ArchitectureRules.IsIn(type, module))
            .Where(type => Map.Value.DependenciesOf(type).Any(dependency => ArchitectureRules.IsIn(dependency, referencedModule)))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static Dictionary<string, List<string>> FindViolations(
        string module,
        Func<string, bool> isForbidden,
        Func<string, bool>? typeFilter = null)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var type in Map.Value.Types.Where(type => ArchitectureRules.IsIn(type, module)).Order(StringComparer.Ordinal))
        {
            if (typeFilter is not null && !typeFilter(type)) continue;

            var forbidden = Map.Value.DependenciesOf(type)
                .Where(isForbidden)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (forbidden.Count > 0) result[type] = forbidden;
        }

        return result;
    }

    private static string Format(string module, Dictionary<string, List<string>> violations)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"{module} 存在 {violations.Count} 处越层引用：");
        foreach (var (type, dependencies) in violations)
        {
            builder.AppendLine($"  {type} -> {string.Join(", ", dependencies)}");
        }

        return builder.ToString();
    }

    private static void AssertMatchesBaseline(string description, HashSet<string> actual, string referencedModule, string[] baseline)
    {
        var expected = baseline.ToHashSet(StringComparer.Ordinal);
        var added = actual.Except(expected).Order(StringComparer.Ordinal).ToList();
        var removed = expected.Except(actual).Order(StringComparer.Ordinal).ToList();
        if (added.Count == 0 && removed.Count == 0) return;

        var builder = new StringBuilder();
        builder.AppendLine($"{description}与基线不一致（基线只允许缩减）。");
        builder.AppendLine($"  新增越界类型 {added.Count} 个：{string.Join(", ", added)}");
        builder.AppendLine($"  已收敛、可从基线移除 {removed.Count} 个：{string.Join(", ", removed)}");
        builder.AppendLine("当前完整清单（越界类型 -> 引用到的具体实现）：");
        foreach (var type in actual.Order(StringComparer.Ordinal))
        {
            var dependencies = Map.Value.DependenciesOf(type)
                .Where(dependency => ArchitectureRules.IsIn(dependency, referencedModule))
                .Select(dependency => dependency[(referencedModule.Length + 1)..])
                .Order(StringComparer.Ordinal);
            builder.AppendLine($"  {type} -> {string.Join(", ", dependencies)}");
        }

        Assert.Fail(builder.ToString());
    }
}
