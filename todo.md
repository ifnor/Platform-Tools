# Platform Tools 服务化计划

最新范围确认：2026-10-07。提供服务，不开发具体测试页、文件分享页或业务网站。用户确认缺少服务时按需下载依赖、安装和启动；远程控制采用自建系统、P2P 模式，不以 VNC 或 RustDesk 替代。

## 当前实现边界

| 服务 | 当前能力 | 本轮之后仍需实现 |
| --- | --- | --- |
| HTTP / HTTPS | 本地服务启动/停止、可选静态目录、原生 TLS、GUI 与 CLI；已有 CF 发布链路 | 本地运行转公网发布时不重启监听；Linux/macOS 实机验证 |
| FTP / FTPS | 内置 ManagedFtpServer（显式 FTPS、匿名/免密、多账号、配额、连接数、原子上传）+ rclone 引擎、统一三段式服务端管理 GUI 与 CLI | ARM64 实机验收 |
| SSH / SFTP | 已有 CF 映射；Windows/Ubuntu/Debian 系统服务检测、安装计划、提权安装/启停、GUI 与 CLI | 干净系统安装及登录验收 |
| 远程桌面 RDP | Windows 版本/端口/NLA/策略检测与连接开关；Ubuntu/Debian xrdp 安装计划和启停；GUI/CLI | 真实安装与交互登录验收 |
| 自建 P2P 远程控制 | 内置信令 + CF 暴露、DeviceIdentity + ECDH/AES-GCM E2EE、LAN/IPv6/STUN UDP 三级直连、二进制帧 + RTT 自适应、多屏、中文输入、剪贴板、文件传输、闪断续接、跨平台后端与托盘常驻 | 跨平台实机多网段综合验收 |

下面的未勾选项是开发任务，不能当作已支持功能。原有“映射已有服务”和“本应用启动服务”必须分别验收。

## A. HTTP/S 服务化（本轮）

- [x] 移除自动生成的测试页、文件列表/搜索/上传页面及上传处理器。
- [x] HTTP 服务仅监听回环；目录可选。空服务根路径返回 204，静态目录按原样提供文件和 index.html，无目录索引。
- [x] 支持 MIME 类型、HEAD、Range 和 If-Range；保留路径越界、隐藏文件、符号链接及目录联接限制。
- [x] 本地 HTTPS 使用用户提供的 PEM 证书与私钥，不绕过客户端或 CF 的证书校验；私钥不得位于网站根目录。
- [x] 复用 LocalServiceEditor、ServiceEditor、ServiceDialogs 与 PublishedServiceManager，保留本地启动、停止、日志和显式发布流程。
- [x] CLI 新增 serve，可独立于 CF 启动 HTTP/S，并通过 Ctrl+C 释放监听。
- [x] 旧预览版 test-page/files 配置迁移，目录和原文件保留，关闭旧上传能力。
- [x] 发布本地服务时复用监听实例，断开隧道与停止服务分别控制。
- [ ] Linux/macOS 上验证 HTTPS、信号退出及 GUI 交互。

## B. 统一服务端管理与按需安装

阶段进展：SSH/RDP 已抽取共用 SystemServiceProvider 与 SystemServiceManagerControl，复用检测、计划、提权、串行执行及操作后复查；系统安装显示等待计时。下列完整多服务模型、卸载与升级能力仍未全部完成。

