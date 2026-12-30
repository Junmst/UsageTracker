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

    private readonly object _sync = new();
    private SettingsSnapshot? _cached;
    private (long Time, long Length) _cachedStamp;

    public SettingsReader(string dataDirectory, string? settingsPath = null)
    {
        // 配置存固定目录，不随数据目录迁移丢失（与 Native 侧一致）
        _settingsPath = settingsPath ?? Path.Combine(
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

    public string Version
    {
        get
        {
            var file = new FileInfo(_settingsPath);
            return file.Exists ? $"{file.LastWriteTimeUtc.Ticks}:{file.Length}" : "missing";
        }
    }

    public SettingsSnapshot Load()
    {
        lock (_sync)
        {
            var file = new FileInfo(_settingsPath);
            if (!file.Exists) return new SettingsSnapshot();
            var stamp = (file.LastWriteTimeUtc.Ticks, file.Length);
            if (_cached is not null && stamp == _cachedStamp) return _cached;
            try
            {
                using var stream = new FileStream(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var snapshot = JsonSerializer.Deserialize<SettingsSnapshot>(stream, Options) ?? new SettingsSnapshot();
                _cached = snapshot;
                _cachedStamp = stamp;
                return snapshot;
            }
            catch (IOException) { return _cached ?? new SettingsSnapshot(); }
            catch (JsonException) { return _cached ?? new SettingsSnapshot(); }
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
