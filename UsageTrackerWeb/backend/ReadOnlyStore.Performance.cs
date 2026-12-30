using Microsoft.Data.Sqlite;
using UsageTrackerNative;

namespace UsageTrackerWeb;

public sealed partial class ReadOnlyStore
{
    private readonly object _snapshotLock = new();
    private string _snapshotVersion = string.Empty;
    private readonly Dictionary<string, List<SessionDto>> _sessionSnapshots = new();
    private List<(DateTime Start, DateTime? End)> GetTimeSnapshot()
        => GetHistorySnapshot(false).Select(x => (x.StartTime, x.EndTime)).ToList();

    public OverviewDto GetOverviewFast(DateTime target, DateTime weekStart, Func<SessionDto, bool>? filter)
    {
        if (!DatabaseExists) return new OverviewDto { Date = target.ToString("yyyy-MM-dd") };
        var now = DateTime.Now;
        var all = filter is null
            ? GetTimeSnapshot()
            : GetHistorySnapshot(true).Where(x => x.StartTime < UsageTimeRange.GetDayEnd(target))
                .Where(filter).Select(x => (x.StartTime, x.EndTime)).ToList();
        var earliest = all.Count > 0 ? all.Min(x => x.Item1) : target;
        var dayStart = UsageTimeRange.GetDayStart(target);
        var dayEnd = UsageTimeRange.GetDayEnd(target);
        var firstDay = UsageTimeRange.GetTimeDistributionDate(earliest);
        // Generate only business days inside the requested historical interval.
        var dayCount = Math.Max(0, (target.Date - firstDay).Days + 1);
        var ranges = new RustPerformanceCore.Interval[4];
        ranges[0] = new(dayStart.Ticks, dayEnd.Ticks);
        ranges[1] = new(UsageTimeRange.GetDayStart(weekStart).Ticks, dayEnd.Ticks);
        ranges[2] = new(UsageTimeRange.GetDayStart(new DateTime(target.Year, target.Month, 1)).Ticks, dayEnd.Ticks);
        ranges[3] = new(UsageTimeRange.GetDayStart(firstDay).Ticks, dayEnd.Ticks);
        var intervals = all.Select(x => new RustPerformanceCore.Interval(x.Item1.Ticks, (x.Item2 ?? now).Ticks)).ToArray();
        var totals = RustPerformanceCore.Aggregate(intervals, ranges);
        return new OverviewDto
        {
            Date = target.ToString("yyyy-MM-dd"), TodaySeconds = totals[0] / 10_000_000d,
            WeekSeconds = totals[1] / 10_000_000d, MonthSeconds = totals[2] / 10_000_000d,
            TotalSeconds = totals[3] / 10_000_000d, TrackedDays = RustPerformanceCore.Daily(intervals, firstDay, dayCount).Count(x => x > 0),
            SessionCount = all.Count, EarliestDate = all.Count > 0 ? earliest.ToString("yyyy-MM-dd") : null,
            DatabaseSizeMb = Math.Round(DatabaseSizeMb, 2)
        };
    }

    public List<BucketStatDto> GetTitleStats(DateTime start, DateTime end, Func<SessionDto, bool>? filter)
        => QuerySessionsIntersecting(start, end, false)
            .Where(x => filter is null || filter(x))
            .GroupBy(x => string.IsNullOrWhiteSpace(x.WindowTitle) ? "未命名窗口" : x.WindowTitle.Trim(), StringComparer.Ordinal)
            .Select(g => new BucketStatDto { Key = g.Key, Seconds = SumSeconds(g, start, end), SessionCount = g.Count() })
            .OrderByDescending(x => x.Seconds).Take(10).ToList();

