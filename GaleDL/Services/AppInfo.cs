using System.Reflection;

namespace GaleDL.Services;

/// <summary>用户可见的产品信息，统一从这里取，避免版本号和名称散落。</summary>
public static class AppInfo
{
    public const string Name = "ksu";
    public const string Tagline = "多线程下载 · GitHub 加速";

    public const string DefaultUpdateFeedUrl =
        "https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json";

    public static readonly string[] DefaultUpdateFeedUrls =
    {
        "https://github.com/yunhuaix/ksu/releases/latest/download/latest.json",
        "https://gh-proxy.com/https://github.com/yunhuaix/ksu/releases/latest/download/latest.json",
        "https://ghfast.top/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://gh-proxy.com/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://proxy.baguoyuyan.com/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://api.gitproxy.dev/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        "https://ghproxy.imciel.com/https://raw.githubusercontent.com/yunhuaix/ksu/main/latest.json",
        DefaultUpdateFeedUrl
    };

    public static string Version
    {
        get
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version == null ? "1.5.4" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public static string DisplayVersion => "v" + Version;
}
