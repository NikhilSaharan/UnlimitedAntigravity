const uiToken = document.querySelector('meta[name="modelhub-ui-token"]')?.content || '';

const state = {
  tab: 'providers',
  providers: [],
  models: [],
  connect: null,
  logs: [],
  settings: null,
  filterSearch: '',
  filterProvider: '',
  filterCategory: 'chat',
  filterToolsOnly: false,
  filterVisionOnly: false,
  filterFreeOnly: false,
  filterMinContext: 0,
  modelStrategy: 'auto:balanced',
  modelWeights: { reliability: 50, speed: 25, intelligence: 25 },
  totalModelsCount: 0,
  categoryCounts: { chat: 0, image: 0, audio: 0, embeddings: 0 },
  providerCounts: {},
  addKeyProvider: null,
  showKeyPlaintext: false,
  clipboardCountdown: 0,
  testResult: null,
  toast: null,
  wipeModalOpen: false,
};

let clipboardTimer = null;
let logsTimer = null;

async function api(path, options = {}) {
  const headers = {
    'X-ModelHub-Ui-Token': uiToken,
    ...(options.headers || {}),
  };
  if (options.body && !headers['Content-Type']) {
    headers['Content-Type'] = 'application/json';
  }
  const res = await fetch(path, { ...options, headers });
  const text = await res.text();
  let data = null;
  try {
    data = text ? JSON.parse(text) : null;
  } catch {
    data = { raw: text };
  }
  if (!res.ok) {
    throw new Error(data?.error || `HTTP ${res.status}`);
  }
  return data;
}

function showToast(msg) {
  state.toast = msg;
  render();
  setTimeout(() => {
    if (state.toast === msg) {
      state.toast = null;
      render();
    }
  }, 3200);
}

