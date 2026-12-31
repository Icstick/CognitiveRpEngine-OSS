const TOKEN_KEY = 'cre_bearer_token';
const THEME_KEY = 'cre_admin_theme';

function initToken() {
  if (typeof window.__BOOTSTRAP_TOKEN__ === 'string' && window.__BOOTSTRAP_TOKEN__.length > 0) {
    sessionStorage.setItem(TOKEN_KEY, window.__BOOTSTRAP_TOKEN__);
    try { delete window.__BOOTSTRAP_TOKEN__; } catch { window.__BOOTSTRAP_TOKEN__ = undefined; }
  }
  return sessionStorage.getItem(TOKEN_KEY) || '';
}

const state = {
  token: initToken(),
  activePanel: 'overview',
  usageWindow: '24h',
  overview: null,
  config: null,
  cepack: null,
  selectedCompSessionId: null,
  selectedLmSessionId: null,
  activeLmView: 'ledger',
  memoriesData: null,
  toastTimer: null
};

const PANEL_TITLES = {
  overview: '总览与健康检查',
  model: '模型与 Planner 路由',
  onebot: '频道与读空气策略',
  companion: '6D 稳态与主动搭话',
  cepack: '角色包与世界书',
  ledger: '账本与记忆管理',
  audit: '审计日志与群友名录'
};

const DIM_LABELS = {
  closeness: '亲近 Closeness',
  barrier: '结界 Barrier',
  warmth: '温度 Warmth',
  energy: '精力 Energy',
  lingering: '惦记 Lingering',
  fluster: '羞赧 Fluster'
};

