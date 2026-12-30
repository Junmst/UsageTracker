using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
namespace UsageTrackerNative;
[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(UsageTrackerState))]
[JsonSerializable(typeof(UsageTrackerSettings))]
[JsonSerializable(typeof(SavedDateRange))]
[JsonSerializable(typeof(UsageSessionRecord))]
[JsonSerializable(typeof(SubjectDefinition))]
[JsonSerializable(typeof(SubjectParentDefinition))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
[JsonSerializable(typeof(ManualSubjectScope))]
[JsonSerializable(typeof(List<ManualSubjectScope>))]
[JsonSerializable(typeof(Dictionary<string, List<ManualSubjectScope>>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<ParallelActivitySnapshot>))]
[JsonSerializable(typeof(List<UsageSessionRecord>))]
public partial class UsageTrackerJsonContext : JsonSerializerContext
{
}
public sealed class UsageTrackerService : IDisposable
{
    public const string StartupCompactArgument = "--headless";
    public const string LegacyStartupCompactArgument = "--startup-compact";
    public const string ExportDirectoryName = "导出数据";
    public const string DataDirectoryName = AppDataDirectoryName;
    public const string DataFileNameForUninstall = "usage-tracker.db";
    private const string StartupRegistryValueName = "时迹";
    /// <summary>唯一数据目录：数据库、settings.json、web-preferences.json 全部存这里。</summary>
    private const string AppDataDirectoryName = "时迹";
    private const string SettingsDirectoryName = AppDataDirectoryName;
    private const string SettingsFileName = "settings.json";
    private const string LegacyAutoUnclassifiedLabel = "自动未分类";
    private const string ManualUnclassifiedLabel = "未分类";
    private const int DefaultIdleTimeoutMinutes = 1;
    private const int MaxDataRetentionDays = 3650;
    private const int MaxImportFileSizeBytes = 32 * 1024 * 1024;
    private const int MaxImportZipSizeBytes = 512 * 1024 * 1024;
    private const int ParallelAudioStartSampleThreshold = 2;
    private const int ParallelAudioStopSampleThreshold = 3;
    private static readonly TimeSpan ForegroundMediaAudioGracePeriod = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ForegroundVideoPlaybackGracePeriod = TimeSpan.FromSeconds(8);
    // 状态点“看视频”指示的去抖宽限：播放状态在样本间短暂抖动时避免呼吸闪烁；暂停后约 3 秒熄灭。
    private static readonly TimeSpan ForegroundVideoIndicationGrace = TimeSpan.FromSeconds(3);
    private const string UsageDataZipEntryName = "usage-data.json";
    private const string FullBackupDataZipEntryName = "full-backup.json";
    private const string FullBackupSettingsZipEntryName = "settings.json";
    private const int MaxImportHistoryRecords = 50000;
    private const string DefaultManualIdleShortcutText = "";
    private static readonly TimeSpan SleepGapThreshold = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LongIdleMediaProtectionThreshold = TimeSpan.FromMinutes(30);
    // 轮询级诊断日志默认关闭：开启后 startup.log 会以每 5 秒一条的速度增长（历史上涨到 170MB+，并拖累磁盘与安全软件）
    private static readonly bool VerboseDiagnosticsEnabled =
        string.Equals(Environment.GetEnvironmentVariable("USAGETRACKER_VERBOSE"), "1", StringComparison.OrdinalIgnoreCase);
    private static readonly SubjectDefinition[] DefaultSubjects = [];
    private readonly System.Threading.Timer _pollTimer;
    private readonly System.Threading.Timer _idleClickTimer;
    private readonly SemaphoreSlim _workGate = new(1, 1);
    private readonly string _dataDirectory;
    private readonly string _settingsFilePath;
    private readonly UsageTrackerRepository _repository;
    private readonly SubjectPreviewCache _subjectPreviewCache;
    private string? _previewRulesVersion;
    private readonly Dictionary<string, SubjectResolution> _previewKeywordCache = new(StringComparer.Ordinal);
    private readonly List<UsageSessionRecord> _history = new();
    private const int MaxHistoryLength = 2000;  // _history 最大长度，超长时丢弃最旧记录
    private readonly object _historyLock = new();
    private readonly ConcurrentDictionary<string, UsageSessionRecord> _sessionById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, UsageSessionRecord> _dirtyRecords = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _manualSubjects = new(StringComparer.OrdinalIgnoreCase);
    // 手动分类时间线（权威存储）：key=进程|窗口标题，值=按生效时间升序的节点列表。
    // _manualSubjects 只是其“当前生效值”的派生缓存，供新记录落库等场景使用，二者必须同步维护。
    private readonly Dictionary<string, List<ManualSubjectScope>> _manualSubjectScopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ParallelAudioStabilityState> _parallelAudioStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _subjectKeywordRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SubjectDefinition> _subjectDefinitions = new();
    private readonly List<string> _themeAccentRecentColors = new();
    private readonly List<string> _themeAccentSlots = ["#ED0012", "#2563EB", "#16A34A"];
    private readonly List<string> _parallelActivityWhitelistProcesses = DefaultParallelActivityWhitelistProcesses();
    private UsageSessionRecord? _activeRecord;
    // 当前前台会话内的后台媒体并行累计：白名单进程名 -> 本会话去抖通过后的有声秒数（支持多进程同时存在）。
    // 音乐在会话中途停止只停止后续累加，已累计值保留到会话关闭落库，避免“只记最后一拍”丢失整段并行历史。
    private readonly Dictionary<string, double> _sessionParallelSeconds = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _sessionParallelLastTickAt;
    private DateTime _lastParallelAudioStateLogAt = DateTime.MinValue;
    private DateTime? _lastCaptureTime;
    private bool _isDisposed;
    private readonly object _saveLock = new();
    private IncrementalSaveRequest? _pendingSaveRequest;
    private bool _saveWorkerRunning;
    private readonly ManualResetEventSlim _saveIdleEvent = new(true);
    // SQLite incremental save tracking
    private readonly HashSet<string> _dirtyRecordIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deletedRecordIds = new();
    private bool _fullSyncNeeded;
    private bool _activeSessionDirty;
    private bool _settingsDirty;
    // 配置文件热重载：settings.json 是唯一共享配置源，多实例同时运行时保持规则同步
    private FileSystemWatcher? _settingsWatcher;
    private System.Threading.Timer? _settingsReloadTimer;
    private DateTime _settingsReloadRequestedAtUtc = DateTime.MinValue;
    private string _lastWrittenRulesSignature = string.Empty;
    private readonly object _settingsSyncLock = new();
    // 渐进数据加载状态
    private DataLoadPhase _dataLoadPhase = DataLoadPhase.Idle;
    private DateTime _loadedRangeStart = DateTime.MaxValue;
    private DateTime _loadedRangeEnd = DateTime.MinValue;
    private readonly object _loadLock = new();
    public DataLoadPhase DataLoadPhase => _dataLoadPhase;
    public event EventHandler? DataLoadProgressChanged;
    private DateTime? _manualIdleStartedAt;
    private DateTime? _idleAwaitingClickStartedAt;
    private bool _manualIdleRequested;
    private bool _wasMouseButtonDown;
    // 空闲期间的光标位置基线：用于识别数位板书写等指针移动（部分笔驱动不更新 GetLastInputInfo，但会移动系统光标）
    private CursorPoint? _idleLastCursorPos;
    private volatile bool _isForegroundVideoPlayback;
    private bool _lastVideoDetected;
    private DateTime _lastForegroundVideoAt;
    private string? _lastForegroundAudioProcess;
    private DateTime _lastForegroundAudioAt;
    public event EventHandler<SessionChangedEventArgs>? SessionChanged;
    public UsageSession? ActiveSession => _activeRecord is null ? null : ToActiveSession(_activeRecord, DateTime.Now, ResolveSubjectForDisplay(_activeRecord));
    public int IdleTimeoutMinutes { get; private set; } = DefaultIdleTimeoutMinutes;
    public const double DefaultCompactWindowOpacity = 1.0;
    // 桌面悬浮小窗背景不透明度（仅背景），缺省完全不透明。
    public double CompactWindowOpacity { get; private set; } = DefaultCompactWindowOpacity;
    public string ManualIdleShortcutText { get; private set; } = DefaultManualIdleShortcutText;
    public SubjectDeleteBehavior SubjectDeleteBehavior { get; private set; } = SubjectDeleteBehavior.PreserveHistory;
    public int DataRetentionDays => MaxDataRetentionDays;
    public string Theme { get; private set; } = "Dark";
    public string Language { get; private set; } = "zh";
    public string ThemeAccentColor { get; private set; } = "#C62828";
    public IReadOnlyList<string> ThemeAccentRecentColors => _themeAccentRecentColors;
    public IReadOnlyList<string> ThemeAccentSlots => _themeAccentSlots;
    public IReadOnlyList<string> ParallelActivityWhitelistProcesses => _parallelActivityWhitelistProcesses;
    public DateTime? EarliestSessionDate
    {
        get
        {
            if (_cachedEarliestDate is null)
                _cachedEarliestDate = _repository.GetEarliestDate();
            return _cachedEarliestDate;
        }
    }
    private DateTime? _cachedEarliestDate;
    private TimeSpan IdleTimeout => TimeSpan.FromMinutes(IdleTimeoutMinutes);
    public bool IsIdle => _idleAwaitingClickStartedAt.HasValue || _activeRecord is null || _manualIdleStartedAt.HasValue;
    public bool IsManualIdleMode => _idleAwaitingClickStartedAt.HasValue || _manualIdleStartedAt.HasValue;
    /// <summary>前台正在观看视频（浏览器视频/本地播放器/腾讯视频等，含音频宽限去抖）。</summary>
    public bool IsForegroundVideoPlayback => _isForegroundVideoPlayback;
    public DateTime? LastCapturedAt => _lastCaptureTime;
    public long InputActivityVersion => SystemActivityMonitor.InputActivityVersion;
    public UsageTrackerService()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _dataDirectory = Path.Combine(localAppData, AppDataDirectoryName);
        // 启动前把历史目录的库/配置一次性合并到唯一目录（已存在则跳过）
        LegacyDataMigration.Run(localAppData, _dataDirectory);
        _settingsFilePath = Path.Combine(_dataDirectory, SettingsFileName);
        _repository = UsageTrackerRepository.Create(_dataDirectory, _settingsFilePath);
        _subjectPreviewCache = new SubjectPreviewCache(Path.Combine(_dataDirectory, "usage-tracker.db"));
        _pollTimer = new System.Threading.Timer(_ => RunSerialized(PollTimer_Tick), null, Timeout.Infinite, Timeout.Infinite);
        _idleClickTimer = new System.Threading.Timer(_ => RunSerialized(IdleClickTimer_Tick), null, Timeout.Infinite, Timeout.Infinite);
        SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
        SystemEvents.SessionSwitch += SystemEvents_SessionSwitch;
    }
    public async Task InitializeAsync()
    {
        try
        {
            await Task.Yield();
            Directory.CreateDirectory(_dataDirectory);
            LoadStateCore();
        }
        catch (Exception ex)
        {
            NativeStartupLog.LogStartupException("UsageTrackerService.InitializeAsync", ex);
            throw;
        }
    }
    public static UsageTrackerSettings LoadPersistedThemeSnapshot()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var settingsFilePath = Path.Combine(localAppData, AppDataDirectoryName, SettingsFileName);
        if (!File.Exists(settingsFilePath))
        {
            return new UsageTrackerSettings
            {
                Theme = "Dark",
                ThemeAccentColor = "#C62828",
                ThemeAccentSlots = DefaultThemeAccentSlots()
            };
        }
        try
        {
            using var stream = File.OpenRead(settingsFilePath);
            var settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings);
            return new UsageTrackerSettings
            {
                Theme = NormalizeTheme(settings?.Theme),
                ThemeAccentColor = NormalizeThemeAccentColor(settings?.ThemeAccentColor),
                ThemeAccentSlots = NormalizeThemeAccentSlots(settings?.ThemeAccentSlots)
            };
        }
        catch (Exception ex)
        {
            NativeStartupLog.LogStartupException("LoadPersistedThemeSnapshot", ex);
            return new UsageTrackerSettings
            {
                Theme = "Dark",
                ThemeAccentColor = "#C62828",
                ThemeAccentSlots = DefaultThemeAccentSlots()
            };
        }
    }
    public static string LoadPersistedLanguage()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var settingsFilePath = Path.Combine(localAppData, SettingsDirectoryName, SettingsFileName);
        if (!File.Exists(settingsFilePath)) return "zh-CN";
        try
        {
            using var stream = File.OpenRead(settingsFilePath);
            var settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings);
            return string.Equals(settings?.Language, "en", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("LoadPersistedLanguage", ex);
            return "zh-CN";
        }
    }
    public void SetTheme(string theme)
    {
        Theme = NormalizeTheme(theme);
        SaveSettingsImmediately();
    }
    public void SetLanguage(string language)
    {
        Language = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
        SaveSettingsImmediately();
    }
    public void SetThemeAccentColor(string color)
    {
        ThemeAccentColor = NormalizeThemeAccentColor(color);
        RememberThemeAccentColor(ThemeAccentColor);
        SaveSettingsImmediately();
    }

    public string GetThemeAccentSlot(int index)
    {
        return index >= 0 && index < _themeAccentSlots.Count
            ? _themeAccentSlots[index]
            : NormalizeThemeAccentColor(null);
    }

    public void SetThemeAccentSlot(int index, string color)
    {
        if (index < 0 || index >= _themeAccentSlots.Count)
        {
            return;
        }

        _themeAccentSlots[index] = NormalizeThemeAccentColor(color);
        SaveSettingsImmediately();
    }

    private void RememberThemeAccentColor(string color)
    {
        var normalized = NormalizeThemeAccentColor(color);
        _themeAccentRecentColors.RemoveAll(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase));
        _themeAccentRecentColors.Insert(0, normalized);
        if (_themeAccentRecentColors.Count > 16)
        {
            _themeAccentRecentColors.RemoveRange(16, _themeAccentRecentColors.Count - 16);
        }
    }
    private static IReadOnlyList<string> NormalizeThemeAccentRecentColors(IEnumerable<string>? colors, string currentColor)
    {
        var result = new List<string>();
        foreach (var color in new[] { currentColor }.Concat(colors ?? Enumerable.Empty<string>()))
        {
            var normalized = NormalizeThemeAccentColor(color);
            if (!result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(normalized);
            }
            if (result.Count >= 16)
            {
                break;
            }
        }
        return result;
    }

    private static List<string> DefaultThemeAccentSlots()
    {
        return ["#ED0012", "#2563EB", "#16A34A"];
    }

    private static List<string> NormalizeThemeAccentSlots(IEnumerable<string>? colors)
    {
        var defaults = DefaultThemeAccentSlots();
        var result = defaults.ToList();
        var index = 0;
        foreach (var color in colors ?? Enumerable.Empty<string>())
        {
            if (index >= result.Count)
            {
                break;
            }

            result[index] = NormalizeThemeAccentColor(color);
            index++;
        }

        return result;
    }

    private void ApplyThemeAccentSlots(IEnumerable<string>? colors)
    {
        var normalized = NormalizeThemeAccentSlots(colors);
        _themeAccentSlots.Clear();
        _themeAccentSlots.AddRange(normalized);
    }

    private static List<string> DefaultParallelActivityWhitelistProcesses()
    {
        return ["QQMusic.exe", "cloudmusic.exe", "Spotify.exe", "PotPlayerMini64.exe", "PotPlayerMini.exe", "vlc.exe", "mpv.exe", "BiliBili.exe"];
    }

    private static string NormalizeProcessName(string? processName)
    {
        var normalized = (processName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        return normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : normalized + ".exe";
    }

    private static List<string> NormalizeParallelActivityWhitelistProcesses(IEnumerable<string>? processes)
    {
        return (processes ?? DefaultParallelActivityWhitelistProcesses())
            .Select(NormalizeProcessName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void ApplyParallelActivityWhitelistProcesses(IEnumerable<string>? processes)
    {
        var normalized = NormalizeParallelActivityWhitelistProcesses(processes);
        _parallelActivityWhitelistProcesses.Clear();
        _parallelActivityWhitelistProcesses.AddRange(normalized);
    }

    public bool AddParallelActivityWhitelistProcess(string processName)
        => AddParallelActivityWhitelistProcess(processName, out _);

    public bool AddParallelActivityWhitelistProcess(string processName, out string? reason)
    {
        var normalized = NormalizeProcessName(processName);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            reason = "进程名不能为空";
            return false;
        }
        if (_parallelActivityWhitelistProcesses.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            reason = $"进程「{normalized}」已在白名单中，请勿重复添加";
            return false;
        }

        _parallelActivityWhitelistProcesses.Add(normalized);
        _parallelActivityWhitelistProcesses.Sort(StringComparer.OrdinalIgnoreCase);
        SaveState();
        reason = null;
        return true;
    }

    public bool RemoveParallelActivityWhitelistProcess(string processName)
    {
        var normalized = NormalizeProcessName(processName);
        var removed = _parallelActivityWhitelistProcesses.RemoveAll(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed)
        {
            SaveState();
        }
        return removed;
    }

    public bool RenameParallelActivityWhitelistProcess(string oldProcess, string newProcess, out string? reason)
    {
        var oldNormalized = NormalizeProcessName(oldProcess);
        var newNormalized = NormalizeProcessName(newProcess);
        if (string.IsNullOrWhiteSpace(newNormalized))
        {
            reason = "进程名不能为空";
            return false;
        }
        if (string.Equals(oldNormalized, newNormalized, StringComparison.OrdinalIgnoreCase))
        {
            reason = "新进程名与原进程名相同";
            return false;
        }
        var oldIndex = _parallelActivityWhitelistProcesses.FindIndex(x => string.Equals(x, oldNormalized, StringComparison.OrdinalIgnoreCase));
        if (oldIndex < 0)
        {
            reason = $"进程「{oldNormalized}」不在白名单中，可能已被修改，请刷新后重试";
            return false;
        }
        if (_parallelActivityWhitelistProcesses.Contains(newNormalized, StringComparer.OrdinalIgnoreCase))
        {
            reason = $"进程「{newNormalized}」已在白名单中，请勿重复添加";
            return false;
        }
        _parallelActivityWhitelistProcesses[oldIndex] = newNormalized;
        _parallelActivityWhitelistProcesses.Sort(StringComparer.OrdinalIgnoreCase);
        SaveState();
        reason = null;
        return true;
    }

    private bool IsParallelActivityWhitelisted(string processName)
    {
        var normalized = NormalizeProcessName(processName);
        return _parallelActivityWhitelistProcesses.Contains(normalized, StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeThemeAccentColor(string? color)
    {
        return string.IsNullOrWhiteSpace(color) || !System.Text.RegularExpressions.Regex.IsMatch(color.Trim(), "^#[0-9A-Fa-f]{6}$")
            ? "#C62828"
            : color.Trim().ToUpperInvariant();
    }
    private static string NormalizeTheme(string? theme)
    {
        return string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase)
            ? "Light"
            : string.Equals(theme, "System", StringComparison.OrdinalIgnoreCase)
                ? "System"
                : "Dark";
    }
    public void SetIdleTimeoutMinutes(int minutes)
    {
        IdleTimeoutMinutes = NormalizeIdleTimeoutMinutes(minutes);
        SaveIdleTimeoutImmediately();
        NativeStartupLog.LogStartupMessage("IdleTimeout.Save", $"saved '{IdleTimeoutMinutes}' to settings.json");
    }
    public void SetCompactWindowOpacity(double opacity)
    {
        CompactWindowOpacity = NormalizeCompactWindowOpacity(opacity);
        SaveCompactWindowOpacityImmediately();
        NativeStartupLog.LogStartupMessage("CompactWindowOpacity.Save", $"saved '{CompactWindowOpacity:0.##}' to settings.json");
    }
    public void SetSessionsRange(string? from, string? to)
    {
        try
        {
            UsageTrackerSettings settings;
            if (File.Exists(_settingsFilePath))
            {
                using var stream = File.OpenRead(_settingsFilePath);
                settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings) ?? new UsageTrackerSettings();
            }
            else
            {
                settings = new UsageTrackerSettings();
            }

            settings.SessionsRange = string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)
                ? null
                : new SavedDateRange { From = from.Trim(), To = to.Trim() };
            WriteSettingsAtomically(_settingsFilePath, settings);
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.SetSessionsRange", ex);
            throw;
        }
    }
    public void SetManualIdleShortcutText(string shortcutText)
    {
        ManualIdleShortcutText = string.IsNullOrWhiteSpace(shortcutText)
            ? string.Empty
            : shortcutText.Trim();

        SaveManualIdleShortcutImmediately();
        NativeStartupLog.LogStartupMessage("ManualIdleShortcut.Save", $"saved '{ManualIdleShortcutText}' to settings.json");
    }

    public void SetSubjectDeleteBehavior(SubjectDeleteBehavior behavior)
    {
        SubjectDeleteBehavior = behavior;
        SaveState();
    }

    private static SubjectDeleteBehavior NormalizeSubjectDeleteBehavior(string? behavior)
    {
        return Enum.TryParse<SubjectDeleteBehavior>(behavior, ignoreCase: true, out var parsed)
            ? parsed
            : SubjectDeleteBehavior.PreserveHistory;
    }

    public UsageSession? EnterManualIdle(DateTime? idleStartedAt = null)
    {
        _manualIdleRequested = true;
        var now = DateTime.Now;
        _manualIdleStartedAt = idleStartedAt ?? now;
        _idleAwaitingClickStartedAt = _manualIdleStartedAt;
        NativeLogger.LogStartupMessage("IdleTransition", JsonSerializer.Serialize(new
        {
            eventType = "enter",
            mode = "manual",
            trigger = "manual-command",
            requestedAt = now,
            idleStartedAt = _manualIdleStartedAt,
            foregroundProcess = _activeRecord?.ProcessName,
            windowTitle = _activeRecord?.WindowTitle
        }));
        StartIdleClickDetection();
        _lastCaptureTime = now;
        var closed = CloseActiveSession(_manualIdleStartedAt.Value);
        RaiseChanged(closed, null);
        return closed;
    }
    private static int NormalizeIdleTimeoutMinutes(int minutes)
    {
        return Math.Clamp(minutes, 1, 1440);
    }
    private static double NormalizeCompactWindowOpacity(double opacity)
    {
        // 允许 0：此时小窗背景/边框/阴影全部消失，仅保留文字与状态灯。
        return Math.Round(Math.Clamp(opacity, 0.0, 1.0), 2);
    }
    public void Start()
    {
        _manualIdleRequested = false;
        _manualIdleStartedAt = null;
        _idleAwaitingClickStartedAt = null;
        _wasMouseButtonDown = IsAnyMouseButtonDown();
        var now = DateTime.Now;
        _lastCaptureTime = now;
        CaptureCurrentWindow(now, isInitial: true);
        _pollTimer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }
    public IReadOnlyList<UsageSession> GetRecentSessions(int count)
    {
        return _history
            .OrderByDescending(x => x.StartTime)
            .Take(count)
            .Select(ToSession)
            .ToList();
    }
    public IReadOnlyList<UsageSession> GetSessionsByDate(DateTime date)
    {
        var targetDate = date.Date;
        var result = new List<UsageSession>(64);
        // 直接遍历，不做全量拷贝
        foreach (var record in _history)
        {
            var sessionDate = record.StartTime.Date;
            var adjustedDate = record.StartTime.TimeOfDay < TimeSpan.FromHours(4)
                ? sessionDate.AddDays(-1)
                : sessionDate;
            if (adjustedDate == targetDate)
                result.Add(ToSession(record));
        }
        result.Sort((a, b) => b.StartTime.CompareTo(a.StartTime));
        return result;
    }
    public IReadOnlyList<UsageSession> GetSessionsByDate(DateTime date, int count)
    {
        return GetSessionsByDate(date)
            .Take(count)
            .ToList();
    }
    public UsageOverview GetOverview(DateTime endExclusive)
    {
        var weekStart = endExclusive.AddDays(-1).DayOfWeek == DayOfWeek.Sunday
            ? endExclusive.AddDays(-1).Date.AddDays(-6)
            : endExclusive.AddDays(-1).Date.AddDays(-(int)endExclusive.AddDays(-1).DayOfWeek + (int)DayOfWeek.Monday);
        var totalTicks = 0L;
        var weekTicks = 0L;
        var dailyTicks = new Dictionary<DateTime, long>();
        foreach (var record in _history)
        {
            if (record.StartTime >= endExclusive)
            {
                continue;
            }
            var durationTicks = ((record.EndTime ?? record.StartTime) - record.StartTime).Ticks;
            if (durationTicks <= 0)
            {
                continue;
            }
            totalTicks += durationTicks;
            if (record.StartTime >= weekStart)
            {
                weekTicks += durationTicks;
            }
            var date = record.StartTime.Date;
            dailyTicks[date] = dailyTicks.TryGetValue(date, out var existing) ? existing + durationTicks : durationTicks;
        }
        var averageTicks = dailyTicks.Count == 0 ? 0L : (long)dailyTicks.Values.Average();
        return new UsageOverview(TimeSpan.FromTicks(totalTicks), TimeSpan.FromTicks(averageTicks), TimeSpan.FromTicks(weekTicks));
    }
    public IReadOnlyList<UsageSession> GetSessions(DateTime startInclusive, DateTime endExclusive)
    {
        var records = _history.ToArray();
        return records
            .Where(x => x.StartTime >= startInclusive && x.StartTime < endExclusive)
            .OrderByDescending(x => x.StartTime)
            .Select(ToSession)
            .ToList();
    }
    public IReadOnlyList<UsageSession> GetSessionsInRange(DateTime startInclusive, DateTime endExclusive)
    {
        return GetSessions(startInclusive, endExclusive);
    }
    // ── 按需 SQL 查询方法（不走 _history 全量内存） ──
    public async Task<List<UsageSessionRecord>> QuerySessionsByDateAsync(DateTime date)
    {
        var dayStart = date.Date.AddHours(4);
        var dayEnd = dayStart.AddDays(1);
        var records = IsDateRangeLoaded(dayStart, dayEnd)
            ? await Task.FromResult(GetFromMemory(dayStart, dayEnd))
            : await Task.Run(() => { EnsureDailySnapshots(date); return _repository.GetSessionsByDate(date); });
        return ProjectDisplaySubjects(records);
    }
    public async Task<List<UsageSessionRecord>> QuerySessionsInRangeAsync(DateTime start, DateTime end)
    {
        var records = IsDateRangeLoaded(start, end)
            ? await Task.FromResult(GetFromMemory(start, end))
            : await Task.Run(() => _repository.GetSessionsInRange(start, end));
        return ProjectDisplaySubjects(records);
    }
    public Task<UsageOverview> QueryOverviewAsync(DateTime endExclusive)
    {
        return Task.Run(() =>
        {
            var (totalTicks, weekTicks, dayCount) = _repository.GetOverviewStats(endExclusive);
            var averageTicks = dayCount == 0 ? 0L : totalTicks / dayCount;
            return new UsageOverview(
                TimeSpan.FromTicks(totalTicks),
                TimeSpan.FromTicks(averageTicks),
                TimeSpan.FromTicks(weekTicks));
        });
    }

    public Task<(TimeSpan total, TimeSpan averageDaily, int dayCount)> QueryRangeStatsAsync(DateTime startInclusive, DateTime endExclusive)
    {
        return Task.Run(() =>
        {
            var (totalTicks, dayCount) = _repository.GetRangeStats(startInclusive, endExclusive);
            var averageTicks = dayCount == 0 ? 0L : totalTicks / dayCount;
            return (TimeSpan.FromTicks(totalTicks), TimeSpan.FromTicks(averageTicks), dayCount);
        });
    }

    public Task<TimeSpan> QueryWeekUsageAsync(DateTime weekStart, DateTime weekEndExclusive)
    {
        return Task.Run(() => TimeSpan.FromTicks(_repository.GetWeekTicks(weekStart, weekEndExclusive)));
    }
    public Task<List<(string ProcessName, long TotalTicks, int SessionCount)>> QueryProcessSummariesAsync(DateTime date)
    {
        return Task.Run(() =>
        {
            EnsureDailySnapshots(date);
            var raw = _repository.GetProcessSummaries(date);
            // Apply 凌晨4点 adjustment in-memory (SQL can't easily express this per-row)
            return raw;
        });
    }
    public Task<List<(string Subject, long TotalTicks, int SessionCount)>> QuerySubjectSummariesAsync(DateTime date)
    {
        return Task.Run(() =>
        {
            EnsureDailySnapshots(date);
            return _repository.GetSubjectSummaries(date);
        });
    }
    public async Task<(List<UsageSessionRecord> Items, int TotalCount)> SearchSessionsAsync(
        string keyword, int skip = 0, int take = 50)
    {
        if (_dataLoadPhase == DataLoadPhase.Loaded && _history.Count > 0)
        {
            var list = _history.Where(r => r.ProcessName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || r.WindowTitle.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || (r.ManualSubject ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.StartTime).ToList();
            return await Task.FromResult((list.Skip(skip).Take(take).ToList(), list.Count));
        }
        return await Task.Run(() => _repository.SearchSessions(keyword, skip, take));
    }

    public Task<List<DateTime>> QueryActiveDatesAsync(DateTime from, DateTime to)
    {
        return Task.Run(() => _repository.GetActiveDates(from, to));
    }
    /// <summary>
    /// 确保指定日期的自动分类快照已应用（延迟执行，首次查询某天时触发）
    /// </summary>
    private readonly HashSet<DateTime> _appliedSnapshotDates = new();

    private List<UsageSessionRecord> ProjectDisplaySubjects(IEnumerable<UsageSessionRecord> records)
    {
        return records.Select(ProjectDisplaySubject).ToList();
    }

    private UsageSessionRecord ProjectDisplaySubject(UsageSessionRecord record)
    {
        var displaySubject = ResolveSubjectForDisplay(record);
        if (string.Equals(displaySubject, record.ManualSubject, StringComparison.Ordinal))
        {
            return record;
        }

        var clone = record.Clone();
        clone.ManualSubject = string.IsNullOrWhiteSpace(displaySubject) ? null : displaySubject;
        return clone;
    }

    private void EnsureDailySnapshots(DateTime date)
    {
        var targetDate = date.Date;
        if (_appliedSnapshotDates.Contains(targetDate))
            return;
        try
        {
            ApplySnapshotForDate(targetDate);
            _appliedSnapshotDates.Add(targetDate);
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("EnsureDailySnapshots", ex);
        }
    }
    private void ApplySnapshotForDate(DateTime date)
    {
        var sessions = _repository.GetSessionsByDate(date);
        foreach (var record in sessions.Where(r => string.IsNullOrWhiteSpace(r.ManualSubject)))
        {
            record.ManualSubject = ResolveSubjectForNewSession(record);
            // Mark dirty for save
            lock (_saveLock)
            {
                _dirtyRecordIds.Add(record.Id);
                _dirtyRecords[record.Id] = record;
            }
        }
        // Trigger an incremental save for these snapshots
        if (sessions.Any(r => !string.IsNullOrWhiteSpace(r.ManualSubject)))
        {
            QueueIncrementalSave();
        }
    }
    public IReadOnlyList<SubjectDefinition> GetSubjectDefinitions()
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        return _subjectDefinitions
            .Select(x => x.Clone())
            .ToList();
    }

    public UsageTrackerState CreateStateForUndo()
    {
        return CreateSettingsDataSnapshot();
    }

    public void RestoreSettingsForUndo(UsageTrackerState state)
    {
        ImportSettingsData(state, ImportSettingsMode.Replace);
    }
    public bool AddSubject(string subject) => AddSubject(subject, out _);

    public bool AddSubject(string subject, out string? reason)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        subject = subject.Trim();
        if (string.IsNullOrWhiteSpace(subject))
        {
            reason = "大类名称不能为空";
            return false;
        }
        if (FindSubject(subject) is not null)
        {
            reason = $"大类「{subject}」已存在，请勿重复添加";
            return false;
        }
        _subjectDefinitions.Add(new SubjectDefinition { Name = subject });
        SaveState();
        RaiseChanged(null, ActiveSession);
        reason = null;
        return true;
    }
    public SubjectDeletePreview PreviewSubjectDelete(IEnumerable<string> requestedSubjects)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        var requested = new HashSet<string>(requestedSubjects.Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);
        var removed = CollectSubjectsToDelete(requested);
        if (removed.Count == 0) return new SubjectDeletePreview([], 0, 0, 0);
        var persisted = _subjectPreviewCache.Read();
        var overrides = new Dictionary<string, UsageSessionRecord>(StringComparer.OrdinalIgnoreCase);
        lock (_saveLock) foreach (var pair in _dirtyRecords) overrides[pair.Key] = pair.Value;
        lock (_historyLock) foreach (var row in _history) overrides[row.Id] = row;
        if (_activeRecord is not null) overrides[_activeRecord.Id] = _activeRecord;
        HashSet<string> pendingDeleted;
        lock (_saveLock) pendingDeleted = _deletedRecordIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var records = persisted.Where(row => !overrides.ContainsKey(row.Id)).Concat(overrides.Values).Where(row => !pendingDeleted.Contains(row.Id));
        var rulesVersion = BuildRulesSignature(CreateRulesSignatureSource());
        if (_previewRulesVersion != rulesVersion || _previewKeywordCache.Count > 50_000)
        {
            _previewKeywordCache.Clear();
            _previewRulesVersion = rulesVersion;
        }
        var keywordCache = _previewKeywordCache;
        var scopes = SnapshotManualSubjectScopes();
        var affectedCount = 0;
        var manualCount = 0;
        foreach (var record in records)
        {
            var resolution = ClassificationResolver.ResolveDetailedAt(record.ProcessName, record.WindowTitle,
                _subjectDefinitions, _subjectKeywordRules, scopes, record.StartTime, record.ManualSubject, keywordCache);
            if (resolution.Subject is null || !removed.Contains(resolution.Subject)) continue;
            affectedCount++;
            if (resolution.Source == SubjectResolutionSource.Manual) manualCount++;
        }
        var ruleCount = removed.Sum(name => _subjectKeywordRules.TryGetValue(name, out var rules) ? rules.Count : 0);
        return new SubjectDeletePreview(removed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(), affectedCount, manualCount, ruleCount);
    }

    public bool RemoveSubject(string subject)
        => RemoveSubjects([subject], SubjectDeleteBehavior.PreserveHistory, null);

    public bool RemoveSubjects(IEnumerable<string> subjects, SubjectDeleteBehavior behavior, string? targetSubject)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        var requested = new HashSet<string>(subjects.Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);
        var removed = CollectSubjectsToDelete(requested);
        if (removed.Count == 0 || !ValidateSubjectDeleteTarget(removed, behavior, targetSubject)) return false;

        var before = CreateSettingsDataSnapshot();
        var recordBefore = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var activeBefore = _activeRecord?.ManualSubject;
        var timelineBefore = SnapshotManualSubjectScopes();
        var keywordRulesBefore = _subjectKeywordRules.ToDictionary(pair => pair.Key, pair => pair.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        try
        {
            var allRecords = GetAllRecordsForSubjectDelete();
            var keywordCache = new Dictionary<string, SubjectResolution>(StringComparer.Ordinal);
            var labelsBefore = allRecords.ToDictionary(record => record.Id,
                record => ClassificationResolver.ResolveDetailedAt(record.ProcessName, record.WindowTitle,
                    _subjectDefinitions, _subjectKeywordRules, timelineBefore, record.StartTime, record.ManualSubject, keywordCache).Subject,
                StringComparer.OrdinalIgnoreCase);
            var affectedRecords = allRecords
                .Where(record => labelsBefore.TryGetValue(record.Id, out var label) && label is not null && removed.Contains(label))
                .ToList();
            var promoteTargets = removed.ToDictionary(name => name, name => GetPromotionTarget(name, removed), StringComparer.OrdinalIgnoreCase);

            if (behavior == SubjectDeleteBehavior.PreserveHistory)
            {
                foreach (var record in affectedRecords)
                {
                    var label = labelsBefore[record.Id];
                    if (label is null) continue;
                    recordBefore.TryAdd(record.Id, record.ManualSubject);
                    record.ManualSubject = ClassificationResolver.CreateSubjectSnapshot(label);
                    MarkSubjectDeleteRecordDirty(record);
                }
            }
            else
            {
                RemoveManualScopesForCurrentSubjects(removed);
            }

            // Remove the requested major definitions and every nested definition from the active tree.
            // Historical records remain as snapshots, but deleted names must not stay visible as active categories.
            _subjectDefinitions.RemoveAll(x => removed.Contains(x.Name));
            foreach (var definition in _subjectDefinitions.ToList())
            {
                definition.Parents.RemoveAll(parent => requested.Contains(parent.Name));
                definition.Children.RemoveAll(requested.Contains);
                foreach (var parent in definition.Parents) parent.Children.RemoveAll(requested.Contains);
            }
            foreach (var record in affectedRecords)
            {
                if (behavior == SubjectDeleteBehavior.PreserveHistory) continue;
                var previous = labelsBefore[record.Id];
                if (previous is null || !removed.Contains(previous)) continue;
                recordBefore.TryAdd(record.Id, record.ManualSubject);
                record.ManualSubject = ResolveReplacementSubject(record, behavior, targetSubject, promoteTargets.GetValueOrDefault(previous));
                MarkSubjectDeleteRecordDirty(record);
            }
            foreach (var name in removed) _subjectKeywordRules.Remove(name);
            if (_activeRecord is not null && (SnapshotLabel(_activeRecord.ManualSubject) ?? _activeRecord.ManualSubject) is { } activeLabel && removed.Contains(activeLabel))
            {
                _activeRecord.ManualSubject = behavior == SubjectDeleteBehavior.PreserveHistory
                    ? _activeRecord.ManualSubject
                    : ResolveReplacementSubject(_activeRecord, behavior, targetSubject, promoteTargets.GetValueOrDefault(activeLabel));
            }

            SaveState();
            RaiseChanged(null, ActiveSession);
            return true;
        }
        catch
        {
            ApplySettingsImport(before, ImportSettingsMode.Replace);
            _subjectKeywordRules.Clear();
            foreach (var pair in keywordRulesBefore) _subjectKeywordRules[pair.Key] = pair.Value;
            RestoreManualSubjectScopes(timelineBefore);
            if (_activeRecord is not null) _activeRecord.ManualSubject = activeBefore;
            foreach (var record in GetAllRecordsForSubjectDelete())
            {
                if (recordBefore.TryGetValue(record.Id, out var previous))
                {
                    record.ManualSubject = previous;
                    MarkSubjectDeleteRecordDirty(record);
                }
            }
            SaveState();
            throw;
        }
    }
    public bool RenameSubject(string oldSubject, string newSubject)
        => RenameSubject(oldSubject, newSubject, out _);

    public bool RenameSubject(string oldSubject, string newSubject, out string? reason)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        oldSubject = oldSubject.Trim();
        newSubject = newSubject.Trim();
        var existing = FindSubject(oldSubject);
        if (existing is null)
        {
            reason = $"大类「{oldSubject}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (string.IsNullOrWhiteSpace(newSubject))
        {
            reason = "新的大类名称不能为空";
            return false;
        }
        if (FindSubject(newSubject) is not null)
        {
            reason = $"大类「{newSubject}」已存在，请更换名称";
            return false;
        }
        existing.Name = newSubject;
        RenameSubjectReferences(oldSubject, newSubject);
        SaveState();
        RaiseChanged(null, ActiveSession);
        reason = null;
        return true;
    }

    public bool RenameChildSubject(string majorSubject, string oldParentSubject, string newParentSubject)
        => RenameChildSubject(majorSubject, oldParentSubject, newParentSubject, out _);

    public bool RenameChildSubject(string majorSubject, string oldParentSubject, string newParentSubject, out string? reason)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        oldParentSubject = oldParentSubject.Trim();
        newParentSubject = newParentSubject.Trim();
        var major = FindSubject(majorSubject);
        var existing = major?.Parents.FirstOrDefault(x => string.Equals(x.Name, oldParentSubject, StringComparison.OrdinalIgnoreCase));
        if (major is null || existing is null)
        {
            reason = $"父类「{oldParentSubject}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (string.IsNullOrWhiteSpace(newParentSubject))
        {
            reason = "新的父类名称不能为空";
            return false;
        }
        if (major.Parents.Any(x => !ReferenceEquals(x, existing) && string.Equals(x.Name, newParentSubject, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"父类「{newParentSubject}」已存在于大类「{major.Name}」下，请更换名称";
            return false;
        }
        existing.Name = newParentSubject;
        RenameSubjectReferences(oldParentSubject, newParentSubject);
        SaveState();
        RaiseChanged(null, ActiveSession);
        reason = null;
        return true;
    }

    public bool RenameGrandChildSubject(string majorSubject, string parentSubject, string oldChildSubject, string newChildSubject)
        => RenameGrandChildSubject(majorSubject, parentSubject, oldChildSubject, newChildSubject, out _);

    public bool RenameGrandChildSubject(string majorSubject, string parentSubject, string oldChildSubject, string newChildSubject, out string? reason)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        oldChildSubject = oldChildSubject.Trim();
        newChildSubject = newChildSubject.Trim();
        var parent = FindParentSubject(majorSubject, parentSubject);
        if (parent is null)
        {
            reason = $"父类「{parentSubject}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (string.IsNullOrWhiteSpace(newChildSubject))
        {
            reason = "新的子类名称不能为空";
            return false;
        }
        var index = parent.Children.FindIndex(x => string.Equals(x, oldChildSubject, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            reason = $"子类「{oldChildSubject}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (parent.Children.Where((_, i) => i != index).Any(x => string.Equals(x, newChildSubject, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"子类「{newChildSubject}」已存在于父类「{parent.Name}」下，请更换名称";
            return false;
        }
        parent.Children[index] = newChildSubject;
        RenameSubjectReferences(oldChildSubject, newChildSubject);
        SaveState();
        RaiseChanged(null, ActiveSession);
        reason = null;
        return true;
    }

    public bool AddChildSubject(string parentSubject, string childSubject)
        => AddChildSubject(parentSubject, childSubject, out _);

    public bool AddChildSubject(string parentSubject, string childSubject, out string? reason)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        var major = FindSubject(parentSubject);
        childSubject = childSubject.Trim();
        if (major is null)
        {
            reason = $"大类「{parentSubject}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (string.IsNullOrWhiteSpace(childSubject))
        {
            reason = "父类名称不能为空";
            return false;
        }
        if (major.Parents.Any(x => string.Equals(x.Name, childSubject, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"父类「{childSubject}」已存在于大类「{major.Name}」下，请勿重复添加";
            return false;
        }
        major.Parents.Add(new SubjectParentDefinition { Name = childSubject });
        SaveState();
        RaiseChanged(null, ActiveSession);
        reason = null;
        return true;
    }

    public bool AddGrandChildSubject(string majorSubject, string parentSubject, string childSubject)
        => AddGrandChildSubject(majorSubject, parentSubject, childSubject, out _);

    public bool AddGrandChildSubject(string majorSubject, string parentSubject, string childSubject, out string? reason)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        var parent = FindParentSubject(majorSubject, parentSubject);
        childSubject = childSubject.Trim();
        if (parent is null)
        {
            reason = $"父类「{parentSubject}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (string.IsNullOrWhiteSpace(childSubject))
        {
            reason = "子类名称不能为空";
            return false;
        }
        if (parent.Children.Any(x => string.Equals(x, childSubject, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"子类「{childSubject}」已存在于父类「{parent.Name}」下，请勿重复添加";
            return false;
        }
        parent.Children.Add(childSubject);
        SaveState();
        RaiseChanged(null, ActiveSession);
        reason = null;
        return true;
    }
    public IReadOnlyList<string> GetSubjectKeywordRules(string subject)
    {
        return _subjectKeywordRules.TryGetValue(subject, out var keywords)
            ? keywords.ToList()
            : [];
    }
    public bool AddSubjectKeywordRule(string subject, string keyword)
        => AddSubjectKeywordRule(subject, keyword, out _);

    public bool AddSubjectKeywordRule(string subject, string keyword, out string? reason)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        keyword = keyword.Trim();
        if (string.IsNullOrWhiteSpace(keyword))
        {
            reason = "关键词不能为空";
            return false;
        }
        if (!SubjectExists(subject))
        {
            reason = $"分类「{subject}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (!_subjectKeywordRules.TryGetValue(subject, out var keywords))
        {
            keywords = new List<string>();
            _subjectKeywordRules[subject] = keywords;
        }
        if (keywords.Any(x => string.Equals(x, keyword, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"关键词「{keyword}」已添加，请勿重复添加";
            return false;
        }
        keywords.Add(keyword);
        RemoveInvalidKeywordRules();
        RefreshTodayUnmanualSnapshots();
        SaveSubjectKeywordRulesImmediately();
        SaveState();
        RaiseChanged(null, ActiveSession);
        reason = null;
        return true;
    }
    public bool RemoveSubjectKeywordRule(string subject, string keyword)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        keyword = keyword.Trim();
        if (string.IsNullOrWhiteSpace(keyword) || !_subjectKeywordRules.TryGetValue(subject, out var keywords))
        {
            return false;
        }
        var removed = keywords.RemoveAll(x => string.Equals(x, keyword, StringComparison.OrdinalIgnoreCase)) > 0;
        if (!removed)
        {
            return false;
        }
        if (keywords.Count == 0)
        {
            _subjectKeywordRules.Remove(subject);
        }
        RefreshTodayUnmanualSnapshots();
        SaveSubjectKeywordRulesImmediately();
        SaveState();
        RaiseChanged(null, ActiveSession);
        return true;
    }

    public bool RenameSubjectKeywordRule(string subject, string oldKeyword, string newKeyword, out string? reason)
    {
        ReloadSubjectDefinitionsFromSettingsFile();
        oldKeyword = oldKeyword.Trim();
        newKeyword = newKeyword.Trim();
        if (string.IsNullOrWhiteSpace(newKeyword))
        {
            reason = "关键词不能为空";
            return false;
        }
        if (string.Equals(oldKeyword, newKeyword, StringComparison.OrdinalIgnoreCase))
        {
            reason = "新关键词与原关键词相同";
            return false;
        }
        if (!SubjectExists(subject))
        {
            reason = $"分类「{subject}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (!_subjectKeywordRules.TryGetValue(subject, out var keywords))
        {
            reason = $"分类「{subject}」暂无关键词规则";
            return false;
        }
        var oldIndex = keywords.FindIndex(x => string.Equals(x, oldKeyword, StringComparison.OrdinalIgnoreCase));
        if (oldIndex < 0)
        {
            reason = $"关键词「{oldKeyword}」不存在，可能已被修改，请刷新后重试";
            return false;
        }
        if (keywords.Any(x => string.Equals(x, newKeyword, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"关键词「{newKeyword}」已存在，请勿重复添加";
            return false;
        }
        keywords[oldIndex] = newKeyword;
        RemoveInvalidKeywordRules();
        RefreshTodayUnmanualSnapshots();
        SaveSubjectKeywordRulesImmediately();
        SaveState();
        RaiseChanged(null, ActiveSession);
        reason = null;
        return true;
    }
    public bool IsStartWithWindowsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            var value = key?.GetValue(StartupRegistryValueName) as string;
            return string.Equals(value, BuildStartupCommand(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("IsStartWithWindowsEnabled", ex);
            return false;
        }
    }
    public bool SetStartWithWindows(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (key is null)
            {
                return false;
            }
            if (enabled)
            {
                key.SetValue(StartupRegistryValueName, BuildStartupCommand());
            }
            else
            {
                key.DeleteValue(StartupRegistryValueName, false);
            }
            return true;
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("SetStartWithWindows", ex);
            return false;
        }
    }
    public UsageSessionRecord? DeleteSession(UsageSession session)
    {
        // 使用更宽松的匹配：允许秒级精度差异（避免DateTime精度问题）
        var startTimeTolerance = TimeSpan.FromSeconds(1);
        // O(1) 索引查找
        UsageSessionRecord? record = null;
        if (!string.IsNullOrEmpty(session.Id) && _sessionById.TryGetValue(session.Id, out var indexedRecord)
            && SessionMatches(indexedRecord, session.ProcessName, session.WindowTitle)
            && Math.Abs((indexedRecord.StartTime - session.StartTime).TotalSeconds) < startTimeTolerance.TotalSeconds)
        {
            record = indexedRecord;
        }
        else
        {
            // Fallback: linear search
            record = _history.FirstOrDefault(x => SessionMatches(x, session.ProcessName, session.WindowTitle)
                && Math.Abs((x.StartTime - session.StartTime).TotalSeconds) < startTimeTolerance.TotalSeconds);
        }
        if (record is not null)
        {
            record.EnsureId();
            _history.Remove(record);
            _sessionById.TryRemove(record.Id, out _);
            _dirtyRecords.Remove(record.Id);
            SaveDeleteIncremental(record);
            return record.Clone();
        }
        // Fallback: 查询 DB（会话可能不在内存缓冲区中）
        if (!string.IsNullOrEmpty(session.Id))
        {
            var dbRecord = _repository.GetRecordById(session.Id);
            if (dbRecord is not null && SessionMatches(dbRecord, session.ProcessName, session.WindowTitle)
                && Math.Abs((dbRecord.StartTime - session.StartTime).TotalSeconds) < startTimeTolerance.TotalSeconds)
            {
                _repository.DeleteRecord(dbRecord.Id);
                return dbRecord.Clone();
            }
        }
        if (_activeRecord is not null && SessionMatches(_activeRecord, session.ProcessName, session.WindowTitle)
            && Math.Abs((_activeRecord.StartTime - session.StartTime).TotalSeconds) < startTimeTolerance.TotalSeconds)
        {
            var deletedActive = _activeRecord.Clone();
            _activeRecord = null;
            SaveActiveSessionIncremental();
            RaiseChanged(null, null);
            return deletedActive;
        }
        return null;
    }
    public void RestoreSession(UsageSessionRecord record)
    {
        var restored = record.Clone();
        restored.EnsureId();
        if (restored.EndTime is null)
        {
            if (_activeRecord is not null)
            {
                var closed = CloseActiveSession(DateTime.Now);
                RaiseChanged(closed, null);
            }
            _activeRecord = restored;
            SaveActiveSessionIncremental();
            RaiseChanged(null, ToActiveSession(_activeRecord, DateTime.Now, ResolveSubjectForDisplay(_activeRecord)));
            return;
        }
        var exists = _history.Any(x => SessionMatches(x, restored.ProcessName, restored.WindowTitle)
            && x.StartTime == restored.StartTime);
        if (!exists)
        {
            _history.Add(restored);
            _sessionById[restored.Id] = restored;
            _dirtyRecords[restored.Id] = restored;
            SaveSessionIncremental(restored);
        }
    }
    public string GetDefaultExportDirectory()
    {
        var baseDirectory = AppContext.BaseDirectory;
        var exportDirectory = Path.Combine(baseDirectory, ExportDirectoryName);
        Directory.CreateDirectory(exportDirectory);
        return exportDirectory;
    }
    public Task ExportDataAsync(string filePath)
    {
        return ExportFullBackupAsync(filePath);
    }

    public Task ExportUsageDataAsync(string filePath)
    {
        var state = CreateUsageDataSnapshot();
        return Task.Run(() => ExportStateSnapshotZip(filePath, UsageDataZipEntryName, state));
    }

    public Task ExportSettingsDataAsync(string filePath)
    {
        var state = CreateSettingsDataSnapshot();
        return Task.Run(() => ExportStateSnapshot(filePath, state));
    }

    public Task ExportFullBackupAsync(string filePath)
    {
        var usageState = CreateUsageDataSnapshot();
        var settingsState = CreateSettingsDataSnapshot();
        return Task.Run(() => ExportFullBackupZip(filePath, usageState, settingsState));
    }
    private static void ExportStateSnapshot(string filePath, UsageTrackerState state)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using var stream = File.Create(filePath);
        JsonSerializer.Serialize(stream, state, UsageTrackerJsonContext.Default.UsageTrackerState);
    }

    private static void ExportStateSnapshotZip(string filePath, string entryName, UsageTrackerState state)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = File.Create(filePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WriteStateZipEntry(archive, entryName, state);
    }

    private static void ExportFullBackupZip(string filePath, UsageTrackerState usageState, UsageTrackerState settingsState)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = File.Create(filePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WriteStateZipEntry(archive, FullBackupDataZipEntryName, usageState);
        WriteStateZipEntry(archive, FullBackupSettingsZipEntryName, settingsState);
    }

    private static void WriteStateZipEntry(ZipArchive archive, string entryName, UsageTrackerState state)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        JsonSerializer.Serialize(entryStream, state, UsageTrackerJsonContext.Default.UsageTrackerState);
    }
    public Task<ImportPreview> PreviewImportDataAsync(string filePath)
    {
        var existingIds = GetExistingSessionIds();
        var existingSessionKeys = GetExistingSessionKeys();
        return Task.Run(() => PreviewImportData(filePath, existingIds, existingSessionKeys));
    }

    public Task<ImportPackagePreview> PreviewImportPackageAsync(string filePath, ImportPayloadKind kind)
    {
        var existingIds = GetExistingSessionIds();
        var existingSessionKeys = GetExistingSessionKeys();
        return Task.Run(() => PreviewImportPackage(filePath, kind, existingIds, existingSessionKeys));
    }

    private static ImportPackagePreview PreviewImportPackage(string filePath, ImportPayloadKind kind, HashSet<string> existingIds, HashSet<string> existingSessionKeys)
    {
        var state = kind == ImportPayloadKind.Full
            ? ReadFullBackupImportState(filePath)
            : ReadImportState(filePath);
        var records = (state.History ?? []).Take(MaxImportHistoryRecords).ToList();
        var dataPreview = PreviewImportData(state, existingIds, existingSessionKeys);
        var subjectDefinitionCount = state.SubjectDefinitions?.Sum(definition => 1 + definition.Parents.Count + definition.Parents.Sum(parent => parent.Children.Count) + definition.Children.Count) ?? 0;
        var subjectKeywordRuleCount = state.SubjectKeywordRules?.Sum(pair => pair.Value.Count(keyword => !string.IsNullOrWhiteSpace(keyword))) ?? 0;

        return new ImportPackagePreview(
            filePath,
            kind,
            state,
            dataPreview,
            records.Count,
            records.Count == 0 ? null : records.Min(record => record.StartTime),
            records.Count == 0 ? null : records.Max(record => record.StartTime),
            subjectDefinitionCount,
            subjectKeywordRuleCount,
            state.Theme,
            state.ThemeAccentColor,
            state.IdleTimeoutMinutes,
            state.ManualIdleShortcutText,
            state.SubjectDeleteBehavior);
    }

    private static ImportPreview PreviewImportData(string filePath, HashSet<string> existingIds, HashSet<string> existingSessionKeys)
    {
        var incoming = ReadImportState(filePath);
        return PreviewImportData(incoming, existingIds, existingSessionKeys);
    }

    private static ImportPreview PreviewImportData(UsageTrackerState incoming, HashSet<string> existingIds, HashSet<string> existingSessionKeys)
    {
        var incomingRecords = (incoming.History ?? []).Take(MaxImportHistoryRecords).ToList();
        var imported = 0;
        var conflicts = 0;
        foreach (var record in incomingRecords)
        {
            record.EnsureId();
            var sessionKey = BuildSessionKey(record);
            if (existingIds.Contains(record.Id) || existingSessionKeys.Contains(sessionKey))
            {
                conflicts++;
                continue;
            }
            existingIds.Add(record.Id);
            existingSessionKeys.Add(sessionKey);
            imported++;
        }
        return new ImportPreview(imported, conflicts, incomingRecords.Count);
    }
    public ImportPreview PreviewImportData(string filePath)
    {
        return PreviewImportData(filePath, GetExistingSessionIds(), GetExistingSessionKeys());
    }

    public IReadOnlyList<UsageSession> GetPreviewSessions(ImportPackagePreview preview, string searchText, SessionSearchMode mode)
    {
        return UsageTrackerPreviewSearch.GetPreviewSessions(preview, searchText, mode);
    }

    public async Task<ImportResult> ImportDataAsync(string filePath, ImportConflictStrategy conflictStrategy = ImportConflictStrategy.KeepLocal)
    {
        var incoming = await Task.Run(() => ReadImportState(filePath));
        return ImportData(incoming, conflictStrategy, importData: true, importSettings: true);
    }
    public ImportResult ImportData(string filePath, ImportConflictStrategy conflictStrategy = ImportConflictStrategy.KeepLocal)
    {
        return ImportData(ReadImportState(filePath), conflictStrategy, importData: true, importSettings: true);
    }

    public async Task<ImportResult> ImportUsageDataAsync(string filePath, ImportConflictStrategy conflictStrategy = ImportConflictStrategy.KeepLocal)
    {
        var incoming = await Task.Run(() => ReadImportState(filePath));
        return ImportData(incoming, conflictStrategy, importData: true, importSettings: false);
    }

    public Task<ImportResult> ReplaceUsageDataAsync(ImportPackagePreview preview)
    {
        return Task.Run(() => ReplaceUsageData(preview.State));
    }

    public async Task<ImportResult> ImportSettingsDataAsync(string filePath)
    {
        var incoming = await Task.Run(() => ReadImportState(filePath));
        return ImportData(incoming, ImportConflictStrategy.KeepLocal, importData: false, importSettings: true);
    }

    public Task<ImportResult> ImportSettingsDataAsync(ImportPackagePreview preview, ImportSettingsMode mode)
    {
        return Task.Run(() => ImportSettingsData(preview.State, mode));
    }

    public async Task<ImportResult> ImportFullBackupAsync(string filePath, ImportConflictStrategy conflictStrategy = ImportConflictStrategy.KeepLocal)
    {
        var incoming = await Task.Run(() => ReadFullBackupImportState(filePath));
        return ImportData(incoming, conflictStrategy, importData: true, importSettings: true);
    }

    public Task<ImportResult> ImportFullBackupAsync(ImportPackagePreview preview, ImportDataMode dataMode, ImportConflictStrategy conflictStrategy, ImportSettingsMode settingsMode)
    {
        return Task.Run(() => ImportFullBackup(preview.State, dataMode, conflictStrategy, settingsMode));
    }

    private ImportResult ImportData(UsageTrackerState incoming, ImportConflictStrategy conflictStrategy)
    {
        return ImportData(incoming, conflictStrategy, importData: true, importSettings: true);
    }

    private ImportResult ImportData(UsageTrackerState incoming, ImportConflictStrategy conflictStrategy, bool importData, bool importSettings)
    {
        var imported = 0;
        var overwritten = 0;
        var skippedConflicts = 0;
        var incomingRecords = (incoming.History ?? []).Take(MaxImportHistoryRecords).ToList();
        var existingIds = GetExistingSessionIds();
        var existingSessionKeys = GetExistingSessionKeys();
        var indexById = _history
            .Select((record, index) => new { record, index })
            .Where(x => !string.IsNullOrWhiteSpace(x.record.Id))
            .GroupBy(x => x.record.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().index, StringComparer.OrdinalIgnoreCase);
        var indexBySessionKey = _history
            .Select((record, index) => new { key = BuildSessionKey(record), index })
            .GroupBy(x => x.key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().index, StringComparer.OrdinalIgnoreCase);
        if (importData)
        {
            foreach (var record in incomingRecords)
            {
                record.EnsureId();
                var sessionKey = BuildSessionKey(record);
                var hasIdConflict = indexById.TryGetValue(record.Id, out var idIndex);
                var hasKeyConflict = indexBySessionKey.TryGetValue(sessionKey, out var keyIndex);
                var conflictIndex = hasIdConflict ? idIndex : hasKeyConflict ? keyIndex : -1;
                if (conflictIndex >= 0)
                {
                    if (conflictStrategy == ImportConflictStrategy.UseIncoming)
                    {
                        var importedRecord = record.Clone();
                        _history[conflictIndex] = importedRecord;
                        _sessionById[importedRecord.Id] = importedRecord;
                        existingIds.Add(importedRecord.Id);
                        existingSessionKeys.Add(sessionKey);
                        indexById[importedRecord.Id] = conflictIndex;
                        indexBySessionKey[sessionKey] = conflictIndex;
                        MarkRecordDirty(importedRecord);
                        overwritten++;
                    }
                    else
                    {
                        skippedConflicts++;
                    }
                    continue;
                }
                var addedRecord = record.Clone();
                _history.Add(addedRecord);
                _sessionById[addedRecord.Id] = addedRecord;
                var addedIndex = _history.Count - 1;
                existingIds.Add(addedRecord.Id);
                existingSessionKeys.Add(sessionKey);
                indexById[addedRecord.Id] = addedIndex;
                indexBySessionKey[sessionKey] = addedIndex;
                MarkRecordDirty(addedRecord);
                imported++;
            }

            MergeManualSubjects(incoming.ManualSubjects, incoming.ManualSubjectScopes);
        }

        if (importSettings)
        {
            MergeSubjectKeywordRules(incoming.SubjectKeywordRules);
            MergeSubjectDefinitions(incoming.SubjectDefinitions, incoming.SubjectOptions);
            ApplyScalarSettings(incoming);
            RemoveInvalidKeywordRules();
        }

        SaveState();
        return new ImportResult(imported, skippedConflicts, importData ? incomingRecords.Count : 0, overwritten);
    }

    private ImportResult ReplaceUsageData(UsageTrackerState incoming)
    {
        var backupPath = CreateAutomaticBackup(ImportPayloadKind.Usage);
        var incomingRecords = (incoming.History ?? []).Take(MaxImportHistoryRecords).Select(record => record.Clone()).ToList();
        foreach (var record in incomingRecords)
        {
            record.EnsureId();
        }

        _history.Clear();
        _history.AddRange(incomingRecords);
        RebuildSessionIndex();
        _activeRecord = incoming.Active?.Clone();
        if (_activeRecord is not null)
        {
            _activeRecord.EnsureId();
        }
        ReplaceManualSubjectState(incoming.ManualSubjects, incoming.ManualSubjectScopes);

        _repository.WriteStateToDisk(CreateStateSnapshot());
        return new ImportResult(incomingRecords.Count, 0, incomingRecords.Count, 0, backupPath);
    }

    private ImportResult ImportSettingsData(UsageTrackerState incoming, ImportSettingsMode mode)
    {
        if (mode is ImportSettingsMode.None or ImportSettingsMode.ViewOnly)
        {
            return new ImportResult(0, 0, 0, 0);
        }

        string? backupPath = null;
        if (mode == ImportSettingsMode.Replace)
        {
            backupPath = CreateAutomaticBackup(ImportPayloadKind.Settings);
        }

        var changed = ApplySettingsImport(incoming, mode);
        SaveState();
        return new ImportResult(0, 0, 0, 0, backupPath, changed);
    }

    private ImportResult ImportFullBackup(UsageTrackerState incoming, ImportDataMode dataMode, ImportConflictStrategy conflictStrategy, ImportSettingsMode settingsMode)
    {
        if (dataMode == ImportDataMode.ViewOnly && settingsMode is ImportSettingsMode.None or ImportSettingsMode.ViewOnly)
        {
            return new ImportResult(0, 0, 0, 0);
        }

        if (dataMode == ImportDataMode.Replace)
        {
            var dataResult = ReplaceUsageData(incoming);
            var settingsResult = ImportSettingsData(incoming, settingsMode);
            return new ImportResult(dataResult.ImportedCount, 0, dataResult.TotalCount, 0, dataResult.BackupPath ?? settingsResult.BackupPath, settingsResult.SettingsChangedCount);
        }

        var result = dataMode == ImportDataMode.Merge
            ? ImportData(incoming, conflictStrategy, importData: true, importSettings: false)
            : new ImportResult(0, 0, 0, 0);
        var settingsImportResult = ImportSettingsData(incoming, settingsMode);
        return result with
        {
            BackupPath = result.BackupPath ?? settingsImportResult.BackupPath,
            SettingsChangedCount = settingsImportResult.SettingsChangedCount
        };
    }
    private void ApplyScalarSettings(UsageTrackerState incoming)
    {
        if (!string.IsNullOrWhiteSpace(incoming.Theme))
        {
            Theme = NormalizeTheme(incoming.Theme);
        }
        if (!string.IsNullOrWhiteSpace(incoming.ThemeAccentColor))
        {
            ThemeAccentColor = NormalizeThemeAccentColor(incoming.ThemeAccentColor);
        }
        ApplyThemeAccentSlots(incoming.ThemeAccentSlots);
        _themeAccentRecentColors.Clear();
        _themeAccentRecentColors.AddRange(NormalizeThemeAccentRecentColors(incoming.ThemeAccentRecentColors, ThemeAccentColor));
        if (incoming.IdleTimeoutMinutes is { } idleTimeoutMinutes)
        {
            IdleTimeoutMinutes = NormalizeIdleTimeoutMinutes(idleTimeoutMinutes);
        }
        if (incoming.CompactWindowOpacity is { } incomingCompactOpacity)
        {
            CompactWindowOpacity = NormalizeCompactWindowOpacity(incomingCompactOpacity);
        }
        if (!string.IsNullOrWhiteSpace(incoming.ManualIdleShortcutText))
        {
            ManualIdleShortcutText = incoming.ManualIdleShortcutText.Trim();
        }
        if (!string.IsNullOrWhiteSpace(incoming.SubjectDeleteBehavior))
        {
            SubjectDeleteBehavior = NormalizeSubjectDeleteBehavior(incoming.SubjectDeleteBehavior);
        }
    }

    private int ApplySettingsImport(UsageTrackerState incoming, ImportSettingsMode mode)
    {
        var changed = 0;
        if (mode is ImportSettingsMode.RulesOnly or ImportSettingsMode.Merge or ImportSettingsMode.Replace)
        {
            if (mode == ImportSettingsMode.Replace)
            {
                _manualSubjects.Clear();
                _manualSubjectScopes.Clear();
                _subjectKeywordRules.Clear();
                _subjectDefinitions.Clear();
            }

            changed += CountSettingsRules(incoming);
            MergeManualSubjects(incoming.ManualSubjects, incoming.ManualSubjectScopes);
            MergeSubjectKeywordRules(incoming.SubjectKeywordRules);
            MergeSubjectDefinitions(incoming.SubjectDefinitions, incoming.SubjectOptions);
            RemoveInvalidKeywordRules();
        }

        if (mode is ImportSettingsMode.BasicOnly or ImportSettingsMode.Merge or ImportSettingsMode.Replace)
        {
            ApplyScalarSettings(incoming);
            changed++;
        }

        return changed;
    }

    private static int CountSettingsRules(UsageTrackerState incoming)
    {
        var manualCount = incoming.ManualSubjects?.Count ?? 0;
        var keywordCount = incoming.SubjectKeywordRules?.Sum(pair => pair.Value.Count(keyword => !string.IsNullOrWhiteSpace(keyword))) ?? 0;
        var subjectCount = incoming.SubjectDefinitions?.Sum(definition => 1 + definition.Parents.Count + definition.Parents.Sum(parent => parent.Children.Count) + definition.Children.Count) ?? 0;
        return manualCount + keywordCount + subjectCount;
    }

    private static UsageTrackerState ReadImportState(string filePath)
    {
        var fileInfo = new FileInfo(filePath);
        ValidateImportFile(fileInfo, MaxImportZipSizeBytes);

        if (IsZipFile(filePath))
        {
            return ReadStateFromZip(filePath, UsageDataZipEntryName, FullBackupDataZipEntryName);
        }

        ValidateImportFile(fileInfo, MaxImportFileSizeBytes);
        using var stream = File.OpenRead(filePath);
        return JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerState)
            ?? new UsageTrackerState();
    }

    private static UsageTrackerState ReadFullBackupImportState(string filePath)
    {
        var fileInfo = new FileInfo(filePath);
        ValidateImportFile(fileInfo, MaxImportZipSizeBytes);

        if (!IsZipFile(filePath))
        {
            ValidateImportFile(fileInfo, MaxImportFileSizeBytes);
            using var stream = File.OpenRead(filePath);
            return JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerState)
                ?? new UsageTrackerState();
        }

        using var archive = ZipFile.OpenRead(filePath);
        var usageState = ReadStateZipEntry(archive, FullBackupDataZipEntryName)
            ?? ReadStateZipEntry(archive, UsageDataZipEntryName)
            ?? new UsageTrackerState();
        var settingsState = ReadStateZipEntry(archive, FullBackupSettingsZipEntryName);
        if (settingsState is null)
        {
            return usageState;
        }

        MergeSettingsIntoState(usageState, settingsState);
        return usageState;
    }

    private static void ValidateImportFile(FileInfo fileInfo, int maxBytes)
    {
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("导入文件不存在。", fileInfo.FullName);
        }
        if (fileInfo.Length <= 0)
        {
            throw new InvalidDataException("导入文件为空。");
        }
        if (fileInfo.Length > maxBytes)
        {
            throw new InvalidDataException($"导入文件过大，已限制为 {maxBytes / (1024 * 1024)} MB。");
        }
    }

    private static bool IsZipFile(string filePath)
    {
        return string.Equals(Path.GetExtension(filePath), ".zip", StringComparison.OrdinalIgnoreCase);
    }

    private static UsageTrackerState ReadStateFromZip(string filePath, params string[] entryNames)
    {
        using var archive = ZipFile.OpenRead(filePath);
        foreach (var entryName in entryNames)
        {
            var state = ReadStateZipEntry(archive, entryName);
            if (state is not null)
            {
                return state;
            }
        }

        throw new InvalidDataException("ZIP 文件中未找到可导入的数据快照。");
    }

    private static UsageTrackerState? ReadStateZipEntry(ZipArchive archive, string entryName)
    {
        var entry = archive.GetEntry(entryName);
        if (entry is null || entry.Length <= 0 || entry.Length > MaxImportFileSizeBytes)
        {
            return null;
        }

        using var stream = entry.Open();
        return JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerState);
    }

    private static void MergeSettingsIntoState(UsageTrackerState target, UsageTrackerState settings)
    {
        target.SubjectKeywordRules = settings.SubjectKeywordRules;
        target.SubjectDefinitions = settings.SubjectDefinitions;
        target.SubjectOptions = settings.SubjectOptions;
        target.Theme = settings.Theme;
        target.ThemeAccentColor = settings.ThemeAccentColor;
        target.ThemeAccentRecentColors = settings.ThemeAccentRecentColors;
        target.IdleTimeoutMinutes = settings.IdleTimeoutMinutes;
        target.CompactWindowOpacity = settings.CompactWindowOpacity;
        target.ManualIdleShortcutText = settings.ManualIdleShortcutText;
        target.SubjectDeleteBehavior = settings.SubjectDeleteBehavior;
    }

    private string CreateAutomaticBackup(ImportPayloadKind kind)
    {
        var backupDirectory = Path.Combine(GetDefaultExportDirectory(), "自动备份");
        Directory.CreateDirectory(backupDirectory);
        var prefix = kind switch
        {
            ImportPayloadKind.Usage => "before-usage-import",
            ImportPayloadKind.Settings => "before-settings-import",
            _ => "before-full-import"
        };
        var filePath = Path.Combine(backupDirectory, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        ExportFullBackupZip(filePath, CreateUsageDataSnapshot(), CreateSettingsDataSnapshot());
        return filePath;
    }
    private HashSet<string> GetExistingSessionIds()
    {
        return _repository.GetSessionsInRange(DateTime.MinValue, DateTime.MaxValue)
            .Concat(_history)
            .Select(x =>
            {
                x.EnsureId();
                return x.Id;
            })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    private HashSet<string> GetExistingSessionKeys()
    {
        return _repository.GetSessionsInRange(DateTime.MinValue, DateTime.MaxValue)
            .Concat(_history)
            .Select(BuildSessionKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    public bool RemoveChildSubject(string parentSubject, string childSubject, bool promoteToParent)
    {
        var major = FindSubject(parentSubject);
        if (major is null || !major.Parents.Any(item => string.Equals(item.Name, childSubject, StringComparison.OrdinalIgnoreCase))) return false;
        return RemoveSubjects([childSubject], promoteToParent ? SubjectDeleteBehavior.PromoteToParent : SubjectDeleteBehavior.PreserveHistory, null);
    }

    public bool RemoveGrandChildSubject(string majorSubject, string parentSubject, string childSubject, bool promoteToParent)
    {
        var parent = FindParentSubject(majorSubject, parentSubject);
        if (parent is null || !parent.Children.Contains(childSubject, StringComparer.OrdinalIgnoreCase)) return false;
        return RemoveSubjects([childSubject], promoteToParent ? SubjectDeleteBehavior.PromoteToParent : SubjectDeleteBehavior.PreserveHistory, null);
    }
    public void SetManualSubjectScope(UsageSession session, string? manualSubject, DateTime? targetDate)
    {
        var normalizedSubject = ClassificationResolver.NormalizeSubject(manualSubject);
        var classificationKey = BuildClassificationKey(session.ProcessName, session.WindowTitle);
        if (targetDate is null)
        {
            // 全历史：整条时间线收敛为“有史以来”单一节点（置空则彻底删除），所有记录一并重算。
            ApplyGlobalManualSubject(classificationKey, normalizedSubject);
            foreach (var record in _history.Where(record => SessionMatches(record, session.ProcessName, session.WindowTitle)))
            {
                record.ManualSubject = normalizedSubject
                    ?? MatchSubjectByKeyword(record.ProcessName, record.WindowTitle);
            }
            SaveState();
            return;
        }
        SetManualSubjectForDate(session, normalizedSubject, targetDate.Value);
    }
    public void SetManualSubject(UsageSession session, string? manualSubject)
    {
        SetManualSubjectForDate(session, manualSubject, session.StartTime.Date);
    }
    public void SetManualSubjectForDate(UsageSession session, string? manualSubject, DateTime targetDate)
    {
        var date = targetDate.Date;
        var classificationKey = BuildClassificationKey(session.ProcessName, session.WindowTitle);
        var normalizedSubject = ClassificationResolver.NormalizeSubject(manualSubject);
        var isTrackerProcess = string.Equals(session.ProcessName, "时迹", StringComparison.OrdinalIgnoreCase)
            || string.Equals(session.ProcessName, "时迹.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(session.ProcessName, "UsageTrackerNative", StringComparison.OrdinalIgnoreCase)
            || string.Equals(session.ProcessName, "UsageTrackerNative.exe", StringComparison.OrdinalIgnoreCase);
        if (!isTrackerProcess)
        {
            // 当日模式：只在时间线上写入“当日 04:00 起生效”的节点，当日之前的历史不受影响。
            ApplyScopedManualSubject(classificationKey, normalizedSubject, UsageTimeRange.GetDayStart(date));
            _settingsDirty = true;
        }
        // 置空后立即按关键词重新归类：命中关键词则归入对应分类，都不命中才留空（前台显示空分类）
        var effectiveSubject = normalizedSubject
            ?? MatchSubjectByKeyword(session.ProcessName, session.WindowTitle);
        // 分类按“进程 + 窗口标题”生效：只重写当日（含）以后的记录。按记录开始时间归属业务日，
        // 早于当日 04:00 的历史行一条都不动（历史快照语义）。
        var dayStart = UsageTimeRange.GetDayStart(date);
        var updatedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in _history.Where(record => record.StartTime >= dayStart && SessionMatches(record, session.ProcessName, session.WindowTitle)))
        {
            ApplySubjectToRecord(record, effectiveSubject, updatedIds);
        }
        foreach (var record in _repository.GetSessionsInRange(dayStart, DateTime.MaxValue)
            .Where(record => record.StartTime >= dayStart && SessionMatches(record, session.ProcessName, session.WindowTitle) && !updatedIds.Contains(record.Id)))
        {
            ApplySubjectToRecord(record, effectiveSubject, updatedIds);
        }
        // 兜底：内存与范围查询都没有命中时，仍按点击的单条记录更新，避免界面点击无效果。
        if (updatedIds.Count == 0)
        {
            var dbRecord = _repository.GetRecordById(session.Id);
            if (dbRecord is not null && dbRecord.StartTime >= dayStart)
            {
                ApplySubjectToRecord(dbRecord, effectiveSubject, updatedIds);
            }
        }
        if (_activeRecord is not null && date == DateTime.Today
            && SessionMatches(_activeRecord, session.ProcessName, session.WindowTitle))
        {
            _activeRecord.ManualSubject = effectiveSubject;
        }
        SaveState();
    }

    // ── 手动分类时间线（ManualSubjectScopes）──────────────────────────────
    // 统一加载入口：scopes 为权威数据；旧版 flat 字典里有而 scopes 没有的 key
    // 按“有史以来生效”（DateTime.MinValue 节点）迁移，升级前后表现完全一致。
    // 返回 true 表示发现并静默清理了旧版空分类标记/旧版“未分类”文案。
    private bool ReplaceManualSubjectState(
        IReadOnlyDictionary<string, string>? flat,
        IReadOnlyDictionary<string, List<ManualSubjectScope>>? scopes)
    {
        var migratedLegacy = false;
        _manualSubjectScopes.Clear();
        _manualSubjects.Clear();

        if (scopes is not null)
        {
            foreach (var pair in scopes)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    continue;
                }
                if (pair.Value is { Count: > 0 } && pair.Value.Exists(scope => scope is not null
                    && (scope.Subject == ClassificationResolver.EmptySubjectMarker
                        || (scope.Subject is { } legacy && string.Equals(legacy, LegacyAutoUnclassifiedLabel, StringComparison.OrdinalIgnoreCase)))))
                {
                    migratedLegacy = true;
                }
                var timeline = NormalizeScopeTimeline(pair.Value);
                if (timeline.Count > 0)
                {
                    _manualSubjectScopes[pair.Key] = timeline;
                }
            }
        }

        if (flat is not null)
        {
            foreach (var pair in flat)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    continue;
                }
                if (pair.Value == ClassificationResolver.EmptySubjectMarker
                    || string.Equals(pair.Value, LegacyAutoUnclassifiedLabel, StringComparison.OrdinalIgnoreCase))
                {
                    migratedLegacy = true;
                }
                if (_manualSubjectScopes.ContainsKey(pair.Key))
                {
                    continue;
                }
                var migrated = NormalizeManualValue(pair.Value);
                if (migrated is null)
                {
                    continue; // 旧 flat 不持久化清除节点，空值无需迁移
                }
                _manualSubjectScopes[pair.Key] = [new ManualSubjectScope(DateTime.MinValue, migrated)];
            }
        }

        RebuildFlatManualSubjects();
        return migratedLegacy;
    }

    private void ApplyGlobalManualSubject(string key, string? normalizedSubject)
    {
        if (string.IsNullOrWhiteSpace(normalizedSubject))
        {
            _manualSubjectScopes.Remove(key);
            _manualSubjects.Remove(key);
        }
        else
        {
            _manualSubjectScopes[key] = [new ManualSubjectScope(DateTime.MinValue, normalizedSubject)];
            _manualSubjects[key] = normalizedSubject;
        }
    }

    // 在时间线上写入“dayStart 起生效”的节点：先删除 >= dayStart 的旧节点再追加，
    // 更早的节点保持原样，因此本次修改不会追溯影响当日之前的历史记录。
    private void ApplyScopedManualSubject(string key, string? normalizedSubject, DateTime dayStart)
    {
        List<ManualSubjectScope> timeline;
        if (_manualSubjectScopes.TryGetValue(key, out var existing) && existing is { Count: > 0 })
        {
            timeline = [.. existing];
        }
        else
        {
            // 时间线缺失但 flat 里有值（旧版数据/外部写入）：先补一个“有史以来”节点托底
            timeline = [];
            if (_manualSubjects.TryGetValue(key, out var legacy) && !string.IsNullOrWhiteSpace(legacy))
            {
                timeline.Add(new ManualSubjectScope(DateTime.MinValue, legacy));
            }
        }

        timeline.RemoveAll(scope => scope.EffectiveFrom >= dayStart);
        if (normalizedSubject is not null)
        {
            if (timeline.Count == 0 || !string.Equals(timeline[^1].Subject, normalizedSubject, StringComparison.Ordinal))
            {
                timeline.Add(new ManualSubjectScope(dayStart, normalizedSubject));
            }
        }
        else if (timeline.Count > 0 && timeline[^1].Subject is not null)
        {
            // 之前存在手动分类：保留历史，在当日插入“显式清除”节点，当日起回落关键词匹配
            timeline.Add(new ManualSubjectScope(dayStart, null));
        }

        var normalized = NormalizeScopeTimeline(timeline);
        if (normalized.Count == 0)
        {
            _manualSubjectScopes.Remove(key);
        }
        else
        {
            _manualSubjectScopes[key] = normalized;
        }
        RebuildFlatManualSubjects();
    }

    // 分类被重命名时，时间线内所有引用旧分类名的节点一并改名。
    private void RenameManualScopes(string oldSubject, string newSubject)
    {
        foreach (var key in _manualSubjectScopes.Keys.ToList())
        {
            var timeline = _manualSubjectScopes[key];
            var changed = false;
            for (var i = 0; i < timeline.Count; i++)
            {
                if (timeline[i].Subject is { } subject && string.Equals(subject, oldSubject, StringComparison.OrdinalIgnoreCase))
                {
                    timeline[i] = timeline[i] with { Subject = newSubject };
                    changed = true;
                }
            }
            if (changed)
            {
                var normalized = NormalizeScopeTimeline(timeline);
                if (normalized.Count == 0)
                {
                    _manualSubjectScopes.Remove(key);
                }
                else
                {
                    _manualSubjectScopes[key] = normalized;
                }
            }
        }
        RebuildFlatManualSubjects();
    }

    // 分类被删除时：当前生效值属于被删分类的整条时间线作废（删除分类是全局操作，
    // 与既有 flat 删除语义一致），相关记录由调用方按关键词/提升分类重写快照。
    private void RestoreManualSubjectScopes(Dictionary<string, List<ManualSubjectScope>> snapshot)
    {
        _manualSubjectScopes.Clear();
        foreach (var pair in snapshot)
        {
            _manualSubjectScopes[pair.Key] = pair.Value.ToList();
        }
        RebuildFlatManualSubjects();
    }

    private void RemoveManualScopesForCurrentSubjects(HashSet<string> subjectSet)
    {
        foreach (var key in _manualSubjectScopes.Keys.ToList())
        {
            var timeline = _manualSubjectScopes[key];
            if (timeline.Count > 0
                && timeline[^1].Subject is { } current
                && subjectSet.Contains(current))
            {
                _manualSubjectScopes.Remove(key);
            }
        }
        RebuildFlatManualSubjects();
    }

    private void RebuildFlatManualSubjects()
    {
        _manualSubjects.Clear();
        foreach (var pair in _manualSubjectScopes)
        {
            if (pair.Value.Count == 0)
            {
                continue;
            }
            var latest = pair.Value[^1].Subject;
            if (!string.IsNullOrWhiteSpace(latest))
            {
                _manualSubjects[pair.Key] = latest!;
            }
        }
    }

    private Dictionary<string, List<ManualSubjectScope>> SnapshotManualSubjectScopes()
    {
        var snapshot = new Dictionary<string, List<ManualSubjectScope>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _manualSubjectScopes)
        {
            snapshot[pair.Key] = [.. pair.Value];
        }
        return snapshot;
    }

    private string? ResolveSubjectAtTime(string processName, string windowTitle, DateTime at, string? storedSubject)
    {
        return ClassificationResolver.ResolveAt(
            processName,
            windowTitle,
            _subjectDefinitions,
            _subjectKeywordRules,
            _manualSubjectScopes,
            at,
            storedSubject);
    }

    private static string? NormalizeManualValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == ClassificationResolver.EmptySubjectMarker)
        {
            return null;
        }
        return string.Equals(value, LegacyAutoUnclassifiedLabel, StringComparison.OrdinalIgnoreCase)
            ? ManualUnclassifiedLabel
            : ClassificationResolver.NormalizeSubject(value);
    }

    private static List<ManualSubjectScope> NormalizeScopeTimeline(IEnumerable<ManualSubjectScope>? scopes)
    {
        var ordered = (scopes ?? [])
            .Where(scope => scope is not null)
            .Select(scope =>
            {
                var effectiveFrom = scope.EffectiveFrom.Kind == DateTimeKind.Local
                    ? DateTime.SpecifyKind(scope.EffectiveFrom, DateTimeKind.Unspecified)
                    : scope.EffectiveFrom;
                return new ManualSubjectScope(effectiveFrom, NormalizeManualValue(scope.Subject));
            })
            .OrderBy(scope => scope.EffectiveFrom)
            .ToList();

        var deduped = new List<ManualSubjectScope>();
        foreach (var scope in ordered)
        {
            if (deduped.Count > 0 && deduped[^1].EffectiveFrom == scope.EffectiveFrom)
            {
                deduped[^1] = scope; // 同一时刻重复写入：后者覆盖
            }
            else if (deduped.Count == 0 || !string.Equals(deduped[^1].Subject, scope.Subject, StringComparison.Ordinal))
            {
                deduped.Add(scope); // 与前一节点同值的冗余节点直接丢弃
            }
        }
        while (deduped.Count > 0 && deduped[0].Subject is null)
        {
            deduped.RemoveAt(0); // 开头的“清除”节点没有历史意义
        }
        return deduped;
    }

    private void ApplySubjectToRecord(UsageSessionRecord record, string? subject, HashSet<string> updatedIds)
    {
        record.ManualSubject = subject;
        lock (_saveLock)
        {
            _dirtyRecordIds.Add(record.Id);
            _dirtyRecords[record.Id] = record;
        }
        updatedIds.Add(record.Id);
    }
    private void RunSerialized(Action action)
    {
        if (_isDisposed || !_workGate.Wait(0)) return;
        try { action(); }
        catch (Exception ex) { NativeLogger.LogStartupException("UsageTrackerService.Timer", ex); }
        finally { _workGate.Release(); }
    }

    private void PollTimer_Tick()
    {
        var now = DateTime.Now;
        if (_lastCaptureTime is { } lastCaptureTime && now - lastCaptureTime > SleepGapThreshold)
        {
            var closedForSleep = CloseActiveSession(lastCaptureTime);
            ResetForegroundVideoState();
            _lastCaptureTime = now;
            RaiseChanged(closedForSleep, null);
            return;
        }
        _lastCaptureTime = now;
        CaptureCurrentWindow(now, isInitial: false);
    }
    private void SystemEvents_PowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            StopTrackingForPause();
            return;
        }
        if (e.Mode == PowerModes.Resume)
        {
            ResumeTrackingAfterPause();
        }
    }
    private void SystemEvents_SessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            StopTrackingForPause();
            return;
        }
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            ResumeTrackingAfterPause();
        }
    }
    private void StopTrackingForPause()
    {
        var pausedAt = _lastCaptureTime ?? DateTime.Now;
        var closed = CloseActiveSession(pausedAt);
        ResetForegroundVideoState();
        _lastCaptureTime = pausedAt;
        _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
        RaiseChanged(closed, null);
    }
    private void ResumeTrackingAfterPause()
    {
        var now = DateTime.Now;
        UsageSession? closed = null;
        if (_lastCaptureTime is { } lastCaptureTime && now - lastCaptureTime > SleepGapThreshold)
        {
            closed = CloseActiveSession(lastCaptureTime);
        }
        _lastCaptureTime = now;
        if (!_isDisposed)
        {
            _pollTimer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }
        RaiseChanged(closed, null);
    }
    private void UpdateForegroundVideoState(WindowSnapshot snapshot, MediaPlaybackSnapshot playback, DateTime now)
    {
        // Prefer SMTC when available. For applications that do not publish SMTC,
        // use the foreground audio session as a conservative media fallback.
        // Browsers still require SMTC + an active media tab to avoid notification sounds
        // turning every ordinary web page into a video state.
        var detected = false;
        bool smtcHasSession = false, smtcPlaying = false;
        string? smtcTitle = null;
        var isVideoSurface = IsVideoPlaybackSurface(snapshot);
        var isMusicSurface = IsMusicPlaybackSurface(snapshot);
        var isBrowser = IsBrowserProcess(snapshot.ProcessName);
        var foregroundAudioPlaying = IsForegroundAudioPlayback(snapshot, playback);
        if (foregroundAudioPlaying)
        {
            _lastForegroundAudioProcess = NormalizeProcessName(snapshot.ProcessName);
            _lastForegroundAudioAt = now;
        }

        var smtcQueried = !IsShellOrSystemSurface(snapshot)
            && GlobalMediaPlaybackMonitor.TryGetAppState(snapshot.ProcessName, out smtcHasSession, out smtcPlaying, out smtcTitle);
        if (smtcQueried && smtcHasSession)
        {
            // Music players are media sessions too, but should not turn on the video indicator.
            detected = !isMusicSurface
                && smtcPlaying
                && (!isBrowser || IsActiveTabPlayingMedia(snapshot.WindowTitle, smtcTitle));
        }
        else if (!isBrowser && !isMusicSurface && !IsShellOrSystemSurface(snapshot))
        {
            // Unknown video applications often expose only an audio session (for example
            // packaged players). Treat sustained foreground playback as video/media activity.
            detected = foregroundAudioPlaying;
        }

        if (!detected && isVideoSurface && HasRecentForegroundAudio(snapshot, ForegroundVideoPlaybackGracePeriod))
        {
            detected = true;
        }

        if (detected)
        {
            _lastForegroundVideoAt = now;
        }
        if (detected != _lastVideoDetected)
        {
            _lastVideoDetected = detected;
            NativeLogger.LogStartupMessage(
                "VideoState",
                $"detected={detected}, proc={snapshot.ProcessName}, title='{snapshot.WindowTitle}', "
                + $"smtcHasSession={smtcHasSession}, smtcPlaying={smtcPlaying}, "
                + $"foregroundAudio={foregroundAudioPlaying}, "
                + $"activeRenderProcesses=[{string.Join(",", playback.ActiveProcessNames)}]");
        }
        _isForegroundVideoPlayback = detected || _lastForegroundVideoAt != default && now - _lastForegroundVideoAt <= ForegroundVideoIndicationGrace;
    }

    private static bool IsBrowserProcess(string processName)
    {
        return ProcessEquals(processName, "msedge.exe")
            || ProcessEquals(processName, "chrome.exe")
            || ProcessEquals(processName, "firefox.exe")
            || ProcessEquals(processName, "brave.exe")
            || ProcessEquals(processName, "opera.exe")
            || ProcessEquals(processName, "vivaldi.exe")
            || ProcessEquals(processName, "iexplore.exe");
    }

    /// <summary>判断当前前台标签页是否就是正在播放媒体的页面（排除后台标签页播放导致误亮）。</summary>
    private static bool IsActiveTabPlayingMedia(string activeTitle, string? mediaTitle)
    {
        var title = activeTitle ?? string.Empty;
        var videoSiteMarkers = new[]
        {
            "bilibili", "哔哩", "youtube", "youtu.be", "腾讯视频", "爱奇艺", "优酷", "youku",
            "netflix", "网飞", "视频", "直播", "放映室"
        };
        foreach (var marker in videoSiteMarkers)
        {
            if (title.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        if (string.IsNullOrWhiteSpace(mediaTitle)) return true; // 系统未提供媒体标题时不做反向排除
        var probeLength = Math.Min(8, mediaTitle.Length);
        var probe = mediaTitle[..probeLength];
        return title.Contains(probe, StringComparison.OrdinalIgnoreCase);
    }

    private void ResetForegroundVideoState()
    {
        _isForegroundVideoPlayback = false;
        _lastVideoDetected = false;
        _lastForegroundVideoAt = default;
        _lastForegroundAudioProcess = null;
        _lastForegroundAudioAt = default;
    }

    private IdleMediaProtectionDecision EvaluateIdleMediaProtection(WindowSnapshot snapshot, TimeSpan idleDuration, MediaPlaybackSnapshot playback, IReadOnlyList<string> stableParallelProcesses)
    {
        // Video playback may expose neither an audio session nor fresh input events. Keep the foreground video surface recorded.
        // 注意：必须叠加"最近仍在播放"的条件，否则视频暂停后只要标题含 bilibili/哔哩就会一直保护，
        // 永远进不了空闲。绿灯监测（_isForegroundVideoPlayback）由 UpdateForegroundVideoState 独立维护，
        // 此处只复用其结果与最近音频活动窗口来判断是否仍处于媒体活动期。
        if (IsBilibiliSurface(snapshot)
            && (_isForegroundVideoPlayback || HasRecentForegroundAudio(snapshot, ForegroundVideoPlaybackGracePeriod)))
        {
            return IdleMediaProtectionDecision.Protected("ForegroundBilibiliSurface", CreateParallelSnapshot(stableParallelProcesses.FirstOrDefault(), idleDuration));
        }

        if (_isForegroundVideoPlayback)
        {
            return IdleMediaProtectionDecision.Protected("ForegroundVideoPlayback", CreateParallelSnapshot(stableParallelProcesses.FirstOrDefault(), idleDuration));
        }

        if (playback.HasAnyPlayback)
        {
            var parallelActivity = CreateParallelSnapshot(stableParallelProcesses.FirstOrDefault(), idleDuration);
            if (IsForegroundAudioPlayback(snapshot, playback))
            {
                MarkForegroundAudioAudible(snapshot);
                return IdleMediaProtectionDecision.Protected("ForegroundAudioPlayback", parallelActivity);
            }

            // Whitelisted background media keeps the current foreground session alive,
            // while its activity remains excluded from total time via CountInTotal=false.
            if (HasWhitelistedAudioPlayback(playback))
            {
                return IdleMediaProtectionDecision.Protected("WhitelistedBackgroundPlayback", parallelActivity);
            }

            if (IsMediaPlaybackSurface(snapshot))
            {
                return IdleMediaProtectionDecision.Protected("BackgroundMediaWithContentSurface", parallelActivity);
            }

            if (idleDuration < LongIdleMediaProtectionThreshold && IsMediaFriendlySurface(snapshot))
            {
                return IdleMediaProtectionDecision.Protected("ShortIdleBackgroundMedia", parallelActivity);
            }

            if (IsShellOrSystemSurface(snapshot))
            {
                return IdleMediaProtectionDecision.Protected("ShellSurfaceWithActivePlayback", parallelActivity);
            }

            return IdleMediaProtectionDecision.NotProtected("BackgroundMediaNotAllowedForSurface", parallelActivity);
        }

        if (IsMusicPlaybackSurface(snapshot) && HasRecentForegroundAudio(snapshot, ForegroundMediaAudioGracePeriod))
        {
            return IdleMediaProtectionDecision.Protected("RecentMusicSurfaceWithoutAudioSession", null);
        }

        if (IsVideoPlaybackSurface(snapshot) && HasRecentForegroundAudio(snapshot, ForegroundVideoPlaybackGracePeriod))
        {
            return IdleMediaProtectionDecision.Protected("RecentVideoSurfaceWithoutAudioSession", null);
        }

        if (IsReadingSurface(snapshot))
        {
            return IdleMediaProtectionDecision.Protected("ContentSurfaceWithoutAudioSession", null);
        }

        if (IsShellOrSystemSurface(snapshot))
        {
            return IdleMediaProtectionDecision.NotProtected("ShellOrSystemSurface", null);
        }

        return IdleMediaProtectionDecision.NotProtected("NoActiveMedia", null);
    }

    // 视频应用多进程架构映射：前台 UI 进程 → 实际播放音视频的子进程列表。
    // 腾讯视频 QQLive.exe 在播放视频时实际发声进程是 TMPThumbHD.exe（全屏硬解播放器子进程），
    // 不在 QQLive.exe 进程名下，IsForegroundAudioPlayback 原本只匹配前台进程名会漏判。
    // 后续若发现其他播放器有类似多进程架构，按此格式追加。
    private static readonly Dictionary<string, string[]> ForegroundToChildPlayerMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QQLive.exe"] = new[] { "TMPThumbHD.exe", "QQLiveHDPlayer.exe", "QQLiveMediaCore.exe" },
    };

    private bool IsForegroundAudioPlayback(WindowSnapshot snapshot, MediaPlaybackSnapshot playback)
    {
        if (playback.IsPreferredProcessPlaying)
        {
            return true;
        }

        var foregroundProcessName = NormalizeProcessName(snapshot.ProcessName);
        var activeProcessNames = playback.ActiveProcessNames.Select(NormalizeProcessName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (activeProcessNames.Contains(foregroundProcessName))
        {
            return true;
        }

        // Generic process-tree matching covers renderer/player descendants for
        // applications whose child executable names are not known in advance.
        if (playback.ActiveProcessIds.Any(processId =>
                ProcessTreeMatcher.IsSameOrDescendant(processId, snapshot.ProcessId)))
        {
            return true;
        }

        // Keep the explicit fallback for unusual players that are detached from
        // the foreground process tree (for example Tencent Video's player host).
        if (ForegroundToChildPlayerMap.TryGetValue(snapshot.ProcessName, out var childNames))
        {
            foreach (var child in childNames)
            {
                if (activeProcessNames.Contains(NormalizeProcessName(child)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void MarkForegroundAudioAudible(WindowSnapshot snapshot)
    {
        var processName = NormalizeProcessName(snapshot.ProcessName);
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        if (!_parallelAudioStates.TryGetValue(processName, out var state))
        {
            state = new ParallelAudioStabilityState();
            _parallelAudioStates[processName] = state;
        }

        _lastForegroundAudioProcess = processName;
        _lastForegroundAudioAt = DateTime.Now;
        state.AudibleSamples++;
        state.SilentSamples = 0;
        state.LastAudibleAt = DateTime.Now;
    }

    private bool HasRecentForegroundAudio(WindowSnapshot snapshot, TimeSpan gracePeriod)
    {
        var processName = NormalizeProcessName(snapshot.ProcessName);
        if (string.Equals(_lastForegroundAudioProcess, processName, StringComparison.OrdinalIgnoreCase)
            && _lastForegroundAudioAt != default
            && DateTime.Now - _lastForegroundAudioAt <= gracePeriod)
        {
            return true;
        }

        return _parallelAudioStates.TryGetValue(processName, out var state)
            && state.LastAudibleAt != default
            && DateTime.Now - state.LastAudibleAt <= gracePeriod;
    }

    private bool HasWhitelistedAudioPlayback(MediaPlaybackSnapshot playback)
    {
        return playback.ActiveProcessNames.Any(IsParallelActivityWhitelisted);
    }

    // 推进白名单音频去抖状态机，返回当前一拍“稳定有声”的后台白名单进程（可多个；显式排除前台同名进程）。
    // 注意：静默计数每拍只能计一次——旧实现有两个 foreach 重复计数，停止判定实际只花了阈值的一半拍数。
    private IReadOnlyList<string> UpdateStableParallelProcesses(MediaPlaybackSnapshot playback, WindowSnapshot snapshot)
    {
        var foregroundProcessName = NormalizeProcessName(snapshot.ProcessName);
        var audibleProcessNames = playback.ActiveProcessNames
            .Where(IsParallelActivityWhitelisted)
            .Where(x => !string.Equals(NormalizeProcessName(x), foregroundProcessName, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var processName in _parallelAudioStates.Keys.ToList())
        {
            if (!audibleProcessNames.Contains(processName))
            {
                var state = _parallelAudioStates[processName];
                state.AudibleSamples = 0;
                state.SilentSamples++;
                if (state.SilentSamples >= ParallelAudioStopSampleThreshold)
                {
                    state.IsActiveParallel = false;
                }
            }
        }

        foreach (var processName in audibleProcessNames)
        {
            if (!_parallelAudioStates.TryGetValue(processName, out var state))
            {
                state = new ParallelAudioStabilityState();
                _parallelAudioStates[processName] = state;
            }

            state.AudibleSamples++;
            state.SilentSamples = 0;
            state.LastAudibleAt = DateTime.Now;
            if (state.AudibleSamples >= ParallelAudioStartSampleThreshold)
            {
                state.IsActiveParallel = true;
            }
        }

        var activeProcessNames = _parallelAudioStates
            .Where(x => x.Value.IsActiveParallel)
            .Select(x => x.Key)
            .Where(x => !string.Equals(x, foregroundProcessName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        LogParallelAudioState(snapshot, playback, audibleProcessNames, activeProcessNames.FirstOrDefault());
        return activeProcessNames;
    }

    private static ParallelActivitySnapshot? CreateParallelSnapshot(string? processName, TimeSpan observedDuration)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        return new ParallelActivitySnapshot
        {
            Kind = ParallelActivityKind.MediaPlayback,
            ProcessName = processName,
            WindowTitle = "后台媒体播放",
            Description = "后台媒体播放中",
            CountInTotal = false,
            IsCurrentProcess = false,
            ObservedDuration = observedDuration
        };
    }

    // 把当前拍稳定有声的后台媒体时长累计到活动会话（按真实拍间隔；休眠/卡顿产生的异常间隔封顶丢弃）。
    private void AccumulateSessionParallel(IReadOnlyList<string> activeProcessNames, DateTime now)
    {
        if (_activeRecord is null)
        {
            _sessionParallelLastTickAt = now;
            return;
        }

        if (_sessionParallelLastTickAt != default)
        {
            var elapsedSeconds = (now - _sessionParallelLastTickAt).TotalSeconds;
            if (elapsedSeconds > 0 && elapsedSeconds <= 2)
            {
                var recordProcessName = NormalizeProcessName(_activeRecord.ProcessName);
                foreach (var processName in activeProcessNames)
                {
                    // 切换窗口那一拍稳定列表是按“新前台”计算的，但本拍随后可能关闭旧记录；
                    // 累计进旧记录前必须排除与旧记录自身同名的进程（如前台刚切到 QQ音乐），避免自引用。
                    if (string.Equals(NormalizeProcessName(processName), recordProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    _sessionParallelSeconds.TryGetValue(processName, out var seconds);
                    _sessionParallelSeconds[processName] = seconds + elapsedSeconds;
                }
            }
        }

        _sessionParallelLastTickAt = now;
    }

    // 生成当前会话累计的全部并行媒体快照（每个进程一条，ObservedDuration=本会话实际有声秒数）。
    private List<ParallelActivitySnapshot> BuildSessionParallelSnapshots()
    {
        return _sessionParallelSeconds
            .Where(x => x.Value > 0)
            .OrderByDescending(x => x.Value)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => CreateParallelSnapshot(x.Key, TimeSpan.FromSeconds(x.Value))!)
            .ToList();
    }

    private void ResetSessionParallelAccumulator(DateTime? now = null)
    {
        _sessionParallelSeconds.Clear();
        _sessionParallelLastTickAt = now ?? default;
    }

    private void LogParallelAudioState(WindowSnapshot snapshot, MediaPlaybackSnapshot playback, IReadOnlyCollection<string> audibleProcessNames, string? activeProcessName)
    {
        if (!VerboseDiagnosticsEnabled)
        {
            return;
        }

        if ((DateTime.Now - _lastParallelAudioStateLogAt) < TimeSpan.FromSeconds(30))
        {
            return;
        }

        _lastParallelAudioStateLogAt = DateTime.Now;
        if (playback.ActiveProcessNames.Count == 0
            && audibleProcessNames.Count == 0
            && activeProcessName is null
            && _parallelAudioStates.Count == 0)
        {
            return;
        }

        var whitelist = string.Join(", ", _parallelActivityWhitelistProcesses);
        var states = string.Join(", ", _parallelAudioStates.Select(x => $"{x.Key}:aud={x.Value.AudibleSamples}:sil={x.Value.SilentSamples}:active={x.Value.IsActiveParallel}"));
        NativeLogger.LogStartupMessage(
            "ParallelAudioState",
            $"fg={snapshot.ProcessName}, playback=[{string.Join(", ", playback.ActiveProcessNames)}], audibleWhitelist=[{string.Join(", ", audibleProcessNames)}], activity={activeProcessName ?? "None"}, whitelist=[{whitelist}], states=[{states}]");
    }

    private static bool IsShellOrSystemSurface(WindowSnapshot snapshot)
    {
        var process = snapshot.ProcessName;
        var title = snapshot.WindowTitle;
        if (ProcessEquals(process, "explorer.exe"))
        {
            return string.IsNullOrWhiteSpace(title)
                || title.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
                || title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase)
                || title.Contains("系统托盘", StringComparison.OrdinalIgnoreCase)
                || title.Contains("任务视图", StringComparison.OrdinalIgnoreCase)
                || title.Contains("开始", StringComparison.OrdinalIgnoreCase);
        }

        return ProcessEquals(process, "ShellHost.exe")
            || ProcessEquals(process, "WindowsShellExperienceHost.exe")
            || ProcessEquals(process, "StartMenuExperienceHost.exe")
            || ProcessEquals(process, "SearchHost.exe")
            || ProcessEquals(process, "SystemSettings.exe")
            || ProcessEquals(process, "时迹.exe")
            || ProcessEquals(process, "UsageTrackerNative.exe");
    }

    private static bool IsContentConsumptionSurface(WindowSnapshot snapshot)
    {
        return IsMediaPlaybackSurface(snapshot) || IsReadingSurface(snapshot);
    }

    private static bool IsMediaPlaybackSurface(WindowSnapshot snapshot)
    {
        return IsVideoPlaybackSurface(snapshot) || IsMusicPlaybackSurface(snapshot);
    }

    private static bool IsBilibiliSurface(WindowSnapshot snapshot)
    {
        if (ProcessEquals(snapshot.ProcessName, "BiliBili.exe")
            || ProcessEquals(snapshot.ProcessName, "哔哩哔哩.exe"))
        {
            return true;
        }
        // 标题关键词只对浏览器生效：资源管理器等窗口的路径/文件夹名可能恰好包含 bilibili 字样。
        if (!IsBrowserProcess(snapshot.ProcessName))
        {
            return false;
        }
        return snapshot.WindowTitle.Contains("bilibili", StringComparison.OrdinalIgnoreCase)
            || snapshot.WindowTitle.Contains("哔哩", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVideoPlaybackSurface(WindowSnapshot snapshot)
    {
        var process = snapshot.ProcessName;
        if (ProcessEquals(process, "msedge.exe")
            || ProcessEquals(process, "chrome.exe")
            || ProcessEquals(process, "firefox.exe")
            || ProcessEquals(process, "brave.exe")
            || ProcessEquals(process, "opera.exe")
            || ProcessEquals(process, "iexplore.exe")
            || ProcessEquals(process, "PotPlayerMini64.exe")
            || ProcessEquals(process, "PotPlayerMini.exe")
            || ProcessEquals(process, "vlc.exe")
            || ProcessEquals(process, "mpv.exe")
            || ProcessEquals(process, "BiliBili.exe")
            || ProcessEquals(process, "kazumi.exe")
            || ProcessEquals(process, "QQLive.exe"))
        {
            return true;
        }

        var title = snapshot.WindowTitle;
        return title.Contains("bilibili", StringComparison.OrdinalIgnoreCase)
            || title.Contains("哔哩", StringComparison.OrdinalIgnoreCase)
            || title.Contains("YouTube", StringComparison.OrdinalIgnoreCase)
            || title.Contains("腾讯视频", StringComparison.OrdinalIgnoreCase)
            || title.Contains("视频", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMusicPlaybackSurface(WindowSnapshot snapshot)
    {
        var process = snapshot.ProcessName;
        return ProcessEquals(process, "QQMusic.exe")
            || ProcessEquals(process, "cloudmusic.exe")
            || ProcessEquals(process, "sodamusic.exe")
            || ProcessEquals(process, "Spotify.exe");
    }

    private static bool IsReadingSurface(WindowSnapshot snapshot)
    {
        var process = snapshot.ProcessName;
        if (ProcessEquals(process, "AcroRd32.exe")
            || ProcessEquals(process, "SumatraPDF.exe")
            || ProcessEquals(process, "CAJViewer.exe")
            || ProcessEquals(process, "Koodo Reader.exe")
            || ProcessEquals(process, "NeatReader.exe"))
        {
            return true;
        }

        var title = snapshot.WindowTitle;
        return title.Contains("小说", StringComparison.OrdinalIgnoreCase)
            || title.Contains("阅读", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Reader", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMediaFriendlySurface(WindowSnapshot snapshot)
    {
        return IsContentConsumptionSurface(snapshot)
            || ProcessEquals(snapshot.ProcessName, "Weixin.exe")
            || ProcessEquals(snapshot.ProcessName, "QQ.exe")
            || ProcessEquals(snapshot.ProcessName, "TIM.exe")
            || ProcessEquals(snapshot.ProcessName, "Doubao.exe");
    }

    private static bool ProcessEquals(string processName, string expected)
    {
        return string.Equals(processName, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static void LogIdleMediaDecision(WindowSnapshot snapshot, TimeSpan idleDuration, IdleMediaProtectionDecision decision)
    {
        if (!decision.ShouldProtect && decision.ParallelActivity is null && !IsShellOrSystemSurface(snapshot))
        {
            return;
        }

        NativeLogger.LogStartupMessage(
            "IdleMediaDecision",
            $"protect={decision.ShouldProtect}, reason={decision.Reason}, idle={idleDuration.TotalSeconds:F0}s, foreground={snapshot.ProcessName}, title='{snapshot.WindowTitle}', parallel={decision.ParallelActivity?.ProcessName ?? "None"}");
    }

    private readonly record struct IdleMediaProtectionDecision(bool ShouldProtect, string Reason, ParallelActivitySnapshot? ParallelActivity)
    {
        public static IdleMediaProtectionDecision Protected(string reason, ParallelActivitySnapshot? parallelActivity) => new(true, reason, parallelActivity);
        public static IdleMediaProtectionDecision NotProtected(string reason, ParallelActivitySnapshot? parallelActivity) => new(false, reason, parallelActivity);
    }

    private void CaptureCurrentWindow(DateTime now, bool isInitial)
    {
        if (_idleAwaitingClickStartedAt is not null)
        {
            ResetForegroundVideoState();
            return;
        }
        var snapshot = ForegroundWindowTracker.GetCurrent();
        var playbackSnapshot = MediaPlaybackMonitor.TryGetPlaybackSnapshot(snapshot?.ProcessId ?? 0, out var currentPlayback)
            ? currentPlayback
            : MediaPlaybackSnapshot.Empty;
        if (snapshot is null)
        {
            ResetForegroundVideoState();
            // 前台窗口取不到时：本会话已累计的并行媒体时长仍要随关闭落库（CloseActiveSession 内部处理）。
            var closedForUnavailableWindow = CloseActiveSession(now);
            if (!isInitial || closedForUnavailableWindow is not null)
            {
                RaiseChanged(closedForUnavailableWindow, null);
            }
            return;
        }
        if (_activeRecord is not null)
        {
            _activeRecord.LastCapturedAt = now;
        }
        UpdateForegroundVideoState(snapshot, playbackSnapshot, now);
        // 每拍只推进一次去抖状态机，空闲/非空闲两条路径共用本拍结果。
        var stableParallelProcesses = UpdateStableParallelProcesses(playbackSnapshot, snapshot);
        if (SystemActivityMonitor.TryGetIdleDuration(out var idleDuration) && idleDuration >= IdleTimeout)
        {
            var mediaProtection = EvaluateIdleMediaProtection(snapshot, idleDuration, playbackSnapshot, stableParallelProcesses);
            // 空闲期间（含媒体保护续期）音乐确实仍在播放，同样按拍累计并行时长。
            AccumulateSessionParallel(stableParallelProcesses, now);
            if (_activeRecord is not null)
            {
                _activeRecord.ParallelActivities = BuildSessionParallelSnapshots();
            }
            if (mediaProtection.ShouldProtect)
            {
                LogIdleMediaDecision(snapshot, idleDuration, mediaProtection);
                return;
            }

            var idleStartedAt = now - idleDuration;
            _manualIdleStartedAt = idleStartedAt;
            _idleAwaitingClickStartedAt = idleStartedAt;
            NativeLogger.LogStartupMessage("IdleTransition", JsonSerializer.Serialize(new
            {
                eventType = "enter",
                mode = "automatic",
                detectedAt = now,
                idleStartedAt,
                idleDurationMs = (long)idleDuration.TotalMilliseconds,
                idleTimeoutMs = (long)IdleTimeout.TotalMilliseconds,
                mediaProtectionReason = mediaProtection.Reason,
                foregroundProcess = snapshot.ProcessName,
                foregroundProcessId = snapshot.ProcessId,
                windowTitle = snapshot.WindowTitle,
                activeRenderProcesses = playbackSnapshot.ActiveProcessNames
            }));
            StartIdleClickDetection();
            var closedForIdle = CloseActiveSession(idleStartedAt);
            LogIdleMediaDecision(snapshot, idleDuration, mediaProtection);
            if (!isInitial || closedForIdle is not null)
            {
                RaiseChanged(closedForIdle, null);
            }
            return;
        }
        if (_activeRecord is null)
        {
            // 新会话从零累计；首拍不贡献时长，从下一拍开始按真实间隔累加。
            ResetSessionParallelAccumulator(now);
            _activeRecord = UsageSessionRecord.Start(snapshot.ProcessName, snapshot.WindowTitle, now);
            _activeRecord.ManualSubject = ResolveSubjectForNewSession(_activeRecord);
            _activeRecord.LastCapturedAt = now;
            _activeRecord.ParallelActivities = BuildSessionParallelSnapshots();
            SaveActiveSessionIncremental();
            RaiseChanged(null, ToActiveSession(_activeRecord, now, ResolveSubjectForDisplay(_activeRecord)));
            return;
        }
        // 先累计本拍再决定续存/切换，保证切换窗口的最后一拍计入旧会话。
        AccumulateSessionParallel(stableParallelProcesses, now);
        _activeRecord.ParallelActivities = BuildSessionParallelSnapshots();
        if (_activeRecord.ProcessName.Equals(snapshot.ProcessName, StringComparison.OrdinalIgnoreCase)
            && _activeRecord.WindowTitle.Equals(snapshot.WindowTitle, StringComparison.Ordinal))
        {
            SaveActiveSessionIncremental();
            if (!isInitial)
            {
                RaiseChanged(null, ToActiveSession(_activeRecord, now, ResolveSubjectForDisplay(_activeRecord)));
            }
            return;
        }
        var closed = CloseActiveSession(now);
        ResetSessionParallelAccumulator(now);
        _activeRecord = UsageSessionRecord.Start(snapshot.ProcessName, snapshot.WindowTitle, now);
        _activeRecord.ManualSubject = ResolveSubjectForNewSession(_activeRecord);
        SaveActiveSessionIncremental();
        RaiseChanged(closed, ToActiveSession(_activeRecord, now, ResolveSubjectForDisplay(_activeRecord)));
    }
    private UsageSession? CloseActiveSession(DateTime endTime)
    {
        if (_activeRecord is null)
        {
            return null;
        }
        if (endTime <= _activeRecord.StartTime)
        {
            ResetSessionParallelAccumulator();
            _activeRecord = null;
            SaveActiveSessionIncremental();
            return null;
        }
        _activeRecord.EndTime = endTime;
        // 落库以会话累计器为准：会话期间出现过的全部后台媒体进程都保留，时长为真实累计秒数。
        _activeRecord.ParallelActivities = BuildSessionParallelSnapshots();
        var closed = ToSession(_activeRecord, ResolveSubjectForDisplay(_activeRecord));
        var closedRecord = _activeRecord;
        _history.Add(_activeRecord);
        _dirtyRecords[_activeRecord.Id] = _activeRecord;
        ResetSessionParallelAccumulator();
        _activeRecord = null;
        SaveSessionIncremental(closedRecord);
        return closed;
    }
    private void LoadStateCore()
    {
        try
        {
            NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", "begin");
            // 1. Load settings (always from settings.json)
            LoadSettingsFromDisk();
            NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", "settings loaded");
            StartSettingsWatcher();
            // 2. Ensure DB exists, load only active session (fast, no full history load)
            try
            {
                NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", "before EnsureDatabase");
                EnsureDatabase();
                NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", "after EnsureDatabase");
                // 尝试将旧的 JSON 数据迁移到 SQLite
                try
                {
                    var migrated = _repository.MigrateJsonToDatabase();
                    NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", $"JSON migration: {(migrated ? "migrated" : "skipped")}");
                }
                catch (Exception migEx)
                {
                    NativeLogger.LogStartupException("UsageTrackerService.LoadStateCore.JsonMigration", migEx);
                }
                try
                {
                    var bakMerged = LoadMissingHistoryFromBackups();
                    NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", $"backup merge: {(bakMerged ? "merged" : "skipped")}");
                }
                catch (Exception bakEx)
                {
                    NativeLogger.LogStartupException("UsageTrackerService.LoadStateCore.BackupMerge", bakEx);
                }
                // 阶段1：只加载当天数据 + 活动会话，追踪器尽快启动
                _history.Clear();
                _repository.LoadTodayHistory(_history, out _activeRecord);
                CloseStaleActiveSessionOnStartup(DateTime.Now);
                RebuildSessionIndex();
                _cachedEarliestDate = _repository.GetEarliestDate();
                var today4am = DateTime.Today.AddHours(4);
                if (DateTime.Now.TimeOfDay < TimeSpan.FromHours(4)) today4am = DateTime.Today.AddDays(-1).AddHours(4);
                UpdateLoadedRange(today4am, today4am.AddDays(1));
                _dataLoadPhase = DataLoadPhase.Loading;
                NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", $"today loaded ({_history.Count} records), earliest date: {_cachedEarliestDate}");
            }
            catch (Exception dbEx)
            {
                NativeLogger.LogStartupException("UsageTrackerService.LoadStateCore.DBInit", dbEx);
            }
            NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", "subject definitions loaded from user settings only");
            // 分类配置只允许来自用户 settings.json，不再使用任何默认分类兜底。
            NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", "after subject check");
            // Apply daily snapshots on first query (deferred), not at startup
            NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", "deferring daily snapshots to first query");
            // Save settings if missing
            if (!File.Exists(_settingsFilePath))
            {
                _settingsDirty = true;
                SaveState();
            }
            NativeLogger.LogStartupMessage("UsageTrackerService.LoadStateCore", "completed");
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.LoadStateCore", ex);
        }
    }
    private void CloseStaleActiveSessionOnStartup(DateTime now)
    {
        if (_activeRecord is null)
        {
            return;
        }

        if (_activeRecord.LastCapturedAt is { } lastCapturedAt)
        {
            var gap = now - lastCapturedAt;
            if (gap <= SleepGapThreshold)
            {
                // gap 很小，说明刚刚被保存（比如正常退出前 Dispose 写入），保留 active session
                return;
            }
            // gap 过大（休眠/关机），按最后采样时刻截断
            var closed = CloseActiveSession(lastCapturedAt);
            NativeLogger.LogStartupMessage(
                "ActiveSession.RecoveredAfterGap",
                $"closed stale active session at {lastCapturedAt:O}, startup={now:O}, gap={gap.TotalSeconds:F0}s, closed={closed?.ProcessName ?? "None"}");
        }
        else
        {
            // LastCapturedAt 缺失（旧版数据或未成功写入），无法可信截断，丢弃 ActiveSession
            NativeLogger.LogStartupMessage(
                "ActiveSession.DiscardedNullLastCapturedAt",
                $"discarded active session with null LastCapturedAt, process={_activeRecord.ProcessName}, startTime={_activeRecord.StartTime:O}");
            _activeRecord = null;
            SaveActiveSessionIncremental();
        }
    }

    /// <summary>
    /// 阶段2+3：后台渐进加载历史数据。
    /// 阶段2 → 最近7天；阶段3 → 本月剩余天（已加载的跳过）。
    /// 不阻塞 UI，追踪器已在阶段1启动。
    /// </summary>
    public async Task LoadBackgroundHistoryAsync()
    {
        await Task.Yield(); // 让 UI 线程先完成当前帧

        // 阶段2：加载最近7天数据
        SetLoadPhase(DataLoadPhase.Loading, "正在加载最近7天数据...");
        try
        {
            // 只加载已加载区间之前的缺失日期
            var loadedRangeStart = _loadedRangeStart;
            var from = DateTime.Today.AddDays(-6).AddHours(4);
            if (from < loadedRangeStart)
            {
                // 查询走后台线程（纯 SQL，不触碰 _history），合并必须回到 UI 线程
                var records = await Task.Run(() => _repository.QueryHistoryForDateRange(from, loadedRangeStart));
                var added = await MergeHistoryOnUiThreadAsync(records, from);
                NativeLogger.LogStartupMessage("BackgroundLoad", $"Phase 2 loaded {added} records (last 7 days)");
            }
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("BackgroundLoad.Phase2", ex);
        }

        // 阶段3：加载本月剩余天
        SetLoadPhase(DataLoadPhase.Partial, "正在加载本月数据...");
        try
        {
            var loadedRangeStart = _loadedRangeStart;
            var today = DateTime.Today;
            var monthStart = new DateTime(today.Year, today.Month, 1);
            if (monthStart < loadedRangeStart)
            {
                var records = await Task.Run(() => _repository.QueryHistoryForDateRange(monthStart.AddHours(4), loadedRangeStart));
                var added = await MergeHistoryOnUiThreadAsync(records, monthStart);
                NativeLogger.LogStartupMessage("BackgroundLoad", $"Phase 3 loaded {added} records (month-to-date remainder)");
            }
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("BackgroundLoad.Phase3", ex);
        }

        SetLoadPhase(DataLoadPhase.Loaded, null);
        NativeLogger.LogStartupMessage("BackgroundLoad", $"all phases complete, total _history: {_history.Count}");
    }

    /// <summary>
    /// 在 UI 线程把后台查到的历史记录合并进 _history 并刷新索引。
    /// _history 由 UI 线程独占修改（轮询写入 / 导入 / 编辑），后台线程直接 Add/遍历
    /// 会抛 "Collection was modified" 甚至破坏 List 内部状态。
    /// </summary>
    private async Task<int> MergeHistoryOnUiThreadAsync(List<UsageSessionRecord> records, DateTime newRangeStart)
    {
        await _workGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return MergeHistoryOnUiThread(records, newRangeStart);
        }
        finally
        {
            _workGate.Release();
        }
    }

    private int MergeHistoryOnUiThread(List<UsageSessionRecord> records, DateTime newRangeStart)
    {
        var beforeCount = _history.Count;
        var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _history)
        {
            existingIds.Add(item.Id);
        }

        foreach (var record in records)
        {
            if (existingIds.Add(record.Id))
            {
                _history.Add(record);
            }
        }

        UpdateLoadedRange(newRangeStart, _loadedRangeEnd);
        RebuildSessionIndex();
        return _history.Count - beforeCount;
    }



    private void RebuildSessionIndex()
    {
        _sessionById.Clear();
        foreach (var record in _history)
        {
            record.EnsureId();
            _sessionById[record.Id] = record;
        }
    }

    private bool IsDateRangeLoaded(DateTime from, DateTime to)
    {
        lock (_loadLock)
        {
            return from >= _loadedRangeStart && to <= _loadedRangeEnd;
        }
    }

    private List<UsageSessionRecord> GetFromMemory(DateTime from, DateTime to)
    {
        var result = new List<UsageSessionRecord>();
        foreach (var r in _history)
        {
            if (UsageTimeRange.Overlaps(r.StartTime, r.EndTime, from, to))
                result.Add(r);
        }
        result.Sort((a, b) => b.StartTime.CompareTo(a.StartTime));
        return result;
    }

    public (DateTime Start, DateTime End) GetLoadedDateRange()
    {
        lock (_loadLock)
        {
            return (_loadedRangeStart, _loadedRangeEnd);
        }
    }
    private void SetLoadPhase(DataLoadPhase phase, string? message)
    {
        _dataLoadPhase = phase;
        DataLoadProgressChanged?.Invoke(this, EventArgs.Empty);
    }
    private void UpdateLoadedRange(DateTime start, DateTime end)
    {
        lock (_loadLock)
        {
            if (start < _loadedRangeStart) _loadedRangeStart = start;
            if (end > _loadedRangeEnd) _loadedRangeEnd = end;
        }
    }
    private bool ApplyLoadedState(UsageTrackerState state)
    {
        var migratedLegacyUnclassified = false;
        if (!string.IsNullOrWhiteSpace(state.Theme))
        {
            Theme = NormalizeTheme(state.Theme);
        }
        if (!string.IsNullOrWhiteSpace(state.ThemeAccentColor))
        {
            ThemeAccentColor = NormalizeThemeAccentColor(state.ThemeAccentColor);
        }
        _themeAccentRecentColors.Clear();
        _themeAccentRecentColors.AddRange(NormalizeThemeAccentRecentColors(state.ThemeAccentRecentColors, ThemeAccentColor));
        if (state.IdleTimeoutMinutes is { } idleTimeoutMinutes)
        {
            // 启动时用户 settings.json 优先，旧 state 不再覆盖空闲判定配置。
        }
        // 启动时用户 settings.json 优先，旧 state 不再覆盖快捷键配置。
        _history.Clear();
        _history.AddRange((state.History ?? Enumerable.Empty<UsageSessionRecord>())
            .Take(MaxImportHistoryRecords)
            .Select(record =>
            {
                if (string.Equals(record.ManualSubject, LegacyAutoUnclassifiedLabel, StringComparison.OrdinalIgnoreCase))
                {
                    record.ManualSubject = ManualUnclassifiedLabel;
                    migratedLegacyUnclassified = true;
                }
                record.EnsureId();
                return record;
            }));
        _activeRecord = state.Active;
        _activeRecord?.EnsureId();
        if (_activeRecord is not null && string.Equals(_activeRecord.ManualSubject, LegacyAutoUnclassifiedLabel, StringComparison.OrdinalIgnoreCase))
        {
            _activeRecord.ManualSubject = ManualUnclassifiedLabel;
            migratedLegacyUnclassified = true;
        }
        if (_activeRecord is not null && DateTime.Now - _activeRecord.StartTime > IdleTimeout)
        {
            _activeRecord = null;
        }
        if (ReplaceManualSubjectState(state.ManualSubjects, state.ManualSubjectScopes))
        {
            migratedLegacyUnclassified = true;
        }
        _subjectKeywordRules.Clear();
        foreach (var pair in state.SubjectKeywordRules ?? new Dictionary<string, List<string>>())
        {
            var keywords = pair.Value
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (keywords.Count > 0)
            {
                _subjectKeywordRules[pair.Key] = keywords;
            }
        }
        if (state.SubjectDefinitions is { Count: > 0 })
        {
            _subjectDefinitions.Clear();
            foreach (var definition in state.SubjectDefinitions.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
            {
                _subjectDefinitions.Add(definition.Normalize());
            }
        }
        return migratedLegacyUnclassified;
    }
    private bool LoadMissingHistoryFromBackups()
    {
        var bakPath = Path.Combine(_dataDirectory, "usage-tracker.db.bak");
        if (!File.Exists(bakPath))
            return false;

        try
        {
            var merged = _repository.MergeFromBackupDb(bakPath);
            if (merged > 0)
            {
                NativeLogger.LogStartupMessage("LoadMissingHistoryFromBackups", $"merged {merged} records from .bak");
                return true;
            }
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("LoadMissingHistoryFromBackups", ex);
        }
        return false;
    }
    private void EnsureDatabase()
    {
        _repository.EnsureDatabase();
    }
    private bool MigrateJsonHistoryToDatabase()
    {
        return false;
    }
    private void LoadHistoryFromDatabase()
    {
        _repository.LoadHistoryFromDatabase(_history, out _activeRecord);
    }
    private void WriteHistoryToDatabase(UsageTrackerState state)
    {
        _repository.WriteStateToDisk(state);
    }
    private bool LoadSettingsFromDisk()
    {
        if (!File.Exists(_settingsFilePath))
        {
            return false;
        }
        try
        {
            using var stream = File.OpenRead(_settingsFilePath);
            var settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings);
            if (settings is null)
            {
                return false;
            }
            ApplySettings(settings);
            return true;
        }
        catch
        {
            return false;
        }
    }
    private void ReloadSubjectDefinitionsFromSettingsFile()
    {
        if (!File.Exists(_settingsFilePath))
        {
            return;
        }
        try
        {
            using var stream = File.OpenRead(_settingsFilePath);
            var settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings);
            if (settings?.SubjectDefinitions is not { Count: > 0 })
            {
                TryRecoverSubjectDefinitionsFromLatestBackup();
                return;
            }
            _subjectDefinitions.Clear();
            foreach (var definition in settings.SubjectDefinitions.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
            {
                _subjectDefinitions.Add(definition.Normalize());
            }
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("ReloadSubjectDefinitionsFromSettingsFile", ex);
        }
    }

    private bool TryRecoverSubjectDefinitionsFromLatestBackup()
    {
        try
        {
            var backupDirectory = Path.Combine(_dataDirectory, "backups");
            if (!Directory.Exists(backupDirectory))
            {
                return false;
            }

            foreach (var file in Directory.EnumerateFiles(backupDirectory, "settings-*.json")
                         .OrderByDescending(File.GetLastWriteTimeUtc))
            {
                try
                {
                    using var stream = File.OpenRead(file);
                    var backup = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings);
                    if (backup?.SubjectDefinitions is not { Count: > 0 })
                    {
                        continue;
                    }

                    _subjectDefinitions.Clear();
                    foreach (var definition in backup.SubjectDefinitions.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
                    {
                        _subjectDefinitions.Add(definition.Normalize());
                    }
                    NativeLogger.LogStartupMessage("SubjectDefinitions.Recovered", file);
                    return _subjectDefinitions.Count > 0;
                }
                catch (Exception ex)
                {
                    NativeLogger.LogStartupException("SubjectDefinitions.RecoverBackup", ex);
                }
            }
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("SubjectDefinitions.Recover", ex);
        }
        return false;
    }
    private void ApplySettings(UsageTrackerSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Theme))
        {
            Theme = NormalizeTheme(settings.Theme);
        }
        if (!string.IsNullOrWhiteSpace(settings.Language))
        {
            Language = string.Equals(settings.Language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
        }
        if (!string.IsNullOrWhiteSpace(settings.ThemeAccentColor))
        {
            ThemeAccentColor = NormalizeThemeAccentColor(settings.ThemeAccentColor);
        }
        ApplyThemeAccentSlots(settings.ThemeAccentSlots);
        ApplyParallelActivityWhitelistProcesses(settings.ParallelActivityWhitelistProcesses);
        _themeAccentRecentColors.Clear();
        _themeAccentRecentColors.AddRange(NormalizeThemeAccentRecentColors(settings.ThemeAccentRecentColors, ThemeAccentColor));
        if (settings.IdleTimeoutMinutes is { } idleTimeoutMinutes)
        {
            IdleTimeoutMinutes = NormalizeIdleTimeoutMinutes(idleTimeoutMinutes);
        }
        if (settings.CompactWindowOpacity is { } compactWindowOpacity)
        {
            CompactWindowOpacity = NormalizeCompactWindowOpacity(compactWindowOpacity);
        }
        if (settings.ManualIdleShortcutText is not null)
        {
            ManualIdleShortcutText = settings.ManualIdleShortcutText.Trim();
        }
        if (!string.IsNullOrWhiteSpace(settings.SubjectDeleteBehavior))
        {
            SubjectDeleteBehavior = NormalizeSubjectDeleteBehavior(settings.SubjectDeleteBehavior);
        }
        ReplaceManualSubjectState(settings.ManualSubjects, settings.ManualSubjectScopes);
        _subjectKeywordRules.Clear();
        foreach (var pair in settings.SubjectKeywordRules ?? new Dictionary<string, List<string>>())
        {
            var keywords = pair.Value
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (keywords.Count > 0)
            {
                _subjectKeywordRules[pair.Key] = keywords;
            }
        }
        if (settings.SubjectDefinitions is { Count: > 0 })
        {
            _subjectDefinitions.Clear();
            foreach (var definition in settings.SubjectDefinitions.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
            {
                _subjectDefinitions.Add(definition.Normalize());
            }
        }
        else if (_subjectDefinitions.Count == 0)
        {
            TryRecoverSubjectDefinitionsFromLatestBackup();
        }
    }
    private UsageTrackerSettings CreateSettingsSnapshot(bool preserveExistingShortcut = false)
    {
        if (_subjectDefinitions.Count == 0)
        {
            ReloadSubjectDefinitionsFromSettingsFile();
        }

        string shortcutText = ManualIdleShortcutText;
        int idleTimeoutMinutes = IdleTimeoutMinutes;
        Dictionary<string, List<string>>? existingSubjectKeywordRules = null;
        if (File.Exists(_settingsFilePath))
        {
            try
            {
                using var stream = File.OpenRead(_settingsFilePath);
                var existing = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings);
                if (preserveExistingShortcut && existing?.ManualIdleShortcutText is not null)
                {
                    shortcutText = existing.ManualIdleShortcutText.Trim();
                }
                if (existing?.IdleTimeoutMinutes is { } existingIdleTimeoutMinutes)
                {
                    idleTimeoutMinutes = NormalizeIdleTimeoutMinutes(existingIdleTimeoutMinutes);
                }
                if (existing?.SubjectKeywordRules is { Count: > 0 })
                {
                    existingSubjectKeywordRules = NormalizeSubjectKeywordRules(existing.SubjectKeywordRules);
                }
            }
            catch (Exception ex)
            {
                NativeLogger.LogStartupException("UsageTrackerService.CreateSettingsSnapshot.ReadExistingSettings", ex);
            }
        }

        return new UsageTrackerSettings
        {
            ManualSubjects = new Dictionary<string, string>(_manualSubjects, StringComparer.OrdinalIgnoreCase),
            ManualSubjectScopes = SnapshotManualSubjectScopes(),
            SubjectKeywordRules = existingSubjectKeywordRules ?? SnapshotSubjectKeywordRules(),
            SubjectDefinitions = _subjectDefinitions.Select(x => x.Clone()).ToList(),
            SubjectOptions = null,
            Theme = Theme,
            Language = Language,
            ThemeAccentColor = ThemeAccentColor,
            ThemeAccentRecentColors = _themeAccentRecentColors.ToList(),
            ThemeAccentSlots = _themeAccentSlots.ToList(),
            ParallelActivityWhitelistProcesses = _parallelActivityWhitelistProcesses.ToList(),
            IdleTimeoutMinutes = idleTimeoutMinutes,
            CompactWindowOpacity = CompactWindowOpacity,
            ManualIdleShortcutText = shortcutText,
            SubjectDeleteBehavior = SubjectDeleteBehavior.ToString()
        };
    }
    private UsageTrackerState CreateUsageDataSnapshot()
    {
        var recordsById = _repository.GetSessionsInRange(DateTime.MinValue, DateTime.MaxValue)
            .ToDictionary(record => record.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var record in _history)
        {
            record.EnsureId();
            recordsById[record.Id] = record.Clone();
        }
        _activeRecord?.EnsureId();
        var active = _activeRecord?.Clone();
        if (active is not null)
        {
            recordsById.Remove(active.Id);
        }
        return new UsageTrackerState
        {
            Active = active,
            History = recordsById.Values.OrderByDescending(x => x.StartTime).Select(x => x.Clone()).ToList(),
            ManualSubjects = new Dictionary<string, string>(_manualSubjects, StringComparer.OrdinalIgnoreCase),
            ManualSubjectScopes = SnapshotManualSubjectScopes(),
            SubjectOptions = null
        };
    }

    private UsageTrackerState CreateSettingsDataSnapshot()
    {
        if (_subjectDefinitions.Count == 0)
        {
            ReloadSubjectDefinitionsFromSettingsFile();
        }

        return new UsageTrackerState
        {
            ManualSubjects = new Dictionary<string, string>(_manualSubjects, StringComparer.OrdinalIgnoreCase),
            ManualSubjectScopes = SnapshotManualSubjectScopes(),
            SubjectKeywordRules = _subjectKeywordRules.ToDictionary(x => x.Key, x => x.Value.ToList(), StringComparer.OrdinalIgnoreCase),
            SubjectDefinitions = _subjectDefinitions.Select(x => x.Clone()).ToList(),
            SubjectOptions = null,
            Theme = Theme,
            ThemeAccentColor = ThemeAccentColor,
            ThemeAccentRecentColors = _themeAccentRecentColors.ToList(),
            ThemeAccentSlots = _themeAccentSlots.ToList(),
            ParallelActivityWhitelistProcesses = _parallelActivityWhitelistProcesses.ToList(),
            IdleTimeoutMinutes = IdleTimeoutMinutes,
            CompactWindowOpacity = CompactWindowOpacity,
            ManualIdleShortcutText = ManualIdleShortcutText,
            SubjectDeleteBehavior = SubjectDeleteBehavior.ToString()
        };
    }

    private UsageTrackerState CreateStateSnapshot()
    {
        foreach (var record in _history)
        {
            record.EnsureId();
        }
        _activeRecord?.EnsureId();
        return new UsageTrackerState
        {
            Active = _activeRecord?.Clone(),
            History = _history.OrderByDescending(x => x.StartTime).Select(x => x.Clone()).ToList(),
            ManualSubjects = new Dictionary<string, string>(_manualSubjects, StringComparer.OrdinalIgnoreCase),
            ManualSubjectScopes = SnapshotManualSubjectScopes(),
            SubjectKeywordRules = _subjectKeywordRules.ToDictionary(x => x.Key, x => x.Value.ToList(), StringComparer.OrdinalIgnoreCase),
            SubjectDefinitions = _subjectDefinitions.Select(x => x.Clone()).ToList(),
            SubjectOptions = null,
            Theme = Theme,
            ThemeAccentColor = ThemeAccentColor,
            ThemeAccentRecentColors = _themeAccentRecentColors.ToList(),
            ThemeAccentSlots = _themeAccentSlots.ToList(),
            ParallelActivityWhitelistProcesses = _parallelActivityWhitelistProcesses.ToList(),
            IdleTimeoutMinutes = IdleTimeoutMinutes,
            CompactWindowOpacity = CompactWindowOpacity,
            ManualIdleShortcutText = ManualIdleShortcutText,
            SubjectDeleteBehavior = SubjectDeleteBehavior.ToString()
        };
    }
    private void MarkLoadedHistoryDirty()
    {
        lock (_saveLock)
        {
            foreach (var record in _history)
            {
                record.EnsureId();
                _dirtyRecordIds.Add(record.Id);
                _dirtyRecords[record.Id] = record;
            }
        }
    }
    private void SaveState()
    {
        MarkLoadedHistoryDirty();
        lock (_saveLock)
        {
            _settingsDirty = true;
            _activeSessionDirty = true;
            _fullSyncNeeded = false;
        }
        QueueIncrementalSave();
        SaveSettingsImmediately();
    }
    private void SaveSettingsImmediately()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            // 写回前先对齐共享配置，避免用旧内存快照把其他实例的新规则覆盖掉
            TrySyncSharedRulesFromDisk();
            var settings = CreateSettingsSnapshot(preserveExistingShortcut: true);
            WriteSettingsAtomically(_settingsFilePath, settings);
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.SaveSettingsImmediately", ex);
            throw;
        }
    }
    private void SaveManualIdleShortcutImmediately()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            UsageTrackerSettings settings;
            if (File.Exists(_settingsFilePath))
            {
                using var stream = File.OpenRead(_settingsFilePath);
                settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings) ?? new UsageTrackerSettings();
            }
            else
            {
                settings = new UsageTrackerSettings();
            }

            settings.ManualIdleShortcutText = ManualIdleShortcutText;
            WriteSettingsAtomically(_settingsFilePath, settings);

            using var verify = File.OpenRead(_settingsFilePath);
            var saved = JsonSerializer.Deserialize(verify, UsageTrackerJsonContext.Default.UsageTrackerSettings);
            var savedShortcut = saved?.ManualIdleShortcutText?.Trim() ?? string.Empty;
            if (!string.Equals(savedShortcut, ManualIdleShortcutText, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"ManualIdleShortcutText write verification failed. expected='{ManualIdleShortcutText}', actual='{savedShortcut}'");
            }
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.SaveManualIdleShortcutImmediately", ex);
            throw;
        }
    }

    private void SaveIdleTimeoutImmediately()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            UsageTrackerSettings settings;
            if (File.Exists(_settingsFilePath))
            {
                using var stream = File.OpenRead(_settingsFilePath);
                settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings) ?? new UsageTrackerSettings();
            }
            else
            {
                settings = new UsageTrackerSettings();
            }

            settings.IdleTimeoutMinutes = IdleTimeoutMinutes;
            WriteSettingsAtomically(_settingsFilePath, settings);

            using var verify = File.OpenRead(_settingsFilePath);
            var saved = JsonSerializer.Deserialize(verify, UsageTrackerJsonContext.Default.UsageTrackerSettings);
            var savedMinutes = saved?.IdleTimeoutMinutes ?? DefaultIdleTimeoutMinutes;
            if (savedMinutes != IdleTimeoutMinutes)
            {
                throw new InvalidOperationException($"IdleTimeoutMinutes write verification failed. expected='{IdleTimeoutMinutes}', actual='{savedMinutes}'");
            }
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.SaveIdleTimeoutImmediately", ex);
            throw;
        }
    }
    private void SaveCompactWindowOpacityImmediately()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            UsageTrackerSettings settings;
            if (File.Exists(_settingsFilePath))
            {
                using var stream = File.OpenRead(_settingsFilePath);
                settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings) ?? new UsageTrackerSettings();
            }
            else
            {
                settings = new UsageTrackerSettings();
            }

            settings.CompactWindowOpacity = CompactWindowOpacity;
            WriteSettingsAtomically(_settingsFilePath, settings);
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.SaveCompactWindowOpacityImmediately", ex);
            throw;
        }
    }
    private static Dictionary<string, List<string>> NormalizeSubjectKeywordRules(Dictionary<string, List<string>>? rules)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in rules ?? new Dictionary<string, List<string>>())
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                continue;
            }

            var keywords = pair.Value
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (keywords.Count > 0)
            {
                result[pair.Key.Trim()] = keywords;
            }
        }

        return result;
    }

    private Dictionary<string, List<string>> SnapshotSubjectKeywordRules()
    {
        return NormalizeSubjectKeywordRules(_subjectKeywordRules.ToDictionary(x => x.Key, x => x.Value.ToList(), StringComparer.OrdinalIgnoreCase));
    }

    private void SaveSubjectKeywordRulesImmediately()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            UsageTrackerSettings settings;
            if (File.Exists(_settingsFilePath))
            {
                using var stream = File.OpenRead(_settingsFilePath);
                settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings) ?? new UsageTrackerSettings();
            }
            else
            {
                settings = CreateSettingsSnapshot(preserveExistingShortcut: true);
            }

            settings.SubjectKeywordRules = SnapshotSubjectKeywordRules();
            WriteSettingsAtomically(_settingsFilePath, settings);

            using var verify = File.OpenRead(_settingsFilePath);
            var saved = JsonSerializer.Deserialize(verify, UsageTrackerJsonContext.Default.UsageTrackerSettings);
            var savedRules = NormalizeSubjectKeywordRules(saved?.SubjectKeywordRules);
            foreach (var pair in SnapshotSubjectKeywordRules())
            {
                if (!savedRules.TryGetValue(pair.Key, out var savedKeywords)
                    || !pair.Value.All(keyword => savedKeywords.Contains(keyword, StringComparer.OrdinalIgnoreCase)))
                {
                    throw new IOException($"关键词规则保存校验失败：{pair.Key}");
                }
            }

            NativeLogger.LogStartupMessage("SubjectKeywordRules.Save", $"saved {_subjectKeywordRules.Count} subject keyword rule group(s) to settings.json");
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.SaveSubjectKeywordRulesImmediately", ex);
            throw;
        }
    }

    private void WriteSettingsAtomically(string filePath, UsageTrackerSettings settings)
    {
        var tempPath = filePath + ".tmp";
        using (var stream = File.Create(tempPath))
        {
            System.Text.Json.JsonSerializer.Serialize(stream, settings, UsageTrackerJsonContext.Default.UsageTrackerSettings);
            stream.Flush();
        }
        File.Move(tempPath, filePath, overwrite: true);
        lock (_settingsSyncLock)
        {
            // 记录自己刚写入的内容，热重载时据此忽略自身写入，避免回环
            _lastWrittenRulesSignature = BuildRulesSignature(settings);
        }
    }

    // ── 共享配置热重载（多实例共用 settings.json） ──

    private void StartSettingsWatcher()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            _settingsReloadTimer ??= new System.Threading.Timer(_ => RunSerialized(SettingsReloadTimer_Tick), null, Timeout.Infinite, Timeout.Infinite);

            _settingsWatcher?.Dispose();
            _settingsWatcher = new FileSystemWatcher(_dataDirectory, SettingsFileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                IncludeSubdirectories = false
            };
            _settingsWatcher.Changed += SettingsWatcher_OnChanged;
            _settingsWatcher.Created += SettingsWatcher_OnChanged;
            _settingsWatcher.Renamed += SettingsWatcher_OnChanged;
            _settingsWatcher.EnableRaisingEvents = true;
            NativeLogger.LogStartupMessage("SettingsWatcher", $"watching {_settingsFilePath}");
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.StartSettingsWatcher", ex);
        }
    }
    private void SettingsWatcher_OnChanged(object sender, FileSystemEventArgs e)
    {
        _settingsReloadRequestedAtUtc = DateTime.UtcNow;
        _settingsReloadTimer?.Change(TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
    }
    private void SettingsReloadTimer_Tick()
    {
        if (DateTime.UtcNow - _settingsReloadRequestedAtUtc < TimeSpan.FromMilliseconds(250))
        {
            _settingsReloadTimer?.Change(TimeSpan.FromMilliseconds(300), Timeout.InfiniteTimeSpan);
            return;
        }
        try
        {
            if (TrySyncSharedRulesFromDisk())
            {
                RefreshTodayUnmanualSnapshots();
                RaiseChanged(null, ActiveSession);
                NativeLogger.LogStartupMessage("SettingsWatcher", "shared rules reloaded from settings.json");
            }
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.SettingsReloadTimer_Tick", ex);
        }
    }
    /// <summary>
    /// settings.json 是共享配置的唯一真源：当文件被其他实例修改时，
    /// 用文件内容覆盖本进程内存中的规则，保证多实例一致。
    /// 只同步分类相关配置（关键词规则 / 手动科目映射 / 分类定义），
    /// 主题、语言等外观设置仍各实例保留。
    /// </summary>
    private bool TrySyncSharedRulesFromDisk()
    {
        if (!File.Exists(_settingsFilePath))
        {
            return false;
        }
        UsageTrackerSettings? settings;
        try
        {
            using var stream = new FileStream(_settingsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            settings = JsonSerializer.Deserialize(stream, UsageTrackerJsonContext.Default.UsageTrackerSettings);
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.TrySyncSharedRulesFromDisk", ex);
            return false;
        }
        if (settings is null)
        {
            return false;
        }

        var incomingSignature = BuildRulesSignature(settings);
        string currentSignature;
        lock (_settingsSyncLock)
        {
            currentSignature = BuildRulesSignature(CreateRulesSignatureSource());
            if (string.Equals(incomingSignature, _lastWrittenRulesSignature, StringComparison.Ordinal)
                || string.Equals(incomingSignature, currentSignature, StringComparison.Ordinal))
            {
                return false;
            }
        }

        _subjectKeywordRules.Clear();
        foreach (var pair in NormalizeSubjectKeywordRules(settings.SubjectKeywordRules))
        {
            _subjectKeywordRules[pair.Key] = pair.Value;
        }

        ReplaceManualSubjectState(settings.ManualSubjects, settings.ManualSubjectScopes);

        if (settings.SubjectDefinitions is { Count: > 0 })
        {
            _subjectDefinitions.Clear();
            foreach (var definition in settings.SubjectDefinitions.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
            {
                _subjectDefinitions.Add(definition.Normalize());
            }
        }

        RemoveInvalidKeywordRules();
        lock (_settingsSyncLock)
        {
            _lastWrittenRulesSignature = incomingSignature;
        }
        return true;
    }
    private UsageTrackerSettings CreateRulesSignatureSource()
    {
        return new UsageTrackerSettings
        {
            SubjectKeywordRules = SnapshotSubjectKeywordRules(),
            ManualSubjects = new Dictionary<string, string>(_manualSubjects, StringComparer.OrdinalIgnoreCase),
            ManualSubjectScopes = SnapshotManualSubjectScopes(),
            SubjectDefinitions = _subjectDefinitions.ToList()
        };
    }
    private static string BuildRulesSignature(UsageTrackerSettings settings)
    {
        var rules = NormalizeSubjectKeywordRules(settings.SubjectKeywordRules)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key + "=>" + string.Join("|", x.Value.OrderBy(k => k, StringComparer.Ordinal)));
        var manual = (settings.ManualSubjects ?? new Dictionary<string, string>())
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key + "=>" + x.Value);
        IEnumerable<string> definitions = (settings.SubjectDefinitions ?? new List<SubjectDefinition>())
            .Select(x => x.Name)
            .OrderBy(x => x, StringComparer.Ordinal);
        // 时间线也要进签名：flat 当前值不变但历史节点变化时，外部 settings 变更不能被误判为重复写入。
        var scopes = (settings.ManualSubjectScopes ?? new Dictionary<string, List<ManualSubjectScope>>())
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key + "=>" + string.Join("|", (x.Value ?? [])
                .OrderBy(s => s.EffectiveFrom)
                .Select(s => s.EffectiveFrom.ToString("O") + "=" + (s.Subject ?? string.Empty))));
        definitions = definitions.Concat(scopes);
        return string.Join("", rules) + "" + string.Join("", manual) + "" + string.Join("", definitions);
    }
    private void SaveStateImmediately()
    {
        MarkLoadedHistoryDirty();
        lock (_saveLock)
        {
            _settingsDirty = true;
            _activeSessionDirty = true;
            _fullSyncNeeded = false;
        }
        QueueIncrementalSave();
    }
    private void SaveSessionIncremental(UsageSessionRecord record)
    {
        record.EnsureId();
        lock (_saveLock)
        {
            _dirtyRecordIds.Add(record.Id);
            _dirtyRecords[record.Id] = record;
            _activeSessionDirty = true;
        }
        QueueIncrementalSave();
    }
    private void SaveActiveSessionIncremental()
    {
        lock (_saveLock)
        {
            _activeSessionDirty = true;
        }
        QueueIncrementalSave();
    }
    private void SaveDeleteIncremental(UsageSessionRecord record)
    {
        record.EnsureId();
        lock (_saveLock)
        {
            _deletedRecordIds.Add(record.Id);
            _activeSessionDirty = true;
        }
        QueueIncrementalSave();
    }
    private void MarkRecordDirty(UsageSessionRecord record)
    {
        record.EnsureId();
        lock (_saveLock)
        {
            _dirtyRecordIds.Add(record.Id);
            _dirtyRecords[record.Id] = record;
        }
    }
    private void TrimHistory()
    {
        lock (_saveLock)
        {
            while (_history.Count > MaxHistoryLength)
            {
                _history.RemoveAt(0);
            }
        }
    }
    private void MarkActiveSessionDirty()
    {
        lock (_saveLock)
        {
            _activeSessionDirty = true;
        }
    }
    private void MarkRecordDeleted(string recordId)
    {
        lock (_saveLock)
        {
            _deletedRecordIds.Add(recordId);
        }
    }
    private void QueueIncrementalSave()
    {
        var request = BuildSaveRequest();
        lock (_saveLock)
        {
            _pendingSaveRequest = request;
            if (_saveWorkerRunning)
            {
                return;
            }
            _saveWorkerRunning = true;
            _saveIdleEvent.Reset();
        }
        _ = Task.Run(ProcessSaveQueue);
        TrimHistory();
    }
    private IncrementalSaveRequest BuildSaveRequest()
    {
        lock (_saveLock)
        {
            var dirtyRecords = new List<UsageSessionRecord>();
            foreach (var id in _dirtyRecordIds)
            {
                if (_dirtyRecords.TryGetValue(id, out var record))
                {
                    dirtyRecords.Add(record.Clone());
                }
                else
                {
                    // Fallback: try to find in _history buffer
                    var recordFromHistory = _history.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
                    if (recordFromHistory is not null)
                    {
                        dirtyRecords.Add(recordFromHistory.Clone());
                        _dirtyRecords[id] = recordFromHistory;
                    }
                }
            }
            var request = new IncrementalSaveRequest
            {
                DirtyRecords = dirtyRecords,
                DeletedIds = _deletedRecordIds.ToHashSet(),
                DirtyRecordIds = _dirtyRecordIds.ToList(),
                ActiveRecord = _activeSessionDirty ? _activeRecord?.Clone() : null,
                UpdateActiveSession = _activeSessionDirty,
                Settings = _settingsDirty ? CreateSettingsSnapshot() : null,
                FullSync = false
            };
            if (_fullSyncNeeded)
            {
                // 分阶段加载架构下，_history 只代表当前已加载片段，不再允许据此执行全量同步。
                _fullSyncNeeded = false;
            }
            return request;
        }
    }
    private void QueueStateForSave(UsageTrackerState state)
    {
        // Legacy compatibility: mark full sync needed
        lock (_saveLock)
        {
            _fullSyncNeeded = true;
            _activeSessionDirty = true;
            _settingsDirty = true;
        }
        QueueIncrementalSave();
    }
    private void ProcessSaveQueue()
    {
        IncrementalSaveRequest? request;
        lock (_saveLock)
        {
            request = _pendingSaveRequest;
            _pendingSaveRequest = null;
        }
        if (request is null)
        {
            lock (_saveLock)
            {
                _saveWorkerRunning = false;
                _saveIdleEvent.Set();
            }
            return;
        }
        try
        {
            WriteIncrementalToDatabase(request);
            // 保存成功，只清除本批次已写入的记录（差集清除，避免丢失写库期间新产生的记录）
            lock (_saveLock)
            {
                // 只移除本批次已写入的记录 ID
                _dirtyRecordIds.ExceptWith(request.DirtyRecordIds);
                // 只移除本批次已删除的记录 ID
                _deletedRecordIds.ExceptWith(request.DeletedIds);
                // 只移除本批次已写入的记录（字典）
                foreach (var id in request.DirtyRecordIds)
                {
                    _dirtyRecords.Remove(id);
                }
                // 只在请求要求更新时才清除标志
                if (request.UpdateActiveSession)
                {
                    _activeSessionDirty = false;
                }
                if (request.Settings is not null)
                {
                    _settingsDirty = false;
                }
                _fullSyncNeeded = false;
            }
        }
        catch
        {
            // 保存失败，保留请求以便下次重试
            lock (_saveLock)
            {
                _pendingSaveRequest = request;
            }
        }
        finally
        {
            lock (_saveLock)
            {
                _saveWorkerRunning = false;
                _saveIdleEvent.Set();
            }
        }
    }
    private void WriteIncrementalToDatabase(IncrementalSaveRequest request)
    {
        _repository.WriteIncrementalToDatabase(request);
    }
    private void MergeManualSubjects(
        Dictionary<string, string>? incoming,
        Dictionary<string, List<ManualSubjectScope>>? incomingScopes = null)
    {
        // 先合并新格式时间线（TryAdd 语义：本机已有同 key 的时间线以本机为准）
        if (incomingScopes is not null)
        {
            foreach (var pair in incomingScopes)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || _manualSubjectScopes.ContainsKey(pair.Key))
                {
                    continue;
                }
                var timeline = NormalizeScopeTimeline(pair.Value);
                if (timeline.Count > 0)
                {
                    _manualSubjectScopes[pair.Key] = timeline;
                }
            }
        }

        if (incoming is not null)
        {
            // 旧版 flat 只补时间线缺失的 key，按“有史以来生效”迁移
            foreach (var pair in incoming.Where(x => !string.IsNullOrWhiteSpace(x.Key) && !string.IsNullOrWhiteSpace(x.Value)))
            {
                if (_manualSubjectScopes.ContainsKey(pair.Key))
                {
                    continue;
                }
                var normalized = NormalizeManualValue(pair.Value);
                if (normalized is not null)
                {
                    _manualSubjectScopes[pair.Key] = [new ManualSubjectScope(DateTime.MinValue, normalized)];
                }
            }
        }

        RebuildFlatManualSubjects();
    }
    private void MergeSubjectKeywordRules(Dictionary<string, List<string>>? incoming)
    {
        if (incoming is null)
        {
            return;
        }
        foreach (var pair in incoming.Where(x => !string.IsNullOrWhiteSpace(x.Key)))
        {
            if (!_subjectKeywordRules.TryGetValue(pair.Key, out var keywords))
            {
                keywords = new List<string>();
                _subjectKeywordRules[pair.Key] = keywords;
            }
            foreach (var keyword in pair.Value.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()))
            {
                if (!keywords.Contains(keyword, StringComparer.OrdinalIgnoreCase))
                {
                    keywords.Add(keyword);
                }
            }
        }
    }
    private void MergeSubjectDefinitions(List<SubjectDefinition>? incomingDefinitions, List<string>? incomingOptions)
    {
        if (incomingDefinitions is not { Count: > 0 })
        {
            return;
        }

        foreach (var definition in incomingDefinitions.Where(x => !string.IsNullOrWhiteSpace(x.Name)).Select(x => x.Normalize()))
        {
            MergeSubjectDefinition(definition);
        }
    }
    private void MergeSubjectDefinition(SubjectDefinition incoming)
    {
        var existing = FindSubject(incoming.Name);
        if (existing is null)
        {
            _subjectDefinitions.Add(incoming.Clone());
            return;
        }
        foreach (var incomingParent in incoming.Parents)
        {
            var existingParent = existing.Parents.FirstOrDefault(x => string.Equals(x.Name, incomingParent.Name, StringComparison.OrdinalIgnoreCase));
            if (existingParent is null)
            {
                existing.Parents.Add(incomingParent.Clone());
                continue;
            }
            foreach (var child in incomingParent.Children)
            {
                if (!existingParent.Children.Contains(child, StringComparer.OrdinalIgnoreCase))
                {
                    existingParent.Children.Add(child);
                }
            }
        }
    }
    private void RaiseChanged(UsageSession? closedSession, UsageSession? activeSession)
    {
        SessionChanged?.Invoke(this, new SessionChangedEventArgs(closedSession, activeSession));
    }
    private string? ResolveSubjectForNewSession(UsageSessionRecord record)
    {
        return ClassificationResolver.Resolve(
            record.ProcessName,
            record.WindowTitle,
            _subjectDefinitions,
            _subjectKeywordRules,
            _manualSubjects,
            storedSubject: null);
    }
    private string? MatchSubjectByKeyword(string processName, string windowTitle)
    {
        return SearchExpressionMatcher.ResolveSubjectByKeywordRules(_subjectDefinitions, _subjectKeywordRules, processName, windowTitle);
    }
    private void RemoveInvalidKeywordRules()
    {
        var validSubjects = _subjectDefinitions
            .SelectMany(x => x.GetAllSubjectNames())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var subject in _subjectKeywordRules.Keys.Where(x => !validSubjects.Contains(x)).ToList())
        {
            _subjectKeywordRules.Remove(subject);
        }
    }
    private bool SubjectExists(string subject)
    {
        return _subjectDefinitions.Any(x => x.GetAllSubjectNames().Contains(subject, StringComparer.OrdinalIgnoreCase));
    }
    private SubjectDefinition? FindSubject(string subject)
    {
        return _subjectDefinitions.FirstOrDefault(x => string.Equals(x.Name, subject, StringComparison.OrdinalIgnoreCase));
    }
    private SubjectParentDefinition? FindParentSubject(string majorSubject, string parentSubject)
    {
        return FindSubject(majorSubject)?.Parents.FirstOrDefault(x => string.Equals(x.Name, parentSubject, StringComparison.OrdinalIgnoreCase));
    }
    private HashSet<string> CollectSubjectsToDelete(HashSet<string> requested)
    {
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in _subjectDefinitions)
        {
            if (requested.Contains(definition.Name))
            {
                foreach (var name in definition.GetAllSubjectNames()) removed.Add(name);
                continue;
            }
            foreach (var parent in definition.Parents)
            {
                if (requested.Contains(parent.Name))
                {
                    foreach (var name in parent.GetAllSubjectNames()) removed.Add(name);
                }
                else
                {
                    foreach (var child in parent.Children.Where(requested.Contains)) removed.Add(child);
                }
            }
            foreach (var child in definition.Children.Where(requested.Contains)) removed.Add(child);
        }
        removed.IntersectWith(_subjectDefinitions.SelectMany(x => x.GetAllSubjectNames()).Concat(requested));
        return removed;
    }

    private List<UsageSessionRecord> GetAllRecordsForSubjectDelete(bool includeParallelActivities = true)
    {
        var records = _repository.GetSessionsInRange(DateTime.MinValue, DateTime.MaxValue, includeParallelActivities)
            .ToDictionary(record => record.Id, StringComparer.OrdinalIgnoreCase);
        lock (_historyLock)
        {
            foreach (var record in _history)
            {
                record.EnsureId();
                records[record.Id] = record;
            }
        }
        if (_activeRecord is not null)
        {
            _activeRecord.EnsureId();
            records[_activeRecord.Id] = _activeRecord;
        }
        return records.Values.ToList();
    }

    private bool RecordMatchesDeletedSubjects(UsageSessionRecord record, HashSet<string> removed, bool includeRuleReclassification)
    {
        var label = SnapshotLabel(record.ManualSubject) ?? record.ManualSubject;
        if (label is not null && removed.Contains(label)) return true;
        if (!includeRuleReclassification) return false;
        var matched = MatchSubjectByKeyword(record.ProcessName, record.WindowTitle);
        return matched is not null && removed.Contains(matched);
    }

    private static string? SnapshotLabel(string? value)
        => ClassificationResolver.TryGetSubjectSnapshot(value, out var label) ? label : null;

    private bool ValidateSubjectDeleteTarget(HashSet<string> removed, SubjectDeleteBehavior behavior, string? targetSubject)
    {
        if (behavior != SubjectDeleteBehavior.MoveToCategory) return true;
        var target = targetSubject?.Trim();
        return !string.IsNullOrWhiteSpace(target)
            && !removed.Contains(target)
            && SubjectExists(target);
    }

    private string? GetPromotionTarget(string subject, HashSet<string> removed)
    {
        foreach (var definition in _subjectDefinitions)
        {
            if (string.Equals(definition.Name, subject, StringComparison.OrdinalIgnoreCase)) return null;
            var parent = definition.Parents.FirstOrDefault(item =>
                string.Equals(item.Name, subject, StringComparison.OrdinalIgnoreCase)
                || item.Children.Contains(subject, StringComparer.OrdinalIgnoreCase));
            if (parent is null) continue;
            if (!removed.Contains(parent.Name)) return parent.Name;
            return removed.Contains(definition.Name) ? null : definition.Name;
        }
        return null;
    }

    private string? ResolveReplacementSubject(UsageSessionRecord record, SubjectDeleteBehavior behavior, string? targetSubject, string? promoteTarget)
        => behavior switch
        {
            SubjectDeleteBehavior.PromoteToParent => promoteTarget,
            SubjectDeleteBehavior.MoveToCategory => targetSubject?.Trim(),
            SubjectDeleteBehavior.Clear => null,
            _ => MatchSubjectByKeyword(record.ProcessName, record.WindowTitle)
        };

    private void ApplyHistoricalDeleteStrategy(HashSet<string> removed, SubjectDeleteBehavior behavior, string? targetSubject)
    {
        var allRecords = GetAllRecordsForSubjectDelete();
        foreach (var record in allRecords)
        {
            var storedLabel = SnapshotLabel(record.ManualSubject) ?? record.ManualSubject;
            var historical = storedLabel is not null && removed.Contains(storedLabel);
            if (!historical)
            {
                var matched = MatchSubjectByKeyword(record.ProcessName, record.WindowTitle);
                historical = matched is not null && removed.Contains(matched);
            }
            if (!historical) continue;
            record.ManualSubject = ResolveReplacementSubject(record, behavior, targetSubject, GetPromotionTarget(storedLabel ?? string.Empty, removed));
            MarkSubjectDeleteRecordDirty(record);
        }
    }

    private void MarkSubjectDeleteRecordDirty(UsageSessionRecord record)
    {
        record.EnsureId();
        lock (_saveLock)
        {
            _dirtyRecordIds.Add(record.Id);
            _dirtyRecords[record.Id] = record;
        }
    }

    private void ReclassifyRemovedSubjects(IEnumerable<string> subjectNames, string? promotedSubject)
    {
        var subjectSet = new HashSet<string>(subjectNames.Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);
        if (subjectSet.Count == 0)
        {
            return;
        }
        // 当前生效分类属于被删分类的整条手动时间线作废（与历史上的 flat 删除语义一致），
        // 时间线作废后这些 key 的历史/当日记录全部回落到关键词或提升分类。
        RemoveManualScopesForCurrentSubjects(subjectSet);
        foreach (var record in _history.Where(record => subjectSet.Contains(record.ManualSubject ?? string.Empty)))
        {
            record.ManualSubject = promotedSubject ?? MatchSubjectByKeyword(record.ProcessName, record.WindowTitle);
        }
        if (_activeRecord is not null && subjectSet.Contains(_activeRecord.ManualSubject ?? string.Empty))
        {
            _activeRecord.ManualSubject = promotedSubject ?? MatchSubjectByKeyword(_activeRecord.ProcessName, _activeRecord.WindowTitle);
        }
    }
    private void RenameSubjectReferences(string oldSubject, string newSubject)
    {
        if (_subjectKeywordRules.Remove(oldSubject, out var keywords))
        {
            if (!_subjectKeywordRules.TryGetValue(newSubject, out var targetKeywords))
            {
                _subjectKeywordRules[newSubject] = keywords;
            }
            else
            {
                foreach (var keyword in keywords.Where(x => !targetKeywords.Contains(x, StringComparer.OrdinalIgnoreCase)))
                {
                    targetKeywords.Add(keyword);
                }
            }
        }
        foreach (var key in _manualSubjects.Where(x => string.Equals(x.Value, oldSubject, StringComparison.OrdinalIgnoreCase)).Select(x => x.Key).ToList())
        {
            _manualSubjects[key] = newSubject;
        }
        // 时间线内的历史节点引用旧分类名时一并改名，保证历史快照仍指向重命名后的分类。
        RenameManualScopes(oldSubject, newSubject);
        foreach (var record in _history.Where(x => string.Equals(x.ManualSubject, oldSubject, StringComparison.OrdinalIgnoreCase)))
        {
            record.ManualSubject = newSubject;
            MarkRecordDirty(record);
        }
        if (_activeRecord is not null && string.Equals(_activeRecord.ManualSubject, oldSubject, StringComparison.OrdinalIgnoreCase))
        {
            _activeRecord.ManualSubject = newSubject;
            MarkActiveSessionDirty();
        }
        var dbRecords = _repository.GetRecordsByManualSubject(oldSubject);
        foreach (var record in dbRecords)
        {
            record.ManualSubject = newSubject;
            MarkRecordDirty(record);
        }
    }

    private void ClearManualAssignments(IEnumerable<string> subjectNames)
    {
        var subjectSet = new HashSet<string>(subjectNames.Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);
        if (subjectSet.Count == 0)
        {
            return;
        }
        RemoveManualScopesForCurrentSubjects(subjectSet);
        if (_activeRecord is not null && _activeRecord.ManualSubject is not null && subjectSet.Contains(_activeRecord.ManualSubject))
        {
            _activeRecord.ManualSubject = null;
        }
    }
    private static string BuildClassificationKey(string processName, string windowTitle)
    {
        return $"{processName}|{windowTitle}";
    }
    private static bool SessionMatches(UsageSessionRecord record, string processName, string windowTitle)
    {
        return record.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase)
            && record.WindowTitle.Equals(windowTitle, StringComparison.Ordinal);
    }
    private static string BuildSessionKey(UsageSessionRecord record)
    {
        return BuildSessionKey(record.ProcessName, record.WindowTitle, record.StartTime);
    }
    private static string BuildSessionKey(string processName, string windowTitle, DateTime startTime)
    {
        return $"{processName}|{windowTitle}|{startTime:O}";
    }
    public string GetStartupTargetPath()
    {
        var executablePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
        {
            return executablePath;
        }
        return Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
    }
    public string GetStartupCommand()
    {
        return BuildStartupCommand();
    }
    private string BuildStartupCommand()
    {
        var executablePath = GetStartupTargetPath();
        return string.IsNullOrWhiteSpace(executablePath)
            ? string.Empty
            : $"\"{executablePath}\" {StartupCompactArgument}";
    }
    private UsageSession ToSession(UsageSessionRecord record)
    {
        return ToSession(record, ResolveSubjectForDisplay(record));
    }
    private string? ResolveSubjectForDisplay(UsageSessionRecord record)
    {
        // 手动分类按记录自身时间解析；自动分类始终按当前关键词重算，不回退到旧快照。
        return ResolveSubjectAtTime(
            record.ProcessName,
            record.WindowTitle,
            record.StartTime,
            record.ManualSubject);
    }
    private void RefreshTodayUnmanualSnapshots()
    {
        // 与展示使用同一解析器：保留记录所属时刻的手动分类，其余按当前关键词重算。
        // 包括“有分类 -> null”的变化，必须写回数据库以清除旧自动分类快照。
        foreach (var record in _history)
        {
            var subject = ResolveSubjectForDisplay(record);
            if (!string.Equals(record.ManualSubject, subject, StringComparison.Ordinal))
            {
                record.ManualSubject = subject;
                MarkRecordDirty(record);
            }
        }
        if (_activeRecord is not null)
        {
            var subject = ResolveSubjectForDisplay(_activeRecord);
            if (!string.Equals(_activeRecord.ManualSubject, subject, StringComparison.Ordinal))
            {
                _activeRecord.ManualSubject = subject;
                MarkActiveSessionDirty();
            }
        }
        QueueIncrementalSave();
    }
    private void ApplyDailySubjectSnapshots(DateTime now)
    {
        var snapshotDate = now.Date;
        if (_appliedSnapshotDates.Contains(snapshotDate))
        {
            return;
        }
        _appliedSnapshotDates.Add(snapshotDate);
        foreach (var record in _history.Where(record => record.StartTime.Date < snapshotDate && string.IsNullOrWhiteSpace(record.ManualSubject)))
        {
            // 跨日固化快照时按记录所属时刻解析，避免把“当日才生效”的新分类误写进更早的历史。
            record.ManualSubject = ResolveSubjectAtTime(record.ProcessName, record.WindowTitle, record.StartTime, null);
        }
    }
    private static UsageSession ToSession(UsageSessionRecord record, string? manualSubject)
    {
        return new UsageSession
        {
            Id = record.Id,
            ProcessName = record.ProcessName,
            WindowTitle = record.WindowTitle,
            StartTime = record.StartTime,
            EndTime = record.EndTime ?? record.StartTime,
            ManualSubject = manualSubject,
            ParallelActivities = record.ParallelActivities?.Select(x => x.Clone()).ToList() ?? []
        };
    }
    private UsageSession ToActiveSession(UsageSessionRecord record, DateTime now, string? manualSubject)
    {
        record.EnsureId();
        return new UsageSession
        {
            Id = record.Id,
            ProcessName = record.ProcessName,
            WindowTitle = record.WindowTitle,
            StartTime = record.StartTime,
            EndTime = now,
            ManualSubject = manualSubject,
            ParallelActivities = BuildSessionParallelSnapshots()
        };
    }
    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }
        _isDisposed = true;
        _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _pollTimer.Dispose();
        _settingsReloadTimer?.Dispose();
        if (_settingsWatcher is not null)
        {
            _settingsWatcher.EnableRaisingEvents = false;
            _settingsWatcher.Changed -= SettingsWatcher_OnChanged;
            _settingsWatcher.Created -= SettingsWatcher_OnChanged;
            _settingsWatcher.Renamed -= SettingsWatcher_OnChanged;
            _settingsWatcher.Dispose();
            _settingsWatcher = null;
        }
        SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
        SystemEvents.SessionSwitch -= SystemEvents_SessionSwitch;
        _idleClickTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _idleClickTimer.Dispose();
        _workGate.Dispose();
        CloseActiveSession(DateTime.Now);
        // 同步写入（关机路径下 Task.Run 可能来不及调度，直接写 DB）
        try
        {
            var request = BuildSaveRequest();
            _repository.WriteIncrementalToDatabase(request);
            NativeLogger.LogStartupMessage("UsageTrackerService.Dispose", "sync save completed");
        }
        catch (Exception ex)
        {
            NativeLogger.LogStartupException("UsageTrackerService.Dispose.SyncSave", ex);
            // 降级：走异步队列 + 等待
            SaveStateImmediately();
            _saveIdleEvent.Wait(TimeSpan.FromSeconds(5));
        }
        _saveIdleEvent.Dispose();
    }
    private void StartIdleClickDetection()
    {
        _wasMouseButtonDown = IsAnyMouseButtonDown();
        _idleLastCursorPos = TryGetCursorPos();
        _idleClickTimer.Change(TimeSpan.Zero, TimeSpan.FromMilliseconds(80));
    }
    private void IdleClickTimer_Tick()
    {
        if (_idleAwaitingClickStartedAt is null)
        {
            _idleClickTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _wasMouseButtonDown = IsAnyMouseButtonDown();
            return;
        }

        // 恢复条件1：真实鼠标点击 / 数位板笔尖按下（多数笔驱动会合成鼠标按键）。明确的点击立即恢复，
        // 不受手动空闲保护期限制。
        var isMouseButtonDown = IsAnyMouseButtonDown();
        if (isMouseButtonDown && !_wasMouseButtonDown)
        {
            ExitIdleAwaitingClick("mouse-button-press", "buttonDownEdge=true");
            _wasMouseButtonDown = isMouseButtonDown;
            return;
        }
        _wasMouseButtonDown = isMouseButtonDown;

        // 手动空闲可由键盘快捷键或小窗点击触发，命令自身的输入事件会在开头几秒内表现为"有活动"，
        // 忽略这段时间避免一进入空闲就立刻退出。
        if (_manualIdleStartedAt is { } manualIdleStartedAt
            && DateTime.Now - manualIdleStartedAt < TimeSpan.FromSeconds(3))
        {
            _idleLastCursorPos = TryGetCursorPos();
            return;
        }

        // 恢复条件2：键盘打字、鼠标滚轮、鼠标移动等任意系统输入。
        // GetLastInputInfo 跟踪整个会话的键盘与鼠标输入；空闲时长回落到 2 秒内说明用户已回来。
        // 自动空闲与手动空闲一视同仁——键盘操作就是明确的用户活动，不应要求必须点击鼠标。
        if (SystemActivityMonitor.TryGetIdleDuration(out var idleDuration) && idleDuration < TimeSpan.FromSeconds(2))
        {
            ExitIdleAwaitingClick(
                "keyboard-mouse-input",
                $"systemInputIdleMs={(long)idleDuration.TotalMilliseconds};resumeThresholdMs=2000");
            return;
        }

        // 恢复条件3：数位板书写/笔移动等指针活动。部分笔驱动走 WM_POINTER（Real-Time Stylus）通道，
        // 不更新 GetLastInputInfo，但会移动系统光标；位置显著变化即恢复。
        var currentCursor = TryGetCursorPos();
        if (currentCursor is { } currentPos && _idleLastCursorPos is { } lastCursorPos)
        {
            var dx = currentPos.X - lastCursorPos.X;
            var dy = currentPos.Y - lastCursorPos.Y;
            if (dx * dx + dy * dy >= CursorResumeDistanceSquared)
            {
                ExitIdleAwaitingClick(
                    "cursor-moved",
                    $"dx={dx};dy={dy};distanceSquared={dx * dx + dy * dy};thresholdSquared={CursorResumeDistanceSquared}");
                return;
            }
        }
        if (currentCursor is not null)
        {
            _idleLastCursorPos = currentCursor;
        }

        // 恢复条件4：媒体播放恢复（如空格恢复视频播放后前台进程重新出声）
        var foreground = ForegroundWindowTracker.GetCurrent();
        if (foreground is not null
            && MediaPlaybackMonitor.TryGetPlaybackSnapshot(foreground.ProcessId, out var playback)
            && playback.IsPreferredProcessPlaying)
        {
            ExitIdleAwaitingClick(
                "foreground-playback",
                $"preferredProcessPlaying=true;activeRenderProcesses={string.Join(",", playback.ActiveProcessNames)}",
                foreground);
            return;
        }
    }

    private void ExitIdleAwaitingClick(string reason, string? evidence = null, WindowSnapshot? foreground = null)
    {
        if (_idleAwaitingClickStartedAt is not { } idleStartedAt)
        {
            return;
        }

        var now = DateTime.Now;
        foreground ??= ForegroundWindowTracker.GetCurrent();
        var inputCheckSucceeded = SystemActivityMonitor.TryGetIdleDuration(out var inputIdleDuration);
        NativeLogger.LogStartupMessage("IdleTransition", JsonSerializer.Serialize(new
        {
            eventType = "exit",
            mode = _manualIdleRequested ? "manual" : "automatic",
            reason,
            idleStartedAt,
            detectedAt = now,
            idleDurationMs = (long)(now - idleStartedAt).TotalMilliseconds,
            foregroundProcess = foreground?.ProcessName,
            foregroundProcessId = foreground?.ProcessId,
            windowTitle = foreground?.WindowTitle,
            systemInputIdleMs = inputCheckSucceeded ? (long?)inputIdleDuration.TotalMilliseconds : null,
            evidence
        }));
        _manualIdleRequested = false;
        _manualIdleStartedAt = null;
        _idleAwaitingClickStartedAt = null;
        _idleClickTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }
    private static bool IsAnyMouseButtonDown()
    {
        return IsKeyDown(VkLButton)
            || IsKeyDown(VkRButton)
            || IsKeyDown(VkMButton)
            || IsKeyDown(VkXButton1)
            || IsKeyDown(VkXButton2);
    }
    private static bool IsKeyDown(int virtualKey)
    {
        return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int VkMButton = 0x04;
    private const int VkXButton1 = 0x05;
    private const int VkXButton2 = 0x06;
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    // 空闲恢复的光标位移阈值：80ms 轮询间隔内移动超过 6 像素即视为主动操作（书写/正常移动远大于此值，
    // 静止时的坐标抖动不会误触）。存平方值比较，避免开方。
    private const int CursorResumeDistanceSquared = 36;
    private static CursorPoint? TryGetCursorPos()
        => GetCursorPos(out var point) ? point : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint lpPoint);
}