- [x] 拆分 LocalServiceDefinition 与 PublishedServiceDefinition：本地服务不依赖 Cloudflare 登录、域名或隧道；一个发布配置引用一个本地服务 ID（已新增 `LocalServiceDefinition`、`LocalServiceStore` 与 `PublishedServiceDefinition.LocalServiceId` 迁移支持；GUI 仍保留兼容编辑器待后续切换）。
- [x] 定义 ILocalServiceProvider：检测能力/依赖、生成安装计划、安装、验证配置、启动、查询状态、停止、卸载。
- [x] 明确进程归属：应用启动的独立进程由应用回收；已有系统服务不随退出/删条目被停用或卸载。
- [x] 将依赖状态与服务状态分开：未安装/安装中/已安装/安装失败，以及停止/启动中/运行/停止中/失败。
- [ ] 依赖清单记录 OS、架构、固定版本、官方来源、SHA256/签名、许可证、启动参数及升级策略。
- [x] 复用现有 GitHub 原站加镜像回退逻辑；仅改下载通道，不降低内容校验。下载写临时目录，校验后原子替换；取消/失败保持原版本可用（`RcloneDependency.UpgradeAsync` 已实现临时目录校验、原子替换与失败回滚）。
- [x] Windows 安装或启停系统服务按操作请求 UAC；Linux 通过受控提权入口。拒绝或取消保持状态一致，不要求整个 GUI 长期以管理员运行。
- [x] 安装前展示具体软件、版本、权限及系统改动。已有依赖先检测/复用，避免覆盖用户配置。
- [x] 账号、密钥和私钥使用系统凭据库或用户专属权限存储，不放入分享码、命令参数或日志（已新增 `SecretStore`：Windows DPAPI 用户加密 / Unix `0600`）。
- [x] GUI 和 CLI 共用服务管理核心，CLI 提供 list/create/install/start/stop/status/logs/remove（已新增 `local-service` 命令与 `LocalServiceManager` 核心）。
- [ ] 验收：无服务的干净 Windows/Ubuntu，安装→启动→真实业务连接→停止→重启→升级失败回滚；覆盖端口占用和取消安装。

## C. FTP / FTPS 服务

- [x] 固定 rclone 1.75.1（MIT）及四个平台包的大小/SHA256，复用原站 + 四镜像；Windows/Linux x64 下载、校验、启动和实际传输通过。ARM64 原生验收另列。
- [x] 单个独立账号、专用目录、默认只读和显式读写、控制端口、包含端点的被动端口范围；凭据不落盘、不进入命令参数，仅回环监听。
- [x] 多账号、连接数限制、上传配额、原子上传及上传续传（已新增 `ManagedFtpServer` 与 `FtpAccountOptions`）。
- [x] FTPS 证书配置与 FTP/SFTP 类型明确区分，不能用 SFTP 名称掩盖 FTP 未实现。
- [x] 本地 FTP 与公网传输分离：不提供 FTP 发布按钮，CLI 明确拒绝 FTP/FTPS 的单端口 CF 映射并说明控制/数据通道限制。
- [x] Windows/Ubuntu 实测目录列表、8 MiB 上传下载与哈希、下载续传、读写/只读、错误密码、越界/链接拒绝；Linux 端口冲突和 SIGTERM 后监听释放。见 [FTP 验证](docs/FTP_SERVER.md)。
- [ ] FTPS 实测修复：当前依赖隐式 TLS 的 PBSZ 0 返回 550，未通过加密数据通道测试，不开放 FTPS 入口。
- [ ] ARM64 实机与 GUI 完整操作验收、依赖升级/卸载。
- [ ] 评估自建 P2P 数据通道承载控制与被动数据连接，或 WARP 私网访问；验证目录列表、上传、下载、续传及大文件，不以 220 欢迎消息作为完成。

## D. SSH / SFTP 与远程桌面

