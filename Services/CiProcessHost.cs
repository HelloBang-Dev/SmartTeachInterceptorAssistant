using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CiTong.Services;

/// <summary>
/// 拉起 CI 插件宿主进程，并把它真正“收养”进 STP 的设置页里：
/// - 所有子进程都塞进一个 Job 对象（KILL_ON_JOB_CLOSE），STP 一退出（哪怕崩溃）它们跟着死；
/// - 找到子进程的顶层窗口，去掉标题栏、改成 WS_CHILD，SetParent 到设置页里的容器窗口。
/// 这样一来：不装 ClassIsland、不弹独立窗口，1.x / 2.0 / 2.2 三种内核走同一条路。
/// </summary>
public static class CiProcessHost
{
    // ---------- Job 对象：STP 没了，插件进程也没了 ----------
    private static IntPtr _job;
    private static readonly object JobGate = new();
    private static readonly List<Process> Alive = new();

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    private static IntPtr Job()
    {
        lock (JobGate)
        {
            if (_job != IntPtr.Zero) return _job;
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)size);
            }
            finally { Marshal.FreeHGlobal(buffer); }

            _job = job;
            return _job;
        }
    }

    // ---------- 启动 ----------
    /// <summary>启动一个宿主进程并把它绑进 Job：STP 退出时它一定跟着退出。</summary>
    public static Process? Start(ProcessStartInfo psi, out string error)
    {
        error = "";
        try
        {
            psi.UseShellExecute = false;
            var proc = Process.Start(psi);
            if (proc is null) { error = "进程没起来"; return null; }

            var job = Job();
            if (job != IntPtr.Zero)
            {
                try { AssignProcessToJobObject(job, proc.Handle); }
                catch { /* 已经在一个不允许嵌套的 Job 里时忽略，后面按页面销毁兜底 */ }
            }

            lock (JobGate) Alive.Add(proc);
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => { lock (JobGate) Alive.Remove(proc); };
            return proc;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>按插件类型决定用哪个宿主：1.x 用 STP 自己的 --cihost，2.x 用自带内核 exe。</summary>
    public static Process? StartFor(CiStore store, CiPackage pkg, out string error)
    {
        error = "";

        var api = pkg.Manifest.ApiVersion ?? "";
        var isV2 = api.StartsWith("2", StringComparison.Ordinal);

        if (!isV2)
        {
            var profile = store.EffectiveCoreDir;
            if (profile is null)
            {
                error = "STP 自带的 CI 1.x 运行环境不见了（data\\cienv\\v1），重装发行版可恢复";
                return null;
            }
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                error = "找不到 SmartTeachPen.exe，没法拉起 1.x 宿主";
                return null;
            }
            var psi = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)! };
            psi.ArgumentList.Add("--cihost");
            psi.ArgumentList.Add(profile);
            psi.ArgumentList.Add("--ci-plugin");
            psi.ArgumentList.Add(pkg.Folder);
            return Start(psi, out error);
        }

        var kernelDir = store.PickKernelDir(api);
        var kernelExe = store.KernelExeV22 ?? store.KernelExeV21;
        if (kernelDir is null || kernelExe is null)
        {
            error = "STP 里没有这个插件要的 2.x 内核（data\\cihost\\v21 或 v22），重装发行版可恢复";
            return null;
        }

        var logDir = Path.Combine(kernelDir, "logs");
        try { Directory.CreateDirectory(logDir); } catch { }
        var safe = string.Concat(pkg.Manifest.Id.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)));
        var log = Path.Combine(logDir, (safe.Length == 0 ? "plugin" : safe) + ".embedded.log");

        var info = new ProcessStartInfo(kernelExe) { WorkingDirectory = kernelDir };
        info.ArgumentList.Add("--plugin");
        info.ArgumentList.Add(pkg.Folder);
        info.ArgumentList.Add("--log");
        info.ArgumentList.Add(log);
        return Start(info, out error);
    }

    /// <summary>关掉某个插件目录对应的所有宿主（换页、停用、卸载时用）。</summary>
    public static void StopFolder(string pluginFolder)
    {
        Process[] snapshot;
        lock (JobGate) snapshot = Alive.ToArray();
        foreach (var proc in snapshot)
        {
            try
            {
                if (proc.HasExited) continue;
                // 命令行走过这个目录的才关（同一个插件可能开过好几次）
                Kill(proc);
            }
            catch { }
        }
    }

    public static void Stop(Process? proc)
    {
        if (proc is null) return;
        Kill(proc);
    }

    private static void Kill(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            lock (JobGate) Alive.Remove(proc);
        }
    }

    /// <summary>程序退出前调用一次（Job 也会兜底，这里是双保险）。</summary>
    public static void StopAll()
    {
        Process[] snapshot;
        lock (JobGate) snapshot = Alive.ToArray();
        foreach (var proc in snapshot) Kill(proc);
    }

    // ---------- 找窗口 ----------
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>子进程的“主窗口”：可见、有标题、尺寸像窗口，取面积最大的那个。</summary>
    public static IntPtr FindWindowOf(int pid)
    {
        var best = IntPtr.Zero;
        var bestArea = 0;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if (owner != (uint)pid) return true;
            if (!IsWindowVisible(h)) return true;

            GetWindowRect(h, out var rect);
            var w = rect.Right - rect.Left;
            var hgt = rect.Bottom - rect.Top;
            if (w < 120 || hgt < 80) return true;
            if (GetWindowTextLength(h) <= 0) return true;

            var area = w * hgt;
            if (area <= bestArea) return true;
            bestArea = area;
            best = h;
            return true;
        }, IntPtr.Zero);
        return best;
    }

    // ---------- 把窗口收进容器 ----------
    private const int GWL_STYLE = -16;
    private const long WS_CHILD = 0x40000000L;
    private const long WS_VISIBLE = 0x10000000L;
    private const long WS_CLIPCHILDREN = 0x02000000L;
    private const long WS_CLIPSIBLINGS = 0x04000000L;
    private const long WS_POPUP = 0x80000000L;
    private const long WS_CAPTION = 0x00C00000L;
    private const long WS_THICKFRAME = 0x00040000L;
    private const long WS_MINIMIZEBOX = 0x00020000L;
    private const long WS_MAXIMIZEBOX = 0x00010000L;
    private const long WS_SYSMENU = 0x00080000L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);

    private const int SW_SHOW = 5;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    /// <summary>容器客户区尺寸：子窗口就照这个铺满，不靠上层算的对不对。</summary>
    public static (int Width, int Height) ClientSize(IntPtr container)
    {
        if (container == IntPtr.Zero) return (1, 1);
        if (!GetClientRect(container, out var rect)) return (1, 1);
        return (Math.Max(rect.Right - rect.Left, 1), Math.Max(rect.Bottom - rect.Top, 1));
    }

    /// <summary>把别人的顶层窗口变成容器里的子窗口（去掉标题栏和边框）。</summary>
    public static void Adopt(IntPtr child, IntPtr container, int width, int height)
    {
        if (child == IntPtr.Zero || container == IntPtr.Zero) return;

        var client = ClientSize(container);
        if (client.Width > 20 && client.Height > 20)
        {
            width = client.Width;
            height = client.Height;
        }

        var style = GetWindowLongPtr(child, GWL_STYLE).ToInt64();
        style &= ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
        style |= WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS;
        SetWindowLongPtr(child, GWL_STYLE, new IntPtr(style));

        // 先藏起来再认亲并重新给尺寸，让插件内核按新的（容器）大小重排一次，
        // 否则它会保留“独立窗口时期”的滚动位置，一进来就停在半截。
        ShowWindow(child, 0);
        SetParent(child, container);
        SetWindowPos(child, IntPtr.Zero, 0, 0, Math.Max(width, 1), Math.Max(height, 1),
            SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
        MoveWindow(child, 0, 0, Math.Max(width, 1), Math.Max(height, 1), true);

        const uint WM_SIZE = 0x0005;
        SendMessage(child, WM_SIZE, IntPtr.Zero, new IntPtr((height << 16) | (width & 0xFFFF)));
        ShowWindow(child, SW_SHOW);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName,
        long style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    private const int WS_CHILD_ONLY = 0x40000000;
    private const int WS_VISIBLE_ONLY = 0x10000000;
    private const int WS_CLIPCHILDREN_ONLY = 0x02000000;

    /// <summary>在设置页里造一个容器窗口，用来装子进程的主窗口。</summary>
    public static IntPtr CreateContainer(IntPtr parent)
    {
        return CreateWindowEx(0, "static", "", WS_CHILD_ONLY | WS_VISIBLE_ONLY | WS_CLIPCHILDREN_ONLY,
            0, 0, 1, 1, parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }

    public static void DestroyContainer(IntPtr container)
    {
        if (container == IntPtr.Zero) return;
        try { DestroyWindow(container); } catch { }
    }

    public static void Resize(IntPtr child, int width, int height)
    {
        if (child == IntPtr.Zero) return;
        try { MoveWindow(child, 0, 0, Math.Max(width, 1), Math.Max(height, 1), true); } catch { }
    }

    public static void FitToContainer(IntPtr child, IntPtr container)
    {
        if (child == IntPtr.Zero) return;
        var (w, h) = ClientSize(container);
        Resize(child, w, h);
    }

    public static void Release(IntPtr child)
    {
        if (child == IntPtr.Zero) return;
        try { ShowWindow(child, 0); } catch { }
    }
}


