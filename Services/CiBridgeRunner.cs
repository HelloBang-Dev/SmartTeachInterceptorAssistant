using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace CiTong.Services;

/// <summary>
/// 用侧进程跑 CI 插件：CI 2.x 的插件是按 .NET 10 编的，STP 自己是 .NET 8，
/// 直接把 dll 读进来会“缺 System.Runtime 10.0.0.0”。所以真正执行交给随插件带的
/// CiBridge.exe（.NET 10 控制台程序），它借 ClassIsland 的运行库把插件装起来。
/// </summary>
public static class CiBridgeRunner
{
    private sealed class BridgeReport
    {
        public bool Ok { get; set; }
        public bool Loaded { get; set; }
        public bool Instantiated { get; set; }
        public string Stage { get; set; } = "";
        public string EntryType { get; set; } = "";
        public string Message { get; set; } = "";
        public List<string> Notes { get; set; } = new();
        public List<string> Missing { get; set; } = new();
    }

    private static readonly Dictionary<string, Process> Running = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsRunning(string id) => Running.TryGetValue(id, out var p) && !p.HasExited;

    public static void Stop(string id)
    {
        if (!Running.Remove(id, out var p)) return;
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch { }
        try { p.Dispose(); } catch { }
    }

    public static CiRunResult Run(CiPackage pkg, string? coreDir, string? bridgeExe, bool execute)
    {
        var result = new CiRunResult();

        if (bridgeExe is null || !File.Exists(bridgeExe))
        {
            result.Summary = "缺少 CiBridge.exe（插件包不完整），改用进程内加载。";
            return CiRunner.Probe(pkg, coreDir, execute);
        }

        var reportPath = Path.Combine(Path.GetTempPath(), "citong_" + Guid.NewGuid().ToString("N") + ".json");

        var psi = new ProcessStartInfo(bridgeExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(bridgeExe)!
        };
        psi.ArgumentList.Add("--plugin");
        psi.ArgumentList.Add(pkg.Folder);
        psi.ArgumentList.Add("--entry");
        psi.ArgumentList.Add(pkg.Manifest.EntranceAssembly);
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add(execute ? "run" : "probe");
        if (!string.IsNullOrWhiteSpace(coreDir))
        {
            psi.ArgumentList.Add("--core");
            psi.ArgumentList.Add(coreDir);
        }
        if (execute) psi.ArgumentList.Add("--hold");
        psi.ArgumentList.Add("--report");
        psi.ArgumentList.Add(reportPath);

        Process? proc = null;
        try
        {
            Stop(pkg.Manifest.Id);
            proc = Process.Start(psi);
            if (proc is null)
            {
                result.Summary = "CiBridge 启动失败";
                return result;
            }

            var ready = false;
            if (execute)
            {
                // 等插件报 READY（进程保持运行）；超时说明没起来
                var read = Task.Run(() => proc.StandardOutput.ReadLine());
                ready = read.Wait(TimeSpan.FromSeconds(30)) && read.Result is not null &&
                        read.Result.StartsWith("CITONG-READY", StringComparison.Ordinal);
            }
            else
            {
                proc.WaitForExit(30000);
            }

            var report = ReadReport(reportPath);
            if (report is null)
            {
                result.Summary = execute && !ready ? "CiBridge 没有返回结果（插件初始化超时或崩溃）" : "CiBridge 没有返回结果";
                if (!execute && proc.HasExited) result.Notes.Add("退出码 " + proc.ExitCode);
                if (proc.HasExited) proc.Dispose(); else Running[pkg.Manifest.Id] = proc;
                return result;
            }

            result.Loaded = report.Loaded;
            result.Instantiated = report.Instantiated;
            result.Started = report.Ok && report.Stage == "started";
            result.Summary = report.Message;
            result.Notes.AddRange(report.Notes);
            result.Missing.AddRange(report.Missing);
            if (report.EntryType.Length > 0) result.Notes.Insert(0, "入口类型：" + report.EntryType);

            if (execute && result.Started && !proc.HasExited)
            {
                Running[pkg.Manifest.Id] = proc;
            }
            else
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }

            return result;
        }
        catch (Exception ex)
        {
            result.Summary = "调用 CiBridge 失败：" + ex.Message;
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
            return result;
        }
        finally
        {
            try { if (File.Exists(reportPath)) File.Delete(reportPath); } catch { }
        }
    }

    private static BridgeReport? ReadReport(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<BridgeReport>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { return null; }
    }
}
