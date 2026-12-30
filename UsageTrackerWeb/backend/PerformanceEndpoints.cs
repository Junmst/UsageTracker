using Microsoft.Data.Sqlite;
using UsageTrackerNative;

namespace UsageTrackerWeb;

internal static class PerformanceEndpoints
{
    internal static IResult Diagnostics(ReadOnlyStore store)
    {
        var indexes = new List<string>();
        if (store.DatabaseExists)
        {
            using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Mode=ReadOnly");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='UsageSessions' ORDER BY name";
            using var reader = command.ExecuteReader();
            while (reader.Read()) indexes.Add(reader.GetString(0));
        }
        return Results.Json(new
        {
            core = RustPerformanceCore.IsAvailable ? "rust" : "managed-fallback",
            assemblyVersion = typeof(ReadOnlyStore).Assembly.GetName().Version?.ToString(),
            dataVersion = store.GetDataSignature(), indexes
        });
    }
}
