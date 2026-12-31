using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SmartTeachPen.Sdk;

namespace SmartTeachInterceptorAssistant;

/// <summary>
/// SmartTeachInterceptorAssistant（STIA）：上课时的按键拦截助手。
/// 用 WH_KEYBOARD_LL 全局钩子真拦：Win 键、Win+D/E/R/L/Tab、Alt+Tab、Alt+F4、Ctrl+Esc 等，
/// 拦住的键直接吞掉不往下传；Ctrl+Alt+I 一键开关。对标 Inkeys 那套"上课别乱按"的拦截。
/// </summary>
public sealed class InterceptorPlugin : IStpPlugin, IStpSettingsPlugin, IStpCapsulePlugin
{
    private IStpHost? _host;
    private Hook _hook = null!;
    private InterceptConfig _cfg = new();

    public void OnLoad(IStpHost host)
    {
        _host = host;
        Load();
        _hook = new Hook(() => _cfg, ToggleEnabled);
        _hook.Blocked += name =>
        {
            _cfg.Hits++;
            _host?.Toast($"已拦截：{name}");
            Save();
        };
    }

    public void OnUnload()
    {
        _hook?.Dispose();
    }

    public IEnumerable<StpCapsuleItem> GetCapsuleItems()
    {
        yield return new StpCapsuleItem("stia", _cfg.Enabled ? "\uE72E" : "\uE785", _cfg.Enabled ? "拦截已开（点一下关）" : "拦截已关（点一下开）", ToggleEnabled);
    }

    public IEnumerable<StpSettingsPage> GetSettingsPages()
    {
        yield return new StpSettingsPage("stia", "SmartTeachInterceptorAssistant", "\uE72E", BuildSettings);
    }

    private void ToggleEnabled()
    {
        _cfg.Enabled = !_cfg.Enabled;
        Save();
        _host?.Toast(_cfg.Enabled ? "拦截已开启：Win / Alt+Tab / Alt+F4 都会被拦下" : "拦截已关闭");
    }

    private void Load()
    {
        try
        {
            var p = Path;
            if (File.Exists(p)) _cfg = JsonSerializer.Deserialize<InterceptConfig>(File.ReadAllText(p)) ?? new InterceptConfig();
        }
        catch { _cfg = new InterceptConfig(); }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(_host!.DataDirectory);
            File.WriteAllText(Path, JsonSerializer.Serialize(_cfg, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        }
        catch { }
    }

    private string Path => System.IO.Path.Combine(_host?.DataDirectory ?? AppContext.BaseDirectory, "intercept.json");

    private Control BuildSettings()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "按键拦截", FontSize = 20, FontWeight = FontWeight.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = "开着的时候，下面勾的按键会被拦下，不会传到系统。Ctrl + Alt + I 随时开关。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray
        });

        panel.Children.Add(SwitchRow("总开关", _cfg.Enabled, v =>
        {
            _cfg.Enabled = v;
            Save();
            _host?.Toast(v ? "拦截已开启" : "拦截已关闭");
        }));

        foreach (var (key, label) in InterceptConfig.Labels())
        {
            panel.Children.Add(SwitchRow(label, _cfg.Get(key), v =>
            {
                _cfg.Set(key, v);
                Save();
            }));
        }

        panel.Children.Add(new TextBlock
        {
            Text = $"已拦截 {_cfg.Hits} 次 · 钩子状态：{(_hook.IsHooked ? "已挂上" : "未挂上")}",
            FontSize = 11.5,
            Foreground = Brushes.Gray
        });

        return new Border { Padding = new Thickness(4), Child = panel };
    }

    private static Control SwitchRow(string label, bool value, Action<bool> onChange)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var sw = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        sw.IsCheckedChanged += (_, _) => onChange(sw.IsChecked == true);
        Grid.SetColumn(sw, 1);
        grid.Children.Add(sw);
        return new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.Parse("#22808080")),
            Padding = new Thickness(12, 6),
            Child = grid
        };
    }
}

/// <summary>拦截项开关 + 统计。</summary>
public sealed class InterceptConfig
{
    public bool Enabled { get; set; }
    public int Hits { get; set; }
    public bool Win { get; set; } = true;
    public bool WinD { get; set; } = true;
    public bool WinE { get; set; } = true;
    public bool WinR { get; set; } = true;
    public bool WinL { get; set; }
    public bool WinTab { get; set; } = true;
    public bool AltTab { get; set; } = true;
    public bool AltF4 { get; set; } = true;
    public bool CtrlEsc { get; set; } = true;
    public bool AltEsc { get; set; } = true;

