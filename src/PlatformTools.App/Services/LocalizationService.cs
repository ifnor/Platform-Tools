using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace PlatformTools.App.Services;

public static class LocalizationService
{
    private static readonly Dictionary<string, string> ZhToEn = new(StringComparer.Ordinal)
    {
        ["安装 FTP 依赖"]="Install FTP dependency", ["FTP 根目录"]="FTP root directory", ["FTP 用户名"]="FTP username",
        ["FTP 密码（仅本次启动，不保存）"]="FTP password (this start only; not saved)", ["控制端口"]="Control port", ["被动端口范围"]="Passive port range",
        ["允许写入、覆盖和删除（默认只读）"]="Allow writes, overwrites and deletion (read-only by default)",
        ["启动 FTP"]="Start FTP", ["停止 FTP"]="Stop FTP", ["FTP 服务"]="FTP service",
        ["服务端管理"]="Server management", ["创建映射"]="Create mapping",
        ["执行前显示来源、影响和操作计划。修改系统需要管理员权限；系统服务不会随应用退出或 CF 映射停止而关闭。"]="Review the source, impact and operation plan before execution. OS changes require administrator privileges; services keep running after app exit or CF disconnection.",
        ["SSH 服务端"]="SSH server", ["OpenSSH 服务端"]="OpenSSH server", ["安装服务端"]="Install server",
        ["启动系统服务"]="Start OS service", ["停止系统服务"]="Stop OS service", ["创建 SSH 映射"]="Create SSH mapping", ["关闭"]="Close",
        ["提供 SSH 终端与 SFTP。使用系统服务、现有账号和配置；退出应用或停止 CF 映射不会停止系统服务。"]="Provides SSH and SFTP using the OS service, existing accounts and configuration. Exiting the app or stopping a CF mapping does not stop the OS service.",
        ["Windows 使用系统可选功能；Ubuntu/Debian 使用系统 APT 软件源。执行前显示操作计划，修改系统需要管理员授权。安装可能启动服务并改变系统监听状态。"]="Uses Windows Optional Features or Ubuntu/Debian APT repositories. Review the operation plan before execution; OS changes require administrator authorization. Installation may start the service and change listening state.",
        ["认证继续使用系统 SSH 账号、密码或公钥。服务运行不代表认证成功；自定义端口请在映射配置中修改。"]="Authenticate with existing OS SSH accounts, passwords or public keys. A running service does not verify login. Set custom ports in the mapping configuration.",
        ["本地服务来源"]="Local service source", ["已有服务"]="Existing service",
        ["创建 HTTP 服务"]="Create HTTP service", ["创建 HTTPS 服务"]="Create HTTPS service",
        ["网站目录（可选）"]="Document root (optional)", ["留空启动空 HTTP 服务；或输入目录的绝对路径"]="Leave empty for an empty HTTP service, or enter an absolute directory path",
        ["先启动本地服务，再按需发布。仅监听本机；停止或退出应用会关闭服务，原文件保留。"]="Start locally, then publish when needed. Listens on loopback only. Stopping or exiting closes the service and keeps your files.",
        ["仅提供指定目录的静态文件和 index.html；不生成页面，不列出目录，不提供上传。未指定目录时，根路径返回 204。已有 API 请使用已有服务映射。"]="Serves static files and index.html from your directory. No generated pages, directory listing or uploads. Without a root, / returns 204. Map an existing service for APIs.",
        ["PEM 证书路径"]="PEM certificate path", ["PEM 私钥路径"]="PEM private key path",
        ["证书与私钥必须位于网站目录之外。使用未加密 PEM 私钥；配置仅保存路径。客户端和 CF 需信任证书，证书需包含 127.0.0.1，不会跳过 TLS 校验。仅需公网 HTTPS 时，可创建 HTTP 服务，由 CF 提供公网 HTTPS。"]="Keep the certificate and unencrypted PEM key outside the document root. Only paths are saved. Clients and CF must trust the certificate, including 127.0.0.1 in its SAN; TLS verification is never skipped. For public HTTPS only, create an HTTP service and let CF provide public HTTPS.",
        ["本地监听端口"]="Local listening port", ["选择目录"]="Choose folder",
        ["保存并启动本地"]="Save and start locally", ["启动本地服务"]="Start local service", ["本地预览"]="Local preview", ["发布到公网"]="Publish online", ["仅本地运行"]="Local only", ["断开隧道"]="Disconnect tunnel", ["停止全部"]="Stop all",
        ["选择可用端口"]="Choose an available port", ["SSH 用户名"]="SSH username", ["SMB 共享名称"]="SMB share name",
        ["打开远程桌面"]="Open Remote Desktop", ["TCP 预设"]="TCP preset", ["检测源站端口"]="Check origin port",
        ["软件更新"]="Application updates", ["版本说明"]="Release notes", ["检查软件更新"]="Check app updates", ["下载并重启更新"]="Download and restart",
        ["打开发布页"]="Open releases", ["下载安装包"]="Download package", ["私有仓库访问（可选）"]="Private repository access (optional)",
        ["更新来源：ifnor/Platform-Tools · GitHub Releases"]="Source: ifnor/Platform-Tools · GitHub Releases",
        ["GitHub Token 只需 Contents 读取权限，仅用于本次会话，不保存。"]="GitHub token requires Contents read access. Used only for this session; never saved.",
        ["服务总数"]="Total services", ["运行中"]="Running", ["异常"]="Failed",
        ["新增服务"]="Add service", ["多个服务可同时运行，配置会自动保留。"]="Run multiple services at once. Configurations are saved automatically.",
        ["账号设置"]="Account settings", ["还没有发布服务"]="No services yet", ["添加本地网页、接口或远程连接，按需独立启动。"]="Add a local website, API, or remote connection and start each independently.",
        ["本地地址"]="Local address", ["启动"]="Start", ["编辑"]="Edit", ["日志"]="Logs", ["删除"]="Delete",
        ["服务配置"]="Service configuration", ["服务名称"]="Service name", ["例如 前端预览"]="For example: Frontend preview", ["数据库 / TCP"]="Database / TCP",
        ["临时地址每次启动会重新生成；停止后失效。"]="A new temporary URL is generated on each start and expires when stopped.",
        ["请先在设置中登录 Cloudflare。每个服务使用独立的隧道和公网域名。"]="Sign in to Cloudflare in Settings first. Each service has its own tunnel and hostname.",
        ["Cloudflare Account ID（可留空）"]="Cloudflare Account ID (optional)", ["启动时输入 API Token，仅在当前操作内存中使用。"]="Enter an API token when starting. It is kept only in memory for that operation.",
        ["取消"]="Cancel", ["保存"]="Save", ["保存并启动"]="Save and start",
        ["账号登录与状态请在设置中管理"]="Manage your account and sign-in status in Settings", ["前往设置"]="Open settings",
        ["登录 Cloudflare"]="Sign in to Cloudflare", ["重新授权"]="Reauthorize", ["刷新状态"]="Refresh status", ["取消授权"]="Cancel authorization", ["授权日志"]="Authorization log",
        ["首页"]="Home", ["发布服务"]="Publish", ["连接服务"]="Connect", ["远程控制"]="Remote", ["设置"]="Settings",
        ["自建 P2P 远程控制"]="Self-hosted P2P remote control", ["自建信令与 P2P 远程桌面"]="Self-hosted signaling & P2P remote desktop", ["粘贴分享码或导入 .ptlink 文件以解析目标服务。"]="Paste a share code or import a .ptlink file to inspect the service.", ["生成配对码"]="Generate pairing code", ["发起配对连接"]="Pair and connect", ["即时停止"]="Instant stop",
        ["信令服务器（可自行开启 / 关闭）"]="Signaling server (start / stop on demand)", ["CF 仅作 WSS 握手入口；开启后自动填入下方信令地址。"]="CF is used for WSS signaling only; starting fills the URL below.", ["暴露方式"]="Exposure mode", ["开启信令服务"]="Start signaling", ["关闭信令服务"]="Stop signaling", ["复制信令地址"]="Copy signaling URL",
        ["远程会话与配对"]="Remote session & pairing", ["被控端生成配对码，控制端输入后发起连接；确认指纹后开启独立远程窗口。"]="Host generates a code; controller connects. Confirm the fingerprint to open the remote window.", ["信令服务地址"]="Signaling URL",
        ["被控端 · 共享本机"]="Host · Share this screen", ["生成一次性配对码并发给控制端"]="Generate a one-time pairing code for the controller", ["控制端 · 连接远端"]="Controller · Connect to peer", ["输入对方提供的一次性配对码"]="Enter the peer's one-time pairing code", ["打开远程窗口"]="Open remote window",
        ["目标码率"]="Target bitrate", ["目标帧率"]="Target FPS", ["收到远端控制请求"]="Incoming remote control request", ["允许连接"]="Accept", ["拒绝"]="Reject",
        ["允许同步剪贴板（默认关闭）"]="Allow clipboard sync (off by default)", ["发送剪贴板"]="Send clipboard",
        ["E2EE · 直连优先"]="E2EE · Direct first", ["信令服务"]="Signaling",
        ["局域网 / IPv6 / 公网 UDP 自动直连，严格 NAT 无缝回退 CF 中继；连接需被控端明确确认。"]="Auto LAN / IPv6 / UDP direct P2P with CF relay fallback; requires explicit host approval.",
        ["输入对方配对码，或直接粘贴一键分享码"]="Enter a pairing code or paste a one-click share code",
        ["仅在双方开启时经 E2EE 加密同步文本"]="Encrypted via E2EE only when enabled on both sides",
        ["随机"]="Random", ["浏览"]="Browse", ["运行状态"]="Status", ["传文件"]="Send file",
        ["FTP 用户名（留空可匿名）"]="FTP username (empty for anonymous)",
        ["FTP 密码（留空免密，不保存）"]="FTP password (empty for no password; never saved)",
        ["留空则允许匿名访问"]="Leave empty for anonymous access",
        ["留空则无需密码"]="Leave empty for no password",
        ["专用共享目录的绝对路径"]="Absolute path to a dedicated shared folder",
        ["服务端引擎"]="Server engine", ["最大连接数"]="Max connections",
        ["上传配额 (MiB，0=不限)"]="Upload quota (MiB, 0 = unlimited)",
        ["启用显式 FTPS (AUTH TLS + PBSZ 0 + PROT P)"]="Enable Explicit FTPS (AUTH TLS + PBSZ 0 + PROT P)",
        ["统一管理 OpenSSH、远程桌面 RDP 与内置 FTP / FTPS 服务"]="Manage OpenSSH, Remote Desktop (RDP), and built-in FTP / FTPS in one place",
        ["点击右侧生成配对码"]="Click to generate pairing code",
        ["输入配对码 / 粘贴分享码"]="Enter pairing code or paste share code",
        ["CF 仅作 WSS 握手入口，启动后自动填入地址"]="CF is used for WSS signaling only; starting fills the URL automatically",
        ["留空启动空服务，或选择静态目录"]="Leave empty for a blank service, or choose a static folder",
        ["证书绝对路径（须在目录外）"]="Absolute certificate path (outside shared root)",
        ["未加密 PEM 私钥路径"]="Unencrypted PEM private key path",
        ["证书绝对路径（目录外）"]="Absolute certificate path (outside root)",
        ["仅监听 127.0.0.1，提供静态文件与 index.html；未指定目录时根路径返回 204，退出应用自动关闭。"]="Listens on 127.0.0.1 only for static files and index.html; returns 204 without a folder and stops on app exit.",
        ["开机自启动"]="Launch at startup",
        ["登录系统时自动启动 Platform Tools（仅当前用户，无需管理员权限）"]="Automatically start Platform Tools when signing in (current user only, no admin required)",
        ["启动时最小化到系统托盘"]="Start minimized to tray",
        ["静默在后台拉起标记了自动启动的本地服务与隧道"]="Silently launch auto-start local services and tunnels in the background",
        ["随应用启动自动运行此服务"]="Automatically start this service on app launch",
        ["保存密码"]="Save passcode", ["自适应"]="Fit", ["截屏"]="Screenshot",
        ["固定访问密码（仅保存加盐哈希；控制端输入同样密码可免确认直连）"]="Fixed passcode (stored as salted hash; allows unattended direct connect)",
        ["使用长期配对码（固定不变，断开后仍可用）"]="Use permanent pairing code (stays valid after disconnect)",
        [".ptlink 文件关联"]=".ptlink file association", ["为当前用户注册双击 .ptlink 直接打开（便携版适用）"]="Register double-click .ptlink opening for the current user (portable builds)", ["注册双击关联"]="Register association",
        ["配置本地监听来源、协议类型与 Cloudflare 发布方式"]="Configure local listener source, protocol, and Cloudflare publishing", ["检查、安装与启停系统 SSH / RDP 或本地 FTP 服务"]="Inspect, install, start, or stop OS SSH / RDP or local FTP services", ["本地 FTP 服务"]="Local FTP service",
        ["简单 · 安全 · 连接世界"]="Simple · Secure · Connected", ["Cloudflare 就绪"]="Cloudflare ready",
        ["让本地服务安全上线"]="Bring local services online safely", ["无需命令行，几步即可发布或连接服务"]="Publish or connect in a few steps — no command line required",
        ["发布本地服务"]="Publish a local service", ["将这台电脑上的服务分享出去"]="Share a service running on this computer",
        ["连接分享服务"]="Connect to a shared service", ["使用分享码或 .ptlink 文件连接"]="Connect with a share code or .ptlink file",
        ["最近使用"]="Recent", ["暂无最近使用的服务"]="No recently used services",
        ["告诉我们服务在哪里，其余工作交给 Platform Tools。"]="Tell us where the service is; Platform Tools handles the rest.",
        ["服务类型"]="Service type", ["HTTP / HTTPS（网页或 API）"]="HTTP / HTTPS (web or API)", ["远程桌面 RDP"]="Remote Desktop (RDP)", ["数据库"]="Database", ["SMB 文件共享"]="SMB file sharing", ["自定义 TCP"]="Custom TCP",
        ["本地服务地址"]="Local service address", ["只填写端口时，会自动使用 http://localhost。"]="Enter only a port to use http://localhost automatically.",
        ["发布方式"]="Publishing mode", ["临时地址（无需登录）"]="Temporary URL (no sign-in)", ["使用自己的域名"]="Use my own domain",
        ["临时地址适合开发和演示：地址随机生成，停止后失效，最多支持 200 个并发请求。"]="Temporary URLs are for development and demos. They expire when stopped and support up to 200 concurrent requests.",
        ["Cloudflare 账户"]="Cloudflare account", ["首次使用需要在浏览器中授权"]="Authorize in your browser the first time", ["登录 / 重新授权"]="Sign in / Reauthorize",
        ["隧道名称"]="Tunnel name", ["完整公网域名"]="Full public hostname", ["访问权限"]="Access", ["公开访问"]="Public", ["身份保护"]="Protected",
        ["建议连接端口"]="Suggested local port", ["Cloudflare Access 身份保护"]="Cloudflare Access protection", ["API Token 需要 Access: Apps and Policies Write 权限。"]="The API token needs Access: Apps and Policies Write permission.",
        ["开始发布"]="Publish", ["停止"]="Stop", ["发布成功"]="Published", ["复制地址"]="Copy address", ["浏览器打开"]="Open in browser", ["复制分享码"]="Copy share code", ["保存 .ptlink"]="Save .ptlink", ["运行日志"]="Runtime log",
        ["粘贴分享码或导入 .ptlink 文件，无需手动输入 cloudflared 命令。"]="Paste a share code or import a .ptlink file — no cloudflared commands needed.", ["分享码"]="Share code", ["解析分享码"]="Parse share code", ["导入 .ptlink 文件"]="Import .ptlink file", ["本地连接端口"]="Local connection port", ["本机应用将连接这个端口"]="Your local app connects to this port", ["开始连接"]="Connect", ["断开"]="Disconnect",
        ["语言、主题、cloudflared 更新和安全存储选项。"]="Language, theme, cloudflared updates, and secure storage.", ["界面语言"]="Language", ["默认跟随系统语言"]="Follows the system by default", ["跟随系统"]="System default", ["简体中文"]="Simplified Chinese", ["自动检查 cloudflared 更新"]="Automatically check for cloudflared updates", ["官方发布包，原站优先，失败自动切换镜像"]="Official releases; automatically try mirrors if GitHub fails",
        ["例如 8080 或 http://localhost:8080"]="For example: 8080 or http://localhost:8080", ["例如 platform-tools"]="For example: platform-tools", ["例如 demo.example.com"]="For example: demo.example.com", ["API Token（仅在内存中使用，不会保存）"]="API Token (memory only; never saved)", ["允许的邮箱，多个邮箱用逗号分隔"]="Allowed emails, separated by commas", ["在这里粘贴分享码"]="Paste a share code here", ["复制连接命令"]="Copy connection command",
        ["cloudflared 版本"]="cloudflared version", ["正在读取…"]="Reading…", ["检查更新"]="Check for updates", ["凭据安全"]="Credential security", ["API Token 仅在当前操作的内存中使用，操作后立即清空；不会写入配置或分享文件。账户凭据、应用设置和连接记录保存在程序目录下的 config 文件夹。"]="API tokens are held in memory only and cleared after each operation. They are never written to settings or share files. Account credentials, app settings, and recent connections are stored in the config folder beside the application."
    };
    // Several controls intentionally share the same English caption (for example the
    // navigation item and action button both use "Publish"). Keep the first Chinese
    // caption for reverse lookup instead of throwing during type initialization.
    private static readonly Dictionary<string, string> EnToZh = ZhToEn
        .GroupBy(x => x.Value, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);
    public static bool IsEnglish => RuntimeText.IsEnglish;
    public static string T(string chinese, string english) => RuntimeText.T(chinese, english);

    public static void SetLanguage(bool english, params Control[] roots)
    {
        RuntimeText.IsEnglish = english;
        foreach (var root in roots) Apply(root);
    }

    public static void Apply(Control root)
    {
        var map = IsEnglish ? ZhToEn : EnToZh;
        foreach (var control in new[] { root }.Concat(root.GetVisualDescendants().OfType<Control>()))
        {
            if (control is PlatformTools.App.Controls.ActionCard card)
            {
                if (map.TryGetValue(card.Heading, out var heading)) card.Heading = heading;
                if (map.TryGetValue(card.Description, out var description)) card.Description = description;
            }
            if (control is TextBlock text && text.Text is { } t && map.TryGetValue(t, out var translated)) text.Text = translated;
            if (control is ContentControl content && content.Content is string c && map.TryGetValue(c, out var translatedContent)) content.Content = translatedContent;
            if (control is Expander expander && expander.Header is string h && map.TryGetValue(h, out var translatedHeader)) expander.Header = translatedHeader;
            if (control is TextBox box && box.PlaceholderText is { } p && map.TryGetValue(p, out var translatedPlaceholder)) box.PlaceholderText = translatedPlaceholder;
        }
    }
}
