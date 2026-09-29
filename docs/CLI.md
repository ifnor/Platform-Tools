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
