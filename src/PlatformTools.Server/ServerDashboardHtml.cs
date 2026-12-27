namespace PlatformTools.Server;

internal static class ServerDashboardHtml
{
    public const string Html = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>PlatformTools.Server · 控制台</title>
<style>
  :root {
    --bg: #f6f8fc;
    --bg-glow: radial-gradient(900px circle at 85% -10%, rgba(37, 99, 235, 0.09), transparent 60%),
               radial-gradient(700px circle at 10% 100%, rgba(16, 185, 129, 0.07), transparent 55%);
    --sidebar: rgba(255, 255, 255, 0.82);
    --surface: rgba(255, 255, 255, 0.92);
    --surface-solid: #ffffff;
    --surface-2: #f1f5f9;
    --border: rgba(15, 23, 42, 0.08);
    --border-strong: rgba(15, 23, 42, 0.14);
    --text: #0f172a;
    --text-2: #334155;
    --muted: #64748b;
    --accent: #2563eb;
    --accent-hover: #1d4ed8;
    --accent-soft: rgba(37, 99, 235, 0.10);
    --green: #10b981;
    --green-soft: rgba(16, 185, 129, 0.12);
    --amber: #d97706;
    --amber-soft: rgba(245, 158, 11, 0.12);
    --red: #ef4444;
    --red-soft: rgba(239, 68, 68, 0.11);
    --shadow-sm: 0 1px 2px rgba(15, 23, 42, 0.04);
    --shadow: 0 8px 30px rgba(15, 23, 42, 0.06);
    --radius: 16px;
    --radius-sm: 11px;
  }

  [data-theme="dark"] {
    --bg: #090d16;
    --bg-glow: radial-gradient(900px circle at 85% -15%, rgba(59, 130, 246, 0.16), transparent 55%),
               radial-gradient(700px circle at 5% 105%, rgba(16, 185, 129, 0.10), transparent 55%);
    --sidebar: rgba(15, 23, 42, 0.72);
    --surface: rgba(17, 24, 39, 0.78);
    --surface-solid: #111827;
    --surface-2: rgba(30, 41, 59, 0.72);
    --border: rgba(148, 163, 184, 0.12);
    --border-strong: rgba(148, 163, 184, 0.22);
    --text: #f8fafc;
    --text-2: #cbd5e1;
    --muted: #94a3b8;
    --accent: #3b82f6;
    --accent-hover: #2563eb;
    --accent-soft: rgba(59, 130, 246, 0.16);
    --green: #34d399;
    --green-soft: rgba(16, 185, 129, 0.16);
    --amber: #fbbf24;
    --amber-soft: rgba(245, 158, 11, 0.16);
    --red: #f87171;
    --red-soft: rgba(239, 68, 68, 0.16);
    --shadow-sm: 0 1px 2px rgba(0, 0, 0, 0.25);
    --shadow: 0 14px 36px rgba(0, 0, 0, 0.32);
  }

  * { box-sizing: border-box; }
  html, body { height: 100%; }
  body {
    margin: 0;
    font-family: -apple-system, BlinkMacSystemFont, "Inter", "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif;
    background: var(--bg);
    background-image: var(--bg-glow);
    background-attachment: fixed;
    color: var(--text);
    line-height: 1.5;
    -webkit-font-smoothing: antialiased;
  }

  .app { display: grid; grid-template-columns: 248px 1fr; min-height: 100vh; }

