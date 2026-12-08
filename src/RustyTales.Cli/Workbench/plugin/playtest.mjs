// Rusty Tales Playtest Plugin for Asset Studio Hub (`uiModule: "plugin/playtest.mjs"`).
// Self-contained ESM module: talks exclusively to the proxied Workbench API at `ctx.extBase`.

function esc(str) {
  return String(str ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

function browserReachableUrl(rawUrl) {
  if (!rawUrl) return '';
  try {
    const u = new URL(rawUrl);
    const pageHost = window.location.hostname;
    if ((u.hostname === '127.0.0.1' || u.hostname === 'localhost' || u.hostname === '0.0.0.0') && pageHost && pageHost !== '127.0.0.1' && pageHost !== 'localhost') {
      u.hostname = pageHost;
    }
    return u.toString();
  } catch {
    return rawUrl;
  }
}

export function mount(container, ctx) {
  let disposed = false;
  let status = null;
  let modules = [];
  let selectedCampaign = '';
  let seed = '1';
  let busy = false;
  let consoleLines = [];
  let history = [];
  let historyIdx = -1;
  let pollTimer = null;
  let activeIframeUrl = '';

  const extJson = async (path, init) => {
    const res = await fetch(`${ctx.extBase}${path}`, {
      headers: { 'Content-Type': 'application/json', ...(init?.headers ?? {}) },
      ...init,
    });
    const text = await res.text();
    let body = {};
    try {
      body = text ? JSON.parse(text) : {};
    } catch {
      body = { raw: text };
    }
    if (!res.ok) {
      throw new Error(body.error || `HTTP ${res.status}: ${text.slice(0, 160)}`);
    }
    return body;
  };

  const appendLog = (kind, text) => {
    const stamp = new Date().toLocaleTimeString([], { hour12: false });
    consoleLines.push({ stamp, kind, text: String(text ?? '') });
    if (consoleLines.length > 120) consoleLines = consoleLines.slice(-120);
    renderConsole();
  };

  container.innerHTML = `
    <div style="display:flex;flex-direction:column;height:100%;min-height:0">
      <div class="as-toolbar" data-role="toolbar">
        <div class="as-toolbar-group">
          <strong>🎮 Rusty Tales Playtest</strong>
          <span class="as-pill as-pill-muted" data-role="mod-badge">${esc(ctx.projectId)}</span>
          <span class="as-pill as-pill-muted" data-role="state-pill">Checking…</span>
        </div>
        <div class="as-toolbar-group">
          <select class="as-select" data-role="campaign-select" title="Campaign to launch via tales.start"></select>
          <label class="as-muted" style="font-size:11.5px;display:flex;align-items:center;gap:4px">
            Seed
            <input class="as-select" data-role="seed" value="1" style="width:68px" />
          </label>
          <button type="button" class="as-btn as-btn-sm as-btn-primary" data-act="start">▶ Start Playtest</button>
          <button type="button" class="as-btn as-btn-sm" data-act="stop" style="display:none">■ Stop</button>
          <button type="button" class="as-btn as-btn-sm" data-act="refresh">↻ Refresh</button>
          <a class="as-btn as-btn-sm" data-role="open-tab" target="_blank" rel="noreferrer" style="display:none">↗ Open Stream</a>
        </div>
      </div>

      <div class="as-detail-body" style="flex:1;min-height:0">
        <div class="as-stage-wrap" data-role="stage" style="flex:1;min-height:0;padding:0;position:relative;display:flex;flex-direction:column">
          <div data-role="empty-stage" style="padding:28px;max-width:680px;margin:auto;display:flex;flex-direction:column;gap:14px">
            <div class="as-panel">
              <h3 style="margin:0">Streamed Rusty Engine Playtest</h3>
              <p class="as-muted" style="margin:6px 0 0;font-size:12.5px;line-height:1.5">
                Start a live browser-streamed <code>rusty dev --output stream --live-debug</code> session hosted by
                the Rusty Tales Workbench, or attach to an already-running session below.
              </p>
              <div data-role="discovered" style="margin-top:12px;display:flex;flex-direction:column;gap:6px"></div>
            </div>
          </div>
          <iframe
            data-role="stream-frame"
            title="Rusty Tales Live Playtest"
            style="display:none;width:100%;height:100%;border:0;background:#0a0c10;flex:1"
            allow="autoplay; fullscreen"
          ></iframe>
        </div>

        <aside class="as-inspector" style="width:360px;max-width:42vw;display:flex;flex-direction:column;gap:10px;min-height:0">
          <h3>Live Game State</h3>
          <div class="as-panel" data-role="state-box" style="padding:10px;font-size:11.5px">
            <div class="as-muted">No active playtest session.</div>
          </div>

          <h3>Quick Actions</h3>
          <div class="as-btn-row" data-role="quick-cmds" style="flex-wrap:wrap;gap:6px">
            <button type="button" class="as-btn as-btn-sm" data-cmd="tales.state">State</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="tales.look">Look</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="tales.party">Party</button>
            <button type="button" class="as-btn as-btn-sm" data-act="start-campaign">Launch Campaign</button>
            <button type="button" class="as-btn as-btn-sm" data-cmd="help">Help</button>
          </div>

          <h3>&gt;_ Live-Debug Console</h3>
          <div
            data-role="console-log"
            class="as-mono"
            style="flex:1;min-height:180px;overflow:auto;background:rgba(0,0,0,0.35);border:1px solid var(--border);border-radius:6px;padding:8px;font-size:11px;line-height:1.45;white-space:pre-wrap;word-break:break-word"
          ></div>
          <form data-role="cmd-form" style="display:flex;gap:6px">
            <input
              class="as-select as-mono"
              data-role="cmd-input"
              placeholder="tales.start wizardry-delve · tales.look · help"
              style="flex:1;font-size:11.5px"
            />
            <button type="submit" class="as-btn as-btn-sm as-btn-primary">Run</button>
          </form>
        </aside>
      </div>
    </div>
  `;

  const modBadge = container.querySelector('[data-role="mod-badge"]');
  const statePill = container.querySelector('[data-role="state-pill"]');
  const campSelect = container.querySelector('[data-role="campaign-select"]');
  const seedInput = container.querySelector('[data-role="seed"]');
  const startBtn = container.querySelector('[data-act="start"]');
  const stopBtn = container.querySelector('[data-act="stop"]');
  const refreshBtn = container.querySelector('[data-act="refresh"]');
  const openTabLink = container.querySelector('[data-role="open-tab"]');
  const emptyStage = container.querySelector('[data-role="empty-stage"]');
  const discoveredEl = container.querySelector('[data-role="discovered"]');
  const streamFrame = container.querySelector('[data-role="stream-frame"]');
  const stateBox = container.querySelector('[data-role="state-box"]');
  const consoleLog = container.querySelector('[data-role="console-log"]');
  const cmdForm = container.querySelector('[data-role="cmd-form"]');
  const cmdInput = container.querySelector('[data-role="cmd-input"]');

  const renderConsole = () => {
    if (!consoleLog) return;
    if (consoleLines.length === 0) {
      consoleLog.innerHTML = '<span class="as-muted">Console ready. Start or attach to a session to send live-debug commands.</span>';
      return;
    }
    consoleLog.innerHTML = consoleLines
      .map((l) => {
        const color = l.kind === 'err' ? '#e56b6b' : l.kind === 'cmd' ? '#f5c542' : '#d6d0c4';
        return `<div style="color:${color}"><span style="opacity:0.45">[${esc(l.stamp)}]</span> ${esc(l.text)}</div>`;
      })
      .join('');
    consoleLog.scrollTop = consoleLog.scrollHeight;
  };

  const renderCampaignOptions = () => {
    if (!campSelect) return;
    const campaigns = modules.filter((m) => String(m.kind || '').toLowerCase() === 'campaign');
    if (!selectedCampaign) {
      const matching = campaigns.find((c) => Array.isArray(c.requires) && c.requires.includes(ctx.projectId));
      selectedCampaign = matching?.id || campaigns[0]?.id || '';
    }
    if (campaigns.length === 0) {
      campSelect.innerHTML = '<option value="">(no campaigns)</option>';
      campSelect.style.display = 'none';
      return;
    }
    campSelect.style.display = '';
    campSelect.innerHTML = campaigns
      .map((c) => `<option value="${esc(c.id)}" ${c.id === selectedCampaign ? 'selected' : ''}>Campaign: ${esc(c.title || c.id)}</option>`)
      .join('');
  };

  const renderStateBox = (st) => {
    if (!stateBox) return;
    if (!st) {
      stateBox.innerHTML = '<div class="as-muted">No live state snapshot yet.</div>';
      return;
    }
    const mode = st.mode || st.screen || st.phase || 'active';
    const campaign = st.campaign?.id || st.campaignId || st.campaign || '';
    const area = st.area?.id || st.areaId || st.area || '';
    const pos = Array.isArray(st.position) ? st.position.join(', ') : st.x != null && st.y != null ? `${st.x}, ${st.y}` : '';
    const partyCount = Array.isArray(st.party) ? st.party.length : null;
    const rows = [
      ['Mode', mode],
      campaign ? ['Campaign', campaign] : null,
      area ? ['Area', area] : null,
      pos ? ['Position', pos] : null,
      partyCount != null ? ['Party', `${partyCount} members`] : null,
    ].filter(Boolean);
    stateBox.innerHTML = `
      <div style="display:grid;grid-template-columns:92px 1fr;gap:4px 8px">
        ${rows.map(([k, v]) => `<span class="as-muted">${esc(k)}</span><span class="as-mono">${esc(v)}</span>`).join('')}
      </div>
      <details style="margin-top:8px">
        <summary class="as-muted" style="cursor:pointer">Raw state JSON</summary>
        <pre class="as-mono" style="margin:6px 0 0;max-height:180px;overflow:auto;font-size:10.5px">${esc(JSON.stringify(st, null, 2))}</pre>
      </details>
    `;
  };

  const renderStatus = () => {
    const running = Boolean(status?.running && status?.session?.url);
    const modKind = status?.moduleKind ? ` · ${status.moduleKind}` : '';
    if (modBadge) modBadge.textContent = `${status?.moduleId || ctx.projectId}${modKind}`;

    if (statePill) {
      statePill.className = `as-pill ${running ? 'as-pill-ok' : status?.available === false ? 'as-pill-warn' : 'as-pill-muted'}`;
      statePill.textContent = running
        ? `Live (${status.session.instance || `:${status.session.port}`})`
        : status?.available === false
          ? 'Game project unavailable'
          : 'Stopped';
    }

    if (startBtn) {
      startBtn.disabled = busy || status?.available === false;
      startBtn.textContent = busy ? 'Working…' : running ? '↻ Reconnect' : '▶ Start Playtest';
    }
    if (stopBtn) {
      stopBtn.style.display = running ? '' : 'none';
      stopBtn.disabled = busy;
    }

    const streamUrl = running ? browserReachableUrl(status.session.url) : '';
    if (openTabLink) {
      openTabLink.style.display = streamUrl ? '' : 'none';
      if (streamUrl) openTabLink.href = streamUrl;
    }

    if (running && streamUrl) {
      if (emptyStage) emptyStage.style.display = 'none';
      if (streamFrame) {
        streamFrame.style.display = 'block';
        if (activeIframeUrl !== streamUrl) {
          activeIframeUrl = streamUrl;
          streamFrame.src = streamUrl;
        }
      }
    } else {
      activeIframeUrl = '';
      if (streamFrame) {
        streamFrame.style.display = 'none';
        streamFrame.removeAttribute('src');
      }
      if (emptyStage) emptyStage.style.display = 'flex';
      if (discoveredEl) {
        const sessions = Array.isArray(status?.sessions) ? status.sessions : [];
        if (sessions.length === 0) {
          discoveredEl.innerHTML = '<div class="as-muted" style="font-size:12px">No running Rusty Engine stream sessions detected. Click <strong>Start Playtest</strong> to launch one.</div>';
        } else {
          discoveredEl.innerHTML =
            '<div class="as-muted" style="font-size:11.5px;margin-bottom:4px">Running stream sessions (click to attach):</div>' +
            sessions
              .map(
                (s) => `
              <div class="as-list-row" style="padding:6px 10px">
                <div>
                  <strong>${esc(s.label || s.instance || s.id)}</strong>
                  <span class="as-muted as-mono" style="margin-left:8px;font-size:11px">${esc(s.url)}</span>
                </div>
                <button type="button" class="as-btn as-btn-sm as-btn-primary" data-attach-url="${esc(s.url)}">Attach</button>
              </div>`,
              )
              .join('');
          discoveredEl.querySelectorAll('[data-attach-url]').forEach((btn) => {
            btn.addEventListener('click', () => {
              const url = btn.getAttribute('data-attach-url');
              if (url) void startOrAttach({ attachUrl: url });
            });
          });
        }
      }
    }

    renderStateBox(status?.state ?? null);
  };

  const refreshStatus = async (probe = true) => {
    try {
      status = await extJson(`/api/playtest/status?probe=${probe ? '1' : '0'}`);
      if (!disposed) renderStatus();
    } catch (e) {
      if (!disposed) {
        if (statePill) {
          statePill.className = 'as-pill as-pill-warn';
          statePill.textContent = 'Workbench unreachable';
        }
        appendLog('err', `Status check failed: ${e instanceof Error ? e.message : String(e)}`);
      }
    }
  };

  const loadModules = async () => {
    try {
      const res = await extJson('/api/modules');
      modules = Array.isArray(res.modules) ? res.modules : [];
      if (!disposed) renderCampaignOptions();
    } catch {
      // Optional; playtest works even if module catalogue isn't fetched
    }
  };

  const startOrAttach = async (opts = {}) => {
    if (busy) return;
    busy = true;
    renderStatus();
    try {
      const parsedSeed = Number.parseInt(seedInput?.value || seed || '1', 10);
      const body = opts.attachUrl
        ? { attachUrl: opts.attachUrl }
        : {
            seed: Number.isFinite(parsedSeed) && parsedSeed > 0 ? parsedSeed : 1,
            autoStartCampaign: Boolean(status?.isCampaign),
          };
      const res = await extJson('/api/playtest/start', {
        method: 'POST',
        body: JSON.stringify(body),
      });
      appendLog('out', res.startedMessage || `Playtest active at ${res.session?.url || ''}`);
      ctx.toast(res.startedMessage || 'Playtest session ready');
      await refreshStatus(true);
    } catch (e) {
      const msg = e instanceof Error ? e.message : String(e);
      appendLog('err', `Start failed: ${msg}`);
      ctx.toast(`Playtest start failed: ${msg}`);
    } finally {
      busy = false;
      if (!disposed) renderStatus();
    }
  };

  const stopSession = async () => {
    if (busy) return;
    busy = true;
    renderStatus();
    try {
      await extJson('/api/playtest/stop', { method: 'POST', body: '{}' });
      appendLog('out', 'Playtest session stopped.');
      ctx.toast('Playtest stopped');
      await refreshStatus(false);
    } catch (e) {
      appendLog('err', `Stop failed: ${e instanceof Error ? e.message : String(e)}`);
    } finally {
      busy = false;
      if (!disposed) renderStatus();
    }
  };

  const sendCommand = async (commandLine) => {
    const trimmed = String(commandLine || '').trim();
    if (!trimmed) return;
    history.push(trimmed);
    if (history.length > 50) history = history.slice(-50);
    historyIdx = history.length;
    appendLog('cmd', `> ${trimmed}`);
    try {
      const res = await extJson('/api/playtest/command', {
        method: 'POST',
        body: JSON.stringify({ command: trimmed }),
      });
      if (res.output) appendLog('out', res.output);
      if (res.state) {
        if (!status) status = {};
        status.state = res.state;
        renderStateBox(res.state);
      }
    } catch (e) {
      appendLog('err', e instanceof Error ? e.message : String(e));
    }
  };

  campSelect?.addEventListener('change', () => {
    selectedCampaign = campSelect.value;
  });
  seedInput?.addEventListener('input', () => {
    seed = seedInput.value;
  });
  startBtn?.addEventListener('click', () => void startOrAttach());
  stopBtn?.addEventListener('click', () => void stopSession());
  refreshBtn?.addEventListener('click', () => void refreshStatus(true));

  container.querySelectorAll('[data-cmd]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const cmd = btn.getAttribute('data-cmd');
      if (cmd) void sendCommand(cmd);
    });
  });
  container.querySelector('[data-act="start-campaign"]')?.addEventListener('click', () => {
    if (!selectedCampaign) {
      ctx.toast('Select a campaign first');
      return;
    }
    void sendCommand(`tales.start ${selectedCampaign}`);
  });

  cmdForm?.addEventListener('submit', (ev) => {
    ev.preventDefault();
    const val = cmdInput?.value || '';
    if (cmdInput) cmdInput.value = '';
    void sendCommand(val);
  });
  cmdInput?.addEventListener('keydown', (ev) => {
    if (ev.key === 'ArrowUp' && history.length > 0) {
      ev.preventDefault();
      historyIdx = Math.max(0, historyIdx - 1);
      cmdInput.value = history[historyIdx] || '';
    } else if (ev.key === 'ArrowDown' && history.length > 0) {
      ev.preventDefault();
      historyIdx = Math.min(history.length, historyIdx + 1);
      cmdInput.value = history[historyIdx] || '';
    }
  });

  renderConsole();
  void Promise.all([loadModules(), refreshStatus(true)]);
  pollTimer = window.setInterval(() => {
    if (!busy && status?.running) void refreshStatus(true);
  }, 6000);

  return () => {
    disposed = true;
    if (pollTimer !== null) window.clearInterval(pollTimer);
  };
}

export default mount;
