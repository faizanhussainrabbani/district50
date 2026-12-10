import './styles.css';
import { District50Client } from './api';
import { IsometricMapRenderer, SelectionEvent, formatEnum, shortLandmarkName } from './iso/IsometricMapRenderer';
import {
  AestheticTag,
  CraftSpecialty,
  HumanEscalation,
  LandmarkChatMessage,
  LandmarkSnapshot,
  MapSnapshot,
  PlotSnapshot,
  ResidentSnapshot,
  SpecialtyAvailability,
  TempoInfo,
  TimelapseResponse,
  UserNotification,
} from './types';

const DEFAULT_SHARD_ID = 'district-01';
const AESTHETICS: { id: AestheticTag; label: string; desc: string }[] = [
  { id: 'MINIMALIST_TIMBER', label: 'Minimalist Timber', desc: 'Sunlit cedar pavilions & serene courtyards' },
  { id: 'GARDEN_COTTAGE', label: 'Garden Cottage', desc: 'Terracotta roofs, stucco & lush greenhouses' },
  { id: 'NEO_BRUTALIST', label: 'Neo-Brutalist', desc: 'Sculpted travertine monoliths & bold terraces' },
  { id: 'RETRO_NEON', label: 'Retro Neon', desc: 'Midnight slate towers & lively rooftop synth culture' },
];

interface AppState {
  shardId: string;
  mode: 'spectator' | 'resident';
  map: MapSnapshot | null;
  tempo: TempoInfo | null;
  timelapse: TimelapseResponse | null;
  resident: ResidentSnapshot | null;
  escalations: HumanEscalation[];
  notifications: UserNotification[];
  specialties: SpecialtyAvailability[];
  waitlistCount: number;
  activeChatZoneId: string | null;
  chatMessages: LandmarkChatMessage[];
  selected: SelectionEvent | null;
  showCovenants: boolean;
  // Timelapse playback state
  tlPlaying: boolean;
  tlSpeed: 1 | 2 | 4;
  tlIndex: number;
  // Onboarding wizard state
  obStep: number;
  obSpecialty: CraftSpecialty;
  obAesthetic: AestheticTag;
  obPlotId: number | null;
}

const state: AppState = {
  shardId: DEFAULT_SHARD_ID,
  mode: 'spectator',
  map: null,
  tempo: null,
  timelapse: null,
  resident: null,
  escalations: [],
  notifications: [],
  specialties: [],
  waitlistCount: 0,
  activeChatZoneId: null,
  chatMessages: [],
  selected: null,
  showCovenants: true,
  tlPlaying: false,
  tlSpeed: 2,
  tlIndex: 0,
  obStep: 1,
  obSpecialty: 'TIMBERCRAFT',
  obAesthetic: 'MINIMALIST_TIMBER',
  obPlotId: null,
};

function el<T extends HTMLElement>(id: string): T {
  const node = document.getElementById(id);
  if (!node) throw new Error(`Missing DOM element #${id}`);
  return node as T;
}