  /* Sidebar */
  aside {
    position: sticky; top: 0; height: 100vh;
    background: var(--sidebar); backdrop-filter: blur(20px); -webkit-backdrop-filter: blur(20px);
    border-right: 1px solid var(--border);
    padding: 20px 14px;
    display: flex; flex-direction: column; gap: 18px;
  }
  .brand { display: flex; align-items: center; gap: 11px; padding: 4px 8px; }
  .brand-icon {
    width: 38px; height: 38px; border-radius: 12px; flex-shrink: 0;
    background: linear-gradient(135deg, #2563eb 0%, #06b6d4 100%);
    display: grid; place-items: center; color: #fff;
    box-shadow: 0 6px 18px rgba(37, 99, 235, 0.30);
  }
  .brand-title { font-size: 15px; font-weight: 700; letter-spacing: -0.2px; }
  .brand-sub { font-size: 11.5px; color: var(--muted); }

  nav { display: flex; flex-direction: column; gap: 4px; flex: 1; }
  .nav-item {
    display: flex; align-items: center; gap: 10px; padding: 10px 12px;
    border-radius: 11px; border: 1px solid transparent; background: transparent;
    color: var(--text-2); font-size: 13.5px; font-weight: 500; cursor: pointer;
    transition: all .16s ease; text-align: left; width: 100%;
  }
  .nav-item svg { width: 18px; height: 18px; opacity: .75; flex-shrink: 0; }
  .nav-item:hover { background: var(--surface-2); color: var(--text); }
  .nav-item.active {
    background: var(--accent-soft); color: var(--accent); font-weight: 600;
    border-color: rgba(37, 99, 235, 0.16);
  }
  .nav-item.active svg { opacity: 1; }
  .nav-badge {
    margin-left: auto; font-size: 11px; font-weight: 700; padding: 1px 7px; border-radius: 999px;
    background: var(--surface-2); color: var(--muted); font-variant-numeric: tabular-nums;
  }
  .nav-item.active .nav-badge { background: var(--accent); color: #fff; }

  .aside-footer {
    border-top: 1px solid var(--border); padding-top: 14px;
    display: flex; flex-direction: column; gap: 10px;
  }
  .node-status {
    display: flex; align-items: center; gap: 8px; padding: 9px 11px;
    border-radius: 11px; background: var(--surface-2); font-size: 12px;
  }
  .pulse {
    width: 8px; height: 8px; border-radius: 50%; background: var(--green); flex-shrink: 0;
    box-shadow: 0 0 0 0 rgba(16, 185, 129, 0.55); animation: pulse 2.2s infinite;
  }
  @keyframes pulse {
    0% { box-shadow: 0 0 0 0 rgba(16, 185, 129, 0.55); }
    70% { box-shadow: 0 0 0 7px rgba(16, 185, 129, 0); }
    100% { box-shadow: 0 0 0 0 rgba(16, 185, 129, 0); }
  }
  .aside-actions { display: flex; gap: 6px; }
  .icon-btn {
    flex: 1; display: inline-flex; align-items: center; justify-content: center; gap: 6px;
    padding: 8px 10px; border-radius: 10px; border: 1px solid var(--border);
    background: var(--surface); color: var(--text-2); font-size: 12px; font-weight: 600;
    cursor: pointer; transition: .15s;
  }
  .icon-btn:hover { border-color: var(--border-strong); color: var(--text); background: var(--surface-2); }
  .icon-btn svg { width: 15px; height: 15px; }

  /* Main content */
  main { padding: 28px 34px 56px; max-width: 1120px; width: 100%; }
  .page-head {
    display: flex; flex-wrap: wrap; align-items: flex-end; justify-content: space-between;
    gap: 14px; margin-bottom: 22px;
  }
  .page-title { margin: 0; font-size: 24px; font-weight: 700; letter-spacing: -0.4px; }
  .page-sub { color: var(--muted); font-size: 13px; margin-top: 3px; }
  .head-badges { display: flex; flex-wrap: wrap; gap: 8px; }
  .chip {
    display: inline-flex; align-items: center; gap: 6px; padding: 6px 12px; border-radius: 999px;
    background: var(--surface); border: 1px solid var(--border); font-size: 12px; font-weight: 600;
    color: var(--text-2); box-shadow: var(--shadow-sm);
  }
  .chip.green { color: var(--green); background: var(--green-soft); border-color: transparent; }
  .chip.amber { color: var(--amber); background: var(--amber-soft); border-color: transparent; }

  .tab-panel { display: none; animation: fadeIn .18s ease; }
  .tab-panel.active { display: block; }
  @keyframes fadeIn { from { opacity: 0; transform: translateY(4px); } to { opacity: 1; transform: translateY(0); } }

  /* Cards & KPIs */
  .card {
    background: var(--surface); backdrop-filter: blur(16px); -webkit-backdrop-filter: blur(16px);
    border: 1px solid var(--border); border-radius: var(--radius); padding: 20px;
    box-shadow: var(--shadow);
  }
  .kpi-grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 14px; margin-bottom: 18px; }
  .kpi-card {
    background: var(--surface); border: 1px solid var(--border); border-radius: var(--radius);
    padding: 18px; box-shadow: var(--shadow-sm); display: flex; flex-direction: column; gap: 10px;
    transition: transform .15s ease, border-color .15s ease;
  }
  .kpi-card:hover { transform: translateY(-2px); border-color: var(--border-strong); }
  .kpi-top { display: flex; align-items: center; justify-content: space-between; }
  .kpi-label { font-size: 12.5px; color: var(--muted); font-weight: 500; }
  .kpi-icon {
    width: 34px; height: 34px; border-radius: 10px; display: grid; place-items: center;
    background: var(--accent-soft); color: var(--accent);
  }
  .kpi-icon.green { background: var(--green-soft); color: var(--green); }
  .kpi-icon.amber { background: var(--amber-soft); color: var(--amber); }
  .kpi-icon svg { width: 17px; height: 17px; }
  .kpi-val { font-size: 28px; font-weight: 700; letter-spacing: -0.7px; font-variant-numeric: tabular-nums; line-height: 1.1; }
  .kpi-meta { font-size: 11.5px; color: var(--muted); }

  .split { display: grid; grid-template-columns: 1.2fr .8fr; gap: 16px; margin-bottom: 18px; }
  .card-head { display: flex; align-items: center; justify-content: space-between; gap: 10px; margin-bottom: 14px; }
  .card-title { font-size: 15px; font-weight: 700; margin: 0; }
  .card-desc { font-size: 12.5px; color: var(--muted); margin: 3px 0 0; }

  /* Endpoint Copy List */
  .endpoint-list { display: flex; flex-direction: column; gap: 8px; }
  .endpoint-box {
    display: flex; align-items: center; gap: 8px; padding: 6px 6px 6px 10px;
    background: var(--surface-2); border: 1px solid var(--border); border-radius: 12px;
  }
  .ep-tag {
    flex-shrink: 0; font-size: 11px; font-weight: 700; padding: 3px 8px; border-radius: 7px;
    background: var(--accent-soft); color: var(--accent); white-space: nowrap;
  }
  .ep-tag.public { background: var(--green-soft); color: var(--green); }
  .ep-tag.local { background: var(--border); color: var(--muted); }
  .endpoint-url {
    flex: 1; font-family: ui-monospace, SFMono-Regular, Consolas, Menlo, monospace;
    font-size: 12.5px; color: var(--text); overflow-x: auto; white-space: nowrap;
  }

  /* Sparkline */
  .chart-card { display: flex; flex-direction: column; }
  .chart-wrap {
    flex: 1; min-height: 148px; border-radius: 12px; background: var(--surface-2); border: 1px solid var(--border);
    padding: 12px 12px 6px; position: relative; overflow: hidden; display: flex; align-items: flex-end;
  }
  .chart-wrap svg { width: 100%; height: 100%; min-height: 118px; display: block; }
  .chart-rate {
    position: absolute; top: 10px; right: 12px; font-size: 12px; font-weight: 700;
    color: var(--accent); font-variant-numeric: tabular-nums;
  }

  /* Warning Banner */
  .banner {
    display: none; align-items: center; justify-content: space-between; gap: 12px;
    padding: 12px 16px; border-radius: 14px; margin-bottom: 18px;
    background: var(--amber-soft); border: 1px solid rgba(245, 158, 11, 0.28);
    color: var(--amber); font-size: 13px; font-weight: 500;
  }

  /* Buttons */
  .btn {
    display: inline-flex; align-items: center; justify-content: center; gap: 7px;
    padding: 9px 15px; border-radius: 10px; border: 1px solid var(--border);
    background: var(--surface-solid); color: var(--text); font-size: 13px; font-weight: 600;
    cursor: pointer; transition: all .15s ease; white-space: nowrap;
  }
  .btn svg { width: 15px; height: 15px; }
  .btn:hover { border-color: var(--border-strong); background: var(--surface-2); }
  .btn.primary { background: var(--accent); border-color: var(--accent); color: #fff; box-shadow: 0 4px 14px rgba(37, 99, 235, 0.25); }
  .btn.primary:hover { background: var(--accent-hover); border-color: var(--accent-hover); }
  .btn.danger { background: var(--red-soft); border-color: transparent; color: var(--red); }
  .btn.danger:hover { background: rgba(239, 68, 68, 0.22); }
  .btn.sm { padding: 6px 11px; font-size: 12px; border-radius: 8px; }

  /* Settings Form */
  .settings-stack { display: flex; flex-direction: column; gap: 16px; }
  .form-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 14px; }
  .field { display: flex; flex-direction: column; gap: 6px; }
  .field.full { grid-column: 1 / -1; }
  .field label { font-size: 12.5px; font-weight: 600; color: var(--text-2); }
  .field-hint { font-size: 11.5px; color: var(--muted); }
  .input-group { display: flex; gap: 8px; align-items: center; }
  input[type="text"], input[type="number"], input[type="password"] {
    width: 100%; padding: 10px 13px; border-radius: 11px;
    border: 1px solid var(--border-strong); background: var(--surface-solid);
    color: var(--text); font-size: 13.5px; outline: none; transition: .15s;
  }
  input:focus { border-color: var(--accent); box-shadow: 0 0 0 3px var(--accent-soft); }

  .quick-chips { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 2px; }
  .quick-chip {
    padding: 3px 9px; border-radius: 7px; border: 1px solid var(--border);
    background: var(--surface-2); color: var(--muted); font-size: 11.5px; font-weight: 600;
    cursor: pointer; transition: .14s;
  }
  .quick-chip:hover { color: var(--accent); border-color: var(--accent); background: var(--accent-soft); }

  /* Modern Animated Toggle Switch */
  .toggle-row {
    display: flex; align-items: center; justify-content: space-between; gap: 14px;
    padding: 13px 15px; border-radius: 12px; background: var(--surface-2); border: 1px solid var(--border);
  }
  .toggle-title { font-size: 13.5px; font-weight: 600; }
  .toggle-desc { font-size: 12px; color: var(--muted); }
  .switch { position: relative; display: inline-block; width: 44px; height: 24px; flex-shrink: 0; }
  .switch input { opacity: 0; width: 0; height: 0; }
  .slider {
    position: absolute; cursor: pointer; inset: 0; border-radius: 999px;
    background: var(--border-strong); transition: .2s ease;
  }
  .slider::before {
    content: ""; position: absolute; height: 18px; width: 18px; left: 3px; bottom: 3px;
    background: #fff; border-radius: 50%; transition: .2s ease; box-shadow: 0 1px 4px rgba(0,0,0,.22);
  }
  .switch input:checked + .slider { background: var(--accent); }
  .switch input:checked + .slider::before { transform: translateX(20px); }

  /* Tables */
  table { width: 100%; border-collapse: collapse; font-size: 13px; }
  th { text-align: left; padding: 10px 10px; font-size: 11.5px; font-weight: 600; color: var(--muted); border-bottom: 1px solid var(--border); text-transform: uppercase; letter-spacing: .3px; }
  td { padding: 12px 10px; border-bottom: 1px solid var(--border); color: var(--text-2); vertical-align: middle; }
  tr:last-child td { border-bottom: none; }
  .code-tag {
    font-family: ui-monospace, SFMono-Regular, Consolas, Menlo, monospace; font-size: 12px;
    padding: 3px 8px; border-radius: 7px; background: var(--surface-2); color: var(--text);
  }
  .empty-state {
    padding: 32px 16px; text-align: center; color: var(--muted); font-size: 13px;
    display: flex; flex-direction: column; align-items: center; gap: 8px;
  }
  .empty-state svg { width: 28px; height: 28px; opacity: .45; }

  /* Floating Toast */
  .toast-stack { position: fixed; right: 22px; bottom: 22px; display: flex; flex-direction: column; gap: 8px; z-index: 80; }
  .toast-item {
    display: flex; align-items: center; gap: 9px; padding: 11px 16px; border-radius: 12px;
    background: var(--surface-solid); border: 1px solid var(--border-strong); color: var(--text);
    font-size: 13px; font-weight: 600; box-shadow: var(--shadow); animation: slideUp .2s ease;
  }
  .toast-item.ok { border-left: 4px solid var(--green); }
  .toast-item.err { border-left: 4px solid var(--red); }
  @keyframes slideUp { from { opacity: 0; transform: translateY(10px); } to { opacity: 1; transform: translateY(0); } }

  /* Auth Modal */
  .modal-bg {
    position: fixed; inset: 0; background: rgba(9, 13, 22, 0.72); backdrop-filter: blur(10px);
    display: none; place-items: center; padding: 18px; z-index: 90;
  }
  .modal { width: 100%; max-width: 400px; }

  /* Responsive */
  @media (max-width: 960px) {
    .kpi-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
    .split { grid-template-columns: 1fr; }
  }
  @media (max-width: 760px) {
    .app { grid-template-columns: 1fr; }
    aside { position: static; height: auto; border-right: none; border-bottom: 1px solid var(--border); padding: 14px; }
    nav { flex-direction: row; overflow-x: auto; }
    .nav-item { width: auto; white-space: nowrap; }
    .aside-footer { display: none; }
    main { padding: 18px 14px 48px; }
    .form-grid { grid-template-columns: 1fr; }
  }
</style>
</head>
<body>
<div class="app">
  <aside>
    <div class="brand">
      <div class="brand-icon">
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
          <rect x="2" y="3" width="20" height="14" rx="3"/><path d="M8 21h8M12 17v4"/>
        </svg>
      </div>
      <div>
        <div class="brand-title">PlatformTools</div>
        <div class="brand-sub" id="asideVersion">Server · v0.3.23</div>
      </div>
    </div>

    <nav>
      <button class="nav-item active" data-tab="overview" onclick="switchTab('overview')">
        <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="3" width="7" height="9" rx="2"/><rect x="14" y="3" width="7" height="5" rx="2"/><rect x="14" y="12" width="7" height="9" rx="2"/><rect x="3" y="16" width="7" height="5" rx="2"/></svg>
        概览面板
      </button>
      <button class="nav-item" data-tab="activity" onclick="switchTab('activity')">
        <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M23 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/></svg>
        设备与会话
        <span class="nav-badge" id="navActiveBadge">0</span>
      </button>
      <button class="nav-item" data-tab="settings" onclick="switchTab('settings')">
        <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9c.26.6.85 1 1.51 1H21a2 2 0 0 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z"/></svg>
        服务端配置
      </button>
    </nav>

    <div class="aside-footer">
      <div class="node-status">
        <span class="pulse"></span>
        <span id="uptimeText">运行中</span>
      </div>
      <div class="aside-actions">
        <button class="icon-btn" onclick="toggleTheme()" title="切换浅色/深色主题">
          <svg id="themeIcon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="5"/><path d="M12 1v2M12 21v2M4.22 4.22l1.42 1.42M18.36 18.36l1.42 1.42M1 12h2M21 12h2M4.22 19.78l1.42-1.42M18.36 5.64l1.42-1.42"/></svg>
          <span id="themeLabel">外观</span>
        </button>
        <button class="icon-btn" id="logoutBtn" style="display:none" onclick="logout()">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4"/><polyline points="16 17 21 12 16 7"/><line x1="21" y1="12" x2="9" y2="12"/></svg>
          锁定
        </button>
      </div>
    </div>
  </aside>

  <main>
    <div class="page-head">
      <div>
        <h1 class="page-title" id="pageTitle">节点概览</h1>
        <div class="page-sub" id="sysInfo">正在连接服务端…</div>
      </div>
      <div class="head-badges">
        <span class="chip green" id="e2eePill">E2EE 端到端加密</span>
        <span class="chip" id="stunPill">STUN: —</span>
        <span class="chip" id="tokenPill">鉴权: —</span>
      </div>
    </div>

    <div class="banner" id="openWarn">
      <span>当前未设置访问密钥（Access Token）。公网部署建议设置密钥，防止陌生人占用服务器带宽。</span>
      <button class="btn sm primary" onclick="switchTab('settings')">立即设置</button>
    </div>

    <!-- TAB 1: OVERVIEW -->
    <section class="tab-panel active" id="tab-overview">
      <div class="kpi-grid">
        <div class="kpi-card">
          <div class="kpi-top">
            <span class="kpi-label">在线设备</span>
            <div class="kpi-icon"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="2" y="3" width="20" height="14" rx="2"/><path d="M8 21h8M12 17v4"/></svg></div>
          </div>
          <div class="kpi-val" id="kpiDevices">0</div>
          <div class="kpi-meta">已签名注册客户端</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-top">
            <span class="kpi-label">活跃会话</span>
            <div class="kpi-icon green"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M22 12h-4l-3 9L9 3l-3 9H2"/></svg></div>
          </div>
          <div class="kpi-val" id="kpiSessions">0</div>
          <div class="kpi-meta">正在进行中的远控</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-top">
            <span class="kpi-label">有效配对码</span>
            <div class="kpi-icon amber"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/></svg></div>
          </div>
          <div class="kpi-val" id="kpiPairings">0</div>
          <div class="kpi-meta">一次性与长期配对码</div>
        </div>
        <div class="kpi-card">
          <div class="kpi-top">
            <span class="kpi-label">累计中继流量</span>
            <div class="kpi-icon"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polyline points="22 12 18 12 15 21 9 3 6 12 2 12"/></svg></div>
          </div>
          <div class="kpi-val" id="kpiRelay">0 B</div>
          <div class="kpi-meta">P2P 直连不消耗流量</div>
        </div>
      </div>

      <div class="split">
        <div class="card">
          <div class="card-head">
            <div>
              <h2 class="card-title">客户端接入地址</h2>
              <div class="card-desc">复制到电脑端或 Android 端「远程控制 → 信令服务地址」即可直接连接</div>
            </div>
          </div>
          <div class="endpoint-list" id="clientEndpointsWrap">
            <div class="endpoint-box">
              <div class="endpoint-url" id="clientWsUrl">—</div>
              <button class="btn primary sm" onclick="copyText(document.getElementById('clientWsUrl').textContent)">复制</button>
            </div>
          </div>
          <div style="margin-top:14px;display:flex;flex-wrap:wrap;gap:8px;font-size:12px;color:var(--muted)">
            <span>配置文件：<code id="cfgPath" class="code-tag">server-config.json</code></span>
          </div>
        </div>

        <div class="card chart-card">
          <div class="card-head">
            <div>
              <h2 class="card-title">实时中继吞吐</h2>
              <div class="card-desc">最近 60s 加密中继速率</div>
            </div>
          </div>
          <div class="chart-wrap">
            <div class="chart-rate" id="liveRateText">0 B/s</div>
            <svg viewBox="0 0 300 84" preserveAspectRatio="none">
              <defs>
                <linearGradient id="sparkGrad" x1="0" y1="0" x2="0" y2="1">
                  <stop offset="0%" stop-color="var(--accent)" stop-opacity="0.32"/>
                  <stop offset="100%" stop-color="var(--accent)" stop-opacity="0.01"/>
                </linearGradient>
              </defs>
              <path id="sparkArea" fill="url(#sparkGrad)" d="M0,84 L300,84 Z"/>
              <path id="sparkLine" fill="none" stroke="var(--accent)" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round" d="M0,82 L300,82"/>
            </svg>
          </div>
        </div>
      </div>
    </section>

    <!-- TAB 2: ACTIVITY -->
    <section class="tab-panel" id="tab-activity">
      <div class="settings-stack">
        <div class="card">
          <div class="card-head">
            <div>
              <h2 class="card-title">活跃远控会话</h2>
              <div class="card-desc">仅展示元数据与加密中继字节数；支持一键强制断开异常会话</div>
            </div>
          </div>
          <div id="sessionsWrap"></div>
        </div>

        <div class="card">
          <div class="card-head">
            <div>
              <h2 class="card-title">在线设备</h2>
              <div class="card-desc">已通过 ECDSA 设备公钥签名认证并保持心跳的终端</div>
            </div>
          </div>
          <div id="devicesWrap"></div>
        </div>

        <div class="card">
          <div class="card-head">
            <div>
              <h2 class="card-title">实时事件日志</h2>
              <div class="card-desc">最近 50 条设备上下线、配对与密钥拦截记录（仅元数据，不含明文内容）</div>
            </div>
          </div>
          <div id="eventsWrap"></div>
        </div>
      </div>
    </section>

    <!-- TAB 3: SETTINGS -->
    <section class="tab-panel" id="tab-settings">
      <form id="cfgForm" onsubmit="saveConfig(event)" class="settings-stack">
        <div class="card">
          <div class="card-head">
            <div>
              <h2 class="card-title">网络与监听</h2>
              <div class="card-desc">修改监听地址或端口后自动保存并平滑重启服务，浏览器将自动跳转新端口</div>
            </div>
          </div>
          <div class="form-grid">
            <div class="field">
              <label for="bindAddress">监听地址</label>
              <input id="bindAddress" type="text" placeholder="0.0.0.0" required />
              <div class="quick-chips">
                <button type="button" class="quick-chip" onclick="setVal('bindAddress','0.0.0.0')">0.0.0.0 (IPv4 全部)</button>
                <button type="button" class="quick-chip" onclick="setVal('bindAddress','::')">:: (双栈)</button>
                <button type="button" class="quick-chip" onclick="setVal('bindAddress','127.0.0.1')">127.0.0.1 (仅本机)</button>
              </div>
            </div>
            <div class="field">
              <label for="port">服务端口（WebSocket + Web 控制台）</label>
              <input id="port" type="number" min="1" max="65535" required />
              <span class="field-hint">默认 9090，公网部署请确保防火墙已放行此 TCP 端口</span>
            </div>
            <div class="field">
              <label for="publicHost">公网域名或 IP（可选）</label>
              <input id="publicHost" type="text" placeholder="如 relay.example.com 或 1.2.3.4:9090" />
              <span class="field-hint">用于生成可直接复制给客户端的接入地址</span>
            </div>
            <div class="field">
              <label for="maxConnections">最大并发连接数</label>
              <input id="maxConnections" type="number" min="16" max="10000" required />
              <span class="field-hint">范围 16 – 10000，默认 512</span>
            </div>
            <div class="field">
              <label for="maxRelayKbps">单会话中继带宽上限 (kbps)</label>
              <input id="maxRelayKbps" type="number" min="0" max="1000000" />
              <span class="field-hint">0 表示不限速；如小水管 VPS 可设为 2000 – 4000</span>
            </div>
            <div class="field full">
              <div class="toggle-row">
                <div>
                  <div class="toggle-title">分享地址使用 WSS（HTTPS 反向代理）</div>
                  <div class="toggle-desc">服务器前置 Caddy / Nginx TLS 证书反代时开启，自动生成 wss:// 地址</div>
                </div>
                <label class="switch"><input id="useTls" type="checkbox" /><span class="slider"></span></label>
              </div>
            </div>
          </div>
        </div>

        <div class="card">
          <div class="card-head">
            <div>
              <h2 class="card-title">P2P 穿透（内置 STUN）与安全鉴权</h2>
              <div class="card-desc">以下配置点击保存后零中断热生效，不影响已有远控会话</div>
            </div>
          </div>
          <div class="form-grid">
            <div class="field">
              <div class="toggle-row" style="height:100%">
                <div>
                  <div class="toggle-title">启用内置 RFC 5389 STUN</div>
                  <div class="toggle-desc">为公网客户端提供低延迟 UDP NAT 打洞探测</div>
                </div>
                <label class="switch"><input id="enableStun" type="checkbox" /><span class="slider"></span></label>
              </div>
            </div>
            <div class="field">
              <label for="stunPort">STUN UDP 端口</label>
              <input id="stunPort" type="number" min="0" max="65535" />
              <span class="field-hint">默认 UDP 3478；填 0 表示关闭</span>
            </div>
            <div class="field full">
              <label for="accessToken">访问密钥（Access Token）</label>
              <div class="input-group">
                <input id="accessToken" type="text" placeholder="留空表示开放访问；建议公网部署时设置随机密钥" />
                <button type="button" class="btn" onclick="genToken()">随机生成</button>
                <button type="button" class="btn" onclick="setVal('accessToken','')">清空</button>
              </div>
              <span class="field-hint">启用后，/ws 握手与本 Web 管理面板均需验证密钥</span>
            </div>
          </div>
          <div style="display:flex;flex-wrap:wrap;gap:10px;margin-top:18px;padding-top:16px;border-top:1px solid var(--border)">
            <button class="btn primary" type="submit">保存并立即生效</button>
            <button class="btn" type="button" onclick="loadConfig(true)">重置为当前生效配置</button>
          </div>
        </div>
      </form>
    </section>
  </main>
</div>

<div class="toast-stack" id="toastStack"></div>

<div class="modal-bg" id="authModal">
  <div class="card modal">
    <div style="display:flex;align-items:center;gap:10px;margin-bottom:12px">
      <div class="brand-icon" style="width:34px;height:34px;border-radius:10px">
        <svg viewBox="0 0 24 24" width="17" height="17" fill="none" stroke="currentColor" stroke-width="2.2"><rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/></svg>
      </div>
      <div>
        <div class="card-title">访问密钥验证</div>
        <div class="card-desc" style="margin:0">请输入节点 Access Token 进入控制台</div>
      </div>
    </div>
    <div class="field" style="margin-bottom:14px">
      <input id="loginTokenInput" type="password" placeholder="输入 Access Token" onkeydown="if(event.key==='Enter')submitToken()" />
    </div>
    <button class="btn primary" style="width:100%" onclick="submitToken()">验证并进入</button>
    <div id="loginErr" style="color:var(--red);font-size:12.5px;margin-top:8px;min-height:18px"></div>
  </div>
</div>

<script>
const TITLES = { overview: '节点概览', activity: '设备与会话', settings: '服务端配置' };
let token = sessionStorage.getItem('pt_srv_token') || '';
let pollTimer = null;
let lastRelayBytes = null;
let lastRelayTs = null;
const rateHistory = new Array(24).fill(0);

function applyTheme(theme) {
  document.documentElement.setAttribute('data-theme', theme);
  localStorage.setItem('pt_srv_theme', theme);
  document.getElementById('themeLabel').textContent = theme === 'dark' ? '浅色' : '深色';
}
(function initTheme() {
  const saved = localStorage.getItem('pt_srv_theme');
  const preferred = saved || (window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light');
  applyTheme(preferred);
})();
function toggleTheme() {
  const cur = document.documentElement.getAttribute('data-theme') === 'dark' ? 'light' : 'dark';
  applyTheme(cur);
}

function switchTab(id) {
  document.querySelectorAll('.nav-item').forEach(b => b.classList.toggle('active', b.dataset.tab === id));
  document.querySelectorAll('.tab-panel').forEach(p => p.classList.toggle('active', p.id === 'tab-' + id));
  document.getElementById('pageTitle').textContent = TITLES[id] || '控制台';
}

function showToast(msg, isErr = false) {
  const stack = document.getElementById('toastStack');
  const el = document.createElement('div');
  el.className = 'toast-item ' + (isErr ? 'err' : 'ok');
  el.textContent = msg;
  stack.appendChild(el);
  setTimeout(() => { el.style.opacity = '0'; el.style.transition = 'opacity .25s'; setTimeout(() => el.remove(), 260); }, 2800);
}

function authHeaders() {
  const h = { 'Content-Type': 'application/json' };
  if (token) h['X-PlatformTools-Token'] = token;
  return h;
}
function setVal(id, v) { document.getElementById(id).value = v; }
function esc(s) { return String(s).replace(/[&<>"']/g, c => ({ '&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;' }[c])); }
function fmtBytes(b) {
  if (b >= 1073741824) return (b / 1073741824).toFixed(2) + ' GB';
  if (b >= 1048576) return (b / 1048576).toFixed(2) + ' MB';
  if (b >= 1024) return (b / 1024).toFixed(1) + ' KB';
  return Math.round(b) + ' B';
}
function fmtUptime(s) {
  const d = Math.floor(s / 86400), h = Math.floor((s % 86400) / 3600), m = Math.floor((s % 3600) / 60);
  if (d > 0) return `已运行 ${d}天 ${h}小时`;
  if (h > 0) return `已运行 ${h}小时 ${m}分`;
  return `已运行 ${m}分 ${s % 60}秒`;
}

function renderSparkline(bps) {
  rateHistory.push(Math.max(0, bps));
  if (rateHistory.length > 24) rateHistory.shift();
  const max = Math.max(1024, ...rateHistory);
  const pts = rateHistory.map((v, i) => {
    const x = (i / (rateHistory.length - 1)) * 300;
    const y = 80 - (v / max) * 66;
    return [x.toFixed(1), y.toFixed(1)];
  });
  const line = 'M' + pts.map(p => p[0] + ',' + p[1]).join(' L');
  document.getElementById('sparkLine').setAttribute('d', line);
  document.getElementById('sparkArea').setAttribute('d', line + ' L300,84 L0,84 Z');
  document.getElementById('liveRateText').textContent = fmtBytes(bps) + '/s';
}

async function checkAuthAndBoot() {
  const res = await fetch('/api/auth/check', { headers: authHeaders() });
  const data = await res.json();
  document.getElementById('logoutBtn').style.display = data.tokenRequired ? 'inline-flex' : 'none';
  if (data.tokenRequired && !data.authorized) {
    document.getElementById('authModal').style.display = 'grid';
    document.getElementById('loginTokenInput').focus();
    return;
  }
  document.getElementById('authModal').style.display = 'none';
  await loadConfig(false);
  await refreshStatus();
  if (pollTimer) clearInterval(pollTimer);
  pollTimer = setInterval(refreshStatus, 2500);
}

async function submitToken() {
  token = document.getElementById('loginTokenInput').value.trim();
  const res = await fetch('/api/auth/check', { headers: authHeaders() });
  const data = await res.json();
  if (!data.authorized) {
    document.getElementById('loginErr').textContent = '密钥不正确，请检查后重试。';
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

async function loadConfig(notify) {
  const res = await fetch('/api/config', { headers: authHeaders() });
  if (res.status === 401) { checkAuthAndBoot(); return; }
  const c = await res.json();
  document.getElementById('bindAddress').value = c.bindAddress || '0.0.0.0';
  document.getElementById('port').value = c.port || 9090;
  document.getElementById('enableStun').checked = !!c.enableStun;
  document.getElementById('stunPort').value = c.stunPort ?? 3478;
  document.getElementById('accessToken').value = c.accessToken || '';
  document.getElementById('maxConnections').value = c.maxConnections || 512;
  document.getElementById('maxRelayKbps').value = c.maxRelayKbpsPerSession ?? 0;
  document.getElementById('publicHost').value = c.publicHost || '';
  document.getElementById('useTls').checked = !!c.useTlsForShareUrl;
  if (notify) showToast('已重新读取当前生效配置');
}

let showVirtualNics = false;
function toggleVirtualNics() {
  showVirtualNics = !showVirtualNics;
  refreshStatus();
}

async function refreshStatus() {
  try {
    const res = await fetch('/api/status', { headers: authHeaders() });
    if (res.status === 401) { checkAuthAndBoot(); return; }
    const d = await res.json();
    document.getElementById('asideVersion').textContent = `Server · v${d.version}`;
    document.getElementById('sysInfo').textContent = `${d.os} · 监听 ${d.bindAddress}:${d.boundPort}`;
    document.getElementById('uptimeText').textContent = fmtUptime(d.uptimeSeconds);
    document.getElementById('stunPill').textContent = d.stunEnabled ? `STUN :${d.stunPort}` : 'STUN 已关闭';
    const tp = document.getElementById('tokenPill');
    tp.textContent = d.tokenEnabled ? '密钥保护已开启' : '开放访问';
    tp.className = 'chip ' + (d.tokenEnabled ? 'green' : 'amber');
    const epWrap = document.getElementById('clientEndpointsWrap');
    const eps = Array.isArray(d.clientEndpoints) && d.clientEndpoints.length
      ? d.clientEndpoints
      : [{ kind: 'local', label: '接入地址', url: d.clientWsUrl }];
    const primaryEps = eps.filter(e => e.kind !== 'virtual');
    const virtualEps = eps.filter(e => e.kind === 'virtual');
    const renderEp = ep => `<div class="endpoint-box">
      <span class="ep-tag ${esc(ep.kind === 'virtual' ? 'local' : ep.kind)}">${esc(ep.label)}</span>
      <div class="endpoint-url">${esc(ep.url)}</div>
      <button class="btn primary sm" onclick="copyText('${esc(ep.url).replace(/'/g, "\\'")}')">复制</button>
    </div>`;
    let epHtml = primaryEps.map(renderEp).join('');
    if (virtualEps.length) {
      epHtml += `<button type="button" class="btn sm" style="align-self:flex-start;margin-top:2px" onclick="toggleVirtualNics()">${showVirtualNics ? '收起' : '展开'}虚拟网卡 / 代理地址 (${virtualEps.length})</button>`;
      if (showVirtualNics) epHtml += virtualEps.map(renderEp).join('');
    }
    epWrap.innerHTML = epHtml;
    document.getElementById('cfgPath').textContent = d.configPath;
    document.getElementById('openWarn').style.display = d.tokenEnabled ? 'none' : 'flex';
    document.getElementById('logoutBtn').style.display = d.tokenEnabled ? 'inline-flex' : 'none';

    const s = d.snapshot;
    document.getElementById('kpiDevices').textContent = s.deviceCount;
    document.getElementById('kpiSessions').textContent = s.activeSessionCount;
    document.getElementById('kpiPairings').textContent = s.pairingCodeCount;
    document.getElementById('kpiRelay').textContent = fmtBytes(s.totalRelayedBytes);
    document.getElementById('navActiveBadge').textContent = s.activeSessionCount;

    const now = Date.now();
    if (lastRelayBytes !== null && now > lastRelayTs) {
      const bps = Math.max(0, (s.totalRelayedBytes - lastRelayBytes) / ((now - lastRelayTs) / 1000));
      renderSparkline(bps);
    }
    lastRelayBytes = s.totalRelayedBytes;
    lastRelayTs = now;

    const sw = document.getElementById('sessionsWrap');
    if (!s.sessions.length) {
      sw.innerHTML = '<div class="empty-state"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M22 12h-4l-3 9L9 3l-3 9H2"/></svg><span>暂无活跃远控会话</span></div>';
    } else {
      sw.innerHTML = '<table><thead><tr><th>会话 ID</th><th>被控端 ↔ 控制端</th><th>状态</th><th>中继流量</th><th style="text-align:right">操作</th></tr></thead><tbody>' +
        s.sessions.map(x => `<tr>
          <td><span class="code-tag">${esc(x.sessionId.slice(0,10))}</span></td>
          <td><span class="code-tag">${esc(x.hostDeviceId.slice(0,8))}</span> ↔ <span class="code-tag">${esc(x.controllerDeviceId.slice(0,8))}</span></td>
          <td><span class="chip ${x.authorized ? 'green' : 'amber'}" style="padding:3px 9px;font-size:11.5px">${x.authorized ? '已授权' : '等待确认'}</span></td>
          <td style="font-variant-numeric:tabular-nums">${fmtBytes(x.relayedBytes)}</td>
          <td style="text-align:right"><button class="btn danger sm" onclick="revokeSession('${esc(x.sessionId)}')">断开</button></td>
        </tr>`).join('') + '</tbody></table>';
    }

    const dw = document.getElementById('devicesWrap');
    if (!s.devices.length) {
      dw.innerHTML = '<div class="empty-state"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><rect x="2" y="3" width="20" height="14" rx="2"/><path d="M8 21h8M12 17v4"/></svg><span>暂无在线设备</span></div>';
    } else {
      dw.innerHTML = '<table><thead><tr><th>设备 ID</th><th>最近心跳</th></tr></thead><tbody>' +
        s.devices.map(x => `<tr>
          <td><span class="code-tag">${esc(x.deviceId)}</span></td>
          <td>${new Date(x.lastHeartbeatUtc).toLocaleTimeString()}</td>
        </tr>`).join('') + '</tbody></table>';
    }
    const ew = document.getElementById('eventsWrap');
    const evs = Array.isArray(s.recentEvents) ? s.recentEvents : [];
    if (!evs.length) {
      ew.innerHTML = '<div class="empty-state"><span>暂无事件记录</span></div>';
    } else {
      ew.innerHTML = '<table><thead><tr><th>时间</th><th>类型</th><th>详情</th></tr></thead><tbody>' +
        evs.slice(0, 25).map(ev => `<tr>
          <td style="white-space:nowrap;font-variant-numeric:tabular-nums">${new Date(ev.timestampUtc).toLocaleTimeString()}</td>
          <td><span class="chip ${ev.level === 'warn' ? 'amber' : (ev.level === 'ok' ? 'green' : '')}" style="padding:2px 8px;font-size:11px">${esc(ev.kind)}</span></td>
          <td>${esc(ev.detail)}</td>
        </tr>`).join('') + '</tbody></table>';
    }
  } catch { }
}

async function saveConfig(e) {
  e.preventDefault();
  const payload = {
    bindAddress: document.getElementById('bindAddress').value.trim(),
    port: parseInt(document.getElementById('port').value, 10),
    enableStun: document.getElementById('enableStun').checked,
    stunPort: parseInt(document.getElementById('stunPort').value || '0', 10),
    accessToken: document.getElementById('accessToken').value.trim(),
    maxConnections: parseInt(document.getElementById('maxConnections').value, 10),
    maxRelayKbpsPerSession: parseInt(document.getElementById('maxRelayKbps').value || '0', 10),
    publicHost: document.getElementById('publicHost').value.trim(),
    useTlsForShareUrl: document.getElementById('useTls').checked
  };
  const res = await fetch('/api/config', { method: 'POST', headers: authHeaders(), body: JSON.stringify(payload) });
  const data = await res.json();
  if (!res.ok) {
    showToast(data.error || '保存失败', true);
    return;
  }
  token = payload.accessToken;
  if (token) sessionStorage.setItem('pt_srv_token', token);
  else sessionStorage.removeItem('pt_srv_token');

  if (data.restartingListener) {
    showToast(`配置已保存，正在平滑切换至端口 ${data.newPort}…`);
    setTimeout(() => {
      if (location.port && String(data.newPort) !== location.port) location.port = String(data.newPort);
      else refreshStatus();
    }, 1000);
  } else {
    showToast('配置已保存并立即生效');
    refreshStatus();
  }
}

async function revokeSession(id) {
  await fetch(`/api/sessions/${encodeURIComponent(id)}/revoke`, { method: 'POST', headers: authHeaders() });
  showToast('已强制断开该会话');
  refreshStatus();
}

function genToken() {
  const bytes = new Uint8Array(18);
  crypto.getRandomValues(bytes);
  document.getElementById('accessToken').value = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
}

function copyText(text) {
  if (navigator.clipboard) navigator.clipboard.writeText(text);
  showToast('接入地址已复制到剪贴板');
}

checkAuthAndBoot();
</script>
</body>
</html>
""";
}
