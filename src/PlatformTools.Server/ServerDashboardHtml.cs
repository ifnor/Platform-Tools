namespace PlatformTools.Server;

internal static class ServerDashboardHtml
{
    public const string Html = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>PlatformTools.Server · 自建中继与信令控制台</title>
<style>
  :root {
    --bg: #0b1120; --surface: #111827; --surface-2: #162033; --border: #24324a;
    --text: #f1f5f9; --muted: #94a3b8; --accent: #3b82f6; --accent-soft: rgba(59,130,246,.15);
    --green: #10b981; --amber: #f59e0b; --red: #ef4444; --radius: 16px;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif;
    background: radial-gradient(circle at top right, #172554 0%, var(--bg) 45%);
    color: var(--text); min-height: 100vh; line-height: 1.5;
  }
  .wrap { max-width: 1080px; margin: 0 auto; padding: 24px 18px 48px; }
  header {
    display: flex; flex-wrap: wrap; gap: 14px; align-items: center; justify-content: space-between;
    margin-bottom: 22px;
  }
  .brand { display: flex; align-items: center; gap: 12px; }
  .logo {
    width: 42px; height: 42px; border-radius: 12px;
    background: linear-gradient(135deg, #2563eb, #06b6d4);
    display: grid; place-items: center; font-weight: 800; font-size: 18px; color: #fff;
    box-shadow: 0 8px 24px rgba(37,99,235,.35);
  }
  h1 { margin: 0; font-size: 20px; font-weight: 700; }
  .sub { color: var(--muted); font-size: 12.5px; }
  .pills { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
  .pill {
    display: inline-flex; align-items: center; gap: 7px; padding: 6px 12px; border-radius: 999px;
    background: var(--surface); border: 1px solid var(--border); font-size: 12px; color: var(--text);
  }
  .dot { width: 8px; height: 8px; border-radius: 50%; background: var(--green); box-shadow: 0 0 8px var(--green); }
  .grid-kpi { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 12px; margin-bottom: 18px; }
  .card {
    background: rgba(17, 24, 39, .86); backdrop-filter: blur(12px);
    border: 1px solid var(--border); border-radius: var(--radius); padding: 18px;
    box-shadow: 0 10px 30px rgba(0,0,0,.22);
  }
  .kpi-label { color: var(--muted); font-size: 12px; margin-bottom: 6px; }
  .kpi-val { font-size: 24px; font-weight: 700; letter-spacing: -.5px; }
  .kpi-sub { color: var(--muted); font-size: 11.5px; margin-top: 4px; }
  .section-title { font-size: 15px; font-weight: 700; margin: 0 0 4px; }
  .section-desc { color: var(--muted); font-size: 12.5px; margin: 0 0 14px; }
  .copy-row { display: flex; gap: 8px; align-items: center; }
  .mono {
    font-family: ui-monospace, SFMono-Regular, Consolas, Menlo, monospace;
    background: var(--bg); border: 1px solid var(--border); border-radius: 10px;
    padding: 10px 12px; color: #93c5fd; font-size: 13px; flex: 1; overflow-x: auto; white-space: nowrap;
  }
  button {
    cursor: pointer; border: 1px solid var(--border); border-radius: 10px; padding: 9px 14px;
    background: var(--surface-2); color: var(--text); font-size: 13px; font-weight: 600; transition: .15s;
  }
  button:hover { border-color: #3b82f6; background: #1e2d48; }
  button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  button.primary:hover { background: #2563eb; }
  button.danger { background: rgba(239,68,68,.15); border-color: rgba(239,68,68,.4); color: #fca5a5; }
  button.danger:hover { background: rgba(239,68,68,.28); }
  .layout { display: grid; grid-template-columns: 1.15fr .85fr; gap: 16px; margin-top: 16px; }
  @media (max-width: 860px) { .layout { grid-template-columns: 1fr; } }
  .form-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
  @media (max-width: 560px) { .form-grid { grid-template-columns: 1fr; } }
  .field { display: flex; flex-direction: column; gap: 5px; }
  .field.full { grid-column: 1 / -1; }
  label { font-size: 12px; font-weight: 600; color: #cbd5e1; }
  input[type="text"], input[type="number"], input[type="password"] {
    width: 100%; background: var(--bg); border: 1px solid var(--border); border-radius: 10px;
    padding: 9px 12px; color: var(--text); font-size: 13.5px; outline: none;
  }
  input:focus { border-color: var(--accent); box-shadow: 0 0 0 3px var(--accent-soft); }
  .switch-row {
    display: flex; align-items: center; justify-content: space-between; gap: 12px;
    padding: 10px 12px; background: var(--bg); border: 1px solid var(--border); border-radius: 10px;
  }
  .switch-row input { width: 18px; height: 18px; accent-color: var(--accent); cursor: pointer; }
  .actions { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; margin-top: 14px; }
  .toast { font-size: 12.5px; color: var(--green); }
  .toast.err { color: #f87171; }
  .warn-banner {
    margin-bottom: 16px; padding: 11px 14px; border-radius: 12px; font-size: 12.5px;
    background: rgba(245,158,11,.12); border: 1px solid rgba(245,158,11,.35); color: #fde68a;
    display: none;
  }
  table { width: 100%; border-collapse: collapse; font-size: 12.5px; }
  th, td { text-align: left; padding: 8px 6px; border-bottom: 1px solid var(--border); }
  th { color: var(--muted); font-weight: 600; }
  .empty { color: var(--muted); font-size: 12.5px; padding: 14px 0; text-align: center; }
  .modal-bg {
    position: fixed; inset: 0; background: rgba(2,6,23,.82); backdrop-filter: blur(8px);
    display: none; place-items: center; padding: 18px; z-index: 50;
  }
  .modal { width: 100%; max-width: 390px; }
</style>
</head>
<body>
<div class="wrap">
  <header>
    <div class="brand">
      <div class="logo">PT</div>
      <div>
        <h1>PlatformTools.Server</h1>
        <div class="sub" id="sysInfo">正在连接服务端…</div>
      </div>
    </div>
    <div class="pills">
      <span class="pill"><span class="dot"></span><span id="uptimeText">运行中</span></span>
      <span class="pill" id="stunPill">STUN: —</span>
      <button id="logoutBtn" style="display:none" onclick="logout()">退出密钥</button>
    </div>
  </header>

  <div class="warn-banner" id="openWarn">
    提示：当前未设置访问密钥（Access Token），公网部署建议在下方设置密钥以防陌生人蹭用中继带宽。
  </div>

  <div class="grid-kpi">
    <div class="card">
      <div class="kpi-label">在线设备</div>
      <div class="kpi-val" id="kpiDevices">0</div>
      <div class="kpi-sub">已通过签名鉴权注册</div>
    </div>
    <div class="card">
      <div class="kpi-label">活跃远控会话</div>
      <div class="kpi-val" id="kpiSessions">0</div>
      <div class="kpi-sub">全程 E2EE 端到端加密</div>
    </div>
    <div class="card">
      <div class="kpi-label">有效配对码</div>
      <div class="kpi-val" id="kpiPairings">0</div>
      <div class="kpi-sub">一次性 / 长期配对码</div>
    </div>
    <div class="card">
      <div class="kpi-label">累计中继流量</div>
      <div class="kpi-val" id="kpiRelay">0 B</div>
      <div class="kpi-sub">P2P 直连不消耗此流量</div>
    </div>
  </div>

  <div class="card">
    <div class="section-title">客户端连接地址（电脑端 / Android 端通用）</div>
    <div class="section-desc">复制到客户端「远程控制 → 信令服务地址」即可使用本节点进行 P2P 握手或低延迟加密中继。</div>
    <div class="copy-row">
      <div class="mono" id="clientWsUrl">—</div>
      <button class="primary" onclick="copyWsUrl()">一键复制</button>
    </div>
  </div>

  <div class="layout">
    <div class="card">
      <div class="section-title">服务端完整配置</div>
      <div class="section-desc">所有配置保存至 <code id="cfgPath">server-config.json</code>；修改密钥/STUN/域名即时生效，修改监听地址或端口后自动平滑重启。</div>
      <form id="cfgForm" onsubmit="saveConfig(event)">
        <div class="form-grid">
          <div class="field">
            <label for="bindAddress">监听地址 (BindAddress)</label>
            <input id="bindAddress" type="text" placeholder="0.0.0.0 或 ::" required />
          </div>
          <div class="field">
            <label for="port">服务端口 (TCP WebSocket + UI)</label>
            <input id="port" type="number" min="1" max="65535" required />
          </div>
          <div class="field">
            <label for="publicHost">公网域名 / IP（可选，用于生成分享地址）</label>
            <input id="publicHost" type="text" placeholder="如 relay.example.com 或 1.2.3.4:9090" />
          </div>
          <div class="field">
            <label for="maxConnections">最大并发连接数</label>
            <input id="maxConnections" type="number" min="16" max="10000" required />
          </div>
          <div class="field">
            <div class="switch-row">
              <div>
                <div style="font-size:12.5px;font-weight:600">启用内置 STUN (UDP)</div>
                <div class="sub">协助公网 UDP P2P 打洞</div>
              </div>
              <input id="enableStun" type="checkbox" />
            </div>
          </div>
          <div class="field">
            <label for="stunPort">STUN UDP 端口</label>
            <input id="stunPort" type="number" min="0" max="65535" />
          </div>
          <div class="field full">
            <div class="switch-row">
              <div>
                <div style="font-size:12.5px;font-weight:600">分享地址使用 WSS (HTTPS 反代)</div>
                <div class="sub">前面套了 Caddy / Nginx TLS 反代时开启</div>
              </div>
              <input id="useTls" type="checkbox" />
            </div>
          </div>
          <div class="field full">
            <label for="accessToken">访问密钥 (Access Token，留空表示不鉴权)</label>
            <div class="copy-row">
              <input id="accessToken" type="text" placeholder="建议公网部署时设置随机密钥" />
              <button type="button" onclick="genToken()">随机生成</button>
              <button type="button" onclick="document.getElementById('accessToken').value=''">清空</button>
            </div>
          </div>
        </div>
        <div class="actions">
          <button class="primary" type="submit">保存并立即生效</button>
          <button type="button" onclick="loadConfig()">重新读取</button>
          <span class="toast" id="saveToast"></span>
        </div>
      </form>
    </div>

    <div style="display:flex;flex-direction:column;gap:16px">
      <div class="card">
        <div class="section-title">活跃远控会话</div>
        <div class="section-desc">可实时查看会话中继流量或强制断开异常会话。</div>
        <div id="sessionsWrap"><div class="empty">暂无活跃会话</div></div>
      </div>

      <div class="card">
        <div class="section-title">在线设备列表</div>
        <div class="section-desc">最近通过设备密钥签名注册的客户端。</div>
        <div id="devicesWrap"><div class="empty">暂无在线设备</div></div>
      </div>
    </div>
  </div>
</div>

<div class="modal-bg" id="authModal">
  <div class="card modal">
    <div class="section-title">输入服务端访问密钥</div>
    <div class="section-desc">此节点已启用 Access Token 保护，请输入密钥以管理配置和查看状态。</div>
    <div class="field" style="margin-bottom:12px">
      <input id="loginTokenInput" type="password" placeholder="输入 Access Token" onkeydown="if(event.key==='Enter')submitToken()" />
    </div>
    <div class="actions" style="margin-top:0">
      <button class="primary" style="flex:1" onclick="submitToken()">进入控制台</button>
    </div>
    <div class="toast err" id="loginErr" style="margin-top:8px"></div>
  </div>
</div>

<script>
let token = sessionStorage.getItem('pt_srv_token') || '';
let pollTimer = null;

function authHeaders() {
  const h = { 'Content-Type': 'application/json' };
  if (token) h['X-PlatformTools-Token'] = token;
  return h;
}

function fmtBytes(b) {
  if (b >= 1073741824) return (b / 1073741824).toFixed(2) + ' GB';
  if (b >= 1048576) return (b / 1048576).toFixed(2) + ' MB';
  if (b >= 1024) return (b / 1024).toFixed(1) + ' KB';
  return b + ' B';
}

function fmtUptime(s) {
  const d = Math.floor(s / 86400), h = Math.floor((s % 86400) / 3600), m = Math.floor((s % 3600) / 60);
  if (d > 0) return `已运行 ${d}天 ${h}小时`;
  if (h > 0) return `已运行 ${h}小时 ${m}分`;
  return `已运行 ${m}分 ${s % 60}秒`;
}

function esc(s) {
  return String(s).replace(/[&<>"']/g, c => ({ '&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;' }[c]));
}

async function checkAuthAndBoot() {
  const res = await fetch('/api/auth/check', { headers: authHeaders() });
  const data = await res.json();
  document.getElementById('logoutBtn').style.display = data.tokenRequired ? 'inline-block' : 'none';
  if (data.tokenRequired && !data.authorized) {
    document.getElementById('authModal').style.display = 'grid';
    return;
  }
  document.getElementById('authModal').style.display = 'none';
  await loadConfig();
  await refreshStatus();
  if (pollTimer) clearInterval(pollTimer);
  pollTimer = setInterval(refreshStatus, 2500);
}

async function submitToken() {
  token = document.getElementById('loginTokenInput').value.trim();
  const res = await fetch('/api/auth/check', { headers: authHeaders() });
  const data = await res.json();
  if (!data.authorized) {
    document.getElementById('loginErr').textContent = '密钥不正确，请重试。';
    return;
  }
  sessionStorage.setItem('pt_srv_token', token);
  document.getElementById('loginErr').textContent = '';
  checkAuthAndBoot();
}

function logout() {
  token = '';
  sessionStorage.removeItem('pt_srv_token');
  if (pollTimer) clearInterval(pollTimer);
  checkAuthAndBoot();
}

async function loadConfig() {
  const res = await fetch('/api/config', { headers: authHeaders() });
  if (res.status === 401) { checkAuthAndBoot(); return; }
  const c = await res.json();
  document.getElementById('bindAddress').value = c.bindAddress || '0.0.0.0';
  document.getElementById('port').value = c.port || 9090;
  document.getElementById('enableStun').checked = !!c.enableStun;
  document.getElementById('stunPort').value = c.stunPort ?? 3478;
  document.getElementById('accessToken').value = c.accessToken || '';
  document.getElementById('maxConnections').value = c.maxConnections || 512;
  document.getElementById('publicHost').value = c.publicHost || '';
  document.getElementById('useTls').checked = !!c.useTlsForShareUrl;
}

async function refreshStatus() {
  try {
    const res = await fetch('/api/status', { headers: authHeaders() });
    if (res.status === 401) { checkAuthAndBoot(); return; }
    const d = await res.json();
    document.getElementById('sysInfo').textContent = `v${d.version} · ${d.os}`;
    document.getElementById('uptimeText').textContent = fmtUptime(d.uptimeSeconds);
    document.getElementById('stunPill').textContent = `STUN: ${d.stunStatus}`;
    document.getElementById('clientWsUrl').textContent = d.clientWsUrl;
    document.getElementById('cfgPath').textContent = d.configPath;
    document.getElementById('openWarn').style.display = d.tokenEnabled ? 'none' : 'block';
    document.getElementById('logoutBtn').style.display = d.tokenEnabled ? 'inline-block' : 'none';

    const s = d.snapshot;
    document.getElementById('kpiDevices').textContent = s.deviceCount;
    document.getElementById('kpiSessions').textContent = s.activeSessionCount;
    document.getElementById('kpiPairings').textContent = s.pairingCodeCount;
    document.getElementById('kpiRelay').textContent = fmtBytes(s.totalRelayedBytes);

    const sw = document.getElementById('sessionsWrap');
    if (!s.sessions.length) {
      sw.innerHTML = '<div class="empty">暂无活跃会话</div>';
    } else {
      sw.innerHTML = '<table><thead><tr><th>会话</th><th>对端</th><th>流量</th><th></th></tr></thead><tbody>' +
        s.sessions.map(x => `<tr>
          <td><code>${esc(x.sessionId.slice(0,8))}</code></td>
          <td>${esc(x.hostDeviceId.slice(0,6))} ↔ ${esc(x.controllerDeviceId.slice(0,6))}</td>
          <td>${fmtBytes(x.relayedBytes)}</td>
          <td><button class="danger" style="padding:4px 8px;font-size:11.5px" onclick="revokeSession('${esc(x.sessionId)}')">断开</button></td>
        </tr>`).join('') + '</tbody></table>';
    }

    const dw = document.getElementById('devicesWrap');
    if (!s.devices.length) {
      dw.innerHTML = '<div class="empty">暂无在线设备</div>';
    } else {
      dw.innerHTML = '<table><thead><tr><th>设备 ID</th><th>最近心跳</th></tr></thead><tbody>' +
        s.devices.map(x => `<tr>
          <td><code>${esc(x.deviceId)}</code></td>
          <td>${new Date(x.lastHeartbeatUtc).toLocaleTimeString()}</td>
        </tr>`).join('') + '</tbody></table>';
    }
  } catch { }
}

async function saveConfig(e) {
  e.preventDefault();
  const toast = document.getElementById('saveToast');
  toast.className = 'toast';
  toast.textContent = '正在保存…';
  const payload = {
    bindAddress: document.getElementById('bindAddress').value.trim(),
    port: parseInt(document.getElementById('port').value, 10),
    enableStun: document.getElementById('enableStun').checked,
    stunPort: parseInt(document.getElementById('stunPort').value || '0', 10),
    accessToken: document.getElementById('accessToken').value.trim(),
    maxConnections: parseInt(document.getElementById('maxConnections').value, 10),
    publicHost: document.getElementById('publicHost').value.trim(),
    useTlsForShareUrl: document.getElementById('useTls').checked
  };
  const res = await fetch('/api/config', { method: 'POST', headers: authHeaders(), body: JSON.stringify(payload) });
  const data = await res.json();
  if (!res.ok) {
    toast.className = 'toast err';
    toast.textContent = data.error || '保存失败';
    return;
  }
  token = payload.accessToken;
  if (token) sessionStorage.setItem('pt_srv_token', token);
  else sessionStorage.removeItem('pt_srv_token');

  if (data.restartingListener) {
    toast.textContent = `已保存，正在平滑重启至端口 ${data.newPort}…`;
    setTimeout(() => {
      if (location.port && String(data.newPort) !== location.port) {
        location.port = String(data.newPort);
      } else {
        refreshStatus();
      }
    }, 1000);
  } else {
    toast.textContent = '已保存并立即生效！';
    refreshStatus();
  }
}

async function revokeSession(id) {
  await fetch(`/api/sessions/${encodeURIComponent(id)}/revoke`, { method: 'POST', headers: authHeaders() });
  refreshStatus();
}

function genToken() {
  const bytes = new Uint8Array(18);
  crypto.getRandomValues(bytes);
  const str = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
  document.getElementById('accessToken').value = str;
}

function copyWsUrl() {
  const text = document.getElementById('clientWsUrl').textContent;
  if (navigator.clipboard) navigator.clipboard.writeText(text);
  const toast = document.getElementById('saveToast');
  toast.className = 'toast';
  toast.textContent = '客户端连接地址已复制！';
}

checkAuthAndBoot();
</script>
</body>
</html>
""";
}
