extern alias native;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Native = native::UsageTrackerNative;
using Xunit;

namespace UsageTrackerNative.Tests;

public sealed class RepositoryPerformanceTests
{
    [Fact]
    public void ProductionRepositoryBatchesWritesAndRollsBackOnFailure()
    {
        var directory = Path.Combine(Path.GetTempPath(), "shiji-repo-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var database = Path.Combine(directory, "usage-tracker.db");
            var repository = Native.UsageTrackerRepository.Create(directory, Path.Combine(directory, "settings.json"));
            repository.EnsureDatabase();
            Assert.Single(Directory.GetFiles(Path.Combine(directory, "migration-backups"), "*.db"));
            var day = new DateTime(2026, 12, 30, 4, 0, 0);
            var records = Enumerable.Range(0, 1000).Select(i => new Native.UsageSessionRecord
            {
                Id = i.ToString(), ProcessName = "test", WindowTitle = "测试 " + i,
                StartTime = day.AddMinutes(i), EndTime = day.AddMinutes(i + 1), ManualSubject = "测试分类"
            }).ToList();
            var timer = Stopwatch.StartNew();
            repository.WriteIncrementalToDatabase(new Native.IncrementalSaveRequest { DirtyRecords = records });
            timer.Stop();
            var previewCache = new Native.SubjectPreviewCache(database);
            Assert.Equal(1000, previewCache.Read().Count);
            Assert.Equal(1000, repository.GetSessionsInRange(DateTime.MinValue, DateTime.MaxValue).Count);
            Console.WriteLine($"Isolated repository insert 1000 rows including initial backup: {timer.Elapsed.TotalMilliseconds:F1}ms");
            repository.WriteIncrementalToDatabase(new Native.IncrementalSaveRequest { DeletedIds = records.Take(500).Select(x => x.Id).ToHashSet() });
            Assert.Equal(500, repository.GetSessionsInRange(DateTime.MinValue, DateTime.MaxValue).Count);
            Assert.Equal(500, previewCache.Read().Count);
            // Failure on the second row must roll back the successful first row as well.
            var good = records[0].Clone(); good.Id = "rollback-good";
            var invalid = records[1].Clone(); invalid.Id = "rollback-invalid";
            using (var triggerConnection = new SqliteConnection($"Data Source={database};Pooling=False"))
            {
                triggerConnection.Open();
                using var trigger = triggerConnection.CreateCommand();
                trigger.CommandText = "CREATE TRIGGER TestAbort BEFORE INSERT ON UsageSessions WHEN NEW.Id='rollback-invalid' BEGIN SELECT RAISE(ABORT,'injected failure'); END;";
                trigger.ExecuteNonQuery();
            }
            Assert.Throws<SqliteException>(() => repository.WriteIncrementalToDatabase(
                new Native.IncrementalSaveRequest { DirtyRecords = [good, invalid] }));
            Assert.Null(repository.GetRecordById(good.Id));
            Assert.Equal(500, repository.GetSessionsInRange(DateTime.MinValue, DateTime.MaxValue).Count);
            repository.WriteIncrementalToDatabase(new Native.IncrementalSaveRequest { DirtyRecords = [records[0]] });
            Assert.Equal(501, repository.GetSessionsInRange(DateTime.MinValue, DateTime.MaxValue).Count);
            Assert.Equal(501, previewCache.Read().Count);
            using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
            connection.Open();
            Assert.NotNull(UsageDatabasePerformance.ReadVersion(connection));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
