using System.IO;
using System.IO.Compression;
using System.Text.Json;
using SmartTeachPen.Plugins;

namespace CiTong.Services;

/// <summary>已导入的一套 CI 插件（一个 .cipx 装出来的一份文件树）。</summary>
public sealed class CiPackage
{
    public CiManifest Manifest { get; init; } = new();
    public string Folder { get; init; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>最近一次检测/运行的结果摘要。</summary>
    public string Status { get; set; } = "未检测";

    public string Name => string.IsNullOrWhiteSpace(Manifest.Name) ? Path.GetFileName(Folder) : Manifest.Name;

    public string IconPath
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Manifest.Icon)) return "";
            var p = Path.Combine(Folder, Manifest.Icon);
            return File.Exists(p) ? p : "";
        }
    }

    public int FileCount
    {
        get
        {
            try { return Directory.GetFiles(Folder, "*", SearchOption.AllDirectories).Length; }
            catch { return 0; }
        }
    }
}

/// <summary>
/// CI 插件仓库：.cipx（ClassIsland 插件包，本质是 zip）解到 data\ciplugins\&lt;id&gt;\，
/// 启用状态、CI 运行库目录都记在 data\ciplugins\citong.json。
/// </summary>
public sealed class CiStore
{
    public static CiStore? Current { get; private set; }

    private sealed class Config
    {
        public string RuntimeDir { get; set; } = "";
        public Dictionary<string, bool> Enabled { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly IStpHost _host;
    private Config _config = new();

    public CiStore(IStpHost host)
    {
        _host = host;
        Directory.CreateDirectory(Root);
        LoadConfig();
        Current = this;
    }

    public static CiStore Ensure(IStpHost host) => Current ?? new CiStore(host);

    public string Root => Path.Combine(_host.StpDataDirectory, "ciplugins");
    private string ConfigPath => Path.Combine(Root, "citong.json");

    /// <summary>CI 安装目录（里面要有 ClassIsland.Core.dll 或 app-*\ClassIsland.Core.dll）。</summary>
    public string RuntimeDir
    {
        get => _config.RuntimeDir;
        set
        {
            _config.RuntimeDir = value ?? "";
            SaveConfig();
        }
    }

    private void LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
                _config = JsonSerializer.Deserialize<Config>(File.ReadAllText(ConfigPath)) ?? new Config();
            _config.Enabled ??= new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        }
        catch { _config = new Config(); }

        if (string.IsNullOrWhiteSpace(_config.RuntimeDir))
            _config.RuntimeDir = AutoLocateRuntime() ?? "";
    }

    private void SaveConfig()
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(_config,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public void Save() => SaveConfig();

    // ---------- 列表 ----------
    public List<CiPackage> LoadAll()
    {
        var list = new List<CiPackage>();
        try
        {
            Directory.CreateDirectory(Root);
            foreach (var dir in Directory.EnumerateDirectories(Root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var manifest = CiManifest.FromFolder(dir);
                if (manifest is null) continue;
                if (string.IsNullOrWhiteSpace(manifest.Id)) manifest.Id = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(manifest.Name)) manifest.Name = manifest.Id;

                var pkg = new CiPackage
                {
                    Manifest = manifest,
                    Folder = dir,
                    Enabled = !_config.Enabled.TryGetValue(manifest.Id, out var on) || on
                };
                list.Add(pkg);
            }
        }
        catch { }
        return list;
    }

    public CiPackage? Find(string id) =>
        LoadAll().FirstOrDefault(p => string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

    // ---------- 导入 ----------
    /// <summary>导入一个 .cipx / .zip，或直接导入一个已解开的 CI 插件目录。</summary>
    public CiPackage Import(string path)
    {
        if (Directory.Exists(path))
        {
            var mf = CiManifest.FromFolder(path)
                     ?? throw new InvalidDataException("这个目录里没有 manifest.yml，不是 CI 插件");
            return Place(path, mf, move: false);
        }

        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("找不到安装包", path);
        if (!file.Extension.Equals(".cipx", StringComparison.OrdinalIgnoreCase) &&
            !file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CI 插件包的扩展名是 .cipx");

        var temp = Path.Combine(Path.GetTempPath(), "citong_" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(file.FullName, temp, overwriteFiles: true);

            var folder = temp;
            if (CiManifest.FromFolder(temp) is null)
            {
                var nested = Directory.EnumerateDirectories(temp)
                    .FirstOrDefault(d => CiManifest.FromFolder(d) is not null);
                if (nested is null) throw new InvalidDataException("安装包里没有 manifest.yml，不是 CI 插件");
                folder = nested;
            }

            var manifest = CiManifest.FromFolder(folder)!;
            return Place(folder, manifest, move: true);
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }

    private CiPackage Place(string sourceFolder, CiManifest manifest, bool move)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id))
            manifest.Id = string.IsNullOrWhiteSpace(manifest.Name) ? "ci.plugin" : manifest.Name;

        var safe = string.Concat(manifest.Id.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
        var target = Path.Combine(Root, safe);

        if (Directory.Exists(target)) Directory.Delete(target, true);
        if (move)
        {
            try { Directory.Move(sourceFolder, target); }
            catch { CopyDirectory(sourceFolder, target); }
        }
        else
        {
            CopyDirectory(sourceFolder, target);
        }

        _config.Enabled[manifest.Id] = true;
        SaveConfig();

        return new CiPackage { Manifest = manifest, Folder = target, Enabled = true, Status = "已导入" };
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, file);
            var dst = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
        }
    }

