# 更新通道

软件更新和 cloudflared 更新使用同一个传输服务。每次版本查询、校验清单下载、安装包下载都从原站开始，失败后按顺序切换：

| 顺序 | 通道 | URL 前缀 |
| --- | --- | --- |
| 1 | GitHub 原站 | 无 |
| 2 | GH-Proxy | `https://gh-proxy.org/` |
| 3 | GH-Proxy EdgeOne | `https://edgeone.gh-proxy.org/` |
| 4 | GH-Proxy HK | `https://hk.gh-proxy.org/` |
| 5 | GH-Proxy CDN | `https://cdn.gh-proxy.org/` |

这 4 个备用节点属于同一 GH-Proxy 服务，不是 4 家独立供应商。版本检测使用前缀加 `https://api.github.com/repos/<owner>/<repo>/releases/latest`；附件下载使用前缀加完整的 `https://github.com/<owner>/<repo>/releases/download/<tag>/<filename>`。镜像下载固定到检测到的版本号，不使用会随新发布变化的 `latest/download`。前缀格式及 API 支持见 [GH-Proxy 官方文档](https://gh-proxy.com/docs/github-accelerator)。

## 超时与切换

- 每个通道的版本查询总超时为 8 秒；下载响应头超时为 8 秒；下载过程中每次等待数据超过 15 秒则切换。
- 网络断连、HTTP 408/429/403/5xx、返回 HTML/无效 JSON、文件大小或 SHA256 不匹配也会触发切换。镜像的 404 会继续尝试下一通道。
- 原站的 404 和 401 直接报错，避免把私有仓库或权限问题当作镜像故障。携带 GitHub Token 的请求仅使用原站，不把 Token 交给公共镜像。
- 用户取消或操作总时限到达后立即停止重试。桌面版本检查总时限为 60 秒，下载更新总时限为 15 分钟。
- 界面显示当前尝试的通道；所有通道失败时，错误信息列出各通道的失败原因。

## 下载校验

每次尝试使用独立临时文件，失败或取消即删除，不跨通道续传。完整下载、大小及 SHA256 校验通过后才进入安装流程。

软件安装包使用 `SHA256SUMS.txt` 校验；GitHub API 同时提供附件 SHA256 时，清单也必须与之匹配。cloudflared 使用发布附件的大小和 API SHA256，缺失这些信息时停止更新。macOS 的 cloudflared 压缩包仅提取名为 `cloudflared` 或 `./cloudflared` 的普通文件；校验或解压失败不会替换现有程序。

公共镜像可能有缓存延迟。SHA256 检查用于确认下载内容与版本元数据/清单一致，不替代独立发布签名验证。

## 验证

自动化测试模拟原站超时、多通道失败、响应体停滞/断连、错误页面、文件校验失败、取消及 Token 隔离；同时覆盖软件与 cloudflared 的调用流程、旧文件保留和 macOS 压缩包提取。镜像可用性取决于当前网络，单次 HTTP 成功不代表持续可用。
