using System;
using System.Diagnostics;
using System.IO;

namespace CiTong.Services;

/// <summary>
/// 用 STP 自己的 exe 当 CI 插件宿主（SmartTeachPen.exe --cihost &lt;profile&gt; --ci-plugin &lt;目录&gt;）。
/// 这样不用另带一个 .NET 宿主 exe：STP 本来就是自包含的 .NET 8 + WPF，跟 CI 1.x 同一套 UI 栈。
/// </summary>
public static class CiHostLauncher
{
    public static (bool Ok, string Message) Open(string profileDir, string pluginDir)
    {
        if (!File.Exists(Path.Combine(profileDir, "ClassIsland.Core.dll")))
            return (false, "运行时目录里没有 ClassIsland.Core.dll：" + profileDir);
        if (!Directory.Exists(pluginDir))
            return (false, "插件目录不在了：" + pluginDir);

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return (false, "找不到 SmartTeachPen.exe，没法拉起宿主");

        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            psi.ArgumentList.Add("--cihost");
            psi.ArgumentList.Add(profileDir);
            psi.ArgumentList.Add("--ci-plugin");
            psi.ArgumentList.Add(pluginDir);
            Process.Start(psi);
            return (true, "已在 STP 的内置 CI 运行时里打开");
        }
        catch (Exception ex)
        {
            return (false, "拉起宿主失败：" + ex.Message);
        }
    }
}
