using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net.Mail;
using System.Text.RegularExpressions;

namespace PlatformTools.App.Models;

public sealed record PublishedServiceDefinition
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public bool DeletionPending { get; init; }
    public string Protocol { get; init; } = "http";
    public string LocalAddress { get; init; } = "http://localhost:8080";
    public string LocalServiceKind { get; init; } = "existing";
    public Guid? LocalServiceId { get; init; }
    public string SharedDirectory { get; init; } = "";
    public bool AllowFileUploads { get; init; }
    public int MaxUploadMiB { get; init; } = 50;
    public string CertificatePath { get; init; } = "";
    public string PrivateKeyPath { get; init; } = "";
    public bool HasBuiltInService => LocalServiceKind is "http" or "https" or "test-page" or "files";
    public bool IsQuick { get; init; } = true;
    public string TunnelName { get; init; } = "";
    public string Hostname { get; init; } = "";
    public int SuggestedPort { get; init; } = 8080;
    public string? ClientPreset { get; init; }
    public bool ProtectedAccess { get; init; }
    public bool AutoStart { get; init; }
    public string AccountId { get; init; } = "";
    public string[] AllowedEmails { get; init; } = [];

    public LocalServiceDefinition? ToLocalServiceDefinition()
    {
        if (!HasBuiltInService) return null;
        var kind = LocalServiceKind is "test-page" or "files" ? "http" : LocalServiceKind;
        return new LocalServiceDefinition
        {
            Id = LocalServiceId is { } id && id != Guid.Empty ? id : Id,
            Name = Name,
            Kind = kind,
            ListenAddress = LocalAddress,
            DocumentRoot = LocalServiceKind == "test-page" ? "" : SharedDirectory,
            CertificatePath = kind == "https" ? CertificatePath : "",
            PrivateKeyPath = kind == "https" ? PrivateKeyPath : ""
        };
    }

    public PublishedServiceDefinition NormalizeAndValidate(IEnumerable<PublishedServiceDefinition> others)
    {
        // Migrate local preview builds without dropping saved services or touching their files.
        if (LocalServiceKind is "test-page" or "files")
            return (this with { LocalServiceKind = "http", SharedDirectory = LocalServiceKind == "files" ? SharedDirectory : "",
                AllowFileUploads = false, MaxUploadMiB = 50 }).NormalizeAndValidate(others);
        var normalized = this with
        {
            Name = (Name ?? "").Trim(),
            Hostname = (Hostname ?? "").Trim().TrimEnd('.').ToLowerInvariant(),
            TunnelName = (TunnelName ?? "").Trim(),
            LocalAddress = ServiceAddress.Normalize(LocalAddress, Protocol) ?? "",
            AccountId = (AccountId ?? "").Trim(),
            AllowedEmails = (AllowedEmails ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
        if (Id == Guid.Empty) throw new ArgumentException("服务 ID 无效。");
        if (normalized.Name.Length is < 1 or > 100) throw new ArgumentException("服务名称需要 1–100 个字符。");
        if (ServiceProtocols.Find(Protocol) is null || normalized.LocalAddress.Length == 0)
            throw new ArgumentException("请输入有效的协议和本地服务地址。");
        if (LocalServiceKind is not ("existing" or "http" or "https"))
            throw new ArgumentException("本地服务类型无效 / Invalid local service type.");
        if (HasBuiltInService)
        {
            var address = new Uri(normalized.LocalAddress);
            if (Protocol != LocalServiceKind || address.Scheme != LocalServiceKind || address.Host != "127.0.0.1" ||
                address.Port < 1 || address.AbsolutePath != "/" || address.Query.Length > 0 || address.Fragment.Length > 0 || address.UserInfo.Length > 0)
                throw new ArgumentException("内置服务必须使用与类型一致的回环地址 / Built-in services require a matching loopback address.");
            if (!string.IsNullOrWhiteSpace(SharedDirectory))
            {
                if (!Path.IsPathFullyQualified(SharedDirectory))
                    throw new ArgumentException("请选择本地网站目录 / Select a local document root.");
                // Do not require a mounted/existing folder when loading saved definitions.
                normalized = normalized with { SharedDirectory = Path.GetFullPath(SharedDirectory) };
            }
            else normalized = normalized with { SharedDirectory = "" };
            if (LocalServiceKind == "https")
            {
                if (!Path.IsPathFullyQualified(CertificatePath ?? "") || !Path.IsPathFullyQualified(PrivateKeyPath ?? ""))
                    throw new ArgumentException("HTTPS 需要 PEM 证书和私钥的绝对路径 / HTTPS requires absolute PEM certificate and private key paths.");
                normalized = normalized with { CertificatePath = Path.GetFullPath(CertificatePath!), PrivateKeyPath = Path.GetFullPath(PrivateKeyPath!) };
                if (normalized.SharedDirectory.Length > 0 && (IsWithin(normalized.SharedDirectory, normalized.CertificatePath) || IsWithin(normalized.SharedDirectory, normalized.PrivateKeyPath)))
                    throw new ArgumentException("证书和私钥必须放在网站目录之外 / Keep certificates and private keys outside the document root.");
            }
        }
        if (!HasBuiltInService) normalized = normalized with { SharedDirectory = "" };
        normalized = normalized with { AllowFileUploads = false, MaxUploadMiB = 50 };
        if (LocalServiceKind != "https") normalized = normalized with { CertificatePath = "", PrivateKeyPath = "" };
        if (!string.IsNullOrEmpty(ClientPreset) && (Protocol != "tcp" || ServiceProtocols.FindPreset(ClientPreset) is null))
            throw new ArgumentException("TCP 预设无效 / Invalid TCP preset.");
        if (SuggestedPort is < 1 or > 65535) throw new ArgumentException("连接端口需要在 1–65535 之间。");
        if (IsQuick)
        {
            if (Protocol is not ("http" or "https")) throw new ArgumentException("临时地址仅支持 HTTP / HTTPS。");
            normalized = normalized with { Hostname = "", TunnelName = "", ProtectedAccess = false, AccountId = "", AllowedEmails = [] };
        }
        else
        {
            if (Uri.CheckHostName(normalized.Hostname) != UriHostNameType.Dns || !normalized.Hostname.Contains('.'))
                throw new ArgumentException("请输入完整公网域名，例如 api.example.com。");
            if (!Regex.IsMatch(normalized.TunnelName, @"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,99}$"))
                throw new ArgumentException("隧道名称仅支持字母、数字、下划线和短横线。");
            if (others.Any(x => x.Id != Id && !x.IsQuick && string.Equals(x.Hostname.TrimEnd('.'), normalized.Hostname, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("这个公网域名已分配给其他服务。");
            if (others.Any(x => x.Id != Id && !x.IsQuick && string.Equals(x.TunnelName, normalized.TunnelName, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("每个服务需要独立的隧道名称，该名称已被使用。");
            if (ProtectedAccess && (normalized.AllowedEmails.Length == 0 || normalized.AllowedEmails.Any(e => !MailAddress.TryCreate(e, out _))))
                throw new ArgumentException("身份保护需要至少一个有效邮箱。");
        }
        return normalized;
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
