using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GaleDL.Models;

namespace GaleDL.Services;

public sealed class Aria2Exception : Exception
{
    public int Code { get; }
    public Aria2Exception(int code, string message) : base(message) => Code = code;
}

public sealed class Aria2File
{
    [JsonPropertyName("index")] public string Index { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("length")] public string Length { get; set; } = "0";
    [JsonPropertyName("completedLength")] public string CompletedLength { get; set; } = "0";
    [JsonPropertyName("selected")] public string Selected { get; set; } = "true";
}

public sealed class Aria2Status
{
    [JsonPropertyName("gid")] public string Gid { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("totalLength")] public string TotalLength { get; set; } = "0";
    [JsonPropertyName("completedLength")] public string CompletedLength { get; set; } = "0";
    [JsonPropertyName("downloadSpeed")] public string DownloadSpeed { get; set; } = "0";
    [JsonPropertyName("connections")] public string Connections { get; set; } = "0";
    [JsonPropertyName("errorCode")] public string ErrorCode { get; set; } = "0";
    [JsonPropertyName("errorMessage")] public string ErrorMessage { get; set; } = "";
    [JsonPropertyName("dir")] public string Dir { get; set; } = "";
    [JsonPropertyName("files")] public List<Aria2File> Files { get; set; } = new();

    [JsonIgnore] public long TotalBytes => ParseLong(TotalLength);
    [JsonIgnore] public long CompletedBytes => ParseLong(CompletedLength);
    [JsonIgnore] public int ConnectionCount => (int)Math.Min(int.MaxValue, ParseLong(Connections));

    public static long ParseLong(string? text) => long.TryParse(text, out var value) ? value : 0;
}