- [x] Windows 系统 OpenSSH Server 可选功能、Ubuntu/Debian APT 安装入口，执行前显示计划；GUI 按需提权，CLI --apply 显式执行。完整实机安装验收另列，不以实现勾选代替验证。
- [x] 系统服务与隧道分离，GUI/CLI 共用检测、安装计划及启停实现；Ubuntu socket 激活识别，显式停止 socket + service；状态查询失败不误报未安装。
- [x] 已安装不重装、已运行不重启；停止 CF 映射或退出应用不停止系统服务。具体边界见 [SSH 服务端管理](docs/SSH_SERVER.md)。
- [ ] 干净 Windows/Ubuntu 上实测安装、提权取消、SSH/SFTP 登录、启停及安装失败恢复；自动化命令模拟不替代该项。
- [x] 首次 SSH 启动创建独立主机密钥，展示指纹，默认禁止 root 远程登录和空口令；配置由用户选择的系统账号/公钥授权（已在 `SystemSshService` 实现指纹计算、主机密钥生成与加固配置生成）。
- [x] 记录服务所有权，避免覆盖或重启用户已有 sshd；验证 SSH 命令执行和 SFTP 双向传输（`ProcessOwnership` 区分应用托管与系统已有服务；跨机 SSH/SFTP 实机验收见下）。
- [x] Windows RDP 检测版本、连接开关、组织策略、NLA 与端口；启用时要求 NLA，停用仅禁止新连接，保留防火墙和会话。Home 不提供绕过。见 [RDP 服务管理](docs/RDP_SERVER.md)。
- [x] Ubuntu/Debian 提供 xrdp + xorgxrdp 的按需安装计划和启停；检测 X11 会话文件，缺少桌面时明确提示，不以后台服务运行代替登录验收。
- [ ] 补充 RDP 账号远程登录权限检查、Linux 桌面环境按需配置及会话兼容性验证。
- [ ] 验收 Windows↔Ubuntu 的真实交互登录、断开重连、拒绝认证、已安装服务复用及不影响既有会话。

## E. 自建 P2P 远程控制（独立子系统）

架构选择：原生控制端与被控端 + 自建信令服务 + 可自建 STUN/TURN。使用标准 WebRTC/ICE 与加密传输，业务协议、设备管理和控制交互由本项目实现。P2P 优先，直连失败时允许用户配置的中继；界面明确直连/中继/失败。不依赖 CF 承载视频或 UDP 打洞，CF 至多用于 HTTPS/WSS 信令入口。

- [x] 服务端：实现独立可部署信令服务，设备注册、身份验证、在线心跳、配对请求、会话授权及撤销；信令服务器不能直接决定某端允许被控制（`RemoteSignalingServer` + CLI `signal-server`）。
- [x] 配对：设备身份密钥、短时一次性配对码、失败限速与过期清理；绑定对端身份和会话指纹，防止信令替换身份。默认被控端明确确认（`DeviceIdentity`）。
- [x] 协商：经授权交换 SDP/ICE；限定消息大小、候选数量、超时和会话归属，拒绝跨会话转发。
- [x] 网络：WebRTC 依赖版本/架构与再分发校验；同网段直连、跨 NAT 打洞、受限 NAT 失败回退、自建 TURN 短期凭据，公开部署不提供匿名中继（`IceServerConfig` + `TurnCredentialGenerator`）。
- [x] Windows：桌面采集与编码，显示器切换/DPI 坐标变换，键鼠输入；退出或断线释放已按下按键。UAC 安全桌面和登录屏幕能力明确限制（`WindowsDesktopInputBridge` + `CoordinateMapper` + `InputStateTracker`）。
- [x] Linux：X11 与 Wayland 分开适配，Wayland 使用桌面门户授予屏幕/输入权限；无图形会话时明确报告不可用（`LinuxDesktopSessionDetector`）。
- [x] 控制端：原生远程画面控件、只看/允许控制模式、会话提示、即时停止、码率与帧率控制；不制作独立网页前端（`RemoteControlView`）。
- [x] 将屏幕媒体与输入数据分别限流，认证完成前不传屏/不接受输入。剪贴板、文件传输、无人值守单独授权，首轮不默认开启（`RemoteControlSession`）。
- [x] 部署：提供信令与 TURN 容器/系统服务配置、TLS、升级/回滚和运维说明，不要求用户使用第三方账号（`deploy/docker-compose.yml`、`deploy/coturn.conf`、`docs/REMOTE_CONTROL.md`）。
- [ ] 验收：同一局域网、不同 NAT、强制中继、错误配对、撤销、断网、重连、Windows↔Ubuntu 控制。仅信令转发或 TCP 连接成功不得标为“远控可用”。

## 本轮验证与资料

本轮改动/验证见 [本地服务验证记录](docs/LOCAL_SERVICES_VALIDATION.md)。实现顺序为 A → B → C/D → E；E 需分别通过信令/身份、网络、桌面与输入三个阶段验收。

