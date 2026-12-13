# Linux CLI 使用说明

`platform-tools` 是独立的命令行程序，不需要桌面、X11、Wayland、Avalonia 或单独安装 .NET。GUI 和 CLI 共用 `PlatformTools.Core` 中的协议、分享资料、隧道和代理逻辑。

## 安装与检查

解压 `PlatformTools-CLI-<版本>-linux-x64-portable.tar.gz`（ARM64 选择 `linux-arm64`），保留旁边的 `tools/cloudflared` 与其他文件：

```bash
./platform-tools --help
./platform-tools --version
./platform-tools doctor
```

程序优先使用随包的 `tools/cloudflared`；缺失时查找 `PATH`，也可以通过 `--cloudflared /absolute/path/to/cloudflared` 或 `PLATFORMTOOLS_CLOUDFLARED` 指定。CLI 使用固定格式模式，不依赖 ICU；提示语言按 `--lang` 或 `LC_ALL` / `LC_MESSAGES` / `LANG` 选择。自包含程序仍需要发行版的标准系统运行库，例如 glibc；本包不面向 Alpine/musl。

CLI 默认将数据保存在 `${XDG_DATA_HOME:-$HOME/.local/share}/platform-tools-cli/config`。用 `--data-dir /path/to/data` 或 `PLATFORMTOOLS_DATA_HOME` 可指定父目录。此目录应可写，凭据保存在其中的 `.cloudflared`，不要将它分享给其他人。初次运行沿用现有凭据迁移逻辑，可从 `~/.cloudflared` 复制已有登录凭据。CLI 不会自动使用 GUI 的服务列表。

默认目录无需预先创建：v0.3.11 修复了新用户尚无 `~/.local/share` 时误报 `Set --data-dir to a writable directory` 的问题。旧版临时解决方法是在命令中加 `--data-dir ./platform-tools-data`（当前目录需可写）。

此修复已在 Ubuntu/WSL 的全新 HOME、尚不存在的 XDG 数据目录、无效相对 XDG 路径三种环境验证；首次发布会创建数据目录，帮助、版本查询和 `publish --check` 不会创建目录。

`--lang zh` / `--lang en` 选择公共服务提示的语言，默认跟随系统；命令帮助与 CLI 状态字段目前使用英文。

## 创建本地 HTTP / HTTPS 服务

`serve` 启动本地监听，不依赖 cloudflared 或 Cloudflare 账号，也不会自动发布：

```bash
./platform-tools serve --port 8080
./platform-tools serve --port 8080 --root /srv/site
./platform-tools serve --protocol https --port 8443 --cert /secure/cert.pem --key /secure/key.pem
./platform-tools serve --root /srv/site --check
```

仅监听 `127.0.0.1`。未指定目录时 `/` 返回 204；指定目录则按原样提供静态文件和 `index.html`，无目录列表、上传、业务页面或脚本执行。`--check` 仅校验并输出配置，不读取证书、不检查目录存在、不监听端口；实际启动再检查这些运行条件。

HTTPS 需要未加密 PEM 私钥和 PEM 证书，必须在网站根目录之外；客户端和 CF 需信任该证书，SAN 需包含 `127.0.0.1`。`serve` 本身不会禁用 TLS 校验或安装证书。HTTP 默认端口 8080，HTTPS 默认端口 8443。Ctrl+C / SIGTERM / SIGHUP 停止监听。需要公网访问时，在另一个终端执行 `publish --url http://127.0.0.1:8080`。仅需公网 HTTPS 时，源站可使用 HTTP。

`serve` 目前只支持 HTTP/S。系统 SSH/RDP 服务另用 `service` 管理；FTP 使用 `ftp` 命令，自建 P2P 远控尚未实现。

## 创建本地 FTP 服务

```bash
./platform-tools ftp --action status
./platform-tools ftp --action install
./platform-tools ftp --action install --apply
./platform-tools ftp --action start --root /srv/ftp --user alice --check
```

安装计划列出固定 rclone 版本、大小和 SHA256；`--apply` 才下载到应用数据目录，不需要 root。实际启动时从环境变量 `PLATFORMTOOLS_FTP_PASSWORD` 读取至少 12 个字符的密码，不支持密码命令行参数。输入方法见 [FTP 服务管理](FTP_SERVER.md)。