function esc(v) {
  return String(v ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

function fmtTs(ts) {
  if (!ts || Number(ts) <= 0) return '—';
  const d = new Date(Number(ts) * 1000);
  if (Number.isNaN(d.getTime())) return '—';
  return d.toLocaleString('zh-CN', { hour12: false });
}

function fmtDuration(sec) {
  const s = Math.max(0, Math.floor(Number(sec || 0)));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  if (h > 0) return `${h}h ${m}m`;
  if (m > 0) return `${m}m ${s % 60}s`;
  return `${s}s`;
}

function splitCsv(raw) {
  return String(raw || '')
    .split(/[,，\n]/)
    .map(s => s.trim())
    .filter(Boolean);
}

function showToast(msg, ok = true) {
  const el = document.getElementById('admin-toast');
  if (!el) return;
  el.textContent = msg;
  el.className = `toast visible ${ok ? 'toast-ok' : 'toast-err'}`;
  if (state.toastTimer) clearTimeout(state.toastTimer);
  state.toastTimer = setTimeout(() => el.classList.remove('visible'), 3600);
}

async function api(url, opts = {}) {
  const headers = new Headers(opts.headers || {});
  if (state.token) {
    headers.set('Authorization', `Bearer ${state.token}`);
  }
  if (opts.body && !(opts.body instanceof FormData) && !headers.has('Content-Type')) {
    headers.set('Content-Type', 'application/json');
  }
  const resp = await fetch(url, { ...opts, headers });
  if (resp.status === 401) {
    openAuthDialog();
    throw new Error('需要有效的 Bearer Token 认证');
  }
  if (!resp.ok) {
    const text = await resp.text();
    let msg = `HTTP ${resp.status}`;
    try {
      const j = JSON.parse(text);
      msg = j.message || j.error || msg;
    } catch {
      if (text) msg = text.slice(0, 160);
    }
    throw new Error(msg);
  }
  return resp.json();
}

function openAuthDialog() {
  const dlg = document.getElementById('dialog-auth');
  if (dlg && !dlg.open) {
    document.getElementById('auth-token-input').value = '';
    dlg.showModal();
  }
}

/* -------------------- Navigation & Theme -------------------- */
function switchPanel(panelName) {
  state.activePanel = panelName;
  document.getElementById('page-title').textContent = PANEL_TITLES[panelName] || '控制台';
  document.querySelectorAll('.nav-tab').forEach(btn => {
    const active = btn.dataset.panel === panelName;
    btn.setAttribute('aria-selected', active ? 'true' : 'false');
    btn.tabIndex = active ? 0 : -1;
  });
  document.querySelectorAll('[role="tabpanel"]').forEach(sec => {
    sec.classList.toggle('hidden', sec.id !== `panel-${panelName}`);
  });

  if (panelName === 'companion') loadCompanionInspector();
  else if (panelName === 'cepack') loadCepackDetail();
  else if (panelName === 'ledger') loadLedgerAndMemories();
  else if (panelName === 'audit') {
    loadAuditLogs();
    loadSpeakers();
  }
}

function initTheme() {
  const saved = localStorage.getItem(THEME_KEY);
  if (saved === 'dark') document.body.dataset.theme = 'dark';
  document.getElementById('btn-toggle-theme')?.addEventListener('click', () => {
    const next = document.body.dataset.theme === 'dark' ? 'light' : 'dark';
    document.body.dataset.theme = next;
    localStorage.setItem(THEME_KEY, next);
  });
}

/* -------------------- 1. Overview & Config Loading -------------------- */
async function loadOverviewAndConfig() {
  const [ov, cfg] = await Promise.all([
    api('/api/admin/overview'),
    api('/api/admin/config')
  ]);
  state.overview = ov;
  state.config = cfg;

  renderHeader(ov);
  renderOverview(ov);
  populateConfigForms(cfg);
  populateSelectors(ov);
}

function renderHeader(ov) {
  document.getElementById('header-clock').textContent =
    `${ov.beijingClock} · 运行 ${fmtDuration(ov.uptimeSeconds)} · 内存 ${ov.workingSetMb} MB`;

  const wsBadge = document.getElementById('badge-ws');
  const ob = ov.onebot || {};
  if (ob.wsConnected) {
    wsBadge.className = 'pill pill-ok';
    wsBadge.textContent = `WS 已连接 (${ob.loginNickname || ob.botQqId})`;
  } else if (ob.enabled) {
    wsBadge.className = 'pill pill-warn';
    wsBadge.textContent = 'WS 重连中';
  } else {
    wsBadge.className = 'pill';
    wsBadge.textContent = 'WS 未配置';
  }

  const mBadge = document.getElementById('badge-model');
  mBadge.textContent = `${ov.gatewayKind} · ${ov.actorModel}`;
}

function renderOverview(ov) {
  const ob = ov.onebot || {};
  const u24 = ov.usage24h || {};
  const hitPct = Math.round((u24.averageCacheHitRate || 0) * 100);
  const kpis = [
    {
      label: 'OneBot v11 状态',
      value: ob.wsConnected ? '在线' : (ob.enabled ? '断线重连' : '离线'),
      sub: `Bot ${ob.botQqId || '—'} · 影子=${ob.shadowReadOnlyMode ? '开' : '关'} · 名录 ${ov.speakerCount || 0} 人`
    },
    {
      label: '当前推理模型',
      value: ov.actorModel || '—',
      sub: `Gateway=${ov.gatewayKind} · PreCortex=${ov.preCortexModel || '—'}`
    },
    {
      label: '24h Token / KV 缓存',
      value: `${(u24.totalPromptTokens || 0).toLocaleString()} / ${hitPct}%`,
      sub: `调用 ${u24.totalCalls || 0} 次 · 输出 ${(u24.totalCompletionTokens || 0).toLocaleString()}t · 均延迟 ${u24.averageLatencyMs || 0}ms`
    },
    {
      label: '消息收发与读空气静默',
      value: `收 ${ob.inboundProcessedCount || 0} / 发 ${ob.outboundSentCount || 0}`,
      sub: `静默 ${ob.activeSilenceCount || 0} · 影子拦截 ${ob.shadowSuppressedCount || 0} · 上次复盘 ${ob.lastDailyReviewDate || '无'}`
    }
  ];

  document.getElementById('overview-kpis').innerHTML = kpis.map(k => `
    <div class="kpi-card">
      <div class="kpi-label">${esc(k.label)}</div>
      <div class="kpi-value">${esc(k.value)}</div>
      <div class="kpi-sub">${esc(k.sub)}</div>
    </div>
  `).join('');

  // Planner card
  const plannerPill = document.getElementById('planner-mode-pill');
  const plannerBox = document.getElementById('overview-planner-box');
  if (ov.cloudPlanner) {
    const cp = ov.cloudPlanner;
    plannerPill.textContent = cp.enabled ? `Cloud Planner (${cp.plannerModel})` : 'Cloud Planner 已暂停';
    plannerPill.className = cp.enabled ? 'pill pill-ok' : 'pill pill-warn';
    const replyRatio = cp.attemptCount > 0 ? Math.round((cp.replyCount / cp.attemptCount) * 100) : 0;
    plannerBox.innerHTML = `
      <div class="form-grid">
        <div><div class="muted">决策总次数</div><strong>${cp.attemptCount}</strong></div>
        <div><div class="muted">沉默 (wait) / 发言 (reply)</div><strong>${cp.waitCount} / ${cp.replyCount} (${replyRatio}%)</strong></div>
        <div><div class="muted">平均延迟 / 错误</div><strong>${cp.averageLatencyMs} ms / ${cp.errorCount}</strong></div>
        <div><div class="muted">滑窗大小 / 采样温度</div><strong>${cp.maxWindowSize} 条 / T=${cp.temperature ?? 0.42}</strong></div>
      </div>
      <div class="muted" style="margin-top:10px;">最近决策原因：<code>${esc(cp.lastReason || '尚无')}</code> · 时间：${esc(fmtTs(cp.lastDecisionWallTs))}</div>
    `;
  } else if (ov.localLora) {
    const lf = ov.localLora;
    plannerPill.textContent = `Local LoRA + Fallback`;
    plannerPill.className = 'pill pill-warn';
    plannerBox.innerHTML = `
      <div class="muted">Local URL: ${esc(lf.localBaseUrl)} · Attempts=${lf.localAttemptCount} · CloudFallback=${lf.cloudFallbackCount} · Last=${esc(lf.lastFallbackReason || '—')}</div>
    `;
  } else {
    plannerPill.textContent = 'Stage-1 规则模式';
    plannerPill.className = 'pill';
    plannerBox.innerHTML = `<div class="muted">当前网关为 ${esc(ov.gatewayKind)}，未启用 Cloud Planner。</div>`;
  }

  renderUsageTable();
  renderChannelsTable(ov);
}

function renderUsageTable() {
  const ov = state.overview;
  if (!ov) return;
  document.getElementById('btn-usage-24h')?.classList.toggle('btn-primary', state.usageWindow === '24h');
  document.getElementById('btn-usage-7d')?.classList.toggle('btn-primary', state.usageWindow === '7d');
  const u = state.usageWindow === '7d' ? (ov.usage7d || {}) : (ov.usage24h || {});
  const rows = u.byModel || [];
  const wrap = document.getElementById('overview-usage-table');
  if (rows.length === 0) {
    wrap.innerHTML = `<div class="muted">最近 ${u.windowHours || 24} 小时暂无调用记录。</div>`;
    return;
  }
  wrap.innerHTML = `
    <table class="data-table">
      <thead><tr><th>模型</th><th>调用</th><th>Prompt</th><th>缓存命中</th><th>输出</th><th>均延迟</th></tr></thead>
      <tbody>
        ${rows.map(r => `
          <tr>
            <td class="mono">${esc(r.modelName)}</td>
            <td>${r.calls}</td>
            <td>${Number(r.promptTokens).toLocaleString()}</td>
            <td><span class="pill pill-ok">${Math.round((r.cacheHitRate || 0) * 100)}%</span> (${Number(r.cachedTokens).toLocaleString()})</td>
            <td>${Number(r.completionTokens).toLocaleString()}</td>
            <td>${r.averageLatencyMs}ms</td>
          </tr>
        `).join('')}
      </tbody>
    </table>
  `;
}

function renderChannelsTable(ov) {
  const sessions = ov.sessions || [];
  const chMap = new Map((ov.channels || []).map(c => [c.channelKey, c]));
  document.getElementById('overview-channels-count').textContent = `${sessions.length} 个会话`;

  const wrap = document.getElementById('overview-channels-table');
  if (sessions.length === 0) {
    wrap.innerHTML = '<div class="muted">暂无持久化会话。</div>';
    return;
  }

  wrap.innerHTML = `
    <table class="data-table">
      <thead><tr><th>频道 / 来源</th><th>角色</th><th>回合</th><th>未读 / 滑窗</th><th>最近活动</th><th>快捷检查</th></tr></thead>
      <tbody>
        ${sessions.map(s => {
          const ch = s.channelKey ? chMap.get(s.channelKey) : null;
          const badge = s.channelKey
            ? (s.channelKey.startsWith('private:') ? '<span class="pill pill-accent">私聊</span>' : '<span class="pill">群聊</span>')
            : '<span class="pill">工作台</span>';
          return `
            <tr>
              <td>${badge} <span class="mono">${esc(s.channelKey || s.sessionId.slice(0, 8))}</span></td>
              <td>${esc(s.characterName || s.characterId)}</td>
              <td>${s.turnCount} (#${s.headNodeId})</td>
              <td>${ch ? `${ch.unreadCount} / ${ch.windowSize}` : '—'}</td>
              <td class="muted">${esc(fmtTs(s.lastActivityTs))}</td>
              <td>
                <button type="button" class="btn btn-sm" data-jump-comp="${esc(s.sessionId)}">6D 稳态</button>
                <button type="button" class="btn btn-sm" data-jump-ledger="${esc(s.sessionId)}">账本/记忆</button>
              </td>
            </tr>
          `;
        }).join('')}
      </tbody>
    </table>
  `;

  wrap.querySelectorAll('[data-jump-comp]').forEach(btn => {
    btn.addEventListener('click', () => {
      state.selectedCompSessionId = btn.dataset.jumpComp;
      document.getElementById('comp-session-select').value = state.selectedCompSessionId;
      switchPanel('companion');
    });
  });
  wrap.querySelectorAll('[data-jump-ledger]').forEach(btn => {
    btn.addEventListener('click', () => {
      state.selectedLmSessionId = btn.dataset.jumpLedger;
      document.getElementById('lm-session-select').value = state.selectedLmSessionId;
      switchPanel('ledger');
    });
  });
}

function populateSelectors(ov) {
  const sessions = ov.sessions || [];
  const fillSessionSelect = (id, current) => {
    const sel = document.getElementById(id);
    if (!sel) return current;
    sel.innerHTML = sessions.map(s => {
      const label = `${s.channelKey ? `[${s.channelKey}] ` : ''}${s.characterName || s.characterId} (${s.turnCount}t)`;
      return `<option value="${esc(s.sessionId)}">${esc(label)}</option>`;
    }).join('');
    const chosen = current && sessions.some(s => s.sessionId === current)
      ? current
      : (sessions[0]?.sessionId || null);
    if (chosen) sel.value = chosen;
    return chosen;
  };

  state.selectedCompSessionId = fillSessionSelect('comp-session-select', state.selectedCompSessionId);
  state.selectedLmSessionId = fillSessionSelect('lm-session-select', state.selectedLmSessionId);

  const drySel = document.getElementById('dry-channel');
  if (drySel) {
    const groups = (ov.channels || []).filter(c => c.isGroup);
    drySel.innerHTML = `<option value="">（无历史滑窗，仅测本条）</option>` +
      groups.map(g => `<option value="${esc(g.channelKey)}">${esc(g.channelKey)} (滑窗 ${g.windowSize})</option>`).join('');
  }

  const charSel = document.getElementById('cepack-char-select');
  if (charSel) {
    const chars = ov.characters || [];
    const prev = charSel.value;
    charSel.innerHTML = chars.map(c =>
      `<option value="${esc(c.characterId)}">${esc(c.name)} (${esc(c.characterId)} · Lore ${c.loreCount})</option>`
    ).join('');
    if (prev && chars.some(c => c.characterId === prev)) charSel.value = prev;
  }
}

/* -------------------- 2 & 3 & 4. Config Form Binding -------------------- */
function populateConfigForms(cfg) {
  const m = cfg.model || {};
  const ob = cfg.oneBot || {};
  const comp = cfg.companion || {};
  const pro = cfg.proactive || {};
  const mem = cfg.memory || {};

  // Model & Memory
  document.getElementById('cfg-gateway-kind').value = m.gatewayKind || '';
  document.getElementById('cfg-actor-model').value = m.actorModel || '';
  document.getElementById('cfg-precortex-model').value = m.preCortexModel || '';
  document.getElementById('cfg-planner-model').value = m.plannerModel || '';
  document.getElementById('cfg-max-tokens').value = m.defaultMaxTokens ?? 320;
  document.getElementById('cfg-temperature').value = m.defaultTemperature ?? 0.8;
  document.getElementById('cfg-planner-win').value = m.plannerMaxWindowSize ?? 28;
  document.getElementById('cfg-planner-temp').value = m.plannerTemperature ?? 0.42;
  document.getElementById('cfg-history-win').value = m.companionHistoryWindow ?? 120;
  document.getElementById('cfg-max-epochs').value = m.companionMaxRetainedEpochs ?? 10;
  document.getElementById('cfg-recent-img-sec').value = m.recentImageWindowSeconds ?? 120;
  document.getElementById('cfg-disable-thinking').checked = Boolean(m.disableThinking);
  document.getElementById('cfg-enable-cloud-planner').checked = Boolean(m.enableCloudPlanner);
  document.getElementById('cfg-enable-vision').checked = Boolean(m.enableVision);

  const keyPill = document.getElementById('model-apikey-pill');
  keyPill.textContent = m.apiKeyConfigured ? 'API Key: 已配置 (***)' : 'API Key: 未设置';
  keyPill.className = m.apiKeyConfigured ? 'pill pill-ok' : 'pill pill-warn';

  document.getElementById('cfg-mem-batch').value = mem.extractBatchSize ?? 5;
  document.getElementById('cfg-mem-dedup').value = mem.dedupSimilarityThreshold ?? 0.88;
  document.getElementById('cfg-max-taboos').value = mem.maxTaboosInPrompt ?? 2;
  document.getElementById('cfg-max-grp-lessons').value = mem.maxGroupAirLessons ?? 4;
  document.getElementById('cfg-max-priv-lessons').value = mem.maxPrivateAirLessons ?? 2;
  document.getElementById('cfg-hotwin-enabled').checked = mem.timelineHotWindowEnabled !== false;
  document.getElementById('cfg-hotwin-nodes').value = mem.timelineHotWindowMaxNodes ?? 3000;
  document.getElementById('cfg-hotwin-hours').value = mem.timelineHotWindowMinHours ?? 72;
  const useM2vEl = document.getElementById('cfg-use-m2v');
  if (useM2vEl) useM2vEl.checked = mem.useModel2VecEmbeddings !== false;

  // OneBot
  document.getElementById('cfg-bot-qq').value = ob.botQqId || '';
  document.getElementById('cfg-owner-qq').value = ob.ownerQqId || '';
  document.getElementById('cfg-default-char').value = ob.defaultCharacterId || '';
  document.getElementById('cfg-bot-aliases').value = (ob.botAliases || []).join(', ');
  document.getElementById('cfg-allowed-groups').value = (ob.allowedGroupIds || []).join(', ');
  document.getElementById('cfg-allowed-private').value = (ob.allowedPrivateUserIds || []).join(', ');
  document.getElementById('cfg-ignored-users').value = (ob.ignoredUserIds || []).join(', ');
  document.getElementById('cfg-ignored-bots').value = (ob.ignoredBotQqIds || []).join(', ');
  document.getElementById('cfg-debounce-ms').value = ob.debounceWindowMs ?? 2500;
  document.getElementById('cfg-max-bubbles').value = ob.maxOutboundBubbles ?? 2;
  document.getElementById('cfg-sleep-hour').value = ob.dailySleepReviewHour ?? 4;
  const sleepBudgetEl = document.getElementById('cfg-nightly-sleep-budget');
  if (sleepBudgetEl) sleepBudgetEl.value = ob.nightlySleepTokenBudget ?? 30000;
  document.getElementById('cfg-shadow-mode').checked = Boolean(ob.shadowReadOnlyMode);
  document.getElementById('cfg-strip-brackets').checked = Boolean(ob.stripOutboundBrackets);
  document.getElementById('cfg-enable-poke').checked = ob.enablePokeReaction !== false;
  document.getElementById('cfg-burst-win').value = ob.groupBurstWindowSeconds ?? 60;
  document.getElementById('cfg-burst-max').value = ob.groupBurstMaxReplies ?? 2;
  document.getElementById('cfg-unmentioned-cool').value = ob.groupUnmentionedCooldownSeconds ?? 120;
  document.getElementById('cfg-unmentioned-unread').value = ob.groupUnmentionedMinUnread ?? 6;
  document.getElementById('cfg-followup-win').value = ob.groupFollowUpWindowSeconds ?? 0;
  document.getElementById('cfg-air-threshold').value = ob.groupAirSpeakThreshold ?? 0.5;

  // Companion & Proactive
  document.getElementById('cfg-auto-circadian').checked = Boolean(comp.useAutonomousCircadian);
  document.getElementById('cfg-body-fusion').checked = Boolean(comp.bodyFusionEnabled);
  document.getElementById('cfg-lifestyle-fusion').checked = Boolean(comp.lifestyleFusionEnabled);
  document.getElementById('cfg-absence-prompt').checked = Boolean(comp.enableAbsencePrompt);
  const elLifeEn = document.getElementById('cfg-life-enabled');
  if (elLifeEn) elLifeEn.checked = comp.lifeEngineEnabled !== false;
  const elLifePriv = document.getElementById('cfg-life-private');
  if (elLifePriv) elLifePriv.checked = comp.lifePrivateInjectionEnabled !== false;
  const elLifeGrp = document.getElementById('cfg-life-group-asked');
  if (elLifeGrp) elLifeGrp.checked = comp.lifeGroupOnlyWhenAsked !== false;
  const elGlucTh = document.getElementById('cfg-low-glucose-th');
  if (elGlucTh) elGlucTh.value = comp.lowGlucoseThreshold ?? 3.85;
  const elGlucMax = document.getElementById('cfg-low-glucose-max');
  if (elGlucMax) elGlucMax.value = comp.maxDailyLowGlucoseTriggers ?? 2;
  document.getElementById('cfg-sleep-start').value = comp.sleepStartHour ?? 23;
  document.getElementById('cfg-sleep-end').value = comp.sleepEndHour ?? 7;
  document.getElementById('cfg-absence-hours').value = comp.absenceThresholdHours ?? 18;
  document.getElementById('cfg-repeat-sec').value = comp.repeatWindowSeconds ?? 7200;
  document.getElementById('cfg-max-delta').value = comp.maxSingleDelta ?? 15;
  document.getElementById('cfg-snap-ttl').value = comp.snapshotTtlSeconds ?? 900;

  document.getElementById('cfg-pro-enabled').checked = Boolean(pro.enabled);
  document.getElementById('cfg-pro-lifeslice').checked = Boolean(pro.enableLifeSliceFallback);
  document.getElementById('cfg-pro-start').value = pro.awakeStartHour ?? 8;
  document.getElementById('cfg-pro-end').value = pro.awakeEndHour ?? 22;
  document.getElementById('cfg-pro-silence').value = pro.minSilenceHours ?? 4;
  document.getElementById('cfg-pro-cooldown').value = pro.cooldownHours ?? 8;
  document.getElementById('cfg-pro-daily').value = pro.dailyLimit ?? 1;
  document.getElementById('cfg-pro-lingering').value = pro.lingeringThreshold ?? 42;
  document.getElementById('cfg-pro-absence').value = pro.absenceProactiveHours ?? 24;
  document.getElementById('cfg-pro-promise-cool').value = pro.promiseCooldownHours ?? 24;
  document.getElementById('cfg-pro-promise-age').value = pro.promiseMinAgeHours ?? 12;
  document.getElementById('cfg-pro-utility').value = pro.utilityThreshold ?? 0.5;
  document.getElementById('cfg-pro-intent-ttl').value = pro.intentTtlSeconds ?? 3600;
}

function collectRuntimeConfig() {
  const cur = state.config || {};
  return {
    model: {
      ...(cur.model || {}),
      actorModel: document.getElementById('cfg-actor-model').value.trim(),
      preCortexModel: document.getElementById('cfg-precortex-model').value.trim(),
      plannerModel: document.getElementById('cfg-planner-model').value.trim(),
      defaultMaxTokens: Number(document.getElementById('cfg-max-tokens').value),
      defaultTemperature: Number(document.getElementById('cfg-temperature').value),
      plannerMaxWindowSize: Number(document.getElementById('cfg-planner-win').value),
      plannerTemperature: Number(document.getElementById('cfg-planner-temp').value),
      companionHistoryWindow: Number(document.getElementById('cfg-history-win').value),
      companionMaxRetainedEpochs: Number(document.getElementById('cfg-max-epochs').value),
      recentImageWindowSeconds: Number(document.getElementById('cfg-recent-img-sec').value),
      disableThinking: document.getElementById('cfg-disable-thinking').checked,
      enableCloudPlanner: document.getElementById('cfg-enable-cloud-planner').checked,
      enableVision: document.getElementById('cfg-enable-vision').checked
    },
    oneBot: {
      ...(cur.oneBot || {}),
      botQqId: document.getElementById('cfg-bot-qq').value.trim(),
      ownerQqId: document.getElementById('cfg-owner-qq').value.trim(),
      defaultCharacterId: document.getElementById('cfg-default-char').value.trim(),
      botAliases: splitCsv(document.getElementById('cfg-bot-aliases').value),
      allowedGroupIds: splitCsv(document.getElementById('cfg-allowed-groups').value),
      allowedPrivateUserIds: splitCsv(document.getElementById('cfg-allowed-private').value),
      ignoredUserIds: splitCsv(document.getElementById('cfg-ignored-users').value),
      ignoredBotQqIds: splitCsv(document.getElementById('cfg-ignored-bots').value),
      debounceWindowMs: Number(document.getElementById('cfg-debounce-ms').value),
      maxOutboundBubbles: Number(document.getElementById('cfg-max-bubbles').value),
      dailySleepReviewHour: Number(document.getElementById('cfg-sleep-hour').value),
      nightlySleepTokenBudget: Number(document.getElementById('cfg-nightly-sleep-budget')?.value || 30000),
      shadowReadOnlyMode: document.getElementById('cfg-shadow-mode').checked,
      stripOutboundBrackets: document.getElementById('cfg-strip-brackets').checked,
      enablePokeReaction: document.getElementById('cfg-enable-poke').checked,
      groupBurstWindowSeconds: Number(document.getElementById('cfg-burst-win').value),
      groupBurstMaxReplies: Number(document.getElementById('cfg-burst-max').value),
      groupUnmentionedCooldownSeconds: Number(document.getElementById('cfg-unmentioned-cool').value),
      groupUnmentionedMinUnread: Number(document.getElementById('cfg-unmentioned-unread').value),
      groupFollowUpWindowSeconds: Number(document.getElementById('cfg-followup-win').value),
      groupAirSpeakThreshold: Number(document.getElementById('cfg-air-threshold').value)
    },
    companion: {
      ...(cur.companion || {}),
      useAutonomousCircadian: document.getElementById('cfg-auto-circadian').checked,
      bodyFusionEnabled: document.getElementById('cfg-body-fusion').checked,
      lifestyleFusionEnabled: document.getElementById('cfg-lifestyle-fusion').checked,
      enableAbsencePrompt: document.getElementById('cfg-absence-prompt').checked,
      lifeEngineEnabled: document.getElementById('cfg-life-enabled')?.checked !== false,
      lifePrivateInjectionEnabled: document.getElementById('cfg-life-private')?.checked !== false,
      lifeGroupOnlyWhenAsked: document.getElementById('cfg-life-group-asked')?.checked !== false,
      lowGlucoseThreshold: Number(document.getElementById('cfg-low-glucose-th')?.value || 3.85),
      maxDailyLowGlucoseTriggers: Number(document.getElementById('cfg-low-glucose-max')?.value || 2),
      sleepStartHour: Number(document.getElementById('cfg-sleep-start').value),
      sleepEndHour: Number(document.getElementById('cfg-sleep-end').value),
      absenceThresholdHours: Number(document.getElementById('cfg-absence-hours').value),
      repeatWindowSeconds: Number(document.getElementById('cfg-repeat-sec').value),
      maxSingleDelta: Number(document.getElementById('cfg-max-delta').value),
      snapshotTtlSeconds: Number(document.getElementById('cfg-snap-ttl').value)
    },
    proactive: {
      ...(cur.proactive || {}),
      enabled: document.getElementById('cfg-pro-enabled').checked,
      enableLifeSliceFallback: document.getElementById('cfg-pro-lifeslice').checked,
      awakeStartHour: Number(document.getElementById('cfg-pro-start').value),
      awakeEndHour: Number(document.getElementById('cfg-pro-end').value),
      minSilenceHours: Number(document.getElementById('cfg-pro-silence').value),
      cooldownHours: Number(document.getElementById('cfg-pro-cooldown').value),
      dailyLimit: Number(document.getElementById('cfg-pro-daily').value),
      lingeringThreshold: Number(document.getElementById('cfg-pro-lingering').value),
      absenceProactiveHours: Number(document.getElementById('cfg-pro-absence').value),
      promiseCooldownHours: Number(document.getElementById('cfg-pro-promise-cool').value),
      promiseMinAgeHours: Number(document.getElementById('cfg-pro-promise-age').value),
      utilityThreshold: Number(document.getElementById('cfg-pro-utility').value),
      intentTtlSeconds: Number(document.getElementById('cfg-pro-intent-ttl').value)
    },
    memory: {
      ...(cur.memory || {}),
      extractBatchSize: Number(document.getElementById('cfg-mem-batch').value),
      dedupSimilarityThreshold: Number(document.getElementById('cfg-mem-dedup').value),
      maxTaboosInPrompt: Number(document.getElementById('cfg-max-taboos').value),
      maxGroupAirLessons: Number(document.getElementById('cfg-max-grp-lessons').value),
      maxPrivateAirLessons: Number(document.getElementById('cfg-max-priv-lessons').value),
      timelineHotWindowEnabled: document.getElementById('cfg-hotwin-enabled').checked,
      timelineHotWindowMaxNodes: Number(document.getElementById('cfg-hotwin-nodes').value),
      timelineHotWindowMinHours: Number(document.getElementById('cfg-hotwin-hours').value),
      useModel2VecEmbeddings: document.getElementById('cfg-use-m2v')?.checked !== false
    }
  };
}

async function saveRuntimeConfig(ev) {
  ev?.preventDefault();
  try {
    const payload = collectRuntimeConfig();
    const res = await api('/api/admin/config', {
      method: 'PUT',
      body: JSON.stringify(payload)
    });
    state.config = res.config;
    populateConfigForms(res.config);
    showToast('配置已热更新并持久化到 SQLite。', true);
    await loadOverviewAndConfig();
  } catch (err) {
    showToast(`保存失败：${err.message}`, false);
  }
}

/* -------------------- 4. Companion 6D Inspector -------------------- */
async function loadCompanionInspector() {
  const sid = document.getElementById('comp-session-select')?.value || state.selectedCompSessionId;
  if (!sid) {
    document.getElementById('comp-dim-bars').innerHTML = '<div class="muted">暂无持久化会话可检查。</div>';
    document.getElementById('comp-physio-box').textContent = '暂无会话数据。';
    document.getElementById('comp-cue-private').textContent = '—';
    document.getElementById('comp-cue-group').textContent = '—';
    return;
  }
  state.selectedCompSessionId = sid;

  try {
    const d = await api(`/api/admin/companion/${sid}`);
    const proj = d.projectedState || {};
    const base = d.profile?.baselines || {};
    const floors = d.profile?.floors || {};

    document.getElementById('comp-dim-bars').innerHTML = Object.keys(DIM_LABELS).map(k => {
      const v = Number(proj[k] ?? 50);
      const b = Number(base[k] ?? 50);
      const f = Number(floors[k] ?? 0);
      return `
        <div class="dim-bar-card">
          <div class="dim-bar-top">
            <span>${esc(DIM_LABELS[k])}</span>
            <span class="mono">${v.toFixed(1)}</span>
          </div>
          <div class="progress-track"><div class="progress-fill" style="width:${Math.min(100, Math.max(0, v))}%"></div></div>
          <div class="muted" style="margin-top:4px;">基线 ${b.toFixed(0)} · 下限 ${f.toFixed(0)}</div>
        </div>
      `;
    }).join('');

    for (const k of Object.keys(DIM_LABELS)) {
      const inp = document.getElementById(`cal-${k}`);
      if (inp) inp.value = Number(proj[k] ?? 50).toFixed(1);
    }

    const p = d.physiology || {};
    const ts = d.timestamps || {};
    const pro = d.proactive || {};
    document.getElementById('comp-physio-box').textContent = [
      `时间: ${d.beijingClock}`,
      `激活标记: ${(p.activeFlags || []).join(', ') || '无 (Quiet Baseline)'}`,
      `腺苷 Adenosine: ${p.adenosine} (有效 rAd: ${p.effectiveAdenosine})`,
      `褪黑素 Melatonin: ${p.melatonin} | 咖啡因: ${p.caffeineMg} mg | CAR: ${p.carBoost}`,
      `最近用户消息: ${fmtTs(ts.lastUserMsgTs)} | 最近回复: ${fmtTs(ts.lastBotSendTs)}`,
      `清醒缺席时长: ${ts.activeAbsenceHours} h | 最近事件: ${ts.lastEventName || '无'}`,
      `主动搭话今日用量: ${pro.dailyUsed} / ${pro.dailyLimit} | 上次原因: ${pro.queue?.lastReason || '无'}`
    ].join('\n');

    document.getElementById('comp-cue-private').textContent = d.renderedPrivateCue || '""（静默基线，0 Token）';
    document.getElementById('comp-cue-group').textContent = d.renderedGroupCue || '""（静默基线，0 Token）';
    await loadLifeCard(d.characterId || 'chihiro');
  } catch (err) {
    showToast(`读取 6D 状态失败：${err.message}`, false);
  }
}

async function loadLifeCard(characterId = 'chihiro') {
  try {
    const cid = characterId || state.config?.oneBot?.defaultCharacterId || 'chihiro';
    const d = await api(`/api/admin/life/${encodeURIComponent(cid)}`);
    state.lifeData = d;
    const snap = d.snapshot || {};
    const ph = d.physiology || {};
    const tr = snap.activeTransit;

    const pill = document.getElementById('life-place-pill');
    if (pill) {
      pill.textContent = tr
        ? `在路上 (${tr.mode} ${tr.totalMinutes}m → ${tr.destinationPlaceId})`
        : `${snap.currentPlaceName || '住处'} · ${snap.activityKind || ''}`;
    }

    const box = document.getElementById('life-status-box');
    if (box) {
      box.textContent = [
        `时间: ${d.beijingClock} | 地点: ${snap.currentPlaceName} (${snap.currentPlaceId})`,
        `此刻在做什么: ${snap.activityText}`,
        tr ? `移动中: ${tr.originPlaceId} → ${tr.destinationPlaceId} (${tr.mode}, 约 ${tr.totalMinutes} 分钟)` : `移动状态: 驻留中（路线图 ${d.catalogSummary?.placesCount || 0} 地点 / ${d.catalogSummary?.routesCount || 0} 路线）`,
        `私聊尾注 (≤35字): ${d.renderedPrivateTailCue || '（未启用）'}`,
        `群聊被问行踪尾注: ${d.renderedGroupAskedTailCue || '（冷却或关闭）'}`,
        `自主生理: 血糖 ${ph.glucose ?? '—'} mmol/L (低血糖今日 ${ph.lowGlucoseTodayCount}/${ph.maxDailyLowGlucoseTriggers}) | 咖啡因 ${ph.caffeineMg} mg | 晚睡偏移 ${ph.circShiftHours} h${ph.morningGroggy ? ' [晨倦]' : ''}`
      ].join('\n');
    }

    const placeSel = document.getElementById('life-edit-place');
    if (placeSel && Array.isArray(d.places)) {
      placeSel.innerHTML = d.places.map(p =>
        `<option value="${esc(p.id)}"${p.id === snap.currentPlaceId ? ' selected' : ''}>${esc(p.name)} (${p.outdoor ? '户外' : '室内'})</option>`
      ).join('');
    }
    const kindSel = document.getElementById('life-edit-kind');
    if (kindSel && snap.activityKind) kindSel.value = snap.activityKind;
    const actInp = document.getElementById('life-edit-activity');
    if (actInp) actInp.value = snap.activityText || '';

    const books = snap.books || [];
    const bookSel = document.getElementById('life-edit-book');
    if (bookSel) {
      bookSel.innerHTML = `<option value="">（不改动书目）</option>` + books.map(b =>
        `<option value="${esc(b.bookId)}"${b.bookId === snap.activeBookId ? ' selected' : ''}>《${esc(b.title)}》(${b.currentChapter}/${b.chapterCount} · ${esc(b.status)})</option>`
      ).join('');
      const activeBook = books.find(b => b.bookId === snap.activeBookId);
      const chapInp = document.getElementById('life-edit-chapter');
      if (chapInp) chapInp.value = activeBook ? activeBook.currentChapter : '';
    }

    const bWrap = document.getElementById('life-books-table');
    if (bWrap) {
      bWrap.innerHTML = books.length === 0 ? '<div class="muted">无书目。</div>' : `
        <table class="data-table"><thead><tr><th>书目</th><th>进度</th><th>状态</th></tr></thead><tbody>
          ${books.map(b => `<tr><td>《${esc(b.title)}》<span class="muted"> ${esc(b.author)}</span></td><td class="mono">${b.currentChapter} / ${b.chapterCount}</td><td><span class="pill ${b.status === '在读' ? 'pill-accent' : (b.status === '已读完' ? 'pill-ok' : '')}">${esc(b.status)}</span></td></tr>`).join('')}
        </tbody></table>
      `;
    }

    const sched = snap.todaySchedule || [];
    const sWrap = document.getElementById('life-schedule-table');
    if (sWrap) {
      sWrap.innerHTML = sched.length === 0 ? '<div class="muted">无日程。</div>' : `
        <table class="data-table"><thead><tr><th>时段</th><th>地点</th><th>安排</th></tr></thead><tbody>
          ${sched.map(s => `<tr><td class="mono" style="white-space:nowrap;">${esc(s.timeRange)}</td><td>${esc(s.placeName)}</td><td>${esc(s.activityText)}</td></tr>`).join('')}
        </tbody></table>
      `;
    }
  } catch (err) {
    console.warn('Load life card failed:', err);
  }
}

/* -------------------- 5. .cepack & Worldbook -------------------- */
async function loadCepackDetail() {
  const cid = document.getElementById('cepack-char-select')?.value;
  if (!cid) return;
  try {
    const pkg = await api(`/api/admin/cepack/${encodeURIComponent(cid)}`);
    state.cepack = pkg;
    document.getElementById('cepack-name').value = pkg.name || '';
    document.getElementById('cepack-tier0a').value = pkg.tier0aWorldBytes || '';
    document.getElementById('cepack-tier0b').value = pkg.tier0bActorBytes || '';
    renderLoreTable();
    renderCepackDynamics(pkg);
    renderRegexAndRoutines(pkg);
  } catch (err) {
    showToast(`读取角色包失败：${err.message}`, false);
  }
}

function renderLoreTable() {
  const pkg = state.cepack;
  if (!pkg) return;
  const q = (document.getElementById('lore-search')?.value || '').trim().toLowerCase();
  const scopeFilter = document.getElementById('lore-scope-filter')?.value || 'all';
  const items = (pkg.loreEntries || []).filter(e => {
    if (scopeFilter !== 'all' && (e.scope || 'both') !== scopeFilter) return false;
    if (!q) return true;
    return (e.entryId || '').toLowerCase().includes(q)
      || (e.content || '').toLowerCase().includes(q)
      || (e.keys || []).some(k => k.toLowerCase().includes(q));
  });

  document.getElementById('lore-count-label').textContent = `${items.length} / ${(pkg.loreEntries || []).length} 条`;
  const wrap = document.getElementById('cepack-lore-table');
  if (items.length === 0) {
    wrap.innerHTML = '<div class="muted">没有匹配的世界书条目。</div>';
    return;
  }

  wrap.innerHTML = `
    <table class="data-table">
      <thead><tr><th>ID</th><th>范围</th><th>关键词</th><th>内容</th><th>操作</th></tr></thead>
      <tbody>
        ${items.map(e => `
          <tr>
            <td class="mono">${esc(e.entryId)}${e.constant ? ' <span class="pill pill-accent">常驻</span>' : ''}</td>
            <td><span class="pill">${esc(e.scope || 'both')}</span></td>
            <td>${(e.keys || []).map(k => `<span class="pill">${esc(k)}</span>`).join(' ') || '<span class="muted">—</span>'}</td>
            <td style="max-width:460px;">${esc(e.content)}</td>
            <td style="white-space:nowrap;">
              <button type="button" class="btn btn-sm" data-lore-edit="${esc(e.entryId)}">编辑</button>
              <button type="button" class="btn btn-sm btn-danger" data-lore-del="${esc(e.entryId)}">删除</button>
            </td>
          </tr>
        `).join('')}
      </tbody>
    </table>
  `;

  wrap.querySelectorAll('[data-lore-edit]').forEach(btn => {
    btn.addEventListener('click', () => {
      const entry = (state.cepack?.loreEntries || []).find(x => x.entryId === btn.dataset.loreEdit);
      if (entry) openLoreDialog(entry);
    });
  });
  wrap.querySelectorAll('[data-lore-del]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const id = btn.dataset.loreDel;
      if (!confirm(`确认删除世界书条目 ${id}？`)) return;
      try {
        await api(`/api/admin/cepack/${encodeURIComponent(state.cepack.characterId)}/lore/${encodeURIComponent(id)}`, { method: 'DELETE' });
        showToast(`已删除条目 ${id} 并持久化 .cepack。`, true);
        await loadCepackDetail();
      } catch (err) {
        showToast(`删除失败：${err.message}`, false);
      }
    });
  });
}

