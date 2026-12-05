using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GaleDL.Services;

/// <summary>某个旧版本到新版本的二进制补丁描述。</summary>
public sealed class AppPatchInfo
{
    public string FromVersion { get; init; } = "";
    public string Url { get; init; } = "";
    public List<string> Urls { get; init; } = new();
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public string SourceSha256 { get; init; } = "";
    public string TargetSha256 { get; init; } = "";
    public long TargetSize { get; init; }

    public string Label => string.IsNullOrWhiteSpace(FromVersion)
        ? "补丁包"
        : $"补丁包（{FromVersion} → 新版）";

    public IEnumerable<string> AllUrls()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Url) && seen.Add(Url)) yield return Url;
        foreach (var url in Urls)
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(url)) yield return url;
    }

    public bool IsUsable => Size > 0 && TargetSize > 0 &&
        Sha256.Length == 64 && SourceSha256.Length == 64 && TargetSha256.Length == 64 &&
        AllUrls().Any(x => Uri.TryCreate(x, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps);
}

/// <summary>
/// ksupatch：bsdiff 控制块 + diff/extra 数据，各自 gzip 压缩。
/// 打补丁前校验源文件 SHA-256，打完校验目标 SHA-256，避免把补丁应用到错误版本。
/// </summary>
public static class AppPatchService
{
    private const string Magic = "KSUP2\u0000\u0000\u0000";
    private const int MaxHeaderBytes = 8 * 1024 * 1024;