    public bool Remove(CiPackage pkg)
    {
        try
        {
            if (Directory.Exists(pkg.Folder)) Directory.Delete(pkg.Folder, true);
            _config.Enabled.Remove(pkg.Manifest.Id);
            SaveConfig();
            return true;
        }
        catch { return false; }
    }

    public void SetEnabled(CiPackage pkg, bool enabled)
    {
        pkg.Enabled = enabled;
        _config.Enabled[pkg.Manifest.Id] = enabled;
        SaveConfig();
    }

    // ---------- CI 运行库定位 ----------

    /// <summary>
    /// STP 自带的 CI 插件运行环境（安装目录\data\cienv\v1）：只截取 CI 1.x 的插件运行环境
    /// （Core / Shared / PluginSdk + 插件 UI 依赖），不含 ClassIsland 主程序，不装 CI 也能跑 .cipx。
    /// 目录由 STP 从内嵌资源铺开，插件拿到的 data 目录是 data\plugins\&lt;id&gt;\data，往上两级就是 data。
    /// </summary>
    public string BuiltinEnvV1
    {
        get
        {
            try { return Path.Combine(_host.StpDataDirectory, "cienv", "v1"); }
            catch { return Path.Combine(AppContext.BaseDirectory, "data", "cienv", "v1"); }
        }
    }

    /// <summary>老版本插件里自带的那份运行环境（插件目录\runtimes\v1\profile），仍兼容。</summary>
    public string BundledProfile => Path.Combine(_host.PluginDirectory, "runtimes", "v1", "profile");

    /// <summary>
    /// STP 自带的 CI 2.x 内核（Avalonia 12 / net10）：data\cihost\v22。
    /// 它不是"截下来的运行环境"，而是把 ClassIsland 主程序编成运行库后由内核宿主驱动，
    /// 所以 2.x 插件的服务层（课表、档案、提醒宿主、设置页）都是真的。
    /// </summary>
    public string KernelDirV22
    {
        get
        {
            try { return Path.Combine(_host.StpDataDirectory, "cihost", "v22"); }
            catch { return Path.Combine(AppContext.BaseDirectory, "data", "cihost", "v22"); }
        }
    }

    public string? KernelExeV22
    {
        get
        {
            var exe = Path.Combine(KernelDirV22, "CiHostAvalonia.exe");
            return File.Exists(exe) ? exe : null;
        }
    }

    public bool HasKernel22 => KernelExeV22 is not null;

    /// <summary>
    /// STP 自带的 CI 2.0 线内核（net8 / Avalonia 11）：data\cihost\v21。
    /// CI 2.0.x–2.1.0.x 的插件是按这套栈编的，与 2.2 那套（net10 / Avalonia 12）不通用。
    /// </summary>
    public string KernelDirV21
    {
        get
        {
            try { return Path.Combine(_host.StpDataDirectory, "cihost", "v21"); }
            catch { return Path.Combine(AppContext.BaseDirectory, "data", "cihost", "v21"); }
        }
    }

