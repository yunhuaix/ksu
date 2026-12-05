using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using GaleDL.Models;
using GaleDL.Services;

namespace EngineTests;

internal static class Program
{
    private static readonly List<string> TempDirs = new();

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        try
        {
            await TestRangeDownloadAsync();
            await TestPauseResumeAsync();
            await TestNoRangeAsync();
            await TestUnknownLengthAsync();
            await TestParallelConnectionsAsync();
            await TestLegacySegmentsAsync();
            await TestAria2Async();
            TestMirrorDetection();

            if (Environment.GetEnvironmentVariable("GALEDL_NETWORK_TEST") == "1")
            {
                await TestRealGithubAsync();
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GALEDL_ARIA2")))
                    await TestRealGithubAria2Async();
            }

            Console.WriteLine();
            Console.WriteLine("全部测试通过 ✓");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine("测试失败: " + ex);
            return 1;
        }
        finally
        {
            foreach (var dir in TempDirs)
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }

    // ================= 1. 多线程分段下载 =================
    private static async Task TestRangeDownloadAsync()
    {
        Console.WriteLine("=== 测试 1：多连接分段下载（16 连接 / 24MB） ===");

        var root = NewTempDir();
        var downloadDir = NewTempDir();
        var size = 24 * 1024 * 1024;
        var file = Path.Combine(root, "big.bin");
        CreateRandomFile(file, size);

        using var server = new RangeServer(root, supportRange: true);
        var settings = NewSettings(downloadDir);
        settings.ThreadsPerTask = 16;
        var engine = new DownloadEngine(settings);

        var task = new DownloadTask
        {
            Url = $"http://127.0.0.1:{server.Port}/big.bin",
            FileName = "正在获取文件信息…"
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var sw = Stopwatch.StartNew();
        await engine.RunAsync(task, timeout.Token);
        sw.Stop();

        Check(task.State == DownloadState.Completed, $"任务应完成，实际 {task.State}，错误：{task.Error}");
        Check(task.TotalBytes == size, $"文件大小应为 {size}，实际 {task.TotalBytes}");
        Check(task.ConnectionCount == 16, $"应使用 16 条连接，实际 {task.ConnectionCount}");
        Check(task.Segments.Count >= 16, $"应切成至少 16 个 512KB 分片，实际 {task.Segments.Count}");
        Check(File.Exists(task.SavePath), "目标文件不存在");
        Check(Sha256(file) == Sha256(task.SavePath), "SHA256 不一致，文件内容被破坏");
        Console.WriteLine($"  ✓ 下载完成，用时 {sw.Elapsed.TotalSeconds:0.00}s，速度 {size / 1024.0 / 1024.0 / sw.Elapsed.TotalSeconds:0.0} MB/s");
        Console.WriteLine($"  ✓ 文件名：{task.FileName}，分片：{task.Segments.Count}，连接：{task.ConnectionCount}");
    }

    // ================= 2. 暂停 + 断点续传 =================
    private static async Task TestPauseResumeAsync()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 2：暂停后续传（30MB / 限速服务器） ===");

        var root = NewTempDir();
        var downloadDir = NewTempDir();
        var size = 30 * 1024 * 1024;
        var file = Path.Combine(root, "resume.bin");
        CreateRandomFile(file, size);

        using var server = new RangeServer(root, supportRange: true, delayMsPerChunk: 6);
        var settings = NewSettings(downloadDir);
        settings.ThreadsPerTask = 16;
        var engine = new DownloadEngine(settings);

        var task = new DownloadTask
        {
            Url = $"http://127.0.0.1:{server.Port}/resume.bin",
            FileName = ""
        };

        using var cts = new CancellationTokenSource();
        var run = engine.RunAsync(task, cts.Token);

        var wait = Stopwatch.StartNew();
        while (task.Downloaded < 2 * 1024 * 1024 && wait.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(100);

        cts.Cancel();
        await run;

        long pausedAt = task.Downloaded;
        Check(task.State == DownloadState.Paused, $"取消后应为暂停，实际 {task.State}");
        Check(pausedAt > 0 && pausedAt < size, $"暂停时应已有部分数据，实际 {pausedAt}");
        Check(File.Exists(task.TempPath), "暂停后应保留 .part 临时文件");

        Console.WriteLine($"  ✓ 已暂停，进度 {pausedAt * 100.0 / size:0.0}%，临时文件保留");

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await engine.RunAsync(task, cts2.Token);

        Check(task.State == DownloadState.Completed, $"续传应完成，实际 {task.State}，错误：{task.Error}");
        Check(Sha256(file) == Sha256(task.SavePath), "续传后 SHA256 不一致");
        Check(!File.Exists(task.TempPath), "完成后临时文件应被清理");
        Console.WriteLine($"  ✓ 从 {pausedAt * 100.0 / size:0.0}% 处续传完成，SHA256 校验一致");
    }

    // ================= 3. 不支持 Range 的服务器 =================
    private static async Task TestNoRangeAsync()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 3：服务器不支持 Range（单流回退 / 3MB） ===");

        var root = NewTempDir();
        var downloadDir = NewTempDir();
        var size = 3 * 1024 * 1024;
        var file = Path.Combine(root, "norange.bin");
        CreateRandomFile(file, size);

        using var server = new RangeServer(root, supportRange: false);
        var settings = NewSettings(downloadDir);
        var engine = new DownloadEngine(settings);

        var task = new DownloadTask { Url = $"http://127.0.0.1:{server.Port}/norange.bin" };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await engine.RunAsync(task, timeout.Token);

        Check(task.State == DownloadState.Completed, $"任务应完成，实际 {task.State}，错误：{task.Error}");
        Check(!task.SupportsRange, "应识别为不支持 Range");
        Check(task.Segments.Count == 1, $"应使用单段下载，实际 {task.Segments.Count} 段");
        Check(task.ConnectionCount == 1, $"单流应只使用 1 条连接，实际 {task.ConnectionCount}");
        Check(Sha256(file) == Sha256(task.SavePath), "SHA256 不一致");
        Console.WriteLine("  ✓ 正确回退单流下载，内容校验一致");
    }