function openLoreDialog(entry = null) {
  document.getElementById('lore-dialog-title').textContent = entry ? `编辑世界书条目：${entry.entryId}` : '新增世界书条目';
  const idInput = document.getElementById('dl-entry-id');
  idInput.value = entry?.entryId || '';
  idInput.readOnly = Boolean(entry);
  document.getElementById('dl-scope').value = entry?.scope || 'both';
  document.getElementById('dl-keys').value = (entry?.keys || []).join(', ');
  document.getElementById('dl-order').value = entry?.insertionOrder ?? 50;
  document.getElementById('dl-constant').checked = Boolean(entry?.constant);
  document.getElementById('dl-use-regex').checked = Boolean(entry?.useRegex);
  document.getElementById('dl-content').value = entry?.content || '';
  document.getElementById('dialog-lore').showModal();
}

function renderCepackDynamics(pkg) {
  const dyn = pkg.dynamics || {};
  const baselines = dyn.baselines || {};
  const halfLivesSec = dyn.halfLivesSeconds || {};
  const floors = dyn.floors || {};
  const wrap = document.getElementById('cepack-dynamics-table');
  if (!wrap) return;
  wrap.innerHTML = `
    <table class="data-table">
      <thead><tr><th>维度</th><th>基线 Baseline (0–100)</th><th>半衰期（小时）</th><th>下限 Floor (0–100)</th></tr></thead>
      <tbody>
        ${Object.keys(DIM_LABELS).map(k => {
          const b = Number(baselines[k] ?? 50);
          const hlH = Number((Number(halfLivesSec[k] ?? 3600) / 3600).toFixed(2));
          const f = Number(floors[k] ?? 0);
          return `
            <tr>
              <td><strong>${esc(DIM_LABELS[k])}</strong></td>
              <td><input type="number" id="dyn-base-${k}" value="${b}" min="0" max="100" step="0.5" style="max-width:120px;" /></td>
              <td><input type="number" id="dyn-hl-${k}" value="${hlH}" min="0.05" max="8760" step="0.5" style="max-width:120px;" /></td>
              <td><input type="number" id="dyn-floor-${k}" value="${f}" min="0" max="100" step="0.5" style="max-width:120px;" /></td>
            </tr>
          `;
        }).join('')}
      </tbody>
    </table>
  `;
}

