using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace CiTong.Services;

/// <summary>
/// CI 虚拟机：拿本机 ClassIsland 的运行库，在 STP 数据目录里克隆一台「独立的 CI」。
/// 它有自己的 data（配置、课表档案、插件目录），和系统里那台 ClassIsland 互不影响，
/// 相当于卓易通那种「一台机器里再跑一台系统」的思路，只是这里虚拟的是 ClassIsland。
///
/// 两条硬约束（实测）：
/// 1. 运行库必须真复制进虚拟机目录，不能用目录联接（CI 会按真实 exe 路径算 data 目录，联接连到原安装就变成同一台）；
/// 2. ClassIsland 是单实例程序，同一时间只能有一台 CI 在跑，启动虚拟机前得先退出正在运行的 CI。
/// </summary>
public sealed class CiVm
{
    private readonly string _root;

    public CiVm(string stpDataDirectory)
        => _root = Path.Combine(stpDataDirectory, "ciplugins", "vm");

    public string Root => _root;
    public string DataDir => Path.Combine(_root, "data");
    public string PluginDir => Path.Combine(DataDir, "Plugins");
    public string Launcher => Path.Combine(_root, "ClassIsland.exe");
    public string LogDir => Path.Combine(DataDir, "Logs");

    /// <summary>虚拟机磁盘已经建好（启动器在）。</summary>
    public bool Ready => File.Exists(Launcher);

    public bool HasData => Directory.Exists(DataDir) && File.Exists(Path.Combine(DataDir, "Settings.json"));

    // ================= 创建 =================

    /// <summary>
    /// 从本机 CI 安装目录克隆一台虚拟机：启动器 + app-x.y.z 整份复制，可选把现有配置 / 课表档案一起搬过来。
    /// </summary>
    public (bool Ok, string Message) Create(string runtimeDir, bool cloneConfig, Action<string>? progress = null)
    {
        var srcRoot = CiStore.ClassIslandRoot(runtimeDir);
        if (srcRoot is null) return (false, "先在上面指定 ClassIsland 运行库目录，才能克隆虚拟机");
        var srcApp = CiStore.FindCoreDir(runtimeDir);
        if (srcApp is null) return (false, "没在运行库里找到 app-x.y.z 目录");

        try
        {
            progress?.Invoke("准备虚拟机磁盘…");
            Directory.CreateDirectory(_root);

            // 1. 启动器与清单（PDC 那套 files.json / PackageType 得跟着走）
            foreach (var name in new[] { "ClassIsland.exe", "files.json", "files.uvars.json", "PackageType" })
            {
                var from = Path.Combine(srcRoot, name);
                if (File.Exists(from)) File.Copy(from, Path.Combine(_root, name), overwrite: true);
            }

            // 2. 运行库整份复制（不能用联接，原因见类注释）
            var appName = Path.GetFileName(srcApp);
            var dstApp = Path.Combine(_root, appName);
            progress?.Invoke($"复制运行库（约 {DirSize(srcApp) / 1024 / 1024} MB）…");
            CopyDir(srcApp, dstApp);

            // 3. 数据盘
            Directory.CreateDirectory(PluginDir);
            if (cloneConfig)
            {
                progress?.Invoke("克隆配置与课表档案…");
                var srcData = Path.Combine(srcRoot, "data");
                CopyFileIfExists(Path.Combine(srcData, "Settings.json"), Path.Combine(DataDir, "Settings.json"));
                CopyDirIfExists(Path.Combine(srcData, "Config"), Path.Combine(DataDir, "Config"));
                CopyDirIfExists(Path.Combine(srcData, "Profiles"), Path.Combine(DataDir, "Profiles"));
                CopyDirIfExists(Path.Combine(srcData, "Plugins"), PluginDir);

                // 虚拟机里主界面要能点开，否则克隆来的「隐藏主界面」会让人以为没起来
                PatchSettings();
            }

            // 4. 把 CI 认为「已经初始化过」的运行时目录先建好，否则首次启动会弹一遍欢迎向导
            foreach (var name in new[] { "Logs", "Cache", "Temp", "Backups" })
                Directory.CreateDirectory(Path.Combine(DataDir, name));

            progress?.Invoke("虚拟机已就绪");
            return (true, $"虚拟机已建好：{_root}");
        }
        catch (Exception ex)
        {
            return (false, "建虚拟机失败：" + ex.Message);
        }
    }

