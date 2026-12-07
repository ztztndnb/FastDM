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
            ("ConcurrentSameFileNameNoCollision", TestConcurrentSameFileNameNoCollision),
            ("BandwidthLimiterHotWakeupAndReadSizing", TestBandwidthLimiterHotWakeupAndReadSizing),
            ("ProxyPortPreservedAndUpdateCheckerProxyAuth", TestProxyPortPreservedAndUpdateCheckerProxyAuth),
            ("DownloadManagerThreadSafeTaskAccess", TestDownloadManagerThreadSafeTaskAccess),
            ("IfRangeHeaderAndRemoteChangeAbort", TestIfRangeHeaderAndRemoteChangeAbort),
            ("Http4xxFastFailAndRetryAfter429", TestHttp4xxFastFailAndRetryAfter429),
            ("CheckpointSaveCoalescingAndConcurrencyHotFill", TestCheckpointSaveCoalescingAndConcurrencyHotFill),
            ("ChunkDisplayRowInPlaceSyncAndSignedUrlClipboard", TestChunkDisplayRowInPlaceSyncAndSignedUrlClipboard),
            ("SecretProtectorAndSettingsEncryption", TestSecretProtectorAndSettingsEncryption),
            ("BridgeServerRequestBodySizeLimit", TestBridgeServerRequestBodySizeLimit),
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

    private static async Task TestConcurrentSameFileNameNoCollision()
    {
        using var server = new LocalTestServer(
            Payload,
            supportRange: true,
            chunkDelayMs: 12,
            contentDisposition: "attachment; filename=\"concurrent.bin\"");
        var tmpDir = CreateTempDir();
        var tasksFile = Path.Combine(tmpDir, "tasks.json");
        try
        {
            // 1. 验证 EnsureUniqueFileName 会避开已存在的 .fastdm 临时文件
            await File.WriteAllBytesAsync(Path.Combine(tmpDir, "partial.zip.fastdm"), new byte[16]);
            var dedup = DownloadEngine.EnsureUniqueFileName(tmpDir, "partial.zip");
            Assert(dedup == "partial (1).zip", $"Expected partial (1).zip when .fastdm exists, got {dedup}");

            // 2. 验证两个同名自动命名任务并发下载不会互相踩踏 .fastdm
            var settings = new AppSettings
            {
                DefaultSaveDirectory = tmpDir,
                DefaultThreads = 4,
                MaxConcurrentDownloads = 4
            };
            var manager = new DownloadManager(settings, tasksFile);
            var t1 = manager.AddTask($"{server.BaseUrl}/api/dl?n=1", tmpDir, fileName: null, threadCount: 4, autoStart: true);
            var t2 = manager.AddTask($"{server.BaseUrl}/api/dl?n=2", tmpDir, fileName: null, threadCount: 4, autoStart: true);

            // 3. 验证两个显式指定相同文件名的任务并发下载也自动去重不冲突
            var t3 = manager.AddTask($"{server.BaseUrl}/api/dl?n=3", tmpDir, fileName: "manual.bin", threadCount: 4, autoStart: true);
            var t4 = manager.AddTask($"{server.BaseUrl}/api/dl?n=4", tmpDir, fileName: "manual.bin", threadCount: 4, autoStart: true);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while ((t1.Status != DownloadStatus.Completed ||
                    t2.Status != DownloadStatus.Completed ||
                    t3.Status != DownloadStatus.Completed ||
                    t4.Status != DownloadStatus.Completed) &&
                   sw.ElapsedMilliseconds < 15000)
            {
                await Task.Delay(50);
            }

            foreach (var t in new[] { t1, t2, t3, t4 })
            {
                Assert(t.Status == DownloadStatus.Completed, $"Expected {t.FileName} Completed, got {t.Status}: {t.StatusMessage}");
                Assert(File.Exists(t.FullPath), $"Missing output file {t.FullPath}");
                Assert(Sha256(await File.ReadAllBytesAsync(t.FullPath)) == ExpectedHash, $"Corrupted content for {t.FileName}");
            }

            Assert(!string.Equals(t1.FileName, t2.FileName, StringComparison.OrdinalIgnoreCase),
                $"Concurrent auto-named tasks collided: {t1.FileName} vs {t2.FileName}");
            Assert(!string.Equals(t3.FileName, t4.FileName, StringComparison.OrdinalIgnoreCase),
                $"Concurrent manual-named tasks collided: {t3.FileName} vs {t4.FileName}");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestBandwidthLimiterHotWakeupAndReadSizing()
    {
        var limiter = new BandwidthLimiter(50 * 1024); // 50 KB/s
        int slowReadSize = limiter.GetRecommendedReadSize(128 * 1024);
        Assert(slowReadSize >= 4 * 1024 && slowReadSize <= 16 * 1024,
            $"Expected small read slice under 50 KB/s, got {slowReadSize}");

        // 1. 低限速下透支 100 KB（理论需休眠约 8 秒），100ms 后解除限速应立即唤醒
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var waitTask = limiter.WaitAsync(100 * 1024, CancellationToken.None).AsTask();
        await Task.Delay(100);
        Assert(!waitTask.IsCompleted, "Expected WaitAsync to be sleeping under 50 KB/s");

        limiter.MaxBytesPerSecond = 0; // 改为不限速
        Assert(limiter.GetRecommendedReadSize(128 * 1024) == 128 * 1024, "Expected full buffer when unlimited");

        await waitTask.WaitAsync(TimeSpan.FromMilliseconds(800));
        sw.Stop();
        Assert(sw.ElapsedMilliseconds < 900, $"Expected immediate wakeup on unlimit, took {sw.ElapsedMilliseconds}ms");

        // 2. 限速从 10 KB/s 调大到 5 MB/s 也应立即唤醒
        limiter.MaxBytesPerSecond = 10 * 1024;
        var sw2 = System.Diagnostics.Stopwatch.StartNew();
        var waitTask2 = limiter.WaitAsync(80 * 1024, CancellationToken.None).AsTask();
        await Task.Delay(100);
        Assert(!waitTask2.IsCompleted, "Expected WaitAsync to be sleeping under 10 KB/s");

        limiter.MaxBytesPerSecond = 5 * 1024 * 1024;
        await waitTask2.WaitAsync(TimeSpan.FromMilliseconds(800));
        sw2.Stop();
        Assert(sw2.ElapsedMilliseconds < 900, $"Expected immediate wakeup on rate increase, took {sw2.ElapsedMilliseconds}ms");
    }

    private static async Task TestProxyPortPreservedAndUpdateCheckerProxyAuth()
    {
        // 1. 关闭代理时保留用户自定义端口，不重置为 7890
        Assert(AppSettings.TryResolveProxyPort("10808", 7890, useProxy: false, out int p1) && p1 == 10808,
            $"Expected custom port 10808 preserved when disabled, got {p1}");
        Assert(AppSettings.TryResolveProxyPort("", 10808, useProxy: false, out int p2) && p2 == 10808,
            $"Expected fallback port 10808 preserved when empty & disabled, got {p2}");
        Assert(!AppSettings.TryResolveProxyPort("99999", 10808, useProxy: true, out _),
            "Expected invalid port rejected when proxy is enabled");

        // 2. 验证 UpdateChecker 透传 ProxyUsername / ProxyPassword 到代理服务器
        int apiPort = GetFreePort();
        using var mockApi = new HttpListener();
        mockApi.Prefixes.Add($"http://127.0.0.1:{apiPort}/");
        mockApi.Start();

        var serveTask = Task.Run(async () =>
        {
            var ctx = await mockApi.GetContextAsync();
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                tag_name = "v1.0.9.261207",
                html_url = "https://github.com/ztztndnb/FastDM/releases/tag/v1.0.9.261207",
                body = "proxy auth test",
                assets = Array.Empty<object>()
            }));
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });

        using var proxy = new LocalHttpProxyServer(requireProxyAuth: true);
        var checker = new UpdateChecker();
        var result = await checker.CheckLatestReleaseAsync(
            proxyAddress: $"http://127.0.0.1:{proxy.Port}",
            currentVersionOverride: "1.0.8.261204",
            apiUrl: $"http://127.0.0.1:{apiPort}/releases/latest",
            proxyUsername: "fastdm_user",
            proxyPassword: "secret_pwd");

        await serveTask;
        Assert(result.HasUpdate && result.LatestVersion == "1.0.9.261207", "Expected update check to succeed through authenticated proxy");
        Assert(proxy.ProxiedCount >= 1, "Expected request routed via proxy");
        var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("fastdm_user:secret_pwd"));
        Assert(string.Equals(proxy.LastProxyAuthorization, expectedAuth, StringComparison.Ordinal),
            $"Expected Proxy-Authorization header '{expectedAuth}', got '{proxy.LastProxyAuthorization}'");
    }

    private static async Task TestDownloadManagerThreadSafeTaskAccess()
    {
        var tmpDir = CreateTempDir();
        var tasksFile = Path.Combine(tmpDir, "tasks.json");
        try
        {
            var manager = new DownloadManager(new AppSettings { DefaultSaveDirectory = tmpDir }, tasksFile);
            using var cts = new CancellationTokenSource();

            var readerTasks = Enumerable.Range(0, 4).Select(idx => Task.Run(() =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    _ = manager.SnapshotTasks();
                    _ = manager.QueuedCount;
                    _ = manager.FindDuplicateTask($"https://example.com/file_{idx}.zip");
                    _ = manager.IsPathOwnedByOtherTask(Path.Combine(tmpDir, $"file_{idx}.zip"), "other");
                }
            })).ToArray();

            for (int i = 0; i < 40; i++)
            {
                var item = manager.AddTask($"https://example.com/file_{i}.zip", tmpDir, $"file_{i}.zip", autoStart: false);
                if (i % 3 == 0)
                    await manager.DeleteTaskAsync(item, deleteFiles: false);
            }

            cts.Cancel();
            await Task.WhenAll(readerTasks);
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestIfRangeHeaderAndRemoteChangeAbort()
    {
        // 1. 强/弱 ETag 与 Last-Modified 选择规则
        Assert(DownloadEngine.SelectIfRangeValidator("\"strong-1\"", "Mon, 07 Dec 2026 00:00:00 GMT") == "\"strong-1\"",
            "Strong ETag should be preferred for If-Range");
        Assert(DownloadEngine.SelectIfRangeValidator("W/\"weak-1\"", "Mon, 07 Dec 2026 00:00:00 GMT") == "Mon, 07 Dec 2026 00:00:00 GMT",
            "Weak ETag must fall back to Last-Modified for If-Range");
        Assert(DownloadEngine.SelectIfRangeValidator("W/\"weak-1\"", null) is null,
            "Weak ETag without Last-Modified should omit If-Range");

        // 2. 验证分块请求携带 If-Range，且服务器因文件更新返回 200 OK 时立即快速失败不重试
        int port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        string? capturedIfRange = null;
        int rangeGetCalls = 0;
        var serveTask = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                ctx.Response.Headers["ETag"] = "\"ver-1\"";
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                if (ctx.Request.HttpMethod == "HEAD")
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = 65536;
                    ctx.Response.Close();
                    continue;
                }

                Interlocked.Increment(ref rangeGetCalls);
                capturedIfRange = ctx.Request.Headers["If-Range"];
                // 模拟远端文件变更：按 RFC 9110 返回 200 OK 而非 206
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = 4;
                await ctx.Response.OutputStream.WriteAsync(Encoding.ASCII.GetBytes("NEW!"));
                ctx.Response.Close();
            }
        });

        var tmpDir = CreateTempDir();
        try
        {
            var task = new DownloadTaskItem
            {
                Url = $"http://127.0.0.1:{port}/changed.bin",
                SaveDirectory = tmpDir,
                FileName = "changed.bin",
                ThreadCount = 1
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var engine = new DownloadEngine();
            bool threw = false;
            try
            {
                await engine.DownloadAsync(task, new EngineOptions(NoProxy: true, MaxRetries: 5), null, null, null, CancellationToken.None);
            }
            catch (IOException)
            {
                threw = true;
            }
            sw.Stop();

            Assert(threw, "Expected If-Range mismatch (HTTP 200) to throw");
            Assert(capturedIfRange == "\"ver-1\"", $"Expected If-Range '\"ver-1\"', got '{capturedIfRange}'");
            Assert(rangeGetCalls == 1, $"Expected fast-fail without retries (1 GET), got {rangeGetCalls}");
            Assert(sw.ElapsedMilliseconds < 1200, $"Expected fast-fail (<1200ms), took {sw.ElapsedMilliseconds}ms");
            Assert(task.Status == DownloadStatus.Error && task.StatusMessage.Contains("If-Range", StringComparison.OrdinalIgnoreCase),
                $"Unexpected error message: {task.StatusMessage}");
        }
        finally
        {
            listener.Stop();
            await serveTask;
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestHttp4xxFastFailAndRetryAfter429()
    {
        var smallPayload = CreatePayload(32 * 1024);
        var expectedSmallHash = Sha256(smallPayload);
        int port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        int forbiddenGets = 0;
        int rateLimitGets = 0;
        var serveTask = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                var path = ctx.Request.Url?.AbsolutePath ?? "/";
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                if (ctx.Request.HttpMethod == "HEAD")
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = smallPayload.Length;
                    ctx.Response.Close();
                    continue;
                }

                if (path == "/forbidden.bin")
                {
                    Interlocked.Increment(ref forbiddenGets);
                    ctx.Response.StatusCode = 403;
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                }
                else if (path == "/ratelimit.bin")
                {
                    int n = Interlocked.Increment(ref rateLimitGets);
                    if (n == 1)
                    {
                        ctx.Response.StatusCode = 429;
                        ctx.Response.Headers["Retry-After"] = "1";
                        ctx.Response.ContentLength64 = 0;
                        ctx.Response.Close();
                        continue;
                    }
                    ctx.Response.StatusCode = 206;
                    ctx.Response.Headers["Content-Range"] = $"bytes 0-{smallPayload.Length - 1}/{smallPayload.Length}";
                    ctx.Response.ContentLength64 = smallPayload.Length;
                    await ctx.Response.OutputStream.WriteAsync(smallPayload);
                    ctx.Response.Close();
                }
            }
        });

        var tmpDir = CreateTempDir();
        try
        {
            var engine = new DownloadEngine();

            // 1. 403 Forbidden 快速失败（不应触发 5 次重试）
            var t403 = new DownloadTaskItem
            {
                Url = $"http://127.0.0.1:{port}/forbidden.bin",
                SaveDirectory = tmpDir,
                FileName = "forbidden.bin",
                ThreadCount = 1
            };
            var sw403 = System.Diagnostics.Stopwatch.StartNew();
            bool threw403 = false;
            try
            {
                await engine.DownloadAsync(t403, new EngineOptions(NoProxy: true, MaxRetries: 5), null, null, null, CancellationToken.None);
            }
            catch (IOException)
            {
                threw403 = true;
            }
            sw403.Stop();

            Assert(threw403, "Expected 403 Forbidden to throw");
            Assert(forbiddenGets == 1, $"Expected 403 fast-fail in 1 GET, got {forbiddenGets}");
            Assert(sw403.ElapsedMilliseconds < 1200, $"Expected 403 fast-fail (<1200ms), took {sw403.ElapsedMilliseconds}ms");
            Assert(t403.Status == DownloadStatus.Error && t403.StatusMessage.Contains("403"),
                $"Expected 403 message, got {t403.StatusMessage}");

            // 2. 429 Too Many Requests 按 Retry-After: 1 退避后重试成功
            var t429 = new DownloadTaskItem
            {
                Url = $"http://127.0.0.1:{port}/ratelimit.bin",
                SaveDirectory = tmpDir,
                FileName = "ratelimit.bin",
                ThreadCount = 1
            };
            var sw429 = System.Diagnostics.Stopwatch.StartNew();
            await engine.DownloadAsync(t429, new EngineOptions(NoProxy: true, MaxRetries: 3), null, null, null, CancellationToken.None);
            sw429.Stop();

            Assert(t429.Status == DownloadStatus.Completed, $"Expected 429 retry to succeed, got {t429.Status}");
            Assert(rateLimitGets == 2, $"Expected 2 GETs (429 then 206), got {rateLimitGets}");
            Assert(sw429.ElapsedMilliseconds >= 850, $"Expected Retry-After (~1s) wait, actual {sw429.ElapsedMilliseconds}ms");
            Assert(Sha256(await File.ReadAllBytesAsync(t429.FullPath)) == expectedSmallHash, "SHA-256 mismatch after 429 retry");
        }
        finally
        {
            listener.Stop();
            await serveTask;
            Directory.Delete(tmpDir, true);
        }
    }

    private static async Task TestCheckpointSaveCoalescingAndConcurrencyHotFill()
    {
        var tmpDir = CreateTempDir();
        var tasksFile = Path.Combine(tmpDir, "tasks.json");
        using var server = new LocalTestServer(Payload, supportRange: true, chunkDelayMs: 35);
        try
        {
            using var manager = new DownloadManager(
                new AppSettings
                {
                    DefaultSaveDirectory = tmpDir,
                    DefaultThreads = 2,
                    MaxConcurrentDownloads = 1
                },
                tasksFile,
                saveDebounceMs: 150);

            // 1. 验证高频 RequestSaveTasks 在防抖窗口内被合并为 1 次落盘
            int beforeSaves = manager.SaveCount;
            for (int i = 0; i < 20; i++)
                manager.RequestSaveTasks();
            await Task.Delay(320);
            int deltaSaves = manager.SaveCount - beforeSaves;
            Assert(deltaSaves == 1, $"Expected 20 coalesced RequestSaveTasks calls to write once, actual {deltaSaves}");

            // 2. 验证调大 MaxConcurrentDownloads 后立即拉起排队中的任务
            var t1 = manager.AddTask($"{server.BaseUrl}/files/q1.bin", tmpDir, "q1.bin", threadCount: 2, autoStart: true);
            var t2 = manager.AddTask($"{server.BaseUrl}/files/q2.bin", tmpDir, "q2.bin", threadCount: 2, autoStart: true);
            var t3 = manager.AddTask($"{server.BaseUrl}/files/q3.bin", tmpDir, "q3.bin", threadCount: 2, autoStart: true);

            await Task.Delay(80);
            Assert(manager.ActiveDownloadCount == 1, $"Expected 1 active task initially, got {manager.ActiveDownloadCount}");
            Assert(manager.QueuedCount == 2, $"Expected 2 queued tasks initially, got {manager.QueuedCount}");

            manager.UpdateSettings(new AppSettings
            {
                DefaultSaveDirectory = tmpDir,
                DefaultThreads = 2,
                MaxConcurrentDownloads = 3
            }, persist: false);

            await Task.Delay(80);
            Assert(manager.ActiveDownloadCount >= 2,
                $"Expected queued tasks to start immediately after raising MaxConcurrentDownloads, active={manager.ActiveDownloadCount}");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while ((t1.Status != DownloadStatus.Completed ||
                    t2.Status != DownloadStatus.Completed ||
                    t3.Status != DownloadStatus.Completed) &&
                   sw.ElapsedMilliseconds < 15000)
            {
                await Task.Delay(50);
            }
            Assert(t1.Status == DownloadStatus.Completed && t2.Status == DownloadStatus.Completed && t3.Status == DownloadStatus.Completed,
                "Expected all 3 tasks to complete after raising concurrency limit");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }
    }

    private static Task TestChunkDisplayRowInPlaceSyncAndSignedUrlClipboard()
    {
        // 1. 验证 ChunkDisplayRow 原地更新：保持行对象引用不变，且值未变时不触发冗余 PropertyChanged
        var rows = new System.Collections.ObjectModel.ObservableCollection<ChunkDisplayRow>();
        var snap1 = new List<ChunkState>
        {
            new() { Index = 0, Start = 0, End = 999, Current = 250, Status = "下载中" },
            new() { Index = 1, Start = 1000, End = 1999, Current = 1500, Status = "下载中" }
        };
        ChunkDisplayRow.SyncCollection(rows, snap1);
        Assert(rows.Count == 2, "Expected 2 rows initially");
        var row0Ref = rows[0];
        var row1Ref = rows[1];

        int changedEvents = 0;
        row0Ref.PropertyChanged += (_, _) => changedEvents++;

        // 相同数据再次同步应不触发 PropertyChanged
        ChunkDisplayRow.SyncCollection(rows, snap1);
        Assert(changedEvents == 0, $"Expected 0 PropertyChanged for unchanged row, got {changedEvents}");
        Assert(ReferenceEquals(rows[0], row0Ref) && ReferenceEquals(rows[1], row1Ref), "Expected row references preserved");

        // 动态分段新增第 3 个分块并推进第 1 块进度
        var snap2 = new List<ChunkState>
        {
            new() { Index = 0, Start = 0, End = 999, Current = 500, Status = "下载中" },
            new() { Index = 1, Start = 1000, End = 1499, Current = 1500, Status = "完成" },
            new() { Index = 2, Start = 1500, End = 1999, Current = 1500, Status = "动态分段" }
        };
        ChunkDisplayRow.SyncCollection(rows, snap2);
        Assert(rows.Count == 3, "Expected 3 rows after dynamic split");
        Assert(ReferenceEquals(rows[0], row0Ref), "Row 0 reference must remain identical on in-place update");
        Assert(changedEvents > 0 && rows[0].Current == 500, "Row 0 should reflect updated Current");

        // 切换到更少分块的任务时自动裁剪多余行
        ChunkDisplayRow.SyncCollection(rows, [snap2[0]]);
        Assert(rows.Count == 1 && ReferenceEquals(rows[0], row0Ref), "Expected trailing rows trimmed in-place");

        // 2. 验证剪贴板可下载链接识别兼容签名直链查询参数
        Assert(DownloadEngine.IsLikelyDownloadUrl("https://cdn.example.com/releases/FastDM-Setup.exe"),
            "Standard file path URL should match");
        Assert(DownloadEngine.IsLikelyDownloadUrl(
            "https://oss.example.com/obj/9f8a7b6c?response-content-disposition=attachment%3B%20filename%3D%22release_v2.zip%22&Expires=1799999999"),
            "Signed URL with response-content-disposition should match");
        Assert(DownloadEngine.IsLikelyDownloadUrl("https://cos.example.com/dl?attname=installer.7z&sign=abc"),
            "Signed URL with attname query param should match");
        Assert(!DownloadEngine.IsLikelyDownloadUrl("https://example.com/"),
            "Root webpage URL must not match");
        Assert(!DownloadEngine.IsLikelyDownloadUrl("https://example.com/docs/getting-started"),
            "Extensionless webpage URL must not match");
        Assert(!DownloadEngine.IsLikelyDownloadUrl("https://example.com/a.zip extra text"),
            "URL with whitespace must not match");

        return Task.CompletedTask;
    }

    private static Task TestSecretProtectorAndSettingsEncryption()
    {
        // 1. 直接验证 DPAPI 加解密与幂等性、旧明文兼容
        var secret = "P@ssw0rd_中文密码_123!";
        var encrypted = SecretProtector.Protect(secret);
        Assert(SecretProtector.IsProtected(encrypted), "Protected string should start with dpapi:");
        Assert(!encrypted.Contains(secret, StringComparison.Ordinal), "Ciphertext must not contain plaintext");
        Assert(SecretProtector.Protect(encrypted) == encrypted, "Protect must be idempotent");
        Assert(SecretProtector.Unprotect(encrypted) == secret, "Unprotect must round-trip exact secret");
        Assert(SecretProtector.Unprotect("legacy-plain-token") == "legacy-plain-token",
            "Legacy plaintext values must load transparently");

        // 2. 验证 AppSettings.Save 落盘加密且不污染内存，Load 自动还原明文
        var tmpDir = CreateTempDir();
        try
        {
            var settingsPath = Path.Combine(tmpDir, "settings.json");
            var s = new AppSettings
            {
                ProxyPassword = "my-proxy-secret-pwd",
                BridgeToken = "my-bridge-token-9876",
                ProxyPort = 10808
            };
            s.Save(settingsPath);

            Assert(s.ProxyPassword == "my-proxy-secret-pwd", "In-memory ProxyPassword should remain plaintext");
            Assert(s.BridgeToken == "my-bridge-token-9876", "In-memory BridgeToken should remain plaintext");

            var rawDiskJson = File.ReadAllText(settingsPath);
            Assert(!rawDiskJson.Contains("my-proxy-secret-pwd", StringComparison.Ordinal),
                "settings.json on disk must not contain plaintext ProxyPassword");
            Assert(!rawDiskJson.Contains("my-bridge-token-9876", StringComparison.Ordinal),
                "settings.json on disk must not contain plaintext BridgeToken");
            Assert(rawDiskJson.Contains("dpapi:", StringComparison.Ordinal),
                "settings.json on disk should store dpapi-protected secrets");

            var loaded = AppSettings.Load(settingsPath);
            Assert(loaded.ProxyPassword == "my-proxy-secret-pwd", $"Decrypted ProxyPassword mismatch: {loaded.ProxyPassword}");
            Assert(loaded.BridgeToken == "my-bridge-token-9876", $"Decrypted BridgeToken mismatch: {loaded.BridgeToken}");
            Assert(loaded.ProxyPort == 10808, "Other settings must remain intact");

            // 3. 验证旧版明文 settings.json 可正常读取并升级加密
            File.WriteAllText(settingsPath, "{\"ProxyPassword\":\"old_plain_pw\",\"BridgeToken\":\"old_plain_tok\"}");
            var migrated = AppSettings.Load(settingsPath);
            Assert(migrated.ProxyPassword == "old_plain_pw" && migrated.BridgeToken == "old_plain_tok",
                "Legacy plaintext settings.json must load cleanly");
            migrated.Save(settingsPath);
            var migratedJson = File.ReadAllText(settingsPath);
            Assert(!migratedJson.Contains("old_plain_pw", StringComparison.Ordinal) &&
                   !migratedJson.Contains("old_plain_tok", StringComparison.Ordinal),
                "Re-saved legacy settings must be encrypted on disk");
        }
        finally
        {
            Directory.Delete(tmpDir, true);
        }

        return Task.CompletedTask;
    }

    private static async Task TestBridgeServerRequestBodySizeLimit()
    {
        int port = GetFreePort();
        int received = 0;
        using var bridge = new BridgeServer(
            onDownload: _ =>
            {
                Interlocked.Increment(ref received);
                return new { ok = true };
            },
            onPing: () => new { ok = true },
            maxRequestBodyBytes: 2048);
        bridge.Start(port);

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        // 1. 超出大小限制（4KB > 2KB）应返回 413 Payload Too Large 且不触发回调
        var oversized = JsonSerializer.Serialize(new
        {
            url = "https://example.com/big.zip",
            cookies = new string('a', 4096)
        });
        using var bigResp = await client.PostAsync(
            $"http://127.0.0.1:{port}/api/download",
            new StringContent(oversized, Encoding.UTF8, "application/json"));
        Assert((int)bigResp.StatusCode == 413, $"Expected 413 for oversized body, got {(int)bigResp.StatusCode}");
        Assert(received == 0, "Oversized request must not invoke onDownload");

        // 2. 正常大小请求仍返回 200 OK
        var normal = JsonSerializer.Serialize(new { url = "https://example.com/small.zip" });
        using var okResp = await client.PostAsync(
            $"http://127.0.0.1:{port}/api/download",
            new StringContent(normal, Encoding.UTF8, "application/json"));
        Assert(okResp.StatusCode == HttpStatusCode.OK, $"Expected 200 for normal body, got {(int)okResp.StatusCode}");
        Assert(received == 1, "Normal request should invoke onDownload");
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
        private readonly bool _requireProxyAuth;
        private int _count;

        public int Port { get; }
        public int ProxiedCount => Volatile.Read(ref _count);
        public string? LastProxyAuthorization { get; private set; }

        public LocalHttpProxyServer(bool requireProxyAuth = false)
        {
            _requireProxyAuth = requireProxyAuth;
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
                    string? proxyAuth = null;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        int colon = line.IndexOf(':');
                        if (colon <= 0) continue;
                        var key = line[..colon].Trim();
                        var val = line[(colon + 1)..].Trim();
                        if (key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
                        {
                            proxyAuth = val;
                            LastProxyAuthorization = val;
                            continue;
                        }
                        if (key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
                            continue;
                        fwd.Headers.TryAddWithoutValidation(key, val);
                    }

                    if (_requireProxyAuth && string.IsNullOrEmpty(proxyAuth))
                    {
                        var challenge = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                            "Proxy-Authenticate: Basic realm=\"FastDMTest\"\r\n" +
                            "Content-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(challenge);
                        await stream.FlushAsync();
                        return;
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