function renderRegexAndRoutines(pkg) {
  const rx = pkg.regexScripts || [];
  document.getElementById('cepack-regex-table').innerHTML = rx.length === 0
    ? '<div class="muted">无语音锚点规则。</div>'
    : `<table class="data-table"><thead><tr><th>ID</th><th>正则</th><th>说明</th></tr></thead><tbody>${rx.map(r => `
        <tr><td class="mono">${esc(r.scriptId)}</td><td class="mono">${esc(r.pattern)}</td><td>${esc(r.warning || '')}</td></tr>
      `).join('')}</tbody></table>`;

  renderRoutinesEditor(pkg.routineAffordances || []);
}

function renderRoutinesEditor(routines) {
  const wrap = document.getElementById('cepack-routines-table');
  if (!wrap) return;
  const rows = Array.isArray(routines) ? routines : [];
  wrap.innerHTML = rows.length === 0
    ? '<div class="muted">无日常生活切片，点击右上角「+ 新增切片」添加。</div>'
    : `<table class="data-table"><thead><tr><th>时段</th><th>切片内容（≤35字、无数字）</th><th>操作</th></tr></thead><tbody id="cepack-routines-tbody">${rows.map((r, idx) => `
        <tr data-rt-idx="${idx}" data-rt-id="${esc(r.sliceId || '')}">
          <td style="white-space:nowrap;">
            <select class="rt-bucket" style="width:auto;">
              <option value="morning"${r.timeBucket === 'morning' ? ' selected' : ''}>morning</option>
              <option value="afternoon"${r.timeBucket === 'afternoon' ? ' selected' : ''}>afternoon</option>
              <option value="evening"${r.timeBucket === 'evening' ? ' selected' : ''}>evening</option>
              <option value="late_night"${r.timeBucket === 'late_night' ? ' selected' : ''}>late_night</option>
            </select>
            <input type="hidden" class="rt-daykind" value="${esc(r.dayKind || 'any')}" />
          </td>
          <td><input type="text" class="rt-text" value="${esc(r.residueText || '')}" maxlength="35" /></td>
          <td><button type="button" class="btn btn-sm btn-danger rt-del">删</button></td>
        </tr>
      `).join('')}</tbody></table>`;

  wrap.querySelectorAll('.rt-del').forEach(btn => {
    btn.addEventListener('click', () => {
      const tr = btn.closest('tr');
      if (tr) tr.remove();
    });
  });
}

