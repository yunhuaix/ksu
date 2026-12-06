using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using GaleDL.Models;
using GaleDL.Utils;

namespace GaleDL.Services;

public sealed class DownloadEngine
{
    // 单个任务最多 64 条连接；分片粒度 512KB 起，大文件自动放大，
    // 这样既能让慢速单连接叠加，也能避免为几 MB 的小文件创建上千个分片。
    private const int MaxConnections = 64;
    private const long MinChunkBytes = 512L * 1024;
    private const long MaxChunkBytes = 8L * 1024 * 1024;
    private const int TargetChunks = 1024;
    private const int ReadStallSeconds = 60;

    private static readonly HttpClient Client = CreateClient();
    private static readonly JsonSerializerOptions MetaOpts = new() { WriteIndented = true };

    private readonly AppSettings _settings;

    public DownloadEngine(AppSettings settings) => _settings = settings;

    private static HttpClient CreateClient()
    {
        // 关键点：HTTP/2 会把多条 Range 请求复用进同一条 TCP 连接，
        // 对端按连接限速时总速度上不去。这里强制 HTTP/1.1，
        // 每个分片走独立连接，才能真正叠加带宽（与 aria2 的多连接思路一致）。
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = MaxConnections * 4,
            ConnectTimeout = TimeSpan.FromSeconds(12),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            UseCookies = false
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    private static HttpRequestMessage NewGetRequest(string url, RangeHeaderValue? range = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        if (range != null) req.Headers.Range = range;
        return req;
    }

    // ================= 准备阶段 =================

    public async Task PrepareAsync(DownloadTask task, CancellationToken ct, string? sourceUrl = null)
    {
        task.State = DownloadState.Connecting;
        task.Error = "";

        var url = sourceUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = task.EffectiveUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                url = task.Url;
                if (_settings.GithubAcceleration && MirrorService.IsGithubUrl(url))
                {
                    try
                    {
                        var mirrored = await MirrorService.PickFastestAsync(url, _settings.Mirrors, ct);
                        if (!string.IsNullOrWhiteSpace(mirrored)) url = mirrored;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
                task.EffectiveUrl = url;
            }
        }
        else
        {
            task.EffectiveUrl = url;
        }

        long total = 0;
        bool range = false;
        string? serverName = null;

        try
        {
            using var resp = await SendRangeProbeAsync(url, ct);
            range = resp.StatusCode == HttpStatusCode.PartialContent;
            if (resp.Content.Headers.ContentRange?.Length is long len && len > 0) total = len;
            else if (resp.Content.Headers.ContentLength is long cl && cl > 0) total = cl;
            serverName = ExtractFileName(resp.Content.Headers.ContentDisposition);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 少数服务器不支持 Range 探测，退回 HEAD
            using var req = new HttpRequestMessage(HttpMethod.Head, url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException(FriendlyStatus(resp.StatusCode));
            total = resp.Content.Headers.ContentLength ?? 0;
            range = resp.Headers.AcceptRanges.Any(a => a.Equals("bytes", StringComparison.OrdinalIgnoreCase)) && total > 0;
            serverName = ExtractFileName(resp.Content.Headers.ContentDisposition);
        }

        if (total > 0) task.TotalBytes = total;
        task.SupportsRange = range && total > 0;

        if (string.IsNullOrWhiteSpace(task.SavePath))
        {
            if (!string.IsNullOrWhiteSpace(serverName))
            {
                var clean = Format.Sanitize(serverName!);
                if (!string.IsNullOrWhiteSpace(clean)) task.FileName = clean;
            }

            // 占位名或没有扩展名时，用 URL 里的文件名
            if (string.IsNullOrWhiteSpace(task.FileName) || !task.FileName.Contains('.'))
            {
                var guessed = GuessName(task.Url);
                if (!string.IsNullOrWhiteSpace(guessed)) task.FileName = guessed;
            }

            if (string.IsNullOrWhiteSpace(task.FileName) || !task.FileName.Contains('.'))
                task.FileName = "下载文件_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");

            task.SavePath = BuildSavePath(task);
        }

        BuildSegments(task);
        task.IsPrepared = true;
    }

    private static async Task<HttpResponseMessage> SendRangeProbeAsync(string url, CancellationToken ct)
    {
        using var req = NewGetRequest(url, new RangeHeaderValue(0, 0));
        var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
        {
            var code = resp.StatusCode;
            resp.Dispose();
            throw new HttpRequestException(FriendlyStatus(code));
        }
        return resp;
    }

    private void BuildSegments(DownloadTask task)
    {
        if (task.Segments.Count > 0 && task.TotalBytes > 0 && IsSegmentSetValid(task))
        {
            NormalizeSegments(task);
            UpdateConnectionCount(task);
            return;
        }

        if (task.Segments.Count > 0)
        {
            task.Segments.Clear();
            TryDelete(task.TempPath);
        }

        long total = task.TotalBytes;
        if (total <= 0 || !task.SupportsRange)
        {
            task.Segments.Add(new SegmentInfo
            {
                Start = 0,
                End = total > 0 ? total - 1 : -1,
                Position = 0
            });
            task.ConnectionCount = 1;
            return;
        }

        long chunk = ChunkSize(total);
        for (long start = 0; start < total; start += chunk)
        {
            long end = Math.Min(start + chunk - 1, total - 1);
            task.Segments.Add(new SegmentInfo { Start = start, End = end, Position = start });
        }
        UpdateConnectionCount(task);
    }

    private static bool IsSegmentSetValid(DownloadTask task)
    {
        if (task.Segments.Count == 0) return false;
        if (task.Segments[0].Start != 0) return false;
        if (task.Segments[^1].End != task.TotalBytes - 1) return false;
        return task.Segments.All(s => s.End >= s.Start && s.Position >= s.Start && s.Position <= s.End + 1);
    }

    /// <summary>把 1.0 留下的大分段切成 512KB 小片，断点位置原样保留。</summary>
    private static void NormalizeSegments(DownloadTask task)
    {
        if (task.TotalBytes <= 0) return;
        long chunk = ChunkSize(task.TotalBytes);
        if (!task.Segments.Any(s => s.End - s.Start + 1 > chunk)) return;

        var expanded = new List<SegmentInfo>();
        foreach (var s in task.Segments)
        {
            if (s.End < s.Start)
            {
                expanded.Add(s);
                continue;
            }

            long pos = Math.Clamp(s.Position, s.Start, s.End + 1);
            for (long start = s.Start; start <= s.End; start += chunk)
            {
                long end = Math.Min(start + chunk - 1, s.End);
                expanded.Add(new SegmentInfo
                {
                    Start = start,
                    End = end,
                    Position = Math.Clamp(pos, start, end + 1)
                });
            }
        }
        task.Segments = expanded;
    }

    private static long ChunkSize(long total)
        => Math.Clamp(total / TargetChunks, MinChunkBytes, MaxChunkBytes);

    private void UpdateConnectionCount(DownloadTask task)
    {
        int pending = task.Segments.Count(s => !s.Done);
        int wanted = Math.Clamp(_settings.ThreadsPerTask, 1, MaxConnections);
        task.ConnectionCount = Math.Max(1, Math.Min(wanted, pending));
    }

    private string BuildSavePath(DownloadTask task)
    {
        var dir = string.IsNullOrWhiteSpace(_settings.DownloadDir)
            ? ConfigStore.DefaultDownloadDir()
            : _settings.DownloadDir;
        Directory.CreateDirectory(dir);

        var name = Format.Sanitize(task.FileName);
        if (string.IsNullOrWhiteSpace(name)) name = "下载文件_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");

        var path = Path.Combine(dir, name);
        var baseName = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        int i = 1;
        while (File.Exists(path) || File.Exists(path + ".galedl.part") || File.Exists(path + ".galedl.meta"))
        {
            path = Path.Combine(dir, $"{baseName} ({i}){ext}");
            i++;
        }
        return path;
    }

