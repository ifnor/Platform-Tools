# 非 HTTP 映射验证记录

日期：2026-09-29。环境：Windows 11 x64，.NET SDK 10.0.401，cloudflared 2026.9.1。

## 已执行

- Release 配置构建及 158 项自动化测试通过。测试包括启动等待、超时、取消、异常退出、重复连接、停止失败重试、端口占用、监听归属、日志限制、协议命令、分享兼容和源站检测。
- Windows 上通过 IP Helper 检查监听归属，并确认检查不会向该监听发起连接。
- 用真实 cloudflared 分别校验 SSH、RDP、SMB、TCP ingress，四项均返回 `OK`。
- 在独立的 `artifacts/non-http-smoke/config` 配置下打开桌面应用，导入 `tests/fixtures/demo.ptlink`；没有使用用户登录凭据或发布云端资源。
- 填写 SSH 测试用户名，核对实际端口与稳定的 `HostKeyAlias` 命令。
- 启动真实 SSH 本地代理，确认 `127.0.0.1:2222` 归属于该子进程；界面显示代理就绪并锁定端口和导入操作。
- 人为终止本次测试代理，界面显示退出码并恢复开始连接、导入及端口编辑；再次连接成功。
- 只有客户端代理运行时关闭窗口，出现退出确认；确认后应用和子进程退出，本地端口释放。

自动化测试使用以下命令。测试阶段获取自包含运行时包时停滞，因此使用框架依赖构建；后续已补齐运行时依赖并完成 Windows x64 自包含打包。

```powershell
dotnet test PlatformTools.slnx -c Release -p:NuGetAudit=false -p:SelfContained=false -p:PublishSingleFile=false
```

- 桌面服务编辑器验证：切换到数据库/TCP 后禁用临时地址；选择 PostgreSQL 后源站为 5432，建议连接端口为 15432。
- 生成 `artifacts/PlatformTools-0.3.10-win-x64-portable.zip`，内含 .NET 10.0.12 与已验证的 cloudflared 2026.9.1。解压后逐项比对发布文件的 SHA256，检查不含配置或凭据，并生成 ZIP 的 `.sha256` 校验文件。
- 从解压目录使用独立配置启动自包含程序，确认窗口正常显示，应用版本为 0.3.10，cloudflared 版本识别正常。

## 尚待真实环境验收

| 场景 | 当前状态 |
| --- | --- |
| SSH 登录、命令执行、SFTP | 本地直连及 Cloudflare 临时公网隧道已通过（2026-10-06，见下）；固定域名发布与 Access 策略仍待验收 |
| RDP 远程登录、重新连接 | 未连接真实源站 |
| SMB 列目录、读写、大文件和端口适配 | 未连接真实源站；Windows 自定义端口取决于客户端能力 |
| MySQL/PostgreSQL 查询、数据库 TLS | 未连接真实源站 |
| 公开及受保护模式、Access 拒绝/过期/重登 | 未使用真实域名与 Access 策略 |
| macOS/Linux 监听检测及应用客户端 | Linux x64 CLI 已在 Ubuntu/WSL 验证真实 cloudflared 本地监听与退出；Linux GUI、ARM64、macOS 待补 |
| 长时间空闲、网络中断和业务会话恢复 | 待真实链路测试；本轮不承诺透明恢复业务会话 |
| 自包含发布打包 | Windows x64 0.3.10 便携包及解压启动已验证；其他平台待验证 |

以上本地监听与配置检查不构成远端业务连接成功的证明。后续验收应记录系统、客户端/cloudflared 版本、源站类型、访问模式、具体步骤和实际结果。

## 2026-10-06：Windows → Ubuntu 本地 SSH 实测

源码提交：`e7de3fb`。客户端：Windows OpenSSH 9.5p2。服务端：WSL2 Ubuntu 26.04 LTS，OpenSSH 10.2p1 Ubuntu-2ubuntu3.6。项目代理：cloudflared 2026.9.1。

在 Ubuntu 用户缓存中的独立测试目录解压官方 OpenSSH 服务端及依赖，以普通用户启动临时 `sshd`，仅监听 `127.0.0.1:22022`。使用独立 Ed25519 客户端密钥、服务端主机密钥、authorized_keys 和 known_hosts；禁用密码认证。没有安装系统 SSH 服务、修改现有 SSH 配置或创建 Cloudflare 云端资源。

业务测试链路为 **Windows OpenSSH → WSL localhost 转发 → Ubuntu sshd**，没有经过 `cloudflared access tcp` 或 Cloudflare 公网隧道。

