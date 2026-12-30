using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace UsageTrackerWeb;

internal static class WebDiagnostics
{
    private static readonly object Sync = new();
    private static readonly Queue<Entry> Entries = new();
    private static string? _path;
    private static DateTime _minute = DateTime.UtcNow;
    private static int _clientCount;
    private const long MaxFileBytes = 2 * 1024 * 1024;

    internal sealed record Entry(DateTime Timestamp, string Kind, string Page, string Message, string Stack);
    internal sealed record SnapshotPayload(string? Version, string? LogPath, Entry[] Entries);

    public static void Initialize(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "web-diagnostics.log");
        Write("host.start", "shell", $"Web {typeof(WebDiagnostics).Assembly.GetName().Version}", "");
    }

    public static void Write(string kind, string page, string message, string stack)
    {
        var entry = new Entry(DateTime.Now, Clip(kind, 40), Clip(page, 80), Clip(message, 1000), Clip(stack, 6000));
        lock (Sync)
        {
            Entries.Enqueue(entry);
            while (Entries.Count > 100) Entries.Dequeue();
            try
            {
                // Keep this diagnostic file bounded without deleting or rotating user files.
                if (_path is not null && (!File.Exists(_path) || new FileInfo(_path).Length < MaxFileBytes))
                    File.AppendAllText(_path, JsonSerializer.Serialize(entry) + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static SnapshotPayload Snapshot()
    {
        lock (Sync) return new SnapshotPayload(typeof(WebDiagnostics).Assembly.GetName().Version?.ToString(), _path, Entries.ToArray());
    }

    public static async Task<IResult> Receive(HttpContext context)
    {
        if (context.Request.ContentLength is null or > 16384) return Results.StatusCode(413);
        lock (Sync)
        {
            if ((DateTime.UtcNow - _minute).TotalMinutes >= 1) { _minute = DateTime.UtcNow; _clientCount = 0; }
            if (++_clientCount > 60) return Results.StatusCode(429);
        }
        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, new JsonDocumentOptions { MaxDepth = 5 }, context.RequestAborted);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Results.BadRequest();
            string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            Write(Text("kind"), Text("page"), Text("message"), Text("stack"));
            return Results.NoContent();
        }
        catch (JsonException) { return Results.BadRequest(); }
    }

    private static string Clip(string value, int length) => value.Length > length ? value[..length] : value;
}
