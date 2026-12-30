using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;
using UsageTrackerNative;

namespace UsageTrackerWeb;

/// <summary>
/// 只读数据访问层。
/// 以 PRAGMA query_only=ON 打开桌面版正在写入的同一个 SQLite 文件，
/// 由 SQLite 引擎保证本进程绝不产生任何写操作，也不会触发建表/迁移/WAL 变更。
/// 统计口径全部复用桌面版 UsageTimeRange（凌晨 4 点日界线 + 区间裁剪）。
/// </summary>
public sealed partial class ReadOnlyStore
{
    private readonly string _databasePath;
    private readonly SettingsReader _settingsReader;

    public ReadOnlyStore(string dataDirectory, SettingsReader settingsReader)
    {
        _databasePath = Path.Combine(dataDirectory, "usage-tracker.db");
        _settingsReader = settingsReader;
    }

    public string DatabasePath => _databasePath;

    public bool DatabaseExists => File.Exists(_databasePath);

    public double DatabaseSizeMb => DatabaseExists ? new FileInfo(_databasePath).Length / 1024.0 / 1024.0 : 0;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly;Pooling=True");
        connection.Open();
        using var pragma = connection.CreateCommand();
        // Use committed WAL snapshots; never trade classification/statistics consistency for speed.
        pragma.CommandText = "PRAGMA query_only=ON; PRAGMA read_uncommitted=OFF; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private static string Iso(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTime? ParseTime(object? value)
    {
        if (value is null || value is DBNull)
        {
            return null;
        }

        var text = value.ToString();
        return string.IsNullOrWhiteSpace(text)
            ? null
            : DateTime.TryParse(text, null, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
    }

    private static string Text(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);

    private static List<ParallelActivityDto> ParseParallelActivities(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return new List<ParallelActivityDto>();
        try
        {
            using var document = JsonDocument.Parse(reader.GetString(ordinal));
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Select(item => new ParallelActivityDto
                {
                    ProcessName = item.TryGetProperty("ProcessName", out var process) ? process.GetString() ?? string.Empty : item.TryGetProperty("processName", out process) ? process.GetString() ?? string.Empty : string.Empty,
                    WindowTitle = item.TryGetProperty("WindowTitle", out var title) ? title.GetString() ?? string.Empty : item.TryGetProperty("windowTitle", out title) ? title.GetString() ?? string.Empty : string.Empty,
                    Description = item.TryGetProperty("Description", out var description) ? description.GetString() ?? string.Empty : item.TryGetProperty("description", out description) ? description.GetString() ?? string.Empty : string.Empty,
                    ObservedSeconds = item.TryGetProperty("ObservedDuration", out var duration) && duration.ValueKind == JsonValueKind.String && TimeSpan.TryParse(duration.GetString(), out var span) ? span.TotalSeconds : 0,
                    CountInTotal = item.TryGetProperty("CountInTotal", out var count) && count.ValueKind == JsonValueKind.True
                }).ToList()
                : new List<ParallelActivityDto>();
        }
        catch
        {
            return new List<ParallelActivityDto>();
        }
    }

    private readonly object _classificationLock = new();
    private string _classificationVersion = string.Empty;
    private readonly Dictionary<string, SubjectResolution> _keywordCache = new(StringComparer.Ordinal);
    private List<SubjectDefinition> _definitions = [];
    private Dictionary<string, List<string>> _rules = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<ManualSubjectScope>> _scopes = new(StringComparer.OrdinalIgnoreCase);

    private List<SessionDto> ResolveSubjects(List<SessionDto> sessions)
    {
        lock (_classificationLock)
        {
        var version = _settingsReader.Version;
        if (_classificationVersion != version)
        {
            var settings = _settingsReader.Load();
            _definitions = ConvertDefinitions(settings.SubjectDefinitions);
            _rules = new Dictionary<string, List<string>>(settings.SubjectKeywordRules ?? [], StringComparer.OrdinalIgnoreCase);
            _scopes = BuildManualScopes(settings.ManualSubjectScopes, settings.ManualSubjects);
            _keywordCache.Clear();
            _classificationVersion = version;
        }
        if (_keywordCache.Count > 50_000) _keywordCache.Clear();
        var definitions = _definitions;
        var rules = _rules;
        var scopes = _scopes;
        var keywordResolutionCache = _keywordCache;
        foreach (var session in sessions)
        {
            if (ClassificationResolver.TryGetSubjectSnapshot(session.ManualSubject, out var historicalSubject))
            {
                session.HistoricalSubject = historicalSubject;
            }
            // 按每条记录自身的开始时间解析：当日模式的分类修改不追溯影响更早的历史记录。
            var resolution = ClassificationResolver.ResolveDetailedAt(
                session.ProcessName,
                session.WindowTitle,
                definitions,
                rules,
                scopes,
                session.StartTime,
                session.ManualSubject,
                keywordResolutionCache);
            session.ManualSubject = resolution.Subject;
            session.SubjectSource = resolution.Source;
            session.MatchedKeywordRule = resolution.MatchedRule;
        }
        return sessions;
        }
    }

    // 合并时间线与旧版 flat 字典：时间线为权威数据，flat 中存在而时间线没有的 key
    // 按“有史以来生效”（DateTime.MinValue 节点）兜底，兼容旧版 settings.json。
    private static Dictionary<string, List<ManualSubjectScope>> BuildManualScopes(
        Dictionary<string, List<ManualSubjectScope>>? scopes,
        Dictionary<string, string>? flat)
    {
        var merged = new Dictionary<string, List<ManualSubjectScope>>(StringComparer.OrdinalIgnoreCase);
        if (flat is not null)
        {
            foreach (var pair in flat)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)
                    || string.IsNullOrWhiteSpace(pair.Value)
                    || pair.Value == ClassificationResolver.EmptySubjectMarker)
                {
                    continue;
                }

                merged[pair.Key] = new List<ManualSubjectScope>
                {
                    new(DateTime.MinValue, pair.Value),
                };
            }
        }

        if (scopes is not null)
        {
            foreach (var pair in scopes)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is not { Count: > 0 })
                {
                    continue;
                }

                merged[pair.Key] = pair.Value
                    .Where(scope => scope is not null)
                    .OrderBy(scope => scope.EffectiveFrom)
                    .ToList();
            }
        }

        return merged;
    }

    private static List<SubjectDefinition> ConvertDefinitions(List<SubjectDefinitionDto>? definitions)
        => (definitions ?? []).Select(x => new SubjectDefinition
        {
            Name = x.Name,
            Children = x.Children?.ToList() ?? [],
            Parents = (x.Parents ?? []).Select(parent => new SubjectParentDefinition
            {
                Name = parent.Name,
                Children = parent.Children?.ToList() ?? []
            }).ToList()
        }).ToList();

    private static List<SessionDto> ReadSessions(SqliteDataReader reader, bool includeParallelActivities = true)
    {
        var list = new List<SessionDto>();
        while (reader.Read())
        {
            var start = ParseTime(reader.GetValue(3)) ?? DateTime.MinValue;
            var end = ParseTime(reader.GetValue(4));
            var effectiveEnd = end ?? DateTime.Now;
            list.Add(new SessionDto
            {
                Id = Text(reader, 0),
                ProcessName = Text(reader, 1),
                WindowTitle = Text(reader, 2),
                StartTime = start,
                EndTime = end,
                ManualSubject = ClassificationResolver.NormalizeSubject(reader.IsDBNull(5) ? null : reader.GetString(5)),
                ParallelActivities = includeParallelActivities
                    ? ParseParallelActivities(reader, 6)
                    : new List<ParallelActivityDto>(),
                DurationSeconds = effectiveEnd > start ? (effectiveEnd - start).TotalSeconds : 0
            });
        }

        return list;
    }

    /// <summary>与 [start, end) 相交的未删除会话，SQL 语义与桌面版一致。</summary>
    public List<SessionDto> GetSessionsIntersecting(DateTime start, DateTime end, Func<SessionDto, bool>? filter = null)
    {
        var sessions = QuerySessionsIntersecting(start, end, includeParallelActivities: true);
        return filter is null ? sessions : sessions.Where(filter).ToList();
    }

    /// <summary>
    /// 时长分布图只使用基础字段，跳过未使用的并行活动 JSON 解析，降低全区间读取开销。
    /// </summary>
    public List<SessionDto> GetDistributionSessions(DateTime start, DateTime end)
        => QuerySessionsIntersecting(start, end, includeParallelActivities: false);

    private List<SessionDto> QuerySessionsIntersecting(
        DateTime start,
        DateTime end,
        bool includeParallelActivities)
    {
        if (!DatabaseExists) return [];
        var version = GetDataSignature() + ":" + _settingsReader.Version;
        var key = $"{start.Ticks}:{end.Ticks}:{includeParallelActivities}";
        lock (_snapshotLock)
        {
            if (_snapshotVersion != version)
            {
                _sessionSnapshots.Clear();
                _snapshotVersion = version;
            }
            if (_sessionSnapshots.TryGetValue(key, out var existing)) return existing;
            var result = ReadSessionsIntersecting(start, end, includeParallelActivities);
            // Open-ended rows have live durations and must never be reused as a frozen DTO.
            if (result.All(x => x.EndTime.HasValue))
            {
                if (_sessionSnapshots.Count >= 4) _sessionSnapshots.Clear();
                _sessionSnapshots[key] = result;
            }
            return result;
        }
    }

    private List<SessionDto> ReadSessionsIntersecting(DateTime start, DateTime end, bool includeParallelActivities)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = includeParallelActivities
            ? """
                SELECT Id, ProcessName, WindowTitle, StartTime, EndTime, ManualSubject, ParallelActivitiesJson
                FROM UsageSessions
                WHERE IsDeleted = 0
                  AND StartTime < $end
                  AND (EndTime > $start OR (EndTime IS NULL AND $now > $start))
                ORDER BY StartTime ASC
                """
            : """
                SELECT Id, ProcessName, WindowTitle, StartTime, EndTime, ManualSubject
                FROM UsageSessions
                WHERE IsDeleted = 0
                  AND StartTime < $end
                  AND (EndTime > $start OR (EndTime IS NULL AND $now > $start))
                ORDER BY StartTime ASC
                """;
        command.Parameters.AddWithValue("$start", Iso(start));
        command.Parameters.AddWithValue("$end", Iso(end));
        command.Parameters.AddWithValue("$now", Iso(DateTime.Now));
        using var reader = command.ExecuteReader();
        var sessions = ReadSessions(reader, includeParallelActivities);
        return ResolveSubjects(sessions);
    }

    private static double SumSeconds(IEnumerable<SessionDto> sessions, DateTime start, DateTime end)
    {
        var ticks = 0L;
        foreach (var session in sessions)
        {
            ticks += UsageTimeRange.GetOverlapDuration(session.StartTime, session.EndTime, start, end).Ticks;
        }

        return ticks / 10_000_000.0;
    }

    public double GetSecondsInRange(DateTime start, DateTime end, Func<SessionDto, bool>? filter = null)
        => SumSeconds(GetSessionsIntersecting(start, end, filter), start, end);

    public List<BucketStatDto> GetProcessStats(DateTime start, DateTime end, Func<SessionDto, bool>? filter = null)
    {
        var sessions = GetSessionsIntersecting(start, end, filter);
        var buckets = new Dictionary<string, BucketStatDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var session in sessions)
        {
            var key = string.IsNullOrWhiteSpace(session.ProcessName) ? "未知" : session.ProcessName;
            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = new BucketStatDto { Key = key };
                buckets[key] = bucket;
            }

            var overlap = UsageTimeRange.GetOverlapDuration(session.StartTime, session.EndTime, start, end);
            bucket.Seconds += overlap.TotalSeconds;
            bucket.SessionCount++;

            // 后台并行：把该记录携带的各白名单媒体 observedSeconds，按会话与查询范围的重叠比例裁剪后，
            // 汇总到对应进程名下（与前台时长合并到同一行）。并行秒数不进入总使用时长，避免与前台重复。
            var sessionTotal = (session.EndTime ?? DateTime.Now) - session.StartTime;
            if (sessionTotal.TotalSeconds <= 0 || overlap.TotalSeconds <= 0)
            {
                continue;
            }

            var ratio = overlap.TotalSeconds / sessionTotal.TotalSeconds;
            foreach (var activity in session.ParallelActivities)
            {
                if (string.IsNullOrWhiteSpace(activity.ProcessName) || activity.ObservedSeconds <= 0)
                {
                    continue;
                }

                if (!buckets.TryGetValue(activity.ProcessName, out var parallelBucket))
                {
                    parallelBucket = new BucketStatDto { Key = activity.ProcessName };
                    buckets[activity.ProcessName] = parallelBucket;
                }

                parallelBucket.ParallelSeconds += activity.ObservedSeconds * ratio;
            }
        }

        // 排名按“前台 + 后台并行”的总活跃时长，让长期后台播放的进程也能出现在它应有的位置。
        return buckets.Values
            .OrderByDescending(x => x.Seconds + x.ParallelSeconds)
            .ToList();
    }

    public List<BucketStatDto> GetSubjectStats(DateTime start, DateTime end, Func<SessionDto, bool>? filter = null)
    {
        var sessions = QuerySessionsIntersecting(start, end, false).Where(x => filter is null || filter(x));
        return sessions
            .Where(x => !string.IsNullOrWhiteSpace(x.HistoricalSubject ?? x.ManualSubject))
            .GroupBy(x => x.HistoricalSubject ?? x.ManualSubject!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new BucketStatDto
            {
                Key = g.Key,
                Seconds = SumSeconds(g, start, end),
                SessionCount = g.Count()
            })
            .OrderByDescending(x => x.Seconds)
            .ToList();
    }

    /// <summary>
    /// 每日时长序列。只做一次范围查询，再按会话实际跨越的天数分摊，
    /// 避免逐日查库（2 年数据就是 700+ 次查询）。
    /// </summary>
    public List<DailyPointDto> GetDailySeries(DateTime fromDate, DateTime toDate, Func<SessionDto, bool>? filter = null)
    {
        if (filter is null && DatabaseExists) return TimeDailySeries(fromDate, toDate);
        var buckets = new Dictionary<string, double>();
        for (var date = fromDate.Date; date <= toDate.Date; date = date.AddDays(1))
        {
            buckets[date.ToString("yyyy-MM-dd")] = 0;
        }

        if (!DatabaseExists || buckets.Count == 0)
        {
            return buckets.Select(x => new DailyPointDto { Date = x.Key, Seconds = x.Value })
                          .OrderBy(x => x.Date).ToList();
        }

        var sessions = QuerySessionsIntersecting(UsageTimeRange.GetDayStart(fromDate), UsageTimeRange.GetDayEnd(toDate), false)
            .Where(x => filter is null || filter(x));
        foreach (var session in sessions)
        {
            var effectiveEnd = session.EndTime ?? DateTime.Now;
            var firstDay = UsageTimeRange.GetTimeDistributionDate(session.StartTime);
            var lastDay = UsageTimeRange.GetTimeDistributionDate(effectiveEnd);
            for (var date = firstDay; date <= lastDay; date = date.AddDays(1))
            {
                var key = date.ToString("yyyy-MM-dd");
                if (!buckets.ContainsKey(key))
                {
                    continue;
                }

                buckets[key] += UsageTimeRange.GetOverlapDuration(
                    session.StartTime, session.EndTime,
                    UsageTimeRange.GetDayStart(date), UsageTimeRange.GetDayEnd(date)).TotalSeconds;
            }
        }

        return buckets.Select(x => new DailyPointDto { Date = x.Key, Seconds = x.Value })
                      .OrderBy(x => x.Date).ToList();
    }

    /// <summary>
    /// 区间统计：单次查询完成 seconds/daily/ranking/sessionCount，避免 4 次全表扫描。
    /// </summary>
    public RangeSummaryData GetRangeSummary(DateTime start, DateTime end, Func<SessionDto, bool>? filter = null)
    {
        var sessions = QuerySessionsIntersecting(start, end, false).Where(x => filter is null || filter(x)).ToList();
        var seconds = SumSeconds(sessions, start, end);

        var daily = new Dictionary<string, double>();
        for (var date = start.Date; date <= end.Date; date = date.AddDays(1))
        {
            daily[date.ToString("yyyy-MM-dd")] = 0;
        }
        foreach (var session in sessions)
        {
            var effectiveEnd = session.EndTime ?? DateTime.Now;
            var firstDay = UsageTimeRange.GetTimeDistributionDate(session.StartTime);
            var lastDay = UsageTimeRange.GetTimeDistributionDate(effectiveEnd);
            for (var date = firstDay; date <= lastDay; date = date.AddDays(1))
            {
                var key = date.ToString("yyyy-MM-dd");
                if (daily.ContainsKey(key))
                {
                    daily[key] += UsageTimeRange.GetOverlapDuration(
                        session.StartTime, session.EndTime,
                        UsageTimeRange.GetDayStart(date), UsageTimeRange.GetDayEnd(date)).TotalSeconds;
                }
            }
        }

        var ranking = sessions
            .GroupBy(x => string.IsNullOrWhiteSpace(x.ProcessName) ? "未知" : x.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new BucketStatDto
            {
                Key = g.Key,
                Seconds = SumSeconds(g, start, end),
                SessionCount = g.Count()
            })
            .OrderByDescending(x => x.Seconds)
            .ToList();

        return new RangeSummaryData
        {
            Seconds = seconds,
            TrackedDays = daily.Count(x => x.Value > 0),
            SessionCount = sessions.Count,
            ProcessCount = ranking.Count,
            Daily = daily.Select(x => new DailyPointDto { Date = x.Key, Seconds = x.Value }).OrderBy(x => x.Date).ToList(),
            Ranking = ranking.Take(10).ToList()
        };
    }

    public string GetSearchVersion()
    {
        if (!DatabaseExists) return string.Empty;
        using var connection = Open();
        var version = UsageDatabasePerformance.ReadVersion(connection);
        if (version is not null) return version;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(StartTime), '') || ':' || COUNT(*) || ':' || COALESCE((SELECT EndTime FROM UsageSessions WHERE IsDeleted = 0 ORDER BY StartTime DESC LIMIT 1), '') FROM UsageSessions WHERE IsDeleted = 0";
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    // 记录集结构签名：新增/结束/删除记录时变化。
    // 有意排除“进行中记录每秒推进的 EndTime”，避免 SSE 因活跃会话持续抖动。
    // 分类列(ManualSubject)变化不体现在此 —— 分类操作一定会同步写 settings.json，由文件信号捕获。
    public string GetDataSignature()
    {
        if (!DatabaseExists) return "no-db";
        using var connection = Open();
        var version = UsageDatabasePerformance.ReadVersion(connection);
        if (version is not null) return version;
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) || '|'
                || COALESCE(SUM(CASE WHEN IsDeleted = 1 THEN 1 ELSE 0 END), 0) || '|'
                || COALESCE(MAX(StartTime), '') || '|'
                || COALESCE((SELECT EndTime FROM UsageSessions
                             WHERE IsDeleted = 0 AND EndTime IS NOT NULL
                             ORDER BY StartTime DESC LIMIT 1), '')
            FROM UsageSessions
            """;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public SearchResultDto Search(string? keyword, int skip, int take)
    {
        if (!DatabaseExists)
        {
            return new SearchResultDto();
        }

        take = Math.Clamp(take, 1, 200);
        skip = Math.Max(0, skip);
        var hasKeyword = !string.IsNullOrWhiteSpace(keyword);
        var like = hasKeyword
            ? $"%{keyword!.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%"
            : null;

        using var connection = Open();

        long totalCount;
        using (var countCommand = connection.CreateCommand())
        {
            countCommand.CommandText = hasKeyword
                ? """
                  SELECT COUNT(*) FROM UsageSessions
                  WHERE IsDeleted = 0
                   
                    AND (ProcessName LIKE $kw ESCAPE '\' OR WindowTitle LIKE $kw ESCAPE '\')
                  """
                : "SELECT COUNT(*) FROM UsageSessions WHERE IsDeleted = 0";
            if (hasKeyword)
            {
                countCommand.Parameters.AddWithValue("$kw", like!);
            }

            totalCount = Convert.ToInt64(countCommand.ExecuteScalar());
        }

        using var command = connection.CreateCommand();
        command.CommandText = hasKeyword
            ? """
              SELECT Id, ProcessName, WindowTitle, StartTime, EndTime, ManualSubject, ParallelActivitiesJson
              FROM UsageSessions
              WHERE IsDeleted = 0
               
                AND (ProcessName LIKE $kw ESCAPE '\' OR WindowTitle LIKE $kw ESCAPE '\')
              ORDER BY StartTime DESC
              LIMIT $take OFFSET $skip
              """
            : """
              SELECT Id, ProcessName, WindowTitle, StartTime, EndTime, ManualSubject, ParallelActivitiesJson
              FROM UsageSessions
              WHERE IsDeleted = 0
               
              ORDER BY StartTime DESC
              LIMIT $take OFFSET $skip
              """;
        if (hasKeyword)
        {
            command.Parameters.AddWithValue("$kw", like!);
        }

        command.Parameters.AddWithValue("$take", take);
        command.Parameters.AddWithValue("$skip", skip);

        using var reader = command.ExecuteReader();
        return new SearchResultDto { Items = ResolveSubjects(ReadSessions(reader)), TotalCount = totalCount };
    }

    public SearchResultDto SearchAdvanced(
        string? titleExpression,
        int skip,
        int take,
        DateTime date,
        bool allHistory,
        string? mode,
        IReadOnlyList<SubjectDefinitionDto> definitions,
        string? subjectFilter = null,
        string? subjectExpression = null,
        DateTime? rangeFrom = null,
        DateTime? rangeTo = null)
    {
        var start = rangeFrom.HasValue && rangeTo.HasValue
            ? UsageTimeRange.GetDayStart(rangeFrom.Value)
            : allHistory ? DateTime.MinValue : UsageTimeRange.GetDayStart(date);
        var end = rangeFrom.HasValue && rangeTo.HasValue
            ? UsageTimeRange.GetDayEnd(rangeTo.Value)
            : allHistory ? DateTime.Now.AddSeconds(1) : UsageTimeRange.GetDayEnd(date);
        if (!DatabaseExists) return new SearchResultDto();
        if (string.IsNullOrWhiteSpace(titleExpression) && string.IsNullOrWhiteSpace(subjectExpression)
            && string.IsNullOrWhiteSpace(subjectFilter)) return SearchPage(start, end, skip, take);
        var normalizedMode = string.IsNullOrWhiteSpace(mode) ? "all" : mode.Trim().ToLowerInvariant();
        var lookup = BuildSubjectLookup(definitions);
        var queryEnd = allHistory && !rangeTo.HasValue ? DateTime.MaxValue : end;
        var candidates = (start == DateTime.MinValue ? GetHistorySnapshot(true) : QuerySessionsIntersecting(start, queryEnd, false))
            .Where(session => session.StartTime < end && (session.EndTime ?? DateTime.Now) > start)
            .Where(session => MatchesSubjectFilter(session.ManualSubject, subjectFilter, definitions)).ToList();
        var titleMatches = RustPerformanceCore.MatchBatch(candidates, titleExpression, (session, term) => normalizedMode switch
        {
            "subject" => MatchSubjectTerm(session, term, lookup),
            "process" => Contains(session.ProcessName, term),
            _ => Contains(session.WindowTitle, term)
        });
        var subjectMatches = RustPerformanceCore.MatchBatch(candidates, subjectExpression, (session, term) => MatchSubjectTerm(session, term, lookup));
        var sessions = candidates.Where((_, i) => titleMatches[i] && subjectMatches[i])
            .OrderByDescending(session => session.StartTime).ThenByDescending(session => session.Id, StringComparer.Ordinal).ToList();
        take = Math.Clamp(take, 1, 200);
        skip = Math.Max(0, skip);
        var page = sessions.Skip(skip).Take(take).Select(CloneSession).ToList();
        foreach (var item in page) item.DurationSeconds = UsageTimeRange.GetOverlapDuration(item.StartTime, item.EndTime, start, end).TotalSeconds;
        LoadParallelForPage(page);
        return new SearchResultDto { Items = page, TotalCount = sessions.Count, TotalDurationSeconds = SumSeconds(sessions, start, end) };
    }

    private static bool MatchesSubjectFilter(string? subject, string? filter, IReadOnlyList<SubjectDefinitionDto> definitions)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        if (string.IsNullOrWhiteSpace(subject)) return false;
        var selected = filter.Trim();
        if (string.Equals(subject, selected, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var major in definitions)
        {
            var descendants = (major.Children ?? []).Concat(
                (major.Parents ?? []).SelectMany(parent => new[] { parent.Name }.Concat(parent.Children ?? [])));
            if (string.Equals(major.Name, selected, StringComparison.OrdinalIgnoreCase)
                && descendants.Any(item => string.Equals(item, subject, StringComparison.OrdinalIgnoreCase))) return true;
            foreach (var parent in major.Parents ?? [])
            {
                if (string.Equals(parent.Name, selected, StringComparison.OrdinalIgnoreCase)
                    && (parent.Children ?? []).Any(child => string.Equals(child, subject, StringComparison.OrdinalIgnoreCase))) return true;
            }
        }
        return false;
    }

    private static Dictionary<string, HashSet<string>> BuildSubjectLookup(IReadOnlyList<SubjectDefinitionDto> definitions)
    {
        var lookup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, IEnumerable<string> values)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!lookup.TryGetValue(key.Trim(), out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lookup[key.Trim()] = set;
            }
            foreach (var value in values.Where(x => !string.IsNullOrWhiteSpace(x))) set.Add(value.Trim());
        }
        foreach (var major in definitions)
        {
            var descendants = (major.Parents ?? []).SelectMany(parent => new[] { parent.Name }.Concat(parent.Children ?? []));
            Add(major.Name, new[] { major.Name }.Concat(major.Children ?? []).Concat(descendants));
            foreach (var child in major.Children ?? []) Add(child, [child]);
            foreach (var parent in major.Parents ?? [])
            {
                Add(parent.Name, new[] { parent.Name }.Concat(parent.Children ?? []));
                foreach (var child in parent.Children ?? []) Add(child, [child]);
            }
        }
        return lookup;
    }

    // 标题表达式：默认仅匹配窗口标题；mode=process 时匹配进程名（旧接口兼容）；mode=subject 时按分类匹配。
    // 表达式语法与 Native SearchExpressionMatcher 完全一致（+ 或、* 与、- 差集、! 非、() 分组）。
    private static bool MatchesTitleExpression(
        SessionDto session,
        string? expression,
        string mode,
        IReadOnlyDictionary<string, HashSet<string>> lookup)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;
        Func<string, bool> matchTerm = mode switch
        {
            "subject" => term => MatchSubjectTerm(session, term, lookup),
            "process" => term => Contains(session.ProcessName, term),
            _ => term => Contains(session.WindowTitle, term),
        };
        return SearchExpressionMatcher.IsMatch(expression, matchTerm);
    }

    // 分类表达式：NULL 表示空分类；其余词按分类层级（大类含其全部子孙）或名称包含匹配。
    private static bool MatchesSubjectExpression(
        SessionDto session,
        string? expression,
        IReadOnlyDictionary<string, HashSet<string>> lookup)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;
        return SearchExpressionMatcher.IsMatch(expression, term => MatchSubjectTerm(session, term, lookup));
    }

    private static bool MatchSubjectTerm(
        SessionDto session,
        string term,
        IReadOnlyDictionary<string, HashSet<string>> lookup)
    {
        var trimmed = term.Trim();
        if (trimmed.Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(session.ManualSubject);
        }

        var subject = session.ManualSubject ?? string.Empty;
        return lookup.TryGetValue(trimmed, out var linked)
            ? linked.Contains(subject)
            : Contains(subject, trimmed);
    }

    private static bool Contains(string value, string term) => value.Contains(term, StringComparison.OrdinalIgnoreCase);

    /// <summary>当前进行中的会话（ActiveSession 单行表，由桌面版维护）。</summary>
    public SessionDto? GetActiveSession()
    {
        if (!DatabaseExists)
        {
            return null;
        }

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, ProcessName, WindowTitle, StartTime, EndTime, ManualSubject, ParallelActivitiesJson, LastCapturedAt
            FROM ActiveSession
            WHERE SingletonId = 1
             
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        var lastCapturedAt = ParseTime(reader.GetValue(7));
        if (lastCapturedAt is null || DateTime.Now - lastCapturedAt.Value > TimeSpan.FromSeconds(5))
        {
            return null;
        }

        var start = ParseTime(reader.GetValue(3)) ?? DateTime.MinValue;
        var end = ParseTime(reader.GetValue(4));
        var effectiveEnd = end ?? DateTime.Now;
        var session = new SessionDto
        {
            Id = Text(reader, 0),
            ProcessName = Text(reader, 1),
            WindowTitle = Text(reader, 2),
            StartTime = start,
            EndTime = end,
            ManualSubject = ClassificationResolver.NormalizeSubject(reader.IsDBNull(5) ? null : reader.GetString(5)),
            ParallelActivities = ParseParallelActivities(reader, 6),
            LastCapturedAt = lastCapturedAt,
            DurationSeconds = effectiveEnd > start ? (effectiveEnd - start).TotalSeconds : 0
        };
        return ResolveSubjects(new List<SessionDto> { session })[0];
    }

    public DateTime? GetEarliestDate()
    {
        if (!DatabaseExists)
        {
            return null;
        }

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MIN(StartTime) FROM UsageSessions WHERE IsDeleted = 0";
        return ParseTime(command.ExecuteScalar());
    }

    public long GetSessionCount()
    {
        if (!DatabaseExists)
        {
            return 0;
        }

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM UsageSessions WHERE IsDeleted = 0";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public OverviewSummaryData GetOverviewSummary(DateTime target, DateTime earliestDate,
        DateTime weekStartDay, DateTime monthStartDay)
    {
        var result = GetOverviewFast(target, weekStartDay, null);
        return new OverviewSummaryData
        {
            TodaySeconds = result.TodaySeconds, WeekSeconds = result.WeekSeconds,
            MonthSeconds = result.MonthSeconds, TotalSeconds = result.TotalSeconds,
            TrackedDays = result.TrackedDays
        };
    }

}
/// <summary>区间统计结果（单次查询返回，避免 4 次全表扫描）。</summary>
public sealed record RangeSummaryData
{
    public double Seconds { get; init; }
    public int TrackedDays { get; init; }
    public int SessionCount { get; init; }
    public int ProcessCount { get; init; }
    public List<DailyPointDto> Daily { get; init; } = [];
    public List<BucketStatDto> Ranking { get; init; } = [];
}

/// <summary>Overview 所需聚合数据（纯 SQL 聚合结果）。</summary>
public sealed record OverviewSummaryData
{
    public double TodaySeconds { get; init; }
    public double WeekSeconds { get; init; }
    public double MonthSeconds { get; init; }
    public double TotalSeconds { get; init; }
    public int TrackedDays { get; init; }
}
