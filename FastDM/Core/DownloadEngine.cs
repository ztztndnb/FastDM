using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using FastDM.Models;
using Microsoft.Win32.SafeHandles;

namespace FastDM.Core;

public sealed record ProbeResult(
    string FinalUrl,
    long TotalSize,
    bool SupportsRange,
    string FileName,
    string? ETag,
    string? LastModified);

public sealed record EngineOptions(
    string? ProxyAddress = null,
    string? ProxyUsername = null,
    string? ProxyPassword = null,
    bool NoProxy = false,
    int MaxRetries = 5,
    int TimeoutSeconds = 30,
    int BufferSize = 128 * 1024,
    long MinDynamicSplitBytes = 512 * 1024,
    BandwidthLimiter? BandwidthLimiter = null,
    Func<string, string, bool>? IsPathOccupiedByOtherTask = null);

public sealed class DownloadEngine
{
    private sealed class NonRetryableDownloadException(string message) : IOException(message);

    private sealed class RetryableHttpException(string message, TimeSpan? retryAfter) : IOException(message)
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private static readonly object PathReservationLock = new();
    private static readonly Dictionary<string, string> ActivePathReservations = new(StringComparer.OrdinalIgnoreCase);

    public static HttpClient CreateHttpClient(EngineOptions options, int maxConnections = 32)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            MaxConnectionsPerServer = Math.Max(16, maxConnections),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 5, 120)),
        };

        if (!string.IsNullOrWhiteSpace(options.ProxyAddress))
        {
            var webProxy = new WebProxy(options.ProxyAddress)
            {
                BypassProxyOnLocal = false
            };
            if (!string.IsNullOrWhiteSpace(options.ProxyUsername))
            {
                webProxy.Credentials = new NetworkCredential(
                    options.ProxyUsername,
                    options.ProxyPassword ?? string.Empty);
            }
            handler.UseProxy = true;
            handler.Proxy = webProxy;
        }
        else if (options.NoProxy)
        {
            handler.UseProxy = false;
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan // 每个流读操作单独控制超时
        };
    }

    private static readonly Dictionary<string, string> MimeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/zip"] = ".zip",
        ["application/x-zip-compressed"] = ".zip",
        ["application/x-7z-compressed"] = ".7z",
        ["application/x-rar-compressed"] = ".rar",
        ["application/vnd.rar"] = ".rar",
        ["application/gzip"] = ".gz",
        ["application/x-tar"] = ".tar",
        ["application/pdf"] = ".pdf",
        ["application/x-msdownload"] = ".exe",
        ["application/vnd.microsoft.portable-executable"] = ".exe",
        ["application/x-msi"] = ".msi",
        ["application/vnd.android.package-archive"] = ".apk",
        ["application/json"] = ".json",
        ["text/plain"] = ".txt",
        ["text/csv"] = ".csv",
        ["text/html"] = ".html",
        ["video/mp4"] = ".mp4",
        ["video/x-matroska"] = ".mkv",
        ["video/webm"] = ".webm",
        ["audio/mpeg"] = ".mp3",
        ["audio/flac"] = ".flac",
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/webp"] = ".webp",
        ["image/gif"] = ".gif",
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> ClipboardDownloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".zst",
        ".exe", ".msi", ".msix", ".dmg", ".pkg", ".deb", ".rpm", ".apk", ".iso",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v",
        ".mp3", ".flac", ".wav", ".aac",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".epub", ".bin"
    };

    /// <summary>
    /// 判断剪贴板文本是否为可下载直链（兼容路径后缀以及 OSS / S3 / COS / CDN 查询参数中的文件名）。
    /// </summary>
    public static bool IsLikelyDownloadUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (trimmed.Contains('\n') || trimmed.Contains('\r') || trimmed.Contains(' '))
            return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;

        var fromQuery = ExtractFileNameFromQuery(uri.Query);
        if (!string.IsNullOrWhiteSpace(fromQuery))
        {
            var qExt = Path.GetExtension(SanitizeFileName(fromQuery));
            if (!string.IsNullOrEmpty(qExt) && ClipboardDownloadExtensions.Contains(qExt))
                return true;
        }

        var pathPart = uri.AbsolutePath.TrimEnd('/');
        var segment = Path.GetFileName(SafeUnescape(pathPart));
        if (!string.IsNullOrWhiteSpace(segment))
        {
            var pExt = Path.GetExtension(segment);
            if (!string.IsNullOrEmpty(pExt) && ClipboardDownloadExtensions.Contains(pExt))
                return true;
        }

        return false;
    }

    public static string ExtractFileName(
        string url,
        ContentDispositionHeaderValue? cd = null,
        string? rawContentDisposition = null,
        string? contentType = null)
    {
        string? candidate = null;

        // 1. 优先从原始 Content-Disposition 解析（兼容非 ASCII 中文、RFC 5987、RFC 2047、Latin-1 乱码恢复）
        if (!string.IsNullOrWhiteSpace(rawContentDisposition))
            candidate = ParseRawContentDisposition(rawContentDisposition);

        // 2. 回退到 .NET 解析的 ContentDispositionHeaderValue
        if (string.IsNullOrWhiteSpace(candidate) && cd is not null)
        {
            var raw = cd.FileNameStar ?? cd.FileName;
            if (!string.IsNullOrWhiteSpace(raw))
                candidate = DecodeHeaderValue(raw.Trim().Trim('"'));
        }

        // 3. 检查签名 URL 的查询参数（OSS / S3 / COS / CDN 常见参数）
        if (string.IsNullOrWhiteSpace(candidate) && Uri.TryCreate(url, UriKind.Absolute, out var uriForQuery))
            candidate = ExtractFileNameFromQuery(uriForQuery.Query);

        // 4. 从最终（重定向后）URL 路径提取
        if (string.IsNullOrWhiteSpace(candidate) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var pathPart = uri.AbsolutePath.TrimEnd('/');
            var segment = Path.GetFileName(SafeUnescape(pathPart));
            if (!string.IsNullOrWhiteSpace(segment))
                candidate = segment;
        }

        var cleaned = SanitizeFileName(candidate ?? string.Empty);

        // 5. 若无扩展名，尝试根据 Content-Type 补全常见扩展名
        if (!string.IsNullOrWhiteSpace(contentType) &&
            string.IsNullOrEmpty(Path.GetExtension(cleaned)) &&
            MimeExtensions.TryGetValue(contentType.Split(';')[0].Trim(), out var ext))
        {
            cleaned += ext;
        }

        return cleaned;
    }

    public static string? ParseRawContentDisposition(string header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;

        // RFC 5987: filename*=UTF-8''%E4%B8%AD%E6%96%87.zip
        var extMatch = Regex.Match(
            header,
            @"filename\*\s*=\s*(?<charset>[^'\s;]*)'[^']*'(?<value>[^;\r\n]+)",
            RegexOptions.IgnoreCase);
        if (extMatch.Success)
        {
            var charset = extMatch.Groups["charset"].Value.Trim();
            var value = extMatch.Groups["value"].Value.Trim().Trim('"');
            var decoded = DecodePercentEncoded(value, charset);
            if (!string.IsNullOrWhiteSpace(decoded))
                return Path.GetFileName(decoded);
        }

        // 普通 filename="..." 或 filename=...
        var match = Regex.Match(
            header,
            @"filename\s*=\s*(?:""(?<quoted>[^""]+)""|(?<unquoted>[^;\r\n]+))",
            RegexOptions.IgnoreCase);
        if (match.Success)
        {
            var raw = match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value
                : match.Groups["unquoted"].Value.Trim();
            var decoded = DecodeHeaderValue(raw);
            if (!string.IsNullOrWhiteSpace(decoded))
                return Path.GetFileName(decoded);
        }

        return null;
    }

    private static string? ExtractFileNameFromQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;

        var trimmed = query.TrimStart('?');
        foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = SafeUnescape(part[..eq]).Trim();
            var val = SafeUnescape(part[(eq + 1)..].Replace('+', ' ')).Trim();
            if (string.IsNullOrWhiteSpace(val)) continue;

            if (key.Equals("response-content-disposition", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = ParseRawContentDisposition(val);
                if (!string.IsNullOrWhiteSpace(parsed))
                    return parsed;
            }
            else if (key.Equals("filename", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("attname", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("file", StringComparison.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(val);
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }
        return null;
    }

    private static string DecodeHeaderValue(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        // 1. RFC 2047 MIME 编码词，如 =?UTF-8?B?...?= 或 =?UTF-8?Q?...?=
        if (raw.Contains("=?", StringComparison.Ordinal))
        {
            raw = Regex.Replace(raw, @"=\?(?<cs>[^?]+)\?(?<enc>[BQ])\?(?<text>[^?]*)\?=", m =>
            {
                try
                {
                    var encoding = GetEncodingOrUtf8(m.Groups["cs"].Value);
                    var enc = m.Groups["enc"].Value.ToUpperInvariant();
                    var text = m.Groups["text"].Value;
                    if (enc == "B")
                        return encoding.GetString(Convert.FromBase64String(text));

                    var bytes = new List<byte>(text.Length);
                    for (int i = 0; i < text.Length; i++)
                    {
                        if (text[i] == '_')
                            bytes.Add((byte)' ');
                        else if (text[i] == '=' && i + 2 < text.Length &&
                                 byte.TryParse(text.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
                        {
                            bytes.Add(b);
                            i += 2;
                        }
                        else
                        {
                            bytes.Add((byte)text[i]);
                        }
                    }
                    return encoding.GetString(bytes.ToArray());
                }
                catch
                {
                    return m.Value;
                }
            }, RegexOptions.IgnoreCase);
        }

        // 2. 修复服务器在 HTTP 头中直接发送原始 UTF-8 字节而被 .NET 按 Latin-1 解码导致的中文乱码
        if (raw.All(c => c <= 0xFF) && raw.Any(c => c >= 0x80))
        {
            try
            {
                var bytes = Encoding.Latin1.GetBytes(raw);
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                raw = strictUtf8.GetString(bytes);
            }
            catch
            {
                // 非合法 UTF-8 字节序列则保持原值
            }
        }

        // 3. 处理百分号 URL 编码
        if (raw.Contains('%'))
            raw = SafeUnescape(raw);

        return raw.Trim();
    }

    private static string DecodePercentEncoded(string value, string charset)
    {
        var bytes = new List<byte>(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && i + 2 < value.Length &&
                byte.TryParse(value.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                bytes.Add((byte)value[i]);
            }
        }
        return GetEncodingOrUtf8(charset).GetString(bytes.ToArray()).Trim();
    }

    private static Encoding GetEncodingOrUtf8(string charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
            return Encoding.UTF8;
        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private static string SafeUnescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch
        {
            return value;
        }
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "download.bin";

        // 只取最后一段文件名，防止路径穿越
        name = name.Replace('\\', '/');
        int lastSlash = name.LastIndexOf('/');
        if (lastSlash >= 0)
            name = name[(lastSlash + 1)..];

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch < 32 || invalid.Contains(ch))
                sb.Append('_');
            else
                sb.Append(ch);
        }

        // Windows 不允许文件名以空格或点结尾
        var result = sb.ToString().Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(result))
            return "download.bin";

        var baseName = Path.GetFileNameWithoutExtension(result);
        var ext = Path.GetExtension(result);
        if (WindowsReservedNames.Contains(baseName))
            result = "_" + result;

        // 限制过长文件名（保留扩展名）
        if (result.Length > 200)
        {
            int maxBase = Math.Max(1, 200 - ext.Length);
            result = baseName[..Math.Min(baseName.Length, maxBase)].TrimEnd('.', ' ') + ext;
        }

        return string.IsNullOrWhiteSpace(result) ? "download.bin" : result;
    }

    public static string EnsureUniqueFileName(
        string directory,
        string fileName,
        Func<string, bool>? isPathOccupied = null)
    {
        var candidate = SanitizeFileName(fileName);
        var fullPath = Path.Combine(directory, candidate);
        if (!IsFilePathTaken(fullPath, isPathOccupied))
            return candidate;

        var baseName = Path.GetFileNameWithoutExtension(candidate);
        var ext = Path.GetExtension(candidate);
        for (int i = 1; i < 10000; i++)
        {
            var numbered = $"{baseName} ({i}){ext}";
            var numberedPath = Path.Combine(directory, numbered);
            if (!IsFilePathTaken(numberedPath, isPathOccupied))
                return numbered;
        }
        return $"{baseName}_{Guid.NewGuid():N}{ext}";
    }

    private static bool IsFilePathTaken(string fullPath, Func<string, bool>? isPathOccupied) =>
        File.Exists(fullPath) ||
        File.Exists(fullPath + ".fastdm") ||
        (isPathOccupied?.Invoke(fullPath) == true);

    private static bool IsPathReservedByOtherLocked(string normalizedPath, string taskId) =>
        ActivePathReservations.TryGetValue(normalizedPath, out var ownerId) &&
        !string.Equals(ownerId, taskId, StringComparison.Ordinal);

    private static void ReleasePathReservation(string? normalizedPath, string taskId)
    {
        if (string.IsNullOrEmpty(normalizedPath))
            return;
        lock (PathReservationLock)
        {
            if (ActivePathReservations.TryGetValue(normalizedPath, out var ownerId) &&
                string.Equals(ownerId, taskId, StringComparison.Ordinal))
            {
                ActivePathReservations.Remove(normalizedPath);
            }
        }
    }

    private static HttpRequestMessage BuildRequest(
        HttpMethod method,
        string url,
        Dictionary<string, string>? extraHeaders,
        long? rangeStart = null,
        long? rangeEnd = null,
        string? ifRange = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);

        if (extraHeaders is not null)
        {
            foreach (var (k, v) in extraHeaders)
            {
                if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(v))
                    continue;
                if (k.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("If-Range", StringComparison.OrdinalIgnoreCase))
                    continue;
                req.Headers.Remove(k);
                req.Headers.TryAddWithoutValidation(k, v);
            }
        }

        if (rangeStart.HasValue)
        {
            req.Headers.Range = rangeEnd.HasValue
                ? new RangeHeaderValue(rangeStart.Value, rangeEnd.Value)
                : new RangeHeaderValue(rangeStart.Value, null);

            if (!string.IsNullOrWhiteSpace(ifRange))
                req.Headers.TryAddWithoutValidation("If-Range", ifRange);
        }

        return req;
    }

    public static string? SelectIfRangeValidator(string? etag, string? lastModified)
    {
        if (!string.IsNullOrWhiteSpace(etag))
        {
            var trimmed = etag.Trim();
            // RFC 9110: If-Range 仅支持强 ETag，弱 ETag (W/"...") 回退使用 Last-Modified
            if (!trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
                return trimmed;
        }
        if (!string.IsNullOrWhiteSpace(lastModified))
            return lastModified.Trim();
        return null;
    }

    public static TimeSpan? ParseRetryAfterDelay(HttpResponseMessage resp, TimeSpan? maxDelay = null)
    {
        var retryAfter = resp.Headers.RetryAfter;
        if (retryAfter is null)
            return null;

        TimeSpan? raw = null;
        if (retryAfter.Delta.HasValue)
            raw = retryAfter.Delta.Value;
        else if (retryAfter.Date.HasValue)
            raw = retryAfter.Date.Value - DateTimeOffset.UtcNow;

        if (!raw.HasValue)
            return null;

        var cap = maxDelay ?? TimeSpan.FromSeconds(30);
        double ms = Math.Clamp(raw.Value.TotalMilliseconds, 100.0, cap.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(ms);
    }

    private static Exception CreateHttpStatusException(
        HttpResponseMessage resp,
        bool expectPartialContent,
        bool sentIfRange)
    {
        int code = (int)resp.StatusCode;

        if (expectPartialContent && sentIfRange && resp.StatusCode == HttpStatusCode.OK)
        {
            return new NonRetryableDownloadException(
                "远端文件在下载期间已更新 (If-Range 校验未通过)，请重新下载");
        }

        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var retryAfter = ParseRetryAfterDelay(resp);
            return new RetryableHttpException($"服务器限流或暂不可用 (HTTP {code})", retryAfter);
        }

        if (code is >= 400 and < 500 && resp.StatusCode != HttpStatusCode.RequestTimeout)
        {
            string msg = resp.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    $"访问被拒绝 (HTTP {code})，链接或 Cookie 可能已过期，可尝试刷新下载地址",
                HttpStatusCode.NotFound => "目标文件不存在 (HTTP 404)",
                HttpStatusCode.Gone => "下载资源已永久失效 (HTTP 410)",
                HttpStatusCode.RequestedRangeNotSatisfiable => "请求的分块范围无效 (HTTP 416)，远端文件大小可能已变化",
                _ => $"服务器返回不可重试错误 (HTTP {code})"
            };
            return new NonRetryableDownloadException(msg);
        }

        return new IOException(expectPartialContent
            ? $"服务器未返回 206 Partial Content (状态码: {code})"
            : $"HTTP 请求失败 (状态码: {code})");
    }

    public async Task<ProbeResult> ProbeAsync(
        HttpClient client,
        string url,
        Dictionary<string, string>? extraHeaders,
        int timeoutSeconds,
        CancellationToken ct)
    {
        long totalSize = -1;
        bool supportsRange = false;
        string finalUrl = url;
        string? etag = null;
        string? lastModified = null;
        ContentDispositionHeaderValue? cd = null;
        string? rawCd = null;
        string? contentType = null;

        // 1. 尝试 HEAD 请求
        try
        {
            using var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            using var headReq = BuildRequest(HttpMethod.Head, url, extraHeaders);
            using var resp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, headCts.Token);
            if (resp.IsSuccessStatusCode)
            {
                finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
                if (resp.Content.Headers.ContentLength.HasValue)
                    totalSize = resp.Content.Headers.ContentLength.Value;
                supportsRange = resp.Headers.AcceptRanges.Any(r => r.Equals("bytes", StringComparison.OrdinalIgnoreCase));
                cd = resp.Content.Headers.ContentDisposition;
                if (resp.Content.Headers.TryGetValues("Content-Disposition", out var cdVals))
                    rawCd = cdVals.FirstOrDefault();
                contentType = resp.Content.Headers.ContentType?.MediaType;
                etag = resp.Headers.ETag?.ToString();
                lastModified = resp.Content.Headers.LastModified?.ToString("R");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 部分站点拒绝 HEAD，继续用 Range GET 探测
        }

        // 2. 若未拿到大小、不确定是否支持 Range，或 URL 无扩展名且 HEAD 未返回 Content-Disposition，用 bytes=0-0 探测
        bool needNameProbe = string.IsNullOrWhiteSpace(rawCd) &&
                             string.IsNullOrEmpty(Path.GetExtension(ExtractFileName(finalUrl)));
        if (totalSize < 0 || !supportsRange || needNameProbe)
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            using var getReq = BuildRequest(HttpMethod.Get, finalUrl, extraHeaders, 0, 0);
            using var resp = await client.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);

            if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                if (totalSize < 0) totalSize = 0;
            }
            else
            {
                resp.EnsureSuccessStatusCode();
                finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? finalUrl;
                cd ??= resp.Content.Headers.ContentDisposition;
                if (string.IsNullOrWhiteSpace(rawCd) &&
                    resp.Content.Headers.TryGetValues("Content-Disposition", out var cdVals))
                    rawCd = cdVals.FirstOrDefault();
                contentType ??= resp.Content.Headers.ContentType?.MediaType;
                etag ??= resp.Headers.ETag?.ToString();
                lastModified ??= resp.Content.Headers.LastModified?.ToString("R");

                if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    supportsRange = true;
                    if (resp.Content.Headers.ContentRange?.Length is long crLen)
                        totalSize = crLen;
                }
                else
                {
                    if (resp.Content.Headers.ContentLength.HasValue)
                        totalSize = resp.Content.Headers.ContentLength.Value;
                    if (resp.Headers.AcceptRanges.Any(r => r.Equals("bytes", StringComparison.OrdinalIgnoreCase)))
                        supportsRange = true;
                }
            }
        }

        var fileName = ExtractFileName(finalUrl, cd, rawCd, contentType);
        return new ProbeResult(finalUrl, totalSize, supportsRange, fileName, etag, lastModified);
    }

    public async Task DownloadAsync(
        DownloadTaskItem task,
        EngineOptions options,
        Action<DownloadTaskItem>? onProgress,
        Action<string>? onLog,
        Action? onCheckpointDirty,
        CancellationToken ct)
    {
        var threads = Math.Clamp(task.ThreadCount, 1, 64);
        using var client = CreateHttpClient(options, maxConnections: threads * 2);

        task.Status = DownloadStatus.Connecting;
        task.StatusMessage = string.Empty;
        onProgress?.Invoke(task);

        var probe = await ProbeAsync(client, task.Url, task.ExtraHeaders, options.TimeoutSeconds, ct);

        Directory.CreateDirectory(task.SaveDirectory);

        string? reservedPath = null;
        bool canResumeExisting =
            probe.SupportsRange &&
            probe.TotalSize > 0 &&
            task.TotalSize == probe.TotalSize &&
            task.Chunks.Count > 0 &&
            File.Exists(task.TempPath) &&
            new FileInfo(task.TempPath).Length == probe.TotalSize &&
            (string.IsNullOrEmpty(task.ETag) || string.IsNullOrEmpty(probe.ETag) || task.ETag == probe.ETag) &&
            ValidateChunks(task.Chunks, probe.TotalSize);

        // 原子分配并占位目标路径，避免并发同名任务同时写入同一个 .fastdm 临时文件
        lock (PathReservationLock)
        {
            if (canResumeExisting)
            {
                var resumePath = Path.GetFullPath(task.FullPath);
                if (!IsPathReservedByOtherLocked(resumePath, task.Id))
                {
                    ActivePathReservations[resumePath] = task.Id;
                    reservedPath = resumePath;
                }
                else
                {
                    canResumeExisting = false;
                }
            }

            if (!canResumeExisting)
            {
                bool autoName = string.IsNullOrWhiteSpace(task.FileName) || task.AutoDetectFileName;
                string resolvedName = autoName
                    ? probe.FileName
                    : SanitizeFileName(task.FileName);

                // 若启用“按分类自动分文件夹保存”，根据真实文件名归档到对应子目录
                if (task.OrganizeByCategory)
                {
                    var catFolder = DownloadTaskItem.ClassifyCategory(resolvedName).ToString();
                    var currentLeaf = Path.GetFileName(task.SaveDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!string.Equals(currentLeaf, catFolder, StringComparison.OrdinalIgnoreCase))
                        task.SaveDirectory = Path.Combine(task.SaveDirectory, catFolder);
                    Directory.CreateDirectory(task.SaveDirectory);
                    task.OrganizeByCategory = false;
                }

                bool IsOccupied(string p)
                {
                    var norm = Path.GetFullPath(p);
                    return IsPathReservedByOtherLocked(norm, task.Id) ||
                           (options.IsPathOccupiedByOtherTask?.Invoke(norm, task.Id) == true);
                }

                var candidateFullPath = Path.GetFullPath(Path.Combine(task.SaveDirectory, resolvedName));
                bool hasConflict = File.Exists(candidateFullPath) ||
                                   IsOccupied(candidateFullPath) ||
                                   (autoName && IsFilePathTaken(candidateFullPath, IsOccupied));

                if (autoName || hasConflict)
                {
                    task.FileName = EnsureUniqueFileName(task.SaveDirectory, resolvedName, IsOccupied);
                    task.AutoDetectFileName = false;
                }
                else if (!string.Equals(task.FileName, resolvedName, StringComparison.Ordinal))
                {
                    task.FileName = resolvedName;
                }

                reservedPath = Path.GetFullPath(task.FullPath);
                ActivePathReservations[reservedPath] = task.Id;
            }
        }

        try
        {
        onProgress?.Invoke(task);

        task.TotalSize = probe.TotalSize;
        task.SupportsRange = probe.SupportsRange;
        task.ETag = probe.ETag;
        task.LastModified = probe.LastModified;

        bool useRanged = probe.SupportsRange && probe.TotalSize > 0;

        if (useRanged)
        {
            if (canResumeExisting)
            {
                long resumedBytes;
                lock (task.ChunksSyncRoot)
                {
                    resumedBytes = task.Chunks.Sum(c => c.Downloaded);
                }
                task.DownloadedBytes = resumedBytes;
                onLog?.Invoke($"[{task.FileName}] 检测到断点，恢复 {DownloadTaskItem.FormatBytes(resumedBytes)} / {DownloadTaskItem.FormatBytes(probe.TotalSize)}");
            }
            else
            {
                EnsureDiskSpaceAvailable(task.SaveDirectory, probe.TotalSize);
                var effectiveThreads = (int)Math.Min(threads, probe.TotalSize);
                var partSize = probe.TotalSize / effectiveThreads;
                var initialChunks = new List<ChunkState>(effectiveThreads);
                for (int i = 0; i < effectiveThreads; i++)
                {
                    long start = i * partSize;
                    long end = i == effectiveThreads - 1 ? probe.TotalSize - 1 : (i + 1) * partSize - 1;
                    initialChunks.Add(new ChunkState
                    {
                        Index = i,
                        Start = start,
                        End = end,
                        Current = start,
                        Status = "等待"
                    });
                }
                lock (task.ChunksSyncRoot)
                {
                    task.Chunks = initialChunks;
                }
                task.DownloadedBytes = 0;
                onLog?.Invoke($"[{task.FileName}] 开始 {effectiveThreads} 线程分块下载，大小 {DownloadTaskItem.FormatBytes(probe.TotalSize)}");
            }
            onCheckpointDirty?.Invoke();
        }
        else
        {
            if (probe.TotalSize > 0)
                EnsureDiskSpaceAvailable(task.SaveDirectory, probe.TotalSize);
            lock (task.ChunksSyncRoot)
            {
                task.Chunks = new List<ChunkState>
                {
                    new() { Index = 0, Start = 0, End = Math.Max(0, probe.TotalSize - 1), Current = 0, Status = "单线程" }
                };
            }
            task.DownloadedBytes = 0;
            onLog?.Invoke($"[{task.FileName}] 服务器不支持 Range，使用单线程流式下载");
        }

        task.Status = DownloadStatus.Downloading;
        long totalDownloaded = task.DownloadedBytes;
        long sessionDownloaded = 0;
        var sw = Stopwatch.StartNew();
        long lastSampleBytes = 0;
        double lastSampleTime = 0;
        double smoothedSpeed = 0;

        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitorTask = Task.Run(async () =>
        {
            int tick = 0;
            while (!monitorCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(150, monitorCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var nowSec = sw.Elapsed.TotalSeconds;
                var curSession = Interlocked.Read(ref sessionDownloaded);
                var dt = Math.Max(nowSec - lastSampleTime, 0.05);
                var instantSpeed = (curSession - lastSampleBytes) / dt;
                smoothedSpeed = smoothedSpeed <= 0 ? instantSpeed : (smoothedSpeed * 0.65 + instantSpeed * 0.35);
                lastSampleBytes = curSession;
                lastSampleTime = nowSec;

                var curTotal = Interlocked.Read(ref totalDownloaded);
                task.DownloadedBytes = curTotal;
                task.SpeedBytesPerSec = smoothedSpeed;
                task.EtaSeconds = probe.TotalSize > 0 && smoothedSpeed > 1
                    ? Math.Max(0, (probe.TotalSize - curTotal) / smoothedSpeed)
                    : null;

                onProgress?.Invoke(task);

                if (++tick % 7 == 0 && useRanged)
                    onCheckpointDirty?.Invoke();
            }
        }, CancellationToken.None);

        try
        {
            if (useRanged)
            {
                using SafeFileHandle fileHandle = File.OpenHandle(
                    task.TempPath,
                    canResumeExisting ? FileMode.Open : FileMode.Create,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite,
                    FileOptions.Asynchronous,
                    preallocationSize: canResumeExisting ? 0 : probe.TotalSize);

                if (!canResumeExisting || RandomAccess.GetLength(fileHandle) != probe.TotalSize)
                    RandomAccess.SetLength(fileHandle, probe.TotalSize);

                var chunkLock = task.ChunksSyncRoot;
                Queue<ChunkState> pendingQueue;
                lock (chunkLock)
                {
                    pendingQueue = new Queue<ChunkState>(task.Chunks.Where(c => !c.IsCompleted));
                }
                int workerCount = Math.Min(threads, Math.Max(1, pendingQueue.Count));
                long minSplitBytes = Math.Max(options.MinDynamicSplitBytes, options.BufferSize * 2L);

                ChunkState? TryDequeueOrSteal()
                {
                    lock (chunkLock)
                    {
                        if (pendingQueue.Count > 0)
                            return pendingQueue.Dequeue();

                        // 动态分段（尾段抢活）：找出剩余字节最多的活跃分块对半切分
                        ChunkState? slowest = null;
                        long maxRemaining = 0;
                        foreach (var c in task.Chunks)
                        {
                            long rem = c.End - c.Current + 1;
                            if (rem > maxRemaining)
                            {
                                maxRemaining = rem;
                                slowest = c;
                            }
                        }

                        if (slowest is null || maxRemaining < minSplitBytes)
                            return null;

                        long splitPoint = slowest.Current + (maxRemaining / 2);
                        // 4KB 对齐，同时保证两侧均至少保留 > BufferSize 的安全区间
                        splitPoint = (splitPoint / 4096) * 4096;
                        if (splitPoint <= slowest.Current + options.BufferSize || splitPoint >= slowest.End)
                            return null;

                        long stolenEnd = slowest.End;
                        slowest.End = splitPoint;

                        var stolen = new ChunkState
                        {
                            Index = task.Chunks.Count,
                            Start = splitPoint + 1,
                            End = stolenEnd,
                            Current = splitPoint + 1,
                            Status = "动态分段"
                        };
                        task.Chunks.Add(stolen);
                        onLog?.Invoke($"[{task.FileName}] 动态分段：空闲线程接管分块 #{slowest.Index + 1} 尾段 [{stolen.Start}-{stolen.End}]");
                        return stolen;
                    }
                }

                string? ifRange = SelectIfRangeValidator(probe.ETag, probe.LastModified);
                using var workersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Exception? firstFatalError = null;

                var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
                {
                    try
                    {
                        while (true)
                        {
                            workersCts.Token.ThrowIfCancellationRequested();
                            var chunk = TryDequeueOrSteal();
                            if (chunk is null)
                                break;

                            await DownloadChunkAsync(
                                client,
                                probe.FinalUrl,
                                task,
                                chunk,
                                chunkLock,
                                fileHandle,
                                ifRange,
                                options,
                                n =>
                                {
                                    Interlocked.Add(ref totalDownloaded, n);
                                    Interlocked.Add(ref sessionDownloaded, n);
                                },
                                onLog,
                                workersCts.Token);
                        }
                    }
                    catch (NonRetryableDownloadException ex)
                    {
                        Interlocked.CompareExchange(ref firstFatalError, ex, null);
                        workersCts.Cancel();
                        throw;
                    }
                }, workersCts.Token)).ToArray();

                try
                {
                    await Task.WhenAll(workers);
                }
                catch when (firstFatalError is not null && !ct.IsCancellationRequested)
                {
                    throw firstFatalError;
                }
                lock (chunkLock)
                {
                    task.Chunks.Sort((a, b) => a.Start.CompareTo(b.Start));
                }
                RandomAccess.FlushToDisk(fileHandle);
            }
            else
            {
                await DownloadSingleStreamAsync(
                    client,
                    probe.FinalUrl,
                    task,
                    options,
                    n =>
                    {
                        Interlocked.Add(ref totalDownloaded, n);
                        Interlocked.Add(ref sessionDownloaded, n);
                    },
                    () =>
                    {
                        Interlocked.Exchange(ref totalDownloaded, 0);
                        Interlocked.Exchange(ref sessionDownloaded, 0);
                    },
                    onLog,
                    ct);
            }

            monitorCts.Cancel();
            await monitorTask;

            // 原子重命名为最终文件
            var finalPath = task.FullPath;
            File.Move(task.TempPath, finalPath, overwrite: true);

            task.DownloadedBytes = probe.TotalSize >= 0 ? probe.TotalSize : Interlocked.Read(ref totalDownloaded);
            if (task.TotalSize < 0)
                task.TotalSize = task.DownloadedBytes;
            task.SpeedBytesPerSec = 0;
            task.EtaSeconds = null;
            task.Status = DownloadStatus.Completed;
            task.StatusMessage = string.Empty;
            lock (task.ChunksSyncRoot)
            {
                foreach (var c in task.Chunks)
                    c.Status = "完成";
            }
            ScrubSensitiveHeaders(task);
            onCheckpointDirty?.Invoke();
            onProgress?.Invoke(task);
            onLog?.Invoke($"[{task.FileName}] 下载完成！平均速度 {DownloadTaskItem.FormatBytes(Interlocked.Read(ref sessionDownloaded) / Math.Max(sw.Elapsed.TotalSeconds, 0.01))}/s");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            monitorCts.Cancel();
            await monitorTask;
            task.DownloadedBytes = Interlocked.Read(ref totalDownloaded);
            task.SpeedBytesPerSec = 0;
            task.EtaSeconds = null;
            task.Status = DownloadStatus.Paused;
            task.StatusMessage = string.Empty;
            if (useRanged)
                onCheckpointDirty?.Invoke();
            onProgress?.Invoke(task);
            onLog?.Invoke($"[{task.FileName}] 已暂停并保存断点");
            throw;
        }
        catch (Exception ex)
        {
            monitorCts.Cancel();
            await monitorTask;
            task.DownloadedBytes = Interlocked.Read(ref totalDownloaded);
            task.SpeedBytesPerSec = 0;
            task.EtaSeconds = null;
            task.Status = DownloadStatus.Error;
            task.StatusMessage = ex.Message;
            if (useRanged)
                onCheckpointDirty?.Invoke();
            onProgress?.Invoke(task);
            onLog?.Invoke($"[{task.FileName}] 下载失败: {ex.Message}");
            throw;
        }
        }
        finally
        {
            ReleasePathReservation(reservedPath, task.Id);
        }
    }

    private static async Task DownloadChunkAsync(
        HttpClient client,
        string url,
        DownloadTaskItem task,
        ChunkState chunk,
        object chunkLock,
        SafeFileHandle fileHandle,
        string? ifRange,
        EngineOptions options,
        Action<int> onBytesWritten,
        Action<string>? onLog,
        CancellationToken ct)
    {
        int attempt = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(options.BufferSize);
        var readTimeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        try
        {
            while (!chunk.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    chunk.Status = attempt == 0 ? "下载中" : $"重连中({attempt})";
                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    reqCts.CancelAfter(readTimeout);

                    long reqStart;
                    long reqEnd;
                    lock (chunkLock)
                    {
                        reqStart = chunk.Current;
                        reqEnd = chunk.End;
                    }
                    if (reqStart > reqEnd)
                    {
                        chunk.Status = "完成";
                        return;
                    }

                    using var req = BuildRequest(HttpMethod.Get, url, task.ExtraHeaders, reqStart, reqEnd, ifRange);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);

                    if (resp.StatusCode != HttpStatusCode.PartialContent)
                        throw CreateHttpStatusException(resp, expectPartialContent: true, sentIfRange: !string.IsNullOrWhiteSpace(ifRange));

                    await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                    using var readTimeoutCts = new CancellationTokenSource();
                    using var cancelReg = ct.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), readTimeoutCts);

                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        long cur = chunk.Current;
                        long end = chunk.End;
                        if (cur > end)
                            break;

                        int readCap = options.BandwidthLimiter?.GetRecommendedReadSize(buffer.Length) ?? buffer.Length;
                        int toRead = (int)Math.Min(readCap, end - cur + 1);

                        readTimeoutCts.CancelAfter(readTimeout);
                        int read;
                        try
                        {
                            read = await stream.ReadAsync(buffer.AsMemory(0, toRead), readTimeoutCts.Token);
                        }
                        finally
                        {
                            readTimeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        }
                        if (read == 0)
                            break;

                        long latestEnd = chunk.End;
                        if (cur > latestEnd)
                            break;
                        int actualWrite = (int)Math.Min(read, latestEnd - cur + 1);
                        if (actualWrite <= 0)
                            break;

                        await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, actualWrite), cur, ct);
                        lock (chunkLock)
                        {
                            chunk.Current = cur + actualWrite;
                        }
                        onBytesWritten(actualWrite);
                        if (options.BandwidthLimiter is not null)
                            await options.BandwidthLimiter.WaitAsync(actualWrite, ct);
                    }

                    if (!chunk.IsCompleted)
                        throw new IOException($"分块 #{chunk.Index + 1} 连接提前中断 (偏移 {chunk.Current}/{chunk.End})");

                    chunk.Status = "完成";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    chunk.Status = "已暂停";
                    throw;
                }
                catch (NonRetryableDownloadException)
                {
                    chunk.Status = "失败";
                    throw;
                }
                catch (Exception ex)
                {
                    attempt++;
                    if (attempt > options.MaxRetries)
                    {
                        chunk.Status = "失败";
                        throw;
                    }

                    var delay = ex is RetryableHttpException { RetryAfter: TimeSpan ra }
                        ? ra
                        : TimeSpan.FromSeconds(Math.Min(1.5 * attempt, 6.0));
                    chunk.Status = $"重连({attempt}/{options.MaxRetries})";
                    task.Status = DownloadStatus.Reconnecting;
                    task.StatusMessage = $"分块 #{chunk.Index + 1} 重连中 ({attempt}/{options.MaxRetries})";
                    onLog?.Invoke($"[{task.FileName}] 分块 #{chunk.Index + 1} 断开 ({ex.Message})，{delay.TotalSeconds:F1}s 后从字节 {chunk.Current} 重连...");
                    await Task.Delay(delay, ct);
                    task.Status = DownloadStatus.Downloading;
                    task.StatusMessage = string.Empty;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task DownloadSingleStreamAsync(
        HttpClient client,
        string url,
        DownloadTaskItem task,
        EngineOptions options,
        Action<int> onBytesWritten,
        Action onResetBytes,
        Action<string>? onLog,
        CancellationToken ct)
    {
        int attempt = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(options.BufferSize);
        var readTimeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    onResetBytes();
                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    reqCts.CancelAfter(readTimeout);
                    using var req = BuildRequest(HttpMethod.Get, url, task.ExtraHeaders);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
                    if (!resp.IsSuccessStatusCode)
                        throw CreateHttpStatusException(resp, expectPartialContent: false, sentIfRange: false);

                    await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                    using var readTimeoutCts = new CancellationTokenSource();
                    using var cancelReg = ct.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), readTimeoutCts);

                    await using var fs = new FileStream(
                        task.TempPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        options.BufferSize,
                        useAsync: true);

                    long writtenTotal = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int readCap = options.BandwidthLimiter?.GetRecommendedReadSize(buffer.Length) ?? buffer.Length;
                        readTimeoutCts.CancelAfter(readTimeout);
                        int read;
                        try
                        {
                            read = await stream.ReadAsync(buffer.AsMemory(0, readCap), readTimeoutCts.Token);
                        }
                        finally
                        {
                            readTimeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        }
                        if (read == 0)
                            break;
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                        writtenTotal += read;
                        lock (task.ChunksSyncRoot)
                        {
                            if (task.Chunks.Count > 0)
                                task.Chunks[0].Current = writtenTotal;
                        }
                        onBytesWritten(read);
                        if (options.BandwidthLimiter is not null)
                            await options.BandwidthLimiter.WaitAsync(read, ct);
                    }
                    await fs.FlushAsync(ct);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (NonRetryableDownloadException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    attempt++;
                    if (attempt > options.MaxRetries)
                        throw;
                    var delay = ex is RetryableHttpException { RetryAfter: TimeSpan ra }
                        ? ra
                        : TimeSpan.FromSeconds(Math.Min(1.5 * attempt, 6.0));
                    onLog?.Invoke($"[{task.FileName}] 连接断开 ({ex.Message})，{delay.TotalSeconds:F1}s 后重试 ({attempt}/{options.MaxRetries})...");
                    await Task.Delay(delay, ct);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static void ScrubSensitiveHeaders(DownloadTaskItem task)
    {
        var sensitiveKeys = task.ExtraHeaders.Keys
            .Where(k => k.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in sensitiveKeys)
            task.ExtraHeaders.Remove(k);
    }

    public static void EnsureDiskSpaceAvailable(string directory, long requiredBytes)
    {
        if (requiredBytes <= 0)
            return;
        try
        {
            var fullDir = Path.GetFullPath(directory);
            var root = Path.GetPathRoot(fullDir);
            if (string.IsNullOrWhiteSpace(root))
                return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
            {
                throw new IOException(
                    $"磁盘 {drive.Name} 剩余空间不足（需要 {DownloadTaskItem.FormatBytes(requiredBytes)}，当前可用 {DownloadTaskItem.FormatBytes(drive.AvailableFreeSpace)}）");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // 网络 UNC 路径等无法查询 DriveInfo 时跳过预检
        }
    }

    private static bool ValidateChunks(List<ChunkState> chunks, long totalSize)
    {
        long expected = 0;
        foreach (var c in chunks.OrderBy(x => x.Start))
        {
            if (c.Start != expected || c.End < c.Start)
                return false;
            if (c.Current < c.Start || c.Current > c.End + 1)
                return false;
            expected = c.End + 1;
        }
        return expected == totalSize;
    }
}