function collectRoutinesFromEditor() {
  const rows = Array.from(document.querySelectorAll('#cepack-routines-tbody tr'));
  return rows.map((tr, i) => {
    const timeBucket = tr.querySelector('.rt-bucket')?.value || 'morning';
    const dayKind = tr.querySelector('.rt-daykind')?.value || 'any';
    const residueText = (tr.querySelector('.rt-text')?.value || '').trim();
    const sliceId = tr.dataset.rtId || `rt_${timeBucket}_${i + 1}`;
    return { sliceId, dayKind, timeBucket, residueText };
  }).filter(r => r.residueText.length > 0);
}

/* -------------------- 6. Ledger & Memories -------------------- */
async function loadLedgerAndMemories() {
  const sid = document.getElementById('lm-session-select')?.value || state.selectedLmSessionId;
  if (!sid) {
    document.getElementById('ledger-table').innerHTML = '<div class="muted">暂无持久化会话。</div>';
    document.getElementById('memories-table').innerHTML = '<div class="muted">暂无持久化会话。</div>';
    return;
  }
  state.selectedLmSessionId = sid;

  const isLedger = state.activeLmView === 'ledger';
  const isGlobal = state.activeLmView === 'global';
  document.getElementById('lm-view-ledger').classList.toggle('hidden', !isLedger);
  document.getElementById('lm-view-memories').classList.toggle('hidden', isLedger || isGlobal);
  document.getElementById('lm-view-global')?.classList.toggle('hidden', !isGlobal);

  if (isGlobal) {
    try {
      const data = await api('/api/admin/global-memory');
      renderGlobalMemoryView(data);
    } catch (err) {
      showToast(`读取全局共享层失败：${err.message}`, false);
    }
    return;
  }

  if (isLedger) {
    const kind = document.getElementById('ledger-kind-filter')?.value || '';
    const qs = kind ? `?kind=${encodeURIComponent(kind)}` : '';
    try {
      const data = await api(`/api/admin/ledger/${sid}${qs}`);
      renderLedgerTable(data.items || []);
    } catch (err) {
      showToast(`读取账本失败：${err.message}`, false);
    }
  } else {
    const q = (document.getElementById('mem-search-input')?.value || '').trim();
    const qs = q ? `?q=${encodeURIComponent(q)}` : '';
    try {
      const data = await api(`/api/admin/memories/${sid}${qs}`);
      state.memoriesData = data;
      renderMemoriesTable(data);
    } catch (err) {
      showToast(`读取记忆失败：${err.message}`, false);
    }
  }
}

function renderLedgerTable(items) {
  document.getElementById('ledger-count-label').textContent = `${items.length} 条`;
  const wrap = document.getElementById('ledger-table');
  if (items.length === 0) {
    wrap.innerHTML = '<div class="muted">当前会话暂无账本条目。</div>';
    return;
  }

  wrap.innerHTML = `
    <table class="data-table">
      <thead><tr><th>类型 / 作用域</th><th>状态 / 审批</th><th>内容</th><th>操作</th></tr></thead>
      <tbody>
        ${items.map(it => {
          const appPill = it.approval === 'Approved' || it.approval === 'AutoLowRisk'
            ? 'pill-ok' : (it.approval === 'PendingApproval' ? 'pill-warn' : 'pill-danger');
          const canApprove = (it.entryKind === 'taboo' || it.entryKind === 'air_lesson') && it.approval === 'PendingApproval';
          return `
            <tr>
              <td><span class="pill pill-accent">${esc(it.entryKind)}</span> <span class="pill">${esc(it.scope)}</span></td>
              <td><span class="pill ${appPill}">${esc(it.status)} / ${esc(it.approval)}</span></td>
              <td style="max-width:460px;">${esc(it.content)}</td>
              <td style="white-space:nowrap;">
                ${canApprove ? `<button type="button" class="btn btn-sm btn-ok" data-la="approve" data-lk="${esc(it.logicalKey)}">批准</button>` : ''}
                ${it.entryKind === 'promise' && it.status === 'open' ? `<button type="button" class="btn btn-sm btn-ok" data-la="done" data-lk="${esc(it.logicalKey)}">完成</button>` : ''}
                <button type="button" class="btn btn-sm btn-danger" data-la="revoke" data-lk="${esc(it.logicalKey)}">撤回</button>
              </td>
            </tr>
          `;
        }).join('')}
      </tbody>
    </table>
  `;

  wrap.querySelectorAll('[data-la]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const sid = state.selectedLmSessionId;
      const lk = btn.dataset.lk;
      const action = btn.dataset.la;
      try {
        await api(`/api/admin/ledger/${sid}/${encodeURIComponent(lk)}/action`, {
          method: 'POST',
          body: JSON.stringify({ action })
        });
        showToast(`账本操作 (${action}) 已生效。`, true);
        await loadLedgerAndMemories();
      } catch (err) {
        showToast(`操作失败：${err.message}`, false);
      }
    });
  });
}