public sealed record SessionChangedEventArgs(UsageSession? ClosedSession, UsageSession? ActiveSession);
public sealed record UsageOverview(TimeSpan Total, TimeSpan AverageDaily, TimeSpan Week);
public enum ImportConflictStrategy
{
    KeepLocal,
    UseIncoming,
    NewOnly
}

public enum ImportPayloadKind
{
    Usage,
    Settings,
    Full
}

public enum ImportDataMode
{
    ViewOnly,
    Merge,
    Replace
}

public enum ImportSettingsMode
{
    None,
    ViewOnly,
    RulesOnly,
    BasicOnly,
    Merge,
    Replace
}

public sealed record ImportPreview(int NonConflictCount, int ConflictCount, int TotalCount);
public sealed record ImportResult(int ImportedCount, int ConflictCount, int TotalCount, int OverwrittenCount = 0, string? BackupPath = null, int SettingsChangedCount = 0);
public sealed record ImportPackagePreview(
    string FilePath,
    ImportPayloadKind Kind,
    UsageTrackerState State,
    ImportPreview DataPreview,
    int TotalRecords,
    DateTime? EarliestStartTime,
    DateTime? LatestStartTime,
    int SubjectDefinitionCount,
    int SubjectKeywordRuleCount,
    string? Theme,
    string? ThemeAccentColor,
    int? IdleTimeoutMinutes,
    string? ManualIdleShortcutText,
    string? SubjectDeleteBehavior);
