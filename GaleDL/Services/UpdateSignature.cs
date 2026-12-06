using System.Security.Cryptography;
using System.Text;

namespace GaleDL.Services;

/// <summary>
/// 更新清单签名。签名覆盖版本、主下载地址、大小、SHA-256、公告摘要和补丁表，
/// 这样即使某个公共代理返回 99.9.9 的清单，也无法伪造出能通过校验的安装包。
/// 使用 ECDSA P-256（ES256），公钥固定在客户端，私钥只留在发布机。
/// </summary>
public static class UpdateSignature
{
    // DER SubjectPublicKeyInfo 的 base64，对应 release/keys/ksu-update-private.pem 的公钥。
    private const string PublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAExb+NM8G2sObnES6BQNZiotvuvP7SaP3e5Z35yqMUhS27iqgSyukGn9G1a+lir9fmqJJEFr+88UhEVxjeasKk+A==";

    public static bool Verify(AppUpdateInfo info, string? signatureBase64)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64)) return false;

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureBase64.Trim());
        }
        catch
        {
            return false;
        }

        if (signature.Length == 0) return false;

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKeyBase64), out _);
            return ecdsa.VerifyData(
                Encoding.UTF8.GetBytes(BuildPayload(info)),
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 发布端 tools/sign_update_manifest.py 必须逐字节生成同样的内容。
    /// 不把 mirrors 列表纳入签名：镜像只负责搬运，安装包仍受主地址的 size/sha256 约束。
    /// </summary>
    public static string BuildPayload(AppUpdateInfo info)
    {
        var sb = new StringBuilder();
        sb.Append("ksu-update-v1\n");
        sb.Append("version=").Append(info.Version.Trim().TrimStart('v', 'V')).Append('\n');
        sb.Append("url=").Append(info.Url.Trim()).Append('\n');
        sb.Append("size=").Append(info.Size).Append('\n');
        sb.Append("sha256=").Append(info.Sha256.Trim().ToLowerInvariant()).Append('\n');
        sb.Append("notes_sha256=").Append(Sha256Hex(info.Notes)).Append('\n');

        var patches = info.Patches
            .OrderBy(x => x.FromVersion, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();
        sb.Append("patches=").Append(patches.Count).Append('\n');
        foreach (var patch in patches)
        {
            sb.Append("patch=")
                .Append(patch.FromVersion.Trim()).Append('|')
                .Append(patch.Url.Trim()).Append('|')
                .Append(patch.Size).Append('|')
                .Append(patch.Sha256.Trim().ToLowerInvariant()).Append('|')
                .Append(patch.SourceSha256.Trim().ToLowerInvariant()).Append('|')
                .Append(patch.TargetSha256.Trim().ToLowerInvariant()).Append('|')
                .Append(patch.TargetSize).Append('\n');
        }
        return sb.ToString();
    }

    private static string Sha256Hex(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? ""))).ToLowerInvariant();
}