function renderMemoriesTable(data) {
  const c = data.counts || {};
  document.getElementById('mem-counts-label').textContent =
    `Facts: ${c.facts || 0} · Episodes: ${c.episodes || 0} · Totems: ${c.totems || 0} · Scripts: ${c.scripts || 0}`;
  const wrap = document.getElementById('memories-table');

  if (state.activeLmView === 'facts') {
    const rows = data.facts || [];
    wrap.innerHTML = rows.length === 0 ? '<div class="muted">暂无事实记忆。</div>' : `
      <table class="data-table">
        <thead><tr><th>节点</th><th>事实内容</th><th>实体</th><th>置信度</th><th>操作</th></tr></thead>
        <tbody>${rows.map(f => `
          <tr>
            <td class="mono">#${f.bornNodeId}</td>
            <td>${esc(f.factText)}${f.isWhitelisted ? ' <span class="pill pill-ok">群聊白名单</span>' : ''}</td>
            <td>${(f.entities || []).map(e => `<span class="pill">${esc(e)}</span>`).join(' ')}</td>
            <td>${f.confidence}</td>
            <td style="white-space:nowrap;">
              <button type="button" class="btn btn-sm ${f.isWhitelisted ? 'btn-ok' : ''}" data-wl-toggle="${esc(f.logicalKey)}" data-wl-active="${f.isWhitelisted ? '1' : '0'}">${f.isWhitelisted ? '移出群聊白名单' : '公开到群聊白名单'}</button>
              <button type="button" class="btn btn-sm btn-danger" data-retire="${esc(f.logicalKey)}">清理</button>
            </td>
          </tr>
        `).join('')}</tbody>
      </table>
    `;
  } else if (state.activeLmView === 'episodes') {
    const rows = data.episodes || [];
    wrap.innerHTML = rows.length === 0 ? '<div class="muted">暂无情景记忆。</div>' : `
      <table class="data-table">
        <thead><tr><th>节点</th><th>片段摘要</th><th>原话</th><th>效价 / 唤醒</th><th>操作</th></tr></thead>
        <tbody>${rows.map(e => `
          <tr>
            <td class="mono">#${e.bornNodeId}</td>
            <td>${esc(e.evidence)}</td>
            <td class="muted">${esc(e.quote || '—')}</td>
            <td class="mono">${e.valence} / ${e.arousal}</td>
            <td><button type="button" class="btn btn-sm btn-danger" data-retire="${esc(e.logicalKey)}">清理</button></td>
          </tr>
        `).join('')}</tbody>
      </table>
    `;
  } else {
    const totems = data.totems || [];
    const scripts = data.scripts || [];
    wrap.innerHTML = `
      <h4 style="margin:4px 0 8px;">信物 (SharedTotemRow: ${totems.length})</h4>
      ${totems.length === 0 ? '<div class="muted">无信物。</div>' : `
        <table class="data-table"><thead><tr><th>名称</th><th>未说出口的含义</th><th>触发词</th></tr></thead><tbody>
          ${totems.map(t => `<tr><td><strong>${esc(t.label)}</strong></td><td>${esc(t.unspokenMeaning)}</td><td>${(t.triggers || []).map(esc).join(', ')}</td></tr>`).join('')}
        </tbody></table>
      `}
      <div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap;margin:14px 0 8px;">
        <h4 style="margin:0;">If-Then 习惯脚本 (${scripts.length}，待审 ${scripts.filter(s => s.approval === 'PendingApproval').length})</h4>
        <div style="display:flex;gap:8px;flex-wrap:wrap;">
          <button type="button" class="btn btn-sm btn-danger" id="btn-batch-reject-session-scripts">批量驳回本会话待审草稿</button>
          <button type="button" class="btn btn-sm btn-danger" id="btn-batch-reject-all-scripts">一键清理全部会话待审草稿</button>
        </div>
      </div>
      ${scripts.length === 0 ? '<div class="muted">无习惯脚本。</div>' : `
        <table class="data-table"><thead><tr><th>若观察到</th><th>倾向反应</th><th>状态</th><th>操作</th></tr></thead><tbody>
          ${scripts.map(s => `
            <tr>
              <td>${esc(s.ifCue)}</td>
              <td>${esc(s.bias)}</td>
              <td><span class="pill ${s.approval === 'Approved' ? 'pill-ok' : (s.approval === 'PendingApproval' ? 'pill-warn' : 'pill-danger')}">${esc(s.approval)} / ${esc(s.lifecycle)}</span></td>
              <td style="white-space:nowrap;">
                ${s.approval !== 'Approved' ? `<button type="button" class="btn btn-sm btn-ok" data-script-act="approve" data-script-lk="${esc(s.logicalKey)}">批准</button>` : ''}
                ${s.approval === 'PendingApproval' ? `<button type="button" class="btn btn-sm btn-danger" data-script-act="reject" data-script-lk="${esc(s.logicalKey)}">驳回</button>` : `<button type="button" class="btn btn-sm btn-danger" data-script-act="revoke" data-script-lk="${esc(s.logicalKey)}">撤回</button>`}
              </td>
            </tr>
          `).join('')}
        </tbody></table>
      `}
    `;
  }

  wrap.querySelectorAll('[data-wl-toggle]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const lk = btn.dataset.wlToggle;
      const active = btn.dataset.wlActive === '1';
      try {
        if (active) {
          await api(`/api/admin/global-memory/shared-facts/${encodeURIComponent(lk)}`, { method: 'DELETE' });
          showToast('已移出群聊公开白名单。', true);
        } else {
          await api('/api/admin/global-memory/shared-facts', {
            method: 'POST',
            body: JSON.stringify({ logicalKey: lk, sourceSessionId: state.selectedLmSessionId, enabled: true })
          });
          showToast('已加入群聊只读公开白名单。', true);
        }
        await loadLedgerAndMemories();
      } catch (err) {
        showToast(`白名单操作失败：${err.message}`, false);
      }
    });
  });

  wrap.querySelectorAll('[data-script-act]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const lk = btn.dataset.scriptLk;
      const decision = btn.dataset.scriptAct;
      try {
        await api(`/api/admin/memories/${state.selectedLmSessionId}/scripts/${encodeURIComponent(lk)}/decide`, {
          method: 'POST',
          body: JSON.stringify({ decision })
        });
        showToast(`习惯脚本已执行 (${decision})。`, true);
        await loadLedgerAndMemories();
      } catch (err) {
        showToast(`操作失败：${err.message}`, false);
      }
    });
  });

  document.getElementById('btn-batch-reject-session-scripts')?.addEventListener('click', async () => {
    if (!confirm('确认批量驳回当前会话所有待审 If-Then 草稿？')) return;
    try {
      const res = await api(`/api/admin/memories/${state.selectedLmSessionId}/scripts/batch-decide`, {
        method: 'POST',
        body: JSON.stringify({ decision: 'reject', onlyPending: true })
      });
      showToast(`已批量驳回 ${res.processedCount} 条待审草稿。`, true);
      await loadLedgerAndMemories();
    } catch (err) {
      showToast(`批量驳回失败：${err.message}`, false);
    }
  });

  document.getElementById('btn-batch-reject-all-scripts')?.addEventListener('click', async () => {
    if (!confirm('确认一键清理全部会话中所有待审 If-Then 草稿？')) return;
    try {
      const res = await api('/api/admin/memories/scripts/batch-decide-all', {
        method: 'POST',
        body: JSON.stringify({ decision: 'reject', onlyPending: true })
      });
      showToast(`已清理全部会话共 ${res.totalProcessed} 条待审草稿。`, true);
      await loadLedgerAndMemories();
    } catch (err) {
      showToast(`批量清理失败：${err.message}`, false);
    }
  });

  wrap.querySelectorAll('[data-retire]').forEach(btn => {
    btn.addEventListener('click', async () => {
      const lk = btn.dataset.retire;
      if (!confirm('确认从当前时间线清理这条记忆？')) return;
      try {
        await api(`/api/admin/memories/${state.selectedLmSessionId}/${encodeURIComponent(lk)}/retire`, { method: 'POST' });
        showToast('记忆已标记清理。', true);
        await loadLedgerAndMemories();
      } catch (err) {
        showToast(`清理失败：${err.message}`, false);
      }
    });
  });
}

function renderGlobalMemoryView(data) {
  const rules = data.rules || [];
  const facts = data.whitelistedFacts || [];
  const rWrap = document.getElementById('global-rules-table');
  const fWrap = document.getElementById('global-whitelist-table');
  if (rWrap) {
    rWrap.innerHTML = rules.length === 0
      ? '<div class="muted">暂无全局共享守则，可点击「合并各会话重复守则到全局」或手动新增。</div>'
      : `<table class="data-table"><thead><tr><th>类型 / 范围</th><th>状态</th><th>内容</th><th>操作</th></tr></thead><tbody>${rules.map(r => `
          <tr>
            <td><span class="pill pill-accent">${esc(r.entryKind)}</span> <span class="pill">${esc(r.scope)}</span></td>
            <td><span class="pill pill-ok">${esc(r.approval)}</span></td>
            <td>${esc(r.content)}</td>
            <td><button type="button" class="btn btn-sm btn-danger" data-del-grule="${esc(r.ruleKey)}">删除</button></td>
          </tr>
        `).join('')}</tbody></table>`;
    rWrap.querySelectorAll('[data-del-grule]').forEach(btn => {
      btn.addEventListener('click', async () => {
        try {
          await api(`/api/admin/global-memory/rules/${encodeURIComponent(btn.dataset.delGrule)}`, { method: 'DELETE' });
          showToast('已删除全局守则。', true);
          await loadLedgerAndMemories();
        } catch (err) {
          showToast(`删除失败：${err.message}`, false);
        }
      });
    });
  }
  if (fWrap) {
    fWrap.innerHTML = facts.length === 0
      ? '<div class="muted">当前白名单为空（0 条），私聊事实不会泄露到任何群聊。</div>'
      : `<table class="data-table"><thead><tr><th>事实内容</th><th>实体</th><th>操作</th></tr></thead><tbody>${facts.map(f => `
          <tr>
            <td>${esc(f.factText)}</td>
            <td>${(f.entities || []).map(e => `<span class="pill">${esc(e)}</span>`).join(' ')}</td>
            <td><button type="button" class="btn btn-sm btn-danger" data-del-wl="${esc(f.logicalKey)}">移出白名单</button></td>
          </tr>
        `).join('')}</tbody></table>`;
    fWrap.querySelectorAll('[data-del-wl]').forEach(btn => {
      btn.addEventListener('click', async () => {
        try {
          await api(`/api/admin/global-memory/shared-facts/${encodeURIComponent(btn.dataset.delWl)}`, { method: 'DELETE' });
          showToast('已移出群聊白名单。', true);
          await loadLedgerAndMemories();
        } catch (err) {
          showToast(`移出失败：${err.message}`, false);
        }
      });
    });
  }
}

/* -------------------- 7. Audit Logs & Speakers -------------------- */
async function loadAuditLogs() {
  try {
    const data = await api('/api/admin/audit?limit=50');
    const items = data.items || [];
    const wrap = document.getElementById('audit-table');
    wrap.innerHTML = items.length === 0 ? '<div class="muted">暂无审计日志。</div>' : `
      <table class="data-table">
        <thead><tr><th>时间</th><th>频道</th><th>事件</th><th>详情 JSON</th></tr></thead>
        <tbody>${items.map(i => `
          <tr>
            <td style="white-space:nowrap;">${esc(fmtTs(i.wallTs))}</td>
            <td class="mono">${esc(i.channelKey)}</td>
            <td><span class="pill">${esc(i.eventKind)}</span></td>
            <td class="mono" style="max-width:480px;word-break:break-all;">${esc(i.detailJson)}</td>
          </tr>
        `).join('')}</tbody>
      </table>
    `;
  } catch (err) {
    showToast(`读取审计日志失败：${err.message}`, false);
  }
}

