using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FastDM.Core;

public sealed record BrowserDownloadRequest(
    string Url,
    string? FileName,
    Dictionary<string, string> ExtraHeaders);

public sealed class BridgeServer : IDisposable
{
    public const int DefaultMaxRequestBodyBytes = 1024 * 1024; // 1 MB

    private readonly Func<BrowserDownloadRequest, object> _onDownload;
    private readonly Func<object> _onPing;
    private readonly Func<string?>? _tokenProvider;
    private readonly Func<object>? _configProvider;
    private readonly Func<string, bool>? _isSiteBlocked;
    private readonly int _maxRequestBodyBytes;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public int Port { get; private set; }
    public bool IsRunning => _listener?.IsListening == true;

    public BridgeServer(
        Func<BrowserDownloadRequest, object> onDownload,
        Func<object> onPing,
        Func<string?>? tokenProvider = null,
        Func<object>? configProvider = null,
        Func<string, bool>? isSiteBlocked = null,
        int maxRequestBodyBytes = DefaultMaxRequestBodyBytes)
    {
        _onDownload = onDownload;
        _onPing = onPing;
        _tokenProvider = tokenProvider;
        _configProvider = configProvider;
        _isSiteBlocked = isSiteBlocked;
        _maxRequestBodyBytes = Math.Max(1024, maxRequestBodyBytes);
    }

    public void Start(int port)
    {
        Stop();
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        Port = port;
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        _listener = listener;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => ListenLoopAsync(listener, _cts.Token));
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
            _listener?.Close();
        }
        catch
        {
            // 忽略关闭异常
        }
        finally
        {
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
        }
    }

    private async Task ListenLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync();
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(ctx), CancellationToken.None);
        }
    }

    public static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return true; // 无 Origin 的本机 CLI/测试工具放行
        var o = origin.Trim();
        return o.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
               o.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase) ||
               o.StartsWith("extension://", StringComparison.OrdinalIgnoreCase) ||
               o.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAuthorizedToken(HttpListenerRequest req)
    {
        var expected = _tokenProvider?.Invoke()?.Trim();
        if (string.IsNullOrEmpty(expected))
            return true;

        var provided = req.Headers["X-FastDM-Token"]?.Trim() ?? string.Empty;
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            var origin = req.Headers["Origin"];
            if (!IsAllowedOrigin(origin))
            {
                await WriteJsonAsync(resp, 403, new { ok = false, error = "拒绝来自普通网页的跨站访问" });
                return;
            }

            if (!string.IsNullOrWhiteSpace(origin))
            {
                resp.Headers["Access-Control-Allow-Origin"] = origin;
                resp.Headers["Vary"] = "Origin";
            }
            resp.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            resp.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-FastDM-Token";

            if (req.HttpMethod == "OPTIONS")
            {
                await WriteJsonAsync(resp, 200, new { ok = true });
                return;
            }

            if (!IsAuthorizedToken(req))
            {
                await WriteJsonAsync(resp, 401, new { ok = false, error = "Bridge Token 校验失败" });
                return;
            }

            var path = req.Url?.AbsolutePath ?? "/";
            if (req.HttpMethod == "GET" && path == "/api/ping")
            {
                await WriteJsonAsync(resp, 200, _onPing());
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/config")
            {
                var cfg = _configProvider?.Invoke() ?? new { blockedSites = Array.Empty<string>(), bypassKey = "Alt" };
                await WriteJsonAsync(resp, 200, new { ok = true, config = cfg });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/download")
            {
                if (req.ContentLength64 > _maxRequestBodyBytes)
                {
                    await WriteJsonAsync(resp, 413, new { ok = false, error = "请求体超过大小限制" });
                    return;
                }

                var (body, tooLarge) = await ReadBoundedBodyAsync(req.InputStream, _maxRequestBodyBytes);
                if (tooLarge)
                {
                    await WriteJsonAsync(resp, 413, new { ok = false, error = "请求体超过大小限制" });
                    return;
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;

                var url = root.TryGetProperty("url", out var uProp) ? uProp.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(url) ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    await WriteJsonAsync(resp, 400, new { ok = false, error = "仅支持 http/https 下载链接" });
                    return;
                }

                if (_isSiteBlocked?.Invoke(url) == true)
                {
                    await WriteJsonAsync(resp, 200, new { ok = false, blocked = true, error = "该网站已在 FastDM 屏蔽列表中" });
                    return;
                }

                var filename = root.TryGetProperty("filename", out var fProp) ? fProp.GetString()?.Trim() : null;
                var headers = new Dictionary<string, string>();
                if (root.TryGetProperty("cookies", out var cProp) && !string.IsNullOrWhiteSpace(cProp.GetString()))
                    headers["Cookie"] = cProp.GetString()!;
                if (root.TryGetProperty("referrer", out var rProp) && !string.IsNullOrWhiteSpace(rProp.GetString()))
                    headers["Referer"] = rProp.GetString()!;
                if (root.TryGetProperty("user_agent", out var uaProp) && !string.IsNullOrWhiteSpace(uaProp.GetString()))
                    headers["User-Agent"] = uaProp.GetString()!;

                var result = _onDownload(new BrowserDownloadRequest(url, filename, headers));
                await WriteJsonAsync(resp, 200, result);
                return;
            }

            await WriteJsonAsync(resp, 404, new { ok = false, error = "not found" });
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(resp, 500, new { ok = false, error = ex.Message });
            }
            catch
            {
                // 忽略写入失败
            }
        }
    }

    private static async Task<(string Body, bool TooLarge)> ReadBoundedBodyAsync(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[Math.Min(8192, maxBytes + 1)];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                return (string.Empty, true);

            ms.Write(buffer, 0, read);
        }

        return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), false);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.Close();
    }

    public void Dispose() => Stop();
}
