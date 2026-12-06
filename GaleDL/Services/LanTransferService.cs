using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GaleDL.Services;

/// <summary>
/// 局域网互传：电脑开一个只在本机局域网可访问的小网页，手机扫描二维码后直接用浏览器上传/下载。
/// 不依赖手机安装任何 App，也不经过云端。
/// </summary>
public sealed class LanTransferService : IAsyncDisposable
{
    private const int DefaultPort = 53317;
    private const int PortAttempts = 10;
    private const long MaxUploadBytes = 50L * 1024 * 1024 * 1024;
    private const long MinFreeReserveBytes = 64L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, SharedFile> _shared = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _received = new();
    private WebApplication? _app;
    private IPAddress? _listenAddress;
    private readonly string _defaultReceivedDirectory;

    public LanTransferService(string downloadDirectory, string? receiveDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(downloadDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ksu")
            : downloadDirectory;
        _defaultReceivedDirectory = Path.Combine(root, "局域网互传");
        ReceivedDirectory = ResolveReceivedDirectory(receiveDirectory);
        EnsureReceivedDirectory();
        Token = NewToken();
    }

    public string Token { get; private set; }
    public int Port { get; private set; }
    public string BaseUrl { get; private set; } = "";
    public string ReceivedDirectory { get; private set; }
    public bool IsRunning => _app != null;
    public string Url => IsRunning && _listenAddress != null
        ? $"http://{_listenAddress}:{Port}/?t={Token}"
        : "";

    public event Action? FilesChanged;

    public IReadOnlyList<SharedFile> SharedFiles
    {
        get
        {
            lock (_gate) return _shared.Values.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }

    public IReadOnlyList<string> ReceivedFiles
    {
        get
        {
            lock (_gate) return _received.ToArray();
        }
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_app != null) return;

        Exception? last = null;
        for (var i = 0; i < PortAttempts; i++)
        {
            var port = DefaultPort + i;
            WebApplication? app = null;
            try
            {
                var listenAddress = ResolveListenAddress();
                app = BuildApp(port, listenAddress);
                await app.StartAsync(ct);
                _app = app;
                _listenAddress = listenAddress;
                Port = port;
                BaseUrl = BuildUrlForCurrentToken(port, listenAddress);
                return;
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
            {
                last = ex;
                if (app != null) await app.DisposeAsync();
            }
            catch (Exception ex) when (ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
            {
                last = ex;
                if (app != null) await app.DisposeAsync();
            }
        }

        throw new InvalidOperationException("局域网互传端口被占用，请关闭占用 53317–53326 的程序后重试。", last);
    }

    public async Task StopAsync()
    {
        var app = _app;
        _app = null;
        BaseUrl = "";
        _listenAddress = null;
        if (app == null) return;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.StopAsync(timeout.Token);
        }
        catch { }
        finally
        {
            await app.DisposeAsync();
        }
    }

    public string RotateToken()
    {
        Token = NewToken();
        if (_listenAddress != null) BaseUrl = BuildUrlForCurrentToken(Port, _listenAddress);
        return Token;
    }

    public SharedFile? AddSharedFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var info = new FileInfo(path);
        var item = new SharedFile(Guid.NewGuid().ToString("N"), info.FullName);
        lock (_gate) _shared[item.Id] = item;
        FilesChanged?.Invoke();
        return item;
    }

    public void RemoveSharedFile(string id)
    {
        lock (_gate) _shared.Remove(id);
        FilesChanged?.Invoke();
    }

    public void ClearReceived()
    {
        lock (_gate) _received.Clear();
        FilesChanged?.Invoke();
    }

    /// <summary>
    /// 切换接收目录。传 null/空串恢复为默认目录；切换只影响后续保存位置，不会重启监听或刷新二维码。
    /// </summary>
    public string SetReceivedDirectory(string? receiveDirectory)
    {
        var next = ResolveReceivedDirectory(receiveDirectory);
        if (string.Equals(next, ReceivedDirectory, StringComparison.OrdinalIgnoreCase))
            return ReceivedDirectory;

        Directory.CreateDirectory(next);
        lock (_gate)
        {
            ReceivedDirectory = next;
            _received.Clear();
            try
            {
                foreach (var file in Directory.EnumerateFiles(next)
                             .OrderByDescending(File.GetLastWriteTimeUtc))
                    _received.Add(file);
            }
            catch { }
        }
        FilesChanged?.Invoke();
        return next;
    }

    private void EnsureReceivedDirectory()
    {
        try
        {
            Directory.CreateDirectory(ReceivedDirectory);
        }
        catch
        {
            // 自定义目录失效（U 盘拔出、权限被改）时回退默认目录，避免互传窗口打不开。
            ReceivedDirectory = _defaultReceivedDirectory;
            Directory.CreateDirectory(ReceivedDirectory);
        }

        lock (_gate)
        {
            _received.Clear();
            try
            {
                foreach (var file in Directory.EnumerateFiles(ReceivedDirectory)
                             .OrderByDescending(File.GetLastWriteTimeUtc))
                    _received.Add(file);
            }
            catch { }
        }
    }

    private string ResolveReceivedDirectory(string? receiveDirectory)
    {
        if (string.IsNullOrWhiteSpace(receiveDirectory)) return _defaultReceivedDirectory;
        try
        {
            return Path.GetFullPath(receiveDirectory.Trim());
        }
        catch
        {
            return _defaultReceivedDirectory;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private WebApplication BuildApp(int port, IPAddress listenAddress)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.Logging.ClearProviders();
        builder.Services.Configure<FormOptions>(o =>
        {
            o.MultipartBodyLengthLimit = MaxUploadBytes;
            o.ValueLengthLimit = 1024 * 1024;
            o.MultipartHeadersLengthLimit = 64 * 1024;
        });
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = MaxUploadBytes;
            // 只绑定选中的私网地址；没有私网地址时退回 loopback，绝不监听 AnyIP。
            o.Listen(listenAddress, port);
        });

        var app = builder.Build();

        app.Use(async (ctx, next) =>
        {
            if (!IsAllowedRemote(ctx.Connection.RemoteIpAddress))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("仅允许当前局域网访问", ctx.RequestAborted);
                return;
            }
            await next();
        });

