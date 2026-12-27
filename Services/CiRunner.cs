using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace CiTong.Services;

/// <summary>一次「检测 / 运行」的结果。</summary>
public sealed class CiRunResult
{
    public bool Loaded { get; set; }
    public bool Instantiated { get; set; }
    public bool Started { get; set; }

    public string Summary { get; set; } = "";
    public List<string> Missing { get; } = new();
    public List<string> Notes { get; } = new();

    public bool Ok => Started;
}

/// <summary>
/// CI 插件兼容运行层：用独立 AssemblyLoadContext 装 CI 插件，ClassIsland.* / Avalonia.* 等依赖
/// 从用户的 ClassIsland 安装目录借给插件用，然后尽可能把插件跑起来：
///   1) 找到入口类型 → 实例化；
///   2) 有无参生命周期方法就调；
///   3) 是 CI 2.x 的 Initialize(HostBuilderContext, IServiceCollection) 就现造一个上下文再调。
/// 界面（Avalonia）不在 WPF 里显示，这一点会如实写进结果。
/// </summary>
public static class CiRunner
{
    private static readonly Dictionary<string, AssemblyLoadContext> Running = new(StringComparer.OrdinalIgnoreCase);

    public static CiRunResult Probe(CiPackage pkg, string? runtimeDir, bool execute)
    {
        var result = new CiRunResult();
        var entryName = pkg.Manifest.EntranceAssembly;
        if (string.IsNullOrWhiteSpace(entryName))
        {
            result.Summary = "清单里没有 entranceAssembly，不知道加载哪个 dll";
            return result;
        }

        var entry = Path.Combine(pkg.Folder, entryName);
        if (!File.Exists(entry))
        {
            result.Summary = "目录里缺少入口程序集 " + entryName;
            return result;
        }

        var coreDir = CiStore.FindCoreDir(runtimeDir);
        if (coreDir is null)
            result.Notes.Add("没找到 ClassIsland 运行库（ClassIsland.Core.dll）；依赖 CI 的插件会加载失败，可在上方指定 CI 安装目录。");

        AssemblyLoadContext? alc = null;
        try
        {
            alc = new CiLoadContext(pkg.Manifest.Id, pkg.Folder, coreDir);
            Assembly asm;
            try
            {
                asm = alc.LoadFromAssemblyPath(entry);
                result.Loaded = true;
            }
            catch (Exception ex)
            {
                result.Summary = "程序集加载失败：" + Innermost(ex).Message;
                CollectMissing(ex, result);
                SafeUnload(alc);
                return result;
            }

            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
                foreach (var le in ex.LoaderExceptions.Where(x => x is not null).Take(4))
                    result.Notes.Add("类型解析不全：" + Innermost(le!).Message);
            }

            var type = PickEntrance(types);
            if (type is null)
            {
                result.Summary = "在这个 dll 里没找到插件入口类型";
                SafeUnload(alc);
                return result;
            }

            result.Notes.Add("入口类型：" + type.FullName);

            if (!execute)
            {
                result.Summary = $"可加载（入口 {type.Name}）。" + (coreDir is null ? "" : "CI 运行库已就绪。");
                SafeUnload(alc);
                return result;
            }

            object? instance;
            try
            {
                instance = Activator.CreateInstance(type);
                result.Instantiated = instance is not null;
            }
            catch (Exception ex)
            {
                result.Summary = "实例化失败：" + Innermost(ex).Message;
                CollectMissing(ex, result);
                SafeUnload(alc);
                return result;
            }

            var started = TryInvokeLifecycle(type, instance!, alc, result);
            result.Started = started;
            if (started)
            {
                Running[pkg.Manifest.Id] = alc;
                result.Summary = "已在 STP 中启动（非界面部分）。";
            }
            else if (string.IsNullOrWhiteSpace(result.Summary))
            {
                result.Summary = "能实例化，但没找到可调用的生命周期方法。";
            }

            if (!started) SafeUnload(alc);
            return result;
        }
        catch (Exception ex)
        {
            result.Summary = "运行失败：" + Innermost(ex).Message;
            CollectMissing(ex, result);
            if (alc is not null) SafeUnload(alc);
            return result;
        }
    }

    public static bool IsRunning(string id) => Running.ContainsKey(id);

    public static void Stop(string id)
    {
        if (!Running.Remove(id, out var alc)) return;
        SafeUnload(alc);
    }

    // ---------- 入口类型 ----------
    private static Type? PickEntrance(Type[] types)
    {
        var candidates = types.Where(t => t is { IsAbstract: false, IsInterface: false }).ToList();
        if (candidates.Count == 0) return null;

        // 1) 带 [PluginEntrance] 的
        foreach (var t in candidates)
        {
            if (t.GetCustomAttributes(inherit: false).Any(a =>
                    a.GetType().Name.Equals("PluginEntranceAttribute", StringComparison.OrdinalIgnoreCase)))
                return t;
        }

        // 2) 继承 CI 的 PluginBase / 实现 CI 的 IPlugin
        static bool IsCiPlugin(Type t)
        {
            for (var b = t.BaseType; b is not null; b = b.BaseType)
                if (b.FullName?.Contains("ClassIsland.Core", StringComparison.OrdinalIgnoreCase) == true)
                    return true;
            return t.GetInterfaces().Any(i =>
                i.FullName?.Contains("ClassIsland.Core", StringComparison.OrdinalIgnoreCase) == true);
        }

        var ci = candidates.FirstOrDefault(IsCiPlugin);
        if (ci is not null) return ci;

        // 3) 名字像插件的
        return candidates.FirstOrDefault(t => t.Name.EndsWith("Plugin", StringComparison.OrdinalIgnoreCase))
               ?? candidates.FirstOrDefault(t => t.GetInterfaces().Any(i => i.Name.Equals("IPlugin", StringComparison.OrdinalIgnoreCase)));
    }

    // ---------- 生命周期 ----------
    private static bool TryInvokeLifecycle(Type type, object instance, AssemblyLoadContext alc, CiRunResult result)
    {
        string[] parameterless = { "Initialize", "OnInitialize", "OnEnable", "OnStart", "Start", "Load", "OnLoad" };

        foreach (var name in parameterless)
        {
            var m = type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
            if (m is null || m.ReturnType != typeof(void)) continue;
            try
            {
                m.Invoke(instance, null);
                result.Notes.Add("已调用 " + name + "()");
                return true;
            }
            catch (Exception ex)
            {
                result.Summary = $"{name}() 抛异常：" + Innermost(ex).Message;
                CollectMissing(ex, result);
                return false;
            }
        }

        // CI 2.x：Initialize(HostBuilderContext, IServiceCollection)
        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!m.Name.Equals("Initialize", StringComparison.OrdinalIgnoreCase)) continue;
            var ps = m.GetParameters();
            if (ps.Length != 2) continue;

            var args = TryBuildHostArgs(alc, ps, result);
            if (args is null) return false;

            try
            {
                m.Invoke(instance, args);
                result.Notes.Add("已调用 CI 的 Initialize(HostBuilderContext, IServiceCollection)");
                result.Notes.Add("注意：STP 只提供了空的依赖注入容器，插件若索取 CI 的服务（课表、界面、通知等）会在后面报错。");
                return true;
            }
            catch (Exception ex)
            {
                result.Summary = "Initialize 抛异常：" + Innermost(ex).Message;
                CollectMissing(ex, result);
                return false;
            }
        }

        return false;
    }

    /// <summary>用 CI 目录里那份 Microsoft.Extensions.* 现造 HostBuilderContext + ServiceCollection。</summary>
    private static object?[]? TryBuildHostArgs(AssemblyLoadContext alc, ParameterInfo[] ps, CiRunResult result)
    {
        try
        {
            var hostCtxType = ps[0].ParameterType;
            var servicesType = ps[1].ParameterType;

            var servicesAsm = alc.LoadFromAssemblyName(new AssemblyName("Microsoft.Extensions.DependencyInjection"));
            var collectionType = servicesAsm.GetType("Microsoft.Extensions.DependencyInjection.ServiceCollection", throwOnError: true)!;
            var services = Activator.CreateInstance(collectionType);

            var configAsm = alc.LoadFromAssemblyName(new AssemblyName("Microsoft.Extensions.Configuration"));
            var builderType = configAsm.GetType("Microsoft.Extensions.Configuration.ConfigurationBuilder", throwOnError: true)!;
            var builder = Activator.CreateInstance(builderType);
            var config = builderType.GetMethod("Build", Type.EmptyTypes)!.Invoke(builder, null);

            var ctx = Activator.CreateInstance(hostCtxType, new object[] { new Dictionary<object, object>() });
            var cfgProp = hostCtxType.GetProperty("Configuration");
            cfgProp?.SetValue(ctx, config);

            return new[] { ctx, services };
        }
        catch (Exception ex)
        {
            result.Summary = "这个插件是 CI 2.x 的注入式插件，需要 CI 的运行库（Microsoft.Extensions.*），当前造不出上下文：" + Innermost(ex).Message;
            return null;
        }
    }

    // ---------- 杂项 ----------
    private static void CollectMissing(Exception ex, CiRunResult result)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is FileNotFoundException fnf && fnf.FileName is not null)
                AddMissing(result, "缺程序集 " + Path.GetFileNameWithoutExtension(fnf.FileName));
            if (e is TypeLoadException tle && !string.IsNullOrWhiteSpace(tle.TypeName))
                AddMissing(result, "缺类型 " + tle.TypeName);
        }
    }

    private static void AddMissing(CiRunResult result, string item)
    {
        if (!result.Missing.Contains(item)) result.Missing.Add(item);
    }

    private static Exception Innermost(Exception ex)
    {
        var e = ex;
        while (e is TargetInvocationException { InnerException: not null } tie) e = tie.InnerException!;
        while (e.InnerException is not null && e is not TargetInvocationException) e = e.InnerException;
        return e;
    }

    private static void SafeUnload(AssemblyLoadContext? alc)
    {
        try { alc?.Unload(); } catch { }
    }

    /// <summary>插件自己的 dll 优先，其次去 CI 安装目录借 ClassIsland.* / Avalonia.*。</summary>
    private sealed class CiLoadContext : AssemblyLoadContext
    {
        private readonly string _pluginDir;
        private readonly string? _coreDir;

        public CiLoadContext(string id, string pluginDir, string? coreDir) : base("citong:" + id, isCollectible: true)
        {
            _pluginDir = pluginDir;
            _coreDir = coreDir;
        }

        protected override Assembly? Load(AssemblyName name)
        {
            var local = Path.Combine(_pluginDir, name.Name + ".dll");
            if (File.Exists(local)) return LoadFromAssemblyPath(local);

            if (_coreDir is not null)
            {
                var ci = Path.Combine(_coreDir, name.Name + ".dll");
                if (File.Exists(ci)) return LoadFromAssemblyPath(ci);
            }

            return null;
        }
    }
}
