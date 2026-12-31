import { renderDagTree } from './dag.js';

const TOKEN_STORAGE_KEY = 'cre_bearer_token';

function initializeSessionToken() {
  if (typeof window.__BOOTSTRAP_TOKEN__ === 'string' && window.__BOOTSTRAP_TOKEN__.length > 0) {
    sessionStorage.setItem(TOKEN_STORAGE_KEY, window.__BOOTSTRAP_TOKEN__);
    try {
      delete window.__BOOTSTRAP_TOKEN__;
    } catch {
      window.__BOOTSTRAP_TOKEN__ = undefined;
    }
  }
  return sessionStorage.getItem(TOKEN_STORAGE_KEY) || '';
}

const authToken = initializeSessionToken();

export async function apiFetch(url, options = {}) {
  const headers = new Headers(options.headers || {});
  if (authToken) {
    headers.set('Authorization', `Bearer ${authToken}`);
  }
  if (options.body && !(options.body instanceof FormData) && !headers.has('Content-Type')) {
    headers.set('Content-Type', 'application/json');
  }

  const response = await fetch(url, { ...options, headers });
  if (!response.ok) {
    const errText = await response.text();
    let parsed;
    try { parsed = JSON.parse(errText); } catch { parsed = { message: errText }; }
    const err = new Error(parsed.message || `HTTP ${response.status}`);
    err.status = response.status;
    err.payload = parsed;
    throw err;
  }
  return response;
}

const state = {
  sessionId: null,
  mode: 'Companion',
  characterId: 'chihiro',
  selectedNodeId: null,
  pinnedKeys: new Set(),
  mutedKeys: new Set(),
  swappedBeatId: null,
  activeSwipes: [],
  selectedSwipeIndex: 0,
  previewTimer: null,
  capabilities: null,
  plugins: []
};

const els = {
  body: document.body,
  gatewayBadge: document.getElementById('gateway-badge'),
  btnModeCompanion: document.getElementById('btn-mode-companion'),
  btnModeTheatre: document.getElementById('btn-mode-theatre'),
  charSelect: document.getElementById('character-select'),
  sessionSelect: document.getElementById('session-select'),
  btnNewSession: document.getElementById('btn-new-session'),
  btnOpenImport: document.getElementById('btn-open-import'),
  kvHitRate: document.getElementById('kv-hit-rate'),
  kvTier2Usage: document.getElementById('kv-tier2-usage'),
  kvBp4Badge: document.getElementById('kv-bp4-badge'),
  activeBranchLabel: document.getElementById('active-branch-label'),
  branchPills: document.getElementById('branch-pills'),
  dagSvg: document.getElementById('dag-svg'),
  dagInspector: document.getElementById('dag-inspector'),
  state6dStrip: document.getElementById('state6d-strip'),
  cuePill: document.getElementById('paralinguistic-cue-pill'),
  chatStream: document.getElementById('chat-stream'),
  swipeBar: document.getElementById('swipe-bar'),
  swipeCounter: document.getElementById('swipe-counter'),
  btnSwipePrev: document.getElementById('btn-swipe-prev'),
  btnSwipeNext: document.getElementById('btn-swipe-next'),
  btnSwipeRegen: document.getElementById('btn-swipe-regen'),
  btnSwipePromote: document.getElementById('btn-swipe-promote'),
  btnSwipeDpo: document.getElementById('btn-swipe-dpo'),
  ambiguityBanner: document.getElementById('ambiguity-banner'),
  ambiguityList: document.getElementById('ambiguity-list'),
  ambiguityHighlight: document.getElementById('ambiguity-highlight'),
  composerForm: document.getElementById('composer-form'),
  btnToggleDualSlot: document.getElementById('btn-toggle-dualslot'),
  dualSlotDrawer: document.getElementById('dual-slot-drawer'),
  slotPrivateThought: document.getElementById('slot-private-thought'),
  slotWhisperTarget: document.getElementById('slot-whisper-target'),
  slotWhisperText: document.getElementById('slot-whisper-text'),
  slotOoc: document.getElementById('slot-ooc'),
  primaryInput: document.getElementById('primary-input'),
  btnParseCheck: document.getElementById('btn-parse-check'),
  btnSend: document.getElementById('btn-send'),
  previewIntentTag: document.getElementById('preview-intent-tag'),
  hashTier0: document.getElementById('hash-tier0'),
  hashTier1: document.getElementById('hash-tier1'),
  hashStage: document.getElementById('hash-stage'),
  previewBeat: document.getElementById('preview-beat'),
  directorSlipInput: document.getElementById('director-slip-input'),
  previewCandidates: document.getElementById('preview-candidates'),
  tier2PreviewText: document.getElementById('tier2-preview-text'),
  importDialog: document.getElementById('import-dialog'),
  cepackFileInput: document.getElementById('cepack-file-input'),
  importResult: document.getElementById('import-result'),
  btnCancelImport: document.getElementById('btn-cancel-import'),
  btnDoImport: document.getElementById('btn-do-import'),
  pluginLeftPanel: document.getElementById('plugin-left-panel'),
  pluginRightPanel: document.getElementById('plugin-right-panel')
};