    public static void Apply(
        string patchPath,
        string sourceExePath,
        string outputPath,
        AppPatchInfo patch,
        CancellationToken ct = default)
    {
        if (!patch.IsUsable) throw new InvalidOperationException("补丁信息不完整");
        if (!File.Exists(patchPath)) throw new FileNotFoundException("补丁文件不存在", patchPath);
        if (!File.Exists(sourceExePath)) throw new FileNotFoundException("当前程序文件不存在", sourceExePath);

        var sourceHash = ComputeSha256(sourceExePath);
        if (!string.Equals(sourceHash, patch.SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new PatchMismatchException("当前程序版本与补丁不匹配");

        byte[] compressedControl;
        byte[] compressedDiff;
        byte[] compressedExtra;
        PatchHeader header;

        using (var patchStream = File.OpenRead(patchPath))
        {
            Span<byte> magic = stackalloc byte[8];
            patchStream.ReadExactly(magic);
            if (!magic.SequenceEqual(Encoding.ASCII.GetBytes(Magic)))
                throw new InvalidDataException("不是有效的 ksu 补丁文件");

            Span<byte> lengthBytes = stackalloc byte[4];
            patchStream.ReadExactly(lengthBytes);
            var headerLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
            if (headerLength <= 0 || headerLength > MaxHeaderBytes)
                throw new InvalidDataException("补丁头长度不正确");

            var headerBytes = new byte[headerLength];
            patchStream.ReadExactly(headerBytes);
            header = JsonSerializer.Deserialize<PatchHeader>(headerBytes, JsonOptions)
                ?? throw new InvalidDataException("补丁头无法解析");
            ValidateHeader(header, patch);

            compressedControl = new byte[header.ControlLength];
            compressedDiff = new byte[header.DiffLength];
            compressedExtra = new byte[header.ExtraLength];
            patchStream.ReadExactly(compressedControl);
            patchStream.ReadExactly(compressedDiff);
            patchStream.ReadExactly(compressedExtra);
        }

        var control = Decompress(compressedControl);
        var temp = outputPath + ".tmp";
        try
        {
            using (var diff = new GZipStream(new MemoryStream(compressedDiff, false), CompressionMode.Decompress))
            using (var extra = new GZipStream(new MemoryStream(compressedExtra, false), CompressionMode.Decompress))
            using (var source = File.OpenRead(sourceExePath))
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                ApplyBsdiff(source, output, diff, extra, control, header.TargetSize, ct);
            }

            var actual = ComputeSha256(temp);
            if (!string.Equals(actual, patch.TargetSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("补丁应用后校验失败");

            File.Move(temp, outputPath, true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static void ValidateHeader(PatchHeader header, AppPatchInfo patch)
    {
        if (!string.Equals(header.Format, "kspatch", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(header.Algorithm, "bsdiff-gzip", StringComparison.OrdinalIgnoreCase) ||
            header.TargetSize != patch.TargetSize ||
            header.ControlLength <= 0 || header.DiffLength <= 0 || header.ExtraLength < 0 ||
            !string.Equals(header.SourceSha256, patch.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(header.TargetSha256, patch.TargetSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("补丁头与更新清单不一致");
    }

    private static void ApplyBsdiff(
        Stream source,
        Stream output,
        Stream diff,
        Stream extra,
        byte[] control,
        long targetSize,
        CancellationToken ct)
    {
        if (control.Length % 24 != 0) throw new InvalidDataException("补丁控制块长度不正确");
        if (targetSize <= 0) throw new InvalidDataException("补丁目标大小不正确");

        long oldPos = 0;
        long newPos = 0;
        var controlPos = 0;
        var oldBuffer = new byte[81920];
        var diffBuffer = new byte[81920];
        var extraBuffer = new byte[81920];

        while (newPos < targetSize)
        {
            ct.ThrowIfCancellationRequested();
            if (controlPos + 24 > control.Length) throw new InvalidDataException("补丁控制块提前结束");

            var x = ReadBsdiffInt64(control.AsSpan(controlPos, 8));
            var y = ReadBsdiffInt64(control.AsSpan(controlPos + 8, 8));
            var z = ReadBsdiffInt64(control.AsSpan(controlPos + 16, 8));
            controlPos += 24;

            if (x < 0 || y < 0 || x > targetSize || y > targetSize ||
                newPos + x + y > targetSize || oldPos < 0)
                throw new InvalidDataException("补丁控制块包含无效长度");

            // 1) diff 段：old + diff，按字节模 256
            var remaining = x;
            while (remaining > 0)
            {
                var take = (int)Math.Min(oldBuffer.Length, remaining);
                ReadAtMost(source, oldPos, oldBuffer, take);
                diff.ReadExactly(diffBuffer, 0, take);
                for (var i = 0; i < take; i++)
                    oldBuffer[i] = unchecked((byte)(oldBuffer[i] + diffBuffer[i]));
                output.Write(oldBuffer, 0, take);
                oldPos += take;
                newPos += take;
                remaining -= take;
            }

            // 2) extra 段：直接追加新内容
            remaining = y;
            while (remaining > 0)
            {
                var take = (int)Math.Min(extraBuffer.Length, remaining);
                extra.ReadExactly(extraBuffer, 0, take);
                output.Write(extraBuffer, 0, take);
                newPos += take;
                remaining -= take;
            }

            // 3) 跳过多余的 old 内容
            oldPos += z;
        }
    }

    /// <summary>bsdiff 的 int64 是符号位 + 绝对值，不是二进制补码。</summary>
    private static long ReadBsdiffInt64(ReadOnlySpan<byte> bytes)
    {
        var raw = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        var magnitude = (long)(raw & 0x7FFF_FFFF_FFFF_FFFFUL);
        return (raw & 0x8000_0000_0000_0000UL) != 0 ? -magnitude : magnitude;
    }

    private static void ReadAtMost(Stream source, long position, byte[] buffer, int length)
    {
        Array.Clear(buffer, 0, length);
        if (position < 0 || position >= source.Length) return;
        source.Seek(position, SeekOrigin.Begin);
        var read = 0;
        while (read < length)
        {
            var n = source.Read(buffer, read, length - read);
            if (n <= 0) break;
            read += n;
        }
    }

    private static byte[] Decompress(byte[] compressed)
    {
        using var input = new MemoryStream(compressed, false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed class PatchHeader
    {
        [JsonPropertyName("format")] public string Format { get; set; } = "";
        [JsonPropertyName("algorithm")] public string Algorithm { get; set; } = "";
        [JsonPropertyName("source_sha256")] public string SourceSha256 { get; set; } = "";
        [JsonPropertyName("target_sha256")] public string TargetSha256 { get; set; } = "";
        [JsonPropertyName("target_size")] public long TargetSize { get; set; }
        [JsonPropertyName("control_length")] public int ControlLength { get; set; }
        [JsonPropertyName("diff_length")] public int DiffLength { get; set; }
        [JsonPropertyName("extra_length")] public int ExtraLength { get; set; }
    }
}

public sealed class PatchMismatchException : Exception
{
    public PatchMismatchException(string message) : base(message) { }
}
