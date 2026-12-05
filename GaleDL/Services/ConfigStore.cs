using System.IO;
using System.Text.Json;
using GaleDL.Models;

namespace GaleDL.Services;

public static class ConfigStore
{
    public static readonly string ExeDir = AppContext.BaseDirectory;

    /// <summary>便携模式：exe 同目录放 portable.mode 文件，数据全部写在程序目录，不碰注册表和用户目录。</summary>
    public static readonly bool IsPortable = File.Exists(Path.Combine(ExeDir, "portable.mode"));

    public static readonly string DataDir = ResolveDataDir();

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static string ResolveDataDir()
    {
        if (IsPortable) return Path.Combine(ExeDir, "data");

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var current = Path.Combine(local, "ksu");
        var legacy = Path.Combine(local, "GaleDL");

        // 从旧名字升级时把设置、任务和 aria2 状态迁移过来；失败也不影响启动。
        var staging = current + ".migrating";
        try
        {
            if (!Directory.Exists(current) && Directory.Exists(legacy))
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                CopyDirectory(legacy, staging);
                Directory.Move(staging, current);
                try { Directory.Delete(legacy, true); } catch { }
            }
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
        return current;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), false);
    }

    public static string DefaultDownloadDir()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ksu");

    public static AppSettings LoadSettings()
    {
        try
        {
            var path = Path.Combine(DataDir, "settings.json");
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOpts);
                if (s != null)
                {
                    if (string.IsNullOrWhiteSpace(s.DownloadDir)) s.DownloadDir = DefaultDownloadDir();
                    if (s.Mirrors == null || s.Mirrors.Count == 0) s.Mirrors = new AppSettings().Mirrors;
                    // 1.0 的默认值是 8 线程；升级后自动提到 16 连接，用户手选的其他值保持不变
                    if (s.ConfigVersion < 2)
                    {
                        if (s.ThreadsPerTask == 8) s.ThreadsPerTask = 16;
                        s.ConfigVersion = 2;
                        SaveSettings(s);
                    }
                    s.ThreadsPerTask = Math.Clamp(s.ThreadsPerTask, 1, 64);
                    s.MaxConcurrentTasks = Math.Clamp(s.MaxConcurrentTasks, 1, 8);
                    return s;
                }
            }
        }
        catch { }
        return new AppSettings { DownloadDir = DefaultDownloadDir(), ConfigVersion = 2 };
    }

    public static void SaveSettings(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            AtomicWrite(Path.Combine(DataDir, "settings.json"), JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch { }
    }

    public static void SaveTasks(IEnumerable<DownloadTask> tasks)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var records = tasks.Select(t => new TaskRecord
            {
                Id = t.Id,
                Url = t.Url,
                FileName = t.FileName,
                SavePath = t.SavePath,
                TotalBytes = t.TotalBytes,
                SupportsRange = t.SupportsRange,
                State = t.State.ToString(),
                Segments = t.Segments,
                CreatedAt = t.CreatedAt,
                Aria2Gid = t.Aria2Gid
            }).ToList();
            AtomicWrite(Path.Combine(DataDir, "tasks.json"), JsonSerializer.Serialize(records, JsonOpts));
        }
        catch { }
    }

    public static List<DownloadTask> LoadTasks()
    {
        var result = new List<DownloadTask>();
        try
        {
            var path = Path.Combine(DataDir, "tasks.json");
            if (!File.Exists(path)) return result;
            var records = JsonSerializer.Deserialize<List<TaskRecord>>(File.ReadAllText(path), JsonOpts);
            if (records == null) return result;

            foreach (var r in records)
            {
                if (string.IsNullOrWhiteSpace(r.SavePath)) continue;
                bool completed = r.State == nameof(DownloadState.Completed);
                if (completed && !File.Exists(r.SavePath)) continue;

                var task = new DownloadTask
                {
                    Id = string.IsNullOrEmpty(r.Id) ? Guid.NewGuid().ToString("N") : r.Id,
                    Url = r.Url,
                    FileName = string.IsNullOrEmpty(r.FileName) ? "未命名文件" : r.FileName,
                    SavePath = r.SavePath,
                    TotalBytes = r.TotalBytes,
                    SupportsRange = r.SupportsRange,
                    Segments = r.Segments ?? new List<SegmentInfo>(),
                    CreatedAt = r.CreatedAt == default ? DateTime.Now : r.CreatedAt,
                    Aria2Gid = r.Aria2Gid,
                    State = completed ? DownloadState.Completed : DownloadState.Paused,
                    IsPrepared = false
                };
                result.Add(task);
            }
        }
        catch { }
        return result.OrderByDescending(t => t.CreatedAt).ToList();
    }

    private static void AtomicWrite(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, true);
    }
}