        app.MapGet("/", (HttpContext ctx) =>
        {
            if (!HasToken(ctx)) return Results.Text("链接已失效，请重新扫码。", "text/plain; charset=utf-8", statusCode: 403);
            return Results.Content(LanTransferPage.Html, "text/html; charset=utf-8");
        });

        app.MapGet("/api/state", (HttpContext ctx) =>
        {
            if (!HasToken(ctx)) return Results.Json(new { ok = false, error = "链接已失效" }, statusCode: 403);
            object[] shared;
            string[] received;
            lock (_gate)
            {
                shared = _shared.Values.Select(x => (object)new
                {
                    id = x.Id,
                    name = x.Name,
                    size = x.Size,
                    sizeText = Utils.Format.Bytes(x.Size)
                }).ToArray();
                received = _received.Select(Path.GetFileName).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray()!;
            }
            return Results.Json(new { ok = true, shared, received });
        });

        app.MapPost("/api/upload", async (HttpContext ctx) =>
        {
            if (!HasToken(ctx)) return Results.Json(new { ok = false, error = "链接已失效" }, statusCode: 403);
            if (!ctx.Request.HasFormContentType)
                return Results.Json(new { ok = false, error = "请使用文件上传表单" }, statusCode: 400);

            // Content-Length 可在读表单前先挡一次明显超出磁盘容量的请求；
            // 无 Content-Length 的 chunked 上传在解析表单后再检查实际文件总大小。
            var declaredLength = ctx.Request.ContentLength;
            if (declaredLength is long declared && declared > 0 &&
                GetAvailableFreeBytes(ReceivedDirectory) < declared + MinFreeReserveBytes)
                return Results.Json(new { ok = false, error = "磁盘可用空间不足，已拒绝上传" }, statusCode: 507);

            IFormCollection form;
            try
            {
                form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            }
            catch (Exception ex)
            {
                return Results.Json(new { ok = false, error = "读取上传内容失败：" + ex.Message }, statusCode: 400);
            }

            if (form.Files.Count == 0)
                return Results.Json(new { ok = false, error = "没有收到文件" }, statusCode: 400);

            var uploadBytes = form.Files.Sum(file => file.Length);
            if (uploadBytes > MaxUploadBytes ||
                GetAvailableFreeBytes(ReceivedDirectory) < uploadBytes + MinFreeReserveBytes)
                return Results.Json(new { ok = false, error = "磁盘可用空间不足，已拒绝上传" }, statusCode: 507);

            var saved = new List<object>();
            foreach (var file in form.Files)
            {
                if (file.Length <= 0) continue;
                var name = SafeFileName(file.FileName);
                var path = UniquePath(ReceivedDirectory, name);
                var temp = path + ".part";
                try
                {
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                     81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        await file.CopyToAsync(output, ctx.RequestAborted);
                    }
                    File.Move(temp, path);
                    lock (_gate) _received.Add(path);
                    saved.Add(new { name = Path.GetFileName(path), size = new FileInfo(path).Length });
                }
                catch
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    throw;
                }
            }