async function loadSpeakers() {
  const grp = (document.getElementById('speaker-group-filter')?.value || '').trim();
  const q = (document.getElementById('speaker-q-filter')?.value || '').trim();
  const params = new URLSearchParams();
  if (grp) params.set('groupId', grp);
  if (q) params.set('q', q);
  params.set('limit', '120');

  try {
    const data = await api(`/api/admin/speakers?${params.toString()}`);
    document.getElementById('speakers-total-label').textContent = `共 ${data.totalDistinctSpeakers || 0} 位不重复群友`;
    const items = data.items || [];
    const wrap = document.getElementById('speakers-table');
    const ignoredSet = new Set(state.config?.oneBot?.ignoredUserIds || []);
    wrap.innerHTML = items.length === 0 ? '<div class="muted">未查询到匹配的群友记录。</div>' : `
      <table class="data-table">
        <thead><tr><th>QQ</th><th>群号</th><th>显示昵称</th><th>更新时间</th><th>操作</th></tr></thead>
        <tbody>${items.map(s => {
          const isIgnored = ignoredSet.has(s.qqId);
          return `
          <tr>
            <td class="mono">${esc(s.qqId)}${isIgnored ? ' <span class="pill pill-warn">已忽略</span>' : ''}</td>
            <td class="mono">${esc(s.groupId)}</td>
            <td>${esc(s.displayName)}</td>
            <td class="muted">${esc(fmtTs(s.updatedTs))}</td>
            <td><button type="button" class="btn btn-sm ${isIgnored ? 'btn-danger' : ''}" data-ignore-qq="${esc(s.qqId)}">${isIgnored ? '移出忽略列表' : '+ 加入忽略 Bot 列表'}</button></td>
          </tr>
        `;
        }).join('')}</tbody>
      </table>
    `;

    wrap.querySelectorAll('[data-ignore-qq]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const qq = btn.dataset.ignoreQq;
        const baseCfg = state.config;
        if (!baseCfg) return;
        const curList = [...(baseCfg.oneBot?.ignoredUserIds || [])];
        const exists = curList.includes(qq);
        const nextList = exists ? curList.filter(x => x !== qq) : [...curList, qq];
        try {
          const res = await api('/api/admin/config', {
            method: 'PUT',
            body: JSON.stringify({
              ...baseCfg,
              oneBot: { ...(baseCfg.oneBot || {}), ignoredUserIds: nextList }
            })
          });
          state.config = res.config;
          document.getElementById('cfg-ignored-users').value = (res.config?.oneBot?.ignoredUserIds || []).join(', ');
          showToast(exists ? `已将 ${qq} 移出忽略列表并保存。` : `已将 ${qq} 加入忽略列表并保存。`, true);
          await loadSpeakers();
        } catch (err) {
          showToast(`更新忽略列表失败：${err.message}`, false);
        }
      });
    });
  } catch (err) {
    showToast(`查询名录失败：${err.message}`, false);
  }
}