public enum SubjectDeleteBehavior
{
    PreserveHistory,
    MatchRules,
    PromoteToParent,
    MoveToCategory,
    Clear
}

public sealed record SubjectDeletePreview(
    IReadOnlyList<string> RemovedSubjects,
    int AffectedRecordCount,
    int ManualAssignmentCount,
    int KeywordRuleCount);

public sealed class UsageTrackerSettings
{
    public Dictionary<string, string>? ManualSubjects { get; set; }
    // 手动分类生效时间线（历史快照语义）；ManualSubjects 为其当前生效值的派生冗余。
    public Dictionary<string, List<ManualSubjectScope>>? ManualSubjectScopes { get; set; }
    public Dictionary<string, List<string>>? SubjectKeywordRules { get; set; }
    public List<string>? SubjectOptions { get; set; }
    public List<SubjectDefinition>? SubjectDefinitions { get; set; }
    public string? Theme { get; set; }
    public string? Language { get; set; }
    public string? ThemeAccentColor { get; set; }
    public List<string>? ThemeAccentRecentColors { get; set; }
    public List<string>? ThemeAccentSlots { get; set; }
    public List<string>? ParallelActivityWhitelistProcesses { get; set; }
    public int? IdleTimeoutMinutes { get; set; }
    // 桌面悬浮小窗背景不透明度（0.1~1），仅作用于小窗背景，文字与状态灯始终不透明；缺省 1 为不透明。
    public double? CompactWindowOpacity { get; set; }
    public SavedDateRange? SessionsRange { get; set; }
    public string? ManualIdleShortcutText { get; set; }
    public string? SubjectDeleteBehavior { get; set; }
}
public sealed class SavedDateRange
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
}
public sealed class UsageTrackerState
{
    public UsageSessionRecord? Active { get; set; }
    public List<UsageSessionRecord>? History { get; set; }
    public Dictionary<string, string>? ManualSubjects { get; set; }
    public Dictionary<string, List<ManualSubjectScope>>? ManualSubjectScopes { get; set; }
    public Dictionary<string, List<string>>? SubjectKeywordRules { get; set; }
    public List<string>? SubjectOptions { get; set; }
    public List<SubjectDefinition>? SubjectDefinitions { get; set; }
    public string? Theme { get; set; }
    public string? ThemeAccentColor { get; set; }
    public List<string>? ThemeAccentRecentColors { get; set; }
    public List<string>? ThemeAccentSlots { get; set; }
    public List<string>? ParallelActivityWhitelistProcesses { get; set; }
    public int? IdleTimeoutMinutes { get; set; }
    public double? CompactWindowOpacity { get; set; }
    public string? ManualIdleShortcutText { get; set; }
    public string? SubjectDeleteBehavior { get; set; }
}
public sealed class UsageSessionRecord
{
    public string Id { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string WindowTitle { get; set; } = string.Empty;
    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public string? ManualSubject { get; set; }
    public List<ParallelActivitySnapshot>? ParallelActivities { get; set; }
    public DateTime? LastCapturedAt { get; set; }
    public void EnsureId()
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            Id = BuildStableId(ProcessName, WindowTitle, StartTime);
        }
    }
    public UsageSessionRecord Clone()
    {
        EnsureId();
        return new UsageSessionRecord
        {
            Id = Id,
            ProcessName = ProcessName,
            WindowTitle = WindowTitle,
            StartTime = StartTime,
            EndTime = EndTime,
            ManualSubject = ManualSubject,
            ParallelActivities = ParallelActivities?.Select(x => x.Clone()).ToList(),
            LastCapturedAt = LastCapturedAt
        };
    }
    public static UsageSessionRecord Start(string processName, string windowTitle, DateTime startTime)
    {
        return new UsageSessionRecord
        {
            Id = BuildStableId(processName, windowTitle, startTime),
            ProcessName = processName,
            WindowTitle = windowTitle,
            StartTime = startTime,
            LastCapturedAt = startTime
        };
    }
    private static string BuildStableId(string processName, string windowTitle, DateTime startTime)
    {
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{processName}|{windowTitle}|{startTime:O}")))[..16];
    }
}
public sealed class WindowSnapshot
{
    public uint ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = string.Empty;
}
internal sealed class ParallelAudioStabilityState
{
    public int AudibleSamples { get; set; }
    public int SilentSamples { get; set; }
    public bool IsActiveParallel { get; set; }
    public DateTime LastAudibleAt { get; set; }
}
public static class SystemActivityMonitor
{
    private static readonly object InputActivityLock = new();
    private static bool _hasLastInputTimestamp;
    private static uint _lastInputTimestamp;
    private static long _inputActivityVersion;