            if (saved.Count == 0)
                return Results.Json(new { ok = false, error = "文件为空" }, statusCode: 400);

            FilesChanged?.Invoke();
            return Results.Json(new { ok = true, files = saved });
        });

        app.MapGet("/download/{id}", (HttpContext ctx, string id) =>
        {
            if (!HasToken(ctx)) return Results.Text("链接已失效，请重新扫码。", "text/plain; charset=utf-8", statusCode: 403);
            SharedFile? item;
            lock (_gate) _shared.TryGetValue(id, out item);
            if (item == null || !File.Exists(item.Path)) return Results.NotFound("文件已被移除");
            return Results.File(item.Path, "application/octet-stream", item.Name, enableRangeProcessing: true);
        });

        app.MapGet("/favicon.ico", () => Results.NotFound());
        return app;
    }

    private bool HasToken(HttpContext ctx)
    {
        var supplied = ctx.Request.Query["t"].ToString();
        if (string.IsNullOrEmpty(supplied) || supplied.Length != Token.Length) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(supplied),
            Encoding.UTF8.GetBytes(Token));
    }

    private string BuildUrlForCurrentToken(int port, IPAddress address) => $"http://{address}:{port}/?t={Token}";

    private static IPAddress ResolveListenAddress()
    {
        var value = LanAddress();
        return IPAddress.TryParse(value, out var address) &&
               (IPAddress.IsLoopback(address) || IsPrivate(address))
            ? address
            : IPAddress.Loopback;
    }

    private static bool IsAllowedRemote(IPAddress? address)
    {
        if (address == null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address) || IsPrivate(address);
    }

    private static string LanAddress()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(x => x.OperationalStatus == OperationalStatus.Up &&
                            x.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            x.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .SelectMany(x => x.GetIPProperties().UnicastAddresses.Select(a => new
                {
                    Nic = x,
                    Address = a.Address,
                    HasGateway = x.GetIPProperties().GatewayAddresses.Any(g =>
                        g.Address != null && !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any))
                }))
                .Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(x.Address) &&
                            IsPrivate(x.Address) &&
                            !IsLinkLocal(x.Address) &&
                            !LooksVirtual(x.Nic.Name))
                .OrderByDescending(x => x.HasGateway)
                .ThenByDescending(x => x.Nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
                .ThenByDescending(x => x.Nic.Speed)
                .ToList();

            var address = candidates.FirstOrDefault()?.Address;
            return address?.ToString() ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    private static bool IsLinkLocal(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] == 169 && b[1] == 254;
    }

    private static bool LooksVirtual(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.ToLowerInvariant();
        return n.Contains("vethernet") || n.Contains("virtualbox") || n.Contains("vmware") ||
               n.Contains("hyper-v") || n.Contains("tailscale") || n.Contains("zerotier") ||
               n.Contains("wsl") || n.Contains("docker") || n.Contains("loopback");
    }

    private static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10 ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254);
    }

    private static string NewToken()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        Span<char> chars = stackalloc char[16];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    private static long GetAvailableFreeBytes(string directory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrWhiteSpace(root)) return long.MaxValue;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return long.MaxValue;
        }
    }

    private static string SafeFileName(string? name)
    {
        name = Path.GetFileName((name ?? "").Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)) name = "文件";
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name)) name = "文件";
        var stem = Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
        if (stem is ("CON" or "PRN" or "AUX" or "NUL") ||
            (stem.StartsWith("COM", StringComparison.Ordinal) && stem.Length == 4 && char.IsDigit(stem[3])) ||
            (stem.StartsWith("LPT", StringComparison.Ordinal) && stem.Length == 4 && char.IsDigit(stem[3])))
            name = "_" + name;
        return name;
    }

    private static string UniquePath(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        if (!File.Exists(path)) return path;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 1; i < 10000; i++)
        {
            path = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(path)) return path;
        }
        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    public sealed record SharedFile(string Id, string Path)
    {
        public string Name => System.IO.Path.GetFileName(Path);
        public long Size
        {
            get
            {
                try { return new FileInfo(Path).Length; }
                catch { return 0; }
            }
        }
    }
}
