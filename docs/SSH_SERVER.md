# 系统 SSH 服务端管理

本功能管理系统 OpenSSH，与 CF 隧道生命周期分离。不创建业务页面、登录用户，不更换现有主机密钥或认证配置。

## 使用

GUI：发布服务 → 服务端管理 → OpenSSH 服务端 → 刷新状态 → 按需安装/启动。每次系统修改前显示来源、影响和具体命令，确认后由系统完成管理员授权。运行后可创建 SSH 映射：默认源站 ssh://127.0.0.1:22，连接端口 2222；已有自定义端口需自行修改。系统操作显示等待时间，进度条只表示处理中，不代表完成百分比。

CLI：`platform-tools service --action status|install|start|stop`。默认类型 ssh。安装/启停只生成计划，加 `--apply` 才执行；Windows 使用管理员终端，Ubuntu/Debian 使用 sudo。状态查询不提权，非法类型/操作在启动进程前拒绝。

## 实现与边界

- Windows 通过 Get-Service 检测 sshd，缺失时由 Add-WindowsCapability 安装 OpenSSH.Server。GUI 按需请求 UAC；拒绝授权、命令失败、安装要求重启分别报告。
- Ubuntu/Debian 需要 systemd，查询 ssh.service 和 ssh.socket。通过配置的 APT 源安装 openssh-server，保留已有配置；软件源信任由系统包管理器负责。GUI 需要 pkexec，CLI 使用 root/sudo。WSL 未启用 systemd 时报告检测错误，不当作未安装。
- 系统依赖由 Windows Update/APT 管理版本与完整性，不通过 GitHub 镜像安装系统组件。
- 检测错误不误报缺失；已安装/已运行时不重复安装/重启。masked 单元不自动解锁。操作后复查状态，不只凭退出码 0 声称就绪。
- 安装器可能创建主机密钥、防火墙规则、启动服务或启用开机启动。应用不额外修改监听地址、防火墙、账号、公钥和开机启动；监听范围取决于系统配置，可能包含局域网。
- 停止可能中断其他 SSH/SFTP 用户，并停止已安装的 ssh.socket。退出应用、停止隧道或删除映射不会停止或卸载系统 SSH。
- 系统操作开始后等待完成，不强杀 DISM/dpkg。GUI 执行时禁止重复操作和关闭。输出长度受限；不收集或保存 SSH 密码、私钥。
- 尚未实现卸载、管理用户/公钥、独立 sshd 实例、开机启动配置或远程安装。服务运行状态不等同于账号认证或公网链路成功。

## 验证

- 当前共 255 项 Release 测试通过（包括后续 RDP 扩展）。SSH 测试覆盖只读计划、检测异常、socket 激活、masked 单元、失败退出、错误后置状态、重启要求、取消和不支持的平台；修改系统的自动化测试使用模拟执行器。
- Windows 与 Ubuntu/WSL 的真实 CLI 查询和安装计划通过；Linux x64 自包含 CLI 已构建并运行。
- Windows GUI 已检查入口、安装状态、按钮禁用和操作计划显示。
- 用户在 GUI 手动确认的 Windows OpenSSH 安装已完成：安装进程退出，sshd 已注册，状态 Stopped / Manual。保留安装结果，未另行启动、停止或卸载。
- 完整的干净系统安装→SSH/SFTP 登录→启停验证仍待补充；已有 CF 公网验证不能替代本功能的安装验收。

参考：[微软 OpenSSH 安装](https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_install_firstuse)、[Ubuntu OpenSSH](https://ubuntu.com/server/docs/openssh-server/)。
