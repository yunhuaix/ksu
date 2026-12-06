using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GaleDL.Services;

public sealed class AppUpdateInfo
{
    public string Version { get; init; } = "";
    public string PublishedAt { get; init; } = "";
    public string Notes { get; init; } = "";
    public string Url { get; init; } = "";
    public List<string> Urls { get; init; } = new();
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public List<AppPatchInfo> Patches { get; init; } = new();

    public string Label => "完整包";

    public IEnumerable<string> AllUrls()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Url) && seen.Add(Url)) yield return Url;
        foreach (var url in Urls)
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(url)) yield return url;
    }

    public bool IsUsable => Size > 0 && Sha256.Length == 64 && AllUrls().Any(x =>
        Uri.TryCreate(x, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps);

    public AppPatchInfo? PatchFor(string version)
        => Patches.FirstOrDefault(p =>
            string.Equals(p.FromVersion.Trim().TrimStart('v', 'V'), version.Trim().TrimStart('v', 'V'),
                StringComparison.OrdinalIgnoreCase) && p.IsUsable);
}

public sealed class AppUpdateCheck
{
    public AppUpdateInfo? Info { get; init; }
    public bool HasUpdate { get; init; }
    public string? Error { get; init; }
}

public sealed class AppUpdateProgress
{
    public double Fraction { get; init; }
    public long Received { get; init; }
    public long Total { get; init; }
    public double BytesPerSecond { get; init; }
    public double AverageBytesPerSecond { get; init; }
    public string Source { get; init; } = "";
    public string Stage { get; init; } = "";
    public int Attempt { get; init; }
    public int Attempts { get; init; }
}

/// <summary>
/// 从 GitHub 的 latest.json 检查完整包更新。
/// 清单并发多源读取；下载按 Range 分段、在多个镜像间分配和回退，失败保留断点。
/// 只接受 HTTPS，下载后校验大小与 SHA-256；解压时只取白名单文件，避免 zip slip 和执行额外内容。
/// </summary>
public static class AppUpdateService
{
    private const int CheckTimeoutSeconds = 6;
    private const int DownloadIdleSeconds = 30;
    private const int ChunkConcurrency = 16;
    private const long MultiPartThreshold = 8L * 1024 * 1024;
    // 更新包不追求“连接越多越好”：32–64MB 4 段、64–100MB 6 段、100–200MB 8 段、200MB 以上 16 段。
    private const long MinChunkBytesPerSecond = 32L * 1024;
    private const int MinChunkRateWindowSeconds = 10;
    // 512KB 才能看出代理是否在首包后限速；128KB 太容易把 TCP 冷启动误判成快。
    private const int ProbeBytes = 512 * 1024;
    private const int ProbeMinBytes = 256 * 1024;
    private const int ProbeTimeoutSeconds = 6;

