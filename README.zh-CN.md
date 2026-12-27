# Platform Tools

[English](README.md) | [简体中文](README.zh-CN.md)

Platform Tools 是基于 Cloudflare Tunnel 的跨平台桌面工具。通过图形界面，即可发布本地网页、SSH、远程桌面、SMB、数据库和自定义 TCP 服务，无需手动编写 `cloudflared` 命令。

项目同时提供独立的 **Linux CLI**，适合没有桌面的服务器。GUI 与 CLI 共用协议和进程管理逻辑，支持互相导入 `.ptlink` 分享文件。CLI 的完整说明见 [Linux CLI 使用文档](docs/CLI.md)。

## 主要功能

- 无需登录，为 HTTP/HTTPS 服务生成临时 `trycloudflare.com` 地址。
- 登录 Cloudflare，使用自己的域名发布服务。
- 选择公开访问，或通过 Cloudflare Access 邮箱规则保护服务。
- 导出 `.ptlink` 文件或分享码，供其他设备导入连接；分享内容不包含隧道凭据或 API Token。
- 管理多个发布服务，分别启动、停止、查看日志和删除。
- 为 SSH、RDP、SMB、数据库和自定义 TCP 自动建立客户端本地代理。
- 桌面界面支持简体中文、英文及明暗主题。
- 检查和更新随包附带的官方 `cloudflared` 程序。

## 下载与选择版本

