using System.IO;
using System.Windows;
using System.Windows.Controls;
using CiTong.Services;
using SmartTeachPen.Plugins;

namespace CiTong;

/// <summary>
/// CI通：把 ClassIsland 的插件包（.cipx）接进 SmartTeachPen。
/// - IStpPlugin：加载时建好 CI 插件仓库（data\ciplugins）；
/// - IStpUiPlugin：插件卡片上可以「打开」一个独立窗口；
/// - IStpSettingsPlugin：设置 → CI通 下面是管理页，再往下**每个 CI 插件各占一项**，
///   点进去就是那个插件自己的设置界面，直接嵌在 STP 设置窗里，不另开窗口；
/// - IStpFileHandler：接管 .cipx，双击 CI 插件包就交给它导入。
/// </summary>
public sealed class CiTongPlugin : IStpPlugin, IStpUiPlugin, IStpSettingsPlugin, IStpFileHandler
{
    private IStpHost? _host;
    private CiStore? _store;
    private CiNotifyServer? _notify;
    private List<string>? _componentList;

    public string Name => "CI通";

    public string Title => "CI通 · ClassIsland 插件桥";

    public void OnLoad(IStpHost host)
    {
        _host = host;
        try { _store = CiStore.Ensure(host); }
        catch (Exception ex) { host.Toast("CI通初始化失败：" + ex.Message); }

        // 提醒 / 语音 / 外观的管道服务：CI 内核从这里把请求发回 STP
        try
        {
            _notify = new CiNotifyServer(
                () => host.DataDirectory,
                () => host.IsDark,
                host.Toast,
                text => host.Speak(text));
            _notify.Start();
        }
        catch (Exception ex) { host.Toast("CI通提醒桥启动失败：" + ex.Message); }

        // 把「哪些 CI 插件带组件」挂到服务总线上：STI 的组件条从这里取，
        // 这样带组件扩展的 CI 插件在 STI 里也能占一格（界面仍由 CI 内核渲染）。
        try
        {
            _componentList = new List<string>();
            foreach (var pkg in _store?.LoadAll() ?? new List<CiPackage>())
            {
                if (!pkg.Enabled) continue;
                var n = CountComponents(pkg);
                if (n > 0) _componentList.Add($"{pkg.Name}（{n} 个组件）");
            }
            StpServiceBus.Provide("stp.ci.components", _componentList);
        }
        catch (Exception ex) { host.Toast("CI通组件桥启动失败：" + ex.Message); }
    }

    public void OnUnload()
    {
        _store?.Save();
        try { _notify?.Dispose(); } catch { }
        _notify = null;
        // STP 退出时把所有 CI 宿主一起收掉（另外还有 Job 对象兜底）
        if (_componentList is not null) StpServiceBus.Withdraw("stp.ci.components", _componentList);
        _componentList = null;
        CiProcessHost.StopAll();
        _store = null;
        _host = null;
    }

    private CiStore Store => _store ??= CiStore.Ensure(_host ?? throw new InvalidOperationException("CI通还没加载"));

    /// <summary>插件包里带几个组件：CI 插件把组件 dll 放 Components 目录下。</summary>
    private static int CountComponents(CiPackage pkg)
    {
        try
        {
            var dir = Path.Combine(pkg.Folder, "Components");
            if (!Directory.Exists(dir)) return 0;
            return Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).Length;
        }
        catch { return 0; }
    }

    public FrameworkElement CreateView() => new CiView(Store, _host);

    /// <summary>
    /// 设置页列表：第一条是 CI通 自己的管理页，后面每个启用的 CI 插件各一条。
    /// 导航上的名字就是插件名，图标沿用插件图标对应的字形。
    /// </summary>
    public IReadOnlyList<IStpSettingsPage> SettingsPages
    {
        get
        {
            var pages = new List<IStpSettingsPage> { new CiSettingsPage(this, CreateView) };

            CiStore store;
            try { store = Store; }
            catch { return pages; }

            List<CiPackage> installed;
            try { installed = store.LoadAll(); }
            catch { return pages; }

            foreach (var pkg in installed
                         .Where(p => p.Enabled)
                         .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(pkg.Manifest.Id)) continue;
                pages.Add(new CiSettingsPage(this, () => new CiPluginPage(store, pkg, _host), pkg.Name, "\uE7C3"));
            }

            return pages;
        }
    }

    public IEnumerable<string> Extensions => new[] { ".cipx" };

    public void Open(string path)
    {
        try
        {
            var pkg = Store.Import(path);
            MessageBox.Show($"已导入 CI 插件「{pkg.Name}」。\n\n它现在出现在 设置 → CI通 里，可以检测依赖、运行或卸载。",
                "CI通", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("导入失败：" + ex.Message, "CI通", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private sealed class CiSettingsPage : IStpSettingsPage
    {
        private readonly CiTongPlugin _owner;
        private readonly Func<FrameworkElement> _create;

        public CiSettingsPage(CiTongPlugin owner, Func<FrameworkElement> create, string? title = null, string icon = "")
        {
            _owner = owner;
            _create = create;
            Title = title ?? "CI通";
            Icon = string.IsNullOrEmpty(icon) ? "\uE74C" : icon;
        }

        public string Title { get; }

        public string Icon { get; }

        public FrameworkElement CreateView() => _create();
    }
}

