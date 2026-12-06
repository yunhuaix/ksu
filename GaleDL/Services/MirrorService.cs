using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace GaleDL.Services;

/// <summary>
/// GitHub 加速：把 github.com 的下载链接套到公共镜像前缀上，
/// 对各候选线路做小样本吞吐实测，选实际最快的一条。仅对 GitHub 域名生效。
/// </summary>
public static class MirrorService
{
    private static readonly HttpClient Client = CreateClient();
    private static readonly ConcurrentDictionary<string, (string Url, DateTime Expire)> Cache = new();

    private const int SampleBytes = 320 * 1024;
    private const int SampleTimeoutMs = 3200;

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    public static bool IsGithubUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        return host == "github.com"
            || host == "codeload.github.com"
            || host == "github-releases.githubusercontent.com"
            || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    /// <summary>清掉某个文件/仓库的选源缓存；下载失败重试时调用。</summary>
    public static void Invalidate(string original)
    {
        if (string.IsNullOrWhiteSpace(original)) return;
        Cache.TryRemove(CacheKey(original), out _);
    }

    /// <summary>返回加速后的 URL；null 表示直连最快或无法加速。</summary>
    public static async Task<string?> PickFastestAsync(string original, IReadOnlyList<string> mirrors, CancellationToken ct)
    {
        var key = CacheKey(original);
        if (Cache.TryGetValue(key, out var cached) && cached.Expire > DateTime.UtcNow)
            return cached.Url;

        var candidates = new List<(string Label, string Url, bool Direct)>
        {
            ("直连", original, true)
        };
        foreach (var m in mirrors)
        {
            if (string.IsNullOrWhiteSpace(m)) continue;
            var prefix = m.Trim();
            if (!prefix.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (!prefix.EndsWith('/')) prefix += "/";
            candidates.Add((prefix, prefix + original, false));
        }

        if (candidates.Count == 1) return null;

        var results = await Task.WhenAll(candidates.Select(c => MeasureAsync(c, ct)));
        var best = results.Where(r => r.Ok).OrderByDescending(r => r.Score).FirstOrDefault();
        if (!best.Ok) return null;

        if (best.Direct)
        {
            Cache[key] = ("", DateTime.UtcNow.AddMinutes(30));
            return null;
        }

        // 镜像只在小样本上略快时优先直连：部分镜像小文件很快，
        // 但多连接下载会被限速，直连反而更稳（Motrix 也是默认直连）。
        var direct = results.FirstOrDefault(r => r.Direct);
        if (direct.Ok && best.Score < direct.Score * 1.35)
        {
            Cache[key] = ("", DateTime.UtcNow.AddMinutes(30));
            return null;
        }

        Cache[key] = (best.Url, DateTime.UtcNow.AddMinutes(30));
        return best.Url;
    }

    /// <summary>返回同一文件的多条候选地址，供 aria2 多源下载使用。</summary>
    public static List<string> BuildCandidates(string original, IReadOnlyList<string> mirrors, string? preferred = null)
    {
        var result = new List<string>();
        void Add(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            if (!result.Contains(url, StringComparer.OrdinalIgnoreCase)) result.Add(url);
        }

        Add(preferred);
        Add(original);
        foreach (var mirror in mirrors)
        {
            if (string.IsNullOrWhiteSpace(mirror)) continue;
            var prefix = mirror.Trim();
            if (!prefix.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (!prefix.EndsWith('/')) prefix += "/";
            Add(prefix + original);
        }
        return result;
    }

    private static async Task<(bool Ok, double Score, string Url, bool Direct)> MeasureAsync(
        (string Label, string Url, bool Direct) candidate, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long received = 0;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(SampleTimeoutMs);

            using var req = new HttpRequestMessage(HttpMethod.Get, candidate.Url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            req.Headers.Range = new RangeHeaderValue(0, SampleBytes - 1);
            using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);

            if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
                return (false, 0, candidate.Url, candidate.Direct);

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[65536];
            while (received < SampleBytes)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token);
                if (read <= 0) break;
                received += read;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 单个样本超时：按已经拿到的字节数折算速度
        }
        catch
        {
            return (false, 0, candidate.Url, candidate.Direct);
        }

        sw.Stop();
        if (received < 24 * 1024) return (false, 0, candidate.Url, candidate.Direct);

        var seconds = Math.Max(0.08, sw.Elapsed.TotalSeconds);
        return (true, received / seconds, candidate.Url, candidate.Direct);
    }

    private static string CacheKey(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (segments.Length >= 2)
                return $"gh:{segments[0]}/{segments[1]}".ToLowerInvariant();
        }
        return url;
    }
}