function escapeHtml(text) {
  return String(text ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

function setModeUi(mode) {
  state.mode = mode;
  const isTheatre = mode === 'NarrativeRp';
  els.body.dataset.mode = isTheatre ? 'theatre' : 'companion';
  els.btnModeCompanion.classList.toggle('active', !isTheatre);
  els.btnModeTheatre.classList.toggle('active', isTheatre);
}

async function loadCapabilitiesAndPlugins() {
  const res = await apiFetch('/api/workbench/capabilities');
  const caps = await res.json();
  state.capabilities = caps;
  els.gatewayBadge.textContent = caps.gatewayKind || 'Ready';

  els.charSelect.innerHTML = '';
  for (const cid of caps.availableCharacters || ['chihiro']) {
    const opt = document.createElement('option');
    opt.value = cid;
    opt.textContent = cid;
    els.charSelect.appendChild(opt);
  }
  state.characterId = els.charSelect.value || 'chihiro';

  // Dynamically import capability-advertised UI plugin modules without touching index.html
  for (const scriptPath of caps.clientScripts || []) {
    try {
      const mod = await import(scriptPath);
      const pluginApi = {
        apiFetch,
        getSessionId: () => state.sessionId,
        getMode: () => state.mode,
        refreshState: () => refreshSessionAndDag(),
        leftMount: els.pluginLeftPanel,
        rightMount: els.pluginRightPanel
      };
      if (typeof mod.mount === 'function') {
        await mod.mount(pluginApi);
      } else if (typeof mod.default === 'function') {
        await mod.default(pluginApi);
      }
      state.plugins.push({ scriptPath, mod, pluginApi });
    } catch (err) {
      console.warn(`Failed loading optional plugin ${scriptPath}:`, err);
    }
  }
}

async function loadSessionList() {
  if (!els.sessionSelect) return [];
  try {
    const res = await apiFetch('/api/session/list');
    const sessions = await res.json();
    els.sessionSelect.innerHTML = '';
    for (const s of sessions || []) {
      const opt = document.createElement('option');
      opt.value = s.sessionId;
      const prefix = s.channelKey ? `[${s.channelKey}] ` : '';
      opt.textContent = `${prefix}${s.characterName || s.characterId} (${s.turnCount}t)`;
      els.sessionSelect.appendChild(opt);
    }
    if (state.sessionId) {
      els.sessionSelect.value = state.sessionId;
    }
    return sessions || [];
  } catch (err) {
    console.warn('Failed to load session list:', err);
    return [];
  }
}

async function switchSession(sessionId) {
  if (!sessionId) return;
  state.sessionId = sessionId;
  state.pinnedKeys.clear();
  state.mutedKeys.clear();
  state.swappedBeatId = null;
  await refreshSessionAndDag();
  if (els.sessionSelect) {
    els.sessionSelect.value = sessionId;
  }
  schedulePreview(50);
}

async function createNewSession(modeOverride = null) {
  const targetMode = modeOverride || state.mode;
  const res = await apiFetch('/api/session/create', {
    method: 'POST',
    body: JSON.stringify({
      characterId: els.charSelect.value || state.characterId,
      mode: targetMode
    })
  });
  const created = await res.json();
  state.sessionId = created.sessionId;
  state.pinnedKeys.clear();
  state.mutedKeys.clear();
  state.swappedBeatId = null;
  setModeUi(created.mode);
  await loadSessionList();
  await refreshSessionAndDag();
  schedulePreview(50);
}

async function refreshSessionAndDag() {
  if (!state.sessionId) return;
  const [stateRes, dagRes] = await Promise.all([
    apiFetch(`/api/session/${state.sessionId}/state`),
    apiFetch(`/api/dag/${state.sessionId}/tree`)
  ]);
  const sess = await stateRes.json();
  const dag = await dagRes.json();

  renderSessionState(sess, dag);
  for (const p of state.plugins) {
    if (typeof p.mod?.onStateUpdated === 'function') {
      p.mod.onStateUpdated(sess, dag);
    }
  }
}

function renderSessionState(sess, dag) {
  els.activeBranchLabel.textContent = sess.activeBranch;
  setModeUi(sess.mode);

  // 6D State Chips
  els.state6dStrip.innerHTML = '';
  for (const [k, v] of Object.entries(sess.state6D || {})) {
    const span = document.createElement('span');
    span.className = 'dim-chip';
    span.textContent = `${k}:${Number(v).toFixed(1)}`;
    els.state6dStrip.appendChild(span);
  }

  // Telemetry Pill
  if (sess.kvTelemetry) {
    els.kvHitRate.textContent = `${Math.round((sess.kvTelemetry.cacheHitRate || 0) * 100)}%`;
    els.kvTier2Usage.textContent = `${sess.kvTelemetry.tier2Tokens} / ${sess.kvTelemetry.tier2BudgetLimit}`;
    els.kvBp4Badge.textContent = sess.kvTelemetry.bp4CachePreserved ? 'BP#4 Locked' : 'BP#4 Invalidated';
  }

  // Branch pills
  els.branchPills.innerHTML = '';
  for (const br of sess.branches || []) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = `branch-pill ${br.isActive ? 'active' : ''}`;
    btn.textContent = `${br.name} (#${br.headNodeId})`;
    btn.addEventListener('click', async () => {
      await apiFetch('/api/dag/checkout', {
        method: 'POST',
        body: JSON.stringify({ sessionId: state.sessionId, branchName: br.name })
      });
      await refreshSessionAndDag();
      schedulePreview(50);
    });
    els.branchPills.appendChild(btn);
  }

  // DAG SVG
  renderDagTree(els.dagSvg, dag, {
    selectedNodeId: state.selectedNodeId ?? dag.headNodeId,
    onSelectNode: (node) => {
      state.selectedNodeId = node.nodeId;
      els.dagInspector.innerHTML = `
        <div><strong>Node #${node.nodeId}</strong> (Turn ${node.turnSeq}, ${escapeHtml(node.speakerId)})</div>
        <div class="muted">${escapeHtml(node.previewText)}</div>
        <div style="margin-top:6px;">
          <button type="button" class="btn btn-xs" id="btn-fork-selected">Fork Branch Here</button>
        </div>
      `;
      document.getElementById('btn-fork-selected')?.addEventListener('click', () => forkFromNode(node.nodeId));
      renderDagTree(els.dagSvg, dag, { selectedNodeId: node.nodeId, onSelectNode: () => {}, onForkNode: forkFromNode });
    },
    onForkNode: (node) => forkFromNode(node.nodeId)
  });

  // Conversation Stream
  els.chatStream.innerHTML = '';
  const turns = sess.recentTurns || [];
  if (turns.length === 0) {
    els.chatStream.innerHTML = '<div class="muted">Session ready. Send a turn below to start.</div>';
  } else {
    for (const t of turns) {
      const card = document.createElement('article');
      const isUser = t.speakerId === 'user';
      const isEphemeral = t.commitState === 'EphemeralSwipe';
      card.className = `turn-card ${isUser ? 'user-turn' : 'assistant-turn'} ${isEphemeral ? 'ephemeral-turn' : ''}`;

      const spansHtml = (t.spans || []).map(sp => `
        <div class="span-line">
          <span class="chan-tag chan-${escapeHtml(sp.channel)}">${escapeHtml(sp.channel)}</span>
          <span>${escapeHtml(sp.text)}</span>
        </div>
      `).join('');

      card.innerHTML = `
        <div class="turn-meta">
          <span><strong>${escapeHtml(t.speakerId)}</strong> · Turn ${t.TurnSeq ?? t.turnSeq} ${t.taintedTurn ? '· ⚠ tainted' : ''}</span>
          <span>${escapeHtml(t.commitState)}</span>
        </div>
        <div>${spansHtml}</div>
      `;
      els.chatStream.appendChild(card);
    }
    els.chatStream.scrollTop = els.chatStream.scrollHeight;
  }

  // Ephemeral Swipes bar
  state.activeSwipes = dag.ephemeralSwipes || [];
  if (state.activeSwipes.length > 0) {
    els.swipeBar.classList.remove('hidden');
    const selIdx = state.activeSwipes.findIndex(s => s.isSelected);
    state.selectedSwipeIndex = selIdx >= 0 ? selIdx : state.activeSwipes.length - 1;
    els.swipeCounter.textContent = `${state.selectedSwipeIndex + 1} / ${state.activeSwipes.length}`;
  } else {
    els.swipeBar.classList.add('hidden');
  }
}

async function forkFromNode(fromNodeId) {
  const name = `branch_${fromNodeId}_${Date.now().toString().slice(-4)}`;
  await apiFetch('/api/dag/fork', {
    method: 'POST',
    body: JSON.stringify({
      sessionId: state.sessionId,
      newBranchName: name,
      fromNodeId,
      checkout: true
    })
  });
  await refreshSessionAndDag();
  schedulePreview(50);
}

function buildTurnPayload() {
  const whisperTarget = els.slotWhisperTarget.value.trim();
  const whisperText = els.slotWhisperText.value.trim();
  return {
    sessionId: state.sessionId,
    primaryText: els.primaryInput.value,
    privateThoughtSlot: els.slotPrivateThought.value.trim() || null,
    whisperSlot: whisperText || null,
    whisperRecipients: whisperTarget ? [whisperTarget] : null,
    narratorOocSlot: els.slotOoc.value.trim() || null,
    overrides: {
      pinnedKeys: [...state.pinnedKeys],
      mutedKeys: [...state.mutedKeys],
      swappedBeatId: state.swappedBeatId,
      directorSlip: els.directorSlipInput.value.trim() || null
    }
  };
}

function renderAmbiguities(parseResp, rawText) {
  if (!parseResp || !parseResp.requiresUserConfirmation) {
    els.ambiguityBanner.classList.add('hidden');
    return;
  }

  els.ambiguityBanner.classList.remove('hidden');
  const ambs = parseResp.ambiguities || [];
  els.ambiguityList.innerHTML = ambs.map(a =>
    `<div>• [${a.start}..${a.start + a.length}] ${escapeHtml(a.reason)}</div>`
  ).join('');

  if (rawText && ambs.length > 0) {
    let html = '';
    let cursor = 0;
    const sorted = [...ambs].sort((a, b) => a.start - b.start);
    for (const a of sorted) {
      if (a.start > cursor) {
        html += escapeHtml(rawText.slice(cursor, a.start));
      }
      const end = Math.min(rawText.length, a.start + Math.max(1, a.length));
      html += `<mark title="${escapeHtml(a.reason)}">${escapeHtml(rawText.slice(a.start, end))}</mark>`;
      cursor = end;
    }
    if (cursor < rawText.length) {
      html += escapeHtml(rawText.slice(cursor));
    }
    els.ambiguityHighlight.innerHTML = html;
  } else {
    els.ambiguityHighlight.textContent = '';
  }
}

async function runParseCheck() {
  const payload = buildTurnPayload();
  const res = await apiFetch('/api/turn/parse', {
    method: 'POST',
    body: JSON.stringify(payload)
  });
  const parsed = await res.json();
  renderAmbiguities(parsed, payload.primaryText);
  return parsed;
}

function schedulePreview(delayMs = 300) {
  if (state.previewTimer) clearTimeout(state.previewTimer);
  state.previewTimer = setTimeout(runSubconsciousPreview, delayMs);
}

async function runSubconsciousPreview() {
  if (!state.sessionId) return;
  try {
    const res = await apiFetch('/api/turn/preview', {
      method: 'POST',
      body: JSON.stringify({
        sessionId: state.sessionId,
        queryText: els.primaryInput.value,
        overrides: {
          pinnedKeys: [...state.pinnedKeys],
          mutedKeys: [...state.mutedKeys],
          swappedBeatId: state.swappedBeatId,
          directorSlip: els.directorSlipInput.value.trim() || null
        }
      })
    });
    const prev = await res.json();
    els.previewIntentTag.textContent = `${prev.intent} (K=${prev.effectiveKEff})`;
    els.hashTier0.textContent = (prev.tier0Hash || '').slice(0, 12);
    els.hashTier1.textContent = (prev.tier1Hash || '').slice(0, 12);
    els.hashStage.textContent = (prev.fullStageHash || '').slice(0, 12);
    els.previewBeat.textContent = prev.selectedBeatId || 'null-beat';
    els.kvTier2Usage.textContent = `${prev.tier2Tokens} / ${prev.tier2BudgetLimit}`;
    els.kvBp4Badge.textContent = prev.bp4CachePreserved ? 'BP#4 Locked' : 'BP#4 Changed';
    els.tier2PreviewText.textContent = prev.tier2Preview || '';

    els.previewCandidates.innerHTML = '';
    if (!prev.candidates || prev.candidates.length === 0) {
      els.previewCandidates.innerHTML = '<div class="muted">No memory candidates retrieved for current query.</div>';
    } else {
      for (const c of prev.candidates) {
        const card = document.createElement('div');
        card.className = `candidate-card ${c.isMuted ? 'muted-item' : ''}`;
        card.innerHTML = `
          <div class="candidate-head">
            <span class="mono-tag">${escapeHtml(c.kind)}</span>
            <span>score: ${Number(c.finalScore).toFixed(2)}</span>
          </div>
          <div>${escapeHtml(c.summaryText)}</div>
          <div class="candidate-actions">
            <button type="button" class="btn btn-xs" data-pin="${escapeHtml(c.logicalKey)}">${c.isPinned ? 'Unpin' : 'Pin'}</button>
            <button type="button" class="btn btn-xs" data-mute="${escapeHtml(c.logicalKey)}">${c.isMuted ? 'Unmute' : 'Mute'}</button>
          </div>
        `;
        card.querySelector('[data-pin]')?.addEventListener('click', () => {
          if (state.pinnedKeys.has(c.logicalKey)) state.pinnedKeys.delete(c.logicalKey);
          else state.pinnedKeys.add(c.logicalKey);
          schedulePreview(30);
        });
        card.querySelector('[data-mute]')?.addEventListener('click', () => {
          if (state.mutedKeys.has(c.logicalKey)) state.mutedKeys.delete(c.logicalKey);
          else state.mutedKeys.add(c.logicalKey);
          schedulePreview(30);
        });
        els.previewCandidates.appendChild(card);
      }
    }
  } catch (err) {
    console.warn('Preview error:', err);
  }
}

async function sendTurnStream(event) {
  event?.preventDefault();
  if (!state.sessionId) return;

  const payload = buildTurnPayload();
  const parseResp = await runParseCheck();
  if (parseResp.requiresUserConfirmation) {
    return;
  }

  els.btnSend.disabled = true;

  // Create live streaming card
  const streamCard = document.createElement('article');
  streamCard.className = 'turn-card assistant-turn ephemeral-turn';
  streamCard.innerHTML = `
    <div class="turn-meta">
      <span><strong>${escapeHtml(state.characterId)}</strong> · streaming...</span>
      <span>EphemeralSwipe</span>
    </div>
    <div class="stream-body"></div>
  `;
  els.chatStream.appendChild(streamCard);
  const streamBody = streamCard.querySelector('.stream-body');

  try {
    const response = await fetch('/api/turn/send', {
      method: 'POST',
      headers: {
        'Authorization': `Bearer ${authToken}`,
        'Content-Type': 'application/json'
      },
      body: JSON.stringify(payload)
    });

    if (response.status === 422) {
      const errJson = await response.json();
      renderAmbiguities(errJson, payload.primaryText);
      streamCard.remove();
      return;
    }

    if (!response.ok || !response.body) {
      throw new Error(`Send failed: HTTP ${response.status}`);
    }

    const reader = response.body.getReader();
    const decoder = new TextDecoder();
    let buffer = '';
    let eventName = 'message';
    let dataLines = [];

    const dispatchSse = (ev, rawJson) => {
      let data;
      try { data = JSON.parse(rawJson); } catch { data = rawJson; }
      if (ev === 'text_delta' && data?.delta) {
        streamBody.textContent += data.delta;
        els.chatStream.scrollTop = els.chatStream.scrollHeight;
      } else if (ev === 'cue') {
        els.cuePill.textContent = `Cue: ${data.kind} (${data.payload})`;
      } else if (ev === 'prior') {
        els.cuePill.textContent = `Prosody: ${data.freestyleTtsStyleCue || data.FreestyleTtsStyleCue || 'steady'}`;
      } else if (ev === 'telemetry') {
        els.kvHitRate.textContent = `${Math.round((data.cacheHitRate || 0) * 100)}%`;
        els.kvTier2Usage.textContent = `${data.tier2Tokens} / ${data.tier2BudgetLimit}`;
      }
    };

    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      buffer += decoder.decode(value, { stream: true });

      const lines = buffer.split('\n');
      buffer = lines.pop() ?? '';

      for (const rawLine of lines) {
        const line = rawLine.replace(/\r$/, '');
        if (line === '') {
          if (dataLines.length > 0) {
            dispatchSse(eventName, dataLines.join('\n'));
          }
          eventName = 'message';
          dataLines = [];
        } else if (line.startsWith('event:')) {
          eventName = line.slice(6).trim();
        } else if (line.startsWith('data:')) {
          dataLines.push(line.slice(5).trim());
        }
      }
    }

    els.primaryInput.value = '';
    els.slotPrivateThought.value = '';
    els.slotWhisperText.value = '';
    els.slotOoc.value = '';
    await refreshSessionAndDag();
    schedulePreview(50);
  } finally {
    els.btnSend.disabled = false;
  }
}

