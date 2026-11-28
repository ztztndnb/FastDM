using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;

namespace FastDM.Core;

public sealed record BrowserDownloadRequest(
    string Url,
    string? FileName,
    Dictionary<string, string> ExtraHeaders);

public sealed class BridgeServer : IDisposable
{
    private readonly Func<BrowserDownloadRequest, object> _onDownload;
    private readonly Func<object> _onPing;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public int Port { get; private set; }
    public bool IsRunning => _listener?.IsListening == true;

    public BridgeServer(
        Func<BrowserDownloadRequest, object> onDownload,
        Func<object> onPing)
    {
        _onDownload = onDownload;
        _onPing = onPing;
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

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            resp.Headers["Access-Control-Allow-Origin"] = "*";
            resp.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            resp.Headers["Access-Control-Allow-Headers"] = "Content-Type";

            if (req.HttpMethod == "OPTIONS")
            {
                await WriteJsonAsync(resp, 200, new { ok = true });
                return;
            }

            var path = req.Url?.AbsolutePath ?? "/";
            if (req.HttpMethod == "GET" && path == "/api/ping")
            {
                await WriteJsonAsync(resp, 200, _onPing());
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/download")
            {
                using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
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