function escapeHtml(text: string): string {
  return text
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

let toastTimer: number | null = null;
function showToast(message: string): void {
  const t = el<HTMLDivElement>('toast');
  t.textContent = message;
  t.classList.remove('hidden');
  if (toastTimer) window.clearTimeout(toastTimer);
  toastTimer = window.setTimeout(() => t.classList.add('hidden'), 3600);
}

const client = new District50Client({
  onLatencySample: (ms, op) => {
    const pill = el<HTMLDivElement>('latency-pill');
    pill.textContent = `${ms.toFixed(1)} ms`;
    pill.title = `Last fast-path op (${op}): ${ms.toFixed(2)} ms · SLA P95 < 50 ms`;
  },
  onMapPush: (map) => {
    state.map = map;
    renderer.updateSnapshot(map);
    renderTopBar();
    renderSpectatorPanel();
    syncSelectionFromMap();
    if (state.mode === 'resident' && state.resident) {
      void refreshResidentState();
    }
    void client.fetchTimelapse(state.shardId).then((tl) => {
      state.timelapse = tl;
      if (!state.tlPlaying) state.tlIndex = tl.deltas.length;
      renderTimelapseControls();
    });
  },
  onLandmarkChatPush: (msg) => {
    if (state.activeChatZoneId === msg.landmarkZoneId) {
      state.chatMessages.push(msg);
      renderChatMessages();
    }
  },
});

const tooltip = el<HTMLDivElement>('map-tooltip');
const renderer = new IsometricMapRenderer(el<HTMLDivElement>('canvas-stage'), {
  onSelect: (sel) => {
    state.selected = sel;
    renderInspector();
  },
  onHover: (hover) => {
    if (!hover.text) {
      tooltip.classList.add('hidden');
      return;
    }
    tooltip.textContent = hover.text;
    tooltip.style.left = `${hover.clientX + 14}px`;
    tooltip.style.top = `${hover.clientY + 14}px`;
    tooltip.classList.remove('hidden');
  },
});

// ── Top Bar & Spectator Rendering ───────────────────────────────────────────────────────────

function renderTopBar(): void {
  if (!state.map) return;
  const day = Math.floor(state.map.currentTick / 96) + 1;
  const totalMinutes = (state.map.currentTick % 96) * 15;
  const hh = String(Math.floor(totalMinutes / 60)).padStart(2, '0');
  const mm = String(totalMinutes % 60).padStart(2, '0');
  const tempoTag =
    state.tempo?.tempoPreset === 'LIVE_24_MIN_DAY' ? ' · 24m/day' : state.tempo ? ' · 24h/day' : '';

  el('shard-subtitle').textContent = `${state.map.shardId} · ${state.map.name}`;
  el('seat-counter').textContent = `${state.map.occupiedSeats} / ${state.map.maxSeats} Seats`;
  el('clock-pill').textContent = `Day ${day} · ${hh}:${mm}${tempoTag}`;

  el('btn-mode-spectator').classList.toggle('active', state.mode === 'spectator');
  el('btn-mode-resident').classList.toggle('active', state.mode === 'resident');
  el('spectator-panel').classList.toggle('hidden', state.mode !== 'spectator');
  el('resident-panel').classList.toggle('hidden', state.mode !== 'resident');

  const unread = state.notifications.filter((n) => !n.isRead).length;
  const badge = el('notif-badge');
  badge.textContent = String(unread);
  badge.classList.toggle('hidden', unread === 0);
}

function syncSelectionFromMap(): void {
  if (!state.selected || !state.map) return;
  if (state.selected.kind === 'plot' && state.selected.plot) {
    const fresh = state.map.plots.find((p) => p.plotId === state.selected?.plot?.plotId);
    if (fresh) {
      state.selected = { kind: 'plot', plot: fresh };
      renderInspector();
    }
  } else if (state.selected.kind === 'landmark' && state.selected.landmark) {
    const fresh = state.map.landmarks.find((l) => l.landmarkZoneId === state.selected?.landmark?.landmarkZoneId);
    if (fresh) {
      state.selected = { kind: 'landmark', landmark: fresh };
      renderInspector();
    }
  }
}

function renderSpectatorPanel(): void {
  if (!state.map) return;
  const builtPlots = state.map.plots.filter((p) => p.tier > 0).length;
  const doneLandmarks = state.map.landmarks.filter((l) => l.status === 'COMPLETED').length;
  const vacantSeats = state.map.maxSeats - state.map.occupiedSeats;

  el('spectator-stats').innerHTML = `
    <div class="stat-box"><strong>${builtPlots}</strong><span>Built Plots</span></div>
    <div class="stat-box"><strong>${doneLandmarks}</strong><span>Landmarks</span></div>
    <div class="stat-box"><strong>${state.map.activeCovenants.length}</strong><span>Covenants</span></div>
  `;

  el('spectator-covenants').innerHTML =
    state.map.activeCovenants.length === 0
      ? '<div class="muted">No zoning covenants ratified yet.</div>'
      : state.map.activeCovenants
          .map(
            (c) => `
          <div class="mini-card">
            <strong>${escapeHtml(c.districtName)}</strong>
            <div class="muted">${c.plotIds.length} plots · Max noise ${c.rules.maxNoiseLevel} · Min green ${Math.round(c.rules.minGreenRatio * 100)}%</div>
          </div>`,
          )
          .join('');

  const lmContainer = el('spectator-landmarks');
  lmContainer.innerHTML = state.map.landmarks
    .filter((l) => l.status === 'COMPLETED' || l.status === 'BUILDING')
    .map(
      (l) => `
      <div class="mini-card" data-zone="${escapeHtml(l.landmarkZoneId)}">
        <strong>${escapeHtml(l.landmarkZoneId)} · ${escapeHtml(shortLandmarkName(l.blueprintId))}</strong>
        <div class="muted">${l.status === 'COMPLETED' ? `Completed · ${l.coOwners.length} Human Co-Owners` : `Under Construction (${Math.round(l.buildProgress * 100)}%)`}</div>
      </div>`,
    )
    .join('');

  lmContainer.querySelectorAll<HTMLElement>('[data-zone]').forEach((card) => {
    card.addEventListener('click', () => {
      const lm = state.map?.landmarks.find((x) => x.landmarkZoneId === card.dataset.zone);
      if (lm) {
        state.selected = { kind: 'landmark', landmark: lm };
        renderer.setSelection(null, lm.landmarkZoneId);
        renderInspector();
      }
    });
  });

  el('spectator-waitlist-note').textContent =
    vacantSeats > 0
      ? `${vacantSeats} Founding 50 seats currently open in ${state.map.shardId}.`
      : `Shard full (50/50) · ${state.waitlistCount} queued on Priority Waitlist.`;
}

// ── Contextual Left Inspector (Plot / Landmark) ─────────────────────────────────────────────

function renderInspector(): void {
  const panel = el('inspector-panel');
  if (!state.selected) {
    panel.classList.add('hidden');
    return;
  }

  panel.classList.remove('hidden');

  if (state.selected.kind === 'plot' && state.selected.plot) {
    renderPlotInspector(state.selected.plot);
  } else if (state.selected.kind === 'landmark' && state.selected.landmark) {
    renderLandmarkInspector(state.selected.landmark);
  }
}

function renderPlotInspector(plot: PlotSnapshot): void {
  el('inspector-badge').textContent = `PLOT · GRID (${plot.x}, ${plot.y})`;
  el('inspector-title').textContent = `Plot #${String(plot.plotId).padStart(2, '0')}`;

  const covenant = state.map?.activeCovenants.find((c) => c.plotIds.includes(plot.plotId));
  const isVacant = !plot.ownerResidentId;

  const body = el('inspector-body');
  if (isVacant) {
    body.innerHTML = `
      <p class="muted">This 7×7 residential parcel is vacant and available for a Founding 50 human resident.</p>
      <div class="kv-row"><span>Status</span><strong>Vacant</strong></div>
      <div class="kv-row"><span>Zoning District</span><strong>${escapeHtml(covenant?.districtName ?? 'Open Neighborhood')}</strong></div>
      <div style="margin-top: 12px">
        <button id="btn-inspect-claim" class="btn btn-primary" style="width: 100%">Claim Plot #${plot.plotId}</button>
      </div>
    `;
    el('btn-inspect-claim').addEventListener('click', () => openOnboardingModal(plot.plotId));
    return;
  }

  body.innerHTML = `
    <div class="kv-row"><span>Resident ID</span><code>${escapeHtml(plot.ownerResidentId ?? '')}</code></div>
    <div class="kv-row"><span>Aesthetic</span><strong>${escapeHtml(formatEnum(plot.aesthetic ?? 'MINIMALIST_TIMBER'))}</strong></div>
    <div class="kv-row"><span>Structure Tier</span><strong>Tier ${plot.tier}</strong></div>
    <div class="kv-row"><span>Blueprint</span><code>${escapeHtml(plot.blueprintId ?? 'Vacant Pad')}</code></div>
    <div class="kv-row"><span>Build Progress</span><strong>${Math.round(plot.buildProgress * 100)}%</strong></div>
    <div class="kv-row"><span>Aesthetic Score</span><strong>${plot.aestheticScore} / 100</strong></div>
    <div class="kv-row"><span>Zoning Covenant</span><strong>${escapeHtml(covenant?.districtName ?? 'None')}</strong></div>
    ${plot.grandfatheredCovenantId ? '<div class="inline-feedback" style="margin-top:8px">Grandfathered under active covenant (§6.6).</div>' : ''}
    ${
      state.tempo?.devPlaytestEnabled && plot.ownerResidentId && state.resident?.residentId !== plot.ownerResidentId
        ? `<div style="margin-top: 12px"><button id="btn-play-as-owner" class="btn btn-secondary" style="width:100%">Play as Plot #${plot.plotId} Resident</button></div>`
        : ''
    }
  `;

  if (state.tempo?.devPlaytestEnabled && plot.ownerResidentId && state.resident?.residentId !== plot.ownerResidentId) {
    const ownerId = plot.ownerResidentId;
    el('btn-play-as-owner').addEventListener('click', () => void enterResidentMode(ownerId));
  }
}

function renderLandmarkInspector(lm: LandmarkSnapshot): void {
  el('inspector-badge').textContent = `COMMUNAL LANDMARK · ${lm.landmarkZoneId}`;
  el('inspector-title').textContent = shortLandmarkName(lm.blueprintId);

  const currentUserId = state.resident?.userId;
  const isCoOwner =
    Boolean(currentUserId) && lm.coOwners.some((o) => o.userId === currentUserId && o.role === 'CO_OWNER');

  const body = el('inspector-body');
  body.innerHTML = `
    <div class="kv-row"><span>Status</span><strong>${escapeHtml(lm.status)}</strong></div>
    <div class="kv-row"><span>Blueprint</span><code>${escapeHtml(lm.blueprintId ?? 'Unassigned')}</code></div>
    <div class="kv-row"><span>Build Progress</span><strong>${Math.round(lm.buildProgress * 100)}%</strong></div>
    <div class="kv-row"><span>Co-Owners</span><strong>${lm.coOwners.length} Humans</strong></div>
    ${
      lm.coOwners.length > 0
        ? `<div class="muted" style="margin-top:8px">Co-owners: ${lm.coOwners.map((o) => escapeHtml(o.userId)).join(', ')}</div>`
        : ''
    }
    <div style="margin-top: 12px">
      ${
        lm.status === 'COMPLETED' && isCoOwner
          ? `<button id="btn-open-lm-chat" class="btn btn-primary" style="width:100%">Open Stage 2 Human Chat</button>`
          : lm.status === 'COMPLETED'
            ? `<div class="muted">Stage 2 human-only chat is strictly restricted to verified co-owners (FR-09). Switch to Resident #01 to preview LM-1 / LM-2 chat.</div>`
            : `<div class="muted">Stage 2 human chat unlocks automatically upon landmark completion.</div>`
      }
    </div>
  `;

  if (lm.status === 'COMPLETED' && isCoOwner) {
    el('btn-open-lm-chat').addEventListener('click', () => openLandmarkChat(lm));
  }
}

// ── Resident Control Panel (CP, Inventory, Directives, Decision Cards) ──────────────────────

function renderResidentPanel(): void {
  const res = state.resident;
  if (!res) return;

  el('res-transport-badge').textContent = client.isHubConnected
    ? 'JWT VERIFIED · SIGNALR MESSAGEPACK'
    : 'JWT VERIFIED · RESIDENT FAST PATH';
  el('res-name').textContent = `${res.displayName} (Plot #${res.ownedPlotId ?? '--'})`;
  el('res-cp-chip').textContent = `${res.civicEnergy} / 10 CP`;
  el('res-specialty-tag').textContent = res.specialty;
  el('res-aesthetic-tag').textContent = formatEnum(res.aesthetic);
  el('res-status-tag').textContent = res.status;
  el('res-directive-quota').textContent = `${res.directivesUsedToday} / 3 used today`;

  const ptStrip = el('playtest-strip');
  ptStrip.classList.toggle('hidden', !state.tempo?.devPlaytestEnabled);
  if (state.tempo) {
    el('playtest-tempo-label').textContent =
      state.tempo.tempoPreset === 'LIVE_24_MIN_DAY'
        ? `24m Day · ${state.tempo.tickIntervalSeconds}s/tick`
        : 'Cozy 24h Day';
  }

  el('res-inventory-grid').innerHTML = res.inventory
    .map(
      (i) => `
      <div class="inv-cell" title="${i.resource}: ${i.availableQty} available, ${i.escrowedQty} escrowed">
        <div class="inv-qty">${i.availableQty}</div>
        <div class="inv-name">${i.resource.replace('_KIT', '')}</div>
        ${i.escrowedQty > 0 ? `<div class="inv-escrow">+${i.escrowedQty} esc</div>` : ''}
      </div>`,
    )
    .join('');

  el('res-directives-list').innerHTML = res.activeDirectives
    .slice(-4)
    .reverse()
    .map(
      (d) => `
      <li>
        <span class="eyebrow">${escapeHtml(d.kind)}</span><br />
        ${escapeHtml(d.sanitizedText)}
      </li>`,
    )
    .join('');

  el('res-card-count').textContent = `${state.escalations.length} pending`;
  const cardsEl = el('decision-cards-list');
  if (state.escalations.length === 0) {
    cardsEl.innerHTML = '<div class="muted">All daily high-stakes decisions resolved! Your agent is autonomously working.</div>';
  } else {
    cardsEl.innerHTML = state.escalations
      .map((card) => {
        let title = formatEnum(card.cardType);
        let summary = card.summaryJson;
        try {
          const parsed = JSON.parse(card.summaryJson) as { title?: string; summary?: string };
          if (parsed.title) title = parsed.title;
          if (parsed.summary) summary = parsed.summary;
        } catch {
          // Keep raw summary text
        }
        return `
          <div class="decision-card" data-esc="${escapeHtml(card.escalationId)}">
            <div class="decision-card-head">
              <span class="eyebrow">${escapeHtml(card.cardType)}</span>
              <span class="muted">48h TTL</span>
            </div>
            <div class="decision-card-title">${escapeHtml(title)}</div>
            <div class="decision-card-summary">${escapeHtml(summary)}</div>
            <div class="decision-card-actions">
              <button class="btn btn-sm btn-approve" data-act="APPROVED">Approve</button>
              <button class="btn btn-sm btn-secondary" data-act="COUNTERED">Counter</button>
              <button class="btn btn-sm btn-veto" data-act="REJECTED">Veto</button>
            </div>
          </div>`;
      })
      .join('');

    cardsEl.querySelectorAll<HTMLButtonElement>('[data-act]').forEach((btn) => {
      btn.addEventListener('click', async () => {
        const cardNode = btn.closest<HTMLElement>('[data-esc]');
        const escId = cardNode?.dataset.esc;
        const decision = btn.dataset.act as 'APPROVED' | 'COUNTERED' | 'REJECTED';
        if (!escId || !state.resident) return;

        btn.disabled = true;
        try {
          const result = await client.resolveEscalation(state.resident.residentId, escId, decision);
          if (result.succeeded) {
            showToast(
              decision === 'APPROVED'
                ? 'Decision approved! Landmark construction & neighborhood state updated.'
                : `Decision ratified (${decision}) in fast path.`,
            );
            await refreshMapAndTimelapse();
            await refreshResidentState();
          } else {
            showToast(result.message ?? 'Could not resolve decision card.');
            btn.disabled = false;
          }
        } catch (err) {
          showToast(`Error resolving card: ${err instanceof Error ? err.message : String(err)}`);
          btn.disabled = false;
        }
      });
    });
  }

  // Stage 2 Co-Owned Landmarks shortcut list (FR-09)
  const myLandmarks = (state.map?.landmarks ?? []).filter(
    (l) => l.status === 'COMPLETED' && l.coOwners.some((o) => o.userId === res.userId && o.role === 'CO_OWNER'),
  );
  const resLmEl = el('res-landmarks-list');
  if (myLandmarks.length === 0) {
    resLmEl.innerHTML = '<div class="muted">Complete a 3–5 co-owner landmark to unlock private Stage 2 human chat.</div>';
  } else {
    resLmEl.innerHTML = myLandmarks
      .map(
        (lm) => `
        <div class="mini-card" data-open-chat="${escapeHtml(lm.landmarkZoneId)}">
          <strong>${escapeHtml(lm.landmarkZoneId)} · ${escapeHtml(shortLandmarkName(lm.blueprintId))}</strong>
          <div class="muted">Open Stage 2 Human Chat (${lm.coOwners.length} co-owners) →</div>
        </div>`,
      )
      .join('');

    resLmEl.querySelectorAll<HTMLElement>('[data-open-chat]').forEach((card) => {
      card.addEventListener('click', () => {
        const lm = myLandmarks.find((x) => x.landmarkZoneId === card.dataset.openChat);
        if (lm) void openLandmarkChat(lm);
      });
    });
  }
}

// ── Stage 2 Landmark Human Chat Drawer (FR-09) ──────────────────────────────────────────────

async function openLandmarkChat(lm: LandmarkSnapshot): Promise<void> {
  if (!state.resident) return;
  state.activeChatZoneId = lm.landmarkZoneId;
  el('chat-title').textContent = `${lm.landmarkZoneId} · ${shortLandmarkName(lm.blueprintId)}`;
  el('chat-coowners').textContent = `Co-owners (${lm.coOwners.length}): ${lm.coOwners.map((o) => o.userId).join(', ')}`;
  el('chat-drawer').classList.remove('hidden');

  await client.joinLandmarkRoom(state.shardId, lm.landmarkZoneId);
  state.chatMessages = await client.getLandmarkChatHistory(state.shardId, lm.landmarkZoneId, state.resident.userId);
  renderChatMessages();
}

function renderChatMessages(): void {
  const container = el('chat-messages');
  const myUserId = state.resident?.userId ?? '';

  if (state.chatMessages.length === 0) {
    container.innerHTML = '<div class="muted">No messages yet. Say hello to your human co-owners!</div>';
    return;
  }

  container.innerHTML = state.chatMessages
    .map((m) => {
      const mine = m.senderUserId === myUserId;
      return `
        <div class="chat-msg ${mine ? 'mine' : ''}">
          <div class="chat-msg-head">
            <strong>${escapeHtml(m.senderUserId)}</strong>
            ${
              !mine
                ? `<span class="chat-mod-btns">
                     <button class="link-btn" data-report="${escapeHtml(m.messageId)}" data-target="${escapeHtml(m.senderUserId)}">Report</button>
                     <button class="link-btn" data-mute="${escapeHtml(m.senderUserId)}">Mute</button>
                   </span>`
                : '<span class="muted">You</span>'
            }
          </div>
          <div>${escapeHtml(m.body)}</div>
        </div>`;
    })
    .join('');

  container.scrollTop = container.scrollHeight;

  container.querySelectorAll<HTMLButtonElement>('[data-report]').forEach((btn) => {
    btn.addEventListener('click', async () => {
      if (!state.resident || !state.activeChatZoneId) return;
      await client.reportChatMessage(
        state.shardId,
        state.activeChatZoneId,
        btn.dataset.report!,
        state.resident.userId,
        btn.dataset.target!,
        'Reported via Stage 2 chat moderation',
      );
      showToast(`Reported message from ${btn.dataset.target} to civic moderators.`);
    });
  });

  container.querySelectorAll<HTMLButtonElement>('[data-mute]').forEach((btn) => {
    btn.addEventListener('click', async () => {
      if (!state.resident || !state.activeChatZoneId) return;
      const target = btn.dataset.mute!;
      await client.muteUser(state.resident.userId, target);
      state.chatMessages = state.chatMessages.filter((x) => x.senderUserId !== target);
      renderChatMessages();
      showToast(`Muted ${target} in Stage 2 chat.`);
    });
  });
}

// ── Notifications Drawer (FR-11) ────────────────────────────────────────────────────────────

function renderNotifications(): void {
  const list = el('notif-list');
  if (state.notifications.length === 0) {
    list.innerHTML = '<div class="muted">No inactivity alerts or waitlist invites yet.</div>';
    return;
  }

  list.innerHTML = state.notifications
    .map(
      (n) => `
      <div class="notif-item ${n.isRead ? '' : 'unread'}" data-nid="${escapeHtml(n.notificationId)}">
        <div class="decision-card-head">
          <span class="eyebrow">${escapeHtml(n.kind)}</span>
          ${!n.isRead ? '<button class="link-btn" data-mark-read="1">Mark read</button>' : '<span class="muted">Read</span>'}
        </div>
        <div class="decision-card-title">${escapeHtml(n.title)}</div>
        <div class="muted">${escapeHtml(n.body)}</div>
      </div>`,
    )
    .join('');

  list.querySelectorAll<HTMLButtonElement>('[data-mark-read]').forEach((btn) => {
    btn.addEventListener('click', async () => {
      const nid = btn.closest<HTMLElement>('[data-nid]')?.dataset.nid;
      if (!nid || !state.resident) return;
      await client.markNotificationRead(state.resident.userId, nid);
      state.notifications = await client.fetchNotifications(state.resident.userId);
      renderNotifications();
      renderTopBar();
    });
  });
}

// ── 30-Second Aerial Timelapse Scrubber (FR-08) ─────────────────────────────────────────────

let tlTimer: number | null = null;

function renderTimelapseControls(): void {
  const scrubber = el<HTMLInputElement>('tl-scrubber');
  const count = state.timelapse?.deltas.length ?? 0;
  scrubber.min = '0';
  scrubber.max = String(Math.max(0, count));
  scrubber.value = String(state.tlIndex);

  const kb = ((state.timelapse?.rawBytes ?? 0) / 1024).toFixed(1);
  el('tl-payload-badge').textContent = `${kb} KB / 250 KB · ${count} events`;
  el('btn-tl-play').textContent = state.tlPlaying ? '❚❚ Pause' : '▶ Play 24h';
  el('btn-tl-speed').textContent = `${state.tlSpeed}×`;
  el('btn-tl-live').classList.toggle('active', !state.tlPlaying && state.tlIndex >= count);
}

function applyTimelapseStep(index: number): void {
  const deltas = state.timelapse?.deltas ?? [];
  state.tlIndex = Math.max(0, Math.min(deltas.length, index));

  if (state.tlIndex >= deltas.length || deltas.length === 0) {
    el('tl-event-label').textContent = 'Live neighborhood view';
    renderTimelapseControls();
    return;
  }

  const evt = deltas[state.tlIndex];
  el('tl-event-label').textContent = `Tick ${evt.tickNumber} · ${formatEnum(evt.eventType)}`;

  if (state.map) {
    try {
      const data = JSON.parse(evt.deltaJson) as { PlotId?: number; plotId?: number; LandmarkZoneId?: string; landmarkZoneId?: string };
      const pid = data.PlotId ?? data.plotId;
      const lmId = data.LandmarkZoneId ?? data.landmarkZoneId;
      if (pid) {
        const plot = state.map.plots.find((p) => p.plotId === pid);
        if (plot) {
          renderer.pulseHighlight(plot.x, plot.y, plot.width, plot.height, `Plot #${pid}: ${formatEnum(evt.eventType)}`);
        }
      } else if (lmId) {
        const lm = state.map.landmarks.find((l) => l.landmarkZoneId === lmId);
        if (lm) {
          renderer.pulseHighlight(lm.x, lm.y, 10, 10, `${lmId}: ${formatEnum(evt.eventType)}`);
        }
      }
    } catch {
      // Ignore non-JSON payload
    }
  }

  renderTimelapseControls();
}

function toggleTimelapsePlay(): void {
  const deltas = state.timelapse?.deltas ?? [];
  if (deltas.length === 0) {
    showToast('No timelapse deltas recorded yet.');
    return;
  }

  if (state.tlPlaying) {
    stopTimelapse();
    return;
  }

  state.tlPlaying = true;
  if (state.tlIndex >= deltas.length) {
    state.tlIndex = 0;
  }

  const intervalMs = Math.max(120, Math.floor(420 / state.tlSpeed));
  tlTimer = window.setInterval(() => {
    if (state.tlIndex >= deltas.length) {
      stopTimelapse();
      return;
    }
    applyTimelapseStep(state.tlIndex);
    state.tlIndex++;
  }, intervalMs);

  renderTimelapseControls();
}

function stopTimelapse(): void {
  state.tlPlaying = false;
  if (tlTimer) {
    window.clearInterval(tlTimer);
    tlTimer = null;
  }
  renderTimelapseControls();
}

// ── 3-Minute Behavioral Onboarding Interview Modal (FR-01) ──────────────────────────────────

async function openOnboardingModal(preselectedPlotId?: number): Promise<void> {
  state.obStep = 1;
  state.obPlotId = preselectedPlotId ?? null;
  el('ob-error').classList.add('hidden');
  el('onboarding-modal').classList.remove('hidden');

  state.specialties = await client.fetchSpecialties(state.shardId);
  renderOnboardingStep();
}

function renderOnboardingStep(): void {
  document.querySelectorAll<HTMLElement>('.onboard-step').forEach((s) => {
    s.classList.toggle('hidden', Number(s.dataset.step) !== state.obStep);
  });
  document.querySelectorAll<HTMLElement>('#onboard-steps .step-dot').forEach((d) => {
    d.classList.toggle('active', Number(d.dataset.step) === state.obStep);
  });

  el('btn-ob-back').classList.toggle('hidden', state.obStep === 1);
  el('btn-ob-next').classList.toggle('hidden', state.obStep === 4);
  el('btn-ob-submit').classList.toggle('hidden', state.obStep !== 4);

  if (state.obStep === 2) {
    const grid = el('ob-specialty-grid');
    grid.innerHTML = state.specialties
      .map(
        (s) => `
        <button type="button" class="choice-card ${state.obSpecialty === s.specialty ? 'selected' : ''}" data-spec="${s.specialty}" ${s.isAvailable ? '' : 'disabled'}>
          <div>
            <strong>${escapeHtml(formatEnum(s.specialty))}</strong>
            <div class="muted">Produces ${escapeHtml(s.producedResource)} · ${s.occupiedSeats}/${s.maxSeats} seats</div>
          </div>
          ${s.showScarcityBadge ? '<span class="scarcity-badge">IN DEMAND</span>' : ''}
        </button>`,
      )
      .join('');

    grid.querySelectorAll<HTMLButtonElement>('[data-spec]').forEach((btn) => {
      btn.addEventListener('click', () => {
        state.obSpecialty = btn.dataset.spec as CraftSpecialty;
        renderOnboardingStep();
      });
    });
  }

  if (state.obStep === 3) {
    const grid = el('ob-aesthetic-grid');
    grid.innerHTML = AESTHETICS.map(
      (a) => `
      <button type="button" class="choice-card ${state.obAesthetic === a.id ? 'selected' : ''}" data-aes="${a.id}">
        <div>
          <strong>${escapeHtml(a.label)}</strong>
          <div class="muted">${escapeHtml(a.desc)}</div>
        </div>
      </button>`,
    ).join('');

    grid.querySelectorAll<HTMLButtonElement>('[data-aes]').forEach((btn) => {
      btn.addEventListener('click', () => {
        state.obAesthetic = btn.dataset.aes as AestheticTag;
        renderOnboardingStep();
      });
    });
  }

  if (state.obStep === 4) {
    const vacantPlots = state.map?.plots.filter((p) => !p.ownerResidentId) ?? [];
    if (state.obPlotId === null && vacantPlots.length > 0) {
      state.obPlotId = vacantPlots[0].plotId;
    }

    const container = el('ob-vacant-plots');
    if (vacantPlots.length === 0) {
      container.innerHTML =
        '<div class="muted" style="grid-column: 1 / -1">All 50 plots are currently occupied. Submitting will place you atomically on the FIFO Priority Waitlist.</div>';
    } else {
      container.innerHTML = vacantPlots
        .map((p) => {
          const cov = state.map?.activeCovenants.find((c) => c.plotIds.includes(p.plotId));
          return `
          <button type="button" class="plot-pick-btn ${state.obPlotId === p.plotId ? 'selected' : ''}" data-pid="${p.plotId}">
            <strong>Plot #${String(p.plotId).padStart(2, '0')}</strong>
            <div class="muted">${escapeHtml(cov?.districtName ?? 'Open Street')} · (${p.x}, ${p.y})</div>
          </button>`;
        })
        .join('');

      container.querySelectorAll<HTMLButtonElement>('[data-pid]').forEach((btn) => {
        btn.addEventListener('click', () => {
          state.obPlotId = Number(btn.dataset.pid);
          renderOnboardingStep();
        });
      });
    }
  }
}

// ── Mode Switching & Refresh Loops ──────────────────────────────────────────────────────────

async function enterResidentMode(residentId: string, issuedAccessToken?: string | null): Promise<void> {
  try {
    // Reconnect cleanly with a verified signed JWT bound to this resident's human identity
    await client.disconnectResidentHub();
    if (issuedAccessToken) {
      client.setAccessToken(issuedAccessToken);
      window.localStorage.setItem('d50_access_token', issuedAccessToken);
    } else {
      const savedResident = window.localStorage.getItem('d50_resident_id');
      const savedToken = window.localStorage.getItem('d50_access_token');
      if (savedResident === residentId && savedToken) {
        client.setAccessToken(savedToken);
      } else {
        const session = await client.createResidentSession(residentId);
        window.localStorage.setItem('d50_access_token', session.accessToken);
      }
    }

    await client.connectResidentHub(state.shardId);
    state.mode = 'resident';
    state.resident = await client.getResidentSnapshot(residentId);
    window.localStorage.setItem('d50_resident_id', residentId);
    await client.recordCheckin(residentId);
    await refreshResidentState();
    renderTopBar();
    renderInspector();
    showToast(`Signed in via JWT + SignalR MessagePack as ${state.resident.displayName}`);
  } catch (err) {
    showToast(`Could not enter Resident Mode: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function enterSpectatorMode(): Promise<void> {
  state.mode = 'spectator';
  await client.disconnectResidentHub();
  el('chat-drawer').classList.add('hidden');
  renderTopBar();
  renderSpectatorPanel();
}

async function refreshResidentState(): Promise<void> {
  if (!state.resident) return;
  const [snap, escalations, notifs] = await Promise.all([
    client.getResidentSnapshot(state.resident.residentId),
    client.getPendingEscalations(state.resident.residentId),
    client.fetchNotifications(state.resident.userId),
  ]);
  state.resident = snap;
  state.escalations = escalations;
  state.notifications = notifs;
  renderResidentPanel();
  renderNotifications();
  renderTopBar();
}

async function refreshMapAndTimelapse(): Promise<void> {
  const [map, timelapse, waitlistCount] = await Promise.all([
    client.fetchSpectatorSnapshot(state.shardId),
    client.fetchTimelapse(state.shardId),
    client.fetchWaitlistCount(state.shardId),
  ]);

  state.map = map;
  state.timelapse = timelapse;
  state.waitlistCount = waitlistCount;
  if (!state.tlPlaying) {
    state.tlIndex = timelapse.deltas.length;
  }

  renderer.updateSnapshot(map);
  renderTopBar();
  renderSpectatorPanel();
  renderTimelapseControls();
}

// ── DOM Event Wiring ────────────────────────────────────────────────────────────────────────

function bindUiEvents(): void {
  el('btn-zoom-in').addEventListener('click', () => renderer.zoomBy(1.2));
  el('btn-zoom-out').addEventListener('click', () => renderer.zoomBy(0.83));
  el('btn-zoom-reset').addEventListener('click', () => renderer.resetCamera());

  el('btn-toggle-covenants').addEventListener('click', () => {
    state.showCovenants = !state.showCovenants;
    renderer.setShowCovenants(state.showCovenants);
    el('btn-toggle-covenants').classList.toggle('active', state.showCovenants);
  });

  el('btn-close-inspector').addEventListener('click', () => {
    state.selected = null;
    renderer.setSelection(null, null);
    renderInspector();
  });

  el('btn-close-chat').addEventListener('click', () => {
    state.activeChatZoneId = null;
    el('chat-drawer').classList.add('hidden');
  });

  el('btn-notifications').addEventListener('click', () => {
    el('notif-drawer').classList.toggle('hidden');
    renderNotifications();
  });

  el('btn-close-notif').addEventListener('click', () => el('notif-drawer').classList.add('hidden'));

  el('btn-mode-spectator').addEventListener('click', () => void enterSpectatorMode());
  el('btn-mode-resident').addEventListener('click', async () => {
    if (state.resident) {
      await enterResidentMode(state.resident.residentId);
      return;
    }
    const demo = await client.fetchDemoResident(state.shardId);
    if (demo) {
      await enterResidentMode(demo.residentId);
    } else {
      await openOnboardingModal();
    }
  });

  el('btn-demo-resident').addEventListener('click', async () => {
    const demo = await client.fetchDemoResident(state.shardId);
    if (demo) {
      await enterResidentMode(demo.residentId);
    } else {
      showToast('No demo resident seeded; claim a Founding Seat to begin.');
    }
  });

  el('btn-claim-seat').addEventListener('click', () => void openOnboardingModal());
  el('btn-spectator-claim').addEventListener('click', () => void openOnboardingModal());
  el('btn-close-onboard').addEventListener('click', () => el('onboarding-modal').classList.add('hidden'));

  // Sliders live labels
  el<HTMLInputElement>('ob-noise').addEventListener('input', (e) => {
    el('ob-noise-val').textContent = (e.target as HTMLInputElement).value;
  });
  el<HTMLInputElement>('ob-green').addEventListener('input', (e) => {
    el('ob-green-val').textContent = `${(e.target as HTMLInputElement).value}%`;
  });

  el('btn-ob-back').addEventListener('click', () => {
    state.obStep = Math.max(1, state.obStep - 1);
    renderOnboardingStep();
  });

  el('btn-ob-next').addEventListener('click', () => {
    if (state.obStep === 1 && !el<HTMLInputElement>('ob-resident-alias').value.trim()) {
      el('ob-error').textContent = 'Please enter a Resident Handle / Alias.';
      el('ob-error').classList.remove('hidden');
      return;
    }
    el('ob-error').classList.add('hidden');
    state.obStep = Math.min(4, state.obStep + 1);
    renderOnboardingStep();
  });

  el<HTMLFormElement>('onboarding-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const displayName = el<HTMLInputElement>('ob-resident-alias').value.trim();
    if (!displayName) return;

    const userId = `human-${displayName.toLowerCase().replace(/[^a-z0-9]+/g, '-')}-${Math.floor(1000 + Math.random() * 9000)}`;
    const admission = await client.submitOnboarding(state.shardId, {
      userId,
      displayName,
      specialty: state.obSpecialty,
      aesthetic: state.obAesthetic,
      preferredPlotId: state.obPlotId ?? 1,
      standingOrder: el<HTMLTextAreaElement>('ob-standing-order').value.trim(),
      socialCadence: Number(el<HTMLInputElement>('ob-social').value) / 100,
      conflictTolerance: Number(el<HTMLInputElement>('ob-conflict').value) / 100,
      maxNoiseTolerance: Number(el<HTMLInputElement>('ob-noise').value),
      minGreenRatio: Number(el<HTMLInputElement>('ob-green').value) / 100,
    });

    el('onboarding-modal').classList.add('hidden');
    await refreshMapAndTimelapse();

    if (admission.seatGranted && admission.assignedResidentId) {
      showToast(`Welcome to District 50! ${admission.message ?? ''}`);
      await enterResidentMode(admission.assignedResidentId, admission.accessToken);
    } else {
      showToast(admission.message ?? `Added to Waitlist (#${admission.waitlistPosition ?? 1}).`);
    }
  });

  // Daily steering directive submit (<= 3/day)
  el<HTMLFormElement>('directive-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!state.resident) return;
    const input = el<HTMLInputElement>('directive-input');
    const text = input.value.trim();
    if (!text) return;

    const feedback = el('directive-feedback');
    const res = await client.submitDirective(state.resident.residentId, text);
    feedback.classList.remove('hidden', 'error');
    if (res.succeeded) {
      input.value = '';
      feedback.textContent = 'Directive stored (< 50 ms). Agent will incorporate on next deliberation.';
      await refreshResidentState();
    } else {
      feedback.classList.add('error');
      feedback.textContent = res.message ?? 'Could not submit directive.';
    }
  });

  // Stage 2 human chat send (FR-09)
  el<HTMLFormElement>('chat-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (!state.resident || !state.activeChatZoneId) return;
    const input = el<HTMLInputElement>('chat-input');
    const body = input.value.trim();
    if (!body) return;

    const feedback = el('chat-feedback');
    const res = await client.postLandmarkChat(state.shardId, state.activeChatZoneId, state.resident.userId, body);
    if (res.succeeded) {
      input.value = '';
      feedback.classList.add('hidden');
    } else {
      feedback.classList.remove('hidden');
      feedback.classList.add('error');
      feedback.textContent = res.message ?? 'Message blocked.';
    }
  });

  // Timelapse controls (FR-08)
  el('btn-tl-play').addEventListener('click', toggleTimelapsePlay);
  el('btn-tl-speed').addEventListener('click', () => {
    state.tlSpeed = state.tlSpeed === 1 ? 2 : state.tlSpeed === 2 ? 4 : 1;
    renderTimelapseControls();
  });
  el('btn-tl-live').addEventListener('click', () => {
    stopTimelapse();
    applyTimelapseStep(state.timelapse?.deltas.length ?? 0);
  });
  el<HTMLInputElement>('tl-scrubber').addEventListener('input', (e) => {
    stopTimelapse();
    applyTimelapseStep(Number((e.target as HTMLInputElement).value));
  });

  // Live Playtest Controls (Dev Tempo)
  el('btn-run-agent-turn').addEventListener('click', async () => {
    if (!state.resident) return;
    const logEl = el('agent-turn-log');
    try {
      const outcome = await client.runDevAgentTurn(state.shardId, state.resident.residentId);
      logEl.textContent = `${outcome.actionTaken}: ${outcome.summary}`;
      logEl.classList.remove('hidden', 'error');
      if (!outcome.succeeded) logEl.classList.add('error');

      await refreshMapAndTimelapse();
      await refreshResidentState();

      if (state.resident.ownedPlotId && state.map) {
        const myPlot = state.map.plots.find((p) => p.plotId === state.resident?.ownedPlotId);
        if (myPlot) {
          renderer.pulseHighlight(myPlot.x, myPlot.y, myPlot.width, myPlot.height, outcome.actionTaken);
        }
      }
      showToast(outcome.summary);
    } catch (err) {
      logEl.textContent = err instanceof Error ? err.message : 'Agent turn failed.';
      logEl.classList.remove('hidden');
      logEl.classList.add('error');
    }
  });

  const advanceHandler = async (ticks: number, label: string) => {
    try {
      const updatedMap = await client.advanceDevTicks(state.shardId, ticks);
      state.map = updatedMap;
      renderer.updateSnapshot(updatedMap);
      syncSelectionFromMap();
      await refreshMapAndTimelapse();
      if (state.mode === 'resident') {
        await refreshResidentState();
      }
      showToast(`Fast-forwarded ${label} (+${ticks} world ticks).`);
    } catch (err) {
      showToast(`Advance failed: ${err instanceof Error ? err.message : ''}`);
    }
  };

  el('btn-adv-1h').addEventListener('click', () => void advanceHandler(4, '+1 in-game hour'));
  el('btn-adv-4h').addEventListener('click', () => void advanceHandler(16, '+4 in-game hours'));
}

// ── Boot ────────────────────────────────────────────────────────────────────────────────────

async function bootstrap(): Promise<void> {
  await renderer.init();
  bindUiEvents();

  try {
    state.tempo = await client.fetchTempo(state.shardId);
    await refreshMapAndTimelapse();

    // Auto-reconnect previously active resident across refreshes if still seated
    const savedResidentId = window.localStorage.getItem('d50_resident_id');
    if (savedResidentId && state.map?.plots.some((p) => p.ownerResidentId === savedResidentId)) {
      await enterResidentMode(savedResidentId);
    }
  } catch (err) {
    showToast(`Connecting to District 50 Silo failed — start District50.Silo on port 5000. (${err instanceof Error ? err.message : ''})`);
  }

  // Spectator CDN polling every 3s (zero Silo WebSocket load — FR-10, ADR-004)
  window.setInterval(() => {
    if (state.mode === 'spectator' && !state.tlPlaying) {
      void refreshMapAndTimelapse();
    }
  }, 3000);
}

void bootstrap();