| 测试 | 实际结果 |
| --- | --- |
| Windows 密钥登录、执行命令 | 退出码 0，返回 `SSH_LOCAL_OK`、`ceshon`、`Linux` |
| 项目生成的 SSH 命令 | 调用当前 Core 的 `ShareProfile` 分享往返及 `ConnectionInstructions.Build`，使用生成的 HostKeyAlias、端口、用户名和回环地址成功登录 |
| 主机密钥校验 | 从本地生成的服务端公钥预置独立 known_hosts，启用 `StrictHostKeyChecking=yes`，未跳过验证 |
| 交互终端 | `ssh -tt` 执行 `test -t 0`，返回 `PTY_OK` |
| 短时空闲 | 会话空闲 10 秒后返回 `IDLE_OK`；不代表长时间空闲验收 |
| 连续重连 | 连续 3 次新建 SSH 会话，均返回 `RECONNECT_OK` |
| 错误客户端密钥 | 退出码 255，返回 `Permission denied (publickey)` |
| SFTP 上传、下载 | 8 MiB 随机文件往返成功，SHA256 完全一致 |
| Ubuntu SSH 客户端 | 使用相同测试身份连接本地 sshd，返回 `LINUX_CLIENT_OK` |
| Linux CLI SSH 配置预检 | 0.3.11 CLI 的 `publish --url ssh://localhost:22022 --hostname ssh.local.test --tunnel local-ssh-check --check` 成功，保留 SSH 源站与建议客户端端口 2222 |
| 当前 Core 源站检测 | `OriginProbe.CheckAsync` 确认测试 SSH 源站 TCP 端口可达 |
| 当前 Core 本地代理生命周期 | 独立数据目录与迁移标记下，真实 cloudflared 完成两轮 Ready → Stop；每轮停止后均可重新绑定监听端口 |
| 服务端清理 | 停止临时 sshd，Ubuntu 22022 端口不再监听，Windows 无法再次登录；删除 Ubuntu 服务端测试目录与授权密钥 |

SFTP 文件 SHA256：`B084B2A10044F5F1F05E1126F092CDCF5C77AABFB86105AD9BEFC272CA8A4288`。

测试中遇到的环境问题：独立解压的 sshd-session 需要 libwrap；补齐独立目录内的依赖后正常。由 WSL 复制到 Windows 的私钥继承了过宽的 NTFS 权限，Windows OpenSSH 拒绝加载；将该临时文件限制为当前用户访问后登录成功。这两项均为临时测试环境问题，本轮没有修改产品运行逻辑。

Windows 测试产物保存在被 Git 忽略的 `artifacts/ssh-local-20261006`。自动审批阻止删除该目录中的 `client_key`、`wrong_key`、`wrong_key.pub`，只返回 `blocked by policy`；这三个临时文件仍待手动删除，对应服务端授权已被移除。

**本节结论范围：** 已确认 Windows 到 Ubuntu 的真实 SSH 登录、命令执行和 SFTP 可用，项目生成的连接指令及本地代理生命周期也已实测。本节两个测试分开进行，本地测试本身不能证明公网链路；后续补测结果见下。Ubuntu → Windows SSH 服务端、长时间空闲本轮未测试。

## 2026-10-06：Cloudflare 公网 SSH 实测

Windows 和 Ubuntu 上使用现有登录凭据查询命名隧道，均返回 HTTP 429，无法完成固定域名发布验收。另一次通过 curl 从内存传递凭据查询域名的诊断请求被自动审批以 `blocked by policy` 阻止，未执行。因此改用 cloudflared 命令行创建临时公网隧道，验证真实 SSH 数据路径，没有修改现有固定域名服务或 DNS。

发布端命令为 `cloudflared tunnel --no-autoupdate --protocol quic --url ssh://127.0.0.1:22022`。测试用域名为 `pairs-commitment-that-causes.trycloudflare.com`，连接注册到 Cloudflare `den03`。该临时入口已随本轮测试结束停止，不是可继续使用的服务地址。

实际路径：

```text
Windows SSH/SFTP
  → 当前 Core 的 ClientConnectionService
  → cloudflared access tcp，监听 127.0.0.1:22023
  → trycloudflare.com 公网 WebSocket
  → Cloudflare edge
  → Windows 发布端 cloudflared（QUIC）
  → WSL localhost 转发，127.0.0.1:22022
  → Ubuntu OpenSSH
```

