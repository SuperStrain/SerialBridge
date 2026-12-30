using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Collections.Specialized;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Logging;

namespace SerialBridge.App.Services;

/// <summary>
/// 只读历史日志服务：默认监听所有 IPv4 网卡；关闭局域网访问后仅监听回环地址，
/// 任何访问都必须携带 Bearer 令牌。历史查询不占用实时串口客户端名额，
/// 也不接受任何设备控制语义（GET only、无路径参数）。
/// 基于 TcpListener 自实现极简 HTTP：HttpListener 的非回环前缀需要 netsh URL ACL
/// 授权，TcpListener 则无需管理员即可提供局域网访问。
/// 并发查询槽在读完请求头并通过鉴权之后才占用：未认证、畸形、空闲的连接都不占槽，
/// 槽满时请求已读完，429 不会因带着未读数据关闭（触发 RST）而丢失。
/// </summary>
public sealed class ReplayHistoryServer : IAsyncDisposable
{
    private const int MaxConcurrentRequests = 2;
    private const int MaxConnections = 64;               // 同时保持的连接数上限（含未认证与空闲连接）
    private const int MaxResponseBytes = 512 * 1024;
    private const int MaxKeywordBytes = 256;
    private const int MaxHeaderBytes = 16 * 1024;

    private TcpListener? _listener;
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;
    private byte[] _token;                              // 运行中可更换（UpdateToken），读写都经 Volatile
    private readonly SemaphoreSlim _slots = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private int _connections;
    private readonly bool _remote;
    private readonly int _port;
    private readonly object _cursorGate = new();
    private readonly Dictionary<string, HistoryCursor> _cursors = new();
    private const int MaxCursors = 4;
    private static readonly TimeSpan CursorLifetime = TimeSpan.FromSeconds(60);
    private Timer? _cursorTimer;

    private sealed record SearchRow(ReplayQuery.Line Line, bool IsMatch, bool Emit = true);

    private sealed class HistoryCursor : IDisposable
    {
        public required Guid MappingId { get; init; }
        public required byte[] AuthToken { get; init; }
        public required string Signature { get; init; }
        public required IEnumerator<SearchRow> Reader { get; init; }
        public required CancellationTokenSource Lifetime { get; init; }
        public required long Start { get; init; }
        public required long End { get; init; }
        public required ReplayQuery.Range Available { get; init; }
        public SearchRow? Pending { get; set; }
        public DateTimeOffset Expires { get; set; }
        public void Dispose()
        {
            Lifetime.Cancel();
            try { Reader.Dispose(); }
            finally { Lifetime.Dispose(); }
        }
    }

    private void ExpireCursors()
    {
        lock (_cursorGate)
        {
            foreach (var key in _cursors.Where(p => p.Value.Expires <= DateTimeOffset.UtcNow)
                .Select(p => p.Key).ToArray())
            {
                var cursor = _cursors[key];
                _cursors.Remove(key);
                cursor.Dispose();
            }
        }
    }

    private string? SaveCursor(HistoryCursor cursor)
    {
        lock (_cursorGate)
        {
            // 容量判断前先回收已过期游标：定时器是 5 秒粒度，TTL 刚到期的
            // 游标若不及时剔除，会挤占名额导致新分页查询被误标 cursor_capacity。
            foreach (var staleKey in _cursors.Where(p => p.Value.Expires <= DateTimeOffset.UtcNow)
                .Select(p => p.Key).ToArray())
            {
                var stale = _cursors[staleKey];
                _cursors.Remove(staleKey);
                stale.Dispose();
            }
            if (_stop.IsCancellationRequested || _cursors.Count >= MaxCursors ||
                !ReferenceEquals(cursor.AuthToken, Volatile.Read(ref _token))) return null;
            string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            cursor.Expires = DateTimeOffset.UtcNow + CursorLifetime;
            _cursors.Add(key, cursor);
            return key;
        }
    }

    private void DiscardCursor(string key)
    {
        lock (_cursorGate)
        {
            if (_cursors.Remove(key, out var cursor)) cursor.Dispose();
        }
    }

    private HistoryCursor? TakeCursor(string key)
    {
        lock (_cursorGate)
        {
            if (!_cursors.Remove(key, out var cursor)) return null;
            if (cursor.Expires > DateTimeOffset.UtcNow) return cursor;
            cursor.Dispose();
            return null;
        }
    }

    public ReplayHistoryServer(int port, string token, bool remoteAccess = true)
    {
        if (port is < 1024 or > 65535 || string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Invalid history service configuration");
        _token = Encoding.UTF8.GetBytes(token);
        _remote = remoteAccess;
        _port = port;
    }

    /// <summary>更换访问令牌，立即生效：之后到达的请求只接受新令牌（设置页“重新生成”）。</summary>
    public void UpdateToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Invalid history service configuration");
        lock (_cursorGate)
        {
            Volatile.Write(ref _token, Encoding.UTF8.GetBytes(token));
            ClearCursors();
        }
    }

    /// <summary>监听绑定是否已成功（异步绑定重试完成后置位）。</summary>
    public volatile bool IsBound;
    /// <summary>绑定重试耗尽后的最终失败原因（null = 未失败）。</summary>
    public volatile string? BindError;

