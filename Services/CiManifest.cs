using System.IO;

namespace CiTong.Services;

/// <summary>CI 清单里的依赖项（manifest.yml 的 dependencies 列表）。</summary>
public sealed class CiDependency
{
    public string Id { get; set; } = "";
    public bool IsRequired { get; set; }
}

/// <summary>
/// ClassIsland 插件清单（manifest.yml）。CI 的清单是 YAML，这里只解析插件清单用到的那一小撮语法：
/// 顶层的 key: value，以及 dependencies 下的 “- id: xxx / isRequired: false” 列表。
/// </summary>
public sealed class CiManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string EntranceAssembly { get; set; } = "";
    public string Author { get; set; } = "";
    public string Version { get; set; } = "";
    public string ApiVersion { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Url { get; set; } = "";
    public List<CiDependency> Dependencies { get; } = new();

    public static CiManifest Parse(string yaml)
    {
        var m = new CiManifest();
        if (string.IsNullOrWhiteSpace(yaml)) return m;

        var section = "";
        CiDependency? current = null;

        foreach (var raw in yaml.Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#")) continue;

            var indent = line.Length - line.TrimStart().Length;

            if (indent == 0)
            {
                var colon = trimmed.IndexOf(':');
                if (colon <= 0)
                {
                    // “dependencies:” 之类没有冒号值的也走这里
                    section = trimmed.TrimEnd(':').Trim().ToLowerInvariant();
                    continue;
                }

                var key = trimmed[..colon].Trim().ToLowerInvariant();
                var value = Unquote(trimmed[(colon + 1)..].Trim());
                current = null;

                if (value.Length == 0)
                {
                    section = key;
                    continue;
                }

                section = "";
                switch (key)
                {
                    case "id": m.Id = value; break;
                    case "name": m.Name = value; break;
                    case "description": m.Description = value; break;
                    case "entranceassembly": m.EntranceAssembly = value; break;
                    case "author": m.Author = value; break;
                    case "version": m.Version = value; break;
                    case "apiversion": m.ApiVersion = value; break;
                    case "icon": m.Icon = value; break;
                    case "url": m.Url = value; break;
                }
                continue;
            }

            // 缩进行：只关心 dependencies
            if (section != "dependencies") continue;

            if (trimmed.StartsWith("-"))
            {
                current = new CiDependency();
                m.Dependencies.Add(current);
                var rest = trimmed[1..].Trim();
                ApplyDep(current, rest);
            }
            else if (current is not null)
            {
                ApplyDep(current, trimmed);
            }
        }

        if (string.IsNullOrWhiteSpace(m.Id)) m.Id = "";
        return m;
    }

    private static void ApplyDep(CiDependency dep, string pair)
    {
        var colon = pair.IndexOf(':');
        if (colon <= 0) return;
        var key = pair[..colon].Trim().ToLowerInvariant();
        var value = Unquote(pair[(colon + 1)..].Trim());
        if (key == "id") dep.Id = value;
        else if (key == "isrequired") dep.IsRequired = value.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1];
        return s;
    }

    /// <summary>从目录里读 manifest.yml（CI 叫 manifest.yml，个别包会叫 manifest.yaml）。</summary>
    public static CiManifest? FromFolder(string folder)
    {
        foreach (var name in new[] { "manifest.yml", "manifest.yaml" })
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path)) return Parse(File.ReadAllText(path));
        }
        return null;
    }
}
