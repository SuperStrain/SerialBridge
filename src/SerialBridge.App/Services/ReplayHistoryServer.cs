using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Logging;

namespace SerialBridge.App.Services;

/// <summary>Read-only history service. Loopback only; remote clients require an authenticated encrypted tunnel.</summary>
public sealed class ReplayHistoryServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;
    private readonly byte[] _token;
    private readonly SemaphoreSlim _slots = new(2);
    public ReplayHistoryServer(int port, string token)
    {
        if (port is < 1024 or > 65535 || string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Invalid history service configuration");
        _token = Encoding.UTF8.GetBytes(token);
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public void Start()
    {
        _listener.Start();
        _worker = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().WaitAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException) { break; }
            if (!_slots.Wait(0))
            {
                context.Response.StatusCode = 429;
                context.Response.Close();
                continue;
            }
            _ = Task.Run(async () => {
                try { await HandleAsync(context); }
                catch (Exception ex) { LogX.Warn("历史日志请求失败：" + ex.Message); }
                finally { context.Response.Close(); _slots.Release(); }
            });
        }
    }

    private async Task HandleAsync(HttpListenerContext c)
    {
        async Task Json(object value, int status = 200)
        {
            c.Response.StatusCode = status;
            c.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(c.Response.OutputStream, value, cancellationToken: _stop.Token);
        }
        var auth = c.Request.Headers["Authorization"] ?? "";
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) ||
            !CryptographicOperations.FixedTimeEquals(_token, Encoding.UTF8.GetBytes(auth[7..])))
        { await Json(new { error = "unauthorized" }, 401); return; }
        if (c.Request.HttpMethod != "GET") { await Json(new { error = "read_only" }, 405); return; }
        var path = c.Request.Url?.AbsolutePath;
        var mappings = AppServices.Manager.Mappings;
        if (path == "/api/v1/history/mappings")
        {
            await Json(mappings.Select(m => new { mapping_id = m.Config.Id, name = m.Config.Name, tcp_port = m.Config.ListenPort }));
            return;
        }
        var q = c.Request.QueryString;
        var mapping = Guid.TryParse(q["mapping_id"], out var id)
            ? mappings.FirstOrDefault(m => m.Config.Id == id)
            : int.TryParse(q["mapping_port"], out var port)
                ? mappings.FirstOrDefault(m => m.Config.ListenPort == port) : null;
        if (mapping is null) { await Json(new { error = "mapping_not_found" }, 404); return; }
        if (path == "/api/v1/history/range")
        {
            var r = ReplayQuery.GetRange(mapping);
            await Json(new { mapping_id = mapping.Config.Id, earliest_utc_ms = r.Earliest,
                latest_utc_ms = r.Latest, size_bytes = r.Bytes, retention_seconds = mapping.Config.DataLog.RetentionSeconds,
                recording = mapping.Capture?.State == CaptureState.Recording,
                dropped_blocks = mapping.Capture?.DroppedBlocks });
            return;
        }
        if (path is not ("/api/v1/history/read" or "/api/v1/history/search" or "/api/v1/history/events"))
        { await Json(new { error = "not_found" }, 404); return; }
        if (!long.TryParse(q["start"], out var start) || !long.TryParse(q["end"], out var end) || start > end ||
            start < -62135596800000L || end > 253402300799999L)
        { await Json(new { error = "invalid_range" }, 400); return; }
        int limit = int.TryParse(q["limit"], out var n) ? Math.Clamp(n, 1, 2000) : 500;
        int skip = int.TryParse(q["offset"], out var o) ? Math.Clamp(o, 0, int.MaxValue) : 0;
        var keyword = q["keyword"] ?? "";
        if (path.EndsWith("/search") && string.IsNullOrWhiteSpace(keyword))
        { await Json(new { error = "keyword_required" }, 400); return; }
        var keys = AppServices.Settings.General.ReplayKeywords.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        request.CancelAfter(TimeSpan.FromSeconds(30));
        var lines = new List<ReplayQuery.Line>();
        int bytes = 0, matched = 0;
        bool more = false;
        foreach (var line in ReplayQuery.Read(mapping, start, end, request.Token))
        {
            if (path.EndsWith("/search") && !line.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
            if (path.EndsWith("/events") && !keys.Any(k => line.Text.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
            if (matched++ < skip) continue;
            int size = Encoding.UTF8.GetByteCount(line.Text);
            if (lines.Count >= limit || (lines.Count > 0 && bytes + size > 512 * 1024)) { more = true; break; }
            lines.Add(line); bytes += size;
        }
        await Json(new { records = lines.Select(l => new { utc_ms = l.UtcMs, text = l.Text }),
            next_offset = more ? (long?)skip + lines.Count : null, truncated = more,
            effective_start = Math.Max(start, ReplayQuery.Cutoff(mapping)), end });
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Close();
        if (_worker is not null) await _worker;
    }
}