去掉 `--check` 启动；默认 `127.0.0.1:2121`、被动端口 30000–30009、只读。用 `--port`、`--passive-ports START-END` 和 `--writable` 调整。进程保持前台，Ctrl+C / SIGTERM 停止监听和传输。当前只支持本机明文 FTP，不开放 FTPS、局域网或单端口 CF 发布。

## 管理系统 SSH 服务

```bash
./platform-tools service --type ssh --action status
./platform-tools service --type ssh --action install
sudo ./platform-tools service --type ssh --action install --apply
sudo ./platform-tools service --type ssh --action start --apply
sudo ./platform-tools service --type ssh --action stop --apply
```

不带 `--apply` 的安装/启停操作只输出计划；`status` 始终只读。Windows 在管理员终端执行，Ubuntu/Debian 使用 `sudo`。CLI 不交互索取管理员密码。服务使用系统 SSH 账号、公钥和配置；操作完成后 CLI 退出，系统服务继续运行。安装使用系统软件源，可能由系统安装器创建主机密钥/规则、启动服务或设置开机启动。

已安装不重复安装；已运行不重启。Ubuntu 的 `ssh.socket` 也纳入运行状态检测与显式停止，避免停止后被新连接重新激活。停止可能影响其他 SSH/SFTP 会话。安装开始后程序等待包管理器完成，不因 Ctrl+C 强杀 DISM/dpkg。完整边界见 [SSH 服务端管理](SSH_SERVER.md)。

## 管理远程桌面 RDP

将上述命令中的 `--type ssh` 换为 `--type rdp`，支持相同的 `status|install|start|stop` 和 `--apply` 规则。Ubuntu/Debian 按需安装 xrdp 与 xorgxrdp，桌面环境需另行配置。

Windows 使用系统 RDP：`start` 允许连接并要求 NLA；`stop` 禁止新连接，不强停 TermService 或注销现有会话。不会修改防火墙规则或绕过 Home 版本限制。自定义端口、系统账号权限及验证范围见 [RDP 服务管理](RDP_SERVER.md)。

## 发布服务

无需登录的临时 HTTP/HTTPS 地址：

```bash
./platform-tools publish --url http://localhost:8080 --export web.ptlink
```

固定域名需要先登录 Cloudflare：

```bash
./platform-tools login
```

终端会显示授权链接。在自己电脑的浏览器中打开该链接并完成授权，保持服务器上的命令运行，直到显示登录成功。无需在服务器上安装桌面浏览器。

发布 SSH：

```bash
./platform-tools publish \
  --name "My SSH" \
  --url ssh://localhost:22 \
  --hostname ssh.example.com \
  --tunnel my-ssh \
  --export ssh.ptlink
```

同样支持 `rdp://localhost:3389`、`smb://localhost:445`、`tcp://localhost:端口`。非 HTTP 协议必须指定固定域名与隧道名称。数据库可指定预设：

```bash
./platform-tools publish \
  --url tcp://localhost:5432 --preset postgresql \
  --hostname db.example.com --tunnel my-postgresql \
  --export postgres.ptlink
```

`--port` 是分享资料中建议的**客户端监听端口**，不改变 `--url` 中的源站端口。SSH 默认为 2222，RDP 为 13389，PostgreSQL 为 15432。

增加 `--check` 只校验并输出配置，不登录、不访问云端、不导出文件：

```bash
./platform-tools publish --url ssh://localhost:22 \
  --hostname ssh.example.com --tunnel my-ssh --check
```

Access 邮箱保护使用 `--protected --emails alice@example.com,bob@example.com`；可选 `--account-id`。API Token 从 `CLOUDFLARE_API_TOKEN` 环境变量读取，需要 Access: Apps and Policies Write 权限。Token 不作为命令参数、不保存、不导出，也不会传给 cloudflared 子进程。可以在私有 Bash 终端中使用隐藏输入：

```bash
read -rsp 'Cloudflare API Token: ' CLOUDFLARE_API_TOKEN; echo
export CLOUDFLARE_API_TOKEN
./platform-tools publish --url ssh://localhost:22 \
  --hostname ssh.example.com --tunnel my-ssh \
  --protected --emails alice@example.com --export ssh.ptlink
unset CLOUDFLARE_API_TOKEN
```