    public void Start()
    {
        // 端口被占时有限重试（异步，不阻塞启动）：覆盖强杀后旧监听句柄短暂
        // 存活的竞态。监听套接字保持默认独占语义——两个实例不会共享端口。
        // 重试耗尽后明确记录失败（IsBound=false + BindError），设置页如实反映，
        // 不静默失败，也不影响串口映射等其他功能。
        _worker = Task.Run(async () =>
        {
            SocketException? lastBindError = null;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    _listener = new TcpListener(_remote ? IPAddress.Any : IPAddress.Loopback, _port);
                    _listener.Start();
                    IsBound = true;
                    break;
                }
                catch (SocketException ex) when (
                    ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable)
                {
                    lastBindError = ex;
                    if (attempt >= 9)
                    {
                        BindError = $"端口 {_port} 绑定失败：{ex.Message}（端口被占用，重试 9 次未成功）";
                        LogX.Error("历史日志服务：" + BindError);
                        _listener = null;
                        return;
                    }
                    _listener = null;
                    if (attempt == 0)
                        LogX.Warn($"历史日志服务端口 {_port} 暂被占用，重试绑定中（最多约 5 秒）…");
                    await Task.Delay(500);
                    if (_stop.IsCancellationRequested) return;   // 停止期间不再重试
                }
            }
            if (_remote)
                LogX.Info("历史日志 API 已开启局域网访问（必须携带令牌认证）；原始 TCP 透传不提供加密，跨公网请使用加密隧道。");
            await AcceptLoopAsync();
        });
        _cursorTimer = new Timer(_ => ExpireCursors(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener!;
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { break; }
            if (Interlocked.Increment(ref _connections) > MaxConnections)
            {
                Interlocked.Decrement(ref _connections);
                client.Close();   // 只为限制资源占用，超出的连接不回应
                continue;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    // 并发查询槽在读完请求头并通过鉴权后才占用（见 HandleClientAsync），这里只限制
    // 同时保持的连接数，避免大量空闲连接无界占用内存。
    private async Task ServeAsync(TcpClient client)
    {
        try { await HandleClientAsync(client); }
        catch (Exception ex) when (ex is not OperationCanceledException) { LogX.Warn("历史日志请求失败：" + ex.Message); }
        finally
        {
            try { client.Close(); } catch { }
            Interlocked.Decrement(ref _connections);
        }
    }

    private readonly record struct HttpRequestData(string Path, NameValueCollection Query, string AuthHeader, string Method);

    private async Task HandleClientAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        using var link = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        link.CancelAfter(TimeSpan.FromSeconds(15));

        // 读取请求头（上限 16KB），超时/断开即关闭连接
        var head = await ReadHeadAsync(stream, link.Token)
            .WaitAsync(TimeSpan.FromSeconds(15), link.Token);

        var line = head.Split("\r\n")[0];
        var parts = line.Split(' ');
        if (parts.Length < 2) { await SendAsync(client, 400, "{\"error\":\"bad_request\"}"); return; }
        var method = parts[0];
        var target = parts[1];

        string auth = "";
        foreach (var header in head.Split("\r\n").Skip(1))
        {
            var sep = header.IndexOf(':');
            if (sep > 0 && header[..sep].Trim().Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                auth = header[(sep + 1)..].Trim();
        }

        int hash = target.IndexOf('?');
        var path = hash >= 0 ? target[..hash] : target;
        var queryText = hash >= 0 ? target[(hash + 1)..] : "";
        var query = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in queryText.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            query[WebUtility.UrlDecode(key)] = WebUtility.UrlDecode(eq >= 0 ? pair[(eq + 1)..] : "");
        }

        var request = new HttpRequestData(path, query, auth, method);

        // 鉴权与只读检查在占用并发槽之前完成：未认证、畸形、空闲的连接都不占槽；
        // 并发槽满时请求头已读完，连接上没有未读数据，429 不会在关闭时丢失。
        if (client.Client.RemoteEndPoint is IPEndPoint peer && AppServices.Blacklist.IsBlocked(peer.Address))
        { await SendAsync(client, 403, "{\"error\":\"ip_blocked\"}"); return; }
        var authToken = Volatile.Read(ref _token);
        if (!Authorized(request.AuthHeader, authToken)) { await SendAsync(client, 401, "{\"error\":\"unauthorized\"}"); return; }
        if (request.Method != "GET") { await SendAsync(client, 405, "{\"error\":\"read_only\"}"); return; }
        if (!_slots.Wait(0)) { await SendThenCloseAsync(client, 429, "{\"error\":\"too_many_requests\"}"); return; }
        using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        // This single-request HTTP service treats peer EOF as cancellation;
        // clients must keep the connection open until the response is received.
        var monitor = MonitorConnectionAsync(client.Client, disconnected);
        try
        {
            await HandleAsync(request, async (value, status) =>
            {
                disconnected.Token.ThrowIfCancellationRequested();
                var body = JsonSerializer.SerializeToUtf8Bytes(value);
                if (body.Length > MaxResponseBytes)
                {
                    // A cursor page must not be published when the response is rejected.
                    using var parsed = JsonDocument.Parse(body);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object &&
                        parsed.RootElement.TryGetProperty("next_cursor", out var continuation) &&
                        continuation.ValueKind == JsonValueKind.String && continuation.GetString() is string key)
                        DiscardCursor(key);
                    await SendAsync(client, 413, "{\"error\":\"response_too_large\"}");
                }
                else
                    await SendAsync(client, status, Encoding.UTF8.GetString(body));
            }, disconnected.Token, authToken);
        }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            if (!disconnected.IsCancellationRequested)
                await SendAsync(client, 500, "{\"error\":\"history_read_failed\"}");
        }
        finally
        {
            disconnected.Cancel();
            try { await monitor; }
            finally { _slots.Release(); }
        }

    }

    private static async Task MonitorConnectionAsync(Socket socket, CancellationTokenSource disconnected)
    {
        try
        {
            while (!disconnected.IsCancellationRequested)
            {
                await Task.Delay(250, disconnected.Token);
                if (socket.Poll(0, SelectMode.SelectError) ||
                    (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)! != 0 ||
                    (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0))
                {
                    disconnected.Cancel();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        { disconnected.Cancel(); }
    }

    private static bool Authorized(string auth, byte[] token) =>
        auth.StartsWith("Bearer ", StringComparison.Ordinal) &&
            CryptographicOperations.FixedTimeEquals(token, Encoding.UTF8.GetBytes(auth[7..]));

    private async Task HandleAsync(HttpRequestData c, Func<object, int, Task> json, CancellationToken clientToken, byte[] authToken)
    {
        // 鉴权与只读检查已在占用并发槽之前完成（HandleClientAsync）
        var path = c.Path;
        if (path == "/api/v1/history/capabilities")
        {
            await json(new
            {
                software_version = AppServices.AppVersion,
                api_version = "1.1",
                endpoints = new[] { "mappings", "range", "read", "search", "stats", "tail", "context", "capabilities" },
                pagination = new[] { "offset", "cursor" },
                cursor_ttl_seconds = 60,
                max_idle_cursors = MaxCursors,
                max_reverse_spool_bytes = ReverseSpoolLimit,
                max_concurrent_requests = MaxConcurrentRequests,
                max_page_records = 2000,
                max_response_bytes = MaxResponseBytes,
                query_timeout_ms = 30000,
                regex_timeout_ms = 200,
                read_only = true,
                time_basis = "line_start",
                raw_bytes_time_basis = "received",
                relative_time_max_days = 365,
                max_search_terms = 16,
                max_keyword_utf8_bytes = MaxKeywordBytes,
                max_search_context_lines = 100,
                max_stats_buckets = 256,
                parameters = new
                {
                    mappings = Array.Empty<string>(), range = new[] { "mapping_id", "mapping_port", "summary", "include_gaps", "gap_limit", "gap_offset", "min_gap_ms", "start", "end", "include_loss" },
                    read = new[] { "mapping_id", "mapping_port", "start", "end", "last", "anchor", "pagination", "cursor", "offset", "order", "limit", "max_bytes", "timestamp" },
                    search = new[] { "mapping_id", "mapping_port", "start", "end", "last", "anchor", "pagination", "cursor", "offset", "order", "limit", "max_bytes", "timestamp", "keyword", "keywords", "exclude", "operator", "regex", "case", "count_only", "before_lines", "after_lines", "max_matches" },
                    stats = new[] { "mapping_id", "mapping_port", "start", "end", "last", "anchor", "keyword", "keywords", "case", "buckets" },
                    tail = new[] { "mapping_id", "mapping_port", "before", "limit", "max_records", "max_bytes" },
                    context = new[] { "mapping_id", "mapping_port", "record_id", "utc_ms", "before_lines", "after_lines", "max_records", "max_bytes" },
                    capabilities = Array.Empty<string>()
                },
                features = new[] { "record_id", "line_completeness", "query_status", "max_bytes", "relative_time", "statistics", "tail", "context", "keyword_boolean", "count_only", "search_context", "max_matches", "descending", "range_summary" }
            }, 200);
            return;
        }
        if (path == "/api/v1/history/mappings")
        {
            await json(AppServices.Manager.Mappings.Select(m => new
                {
                    mapping_id = m.Config.Id, name = m.Config.Name, tcp_port = m.Config.ListenPort,
                    serial_port = m.Config.PortName, baud_rate = m.Config.BaudRate,
                    mapping_state = m.State.ToString(), running = m.IsRunning,
                    history_enabled = m.Config.DataLog.Enabled,
                    recording = m.Capture?.State == CaptureState.Recording,
                    recording_state = m.Capture?.State.ToString(),
                    history_store_exists = File.Exists(Path.Combine(m.Config.DataLog.ReplayDirectory(m.Config.Id), "index.db"))
                }), 200);
            return;
        }
        // 先判断路由再解析映射：未知路径不应报成 mapping_not_found
        if (path is not ("/api/v1/history/range" or "/api/v1/history/read" or "/api/v1/history/search" or "/api/v1/history/stats" or "/api/v1/history/tail" or "/api/v1/history/context"))
        { await json(new { error = "not_found" }, 404); return; }
        var q = c.Query;
        var mappings = AppServices.Manager.Mappings;
        var mapping = Guid.TryParse(q["mapping_id"], out var id)
            ? mappings.FirstOrDefault(m => m.Config.Id == id)
            : int.TryParse(q["mapping_port"], out var port)
                ? mappings.FirstOrDefault(m => m.Config.ListenPort == port) : null;
        if (mapping is null) { await json(new { error = "mapping_not_found" }, 404); return; }
        if (path == "/api/v1/history/range")
        {
            await WriteRangeAsync(mapping, q, json);
            return;
        }
        var available = ReplayQuery.GetRange(mapping, readOnly: true);
        if (q["cursor"] is null && q["last"] is { } relative)
        {
            if (relative.Length < 2 || !long.TryParse(relative[..^1], out var duration) ||
                duration <= 0 || duration > 365L * 24 * 3600 ||
                relative[^1] is not ('s' or 'm' or 'h' or 'd') ||
                q["anchor"] is not (null or "now" or "latest"))
            { await json(new { error = "invalid_relative_time" }, 400); return; }
            long factor = relative[^1] switch { 's' => 1000L, 'm' => 60000L, 'h' => 3600000L, _ => 86400000L };
            if (duration > 365L * 86400000 / factor || q["start"] is not null || q["end"] is not null)
            { await json(new { error = "invalid_relative_time" }, 400); return; }
            var anchor = q["anchor"] == "latest" ? available.Latest : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (anchor is null) { await json(new { error = "no_history" }, 404); return; }
            q["start"] = (anchor.Value - duration * factor).ToString(System.Globalization.CultureInfo.InvariantCulture);
            q["end"] = anchor.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (path.EndsWith("/tail") || path.EndsWith("/context"))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(clientToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await WriteNeighborhoodAsync(mapping, path, q, available, timeout.Token, json);
            return;
        }
        if (q["pagination"] is not (null or "offset" or "cursor"))
        { await json(new { error = "invalid_pagination" }, 400); return; }
        if (q["order"] is not (null or "asc" or "desc"))
        { await json(new { error = "invalid_order" }, 400); return; }
        if ((path.EndsWith("/read") || path.EndsWith("/search")) &&
            (q["pagination"] == "cursor" || q["cursor"] is not null || q["order"] == "desc" ||
             (path.EndsWith("/search") && (q["before_lines"] is not null || q["after_lines"] is not null || q["max_matches"] is not null))))
        {
            await WriteCursorPageAsync(mapping, path, q, available, json, clientToken, authToken);
            return;
        }
        if (!long.TryParse(q["start"], out var start) || !long.TryParse(q["end"], out var end) || start > end ||
            start < -62135596800000L || end > 253402300799999L)
        { await json(new { error = "invalid_range" }, 400); return; }
        int limit = int.TryParse(q["limit"], out var n) ? Math.Clamp(n, 1, 2000) : 500;
        int skip = int.TryParse(q["offset"], out var o) ? Math.Clamp(o, 0, int.MaxValue) : 0;
        var keyword = q["keyword"] ?? "";
        if (Encoding.UTF8.GetByteCount(keyword) > MaxKeywordBytes)
        { await json(new { error = "keyword_too_long" }, 400); return; }
        bool useRegex = q["regex"] is "1" or "true";
        bool caseSensitive = q["case"] is "1" or "true";
        bool withTimestamp = q["timestamp"] is "1" or "true";
        Func<string, bool>? match = null;
        if (path.EndsWith("/search"))
        {
            var terms = q["keywords"] is string keys
                ? keys.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : string.IsNullOrWhiteSpace(keyword) ? Array.Empty<string>() : new[] { keyword };
            var exclude = (q["exclude"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (terms.Length == 0 || terms.Length + exclude.Length > 16 ||
                terms.Concat(exclude).Any(t => Encoding.UTF8.GetByteCount(t) > MaxKeywordBytes) ||
                q["operator"] is not (null or "and" or "or"))
            { await json(new { error = "invalid_keywords" }, 400); return; }
            var includes = terms.Select(t => BuildKeywordMatch(t, useRegex, caseSensitive)).ToArray();
            var excludes = exclude.Select(t => BuildKeywordMatch(t, useRegex, caseSensitive)).ToArray();
            if (includes.Concat(excludes).Any(m => m is null))
            { await json(new { error = "invalid_regex" }, 400); return; }
            match = text => (q["operator"] == "and"
                ? includes.All(m => m!(text)) : includes.Any(m => m!(text))) &&
                !excludes.Any(m => m!(text));
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(clientToken);
        request.CancelAfter(TimeSpan.FromSeconds(30));
        if (path.EndsWith("/stats"))
        {
            await WriteStatsAsync(mapping, q, start, end, available, request.Token, json);
            return;
        }
        var lines = new List<object>();
        int bytes = 0;
        int outputLimit = int.TryParse(q["max_bytes"], out var cap) ? Math.Clamp(cap, 4096, MaxResponseBytes) : MaxResponseBytes;
        string? reason = null;
        long matched = 0;
        bool countOnly = path.EndsWith("/search") && q["count_only"] is "1" or "true";
        bool more = false;

        try
        {
            foreach (var line in ReplayQuery.Read(mapping, start, end, request.Token, strict: true, snapshot: available.Snapshot))
            {
                // 正则逐行执行（每行最长 200 ms），取消只在记录之间被观察到；逐行检查让
                // 30 秒上限对响应时间同样有效（Skill 脚本等待响应的上限是 35 秒）。
                if (request.IsCancellationRequested) throw new OperationCanceledException(request.Token);
                bool hit = path.EndsWith("/search") ? match!(line.Text) : true;   // /read 不过滤
                if (!hit) continue;
                if (matched++ < skip || countOnly) continue;
                var row = new
                {
                    utc_ms = line.UtcMs,
                    record_id = line.RecordId,
                    complete = line.Complete,
                    text = line.Text,
                    text_with_timestamp = withTimestamp ? ReplayQuery.Format(line, true) : (string?)null,
                };
                var size = JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
                if (lines.Count >= limit || bytes + size > outputLimit - 2048)
                {
                    more = true;
                    reason = lines.Count >= limit ? "page_limit" :
                        lines.Count == 0 ? "record_too_large" : "response_limit";
                    break;
                }
                lines.Add(row);
                bytes += size;
            }
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            // 30 秒查询超时：返回已收集的部分结果并标注截断
            more = true;
            reason = "query_timeout";
        }
        catch (RegexMatchTimeoutException)
        {
            more = true;
            reason = "regex_timeout";
        }
        catch (IOException)
        {
            more = true;
            reason = "data_read_error";
        }
        bool canContinue = lines.Count > 0 && reason is ("page_limit" or "response_limit" or "query_timeout");
        await json(new
        {
            records = lines,
            returned_count = lines.Count,
            matched_count = countOnly ? (long?)matched : null,
            next_offset = canContinue ? (long?)skip + lines.Count : null,
            truncated = more,
            truncated_reason = reason,
            truncated_note = reason ?? "",
            status = more || available.HasMissingData || (available.Evicted &&
                (available.Earliest is null || start < available.Earliest.Value)) ? "partial" : "complete",
            requested_start = start,
            requested_end = end,
            effective_start = available.Earliest.HasValue && available.Latest.HasValue &&
                start <= available.Latest.Value && end >= available.Earliest.Value
                ? (long?)Math.Max(start, available.Earliest.Value) : null,
            effective_end = available.Earliest.HasValue && available.Latest.HasValue &&
                start <= available.Latest.Value && end >= available.Earliest.Value
                ? (long?)Math.Min(end, available.Latest.Value) : null,
            known_missing_data = available.HasMissingData,
            persisted_dropped_blocks = available.DroppedBlocks,
            persisted_dropped_bytes = available.DroppedBytes,
            evicted = available.Evicted,
            end,
        }, 200);
    }

    private static Task WriteRangeAsync(SerialBridge.Core.Bridge.MappingRuntime mapping,
        NameValueCollection q, Func<object, int, Task> json)
    {
        // Existing callers (including older scripts passing unrelated options) get the original envelope.
        bool summary = q["summary"] is "1" or "true";
        bool details = q["include_gaps"] is "1" or "true";
        bool includeLoss = q["include_loss"] is "1" or "true";
        if (q["summary"] is not (null or "0" or "false" or "1" or "true"))
            return json(new { error = "invalid_summary" }, 400);
        int limit = 50, offset = 0;
        long from = long.MinValue, to = long.MaxValue, minimum = 60000;
        if (summary && (q["include_gaps"] is not (null or "0" or "false" or "1" or "true") ||
            q["include_loss"] is not (null or "0" or "false" or "1" or "true") ||
            (q["start"] is null) != (q["end"] is null) ||
            q["start"] is not null && (!long.TryParse(q["start"], out from) || !long.TryParse(q["end"], out to) || from > to) ||
            q["min_gap_ms"] is not null && (!long.TryParse(q["min_gap_ms"], out minimum) || minimum < 60000) ||
            q["gap_limit"] is not null && (!details || !int.TryParse(q["gap_limit"], out limit) || limit is < 1 or > 2000) ||
            q["gap_offset"] is not null && (!details || !int.TryParse(q["gap_offset"], out offset) || offset < 0)))
            return json(new { error = "invalid_gap_query" }, 400);

        var r = ReplayQuery.GetRange(mapping, readOnly: true);
        var gaps = ReplayQuery.GetGaps(mapping, capturedRange: r);
        var loss = r.Snapshot?.LossIntervals ?? Array.Empty<ReplaySegmentIndex.Loss>();
        var result = new Dictionary<string, object?>
        {
            ["mapping_id"] = mapping.Config.Id,
            ["earliest_utc_ms"] = r.Earliest, ["latest_utc_ms"] = r.Latest,
            ["size_bytes"] = r.Bytes, ["evicted"] = r.Evicted, ["known_missing_data"] = r.HasMissingData,
            ["storage_revision"] = r.Revision,
            ["evicted_note"] = r.Evicted ? "早期日志已按存储容量淘汰" : "",
            ["capacity_bytes"] = (long)mapping.Config.DataLog.MaxStorageMB * 1024 * 1024,
            ["recording"] = mapping.Capture?.State == CaptureState.Recording,
            ["dropped_blocks"] = mapping.Capture?.DroppedBlocks ?? 0,
            ["persisted_dropped_blocks"] = r.DroppedBlocks, ["persisted_dropped_bytes"] = r.DroppedBytes,
            ["gap_count"] = gaps.Count,
            ["missing_note"] = gaps.Count > 0
                ? "earliest~latest 之间存在无记录区间（串口无输出、断开、停机或记录中断），不代表完整连续记录" : ""
        };
        if (!summary || includeLoss || loss.Count <= 5)
            result["loss_intervals"] = loss.Select(l => new
            {
                first_utc_ms = l.FirstUtcMs, last_utc_ms = l.LastUtcMs, blocks = l.Blocks, bytes = l.Bytes
            });
        static object Describe(ReplayQuery.Gap gap) => new { start_utc_ms = gap.StartUtcMs, end_utc_ms = gap.EndUtcMs };
        if (!summary)
        {
            result["gaps"] = gaps.Select(Describe);
            return json(result, 200);
        }

        // Keep the summary bounded. Only materialize the requested page, even for long quiet histories.
        var page = new List<object>();
        ReplayQuery.Gap? longest = null;
        int count = 0, longCount = 0;
        foreach (var gap in gaps)
        {
            long duration = gap.EndUtcMs - gap.StartUtcMs;
            if (gap.StartUtcMs > to || gap.EndUtcMs < from || duration < minimum) continue;
            if (duration >= 300000) longCount++;
            if (longest is null || duration > longest.EndUtcMs - longest.StartUtcMs) longest = gap;
            if (details && count >= offset && page.Count < limit) page.Add(Describe(gap));
            count++;
        }
        result["gap_threshold_ms"] = minimum;
        result["filtered_gap_count"] = count;
        result["gaps_ge_5min"] = longCount;
        result["longest_gap"] = longest is null ? null : Describe(longest);
        result["gaps_included"] = details;
        if (details)
        {
            result["gaps"] = page;
            result["gap_offset"] = offset;
            result["next_gap_offset"] = offset + page.Count < count ? offset + page.Count : null;
        }
        result["loss_interval_count"] = loss.Count;
        if (!result.ContainsKey("loss_intervals"))
        {
            result["loss_first_utc_ms"] = loss.Min(l => l.FirstUtcMs);
            result["loss_last_utc_ms"] = loss.Max(l => l.LastUtcMs);
        }
        return json(result, 200);
    }

    // Delay emission by the requested leading context so overlapping hit
    // windows are merged without returning a line twice, including across pages.
    private static IEnumerable<SearchRow> SelectContext(IEnumerable<ReplayQuery.Line> source,
        Func<string, CancellationToken, bool> match, int before, int after, CancellationToken ct)
    {
        var pending = new Queue<(SearchRow Row, bool Covered)>();
        int trailing = 0;
        foreach (var line in source)
        {
            ct.ThrowIfCancellationRequested();
            bool hit = match(line.Text, ct);
            ct.ThrowIfCancellationRequested();
            bool covered = hit || trailing > 0;
            if (trailing > 0) trailing--;
            if (hit)
            {
                trailing = after;
                int count = pending.Count;
                for (int i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var prior = pending.Dequeue();
                    pending.Enqueue((prior.Row, true));
                }
            }
            pending.Enqueue((new SearchRow(line, hit), covered));
            while (pending.Count > before)
            {
                ct.ThrowIfCancellationRequested();
                var entry = pending.Dequeue();
                yield return entry.Row with { Emit = entry.Covered };
            }
        }
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var entry = pending.Dequeue();
            yield return entry.Row with { Emit = entry.Covered };
        }
    }

    // Decode forward exactly once, preserving cross-block line boundaries.
    // The temporary spool stores each selected row followed by its byte length,
    // allowing backwards traversal without a memory-resident offset index.
    private const long ReverseSpoolLimit = 64L * 1024 * 1024;
    private sealed class ReverseSpoolLimitException : IOException { }

    private static IEnumerable<SearchRow> ReverseRows(IEnumerable<SearchRow> source, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), "serialbridge-history-" + Guid.NewGuid().ToString("N"));
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.DeleteOnClose);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        foreach (var row in source)
        {
            ct.ThrowIfCancellationRequested();
            if (!row.Emit) continue;
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(row);
            if (stream.Position + data.Length + sizeof(int) > ReverseSpoolLimit)
                throw new ReverseSpoolLimitException();
            writer.Write(data);
            writer.Write(data.Length);
        }
        writer.Flush();
        long position = stream.Length;
        while (position > 0)
        {
            ct.ThrowIfCancellationRequested();
            stream.Position = position - sizeof(int);
            int length = reader.ReadInt32();
            position -= sizeof(int) + length;
            stream.Position = position;
            yield return JsonSerializer.Deserialize<SearchRow>(reader.ReadBytes(length))
                ?? throw new IOException("Invalid reverse spool row");
        }
    }

    private static IEnumerable<SearchRow> OrderedRows(IEnumerable<ReplayQuery.Line> source,
        Func<string, CancellationToken, bool> match, int before, int after, bool descending, CancellationToken ct)
    {
        var selected = SelectContext(source, match, before, after, ct);
        return descending ? ReverseRows(selected, ct) : selected;
    }

    private async Task WriteCursorPageAsync(SerialBridge.Core.Bridge.MappingRuntime mapping,
        string path, NameValueCollection q, ReplayQuery.Range available, Func<object, int, Task> json, CancellationToken clientToken, byte[] authToken)
    {
        if (q["offset"] is not (null or "0"))
        { await json(new { error = "cursor_offset_conflict" }, 400); return; }

        string[] signatureKeys = ["keyword", "keywords", "exclude", "operator", "regex", "case", "count_only", "before_lines", "after_lines", "max_matches", "order"];
        string signature = JsonSerializer.Serialize(new
        {
            path, format = mapping.Config.DataLog.Format, encoding = mapping.Config.DataLog.TextEncoding,
            directory = mapping.Config.DataLog.ReplayDirectory(mapping.Config.Id),
            filters = signatureKeys.Select(k => q[k]).ToArray()
        });
        Func<string, CancellationToken, bool> match = (_, _) => true;
        if (path.EndsWith("/search"))
        {
            var terms = q["keywords"] is string keys
                ? keys.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : string.IsNullOrWhiteSpace(q["keyword"]) ? Array.Empty<string>() : new[] { q["keyword"]! };
            var excludes = (q["exclude"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (terms.Length == 0 || terms.Length + excludes.Length > 16 ||
                terms.Concat(excludes).Any(t => Encoding.UTF8.GetByteCount(t) > MaxKeywordBytes) ||
                q["operator"] is not (null or "and" or "or"))
            { await json(new { error = "invalid_keywords" }, 400); return; }
            bool regex = q["regex"] is "1" or "true", sensitive = q["case"] is "1" or "true";
            var positive = terms.Select(t => BuildKeywordMatch(t, regex, sensitive)).ToArray();
            var negative = excludes.Select(t => BuildKeywordMatch(t, regex, sensitive)).ToArray();
            if (positive.Concat(negative).Any(m => m is null))
            { await json(new { error = "invalid_regex" }, 400); return; }
            bool requireAll = q["operator"] == "and";
            match = (text, ct) =>
            {
                bool Matches(Func<string, bool>? predicate)
                {
                    ct.ThrowIfCancellationRequested();
                    bool result = predicate!(text);
                    ct.ThrowIfCancellationRequested();
                    return result;
                }
                return (requireAll ? positive.All(Matches) : positive.Any(Matches)) &&
                    !negative.Any(Matches);
            };
        }

        int before = int.TryParse(q["before_lines"], out var beforeCount) ? Math.Clamp(beforeCount, 0, 100) : 0;
        int after = int.TryParse(q["after_lines"], out var afterCount) ? Math.Clamp(afterCount, 0, 100) : 0;
        bool onlyCount = path.EndsWith("/search") && q["count_only"] is "1" or "true";
        if (onlyCount) before = after = 0;
        bool descending = q["order"] == "desc";
        HistoryCursor cursor;
        if (q["cursor"] is string key)
        {
            var existing = TakeCursor(key);
            if (existing is null)
            { await json(new { error = "cursor_expired_or_invalid" }, 409); return; }
            cursor = existing;
            if (!ReferenceEquals(cursor.AuthToken, authToken) || cursor.MappingId != mapping.Config.Id || cursor.Signature != signature ||
                (q["start"] is not null && q["start"] != cursor.Start.ToString(System.Globalization.CultureInfo.InvariantCulture)) ||
                (q["end"] is not null && q["end"] != cursor.End.ToString(System.Globalization.CultureInfo.InvariantCulture)) ||
                available.CaptureGeneration != cursor.Available.CaptureGeneration ||
                available.Revision != cursor.Available.Revision ||
                available.Earliest != cursor.Available.Earliest ||
                available.HasMissingData != cursor.Available.HasMissingData ||
                available.Evicted != cursor.Available.Evicted)
            {
                cursor.Dispose();
                await json(new { error = "cursor_invalidated" }, 409); return;
            }
        }
        else
        {
            if (!long.TryParse(q["start"], out var start) || !long.TryParse(q["end"], out var end) ||
                start > end || start < -62135596800000L || end > 253402300799999L)
            { await json(new { error = "invalid_range" }, 400); return; }
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            cursor = new HistoryCursor
            {
                MappingId = mapping.Config.Id, AuthToken = authToken, Signature = signature, Lifetime = lifetime,
                Start = start, End = end, Available = available,
                Reader = OrderedRows(ReplayQuery.Read(mapping, start, Math.Min(end, available.Latest ?? (start - 1)),
                    lifetime.Token, strict: true, snapshot: available.Snapshot, resumable: true),
                    match, before, after, descending && !onlyCount, lifetime.Token).GetEnumerator()
            };
        }

        int limit = int.TryParse(q["limit"], out var n) ? Math.Clamp(n, 1, 2000) : 500;
        int cap = int.TryParse(q["max_bytes"], out var b) ? Math.Clamp(b, 4096, MaxResponseBytes) : MaxResponseBytes;
        bool timestamp = q["timestamp"] is "1" or "true";
        var rows = new List<object>();
        long matches = 0;
        int maxMatches = int.TryParse(q["max_matches"], out var mm) ? Math.Clamp(mm, 1, 1000000) : 1000000;
        int bytes = 0;
        string? reason = null, next = null;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        using var clientRegistration = clientToken.Register(cursor.Lifetime.Cancel);
        // Forward context prefetch and reverse preparation can both spend the
        // deadline inside MoveNext. Arm the timer for every page, never while idle.
        cursor.Lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (true)
            {
                clientToken.ThrowIfCancellationRequested();
                if (elapsed.ElapsedMilliseconds >= 30000) { reason = "query_timeout"; break; }
                if (cursor.Pending is null)
                {
                    if (!cursor.Reader.MoveNext()) break;
                    cursor.Pending = cursor.Reader.Current;
                 }
                var selected = cursor.Pending!;
                var line = selected.Line;
                if (!selected.Emit) { cursor.Pending = null; continue; }
                if (selected.IsMatch && matches >= maxMatches) { reason = "match_limit"; break; }
                if (onlyCount) { if (selected.IsMatch) matches++; cursor.Pending = null; continue; }
                var row = new { utc_ms = line.UtcMs, record_id = line.RecordId, complete = line.Complete,
                    text = line.Text, is_match = selected.IsMatch, text_with_timestamp = timestamp ? ReplayQuery.Format(line, true) : null };
                int size = JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
                if (rows.Count >= limit || bytes + size > cap - 2048)
                {
                    reason = rows.Count >= limit ? "page_limit" : rows.Count == 0 ? "record_too_large" : "response_limit";
                    break;
                }
                rows.Add(row);
                bytes += size;
                if (selected.IsMatch) matches++;
                cursor.Pending = null;
            }
        }
        catch (RegexMatchTimeoutException) { reason = "regex_timeout"; }
        catch (OperationCanceledException) { reason = clientToken.IsCancellationRequested ? "query_cancelled" : "query_timeout"; }
        catch (ReverseSpoolLimitException) { reason = "reverse_spool_limit"; }
        catch (IOException) { reason = "data_read_error"; }
        catch
        {
            clientRegistration.Dispose();
            cursor.Dispose();
            throw;
        }
        cursor.Lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        clientRegistration.Dispose();
        // A cancelled iterator cannot be resumed safely; do not issue a cursor.
        if (cursor.Lifetime.IsCancellationRequested && !clientToken.IsCancellationRequested)
            reason ??= "query_timeout";
        if (clientToken.IsCancellationRequested)
        {
            cursor.Dispose();
            clientToken.ThrowIfCancellationRequested();
        }
        // Check destructive changes again after reading, including a clear or
        // eviction that happened within the current segment.
        ReplayQuery.Range current;
        try { current = ReplayQuery.GetRange(mapping, readOnly: true); }
        catch
        {
            cursor.Dispose();
            throw;
        }
        if (!ReferenceEquals(authToken, Volatile.Read(ref _token)))
        {
            cursor.Dispose();
            await json(new { error = "unauthorized" }, 401);
            return;
        }
        if (current.CaptureGeneration != cursor.Available.CaptureGeneration ||
            current.Revision != cursor.Available.Revision ||
            current.HasMissingData != cursor.Available.HasMissingData ||
            current.Evicted != cursor.Available.Evicted)
        {
            cursor.Dispose();
            await json(new { error = "cursor_invalidated" }, 409);
            return;
        }
        if (!cursor.Lifetime.IsCancellationRequested && reason is ("page_limit" or "response_limit" or "query_timeout" or "record_too_large" or "match_limit"))
        {
            next = SaveCursor(cursor);
            if (next is null) reason = "cursor_capacity";
        }
        if (next is null) cursor.Dispose();
        var snapshot = cursor.Available;
        bool loss = snapshot.HasMissingData || (snapshot.Evicted &&
            (snapshot.Earliest is null || cursor.Start < snapshot.Earliest.Value));
        try
        {
            await json(new
            {
                records = rows, returned_count = rows.Count, matched_count = matches,
                next_cursor = next, next_offset = (long?)null,
                order = descending ? "desc" : "asc",
                status = reason is null && !loss ? "complete" : "partial",
                truncated = reason is not null, truncated_reason = reason, truncated_note = reason ?? "",
                requested_start = cursor.Start, requested_end = cursor.End,
                known_missing_data = snapshot.HasMissingData, evicted = snapshot.Evicted,
                persisted_dropped_blocks = snapshot.DroppedBlocks, persisted_dropped_bytes = snapshot.DroppedBytes,
                effective_start = snapshot.Earliest is long first && snapshot.Latest is long last &&
                    first <= cursor.End && last >= cursor.Start ? (long?)Math.Max(first, cursor.Start) : null,
                effective_end = snapshot.Earliest is long first2 && snapshot.Latest is long last2 &&
                    first2 <= cursor.End && last2 >= cursor.Start ? (long?)Math.Min(last2, cursor.End) : null,
                end = cursor.End
            }, 200);
        }
        catch
        {
            // The client never received the continuation. Release its resources now.
            if (next is not null) DiscardCursor(next);
            throw;
        }
    }

    private void ClearCursors()
    {
        lock (_cursorGate)
        {
            foreach (var cursor in _cursors.Values) cursor.Dispose();
            _cursors.Clear();
        }
    }

    private static async Task WriteNeighborhoodAsync(SerialBridge.Core.Bridge.MappingRuntime mapping,
        string path, NameValueCollection q, ReplayQuery.Range available, CancellationToken ct,
        Func<object, int, Task> json)
    {
        int Limit(string key, int fallback) => int.TryParse(q[key], out var n) ? Math.Clamp(n, 0, 2000) : fallback;
        var rows = new List<ReplayQuery.Line>();
        string? reason = null;
        bool found = false;
        int anchorIndex = -1;
        try
        {
            if (path.EndsWith("/tail"))
            {
                long anchor = available.Latest.GetValueOrDefault() + 1;
                if (q["before"] is string value && !long.TryParse(value, out anchor))
                { await json(new { error = "invalid_anchor" }, 400); return; }
                if (anchor < -62135596800000L || anchor > 253402300800000L)
                { await json(new { error = "invalid_anchor" }, 400); return; }
                rows.AddRange(ReplayQuery.ReadLastLines(mapping, anchor, Limit("limit", 100), ct, strict: true, capturedRange: available));
            }
            else
            {
                string? id = q["record_id"];
                long time = 0;
                if (id is null && !long.TryParse(q["utc_ms"], out time))
                { await json(new { error = "anchor_required" }, 400); return; }
                int before = Limit("before_lines", 20), afterLimit = Limit("after_lines", 20);
                // ID 包含行首所在分段。从该段附近寻找锚点，前置行不足才回扩。
                if (available.Earliest is long start && available.Latest is long end)
                {
                    if (id is not null)
                    {
                        if (id.Length < 33 || id[32] != ':' || !Guid.TryParseExact(id.AsSpan(0, 32), "N", out var segmentId) ||
                            available.Snapshot?.Segments.FirstOrDefault(s => s.Id == segmentId) is not { } segment)
                        { await json(new { error = "record_not_found" }, 404); return; }
                        time = segment.FirstUtcMs;
                    }
                    if (time > end) { await json(new { error = "record_not_found" }, 404); return; }
                    time = Math.Max(start, time);
                    long lookback = 60_000;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        rows.Clear();
                        found = false;
                        anchorIndex = -1;
                        var preceding = new Queue<ReplayQuery.Line>();
                        long scanStart = before == 0 ? time : Math.Max(start, time - lookback);
                        int after = afterLimit;
                        foreach (var line in ReplayQuery.Read(mapping, scanStart, end, ct, strict: true, snapshot: available.Snapshot))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!found)
                            {
                                if (id is not null ? line.RecordId == id : line.UtcMs >= time)
                                {
                                    found = true;
                                    rows.AddRange(preceding);
                                    anchorIndex = rows.Count;
                                    rows.Add(line);
                                    if (after == 0) break;
                                }
                                else if (before > 0)
                                {
                                    if (preceding.Count == before) preceding.Dequeue();
                                    preceding.Enqueue(line);
                                }
                            }
                            else
                            {
                                rows.Add(line);
                                if (--after == 0) break;
                            }
                        }
                        if (!found || preceding.Count >= before || scanStart <= start) break;
                        lookback = lookback > (time - start) / 4 ? time - start + 1 : lookback * 4;
                    }
                }
                if (!found) { await json(new { error = "record_not_found" }, 404); return; }
            }
        }
        catch (OperationCanceledException) { reason = "query_timeout"; }
        catch (IOException) { reason = "data_read_error"; }
        int budget = Limit("max_records", 2000);
        int maxBytes = int.TryParse(q["max_bytes"], out var cap) ? Math.Clamp(cap, 4096, MaxResponseBytes) : MaxResponseBytes;
        var records = new List<object>();
        int bytes = 0;
        if (found && anchorIndex >= 0)
        {
            // Reserve the anchor first, then admit contiguous nearest context
            // on each side. Return the selected window in chronological order.
            var selected = new SortedDictionary<int, object>();
            bool TryAdd(int index)
            {
                var line = rows[index];
                var row = new { utc_ms = line.UtcMs, record_id = line.RecordId, complete = line.Complete, text = line.Text };
                int size = JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
                if (selected.Count >= budget || bytes + size > maxBytes - 2048) return false;
                selected.Add(index, row);
                bytes += size;
                return true;
            }
            if (!TryAdd(anchorIndex))
            {
                // A zero record budget or an oversized anchor cannot be
                // satisfied without violating the caller's explicit limits.
                reason ??= budget == 0 ? "response_limit" : "record_too_large";
            }
            else
            {
                int left = anchorIndex - 1, right = anchorIndex + 1;
                while (selected.Count < budget && (left >= 0 || right < rows.Count))
                {
                    if (left >= 0)
                    {
                        if (TryAdd(left)) left--;
                        else left = -1;
                    }
                    if (right < rows.Count)
                    {
                        if (TryAdd(right)) right++;
                        else right = rows.Count;
                    }
                }
                if (selected.Count < rows.Count) reason ??= "response_limit";
            }
            records.AddRange(selected.Values);
        }
        else
        {
            // tail 的预算从最新行开始分配，最终仍按时间正序返回连续的尾部。
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                var line = rows[i];
                var row = new { utc_ms = line.UtcMs, record_id = line.RecordId, complete = line.Complete, text = line.Text };
                int size = JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
                if (records.Count >= budget || bytes + size > maxBytes - 2048)
                { reason ??= "response_limit"; break; }
                records.Add(row);
                bytes += size;
            }
            records.Reverse();
        }
        await json(new
        {
            records, returned_count = records.Count, status = reason == null && !available.HasMissingData && !available.Evicted ? "complete" : "partial",
            truncated = reason != null, truncated_reason = reason,
            known_missing_data = available.HasMissingData, evicted = available.Evicted,
            anchor_found = path.EndsWith("/context") ? (bool?)found : null,
            persisted_dropped_blocks = available.DroppedBlocks, persisted_dropped_bytes = available.DroppedBytes
        }, 200);
    }

    private static async Task WriteStatsAsync(SerialBridge.Core.Bridge.MappingRuntime mapping,
        NameValueCollection q, long start, long end, ReplayQuery.Range available,
        CancellationToken ct, Func<object, int, Task> json)
    {
        int bucketCount = int.TryParse(q["buckets"], out var n) ? Math.Clamp(n, 1, 256) : 1;
        string[] terms = (q["keywords"] ?? q["keyword"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length > 16 || terms.Any(t => Encoding.UTF8.GetByteCount(t) > MaxKeywordBytes))
        { await json(new { error = "invalid_keywords" }, 400); return; }
        var counts = new long[terms.Length];
        var first = new long?[terms.Length];
        var last = new long?[terms.Length];
        var density = new long[bucketCount];
        var hits = terms.Select(_ => new long[bucketCount]).ToArray();
        var raw = new long[bucketCount];
        var bucketFirst = terms.Select(_ => new long?[bucketCount]).ToArray();
        var bucketLast = terms.Select(_ => new long?[bucketCount]).ToArray();
        int Bucket(long utc) => (int)Math.Clamp((utc - start) / (double)(end - start + 1) * bucketCount, 0, bucketCount - 1);
        long total = 0, incomplete = 0;
        string? reason = null;
        var comparison = q["case"] is "1" or "true" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        try
        {
            // Raw and decoded counters observe exactly the same segment traversal.
            foreach (var line in ReplayQuery.Read(mapping, start, Math.Min(end, available.Latest ?? (start - 1)), ct,
                (utc, length) => raw[Bucket(utc)] += length, strict: true, snapshot: available.Snapshot))
            {
                ct.ThrowIfCancellationRequested();
                int bucket = Bucket(line.UtcMs);
                if (!line.Complete) { incomplete++; continue; }
                total++;
                density[bucket]++;
                for (int i = 0; i < terms.Length; i++)
                {
                    if (!line.Text.Contains(terms[i], comparison)) continue;
                    counts[i]++;
                    hits[i][bucket]++;
                    bucketFirst[i][bucket] = bucketFirst[i][bucket] is long bf ? Math.Min(bf, line.UtcMs) : line.UtcMs;
                    bucketLast[i][bucket] = bucketLast[i][bucket] is long bl ? Math.Max(bl, line.UtcMs) : line.UtcMs;
                    first[i] = first[i] is long a ? Math.Min(a, line.UtcMs) : line.UtcMs;
                    last[i] = last[i] is long b ? Math.Max(b, line.UtcMs) : line.UtcMs;
                }
            }
        }
        catch (OperationCanceledException) { reason = "query_timeout"; }
        catch (IOException) { reason = "data_read_error"; }
        bool complete = reason == null && !available.HasMissingData &&
            !(available.Evicted && (available.Earliest is null || start < available.Earliest.Value));
        await json(new
        {
            status = complete ? "complete" : "partial",
            truncated = reason != null, truncated_reason = reason,
            known_missing_data = available.HasMissingData, evicted = available.Evicted,
            requested_start = start, requested_end = end,
            effective_start = available.Earliest is long firstTime && available.Latest is long lastTime &&
                firstTime <= end && lastTime >= start ? (long?)Math.Max(start, firstTime) : null,
            effective_end = available.Earliest is long firstTime2 && available.Latest is long lastTime2 &&
                firstTime2 <= end && lastTime2 >= start ? (long?)Math.Min(end, lastTime2) : null,
            gap_count = ReplayQuery.GetGaps(mapping, capturedRange: available)
                .Count(g => g.StartUtcMs <= end && g.EndUtcMs >= start),
            total_lines = total, incomplete_lines = incomplete,
            raw_bytes = raw.Sum(), raw_bytes_by_bucket = raw,
            bucket_count = bucketCount, lines_by_bucket = density,
            keywords = terms.Select((term, i) => new
            {
                keyword = term, matching_lines = counts[i], first_utc_ms = first[i],
                last_utc_ms = last[i], matches_by_bucket = hits[i],
                first_utc_ms_by_bucket = bucketFirst[i], last_utc_ms_by_bucket = bucketLast[i]
            }),
            persisted_dropped_blocks = available.DroppedBlocks,
            persisted_dropped_bytes = available.DroppedBytes,
            loss_intervals = (available.Snapshot?.LossIntervals ?? Array.Empty<SerialBridge.Core.Capture.ReplaySegmentIndex.Loss>()).Where(l => l.FirstUtcMs <= end && l.LastUtcMs >= start)
                .Select(l => new { first_utc_ms = l.FirstUtcMs, last_utc_ms = l.LastUtcMs, blocks = l.Blocks, bytes = l.Bytes }),
            counting_method = "complete_lines; literal keyword matches counted once per line; inclusive line start time; raw bytes by receive time"
        }, 200);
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
                    TimeSpan.FromMilliseconds(200));
                return text => regex.IsMatch(text);
            }
            catch (Exception ex) when (ex is ArgumentException or RegexParseException)
            {
                return null;
            }
        }
        return text => text.Contains(keyword, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>读取请求头（直到空行），上限 16KB；连接被关闭时抛出异常。</summary>
    private static async Task<string> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var data = new MemoryStream();
        while (true)
        {
            if (data.Length > MaxHeaderBytes)
                throw new InvalidOperationException("request header too large");
            int n = await stream.ReadAsync(buffer, ct);
            if (n == 0) throw new EndOfStreamException("connection closed");
            data.Write(buffer, 0, n);
            var bytes = data.GetBuffer();
            int end = IndexOfHeaderEnd(bytes, (int)data.Length);
            if (end >= 0)
            {
                if (end + 4 > MaxHeaderBytes)
                    throw new InvalidOperationException("request header too large");
                return Encoding.ASCII.GetString(bytes, 0, end + 4);
            }
        }
    }

    private static int IndexOfHeaderEnd(byte[] buffer, int length)
    {
        var tail = "\r\n\r\n"u8;
        for (var i = 0; i + tail.Length <= length; i++)
        {
            var match = true;
            for (var j = 0; j < tail.Length && match; j++)
                match = buffer[i + j] == tail[j];
            if (match) return i;
        }
        return -1;
    }

    /// <summary>发送 JSON 响应并关闭连接（HTTP/1.1 + Connection: close，最简语义）。</summary>
    private static async Task SendAsync(TcpClient client, int status, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var reason = status switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            409 => "Conflict",
            413 => "Content Too Large",
            429 => "Too Many Requests",
            _ => "Internal Server Error",
        };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            (status == 429 ? "Retry-After: 1\r\n" : "") +
            "Connection: close\r\n\r\n");
        var stream = client.GetStream();
        using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(head, sendTimeout.Token);
        await stream.WriteAsync(body, sendTimeout.Token);
        await stream.FlushAsync(sendTimeout.Token);
    }

    /// <summary>写出响应后等对端关闭再释放连接。带着未读数据直接 Close 时 TCP 栈会发送
    /// RST 并丢弃尚未发出的响应，客户端只能看到连接被重置。</summary>
    internal static async Task SendThenCloseAsync(TcpClient client, int status, string json)
    {
        // Shutdown 之后 TcpClient 不再视为已连接，GetStream 会抛 InvalidOperationException；
        // 先取好流，之后一直用同一个实例。
        var stream = client.GetStream();
        await SendAsync(client, status, json);
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var buffer = new byte[4096];
            while (await stream.ReadAsync(buffer, drain.Token) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        { /* 对端已断开或等待超时：响应已写出，直接关闭 */ }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _cursorTimer?.Dispose();
        ClearCursors();
        _listener?.Stop();
        if (_worker is not null) await _worker;
    }
}
