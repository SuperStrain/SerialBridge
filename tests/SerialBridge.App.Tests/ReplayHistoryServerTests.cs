using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SerialBridge.App.Services;
using Xunit;

namespace SerialBridge.App.Tests;

/// <summary>
/// 历史日志服务的 HTTP 行为（回环地址上的真实监听）：鉴权先于路由、未知路径的错误码、
/// 空闲连接不占并发查询槽。
/// </summary>
public sealed class ReplayHistoryServerTests
{
    private const string Token = "unit-test-token";

    private static async Task<string> SendAsync(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0) response.Write(buffer, 0, read);
        return Encoding.UTF8.GetString(response.ToArray());
    }

    private static string Get(string path, bool withToken = true, string method = "GET") =>
        $"{method} {path} HTTP/1.1\r\nHost: localhost\r\n" +
        (withToken ? $"Authorization: Bearer {Token}\r\n" : "") + "Connection: close\r\n\r\n";

    [Fact]
    public async Task UnknownPath_ReportsNotFound_NotMissingMapping()
    {
        var port = FreePort();
        await using var server = new ReplayHistoryServer(port, Token, remoteAccess: false);
        server.Start();

        var response = await SendAsync(port, Get("/api/v1/history/unknown"));

        Assert.StartsWith("HTTP/1.1 404 Not Found", response);
        Assert.EndsWith("{\"error\":\"not_found\"}", response);
    }

    [Fact]
    public async Task UnknownPathWithoutToken_IsRejectedBeforeRouting()
    {
        var port = FreePort();
        await using var server = new ReplayHistoryServer(port, Token, remoteAccess: false);
        server.Start();

        var response = await SendAsync(port, Get("/api/v1/history/unknown", withToken: false));

        Assert.StartsWith("HTTP/1.1 401 Unauthorized", response);
        Assert.EndsWith("{\"error\":\"unauthorized\"}", response);
    }

    [Fact]
    public async Task IdleConnections_DoNotBlockAuthenticatedRequests()
    {
        var port = FreePort();
        await using var server = new ReplayHistoryServer(port, Token, remoteAccess: false);
        server.Start();
        // 两条不发送任何数据的连接：不得占用并发查询槽。未知路径同样要先拿到
        // 并发槽才会被处理，得到 404（而不是 429 或连接被重置）即说明槽未被占用。
        var idle = new[] { new TcpClient(), new TcpClient() };
        try
        {
            foreach (var client in idle) await client.ConnectAsync(IPAddress.Loopback, port);
            var response = await SendAsync(port, Get("/api/v1/history/unknown"));
            Assert.StartsWith("HTTP/1.1 404 Not Found", response);
        }
        finally
        {
            foreach (var client in idle) client.Dispose();
        }
    }

    [Fact]
    public async Task RejectedResponse_IsDelivered_ThenWaitsForPeerClose()
    {
        // 并发槽满时的 429 路径：写出响应、半关闭发送方向，再等对端关闭（带着未读数据直接
        // Close 会触发 RST 丢掉响应）。Shutdown 之后不能再调用 TcpClient.GetStream()。
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () => accepted.SetResult(await listener.AcceptTcpClientAsync()));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var serverSide = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var serving = ReplayHistoryServer.SendThenCloseAsync(serverSide, 429, "{\"error\":\"too_many_requests\"}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await client.GetStream().ReadAsync(buffer, timeout.Token)) > 0) response.Write(buffer, 0, read);
        await serving.WaitAsync(TimeSpan.FromSeconds(5));   // 不抛异常：对端正常关闭

        const string body = "{\"error\":\"too_many_requests\"}";
        Assert.Equal("HTTP/1.1 429 Too Many Requests\r\nContent-Type: application/json; charset=utf-8\r\n" +
                     $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nRetry-After: 1\r\nConnection: close\r\n\r\n{body}",
            Encoding.ASCII.GetString(response.ToArray()));
    }

    [Fact]
    public async Task UpdateToken_TakesEffectImmediately_OldTokenStopsWorking()
    {
        // 设置页“重新生成”令牌后，运行中的服务必须立即换用新令牌：旧令牌随即失效，
        // 新令牌马上可用，不需要重启应用。用未知路径区分：令牌有效时 404，无效时 401。
        var port = FreePort();
        await using var server = new ReplayHistoryServer(port, Token, remoteAccess: false);
        server.Start();

        server.UpdateToken("rotated-token");

        Assert.StartsWith("HTTP/1.1 401 Unauthorized", await SendAsync(port, Get("/api/v1/history/unknown")));
        Assert.StartsWith("HTTP/1.1 404 Not Found",
            await SendAsync(port, Get("/api/v1/history/unknown").Replace(Token, "rotated-token")));
    }

    [Fact]
    public async Task UpdateToken_RejectsBlankToken()
    {
        // 空白令牌会让所有请求都通过不了鉴权，等于把服务关掉；拒绝更换，保留原令牌。
        var port = FreePort();
        await using var server = new ReplayHistoryServer(port, Token, remoteAccess: false);
        server.Start();

        Assert.Throws<ArgumentException>(() => server.UpdateToken(" "));

        Assert.StartsWith("HTTP/1.1 404 Not Found", await SendAsync(port, Get("/api/v1/history/unknown")));
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
