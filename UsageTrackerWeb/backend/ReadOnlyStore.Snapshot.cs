using Microsoft.Data.Sqlite;
using UsageTrackerNative;

namespace UsageTrackerWeb;

public sealed partial class ReadOnlyStore
{
    private readonly Dictionary<string, SessionDto> _historyRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionDto> _resolvedRows = new(StringComparer.Ordinal);
    private string? _historyVersion;
    private string? _resolvedSettingsVersion;
    private List<SessionDto> _rawSnapshot = [];
    private List<SessionDto> _resolvedSnapshot = [];
    private readonly HashSet<string> _pendingResolvedChanges = new(StringComparer.Ordinal);

    private List<SessionDto> GetHistorySnapshot(bool resolve)
    {
        if (!DatabaseExists) return [];
        var observedVersion = GetDataSignature();
        var settingsVersion = _settingsReader.Version;
        lock (_snapshotLock)
        {
            HashSet<string>? changedIds = null;
            var changed = _historyVersion != observedVersion;
            if (changed)
            {
                using var connection = Open();
                using var transaction = connection.BeginTransaction(deferred: true);
                var committedVersion = UsageDatabasePerformance.ReadVersion(connection) ?? observedVersion;
                var canApplyDelta = long.TryParse(_historyVersion, out var previous)
                    && long.TryParse(committedVersion, out var current) && current > previous && current - previous <= 10000;
                if (canApplyDelta)
                {
                    using var check = connection.CreateCommand();
                    check.Transaction = transaction;
                    check.CommandText = "SELECT COUNT(*) FROM UsageChangeLog WHERE Version > $previous AND Version <= $current";
                    check.Parameters.AddWithValue("$previous", previous);
                    check.Parameters.AddWithValue("$current", long.Parse(committedVersion, System.Globalization.CultureInfo.InvariantCulture));
                    try { canApplyDelta = Convert.ToInt64(check.ExecuteScalar()) == long.Parse(committedVersion, System.Globalization.CultureInfo.InvariantCulture) - previous; }
                    catch (SqliteException ex) when (ex.SqliteErrorCode == 1) { canApplyDelta = false; }
                }
                if (canApplyDelta)
                {
                    changedIds = [];
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = """
                        SELECT changed.SessionId,u.Id,u.ProcessName,u.WindowTitle,u.StartTime,u.EndTime,u.ManualSubject
                        FROM (SELECT DISTINCT SessionId FROM UsageChangeLog WHERE Version > $previous) changed
                        LEFT JOIN UsageSessions u ON u.Id=changed.SessionId AND u.IsDeleted=0
                        """;
                    command.Parameters.AddWithValue("$previous", previous);
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var id = reader.GetString(0);
                        changedIds.Add(id);
                        if (reader.IsDBNull(1)) { _historyRows.Remove(id); continue; }
                        var start = ParseTime(reader.GetValue(4)) ?? DateTime.MinValue;
                        var end = ParseTime(reader.GetValue(5));
                        _historyRows[id] = new SessionDto
                        {
                            Id = id, ProcessName = Text(reader, 2), WindowTitle = Text(reader, 3),
                            StartTime = start, EndTime = end,
                            ManualSubject = reader.IsDBNull(6) ? null : reader.GetString(6),
                            DurationSeconds = Math.Max(0, ((end ?? DateTime.Now) - start).TotalSeconds)
                        };
                    }
                }
                else
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "SELECT Id,ProcessName,WindowTitle,StartTime,EndTime,ManualSubject FROM UsageSessions WHERE IsDeleted=0";
                    List<SessionDto> rows;
                    using (var reader = command.ExecuteReader()) rows = ReadSessions(reader, false);
                    _historyRows.Clear();
                    foreach (var row in rows) _historyRows[row.Id] = row;
                    _resolvedSettingsVersion = null;
                }
                transaction.Commit();
                _historyVersion = committedVersion;
                _rawSnapshot = _historyRows.Values.ToList();
                if (changedIds is not null) _pendingResolvedChanges.UnionWith(changedIds);
            }
            if (!resolve) return _rawSnapshot;
            if (_resolvedSettingsVersion != settingsVersion)
            {
                var resolved = ResolveSubjects(_rawSnapshot.Select(CloneSession).ToList());
                _resolvedRows.Clear();
                foreach (var row in resolved) _resolvedRows[row.Id] = row;
                _resolvedSettingsVersion = settingsVersion;
                _resolvedSnapshot = _resolvedRows.Values.ToList();
                _pendingResolvedChanges.Clear();
            }
            else if (_pendingResolvedChanges.Count > 0)
            {
                foreach (var id in _pendingResolvedChanges) _resolvedRows.Remove(id);
                var resolved = ResolveSubjects(_pendingResolvedChanges.Where(_historyRows.ContainsKey).Select(id => CloneSession(_historyRows[id])).ToList());
                foreach (var row in resolved) _resolvedRows[row.Id] = row;
                _resolvedSnapshot = _resolvedRows.Values.ToList();
                _pendingResolvedChanges.Clear();
            }
            return _resolvedSnapshot;
        }
    }
}
