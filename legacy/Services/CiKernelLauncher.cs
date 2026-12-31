using System.Diagnostics;
using System.IO;

namespace CiTong.Services;

/// <summary>
/// CI 2.x（Avalonia 12 / net10）插件内核启动器。
/// STP 自带 <c>data\cihost\v22</c>：里面是编成运行库的 ClassIsland 主程序 + 无界面内核宿主，
/// 不装 ClassIsland、也不会有 CI 主界面出现，插件的服务层和设置页都是真的。
/// </summary>
public static class CiKernelLauncher
{
    public sealed record Result(bool Ok, string Message);

    public static Result Open(string kernelDir, string pluginFolder, string pluginId)
    {
        // v22 的内核宿主是 CiHostAvalonia.exe，v21（net8 线）是 CiHostAvalonia21.exe
        var exe = new[] { "CiHostAvalonia.exe", "CiHostAvalonia21.exe" }
            .Select(name => Path.Combine(kernelDir, name))
            .FirstOrDefault(File.Exists);
        if (exe is null)
            return new Result(false, "STP 里没有 2.x 内核：内核宿主 exe 不见了（重装发行版可恢复）");

        try
        {
            var logDir = Path.Combine(kernelDir, "logs");
            Directory.CreateDirectory(logDir);
            var safe = string.Concat(pluginId.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
            var log = Path.Combine(logDir, safe + ".log");

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = kernelDir
            };
            psi.ArgumentList.Add("--plugin");
            psi.ArgumentList.Add(pluginFolder);
            psi.ArgumentList.Add("--log");
            psi.ArgumentList.Add(log);

            Process.Start(psi);
            return new Result(true, "已用 STP 自带 2.x 内核打开（内核日志：" + log + "）");
        }
        catch (Exception ex)
        {
            return new Result(false, "启动 2.x 内核失败：" + ex.Message);
        }
    }
}