在项目的 [GitHub Releases](https://github.com/ifnor/Platform-Tools/releases) 中选择对应系统和架构的安装包。各平台的打包目标如下，具体文件以对应版本的发布附件为准。

| 平台 | 架构 | 包格式 |
| --- | --- | --- |
| Windows 桌面版 | x64、ARM64 | 便携 ZIP；x64 另提供 Setup EXE |
| macOS 桌面版 | Intel、Apple Silicon | `.app`、DMG、便携 tar.gz |
| Linux 桌面版 | x64、ARM64 | AppImage、DEB、便携 tar.gz |
| Linux CLI | x64、ARM64 | 独立 CLI 便携 tar.gz |

桌面版需要图形桌面环境。Linux CLI 不需要 X11、Wayland 或 Avalonia，也不依赖 ICU；当前 Linux 包面向 glibc 系统，不面向 Alpine/musl。发布包自带 .NET 运行时，无需另外安装 .NET。

Windows ARM64 包中使用官方 x64 `cloudflared`，依赖 Windows 11 ARM64 的 x64 模拟运行能力。

## 桌面版快速开始

1. 打开 **Platform Tools**，进入 **发布服务**。
2. 点击 **新增服务**，填写服务名称、类型和本地地址。
3. 如果发布网页，选择 **临时地址**，点击 **保存并启动**，待服务卡片显示公网地址后复制使用。
4. 如果使用自己的域名，或发布 SSH、RDP、SMB、TCP 服务，先进入 **设置 → Cloudflare 账户**，在浏览器中完成登录，再选择 **使用自己的域名**，填写隧道名称和完整域名。
5. 将服务导出为 `.ptlink` 文件，交给需要连接的设备。

顶部账户状态也可以打开账户设置。**刷新状态** 会验证已保存的凭据；网络验证失败不会删除凭据。

### 没有本地服务？创建 HTTP / HTTPS 服务

在 **发布服务 → 新增服务 → 本地服务来源** 中选择 **创建 HTTP 服务** 或 **创建 HTTPS 服务**，选择端口，按需指定网站目录。服务仅监听 `127.0.0.1`；未指定目录时，根路径返回 HTTP 204（无内容），浏览器不会显示页面。指定目录后按原样提供静态文件和 `index.html`，支持正确的 MIME 类型、HEAD 和下载续传。应用不生成网页、不列出目录、不提供上传，也不执行 PHP 等脚本或后端 API。

点击 **保存并启动本地** 后显示 **仅本地运行**。随后点击 **发布到公网** 才会建立 CF 隧道。当前发布操作会重启本地监听，已有请求可能中断。只需要公网 HTTPS 时，选择本地 HTTP 即可，由 CF 提供公网 HTTPS。原有 API 或 Web 应用仍通过 **已有服务** 映射。

本地 HTTPS 需要指定 PEM 证书和未加密 PEM 私钥的绝对路径，两者必须位于网站目录之外。配置只保存路径，不保存密钥内容。客户端与 CF 必须信任该证书，证书 SAN 需要匹配 `127.0.0.1`；不会自动跳过 TLS 校验。隐藏文件、点文件、符号链接和目录联接不提供访问。网站目录内的其余文件可通过路径访问，请仅选择用于公开服务的内容目录。

停止、删除条目或退出应用会关闭本地监听和隧道，原文件保留；重启应用后不会自动启动。旧预览版的测试页迁移为空 HTTP 服务，文件分享迁移为静态 HTTP 服务并关闭上传。

CLI 同样支持启动服务，Ctrl+C 停止；需要发布时在另一个终端执行 `publish`：

```bash
./platform-tools serve --protocol http --port 8080 --root /srv/site
./platform-tools serve --protocol https --port 8443 --cert /secure/cert.pem --key /secure/key.pem
./platform-tools publish --url http://localhost:8080
```

### 安装和管理 SSH / RDP 服务端

进入 **发布服务 → 服务端管理 → OpenSSH 服务端**，检测系统 OpenSSH 的安装和运行状态。缺失时可查看安装计划并安装；已安装时可启动、停止，运行后通过 **创建映射** 进入原有发布流程。Windows 使用系统可选功能，Ubuntu/Debian 使用系统 APT 源，需要管理员权限。系统服务使用现有账号和配置，不随应用退出或 CF 映射停止而关闭；停止它可能影响其他 SSH/SFTP 用户。

CLI 支持 `service --type ssh --action status|install|start|stop`。安装/启停默认只显示计划，在管理员终端或 `sudo` 下加 `--apply` 才执行。详情和验证范围见 [SSH 服务端管理](docs/SSH_SERVER.md)。

在同一管理窗口选择 **远程桌面 RDP**，或使用 `service --type rdp`。Windows 检测版本、端口、连接策略和 NLA；启用时要求 NLA，停用仅禁止新连接，保留现有会话和防火墙配置。Ubuntu/Debian 支持按需安装 xrdp 与 xorgxrdp，桌面环境需另行配置。详情见 [RDP 服务管理](docs/RDP_SERVER.md)；真实桌面登录仍待验收。

### 本地 FTP / FTPS 服务

进入 **发布服务 → 服务端管理 → 本地 FTP 服务**，可直接使用内置 FTP / 显式 FTPS 引擎（支持匿名或免密访问、目录选择、上传配额、连接数限制、原子上传与 `AUTH TLS + PBSZ 0 + PROT P`），或按需切换为 SHA256 校验的 rclone 引擎。默认只读，仅监听 `127.0.0.1`，密码不保存；关闭管理窗口后继续运行，退出应用自动停止。详情见 [FTP 服务管理](docs/FTP_SERVER.md)。

### 自建 P2P 远程控制

进入 **远程控制**，可按需在本机一键开启内置信令服务（仅本地 / CF 临时域名 / CF 自有域名），或直接连接你自建的独立 **`PlatformTools.Server`**，通过一次性/长期配对码、一键分享码或二进制 AES-256-GCM `.ptlink` 文件发起连接：

- **端到端加密（E2EE）**：每会话临时 ECDH P-256 密钥由持久化 `DeviceIdentity` 签名防中间人，AES-256-GCM 加密画面帧、键鼠输入、剪贴板与文件传输。
- **三级自动直连 + 直连低延迟控制**：局域网 IPv4 / 公网 IPv6 双栈直连 → RFC 5389 STUN 公网 UDP 打洞直连 → WSS 二进制中继无缝回退；直连时帧确认（ACK）与键鼠事件直走 P2P 通道，局域网延迟低至 10–30 ms。
- **脏矩形增量帧与动静分离画质**：8×8 区域局部增量 JPEG 编码（`jpeg-rect`）结合中继动静分离画质，日常操作带宽直降 70%–90%。
- **桌面控制体验**：独立全屏远程窗口与可折叠 HUD（实时 FPS/速率/延迟）、多显示器切换、常用设备一键直连、中文/Unicode 输入法透传、快捷组合键（`Win+D` / `Alt+Tab` / 任务管理器）、剪贴板加密同步、拖拽文件加密传输、无人值守模式与闪断无感恢复会话（`session_resume`）。
- **系统托盘后台常驻**：有隧道、FTP 或远程会话运行时关闭主窗口自动最小化到系统托盘，右键托盘可恢复窗口或一键停止并退出。

### 独立跨平台自建服务端（`PlatformTools.Server`）

提供 **Windows（x64/arm64）**、**Linux（x64/arm64）**、**macOS（Intel/Apple Silicon）** 单文件零依赖可执行程序及 **Docker** 部署方案，集信令握手、内置 RFC 5389 STUN（UDP 3478）与 E2EE 加密中继于一体：

- **内置现代 Web 控制台**（`http://<服务器IP>:9090/`）：浅/深色主题、实时中继速率波形图、多地址一键复制（自定义域名 / 公网 IPv4 & IPv6 / 物理局域网网卡，自动折叠虚拟网卡）、实时事件日志流、单会话中继带宽上限与 `server-config.json` 配置热生效。
- **一键注册开机自启**：`PlatformTools.Server --install-service` / `--uninstall-service`（支持 Windows 计划任务、Linux `systemd`、macOS `launchd`）。详见 [deploy/README.md](deploy/README.md)。

### Android 客户端（Material 3）

发布包为 `PlatformTools-<版本>-android-arm64.apk`：

- **原生全面屏 Material 3 界面**：悬浮胶囊底栏与小横杠安全区自适应、浅/深/跟随系统主题持久化、连接/等待确认安全指纹弹窗、原生触感震动与 Snackbar 提示。
- **完整移动远控体验**：双指缩放和平移、直触与触控板模式（双指上下滑动滚轮、长按/双指轻点右键）、实时 FPS/速率/延迟/分辨率悬浮条、E2EE 双向剪贴板同步、E2EE 文件互传、常用设备一键直连与切回前台自动恢复会话。
- **手机局域网 FTP、`.ptlink` 与在线自更新**：支持一键开启手机目录局域网 FTP（多 IP 点按复制）、导入 `.ptlink` 与 GitHub Releases SHA256 校验自更新。

### 连接 SSH、RDP、SMB 和 TCP

在 **连接服务** 页面导入 `.ptlink` 文件或分享码，选择本地端口后点击 **开始连接**。应用只监听 `127.0.0.1`，并确认监听端口属于本次启动的 cloudflared 进程后，才显示“本地代理已就绪”。检测不会主动向代理发送连接，避免仅因就绪检查就触发 Access 认证。

**“本地代理已就绪”表示本地代理可以使用，还需要在对应客户端登录远端服务。** 例如连接 SSH 时，填写远端用户名，复制页面生成的完整 SSH 命令，到 PowerShell 或终端中执行。应用没有内置 SSH 终端；SSH 密码和密钥由 SSH 客户端处理。

| 服务 | 连接方法 |
| --- | --- |
| SSH | 默认建议本地端口为 `2222`。填写用户名后复制命令。命令使用稳定的 `HostKeyAlias` 区分不同远端的主机密钥；首次连接仍需核对指纹。SFTP 使用相同地址和端口。 |
| RDP | 默认建议本地端口为 `13389`。Windows 在代理就绪后打开远程桌面，也可再次打开；macOS/Linux 将页面地址填入已安装的 RDP 客户端。 |
| SMB | 填写共享名。Windows 默认使用本地 `445` 端口并生成 UNC 路径；端口被占用时，需要支持自定义端口的客户端或单独配置 WARP 私网访问。其他平台显示带端口的 SMB URL，实际支持取决于客户端。 |
| 数据库 / TCP | 发布时可选择 MySQL、PostgreSQL、Redis、SQL Server 或通用 TCP。预设提供源站端口、本地端口及命令示例；账号、库名和 TLS 参数由数据库客户端配置。 |

源站端口和客户端监听端口相互独立。**选择可用端口** 可以提供建议，代理启动时仍会再次检查绑定结果。不支持自定义端口的 SMB 客户端仍受固定端口限制；应用不会自动停用 Windows 文件共享服务。

代理启动可取消，等待超时为 20 秒。异常退出后恢复连接操作，并保留有长度限制、隐藏敏感信息的日志。桌面连接页当前管理一个客户端会话；导入其他资料或修改端口前应先断开。导入失败不会替换当前资料，关闭应用会等待客户端代理和发布隧道停止。

服务编辑器和服务卡片中的 **检测源站端口** 会执行最长 3 秒的 TCP 可达性检查。它与隧道在线状态分别显示，也不能证明业务账号认证成功。固定域名的 ingress 配置会在配置 DNS 路由前由 cloudflared 校验。

### 认证与连接限制

非 HTTP 服务的公网域名不是普通的公网 TCP 端口。连接设备需要运行客户端代理，Platform Tools 会管理这个代理进程。

Cloudflare Access 认证可能在业务客户端首次访问代理时才触发；已有有效缓存时可能不再打开浏览器。Access 认证完成后，仍需进行 SSH、数据库、SMB 或远程桌面的业务账号认证。

数据库通过回环地址连接时，TLS 证书校验可能需要单独指定远端证书主机名，应按客户端能力配置。网络中断可能结束现有会话，需要在业务客户端重新连接。当前 TCP 代理流程不覆盖 UDP 或需要额外动态端口的协议。

分享格式保持为 v1。可选 `ClientPreset` 字段仅记录数据库预设标识，旧客户端仍可使用通用 TCP 地址。导入文本限制为 16 KiB，不会导出连接页输入的用户名、密码、密钥或 Access Token。

## Linux CLI 快速开始

解压 `PlatformTools-CLI-<版本>-linux-x64-portable.tar.gz`，保留包内的 `tools/cloudflared` 和其他文件。ARM64 设备使用对应的 `linux-arm64` 包。

```bash
./platform-tools --help
./platform-tools --version
./platform-tools doctor
```

发布本地网页，无需登录：

```bash
./platform-tools publish --url http://localhost:8080 --export web.ptlink
```

发布固定域名 SSH 服务时，先登录 Cloudflare，再启动发布：

```bash
./platform-tools login
./platform-tools publish --url ssh://localhost:22 \
  --hostname ssh.example.com --tunnel my-ssh --export ssh.ptlink
```

`login` 会在终端输出授权链接，可在另一台电脑的浏览器中打开并完成授权。保持服务器上的命令运行，直到登录完成。

在需要连接的设备上导入分享资料：

```bash
./platform-tools inspect --file ssh.ptlink
./platform-tools connect --file ssh.ptlink --user alice --port 2222
```

代理就绪后，保持该命令运行，在**同一台连接设备的另一个终端**执行打印出来的 SSH 命令。发布和非 HTTP 连接都保持前台运行；Ctrl+C、SIGTERM 或 SIGHUP 会停止并回收子进程。HTTP/HTTPS 的 `connect` 只输出网址并退出，不启动浏览器。

CLI 默认使用 `${XDG_DATA_HOME:-$HOME/.local/share}/platform-tools-cli/config` 保存数据，可用 `--data-dir` 指定父目录。v0.3.11 已修复默认数据目录尚不存在时的首次运行错误。旧版若提示 `Set --data-dir to a writable directory`，可在当前可写目录临时运行：

```bash
./platform-tools publish --url http://localhost:8080 --data-dir ./platform-tools-data
```

CLI 支持 `.ptlink` 导入/导出、分享码、数据库预设、Access 邮箱保护及 `publish --check` 配置预检。API Token 从 `CLOUDFLARE_API_TOKEN` 环境变量读取，不作为命令参数、不保存，也不传给 cloudflared 子进程。

`--lang zh` 选择公共服务提示的中文版本；CLI 帮助和状态字段目前使用英文。常驻运行、无浏览器认证、环境变量及完整参数见 [CLI 使用说明](docs/CLI.md)。

## 多个发布服务的管理

桌面版中，每个发布服务都有独立的 cloudflared 进程、状态、公网地址和日志。启动或停止一个服务不会影响其他服务。cloudflared 注册隧道连接后，服务显示为运行中；启动失败和异常退出会在对应服务上显示。

服务配置保存在 `config/services.json`，应用重启后恢复为停止或待删除状态。API Token 和运行时 URL 不写入该文件。固定域名服务应使用不同的域名和隧道名称，编辑前需要先停止。

首页显示服务总数、运行数和异常数。运行中的服务可以复制地址、复制分享码或导出 `.ptlink`。启用身份保护的服务在启动时请求 Access API Token，并尽可能复用已有的 Access 应用和策略。

### 删除与 DNS 冲突

删除服务会先请求确认，然后停止服务、清理匹配的 DNS CNAME 和 Cloudflare 隧道，最后移除对应的本地隧道凭据及服务配置。指向其他目标的冲突 DNS 记录会保留。共享登录凭据及 Access 应用、策略也会保留。

清理失败时保留服务供重试，并阻止编辑或重新启动；删除进度记录在 `config/deletions`。云端清理确认完成后，重试仅处理本地清理，不再要求网络或登录。删除所选隧道文件时会清除其只读属性，不改变共享凭据或文件系统权限。

清理应使用原 Cloudflare 账户及授权区域。登录凭据权限不足时，应用会请求仅用于本次操作的 API Token，需要 Cloudflare Tunnel Edit、DNS Edit 和 Zone Read 权限。退出时若仍有活动服务，会先确认并等待它们停止。

如果域名提示 `An A, AAAA, or CNAME record with that host already exists`，可停止后改用未占用的子域名；如果属于以前发布的服务，可恢复原隧道名称。指向同一隧道的已有路由会被接受。确需迁移时，应先核对 Cloudflare DNS 中的记录和依赖，再按错误提示将其配置为指向目标隧道的代理 CNAME。应用不会自动覆盖冲突记录。

## Access 保护与数据存储

身份保护需要 Cloudflare Account ID、至少一个允许访问的邮箱，以及具有 **Access: Apps and Policies Write** 权限的 API Token。Account ID 可从隧道凭据获取，必要时手动填写。Token 仅在操作期间保留于内存，不持久化、不记录到日志、不导出。

桌面便携版默认在程序旁的 `config` 目录保存数据，与当前工作目录无关：

| 路径 | 内容 |
| --- | --- |
| `config/.cloudflared/` | 登录证书 `cert.pem`、隧道凭据 `<tunnel-id>.json` 和客户端 Access 认证缓存 |
| `config/settings.json` | 设置与最近连接记录 |
| `config/services.json` | 已保存的发布服务配置 |
| `config/tunnels/<tunnel-id>/config.yml` | 生成的隧道配置；移动应用后再次发布时重新生成 |

首次使用会从旧用户目录复制缺失的设置和凭据。已有便携版数据优先，原文件保留。升级或移动时应保留整个 `config`，并使用可写目录。该目录包含凭据，不应打进分享或发布包。

安装型 Linux 启动器使用 `${XDG_DATA_HOME:-$HOME/.local/share}/platform-tools/config`，macOS 应用启动器使用 `~/Library/Application Support/Platform Tools/config`。它们通过 `PLATFORMTOOLS_DATA_HOME` 指定位置，避免将凭据写入只读安装目录。CLI 使用独立的 `platform-tools-cli` 数据目录，不自动读取 GUI 的服务列表。

## 应用更新

首次打开 **设置 → 软件更新** 时，应用检查 `ifnor/Platform-Tools` 的稳定版发布。也可手动检查、查看版本说明并选择下载。应用按系统与进程架构选择包，并通过发布附件 `SHA256SUMS.txt` 校验；草稿、预发布版和旧版本会被忽略。

软件和 `cloudflared` 的版本检测、下载共用 5 个通道，顺序为 GitHub 原站 → `gh-proxy.org` → `edgeone.gh-proxy.org` → `hk.gh-proxy.org` → `cdn.gh-proxy.org`。版本查询或下载响应头等待超过 8 秒、下载连续 15 秒无数据，以及可重试的网络/内容错误，都会自动切换下一通道；界面显示当前通道。4 个备用节点均属于 GH-Proxy。切换后重新下载并校验大小和 SHA256，取消操作会立即停止后续重试。带 GitHub Token 的请求只走原站。详见[更新通道说明](docs/UPDATE_CHANNELS.md)。

Windows 更新在确认后下载并校验便携包，停止活动服务，替换文件并重启，同时保留配置和凭据。替换失败时尝试恢复旧文件。备份保存在 `config/updates`，下次打开设置可查看结果；应用目录需可写。

macOS/Linux 桌面版会下载并校验 DMG 或 AppImage，打开所在目录供手动安装。私有仓库可使用仅保留在内存中的 GitHub Token。不带此更新功能的旧版需要先手动安装一次。CLI 使用独立发布包手动升级。

## 开发与打包

开发需要 .NET 10 SDK，桌面 UI 使用 Avalonia 12。`PlatformTools.Core` 提供共用的协议和进程服务，桌面入口位于 `PlatformTools.App`，命令行入口位于 `PlatformTools.Cli`。

```bash
dotnet restore PlatformTools.slnx
dotnet test PlatformTools.slnx -c Release
dotnet run --project src/PlatformTools.App/PlatformTools.App.csproj
```

运行 CLI 开发入口：

```bash
dotnet run --project src/PlatformTools.Cli -- --help
```

以下版本号仅作打包示例，可替换为准备发布的版本。Windows 包使用 PowerShell：

```powershell
./scripts/package-windows.ps1 -Version 0.3.11 -Runtime win-x64
```

Linux/macOS 桌面包及 Linux CLI 包：

```bash
# 在相应平台上执行
bash scripts/package-unix.sh 0.3.11 linux-x64
bash scripts/package-unix.sh 0.3.11 osx-arm64
bash scripts/package-cli.sh 0.3.11 linux-x64
bash scripts/package-cli.sh 0.3.11 linux-arm64
```

DMG、DEB 和 AppImage 需要在相应原生系统中生成。发布工作流通过各平台原生 runner 构建。

## 自动发布 GitHub Release

将包含发布工作流及脚本的代码推送到仓库后，创建并推送新的版本标签，即可触发构建发布。例如：

```bash
git push origin main
git tag -a v0.3.11 -m "Release v0.3.11"
git push origin v0.3.11
```

标签格式为 `v主版本.次版本.修订版本`，可附带 `-beta.1` 等预发布后缀。请使用尚未发布的新版本号。

工作流测试标签对应的源码，在原生 runner 上构建六种运行平台，检查全部 **15 个发布包**（包含 Linux x64/ARM64 独立 CLI 包），生成 `SHA256SUMS.txt`，最后发布附带自动说明的 GitHub Release。预发布标签会标记为预发布版。发布任务通过 `GITHUB_TOKEN` 获得 `contents: write` 权限，无需个人访问令牌。

某个构建失败时不会发布不完整的版本。可以重跑失败任务，或在 **Actions → Release → Run workflow** 中指定已有标签。部分上传的文件留在草稿中，直到发布成功；已公开的 Release 不会被重跑覆盖，应使用新标签发布后续版本。Actions 构建产物保留 14 天，Release 附件继续保留。

Windows 代码签名和 Apple 公证尚未配置，需要发布者自己的证书及凭据。

## 已知限制与验证状态

- Quick Tunnel 面向开发测试，不提供可用性 SLA，最多支持 200 个进行中的请求，不支持 SSE。
- 自有域名和非 HTTP 发布需要 Cloudflare 账户及由 Cloudflare 管理的域名。
- SSH、TCP、RDP、SMB 需要客户端 cloudflared 代理，或另行配置 Cloudflare One/WARP 私网接入。
- GUI 连接页目前仅管理一个客户端会话；CLI 每个命令管理一个前台发布或连接进程，尚未提供 TUI 或云端删除命令。
- 已通过 183 项 .NET 自动化测试和 5 项发布包检查。Windows 上已验证本地代理生命周期和 ingress 配置；Linux x64 CLI 已在 Ubuntu/WSL 验证首次运行、监听归属、停止信号、进程回收和端口释放。
- 真实远端业务、Access 策略、Linux GUI、ARM64 及 macOS 仍需相应环境验证。本地监听就绪不能代替远端登录或业务操作成功。

后续计划与具体记录见 [todo.md](todo.md)、[非 HTTP 验证记录](docs/NON_HTTP_VALIDATION.md) 和 [架构说明](docs/ARCHITECTURE.md)。

### Cloudflare API 限流

启动时出现 `429 Too Many Requests` 表示 Cloudflare 管理 API 限流，并不说明 cloudflared 更新损坏了凭据。命名隧道查询和账户验证使用服务端名称过滤，应用内的 cloudflared 管理命令串行执行。

收到 429 后，应用报告错误，不增加本地冷却时间，也不自动重试。下一次手动操作会在当前命令完成后发送新请求，Cloudflare 仍可能因其限流策略拒绝请求。已运行的隧道不受影响，凭据和服务配置会保留。

随包组件声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