/* -------------------- Wire Events -------------------- */
function wireEvents() {
  // Tabs + keyboard nav
  const tabs = [...document.querySelectorAll('.nav-tab')];
  tabs.forEach((btn, idx) => {
    btn.addEventListener('click', () => switchPanel(btn.dataset.panel));
    btn.addEventListener('keydown', (e) => {
      if (e.key === 'ArrowDown' || e.key === 'ArrowRight') {
        e.preventDefault();
        const next = tabs[(idx + 1) % tabs.length];
        next.focus();
        switchPanel(next.dataset.panel);
      } else if (e.key === 'ArrowUp' || e.key === 'ArrowLeft') {
        e.preventDefault();
        const prev = tabs[(idx - 1 + tabs.length) % tabs.length];
        prev.focus();
        switchPanel(prev.dataset.panel);
      }
    });
  });

  document.getElementById('btn-refresh-all').addEventListener('click', async () => {
    try {
      await loadOverviewAndConfig();
      if (state.activePanel === 'companion') await loadCompanionInspector();
      if (state.activePanel === 'cepack') await loadCepackDetail();
      if (state.activePanel === 'ledger') await loadLedgerAndMemories();
      if (state.activePanel === 'audit') { await loadAuditLogs(); await loadSpeakers(); }
      showToast('状态已刷新。', true);
    } catch (err) {
      showToast(`刷新失败：${err.message}`, false);
    }
  });

  document.getElementById('btn-usage-24h').addEventListener('click', () => { state.usageWindow = '24h'; renderUsageTable(); });
  document.getElementById('btn-usage-7d').addEventListener('click', () => { state.usageWindow = '7d'; renderUsageTable(); });

  document.getElementById('btn-run-sleep-review').addEventListener('click', async () => {
    if (!confirm('立即对所有已映射会话执行每日 Sleep / 读空气复盘？')) return;
    try {
      const res = await api('/api/admin/diagnostics/sleep-review', { method: 'POST' });
      showToast(`复盘完成：${res.sessionsReviewed} 个会话，审查 ${res.totalLinted} 轮，新提案 ${res.totalProposals} 条。`, true);
      await loadOverviewAndConfig();
    } catch (err) {
      showToast(`复盘失败：${err.message}`, false);
    }
  });

  // Config forms
  document.getElementById('form-model-config').addEventListener('submit', saveRuntimeConfig);
  document.getElementById('form-onebot-config').addEventListener('submit', saveRuntimeConfig);
  document.getElementById('form-companion-config').addEventListener('submit', saveRuntimeConfig);

  document.getElementById('btn-reset-config-model').addEventListener('click', async () => {
    if (!confirm('确认清除 SQLite 持久化的 WebUI 配置并恢复为启动默认值？')) return;
    try {
      const res = await api('/api/admin/config/reset', { method: 'POST' });
      state.config = res.config;
      populateConfigForms(res.config);
      showToast('已恢复启动默认值。', true);
    } catch (err) {
      showToast(`恢复失败：${err.message}`, false);
    }
  });

  // Air-check dry-run
  document.getElementById('btn-run-air-check').addEventListener('click', async () => {
    const out = document.getElementById('dry-air-result');
    out.classList.remove('hidden');
    out.textContent = '正在执行读空气诊断…';
    try {
      const res = await api('/api/admin/diagnostics/air-check', {
        method: 'POST',
        body: JSON.stringify({
          channelKey: document.getElementById('dry-channel').value || null,
          speakerName: document.getElementById('dry-speaker').value.trim() || '测试群友',
          text: document.getElementById('dry-text').value,
          explicitAtBot: document.getElementById('dry-at-bot').checked,
          mentionsOther: document.getElementById('dry-at-other').checked,
          quotesOther: document.getElementById('dry-quote-other').checked
        })
      });
      out.textContent = JSON.stringify(res, null, 2);
    } catch (err) {
      out.textContent = `错误：${err.message}`;
    }
  });

  // Companion panel
  document.getElementById('comp-session-select').addEventListener('change', loadCompanionInspector);
  document.getElementById('btn-comp-refresh').addEventListener('click', loadCompanionInspector);
  document.getElementById('btn-comp-calibrate').addEventListener('click', async () => {
    const sid = state.selectedCompSessionId;
    if (!sid) return;
    try {
      await api(`/api/admin/companion/${sid}/calibrate`, {
        method: 'POST',
        body: JSON.stringify({
          closeness: Number(document.getElementById('cal-closeness').value),
          barrier: Number(document.getElementById('cal-barrier').value),
          warmth: Number(document.getElementById('cal-warmth').value),
          energy: Number(document.getElementById('cal-energy').value),
          lingering: Number(document.getElementById('cal-lingering').value),
          fluster: Number(document.getElementById('cal-fluster').value)
        })
      });
      showToast('6D 稳态校准已生效。', true);
      await loadCompanionInspector();
    } catch (err) {
      showToast(`校准失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-comp-reset-baseline').addEventListener('click', async () => {
    const sid = state.selectedCompSessionId;
    if (!sid || !confirm('确认将该会话 6D 状态重置回角色基线？')) return;
    try {
      await api(`/api/admin/companion/${sid}/calibrate`, {
        method: 'POST',
        body: JSON.stringify({ resetToBaseline: true })
      });
      showToast('已重置回基线。', true);
      await loadCompanionInspector();
    } catch (err) {
      showToast(`重置失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-comp-caffeine').addEventListener('click', async () => {
    const sid = state.selectedCompSessionId;
    if (!sid) return;
    try {
      await api(`/api/admin/companion/${sid}/calibrate`, {
        method: 'POST',
        body: JSON.stringify({ addCaffeineMg: 60 })
      });
      showToast('已注入 60mg 咖啡因生理响应。', true);
      await loadCompanionInspector();
    } catch (err) {
      showToast(`操作失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-comp-heartbeat').addEventListener('click', async () => {
    const sid = state.selectedCompSessionId;
    if (!sid) return;
    try {
      const hb = await api(`/api/companion/heartbeat/${sid}`, {
        method: 'POST',
        body: JSON.stringify({ dispatchImmediately: false })
      });
      showToast(`Heartbeat: ${hb.status}${hb.blockedBy ? ` (${hb.blockedBy})` : ''} · 今日 ${hb.dailyUsed}/${hb.dailyLimit}`, true);
      await loadCompanionInspector();
    } catch (err) {
      showToast(`Heartbeat 失败：${err.message}`, false);
    }
  });

  // Companion Life "此刻" card buttons
  document.getElementById('btn-life-refresh')?.addEventListener('click', () => loadLifeCard(state.lifeData?.characterId || 'chihiro'));
  document.getElementById('btn-life-clear-override')?.addEventListener('click', async () => {
    const cid = state.lifeData?.characterId || 'chihiro';
    try {
      await api(`/api/admin/life/${encodeURIComponent(cid)}/override`, {
        method: 'POST',
        body: JSON.stringify({ clearOverride: true })
      });
      showToast('已恢复自动日程。', true);
      await loadCompanionInspector();
    } catch (err) {
      showToast(`恢复失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-life-apply-override')?.addEventListener('click', async () => {
    const cid = state.lifeData?.characterId || 'chihiro';
    const bookId = document.getElementById('life-edit-book')?.value || null;
    const chapVal = document.getElementById('life-edit-chapter')?.value;
    try {
      await api(`/api/admin/life/${encodeURIComponent(cid)}/override`, {
        method: 'POST',
        body: JSON.stringify({
          placeId: document.getElementById('life-edit-place')?.value || null,
          walkViaRoute: Boolean(document.getElementById('life-edit-walk')?.checked),
          activityKind: document.getElementById('life-edit-kind')?.value || null,
          activityText: document.getElementById('life-edit-activity')?.value.trim() || null,
          bookId,
          bookChapter: bookId && chapVal !== '' ? Number(chapVal) : null,
          durationMinutes: 90
        })
      });
      showToast('已保存「此刻」生活状态手动修改。', true);
      await loadCompanionInspector();
    } catch (err) {
      showToast(`保存失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-life-feed-meal')?.addEventListener('click', async () => {
    const cid = state.lifeData?.characterId || 'chihiro';
    try {
      await api(`/api/admin/life/${encodeURIComponent(cid)}/override`, {
        method: 'POST',
        body: JSON.stringify({ triggerMeal: true })
      });
      showToast('已记录进餐/投喂，血糖曲线已回升。', true);
      await loadCompanionInspector();
    } catch (err) {
      showToast(`操作失败：${err.message}`, false);
    }
  });

  // Cepack / Worldbook
  document.getElementById('cepack-char-select').addEventListener('change', loadCepackDetail);
  document.getElementById('lore-search').addEventListener('input', renderLoreTable);
  document.getElementById('lore-scope-filter').addEventListener('change', renderLoreTable);
  document.getElementById('btn-lore-new').addEventListener('click', () => openLoreDialog(null));
  document.getElementById('btn-lore-cancel').addEventListener('click', () => document.getElementById('dialog-lore').close());
  document.getElementById('form-lore-dialog').addEventListener('submit', async (e) => {
    e.preventDefault();
    const cid = document.getElementById('cepack-char-select').value;
    if (!cid) return;
    try {
      await api(`/api/admin/cepack/${encodeURIComponent(cid)}/lore`, {
        method: 'POST',
        body: JSON.stringify({
          entryId: document.getElementById('dl-entry-id').value.trim() || null,
          scope: document.getElementById('dl-scope').value,
          keys: splitCsv(document.getElementById('dl-keys').value),
          insertionOrder: Number(document.getElementById('dl-order').value || 50),
          constant: document.getElementById('dl-constant').checked,
          useRegex: document.getElementById('dl-use-regex').checked,
          content: document.getElementById('dl-content').value.trim()
        })
      });
      document.getElementById('dialog-lore').close();
      showToast('世界书条目已保存到 .cepack。', true);
      await loadCepackDetail();
    } catch (err) {
      showToast(`保存失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-save-cepack-dynamics').addEventListener('click', async () => {
    const cid = document.getElementById('cepack-char-select').value;
    if (!cid) return;
    const baselines = {};
    const halfLivesSeconds = {};
    const floors = {};
    for (const k of Object.keys(DIM_LABELS)) {
      baselines[k] = Number(document.getElementById(`dyn-base-${k}`)?.value ?? 50);
      halfLivesSeconds[k] = Number(document.getElementById(`dyn-hl-${k}`)?.value ?? 1) * 3600;
      floors[k] = Number(document.getElementById(`dyn-floor-${k}`)?.value ?? 0);
    }
    try {
      await api(`/api/admin/cepack/${encodeURIComponent(cid)}/dynamics`, {
        method: 'PUT',
        body: JSON.stringify({ baselines, halfLivesSeconds, floors })
      });
      showToast('6D 动力学参数已持久化到 .cepack 并重载到各会话。', true);
      await loadCepackDetail();
    } catch (err) {
      showToast(`保存动力学失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-save-cepack-prompts').addEventListener('click', async () => {
    const cid = document.getElementById('cepack-char-select').value;
    if (!cid) return;
    try {
      await api(`/api/admin/cepack/${encodeURIComponent(cid)}/prompts`, {
        method: 'PUT',
        body: JSON.stringify({
          name: document.getElementById('cepack-name').value.trim(),
          tier0aWorldBytes: document.getElementById('cepack-tier0a').value,
          tier0bActorBytes: document.getElementById('cepack-tier0b').value
        })
      });
      showToast('角色 Tier-0 设定已保存并持久化 .cepack。', true);
      await loadOverviewAndConfig();
    } catch (err) {
      showToast(`保存失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-add-routine')?.addEventListener('click', () => {
    const cur = collectRoutinesFromEditor();
    cur.push({ sliceId: '', dayKind: 'any', timeBucket: 'morning', residueText: '' });
    renderRoutinesEditor(cur);
  });
  document.getElementById('btn-save-cepack-routines')?.addEventListener('click', async () => {
    const cid = document.getElementById('cepack-char-select').value;
    if (!cid) return;
    const routineAffordances = collectRoutinesFromEditor();
    try {
      const res = await api(`/api/admin/cepack/${encodeURIComponent(cid)}/routines`, {
        method: 'PUT',
        body: JSON.stringify({ routineAffordances })
      });
      showToast(`已保存 ${res.count} 条日常切片到 .cepack。`, true);
      await loadCepackDetail();
      await loadOverviewAndConfig();
    } catch (err) {
      showToast(`保存日常切片失败：${err.message}`, false);
    }
  });

  // Ledger & Memories
  document.getElementById('lm-session-select').addEventListener('change', loadLedgerAndMemories);
  document.getElementById('btn-lm-refresh').addEventListener('click', loadLedgerAndMemories);
  document.getElementById('ledger-kind-filter').addEventListener('change', loadLedgerAndMemories);
  document.getElementById('btn-mem-search').addEventListener('click', loadLedgerAndMemories);
  document.querySelectorAll('[data-lm-view]').forEach(btn => {
    btn.addEventListener('click', () => {
      state.activeLmView = btn.dataset.lmView;
      document.querySelectorAll('[data-lm-view]').forEach(b => b.classList.toggle('active', b === btn));
      loadLedgerAndMemories();
    });
  });
  document.getElementById('form-new-ledger').addEventListener('submit', async (e) => {
    e.preventDefault();
    const sid = state.selectedLmSessionId;
    if (!sid) return;
    try {
      await api(`/api/admin/ledger/${sid}`, {
        method: 'POST',
        body: JSON.stringify({
          entryKind: document.getElementById('new-ledger-kind').value,
          scope: document.getElementById('new-ledger-scope').value,
          dueHint: document.getElementById('new-ledger-hint').value.trim(),
          reason: document.getElementById('new-ledger-hint').value.trim(),
          content: document.getElementById('new-ledger-content').value.trim(),
          approveImmediately: document.getElementById('new-ledger-approve').checked
        })
      });
      document.getElementById('new-ledger-content').value = '';
      showToast('已新增账本条目。', true);
      await loadLedgerAndMemories();
    } catch (err) {
      showToast(`新增失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-mem-flush').addEventListener('click', async () => {
    const sid = state.selectedLmSessionId;
    if (!sid) return;
    try {
      const res = await api(`/api/admin/memories/${sid}/flush`, { method: 'POST' });
      showToast(`缓冲记忆提炼完成，新增 ${res.extractedCount} 条。`, true);
      await loadLedgerAndMemories();
    } catch (err) {
      showToast(`提炼失败：${err.message}`, false);
    }
  });

  document.getElementById('btn-reembed-memories')?.addEventListener('click', async () => {
    if (!confirm('确认重算所有现存记忆的 256 维向量并自动去重？（旧向量会自动备份，可随时恢复）')) return;
    try {
      const res = await api('/api/admin/memories/reembed', {
        method: 'POST',
        body: JSON.stringify({ deduplicateFacts: true })
      });
      showToast(`重算完成：Facts ${res.factsReembedded} · Episodes ${res.episodesReembedded} · 备份旧向量 ${res.vectorsBackedUp} · 去重 ${res.dedupRetiredCount}。`, true);
    } catch (err) {
      showToast(`重算失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-restore-vectors')?.addEventListener('click', async () => {
    if (!confirm('确认从备份表恢复旧版向量？')) return;
    try {
      const res = await api('/api/admin/memories/restore-vectors', { method: 'POST' });
      showToast(`已恢复 ${res.restoredCount} 条旧向量。`, true);
    } catch (err) {
      showToast(`恢复失败：${err.message}`, false);
    }
  });
  document.getElementById('form-new-global-rule')?.addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      await api('/api/admin/global-memory/rules', {
        method: 'POST',
        body: JSON.stringify({
          entryKind: document.getElementById('global-rule-kind').value,
          scope: document.getElementById('global-rule-scope').value,
          content: document.getElementById('global-rule-content').value.trim(),
          approveImmediately: true
        })
      });
      document.getElementById('global-rule-content').value = '';
      showToast('已新增全局共享守则。', true);
      await loadLedgerAndMemories();
    } catch (err) {
      showToast(`新增全局守则失败：${err.message}`, false);
    }
  });
  document.getElementById('btn-consolidate-ledgers')?.addEventListener('click', async () => {
    if (!confirm('确认将多会话重复的已批 taboo / air_lesson 合并到全局单份并清理重复副本？')) return;
    try {
      const res = await api('/api/admin/global-memory/consolidate-duplicate-ledgers', { method: 'POST' });
      showToast(`已提升 ${res.promotedGlobalRules} 条全局守则，清理 ${res.retiredSessionCopies} 条重复副本。`, true);
      await loadLedgerAndMemories();
    } catch (err) {
      showToast(`合并失败：${err.message}`, false);
    }
  });

  // Audit & Speakers
  document.getElementById('btn-audit-refresh').addEventListener('click', loadAuditLogs);
  document.getElementById('btn-speaker-search').addEventListener('click', loadSpeakers);

  // Auth dialog
  document.getElementById('btn-open-auth').addEventListener('click', openAuthDialog);
  document.getElementById('btn-auth-cancel').addEventListener('click', () => document.getElementById('dialog-auth').close());
  document.getElementById('form-auth-dialog').addEventListener('submit', async (e) => {
    e.preventDefault();
    const tok = document.getElementById('auth-token-input').value.trim();
    if (!tok) return;
    state.token = tok;
    sessionStorage.setItem(TOKEN_KEY, tok);
    document.getElementById('dialog-auth').close();
    try {
      await loadOverviewAndConfig();
      if (state.activePanel === 'companion') await loadCompanionInspector();
      if (state.activePanel === 'cepack') await loadCepackDetail();
      if (state.activePanel === 'ledger') await loadLedgerAndMemories();
      if (state.activePanel === 'audit') { await loadAuditLogs(); await loadSpeakers(); }
      showToast('令牌验证成功。', true);
    } catch (err) {
      showToast(`验证失败：${err.message}`, false);
    }
  });
}

async function main() {
  initTheme();
  wireEvents();
  try {
    await loadOverviewAndConfig();
  } catch (err) {
    console.warn('Initial admin load failed:', err);
  }
}

main();
