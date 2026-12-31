using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CiTong.Services;
using SmartTeachPen.Plugins;

namespace CiTong;

/// <summary>
/// 一个 CI 插件一个设置页：设置 → CI通 下面按插件名列一项，点进去就是这个插件自己的设置界面。
/// 界面不是另开的窗口，而是把宿主进程的窗口收进这里的容器（SetParent），
/// 所以看起来和 STP 自带的设置页一模一样；页面离开或 STP 退出，宿主进程一起关掉。
/// </summary>
public sealed class CiPluginPage : UserControl
{
    private readonly CiStore _store;
    private readonly CiPackage _package;
    private readonly IStpHost? _host;
    private readonly TextBlock _status = new();
    private readonly KernelBox _box;

    public CiPluginPage(CiStore store, CiPackage package, IStpHost? host)
    {
        _store = store;
        _package = package;
        _host = host;
        _box = new KernelBox(store, package, SetStatus);

        Padding = new Thickness(28, 24, 28, 20);
        Background = Brushes.Transparent;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(BuildHeader());

        var frame = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Res("MdSurfaceContainerLow", Brushes.Transparent),
            BorderBrush = Res("MdOutline", Brushes.Gray),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 14, 0, 0),
            ClipToBounds = true,
            Child = _box
        };
        Grid.SetRow(frame, 1);
        root.Children.Add(frame);

        _status.FontSize = 12;
        _status.Margin = new Thickness(2, 8, 0, 0);
        _status.TextWrapping = TextWrapping.Wrap;
        _status.Foreground = Res("MdOnSurfaceVariant", Brushes.Gray);
        Grid.SetRow(_status, 2);
        root.Children.Add(_status);

        Content = root;

        ClipToBounds = true;   // 嵌进来的窗口再大也只能在页面里显示
        Loaded += (_, _) => _box.EnsureStarted();
        // 这一页被收掉（换页 / 关设置）时只解绑窗口，不杀内核：
        // 插件该跑的继续跑，回来还能再收进来。
        Unloaded += (_, _) => _box.Detach();
    }

    private void SetStatus(string text)
    {
        if (Dispatcher.CheckAccess()) _status.Text = text;
        else Dispatcher.BeginInvoke(new Action(() => _status.Text = text));
    }

    private Brush Res(string key, Brush fallback)
    {
        try { return TryFindResource(key) as Brush ?? fallback; }
        catch { return fallback; }
    }

    private UIElement BuildHeader()
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(buttons, 1);

        var reload = new Button
        {
            Content = "重新载入",
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(8, 0, 0, 0),
            Style = TryFindResource("CiBtnGhost") as Style
        };
        reload.Click += (_, _) => _box.Reload();
        buttons.Children.Add(reload);

        var popup = new Button
        {
            Content = "单独开窗",
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(8, 0, 0, 0),
            Style = TryFindResource("CiBtnGhost") as Style
        };
        popup.ToolTip = "嵌在页面里时文件选择框可能弹不出来，可以改用独立窗口打开同一个插件";
        popup.Click += (_, _) => _box.OpenInWindow();
        buttons.Children.Add(popup);

        // 左：图标 + 名字 + 版本 + API（用 Grid 的星号列，长文字才会自动换行，不把页撑宽）
        var left = new Grid { VerticalAlignment = VerticalAlignment.Center };
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        left.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBox = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(9),
            Background = Res("MdPrimaryContainer", Brushes.SteelBlue),
            Margin = new Thickness(0, 0, 11, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        try
        {
            var path = _package.IconPath;
            if (path.Length > 0 && File.Exists(path))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                iconBox.Child = new Image { Source = bmp, Stretch = Stretch.Uniform, Margin = new Thickness(4) };
            }
        }
        catch { }
        iconBox.Child ??= new TextBlock
        {
            Text = "CI", FontSize = 12, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("MdOnPrimaryContainer", Brushes.White)
        };
        Grid.SetColumn(iconBox, 0);
        left.Children.Add(iconBox);

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        nameRow.Children.Add(new TextBlock
        {
            Text = _package.Name,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("MdOnSurface", Brushes.White)
        });
        if (_package.Manifest.Version.Length > 0)
            nameRow.Children.Add(Chip("v" + _package.Manifest.Version));
        if (_package.Manifest.ApiVersion.Length > 0)
            nameRow.Children.Add(Chip("CI API " + _package.Manifest.ApiVersion));
        texts.Children.Add(nameRow);

        texts.Children.Add(new TextBlock
        {
            Text = "界面来自这个 CI 插件本身，跑在 STP 自带的内核里；关掉 STP 它一并退出。",
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("MdOnSurfaceVariant", Brushes.Gray)
        });
        Grid.SetColumn(texts, 1);
        left.Children.Add(texts);

        Grid.SetColumn(left, 0);
        row.Children.Add(left);
        row.Children.Add(buttons);
        return row;
    }

    private Border Chip(string text) => new()
    {
        Background = Res("MdSurfaceContainerHigh", Brushes.DimGray),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(7, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = Res("MdOnSurfaceVariant", Brushes.Gainsboro)
        }
    };

    /// <summary>真正装别人家窗口的盒子：造容器窗口 → 拉起宿主 → 找到窗口 → SetParent 收进来。</summary>
    private sealed class KernelBox : HwndHost
    {
        private readonly CiStore _store;
        private readonly CiPackage _package;
        private readonly Action<string> _status;

        private IntPtr _container;
        private IntPtr _child;
        private Process? _proc;
        private DispatcherTimer? _poll;
        private int _ticks;
        private bool _started;

        public KernelBox(CiStore store, CiPackage package, Action<string> status)
        {
            _store = store;
            _package = package;
            _status = status;
        }

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            _container = CiProcessHost.CreateContainer(hwndParent.Handle);
            return new HandleRef(this, _container);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            Detach();                       // 先把窗口放回桌面，别跟着容器一起销毁
            CiProcessHost.DestroyContainer(hwnd.Handle);
            _container = IntPtr.Zero;
        }

        private const int WM_SIZE = 0x0005;

        protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_SIZE && _child != IntPtr.Zero)
                CiProcessHost.FitToContainer(_child, hwnd);   // 跟着容器铺满，不用自己算宽高
            return IntPtr.Zero;
        }

        public void EnsureStarted()
        {
            if (_started)
            {
                // 之前跑过：内核还活着就把它的窗口重新收进来，别重复起进程
                if (_proc is { HasExited: false } && _child == IntPtr.Zero) BeginPoll();
                return;
            }
            _started = true;
            Launch();
        }

        /// <summary>页面被收起来时调用：窗口放回桌面，进程留着继续跑（插件后台逻辑不断）。</summary>
        public void Detach()
        {
            FinishPoll();
            if (_child != IntPtr.Zero)
            {
                try { CiProcessHost.Release(_child); } catch { }
                _child = IntPtr.Zero;
            }
            if (_proc is { HasExited: false })
                _status("这一页收了，插件还在后台跑（插件窗口已经放回桌面）。");
        }

        private void BeginPoll()
        {
            FinishPoll();
            _ticks = 0;
            _poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            _poll.Tick += (_, _) => Poll();
            _poll.Start();
        }

        private void Launch()
        {
            StopProcess();

            _proc = CiProcessHost.StartFor(_store, _package, out var error);
            if (_proc is null)
            {
                _status("没法启动：「" + _package.Name + "」" + error);
                return;
            }

            _status("正在启动 " + _package.Name + " 的内核…（界面会直接出现在下面）");
            BeginPoll();
        }

        private void Poll()
        {
            _ticks++;

            if (_proc is null)
            {
                FinishPoll();
                return;
            }

            if (_proc.HasExited)
            {
                FinishPoll();
                _status("内核已经退出（退出码 " + _proc.ExitCode + "）。插件可能不兼容这个内核，日志在 data\\cihost 里。");
                return;
            }

            var hwnd = CiProcessHost.FindWindowOf(_proc.Id);
            if (hwnd != IntPtr.Zero)
            {
                FinishPoll();
                Embed(hwnd);
                return;
            }

            if (_ticks > 220)   // ≈15 秒
            {
                FinishPoll();
                _status("内核起来了，但一直没出窗口。可以点右上角「单独开窗」看它到底怎么了。");
            }
        }

        private void Embed(IntPtr hwnd)
        {
            if (_container == IntPtr.Zero) return;
            _child = hwnd;

            CiProcessHost.Adopt(hwnd, _container, (int)ActualWidth, (int)ActualHeight);
            _status("已嵌入：「" + _package.Name + "」直接在 STP 里用，关掉这一页或关掉 STP 它都会退出。");
        }

        private void FinishPoll()
        {
            _poll?.Stop();
            _poll = null;
        }

        public void Reload()
        {
            _child = IntPtr.Zero;
            _status("重新载入…");
            Launch();
        }

        /// <summary>兜底出口：少数插件在嵌入下排版不对时，单独开一个窗口（还是同一个内核）。</summary>
        public void OpenInWindow()
        {
            try
            {
                var api = _package.Manifest.ApiVersion ?? "";
                if (api.StartsWith("2", StringComparison.Ordinal))
                {
                    var dir = _store.PickKernelDir(api);
                    if (dir is not null) CiKernelLauncher.Open(dir, _package.Folder, _package.Manifest.Id);
                }
                else
                {
                    var profile = _store.EffectiveCoreDir;
                    if (profile is not null) CiHostLauncher.Open(profile, _package.Folder);
                }
                _status("已经另开一个窗口（原窗口还在这一页里）。");
            }
            catch (Exception ex)
            {
                _status("开窗失败：" + ex.Message);
            }
        }

        public void Stop()
        {
            FinishPoll();
            StopProcess();
        }

        private void StopProcess()
        {
            var proc = _proc;
            _proc = null;
            _child = IntPtr.Zero;
            if (proc is null) return;
            CiProcessHost.Stop(proc);
        }
    }
}









