// Sleep Approval Desk & Offline SleepDirector Workbench module
// Dynamically imported by app.js via /api/workbench/capabilities

const STYLE_ID = 'cre-approval-desk-style';

const state = {
  api: null,
  drawerOpen: false,
  pendingItems: [],
  lastSleepSummary: null,
  busy: false,
  mounted: false
};

function escapeHtml(text) {
  return String(text ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

function injectStyles() {
  if (document.getElementById(STYLE_ID)) return;
  const style = document.createElement('style');
  style.id = STYLE_ID;
  style.textContent = `
    .ad-toolbar-group {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      margin-left: 8px;
    }

    .ad-badge {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      min-width: 18px;
      height: 18px;
      padding: 0 5px;
      border-radius: 999px;
      font-size: 11px;
      font-weight: 600;
      background: var(--accent-soft, rgba(160, 110, 60, 0.16));
      color: var(--accent, #9b6028);
    }

    .ad-drawer {
      position: fixed;
      top: 56px;
      right: 16px;
      bottom: 16px;
      width: min(440px, calc(100vw - 32px));
      z-index: 950;
      display: flex;
      flex-direction: column;
      gap: 10px;
      padding: 14px;
      border-radius: 12px;
      border: 1px solid var(--panel-border);
      background: var(--surface);
      color: var(--text);
      box-shadow: 0 14px 38px rgba(0, 0, 0, 0.28);
      overflow: hidden;
    }

    .ad-drawer.hidden {
      display: none !important;
    }

    .ad-drawer-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
      border-bottom: 1px solid var(--panel-border);
      padding-bottom: 8px;
    }

    .ad-drawer-header h3 {
      margin: 0;
      font-size: 13px;
      letter-spacing: 0.3px;
      text-transform: uppercase;
      color: var(--accent);
    }

    .ad-actions-bar {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
      flex-wrap: wrap;
    }

    .ad-summary-box {
      padding: 8px 10px;
      border-radius: 8px;
      background: var(--code-bg);
      border: 1px solid var(--panel-border);
      font-size: 11px;
      line-height: 1.5;
    }

    .ad-items-list {
      flex: 1;
      overflow-y: auto;
      display: flex;
      flex-direction: column;
      gap: 8px;
      padding-right: 2px;
    }

    .ad-item-card {
      padding: 9px 10px;
      border-radius: 8px;
      border: 1px solid var(--panel-border);
      background: var(--code-bg);
      display: flex;
      flex-direction: column;
      gap: 6px;
      font-size: 12px;
    }

    .ad-item-top {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 6px;
    }

    .ad-kind-pill {
      font-size: 10px;
      padding: 1px 6px;
      border-radius: 4px;
      font-family: var(--font-mono);
      background: var(--accent-soft, rgba(160, 110, 60, 0.16));
      color: var(--accent, #9b6028);
    }

    .ad-item-actions {
      display: flex;
      gap: 6px;
      flex-wrap: wrap;
    }
  `;
  document.head.appendChild(style);
}

function ensureUiMounted() {
  if (state.mounted) return;
  injectStyles();

  const topbarRight = document.querySelector('.topbar-right');
  if (topbarRight) {
    const group = document.createElement('div');
    group.className = 'ad-toolbar-group';
    group.id = 'ad-toolbar-group';
    group.innerHTML = `
      <button type="button" class="btn btn-xs btn-secondary" id="ad-btn-run-sleep" title="Run Offline M3 Sleep Cycle">Run Sleep Cycle</button>
      <button type="button" class="btn btn-xs" id="ad-btn-toggle-desk" aria-expanded="false">
        Sleep Desk <span class="ad-badge" id="ad-pending-badge">0</span>
      </button>
    `;
    topbarRight.appendChild(group);
  }

  let drawer = document.getElementById('ad-drawer');
  if (!drawer) {
    drawer = document.createElement('aside');
    drawer.id = 'ad-drawer';
    drawer.className = 'ad-drawer hidden';
    drawer.setAttribute('aria-label', 'Sleep Approval Desk');
    drawer.innerHTML = `
      <div class="ad-drawer-header">
        <h3>Sleep Approval Desk</h3>
        <div style="display:flex;gap:6px;align-items:center;">
          <button type="button" class="btn btn-xs" id="ad-btn-refresh">Refresh</button>
          <button type="button" class="btn btn-xs" id="ad-btn-close">Close</button>
        </div>
      </div>

      <div class="ad-actions-bar">
        <span class="muted" id="ad-status-line">0 pending proposals</span>
        <button type="button" class="btn btn-xs btn-primary" id="ad-btn-run-sleep-drawer">Run Sleep Cycle</button>
      </div>

      <div class="ad-summary-box hidden" id="ad-sleep-summary"></div>

      <div class="ad-items-list" id="ad-items-list">
        <div class="muted">No pending SleepDirector proposals on active branch head.</div>
      </div>
    `;
    document.body.appendChild(drawer);
  }

  document.getElementById('ad-btn-toggle-desk')?.addEventListener('click', async () => {
    state.drawerOpen = !state.drawerOpen;
    syncDrawerVisibility();
    if (state.drawerOpen) {
      await refreshPending();
    }
  });

  document.getElementById('ad-btn-close')?.addEventListener('click', () => {
    state.drawerOpen = false;
    syncDrawerVisibility();
  });

  document.getElementById('ad-btn-refresh')?.addEventListener('click', () => refreshPending());
  document.getElementById('ad-btn-run-sleep')?.addEventListener('click', () => runSleepCycle());
  document.getElementById('ad-btn-run-sleep-drawer')?.addEventListener('click', () => runSleepCycle());

  state.mounted = true;
}

function syncDrawerVisibility() {
  const drawer = document.getElementById('ad-drawer');
  const toggleBtn = document.getElementById('ad-btn-toggle-desk');
  if (drawer) {
    drawer.classList.toggle('hidden', !state.drawerOpen);
  }
  if (toggleBtn) {
    toggleBtn.setAttribute('aria-expanded', state.drawerOpen ? 'true' : 'false');
  }
}

function renderPendingList() {
  const badge = document.getElementById('ad-pending-badge');
  const statusLine = document.getElementById('ad-status-line');
  const listEl = document.getElementById('ad-items-list');

  const items = state.pendingItems || [];
  if (badge) badge.textContent = String(items.length);
  if (statusLine) statusLine.textContent = `${items.length} pending proposal(s)`;
  if (!listEl) return;

  if (items.length === 0) {
    listEl.innerHTML = '<div class="muted">No pending SleepDirector proposals on active branch head.</div>';
    return;
  }

  listEl.innerHTML = '';
  for (const item of items) {
    const card = document.createElement('div');
    card.className = 'ad-item-card';
    card.innerHTML = `
      <div class="ad-item-top">
        <span class="ad-kind-pill">${escapeHtml(item.itemKind)} · ${escapeHtml(item.subKind)}</span>
        <span class="mono-tag">#${item.rowId} · node ${item.bornNodeId}</span>
      </div>
      <div><strong>${escapeHtml(item.title)}</strong></div>
      <div class="muted">${escapeHtml(item.detail)}</div>
      <div class="ad-item-actions">
        <button type="button" class="btn btn-xs btn-primary" data-decide="approve">Approve</button>
        <button type="button" class="btn btn-xs" data-decide="reject">Reject</button>
        <button type="button" class="btn btn-xs btn-danger" data-decide="revoke">Revoke</button>
      </div>
    `;

    card.querySelectorAll('[data-decide]').forEach(btn => {
      btn.addEventListener('click', async () => {
        await decideItem(item.logicalKey, btn.dataset.decide);
      });
    });

    listEl.appendChild(card);
  }
}

function renderSleepSummary() {
  const box = document.getElementById('ad-sleep-summary');
  const s = state.lastSleepSummary;
  if (!box) return;
  if (!s) {
    box.classList.add('hidden');
    return;
  }

  box.classList.remove('hidden');
  const nrem = s.nrem ? `NREM=${s.nrem.rowsEvaluated}rows/${s.nrem.edgesCreated}edges/${s.nrem.archivedCount}arch` : 'NREM=—';
  const rem = s.rem ? `REM=${s.rem.draftsCount}drafts(${s.rem.nodesVisited}nodes)` : 'REM=—';
  const dpo = s.dpo ? `DPO=${s.dpo.exportedCount}exp/${s.dpo.rejectedCount}rej` : 'DPO=0';
  const arc = s.arc ? `Arc=${s.arc.transitionProposed ? `->${s.arc.proposedPhaseId}` : (s.arc.regressionTriggered ? 'Scar' : 'Hold')}` : 'Arc=—';

  box.innerHTML = `
    <div><strong>Last Sleep Cycle</strong> · Head #${s.headNodeId} · ${s.tokensConsumed}t · Tainted=${s.taintedCount}</div>
    <div class="muted">${escapeHtml(nrem)} · ${escapeHtml(rem)} · ${escapeHtml(arc)} · ${escapeHtml(dpo)}</div>
  `;
}

async function refreshPending() {
  const sid = state.api?.getSessionId?.();
  if (!sid || !state.api?.apiFetch) return;

  try {
    const res = await state.api.apiFetch(`/api/approval/pending/${sid}`);
    const data = await res.json();
    state.pendingItems = data.items || [];
    renderPendingList();
  } catch (err) {
    console.warn('Approval pending fetch failed:', err);
  }
}

async function decideItem(logicalKey, decision) {
  const sid = state.api?.getSessionId?.();
  if (!sid || !state.api?.apiFetch) return;

  try {
    await state.api.apiFetch(`/api/approval/${encodeURIComponent(logicalKey)}/decide`, {
      method: 'POST',
      body: JSON.stringify({
        sessionId: sid,
        decision,
        reason: `workbench_${decision}`
      })
    });
    await refreshPending();
    if (typeof state.api.refreshState === 'function') {
      await state.api.refreshState();
    }
  } catch (err) {
    console.warn(`Approval decision '${decision}' failed:`, err);
  }
}

async function runSleepCycle() {
  const sid = state.api?.getSessionId?.();
  if (!sid || !state.api?.apiFetch || state.busy) return;

  state.busy = true;
  const btnTop = document.getElementById('ad-btn-run-sleep');
  const btnDrawer = document.getElementById('ad-btn-run-sleep-drawer');
  if (btnTop) btnTop.disabled = true;
  if (btnDrawer) btnDrawer.disabled = true;

  try {
    const res = await state.api.apiFetch(`/api/sleep/run/${sid}`, {
      method: 'POST',
      body: JSON.stringify({})
    });
    state.lastSleepSummary = await res.json();
    state.drawerOpen = true;
    syncDrawerVisibility();
    renderSleepSummary();
    await refreshPending();
  } catch (err) {
    console.warn('Sleep cycle execution failed:', err);
  } finally {
    state.busy = false;
    if (btnTop) btnTop.disabled = false;
    if (btnDrawer) btnDrawer.disabled = false;
  }
}

export async function mount(ctx) {
  state.api = ctx;
  ensureUiMounted();
  syncDrawerVisibility();
  await refreshPending();
}

export async function initModule(ctx) {
  return mount(ctx);
}

export async function onStateUpdated(_sess, _dag) {
  ensureUiMounted();
  await refreshPending();
}