async function handleSwipeAction(action, extra = {}) {
  if (!state.sessionId) return;
  const activeDraft = state.activeSwipes[state.selectedSwipeIndex];
  await apiFetch('/api/turn/swipe', {
    method: 'POST',
    body: JSON.stringify({
      sessionId: state.sessionId,
      action,
      draftId: extra.draftId ?? activeDraft?.draftId,
      ...extra
    })
  });
  await refreshSessionAndDag();
}

function wireEvents() {
  els.btnModeCompanion.addEventListener('click', () => createNewSession('Companion'));
  els.btnModeTheatre.addEventListener('click', () => createNewSession('NarrativeRp'));
  els.btnNewSession.addEventListener('click', () => createNewSession(state.mode));
  els.sessionSelect?.addEventListener('change', (e) => {
    const nextId = e.target.value;
    if (nextId && nextId !== state.sessionId) {
      switchSession(nextId);
    }
  });
  els.btnToggleDualSlot.addEventListener('click', () => els.dualSlotDrawer.classList.toggle('hidden'));
  els.btnParseCheck.addEventListener('click', runParseCheck);
  els.composerForm.addEventListener('submit', sendTurnStream);

  els.primaryInput.addEventListener('input', () => schedulePreview(300));
  els.directorSlipInput.addEventListener('input', () => schedulePreview(300));
  els.primaryInput.addEventListener('keydown', (e) => {
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      sendTurnStream(e);
    }
  });

  els.btnSwipePrev.addEventListener('click', () => {
    if (state.activeSwipes.length <= 1) return;
    const nextIdx = (state.selectedSwipeIndex - 1 + state.activeSwipes.length) % state.activeSwipes.length;
    handleSwipeAction('select', { draftId: state.activeSwipes[nextIdx].draftId });
  });
  els.btnSwipeNext.addEventListener('click', () => {
    if (state.activeSwipes.length <= 1) return;
    const nextIdx = (state.selectedSwipeIndex + 1) % state.activeSwipes.length;
    handleSwipeAction('select', { draftId: state.activeSwipes[nextIdx].draftId });
  });
  els.btnSwipeRegen.addEventListener('click', () => handleSwipeAction('generate'));
  els.btnSwipePromote.addEventListener('click', () => handleSwipeAction('promote'));
  els.btnSwipeDpo.addEventListener('click', () =>
    handleSwipeAction('generate', { rejectionSource: 'ExplicitUserVoiceTag' })
  );

  els.btnOpenImport.addEventListener('click', () => {
    els.importResult.textContent = '';
    els.importDialog.showModal();
  });
  els.btnCancelImport.addEventListener('click', () => els.importDialog.close());
  els.btnDoImport.addEventListener('click', async () => {
    const file = els.cepackFileInput.files?.[0];
    if (!file) return;
    const fd = new FormData();
    fd.append('file', file);
    try {
      const res = await apiFetch('/api/cepack/import', { method: 'POST', body: fd });
      const data = await res.json();
      els.importResult.textContent = `Imported ${data.name} (${data.characterId}), Lore=${data.loreCount}, Warnings=${(data.warnings || []).length}`;
      await loadCapabilitiesAndPlugins();
      els.charSelect.value = data.characterId;
    } catch (err) {
      els.importResult.textContent = `Error: ${err.message}`;
    }
  });
}

async function main() {
  wireEvents();
  await loadCapabilitiesAndPlugins();
  const existing = await loadSessionList();
  if (existing && existing.length > 0) {
    setModeUi(existing[0].mode || 'Companion');
    await switchSession(existing[0].sessionId);
  } else {
    await createNewSession('Companion');
  }
}

main().catch(err => console.error('Workbench bootstrap failed:', err));