    private SearchResultDto SearchPage(DateTime start, DateTime end, int skip, int take)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var count = connection.CreateCommand();
        count.Transaction = transaction;
        const string predicate = "IsDeleted=0 AND StartTime < $end AND (EndTime > $start OR (EndTime IS NULL AND $now > $start))";
        var endIndex = UsageDatabasePerformance.ReadVersion(connection) is null
            ? string.Empty : " INDEXED BY IX_UsageSessions_Active_End_Start";
        count.CommandText = $"""
            SELECT COALESCE(SUM(Records),0), COALESCE(SUM(Seconds),0) FROM (
                SELECT COUNT(*) AS Records, SUM(MAX(0.0,
                    (MIN(julianday(EndTime),julianday($end))-MAX(julianday(StartTime),julianday($start)))*86400.0)) AS Seconds
                FROM UsageSessions{endIndex} WHERE IsDeleted=0 AND EndTime > $start AND StartTime < $end
                UNION ALL
                SELECT COUNT(*), SUM(MAX(0.0,
                    (MIN(julianday($now),julianday($end))-MAX(julianday(StartTime),julianday($start)))*86400.0))
                FROM UsageSessions{endIndex} WHERE IsDeleted=0 AND EndTime IS NULL AND StartTime < $end AND $now > $start
            )
            """;
        count.Parameters.AddWithValue("$start", Iso(start));
        count.Parameters.AddWithValue("$end", Iso(end));
        count.Parameters.AddWithValue("$now", Iso(DateTime.Now));
        long total;
        double totalSeconds;
        using (var summary = count.ExecuteReader())
        {
            summary.Read();
            total = summary.GetInt64(0);
            totalSeconds = summary.GetDouble(1);
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT Id,ProcessName,WindowTitle,StartTime,EndTime,ManualSubject,ParallelActivitiesJson FROM UsageSessions WHERE {predicate} ORDER BY StartTime DESC,Id DESC LIMIT $take OFFSET $skip";
        foreach (SqliteParameter parameter in count.Parameters)
            command.Parameters.AddWithValue(parameter.ParameterName, parameter.Value);
        command.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 200));
        command.Parameters.AddWithValue("$skip", Math.Max(0, skip));
        List<SessionDto> records;
        using (var reader = command.ExecuteReader()) records = ReadSessions(reader);
        transaction.Commit();
        foreach (var record in records) record.DurationSeconds = UsageTimeRange.GetOverlapDuration(record.StartTime, record.EndTime, start, end).TotalSeconds;
        return new SearchResultDto { Items = ResolveSubjects(records), TotalCount = total, TotalDurationSeconds = totalSeconds };
    }

    private static SessionDto CloneSession(SessionDto x) => new()
    {
        Id = x.Id, ProcessName = x.ProcessName, WindowTitle = x.WindowTitle,
        StartTime = x.StartTime, EndTime = x.EndTime, ManualSubject = x.ManualSubject,
        HistoricalSubject = x.HistoricalSubject, SubjectSource = x.SubjectSource,
        MatchedKeywordRule = x.MatchedKeywordRule, DurationSeconds = x.EndTime.HasValue ? x.DurationSeconds : (DateTime.Now - x.StartTime).TotalSeconds
    };

    private void LoadParallelForPage(List<SessionDto> page)
    {
        if (page.Count == 0) return;
        using var connection = Open();
        using var command = connection.CreateCommand();
        var names = page.Select((_, i) => "$p" + i).ToArray();
        command.CommandText = $"SELECT Id,ParallelActivitiesJson FROM UsageSessions WHERE IsDeleted=0 AND Id IN ({string.Join(',', names)})";
        for (var i = 0; i < page.Count; i++) command.Parameters.AddWithValue(names[i], page[i].Id);
        var byId = page.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read()) if (byId.TryGetValue(reader.GetString(0), out var item)) item.ParallelActivities = ParseParallelActivities(reader, 1);
    }

    private List<DailyPointDto> TimeDailySeries(DateTime from, DateTime to)
    {
        var now = DateTime.Now;
        var days = Math.Max(0, (to.Date - from.Date).Days + 1);
        var intervals = GetTimeSnapshot().Select(x => new RustPerformanceCore.Interval(x.Start.Ticks, (x.End ?? now).Ticks)).ToArray();
        var totals = RustPerformanceCore.Daily(intervals, from, days);
        return totals.Select((ticks, i) => new DailyPointDto { Date = from.AddDays(i).ToString("yyyy-MM-dd"), Seconds = ticks / 10_000_000d }).ToList();
    }
}
