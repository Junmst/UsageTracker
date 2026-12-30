using Microsoft.Data.Sqlite;

namespace UsageTrackerNative;

public static class UsageDatabasePerformance
{
    // Additive and idempotent: old clients can keep using the same tables and indexes.
    public static void EnsureSchema(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE INDEX IF NOT EXISTS IX_UsageSessions_Active_End_Start
                ON UsageSessions(EndTime, StartTime) WHERE IsDeleted=0;
            CREATE INDEX IF NOT EXISTS IX_UsageSessions_Active_Start_End
                ON UsageSessions(StartTime, EndTime) WHERE IsDeleted=0;
            CREATE INDEX IF NOT EXISTS IX_UsageSessions_Active_Subject
                ON UsageSessions(ManualSubject) WHERE IsDeleted=0 AND ManualSubject IS NOT NULL;
            CREATE TABLE IF NOT EXISTS UsageDataVersion (
                Id INTEGER PRIMARY KEY CHECK(Id=1), Version INTEGER NOT NULL
            );
            INSERT OR IGNORE INTO UsageDataVersion(Id,Version) VALUES(1,1);
            CREATE TABLE IF NOT EXISTS UsageChangeLog (Version INTEGER PRIMARY KEY, SessionId TEXT NOT NULL);
            DROP TRIGGER IF EXISTS TR_UsageSessions_Version_Insert;
            DROP TRIGGER IF EXISTS TR_UsageSessions_Version_Update;
            DROP TRIGGER IF EXISTS TR_UsageSessions_Version_Delete;
            CREATE TRIGGER IF NOT EXISTS TR_UsageSessions_Journal_Insert AFTER INSERT ON UsageSessions
            BEGIN
                UPDATE UsageDataVersion SET Version=Version+1 WHERE Id=1;
                INSERT INTO UsageChangeLog SELECT Version,NEW.Id FROM UsageDataVersion WHERE Id=1;
                DELETE FROM UsageChangeLog WHERE Version < (SELECT Version-10000 FROM UsageDataVersion WHERE Id=1);
            END;
            CREATE TRIGGER IF NOT EXISTS TR_UsageSessions_Journal_Update AFTER UPDATE ON UsageSessions
            WHEN OLD.ProcessName IS NOT NEW.ProcessName OR OLD.WindowTitle IS NOT NEW.WindowTitle
                OR OLD.StartTime IS NOT NEW.StartTime OR OLD.EndTime IS NOT NEW.EndTime
                OR OLD.ManualSubject IS NOT NEW.ManualSubject OR OLD.ParallelActivitiesJson IS NOT NEW.ParallelActivitiesJson
                OR OLD.IsDeleted IS NOT NEW.IsDeleted
            BEGIN
                UPDATE UsageDataVersion SET Version=Version+1 WHERE Id=1;
                INSERT INTO UsageChangeLog SELECT Version,OLD.Id FROM UsageDataVersion WHERE Id=1;
                DELETE FROM UsageChangeLog WHERE Version < (SELECT Version-10000 FROM UsageDataVersion WHERE Id=1);
            END;
            CREATE TRIGGER IF NOT EXISTS TR_UsageSessions_Journal_Delete AFTER DELETE ON UsageSessions
            BEGIN
                UPDATE UsageDataVersion SET Version=Version+1 WHERE Id=1;
                INSERT INTO UsageChangeLog SELECT Version,OLD.Id FROM UsageDataVersion WHERE Id=1;
                DELETE FROM UsageChangeLog WHERE Version < (SELECT Version-10000 FROM UsageDataVersion WHERE Id=1);
            END;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public static string? ReadVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Version FROM UsageDataVersion WHERE Id=1";
        try { return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase)) { return null; }
    }
}
