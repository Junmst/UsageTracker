using System.Text.Json;
using Microsoft.Data.Sqlite;
using UsageTrackerWeb;
using Xunit;

namespace UsageTrackerNative.Tests;

public sealed class PerformanceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "shiji-perf-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _database;
    private readonly ReadOnlyStore _store;
    public PerformanceTests()
    {
        Directory.CreateDirectory(_directory);
        _database = Path.Combine(_directory, "usage-tracker.db");
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE UsageSessions(Id TEXT PRIMARY KEY,ProcessName TEXT NOT NULL,WindowTitle TEXT NOT NULL,
                StartTime TEXT NOT NULL,EndTime TEXT,ManualSubject TEXT,ParallelActivitiesJson TEXT,IsDeleted INTEGER DEFAULT 0,DeletedAt TEXT);
            CREATE INDEX IX_UsageSessions_IsDeleted_StartTime ON UsageSessions(IsDeleted,StartTime);
            """;
        command.ExecuteNonQuery();
        UsageDatabasePerformance.EnsureSchema(connection);
        var settings = Path.Combine(_directory, "settings.json");
        File.WriteAllText(settings, JsonSerializer.Serialize(new SettingsSnapshot
        {
            SubjectDefinitions = [new SubjectDefinitionDto { Name = "学习" }],
            SubjectKeywordRules = new() { ["学习"] = ["学习"] }
        }));
        _store = new ReadOnlyStore(_directory, new SettingsReader(_directory, settings));
    }
    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection($"Data Source={_database};Pooling=False");
        connection.Open();
        return connection;
    }
    private void Add(string id, DateTime start, DateTime end, string title = "学习", string? subject = null)
    {
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO UsageSessions(Id,ProcessName,WindowTitle,StartTime,EndTime,ManualSubject) VALUES($id,'app',$title,$start,$end,$subject)";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$start", start.ToString("O"));
        command.Parameters.AddWithValue("$end", end.ToString("O"));
        command.Parameters.AddWithValue("$subject", subject is null ? DBNull.Value : subject);
        command.ExecuteNonQuery();
    }
    [Fact]
    public void RustDailyMatchesManagedReferenceForRandomIntervals()
    {
        var first = new DateTime(2026, 12, 1);
        var random = new Random(17);
        var intervals = Enumerable.Range(0, 1000).Select(_ =>
        {
            var start = first.AddMinutes(random.Next(-2000, 50000));
            return new RustPerformanceCore.Interval(start.Ticks, start.AddMinutes(random.Next(0, 5000)).Ticks);
        }).ToArray();
        var expected = Enumerable.Range(0, 31).Select(i => intervals.Sum(record =>
            Math.Max(0, Math.Min(record.End, UsageTimeRange.GetDayEnd(first.AddDays(i)).Ticks)
                - Math.Max(record.Start, UsageTimeRange.GetDayStart(first.AddDays(i)).Ticks)))).ToArray();
        Assert.Equal(expected, RustPerformanceCore.Daily(intervals, first, 31));
    }

    [Fact]
    public void RustDllIsLoadedAndAggregatesCrossDayIntervals()
    {
        Assert.True(RustPerformanceCore.IsAvailable);
        var totals = RustPerformanceCore.Aggregate([new(0, 20), new(10, 40)], [new(5, 15), new(15, 30)]);
        Assert.Equal([15L, 20L], totals);
    }
    [Theory]
    [InlineData("学习＋工作＊!游戏")]
    [InlineData("(学习-游戏)*工作")]
    [InlineData("!(游戏+娱乐)")]
    [InlineData("学习+")]
    [InlineData("(学习")]
    [InlineData("学习)工作")]
    [InlineData("( )")]
    [InlineData("İ+ı+ß+Σ+ς+😀")]
    public void RustExpressionsMatchExistingParser(string expression)
    {
        string[] titles = ["学习 工作", "学习 游戏", "工作", "", "İ ı ß Σ ς 😀", "i I ss σ"];
        var expected = titles.Select(title => SearchExpressionMatcher.IsMatch(expression,
            term => title.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
        Assert.Equal(expected, RustPerformanceCore.MatchBatch(titles, expression,
            (title, term) => title.Contains(term, StringComparison.OrdinalIgnoreCase)));
    }
    [Fact]
    public void OverviewUsesWholeWeekMonthAndFourAmDayBoundary()
    {
        var day = new DateTime(2026, 12, 30);
        Add("earlier", day.AddDays(-1).AddHours(8), day.AddDays(-1).AddHours(9));
        Add("boundary", day.AddHours(3), day.AddHours(5));
        Add("zero", day.AddHours(6), day.AddHours(6));
        var result = _store.GetOverviewFast(day, new DateTime(2026, 12, 28), null);
        Assert.Equal(3600, result.TodaySeconds);
        Assert.Equal(10800, result.WeekSeconds);
        Assert.Equal(10800, result.MonthSeconds);
        Assert.Equal(10800, result.TotalSeconds);
        Assert.Equal(2, result.TrackedDays);
        var daily = _store.GetDailySeries(day.AddDays(-1), day);
        Assert.Equal(7200, daily[0].Seconds);
        Assert.Equal(3600, daily[1].Seconds);
    }
    [Fact]
    public void VersionTriggersInvalidateSnapshotsAfterUpdateDeleteAndInsert()
    {
        var day = new DateTime(2026, 12, 30);
        Add("a", day.AddHours(5), day.AddHours(6));
        Assert.Equal(3600, _store.GetOverviewFast(day, day, null).TodaySeconds);
        Assert.Single(_store.SearchAdvanced("学习", 0, 50, day, true, "all", []).Items);
        Add("b", day.AddHours(6), day.AddHours(8));
        Assert.Equal(10800, _store.GetOverviewFast(day, day, null).TodaySeconds);
        Assert.Equal(2, _store.SearchAdvanced("学习", 0, 50, day, true, "all", []).Items.Count);
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE UsageSessions SET IsDeleted=1 WHERE Id='a'";
        command.ExecuteNonQuery();
        Assert.Equal(7200, _store.GetOverviewFast(day, day, null).TodaySeconds);
        command.CommandText = "DELETE FROM UsageSessions WHERE Id='b'";
        command.ExecuteNonQuery();
        Assert.Equal(0, _store.GetOverviewFast(day, day, null).TodaySeconds);
        Assert.Empty(_store.SearchAdvanced("学习", 0, 50, day, true, "all", []).Items);
        UsageDatabasePerformance.EnsureSchema(connection);
    }
    [Fact]
    public void SqlPagingAndRustSearchPreserveSnapshotsAndUnicode()
    {
        var day = new DateTime(2026, 12, 30);
        Add("a", day.AddHours(5), day.AddHours(6));
        Add("b", day.AddHours(6), day.AddHours(7), "游戏", ClassificationResolver.CreateSubjectSnapshot("旧分类"));
        Add("c", day.AddHours(7), day.AddHours(8), "学习 WorkBuddy");
        var first = _store.SearchAdvanced("", 0, 1, day, true, "all", []);
        Assert.Equal(3, first.TotalCount);
        Assert.Single(first.Items);
        Assert.Equal("c", first.Items[0].Id);
        var filtered = _store.SearchAdvanced("学习-游戏", 0, 10, day, true, "all", []);
        Assert.Equal(new[] { "c", "a" }, filtered.Items.Select(x => x.Id));
        var snapshot = _store.SearchAdvanced("游戏", 0, 10, day, true, "all", []).Items.Single();
        Assert.Equal("旧分类", snapshot.ManualSubject);
        Assert.Equal(SubjectResolutionSource.Stored, snapshot.SubjectSource);
        Assert.Contains(_store.GetSubjectStats(day, day.AddDays(1)), x => x.Key == "旧分类");
    }
    [Fact]
    public void DeltaSnapshotTracksUpdatesAndFallsBackAfterJournalGap()
    {
        var day = new DateTime(2026, 12, 30);
        Add("a", day.AddHours(5), day.AddHours(6));
        Assert.Single(_store.SearchAdvanced("学习", 0, 50, day, true, "all", []).Items);
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE UsageSessions SET WindowTitle='游戏' WHERE Id='a'";
        command.ExecuteNonQuery();
        Assert.Empty(_store.SearchAdvanced("学习", 0, 50, day, true, "all", []).Items);
        Assert.Single(_store.SearchAdvanced("游戏", 0, 50, day, true, "all", []).Items);
        Add("b", day.AddHours(7), day.AddHours(8));
        command.CommandText = "DELETE FROM UsageChangeLog";
        command.ExecuteNonQuery();
        Assert.Single(_store.SearchAdvanced("学习", 0, 50, day, true, "all", []).Items);
    }

    [Fact]
    public void RangeIndexIsAvailableForEndTimePredicate()
    {
        using var connection = Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<2000) INSERT INTO UsageSessions(Id,ProcessName,WindowTitle,StartTime,EndTime) SELECT CAST(x AS TEXT),'app','old','2026-01-01T04:00:00.0000000','2026-01-01T05:00:00.0000000' FROM n; ANALYZE;";
        command.ExecuteNonQuery();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT StartTime,EndTime FROM UsageSessions WHERE IsDeleted=0 AND EndTime > '2026-12-01'";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        var plan = reader.GetString(3);
        Console.WriteLine("Selective EndTime query plan: " + plan);
        Assert.Contains("IX_UsageSessions_Active_End_Start", plan);
    }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        // Test-owned files only, under a unique temporary directory.
        Directory.Delete(_directory, recursive: true);
    }
}
