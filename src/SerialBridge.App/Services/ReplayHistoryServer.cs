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
/// 只读历史日志服务：默认监听所有网卡（局域网访问）；关闭局域网访问后仅监听回环地址，
/// 任何访问都必须携带 Bearer 令牌。历史查询不占用实时串口客户端名额，
/// 也不接受任何设备控制语义（GET only、无路径参数）。
/// 基于 TcpListener 自实现极简 HTTP：HttpListener 的非回环前缀需要 netsh URL ACL
/// 授权，TcpListener 则无需管理员即可默认提供局域网访问。
/// </summary>
public sealed class ReplayHistoryServer : IAsyncDisposable
{
    private const int MaxConcurrentRequests = 2;
    private const int MaxResponseBytes = 512 * 1024;
    private const int MaxKeywordBytes = 256;
    private const int MaxHeaderBytes = 16 * 1024;

    private TcpListener? _listener;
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
    }

    public void Start()
    {
        _listener = new TcpListener(_remote ? IPAddress.Any : IPAddress.Loopback, _port);
        _listener.Start();
        if (_remote)
            LogX.Info("历史日志 API 已开启局域网访问（必须携带令牌认证）；原始 TCP 透传不提供加密，跨公网请使用加密隧道。");
        _worker = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener!;
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { break; }
            if (!_slots.Wait(0))
            {
                await SendAsync(client, 429, "{\"error\":\"too_many_requests\"}");
                client.Close();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleClientAsync(client); }
                catch (Exception ex) when (ex is not OperationCanceledException) { LogX.Warn("历史日志请求失败：" + ex.Message); }
                finally { try { client.Close(); } catch { } _slots.Release(); }
            });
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
        await HandleAsync(request, async (value, status) =>
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(value);
            await SendAsync(client, status, Encoding.UTF8.GetString(body));
        });
    }

    private async Task HandleAsync(HttpRequestData c, Func<object, int, Task> json)
    {
        var auth = c.AuthHeader;
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) ||
            !CryptographicOperations.FixedTimeEquals(_token, Encoding.UTF8.GetBytes(auth[7..])))
        { await json(new { error = "unauthorized" }, 401); return; }
        if (c.Method != "GET") { await json(new { error = "read_only" }, 405); return; }
        var path = c.Path;
        var mappings = AppServices.Manager.Mappings;
        if (path == "/api/v1/history/mappings")
        {
            await json(mappings.Select(m => new { mapping_id = m.Config.Id, name = m.Config.Name, tcp_port = m.Config.ListenPort }), 200);
            return;
        }
        var q = c.Query;
        var mapping = Guid.TryParse(q["mapping_id"], out var id)
            ? mappings.FirstOrDefault(m => m.Config.Id == id)
            : int.TryParse(q["mapping_port"], out var port)
                ? mappings.FirstOrDefault(m => m.Config.ListenPort == port) : null;
        if (mapping is null) { await json(new { error = "mapping_not_found" }, 404); return; }
        if (path == "/api/v1/history/range")
        {
            var r = ReplayQuery.GetRange(mapping);
            var gaps = ReplayQuery.GetGaps(mapping);
            await json(new
            {
                mapping_id = mapping.Config.Id,
                earliest_utc_ms = r.Earliest,
                latest_utc_ms = r.Latest,
                size_bytes = r.Bytes,
                evicted = r.Evicted,
                evicted_note = r.Evicted ? "早期日志已按存储容量淘汰" : "",
                capacity_bytes = (long)mapping.Config.DataLog.MaxStorageMB * 1024 * 1024,
                recording = mapping.Capture?.State == CaptureState.Recording,
                dropped_blocks = mapping.Capture?.DroppedBlocks ?? 0,
                gap_count = gaps.Count,
                gaps = gaps.Select(g => new { start_utc_ms = g.StartUtcMs, end_utc_ms = g.EndUtcMs }),
                missing_note = gaps.Count > 0
                    ? "earliest~latest 之间存在无记录区间（串口无输出、断开、停机或记录中断），不代表完整连续记录"
                    : "",
            }, 200);
            return;
        }
        if (path is not ("/api/v1/history/read" or "/api/v1/history/search"))
        { await json(new { error = "not_found" }, 404); return; }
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
            if (string.IsNullOrWhiteSpace(keyword)) { await json(new { error = "keyword_required" }, 400); return; }
            match = BuildKeywordMatch(keyword, useRegex, caseSensitive);
            if (match is null) { await json(new { error = "invalid_regex" }, 400); return; }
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
                bool hit = path.EndsWith("/search") ? match!(line.Text) : true;   // /read 不过滤
                if (!hit) continue;
                if (matched++ < skip) continue;
                var size = Encoding.UTF8.GetByteCount(line.Text);
                if (lines.Count >= limit || (lines.Count > 0 && bytes + size > MaxResponseBytes)) { more = true; break; }
                lines.Add(new
                {
                    utc_ms = line.UtcMs,
                    text = line.Text,
                    text_with_timestamp = withTimestamp ? ReplayQuery.Format(line, true) : (string?)null,
                });
                bytes += size;
            }
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            // 30 秒查询超时：返回已收集的部分结果并标注截断
            more = true;
        }
        await json(new
        {
            records = lines,
            next_offset = more ? (long?)skip + lines.Count : null,
            truncated = more,
            truncated_note = more ? "结果被截断（达到分页/输出上限或查询超时），可用 offset 续读" : "",
            effective_start = start,
            end,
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
                return text => { try { return regex.IsMatch(text); } catch (RegexMatchTimeoutException) { return false; } };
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
            if (end >= 0) return Encoding.ASCII.GetString(bytes, 0, end + 4);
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
            404 => "Not Found",
            405 => "Method Not Allowed",
            429 => "Too Many Requests",
            _ => "Internal Server Error",
        };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n");
        var stream = client.GetStream();
        await stream.WriteAsync(head, CancellationToken.None);
        await stream.WriteAsync(body, CancellationToken.None);
        await stream.FlushAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener?.Stop();
        if (_worker is not null) await _worker;
    }
}
