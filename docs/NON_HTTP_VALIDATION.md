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
| SSH 登录、命令执行、SFTP | 未连接真实源站 |
| RDP 远程登录、重新连接 | 未连接真实源站 |
| SMB 列目录、读写、大文件和端口适配 | 未连接真实源站；Windows 自定义端口取决于客户端能力 |
| MySQL/PostgreSQL 查询、数据库 TLS | 未连接真实源站 |
| 公开及受保护模式、Access 拒绝/过期/重登 | 未使用真实域名与 Access 策略 |
| macOS/Linux 监听检测及应用客户端 | Linux x64 CLI 已在 Ubuntu/WSL 验证真实 cloudflared 本地监听与退出；Linux GUI、ARM64、macOS 待补 |
| 长时间空闲、网络中断和业务会话恢复 | 待真实链路测试；本轮不承诺透明恢复业务会话 |
| 自包含发布打包 | Windows x64 0.3.10 便携包及解压启动已验证；其他平台待验证 |

以上本地监听与配置检查不构成远端业务连接成功的证明。后续验收应记录系统、客户端/cloudflared 版本、源站类型、访问模式、具体步骤和实际结果。