    // ================= 下载阶段 =================

    public async Task RunAsync(DownloadTask task, CancellationToken ct)
    {
        try
        {
            if (!task.IsPrepared)
                await PrepareAsync(task, ct);

            Directory.CreateDirectory(Path.GetDirectoryName(task.SavePath)!);
            task.State = DownloadState.Downloading;

            if (task.SupportsRange && task.Segments.Count > 0 && task.Segments[0].End >= 0)
            {
                using (var fs = new FileStream(task.TempPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
                {
                    if (fs.Length != task.TotalBytes) fs.SetLength(task.TotalBytes);
                }

                await DownloadRangedAsync(task, ct);

                long done = task.Segments.Sum(s => Math.Min(s.Position, s.End + 1) - s.Start);
                if (done < task.TotalBytes) throw new IOException("数据不完整，请重试");
            }
            else
            {
                await DownloadSingleStreamAsync(task, ct);
            }

            Finish(task);
        }
        catch (OperationCanceledException)
        {
            task.State = DownloadState.Paused;
            SaveMeta(task);
        }
        catch (Exception ex)
        {
            task.Error = Friendly(ex);
            task.State = DownloadState.Failed;
            // 下次重试必须重新选源：旧 EffectiveUrl 可能是已经挂掉的镜像，
            // 同时清掉 MirrorService 的 30 分钟缓存，避免再次选中同一条死线路。
            task.IsPrepared = false;
            task.EffectiveUrl = "";
            MirrorService.Invalidate(task.Url);
            SaveMeta(task);
        }
    }

    private async Task DownloadRangedAsync(DownloadTask task, CancellationToken ct)
    {
        var pending = task.Segments.Where(s => !s.Done).ToList();
        if (pending.Count == 0) return;

        int workers = Math.Min(Math.Clamp(_settings.ThreadsPerTask, 1, MaxConnections), pending.Count);
        task.ConnectionCount = workers;

        int next = -1;
        Exception? firstError = null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task WorkerAsync()
        {
            try
            {
                while (true)
                {
                    int index = Interlocked.Increment(ref next);
                    if (index >= pending.Count) break;
                    await DownloadSegmentAsync(task, pending[index], linked.Token);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref firstError, ex, null);
                linked.Cancel();
                throw;
            }
        }

        var workersTasks = new Task[workers];
        for (int i = 0; i < workers; i++)
            workersTasks[i] = Task.Run(WorkerAsync, linked.Token);

        try
        {
            await Task.WhenAll(workersTasks);
        }
        catch
        {
            if (firstError != null) throw firstError;
            throw;
        }
    }

    private async Task DownloadSegmentAsync(DownloadTask task, SegmentInfo seg, CancellationToken ct)
    {
        int failures = 0;
        while (seg.Position <= seg.End)
        {
            ct.ThrowIfCancellationRequested();
            long before = seg.Position;
            try
            {
                await DownloadRangeOnceAsync(task, seg, ct);
                failures = 0;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failures++;
                if (failures >= 6) throw new IOException("多次重试失败：" + Friendly(ex), ex);
                await Task.Delay(400 * failures, ct);
            }

            if (seg.Position <= seg.End && seg.Position == before)
            {
                failures++;
                if (failures >= 6) throw new IOException("连接停滞，多次重试失败");
                await Task.Delay(400, ct);
            }
        }
    }

    private async Task DownloadRangeOnceAsync(DownloadTask task, SegmentInfo seg, CancellationToken ct)
    {
        using var req = NewGetRequest(task.EffectiveUrl, new RangeHeaderValue(seg.Position, seg.End));
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException("服务器未按分段返回数据");

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = new FileStream(task.TempPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
            131072, FileOptions.Asynchronous);
        fs.Seek(seg.Position, SeekOrigin.Begin);

        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            while (seg.Position <= seg.End)
            {
                int toRead = (int)Math.Min(buffer.Length, seg.End - seg.Position + 1);
                // 单次读取 60 秒没有数据就取消这次连接，交给上层重试；
                // 用取消令牌而不是 WaitAsync，确保底层读取真正结束，
                // 不会把仍在写入的缓冲区提前还给 ArrayPool。
                int read = await ReadWithTimeoutAsync(src, buffer.AsMemory(0, toRead), ct);
                if (read <= 0) break;
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                seg.Position += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async ValueTask<int> ReadWithTimeoutAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(ReadStallSeconds));
        try
        {
            return await stream.ReadAsync(buffer, readCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("连接超时");
        }
    }

    private async Task DownloadSingleStreamAsync(DownloadTask task, CancellationToken ct)
    {
        using var req = NewGetRequest(task.EffectiveUrl);
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException(FriendlyStatus(resp.StatusCode));

        if (resp.Content.Headers.ContentLength is long len && len > 0 && task.TotalBytes <= 0)
            task.TotalBytes = len;

        if (task.Segments.Count == 0)
        {
            task.Segments.Add(new SegmentInfo
            {
                Start = 0,
                End = task.TotalBytes > 0 ? task.TotalBytes - 1 : -1,
                Position = 0
            });
        }

        var seg = task.Segments[0];
        seg.Start = 0;
        seg.Position = 0;
        if (task.TotalBytes > 0) seg.End = task.TotalBytes - 1;
        task.ConnectionCount = 1;

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = new FileStream(task.TempPath, FileMode.Create, FileAccess.Write, FileShare.Read,
            131072, FileOptions.Asynchronous);

        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            while (true)
            {
                int read = await ReadWithTimeoutAsync(src, buffer.AsMemory(0, 131072), ct);
                if (read <= 0) break;
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                seg.Position += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (task.TotalBytes > 0 && seg.Position < task.TotalBytes)
            throw new IOException("连接提前中断");
    }

    private void Finish(DownloadTask task)
    {
        if (task.TotalBytes <= 0)
        {
            task.TotalBytes = task.Downloaded;
            if (task.Segments.Count > 0) task.Segments[0].End = task.TotalBytes - 1;
        }

        var final = task.SavePath;
        if (File.Exists(final)) final = NextAvailable(final);
        File.Move(task.TempPath, final);
        task.SavePath = final;
        task.State = DownloadState.Completed;
        try { if (File.Exists(task.MetaPath)) File.Delete(task.MetaPath); } catch { }
    }

    private static string NextAvailable(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        int i = 1;
        var candidate = path;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            i++;
        }
        return candidate;
    }

    // ================= 持久化与工具 =================

    public void SaveMeta(DownloadTask task)
    {
        try
        {
            if (task.Removed || string.IsNullOrWhiteSpace(task.SavePath)) return;
            if (task.State == DownloadState.Completed)
            {
                if (File.Exists(task.MetaPath)) File.Delete(task.MetaPath);
                return;
            }

            var record = new TaskRecord
            {
                Id = task.Id,
                Url = task.Url,
                FileName = task.FileName,
                SavePath = task.SavePath,
                TotalBytes = task.TotalBytes,
                SupportsRange = task.SupportsRange,
                State = task.State.ToString(),
                Segments = task.Segments,
                CreatedAt = task.CreatedAt,
                Aria2Gid = task.Aria2Gid
            };

            Directory.CreateDirectory(Path.GetDirectoryName(task.SavePath)!);
            File.WriteAllText(task.MetaPath, JsonSerializer.Serialize(record, MetaOpts));
        }
        catch { }
    }

    /// <summary>tasks.json 丢失时，用 .galedl.meta 恢复断点信息。</summary>
    public static void TryRestoreMeta(DownloadTask task)
    {
        try
        {
            if (task.Segments.Count > 0 || !File.Exists(task.MetaPath)) return;
            var record = JsonSerializer.Deserialize<TaskRecord>(File.ReadAllText(task.MetaPath), MetaOpts);
            if (record == null) return;
            if (record.TotalBytes > 0) task.TotalBytes = record.TotalBytes;
            task.SupportsRange = record.SupportsRange;
            task.Aria2Gid = record.Aria2Gid;
            if (record.Segments is { Count: > 0 }) task.Segments = record.Segments;
        }
        catch { }
    }

    public static void CleanupTemp(DownloadTask task)
    {
        TryDelete(task.TempPath);
        TryDelete(task.MetaPath);
        // aria2 的断点控制文件；内置引擎不会生成，删除无副作用
        TryDelete(task.SavePath + ".aria2");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string? ExtractFileName(ContentDispositionHeaderValue? cd)
    {
        var name = cd?.FileNameStar ?? cd?.FileName;
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim().Trim('"');
        if (name.Contains('%'))
        {
            try { name = Uri.UnescapeDataString(name); } catch { }
        }
        return name;
    }

    private static string GuessName(string url)
    {
        var n = Format.UrlFileName(url);
        if (string.IsNullOrWhiteSpace(n)) return "";
        if (!n.Contains('.')) return "";
        return n;
    }

    private static string FriendlyStatus(HttpStatusCode code) => (int)code switch
    {
        400 => "请求无效（400）",
        401 => "需要登录验证（401）",
        403 => "服务器拒绝访问（403），可能需要登录或存在防盗链",
        404 => "文件不存在（404）",
        405 => "服务器不允许该请求（405）",
        416 => "服务器不支持断点续传（416）",
        429 => "请求过于频繁（429），请稍后再试",
        >= 500 => $"服务器暂时不可用（{(int)code}）",
        _ => $"服务器返回 HTTP {(int)code}"
    };

    private static string Friendly(Exception ex)
    {
        if (ex is AggregateException agg && agg.InnerException != null) ex = agg.InnerException;
        if (ex is TaskCanceledException) return "连接超时";
        if (ex is TimeoutException) return "连接超时";
        if (ex is HttpRequestException http && !string.IsNullOrWhiteSpace(http.Message)) return http.Message;
        if (ex is IOException io && !string.IsNullOrWhiteSpace(io.Message)) return io.Message;
        return string.IsNullOrWhiteSpace(ex.Message) ? "未知错误" : ex.Message;
    }
}