    public string? KernelExeV21
    {
        get
        {
            var exe = Path.Combine(KernelDirV21, "CiHostAvalonia21.exe");
            return File.Exists(exe) ? exe : null;
        }
    }

    public bool HasKernel21 => KernelExeV21 is not null;

    /// <summary>按插件声明的 API 版本挑内核：2.0/2.1.0 走 v21，其余 2.x 走 v22。</summary>
    public string? PickKernelDir(string apiVersion)
    {
        if (apiVersion.StartsWith("2.0", StringComparison.Ordinal) ||
            apiVersion.StartsWith("2.1.0", StringComparison.Ordinal))
            return HasKernel21 ? KernelDirV21 : (HasKernel22 ? KernelDirV22 : null);
        return HasKernel22 ? KernelDirV22 : (HasKernel21 ? KernelDirV21 : null);
    }

    public bool HasBundledRuntime => FindCoreDir(BuiltinEnvV1) is not null || FindCoreDir(BundledProfile) is not null;

    /// <summary>实际拿来跑插件的运行库：STP 自带 &gt; 插件自带 &gt; 才去借用户自己装的 CI。</summary>
    public string? EffectiveCoreDir =>
        FindCoreDir(BuiltinEnvV1) is not null ? BuiltinEnvV1
        : FindCoreDir(BundledProfile) is not null ? BundledProfile
        : FindCoreDir(_config.RuntimeDir);

    /// <summary>找一个放着 ClassIsland.Core.dll 的目录（CI 2.x 在 app-x.y.z 子目录里）。</summary>
    public static string? AutoLocateRuntime()
    {
        var candidates = new List<string>();

        // 注册表里 .cipx 的关联（装了 CI 通常会有）
        try
        {
            using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\.cipx");
            if (ext?.GetValue("") is string progId && progId.Length > 0)
            {
                using var cmd = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Classes\{progId}\shell\open\command");
                if (cmd?.GetValue("") is string command && command.Contains("ClassIsland", StringComparison.OrdinalIgnoreCase))
                {
                    var exe = command.Trim();
                    if (exe.StartsWith('"')) exe = exe[1..exe.IndexOf('"', 1)];
                    else exe = exe.Split(' ')[0];
                    var dir = Path.GetDirectoryName(exe);
                    if (dir is not null) { candidates.Add(dir); candidates.Add(Path.GetDirectoryName(dir) ?? dir); }
                }
            }
        }
        catch { }

        // 常见安装位置
        candidates.Add(@"C:\Program Files\ClassIsland");
        candidates.Add(@"C:\Program Files (x86)\ClassIsland");
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassIsland"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ClassIsland"));

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                candidates.Add(Path.Combine(drive.RootDirectory.FullName, "ClassIsland"));
                foreach (var dir in Directory.EnumerateDirectories(drive.RootDirectory.FullName))
                {
                    var name = Path.GetFileName(dir);
                    if (name.StartsWith("ClassIsland", StringComparison.OrdinalIgnoreCase)) candidates.Add(dir);
                }
            }
            catch { }
        }

        foreach (var dir in candidates)
        {
            var found = FindCoreDir(dir);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>在 dir 或 dir\app-* 里找 ClassIsland.Core.dll，返回所在目录。</summary>
    public static string? FindCoreDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

        if (File.Exists(Path.Combine(dir, "ClassIsland.Core.dll"))) return dir;

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (File.Exists(Path.Combine(sub, "ClassIsland.Core.dll"))) return sub;
            }
        }
        catch { }

        return null;
    }

    /// <summary>ClassIsland 根目录（app-x.y.z 的上一级，里面有 data\Plugins）。</summary>
    public static string? ClassIslandRoot(string? runtimeDir)
    {
        var core = FindCoreDir(runtimeDir);
        if (core is null) return null;
        var name = Path.GetFileName(core);
        return name.StartsWith("app-", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(core)
            : core;
    }

    /// <summary>把这份 CI 插件复制到 ClassIsland 的 data\Plugins，下回启动 CI 就能用它。</summary>
    public string? InstallToClassIsland(CiPackage pkg)
    {
        var root = ClassIslandRoot(_config.RuntimeDir);
        if (root is null) return null;

        var target = Path.Combine(root, "data", "Plugins", pkg.Manifest.Id);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        CopyDirectory(pkg.Folder, target);
        return target;
    }
}
