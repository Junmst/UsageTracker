using Microsoft.Data.Sqlite;

namespace UsageTrackerNative;

// Owns read-only projections. Callers must never mutate returned records.
internal sealed class SubjectPreviewCache(string databasePath)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, UsageSessionRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private long? _version;
    private List<UsageSessionRecord> _snapshot = [];

    public IReadOnlyList<UsageSessionRecord> Read()
    {
        lock (_sync)
        {
            using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
            connection.Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            var text = UsageDatabasePerformance.ReadVersion(connection);
            var hasVersion = long.TryParse(text, out var version);
            if (hasVersion && _version == version) return _snapshot;
            var delta = hasVersion && _version.HasValue && version > _version && version - _version <= 10000;
            if (delta)
            {
                using var check = connection.CreateCommand();
                check.Transaction = transaction;
                check.CommandText = "SELECT COUNT(*) FROM UsageChangeLog WHERE Version>$before AND Version<=$after";
                check.Parameters.AddWithValue("$before", _version!.Value);
                check.Parameters.AddWithValue("$after", version);
                delta = Convert.ToInt64(check.ExecuteScalar()) == version - _version;
            }
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = delta ? """
                SELECT changed.SessionId,u.ProcessName,u.WindowTitle,u.StartTime,u.EndTime,u.ManualSubject
                FROM (SELECT DISTINCT SessionId FROM UsageChangeLog WHERE Version>$before) changed
                LEFT JOIN UsageSessions u ON u.Id=changed.SessionId AND u.IsDeleted=0
                """ : "SELECT Id,ProcessName,WindowTitle,StartTime,EndTime,ManualSubject FROM UsageSessions WHERE IsDeleted=0";
            if (delta) command.Parameters.AddWithValue("$before", _version!.Value);
            var replacements = new List<(string Id, UsageSessionRecord? Record)>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    if (reader.IsDBNull(1)) { replacements.Add((id, null)); continue; }
                    replacements.Add((id, new UsageSessionRecord
                    {
                        Id = id, ProcessName = reader.GetString(1), WindowTitle = reader.GetString(2),
                        StartTime = DateTime.Parse(reader.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                        EndTime = reader.IsDBNull(4) ? null : DateTime.Parse(reader.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind),
                        ManualSubject = reader.IsDBNull(5) ? null : reader.GetString(5)
                    }));
                }
            }
            transaction.Commit();
            if (!delta) _records.Clear();
            foreach (var (id, record) in replacements)
            {
                if (record is null) _records.Remove(id);
                else _records[id] = record;
            }
            _version = hasVersion ? version : null;
            return _snapshot = _records.Values.ToList();
        }
    }
}