    // ================= 4. 未知长度（chunked） =================
    private static async Task TestUnknownLengthAsync()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 4：未知长度 chunked 传输（5MB） ===");

        var root = NewTempDir();
        var downloadDir = NewTempDir();
        var size = 5 * 1024 * 1024;
        var file = Path.Combine(root, "chunked.bin");
        CreateRandomFile(file, size);

        using var server = new RangeServer(root, supportRange: false, chunked: true);
        var settings = NewSettings(downloadDir);
        var engine = new DownloadEngine(settings);

        var task = new DownloadTask { Url = $"http://127.0.0.1:{server.Port}/chunked.bin" };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await engine.RunAsync(task, timeout.Token);

        Check(task.State == DownloadState.Completed, $"任务应完成，实际 {task.State}，错误：{task.Error}");
        Check(task.TotalBytes == size, $"完成后应补全大小，实际 {task.TotalBytes}");
        Check(task.ConnectionCount == 1, $"未知长度应只使用 1 条连接，实际 {task.ConnectionCount}");
        Check(Sha256(file) == Sha256(task.SavePath), "SHA256 不一致");
        Console.WriteLine("  ✓ 未知长度流式下载完成，大小回填正确");
    }

    // ================= 5. 多连接叠加带宽 =================
    private static async Task TestParallelConnectionsAsync()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 5：多连接叠加带宽（16 连接 vs 4 连接） ===");

        var size = 16 * 1024 * 1024;
        var root = NewTempDir();
        var file = Path.Combine(root, "parallel.bin");
        CreateRandomFile(file, size);

        // 服务器每 64KB 延迟 60ms，单条连接约 1MB/s；连接越多总速度应越高。
        using var server = new RangeServer(root, supportRange: true, delayMsPerChunk: 60);

        var settings16 = NewSettings(NewTempDir());
        settings16.ThreadsPerTask = 16;
        var engine16 = new DownloadEngine(settings16);
        var task16 = new DownloadTask { Url = $"http://127.0.0.1:{server.Port}/parallel.bin" };
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
        {
            var sw16 = Stopwatch.StartNew();
            await engine16.RunAsync(task16, timeout.Token);
            sw16.Stop();
            Check(task16.State == DownloadState.Completed, $"16 连接下载失败：{task16.Error}");
            Check(task16.ConnectionCount == 16, $"应使用 16 条连接，实际 {task16.ConnectionCount}");
            Check(Sha256(file) == Sha256(task16.SavePath), "16 连接下载内容不一致");

            var settings4 = NewSettings(NewTempDir());
            settings4.ThreadsPerTask = 4;
            var engine4 = new DownloadEngine(settings4);
            var task4 = new DownloadTask { Url = $"http://127.0.0.1:{server.Port}/parallel.bin" };
            var sw4 = Stopwatch.StartNew();
            await engine4.RunAsync(task4, timeout.Token);
            sw4.Stop();
            Check(task4.State == DownloadState.Completed, $"4 连接下载失败：{task4.Error}");
            Check(task4.ConnectionCount == 4, $"应使用 4 条连接，实际 {task4.ConnectionCount}");
            Check(Sha256(file) == Sha256(task4.SavePath), "4 连接下载内容不一致");

            Console.WriteLine($"  ✓ 16 连接：{sw16.Elapsed.TotalSeconds:0.00}s，4 连接：{sw4.Elapsed.TotalSeconds:0.00}s");
            Check(sw16.Elapsed.TotalSeconds < sw4.Elapsed.TotalSeconds * 0.7,
                $"16 连接没有明显快于 4 连接（{sw16.Elapsed.TotalSeconds:0.00}s vs {sw4.Elapsed.TotalSeconds:0.00}s）");
            Console.WriteLine("  ✓ 多连接确实叠加了带宽");
        }
    }

    // ================= 6. 1.0 大分段续传兼容 =================
    private static async Task TestLegacySegmentsAsync()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 6：1.0 大分段续传兼容（8MB / 旧 4 段） ===");

        var root = NewTempDir();
        var downloadDir = NewTempDir();
        var size = 8 * 1024 * 1024;
        var file = Path.Combine(root, "legacy.bin");
        CreateRandomFile(file, size);

        using var server = new RangeServer(root, supportRange: true);
        var settings = NewSettings(downloadDir);
        settings.ThreadsPerTask = 16;
        var engine = new DownloadEngine(settings);

        var task = new DownloadTask
        {
            Url = $"http://127.0.0.1:{server.Port}/legacy.bin",
            FileName = "legacy.bin",
            SavePath = Path.Combine(downloadDir, "legacy.bin"),
            TotalBytes = size,
            SupportsRange = true,
            IsPrepared = false
        };
        // 模拟 1.0 的 4 个大分段：前 2 段已完成，第 3 段下了一半
        long seg = size / 4;
        task.Segments = new List<SegmentInfo>
        {
            new() { Start = 0, End = seg - 1, Position = seg },
            new() { Start = seg, End = seg * 2 - 1, Position = seg * 2 },
            new() { Start = seg * 2, End = seg * 3 - 1, Position = seg * 2 + seg / 2 },
            new() { Start = seg * 3, End = size - 1, Position = seg * 3 }
        };
        File.Copy(file, task.TempPath);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await engine.RunAsync(task, timeout.Token);

        Check(task.State == DownloadState.Completed, $"旧分段续传失败：{task.Error}");
        Check(task.Segments.Count == 16, $"旧 4 段应切成 16 个 512KB 分片，实际 {task.Segments.Count}");
        Check(task.ConnectionCount == 6, $"剩余 6 个分片，应使用 6 条连接，实际 {task.ConnectionCount}");
        Check(Sha256(file) == Sha256(task.SavePath), "旧分段续传后 SHA256 不一致");
        Console.WriteLine("  ✓ 旧分段自动切细，断点保留，内容校验一致");
    }

    // ================= 7. aria2 引擎 =================
    private static async Task TestAria2Async()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 7：aria2 引擎（16 连接 / 暂停续传） ===");

        var binary = Aria2Service.FindBinary();
        if (string.IsNullOrWhiteSpace(binary))
        {
            Console.WriteLine("  - 未找到 aria2 二进制，跳过（设置 GALEDL_ARIA2 指向引擎文件）");
            return;
        }
        Console.WriteLine($"  · 引擎：{binary}");

        var root = NewTempDir();
        var downloadDir = NewTempDir();
        var size = 24 * 1024 * 1024;
        var file = Path.Combine(root, "aria2.bin");
        CreateRandomFile(file, size);

        using var server = new RangeServer(root, supportRange: true, delayMsPerChunk: 40);
        var settings = NewSettings(downloadDir);
        settings.ThreadsPerTask = 16;
        settings.UseAria2 = true;

        var ariaData = Path.Combine(root, "aria2data");
        using var aria = new Aria2Service(settings, ariaData);
        var engine = new DownloadEngine(settings);
        var runner = new Aria2DownloadRunner(settings, engine, aria);

        var task = new DownloadTask { Url = $"http://127.0.0.1:{server.Port}/aria2.bin" };
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
        {
            var run = runner.RunAsync(task, timeout.Token);
            int maxConnections = 0;
            while (!run.IsCompleted)
            {
                maxConnections = Math.Max(maxConnections, task.ConnectionCount);
                await Task.Delay(50);
            }
            bool handled = await run;
            if (!handled) Console.WriteLine("  · aria2 启动失败：" + (aria.LastError ?? "未知"));
            Check(handled, "aria2 应接管任务");
            Check(task.State == DownloadState.Completed, $"aria2 下载失败：{task.Error}");
            Check(task.TotalBytes == size, $"文件大小异常：{task.TotalBytes}");
            Check(File.Exists(task.SavePath), "目标文件不存在");
            Check(Sha256(file) == Sha256(task.SavePath), "aria2 下载内容不一致");
            Check(maxConnections >= 4, $"aria2 未建立多连接，最大 {maxConnections}");
            Console.WriteLine($"  ✓ 下载完成，最大连接 {maxConnections}，分片 {task.Segments.Count}");
        }

        // 暂停 + 继续
        var resumeFile = Path.Combine(root, "aria2-resume.bin");
        CreateRandomFile(resumeFile, size);
        using var resumeServer = new RangeServer(root, supportRange: true, delayMsPerChunk: 80);
        var resumeTask = new DownloadTask { Url = $"http://127.0.0.1:{resumeServer.Port}/aria2-resume.bin" };
        var pausedAt = 0L;

        using (var cts = new CancellationTokenSource())
        {
            var run = runner.RunAsync(resumeTask, cts.Token);
            var wait = Stopwatch.StartNew();
            while ((resumeTask.Downloaded < 2 * 1024 * 1024 || string.IsNullOrEmpty(resumeTask.Aria2Gid))
                   && wait.Elapsed < TimeSpan.FromSeconds(20))
                await Task.Delay(50);

            cts.Cancel();
            Check(await run, "暂停时 aria2 应正常返回");
            pausedAt = resumeTask.Downloaded;
            Check(resumeTask.State == DownloadState.Paused, $"暂停后状态应为 Paused，实际 {resumeTask.State}");
            Check(pausedAt > 0 && pausedAt < size, $"暂停进度异常：{pausedAt}");
            Check(!string.IsNullOrEmpty(resumeTask.Aria2Gid), "暂停后应保留 aria2 GID");
            await Task.Delay(1500); // 等 aria2 把 state/session 刷盘
            Check(File.Exists(Path.Combine(ariaData, "state", "stream", "state.db")), "aria2 状态库不存在");
            Console.WriteLine($"  ✓ 已暂停在 {pausedAt * 100.0 / size:0.0}%，状态库保留");
        }

        // 模拟应用重启：关闭守护进程，再用同一个数据目录启动，依靠 GID + state.db 续传
        await aria.StopAsync();
        using (var aria2 = new Aria2Service(settings, ariaData))
        {
            var runner2 = new Aria2DownloadRunner(settings, engine, aria2);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            Check(await runner2.RunAsync(resumeTask, cts.Token), "重启后 aria2 应接管任务");
            Check(resumeTask.State == DownloadState.Completed, $"aria2 重启续传失败：{resumeTask.Error}");
            Check(Sha256(resumeFile) == Sha256(resumeTask.SavePath), "aria2 重启续传后 SHA256 不一致");
            Console.WriteLine("  ✓ 守护进程重启后从断点继续完成，SHA256 一致");
        }

        // 状态库丢失：目标文件已被预分配到完整长度，必须从 0 覆盖而不是按长度续传
        var staleFile = Path.Combine(root, "aria2-stale.bin");
        CreateRandomFile(staleFile, size);
        using var staleServer = new RangeServer(root, supportRange: true, delayMsPerChunk: 80);
        var staleTask = new DownloadTask { Url = $"http://127.0.0.1:{staleServer.Port}/aria2-stale.bin" };
        using (var cts = new CancellationTokenSource())
        {
            var run = runner.RunAsync(staleTask, cts.Token);
            var wait = Stopwatch.StartNew();
            while ((staleTask.Downloaded < 2 * 1024 * 1024 || string.IsNullOrEmpty(staleTask.Aria2Gid))
                   && wait.Elapsed < TimeSpan.FromSeconds(20))
                await Task.Delay(50);
            cts.Cancel();
            await run;
            Check(staleTask.State == DownloadState.Paused, "状态丢失测试应先暂停");
        }
        await aria.StopAsync();
        try { Directory.Delete(ariaData, true); } catch { }
        staleTask.Aria2Gid = "";
        using (var aria3 = new Aria2Service(settings, ariaData))
        {
            var runner3 = new Aria2DownloadRunner(settings, engine, aria3);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            Check(await runner3.RunAsync(staleTask, cts.Token), "状态丢失后 aria2 应接管任务");
            Check(staleTask.State == DownloadState.Completed, $"状态丢失后重下失败：{staleTask.Error}");
            Check(Sha256(staleFile) == Sha256(staleTask.SavePath), "状态丢失后覆盖下载内容不一致");
            Console.WriteLine("  ✓ 状态库丢失时从 0 覆盖，未把空洞当已下载数据");
        }
    }

    // ================= 8. GitHub 链接识别 =================
    private static void TestMirrorDetection()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 8：GitHub 链接识别 ===");

        Check(MirrorService.IsGithubUrl("https://github.com/owner/repo/releases/download/v1/app.exe"), "release 链接应识别为 GitHub");
        Check(MirrorService.IsGithubUrl("https://objects.githubusercontent.com/xxx/app.exe"), "objects 链接应识别");
        Check(MirrorService.IsGithubUrl("https://raw.githubusercontent.com/owner/repo/main/a.txt"), "raw 链接应识别");
        Check(!MirrorService.IsGithubUrl("https://example.com/app.exe"), "普通链接不应识别为 GitHub");
        Check(!MirrorService.IsGithubUrl("not a url"), "非法链接不应识别");

        var candidates = MirrorService.BuildCandidates(
            "https://github.com/owner/repo/releases/download/v1/app.exe",
            new[] { "https://ghfast.top/", "https://ghproxy.net/" },
            "https://ghproxy.net/https://github.com/owner/repo/releases/download/v1/app.exe");
        Check(candidates.Count == 3, $"多源候选应为 3 条，实际 {candidates.Count}");
        Check(candidates[0].StartsWith("https://ghproxy.net/"), "首选镜像应排第一");
        Console.WriteLine("  ✓ 域名判断与多源候选正确");
    }

    // ================= 7. 真实 GitHub 下载（联网） =================
    private static async Task TestRealGithubAsync()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 9：真实 GitHub Release 下载（联网） ===");

        const string url = "https://github.com/cli/cli/releases/download/v2.63.2/gh_2.63.2_windows_amd64.msi";
        var downloadDir = NewTempDir();
        var settings = NewSettings(downloadDir);
        settings.ThreadsPerTask = int.TryParse(Environment.GetEnvironmentVariable("GALEDL_THREADS"), out var th) ? th : 16;
        settings.GithubAcceleration = Environment.GetEnvironmentVariable("GALEDL_DIRECT") != "1";
        settings.Mirrors = new AppSettings().Mirrors;

        var engine = new DownloadEngine(settings);
        var task = new DownloadTask { Url = url };

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var sw = Stopwatch.StartNew();
        await engine.RunAsync(task, timeout.Token);
        sw.Stop();

        Check(task.State == DownloadState.Completed, $"真实 GitHub 下载失败：{task.Error}");
        Check(task.TotalBytes > 5 * 1024 * 1024, $"文件大小异常：{task.TotalBytes}");
        Check(File.Exists(task.SavePath), "文件不存在");
        Check(new FileInfo(task.SavePath).Length == task.TotalBytes, "落盘大小与预期不一致");

        Console.WriteLine($"  ✓ 下载完成：{task.FileName}（{task.TotalBytes / 1024.0 / 1024.0:0.0} MB）");
        Console.WriteLine($"  ✓ 实际使用地址：{task.EffectiveUrl}");
        Console.WriteLine($"  ✓ 耗时 {sw.Elapsed.TotalSeconds:0.0}s，平均 {task.TotalBytes / 1024.0 / 1024.0 / sw.Elapsed.TotalSeconds:0.0} MB/s，分片 {task.Segments.Count}，连接 {task.ConnectionCount}");
    }

    // ================= 9b. 真实 GitHub 下载（aria2 联网） =================
    private static async Task TestRealGithubAria2Async()
    {
        Console.WriteLine();
        Console.WriteLine("=== 测试 9b：真实 GitHub Release 下载（aria2 联网） ===");

        const string url = "https://github.com/cli/cli/releases/download/v2.63.2/gh_2.63.2_windows_amd64.msi";
        var downloadDir = NewTempDir();
        var settings = NewSettings(downloadDir);
        settings.ThreadsPerTask = int.TryParse(Environment.GetEnvironmentVariable("GALEDL_THREADS"), out var th) ? th : 16;
        settings.GithubAcceleration = Environment.GetEnvironmentVariable("GALEDL_DIRECT") != "1";
        settings.Mirrors = new AppSettings().Mirrors;
        settings.UseAria2 = true;

        using var aria = new Aria2Service(settings, Path.Combine(downloadDir, "aria2data"));
        var engine = new DownloadEngine(settings);
        var runner = new Aria2DownloadRunner(settings, engine, aria);
        var task = new DownloadTask { Url = url };

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var sw = Stopwatch.StartNew();
        bool handled = await runner.RunAsync(task, timeout.Token);
        sw.Stop();

        Check(handled, "aria2 应接管真实 GitHub 任务");
        Check(task.State == DownloadState.Completed, $"aria2 真实 GitHub 下载失败：{task.Error}");
        Check(task.TotalBytes > 5 * 1024 * 1024, $"文件大小异常：{task.TotalBytes}");
        Check(File.Exists(task.SavePath), "文件不存在");
        Check(new FileInfo(task.SavePath).Length == task.TotalBytes, "落盘大小与预期不一致");

        Console.WriteLine($"  ✓ 下载完成：{task.FileName}（{task.TotalBytes / 1024.0 / 1024.0:0.0} MB）");
        Console.WriteLine($"  ✓ 耗时 {sw.Elapsed.TotalSeconds:0.0}s，平均 {task.TotalBytes / 1024.0 / 1024.0 / sw.Elapsed.TotalSeconds:0.0} MB/s");
    }

    // ================= 工具 =================

    private static AppSettings NewSettings(string downloadDir) => new()
    {
        DownloadDir = downloadDir,
        ThreadsPerTask = 16,
        MaxConcurrentTasks = 1,
        GithubAcceleration = false,
        Mirrors = new List<string>(),
        ClipboardWatch = false,
        NotifyOnComplete = false,
        MinimizeToTray = false
    };

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "galedl-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        TempDirs.Add(dir);
        return dir;
    }

    private static void CreateRandomFile(string path, int size)
    {
        using var fs = File.Create(path);
        var buffer = new byte[1024 * 1024];
        int remaining = size;
        while (remaining > 0)
        {
            RandomNumberGenerator.Fill(buffer);
            int write = Math.Min(buffer.Length, remaining);
            fs.Write(buffer, 0, write);
            remaining -= write;
        }
    }

    private static string Sha256(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

/// <summary>本地测试服务器：支持 Range / 不支持 Range / chunked 三种模式。</summary>
internal sealed class RangeServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _root;
    private readonly bool _supportRange;
    private readonly int _delayMsPerChunk;
    private readonly bool _chunked;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }

    public RangeServer(string root, bool supportRange, int delayMsPerChunk = 0, bool chunked = false)
    {
        _root = root;
        _supportRange = supportRange;
        _delayMsPerChunk = delayMsPerChunk;
        _chunked = chunked;
        Port = FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var name = ctx.Request.Url!.AbsolutePath.TrimStart('/');
            var file = Path.Combine(_root, name);
            if (!File.Exists(file))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            long length = new FileInfo(file).Length;
            long start = 0;
            long end = length - 1;
            bool partial = false;

            var rangeHeader = ctx.Request.Headers["Range"];
            if (_supportRange && !string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes="))
            {
                var spec = rangeHeader[6..];
                var dash = spec.IndexOf('-');
                if (dash >= 0)
                {
                    start = long.Parse(spec[..dash]);
                    var endText = spec[(dash + 1)..];
                    if (endText.Length > 0) end = Math.Min(long.Parse(endText), length - 1);
                    partial = true;
                }
            }

            long count = end - start + 1;
            ctx.Response.StatusCode = partial ? 206 : 200;
            ctx.Response.ContentType = "application/octet-stream";
            if (partial) ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{length}";
            if (_supportRange) ctx.Response.Headers["Accept-Ranges"] = "bytes";

            if (_chunked)
            {
                ctx.Response.SendChunked = true;
            }
            else
            {
                ctx.Response.ContentLength64 = count;
            }

            if (ctx.Request.HttpMethod == "HEAD")
            {
                ctx.Response.Close();
                return;
            }

            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(start, SeekOrigin.Begin);

            var buffer = new byte[65536];
            long remaining = count;
            while (remaining > 0 && !_cts.IsCancellationRequested)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), _cts.Token);
                if (read <= 0) break;
                await ctx.Response.OutputStream.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
                remaining -= read;
                if (_delayMsPerChunk > 0) await Task.Delay(_delayMsPerChunk, _cts.Token);
            }

            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _cts.Dispose();
    }
}
