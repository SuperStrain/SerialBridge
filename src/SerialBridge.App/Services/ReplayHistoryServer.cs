using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Logging;

namespace SerialBridge.App.Services;

/// <summary>
/// 只读历史日志服务：默认仅监听回环地址；显式启用远程访问后监听所有网卡，
/// 任何访问都必须携带 Bearer 令牌。历史查询不占用实时串口客户端名额，
/// 也不接受任何设备控制语义（GET only、无路径参数）。
/// </summary>
public sealed class ReplayHistoryServer : IAsyncDisposable
{
    private const int MaxConcurrentRequests = 2;
    private const int MaxResponseBytes = 512 * 1024;
    private const int MaxKeywordBytes = 256;

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;
    private readonly byte[] _token;
    private readonly SemaphoreSlim _slots = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly bool _remote;
    private readonly int _port;

    public ReplayHistoryServer(int port, string token, bool remoteAccess = false)
    {
        if (port is < 1024 or > 65535 || string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Invalid history service configuration");
        _token = Encoding.UTF8.GetBytes(token);
        _remote = remoteAccess;
        _port = port;
        // Windows 上非回环前缀需要 URL ACL 授权，启动失败时降级为回环监听。
        _listener.Prefixes.Add(_remote ? $"http://+:{port}/" : $"http://127.0.0.1:{port}/");
    }

    public void Start()
    {
        try
        {
            _listener.Start();
        }
        catch (HttpListenerException) when (_remote)
        {
            LogX.Warn("历史日志 API 远程监听失败（缺少 netsh URL ACL 授权），已回退为本机 127.0.0.1 访问。");
            _listener.Prefixes.Clear();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();
            return;
        }
        if (_remote)
            LogX.Warn("历史日志 API 已开启远程访问（必须携带令牌认证）；原始 TCP 透传不提供加密，远程访问请使用 HTTPS 或可信加密网络。");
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
                catch (Exception ex) when (ex is not OperationCanceledException) { LogX.Warn("历史日志请求失败：" + ex.Message); }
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
            var gaps = ReplayQuery.GetGaps(mapping);
            await Json(new
            {
                mapping_id = mapping.Config.Id,
                earliest_utc_ms = r.Earliest,
                latest_utc_ms = r.Latest,
                size_bytes = r.Bytes,
                retention_seconds = mapping.Config.DataLog.RetentionSeconds,
                capacity_bytes = (long)mapping.Config.DataLog.MaxStorageMB * 1024 * 1024,
                recording = mapping.Capture?.State == CaptureState.Recording,
                dropped_blocks = mapping.Capture?.DroppedBlocks ?? 0,
                gap_count = gaps.Count,
                gaps = gaps.Select(g => new { start_utc_ms = g.StartUtcMs, end_utc_ms = g.EndUtcMs }),
                missing_note = gaps.Count > 0
                    ? "earliest~latest 之间存在无记录区间（串口无输出、断开、停机或记录中断），不代表完整连续记录"
                    : "",
            });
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
        if (Encoding.UTF8.GetByteCount(keyword) > MaxKeywordBytes)
        { await Json(new { error = "keyword_too_long" }, 400); return; }
        bool useRegex = q["regex"] is "1" or "true";
        bool caseSensitive = q["case"] is "1" or "true";
        bool withTimestamp = q["timestamp"] is "1" or "true";
        Func<string, bool>? match = null;
        if (path.EndsWith("/search"))
        {
            if (string.IsNullOrWhiteSpace(keyword)) { await Json(new { error = "keyword_required" }, 400); return; }
            match = BuildKeywordMatch(keyword, useRegex, caseSensitive);
            if (match is null) { await Json(new { error = "invalid_regex" }, 400); return; }
        }
        ReplayRuleMatcher? eventsMatcher = null;
        if (path.EndsWith("/events"))
        {
            eventsMatcher = ReplayRuleMatcher.Create(AppServices.Settings.General.ReplayRules.Where(r => r.Enabled));
            if (eventsMatcher is null) { await Json(new { records = Array.Empty<object>(), next_offset = (long?)null, truncated = false }); return; }
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        request.CancelAfter(TimeSpan.FromSeconds(30));
        var lines = new List<object>();
        long bytes = 0;
        int matched = 0;
        bool more = false;
        try
        {
            foreach (var line in ReplayQuery.Read(mapping, start, end, request.Token))
            {
                bool hit;
                string? ruleName = null;
                if (path.EndsWith("/events"))
                {
                    ruleName = eventsMatcher!.FirstMatch(line.Text)?.Pattern;
                    hit = ruleName is not null;
                }
                else if (path.EndsWith("/search"))
                {
                    hit = match!(line.Text);
                }
                else hit = true;   // /read 不过滤
                if (!hit) continue;
                if (matched++ < skip) continue;
                var size = Encoding.UTF8.GetByteCount(line.Text);
                if (lines.Count >= limit || (lines.Count > 0 && bytes + size > MaxResponseBytes)) { more = true; break; }
                lines.Add(new
                {
                    utc_ms = line.UtcMs,
                    text = line.Text,
                    text_with_timestamp = withTimestamp ? ReplayQuery.Format(line, true) : (string?)null,
                    rule = ruleName,
                });
                bytes += size;
            }
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            // 30 秒查询超时：返回已收集的部分结果并标注截断
            more = true;
        }
        await Json(new
        {
            records = lines,
            next_offset = more ? (long?)skip + lines.Count : null,
            truncated = more,
            truncated_note = more ? "结果被截断（达到分页/输出上限或查询超时），可用 offset 续读" : "",
            effective_start = Math.Max(start, ReplayQuery.Cutoff(mapping)),
            end,
        });
    }

    /// <summary>关键词匹配：普通字符串（默认忽略大小写）或 .NET 正则（限时执行）。</summary>
    private static Func<string, bool>? BuildKeywordMatch(string keyword, bool useRegex, bool caseSensitive)
    {
        if (useRegex)
        {
            try
            {
                var regex = new Regex(keyword,
                    caseSensitive ? RegexOptions.CultureInvariant : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    ReplayRuleMatcher.RegexTimeout);
                return text => { try { return regex.IsMatch(text); } catch (RegexMatchTimeoutException) { return false; } };
            }
            catch (Exception ex) when (ex is ArgumentException or RegexParseException)
            {
                return null;
            }
        }
        return text => text.Contains(keyword, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Close();
        if (_worker is not null) await _worker;
    }
}
