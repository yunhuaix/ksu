using System.IO;
using System.Net.Http;
using GaleDL.Models;

namespace GaleDL.Services;

/// <summary>
/// 用 aria2-next 的 JSON-RPC 接口跑 HTTP/HTTPS 任务。
/// 任务元数据仍由 DownloadEngine 解析，aria2 负责多连接、多源和断点控制。
/// </summary>
public sealed class Aria2DownloadRunner
{
    private readonly AppSettings _settings;
    private readonly DownloadEngine _probeEngine;
    private readonly Aria2Service _aria2;

    public Aria2DownloadRunner(AppSettings settings, DownloadEngine engine, Aria2Service aria2)
    {
        _settings = settings;
        _probeEngine = engine;
        _aria2 = aria2;
    }

    /// <returns>false 表示 aria2 不可用/没启动，调用方应回退内置引擎。</returns>
    public async Task<bool> RunAsync(DownloadTask task, CancellationToken ct)
    {
        if (!_aria2.IsAvailable) return false;

        try
        {
            if (!await _aria2.EnsureStartedAsync(ct)) return false;
        }
        catch (OperationCanceledException)
        {
            task.State = DownloadState.Paused;
            return true;
        }

        string? gid = null;
        bool staleGid = false;
        try
        {
            // 暂停后继续：守护进程还认识这个 GID 就直接 unpause，避免重新建任务
            if (!string.IsNullOrWhiteSpace(task.Aria2Gid))
            {
                try
                {
                    var existing = await _aria2.TellStatusAsync(task.Aria2Gid, ct);
                    if (existing.Status == "paused")
                        await _aria2.UnpauseAsync(task.Aria2Gid, ct);
                    gid = task.Aria2Gid;
                    ApplyStatus(task, existing);
                    return await PollAsync(task, gid, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // 守护进程/状态库丢了：不要用旧文件长度当续传依据，宁可从头覆盖。
                    staleGid = true;
                    task.Aria2Gid = "";
                }
            }

            var (uris, probeUrl) = await BuildUrisAsync(task, ct);

            if (!task.IsPrepared || string.IsNullOrWhiteSpace(task.SavePath))
            {
                try
                {
                    await _probeEngine.PrepareAsync(task, ct, probeUrl);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // 首选镜像可能挂了，退回原始链接再探一次
                    await _probeEngine.PrepareAsync(task, ct, task.Url);
                }
            }

            if (string.IsNullOrWhiteSpace(task.SavePath))
                throw new IOException("无法确定保存路径");

            var dir = Path.GetDirectoryName(task.SavePath);
            if (string.IsNullOrWhiteSpace(dir)) dir = _settings.DownloadDir;
            Directory.CreateDirectory(dir);

            var outName = Path.GetFileName(task.SavePath);
            if (string.IsNullOrWhiteSpace(outName)) throw new IOException("无法确定文件名");

            // 从内置引擎切过来时，清掉 .galedl.part/.galedl.meta，避免留下孤儿文件。
            if (string.IsNullOrWhiteSpace(task.Aria2Gid))
                DownloadEngine.CleanupTemp(task);

            int connections = Math.Clamp(_settings.ThreadsPerTask, 1, 64);
            // 只有目标文件不存在时才允许 continue=true。
            // aria2 会把文件预分配到完整长度，若状态库丢失，按文件长度续传会把空洞当数据。
            bool resume = !staleGid && !File.Exists(task.SavePath);
            task.State = DownloadState.Downloading;
            task.Error = "";
            task.ConnectionCount = connections;
            ResetDisplaySegment(task);
            task.Aria2Gid = "";

            gid = await _aria2.AddUriAsync(uris, dir, outName, connections, ct, resume);
            task.Aria2Gid = gid;
            return await PollAsync(task, gid, ct);
        }
        catch (OperationCanceledException)
        {
            task.State = DownloadState.Paused;
            _probeEngine.SaveMeta(task);
            return true;
        }
        catch (Exception ex)
        {
            task.Error = Friendly(ex);
            task.State = DownloadState.Failed;
            task.Aria2Gid = "";
            if (!string.IsNullOrWhiteSpace(gid))
            {
                try { await _aria2.RemoveAsync(gid, CancellationToken.None); } catch { }
            }
            return true;
        }
    }

    private async Task<(List<string> Uris, string ProbeUrl)> BuildUrisAsync(DownloadTask task, CancellationToken ct)
    {
        if (_settings.GithubAcceleration && MirrorService.IsGithubUrl(task.Url))
        {
            string? best = null;
            try
            {
                best = await MirrorService.PickFastestAsync(task.Url, _settings.Mirrors, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            var uris = MirrorService.BuildCandidates(task.Url, _settings.Mirrors, best);
            return (uris, uris.FirstOrDefault() ?? task.Url);
        }

        var single = string.IsNullOrWhiteSpace(task.EffectiveUrl) ? task.Url : task.EffectiveUrl;
        return (new List<string> { single }, single);
    }

    private async Task<bool> PollAsync(DownloadTask task, string gid, CancellationToken ct)
    {
        int lastConnections = Math.Max(1, task.ConnectionCount);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                Aria2Status status;
                try
                {
                    status = await _aria2.TellStatusAsync(gid, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Aria2Exception ex) when (IsGidNotFound(ex))
                {
                    task.Aria2Gid = "";
                    throw new IOException("aria2 任务已丢失，请重试");
                }
                catch (Exception ex)
                {
                    task.Error = "aria2 引擎异常：" + ex.Message;
                    task.State = DownloadState.Failed;
                    return true;
                }

                ApplyStatus(task, status);
                if (status.ConnectionCount > 0) lastConnections = status.ConnectionCount;

                if (status.Status == "complete")
                {
                    Complete(task, status);
                    await _aria2.RemoveResultAsync(gid, CancellationToken.None);
                    return true;
                }

                if (status.Status == "error")
                {
                    task.Error = string.IsNullOrWhiteSpace(status.ErrorMessage)
                        ? $"aria2 下载失败（错误码 {status.ErrorCode}）"
                        : status.ErrorMessage;
                    task.State = DownloadState.Failed;
                    task.Aria2Gid = "";
                    await _aria2.RemoveResultAsync(gid, CancellationToken.None);
                    return true;
                }

                if (status.Status == "removed")
                {
                    task.State = DownloadState.Paused;
                    return true;
                }

                if (status.ConnectionCount <= 0)
                    task.ConnectionCount = lastConnections;

                await Task.Delay(500, ct);
            }
        }
        catch (OperationCanceledException)
        {
            if (task.Removed)
            {
                try { await _aria2.RemoveAsync(gid, CancellationToken.None); } catch { }
                await _aria2.RemoveResultAsync(gid, CancellationToken.None);
                DownloadEngine.CleanupTemp(task);
            }
            else
            {
                try { await _aria2.PauseAsync(gid, CancellationToken.None); } catch { }
                task.State = DownloadState.Paused;
                _probeEngine.SaveMeta(task);
            }
            return true;
        }
    }

    private static void ApplyStatus(DownloadTask task, Aria2Status status)
    {
        long total = status.TotalBytes;
        if (total > 0) task.TotalBytes = total;

        if (task.Segments.Count != 1)
            task.Segments = new List<SegmentInfo>();

        var seg = task.Segments[0];
        seg.Start = 0;
        if (task.TotalBytes > 0) seg.End = task.TotalBytes - 1;
        else if (seg.End < -1) seg.End = -1;

        long completed = status.CompletedBytes;
        seg.Position = task.TotalBytes > 0
            ? Math.Clamp(completed, 0, task.TotalBytes)
            : Math.Max(0, completed);

        if (status.ConnectionCount > 0)
            task.ConnectionCount = status.ConnectionCount;

        task.State = status.Status switch
        {
            "active" => DownloadState.Downloading,
            "waiting" => DownloadState.Queued,
            "paused" => DownloadState.Paused,
            "error" => DownloadState.Failed,
            "complete" => DownloadState.Completed,
            "removed" => DownloadState.Paused,
            _ => task.State
        };
    }

    private static void Complete(DownloadTask task, Aria2Status status)
    {
        ApplyStatus(task, status);

        var file = status.Files.FirstOrDefault(f => !string.Equals(f.Selected, "false", StringComparison.OrdinalIgnoreCase))
                   ?? status.Files.FirstOrDefault();
        if (file != null && !string.IsNullOrWhiteSpace(file.Path) && File.Exists(file.Path))
        {
            task.SavePath = file.Path;
            task.FileName = Path.GetFileName(file.Path);
        }

        if (task.TotalBytes <= 0) task.TotalBytes = status.CompletedBytes;
        if (task.Segments.Count == 0) task.Segments.Add(new SegmentInfo());
        var seg = task.Segments[0];
        seg.Start = 0;
        seg.End = task.TotalBytes > 0 ? task.TotalBytes - 1 : -1;
        seg.Position = task.TotalBytes;

        task.ConnectionCount = 0;
        task.Aria2Gid = "";
        task.State = DownloadState.Completed;
        task.Error = "";
        try { if (File.Exists(task.MetaPath)) File.Delete(task.MetaPath); } catch { }
    }

    private static void ResetDisplaySegment(DownloadTask task)
    {
        task.Segments = new List<SegmentInfo>
        {
            new()
            {
                Start = 0,
                End = task.TotalBytes > 0 ? task.TotalBytes - 1 : -1,
                Position = 0
            }
        };
    }

    private static bool IsGidNotFound(Aria2Exception ex)
        => ex.Code == 1 && ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase);

    private static string Friendly(Exception ex)
    {
        if (ex is Aria2Exception aria) return "aria2：" + aria.Message;
        if (ex is HttpRequestException http && !string.IsNullOrWhiteSpace(http.Message)) return http.Message;
        if (ex is IOException io && !string.IsNullOrWhiteSpace(io.Message)) return io.Message;
        return string.IsNullOrWhiteSpace(ex.Message) ? "未知错误" : ex.Message;
    }
}
