# 本地 FTP 服务

提供实际 FTP 服务，不生成文件分享页面。入口：**发布服务 → 服务端管理 → FTP…**。

## 使用与生命周期

1. 点击“安装 FTP 依赖”，查看版本、来源、SHA256 后下载。无需管理员权限。
2. 选择专用共享目录，填写独立 FTP 用户名和至少 12 个字符的密码。不是系统账号，不支持匿名登录。
3. 控制端口默认 2121，被动端口默认 30000–30009。默认只读；勾选写入后允许上传、覆盖、重命名和删除。
4. 启动后使用 FTP 客户端连接 `127.0.0.1:2121`，选择被动模式。关闭管理窗口后仍运行，可重新打开该窗口停止；退出应用会停止服务和正在进行的传输。

当前一个 GUI 进程管理一个 FTP 实例。配置只在本次应用会话中保留，密码不写入磁盘、不进入分享码或子进程命令行。重新启动服务需重新输入密码。子进程使用自身环境变量接收凭据，并清除继承的 rclone 配置、认证代理和 Cloudflare 环境变量；同一系统用户/管理员仍可能检查进程内存和环境。

仅监听本机回环地址；不会创建系统账号、系统服务或防火墙规则。Windows 若弹出 Rclone 网络放行提示，本机测试不需要放行公共/专用网络，可手动取消。

## CLI

```bash
./platform-tools ftp --action status
./platform-tools ftp --action install          # 只显示固定版本和安装计划
./platform-tools ftp --action install --apply  # 下载并校验
./platform-tools ftp --action start --root /srv/ftp --user alice --check

# 在私有 Bash 终端输入密码，避免放入命令历史和参数
read -rsp 'FTP password: ' PLATFORMTOOLS_FTP_PASSWORD; echo
export PLATFORMTOOLS_FTP_PASSWORD
./platform-tools ftp --action start --root /srv/ftp --user alice \
  --port 2121 --passive-ports 30000-30009
unset PLATFORMTOOLS_FTP_PASSWORD
```

增加 `--writable` 才允许修改文件。`--check` 仅校验非敏感配置，不下载依赖、不读取密码、不监听端口。实际启动前必须安装依赖。进程前台运行，Ctrl+C / Linux SIGTERM / SIGHUP 关闭本实例；不影响其他 FTP 服务。多个 CLI 实例须使用不重叠的控制和被动端口。端口范围使用包含两端的语义，最多 100 个，全部需在 1024–65535。

## 依赖与完整性

固定使用 [rclone v1.75.1](https://github.com/rclone/rclone/releases/tag/v1.75.1)，[MIT 许可证](https://github.com/rclone/rclone/blob/v1.75.1/COPYING)。当前支持 Windows/Linux x64/ARM64；ARM64 清单已接入，原生运行尚未验收。

- 下载清单的大小与 SHA256 固定在代码中，来自官方 GitHub release 元数据，不从镜像动态获取可信校验值。
- 复用 GitHubTransfer：GitHub 原站失败后依次尝试已有四个镜像。每个通道都执行相同校验，不降低验证要求。
- 保存于应用配置目录下 `dependencies/rclone/1.75.1/<平台>`。下载至独立临时目录，只提取匹配的二进制条目，完成后原子移动。保留官方 ZIP（包括其原始文档）。
- 启动前重新验证 ZIP 固定哈希以及已安装二进制与 ZIP 内二进制的一致性。已安装且有效时复用；校验失败不会自动覆盖可能正在使用的文件，需用户先移走无效目录再重装。
- 不读取用户 rclone 配置，不启用 rclone RC 或远程存储。禁用链接跟随和 VFS 磁盘缓存。FTP 目录不能包含该依赖目录。根目录自身及其父目录不能是符号链接/目录联接。

## 当前边界

- **FTP 是明文协议，当前只支持回环监听。** 不支持局域网监听或公网 FTP 发布。
- FTP 有控制和数据连接，单条 CF TCP 映射不能提供完整 FTP。应用没有 FTP 发布按钮；CLI 明确拒绝 `publish --url ftp://...` / `ftps://...`。手动把 FTP 控制口当成普通 TCP 发布也不代表 FTP 可用。
- **FTPS 未开放。** 固定依赖的隐式 TLS 控制连接成功，但标准 Python FTP_TLS 客户端的 `PBSZ 0` 返回 550，未通过加密数据通道测试，因此移除了证书配置和 FTPS 启动入口。SFTP 是另一个协议，由 SSH 提供，不能替代 FTPS 验收。
- 未实现多账号、连接数限制、上传配额、原子上传、上传续传保证、后台守护、开机启动及依赖升级/卸载。失败或中断上传可能留下部分文件，覆盖/删除权限仅在写入模式开启。
- 使用进程账号的文件系统权限；专用共享目录内普通文件均可访问（包括隐藏文件），不是 OS 沙箱。不要把账号目录或凭据目录作为共享根目录。

## 验证记录（2026-10-07）

- Windows x64：实际下载、完整性验证和复用；错误密码拒绝；目录列表；8 MiB 下载、上传后 SHA256 一致；下载 REST 续传；重命名、删除、建/删目录；只读拒绝 STOR/DELE/RNTO/MKD；路径越界和根目录外目录联接拒绝；Ctrl+C 后控制端口释放。
- 固定 FTP 依赖的被动端口上界为不包含端点，应用已转换成包含端点的配置语义，避免只选单个端口时触发依赖异常。
- 自动化测试覆盖配置校验、密码/参数分离、命令环境隔离、依赖校验失败、二进制变更、安装复用、禁止 ZIP 路径提取和 CLI 预检/发布限制。
- 当前 Release 自动化测试 **275 项通过**。Ubuntu/WSL 的 Linux x64 自包含 CLI 完成真实依赖安装、8 MiB 读写/哈希、下载续传、只读与错误密码、符号链接/越界拒绝、单个被动端口、端口冲突和 SIGTERM 后监听释放。
- GUI 已编译，原生界面检查暂被 Windows Rclone 防火墙授权提示阻挡；没有自动点击安全授权，完整 GUI 启停仍待验收。
- 回归脚本：[FTP 客户端](../scripts/test-ftp-client.py)、[Linux 生命周期](../scripts/test-ftp-linux.py)。只允许对独立测试目录执行，读写测试会创建/覆盖/删除测试文件。

参考：[rclone FTP 服务](https://rclone.org/commands/rclone_serve_ftp/)、[固定版本实现](https://github.com/rclone/rclone/blob/v1.75.1/cmd/serve/ftp/ftp.go)。