    public static IEnumerable<(string Key, string Label)> Labels() => new[]
    {
        ("Win", "Win 键（开始菜单）"),
        ("WinD", "Win + D（显示桌面）"),
        ("WinE", "Win + E（打开资源管理器）"),
        ("WinR", "Win + R（运行）"),
        ("WinL", "Win + L（锁屏，慎用）"),
        ("WinTab", "Win + Tab（任务视图）"),
        ("AltTab", "Alt + Tab（切窗口）"),
        ("AltF4", "Alt + F4（关窗口）"),
        ("CtrlEsc", "Ctrl + Esc（开始菜单）"),
        ("AltEsc", "Alt + Esc（切窗口）")
    };

    public bool Get(string key) => key switch
    {
        "Win" => Win,
        "WinD" => WinD,
        "WinE" => WinE,
        "WinR" => WinR,
        "WinL" => WinL,
        "WinTab" => WinTab,
        "AltTab" => AltTab,
        "AltF4" => AltF4,
        "CtrlEsc" => CtrlEsc,
        "AltEsc" => AltEsc,
        _ => false
    };

    public void Set(string key, bool value)
    {
        switch (key)
        {
            case "Win": Win = value; break;
            case "WinD": WinD = value; break;
            case "WinE": WinE = value; break;
            case "WinR": WinR = value; break;
            case "WinL": WinL = value; break;
            case "WinTab": WinTab = value; break;
            case "AltTab": AltTab = value; break;
            case "AltF4": AltF4 = value; break;
            case "CtrlEsc": CtrlEsc = value; break;
            case "AltEsc": AltEsc = value; break;
        }
    }
}

/// <summary>WH_KEYBOARD_LL 全局钩子：返回 1 就是把键吞掉。</summary>
public sealed class Hook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;

    private readonly LowLevelProc _proc;
    private IntPtr _hookId = IntPtr.Zero;
    private readonly Func<InterceptConfig> _cfg;
    private readonly Action _toggle;

    public bool IsHooked => _hookId != IntPtr.Zero;
    public event Action<string>? Blocked;

    public Hook(Func<InterceptConfig> cfg, Action toggle)
    {
        _cfg = cfg;
        _toggle = toggle;
        _proc = Callback;
        try
        {
            _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        }
        catch { _hookId = IntPtr.Zero; }
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                var info = Marshal.PtrToStructure<KbdHookStruct>(lParam);
                var isDown = wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN;
                var vk = (int)info.vkCode;

                var ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
                var alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
                var win = (GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0;

                // 先认 Ctrl+Alt+I：不管拦截开没开，都能把拦截开关掉
                if (isDown && ctrl && alt && vk == 0x49)
                {
                    _toggle();
                    return 1;
                }

                var c = _cfg();
                if (!c.Enabled) return 0;

                string? hit = null;
                if (vk is 0x5B or 0x5C) { if (c.Win) hit = "Win 键"; }
                else if (win && vk == 0x44) { if (c.WinD) hit = "Win + D"; }
                else if (win && vk == 0x45) { if (c.WinE) hit = "Win + E"; }
                else if (win && vk == 0x52) { if (c.WinR) hit = "Win + R"; }
                else if (win && vk == 0x4C) { if (c.WinL) hit = "Win + L"; }
                else if (win && vk == 0x09) { if (c.WinTab) hit = "Win + Tab"; }
                else if (alt && vk == 0x09) { if (c.AltTab) hit = "Alt + Tab"; }
                else if (alt && vk == 0x73) { if (c.AltF4) hit = "Alt + F4"; }
                else if (ctrl && vk == 0x1B) { if (c.CtrlEsc) hit = "Ctrl + Esc"; }
                else if (alt && vk == 0x1B) { if (c.AltEsc) hit = "Alt + Esc"; }

                if (hit is null) return 0;
                if (isDown) Blocked?.Invoke(hit);
                return 1;
            }
        }
        catch { }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hookId == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hookId);
        _hookId = IntPtr.Zero;
    }

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