    private static readonly HttpClient Http = CreateClient(TimeSpan.FromSeconds(CheckTimeoutSeconds));
    private static readonly HttpClient DownloadHttp = CreateClient(Timeout.InfiniteTimeSpan);

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 32,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            UseCookies = false
        };
        var client = new HttpClient(handler)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ksu-updater/" + AppInfo.Version);
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    public static string GetStagingDir(string version)
    {
        var safe = new string((version ?? "").Where(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_').ToArray());
        if (safe.Length == 0) safe = "unknown";
        return Path.Combine(Path.GetTempPath(), "ksu-update", "v" + safe);
    }

    public static async Task<AppUpdateCheck> CheckAsync(string? feedUrl, CancellationToken ct)
    {
        var feeds = string.IsNullOrWhiteSpace(feedUrl)
            ? AppInfo.DefaultUpdateFeedUrls
            : new[] { feedUrl.Trim() };

        var results = await CheckManyAsync(feeds, ct);
        var valid = results
            .Where(x => x.Info != null)
            .OrderByDescending(x => VersionOf(x.Info!.Version))
            .FirstOrDefault();

        if (valid?.Info != null)
        {
            return new AppUpdateCheck
            {
                Info = valid.Info,
                HasUpdate = UpdateService.IsNewer(valid.Info.Version, AppInfo.Version)
            };
        }

        var error = results.Select(x => x.Error)
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        return new AppUpdateCheck { Error = error ?? "没有可用的更新源" };
    }

    /// <summary>
    /// 同时请求多条清单；拿到首个有效结果后只再等 2 秒收集可能的更高版本，
    /// 避免被一个挂掉的代理拖到 6 秒。总预算 9 秒。
    /// </summary>
    private static async Task<List<AppUpdateCheck>> CheckManyAsync(
        IReadOnlyList<string> feeds,
        CancellationToken ct)
    {
        var results = new List<AppUpdateCheck>();
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = feeds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(feed => CheckOneAsync(feed, raceCts.Token))
            .ToList();

        var firstValidAt = DateTimeOffset.MinValue;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(9);
        try
        {
            while (pending.Count > 0)
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) break;

                var delay = Task.Delay(remaining, ct);
                var completed = await Task.WhenAny(pending.Cast<Task>().Append(delay));
                if (completed == delay) break;

                var task = (Task<AppUpdateCheck>)completed;
                pending.Remove(task);
                try
                {
                    var result = await task;
                    results.Add(result);
                    if (result.Info == null) continue;
                    if (firstValidAt == DateTimeOffset.MinValue)
                        firstValidAt = DateTimeOffset.UtcNow;
                    if (DateTimeOffset.UtcNow - firstValidAt >= TimeSpan.FromSeconds(2))
                        break;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 单条清单自己的 6 秒超时由 CheckOneAsync 转成错误结果；这里是并发取消。
                }
            }
        }
        finally
        {
            raceCts.Cancel();
            foreach (var task in pending)
                _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }

        return results;
    }

    private static async Task<AppUpdateCheck> CheckOneAsync(string feed, CancellationToken outerCt)
    {
        if (!Uri.TryCreate(feed, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return new AppUpdateCheck { Error = "更新地址必须是 HTTPS" };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        timeout.CancelAfter(TimeSpan.FromSeconds(CheckTimeoutSeconds));

        try
        {
            var text = await Http.GetStringAsync(AddCacheBuster(uri), timeout.Token);
            var info = Parse(text);
            if (info == null)
                return new AppUpdateCheck { Error = "更新清单无效或签名校验失败" };
            if (!info.IsUsable)
                return new AppUpdateCheck { Error = "更新清单缺少可用安装包" };

            return new AppUpdateCheck
            {
                Info = info,
                HasUpdate = UpdateService.IsNewer(info.Version, AppInfo.Version)
            };
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            return new AppUpdateCheck { Error = "检查更新超时" };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new AppUpdateCheck { Error = ex.Message };
        }
    }

    private static Uri AddCacheBuster(Uri uri)
    {
        var builder = new UriBuilder(uri);
        var query = builder.Query.TrimStart('?');
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        builder.Query = query.Length == 0 ? "t=" + stamp : query + "&t=" + stamp;
        return builder.Uri;
    }

    private static Version VersionOf(string value)
    {
        var text = (value ?? "").Trim().TrimStart('v', 'V');
        return Version.TryParse(text, out var version) ? version : new Version(0, 0);
    }

    public static bool HasReadyPackage(AppUpdateInfo info, string stagingDir)
    {
        try
        {
            var markerPath = Path.Combine(stagingDir, "ready.json");
            if (!File.Exists(markerPath) || !File.Exists(Path.Combine(stagingDir, "ksu.exe"))) return false;
            var marker = JsonSerializer.Deserialize<ReadyMarker>(File.ReadAllText(markerPath));
            return marker != null &&
                   string.Equals(marker.Version, info.Version, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(marker.Sha256, info.Sha256, StringComparison.OrdinalIgnoreCase) &&
                   marker.Size == info.Size;
        }
        catch
        {
            return false;
        }
    }

    public static bool HasPartialDownload(string stagingDir)
    {
        try
        {
            var part = Path.Combine(stagingDir, "package.zip.part");
            if (File.Exists(part) && new FileInfo(part).Length > 0) return true;
            var patchPart = Path.Combine(stagingDir, "patch.kspatch.part");
            if (File.Exists(patchPart) && new FileInfo(patchPart).Length > 0) return true;
            var chunkDir = Path.Combine(stagingDir, ".chunks");
            return Directory.Exists(chunkDir) &&
                   Directory.EnumerateFiles(chunkDir, "*.part").Any(x => new FileInfo(x).Length > 0);
        }
        catch
        {
            return false;
        }
    }

    public static async Task<string> DownloadAndStageAsync(
        AppUpdateInfo info,
        string stagingDir,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.Version)) throw new InvalidOperationException("更新清单缺少版本号");
        if (!info.IsUsable) throw new InvalidOperationException("更新清单缺少可用的 HTTPS 安装包");

        Directory.CreateDirectory(stagingDir);
        if (HasReadyPackage(info, stagingDir))
        {
            progress?.Report(CompletedProgress(info, stagingDir));
            return stagingDir;
        }

        var zipPath = Path.Combine(stagingDir, "package.zip");
        if (!IsPackageValid(zipPath, info.Size, info.Sha256))
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            EnsureDiskSpace(stagingDir, info.Size);
            await DownloadPackageAsync(info, stagingDir, progress, ct);
        }

        ReportStage(progress, info, "正在校验更新包…");
        if (!await Task.Run(() => IsPackageValid(zipPath, info.Size, info.Sha256), ct))
            throw new InvalidOperationException("更新包校验失败，未写入安装目录");

        ReportStage(progress, info, "正在清理临时分片…");
        await Task.Run(() => CleanupDownloadArtifacts(stagingDir), ct);

        ReportStage(progress, info, "正在解压安装文件…");
        await Task.Run(() => ExtractPayload(zipPath, stagingDir), ct);

        ReportStage(progress, info, "正在准备安装…");
        await Task.Run(() => { WriteReadyMarker(stagingDir, info); CleanupOtherStaging(stagingDir); }, ct);
        progress?.Report(CompletedProgress(info, stagingDir));
        return stagingDir;
    }

    /// <summary>
    /// 下载并应用二进制补丁。补丁校验通过后会在 staging 目录生成完整的 ksu.exe，
    /// 后续安装助手仍按原来的“覆盖 ksu.exe + Engine”流程执行。
    /// </summary>
    public static async Task<string> DownloadPatchAndStageAsync(
        AppUpdateInfo info,
        AppPatchInfo patch,
        string stagingDir,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct)
    {
        if (!patch.IsUsable) throw new InvalidOperationException("补丁清单缺少可用的 HTTPS 地址或校验信息");
        Directory.CreateDirectory(stagingDir);

        if (HasReadyPackage(info, stagingDir))
        {
            progress?.Report(CompletedPatchProgress(patch));
            return stagingDir;
        }

        var patchPath = Path.Combine(stagingDir, "patch.kspatch");
        if (!IsPackageValid(patchPath, patch.Size, patch.Sha256))
        {
            try { if (File.Exists(patchPath)) File.Delete(patchPath); } catch { }
            EnsureDiskSpace(stagingDir, Math.Max(patch.Size, patch.TargetSize));
            ReportPreparing(progress, info, "正在连接更新服务器…");
            await Task.Delay(80, ct);
            ReportPreparing(progress, info, "正在选择下载源…");
            await DownloadPatchFileAsync(patch, stagingDir, progress, ct);
        }

        ReportStage(progress, info, "正在校验补丁…");
        if (!await Task.Run(() => IsPackageValid(patchPath, patch.Size, patch.Sha256), ct))
            throw new InvalidOperationException("补丁包校验失败，未写入安装目录");

        var sourceExe = GetCurrentExePath();
        var stagedExe = Path.Combine(stagingDir, "ksu.exe");
        ReportStage(progress, info, "正在应用补丁…");
        await Task.Run(() => AppPatchService.Apply(patchPath, sourceExe, stagedExe, patch, ct), ct);

        ReportStage(progress, info, "正在准备安装…");
        await Task.Run(() => { WriteReadyMarker(stagingDir, info); try { File.Delete(patchPath); } catch { } CleanupDownloadArtifacts(stagingDir); CleanupOtherStaging(stagingDir); }, ct);
        progress?.Report(CompletedPatchProgress(patch));
        return stagingDir;
    }

    private static AppUpdateProgress CompletedPatchProgress(AppPatchInfo patch) => new()
    {
        Fraction = 1,
        Received = patch.Size,
        Total = patch.Size,
        BytesPerSecond = 0,
        AverageBytesPerSecond = 0,
        Source = "补丁已应用",
        Attempt = 1,
        Attempts = 1
    };

    private static string GetCurrentExePath()
    {
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exe)) return exe;
        return Path.Combine(AppContext.BaseDirectory, "ksu.exe");
    }

    private static async Task DownloadPatchFileAsync(
        AppPatchInfo patch,
        string stagingDir,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct)
    {
        var urls = UpdateMirrorCatalog.Expand(patch.AllUrls()).ToList();
        if (urls.Count == 0) throw new InvalidOperationException("补丁清单没有可用的 HTTPS 下载地址");

        var partPath = Path.Combine(stagingDir, "patch.kspatch.part");
        await DownloadSingleFileAsync(partPath, patch.Size, patch.Sha256, urls, progress, ct);
        if (!IsPackageValid(partPath, patch.Size, patch.Sha256))
            throw new InvalidOperationException("补丁包 SHA-256 校验失败");
        File.Move(partPath, Path.Combine(stagingDir, "patch.kspatch"), true);
    }

    public static bool HasPartialPatchDownload(string stagingDir)
    {
        try
        {
            var part = Path.Combine(stagingDir, "patch.kspatch.part");
            return File.Exists(part) && new FileInfo(part).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void ReportPreparing(IProgress<AppUpdateProgress>? progress, AppUpdateInfo info, string stage)
    {
        progress?.Report(new AppUpdateProgress
        {
            Fraction = 0,
            Received = 0,
            Total = info.Size,
            Stage = stage,
            Source = "准备",
            Attempt = 1,
            Attempts = 1
        });
    }

    private static void ReportStage(IProgress<AppUpdateProgress>? progress, AppUpdateInfo info, string stage)
    {
        progress?.Report(new AppUpdateProgress
        {
            Fraction = 1,
            Received = info.Size,
            Total = info.Size,
            Source = "本地处理",
            Stage = stage,
            Attempt = 1,
            Attempts = 1
        });
    }

    private static AppUpdateProgress CompletedProgress(AppUpdateInfo info, string stagingDir)
        => new()
        {
            Fraction = 1,
            Received = info.Size,
            Total = info.Size,
            BytesPerSecond = 0,
            AverageBytesPerSecond = 0,
            Source = "本地缓存",
            Attempt = 1,
            Attempts = 1
        };

    private static void EnsureDiskSpace(string directory, long packageSize)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrWhiteSpace(root)) return;
            var available = new DriveInfo(root).AvailableFreeSpace;
            var required = packageSize * 3 + 64L * 1024 * 1024;
            if (available > 0 && available < required)
                throw new InvalidOperationException(
                    $"更新盘空间不足：需要约 {required / 1024 / 1024} MB，当前可用 {available / 1024 / 1024} MB");
        }
        catch (InvalidOperationException) { throw; }
        catch
        {
            // 网络盘或受限环境拿不到空间信息时，不阻断下载，交给实际写入报错。
        }
    }

    private static async Task DownloadPackageAsync(
        AppUpdateInfo info,
        string stagingDir,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct)
    {
        var urls = UpdateMirrorCatalog.Expand(info.AllUrls()).ToList();
        if (urls.Count == 0) throw new InvalidOperationException("更新清单没有可用的 HTTPS 下载地址");

        Exception? lastError = null;
        ReportPreparing(progress, info, "正在连接更新服务器…");
        // 让连接提示先显示一帧，再由探测阶段切换到“正在选择下载源…”。
        await Task.Delay(80, ct);
        // 具体“正在选择下载源…”由 ProbeSourcesAsync 在探测开始时上报，避免重复。
        var sources = await ProbeSourcesAsync(urls, info.Size, progress, info, ct);
        var rangeSources = sources.Where(x => x.SupportsRange).ToList();
        if (info.Size >= MultiPartThreshold && rangeSources.Count > 0)
        {
            try
            {
                await DownloadSegmentedAsync(info, stagingDir, rangeSources, progress, ct);
                if (await Task.Run(() => IsPackageValid(Path.Combine(stagingDir, "package.zip"), info.Size, info.Sha256), ct)) return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        try
        {
            // 分段失败时优先走探测到的快源，再回退到清单里的全部 HTTPS 地址。
            var fallbackUrls = sources.Select(x => x.Url)
                .Concat(urls)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            await DownloadSingleAsync(info, stagingDir, fallbackUrls, progress, ct);
            if (await Task.Run(() => IsPackageValid(Path.Combine(stagingDir, "package.zip"), info.Size, info.Sha256), ct)) return;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            lastError = ex;
        }

        throw new InvalidOperationException(
            "更新包下载失败：" + (lastError?.Message ?? "未知错误") + "，可以直接点「继续下载」从断点重试", lastError);
    }

    /// <summary>同一个更新包里，每条线路的首次探测结果。按实测吞吐排序，避免把大分片交给慢镜像。</summary>
    private sealed class DownloadSource
    {
        public string Url { get; init; } = "";
        public bool SupportsRange { get; init; }
        public double BytesPerSecond { get; init; }
        public double LatencySeconds { get; init; }
    }

    /// <summary>
    /// 所有线路同时探测。首个成功线路出现后最多再收 0.8 秒的结果，
    /// 然后取消剩余慢探测并开始下载；不等待每条线路的 6 秒超时。
    /// </summary>
    private static async Task<List<DownloadSource>> ProbeSourcesAsync(
        IReadOnlyList<string> urls,
        long expectedTotal,
        IProgress<AppUpdateProgress>? progress,
        AppUpdateInfo info,
        CancellationToken ct)
    {
        var results = new List<DownloadSource>();
        if (urls.Count == 0) return results;

        progress?.Report(new AppUpdateProgress
        {
            Fraction = 0,
            Received = 0,
            Total = expectedTotal,
            Stage = "正在选择下载源…",
            Source = "探测",
            Attempt = 1,
            Attempts = 1
        });

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = urls
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(url => ProbeSourceAsync(url, expectedTotal, probeCts.Token, ct))
            .ToList();

        DateTimeOffset? firstSuccessAt = null;
        try
        {
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                Task<DownloadSource?> completed;
                if (firstSuccessAt == null)
                {
                    completed = await Task.WhenAny(pending);
                }
                else
                {
                    var remaining = TimeSpan.FromMilliseconds(800) -
                                    (DateTimeOffset.UtcNow - firstSuccessAt.Value);
                    if (remaining <= TimeSpan.Zero) break;
                    var delay = Task.Delay(remaining, ct);
                    var any = await Task.WhenAny(pending.Cast<Task>().Append(delay));
                    if (any == delay) break;
                    completed = (Task<DownloadSource?>)any;
                }

                pending.Remove(completed);
                DownloadSource? source;
                try
                {
                    source = await completed;
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    source = null;
                }
                catch
                {
                    source = null;
                }

                if (source == null) continue;
                results.Add(source);
                firstSuccessAt ??= DateTimeOffset.UtcNow;
            }
        }
        finally
        {
            probeCts.Cancel();
        }

        ct.ThrowIfCancellationRequested();
        return results
            .OrderByDescending(x => x.BytesPerSecond)
            .ThenBy(x => x.LatencySeconds)
            .ToList();
    }

    private static async Task<DownloadSource?> ProbeSourceAsync(
        string url, long expectedTotal, CancellationToken ct, CancellationToken outerCt)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(ProbeTimeoutSeconds));
        var clock = Stopwatch.StartNew();
        var probeLength = (int)Math.Min(ProbeBytes, Math.Max(1, expectedTotal));
        try
        {
            using var request = NewRequest(url, 0, probeLength - 1);
            using var response = await DownloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            EnsureHttpsRedirect(response);

            // 200 往往意味着代理返回了错误页，或者根本不支持 Range；不能作为分段源。
            if (response.StatusCode != HttpStatusCode.PartialContent)
                return null;

            var contentRange = response.Content.Headers.ContentRange;
            // Content-Range 的 Length 是文件总大小，不是本次探测返回的字节数。
            // 这里同时校验探测段长度、起点和总大小，避免把代理错误页或整包响应当成可分段源。
            if (contentRange?.From != 0 || contentRange.To != probeLength - 1 ||
                (expectedTotal > 0 && contentRange.Length != expectedTotal) ||
                contentRange.To - contentRange.From + 1 != probeLength)
                return null;

            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[64 * 1024];
            long read = 0;
            double firstByte = 0;
            while (read < probeLength)
            {
                int count;
                try
                {
                    count = await input.ReadAsync(
                        buffer.AsMemory(0, (int)Math.Min(buffer.Length, probeLength - read)), timeout.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    break;
                }

                if (count <= 0) break;
                if (firstByte <= 0) firstByte = clock.Elapsed.TotalSeconds;
                read += count;
            }

            if (read < Math.Min(ProbeMinBytes, probeLength)) return null;
            var seconds = Math.Max(clock.Elapsed.TotalSeconds - firstByte, 0.05);
            return new DownloadSource
            {
                Url = url,
                SupportsRange = true,
                BytesPerSecond = read / seconds,
                LatencySeconds = firstByte
            };
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            // 首个成功线路已经出现，剩余探测被主动取消；这不是用户取消。
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<DownloadSource> SelectPrimarySources(IReadOnlyList<DownloadSource> sources)
    {
        // 只用实测最快的一条线路。把分片分散给“看起来差不多”的慢镜像，
        // 结果往往是最后几个分片被最慢的线路拖住，进度长时间卡在 97%。
        return sources.Count == 0 ? sources : new[] { sources[0] };
    }

    private static async Task DownloadSegmentedAsync(
        AppUpdateInfo info,
        string stagingDir,
        IReadOnlyList<DownloadSource> sources,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct)
    {
        if (sources.Count == 0) throw new InvalidOperationException("没有支持 Range 的更新线路");
        var chunkDir = Path.Combine(stagingDir, ".chunks");
        var metaPath = Path.Combine(chunkDir, "meta.json");
        var count = ChunkCount(info.Size);
        var chunkSize = (info.Size + count - 1) / count;

        var meta = new ChunkMeta
        {
            Size = info.Size,
            Sha256 = info.Sha256,
            ChunkSize = chunkSize,
            Count = count
        };

        var oldMeta = TryReadChunkMeta(metaPath);
        if (oldMeta == null || oldMeta.Size != meta.Size ||
            !string.Equals(oldMeta.Sha256, meta.Sha256, StringComparison.OrdinalIgnoreCase) ||
            oldMeta.ChunkSize != meta.ChunkSize || oldMeta.Count != meta.Count)
        {
            try { if (Directory.Exists(chunkDir)) Directory.Delete(chunkDir, true); } catch { }
            Directory.CreateDirectory(chunkDir);
            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
        }
        else
        {
            Directory.CreateDirectory(chunkDir);
        }

        var received = 0L;
        for (var i = 0; i < count; i++)
        {
            var path = ChunkPath(chunkDir, i);
            if (File.Exists(path))
            {
                var length = new FileInfo(path).Length;
                var expected = ChunkLength(info.Size, chunkSize, i, count);
                if (length > expected)
                {
                    try { File.Delete(path); } catch { }
                }
                else
                {
                    received += length;
                }
            }
        }

        using var state = new ProgressState(info.Size, received, progress);
        var primarySources = SelectPrimarySources(sources);
        using var semaphore = new SemaphoreSlim(Math.Min(ChunkConcurrency, count));
        // 任一分片重试耗尽后立刻取消其他分片，避免一个坏段拖住整批连接；
        // 已完成的分片保留，下一次仍可从断点继续。
        using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var chunkToken = chunkCts.Token;
        var tasks = new List<Task>(count);
        for (var i = 0; i < count; i++)
        {
            var index = i;
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await semaphore.WaitAsync(chunkToken);
                    try
                    {
                        await DownloadChunkWithRetryAsync(info, chunkDir, primarySources, sources, index,
                            chunkSize, count, state, chunkToken);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }
                catch
                {
                    chunkCts.Cancel();
                    throw;
                }
            }, chunkToken));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 用户主动暂停/关闭：保持断点，交给上层按取消处理。
            chunkCts.Cancel();
            throw;
        }
        catch (Exception ex)
        {
            // 单个分片重试耗尽导致的内部取消不能当成用户取消，
            // 包装成普通失败，让上层回退到单连接并保留已下载分片。
            chunkCts.Cancel();
            throw new IOException("分段下载失败，正在切换备用线路", ex);
        }
        ReportStage(progress, info, "正在合并分片…");
        await Task.Run(() => CombineChunks(info, chunkDir, count, chunkSize), ct);
    }

    private static async Task DownloadChunkWithRetryAsync(
        AppUpdateInfo info,
        string chunkDir,
        IReadOnlyList<DownloadSource> primarySources,
        IReadOnlyList<DownloadSource> sources,
        int index,
        long chunkSize,
        int count,
        ProgressState state,
        CancellationToken ct)
    {
        var path = ChunkPath(chunkDir, index);
        var expected = ChunkLength(info.Size, chunkSize, index, count);
        var start = (long)index * chunkSize;
        var end = start + expected - 1;
        var attempts = Math.Max(4, sources.Count * 2);

        Exception? lastError = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(path) && new FileInfo(path).Length == expected) return;

            // 第一次全部压到实测最快的线路上；失败后按吞吐排序轮换所有可用线路。
            var source = attempt < primarySources.Count
                ? primarySources[(index + attempt) % primarySources.Count]
                : sources[(index + attempt) % sources.Count];
            try
            {
                await DownloadChunkOnceAsync(source.Url, path, start, end, expected, state,
                    attempt + 1, attempts, ct);
                if (new FileInfo(path).Length == expected) return;
                lastError = new IOException("分片长度不完整");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastError = ex;
                try { await Task.Delay(200 * (attempt + 1), ct); } catch (OperationCanceledException) { throw; }
            }
        }

        throw new IOException($"第 {index + 1}/{count} 段下载失败：{lastError?.Message ?? "未知错误"}", lastError);
    }

    private static async Task DownloadChunkOnceAsync(
        string url,
        string path,
        long start,
        long end,
        long expected,
        ProgressState state,
        int attempt,
        int attempts,
        CancellationToken ct)
    {
        var have = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (have > expected)
        {
            try { File.Delete(path); } catch { }
            have = 0;
        }
        if (have == expected) return;

        using var request = NewRequest(url, start + have, end);
        using var response = await DownloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureHttpsRedirect(response);
        if (response.StatusCode == HttpStatusCode.OK)
            throw new RangeNotSupportedException("镜像不支持 Range 分段");
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException("HTTP " + (int)response.StatusCode);

        var contentRange = response.Content.Headers.ContentRange;
        if (contentRange?.From == null || contentRange.From.Value != start + have)
            throw new HttpRequestException("镜像返回了错误的 Range 起点");

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None, 81920, true);
        await CopyWithIdleTimeoutAsync(input, output, expected - have, state, url, attempt, attempts, ct,
            MinChunkBytesPerSecond);
    }

    private static async Task DownloadSingleAsync(
        AppUpdateInfo info,
        string stagingDir,
        IReadOnlyList<string> urls,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct)
    {
        var partPath = Path.Combine(stagingDir, "package.zip.part");
        await DownloadSingleFileAsync(partPath, info.Size, info.Sha256, urls, progress, ct);
        File.Move(partPath, Path.Combine(stagingDir, "package.zip"), true);
    }

    /// <summary>单连接下载到指定 .part 文件；支持 Range 续传、多镜像重试，成功后保留 .part 由调用方移动。</summary>
    private static async Task DownloadSingleFileAsync(
        string partPath,
        long total,
        string sha256,
        IReadOnlyList<string> urls,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct)
    {
        var attempts = Math.Max(3, urls.Count);
        Exception? lastError = null;

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(partPath) && new FileInfo(partPath).Length > total)
            {
                try { File.Delete(partPath); } catch { }
            }

            var have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            using var state = new ProgressState(total, have, progress);
            var url = urls[attempt % urls.Count];
            try
            {
                var completed = await DownloadSingleOnceAsync(url, partPath, total, state, attempt + 1, attempts, ct);
                if (!completed) continue;

                if (!IsPackageValid(partPath, total, sha256))
                {
                    try { File.Delete(partPath); } catch { }
                    throw new InvalidOperationException("下载文件 SHA-256 校验失败");
                }
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastError = ex;
                try { await Task.Delay(300 * (attempt + 1), ct); } catch (OperationCanceledException) { throw; }
            }
        }

        throw new IOException("下载失败：" + (lastError?.Message ?? "未知错误") + "，已保留未完成文件", lastError);
    }

    private static async Task<bool> DownloadSingleOnceAsync(
        string url,
        string partPath,
        long total,
        ProgressState state,
        int attempt,
        int attempts,
        CancellationToken ct)
    {
        var have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (have > total)
        {
            try { File.Delete(partPath); } catch { }
            have = 0;
        }
        if (have == total) return true;

        using var request = NewRequest(url, have > 0 ? have : null, total > 0 ? total - 1 : null);
        using var response = await DownloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureHttpsRedirect(response);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            if (have == total) return true;
            try { File.Delete(partPath); } catch { }
            throw new HttpRequestException("镜像拒绝了续传请求");
        }

        var append = have > 0;
        if (response.StatusCode == HttpStatusCode.OK && append)
        {
            // 镜像忽略 Range 时不能把完整文件追加到半截文件后面，删掉重来。
            try { File.Delete(partPath); } catch { }
            throw new RestartDownloadException("镜像不支持断点续传，正在从头下载");
        }
        if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException("HTTP " + (int)response.StatusCode);

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(partPath, append ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 81920, true);
        await CopyWithIdleTimeoutAsync(input, output, total - have, state, url, attempt, attempts, ct);
        return true;
    }

    private static HttpRequestMessage NewRequest(string url, long? from = null, long? to = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        if (from.HasValue) request.Headers.Range = new RangeHeaderValue(from.Value, to);
        return request;
    }

    private static void EnsureHttpsRedirect(HttpResponseMessage response)
    {
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new HttpRequestException("下载地址跳转到了非 HTTPS 地址");
    }

    private static async Task CopyWithIdleTimeoutAsync(
        Stream input,
        Stream output,
        long expected,
        ProgressState state,
        string source,
        int attempt,
        int attempts,
        CancellationToken ct,
        long minimumBytesPerSecond = 0)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[81920];
        long written = 0;
        var rateClock = Stopwatch.StartNew();
        long rateStart = 0;
        while (written < expected)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(DownloadIdleSeconds));
            int read;
            try
            {
                read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - written)), idle.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"镜像 {DownloadIdleSeconds} 秒没有返回数据");
            }

            if (read <= 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            written += read;
            state.Add(read, source, attempt, attempts);

            // 可选的最低速度保护；更新包默认关闭，避免正常慢速被误判为卡死。
            if (minimumBytesPerSecond > 0 && rateClock.Elapsed.TotalSeconds >= MinChunkRateWindowSeconds)
            {
                var elapsed = rateClock.Elapsed.TotalSeconds;
                var rate = (written - rateStart) / elapsed;
                if (rate < minimumBytesPerSecond)
                    throw new TimeoutException($"当前线路速度过低（{rate / 1024:0} KB/s），正在切换");
                rateStart = written;
                rateClock.Restart();
            }
        }

        if (written != expected)
            throw new IOException($"只收到 {written} / {expected} 字节");
    }

    private static void CombineChunks(AppUpdateInfo info, string chunkDir, int count, long chunkSize)
    {
        var zipPath = Path.Combine(Path.GetDirectoryName(chunkDir)!, "package.zip");
        var temp = zipPath + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                for (var i = 0; i < count; i++)
                {
                    var path = ChunkPath(chunkDir, i);
                    if (!File.Exists(path)) throw new IOException("缺少分片文件");
                    using var input = File.OpenRead(path);
                    input.CopyTo(output, 81920);
                }
            }

            var length = new FileInfo(temp).Length;
            if (length != info.Size)
                throw new IOException($"分片合并后大小不一致：{length} / {info.Size}");
            if (!IsPackageValid(temp, info.Size, info.Sha256))
                throw new InvalidOperationException("分片合并后 SHA-256 校验失败");

            File.Move(temp, zipPath, true);
            try { Directory.Delete(chunkDir, true); } catch { }
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static int ChunkCount(long total)
    {
        if (total >= 200L * 1024 * 1024) return 16;
        if (total >= 100L * 1024 * 1024) return 8;
        if (total >= 64L * 1024 * 1024) return 6;
        if (total >= 32L * 1024 * 1024) return 4;
        if (total >= 8L * 1024 * 1024) return 2;
        return 1;
    }

    private static long ChunkLength(long total, long chunkSize, int index, int count)
    {
        var start = (long)index * chunkSize;
        return Math.Min(chunkSize, total - start);
    }

    private static string ChunkPath(string chunkDir, int index)
        => Path.Combine(chunkDir, index.ToString("D3") + ".part");

    private static ChunkMeta? TryReadChunkMeta(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<ChunkMeta>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPackageValid(string path, long expectedSize, string expectedSha)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var file = new FileInfo(path);
            if (expectedSize > 0 && file.Length != expectedSize) return false;
            return string.Equals(ComputeSha256(path), expectedSha.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void WriteReadyMarker(string stagingDir, AppUpdateInfo info)
    {
        var marker = new ReadyMarker
        {
            Version = info.Version,
            Size = info.Size,
            Sha256 = info.Sha256,
            ExtractedAt = DateTimeOffset.UtcNow
        };
        var path = Path.Combine(stagingDir, "ready.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(marker));
        File.Move(tmp, path, true);
    }

    private static void CleanupDownloadArtifacts(string stagingDir)
    {
        try
        {
            var part = Path.Combine(stagingDir, "package.zip.part");
            if (File.Exists(part)) File.Delete(part);
            var patchPart = Path.Combine(stagingDir, "patch.kspatch.part");
            if (File.Exists(patchPart)) File.Delete(patchPart);
            var chunkDir = Path.Combine(stagingDir, ".chunks");
            if (Directory.Exists(chunkDir)) Directory.Delete(chunkDir, true);
        }
        catch { }
    }

    private static void CleanupOtherStaging(string currentDir)
    {
        try
        {
            var parent = Path.GetDirectoryName(currentDir);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent)) return;
            foreach (var dir in Directory.EnumerateDirectories(parent, "v*"))
            {
                if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(currentDir), StringComparison.OrdinalIgnoreCase))
                    continue;
                try { Directory.Delete(dir, true); } catch { }
            }
        }
        catch { }
    }

    public static bool CanWriteTarget(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".ksu-write-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>启动独立 PowerShell 助手，确认助手已写出启动标记后才允许主程序退出。</summary>
    public static async Task LaunchInstallerAsync(int processId, string stagingDir, string targetDir, string exePath)
    {
        if (!File.Exists(Path.Combine(stagingDir, "ksu.exe")))
            throw new InvalidOperationException("更新包中没有 ksu.exe");
        if (!CanWriteTarget(targetDir))
            throw new InvalidOperationException("安装目录不可写，请把 ksu 放到有写入权限的目录后重试");

        var scriptDir = Path.Combine(Path.GetTempPath(), "ksu-update");
        Directory.CreateDirectory(scriptDir);
        var script = Path.Combine(scriptDir, "apply-update.ps1");
        var marker = Path.Combine(scriptDir, "install-start.json");
        try { File.Delete(marker); } catch { }
        File.WriteAllText(script, InstallerScript, new UTF8Encoding(true));

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-AppPid");
        psi.ArgumentList.Add(processId.ToString());
        psi.ArgumentList.Add("-Source");
        psi.ArgumentList.Add(stagingDir);
        psi.ArgumentList.Add("-Target");
        psi.ArgumentList.Add(targetDir);
        psi.ArgumentList.Add("-Exe");
        psi.ArgumentList.Add(exePath);
        psi.ArgumentList.Add("-Marker");
        psi.ArgumentList.Add(marker);

        using var process = Process.Start(psi);
        if (process == null) throw new InvalidOperationException("无法启动更新助手");

        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(marker)) return;
            if (process.HasExited)
                throw new InvalidOperationException("更新助手启动失败，请检查 PowerShell 是否被拦截");
            await Task.Delay(100);
        }

        try { process.Kill(true); } catch { }
        throw new InvalidOperationException("更新助手没有响应，已取消退出，软件仍在运行");
    }

    private static void ExtractPayload(string zipPath, string stagingDir)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ksu.exe",
            "Engine/ksu-aria2c.exe",
            "Engine/COPYING",
            "Engine/SOURCE.txt"
        };

        using var archive = ZipFile.OpenRead(zipPath);
        var hasExe = false;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!allowed.Contains(name) || entry.Length == 0) continue;

            var destination = Path.Combine(stagingDir, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, true);
            if (name.Equals("ksu.exe", StringComparison.OrdinalIgnoreCase)) hasExe = true;
        }

        if (!hasExe) throw new InvalidOperationException("更新包结构不正确：缺少 ksu.exe");
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static AppUpdateInfo? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var version = GetString(root, "version").Trim().TrimStart('v', 'V');
            if (version.Length == 0) return null;

            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
                return null;
            if (!files.TryGetProperty("win64", out var win) || win.ValueKind != JsonValueKind.Object)
                return null;

            var url = GetString(win, "url").Trim();
            var urls = new List<string>();
            if (url.Length > 0) urls.Add(url);
            foreach (var key in new[] { "urls", "mirrors" })
            {
                if (!win.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in list.EnumerateArray())
                {
                    var value = item.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) urls.Add(value.Trim());
                }
            }

            long size = 0;
            if (win.TryGetProperty("size", out var sizeEl))
            {
                if (sizeEl.ValueKind == JsonValueKind.Number) sizeEl.TryGetInt64(out size);
                else long.TryParse(sizeEl.GetString(), out size);
            }

            var info = new AppUpdateInfo
            {
                Version = version,
                PublishedAt = GetString(root, "published_at"),
                Notes = GetString(root, "notes"),
                Url = url,
                Urls = urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Size = size,
                Sha256 = GetString(win, "sha256").Trim().ToLowerInvariant(),
                Patches = ParsePatches(root)
            };

            // 清单签名是更新链路的第一道边界：没有签名或签名不匹配时，
            // 无论版本号多高都不进入候选。旧客户端会忽略 signature 字段。
            if (!UpdateSignature.Verify(info, GetString(root, "signature")))
                return null;

            return info;
        }
        catch
        {
            return null;
        }
    }

    private static List<AppPatchInfo> ParsePatches(JsonElement root)
    {
        var result = new List<AppPatchInfo>();
        if (!root.TryGetProperty("patches", out var patches) || patches.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in patches.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var from = GetString(item, "from").Trim();
            if (from.Length == 0) continue;

            var urls = CollectUrls(item, "url");
            var patch = new AppPatchInfo
            {
                FromVersion = from,
                Url = GetString(item, "url").Trim(),
                Urls = urls,
                Size = GetLong(item, "size"),
                Sha256 = GetString(item, "sha256").Trim().ToLowerInvariant(),
                SourceSha256 = GetString(item, "source_sha256").Trim().ToLowerInvariant(),
                TargetSha256 = GetString(item, "target_sha256").Trim().ToLowerInvariant(),
                TargetSize = GetLong(item, "target_size")
            };
            result.Add(patch);
        }

        return result;
    }

    private static List<string> CollectUrls(JsonElement element, string primaryName)
    {
        var urls = new List<string>();
        var primary = GetString(element, primaryName).Trim();
        if (primary.Length > 0) urls.Add(primary);
        foreach (var key in new[] { "urls", "mirrors" })
        {
            if (!element.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in list.EnumerateArray())
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value)) urls.Add(value.Trim());
            }
        }
        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static long GetLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number) ? number : 0;
    }

    private static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>
    /// 更新下载进度。速度用滑动采样计算，不用“总量 / 启动至今”，
    /// 否则续传或卡住后会出现显示速度远高于实际速度的问题。
    /// </summary>
    private sealed class ProgressState : IDisposable
    {
        private readonly long _total;
        private readonly IProgress<AppUpdateProgress>? _progress;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Timer? _heartbeat;
        private readonly Queue<(double Time, long Bytes)> _window = new();
        private readonly long _initialReceived;
        private long _received;
        private double _lastSampleSeconds;
        private double _lastReportSeconds;
        private double _speed;
        private string _lastSource = "";
        private int _lastAttempt;
        private int _lastAttempts;
        private bool _disposed;

        public ProgressState(long total, long received, IProgress<AppUpdateProgress>? progress)
        {
            _total = total;
            _received = received;
            _initialReceived = received;
            _progress = progress;
            if (_progress != null)
                _heartbeat = new Timer(_ => Tick(), null, 500, 500);
        }

        public void Add(long bytes, string source, int attempt, int attempts)
        {
            if (_progress == null || bytes <= 0) return;
            AppUpdateProgress? snapshot;
            lock (this)
            {
                if (_disposed) return;
                _received += bytes;
                _lastSource = source;
                _lastAttempt = attempt;
                _lastAttempts = attempts;
                snapshot = BuildSnapshot(false, source, attempt, attempts);
            }
            if (snapshot != null) _progress.Report(snapshot);
        }

        private void Tick()
        {
            if (_progress == null) return;
            AppUpdateProgress? snapshot;
            lock (this)
            {
                if (_disposed) return;
                snapshot = BuildSnapshot(true, _lastSource, _lastAttempt, _lastAttempts);
            }
            if (snapshot != null) _progress.Report(snapshot);
        }

        private AppUpdateProgress? BuildSnapshot(bool heartbeat, string source, int attempt, int attempts)
        {
            var now = _clock.Elapsed.TotalSeconds;
            if (now - _lastSampleSeconds >= 0.2)
            {
                _window.Enqueue((now, _received));
                while (_window.Count > 0 && now - _window.Peek().Time > 2.0)
                    _window.Dequeue();

                if (_window.Count >= 2)
                {
                    var first = _window.Peek();
                    var seconds = now - first.Time;
                    _speed = seconds > 0 ? (_received - first.Bytes) / seconds : 0;
                }
                else
                {
                    _speed = 0;
                }
                _lastSampleSeconds = now;
            }

            var interval = heartbeat ? 0.45 : 0.12;
            if (now - _lastReportSeconds < interval && _received < _total) return null;
            _lastReportSeconds = now;

            var average = now > 0.05 ? (_received - _initialReceived) / now : 0;
            return new AppUpdateProgress
            {
                Fraction = _total > 0 ? Math.Clamp((double)_received / _total, 0, 1) : 0,
                Received = _received,
                Total = _total,
                BytesPerSecond = Math.Max(0, _speed),
                AverageBytesPerSecond = Math.Max(0, average),
                Source = source,
                Attempt = attempt,
                Attempts = attempts
            };
        }

        public void Dispose()
        {
            lock (this) _disposed = true;
            _heartbeat?.Dispose();
        }
    }

    private sealed class ChunkMeta
    {
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
        public long ChunkSize { get; set; }
        public int Count { get; set; }
    }

    private sealed class ReadyMarker
    {
        public string Version { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
        public DateTimeOffset ExtractedAt { get; set; }
    }

    private sealed class RangeNotSupportedException : Exception
    {
        public RangeNotSupportedException(string message) : base(message) { }
    }

    private sealed class RestartDownloadException : Exception
    {
        public RestartDownloadException(string message) : base(message) { }
    }

    private const string InstallerScript = """
param(
    [Parameter(Mandatory=$true)][int]$AppPid,
    [Parameter(Mandatory=$true)][string]$Source,
    [Parameter(Mandatory=$true)][string]$Target,
    [Parameter(Mandatory=$true)][string]$Exe,
    [Parameter(Mandatory=$true)][string]$Marker
)
$ErrorActionPreference = 'Stop'
$log = Join-Path $env:TEMP 'ksu-update.log'
function Write-Log([string]$message) {
    Add-Content -LiteralPath $log -Value ("[" + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + "] " + $message)
}
$copied = $false
$backup = Join-Path $Target '.ksu-update-backup'
try {
    Set-Content -LiteralPath $Marker -Value (Get-Date -Format o) -Encoding UTF8
    Write-Log "started; waiting for process $AppPid"
    Wait-Process -Id $AppPid -Timeout 60 -ErrorAction SilentlyContinue
    if (Get-Process -Id $AppPid -ErrorAction SilentlyContinue) {
        throw "主程序在 60 秒内没有退出，已取消覆盖"
    }
    Start-Sleep -Milliseconds 800

    if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    Copy-Item -LiteralPath $Exe -Destination (Join-Path $backup 'ksu.exe') -Force
    $targetEngine = Join-Path $Target 'Engine'
    if (Test-Path -LiteralPath $targetEngine) {
        Copy-Item -LiteralPath $targetEngine -Destination (Join-Path $backup 'Engine') -Recurse -Force
    }
    $copied = $true

    Write-Log "copying ksu.exe"
    Copy-Item -LiteralPath (Join-Path $Source 'ksu.exe') -Destination $Exe -Force
    $sourceEngine = Join-Path $Source 'Engine'
    if (Test-Path -LiteralPath $sourceEngine) {
        New-Item -ItemType Directory -Path $targetEngine -Force | Out-Null
        Copy-Item -Path (Join-Path $sourceEngine '*') -Destination $targetEngine -Recurse -Force
    }
    Write-Log "starting new version"
    Start-Process -FilePath $Exe -WorkingDirectory $Target
    Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $Source -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "done"
} catch {
    Write-Log ("ERROR: " + $_.Exception.Message)
    if ($copied -and (Test-Path -LiteralPath (Join-Path $backup 'ksu.exe'))) {
        try {
            Copy-Item -LiteralPath (Join-Path $backup 'ksu.exe') -Destination $Exe -Force
            $backupEngine = Join-Path $backup 'Engine'
            if (Test-Path -LiteralPath $backupEngine) {
                Copy-Item -Path (Join-Path $backupEngine '*') -Destination (Join-Path $Target 'Engine') -Recurse -Force
            }
        } catch { }
    }
    try { Start-Process -FilePath $Exe -WorkingDirectory $Target } catch { }
}
""";
}
