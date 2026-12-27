using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CiTong.Services;
using Microsoft.Win32;
using SmartTeachPen.Plugins;

namespace CiTong;

/// <summary>CI通主界面：运行环境状态 + 导入的 CI 插件列表（设置页和插件窗口共用）。</summary>
public partial class CiView : UserControl
{
    private readonly CiStore? _store;
    private readonly IStpHost? _host;
    private CiAppearanceConfig _appearance = new();
    private bool _appearanceInit;
    private bool _ready;

    public CiView()
    {
        InitializeComponent();
        AllowDrop = true;
        Drop += OnDrop;
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        Loaded += (_, _) =>
        {
            LoadAppearance();
            if (_ready) return;
            _ready = true;
            Refresh();
        };
    }

    public CiView(CiStore store, IStpHost? host) : this()
    {
        _store = store;
        _host = host;
    }

    private void Toast(string message)
    {
        try { _host?.Toast(message); } catch { }
    }

    // ---------- 模拟 ClassIsland 外观 ----------

    /// <summary>给 CI 插件挑的预设主题色（与 STP 自带配色同源）。</summary>
    private static readonly (string Hex, string Name)[] AccentPresets =
    {
        ("#4C8DF6", "蓝"), ("#00B578", "绿"), ("#FF8A3D", "橙"),
        ("#F04E62", "红"), ("#8B5CF6", "紫"), ("#00A6C0", "青")
    };

