using System;
using System.Collections.Generic;
using System.Linq;

namespace GaleDL.Services;

/// <summary>
/// 更新包的镜像池。清单里只需要保留 GitHub Release 直链，客户端按固定前缀
/// 自动展开候选镜像；已经代理过的地址不会再套第二层代理。
/// </summary>
public static class UpdateMirrorCatalog
{
    // 只保留近期实测可用的前缀；失效的镜像不要长期留在池子里。
    public static readonly IReadOnlyList<string> ProxyPrefixes = new[]
    {
        "https://ghfast.top/",
        "https://proxy.baguoyuyan.com/",
        "https://ghm.078465.xyz/",
        "https://githubproxy.cc/",
        "https://github-proxy.lixxing.top/",
        "https://api.gitproxy.dev/",
        "https://gh-proxy.com/"
    };

    /// <summary>
    /// 展开并去重。GitHub Release 直链会排在前面；代理展开失败或格式不合法时直接丢弃。
    /// </summary>
    public static IReadOnlyList<string> Expand(IEnumerable<string>? rawUrls)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? value)
        {
            if (!TryHttps(value, out var text, out var uri)) return;
            if (text.Length == 0 || uri.UserInfo.Length != 0) return;
            if (IsNestedProxy(text)) return;
            if (seen.Add(text)) result.Add(text);
        }

        void AddProxies(string direct)
        {
            foreach (var prefix in ProxyPrefixes)
            {
                var proxied = prefix + direct;
                Add(proxied);
                // 代理会缓存 404；加一个只对代理生效的查询串，碰到旧缓存时仍有机会命中。
                Add(WithCacheBust(proxied));
            }
        }

        foreach (var raw in rawUrls ?? Enumerable.Empty<string>())
        {
            if (!TryHttps(raw, out var text, out var uri)) continue;

            // 1) 清单直接给 GitHub Release：直链 + 全部前缀。
            if (IsGitHubRelease(uri))
            {
                Add(text);
                AddProxies(text);
                continue;
            }

            // 2) 清单给的是单层代理：拆出内嵌 GitHub 地址，直链优先，再补其他前缀。
            if (TryUnwrapProxy(text, out var direct))
            {
                Add(direct);
                AddProxies(direct);
                Add(text);
                continue;
            }

            // 3) 普通 HTTPS 地址（例如自建 CDN）保持原样。
            Add(text);
        }

        return result;
    }

    public static bool IsGitHubRelease(Uri uri)
        => uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
           uri.AbsolutePath.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase);

    private static bool TryUnwrapProxy(string text, out string direct)
    {
        direct = "";
        foreach (var prefix in ProxyPrefixes)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = text[prefix.Length..];
            if (!TryHttps(candidate, out var normalized, out var uri) || !IsGitHubRelease(uri)) return false;
            direct = normalized;
            return true;
        }
        return false;
    }

    private static bool IsNestedProxy(string text)
    {
        foreach (var prefix in ProxyPrefixes)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = text[prefix.Length..];
            if (ProxyPrefixes.Any(p => rest.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return true;
            // github.com/.../releases/download 是正常的单层代理，其他前缀代理地址一律视为嵌套。
            return !TryHttps(rest, out _, out var uri) || !IsGitHubRelease(uri);
        }
        return false;
    }

    private static string WithCacheBust(string value)
    {
        var separator = value.Contains('?') ? "&" : "?";
        return value + separator + "download=1";
    }

    private static bool TryHttps(string? value, out string normalized, out Uri uri)
    {
        normalized = "";
        uri = null!;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttps) return false;
        normalized = parsed.AbsoluteUri;
        uri = parsed;
        return true;
    }
}
