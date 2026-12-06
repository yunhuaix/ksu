using System.Reflection;

namespace GaleDL.Services;

/// <summary>用户可见的产品信息，统一从这里取，避免版本号和名称散落。</summary>
public static class AppInfo
{
    public const string Name = "ksu";
    public const string Tagline = "多线程下载 · 局域网互传";

    /// <summary>作者 GitHub 主页，设置页“前往作者主页”统一使用这个地址。</summary>
    public const string AuthorHomeUrl = "https://github.com/yunhuaix";

    public const string DefaultUpdateFeedUrl =
        "https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json";

    public static readonly string[] DefaultUpdateFeedUrls =
    {
        // GitHub raw 作为主清单；代理只负责在直连失败时补位。
        "https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://github.com/yunhuaix/ksu/releases/latest/download/latest.json",
        "https://ghfast.top/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://proxy.baguoyuyan.com/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://ghm.078465.xyz/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://github-proxy.lixxing.top/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://gh-proxy.com/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json"
    };

    public static string Version
    {
        get
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version == null ? "1.6.5" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public static string DisplayVersion => "v" + Version;
}