发布进程会输出公网地址与分享码。`--export` 同时生成兼容 GUI 的 v1 `.ptlink`；已有同名文件会报错，不会覆盖。启动失败时删除本次预留的空文件。隧道已注册不等同于源站业务可用。

## 连接服务

将发布端导出的 `.ptlink` 复制到**需要访问服务的设备**。该设备可以运行 CLI，也可以使用原有 GUI。

```bash
./platform-tools inspect --file ssh.ptlink
./platform-tools connect --file ssh.ptlink --port 2222 --user alice
```

显示 `Local proxy ready: 127.0.0.1:2222` 后，保持该命令运行，在**同一台连接设备**的另一个终端执行打印出来的完整 SSH 命令。它包含稳定的 `HostKeyAlias`；首次连接仍应核对服务器指纹。SSH 密码或密钥交给 SSH 客户端处理。

也可以用 `--code 分享码` 替代 `--file`。两者只能选一个。SMB 可增加 `--share 共享名`；数据库和 RDP 使用打印出来的本地地址，在对应客户端登录。监听只绑定 `127.0.0.1`，不会向其他设备开放代理端口。

HTTP/HTTPS 的 `connect` 直接打印网址并退出，不自动打开浏览器。对于其他协议，代理就绪仅表示本地监听属于本次 cloudflared 子进程，不表示远端业务认证已完成。

受 Access 保护的服务可能在业务客户端访问代理时才触发认证。在无浏览器的终端上，可以增加 `--show-auth-url`，将 cloudflared 输出的 Access 授权链接显示在私有终端中，再复制到浏览器。该选项可能输出含临时认证参数的链接，不要启用于共享日志。普通运行日志会隐藏 URL 查询参数和令牌。此链路仍需在实际域名及 Access 策略下验收。

## 停止与常驻运行

`publish` 和非 HTTP `connect` 保持前台运行。Ctrl+C、SIGTERM 或 SIGHUP 会停止并等待子进程退出；代理端口随后释放。关闭 SSH 终端也会结束前台会话。需要常驻时可交给 systemd，保持 `Type=simple`，无需额外 fork 或后台守护参数，例如：

```ini
[Service]
Type=simple
User=platform-tools
ExecStart=/opt/platform-tools-cli/platform-tools publish --data-dir /var/lib/platform-tools --url ssh://localhost:22 --hostname ssh.example.com --tunnel my-ssh
Restart=on-failure
RestartSec=5
TimeoutStopSec=20
```

先为服务用户创建可写数据目录，并以同一用户、同一 `--data-dir` 完成 `login`。该示例需要自行安装到自己的 systemd unit 中；本项目不会自动修改系统服务。不要在会自动重启的命令上重复指定同一个 `--export` 文件。

停止发布只结束本机隧道进程，保留命名隧道、DNS 与 Access 配置，以便再次启动复用。CLI 首版不提供云端删除、保存服务列表、多连接交互管理或 TUI；同一终端命令管理一个发布/连接进程，可用不同进程和监听端口并行运行。

退出码：`0` 正常结束或受控停止，`1` 运行错误，`2` 参数错误。普通结果写标准输出，进程日志和错误写标准错误；`inspect` 和 `publish --check` 输出 JSON。

## 开发与打包

```bash
dotnet run --project src/PlatformTools.Cli -- --help
bash scripts/package-cli.sh 0.3.11 linux-x64
bash scripts/package-cli.sh 0.3.11 linux-arm64
```

打包脚本生成独立 CLI tar.gz 及 SHA256 文件，不包括 GUI 运行库和用户配置。发布工作流在 Linux x64/ARM64 上构建并运行 `scripts/test-cli-smoke.py`；该脚本用本地模拟 cloudflared 验证登录文件流、发布导出、连接、停止信号和子进程回收，再用包内真实 cloudflared 验证本地代理监听与停止。它不会创建云端资源或发起远端业务连接。

2026-09-29：183 项 .NET 自动化测试、5 项发布包检查测试通过。Linux x64 自包含 CLI 已在 Ubuntu 26.04/WSL 的无 DISPLAY、无 WAYLAND_DISPLAY、无 ICU 环境运行；上述进程测试及 cloudflared 2026.9.1 本地监听/退出检查通过。ARM64 已加入构建工作流，尚未在本机执行。真实命名隧道、远端业务登录与 Access 授权仍需实际账号和服务联调。
