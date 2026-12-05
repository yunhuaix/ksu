using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GaleDL.Utils;

namespace GaleDL.Services;

public sealed class AppUpdateInfo
{
    public string Version { get; init; } = "";
    public string PublishedAt { get; init; } = "";
    public string Notes { get; init; } = "";
    public string Url { get; init; } = "";
    public List<string> Urls { get; init; } = new();
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";

    public IEnumerable<string> AllUrls()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Url) && seen.Add(Url)) yield return Url;
        foreach (var url in Urls)
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(url)) yield return url;
    }
}

public sealed class AppUpdateCheck
{
    public AppUpdateInfo? Info { get; init; }
    public bool HasUpdate { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 从 GitHub 仓库的 latest.json 检查完整包更新。
/// 只接受 HTTPS，下载后校验大小与 SHA-256；解压时只取白名单文件，避免 zip slip 和执行额外内容。
/// </summary>
public static class AppUpdateService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    // 下载大包不能沿用 15 秒超时，否则慢速网络会在中途被取消。
    private static readonly HttpClient DownloadHttp = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    static AppUpdateService()
    {
        var ua = "ksu-updater/" + AppInfo.Version;
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
        DownloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
    }

    public static async Task<AppUpdateCheck> CheckAsync(string? feedUrl, CancellationToken ct)
    {
        var feeds = string.IsNullOrWhiteSpace(feedUrl)
            ? AppInfo.DefaultUpdateFeedUrls
            : new[] { feedUrl.Trim() };

        Exception? lastError = null;
        foreach (var feed in feeds)
        {
            if (!Uri.TryCreate(feed, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                lastError = new InvalidOperationException("更新地址必须是 HTTPS");
                continue;
            }

            try
            {
                var text = await Http.GetStringAsync(uri, ct);
                var info = Parse(text);
                if (info == null) continue;

                return new AppUpdateCheck
                {
                    Info = info,
                    HasUpdate = UpdateService.IsNewer(info.Version, AppInfo.Version)
                };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        return new AppUpdateCheck
        {
            Error = lastError?.Message ?? "没有可用的更新源"
        };
    }

    public static async Task<string> DownloadAndStageAsync(
        AppUpdateInfo info,
        string stagingDir,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.Version)) throw new InvalidOperationException("更新清单缺少版本号");
        if (string.IsNullOrWhiteSpace(info.Sha256)) throw new InvalidOperationException("更新清单缺少 SHA-256");

        if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
        Directory.CreateDirectory(stagingDir);

        var urls = info.AllUrls()
            .Select(x => x.Trim())
            .Where(x => Uri.TryCreate(x, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (urls.Count == 0) throw new InvalidOperationException("更新清单没有可用的 HTTPS 下载地址");

        var zipPath = Path.Combine(stagingDir, "package.zip");
        Exception? lastError = null;

        foreach (var url in urls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DownloadOneAsync(url, zipPath, info.Size, progress, ct);
                lastError = null;
                break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastError = ex;
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            }
        }

        if (lastError != null)
            throw new InvalidOperationException("更新包下载失败：" + lastError.Message, lastError);

        var fileInfo = new FileInfo(zipPath);
        if (info.Size > 0 && fileInfo.Length != info.Size)
            throw new InvalidOperationException($"更新包大小不一致：{fileInfo.Length} / {info.Size}");

        var actualHash = ComputeSha256(zipPath);
        if (!string.Equals(actualHash, info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新包 SHA-256 校验失败");

        ExtractPayload(zipPath, stagingDir);
        try { File.Delete(zipPath); } catch { }
        progress?.Report(1);
        return stagingDir;
    }

    public static bool CanWriteTarget(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".ksu-write-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>启动独立 PowerShell 助手，等主进程退出后替换 exe 和 Engine，再重启。</summary>
    public static void LaunchInstaller(int processId, string stagingDir, string targetDir, string exePath)
    {
        if (!File.Exists(Path.Combine(stagingDir, "ksu.exe")))
            throw new InvalidOperationException("更新包中没有 ksu.exe");
        if (!CanWriteTarget(targetDir))
            throw new InvalidOperationException("安装目录不可写，请把 ksu 放到有写入权限的目录后重试");

        var scriptDir = Path.Combine(Path.GetTempPath(), "ksu-update");
        Directory.CreateDirectory(scriptDir);
        var script = Path.Combine(scriptDir, "apply-update.ps1");
        File.WriteAllText(script, InstallerScript, new UTF8Encoding(true));

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-AppPid");
        psi.ArgumentList.Add(processId.ToString());
        psi.ArgumentList.Add("-Source");
        psi.ArgumentList.Add(stagingDir);
        psi.ArgumentList.Add("-Target");
        psi.ArgumentList.Add(targetDir);
        psi.ArgumentList.Add("-Exe");
        psi.ArgumentList.Add(exePath);

        var process = Process.Start(psi);
        if (process == null) throw new InvalidOperationException("无法启动更新助手");
    }

    private static async Task DownloadOneAsync(
        string url,
        string destination,
        long expectedSize,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        using var response = await DownloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException("HTTP " + (int)response.StatusCode);
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new HttpRequestException("下载地址跳转到了非 HTTPS 地址");

        var total = response.Content.Headers.ContentLength ?? expectedSize;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

        var buffer = new byte[81920];
        long received = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read <= 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;
            if (total > 0) progress?.Report(Math.Clamp((double)received / total, 0, 1));
        }

        await output.FlushAsync(ct);
    }

    private static void ExtractPayload(string zipPath, string stagingDir)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ksu.exe",
            "Engine/ksu-aria2c.exe",
            "Engine/COPYING",
            "Engine/SOURCE.txt"
        };

        using var archive = ZipFile.OpenRead(zipPath);
        var hasExe = false;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!allowed.Contains(name) || entry.Length == 0) continue;

            var destination = Path.Combine(stagingDir, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, true);
            if (name.Equals("ksu.exe", StringComparison.OrdinalIgnoreCase)) hasExe = true;
        }

        if (!hasExe) throw new InvalidOperationException("更新包结构不正确：缺少 ksu.exe");
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static AppUpdateInfo? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var version = GetString(root, "version").Trim().TrimStart('v', 'V');
            if (version.Length == 0) return null;

            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
                return null;
            if (!files.TryGetProperty("win64", out var win) || win.ValueKind != JsonValueKind.Object)
                return null;

            var url = GetString(win, "url").Trim();
            var urls = new List<string>();
            if (url.Length > 0) urls.Add(url);
            foreach (var key in new[] { "urls", "mirrors" })
            {
                if (!win.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in list.EnumerateArray())
                {
                    var value = item.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) urls.Add(value.Trim());
                }
            }

            long size = 0;
            if (win.TryGetProperty("size", out var sizeEl))
            {
                if (sizeEl.ValueKind == JsonValueKind.Number) sizeEl.TryGetInt64(out size);
                else long.TryParse(sizeEl.GetString(), out size);
            }

            return new AppUpdateInfo
            {
                Version = version,
                PublishedAt = GetString(root, "published_at"),
                Notes = GetString(root, "notes"),
                Url = url,
                Urls = urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Size = size,
                Sha256 = GetString(win, "sha256").Trim()
            };
        }
        catch
        {
            return null;
        }
    }

    private static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private const string InstallerScript = """
param(
    [Parameter(Mandatory=$true)][int]$AppPid,
    [Parameter(Mandatory=$true)][string]$Source,
    [Parameter(Mandatory=$true)][string]$Target,
    [Parameter(Mandatory=$true)][string]$Exe
)
$ErrorActionPreference = 'Stop'
$log = Join-Path $env:TEMP 'ksu-update.log'
function Write-Log([string]$message) {
    Add-Content -LiteralPath $log -Value ("[" + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + "] " + $message)
}
try {
    Write-Log "waiting for process $AppPid"
    Wait-Process -Id $AppPid -Timeout 60 -ErrorAction SilentlyContinue
    if (Get-Process -Id $AppPid -ErrorAction SilentlyContinue) {
        throw "主程序在 60 秒内没有退出，已取消覆盖"
    }
    Start-Sleep -Milliseconds 800
    Write-Log "copying ksu.exe"
    Copy-Item -LiteralPath (Join-Path $Source 'ksu.exe') -Destination $Exe -Force
    $sourceEngine = Join-Path $Source 'Engine'
    $targetEngine = Join-Path $Target 'Engine'
    if (Test-Path -LiteralPath $sourceEngine) {
        New-Item -ItemType Directory -Path $targetEngine -Force | Out-Null
        Copy-Item -Path (Join-Path $sourceEngine '*') -Destination $targetEngine -Recurse -Force
    }
    Write-Log "starting new version"
    Start-Process -FilePath $Exe -WorkingDirectory $Target
    Remove-Item -LiteralPath $Source -Recurse -Force -ErrorAction SilentlyContinue
    Write-Log "done"
} catch {
    Write-Log ("ERROR: " + $_.Exception.Message)
    try { Start-Process -FilePath $Exe -WorkingDirectory $Target } catch { }
}
""";
}
