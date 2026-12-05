namespace GaleDL.Utils;

public static class Format
{
    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.#} MB";
        return $"{mb / 1024.0:0.##} GB";
    }

    public static string Speed(double bytesPerSecond)
    {
        if (bytesPerSecond < 1) return "0 B/s";
        return Bytes((long)bytesPerSecond) + "/s";
    }

    public static string Eta(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 1) return "0 秒";
        if (seconds < 60) return $"{seconds:0} 秒";
        if (seconds < 3600)
        {
            int m = (int)(seconds / 60);
            int s = (int)(seconds % 60);
            return $"{m} 分 {s:00} 秒";
        }
        int h = (int)(seconds / 3600);
        int mm = (int)((seconds % 3600) / 60);
        return $"{h} 小时 {mm} 分";
    }

    public static string UrlFileName(string url)
    {
        try
        {
            var uri = new Uri(url);
            var name = Uri.UnescapeDataString(uri.AbsolutePath.Split('/').LastOrDefault() ?? "");
            return Sanitize(name);
        }
        catch
        {
            return "";
        }
    }

    public static string Sanitize(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        foreach (var c in System.IO.Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Trim().Trim('.');
        if (name.Length > 120) name = name[..120];
        return name;
    }
}
