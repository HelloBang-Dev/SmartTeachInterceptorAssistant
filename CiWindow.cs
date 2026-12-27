using System.Windows;
using System.Windows.Media;
using CiTong.Services;
using SmartTeachPen.Plugins;

namespace CiTong;

/// <summary>从插件列表点「打开」时用的独立窗口（内容就是 CiView）。</summary>
public sealed class CiWindow : Window
{
    public CiWindow(CiStore store, IStpHost? host)
    {
        Title = "CI通 · ClassIsland 插件桥";
        Width = 940;
        Height = 700;
        MinWidth = 720;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "MdSurface");
        Content = new CiView(store, host) { Margin = new Thickness(24, 20, 24, 12) };
        Opacity = 0;
        Loaded += (_, _) => BeginAnimation(OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
    }
}
