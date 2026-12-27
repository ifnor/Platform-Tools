# PlatformTools.Server 自建信令与中继节点部署指南

`PlatformTools.Server` 是 Platform Tools 的**独立跨平台服务端可执行文件**（支持 **Windows x64/arm64**、**Linux x64/arm64**、**macOS Intel/Apple Silicon**），单文件零依赖运行：

- **P2P 信令与候选交换**：协助两端发现局域网 / IPv6 / 公网 UDP 直连路径；
- **内置 RFC 5389 STUN 服务**（默认 UDP `3478`）：帮助公网 NAT 穿透；
- **E2EE 端到端加密中继**：无法打洞时自动走本服务器中继，所有画面/键鼠/剪贴板/文件全程端到端加密，服务端无法解密任何明文；
- **内置 Web 管理面板**：启动后浏览器访问 `http://<你的服务器IP>:9090/` 即可查看在线设备、活跃会话、中继流量，并**在网页中直接修改并保存所有服务端配置**（自动持久化到 `server-config.json` 并热生效）；
- **可选访问密钥**：通过 `--token`、环境变量 `PT_SERVER_TOKEN` 或 Web 面板随时设置，防止他人蹭带宽。

---

## 1. 直接运行（Windows / Linux / macOS 通用）

### Windows（PowerShell / CMD）
```powershell
.\PlatformTools.Server.exe --listen 0.0.0.0:9090 --stun-port 3478
# 如需启用访问密钥：
.\PlatformTools.Server.exe --listen 0.0.0.0:9090 --stun-port 3478 --token your-secret-token
```

### Linux / macOS
```bash
chmod +x ./PlatformTools.Server
./PlatformTools.Server --listen 0.0.0.0:9090 --stun-port 3478
# 如需启用访问密钥：
./PlatformTools.Server --listen 0.0.0.0:9090 --stun-port 3478 --token your-secret-token
```

### Docker Compose 一键部署
```bash
cd deploy
docker compose up -d --build
```

---

## 2. 防火墙与端口放行
在云服务器安全组 / 系统防火墙放行：
- **TCP `9090`**：WebSocket 信令与加密中继端口（如前面套 Nginx/Caddy 反代，则放行 `443` 即可）
- **UDP `3478`**（可选）：内置 STUN 打洞端口

健康检查：`http://<你的服务器IP>:9090/healthz`

---

## 3. 客户端如何使用（零修改直接连）
打开电脑端或 Android 端的 **「远程控制」** 页面，在 **「信令服务地址」** 中填入：
- 无密钥：`ws://<你的服务器IP>:9090/ws`（或套 HTTPS 反代后的 `wss://relay.yourdomain.com/ws`）
- 有密钥：`ws://<你的服务器IP>:9090/ws?token=your-secret-token`（或 `wss://relay.yourdomain.com/ws?token=your-secret-token`）

被控端直接点击 **「生成配对码」**，控制端输入配对码即可通过你的自建节点完成 P2P 握手或低延迟中继！

---

## 4. Caddy / Nginx 配置 WSS（推荐公网使用）

### Caddy（自动申请 HTTPS 证书）
```caddyfile
relay.yourdomain.com {
    reverse_proxy 127.0.0.1:9090
}
```

### Nginx
```nginx
location /ws {
    proxy_pass http://127.0.0.1:9090/ws;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_read_timeout 3600s;
}
```