    public static long InputActivityVersion
    {
        get
        {
            lock (InputActivityLock)
            {
                return _inputActivityVersion;
            }
        }
    }

    public static bool IsIdle(TimeSpan threshold)
    {
        return TryGetIdleDuration(out var idleDuration) && idleDuration >= threshold;
    }
    public static DateTime? GetLastInputTime(DateTime now)
    {
        return TryGetIdleDuration(out var idleDuration) ? now - idleDuration : null;
    }
    public static bool TryGetIdleDuration(out TimeSpan idleDuration)
    {
        var duration = GetIdleDuration();
        idleDuration = duration ?? TimeSpan.Zero;
        return duration is not null;
    }
    private static TimeSpan? GetIdleDuration()
    {
        var lastInputInfo = new LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>()
        };
        if (!GetLastInputInfo(ref lastInputInfo))
        {
            return null;
        }

        lock (InputActivityLock)
        {
            if (_hasLastInputTimestamp && _lastInputTimestamp != lastInputInfo.dwTime)
            {
                _inputActivityVersion++;
            }

            _lastInputTimestamp = lastInputInfo.dwTime;
            _hasLastInputTimestamp = true;
        }

        var idleMilliseconds = Environment.TickCount64 - lastInputInfo.dwTime;
        return TimeSpan.FromMilliseconds(Math.Max(0, idleMilliseconds));
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }
    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
}
public static class MediaPlaybackMonitor
{
    private const float SessionAudioPeakThreshold = 0.005f;
    private static readonly TimeSpan AudioDiagnosticFailureLogInterval = TimeSpan.FromMinutes(10);
    // 轮询级诊断日志默认关闭，需要排查时设置环境变量 USAGETRACKER_VERBOSE=1
    private static readonly bool VerboseDiagnosticsEnabled =
        string.Equals(Environment.GetEnvironmentVariable("USAGETRACKER_VERBOSE"), "1", StringComparison.OrdinalIgnoreCase);
    private static DateTime _lastAudioDiagnosticLogAt = DateTime.MinValue;
    private static DateTime _lastAudioDiagnosticFailureLogAt = DateTime.MinValue;
    private static bool _preferDefaultAudioEndpointOnly;

