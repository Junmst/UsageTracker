using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace UsageTrackerWeb;

// HTTP and JSON transport only. All /api/stats business calculations execute in Rust.
internal sealed class RustStatisticsHost(string dataDirectory, int port) : IDisposable
{
    private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(60) };
    private readonly SemaphoreSlim _startup = new(1, 1);
    private Process? _process;
    private bool _ready;
    private bool _disposed;

    private async Task EnsureStarted(CancellationToken cancellationToken)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RustStatisticsHost));
        if (_ready && _process is { HasExited: false }) return;
        await _startup.WaitAsync(cancellationToken);
        try
        {
            if (_ready && _process is { HasExited: false }) return;
            if (_process is { HasExited: true }) { _process.Dispose(); _process = null; }
            var executable = Path.Combine(AppContext.BaseDirectory, "shiji_stats.exe");
            if (!File.Exists(executable)) throw new InvalidOperationException("Rust statistics executable is missing; rebuild the complete distribution.");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, WorkingDirectory = AppContext.BaseDirectory };
            start.ArgumentList.Add("--managed-stdio");
            start.ArgumentList.Add("--port"); start.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--data-dir"); start.ArgumentList.Add(dataDirectory);
            _process ??= Process.Start(start) ?? throw new InvalidOperationException("Cannot start Rust statistics backend.");
            // Wait with a bounded readiness check; do not accidentally accept an unrelated port owner.
            for (var attempt = 0; attempt < 40; attempt++)
            {
                if (_process.HasExited) throw new InvalidOperationException("Rust statistics process exited before becoming ready.");
                try
                {
                    var health = await _client.GetFromJsonAsync<JsonElement>("/health", cancellationToken);
                    if (health.TryGetProperty("pid", out var pid) && pid.GetInt32() == _process.Id)
                    { _ready = true; return; }
                }
                catch (HttpRequestException) { }
                await Task.Delay(100, cancellationToken);
            }
            throw new TimeoutException("Rust statistics backend is not ready.");
        }
        finally { _startup.Release(); }
    }

    public async Task<IResult> Forward(HttpContext context)
    {
        try
        {
            await EnsureStarted(context.RequestAborted);
            var path = context.Request.Path.Value!["/api/stats".Length..] + context.Request.QueryString;
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (context.Request.Headers.TryGetValue("Origin", out var origin)) request.Headers.TryAddWithoutValidation("Origin", origin.ToString());
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            var body = await response.Content.ReadAsStringAsync(context.RequestAborted);
            return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(499); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            WebDiagnostics.Write("rust.forward", "host", ex.Message, ex.StackTrace ?? "");
            return Results.Problem("Rust 统计服务暂不可用，请重试；没有将失败当成零统计。", statusCode: (int)HttpStatusCode.ServiceUnavailable);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        _process?.Dispose();
        _client.Dispose();
    }
}
