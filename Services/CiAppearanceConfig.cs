using System.IO;
using System.Text.Json;

namespace CiTong.Services;

/// <summary>
/// 「模拟 ClassIsland 外观」：CI 插件跑起来时用哪一套亮/暗 + 主题色。
/// 存在 CI通 插件自己的数据目录里，内核启动时通过管道来问。
/// </summary>
public sealed class CiAppearanceConfig
{
    /// <summary>follow（跟随 STP） / light（亮色） / dark（暗色）。</summary>
    public string Mode { get; set; } = "follow";

    /// <summary>主题色，#RRGGBB。</summary>
    public string Accent { get; set; } = "#4C8DF6";

    public static string FilePath(string dataDir) => Path.Combine(dataDir, "ci-appearance.json");

    public static CiAppearanceConfig Load(string dataDir)
    {
        try
        {
            var path = FilePath(dataDir);
            if (File.Exists(path))
                return JsonSerializer.Deserialize<CiAppearanceConfig>(File.ReadAllText(path)) ?? new CiAppearanceConfig();
        }
        catch { }
        return new CiAppearanceConfig();
    }

    public void Save(string dataDir)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(FilePath(dataDir),
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>跟随 STP 时用 STP 自己的深浅色，否则用固定值。</summary>
    public bool ResolveDark(bool stpDark) => Mode switch
    {
        "dark" => true,
        "light" => false,
        _ => stpDark
    };
}