    public static bool IsAnyPlaybackActive(uint preferredProcessId = 0)
    {
        return TryGetPlaybackSnapshot(preferredProcessId, out var snapshot) && snapshot.HasAnyPlayback;
    }

    public static bool IsProcessPlaying(uint processId)
    {
        return TryGetPlaybackSnapshot(processId, out var snapshot) && snapshot.IsPreferredProcessPlaying;
    }

    public static bool TryGetPlaybackSnapshot(uint preferredProcessId, out MediaPlaybackSnapshot snapshot)
    {
        snapshot = MediaPlaybackSnapshot.Empty;
        return TryEnumeratePlaybackSessions(preferredProcessId, out snapshot);
    }

    private static bool TryEnumeratePlaybackSessions(uint preferredProcessId, out MediaPlaybackSnapshot snapshot)
    {
        var activeProcessIds = new List<uint>();
        var activeProcessNames = new List<string>();
        var diagnosticSessions = new List<string>();
        var preferredProcessName = string.Empty;
        var isPreferredProcessPlaying = false;
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? deviceCollection = null;
        if (_preferDefaultAudioEndpointOnly)
        {
            return TryEnumerateDefaultPlaybackSession(preferredProcessId, out snapshot);
        }

        try
        {
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(MMDeviceEnumeratorClsid, throwOnError: true)!)!;
            enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceState.Active, out deviceCollection);
            deviceCollection.GetCount(out var deviceCount);
            for (var deviceIndex = 0; deviceIndex < deviceCount; deviceIndex++)
            {
                IMMDevice? device = null;
                IAudioSessionManager2? sessionManager = null;
                IAudioSessionEnumerator? sessionEnumerator = null;
                IAudioMeterInformation? deviceMeter = null;
                try
                {
                    deviceCollection.Item(deviceIndex, out device);
                    if (device is null)
                    {
                        continue;
                    }

                    var audioMeterId = typeof(IAudioMeterInformation).GUID;
                    try
                    {
                        device.Activate(ref audioMeterId, ClsCtx.InprocServer, IntPtr.Zero, out var deviceMeterObject);
                        deviceMeter = deviceMeterObject as IAudioMeterInformation;
                        // Device peak is only diagnostic-friendly context. Do not gate by device peak here:
                        // some endpoints report 0 briefly while per-session meters already contain valid signal.
                        deviceMeter?.GetPeakValue(out _);
                    }
                    catch
                    {
                        deviceMeter = null;
                    }

                    var audioSessionManager2Id = typeof(IAudioSessionManager2).GUID;
                    device.Activate(ref audioSessionManager2Id, ClsCtx.InprocServer, IntPtr.Zero, out var sessionManagerObject);
                    sessionManager = sessionManagerObject as IAudioSessionManager2;
                    if (sessionManager is null)
                    {
                        continue;
                    }

                    sessionManager.GetSessionEnumerator(out sessionEnumerator);
                    sessionEnumerator.GetCount(out var count);
                    for (var index = 0; index < count; index++)
                    {
                        sessionEnumerator.GetSession(index, out var sessionControl);
                        try
                        {
                            if (sessionControl is not IAudioSessionControl2 sessionControl2)
                            {
                                continue;
                            }

                            sessionControl.GetState(out var state);
                            if (state != AudioSessionState.AudioSessionStateActive)
                            {
                                continue;
                            }

                            var sessionMeter = sessionControl as IAudioMeterInformation;
                            if (sessionMeter is null)
                            {
                                continue;
                            }

                            sessionMeter.GetPeakValue(out var sessionPeakValue);
                            sessionControl2.GetProcessId(out var sessionProcessId);
                            if (sessionProcessId == 0)
                            {
                                continue;
                            }

                            var sessionProcessName = TryGetProcessName(sessionProcessId);
                            if (sessionPeakValue > 0)
                            {
                                diagnosticSessions.Add($"{sessionProcessName}:{sessionPeakValue:F6}:state={state}");
                            }
                            if (sessionPeakValue < SessionAudioPeakThreshold)
                            {
                                continue;
                            }

                            activeProcessIds.Add(sessionProcessId);
                            if (!string.IsNullOrWhiteSpace(sessionProcessName) && !string.Equals(sessionProcessName, "Unknown", StringComparison.OrdinalIgnoreCase))
                            {
                                activeProcessNames.Add(sessionProcessName);
                            }
                            if (sessionProcessId == preferredProcessId)
                            {
                                isPreferredProcessPlaying = true;
                            }

                            if (string.IsNullOrWhiteSpace(preferredProcessName))
                            {
                                preferredProcessName = sessionProcessName;
                            }
                        }
                        finally
                        {
                            if (sessionControl is not null)
                            {
                                Marshal.ReleaseComObject(sessionControl);
                            }
                        }
                    }
                }
                finally
                {
                    if (sessionEnumerator is not null)
                    {
                        Marshal.ReleaseComObject(sessionEnumerator);
                    }
                    if (sessionManager is not null)
                    {
                        Marshal.ReleaseComObject(sessionManager);
                    }
                    if (deviceMeter is not null)
                    {
                        Marshal.ReleaseComObject(deviceMeter);
                    }
                    if (device is not null)
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _preferDefaultAudioEndpointOnly = true;
            LogAudioDiagnosticFailure(ex, "falling back to default endpoint");
            return TryEnumerateDefaultPlaybackSession(preferredProcessId, out snapshot);
        }
        finally
        {
            if (deviceCollection is not null)
            {
                Marshal.ReleaseComObject(deviceCollection);
            }
            if (enumerator is not null)
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        snapshot = new MediaPlaybackSnapshot(
            activeProcessIds.Distinct().ToList(),
            activeProcessNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            isPreferredProcessPlaying,
            string.IsNullOrWhiteSpace(preferredProcessName) ? "Unknown" : preferredProcessName);
        LogAudioDiagnostic(snapshot, diagnosticSessions);
        return snapshot.HasAnyPlayback;
    }

    private static bool LogAndCollectSession(
        IAudioSessionControl sessionControl,
        uint preferredProcessId,
        List<uint> activeProcessIds,
        List<string> activeProcessNames,
        List<string> diagnosticSessions,
        ref bool isPreferredProcessPlaying,
        ref string preferredProcessName)
    {
        if (sessionControl is not IAudioSessionControl2 sessionControl2)
        {
            return false;
        }

        sessionControl.GetState(out var state);
        if (state != AudioSessionState.AudioSessionStateActive)
        {
            return false;
        }

        var sessionMeter = sessionControl as IAudioMeterInformation;
        if (sessionMeter is null)
        {
            return false;
        }

        sessionMeter.GetPeakValue(out var sessionPeakValue);
        sessionControl2.GetProcessId(out var sessionProcessId);
        if (sessionProcessId == 0)
        {
            return false;
        }

        var sessionProcessName = TryGetProcessName(sessionProcessId);
        if (sessionPeakValue > 0)
        {
            diagnosticSessions.Add($"{sessionProcessName}:{sessionPeakValue:F6}:state={state}");
        }
        if (sessionPeakValue < SessionAudioPeakThreshold)
        {
            return false;
        }

        activeProcessIds.Add(sessionProcessId);
        if (!string.IsNullOrWhiteSpace(sessionProcessName) && !string.Equals(sessionProcessName, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            activeProcessNames.Add(sessionProcessName);
        }
        if (sessionProcessId == preferredProcessId)
        {
            isPreferredProcessPlaying = true;
        }

        if (string.IsNullOrWhiteSpace(preferredProcessName))
        {
            preferredProcessName = sessionProcessName;
        }

        return true;
    }

    private static bool TryEnumerateDefaultPlaybackSession(uint preferredProcessId, out MediaPlaybackSnapshot snapshot)
    {
        var activeProcessIds = new List<uint>();
        var activeProcessNames = new List<string>();
        var diagnosticSessions = new List<string>();
        var preferredProcessName = string.Empty;
        var isPreferredProcessPlaying = false;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioSessionManager2? sessionManager = null;
        IAudioSessionEnumerator? sessionEnumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(MMDeviceEnumeratorClsid, throwOnError: true)!)!;
            enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
            var audioSessionManager2Id = typeof(IAudioSessionManager2).GUID;
            device.Activate(ref audioSessionManager2Id, ClsCtx.InprocServer, IntPtr.Zero, out var sessionManagerObject);
            sessionManager = sessionManagerObject as IAudioSessionManager2;
            if (sessionManager is null)
            {
                snapshot = MediaPlaybackSnapshot.Empty;
                LogAudioDiagnostic(snapshot, diagnosticSessions);
                return false;
            }

            sessionManager.GetSessionEnumerator(out sessionEnumerator);
            sessionEnumerator.GetCount(out var count);
            for (var index = 0; index < count; index++)
            {
                sessionEnumerator.GetSession(index, out var sessionControl);
                try
                {
                    LogAndCollectSession(sessionControl, preferredProcessId, activeProcessIds, activeProcessNames, diagnosticSessions, ref isPreferredProcessPlaying, ref preferredProcessName);
                }
                finally
                {
                    if (sessionControl is not null)
                    {
                        Marshal.ReleaseComObject(sessionControl);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            snapshot = MediaPlaybackSnapshot.Empty;
            LogAudioDiagnosticFailure(ex, "default endpoint unavailable");
            return false;
        }
        finally
        {
            if (sessionEnumerator is not null)
            {
                Marshal.ReleaseComObject(sessionEnumerator);
            }
            if (sessionManager is not null)
            {
                Marshal.ReleaseComObject(sessionManager);
            }
            if (device is not null)
            {
                Marshal.ReleaseComObject(device);
            }
            if (enumerator is not null)
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }

        snapshot = new MediaPlaybackSnapshot(
            activeProcessIds.Distinct().ToList(),
            activeProcessNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            isPreferredProcessPlaying,
            string.IsNullOrWhiteSpace(preferredProcessName) ? "Unknown" : preferredProcessName);
        LogAudioDiagnostic(snapshot, diagnosticSessions);
        return snapshot.HasAnyPlayback;
    }

    private static void LogAudioDiagnostic(MediaPlaybackSnapshot snapshot, IReadOnlyList<string> diagnosticSessions)
    {
        if (!VerboseDiagnosticsEnabled)
        {
            return;
        }

        if (!snapshot.HasAnyPlayback && diagnosticSessions.Count == 0)
        {
            return;
        }

        var now = DateTime.Now;
        if (now - _lastAudioDiagnosticLogAt < TimeSpan.FromSeconds(30))
        {
            return;
        }

        _lastAudioDiagnosticLogAt = now;
        NativeLogger.LogStartupMessage(
            "AudioParallelDiagnostic",
            $"active=[{string.Join(", ", snapshot.ActiveProcessNames)}], preferred={snapshot.PreferredProcessName}, raw=[{string.Join(", ", diagnosticSessions.Take(20))}]");
    }

    private static void LogAudioDiagnosticFailure(Exception exception, string context)
    {
        var now = DateTime.Now;
        if (now - _lastAudioDiagnosticFailureLogAt < AudioDiagnosticFailureLogInterval)
        {
            return;
        }

        _lastAudioDiagnosticFailureLogAt = now;
        NativeLogger.LogStartupMessage("AudioParallelDiagnostic", $"{context}: {exception.GetType().Name}: {exception.Message}");
    }

    private static string TryGetProcessName(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return string.IsNullOrWhiteSpace(process.ProcessName) ? "Unknown" : process.ProcessName + ".exe";
        }
        catch
        {
            return "Unknown";
        }
    }

    private enum EDataFlow
    {
        eRender,
        eCapture,
        eAll
    }
    private enum ERole
    {
        eConsole,
        eMultimedia,
        eCommunications
    }
    private enum ClsCtx
    {
        InprocServer = 0x1
    }
    [Flags]
    private enum DeviceState
    {
        Active = 0x00000001,
        Disabled = 0x00000002,
        NotPresent = 0x00000004,
        Unplugged = 0x00000008,
        All = 0x0000000F
    }
    private enum AudioSessionState
    {
        AudioSessionStateInactive,
        AudioSessionStateActive,
        AudioSessionStateExpired
    }
    private static readonly Guid MMDeviceEnumeratorClsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(EDataFlow dataFlow, DeviceState stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
    }
    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-C0E5ACDC8778")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        void GetCount(out int deviceCount);
        void Item(int deviceIndex, out IMMDevice device);
    }
    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, ClsCtx clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object interfacePointer);
        void OpenPropertyStore(int access, out IntPtr properties);
        void GetId(out IntPtr id);
        void GetState(out DeviceState state);
    }
    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        int NotImpl1();
        int NotImpl2();
        void GetSessionEnumerator(out IAudioSessionEnumerator sessionEnumerator);
    }
    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        void GetCount(out int sessionCount);
        void GetSession(int sessionCount, out IAudioSessionControl session);
    }
    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        void GetState(out AudioSessionState state);
        void GetDisplayName(out IntPtr displayName);
        void SetDisplayName(string displayName, ref Guid eventContext);
        void GetIconPath(out IntPtr iconPath);
        void SetIconPath(string iconPath, ref Guid eventContext);
        void GetGroupingParam(out Guid groupingId);
        void SetGroupingParam(ref Guid groupingId, ref Guid eventContext);
        void RegisterAudioSessionNotification(IntPtr newNotifications);
        void UnregisterAudioSessionNotification(IntPtr newNotifications);
    }
    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        void GetState(out AudioSessionState state);
        void GetDisplayName(out IntPtr displayName);
        void SetDisplayName(string displayName, ref Guid eventContext);
        void GetIconPath(out IntPtr iconPath);
        void SetIconPath(string iconPath, ref Guid eventContext);
        void GetGroupingParam(out Guid groupingId);
        void SetGroupingParam(ref Guid groupingId, ref Guid eventContext);
        void RegisterAudioSessionNotification(IntPtr newNotifications);
        void UnregisterAudioSessionNotification(IntPtr newNotifications);
        void GetSessionIdentifier(out IntPtr sessionId);
        void GetSessionInstanceIdentifier(out IntPtr instanceId);
        void GetProcessId(out uint processId);
    }
    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        void GetPeakValue(out float peakValue);
        void GetMeteringChannelCount(out int channelCount);
        void GetChannelsPeakValues(int channelCount, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] peakValues);
        void QueryHardwareSupport(out int hardwareSupportMask);
    }
}
public sealed record MediaPlaybackSnapshot(
    IReadOnlyList<uint> ActiveProcessIds,
    IReadOnlyList<string> ActiveProcessNames,
    bool IsPreferredProcessPlaying,
    string PreferredProcessName)
{
    public static MediaPlaybackSnapshot Empty { get; } = new([], [], false, string.Empty);
    public bool HasAnyPlayback => ActiveProcessIds.Count > 0;
}