Windows 客户端通过测试辅助程序调用当前 `e7de3fb` Core，实现真实 `.ptlink` 导入、生成 SSH 命令和启动代理；没有用本地 TCP 转发替换 cloudflared。另行运行已发布的 Linux CLI 0.3.11，通过同一 `.ptlink` 在 Ubuntu 监听 `127.0.0.1:22024`，其 SSH 流量同样经过公网 Cloudflare。

| 场景 | 实际结果 |
| --- | --- |
| Windows 公网密钥登录、命令执行 | 退出码 0，返回 `CF_PUBLIC_SSH_OK`、`ceshon`、`Linux` |
| 主机密钥验证 | 预置独立 known_hosts，使用项目生成的 HostKeyAlias，`StrictHostKeyChecking=yes` |
| 交互终端 | `ssh -tt` 返回 `PTY_OK` |
| 短时空闲 | 空闲 10 秒后返回 `IDLE_OK` |
| 连续重连 | 连续 3 次新建公网 SSH 会话成功 |
| 错误 SSH 密钥 | 返回 `Permission denied (publickey)`，退出码 255 |
| SFTP 公网上传 | 8 MiB 随机文件上传完成，直接读取 Ubuntu 源站文件确认 SHA256 与 Windows 原文件一致 |
| SFTP 公网下载与续传 | 首次下载因测试辅助程序的 8 分钟总时限中断；重启 Core 代理后用 SFTP `get -a` 续传，最终文件为 8,388,608 字节且 SHA256 一致 |
| Linux CLI 公网 SSH | 返回 `LINUX_CLI_CF_SSH_OK`；发送 SIGTERM 后 CLI 退出码 0，22024 端口释放 |
| 清理 | Windows 客户端代理、发布端隧道与 Ubuntu 临时 sshd 已停止；测试端口释放，Ubuntu 临时目录及服务端授权已删除 |

完整文件 SHA256：`F730D4B81A811EFBA9A3A5CEB333086394D7E402E7880D91A2552357A6D1A4B4`。首次下载中断来自辅助程序时限，不是一次自然网络故障；恢复是 SFTP 客户端重新连接并续传，不是应用透明恢复原 SSH 会话。公网传输明显慢于本地，未据此作吞吐性能或长期稳定性承诺。

本轮水牛云全局 TUN 保持启用，未修改代理配置。Windows 产物在被 Git 忽略的 `artifacts/ssh-cf-20261006`，包括测试日志、文件和临时客户端密钥；由于前次自动审批阻止 Windows 密钥删除，仍需手动清理 `client_key`、`wrong_key`、`wrong_key.pub`。对应 Ubuntu 授权已删除。

**结论：** 当前 SSH 客户端代理路径（`ssh` 配置 → `access tcp` → 公网 → `ssh://` 源站）已实际完成登录、命令执行和 SFTP。发布端本轮由独立 cloudflared Quick Tunnel 命令启动；应用仍限制非 HTTP 服务使用固定域名，未新增或承诺 SSH 临时发布功能。应用固定域名发布全流程、Cloudflare Access 允许/拒绝/重登、长时间空闲、Ubuntu → Windows SSH 服务端仍待单独验收。

## TUN 环境说明（2026-10-06）

本机水牛云内核包含 Mihomo，活动配置为 `mode: global`、TUN 已启用、`find-process-mode: always`。系统 DNS 将 Cloudflare edge 域名解析为 TUN 的 `198.18.*` Fake-IP。本轮连接日志中，HTTP/2 到 edge 的 TLS 握手返回 EOF，QUIC 则成功注册到 `den03`。这些现象只能说明当前网络路径的实际表现，不能仅凭 429 或 EOF 就断定故障由 TUN 引起。

若希望只让 Cloudflare Tunnel 直连，需由代理客户端实施进程分流。Mihomo 使用规则模式、保留 TUN，在规则顶部加入 `PROCESS-NAME,cloudflared.exe,DIRECT`；Linux 原生进程名为 `cloudflared`。全局模式不执行普通分流规则。若其他流量仍需全部代理，应将后续流量交给当前使用的代理组，不能直接切换到一个含其他分流规则的配置后声称其余行为不变。应用的软件更新、Access 管理 API 还可能由 `PlatformTools.exe` 本身发起，是否也直连应另行选择。

`NO_PROXY` 或清除 HTTP 代理环境变量不能保证绕过系统 TUN。本轮未修改水牛云的配置，也未验证直连网络可用性。规则语法和模式说明见 [Mihomo 路由规则](https://wiki.metacubex.one/config/rules/)及[全局配置](https://wiki.metacubex.one/config/general/)。
