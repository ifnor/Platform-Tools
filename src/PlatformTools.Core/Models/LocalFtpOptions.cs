using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PlatformTools.App.Models;

public sealed record FtpAccountOptions(
    string User,
    string Root,
    bool Writable = false,
    int UploadQuotaMiB = 0,
    int MaxConnections = 16);

// Passwords are deliberately excluded from serializable configuration.
public sealed record LocalFtpOptions(string Root, string User, int Port = 2121,
    int PassiveStart = 30000, int PassiveEnd = 30009, bool Writable = false,
    int MaxConnections = 32, int UploadQuotaMiB = 0, bool EnableFtps = false,
    string CertificatePath = "", string PrivateKeyPath = "",
    FtpAccountOptions[]? Accounts = null)
{
    public bool IsAnonymous => string.IsNullOrWhiteSpace(User);

    public LocalFtpOptions Validate()
    {
        if (string.IsNullOrWhiteSpace(Root) || !Path.IsPathFullyQualified(Root)) throw new ArgumentException("FTP 目录必须是绝对路径 / FTP root must be an absolute path.");
        var normalizedUser = (User ?? "").Trim();
        if (normalizedUser.Equals("anonymous", StringComparison.OrdinalIgnoreCase))
            normalizedUser = "";
        if (normalizedUser.Length > 0)
            ValidateUser(normalizedUser);
        if (Port is < 1024 or > 65535 || PassiveStart is < 1024 or > 65535 || PassiveEnd < PassiveStart || PassiveEnd > 65535 || PassiveEnd - PassiveStart > 99 || Port >= PassiveStart && Port <= PassiveEnd)
            throw new ArgumentException("控制/被动端口需在 1024–65535，范围最多 100 个且不能重叠 / Invalid or overlapping FTP port range.");
        if (MaxConnections is < 1 or > 256)
            throw new ArgumentException("最大连接数需在 1–256 之间 / Max connections must be between 1 and 256.");
        if (UploadQuotaMiB < 0)
            throw new ArgumentException("上传配额不能为负数 / Upload quota cannot be negative.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
        var cert = (CertificatePath ?? "").Trim();
        var key = (PrivateKeyPath ?? "").Trim();
        if (EnableFtps)
        {
            if (!Path.IsPathFullyQualified(cert) || !Path.IsPathFullyQualified(key))
                throw new ArgumentException("FTPS 需要 PEM 证书和私钥的绝对路径 / FTPS requires absolute PEM certificate and private key paths.");
            cert = Path.GetFullPath(cert);
            key = Path.GetFullPath(key);
            if (ContainsPath(root, cert) || ContainsPath(root, key))
                throw new ArgumentException("FTPS 证书和私钥必须放在共享目录之外 / Keep FTPS certificate and private key outside the shared root.");
        }
        FtpAccountOptions[]? accounts = null;
        if (Accounts is { Length: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            accounts = Accounts.Select(a =>
            {
                ValidateUser(a.User);
                if (!seen.Add(a.User)) throw new ArgumentException($"重复的 FTP 账号：{a.User} / Duplicate FTP user: {a.User}");
                if (string.IsNullOrWhiteSpace(a.Root) || !Path.IsPathFullyQualified(a.Root))
                    throw new ArgumentException("账号根目录必须是绝对路径 / Account root must be an absolute path.");
                if (a.UploadQuotaMiB < 0 || a.MaxConnections is < 1 or > 256)
                    throw new ArgumentException("账号配额或连接数限制无效 / Invalid account quota or connection limit.");
                return a with { Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a.Root)) };
            }).ToArray();
        }
        return this with { User = normalizedUser, Root = root, CertificatePath = cert, PrivateKeyPath = key, Accounts = accounts };
    }

    private static void ValidateUser(string user)
    {
        if (user.Length is < 1 or > 64 ||
            user.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new ArgumentException("FTP 用户名限 1–64 位字母、数字、点、横线（留空为匿名）/ Invalid FTP username.");
    }

    public static bool ContainsPath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static void ValidatePassword(string password)
    {
        if (password.Length is < 12 or > 256 || password.Any(char.IsControl))
            throw new ArgumentException("FTP 密码需为 12–256 个非控制字符 / FTP password must contain 12–256 non-control characters.");
    }

    public static void ValidateOptionalPassword(string? password)
    {
        if (string.IsNullOrEmpty(password)) return;
        if (password.Length > 256 || password.Any(char.IsControl))
            throw new ArgumentException("FTP 密码不能包含控制字符且不超过 256 位 / Invalid FTP password.");
    }
}