public enum ParallelActivityKind
{
    MediaPlayback
}

public sealed class ParallelActivitySnapshot
{
    public ParallelActivityKind Kind { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool CountInTotal { get; init; }
    public bool IsCurrentProcess { get; init; }
    public TimeSpan ObservedDuration { get; init; }
    public string DurationText => DurationFormatter.Format(ObservedDuration);
    public string DisplayText => string.IsNullOrWhiteSpace(ProcessName)
        ? Description
        : $"{ProcessName} · {Description}";

    public ParallelActivitySnapshot Clone()
    {
        return new ParallelActivitySnapshot
        {
            Kind = Kind,
            ProcessName = ProcessName,
            WindowTitle = WindowTitle,
            Description = Description,
            CountInTotal = CountInTotal,
            IsCurrentProcess = IsCurrentProcess,
            ObservedDuration = ObservedDuration
        };
    }
}


public static class ForegroundWindowTracker
{
    public static WindowSnapshot? GetCurrent()
    {
        var handle = GetForegroundWindow();
        if (handle == IntPtr.Zero)
        {
            return null;
        }
        _ = GetWindowThreadProcessId(handle, out var processId);
        if (processId == 0)
        {
            return null;
        }
        string processName;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            processName = string.IsNullOrWhiteSpace(process.ProcessName) ? "Unknown" : process.ProcessName + ".exe";
        }
        catch
        {
            processName = "Unknown.exe";
        }
        var rawWin32Title = GetWindowText(handle);
        var title = NormalizeWindowTitle(processName, rawWin32Title);
        NativeLogger.LogStartupMessage("ForegroundDebug", $"proc={processName}, handle={handle}, rawTitle='{rawWin32Title}', isSupported={BrowserTabTitleReader.IsSupported(processName)}");
        // 浏览器窗口优先采用“选中标签页”的真实标题（全屏/工作区下 Win32 标题会退化成工作区名）。
        // 传入 Win32 原始标题，供其判断窗口化时回退/失效缓存，避免沿用旧标签或别的应用的标题。
        if (BrowserTabTitleReader.IsSupported(processName)
            && BrowserTabTitleReader.TryGetSelectedTabTitle(handle, processName, rawWin32Title, out var tabTitle)
            && !string.IsNullOrWhiteSpace(tabTitle))
        {
            title = tabTitle;
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            title = processName;
        }
        return new WindowSnapshot
        {
            ProcessId = processId,
            ProcessName = processName,
            WindowTitle = title
        };
    }

    private static string NormalizeWindowTitle(string processName, string title)
    {
        var normalized = title.Trim();
        if (processName.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            var groupMarker = normalized.IndexOf(" - 选项卡组 ", StringComparison.OrdinalIgnoreCase);
            if (groupMarker > 0) normalized = normalized[..groupMarker].Trim();
        }
        else if (processName.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("brave.exe", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("opera.exe", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("vivaldi.exe", StringComparison.OrdinalIgnoreCase))
        {
            var groupMarker = normalized.IndexOf(" - 选项卡组 ", StringComparison.OrdinalIgnoreCase);
            if (groupMarker > 0) normalized = normalized[..groupMarker].Trim();
            var browserSuffixes = new[] { " - Microsoft Edge", " - Google Chrome", " - Mozilla Firefox", " - Brave", " - Opera", " - Vivaldi" };
            foreach (var suffix in browserSuffixes)
            {
                if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    normalized = normalized[..^suffix.Length].Trim();
                    break;
                }
            }
        }
        return normalized;
    }

    private static string GetWindowText(IntPtr handle)
    {
        var length = GetWindowTextLength(handle);
        var builder = new StringBuilder(length + 1);
        _ = GetWindowText(handle, builder, builder.Capacity);
        return builder.ToString();
    }
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
