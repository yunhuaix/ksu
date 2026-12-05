using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using GaleDL.Models;

namespace GaleDL.Services;

public sealed class UpdateCheckResult
{
    public AnnouncementItem? Remote { get; init; }
    public bool HasUpdate { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 更新公告：内置公告从 Assets/updates.json 读取；
/// 远程地址支持简单 JSON 或 GitHub Releases API（tag_name/body/html_url）。
/// </summary>
public static class UpdateService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    static UpdateService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("ksu/" + AppInfo.Version);
    }

    public static List<AnnouncementItem> LoadLocal()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/updates.json"));
            if (resource == null) return new List<AnnouncementItem>();
            using var reader = new StreamReader(resource.Stream);
            var list = JsonSerializer.Deserialize<List<AnnouncementItem>>(reader.ReadToEnd(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return Sort(list ?? new List<AnnouncementItem>());
        }
        catch
        {
            return new List<AnnouncementItem>();
        }
    }

    public static async Task<UpdateCheckResult> CheckAsync(string? feedUrl, CancellationToken ct)
    {
        var feeds = string.IsNullOrWhiteSpace(feedUrl)
            ? AppInfo.DefaultUpdateFeedUrls
            : new[] { feedUrl.Trim() };

        var results = await Task.WhenAll(feeds.Select(feed => CheckOneAsync(feed, ct)));
        var valid = results
            .Where(x => x.Remote != null)
            .OrderByDescending(x => VersionOf(x.Remote!.Version))
            .FirstOrDefault();
        if (valid?.Remote != null)
        {
            return new UpdateCheckResult
            {
                Remote = valid.Remote,
                HasUpdate = IsNewer(valid.Remote.Version, AppInfo.Version)
            };
        }

        var error = results.Select(x => x.Error).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        return new UpdateCheckResult { Error = error ?? "公告地址返回的内容无法识别" };
    }

    private static async Task<UpdateCheckResult> CheckOneAsync(string feed, CancellationToken outerCt)
    {
        if (!Uri.TryCreate(feed, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return new UpdateCheckResult { Error = "公告地址必须是 HTTPS" };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var text = await Http.GetStringAsync(AddCacheBuster(uri), timeout.Token);
            var remote = Parse(text);
            if (remote == null) return new UpdateCheckResult { Error = "公告地址返回的内容无法识别" };
            return new UpdateCheckResult
            {
                Remote = remote,
                HasUpdate = IsNewer(remote.Version, AppInfo.Version)
            };
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            return new UpdateCheckResult { Error = "检查更新超时" };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new UpdateCheckResult { Error = ex.Message };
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

    public static List<AnnouncementItem> Merge(IReadOnlyList<AnnouncementItem> local, AnnouncementItem? remote)
    {
        var list = local.ToList();
        if (remote != null && !string.IsNullOrWhiteSpace(remote.Version))
        {
            remote.IsNew = IsNewer(remote.Version, AppInfo.Version);
            if (list.All(x => !string.Equals(x.Version, remote.Version, StringComparison.OrdinalIgnoreCase)))
                list.Insert(0, remote);
        }
        return Sort(list);
    }

    public static bool IsNewer(string candidate, string current)
    {
        static Version? Parse(string value)
        {
            var text = (value ?? "").Trim().TrimStart('v', 'V');
            if (text.Length == 0) return null;
            return Version.TryParse(text, out var v) ? v : null;
        }

        var a = Parse(candidate);
        var b = Parse(current);
        return a != null && b != null && a > b;
    }

    private static AnnouncementItem? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                if (root.GetArrayLength() == 0) return null;
                root = root[0];
            }
            if (root.ValueKind != JsonValueKind.Object) return null;

            // GitHub Releases API
            if (root.TryGetProperty("tag_name", out var tag))
            {
                var version = (tag.GetString() ?? "").Trim().TrimStart('v', 'V');
                var body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
                var title = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var url = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
                return new AnnouncementItem
                {
                    Version = version,
                    Title = string.IsNullOrWhiteSpace(title) ? "版本 " + version : title,
                    Date = root.TryGetProperty("published_at", out var p) ? (p.GetString() ?? "").Split('T')[0] : "",
                    Items = body.Split('\n')
                        .Select(x => x.Trim().TrimStart('-', '*', '•').Trim())
                        .Where(x => x.Length > 0)
                        .Take(20)
                        .ToList(),
                    Url = url
                };
            }

            var item = new AnnouncementItem
            {
                Version = (root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "").Trim().TrimStart('v', 'V'),
                Title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                Date = root.TryGetProperty("date", out var d)
                    ? d.GetString() ?? ""
                    : (root.TryGetProperty("published_at", out var pa) ? (pa.GetString() ?? "").Split('T')[0] : ""),
                Url = root.TryGetProperty("release_url", out var ru)
                    ? ru.GetString() ?? ""
                    : (root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "")
            };
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                item.Items = items.EnumerateArray()
                    .Select(x => x.GetString() ?? "")
                    .Where(x => x.Length > 0)
                    .ToList();
            }
            else if (root.TryGetProperty("notes", out var notes) && notes.ValueKind == JsonValueKind.String)
            {
                item.Items = (notes.GetString() ?? "").Split('\n')
                    .Select(x => x.Trim().TrimStart('-', '*', '•').Trim())
                    .Where(x => x.Length > 0)
                    .ToList();
            }
            if (string.IsNullOrWhiteSpace(item.Version)) return null;
            if (string.IsNullOrWhiteSpace(item.Title)) item.Title = "版本 " + item.Version;
            return item;
        }
        catch
        {
            return null;
        }
    }

    private static List<AnnouncementItem> Sort(IEnumerable<AnnouncementItem> items)
        => items.OrderByDescending(x => Version.TryParse((x.Version ?? "").Trim().TrimStart('v', 'V'), out var v) ? v : new Version(0, 0))
            .ToList();
}