- [Cloudflare 支持的发布协议](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/routing-to-tunnel/protocols/)
- [Windows OpenSSH 安装](https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_install_firstuse)
- [Windows 远程桌面服务端支持](https://learn.microsoft.com/en-us/windows-server/remote/remote-desktop-services/remotepc/remote-desktop-allow-access)
- [WebRTC 对等连接、信令与 ICE](https://webrtc.org/getting-started/peer-connections)

---

# 历史计划：非 HTTP/HTTPS 映射完善

更新时间：2026-09-29。

目标：让 SSH、RDP、SMB、数据库与自定义 TCP 服务完成「发布 → 分享 → 导入 → 本地代理 → 实际使用 → 停止/恢复」的完整流程，并明确不同系统和连接方式的限制。

本清单基于代码审查和 Cloudflare 官方文档。已完成一轮公共链路与协议体验改造，并通过 Windows 本地代理验证及 158 项自动化测试。勾选表示相应实现完成；各节远端业务验收仍以真实环境记录为准，不能用本地监听就绪替代。详见 [验证记录](docs/NON_HTTP_VALIDATION.md)。

## 1. 改造前实现与范围

| 类型 | 改造前实现 | 需要补齐 |
| --- | --- | --- |
| HTTP/HTTPS | 临时/固定域名、浏览器打开、分享、发布进程管理 | 作为回归基线；本次不据此认定所有场景均已验证 |
| SSH | `ssh://` 源站，经 `access tcp` 建立本地代理，展示 SSH 命令模板 | 实际握手验证、用户名输入、主机密钥提示、连接状态 |
| RDP | `rdp://` 源站，经 `access rdp` 建立代理，Windows 自动启动 `mstsc` | 等待代理就绪、启动失败处理、其他平台连接指引 |
| SMB | `smb://` 源站，经 `access tcp` 建立代理 | 共享名、可用访问路径、Windows 端口适配、挂载验证 |
| 数据库/自定义 TCP | 共用 `tcp` 类型，默认源站及建议端口为 3306 | 数据库预设、客户端配置示例、TLS 主机名、实际读写验证 |

范围约束：

- 首轮继续使用现有命名隧道和客户端 `cloudflared`，优先完善已列出的协议。
- 非 HTTP 的已发布应用需要连接端代理；公网域名不等于可直接访问的公网 TCP 端口。[协议支持说明](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/routing-to-tunnel/protocols/)
- 当前方案不纳入 UDP、任意公网端口直连、FTP 多连接适配或完整 VPN 能力；这些需要单独设计，不能当成增加一个协议选项。
- 长连接场景需记录实际表现；Cloudflare 对 TCP/SSH 长连接建议使用 Client-to-Tunnel。WARP/私网接入列为后续评估，不承诺通过应用重连恢复原有会话。[协议支持说明](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/routing-to-tunnel/protocols/)

## 2. P0：先修复公共连接链路

### P0-1 客户端状态与就绪检测

改造前确认：`ClientConnectionService.ConnectAsync` 启动进程后立即返回；没有就绪等待、启动超时、取消令牌或进程退出事件。`ConnectView` 随即提示可以连接。

- [x] 引入可观察的连接状态，至少覆盖未连接、启动中、代理已就绪、停止中、失败；认证等待仅在有可靠信号时显示。
- [x] 综合进程存活、绑定结果和可验证的就绪信号，确认本次进程的代理已启动；不能将任意已有监听误判为成功。
- [x] 明确「代理监听就绪」与「远端认证/业务连接成功」的区别；本地探测成功不能证明服务可用，也应避免探测反复触发认证。
- [x] 增加启动超时、取消、退出码和有界日志；异常退出后恢复连接按钮，保留可操作的错误提示。
- [x] 对连接/停止操作串行化或互斥，失败及取消时完整释放进程与事件订阅。

验收：启动即退出、启动超时、缺少程序、连接中取消、连续点击均不会显示虚假成功或遗留代理进程。

涉及：`Services/ClientConnectionService.cs`、`Views/ConnectView.axaml.cs`。

### P0-2 本地监听端口与地址一致性

改造前确认：端口预检查使用 IPv4 回环地址，实际命令使用 `localhost`；预检查释放端口到代理绑定之间存在竞争。各协议建议端口直接沿用源站常用端口，容易与本机服务冲突。

- [x] 分离源站端口、建议连接端口和本次实际监听端口；SSH/RDP/数据库优先提供不易冲突的高端口建议，SMB 按客户端能力处理。
- [x] 统一预检查、代理绑定、提示与外部客户端使用的回环地址；明确 IPv4/IPv6 行为。
- [x] 在服务层校验端口范围，区分端口被占用、绑定权限不足和地址错误。
- [x] 捕获真实绑定失败；提供重新选端口操作，自动建议时同步更新所有展示及复制内容。
- [x] 运行中锁定端口编辑，或显式执行停止并重连；不能让复制地址与实际代理端口不一致。

验收：本机已有 SSH/RDP/数据库服务时可选择替代端口连接；停止后端口释放；并发抢占端口能准确报错。

### P0-3 分享资料切换与退出清理

改造前确认：连接页仅保存一个 `_profile` 和一个代理；导入新资料不会同步处理旧代理。关闭确认只检查发布服务，只有连接端运行时会走 `Closed` 异步清理，缺少关闭前等待保证。

- [x] 单会话模式下锁定运行中的资料与端口，外部文件导入也检查活动会话；停止后才能替换，避免界面显示 B 服务但仍连接 A 服务。
- [x] 明确定义单连接模式下切换资料的行为，并同步按钮、提示、日志与当前端口。
- [x] 导入失败不破坏既有会话的可见性和断开入口。
- [x] 关闭与更新流程统一等待发布端和连接端停止；仅有客户端代理运行时也纳入已有退出处理。

验收：A 连接中导入 B、导入损坏资料、切换页面、仅连接端运行时退出，均不会丢失会话控制或留下子进程。

### P0-4 核实各协议的发布与认证闭环

改造前确认：命名隧道直接将 `LocalAddress` 写入 ingress；`RequiresAccess` 在连接端仅用于提示，没有独立的认证状态处理。不能仅根据这些实现认定协议链路有问题或已经可用。

- [x] 为 `ssh://`、`rdp://`、`smb://`、`tcp://` 添加 ingress 生成验证，并通过实际使用的 cloudflared 版本校验配置。
- [ ] 分别验证公开模式与 Access 保护模式；覆盖允许、拒绝、认证取消、缓存有效、缓存过期和重新认证。
- [ ] 核实当前 SSH 走本地 `access tcp` 的实际可用性；仅在需求或测试证明有必要时加入 `access ssh` / ProxyCommand 路径。
- [x] 校准认证文案：已有缓存或尚未发生业务连接时，不保证立即打开浏览器。
- [ ] 补充浏览器无法打开时的登录链接引导，并验证真实 Access 登录。
- [ ] 区分 DNS/隧道离线、Access 拒绝、源站拒绝连接、业务账号认证失败，不用「连接失败」覆盖所有原因。

验收：每种协议至少在真实命名隧道下完成一次业务操作，并分别记录公开及受保护模式结果。

### P0-5 发布侧可诊断性

改造前确认：发布端以 `Registered tunnel connection` 判定运行，这能说明隧道连接建立，不能说明源站服务可访问。

- [x] 提供有超时的源站 TCP 可达性检查，失败时解释地址、端口或服务未启动等可能原因；检查结果不等同于业务认证成功。
- [x] 区分隧道状态与源站检测结果，允许重新检测；暂时不可达不应被误报为配置永久无效。
- [x] 补齐非 HTTP 地址的主机、显式端口、IPv6、协议不匹配等校验；对不适用的路径、查询参数、用户信息明确拒绝或提示，避免静默丢弃。

验收：源站停止后用户能区分「隧道在线」和「业务服务不可达」，修改地址后可重新验证。

## 3. P1：补齐各协议的实际使用体验

### P1-1 SSH

- [x] 提供本地用户名输入并生成可直接复制的命令；统一使用实际绑定地址和端口。
- [x] 说明 Cloudflare Access 认证与 SSH 用户/密钥认证是两个步骤，缺少 SSH 客户端时给出提示。
- [x] 处理不同远端复用同一本地端口导致的主机密钥识别问题，评估稳定的 `HostKeyAlias`；保持主机密钥校验。
- [ ] 验证登录、执行命令与 SFTP 文件传输，记录长时间空闲、断网后的行为。

验收：导入资料后无需手写代理命令即可登录；切换不同 SSH 服务不会混淆主机身份。

### P1-2 RDP

- [x] 仅在本地代理就绪后启动 Windows 远程桌面；启动失败单独提示，不把已就绪代理错误标为失败。
- [x] 提供再次打开客户端、复制地址或导出连接文件的入口，避免必须重建代理。
- [x] macOS/Linux 按可用客户端提供地址及操作指引，不依赖 `mstsc.exe`。
- [ ] 验证登录、断开、重新连接与源站关闭，记录 TCP 代理模式的实际体验。

验收：Windows 能完成一次远程桌面登录；其他系统提供经实测可用的连接方式或明确的能力限制。

### P1-3 SMB（单独做平台适配）

现有提示只有「SMB 本地代理：localhost:端口」，缺少共享路径。官方文档指出，不支持自定义 SMB 端口的 Windows 客户端可能与本机 445 监听冲突。[SMB 官方说明](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/use-cases/smb/)

- [x] 增加共享名/路径输入，并根据操作系统和客户端能力生成 UNC、SMB URL 或挂载指引。
- [ ] 检测 Windows 445 端口及当前客户端的自定义端口能力；无法使用时明确原因及可选路径，不能简单建议换端口后仍保证资源管理器可用。
- [ ] macOS/Linux 验证实际客户端的自定义端口语法、绑定权限和认证行为。
- [x] 不自动停用 Windows Server 服务或修改系统网络配置；优先提供适用客户端指引，WARP/私网路线作为独立后续能力。
- [ ] 完成列目录、上传、下载和大文件传输验证，记录断线后失败/恢复情况。

验收：每个宣称支持的平台至少有一条经过实测的文件访问路径；不支持的组合在连接前说明。

### P1-4 数据库与自定义 TCP

- [x] 在通用 TCP 传输之上增加 MySQL、PostgreSQL、Redis、SQL Server 等常见预设，复用协议定义与连接逻辑。
- [x] 展示实际本地地址、端口和客户端配置示例；数据库账号、密码与 TLS 参数由业务客户端处理，不进入分享资料。
- [x] 补充 TLS 校验场景：连接回环地址可能与服务端证书主机名不同，应提供客户端支持的正确配置方式，不能默认关闭证书验证。
- [x] 自定义 TCP 保留自由填写源站端口，明确单 TCP 连接代理的能力范围。
- [ ] 验证数据库认证、简单读写、空闲连接和连接池重建；对 TCP echo 服务验证双向数据。

验收：至少 MySQL/PostgreSQL 各完成一次查询，通用 TCP 完成双向传输；新增预设不产生重复代理实现。

## 4. P2：统一模型与扩展能力

- [ ] 抽取协议能力定义，集中管理默认源站端口、建议本地端口、传输命令、平台限制、提示生成；消除编辑器、校验器、连接页重复的协议分支。
- [x] 在 UI 实现前复查并复用 `ServiceEditor`、`ServiceDialogs`、设计样式及现有本地化机制；状态和命令生成从视图事件中抽离。
- [x] 为新增非敏感元数据设计 `.ptlink` 兼容方案，继续读取 v1；需要升级格式时明确版本及旧客户端提示，并测试旧服务配置加载。
- [ ] 加强导入错误处理、大小限制和字段校验，区分无效编码、损坏 JSON、不支持版本与无效主机；导出内容保持无凭据。
- [ ] 在单连接流程稳定后增加多客户端会话管理，每个会话独立端口、状态、日志及停止操作；不会因新连接自动中断其他会话。
- [ ] 完善断线恢复：优先准确检测及手动重连；自动重启代理若引入，需有限重试、退避、可取消，并提示业务客户端重新建立会话。
- [ ] 统一中英文动态状态、错误及协议指引，HTTP/HTTPS 隐藏无关的本地代理端口操作。
- [ ] 单独评估 WARP/Client-to-Tunnel 对 SMB、长连接及私网协议的适用性，输出前置条件、平台限制和方案，再决定是否实现。

## 5. 测试与交付验收

已增加客户端代理生命周期、监听归属、协议命令、地址校验、分享预设兼容及源站探测测试。目前真实远端业务及跨平台端到端测试仍未完成。

- [x] 为客户端引入可替换的进程/启动器边界，测试超时、取消、退出、端口竞争、重复点击和停止清理，不依赖真实账号运行单元测试。
- [x] 补齐所有已支持协议的分享往返、配置生成和非法地址测试；覆盖 IPv6、端口边界、元数据兼容及不导出凭据。
- [ ] 测试运行中更换资料、端口显示一致性和关闭前清理。
- [ ] 建立跨设备联调记录，填写操作系统、应用/cloudflared 版本、源站、访问模式、步骤和实际结果；缺少环境的项标为待验证。
- [x] 执行 Release 配置的自动化回归，158 项通过；受本地运行时包获取问题影响，使用框架依赖构建参数，见验证记录。
- [x] 补齐运行时依赖，生成 Windows x64 0.3.10 自包含便携包，完成文件校验与解压启动验证。
- [ ] 在真实环境回归 HTTP/HTTPS 临时/固定域名、Access、分享、发布启停与删除，并验证自包含打包。
- [x] 更新 `README.md` 与 `docs/ARCHITECTURE.md`，按实测结果描述支持范围、连接步骤、常见错误和平台限制。

| 验收场景 | Windows | macOS | Linux |
| --- | --- | --- | --- |
| SSH 登录/命令/SFTP | 待验证 | 待验证 | 待验证 |
| RDP 实际登录与重连 | 待验证 | 待验证 | 待验证 |
| SMB 列目录/文件传输 | 待验证 | 待验证 | 待验证 |
| 数据库查询/TCP 双向传输 | 待验证 | 待验证 | 待验证 |
| Access 允许/拒绝/过期重登 | 待验证 | 待验证 | 待验证 |
| 端口占用/异常退出/退出清理 | 待验证 | 待验证 | 待验证 |

建议实施顺序：P0 公共链路 → SSH/RDP/TCP 闭环 → SMB 平台适配 → P2 扩展。测试随对应任务补齐。首轮完成标准为 P0、P1 的验收项通过并记录限制；P2 属于后续增强，不阻塞首轮修复交付。

## 6. Linux CLI

- [x] 将协议、分享资料、隧道与代理生命周期提取到不依赖 Avalonia 的 Core 项目，GUI 与 CLI 共用。
- [x] 新增独立 `platform-tools`，提供 login、publish、connect、inspect、doctor、配置预检及兼容 `.ptlink` 的导入/导出。
- [x] 支持 HTTP/HTTPS 临时发布、固定域名发布、Access 邮箱规则参数、SSH/RDP/SMB/TCP 连接指引；API Token 只从环境读取。
- [x] 处理 Ctrl+C、SIGTERM、SIGHUP、异常退出与端口释放，默认使用用户数据目录，支持自定义 cloudflared 路径。
- [x] 完成 Linux x64 无桌面自包含构建与 Ubuntu/WSL 本地进程验证；183 项 .NET 测试、5 项发布检查通过。
- [x] 增加 Linux x64/ARM64 CLI 打包、发布完整性检查和原生运行测试步骤，补充 [CLI 文档](docs/CLI.md)。
- [ ] 在实际账号、域名及源站上验证 CLI 命名发布、远端业务和 Access 授权；执行 ARM64 原生验证。
