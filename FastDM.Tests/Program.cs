using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FastDM.Core;
using FastDM.Models;

namespace FastDM.Tests;

internal static class Program
{
    private static readonly byte[] Payload = CreatePayload(1024 * 1024); // 1 MB
    private static readonly string ExpectedHash = Sha256(Payload);

    private static async Task<int> Main()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("MultithreadRangeDownload", TestMultithreadRangeDownload),
            ("NoRangeFallbackDownload", TestNoRangeFallback),
            ("ProxyPortRouting", TestProxyPortRouting),
            ("PauseAndResumeCheckpoint", TestPauseAndResume),
            ("AutoReconnectOnMidStreamDrop", TestAutoReconnectOnDrop),
            ("BridgeServerAndHeaderForwarding", TestBridgeServerAndHeaders),
            ("FileNameResolutionAndDedup", TestFileNameResolutionAndDedup),
            ("GitHubUpdateChecker", TestGitHubUpdateChecker),
            ("DynamicSegmentationWorkStealing", TestDynamicSegmentationWorkStealing),
            ("FileHashServiceVerification", TestFileHashServiceVerification),
            ("CategorySubfolderOrganization", TestCategorySubfolderOrganization),
            ("DuplicateUrlDetection", TestDuplicateUrlDetection),
            ("BridgeOriginAndTokenSecurity", TestBridgeOriginAndTokenSecurity),
            ("SensitiveHeaderCleanupOnComplete", TestSensitiveHeaderCleanupOnComplete),
            ("GlobalBandwidthLimiter", TestGlobalBandwidthLimiter),
            ("RefreshExpiredUrlAndResume", TestRefreshExpiredUrlAndResume),
            ("AsyncRestartAndDeleteNoRace", TestAsyncRestartAndDeleteNoRace),
            ("ProxyConfigFormatting", TestProxyConfigFormatting),
            ("DesktopSiteBlacklistAndBypassConfig", TestDesktopSiteBlacklistAndBypassConfig),
        };

        int passed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FAIL] {name}: {ex}");
                return 1;
            }
        }

        Console.WriteLine($"\nAll {passed}/{tests.Length} FastDM tests passed!");
        return 0;
    }

    private static byte[] CreatePayload(int size)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++)
            data[i] = (byte)((i * 37 + 13) & 0xFF);
        return data;
    }

    private static string Sha256(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data));

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Assertion failed: " + message);
    }

    private static int GetFreePort()
    {
        using var sock = new TcpListener(IPAddress.Loopback, 0);
        sock.Start();
        return ((IPEndPoint)sock.LocalEndpoint).Port;
    }

    private static async Task TestMultithreadRangeDownload()
    {
        using var server = new LocalTestServer(Payload, supportRange: true);
        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/files/test.bin",
                SaveDirectory = tmpDir,
                FileName = "direct.bin",
                ThreadCount = 8
            };

            var engine = new DownloadEngine();
            await engine.DownloadAsync(task, new EngineOptions(NoProxy: true), null, null, null, CancellationToken.None);

            Assert(task.Status == DownloadStatus.Completed, $"Expected Completed, got {task.Status}");
            Assert(server.RangeRequests.Count == 8, $"Expected 8 range requests, got {server.RangeRequests.Count}");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == ExpectedHash, "SHA-256 mismatch");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestNoRangeFallback()
    {
        using var server = new LocalTestServer(Payload, supportRange: false);
        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/files/single.bin",
                SaveDirectory = tmpDir,
                FileName = "single.bin",
                ThreadCount = 4
            };

            var engine = new DownloadEngine();
            await engine.DownloadAsync(task, new EngineOptions(NoProxy: true), null, null, null, CancellationToken.None);

            Assert(task.Status == DownloadStatus.Completed, "Expected Completed");
            Assert(!task.SupportsRange, "Expected SupportsRange == false");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == ExpectedHash, "SHA-256 mismatch");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestProxyPortRouting()
    {
        using var origin = new LocalTestServer(Payload, supportRange: true);
        using var proxy = new LocalHttpProxyServer();
        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"{origin.BaseUrl}/files/proxied.bin",
                SaveDirectory = tmpDir,
                FileName = "proxied.bin",
                ThreadCount = 4
            };

            var engine = new DownloadEngine();
            await engine.DownloadAsync(
                task,
                new EngineOptions(ProxyAddress: $"http://127.0.0.1:{proxy.Port}"),
                null, null, null, CancellationToken.None);

            Assert(task.Status == DownloadStatus.Completed, "Expected Completed");
            Assert(proxy.ProxiedCount >= 5, $"Expected >=5 proxied requests (1 HEAD + 4 GET), got {proxy.ProxiedCount}");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == ExpectedHash, "SHA-256 mismatch");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestPauseAndResume()
    {
        using var server = new LocalTestServer(Payload, supportRange: true, chunkDelayMs: 25);
        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/files/resume.bin",
                SaveDirectory = tmpDir,
                FileName = "resume.bin",
                ThreadCount = 4
            };

            var engine = new DownloadEngine();
            using var pauseCts = new CancellationTokenSource();

            bool paused = false;
            try
            {
                await engine.DownloadAsync(
                    task,
                    new EngineOptions(NoProxy: true, BufferSize: 32 * 1024),
                    onProgress: t =>
                    {
                        if (t.DownloadedBytes >= 128 * 1024 && !pauseCts.IsCancellationRequested)
                            pauseCts.Cancel();
                    },
                    onLog: null,
                    onCheckpointDirty: null,
                    ct: pauseCts.Token);
            }
            catch (OperationCanceledException)
            {
                paused = true;
            }

            Assert(paused, "Expected download to pause");
            Assert(task.Status == DownloadStatus.Paused, $"Expected Paused, got {task.Status}");
            Assert(File.Exists(task.TempPath), "Expected .fastdm temp file to persist");
            Assert(task.DownloadedBytes > 0 && task.DownloadedBytes < Payload.Length, "Expected partial progress");

            var logs = new ConcurrentBag<string>();
            await engine.DownloadAsync(
                task,
                new EngineOptions(NoProxy: true, BufferSize: 32 * 1024),
                null,
                onLog: msg => logs.Add(msg),
                null,
                CancellationToken.None);

            Assert(task.Status == DownloadStatus.Completed, "Expected Completed after resume");
            Assert(logs.Any(l => l.Contains("检测到断点")), "Expected resume log message");
            Assert(!File.Exists(task.TempPath), "Expected .fastdm temp file removed after completion");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == ExpectedHash, "SHA-256 mismatch after resume");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestAutoReconnectOnDrop()
    {
        using var server = new LocalTestServer(Payload, supportRange: true, dropFirstLargeRangeOnce: true);
        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/files/flaky.bin",
                SaveDirectory = tmpDir,
                FileName = "flaky.bin",
                ThreadCount = 4
            };

            var logs = new ConcurrentBag<string>();
            var engine = new DownloadEngine();
            await engine.DownloadAsync(
                task,
                new EngineOptions(NoProxy: true, MaxRetries: 3),
                null,
                onLog: msg => logs.Add(msg),
                null,
                CancellationToken.None);

            Assert(task.Status == DownloadStatus.Completed, "Expected Completed after auto-reconnect");
            Assert(server.RangeRequests.Count == 5, $"Expected 5 range requests (4 initial + 1 reconnect), got {server.RangeRequests.Count}");
            Assert(logs.Any(l => l.Contains("重连")), "Expected reconnect log entry");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == ExpectedHash, "SHA-256 mismatch after reconnect");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestBridgeServerAndHeaders()
    {
        using var origin = new LocalTestServer(Payload, supportRange: true);
        var received = new ConcurrentQueue<BrowserDownloadRequest>();
        int bridgePort = GetFreePort();
        using var bridge = new BridgeServer(
            onDownload: req =>
            {
                received.Enqueue(req);
                return new { ok = true, accepted = true };
            },
            onPing: () => new { ok = true, app = "FastDM", busy = false });
        bridge.Start(bridgePort);

        var tmpDir = CreateTempDir();
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            var pingJson = await client.GetStringAsync($"http://127.0.0.1:{bridgePort}/api/ping");
            Assert(pingJson.Contains("\"FastDM\""), "Unexpected ping response: " + pingJson);

            var body = JsonSerializer.Serialize(new
            {
                url = $"{origin.BaseUrl}/protected/data.bin",
                filename = "browser_file.bin",
                cookies = "session=xyz789",
                referrer = "https://example.org/downloads"
            });
            var resp = await client.PostAsync(
                $"http://127.0.0.1:{bridgePort}/api/download",
                new StringContent(body, Encoding.UTF8, "application/json"));
            resp.EnsureSuccessStatusCode();

            Assert(received.TryDequeue(out var req), "Expected bridge request");
            var task = new DownloadTaskItem
            {
                Url = req!.Url,
                SaveDirectory = tmpDir,
                FileName = req.FileName ?? "out.bin",
                ThreadCount = 4,
                ExtraHeaders = req.ExtraHeaders
            };

            var engine = new DownloadEngine();
            await engine.DownloadAsync(task, new EngineOptions(NoProxy: true), null, null, null, CancellationToken.None);

            Assert(task.Status == DownloadStatus.Completed, "Expected Completed");
            Assert(origin.SeenCookies.All(c => c == "session=xyz789"), "Cookie header was not forwarded");
            Assert(origin.SeenReferers.All(r => r == "https://example.org/downloads"), "Referer header was not forwarded");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == ExpectedHash, "SHA-256 mismatch");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestFileNameResolutionAndDedup()
    {
        // 1. 测试 RFC 5987 UTF-8 中文 Content-Disposition
        var rfc5987 = DownloadEngine.ExtractFileName(
            "https://example.com/api/download?id=99",
            rawContentDisposition: "attachment; filename*=UTF-8''%E4%B8%AD%E6%96%87%E6%B5%8B%E8%AF%95.zip");
        Assert(rfc5987 == "中文测试.zip", $"Expected 中文测试.zip, got {rfc5987}");

        // 2. 测试服务器发送原始 UTF-8 字节被 Latin-1 解码后的乱码恢复
        var mojibake = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("中文报告.pdf"));
        var recovered = DownloadEngine.ExtractFileName(
            "https://example.com/get",
            rawContentDisposition: $"attachment; filename=\"{mojibake}\"");
        Assert(recovered == "中文报告.pdf", $"Expected 中文报告.pdf, got {recovered}");

        // 3. 测试签名 URL 查询参数 response-content-disposition
        var fromQuery = DownloadEngine.ExtractFileName(
            "https://oss.example.com/abc123?response-content-disposition=attachment%3B%20filename%3D%22oss_pkg.7z%22");
        Assert(fromQuery == "oss_pkg.7z", $"Expected oss_pkg.7z, got {fromQuery}");

        // 4. 测试无扩展名时根据 Content-Type 补全扩展名
        var fromMime = DownloadEngine.ExtractFileName(
            "https://example.com/getfile",
            contentType: "application/pdf");
        Assert(fromMime == "getfile.pdf", $"Expected getfile.pdf, got {fromMime}");

        // 5. 端到端测试：AddTask 自动探测真实文件名 + 同名文件自动编号
        using var server = new LocalTestServer(
            Payload,
            supportRange: true,
            contentDisposition: "attachment; filename*=UTF-8''%E6%B5%8B%E8%AF%95%E5%AE%89%E8%A3%85%E5%8C%85.zip");
        var tmpDir = CreateTempDir();
        try
        {
            var task1 = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/api/download?id=1",
                SaveDirectory = tmpDir,
                FileName = "download",
                AutoDetectFileName = true,
                ThreadCount = 4
            };
            var engine = new DownloadEngine();
            await engine.DownloadAsync(task1, new EngineOptions(NoProxy: true), null, null, null, CancellationToken.None);
            Assert(task1.FileName == "测试安装包.zip", $"Expected 测试安装包.zip, got {task1.FileName}");
            Assert(File.Exists(Path.Combine(tmpDir, "测试安装包.zip")), "Expected file 测试安装包.zip to exist");

            // 再次下载同名文件，应自动编号为 测试安装包 (1).zip
            var task2 = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/api/download?id=1",
                SaveDirectory = tmpDir,
                FileName = "download",
                AutoDetectFileName = true,
                ThreadCount = 4
            };
            await engine.DownloadAsync(task2, new EngineOptions(NoProxy: true), null, null, null, CancellationToken.None);
            Assert(task2.FileName == "测试安装包 (1).zip", $"Expected 测试安装包 (1).zip, got {task2.FileName}");
            Assert(File.Exists(Path.Combine(tmpDir, "测试安装包 (1).zip")), "Expected deduplicated file to exist");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestGitHubUpdateChecker()
    {
        // 1. 版本号比较规则校验
        Assert(UpdateChecker.CompareVersions("1.0.2.261128", "1.0.1.261128") > 0, "Expected 1.0.2 > 1.0.1");
        Assert(UpdateChecker.CompareVersions("1.0.1.261129", "1.0.1.261128") > 0, "Expected newer date > older date");
        Assert(UpdateChecker.CompareVersions("v1.0.1.261128", "1.0.1.261128") == 0, "Expected equal ignoring v prefix");
        Assert(UpdateChecker.CompareVersions("1.0.0.261128", "1.0.1.261128") < 0, "Expected 1.0.0 < 1.0.1");

        // 2. 本地模拟 GitHub Releases API 响应
        int port = GetFreePort();
        using var mockApi = new HttpListener();
        mockApi.Prefixes.Add($"http://127.0.0.1:{port}/");
        mockApi.Start();

        var serveTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                var ctx = await mockApi.GetContextAsync();
                var json = JsonSerializer.Serialize(new
                {
                    tag_name = "v1.0.5.261130",
                    html_url = "https://github.com/ztztndnb/FastDM/releases/tag/v1.0.5.261130",
                    body = "修复若干问题并新增检查更新功能",
                    assets = new[]
                    {
                        new
                        {
                            name = "FastDM-Setup-1.0.5.261130.exe",
                            browser_download_url = "https://github.com/ztztndnb/FastDM/releases/download/v1.0.5.261130/FastDM-Setup-1.0.5.261130.exe"
                        }
                    }
                });
                var bytes = Encoding.UTF8.GetBytes(json);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        var checker = new UpdateChecker();
        var apiUrl = $"http://127.0.0.1:{port}/repos/ztztndnb/FastDM/releases/latest";

        var newer = await checker.CheckLatestReleaseAsync(
            noProxy: true,
            currentVersionOverride: "1.0.1.261128",
            apiUrl: apiUrl);
        Assert(newer.HasUpdate, "Expected HasUpdate == true");
        Assert(newer.LatestVersion == "1.0.5.261130", $"Unexpected LatestVersion: {newer.LatestVersion}");
        Assert(newer.AssetFileName == "FastDM-Setup-1.0.5.261130.exe", "Expected installer asset");

        var same = await checker.CheckLatestReleaseAsync(
            noProxy: true,
            currentVersionOverride: "1.0.5.261130",
            apiUrl: apiUrl);
        Assert(!same.HasUpdate, "Expected HasUpdate == false when already latest");

        await serveTask;
    }

    private static async Task TestDynamicSegmentationWorkStealing()
    {
        // 让第 1 个分块（start == 0）明显变慢，迫使其他空闲线程触发动态分段抢活
        using var server = new LocalTestServer(
            Payload,
            supportRange: true,
            slowFirstRangeDelayMs: 60);
        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/files/dynamic.bin",
                SaveDirectory = tmpDir,
                FileName = "dynamic.bin",
                ThreadCount = 4
            };

            var logs = new ConcurrentBag<string>();
            var engine = new DownloadEngine();
            await engine.DownloadAsync(
                task,
                new EngineOptions(NoProxy: true, BufferSize: 16 * 1024, MinDynamicSplitBytes: 64 * 1024),
                null,
                onLog: msg => logs.Add(msg),
                null,
                CancellationToken.None);

            Assert(task.Status == DownloadStatus.Completed, $"Expected Completed, got {task.Status}");
            Assert(task.Chunks.Count > 4, $"Expected dynamic split to create >4 chunks, got {task.Chunks.Count}");
            Assert(logs.Any(l => l.Contains("动态分段")), "Expected dynamic segmentation log");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == ExpectedHash, "SHA-256 mismatch after dynamic segmentation");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestFileHashServiceVerification()
    {
        var tmpDir = CreateTempDir();
        try
        {
            var path = Path.Combine(tmpDir, "hash_sample.bin");
            await File.WriteAllBytesAsync(path, Payload);

            var result = await FileHashService.ComputeAsync(path);
            var expectedMd5 = Convert.ToHexString(MD5.HashData(Payload)).ToLowerInvariant();
            Assert(result.Md5 == expectedMd5, "MD5 mismatch");
            Assert(result.Sha256 == ExpectedHash.ToLowerInvariant(), "SHA-256 mismatch");
            Assert(FileHashService.VerifyExpectedHash(result, expectedMd5.ToUpperInvariant()) == true, "Expected MD5 match");
            Assert(FileHashService.VerifyExpectedHash(result, ExpectedHash) == true, "Expected SHA-256 match");
            Assert(FileHashService.VerifyExpectedHash(result, "00000000000000000000000000000000") == false, "Expected mismatch");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestCategorySubfolderOrganization()
    {
        using var server = new LocalTestServer(
            Payload,
            supportRange: true,
            contentDisposition: "attachment; filename=\"archive_pkg.zip\"");
        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/api/get?id=100",
                SaveDirectory = tmpDir,
                FileName = "get",
                AutoDetectFileName = true,
                OrganizeByCategory = true,
                ThreadCount = 4
            };
            var engine = new DownloadEngine();
            await engine.DownloadAsync(task, new EngineOptions(NoProxy: true), null, null, null, CancellationToken.None);

            var expectedPath = Path.Combine(tmpDir, "Compressed", "archive_pkg.zip");
            Assert(File.Exists(expectedPath), $"Expected file in Compressed subfolder: {expectedPath}");
            Assert(task.FullPath == expectedPath, $"Unexpected task.FullPath: {task.FullPath}");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static Task TestDuplicateUrlDetection()
    {
        var tmpDir = CreateTempDir();
        try
        {
            var mgr = new DownloadManager(
                new AppSettings { DefaultSaveDirectory = tmpDir },
                Path.Combine(tmpDir, "tasks.json"));
            var added = mgr.AddTask("https://example.com/pkg.zip", autoStart: false);
            var found = mgr.FindDuplicateTask("HTTPS://EXAMPLE.COM/pkg.zip");
            Assert(found is not null && found.Id == added.Id, "Expected duplicate task to be detected");
            Assert(mgr.FindDuplicateTask("https://example.com/other.zip") is null, "Expected non-duplicate to return null");
            return Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestBridgeOriginAndTokenSecurity()
    {
        int port = GetFreePort();
        using var bridge = new BridgeServer(
            onDownload: _ => new { ok = true },
            onPing: () => new { ok = true, app = "FastDM" },
            tokenProvider: () => "secret-token-123");
        bridge.Start(port);

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        // 1. 普通网页 Origin 必须返回 403
        using var evilReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/ping");
        evilReq.Headers.TryAddWithoutValidation("Origin", "https://evil-site.example");
        using var evilResp = await client.SendAsync(evilReq);
        Assert(evilResp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 for web Origin, got {(int)evilResp.StatusCode}");

        // 2. 扩展 Origin 但缺 Token 必须返回 401
        using var noTokenReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/ping");
        noTokenReq.Headers.TryAddWithoutValidation("Origin", "chrome-extension://abcdefghijklmnop");
        using var noTokenResp = await client.SendAsync(noTokenReq);
        Assert(noTokenResp.StatusCode == HttpStatusCode.Unauthorized, $"Expected 401 without token, got {(int)noTokenResp.StatusCode}");

        // 3. 扩展 Origin + 正确 Token 必须返回 200 且回显精确 Origin（而非 *）
        using var okReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/ping");
        okReq.Headers.TryAddWithoutValidation("Origin", "chrome-extension://abcdefghijklmnop");
        okReq.Headers.TryAddWithoutValidation("X-FastDM-Token", "secret-token-123");
        using var okResp = await client.SendAsync(okReq);
        Assert(okResp.StatusCode == HttpStatusCode.OK, $"Expected 200 with valid extension Origin + token, got {(int)okResp.StatusCode}");
        var allowOrigin = okResp.Headers.GetValues("Access-Control-Allow-Origin").FirstOrDefault();
        Assert(allowOrigin == "chrome-extension://abcdefghijklmnop", $"Unexpected ACAO: {allowOrigin}");
    }

    private static async Task TestSensitiveHeaderCleanupOnComplete()
    {
        using var server = new LocalTestServer(Payload, supportRange: true);
        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/files/secret.bin",
                SaveDirectory = tmpDir,
                FileName = "secret.bin",
                ThreadCount = 4,
                ExtraHeaders = new Dictionary<string, string>
                {
                    ["Cookie"] = "auth=supersecret",
                    ["Authorization"] = "Bearer token123",
                    ["Referer"] = "https://example.com/"
                }
            };
            var engine = new DownloadEngine();
            await engine.DownloadAsync(task, new EngineOptions(NoProxy: true), null, null, null, CancellationToken.None);

            Assert(task.Status == DownloadStatus.Completed, "Expected Completed");
            Assert(!task.ExtraHeaders.ContainsKey("Cookie"), "Expected Cookie to be scrubbed after completion");
            Assert(!task.ExtraHeaders.ContainsKey("Authorization"), "Expected Authorization to be scrubbed after completion");
            Assert(task.ExtraHeaders.ContainsKey("Referer"), "Expected non-sensitive Referer to remain");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestGlobalBandwidthLimiter()
    {
        var smallPayload = CreatePayload(256 * 1024); // 256 KB
        var expectedSmallHash = Sha256(smallPayload);
        using var server = new LocalTestServer(smallPayload, supportRange: true);
        var tmpDir = CreateTempDir();
        try
        {
            // 限速 200 KB/s，256 KB 数据在扣除初始 0.5s 突发桶(100 KB)后至少耗时 ~0.5s+
            var limiter = new BandwidthLimiter(200 * 1024);
            var task = new DownloadTaskItem
            {
                Url = $"{server.BaseUrl}/files/throttled.bin",
                SaveDirectory = tmpDir,
                FileName = "throttled.bin",
                ThreadCount = 4
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var engine = new DownloadEngine();
            await engine.DownloadAsync(
                task,
                new EngineOptions(NoProxy: true, BufferSize: 32 * 1024, BandwidthLimiter: limiter),
                null, null, null, CancellationToken.None);
            sw.Stop();

            Assert(task.Status == DownloadStatus.Completed, "Expected Completed");
            Assert(sw.ElapsedMilliseconds >= 450, $"Expected limiter to pace download (>=450ms), actual {sw.ElapsedMilliseconds}ms");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == expectedSmallHash, "SHA-256 mismatch under rate limiter");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestRefreshExpiredUrlAndResume()
    {
        using var server = new LocalTestServer(Payload, supportRange: true, chunkDelayMs: 25);
        var tmpDir = CreateTempDir();
        try
        {
            var mgr = new DownloadManager(
                new AppSettings { DefaultSaveDirectory = tmpDir, DefaultThreads = 4 },
                Path.Combine(tmpDir, "tasks.json"));

            var task = mgr.AddTask($"{server.BaseUrl}/files/expired.bin", saveDirectory: tmpDir, fileName: "refreshed.bin", threadCount: 4, autoStart: true);

            // 等待下载到一定进度后暂停
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (task.DownloadedBytes < 128 * 1024 && DateTime.UtcNow < deadline)
                await Task.Delay(30);

            await mgr.PauseTaskAsync(task);
            Assert(task.Status == DownloadStatus.Paused, $"Expected Paused, got {task.Status}");
            long beforeResume = task.DownloadedBytes;
            Assert(beforeResume > 0 && beforeResume < Payload.Length, "Expected partial download before refresh");

            // 模拟旧 URL 失效后，用新 URL 刷新地址并继续断点续传
            await mgr.RefreshTaskAddressAsync(task, $"{server.BaseUrl}/files/new_signed_url.bin", newCookie: "fresh=1", autoResume: true);

            var finishDeadline = DateTime.UtcNow.AddSeconds(15);
            while (task.Status != DownloadStatus.Completed && task.Status != DownloadStatus.Error && DateTime.UtcNow < finishDeadline)
                await Task.Delay(50);

            Assert(task.Status == DownloadStatus.Completed, $"Expected Completed after URL refresh, got {task.Status} ({task.StatusMessage})");
            var actual = await File.ReadAllBytesAsync(task.FullPath);
            Assert(Sha256(actual) == ExpectedHash, "SHA-256 mismatch after URL refresh resume");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestAsyncRestartAndDeleteNoRace()
    {
        using var server = new LocalTestServer(Payload, supportRange: true, chunkDelayMs: 30);
        var tmpDir = CreateTempDir();
        try
        {
            var mgr = new DownloadManager(
                new AppSettings { DefaultSaveDirectory = tmpDir, DefaultThreads = 4 },
                Path.Combine(tmpDir, "tasks.json"));

            var task = mgr.AddTask($"{server.BaseUrl}/files/race.bin", saveDirectory: tmpDir, fileName: "race.bin", threadCount: 4, autoStart: true);
            await Task.Delay(120);

            // 在下载进行中直接异步重启，验证不会因句柄占用或 _activeDownloads 未清理而失败
            await mgr.RestartTaskAsync(task);
            await Task.Delay(120);
            Assert(task.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Completed,
                $"Expected active status after RestartTaskAsync, got {task.Status}");

            // 在下载进行中直接异步删除任务与临时文件
            var tempPath = task.TempPath;
            await mgr.DeleteTaskAsync(task, deleteFiles: true);
            Assert(!mgr.Tasks.Contains(task), "Expected task removed from list");
            Assert(!File.Exists(tempPath), "Expected .fastdm temp file cleanly deleted after handle closed");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static Task TestProxyConfigFormatting()
    {
        var s = new AppSettings { UseProxy = true, ProxyProtocol = "socks5", ProxyHost = "127.0.0.1", ProxyPort = 10808, ProxyUsername = "alice", ProxyPassword = "pw" };
        Assert(s.GetProxyAddress() == "socks5://127.0.0.1:10808", $"Unexpected socks5 proxy: {s.GetProxyAddress()}");
        using var client = DownloadEngine.CreateHttpClient(new EngineOptions(ProxyAddress: s.GetProxyAddress(), ProxyUsername: s.ProxyUsername, ProxyPassword: s.ProxyPassword));
        Assert(client is not null, "Expected HttpClient with SOCKS5 + credentials");

        s.ProxyProtocol = "http";
        s.ProxyPort = 7890;
        Assert(s.GetProxyAddress() == "http://127.0.0.1:7890", $"Unexpected http proxy: {s.GetProxyAddress()}");
        return Task.CompletedTask;
    }

    private static async Task TestDesktopSiteBlacklistAndBypassConfig()
    {
        var settings = new AppSettings
        {
            BlockedSites = "example.com, localhost\n.blocked.org",
            BypassModifierKey = "ctrl+shift"
        };

        Assert(settings.IsSiteBlocked("https://example.com/a.zip"), "Exact domain should be blocked");
        Assert(settings.IsSiteBlocked("https://dl.example.com/a.zip"), "Subdomain should be blocked");
        Assert(settings.IsSiteBlocked("http://sub.blocked.org/file.exe"), "Leading-dot domain rule should block subdomain");
        Assert(!settings.IsSiteBlocked("https://notexample.com/a.zip"), "Unrelated suffix must not be blocked");
        Assert(settings.GetNormalizedBypassKey() == "Ctrl+Shift", $"Unexpected bypass key: {settings.GetNormalizedBypassKey()}");

        int port = GetFreePort();
        int acceptedCount = 0;
        using var bridge = new BridgeServer(
            onDownload: _ =>
            {
                Interlocked.Increment(ref acceptedCount);
                return new { ok = true };
            },
            onPing: () => new
            {
                ok = true,
                app = "FastDM",
                config = new { blockedSites = settings.GetBlockedSiteList(), bypassKey = settings.GetNormalizedBypassKey() }
            },
            configProvider: () => new { blockedSites = settings.GetBlockedSiteList(), bypassKey = settings.GetNormalizedBypassKey() },
            isSiteBlocked: url => settings.IsSiteBlocked(url));
        bridge.Start(port);

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        // 1. 验证 /api/config 下发桌面端屏蔽网站与绕过按键
        var cfgJson = await client.GetStringAsync($"http://127.0.0.1:{port}/api/config");
        using (var cfgDoc = JsonDocument.Parse(cfgJson))
        {
            var cfg = cfgDoc.RootElement.GetProperty("config");
            var bypassKey = cfg.GetProperty("bypassKey").GetString();
            var sites = cfg.GetProperty("blockedSites").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert(bypassKey == "Ctrl+Shift", $"Expected Ctrl+Shift in config, got {bypassKey}");
            Assert(sites.Contains("example.com") && sites.Contains("localhost") && sites.Contains("blocked.org"),
                $"Unexpected blockedSites: {cfgJson}");
        }

        // 2. 验证被屏蔽站点提交到 /api/download 时返回 ok:false, blocked:true 且不触发任务
        var blockedBody = JsonSerializer.Serialize(new { url = "https://dl.example.com/secret.zip" });
        using var blockedResp = await client.PostAsync(
            $"http://127.0.0.1:{port}/api/download",
            new StringContent(blockedBody, Encoding.UTF8, "application/json"));
        var blockedText = await blockedResp.Content.ReadAsStringAsync();
        Assert(blockedText.Contains("\"ok\":false") && blockedText.Contains("\"blocked\":true"), $"Expected blocked response: {blockedText}");
        Assert(acceptedCount == 0, "Blocked site must not invoke onDownload");

        // 3. 验证未屏蔽站点正常接管
        var okBody = JsonSerializer.Serialize(new { url = "https://github.com/ztztndnb/FastDM/releases/a.exe" });
        using var okResp = await client.PostAsync(
            $"http://127.0.0.1:{port}/api/download",
            new StringContent(okBody, Encoding.UTF8, "application/json"));
        var okText = await okResp.Content.ReadAsStringAsync();
        Assert(okText.Contains("\"ok\":true"), $"Expected ok response: {okText}");
        Assert(acceptedCount == 1, "Allowed site should invoke onDownload");
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FastDM_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class LocalTestServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly byte[] _payload;
        private readonly bool _supportRange;
        private readonly int _chunkDelayMs;
        private readonly int _slowFirstRangeDelayMs;
        private readonly bool _dropFirstLargeRangeOnce;
        private readonly string? _contentDisposition;
        private int _droppedFlag;

        public string BaseUrl { get; }
        public ConcurrentBag<(long Start, long End)> RangeRequests { get; } = new();
        public ConcurrentBag<string> SeenCookies { get; } = new();
        public ConcurrentBag<string> SeenReferers { get; } = new();

        public LocalTestServer(
            byte[] payload,
            bool supportRange,
            int chunkDelayMs = 0,
            bool dropFirstLargeRangeOnce = false,
            string? contentDisposition = null,
            int slowFirstRangeDelayMs = 0)
        {
            _payload = payload;
            _supportRange = supportRange;
            _chunkDelayMs = chunkDelayMs;
            _dropFirstLargeRangeOnce = dropFirstLargeRangeOnce;
            _contentDisposition = contentDisposition;
            _slowFirstRangeDelayMs = slowFirstRangeDelayMs;

            int port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var resp = ctx.Response;
            try
            {
                if (!string.IsNullOrEmpty(req.Headers["Cookie"]))
                    SeenCookies.Add(req.Headers["Cookie"]!);
                if (!string.IsNullOrEmpty(req.Headers["Referer"]))
                    SeenReferers.Add(req.Headers["Referer"]!);

                if (req.HttpMethod == "HEAD")
                {
                    resp.StatusCode = 200;
                    resp.ContentLength64 = _payload.Length;
                    if (_supportRange) resp.Headers["Accept-Ranges"] = "bytes";
                    if (!string.IsNullOrEmpty(_contentDisposition))
                        resp.Headers["Content-Disposition"] = _contentDisposition;
                    resp.Headers["ETag"] = "\"fastdm-etag-1\"";
                    resp.Close();
                    return;
                }

                var rangeHeader = req.Headers["Range"];
                if (_supportRange && !string.IsNullOrEmpty(rangeHeader))
                {
                    var m = Regex.Match(rangeHeader, @"bytes=(\d+)-(\d*)");
                    if (m.Success)
                    {
                        long start = long.Parse(m.Groups[1].Value);
                        long end = string.IsNullOrEmpty(m.Groups[2].Value)
                            ? _payload.Length - 1
                            : Math.Min(long.Parse(m.Groups[2].Value), _payload.Length - 1);
                        RangeRequests.Add((start, end));

                        int length = (int)(end - start + 1);
                        resp.StatusCode = 206;
                        resp.Headers["Accept-Ranges"] = "bytes";
                        resp.Headers["ETag"] = "\"fastdm-etag-1\"";
                        resp.Headers["Content-Range"] = $"bytes {start}-{end}/{_payload.Length}";
                        resp.ContentLength64 = length;

                        if (_dropFirstLargeRangeOnce && length > 1024 && Interlocked.Exchange(ref _droppedFlag, 1) == 0)
                        {
                            await resp.OutputStream.WriteAsync(_payload.AsMemory((int)start, length / 2));
                            await resp.OutputStream.FlushAsync();
                            resp.Abort();
                            return;
                        }

                        int effectiveDelay = _chunkDelayMs;
                        if (_slowFirstRangeDelayMs > 0 && start == 0)
                            effectiveDelay = _slowFirstRangeDelayMs;

                        if (effectiveDelay > 0)
                        {
                            int step = 16 * 1024;
                            for (int off = 0; off < length; off += step)
                            {
                                int count = Math.Min(step, length - off);
                                await resp.OutputStream.WriteAsync(_payload.AsMemory((int)start + off, count));
                                await resp.OutputStream.FlushAsync();
                                await Task.Delay(effectiveDelay);
                            }
                        }
                        else
                        {
                            await resp.OutputStream.WriteAsync(_payload.AsMemory((int)start, length));
                        }
                        resp.Close();
                        return;
                    }
                }

                resp.StatusCode = 200;
                resp.ContentLength64 = _payload.Length;
                if (_supportRange) resp.Headers["Accept-Ranges"] = "bytes";
                await resp.OutputStream.WriteAsync(_payload);
                resp.Close();
            }
            catch
            {
                try { resp.Abort(); } catch { }
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); _listener.Close(); } catch { }
        }
    }

    private sealed class LocalHttpProxyServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly HttpClient _forwardClient = new(new SocketsHttpHandler { UseProxy = false, AutomaticDecompression = DecompressionMethods.None });
        private int _count;

        public int Port { get; }
        public int ProxiedCount => Volatile.Read(ref _count);

        public LocalHttpProxyServer()
        {
            Port = GetFreePort();
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(requestLine)) return;

                    var parts = requestLine.Split(' ');
                    if (parts.Length < 2) return;
                    var method = new HttpMethod(parts[0]);
                    var targetUrl = parts[1];

                    var fwd = new HttpRequestMessage(method, targetUrl);
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        int colon = line.IndexOf(':');
                        if (colon <= 0) continue;
                        var key = line[..colon].Trim();
                        var val = line[(colon + 1)..].Trim();
                        if (key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
                            continue;
                        fwd.Headers.TryAddWithoutValidation(key, val);
                    }

                    Interlocked.Increment(ref _count);
                    using var resp = await _forwardClient.SendAsync(fwd, HttpCompletionOption.ResponseContentRead);
                    var body = method == HttpMethod.Head ? Array.Empty<byte>() : await resp.Content.ReadAsByteArrayAsync();

                    var sb = new StringBuilder();
                    sb.Append($"HTTP/1.1 {(int)resp.StatusCode} {resp.ReasonPhrase}\r\n");
                    foreach (var h in resp.Headers)
                        sb.Append($"{h.Key}: {string.Join(", ", h.Value)}\r\n");
                    foreach (var h in resp.Content.Headers)
                    {
                        if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.Append($"{h.Key}: {string.Join(", ", h.Value)}\r\n");
                    }
                    long contentLen = method == HttpMethod.Head
                        ? (resp.Content.Headers.ContentLength ?? 0)
                        : body.Length;
                    sb.Append($"Content-Length: {contentLen}\r\nConnection: close\r\n\r\n");

                    var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(headerBytes);
                    if (body.Length > 0)
                        await stream.WriteAsync(body);
                    await stream.FlushAsync();
                }
                catch
                {
                    // 忽略测试关闭时的连接中断
                }
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
            _forwardClient.Dispose();
        }
    }
}
