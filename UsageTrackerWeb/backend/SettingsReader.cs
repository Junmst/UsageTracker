using System.Text.Json;
using System.Text.Json.Serialization;
using UsageTrackerNative;

namespace UsageTrackerWeb;

/// <summary>
/// 只读读取桌面版 settings.json。
/// 网页版只取展示与主题所需字段，绝不回写（修改仍由桌面版负责）。
/// </summary>
public sealed class SettingsReader
{
    private readonly string _settingsPath;

    public SettingsReader(string dataDirectory)
    {
        // 配置存固定目录，不随数据目录迁移丢失（与 Native 侧一致）
        _settingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "时迹",
            "settings.json");
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public SettingsSnapshot Load()
    {
        if (!File.Exists(_settingsPath))
        {
            return new SettingsSnapshot();
        }

        try
        {
            using var stream = File.OpenRead(_settingsPath);
            return JsonSerializer.Deserialize<SettingsSnapshot>(stream, Options) ?? new SettingsSnapshot();
        }
        catch
        {
            return new SettingsSnapshot();
        }
    }
}

public sealed class SettingsSnapshot
{
    public string? Theme { get; set; }
    public string? Language { get; set; }
    public string? ThemeAccentColor { get; set; }
    public List<string>? ThemeAccentRecentColors { get; set; }
    public List<string>? ThemeAccentSlots { get; set; }
    public int? IdleTimeoutMinutes { get; set; }
    // 桌面悬浮小窗背景不透明度（0.1~1）；缺省视为 1（不透明）。
    public double? CompactWindowOpacity { get; set; }
    public Dictionary<string, string>? ManualSubjects { get; set; }
    // 手动分类生效时间线（历史快照语义）；旧版本只有 ManualSubjects 时按“有史以来生效”处理。
    public Dictionary<string, List<ManualSubjectScope>>? ManualSubjectScopes { get; set; }
    public Dictionary<string, List<string>>? SubjectKeywordRules { get; set; }
    public List<SubjectDefinitionDto>? SubjectDefinitions { get; set; }
    public SavedDateRange? SessionsRange { get; set; }
}

public sealed class SavedDateRange
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
}

public sealed class SubjectDefinitionDto
{
    public string Name { get; set; } = string.Empty;
    public List<SubjectParentDefinitionDto>? Parents { get; set; }
    public List<string>? Children { get; set; }
}

public sealed class SubjectParentDefinitionDto
{
    public string Name { get; set; } = string.Empty;
    public List<string>? Children { get; set; }
}
