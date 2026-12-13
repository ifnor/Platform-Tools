# 系统远程桌面服务管理

GUI：发布服务 → 服务端管理 → 远程桌面 RDP。检测不需要 CF 登录；执行前显示来源、影响与命令。系统操作与隧道生命周期独立，退出应用或停止映射不会关闭系统远程桌面。

## Windows

- 检测系统版本、TermService、连接开关、组织策略、NLA 和实际 RDP 端口。支持专业版、企业版、教育版及 Server 系列；Home 不提供服务端，不安装版本限制绕过补丁。
- “允许远程连接（NLA）”要求网络级别身份验证，然后允许新连接并启动 TermService；使用已有系统账号及远程登录权限，不创建账号或设置密码。被禁用的系统服务不自动解除禁用。
- “禁止新连接”仅关闭新 RDP 连接入口，不强停 TermService、不注销现有桌面会话。保留 NLA 和防火墙配置。
- 组织策略控制的连接开关不能由应用覆盖；CIM 方法失败或操作后状态不符合要求时报告错误。
- 不自动新增防火墙规则。已有规则决定局域网能否连接；本机 CF 隧道使用本机端口。服务状态与连接开关不是 TCP 连通性、账号授权或交互桌面登录的验证。
- 运行后“创建映射”预填检测到的源站端口；连接端默认建议 13389。账号需具备远程登录权限，密码/NLA 登录由远程桌面客户端处理。

## Ubuntu / Debian

- 需要 systemd，按需通过系统 APT 源安装 `xrdp` 与 `xorgxrdp`，保留已有配置。安装器可能启动服务或设置开机启动。
- 同时检测 `xrdp.service` 和 `xrdp-sesman.service`；两者 active 才显示运行。会话管理服务异常时仍可停止 xrdp 监听。
- 启动操作请求启动两个单元；停止操作只请求停止 xrdp，不主动终止 sesman 或注销会话，但现有连接可能中断。
- 检查 `/usr/share/xsessions/*.desktop`，缺少 X11 会话时提示配置桌面。此检查不验证桌面兼容性、用户权限或登录成功。当前不会自动安装/替换桌面环境。
- 映射源站默认 `rdp://127.0.0.1:3389`。修改过 `xrdp.ini` 端口时须在映射中填写实际端口。WSL 的桌面会话仍需单独配置。

## CLI

```bash
./platform-tools service --type rdp --action status
./platform-tools service --type rdp --action install
sudo ./platform-tools service --type rdp --action install --apply
sudo ./platform-tools service --type rdp --action start --apply
sudo ./platform-tools service --type rdp --action stop --apply
```

不带 `--apply` 的修改命令仅输出计划。Windows 使用管理员终端；组件已存在时 `install` 不做修改，启用操作使用 `start`。Windows 的 `stop` 对应禁止新连接。

## 2026-10-07 验证

- Release 测试 255 项通过，其中 RDP/CLI 新增 12 项：Home 拒绝、组织策略、NLA、保留防火墙、禁止新连接、后置状态、xrdp 部分故障、缺少桌面及只读计划。
- Windows 实机只读检查：Professional，端口 3389，NLA on，新连接禁止；未启用/停用实际 RDP。通过本机 CIM 元数据核对 NLA 方法参数。
- Linux x64 自包含 CLI 在 Ubuntu/WSL 查询状态、生成安装计划通过：未安装 xrdp，未检测到 X11 会话。
- Windows GUI 使用独立空配置检查 SSH/RDP 切换、真实状态显示及按钮启用/禁用；仅执行只读检测，未点击系统修改操作。
- 实际安装 xrdp、Windows/Ubuntu 桌面登录、认证拒绝、重连与既有会话保护仍待实测。模拟命令测试不代替这些验收。

参考：[Microsoft RDP 支持与前置条件](https://learn.microsoft.com/en-us/windows-server/remote/remote-desktop-services/remotepc/remote-desktop-allow-access)、[SetAllowTSConnections 语义](https://learn.microsoft.com/en-us/windows/win32/termserv/win32-terminalservicesetting-setallowtsconnections)、[xrdp 官方项目](https://github.com/neutrinolabs/xrdp)。