    private void BuildAccentSwatches()
    {
        if (AccentRow is null) return;
        AccentRow.Children.Clear();

        foreach (var (hex, name) in AccentPresets)
        {
            var ring = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Margin = new Thickness(0, 0, 8, 0),
                Cursor = Cursors.Hand,
                ToolTip = name,
                Tag = hex,
                Child = new Border
                {
                    Width = 18,
                    Height = 18,
                    CornerRadius = new CornerRadius(9),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf(hex)
                }
            };
            ring.MouseLeftButtonUp += (_, _) => PickAccent(hex);
            AccentRow.Children.Add(ring);
        }
    }

    private static Brush BrushOf(string hex)
        => (Brush)new BrushConverter().ConvertFromString(hex)!;

    private void PickAccent(string hex)
    {
        _appearance.Accent = hex;
        if (AccentBox is not null) AccentBox.Text = hex;
        SaveAppearance();
    }

    private void MarkAccentSelection()
    {
        if (AccentRow is null) return;
        var primary = TryFindResource("MdPrimary") as Brush ?? BrushOf("#4C8DF6");
        foreach (Border ring in AccentRow.Children.OfType<Border>())
            ring.BorderBrush = ReferenceEquals(ring.Tag as string, _appearance.Accent) ||
                               string.Equals(ring.Tag as string, _appearance.Accent, StringComparison.OrdinalIgnoreCase)
                ? primary
                : Brushes.Transparent;
    }

    private void LoadAppearance()
    {
        if (_appearanceInit) return;
        _appearanceInit = true;
        try
        {
            _appearance = _host is null ? new CiAppearanceConfig() : CiAppearanceConfig.Load(_host.DataDirectory);

            SegFollow.IsChecked = _appearance.Mode == "follow";
            SegLight.IsChecked = _appearance.Mode == "light";
            SegDark.IsChecked = _appearance.Mode == "dark";
            AccentBox.Text = _appearance.Accent;

            if (AccentRow is not null && AccentRow.Children.Count == 0) BuildAccentSwatches();
            MarkAccentSelection();
        }
        catch { }
        finally { _appearanceInit = false; }
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (_appearanceInit) return;
        _appearance.Mode = ReferenceEquals(sender, SegDark) ? "dark"
            : ReferenceEquals(sender, SegLight) ? "light" : "follow";
        SaveAppearance();
    }

    private void AccentBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_appearanceInit || AccentBox is null) return;
        if (!TryNormalizeHex(AccentBox.Text, out var hex)) return;
        if (string.Equals(hex, _appearance.Accent, StringComparison.OrdinalIgnoreCase)) return;
        _appearance.Accent = hex;
        SaveAppearance();
    }

    private void AccentApply_Click(object sender, RoutedEventArgs e)
    {
        if (!TryNormalizeHex(AccentBox.Text, out var hex))
        {
            Toast("主题色要写成 #RRGGBB，例如 #4C8DF6");
            return;
        }
        _appearance.Accent = hex;
        AccentBox.Text = hex;
        SaveAppearance();
    }

    private static bool TryNormalizeHex(string? text, out string hex)
    {
        hex = "";
        var s = (text ?? "").Trim();
        if (!s.StartsWith("#")) s = "#" + s;
        if (s.Length != 7) return false;
        for (var i = 1; i < 7; i++)
            if (!Uri.IsHexDigit(s[i])) return false;
        hex = s.ToUpperInvariant();
        return true;
    }

    private void SaveAppearance()
    {
        try
        {
            _appearance.Save(_host?.DataDirectory ?? "");
            MarkAccentSelection();
            if (AppearanceHint is not null)
                AppearanceHint.Text = "已保存：" +
                    (_appearance.Mode switch { "dark" => "暗色", "light" => "亮色", _ => "跟随 STP" }) +
                    " · 主题色 " + _appearance.Accent +
                    "。对新打开的 CI 插件页生效，已开着的点「重新载入」。";
        }
        catch { }
    }

    // ---------- 刷新 ----------
    public void Refresh()
    {
        if (_store is null) return;

        var bundled = _store.HasBundledRuntime;
        var external = CiStore.FindCoreDir(_store.RuntimeDir);
        var kernel22 = _store.HasKernel22;
        var kernel21 = _store.HasKernel21;

        if (bundled)
        {
            RuntimeText.Text = "运行环境就绪（STP 自带，不含 ClassIsland 主程序）：" + _store.EffectiveCoreDir +
                               "\n· 1.x 插件：截取的 CI 1.x 插件运行环境，界面和逻辑直接在 STP 里跑；" +
                               "\n· 2.0 线插件（API 2.0–2.1.0，net8 / Avalonia 11）：" + (kernel21
                                   ? "STP 自带 2.0 内核 " + _store.KernelDirV21
                                   : "缺 data\\cihost\\v21，重装发行版可恢复") +
                               "；" +
                               "\n· 2.2 线插件（API 2.1.1+，net10 / Avalonia 12）：" + (kernel22
                                   ? "STP 自带 2.2 内核 " + _store.KernelDirV22
                                   : "缺 data\\cihost\\v22，重装发行版可恢复") +
                               "；" +
                               "\n· 上课 / 下课 / 预备提醒统一由 SmartTeachIsland 发出，这里不重复弹；" +
                               "\n· CI 插件自己弹的提醒也交给 SmartTeachIsland 用同款横幅 + 特效渲染，语音走 STP 的 TTS；" +
                               "\n· 全程不装 ClassIsland，也不会另开一台 CI 主界面。" +
                               (external is not null ? "\n· 另外检测到本机 ClassIsland：" + external : "");
        }
        else if (external is not null)
        {
            RuntimeText.Text = "STP 自带运行环境缺失，临时改用本机 ClassIsland：" + external +
                               "\n（重装 STP 会重新铺好 data\\cienv\\v1。）";
        }
        else
        {
            RuntimeText.Text = "没有可用的 CI 插件运行环境：data\\cienv\\v1 不见了。" +
                               "重装 STP 主程序即可恢复（运行环境内嵌在 exe 里）。";
        }

        RuntimeText.Foreground = bundled || external is not null
            ? (Brush)FindResource("MdOnSurfaceVariant")
            : (Brush)FindResource("MdError");

        var list = _store.LoadAll();
        ListPanel.Children.Clear();
        foreach (var pkg in list) ListPanel.Children.Add(MakeCard(pkg));

        EmptyBox.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border MakeCard(CiPackage pkg)
    {
        var card = new Border
        {
            Style = (Style)FindResource("CiCard")
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 图标
        var iconBox = new Border
        {
            Width = 46, Height = 46, CornerRadius = new CornerRadius(12),
            Background = (Brush)FindResource("MdPrimaryContainer"),
            Margin = new Thickness(0, 0, 13, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        try
        {
            var icon = pkg.IconPath;
            if (icon.Length > 0)
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(icon);
                bmp.EndInit();
                iconBox.Child = new Image { Source = bmp, Stretch = Stretch.Uniform, Margin = new Thickness(5) };
            }
        }
        catch { }
        if (iconBox.Child is null)
            iconBox.Child = new TextBlock
            {
                Text = "CI", FontSize = 15, FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("MdOnPrimaryContainer"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        Grid.SetColumn(iconBox, 0);
        grid.Children.Add(iconBox);

        // 中间信息
        var info = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = pkg.Name, FontSize = 15, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(Chip("v" + Fallback(pkg.Manifest.Version, "?")));
        if (pkg.Manifest.ApiVersion.Length > 0) titleRow.Children.Add(Chip("CI API " + pkg.Manifest.ApiVersion));
        if (!pkg.Enabled) titleRow.Children.Add(Chip("已停用"));
        info.Children.Add(titleRow);

        var sub = new List<string>();
        if (pkg.Manifest.Author.Length > 0) sub.Add(pkg.Manifest.Author);
        sub.Add(pkg.Manifest.Id);
        sub.Add(pkg.FileCount + " 个文件");
        if (pkg.Manifest.Dependencies.Count > 0)
            sub.Add("依赖 " + string.Join("、", pkg.Manifest.Dependencies.Select(d => d.Id + (d.IsRequired ? "(必需)" : ""))));
        info.Children.Add(new TextBlock
        {
            Text = string.Join("  ·  ", sub), FontSize = 12, Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("MdOnSurfaceVariant")
        });

        if (pkg.Manifest.Description.Length > 0)
            info.Children.Add(new TextBlock
            {
                Text = pkg.Manifest.Description, FontSize = 12.5, Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap, MaxHeight = 40,
                Foreground = (Brush)FindResource("MdOnSurface")
            });

        var status = new TextBlock
        {
            Text = pkg.Status, FontSize = 12, Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = pkg.Status.StartsWith("已在") || pkg.Status.StartsWith("可加载")
                ? (Brush)FindResource("MdPrimary")
                : (Brush)FindResource("MdOnSurfaceVariant")
        };
        info.Children.Add(status);

        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        // 右侧操作
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 0, 0, 0) };

        var check = new Button { Content = "检测", Style = (Style)FindResource("CiBtnGhost"), Padding = new Thickness(13, 5, 13, 5) };
        check.Click += (_, _) => DoProbe(pkg, execute: false);
        actions.Children.Add(check);

        var isV2 = pkg.Manifest.ApiVersion.StartsWith("2", StringComparison.Ordinal);
        var k21 = pkg.Manifest.ApiVersion.StartsWith("2.0", StringComparison.Ordinal) ||
                  pkg.Manifest.ApiVersion.StartsWith("2.1.0", StringComparison.Ordinal);
        var kernelDir = _store?.PickKernelDir(pkg.Manifest.ApiVersion);
        var hasKernel = kernelDir is not null;
        var kernelTag = k21 ? "2.0" : "2.2";
        var open = new Button
        {
            Content = isV2 ? (hasKernel ? $"打开界面（{kernelTag} 内核）" : $"打开界面（缺 {kernelTag} 内核）") : "打开界面",
            Style = (Style)FindResource("CiBtn"),
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(6, 0, 0, 0),
            IsEnabled = !isV2 || hasKernel,
            ToolTip = isV2
                ? (hasKernel
                    ? $"用 STP 自带的 CI {kernelTag} 内核打开：ClassIsland 主程序当运行库，不装 CI、不弹 CI 主界面"
                    : "STP 里没有对应的 2.x 内核目录，重装发行版可恢复")
                : "在 STP 自带的内置运行时里打开这个插件的设置页，不需要安装 ClassIsland"
        };
        open.Click += (_, _) =>
        {
            if (isV2) OpenKernel2x(pkg);
            else OpenHost(pkg);
        };
        actions.Children.Add(open);

        if (_store is not null && CiStore.ClassIslandRoot(_store.RuntimeDir) is not null)
        {
            var toCi = new Button { Content = "装进 CI", Style = (Style)FindResource("CiBtnGhost"), Padding = new Thickness(13, 5, 13, 5), Margin = new Thickness(6, 0, 0, 0) };
            toCi.ToolTip = "复制到 ClassIsland 的 data\\Plugins，下次启动 ClassIsland 就能用它";
            toCi.Click += (_, _) =>
            {
                try
                {
                    var target = _store.InstallToClassIsland(pkg);
                    Toast(target is null ? "没找到 ClassIsland 安装目录" : "已装进 ClassIsland：" + pkg.Name);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("复制失败：" + ex.Message, "CI通", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            actions.Children.Add(toCi);
        }


        var update = new Button { Content = "更新…", Style = (Style)FindResource("CiBtnGhost"), Padding = new Thickness(13, 5, 13, 5), Margin = new Thickness(6, 0, 0, 0) };
        update.ToolTip = $"选一个新版 .cipx 覆盖当前 v{Fallback(pkg.Manifest.Version, "?")}；插件自己的设置存在 CI 配置里，不受影响";
        update.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Title = $"更新「{pkg.Name}」（当前 v{Fallback(pkg.Manifest.Version, "?")}）",
                Filter = "ClassIsland 插件包 (*.cipx)|*.cipx|压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog() != true) return;

            var oldVersion = pkg.Manifest.Version;
            CiBridgeRunner.Stop(pkg.Manifest.Id);
            try
            {
                var updated = _store!.Import(dlg.FileName);
                if (!string.Equals(updated.Manifest.Id, pkg.Manifest.Id, StringComparison.OrdinalIgnoreCase))
                    Toast($"装进来的是另一个插件：{updated.Name} v{Fallback(updated.Manifest.Version, "?")}");
                else if (!string.Equals(updated.Manifest.Version, oldVersion, StringComparison.OrdinalIgnoreCase))
                    Toast($"{pkg.Name} 已更新 {Fallback(oldVersion, "?")} → {Fallback(updated.Manifest.Version, "?")}");
                else
                    Toast($"{pkg.Name} 已重新导入（v{Fallback(updated.Manifest.Version, "?")}）");
                Refresh();
            }
            catch (Exception ex)
            {
                MessageBox.Show("更新失败：" + ex.Message, "CI通", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        actions.Children.Add(update);

        var remove = new Button { Content = "卸载", Style = (Style)FindResource("CiBtnGhost"), Padding = new Thickness(13, 5, 13, 5), Margin = new Thickness(6, 0, 0, 0) };
        remove.Click += (_, _) =>
        {
            if (MessageBox.Show($"从 STP 里移除「{pkg.Name}」？\n只会删 data\\ciplugins\\{pkg.Manifest.Id}，不动 ClassIsland 里的原件。",
                    "CI通", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            CiBridgeRunner.Stop(pkg.Manifest.Id);
            _store!.Remove(pkg);
            Toast("已移除 " + pkg.Name);
            Refresh();
        };
        actions.Children.Add(remove);

        var toggle = new CheckBox
        {
            Style = (Style)FindResource("CiSwitch"),
            IsChecked = pkg.Enabled,
            Margin = new Thickness(10, 3, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "启用 / 停用"
        };
        toggle.Checked += (_, _) => { _store!.SetEnabled(pkg, true); Refresh(); };
        toggle.Unchecked += (_, _) => { CiBridgeRunner.Stop(pkg.Manifest.Id); _store!.SetEnabled(pkg, false); Refresh(); };
        actions.Children.Add(toggle);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        card.Child = grid;
        card.ToolTip = pkg.Folder;
        return card;
    }

    private Border Chip(string text) => new()
    {
        Background = (Brush)FindResource("MdSurfaceContainerHigh"),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(7, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text, FontSize = 11,
            Foreground = (Brush)FindResource("MdOnSurfaceVariant")
        }
    };

    private static string Fallback(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    // ---------- 动作 ----------
    /// <summary>在 STP 自带的内置运行时里打开插件界面（不用装 CI，也不另起一个宿主 exe）。</summary>
    private void OpenHost(CiPackage pkg)
    {
        if (_store is null) return;
        var profile = _store.EffectiveCoreDir;
        if (profile is null)
        {
            Toast("没有可用的 CI 运行时，先看上面「插件运行时」那条");
            return;
        }

        var result = CiHostLauncher.Open(profile, pkg.Folder);
        pkg.Status = result.Ok ? "已在内置运行时里打开界面" : result.Message;
        if (!result.Ok) MessageBox.Show(result.Message, "CI通", MessageBoxButton.OK, MessageBoxImage.Warning);
        else Toast("正在打开 " + pkg.Name);
        Refresh();
    }

    /// <summary>用 STP 自带的 2.x 内核打开插件的真实界面（ClassIsland 编成运行库，不装 CI）。</summary>
    private void OpenKernel2x(CiPackage pkg)
    {
        if (_store is null) return;
        var dir = _store.PickKernelDir(pkg.Manifest.ApiVersion);
        if (dir is null)
        {
            MessageBox.Show("STP 里找不到 2.x 内核目录（data\\cihost\\v21 或 v22），重装发行版可恢复。", "CI通",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var result = CiKernelLauncher.Open(dir, pkg.Folder, pkg.Manifest.Id);
        pkg.Status = result.Ok ? "2.x 内核已启动（不是 CI 主程序，只有这个插件）" : result.Message;
        if (!result.Ok) MessageBox.Show(result.Message, "CI通", MessageBoxButton.OK, MessageBoxImage.Warning);
        else Toast("正在用 2.x 内核打开 " + pkg.Name);
        Refresh();
    }

    private void DoProbe(CiPackage pkg, bool execute)
    {
        if (_store is null) return;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            // 检测走进程内加载：内置运行时是 CI 1.x（net8），和 STP 同一套栈
            var result = CiRunner.Probe(pkg, _store.EffectiveCoreDir, execute);
            var text = result.Summary;
            if (result.Missing.Count > 0) text += "（" + string.Join("；", result.Missing.Take(3)) + "）";
            pkg.Status = text;
            Refresh();

            if (execute && result.Started)
                Toast("CI 插件已在后台进程启动：" + pkg.Name);
            else if (!execute)
                Toast("检测完成：" + pkg.Name);
            else
                Toast("没能启动：" + pkg.Name + "，原因见卡片");
        }
        catch (Exception ex)
        {
            pkg.Status = "检测出错：" + ex.Message;
            Refresh();
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void Import_Click(object sender, RoutedEventArgs e) => PickAndImport();

    private void PickAndImport()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 ClassIsland 插件包",
            Filter = "ClassIsland 插件包 (*.cipx)|*.cipx|压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        Import(dlg.FileName);
    }

    public void Import(string path)
    {
        if (_store is null) return;
        try
        {
            var pkg = _store.Import(path);
            Toast("已导入 CI 插件：" + pkg.Name);
            Refresh();
        }
        catch (Exception ex)
        {
            MessageBox.Show("导入失败：" + ex.Message, "CI通", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (_store is null) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;

        foreach (var file in files)
        {
            if (Directory.Exists(file)) { Import(file); continue; }
            var ext = Path.GetExtension(file);
            if (ext.Equals(".cipx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                Import(file);
        }
    }

    private void PickRuntime_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null) return;
        var dlg = new OpenFolderDialog { Title = "选择 ClassIsland 安装目录" };
        if (dlg.ShowDialog() != true) return;

        var dir = CiStore.FindCoreDir(dlg.FolderName);
        if (dir is null)
        {
            MessageBox.Show("这个目录里没有 ClassIsland.Core.dll。\n请选 ClassIsland 安装目录（里面会有 app-x.y.z 子目录）。",
                "CI通", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _store.RuntimeDir = dir;
        Refresh();
        Toast("CI 运行库已连接");
    }

    private void AutoRuntime_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null) return;
        var dir = CiStore.AutoLocateRuntime();
        if (dir is null)
        {
            Toast("没自动找到 ClassIsland，请手动指定目录");
            return;
        }
        _store.RuntimeDir = dir;
        Refresh();
        Toast("已找到 CI 运行库");
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_store is null) return;
        try
        {
            Directory.CreateDirectory(_store.Root);
            System.Diagnostics.Process.Start("explorer.exe", $"\"{_store.Root}\"");
        }
        catch { }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
}

