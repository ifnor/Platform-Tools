# 自建 P2P 远程控制架构与部署说明

## 架构概览
- **信令服务**：`platform-tools signal-server --bind 127.0.0.1 --port 9090`，负责设备 ECDSA P-256 身份验签、短时一次性配对码（含失败限速与过期清理）、会话指纹绑定、被控端明确授权确认及有界 SDP/ICE 转发。
- **STUN/TURN 中继**：通过 `deploy/coturn.conf` 配置 `use-auth-secret` 短期 HMAC-SHA1 凭据，公开部署禁止匿名中继；界面明确展示 `Direct` / `Relayed` / `Failed` 状态。
- **权限与安全边界**：
  - 认证完成前不接受画面帧或输入事件。
  - 默认仅查看（`ViewOnly`），允许控制（`AllowControl`）需显式切换；剪贴板、文件传输、无人值守默认关闭。
  - Windows 普通用户会话无法采集或注入 UAC 安全桌面及锁屏界面；断线/撤销/退出时自动释放已按下的键鼠状态。
  - Linux 区分 X11 与 Wayland（Wayland 需 `xdg-desktop-portal` 授权），无图形会话时明确报告不可用。

## TLS 与运维建议
- 生产环境在 `127.0.0.1:9090` 前放置 Caddy / Nginx 反代以提供 `wss://` TLS 终端。
- 升级时保留 `coturn.conf` 的 `static-auth-secret` 或轮换双密钥窗口；回滚只需切换容器镜像标签并重启服务。