    private void PatchSettings()
    {
        var path = Path.Combine(DataDir, "Settings.json");
        if (!File.Exists(path)) return;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node is null) return;
            node["IsMainWindowVisible"] = true;      // 克隆来的「隐藏主界面」清掉
            node["IsWelcomeWindowShowed"] = true;    // 跳过欢迎向导
            File.WriteAllText(path, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = false }),
                new UTF8Encoding(false));
        }
        catch { }
    }

    public void Delete()
    {
        Stop();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    // ================= 启停 =================

    /// <summary>虚拟机进程（路径在虚拟机目录里的那个 CI）。</summary>
    public Process? Running()
    {
        foreach (var name in new[] { "ClassIsland.Desktop", "ClassIsland" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName ?? "";
                    if (path.StartsWith(_root, StringComparison.OrdinalIgnoreCase)) return p;
                }
                catch { }
            }
        }
        return null;
    }

    /// <summary>系统里另一台（真实安装的）ClassIsland 的进程，跑虚拟机前要让路。</summary>
    public Process? Foreign()
    {
        foreach (var name in new[] { "ClassIsland.Desktop", "ClassIsland" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName ?? "";
                    if (!path.StartsWith(_root, StringComparison.OrdinalIgnoreCase)) return p;
                }
                catch { }
            }
        }
        return null;
    }

    public (bool Ok, string Message) Start()
    {
        if (!Ready) return (false, "虚拟机还没建，先点「创建虚拟机」");
        if (Running() is { } already) return (true, $"虚拟机已经在运行（PID {already.Id}）");

        var foreign = Foreign();
        if (foreign is not null)
            return (false, $"系统里已经有一台 ClassIsland 在跑（PID {foreign.Id}）。ClassIsland 是单实例程序，" +
                           "要先退出它，虚拟机才能启动。");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Launcher,
                WorkingDirectory = _root,
                UseShellExecute = true
            };
            Process.Start(psi);

            // 启动器会再拉起 ClassIsland.Desktop，等它出现
            Process? vmProc = null;
            var end = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < end)
            {
                Thread.Sleep(400);
                if (Running() is { } p) { vmProc = p; break; }
            }
            if (vmProc is null) return (true, "虚拟机已启动（还在初始化，稍等它自己出窗口）");

            // 虚拟机第一次启动，CI 会弹一次「欢迎使用 …」向导，不点掉它就不写 data。
            // 这里替用户点掉，最多等 45 秒。
            var logBefore = NewestLog();
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(1500);
                DismissWelcome(vmProc.Id);
                if (NewestLog() != logBefore) break;   // 已经开始写日志 = 初始化过了
            }
            return (true, $"虚拟机已启动（PID {vmProc.Id}）");
        }
        catch (Exception ex)
        {
            return (false, "启动失败：" + ex.Message);
        }
    }

    private string? NewestLog()
    {
        try
        {
            if (!Directory.Exists(LogDir)) return null;
            var files = Directory.GetFiles(LogDir, "*.log");
            return files.Length == 0 ? null : files.OrderByDescending(File.GetLastWriteTime).First();
        }
        catch { return null; }
    }

    /// <summary>用 UI Automation 找到 CI 欢迎向导里的「确定 / 继续」按钮并点掉。</summary>
    private static void DismissWelcome(int pid)
    {
        try
        {
            var root = System.Windows.Automation.AutomationElement.RootElement;
            var cond = new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ProcessIdProperty, (int)pid);
            var wins = root.FindAll(System.Windows.Automation.TreeScope.Children, cond);
            foreach (System.Windows.Automation.AutomationElement w in wins)
            {
                var textCond = new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.AutomationElement.ControlTypeProperty,
                    System.Windows.Automation.ControlType.Text);
                var isWelcome = false;
                foreach (System.Windows.Automation.AutomationElement t in w.FindAll(System.Windows.Automation.TreeScope.Descendants, textCond))
                {
                    var n = t.Current.Name ?? "";
                    if (n.Contains("欢迎使用") || n.Contains("此版本仅供开发人员")) { isWelcome = true; break; }
                }
                if (!isWelcome) continue;

                var btnCond = new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.AutomationElement.ControlTypeProperty,
                    System.Windows.Automation.ControlType.Button);
                foreach (System.Windows.Automation.AutomationElement b in w.FindAll(System.Windows.Automation.TreeScope.Descendants, btnCond))
                {
                    var name = b.Current.Name ?? "";
                    if (name is "确定" or "继续" or "开始")
                    {
                        ((System.Windows.Automation.InvokePattern)b.GetCurrentPattern(
                            System.Windows.Automation.InvokePattern.Pattern)).Invoke();
                        return;
                    }
                }
            }
        }
        catch { }
    }

    public (bool Ok, string Message) Stop()
    {
        var killed = 0;
        foreach (var name in new[] { "ClassIsland.Desktop", "ClassIsland" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName ?? "";
                    if (!path.StartsWith(_root, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(4000);
                    killed++;
                }
                catch { }
            }
        }
        return killed > 0 ? (true, "虚拟机已关机") : (true, "虚拟机本来就没开着");
    }

    // ================= 装插件 =================

    /// <summary>把 .cipx 解到虚拟机的 data\Plugins\&lt;id&gt;，下次启动虚拟机就生效。</summary>
    public (bool Ok, string Message) InstallCipx(string cipxPath)
    {
        if (!Directory.Exists(DataDir)) return (false, "虚拟机还没建，先点「创建虚拟机」");
        var temp = Path.Combine(Path.GetTempPath(), "stp_civm_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(temp);
            ZipFile.ExtractToDirectory(cipxPath, temp, overwriteFiles: true);

            var id = ReadManifestId(temp) ?? Path.GetFileNameWithoutExtension(cipxPath);
            var target = Path.Combine(PluginDir, id);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            CopyDir(temp, target);
            return (true, $"已装进虚拟机：{id}（下次启动虚拟机生效）");
        }
        catch (Exception ex)
        {
            return (false, "装进虚拟机失败：" + ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }

    /// <summary>把已经导入 STP 的插件目录复制进虚拟机。</summary>
    public (bool Ok, string Message) InstallFolder(string sourceFolder, string id)
    {
        if (!Directory.Exists(DataDir)) return (false, "虚拟机还没建，先点「创建虚拟机」");
        if (!Directory.Exists(sourceFolder)) return (false, "源目录不在了：" + sourceFolder);
        try
        {
            var target = Path.Combine(PluginDir, id);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            CopyDir(sourceFolder, target);
            return (true, $"已装进虚拟机：{id}（下次启动虚拟机生效）");
        }
        catch (Exception ex)
        {
            return (false, "装进虚拟机失败：" + ex.Message);
        }
    }

    /// <summary>直接杀掉虚拟机里正在跑的 CI，等于「强制重启」。</summary>
    public void Restart() { Stop(); Thread.Sleep(600); Start(); }

    private static string? ReadManifestId(string dir)
    {
        foreach (var name in new[] { "manifest.yml", "manifest.yaml", "manifest.json" })
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) continue;
            foreach (var line in File.ReadAllLines(path))
            {
                var t = line.Trim();
                if (!t.StartsWith("id", StringComparison.OrdinalIgnoreCase)) continue;
                var idx = t.IndexOf(':');
                if (idx < 0) continue;
                var value = t[(idx + 1)..].Trim().Trim('"', '\'');
                if (value.Length > 0) return value;
            }
        }
        return null;
    }

    // ================= 状态 =================

    public string StatusText()
    {
        if (!Ready) return "未创建。创建后会在这儿出现一台独立运行的 CI（自己的配置、课表和插件目录）。";
        var running = Running();
        var size = DirSize(_root);
        var plugins = Directory.Exists(PluginDir) ? Directory.GetDirectories(PluginDir).Length : 0;
        var head = running is not null ? $"运行中（PID {running.Id}）" : "已关机";
        return $"{head} · 磁盘 {size / 1024 / 1024} MB · 虚拟机插件 {plugins} 个 · {_root}";
    }

    public string LastLogLine()
    {
        try
        {
            if (!Directory.Exists(LogDir)) return "";
            var file = new DirectoryInfo(LogDir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
            if (file is null) return "";
            var lines = File.ReadAllLines(file.FullName);
            for (var i = lines.Length - 1; i >= 0; i--)
                if (lines[i].Trim().Length > 0) return lines[i].Length > 160 ? lines[i][..160] : lines[i];
        }
        catch { }
        return "";
    }

    // ================= 工具 =================

    private static void CopyFileIfExists(string from, string to)
    {
        if (File.Exists(from))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, overwrite: true);
        }
    }

    private static void CopyDirIfExists(string from, string to)
    {
        if (Directory.Exists(from)) CopyDir(from, to);
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.EnumerateDirectories(from))
            CopyDir(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    private static long DirSize(string dir)
    {
        try
        {
            long sum = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch { return 0; }
    }
}
