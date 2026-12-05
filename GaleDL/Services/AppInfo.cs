using System.Reflection;

namespace GaleDL.Services;

/// <summary>用户可见的产品信息，统一从这里取，避免版本号和名称散落。</summary>
public static class AppInfo
{
    public const string Name = "ksu";
    public const string Tagline = "多线程下载 · GitHub 加速";

    public static string Version
    {
        get
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version == null ? "1.3.0" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public static string DisplayVersion => "v" + Version;
}
