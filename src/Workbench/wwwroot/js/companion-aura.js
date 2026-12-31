const STYLE_ID = 'cre-companion-aura-style';

const TEMPO_DURATIONS = {
  'slow-deep': '6.8s',
  'gentle-steady': '4.8s',
  'brisk-flutter': '2.8s',
  'still-guarded': '8.2s'
};

const state = {
  ctx: null,
  peekOpen: false,
  heartbeatTimer: null,
  toastTimer: null,
  lastAura: null,
  controlsMounted: false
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
    :root {
      --cre-aura-color: rgba(196, 178, 148, 0.22);
      --cre-aura-duration: 4.8s;
    }

    /* Companion Mode Diegetic Aura: hide numeric gauges, token counters, and DAG debug tree by default */
    body[data-mode="companion"]:not(.cre-peek-open) #kv-telemetry-pill,
    body[data-mode="companion"]:not(.cre-peek-open) .panel-left,
    body[data-mode="companion"]:not(.cre-peek-open) .panel-right,
    body[data-mode="companion"]:not(.cre-peek-open) #state6d-strip {
      display: none !important;
    }

    body[data-mode="companion"]:not(.cre-peek-open) .workspace-grid {
      grid-template-columns: 1fr;
      max-width: 920px;
      margin: 0 auto;
    }

    body[data-mode="companion"] .panel-center {
      position: relative;
      transition: box-shadow 0.8s ease, border-color 0.8s ease;
      animation: creAuraBreath var(--cre-aura-duration) ease-in-out infinite;
    }

    body[data-mode="theatre"] .cre-companion-controls,
    body[data-mode="theatre"] .cre-peek-drawer {
      display: none !important;
    }

    @keyframes creAuraBreath {
      0%, 100% {
        box-shadow:
          0 8px 28px rgba(64, 46, 28, 0.08),
          inset 0 0 18px 1px var(--cre-aura-color),
          0 0 10px 0 var(--cre-aura-color);
      }
      50% {
        box-shadow:
          0 10px 32px rgba(64, 46, 28, 0.10),
          inset 0 0 38px 4px var(--cre-aura-color),
          0 0 24px 3px var(--cre-aura-color);
      }
    }

    .cre-companion-controls {
      display: flex;
      align-items: center;
      gap: 8px;
      flex-wrap: wrap;
    }

    .cre-aura-pill {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      font-size: 11px;
      padding: 2px 10px;
      border-radius: 999px;
      background: var(--code-bg);
      color: var(--text);
      border: 1px solid var(--panel-border);
    }

    .cre-aura-dot {
      width: 8px;
      height: 8px;
      border-radius: 50%;
      background: var(--cre-aura-color);
      box-shadow: 0 0 8px var(--cre-aura-color);
    }

    .cre-peek-drawer {
      margin: 0 12px;
      margin-top: 8px;
      padding: 10px 12px;
      border-radius: 8px;
      border: 1px dashed var(--panel-border);
      background: var(--code-bg);
      font-size: 12px;
      display: flex;
      flex-direction: column;
      gap: 6px;
    }

    .cre-peek-drawer.hidden {
      display: none !important;
    }

    .cre-peek-grid {
      display: flex;
      flex-wrap: wrap;
      gap: 6px;
    }

    .cre-aura-toast {
      position: fixed;
      right: 18px;
      bottom: 18px;
      z-index: 999;
      max-width: 360px;
      padding: 10px 14px;
      border-radius: 10px;
      background: var(--surface);
      color: var(--text);
      border: 1px solid var(--panel-border);
      box-shadow: var(--shadow);
      font-size: 12px;
      opacity: 0;
      transform: translateY(8px);
      pointer-events: none;
      transition: opacity 0.25s ease, transform 0.25s ease;
    }

    .cre-aura-toast.visible {
      opacity: 1;
      transform: translateY(0);
      pointer-events: auto;
    }
  `;
  document.head.appendChild(style);
}

function ensureStageUi() {
  if (state.controlsMounted) return;
  const statusBar = document.querySelector('.stage-status-bar');
  const chatStream = document.getElementById('chat-stream');
  if (!statusBar || !chatStream) return;

  const controls = document.createElement('div');
  controls.className = 'cre-companion-controls';
  controls.id = 'cre-companion-controls';
  controls.innerHTML = `
    <span class="cre-aura-pill" id="cre-aura-pill" title="Qualitative Circadian & Warmth Aura">
      <span class="cre-aura-dot" id="cre-aura-dot"></span>
      <span id="cre-aura-label">Aura · Linen Calm</span>
    </span>
    <button type="button" class="btn btn-xs" id="cre-btn-heartbeat" title="Evaluate 7-gate 0-LLM proactive heartbeat">Heartbeat</button>
    <button type="button" class="btn btn-xs" id="cre-btn-peek" aria-expanded="false">Peek Under Hood</button>
  `;
  statusBar.prepend(controls);

  const drawer = document.createElement('div');
  drawer.id = 'cre-peek-drawer';
  drawer.className = 'cre-peek-drawer hidden';
  drawer.innerHTML = `<div class="muted">Loading companion diagnostics...</div>`;
  chatStream.parentNode.insertBefore(drawer, chatStream);

  let toast = document.getElementById('cre-aura-toast');
  if (!toast) {
    toast = document.createElement('div');
    toast.id = 'cre-aura-toast';
    toast.className = 'cre-aura-toast';
    toast.setAttribute('role', 'status');
    document.body.appendChild(toast);
  }

  document.getElementById('cre-btn-peek')?.addEventListener('click', async () => {
    state.peekOpen = !state.peekOpen;
    syncBodyModeClasses();
    const btn = document.getElementById('cre-btn-peek');
    if (btn) {
      btn.setAttribute('aria-expanded', state.peekOpen ? 'true' : 'false');
      btn.textContent = state.peekOpen ? 'Hide Hood' : 'Peek Under Hood';
    }
    drawer.classList.toggle('hidden', !state.peekOpen);
    await refreshAura();
  });

  document.getElementById('cre-btn-heartbeat')?.addEventListener('click', async () => {
    await triggerHeartbeat(false);
  });

  state.controlsMounted = true;
}

function syncBodyModeClasses() {
  const mode = state.ctx?.getMode?.() || 'Companion';
  const isCompanion = mode !== 'NarrativeRp';
  document.body.classList.toggle('cre-peek-open', isCompanion && state.peekOpen);
  if (!isCompanion) {
    document.getElementById('cre-peek-drawer')?.classList.add('hidden');
  } else {
    document.getElementById('cre-peek-drawer')?.classList.toggle('hidden', !state.peekOpen);
  }
}

function showToast(title, detail) {
  const toast = document.getElementById('cre-aura-toast');
  if (!toast) return;
  toast.innerHTML = `
    <div><strong>${escapeHtml(title)}</strong></div>
    ${detail ? `<div class="muted" style="margin-top:3px;">${escapeHtml(detail)}</div>` : ''}
  `;
  toast.classList.add('visible');
  if (state.toastTimer) clearTimeout(state.toastTimer);
  state.toastTimer = setTimeout(() => {
    toast.classList.remove('visible');
  }, 4200);
}

function applyAuraVisuals(aura) {
  state.lastAura = aura;
  const rootStyle = document.documentElement.style;
  rootStyle.setProperty('--cre-aura-color', aura.auraCssColor || 'rgba(196, 178, 148, 0.22)');
  rootStyle.setProperty('--cre-aura-duration', TEMPO_DURATIONS[aura.breathingTempo] || '4.8s');

  const labelEl = document.getElementById('cre-aura-label');
  if (labelEl) {
    const pendingSuffix = aura.proactivePendingCount > 0 ? ' · pending ping' : '';
    labelEl.textContent = `Aura · ${aura.auraLabel || 'Linen Calm'}${pendingSuffix}`;
  }

  const pillEl = document.getElementById('cre-aura-pill');
  if (pillEl) {
    pillEl.title = aura.sensoryHint || `${aura.comfortBand} · ${aura.circadianMood}`;
  }

  const drawer = document.getElementById('cre-peek-drawer');
  if (drawer && state.peekOpen) {
    if (aura.peekDebug) {
      const dbg = aura.peekDebug;
      const chips = Object.entries(dbg.state6D || {})
        .map(([k, v]) => `<span class="dim-chip">${escapeHtml(k)}:${Number(v).toFixed(1)}</span>`)
        .join('');
      drawer.innerHTML = `
        <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap;">
          <strong>Peek Under Hood</strong>
          <span class="mono-tag">band=${escapeHtml(aura.comfortBand)} · circadian=${escapeHtml(aura.circadianMood)} · absence=${Number(dbg.activeAbsenceHours || 0).toFixed(1)}h</span>
        </div>
        <div class="cre-peek-grid">${chips}</div>
        <div class="muted">Flags: ${escapeHtml((aura.activeFlags || []).join(', ') || 'none')} · Last Event: ${escapeHtml(dbg.lastEventName || 'none')} · Pending Queue: ${aura.proactivePendingCount}</div>
        ${dbg.renderedTier2Cue ? `<div class="mono-tag" style="white-space:pre-wrap;">${escapeHtml(dbg.renderedTier2Cue)}</div>` : '<div class="muted">Tier-2 Cue: "" (Quiet Baseline · 0 tokens)</div>'}
      `;
    } else {
      drawer.innerHTML = `<div class="muted">Debug snapshot unavailable.</div>`;
    }
  }
}

async function refreshAura() {
  const sid = state.ctx?.getSessionId?.();
  if (!sid || !state.ctx?.apiFetch) return;
  const mode = state.ctx?.getMode?.();
  if (mode === 'NarrativeRp') return;

  try {
    const query = state.peekOpen ? '?peek=true' : '';
    const res = await state.ctx.apiFetch(`/api/companion/aura/${sid}${query}`);
    const aura = await res.json();
    applyAuraVisuals(aura);
  } catch (err) {
    console.warn('Companion aura refresh failed:', err);
  }
}

async function triggerHeartbeat(isBackground = false) {
  const sid = state.ctx?.getSessionId?.();
  if (!sid || !state.ctx?.apiFetch) return;
  const mode = state.ctx?.getMode?.();
  if (mode === 'NarrativeRp') return;

  try {
    const res = await state.ctx.apiFetch(`/api/companion/heartbeat/${sid}`, {
      method: 'POST',
      body: JSON.stringify({ dispatchImmediately: false })
    });
    const hb = await res.json();

    if (!isBackground || hb.status === 'triggered' || hb.withdrawnCount > 0 || hb.status === 'queued_pending') {
      const detail = hb.shouldTrigger
        ? (hb.tier2Cue || `${hb.entryKind} (${hb.reason})`)
        : hb.withdrawnCount > 0
          ? `Withdrew ${hb.withdrawnCount} stale/resolved intent(s).`
          : `Status: ${hb.status}${hb.blockedBy ? ` (${hb.blockedBy})` : ''} · Pending: ${hb.pendingCount} · Daily: ${hb.dailyUsed}/${hb.dailyLimit}`;
      showToast(`Proactive Heartbeat · ${hb.status}`, detail);
    }

    await refreshAura();
  } catch (err) {
    if (!isBackground) {
      showToast('Heartbeat Error', err.message || 'Request failed');
    }
  }
}

export async function mount(ctx) {
  state.ctx = ctx;
  injectStyles();
  ensureStageUi();
  syncBodyModeClasses();

  if (state.heartbeatTimer) {
    clearInterval(state.heartbeatTimer);
  }
  state.heartbeatTimer = setInterval(() => {
    triggerHeartbeat(true);
  }, 60000);

  await refreshAura();
}

export async function initModule(ctx) {
  return mount(ctx);
}

export async function onStateUpdated(sess, _dag) {
  ensureStageUi();
  syncBodyModeClasses();
  if (sess && sess.mode !== 'NarrativeRp') {
    await refreshAura();
  }
}
