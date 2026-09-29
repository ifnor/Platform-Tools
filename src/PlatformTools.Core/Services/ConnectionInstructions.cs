using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

public static class ConnectionInstructions
{
    public const string Loopback = "127.0.0.1";
    private static readonly Lazy<bool> HasSshClient = new(() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Any(path => File.Exists(Path.Combine(path.Trim('"'), OperatingSystem.IsWindows() ? "ssh.exe" : "ssh"))));
    public static string Endpoint(int port) => $"{Loopback}:{port}";
    public static string Build(ShareProfile profile, int port, string? username, string? share, bool windows)
    {
        if (ServiceProtocols.IsWeb(profile.Protocol)) return profile.Hostname;
        if (port is < 1 or > 65535) throw new ArgumentException(RuntimeText.T("端口需要在 1–65535 之间。", "Port must be between 1 and 65535."));
        switch (profile.Protocol)
        {
            case "ssh":
                username = username?.Trim();
                if (string.IsNullOrEmpty(username)) return RuntimeText.T("填写 SSH 用户名后生成连接命令。", "Enter your SSH username to generate the command.");
                if (!Regex.IsMatch(username, @"^[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,63}$"))
                    throw new ArgumentException(RuntimeText.T("用户名仅支持字母、数字、点、下划线和短横线。", "Use letters, numbers, dots, underscores or hyphens in the username."));
                var alias = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.Hostname.TrimEnd('.').ToLowerInvariant())))[..24].ToLowerInvariant();
                return $"ssh -o HostKeyAlias=pt-{alias} -p {port} -l {username} {Loopback}";
            case "smb":
                share = share?.Trim();
                if (string.IsNullOrEmpty(share)) return RuntimeText.T("填写共享名称后生成访问路径。", "Enter the share name to generate its path.");
                if (share.Length > 100 || share is "." or ".." || share.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 || Regex.IsMatch(share, @"\p{C}"))
                    throw new ArgumentException(RuntimeText.T("请输入共享名称，不含路径分隔符或控制字符。", "Enter a share name without path separators or control characters."));
                if (windows && port != 445)
                    return RuntimeText.T($"代理地址：{Endpoint(port)}。此端口需要支持自定义端口的 SMB 客户端；传统 Windows UNC 路径不能指定端口。",
                        $"Proxy: {Endpoint(port)}. This port requires an SMB client supporting custom ports; traditional Windows UNC paths cannot specify a port.");
                return windows ? $@"\\{Loopback}\{share}" : $"smb://{Loopback}:{port}/{Uri.EscapeDataString(share)}";
            case "tcp":
                return profile.ClientPreset switch
                {
                    "mysql" => $"mysql --protocol=TCP --host={Loopback} --port={port} --user=YOUR_USER --password",
                    "postgresql" => $"psql \"host={Loopback} port={port} user=YOUR_USER dbname=YOUR_DATABASE\"",
                    "redis" => $"redis-cli -h {Loopback} -p {port}",
                    "sqlserver" => $"sqlcmd -S tcp:{Loopback},{port} -U YOUR_USER",
                    _ => Endpoint(port)
                };
            default: return Endpoint(port);
        }
    }

    public static string Guidance(ShareProfile profile, bool windows)
    {
        var auth = profile.RequiresAccess
            ? RuntimeText.T("本地应用访问代理时可能打开浏览器进行 Access 认证；已有有效缓存时无需重复登录。", "Connecting an app may open the browser for Access authentication; a valid cached session may be reused.")
            : RuntimeText.T("公网域名用于连接端代理，本地应用请使用下面的回环地址。", "The public hostname is for the connector. Point your local app at the loopback address below.");
        var details = profile.Protocol switch
        {
            "ssh" => RuntimeText.T("Access 登录后仍需 SSH 账号或密钥。命令按远端域名隔离主机密钥记录；首次连接请核对指纹。SFTP 客户端使用相同地址和端口。", "SSH still requires your account or key after Access login. The command keeps host keys separate per remote hostname; verify the fingerprint on first use. SFTP uses the same address and port."),
            "rdp" => RuntimeText.T("代理就绪后可打开远程桌面；macOS/Linux 请将地址填入已安装的 RDP 客户端。", "Open Remote Desktop once the proxy is ready. On macOS/Linux, enter the address in your installed RDP client."),
            "smb" when windows => RuntimeText.T("Windows 常用 SMB 客户端需要本地 445 端口。若被系统文件共享占用，请使用支持自定义端口的客户端，或单独配置 WARP 私网接入；应用不会停用系统服务。", "Common Windows SMB clients need local port 445. If Windows file sharing occupies it, use a client supporting custom ports or configure WARP private access separately. This app does not disable system services."),
            "smb" => RuntimeText.T("使用支持自定义端口的 SMB 客户端，并输入共享账号。挂载权限及端口支持取决于系统和客户端。", "Use an SMB client supporting custom ports and enter your share credentials. Mount permissions and port support depend on the OS and client."),
            _ => RuntimeText.T("数据库账号、库名与 TLS 由客户端配置；示例中的 YOUR_USER/YOUR_DATABASE 需替换。证书校验名称可能需要设置为远端服务名，请勿关闭校验。仅支持 TCP，不代理 UDP 或额外动态端口。", "Configure database credentials, database name and TLS in the client; replace YOUR_USER/YOUR_DATABASE in examples. Certificate verification may need the remote service name; keep verification enabled. TCP only; UDP and additional dynamic ports are not forwarded.")
        };
        if (profile.Protocol == "ssh" && !HasSshClient.Value)
            details += "\n" + RuntimeText.T("PATH 中未找到 ssh 命令；请安装 OpenSSH 客户端，或将地址和端口填入图形 SSH 客户端。", "No ssh command was found on PATH. Install an OpenSSH client or enter the address and port in a graphical SSH client.");
        return auth + "\n" + details + "\n" + RuntimeText.T("代理就绪不代表远端认证或业务连接成功。网络中断后需在业务客户端重新连接。", "Proxy readiness does not confirm remote authentication or application connectivity. Reconnect your app after network interruptions.");
    }
}