/// <summary>
/// aria2-next 引擎：启动本地 JSON-RPC 守护进程，由主程序下发任务、查询进度和暂停/继续。
/// 二进制不内嵌，放在程序目录（安装版/便携版都会带）。
/// </summary>
public sealed class Aria2Service : IDisposable
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly AppSettings _settings;
    private readonly string _dataDir;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly object _sync = new();

    private Process? _process;
    private string _token = "";
    private int _port;
    private string? _binaryPath;
    private bool _disposed;
    private int _rpcId;

    public string? LastError { get; private set; }

    public string? BinaryPath => _binaryPath ??= FindBinary();
    public bool IsAvailable => !string.IsNullOrWhiteSpace(BinaryPath) && File.Exists(BinaryPath);
    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                try { return _process != null && !_process.HasExited; }
                catch { return false; }
            }
        }
    }

    public Aria2Service(AppSettings settings, string? dataDir = null)
    {
        _settings = settings;
        _dataDir = dataDir ?? Path.Combine(ConfigStore.DataDir, "aria2");

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2)
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static string? FindBinary()
    {
        var env = Environment.GetEnvironmentVariable("GALEDL_ARIA2");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return Path.GetFullPath(env);

        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "ksu-aria2c.exe"),
            Path.Combine(baseDir, "GaleDL-aria2c.exe"),
            Path.Combine(baseDir, "aria2c.exe"),
            Path.Combine(baseDir, "aria2-next.exe"),
            Path.Combine(baseDir, "Engine", "ksu-aria2c.exe"),
            Path.Combine(baseDir, "Engine", "GaleDL-aria2c.exe"),
            Path.Combine(baseDir, "Engine", "aria2c.exe"),
            Path.Combine(baseDir, "Engine", "aria2-next.exe"),
            Path.Combine(baseDir, "aria2c"),
            Path.Combine(baseDir, "Engine", "aria2c")
        };
        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (_disposed) return false;
        if (!IsAvailable) return false;

        await _startLock.WaitAsync(ct);
        try
        {
            if (IsRunning && await PingAsync(ct))
            {
                try { await ApplyOptionsCoreAsync(ct); } catch { }
                return true;
            }

            StopCore();

            for (int attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await TryStartAsync(ct)) return true;
            }
            return false;
        }
        finally
        {
            _startLock.Release();
        }
    }

    private async Task<bool> TryStartAsync(CancellationToken ct)
    {
        var port = GetFreePort();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var dir = string.IsNullOrWhiteSpace(_settings.DownloadDir)
            ? ConfigStore.DefaultDownloadDir()
            : _settings.DownloadDir;
        try { Directory.CreateDirectory(dir); } catch { }
        Directory.CreateDirectory(_dataDir);

        var logPath = Path.Combine(_dataDir, "aria2.log");
        var sessionPath = Path.Combine(_dataDir, "session.txt");
        var stateDir = Path.Combine(_dataDir, "state");
        try { File.WriteAllText(logPath, ""); } catch { }
        try
        {
            Directory.CreateDirectory(stateDir);
            if (!File.Exists(sessionPath)) File.WriteAllText(sessionPath, "");
        }
        catch { }

        int connections = Math.Clamp(_settings.ThreadsPerTask, 1, 64);
        int concurrent = Math.Clamp(_settings.MaxConcurrentTasks, 1, 8);

        var args = new List<string>
        {
            "--enable-rpc=true",
            "--rpc-listen-all=false",
            "--rpc-allow-origin-all=false",
            $"--rpc-listen-port={port}",
            $"--rpc-secret={token}",
            $"--dir={dir}",
            "--continue=true",
            $"--split={connections}",
            $"--max-connection-per-server={connections}",
            "--min-split-size=512K",
            $"--max-concurrent-downloads={concurrent}",
            "--file-allocation=none",
            "--auto-file-renaming=false",
            "--allow-overwrite=false",
            "--remote-time=true",
            "--summary-interval=0",
            "--console-log-level=warn",
            "--log-level=warn",
            $"--log={logPath}",
            $"--save-session={sessionPath}",
            "--save-session-interval=10",
            $"--input-file={sessionPath}",
            $"--state-dir={stateDir}",
            "--state-save-interval=10",
            "--auto-save-interval=5",
            "--max-tries=5",
            "--retry-wait=2",
            "--connect-timeout=15",
            "--timeout=30",
            "--disk-cache=32M",
            $"--user-agent={UserAgent}",
            $"--stop-with-process={Environment.ProcessId}"
        };

        Process? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = BinaryPath!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!process.Start()) return false;

            _ = Task.Run(async () =>
            {
                try { await process.StandardOutput.ReadToEndAsync(); } catch { }
            });
            _ = Task.Run(async () =>
            {
                try { await process.StandardError.ReadToEndAsync(); } catch { }
            });

            lock (_sync)
            {
                _process = process;
                _port = port;
                _token = token;
            }

            // 等 RPC 就绪。aria2-next 启动通常 100~300ms，慢机器给 8 秒。
            for (int i = 0; i < 80; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (process.HasExited) break;
                try
                {
                    await CallAsync<string>("aria2.getVersion", new object[] { TokenParam }, ct, 800);
                    LastError = null;
                    // 全局并发只是锦上添花，失败不影响任务启动。
                    try { await ApplyOptionsCoreAsync(ct); } catch { }
                    return true;
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                await Task.Delay(100, ct);
            }

            LastError = ReadLogTail(logPath);
            StopCore();
            return false;
        }
        catch (OperationCanceledException)
        {
            StopCore();
            throw;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StopCore();
            return false;
        }
    }

    private string TokenParam => "token:" + _token;

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        if (!IsRunning || _port == 0) return false;
        try
        {
            await CallAsync<string>("aria2.getVersion", new object[] { TokenParam }, ct, 1500);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task ApplyOptionsAsync(CancellationToken ct)
    {
        if (!IsRunning) return;
        try { await ApplyOptionsCoreAsync(ct); } catch { }
    }

    private async Task ApplyOptionsCoreAsync(CancellationToken ct)
    {
        var options = new Dictionary<string, string>
        {
            ["max-concurrent-downloads"] = Math.Clamp(_settings.MaxConcurrentTasks, 1, 8).ToString()
        };
        await CallAsync<string>("aria2.changeGlobalOption", new object[] { TokenParam, options }, ct, 3000);
    }

    public async Task<string> AddUriAsync(
        IReadOnlyList<string> uris,
        string dir,
        string outName,
        int connections,
        CancellationToken ct,
        bool resume = true)
    {
        int value = Math.Clamp(connections, 1, 64);
        var options = new Dictionary<string, string>
        {
            ["dir"] = dir,
            ["out"] = outName,
            ["split"] = value.ToString(),
            ["max-connection-per-server"] = value.ToString(),
            ["min-split-size"] = "512K",
            ["continue"] = resume ? "true" : "false",
            ["auto-file-renaming"] = "false",
            ["allow-overwrite"] = resume ? "false" : "true",
            ["remote-time"] = "true",
            ["max-tries"] = "5",
            ["retry-wait"] = "2",
            ["connect-timeout"] = "15",
            ["timeout"] = "30",
            ["file-allocation"] = "none",
            ["user-agent"] = UserAgent
        };
        return await CallAsync<string>("aria2.addUri", new object[] { TokenParam, uris, options }, ct, 10000);
    }

    public Task<Aria2Status> TellStatusAsync(string gid, CancellationToken ct)
        => CallAsync<Aria2Status>("aria2.tellStatus", new object[] { TokenParam, gid }, ct, 5000);

    public Task<string> PauseAsync(string gid, CancellationToken ct)
        => CallAsync<string>("aria2.pause", new object[] { TokenParam, gid }, ct, 3000);

    public Task<string> UnpauseAsync(string gid, CancellationToken ct)
        => CallAsync<string>("aria2.unpause", new object[] { TokenParam, gid }, ct, 3000);

    public Task<string> RemoveAsync(string gid, CancellationToken ct)
        => CallAsync<string>("aria2.remove", new object[] { TokenParam, gid }, ct, 3000);

    public async Task RemoveResultAsync(string gid, CancellationToken ct)
    {
        try { await CallAsync<string>("aria2.removeDownloadResult", new object[] { TokenParam, gid }, ct, 2000); }
        catch { }
    }

    private async Task<T> CallAsync<T>(string method, object[] parameters, CancellationToken ct, int timeoutMs)
    {
        int port;
        lock (_sync) port = _port;
        if (port == 0) throw new Aria2Exception(-1, "aria2 引擎尚未启动");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);

        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Interlocked.Increment(ref _rpcId).ToString(),
            ["method"] = method,
            ["params"] = parameters
        };
        var json = JsonSerializer.Serialize(payload);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/jsonrpc")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
        var text = await response.Content.ReadAsStringAsync(timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new Aria2Exception((int)response.StatusCode, $"aria2 RPC HTTP {(int)response.StatusCode}");

        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("error", out var error))
        {
            int code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var n) ? n : -1;
            string message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "aria2 错误" : "aria2 错误";
            throw new Aria2Exception(code, message);
        }

        if (!doc.RootElement.TryGetProperty("result", out var result))
            throw new Aria2Exception(-1, "aria2 返回结果为空");

        if (typeof(T) == typeof(string))
        {
            // aria2.getVersion 返回对象，其他 RPC 返回字符串；统一转成文本，避免把对象当字符串读。
            return (T)(object)(result.ValueKind == JsonValueKind.String
                ? result.GetString() ?? ""
                : result.GetRawText());
        }

        var value = result.Deserialize<T>(JsonOpts);
        if (value == null) throw new Aria2Exception(-1, "aria2 返回结果无法解析");
        return value;
    }

    public async Task StopAsync()
    {
        await _startLock.WaitAsync();
        try
        {
            Process? process;
            lock (_sync) process = _process;
            if (process == null) return;

            try
            {
                if (!process.HasExited)
                {
                    try
                    {
                        await CallAsync<string>("aria2.shutdown", new object[] { TokenParam }, CancellationToken.None, 1500);
                    }
                    catch { }
                    if (!process.WaitForExit(1500)) process.Kill(true);
                }
            }
            catch { }
            finally
            {
                try { process.Dispose(); } catch { }
                lock (_sync)
                {
                    _process = null;
                    _port = 0;
                    _token = "";
                }
            }
        }
        finally
        {
            _startLock.Release();
        }
    }

    private void StopCore()
    {
        Process? process;
        lock (_sync)
        {
            process = _process;
            _process = null;
            _port = 0;
            _token = "";
        }
        if (process == null) return;
        try
        {
            if (!process.HasExited) process.Kill(true);
        }
        catch { }
        try { process.Dispose(); } catch { }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string ReadLogTail(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long start = Math.Max(0, fs.Length - 1200);
            fs.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return reader.ReadToEnd().Trim();
        }
        catch { return ""; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 退出前同步发一次 aria2.shutdown，让 session/state 落盘；失败就直接杀。
        Process? process;
        int port;
        string token;
        lock (_sync)
        {
            process = _process;
            port = _port;
            token = _token;
        }

        try
        {
            if (process != null && !process.HasExited && port != 0)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = "shutdown",
                    method = "aria2.shutdown",
                    @params = new object[] { "token:" + token }
                });
                using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/jsonrpc")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                using var cts = new CancellationTokenSource(1200);
                try { using var response = _http.Send(request, HttpCompletionOption.ResponseContentRead, cts.Token); }
                catch { }
                try { process.WaitForExit(1200); } catch { }
            }
        }
        catch { }

        StopCore();
        _http.Dispose();
        _startLock.Dispose();
    }
}
