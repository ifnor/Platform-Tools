using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PlatformTools.App.Models;

/// <summary>
/// Independent local or system service definition, decoupled from Cloudflare login, domains, and tunnels.
/// </summary>
public sealed record LocalServiceDefinition
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "http";
    public string ListenAddress { get; init; } = "http://127.0.0.1:8787";
    public string DocumentRoot { get; init; } = "";
    public string CertificatePath { get; init; } = "";
    public string PrivateKeyPath { get; init; } = "";
    public LocalFtpOptions? FtpOptions { get; init; }

    public bool IsAppOwnedProcess => Kind is "http" or "https" or "ftp";
    public bool IsSystemService => Kind is "ssh" or "rdp";

    public LocalServiceDefinition NormalizeAndValidate(IEnumerable<LocalServiceDefinition> others)
    {
        var kind = (Kind ?? "").Trim().ToLowerInvariant();
        if (kind is not ("http" or "https" or "ftp" or "ssh" or "rdp"))
            throw new ArgumentException("本地服务类型无效 / Invalid local service kind.");

        var name = (Name ?? "").Trim();
        if (name.Length is < 1 or > 100)
            throw new ArgumentException("本地服务名称需要 1–100 个字符 / Local service name must be 1–100 characters.");

        var normalized = this with
        {
            Id = Id == Guid.Empty ? Guid.NewGuid() : Id,
            Name = name,
            Kind = kind,
            ListenAddress = (ListenAddress ?? "").Trim(),
            DocumentRoot = (DocumentRoot ?? "").Trim(),
            CertificatePath = (CertificatePath ?? "").Trim(),
            PrivateKeyPath = (PrivateKeyPath ?? "").Trim()
        };

        if (kind is "http" or "https")
        {
            if (!Uri.TryCreate(normalized.ListenAddress, UriKind.Absolute, out var address) ||
                address.Scheme != kind || address.Host != "127.0.0.1" ||
                address.Port < 1 || address.AbsolutePath != "/" ||
                address.Query.Length > 0 || address.Fragment.Length > 0 || address.UserInfo.Length > 0)
            {
                throw new ArgumentException("HTTP/HTTPS 本地服务必须使用与类型一致的回环地址 / Built-in HTTP/HTTPS services require a matching loopback address.");
            }
            if (!string.IsNullOrWhiteSpace(normalized.DocumentRoot))
            {
                if (!Path.IsPathFullyQualified(normalized.DocumentRoot))
                    throw new ArgumentException("请选择本地网站目录的绝对路径 / Select an absolute local document root.");
                normalized = normalized with { DocumentRoot = Path.GetFullPath(normalized.DocumentRoot) };
            }
            else
            {
                normalized = normalized with { DocumentRoot = "" };
            }
            if (kind == "https")
            {
                if (!Path.IsPathFullyQualified(normalized.CertificatePath) || !Path.IsPathFullyQualified(normalized.PrivateKeyPath))
                    throw new ArgumentException("HTTPS 需要 PEM 证书和私钥的绝对路径 / HTTPS requires absolute PEM certificate and private key paths.");
                normalized = normalized with
                {
                    CertificatePath = Path.GetFullPath(normalized.CertificatePath),
                    PrivateKeyPath = Path.GetFullPath(normalized.PrivateKeyPath)
                };
                if (normalized.DocumentRoot.Length > 0 &&
                    (IsWithin(normalized.DocumentRoot, normalized.CertificatePath) || IsWithin(normalized.DocumentRoot, normalized.PrivateKeyPath)))
                {
                    throw new ArgumentException("证书和私钥必须放在网站目录之外 / Keep certificates and private keys outside the document root.");
                }
            }
            else
            {
                normalized = normalized with { CertificatePath = "", PrivateKeyPath = "" };
            }
            normalized = normalized with { FtpOptions = null };
        }
        else if (kind == "ftp")
        {
            if (normalized.FtpOptions is null)
                throw new ArgumentException("FTP 本地服务缺少配置 / FTP local service requires options.");
            var ftp = normalized.FtpOptions.Validate();
            normalized = normalized with
            {
                FtpOptions = ftp,
                ListenAddress = $"ftp://127.0.0.1:{ftp.Port}",
                DocumentRoot = ftp.Root,
                CertificatePath = "",
                PrivateKeyPath = ""
            };
        }
        else
        {
            // System services (ssh / rdp)
            var defaultPort = kind == "ssh" ? 22 : 3389;
            var addrText = string.IsNullOrWhiteSpace(normalized.ListenAddress)
                ? $"{kind}://127.0.0.1:{defaultPort}"
                : normalized.ListenAddress;
            if (!Uri.TryCreate(addrText, UriKind.Absolute, out var address) || address.Scheme != kind || address.Port is < 1 or > 65535)
                throw new ArgumentException("系统服务监听地址无效 / Invalid system service address.");
            normalized = normalized with
            {
                ListenAddress = addrText,
                DocumentRoot = "",
                CertificatePath = "",
                PrivateKeyPath = "",
                FtpOptions = null
            };
        }

        foreach (var other in others.Where(x => x.Id != normalized.Id))
        {
            if (string.Equals(other.Name, normalized.Name, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("已存在同名本地服务 / A local service with this name already exists.");
            if (normalized.IsAppOwnedProcess && other.IsAppOwnedProcess &&
                string.Equals(other.ListenAddress, normalized.ListenAddress, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("本地监听地址已被其他本地服务占用 / Another local service already uses this listen address.");
            }
        }

        return normalized;
    }

    public PublishedServiceDefinition ToHttpServiceDefinition()
    {
        if (Kind is not ("http" or "https"))
            throw new InvalidOperationException("Only HTTP/HTTPS local services convert to built-in HTTP definitions.");
        return new PublishedServiceDefinition
        {
            Name = Name,
            Protocol = Kind,
            LocalAddress = ListenAddress,
            LocalServiceKind = Kind,
            SharedDirectory = DocumentRoot,
            CertificatePath = CertificatePath,
            PrivateKeyPath = PrivateKeyPath,
            LocalServiceId = Id
        };
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