function esc(value) {
  return String(value ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

function safeHttpUrl(value) {
  try {
    const u = new URL(String(value ?? ''), window.location.origin);
    if (u.protocol === 'https:' || u.protocol === 'http:') {
      return esc(u.href);
    }
  } catch {
    // fallback below
  }
  return '#';
}

function safeNum(value, min = 0, max = Number.MAX_SAFE_INTEGER, fallback = 0) {
  const n = Number(value);
  if (!Number.isFinite(n)) return fallback;
  return Math.min(max, Math.max(min, n));
}

async function loadTabData(tab) {
  if (tab === 'providers') {
    const res = await api('/api/ui/providers');
    state.providers = res.providers || [];
  } else if (tab === 'models') {
    const params = new URLSearchParams();
    if (state.filterSearch) params.set('search', state.filterSearch);
    if (state.filterProvider) params.set('provider', state.filterProvider);
    if (state.filterCategory) params.set('category', state.filterCategory);
    if (state.modelStrategy) params.set('strategy', state.modelStrategy);
    if (state.filterToolsOnly) params.set('toolsOnly', 'true');
    if (state.filterVisionOnly) params.set('visionOnly', 'true');
    if (state.filterFreeOnly) params.set('freeOnly', 'true');
    if (state.filterMinContext > 0) params.set('minContext', String(state.filterMinContext));
    const [modelsRes, provRes] = await Promise.all([
      api(`/api/ui/models?${params.toString()}`),
      state.providers.length ? Promise.resolve({ providers: state.providers }) : api('/api/ui/providers'),
    ]);
    state.models = modelsRes.models || [];
    state.modelStrategy = modelsRes.strategy || state.modelStrategy;
    state.modelWeights = modelsRes.weights || state.modelWeights;
    state.totalModelsCount = modelsRes.totalCount ?? state.models.length;
    state.categoryCounts = modelsRes.categoryCounts || state.categoryCounts;
    state.providerCounts = modelsRes.providerCounts || {};
    state.providers = provRes.providers || [];
  } else if (tab === 'connect') {
    state.connect = await api('/api/ui/connect');
  } else if (tab === 'logs') {
    const res = await api('/api/ui/logs?limit=200');
    state.logs = res.logs || [];
  } else if (tab === 'settings') {
    state.settings = await api('/api/ui/settings');
  }
}

async function switchTab(tab) {
  state.tab = tab;
  if (logsTimer) {
    clearInterval(logsTimer);
    logsTimer = null;
  }
  await loadTabData(tab);
  if (tab === 'logs') {
    logsTimer = setInterval(async () => {
      if (state.tab === 'logs') {
        await loadTabData('logs');
        render();
      }
    }, 3000);
  }
  render();
}

function copyWithAutoClear(text) {
  navigator.clipboard?.writeText(text);
  state.clipboardCountdown = 60;
  if (clipboardTimer) clearInterval(clipboardTimer);
  clipboardTimer = setInterval(() => {
    state.clipboardCountdown--;
    if (state.clipboardCountdown <= 0) {
      clearInterval(clipboardTimer);
      clipboardTimer = null;
      navigator.clipboard?.writeText('');
    }
    render();
  }, 1000);
  showToast('API key copied — clipboard will auto-clear in 60s.');
}

function renderProviders() {
  const cards = state.providers.map((p) => {
    const statusBadge = p.enabledKeyCount > 0
      ? `<span class="badge ok">${p.enabledKeyCount} active key(s)</span>`
      : `<span class="badge">${p.keyCount} key(s)</span>`;

    const keysHtml = (p.credentials || []).map((c) => `
      <div class="key-row">
        <div>
          <strong>${esc(c.label)}</strong>
          <span class="badge ${c.status === 'Valid' ? 'ok' : c.status === 'Invalid' ? 'err' : 'warn'}">${esc(c.status)}</span>
          ${c.accountId ? `<span class="mono" style="color:var(--text-muted)"> (${esc(c.accountId)})</span>` : ''}
        </div>
        <div class="row">
          <button class="btn sm" data-action="toggle-cred" data-id="${esc(c.id)}" data-enabled="${!c.enabled}">
            ${c.enabled ? 'Disable' : 'Enable'}
          </button>
          <button class="btn sm danger" data-action="del-cred" data-id="${esc(c.id)}">Delete</button>
        </div>
      </div>
    `).join('');

    return `
      <div class="card">
        <div class="card-header">
          <div>
            <h3 class="card-title">${esc(p.name)}</h3>
            <div style="font-size:12px;color:var(--text-muted);margin-top:2px;">
              ${esc(p.id)} &bull; ${p.modelCount} model(s)
            </div>
          </div>
          ${statusBadge}
        </div>
        ${keysHtml || '<div style="font-size:12px;color:var(--text-muted)">No API keys configured yet.</div>'}
        <div class="row" style="margin-top:auto;justify-content:space-between;">
          <button class="btn primary sm" data-action="open-add-key" data-provider="${esc(p.id)}">+ Add Key</button>
          <a class="btn sm" href="${safeHttpUrl(p.getApiKeyUrl)}" target="_blank" rel="noopener noreferrer">Get API Key &nearr;</a>
        </div>
      </div>
    `;
  }).join('');

  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">Providers</h1>
        <p class="page-sub">Manage DPAPI-encrypted API keys across all 9 providers. Keys are validated immediately.</p>
      </div>
      <button class="btn" data-action="refresh-all">Refresh All Catalogs</button>
    </div>
    <div class="grid-cards">${cards}</div>
  `;
}

function providerColor(provider) {
  const palette = {
    google: '#38bdf8',
    groq: '#f97316',
    openrouter: '#a855f7',
    nvidia: '#22c55e',
    cerebras: '#ec4899',
    mistral: '#eab308',
    cloudflare: '#f59e0b',
    vercel: '#e5e7eb',
    huggingface: '#fbbf24',
  };
  return palette[(provider || '').toLowerCase()] || '#60a5fa';
}

function renderModels() {
  const providerOpts = state.providers.map((p) =>
    `<option value="${esc(p.id)}" ${state.filterProvider === p.id ? 'selected' : ''}>${esc(p.name)}</option>`
  ).join('');

  const categories = [
    ['chat', `Chat models (${state.categoryCounts.chat || 0})`],
    ['image', `Image (${state.categoryCounts.image || 0})`],
    ['audio', `Audio (${state.categoryCounts.audio || 0})`],
    ['embeddings', `Embeddings (${state.categoryCounts.embeddings || 0})`],
    ['all', `All (${state.totalModelsCount || 0})`],
  ];

  const strategies = [
    ['auto:balanced', 'Balanced'],
    ['auto:smart', 'Smartest'],
    ['auto:fast', 'Fastest'],
    ['auto:reliable', 'Most reliable'],
  ];

  const totalProvModels = Object.values(state.providerCounts).reduce((a, b) => a + b, 0) || 1;
  const barSegments = Object.entries(state.providerCounts).map(([prov, count]) =>
    `<div style="width:${((count / totalProvModels) * 100).toFixed(1)}%;background:${providerColor(prov)}" title="${esc(prov)}: ${count}"></div>`
  ).join('');

  const topSummaryItems = state.models.slice(0, 15).map((m) => `
    <div class="summary-item">
      <div class="summary-name">
        <span class="dot" style="background:${providerColor(m.provider)}"></span>
        <span title="${esc(m.modelId)}">${esc(m.displayName || m.modelId.replace('models/', ''))}</span>
      </div>
      <span style="color:var(--text-muted);flex-shrink:0;">${m.score.toFixed(2)}</span>
    </div>
  `).join('');

  const rows = state.models.map((m, idx) => `
    <tr>
      <td style="color:var(--text-muted);width:36px;">${idx + 1}</td>
      <td>
        <div class="row" style="gap:6px;flex-wrap:wrap;">
          <span class="dot" style="background:${providerColor(m.provider)}"></span>
          <strong title="${esc(m.modelId)}">${esc(m.displayName || m.modelId)}</strong>
          <span class="badge info">${esc(m.provider)}</span>
          ${m.contextLength > 0 ? `<span class="badge">${m.contextLength >= 1000000 ? '1M ctx' : Math.round(m.contextLength / 1024) + 'K ctx'}</span>` : '<span class="badge">Unlimited ctx</span>'}
          ${m.supportsVision ? '<span class="badge ok">Vision</span>' : ''}
          ${m.supportsTools ? '<span class="badge ok">Tools</span>' : ''}
          ${m.isFree ? '<span class="badge ok">Free</span>' : ''}
        </div>
      </td>
      <td>
        <div class="meter">
          <div class="meter-track"><div class="meter-fill meter-rel" style="width:${safeNum(m.reliability, 0, 100)}%"></div></div>
          <span>${safeNum(m.reliability, 0, 100)}</span>
        </div>
      </td>
      <td>
        <div class="meter">
          <div class="meter-track"><div class="meter-fill meter-spd" style="width:${safeNum(m.speed, 0, 100)}%"></div></div>
          <span>${safeNum(m.speed, 0, 100)}</span>
        </div>
      </td>
      <td>
        <div class="meter">
          <div class="meter-track"><div class="meter-fill meter-int" style="width:${safeNum(m.rank, 0, 100)}%"></div></div>
          <input class="input" style="width:54px;padding:3px 6px;" type="number" min="1" max="100"
                 value="${safeNum(m.rank, 1, 100, 50)}" data-action="rank-model" data-provider="${esc(m.provider)}" data-model="${esc(m.modelId)}" />
        </div>
      </td>
      <td class="mono"><strong>${m.score.toFixed(3)}</strong></td>
      <td>
        <button class="btn sm ${m.enabled ? 'state-on' : 'state-off'}" data-action="toggle-model" data-provider="${esc(m.provider)}" data-model="${esc(m.modelId)}" data-enabled="${!m.enabled}">
          ${m.enabled ? 'On' : 'Off'}
        </button>
      </td>
    </tr>
  `).join('');

  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">Models</h1>
        <p class="page-sub">Pick a routing strategy. Scores update from live reliability, speed, and intelligence rank.</p>
      </div>
      <div class="row" style="flex-wrap:wrap;">
        <div class="seg-tabs">
          ${categories.map(([cat, label]) => `
            <button class="seg-btn ${state.filterCategory === cat ? 'active' : ''}" data-action="set-category" data-category="${cat}">${label}</button>
          `).join('')}
        </div>
        <button class="btn primary sm" data-action="refresh-all">Refresh</button>
      </div>
    </div>

    <div class="card" style="margin-bottom:14px;">
      <div class="card-header">
        <strong>Catalog Overview</strong>
        <span style="font-size:12px;color:var(--text-muted)">
          <strong>${state.totalModelsCount}</strong> total models &bull; ${Object.entries(state.providerCounts).map(([p, c]) => `${esc(p)}: ${c}`).join(' · ') || 'No providers'}
        </span>
      </div>
      <div class="budget-bar">${barSegments}</div>
      <div class="summary-grid">${topSummaryItems || '<span style="color:var(--text-muted);font-size:12px;">Add a provider key to populate models.</span>'}</div>
    </div>

    <div class="card" style="margin-bottom:14px;">
      <div class="card-header">
        <div>
          <strong>Routing strategy</strong>
          <div style="font-size:12px;color:var(--text-muted);margin-top:2px;">The order below is how <span class="mono">${esc(state.modelStrategy)}</span> routes requests right now.</div>
        </div>
        <span class="mono" style="font-size:12px;color:var(--text-muted)">
          reliability ${state.modelWeights.reliability}% &middot; speed ${state.modelWeights.speed}% &middot; intelligence ${state.modelWeights.intelligence}%
        </span>
      </div>
      <div class="seg-tabs" style="align-self:flex-start;">
        ${strategies.map(([strat, label]) => `
          <button class="seg-btn ${state.modelStrategy === strat ? 'active' : ''}" data-action="set-strategy" data-strategy="${strat}">${label}</button>
        `).join('')}
      </div>
    </div>

    <div class="toolbar">
      <input id="model-search" class="input" style="max-width:240px;" placeholder="Search models or providers..." value="${esc(state.filterSearch)}" />
      <select id="model-provider-filter" class="select" style="max-width:170px;">
        <option value="">All Providers</option>
        ${providerOpts}
      </select>
      <button class="pill-toggle ${state.filterVisionOnly ? 'active' : ''}" data-action="toggle-pill" data-pill="vision">Vision</button>
      <button class="pill-toggle ${state.filterToolsOnly ? 'active' : ''}" data-action="toggle-pill" data-pill="tools">Tools</button>
      <button class="pill-toggle ${state.filterFreeOnly ? 'active' : ''}" data-action="toggle-pill" data-pill="free">Free</button>
      <div class="seg-tabs">
        ${[[0, 'Any context'], [32768, '32K+'], [131072, '128K+'], [1000000, '1M+']].map(([ctxVal, label]) => `
          <button class="seg-btn ${state.filterMinContext === ctxVal ? 'active' : ''}" data-action="set-min-ctx" data-ctx="${ctxVal}">${label}</button>
        `).join('')}
      </div>
      <div class="row" style="margin-left:auto;">
        <button class="btn sm" data-action="bulk-models" data-enabled="true">Enable all</button>
        <button class="btn sm" data-action="bulk-models" data-enabled="false">Disable all</button>
      </div>
    </div>

    <div style="font-size:12px;color:var(--text-muted);margin-bottom:8px;">${state.models.length} of ${state.totalModelsCount} shown models are in this chain</div>
    <div class="table-wrap">
      <table>
        <thead>
          <tr><th>#</th><th>Model</th><th>Reliability</th><th>Speed</th><th>Intelligence</th><th>Score</th><th>On</th></tr>
        </thead>
        <tbody>${rows || '<tr><td colspan="7" style="color:var(--text-muted)">No models match the current filter.</td></tr>'}</tbody>
      </table>
    </div>
  `;
}

function renderConnect() {
  const c = state.connect || {};
    const maskedKey = c.localApiKey
    ? (state.showKeyPlaintext ? c.localApiKey : '•'.repeat(24) + c.localApiKey.slice(-6))
    : 'Generating...';

  const bridgeHtml = !c.isAgyByomInstalled ? `
      <div class="card" style="border:1px solid var(--err);">
        <h3 class="card-title" style="color:var(--err);">Antigravity Bridge Missing</h3>
        <p style="font-size:13px;margin:8px 0;">agy-byom CLI not found. Click to install and connect automatically.</p>
        <button class="btn primary" data-action="connect-antigravity">Install &amp; Connect Antigravity</button>
      </div>
  ` : '';

  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">Connect</h1>
        <p class="page-sub">Point Antigravity, Cursor, or any OpenAI SDK client at your local loopback gateway.</p>
      </div>
    </div>
    <div class="grid-cards">
      ${bridgeHtml}
      <div class="card">
        <h3 class="card-title">OpenAI-Compatible Endpoint</h3>
        <div class="field">
          <label>Unified Base URL</label>
          <div class="row">
            <input class="input mono" readonly value="${esc(c.baseUrl || '')}" />
            <button class="btn sm" data-action="copy-text" data-text="${esc(c.baseUrl || '')}">Copy</button>
          </div>
        </div>
        <div class="field">
          <label>Local Bearer API Key ${state.clipboardCountdown > 0 ? `(auto-clears in ${state.clipboardCountdown}s)` : ''}</label>
          <div class="row">
            <input class="input mono" readonly value="${esc(maskedKey)}" />
            <button class="btn sm" data-action="toggle-show-key">${state.showKeyPlaintext ? 'Hide' : 'Show'}</button>
            <button class="btn sm primary" data-action="copy-key">Copy</button>
          </div>
        </div>
        <div class="row">
          <button class="btn sm danger" data-action="regen-key">Regenerate Key</button>
          <span style="font-size:12px;color:var(--text-muted)">Available models: ${c.availableModelsCount ?? 0}</span>
        </div>
      </div>

      <div class="card">
        <h3 class="card-title">Diagnostics &amp; Antigravity Bridge</h3>
        <p style="font-size:13px;color:var(--text-muted);margin:0;">
          Virtual routers: ${(c.virtualModels || []).map((v) => `<span class="badge info">${esc(v)}</span>`).join(' ')}
        </p>
        <div class="row">
          <button class="btn primary" data-action="test-gateway">Test Connection</button>
          ${c.isAgyByomInstalled ? `
            <button class="btn" data-action="connect-antigravity">
              ${c.antigravityConnected ? 'Re-sync Antigravity ✓' : 'Connect to Antigravity'}
            </button>
            ${c.antigravityConnected ? '<button class="btn danger sm" data-action="disconnect-antigravity">Disconnect</button>' : ''}
          ` : ''}
        </div>
        ${state.testResult ? `
          <div class="key-row">
            <div>
              <span class="badge ${state.testResult.ok ? 'ok' : 'err'}">${state.testResult.ok ? 'PASS' : 'FAIL'}</span>
              <span class="mono">${esc(state.testResult.model || '')}</span>
              &bull; ${state.testResult.latencyMs} ms
              <div style="margin-top:4px;color:var(--text-muted)">${esc(state.testResult.message)}</div>
            </div>
          </div>
        ` : ''}
      </div>
    </div>
  `;
}

function renderLogs() {
  const rows = state.logs.map((l) => {
    const statusCls = l.statusCode >= 200 && l.statusCode < 300 ? 'ok' : l.statusCode >= 500 ? 'err' : 'warn';
    return `
      <tr>
        <td class="mono">${esc(new Date(l.timestamp).toLocaleTimeString())}</td>
        <td><span class="badge info">${esc(l.provider)}</span></td>
        <td class="mono">${esc(l.model)}</td>
        <td><span class="badge ${statusCls}">${safeNum(l.statusCode, 0, 999)}</span></td>
        <td>${safeNum(l.latencyMs)} ms</td>
        <td>${safeNum(l.ttfbMs)} ms</td>
        <td>${safeNum(l.promptTokens)} / ${safeNum(l.completionTokens)}</td>
        <td>${safeNum(l.attempts)}</td>
        <td style="color:var(--text-muted)">${esc(l.failoverReason || '-')}</td>
      </tr>
    `;
  }).join('');

  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">Activity Log</h1>
        <p class="page-sub">Metadata-only telemetry (zero prompt or secret content logged). Auto-refreshes every 3s.</p>
      </div>
      <div class="row">
        <button class="btn" data-action="refresh-logs">Refresh</button>
        <button class="btn danger" data-action="clear-logs">Clear Logs</button>
      </div>
    </div>
    <div class="table-wrap">
      <table>
        <thead>
          <tr><th>Time</th><th>Provider</th><th>Model</th><th>Status</th><th>Latency</th><th>TTFB</th><th>Tokens (In/Out)</th><th>Attempts</th><th>Failover</th></tr>
        </thead>
        <tbody>${rows || '<tr><td colspan="9" style="color:var(--text-muted)">No requests logged yet.</td></tr>'}</tbody>
      </table>
    </div>
  `;
}

function renderSettings() {
  const s = state.settings || { port: 3101, runOnStartup: false, minimizeToTray: true, defaultAutoMode: 'auto' };
  return `
    <div class="page-header">
      <div>
        <h1 class="page-title">Settings</h1>
        <p class="page-sub">Configure gateway port, Windows tray/startup behavior, backup/restore, or master wipe.</p>
      </div>
    </div>
    <div class="grid-cards">
      <div class="card">
        <h3 class="card-title">Gateway &amp; Desktop</h3>
        <div class="field">
          <label>Gateway Port (requires restart to rebind)</label>
          <input id="set-port" class="input" type="number" min="1024" max="65535" value="${s.port}" />
        </div>
        <div class="field">
          <label>Default Virtual Mode</label>
          <select id="set-mode" class="select">
            ${['auto', 'auto:balanced', 'auto:smart', 'auto:fast', 'auto:reliable'].map((m) =>
              `<option value="${m}" ${s.defaultAutoMode === m ? 'selected' : ''}>${m}</option>`
            ).join('')}
          </select>
        </div>
        <label class="row"><input type="checkbox" id="set-startup" ${s.runOnStartup ? 'checked' : ''} /> Run ModelHub on Windows startup</label>
        <label class="row"><input type="checkbox" id="set-tray" ${s.minimizeToTray ? 'checked' : ''} /> Minimize to System Tray on close</label>
        <button class="btn primary" data-action="save-settings">Save Settings</button>
      </div>

      <div class="card">
        <h3 class="card-title">Backup, Restore &amp; Reset</h3>
        <p style="font-size:12px;color:var(--text-muted);margin:0;">
          Backups export settings and model ranks (never plaintext API keys).
        </p>
        <div class="row">
          <button class="btn" data-action="export-backup">Export Backup JSON</button>
          <label class="btn" style="cursor:pointer;">
            Restore Backup JSON
            <input type="file" id="restore-file" accept=".json" style="display:none;" />
          </label>
        </div>
        <hr style="border:0;border-top:1px solid var(--border);width:100%;" />
        <button class="btn danger" data-action="open-wipe">Master Wipe All Data</button>
      </div>
    </div>
  `;
}

function renderModals() {
  let html = '';
  if (state.addKeyProvider) {
    const prov = state.providers.find((p) => p.id === state.addKeyProvider);
    html += `
      <div class="modal-backdrop">
        <div class="modal">
          <h3 class="card-title">Add API Key — ${esc(prov?.name || state.addKeyProvider)}</h3>
          <div class="field">
            <label>Key Label</label>
            <input id="modal-label" class="input" placeholder="e.g. Personal Free Key" value="Default Key" />
          </div>
          <div class="field">
            <label>API Key (DPAPI encrypted on save)</label>
            <input id="modal-apikey" class="input mono" type="password" placeholder="Paste API key..." />
          </div>
          ${prov?.requiresAccountId ? `
            <div class="field">
              <label>Cloudflare Account ID (32 hex chars)</label>
              <input id="modal-accountid" class="input mono" placeholder="e.g. 0123456789abcdef0123456789abcdef" />
            </div>
          ` : ''}
          <div class="row" style="justify-content:flex-end;">
            <button class="btn" data-action="close-modal">Cancel</button>
            <button class="btn primary" data-action="submit-key">Verify &amp; Save</button>
          </div>
        </div>
      </div>
    `;
  }

  if (state.wipeModalOpen) {
    html += `
      <div class="modal-backdrop">
        <div class="modal">
          <h3 class="card-title" style="color:#f87171;">Confirm Master Wipe</h3>
          <p style="margin:0;color:var(--text-muted);">
            This permanently deletes all stored API keys, models, cooldowns, logs, and settings. This cannot be undone.
          </p>
          <div class="row" style="justify-content:flex-end;">
            <button class="btn" data-action="close-wipe">Cancel</button>
            <button class="btn danger" data-action="confirm-wipe">Yes, Wipe Everything</button>
          </div>
        </div>
      </div>
    `;
  }
  return html;
}

function render() {
  const navItems = [
    ['providers', 'Providers'],
    ['models', 'Models'],
    ['connect', 'Connect'],
    ['logs', 'Activity Log'],
    ['settings', 'Settings'],
  ];

  let bodyHtml = '';
  if (state.tab === 'providers') bodyHtml = renderProviders();
  else if (state.tab === 'models') bodyHtml = renderModels();
  else if (state.tab === 'connect') bodyHtml = renderConnect();
  else if (state.tab === 'logs') bodyHtml = renderLogs();
  else if (state.tab === 'settings') bodyHtml = renderSettings();

  document.getElementById('app').innerHTML = `
    <div class="layout">
      <aside class="sidebar">
        <div class="brand">
          <div class="brand-title">ModelHub</div>
          <div class="brand-sub">Unlimited Antigravity</div>
        </div>
        ${navItems.map(([id, label]) => `
          <button class="nav-btn ${state.tab === id ? 'active' : ''}" data-nav="${id}">${label}</button>
        `).join('')}
        <div class="sidebar-footer">
          <div><span class="status-dot"></span>Loopback Active</div>
          <div class="mono" style="margin-top:4px;">${esc(location.host)}</div>
        </div>
      </aside>
      <main class="main">${bodyHtml}</main>
    </div>
    ${renderModals()}
    ${state.toast ? `<div class="toast">${esc(state.toast)}</div>` : ''}
  `;
}

document.addEventListener('click', async (e) => {
  const navBtn = e.target.closest('[data-nav]');
  if (navBtn) {
    await switchTab(navBtn.dataset.nav);
    return;
  }

  const actionEl = e.target.closest('[data-action]');
  if (!actionEl) return;
  if (actionEl.disabled || actionEl.dataset.loading === 'true') return;
  const action = actionEl.dataset.action;

  const isButton = actionEl.tagName === 'BUTTON' || actionEl.classList.contains('btn');
  const originalHtml = isButton ? actionEl.innerHTML : null;
  if (isButton) {
    actionEl.disabled = true;
    actionEl.dataset.loading = 'true';
    actionEl.innerHTML = `<span class="btn-spinner" aria-hidden="true"></span>${originalHtml}`;
  }

  try {
    if (action === 'open-add-key') {
      state.addKeyProvider = actionEl.dataset.provider;
      render();
    } else if (action === 'close-modal') {
      state.addKeyProvider = null;
      render();
    } else if (action === 'submit-key') {
      const label = document.getElementById('modal-label')?.value || 'Default Key';
      const apiKey = document.getElementById('modal-apikey')?.value || '';
      const accountId = document.getElementById('modal-accountid')?.value || null;
      const res = await api('/api/ui/credentials', {
        method: 'POST',
        body: JSON.stringify({ providerId: state.addKeyProvider, label, apiKey, accountId }),
      });
      state.addKeyProvider = null;
      await loadTabData('providers');
      render();
      showToast(`Key ${res.keyStatus}: ${res.discoveredModelsCount || 0} model(s) discovered.`);
    } else if (action === 'toggle-cred') {
      await api(`/api/ui/credentials/${actionEl.dataset.id}`, {
        method: 'PATCH',
        body: JSON.stringify({ enabled: actionEl.dataset.enabled === 'true' }),
      });
      await loadTabData('providers');
      render();
    } else if (action === 'del-cred') {
      await api(`/api/ui/credentials/${actionEl.dataset.id}`, { method: 'DELETE' });
      await loadTabData('providers');
      render();
      showToast('Credential removed.');
    } else if (action === 'sync-benchmarks') {
      const res = await api('/api/ui/models/sync-benchmarks', { method: 'POST' });
      await loadTabData('models');
      render();
      showToast(`Synced OpenRouter rankings (${res.updatedCount ?? 0} updated, ${res.catalogSize ?? 0} indexed).`);
    } else if (action === 'verify-models') {
      showToast('Verifying models across all providers...');
      const res = await api('/api/ui/models/verify', { method: 'POST' });
      await loadTabData('models');
      render();
      showToast(`Verified ${res.checkedCount ?? 0} models: ${res.workingCount ?? 0} working, ${res.disabledCount ?? 0} unavailable disabled.`);
    } else if (action === 'refresh-all') {
      const res = await api('/api/ui/models/refresh', { method: 'POST' });
      await loadTabData(state.tab);
      render();
      showToast(`Catalog refreshed (${res.totalModels ?? 0} total models).`);
    } else if (action === 'set-category') {
      state.filterCategory = actionEl.dataset.category;
      await loadTabData('models');
      render();
    } else if (action === 'set-strategy') {
      const strat = actionEl.dataset.strategy;
      await api('/api/ui/routing/strategy', {
        method: 'POST',
        body: JSON.stringify({ strategy: strat }),
      });
      state.modelStrategy = strat;
      await loadTabData('models');
      render();
      showToast(`Routing strategy set to ${strat}.`);
    } else if (action === 'toggle-pill') {
      const pill = actionEl.dataset.pill;
      if (pill === 'vision') state.filterVisionOnly = !state.filterVisionOnly;
      if (pill === 'tools') state.filterToolsOnly = !state.filterToolsOnly;
      if (pill === 'free') state.filterFreeOnly = !state.filterFreeOnly;
      await loadTabData('models');
      render();
    } else if (action === 'set-min-ctx') {
      state.filterMinContext = parseInt(actionEl.dataset.ctx || '0', 10);
      await loadTabData('models');
      render();
    } else if (action === 'bulk-models') {
      const enabled = actionEl.dataset.enabled === 'true';
      await api('/api/ui/models/bulk-toggle', {
        method: 'POST',
        body: JSON.stringify({
          enabled,
          provider: state.filterProvider || null,
          category: state.filterCategory || 'chat',
        }),
      });
      await loadTabData('models');
      render();
      showToast(enabled ? 'All matching models enabled.' : 'All matching models disabled.');
    } else if (action === 'toggle-model') {
      await api('/api/ui/models', {
        method: 'PATCH',
        body: JSON.stringify({
          provider: actionEl.dataset.provider,
          modelId: actionEl.dataset.model,
          enabled: actionEl.dataset.enabled === 'true',
        }),
      });
      await loadTabData('models');
      render();
    } else if (action === 'copy-text') {
      navigator.clipboard?.writeText(actionEl.dataset.text || '');
      showToast('Copied to clipboard.');
    } else if (action === 'toggle-show-key') {
      state.showKeyPlaintext = !state.showKeyPlaintext;
      render();
    } else if (action === 'copy-key') {
      if (state.connect?.localApiKey) copyWithAutoClear(state.connect.localApiKey);
    } else if (action === 'regen-key') {
      const res = await api('/api/ui/connect/regenerate-key', { method: 'POST' });
      state.connect.localApiKey = res.localApiKey;
      render();
      showToast('Local API key regenerated.');
    } else if (action === 'test-gateway') {
      state.testResult = await api('/api/ui/connect/test', { method: 'POST' });
      render();
    } else if (action === 'connect-antigravity') {
      const res = await api('/api/ui/connect/antigravity', { method: 'POST' });
      await loadTabData('connect');
      render();
      showToast(res.message || 'Connected.');
    } else if (action === 'disconnect-antigravity') {
      const res = await api('/api/ui/connect/antigravity', { method: 'DELETE' });
      await loadTabData('connect');
      render();
      showToast(res.message || 'Disconnected.');
    } else if (action === 'refresh-logs') {
      await loadTabData('logs');
      render();
    } else if (action === 'clear-logs') {
      await api('/api/ui/logs', { method: 'DELETE' });
      await loadTabData('logs');
      render();
      showToast('Logs cleared.');
    } else if (action === 'save-settings') {
      const port = parseInt(document.getElementById('set-port')?.value || '3101', 10);
      const defaultAutoMode = document.getElementById('set-mode')?.value || 'auto';
      const runOnStartup = !!document.getElementById('set-startup')?.checked;
      const minimizeToTray = !!document.getElementById('set-tray')?.checked;
      state.settings = await api('/api/ui/settings', {
        method: 'PUT',
        body: JSON.stringify({ port, runOnStartup, minimizeToTray, defaultAutoMode }),
      });
      render();
      showToast('Settings saved.');
    } else if (action === 'export-backup') {
      const backup = await api('/api/ui/backup');
      const blob = new Blob([JSON.stringify(backup, null, 2)], { type: 'application/json' });
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = `modelhub-backup-${new Date().toISOString().slice(0, 10)}.json`;
      a.click();
      URL.revokeObjectURL(url);
      showToast('Backup exported.');
    } else if (action === 'open-wipe') {
      state.wipeModalOpen = true;
      render();
    } else if (action === 'close-wipe') {
      state.wipeModalOpen = false;
      render();
    } else if (action === 'confirm-wipe') {
      await api('/api/ui/wipe', { method: 'POST' });
      state.wipeModalOpen = false;
      await loadTabData(state.tab);
      render();
      showToast('All data wiped.');
    }
  } catch (err) {
    showToast(`Error: ${err.message}`);
  } finally {
    if (isButton && actionEl.isConnected) {
      actionEl.innerHTML = originalHtml;
      actionEl.disabled = false;
      delete actionEl.dataset.loading;
    }
  }
});

document.addEventListener('change', async (e) => {
  if (e.target.id === 'model-provider-filter') {
    state.filterProvider = e.target.value;
    await loadTabData('models');
    render();
  } else if (e.target.id === 'filter-tools') {
    state.filterToolsOnly = e.target.checked;
    await loadTabData('models');
    render();
  } else if (e.target.id === 'filter-free') {
    state.filterFreeOnly = e.target.checked;
    await loadTabData('models');
    render();
  } else if (e.target.dataset?.action === 'rank-model') {
    const rank = parseInt(e.target.value, 10);
    if (!Number.isNaN(rank)) {
      await api('/api/ui/models', {
        method: 'PATCH',
        body: JSON.stringify({
          provider: e.target.dataset.provider,
          modelId: e.target.dataset.model,
          rank,
        }),
      });
      showToast('Rank updated.');
    }
  } else if (e.target.id === 'restore-file' && e.target.files?.[0]) {
    const text = await e.target.files[0].text();
    const res = await api('/api/ui/backup/restore', { method: 'POST', body: text });
    showToast(`Restored ${res.restoredSettings} setting(s) and ${res.restoredModels} model preference(s).`);
  }
});

let searchDebounce = null;
document.addEventListener('input', (e) => {
  if (e.target.id === 'model-search') {
    state.filterSearch = e.target.value;
    clearTimeout(searchDebounce);
    searchDebounce = setTimeout(async () => {
      await loadTabData('models');
      render();
    }, 220);
  }
});

switchTab('providers');
