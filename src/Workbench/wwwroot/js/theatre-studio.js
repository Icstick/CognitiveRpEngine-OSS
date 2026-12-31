// Theatre Glass-Box Director Studio plugin module
// Dynamically imported by app.js via /api/workbench/capabilities

function escapeHtml(text) {
  return String(text ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

function injectStudioStyles() {
  if (document.getElementById('theatre-studio-styles')) return;
  const style = document.createElement('style');
  style.id = 'theatre-studio-styles';
  style.textContent = `
    .ts-card {
      margin-top: 10px;
      padding: 10px;
      border-radius: 10px;
      border: 1px solid var(--panel-border);
      background: var(--surface);
      display: flex;
      flex-direction: column;
      gap: 8px;
      font-size: 12px;
    }
    .ts-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 6px;
      border-bottom: 1px solid var(--panel-border);
      padding-bottom: 6px;
    }
    .ts-header h3 {
      margin: 0;
      font-size: 12px;
      text-transform: uppercase;
      letter-spacing: 0.4px;
      color: var(--accent);
    }
    .ts-row {
      display: flex;
      gap: 6px;
      align-items: center;
      flex-wrap: wrap;
    }
    .ts-col {
      display: flex;
      flex-direction: column;
      gap: 4px;
    }
    .ts-label {
      font-size: 11px;
      color: var(--muted);
    }
    .ts-anchor-box {
      padding: 6px 8px;
      border-radius: 6px;
      background: var(--accent-soft);
      border-left: 3px solid var(--accent);
      font-size: 11px;
      word-break: break-word;
    }
    .ts-matrix-wrap {
      overflow-x: auto;
    }
    .ts-matrix {
      width: 100%;
      border-collapse: collapse;
      font-size: 11px;
    }
    .ts-matrix th, .ts-matrix td {
      border: 1px solid var(--panel-border);
      padding: 4px 6px;
      text-align: center;
    }
    .ts-matrix th:first-child, .ts-matrix td:first-child {
      text-align: left;
      max-width: 130px;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .ts-clock-segbar {
      display: flex;
      gap: 3px;
      margin-top: 3px;
    }
    .ts-seg {
      height: 7px;
      flex: 1;
      border-radius: 2px;
      background: var(--code-bg);
      border: 1px solid var(--panel-border);
    }
    .ts-seg.filled {
      background: var(--accent);
      border-color: var(--accent);
    }
    .ts-seg.complete {
      background: var(--danger);
      border-color: var(--danger);
    }
    .ts-spatial-canvas {
      position: relative;
      height: 128px;
      border-radius: 8px;
      border: 1px dashed var(--panel-border);
      background: var(--code-bg);
      overflow: hidden;
      user-select: none;
    }
    .ts-actor-token {
      position: absolute;
      transform: translate(-50%, -50%);
      padding: 3px 8px;
      border-radius: 999px;
      background: var(--accent);
      color: #fff;
      font-size: 11px;
      font-weight: 600;
      cursor: grab;
      white-space: nowrap;
      box-shadow: 0 2px 6px rgba(0, 0, 0, 0.25);
    }
    .ts-actor-token:active { cursor: grabbing; }
    .ts-diff-list {
      display: flex;
      flex-direction: column;
      gap: 4px;
      max-height: 180px;
      overflow-y: auto;
      font-size: 11px;
    }
    .ts-diff-item {
      padding: 4px 6px;
      border-radius: 4px;
      background: var(--code-bg);
    }
    .ts-badge-tier {
      font-size: 10px;
      padding: 1px 5px;
      border-radius: 4px;
      background: var(--code-bg);
      font-family: var(--font-mono);
    }
  `;
  document.head.appendChild(style);
}

const studioState = {
  api: null,
  lastSession: null,
  lastDag: null,
  directorData: null,
  epistemicData: null,
  diffData: null,
  tensionOverrideEnabled: false,
  tensionValue: 5.5,
  swappedBeatId: '',
  actorPositions: new Map(), // actorId -> { xPct, yPct }
  spatialDraft: {
    enclosure: '室内对峙空间',
    castBodies: [],
    pairwiseProximity: {},
    focalProps: []
  }
};

let rightRoot = null;
let leftRoot = null;

function ensureContainers(api) {
  injectStudioStyles();

  if (!rightRoot && api.rightMount) {
    rightRoot = document.createElement('div');
    rightRoot.id = 'theatre-studio-right';
    rightRoot.className = 'hidden';
    rightRoot.innerHTML = `
      <section class="ts-card" id="ts-director-card">
        <div class="ts-header">
          <h3>Theatre Glass-Box Studio</h3>
          <span class="mono-tag" id="ts-clock-badge">Scene #0 · 0s</span>
        </div>

        <div class="ts-anchor-box">
          <div class="ts-label">Pinned Commitment Anchor (硬底线)</div>
          <div id="ts-commitment-anchor">—</div>
          <div class="ts-row" style="margin-top:4px;">
            <span class="mono-tag" id="ts-active-beat">beat: —</span>
            <span class="mono-tag" id="ts-tension-readout">T: —</span>
            <span class="mono-tag" id="ts-flat-beats">Flat: 0</span>
          </div>
        </div>

        <div class="ts-col">
          <label class="ts-label" for="ts-director-slip">DirectorSlip (Tier-2 P0 Ephemeral)</label>
          <input type="text" id="ts-director-slip" placeholder="Inject instant director direction..." />
        </div>

        <div class="ts-col">
          <div class="ts-row" style="justify-content:space-between;">
            <label class="ts-label" for="ts-tension-slider">
              <input type="checkbox" id="ts-tension-enabled" /> Tension Override: <strong id="ts-tension-val">5.5</strong>
            </label>
            <select id="ts-beat-swap" class="select-input" style="max-width:145px;" title="Swap Active Storylet Beat">
              <option value="">Auto Beat</option>
            </select>
          </div>
          <input type="range" id="ts-tension-slider" min="0" max="10" step="0.5" value="5.5" />
          <div class="ts-row">
            <button type="button" class="btn btn-xs" id="ts-btn-preview-overrides">Preview Overrides</button>
            <button type="button" class="btn btn-xs btn-primary" id="ts-btn-send-overrides">Send w/ Overrides</button>
          </div>
        </div>
      </section>

      <section class="ts-card" id="ts-epistemic-card">
        <div class="ts-header">
          <h3>Epistemic Info-Gap Matrix</h3>
          <button type="button" class="btn btn-xs" id="ts-btn-refresh-matrix">Refresh</button>
        </div>
        <div class="muted">🟢Witnessed · 🟡Told · 🟣Inferred · 🔴False · 🎭PretendUnaware</div>
        <div class="ts-matrix-wrap" id="ts-epistemic-matrix-wrap">
          <div class="muted">Loading matrix...</div>
        </div>
      </section>

      <section class="ts-card" id="ts-clocks-foreshadow-card">
        <div class="ts-header">
          <h3>OffScreen Clocks &amp; Foreshadowing</h3>
          <span class="mono-tag" id="ts-payoff-cap-tag">Payoffs: 0/3</span>
        </div>
        <div id="ts-clocks-list" class="ts-col"></div>
        <div id="ts-foreshadow-list" class="ts-col"></div>
      </section>
    `;
    api.rightMount.appendChild(rightRoot);
    wireRightEvents();
  }

  if (!leftRoot && api.leftMount) {
    leftRoot = document.createElement('div');
    leftRoot.id = 'theatre-studio-left';
    leftRoot.className = 'hidden';
    leftRoot.innerHTML = `
      <section class="ts-card" id="ts-spatial-card">
        <div class="ts-header">
          <h3>Spatial Micro-Canvas</h3>
          <button type="button" class="btn btn-xs btn-primary" id="ts-btn-save-spatial">Apply Spatial</button>
        </div>
        <div class="ts-col">
          <label class="ts-label" for="ts-enclosure-input">Enclosure Constraint</label>
          <input type="text" id="ts-enclosure-input" value="室内对峙空间" />
        </div>
        <div class="ts-spatial-canvas" id="ts-spatial-canvas" title="Drag cast tokens to adjust pairwise proximity"></div>
        <div id="ts-spatial-controls" class="ts-col"></div>
        <div id="ts-spatial-props" class="ts-col"></div>
      </section>

      <section class="ts-card" id="ts-diff-card">
        <div class="ts-header">
          <h3>Worldline Cognitive Diff</h3>
          <button type="button" class="btn btn-xs" id="ts-btn-run-diff">Diff</button>
        </div>
        <div class="ts-row">
          <select id="ts-diff-branch-a" class="select-input" style="flex:1;"></select>
          <span class="muted">vs</span>
          <select id="ts-diff-branch-b" class="select-input" style="flex:1;"></select>
        </div>
        <div id="ts-diff-output" class="ts-diff-list">
          <div class="muted">Fork or select two branches to diff cognitive state.</div>
        </div>
      </section>
    `;
    api.leftMount.appendChild(leftRoot);
    wireLeftEvents();
  }
}

function wireRightEvents() {
  const slipInput = document.getElementById('ts-director-slip');
  const coreSlipInput = document.getElementById('director-slip-input');
  const tensionToggle = document.getElementById('ts-tension-enabled');
  const tensionSlider = document.getElementById('ts-tension-slider');
  const tensionVal = document.getElementById('ts-tension-val');
  const beatSwapSelect = document.getElementById('ts-beat-swap');

  slipInput?.addEventListener('input', () => {
    if (coreSlipInput) {
      coreSlipInput.value = slipInput.value;
    }
    previewWithOverrides();
  });

  coreSlipInput?.addEventListener('input', () => {
    if (slipInput && slipInput.value !== coreSlipInput.value) {
      slipInput.value = coreSlipInput.value;
    }
  });

  tensionToggle?.addEventListener('change', () => {
    studioState.tensionOverrideEnabled = tensionToggle.checked;
    previewWithOverrides();
  });

  tensionSlider?.addEventListener('input', () => {
    studioState.tensionValue = parseFloat(tensionSlider.value);
    if (tensionVal) tensionVal.textContent = studioState.tensionValue.toFixed(1);
    if (!studioState.tensionOverrideEnabled && tensionToggle) {
      tensionToggle.checked = true;
      studioState.tensionOverrideEnabled = true;
    }
    previewWithOverrides();
  });

  beatSwapSelect?.addEventListener('change', () => {
    studioState.swappedBeatId = beatSwapSelect.value;
    previewWithOverrides();
  });

  document.getElementById('ts-btn-preview-overrides')?.addEventListener('click', previewWithOverrides);
  document.getElementById('ts-btn-send-overrides')?.addEventListener('click', sendTurnWithOverrides);
  document.getElementById('ts-btn-refresh-matrix')?.addEventListener('click', () => refreshTheatrePanels());
}

function wireLeftEvents() {
  document.getElementById('ts-btn-save-spatial')?.addEventListener('click', saveSpatialUpdate);
  document.getElementById('ts-btn-run-diff')?.addEventListener('click', runWorldlineDiff);
}

function collectCurrentOverrides() {
  const slip = document.getElementById('ts-director-slip')?.value?.trim()
    || document.getElementById('director-slip-input')?.value?.trim()
    || null;
  return {
    directorSlip: slip,
    swappedBeatId: studioState.swappedBeatId || null,
    tensionOverride: studioState.tensionOverrideEnabled ? studioState.tensionValue : null
  };
}

async function previewWithOverrides() {
  const sid = studioState.api?.getSessionId?.();
  if (!sid) return;
  const queryText = document.getElementById('primary-input')?.value || '';
  const overrides = collectCurrentOverrides();

  try {
    const res = await studioState.api.apiFetch('/api/turn/preview', {
      method: 'POST',
      body: JSON.stringify({
        sessionId: sid,
        queryText,
        channelScope: 'SceneEnsemble',
        overrides
      })
    });
    const prev = await res.json();
    const beatEl = document.getElementById('preview-beat');
    const tier2El = document.getElementById('tier2-preview-text');
    const hashStageEl = document.getElementById('hash-stage');
    const kvTier2El = document.getElementById('kv-tier2-usage');
    if (beatEl) beatEl.textContent = prev.selectedBeatId || 'null-beat';
    if (tier2El) tier2El.textContent = prev.tier2Preview || '';
    if (hashStageEl) hashStageEl.textContent = (prev.fullStageHash || '').slice(0, 12);
    if (kvTier2El) kvTier2El.textContent = `${prev.tier2Tokens} / ${prev.tier2BudgetLimit}`;
  } catch (err) {
    console.warn('Theatre studio preview failed:', err);
  }
}

async function sendTurnWithOverrides() {
  const sid = studioState.api?.getSessionId?.();
  if (!sid) return;
  const primaryInput = document.getElementById('primary-input');
  const text = primaryInput?.value || '';
  if (!text.trim()) return;

  const btn = document.getElementById('ts-btn-send-overrides');
  if (btn) btn.disabled = true;

  try {
    const token = sessionStorage.getItem('cre_bearer_token') || '';
    const response = await fetch('/api/turn/send', {
      method: 'POST',
      headers: {
        'Authorization': `Bearer ${token}`,
        'Content-Type': 'application/json'
      },
      body: JSON.stringify({
        sessionId: sid,
        primaryText: text,
        channelScope: 'SceneEnsemble',
        overrides: collectCurrentOverrides()
      })
    });

    if (response.ok && response.body) {
      const reader = response.body.getReader();
      while (true) {
        const { done } = await reader.read();
        if (done) break;
      }
      if (primaryInput) primaryInput.value = '';
      await studioState.api.refreshState();
    }
  } catch (err) {
    console.warn('Theatre studio override send failed:', err);
  } finally {
    if (btn) btn.disabled = false;
  }
}

async function refreshTheatrePanels() {
  const sid = studioState.api?.getSessionId?.();
  if (!sid) return;

  try {
    const [dirRes, matRes] = await Promise.all([
      studioState.api.apiFetch(`/api/theatre/director/${sid}`),
      studioState.api.apiFetch(`/api/theatre/epistemic-matrix/${sid}`)
    ]);
    studioState.directorData = await dirRes.json();
    studioState.epistemicData = await matRes.json();
    renderDirectorData();
    renderEpistemicMatrix();
    renderSpatialCanvas();
  } catch (err) {
    console.warn('Failed refreshing Theatre studio panels:', err);
  }
}

function renderDirectorData() {
  const d = studioState.directorData;
  if (!d) return;

  const clockBadge = document.getElementById('ts-clock-badge');
  if (clockBadge && d.sceneClock) {
    clockBadge.textContent = `${d.sceneClock.sceneLabel} #${d.sceneClock.sceneTurn} · ${Math.round(d.sceneClock.sceneTs)}s`;
  }

  const anchorEl = document.getElementById('ts-commitment-anchor');
  if (anchorEl) {
    anchorEl.textContent = d.activeCommitmentAnchor || '—';
  }

  const beatEl = document.getElementById('ts-active-beat');
  if (beatEl) {
    beatEl.textContent = d.beatAborted ? 'ABORTED' : `beat: ${d.selectedBeatId || 'null-beat'}`;
  }

  const tensionEl = document.getElementById('ts-tension-readout');
  if (tensionEl) {
    tensionEl.textContent = `T: ${Number(d.currentTension).toFixed(1)} / ${Number(d.targetTension).toFixed(1)}`;
  }

  const flatEl = document.getElementById('ts-flat-beats');
  if (flatEl) {
    flatEl.textContent = `Flat: ${d.flatBeats}`;
  }

  const beatSwapSelect = document.getElementById('ts-beat-swap');
  if (beatSwapSelect) {
    const prev = studioState.swappedBeatId;
    beatSwapSelect.innerHTML = '<option value="">Auto Beat</option>';
    for (const s of d.storylets || []) {
      const opt = document.createElement('option');
      opt.value = s.storyletId;
      opt.textContent = `${s.storyletId} (${s.scope})`;
      beatSwapSelect.appendChild(opt);
    }
    beatSwapSelect.value = prev;
  }

  const capTag = document.getElementById('ts-payoff-cap-tag');
  if (capTag) {
    capTag.textContent = `Payoffs: ${d.chapterPayoffs}/3${d.nonUrgentPayoffBlocked ? ' (Capped)' : ''}`;
  }

  // OffScreenClocks
  const clocksEl = document.getElementById('ts-clocks-list');
  if (clocksEl) {
    const clocks = d.offScreenClocks || [];
    if (clocks.length === 0) {
      clocksEl.innerHTML = '<div class="muted">No active off-screen clocks.</div>';
    } else {
      clocksEl.innerHTML = clocks.map(c => {
        const segs = Array.from({ length: c.maxSegments }, (_, i) => {
          const filled = i < c.currentSegments;
          const cls = filled ? (c.consequenceUnlocked ? 'ts-seg complete' : 'ts-seg filled') : 'ts-seg';
          return `<span class="${cls}"></span>`;
        }).join('');
        const tag = c.consequenceUnlocked
          ? `<span class="badge" style="color:var(--danger);">Unlocked: ${escapeHtml(c.consequenceStoryletId)}</span>`
          : c.rumorThresholdReached
            ? '<span class="badge badge-warn">50% Rumor Leak</span>'
            : '';
        return `
          <div style="padding:4px 6px;border-radius:6px;background:var(--code-bg);">
            <div class="ts-row" style="justify-content:space-between;">
              <strong>${escapeHtml(c.clockId)} (${escapeHtml(c.factionOrNpcId)})</strong>
              <span>${c.currentSegments}/${c.maxSegments} ${tag}</span>
            </div>
            <div class="ts-clock-segbar">${segs}</div>
          </div>
        `;
      }).join('');
    }
  }

  // 3-Tier Foreshadowing Ledger
  const foreEl = document.getElementById('ts-foreshadow-list');
  if (foreEl) {
    const items = d.foreshadowingItems || [];
    if (items.length === 0) {
      foreEl.innerHTML = '<div class="muted">No active foreshadowing threads.</div>';
    } else {
      foreEl.innerHTML = items.map(f => `
        <div class="ts-diff-item">
          <div class="ts-row" style="justify-content:space-between;">
            <span class="ts-badge-tier">${escapeHtml(f.scope)}</span>
            <span class="mono-tag">${escapeHtml(f.status)}</span>
          </div>
          <div>${escapeHtml(f.content)}</div>
        </div>
      `).join('');
    }
  }
}

function renderEpistemicMatrix() {
  const wrap = document.getElementById('ts-epistemic-matrix-wrap');
  const mat = studioState.epistemicData;
  if (!wrap || !mat) return;

  const cast = mat.cast || [];
  const secrets = mat.secrets || [];
  if (secrets.length === 0) {
    wrap.innerHTML = '<div class="muted">No asymmetric secrets or dyadic belief frames recorded yet.</div>';
    return;
  }

  const headCells = cast.map(c => `<th>${escapeHtml(c)}</th>`).join('');
  const bodyRows = secrets.map(row => {
    const cells = (row.cells || []).map(cell => {
      const tip = `${cell.status} (conv=${Number(cell.conviction).toFixed(2)})${cell.concealmentMotive ? ' | ' + cell.concealmentMotive : ''}${cell.isShattered ? ' | Shattered#' + cell.shatteredByNodeId : ''}`;
      return `<td title="${escapeHtml(tip)}">${escapeHtml(cell.badge)}</td>`;
    }).join('');
    return `<tr><td title="${escapeHtml(row.secretTitle)}">${escapeHtml(row.secretTitle)}</td>${cells}</tr>`;
  }).join('');

  wrap.innerHTML = `
    <table class="ts-matrix">
      <thead><tr><th>Secret / Frame</th>${headCells}</tr></thead>
      <tbody>${bodyRows}</tbody>
    </table>
  `;
}

function renderSpatialCanvas() {
  const canvas = document.getElementById('ts-spatial-canvas');
  const controls = document.getElementById('ts-spatial-controls');
  const propsEl = document.getElementById('ts-spatial-props');
  const enclosureInput = document.getElementById('ts-enclosure-input');
  if (!canvas || !controls || !propsEl) return;

  const sf = studioState.directorData?.spatialFrame;
  const cast = studioState.lastSession?.presentCast || studioState.epistemicData?.cast || ['user', 'chihiro'];

  if (sf) {
    studioState.spatialDraft.enclosure = sf.sceneEnclosureConstraint || '室内对峙空间';
    studioState.spatialDraft.castBodies = (sf.castBodies || []).map(b => ({ ...b }));
    studioState.spatialDraft.pairwiseProximity = { ...(sf.pairwiseProximity || {}) };
    studioState.spatialDraft.focalProps = (sf.focalProps || []).map(p => ({ ...p }));
  } else {
    studioState.spatialDraft.castBodies = cast.map((id, i) => {
      const existing = studioState.spatialDraft.castBodies.find(b => b.actorId === id);
      return existing || {
        actorId: id,
        subZoneId: i === 0 ? 'doorway' : 'table',
        posture: 'Standing',
        heldLeft: '',
        heldRight: ''
      };
    });
  }

  if (enclosureInput) {
    enclosureInput.value = studioState.spatialDraft.enclosure;
  }

  // Render draggable tokens inside canvas
  canvas.innerHTML = '';
  const bodies = studioState.spatialDraft.castBodies;
  bodies.forEach((b, idx) => {
    if (!studioState.actorPositions.has(b.actorId)) {
      const xPct = 24 + ((idx * 42) % 60);
      const yPct = 42 + ((idx % 2) * 24);
      studioState.actorPositions.set(b.actorId, { xPct, yPct });
    }
    const pos = studioState.actorPositions.get(b.actorId);
    const token = document.createElement('div');
    token.className = 'ts-actor-token';
    token.style.left = `${pos.xPct}%`;
    token.style.top = `${pos.yPct}%`;
    token.textContent = `${b.actorId} (${b.posture})`;

    token.addEventListener('pointerdown', (ev) => {
      ev.preventDefault();
      token.setPointerCapture(ev.pointerId);
      const onMove = (moveEv) => {
        const rect = canvas.getBoundingClientRect();
        const xPct = Math.max(10, Math.min(90, ((moveEv.clientX - rect.left) / rect.width) * 100));
        const yPct = Math.max(15, Math.min(85, ((moveEv.clientY - rect.top) / rect.height) * 100));
        studioState.actorPositions.set(b.actorId, { xPct, yPct });
        token.style.left = `${xPct}%`;
        token.style.top = `${yPct}%`;
        recomputePairwiseFromCanvas();
      };
      const onUp = () => {
        token.removeEventListener('pointermove', onMove);
        token.removeEventListener('pointerup', onUp);
        renderSpatialControls();
      };
      token.addEventListener('pointermove', onMove);
      token.addEventListener('pointerup', onUp);
    });
    canvas.appendChild(token);
  });

  renderSpatialControls();
}

function recomputePairwiseFromCanvas() {
  const bodies = studioState.spatialDraft.castBodies;
  if (bodies.length < 2) return;
  for (let i = 0; i < bodies.length; i++) {
    for (let j = i + 1; j < bodies.length; j++) {
      const a = studioState.actorPositions.get(bodies[i].actorId);
      const b = studioState.actorPositions.get(bodies[j].actorId);
      if (!a || !b) continue;
      const dist = Math.hypot(a.xPct - b.xPct, a.yPct - b.yPct);
      let band = 'Conversational';
      if (dist < 14) band = 'ContactOrEmbrace';
      else if (dist < 28) band = 'IntimateSubMeter';
      else if (dist < 52) band = 'Conversational';
      else if (dist < 72) band = 'AcrossSpace';
      else band = 'OccludedSubZone';
      studioState.spatialDraft.pairwiseProximity[`${bodies[i].actorId}|${bodies[j].actorId}`] = band;
    }
  }
}

function renderSpatialControls() {
  const controls = document.getElementById('ts-spatial-controls');
  const propsEl = document.getElementById('ts-spatial-props');
  if (!controls || !propsEl) return;

  const postures = ['Unknown', 'Standing', 'Seated', 'Leaning', 'Lying', 'KneelingOrCrouched', 'ConfinedSeat'];
  const bands = ['ContactOrEmbrace', 'IntimateSubMeter', 'Conversational', 'AcrossSpace', 'OccludedSubZone'];

  controls.innerHTML = studioState.spatialDraft.castBodies.map((b, idx) => `
    <div class="ts-row" style="justify-content:space-between;">
      <span><strong>${escapeHtml(b.actorId)}</strong></span>
      <select class="select-input ts-posture-sel" data-idx="${idx}">
        ${postures.map(p => `<option value="${p}" ${b.posture === p ? 'selected' : ''}>${p}</option>`).join('')}
      </select>
    </div>
  `).join('');

  controls.querySelectorAll('.ts-posture-sel').forEach(sel => {
    sel.addEventListener('change', () => {
      const idx = Number(sel.dataset.idx);
      studioState.spatialDraft.castBodies[idx].posture = sel.value;
    });
  });

  const pairEntries = Object.entries(studioState.spatialDraft.pairwiseProximity);
  if (pairEntries.length > 0) {
    controls.innerHTML += pairEntries.map(([pair, band]) => `
      <div class="ts-row" style="justify-content:space-between;">
        <span class="mono-tag">${escapeHtml(pair)}</span>
        <select class="select-input ts-prox-sel" data-pair="${escapeHtml(pair)}">
          ${bands.map(b => `<option value="${b}" ${band === b ? 'selected' : ''}>${b}</option>`).join('')}
        </select>
      </div>
    `).join('');

    controls.querySelectorAll('.ts-prox-sel').forEach(sel => {
      sel.addEventListener('change', () => {
        studioState.spatialDraft.pairwiseProximity[sel.dataset.pair] = sel.value;
      });
    });
  }

  const props = studioState.spatialDraft.focalProps;
  propsEl.innerHTML = props.length === 0
    ? '<div class="muted">No focal props registered.</div>'
    : props.map((p, idx) => `
      <div class="ts-row" style="justify-content:space-between;">
        <span>${escapeHtml(p.label)}</span>
        <input type="text" class="ts-prop-state" data-idx="${idx}" value="${escapeHtml(p.physicalState)}" style="width:110px;" />
      </div>
    `).join('');

  propsEl.querySelectorAll('.ts-prop-state').forEach(inp => {
    inp.addEventListener('input', () => {
      const idx = Number(inp.dataset.idx);
      studioState.spatialDraft.focalProps[idx].physicalState = inp.value;
    });
  });
}

async function saveSpatialUpdate() {
  const sid = studioState.api?.getSessionId?.();
  if (!sid) return;
  const enclosure = document.getElementById('ts-enclosure-input')?.value?.trim() || '室内对峙空间';

  try {
    await studioState.api.apiFetch('/api/theatre/spatial', {
      method: 'POST',
      body: JSON.stringify({
        sessionId: sid,
        sceneEnclosureConstraint: enclosure,
        castBodies: studioState.spatialDraft.castBodies,
        pairwiseProximity: studioState.spatialDraft.pairwiseProximity,
        focalProps: studioState.spatialDraft.focalProps
      })
    });
    await refreshTheatrePanels();
    await previewWithOverrides();
  } catch (err) {
    console.warn('Failed updating spatial frame:', err);
  }
}

function updateBranchSelectors(sess) {
  const selA = document.getElementById('ts-diff-branch-a');
  const selB = document.getElementById('ts-diff-branch-b');
  if (!selA || !selB) return;

  const branches = sess?.branches || [];
  const prevA = selA.value;
  const prevB = selB.value;
  selA.innerHTML = '';
  selB.innerHTML = '';

  for (const br of branches) {
    const optA = document.createElement('option');
    optA.value = br.name;
    optA.textContent = `${br.name} (#${br.headNodeId})`;
    selA.appendChild(optA);

    const optB = document.createElement('option');
    optB.value = br.name;
    optB.textContent = `${br.name} (#${br.headNodeId})`;
    selB.appendChild(optB);
  }

  if (branches.length > 0) {
    selA.value = branches.some(b => b.name === prevA) ? prevA : branches[0].name;
    selB.value = branches.some(b => b.name === prevB) ? prevB : branches[branches.length > 1 ? 1 : 0].name;
  }
}

async function runWorldlineDiff() {
  const sid = studioState.api?.getSessionId?.();
  const branchA = document.getElementById('ts-diff-branch-a')?.value || 'main';
  const branchB = document.getElementById('ts-diff-branch-b')?.value || 'main';
  const out = document.getElementById('ts-diff-output');
  if (!sid || !out) return;

  try {
    const res = await studioState.api.apiFetch(
      `/api/dag/diff?sessionId=${encodeURIComponent(sid)}&branchA=${encodeURIComponent(branchA)}&branchB=${encodeURIComponent(branchB)}`
    );
    const diff = await res.json();
    studioState.diffData = diff;

    const lines = [];
    for (const d of diff.baselineDeltas || []) {
      lines.push(`<strong>State</strong> ${escapeHtml(d.key)}: ${Number(d.valueA).toFixed(1)} → ${Number(d.valueB).toFixed(1)} (${d.delta >= 0 ? '+' : ''}${Number(d.delta).toFixed(1)})`);
    }
    for (const a of diff.arcPhaseDiffs || []) {
      lines.push(`<strong>Arc</strong> ${escapeHtml(a.characterId)}/${escapeHtml(a.counterpartId)}: ${escapeHtml(a.phaseA || 'none')} → ${escapeHtml(a.phaseB || 'none')}`);
    }
    for (const t of diff.sharedTotemDiffs || []) {
      lines.push(`<strong>Totem</strong> ${escapeHtml(t.label)}: ${escapeHtml(t.changeKind)}`);
    }
    for (const b of diff.dyadicBeliefDiffs || []) {
      lines.push(`<strong>Belief</strong> ${escapeHtml(b.ownerPov)}→${escapeHtml(b.counterpartId)}: ${escapeHtml(b.changeKind)} (${escapeHtml(b.stanceA || '—')} → ${escapeHtml(b.stanceB || '—')})`);
    }
    for (const f of diff.foreshadowingDiffs || []) {
      lines.push(`<strong>Foreshadow</strong> ${escapeHtml(f.scope)}: ${escapeHtml(f.statusA || '—')} → ${escapeHtml(f.statusB || '—')}`);
    }
    for (const c of diff.offScreenClockDiffs || []) {
      lines.push(`<strong>Clock</strong> ${escapeHtml(c.clockId)}: ${c.segmentsA}/${c.maxSegments} → ${c.segmentsB}/${c.maxSegments}`);
    }

    out.innerHTML = lines.length === 0
      ? '<div class="muted">No cognitive state differences between selected worldlines.</div>'
      : lines.map(l => `<div class="ts-diff-item">${l}</div>`).join('');
  } catch (err) {
    out.innerHTML = `<div class="muted">Diff error: ${escapeHtml(err.message)}</div>`;
  }
}

export async function mount(pluginApi) {
  studioState.api = pluginApi;
  ensureContainers(pluginApi);
  updateVisibility(pluginApi.getMode?.() === 'NarrativeRp');
}

export async function onStateUpdated(sess, dag) {
  studioState.lastSession = sess;
  studioState.lastDag = dag;
  const isTheatre = sess?.mode === 'NarrativeRp';
  updateVisibility(isTheatre);
  if (!isTheatre) return;

  updateBranchSelectors(sess);
  await refreshTheatrePanels();
}

function updateVisibility(show) {
  rightRoot?.classList.toggle('hidden', !show);
  leftRoot?.classList.toggle('hidden', !show);
}
