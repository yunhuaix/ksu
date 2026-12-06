namespace GaleDL.Models;

public class AppSettings
{
    public string DownloadDir { get; set; } = "";

    /// <summary>互传接收目录；留空时使用“下载目录\局域网互传”。</summary>
    public string LanTransferDir { get; set; } = "";

    /// <summary>配置版本，用于旧配置迁移</summary>
    public int ConfigVersion { get; set; }

    /// <summary>每个任务同时使用的连接数（沿用旧字段名，兼容 1.0 配置）</summary>
    public int ThreadsPerTask { get; set; } = 16;

    /// <summary>同时进行的下载任务数</summary>
    public int MaxConcurrentTasks { get; set; } = 3;

    /// <summary>优先使用程序目录里的 aria2-next 引擎（找不到或启动失败时回退内置引擎）</summary>
    public bool UseAria2 { get; set; } = true;

    /// <summary>更新公告 JSON 地址；留空时使用内置 GitHub 更新源。支持简单 JSON 或 GitHub Releases API。</summary>
    public string UpdateFeedUrl { get; set; } = "";

    /// <summary>已读公告版本，用于主界面红点提醒</summary>
    public string LastReadAnnouncementVersion { get; set; } = "";

    /// <summary>GitHub 链接是否自动走镜像加速</summary>
    public bool GithubAcceleration { get; set; } = true;

    public List<string> Mirrors { get; set; } = new()
    {
        "https://ghfast.top/",
        "https://ghproxy.net/",
        "https://gh-proxy.com/",
        "https://ghproxy.cc/"
    };

    public bool ClipboardWatch { get; set; } = true;
    public bool NotifyOnComplete { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;

    public AppSettings Clone()
    {
        var c = (AppSettings)MemberwiseClone();
        c.Mirrors = new List<string>(Mirrors);
        return c;
    }
}

public class TaskRecord
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string FileName { get; set; } = "";
    public string SavePath { get; set; } = "";
    public long TotalBytes { get; set; }
    public bool SupportsRange { get; set; }
    public string State { get; set; } = "Paused";
    public List<SegmentInfo> Segments { get; set; } = new();
    public string Aria2Gid { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}
