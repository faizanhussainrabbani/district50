import './styles.css';
import { District50Client } from './api';
import { IsometricMapRenderer, LightMode, MapSetting, SelectionEvent, formatLandmarkTitle } from './iso/IsometricMapRenderer';
import { sound } from './sound';
import {
  AestheticTag,
  AgentSpeechEvent,
  CivicSeasonState,
  CraftSpecialty,
  HumanEscalation,
  LandmarkChatMessage,
  LandmarkSnapshot,
  MapSnapshot,
  MorningGazette,
  NeighborSpark,
  PlotSnapshot,
  ResidentDirectoryEntry,
  ResidentSnapshot,
  ResourceType,
  ServerStackMeta,
  SpecialtyAvailability,
  TempoInfo,
  TimelapseDelta,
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

const RESOURCE_META: Record<ResourceType, { label: string; icon: string }> = {
  TIMBER: { label: 'Timber', icon: '🪵' },
  STONE: { label: 'Stone', icon: '🪨' },
  FLORA: { label: 'Flora', icon: '🌿' },
  ACOUSTICS: { label: 'Acoustics', icon: '🎵' },
  TRANSIT_KIT: { label: 'Transit', icon: '🚋' },
};

const SPECIALTY_PRODUCTION: Record<CraftSpecialty, string> = {
  TIMBERCRAFT: 'Timbercraft (+1 Timber / hr)',
  MASONRY: 'Masonry (+1 Stone / hr)',
  LANDSCAPING: 'Landscaping (+1 Flora / hr)',
  ACOUSTICS_VENUES: 'Acoustics (+1 Acoustics / hr)',
  URBAN_LOGISTICS: 'Urban Logistics (+1 Transit / hr)',
};

interface ActivityItem {
  id: string;
  icon: string;
  text: string;
  sub: string;
  fresh?: boolean;
}

interface AppState {
  shardId: string;
  mode: 'spectator' | 'resident';
  activeTab: 'agent' | 'economy' | 'social';
  devOpen: boolean;
  connected: boolean;
  stackMeta: ServerStackMeta | null;
  map: MapSnapshot | null;
  directoryByResident: Map<string, ResidentDirectoryEntry>;
  directoryByUser: Map<string, ResidentDirectoryEntry>;
  tempo: TempoInfo | null;
  timelapse: TimelapseResponse | null;
  resident: ResidentSnapshot | null;
  season: CivicSeasonState | null;
  gazette: MorningGazette | null;
  sparks: NeighborSpark[];
  lastAgentVoice: { speaker: string; thought: string; thinking?: boolean } | null;
  recentSpeech: AgentSpeechEvent[];
  recentDeltas: Partial<Record<ResourceType, number>>;
  localActivity: ActivityItem[];
  escalations: HumanEscalation[];
  notifications: UserNotification[];
  specialties: SpecialtyAvailability[];
  waitlistCount: number;
  activeChatZoneId: string | null;
  chatMessages: LandmarkChatMessage[];
  selected: SelectionEvent | null;
  showCovenants: boolean;
  tlPlaying: boolean;
  tlSpeed: 1 | 2 | 4;
  tlIndex: number;
  obStep: number;
  obSpecialty: CraftSpecialty;
  obAesthetic: AestheticTag;
  obPlotId: number | null;
}

const state: AppState = {
  shardId: DEFAULT_SHARD_ID,
  mode: 'spectator',
  activeTab: 'agent',
  devOpen: new URLSearchParams(window.location.search).get('dev') === '1',
  connected: true,
  stackMeta: null,
  map: null,
  directoryByResident: new Map(),
  directoryByUser: new Map(),
  tempo: null,
  timelapse: null,
  resident: null,
  season: null,
  gazette: null,
  sparks: [],
  lastAgentVoice: null,
  recentSpeech: [],
  recentDeltas: {},
  localActivity: [],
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

function createSessionUuid(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  const bytes = new Uint8Array(16);
  if (typeof crypto !== 'undefined' && typeof crypto.getRandomValues === 'function') {
    crypto.getRandomValues(bytes);
  } else {
    for (let i = 0; i < bytes.length; i++) {
      bytes[i] = Math.floor(Math.random() * 256);
    }
  }
  // RFC 4122 version 4 UUID (8-4-4-4-12) — valid for .NET Guid deserialization even over plain HTTP LAN IPs
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20, 32)}`;
}

let playtestSessionId = createSessionUuid();
let playtestSessionResidentId: string | null = null;

function formatCpRefillLabel(): string {
  const hour = Math.max(0, Math.min(23, Math.trunc(state.tempo?.cpRefillUtcHour ?? 0)));
  return `${String(hour).padStart(2, '0')}:00 UTC`;
}

async function emitPlaytestHeartbeat(residentId: string): Promise<void> {
  if (playtestSessionResidentId !== residentId) {
    playtestSessionId = createSessionUuid();
    playtestSessionResidentId = residentId;
  }
  const confirmedId = await client.sendHeartbeat(residentId, playtestSessionId);
  if (confirmedId && playtestSessionResidentId === residentId) {
    playtestSessionId = confirmedId;
  }
}

function isDevUiVisible(): boolean {
  return Boolean(state.tempo?.devPlaytestEnabled && !state.tempo?.hideDevControlsInUi);
}

function isScriptedDilemmasEnabled(): boolean {
  return state.tempo?.scriptedDilemmasEnabled !== false;
}

function isPlotOpenForWave(plotId: number): boolean {
  const allowed = state.tempo?.allowedPlotIds;
  return !allowed || allowed.length === 0 || allowed.includes(plotId);
}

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

function formatEnum(val: string): string {
  return val
    .toLowerCase()
    .split('_')
    .map((w) => w.charAt(0).toUpperCase() + w.slice(1))
    .join(' ');
}

function shortName(displayName: string): string {
  const idx = displayName.indexOf('#');
  return idx > 1 ? displayName.slice(0, idx).trim() : displayName.trim();
}

function resolveResidentName(residentId: string | null | undefined, keepNumber = false): string {
  if (!residentId) return 'Neighbor';
  const entry = state.directoryByResident.get(residentId);
  if (entry) return keepNumber ? entry.displayName : shortName(entry.displayName);
  const m = residentId.match(/res-[^-]+-[^-]+-(\d+)/);
  return m ? `Neighbor #${m[1]}` : 'Neighbor';
}

function resolveUserName(userId: string): string {
  const entry = state.directoryByUser.get(userId);
  if (entry) return shortName(entry.displayName);
  if (state.resident?.userId === userId) return shortName(state.resident.displayName);
  const m = userId.match(/founding-(\d+)/i);
  if (m) return `Founder #${m[1]}`;
  return userId.replace(/^human-/i, '').replace(/-\d{4}$/, '');
}

function formatBlueprintLabel(bpId: string | null | undefined): string {
  if (!bpId) return 'Vacant Pad';
  if (bpId.startsWith('LM_')) return formatLandmarkTitle('', bpId);
  return bpId
    .replace(/^RES_T\d_/, '')
    .replace(/^ROAD_T\d_/, '')
    .toLowerCase()
    .split('_')
    .map((w) => w.charAt(0).toUpperCase() + w.slice(1))
    .join(' ');
}

function formatResourceLabel(res: string): string {
  const meta = RESOURCE_META[res as ResourceType];
  return meta ? meta.label : formatEnum(res);
}

function formatTickClock(tick: number): string {
  const day = Math.floor(tick / 96) + 1;
  const mins = (tick % 96) * 15;
  const hh = String(Math.floor(mins / 60)).padStart(2, '0');
  const mm = String(mins % 60).padStart(2, '0');
  return `Day ${day} · ${hh}:${mm}`;
}

function humanizeDeltaEvent(evt: TimelapseDelta): ActivityItem {
  const actor = resolveResidentName(evt.actorId);
  const sub = formatTickClock(evt.tickNumber);
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  let data: Record<string, any> = {};
  try {
    data = JSON.parse(evt.deltaJson) as Record<string, unknown>;
  } catch {
    // fallback
  }

  const kind = evt.eventType.toUpperCase();
  if (kind.includes('TRADE')) {
    const partner = resolveResidentName(data.target_resident_id ?? data.targetResidentId);
    const oQty = data.offer_qty ?? data.offerQty ?? '?';
    const oRes = formatResourceLabel(String(data.offer_resource ?? data.offerResource ?? 'TIMBER'));
    const rQty = data.request_qty ?? data.requestQty ?? '?';
    const rRes = formatResourceLabel(String(data.request_resource ?? data.requestResource ?? 'STONE'));
    return {
      id: `evt-${evt.eventSeq}`,
      icon: '🤝',
      text: `${actor} traded ${oQty} ${oRes} to ${partner} for ${rQty} ${rRes}`,
      sub,
    };
  }
  if (kind === 'BUILD_COMPLETED') {
    const pid = data.plotId ?? data.PlotId ?? '?';
    const tier = data.tier ?? data.Tier ?? 1;
    const bp = formatBlueprintLabel(data.blueprintId ?? data.BlueprintId);
    return {
      id: `evt-${evt.eventSeq}`,
      icon: '🏡',
      text: `${actor} completed Tier ${tier} ${bp} on Plot #${pid}`,
      sub,
    };
  }
  if (kind === 'BUILD_STARTED') {
    const pid = data.plotId ?? data.PlotId ?? '?';
    const bp = formatBlueprintLabel(data.blueprintId ?? data.BlueprintId);
    return {
      id: `evt-${evt.eventSeq}`,
      icon: '🔨',
      text: `${actor} broke ground on ${bp} at Plot #${pid}`,
      sub,
    };
  }
  if (kind === 'LANDMARK_COMPLETED') {
    const zone = String(data.landmarkZoneId ?? data.LandmarkZoneId ?? 'LM');
    const name = formatLandmarkTitle(zone, data.blueprintId ?? data.BlueprintId ?? null);
    return {
      id: `evt-${evt.eventSeq}`,
      icon: '★',
      text: `${name} (${zone}) opened — Stage 2 human chat unlocked`,
      sub,
    };
  }
  if (kind === 'LANDMARK_STARTED') {
    const zone = String(data.landmarkZoneId ?? data.LandmarkZoneId ?? 'LM');
    const name = formatLandmarkTitle(zone, data.blueprintId ?? data.BlueprintId ?? null);
    return {
      id: `evt-${evt.eventSeq}`,
      icon: '🏗',
      text: `Neighbors broke ground on ${name} (${zone})`,
      sub,
    };
  }
  if (kind === 'PLOT_CLAIMED') {
    const pid = data.plotId ?? data.PlotId ?? '?';
    return {
      id: `evt-${evt.eventSeq}`,
      icon: '🌱',
      text: `${actor} moved into Plot #${pid}`,
      sub,
    };
  }
  if (kind.includes('ROAD')) {
    return {
      id: `evt-${evt.eventSeq}`,
      icon: '🛣',
      text: `Neighbors upgraded a shared avenue`,
      sub,
    };
  }
  if (kind.includes('ZONING') || kind.includes('COVENANT')) {
    return {
      id: `evt-${evt.eventSeq}`,
      icon: '📜',
      text: `Neighborhood ratified a micro-zoning covenant`,
      sub,
    };
  }

  return {
    id: `evt-${evt.eventSeq}`,
    icon: '✨',
    text: `${actor} · ${formatEnum(evt.eventType)}`,
    sub,
  };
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
    const pill = el<HTMLElement>('latency-pill');
    pill.textContent = `${ms.toFixed(1)} ms`;
    pill.title = `Last op (${op}): ${ms.toFixed(2)} ms · SLA P95 < 50 ms`;
  },
  onStackMeta: (meta) => {
    state.stackMeta = meta;
    el('dev-stack-badge').textContent = `Stack: ${meta.storage} · ${meta.embeddings} · ${meta.planner}`;
  },
  onMapPush: (map) => {
    state.connected = true;
    state.map = map;
    renderer.updateSnapshot(map);
    renderTopBar();
    renderContextDock();
    syncSelectionFromMap();
    if (state.mode === 'resident' && state.resident) {
      void refreshResidentState();
    }
    void client.fetchTimelapse(state.shardId).then((tl) => {
      state.timelapse = tl;
      if (!state.tlPlaying) state.tlIndex = tl.deltas.length;
      renderTimelapseControls();
      renderActivityFeeds();
    });
  },
  onLandmarkChatPush: (msg) => {
    if (state.activeChatZoneId === msg.landmarkZoneId) {
      state.chatMessages.push(msg);
      renderChatMessages();
      sound.playPop();
    }
  },
  onAgentSpoke: (speech) => {
    state.recentSpeech = [speech, ...state.recentSpeech].slice(0, 20);
    renderer.showSpeechBubble(speech.plotId, speech.displayName, speech.thought, speech.mood);
    sound.playPop();

    // Update live Agent Voice box when our own resident speaks!
    if (state.resident && speech.residentId === state.resident.residentId) {
      state.lastAgentVoice = { speaker: speech.displayName, thought: speech.thought, thinking: false };
      renderAgentVoiceBox();
    }

    state.localActivity.unshift({
      id: `speech-${speech.eventId}`,
      icon: speech.mood === 'RIVALRY' ? '⚡' : speech.mood === 'CELEBRATE' ? '🎉' : '💬',
      text: `${speech.displayName}: "${speech.thought}"`,
      sub: state.map ? formatTickClock(state.map.currentTick) : 'Just now',
      fresh: true,
    });
    state.localActivity = state.localActivity.slice(0, 8);
    renderActivityFeeds();
  },
  onTradeArc: (arc) => {
    renderer.triggerTradeArc(arc.fromPlotId, arc.toPlotId);
    sound.playChime();
  },
  onGazetteReady: (gazette) => {
    if (state.resident && gazette.residentId === state.resident.residentId) {
      state.gazette = gazette;
      state.season = gazette.season;
      renderMorningGazette();
      renderSeasonStrip();
      if (gazette.poweredByGemma4) {
        showToast('Morning Gazette updated by Gemma 4!');
      }
    }
  },
  onSeasonUpdated: (season) => {
    state.season = season;
    renderer.setSeasonVisual(season.theme, season.progressPoints / Math.max(1, season.goalPoints));
    renderSeasonStrip();
    renderContextDock();
  },
});

const tooltip = el<HTMLDivElement>('map-tooltip');
const renderer = new IsometricMapRenderer(el<HTMLDivElement>('canvas-stage'), {
  onSelect: (sel) => {
    state.selected = sel;
    sound.playTap();
    renderContextDock();
  },
  onHover: (hover) => {
    if (!hover.text) {
      tooltip.classList.add('hidden');
      return;
    }
    tooltip.textContent = hover.text;
    tooltip.style.left = `${Math.min(window.innerWidth - 280, hover.clientX + 14)}px`;
    tooltip.style.top = `${Math.max(76, hover.clientY + 14)}px`;
    tooltip.classList.remove('hidden');
  },
});

// ── Top Bar & Unified Context Dock Routing ──────────────────────────────────────────────────

function renderTopBar(): void {
  if (state.map) {
    el('shard-subtitle').textContent = state.map.name;
    el('seat-counter').textContent = `${state.map.occupiedSeats} / ${state.map.maxSeats} Homes`;
    el('clock-pill').textContent = formatTickClock(state.map.currentTick);
  }

  const connPill = el('conn-status-pill');
  connPill.classList.toggle('offline', !state.connected);
  el('conn-status-text').textContent = state.connected ? 'Connected' : 'Reconnecting';

  el('btn-mode-spectator').classList.toggle('active', state.mode === 'spectator');
  el('btn-mode-resident').classList.toggle('active', state.mode === 'resident');

  // Fix auth-state conflict: show Claim Founding Seat ONLY when NOT signed in as a resident
  const isSignedInResident = state.mode === 'resident' && Boolean(state.resident);
  el('btn-claim-seat').classList.toggle('hidden', isSignedInResident);
  el('btn-open-gazette').classList.toggle('hidden', !isSignedInResident);
  const resChip = el('btn-resident-pill');
  resChip.classList.toggle('hidden', !isSignedInResident);
  if (state.resident) {
    el('resident-pill-label').textContent = `${shortName(state.resident.displayName)} · #${state.resident.ownedPlotId ?? '--'}`;
  }

  // Dev drawer transport readout (strictly inside collapsed dev panel!)
  el('dev-transport-val').textContent =
    state.mode === 'resident'
      ? client.isHubConnected
        ? 'JWT · SignalR MsgPack'
        : 'JWT · REST Fast Path'
      : 'CDN Snapshot (3s)';

  if (state.tempo) {
    el('playtest-tempo-label').textContent =
      state.tempo.tempoPreset === 'LIVE_24_MIN_DAY'
        ? `24m/day · ${state.tempo.tickIntervalSeconds}s`
        : '24h/day · 15m';
  }

  const devUiAllowed = isDevUiVisible();
  if (!devUiAllowed) {
    state.devOpen = false;
  }
  el('btn-dev-toggle').classList.toggle('hidden', !devUiAllowed);
  el('dev-drawer').classList.toggle('hidden', !devUiAllowed || !state.devOpen);
  el('btn-dev-toggle').classList.toggle('active', devUiAllowed && state.devOpen);
  el('btn-draw-dilemma').classList.toggle('hidden', !isScriptedDilemmasEnabled());
  const guideRefillEl = document.getElementById('guide-cp-refill');
  if (guideRefillEl) {
    guideRefillEl.textContent = formatCpRefillLabel();
  }

  const unread = state.notifications.filter((n) => !n.isRead).length;
  const badge = el('notif-badge');
  badge.textContent = String(unread);
  badge.classList.toggle('hidden', unread === 0);
}

function renderContextDock(): void {
  const inspecting = Boolean(state.selected);
  el('inspector-view').classList.toggle('hidden', !inspecting);
  el('resident-panel').classList.toggle('hidden', inspecting || state.mode !== 'resident');
  el('spectator-panel').classList.toggle('hidden', inspecting || state.mode !== 'spectator');

  if (inspecting) {
    renderDockedInspector();
  } else if (state.mode === 'resident') {
    renderResidentPanel();
  } else {
    renderSpectatorPanel();
  }
}

function setActiveTab(tab: 'agent' | 'economy' | 'social'): void {
  state.activeTab = tab;
  document.querySelectorAll<HTMLButtonElement>('.dock-tab').forEach((btn) => {
    const active = btn.dataset.tab === tab;
    btn.classList.toggle('active', active);
    btn.setAttribute('aria-selected', String(active));
  });
  el('tab-pane-agent').classList.toggle('hidden', tab !== 'agent');
  el('tab-pane-economy').classList.toggle('hidden', tab !== 'economy');
  el('tab-pane-social').classList.toggle('hidden', tab !== 'social');
}

function syncSelectionFromMap(): void {
  if (!state.selected || !state.map) return;
  if (state.selected.kind === 'plot' && state.selected.plot) {
    const fresh = state.map.plots.find((p) => p.plotId === state.selected?.plot?.plotId);
    if (fresh) {
      state.selected = { kind: 'plot', plot: fresh };
      renderDockedInspector();
    }
  } else if (state.selected.kind === 'landmark' && state.selected.landmark) {
    const fresh = state.map.landmarks.find((l) => l.landmarkZoneId === state.selected?.landmark?.landmarkZoneId);
    if (fresh) {
      state.selected = { kind: 'landmark', landmark: fresh };
      renderDockedInspector();
    }
  }
}

// ── Explore / Spectator Feed ────────────────────────────────────────────────────────────────

function renderSpectatorPanel(): void {
  if (!state.map) return;
  const builtPlots = state.map.plots.filter((p) => p.tier > 0).length;
  const doneLandmarks = state.map.landmarks.filter((l) => l.status === 'COMPLETED').length;
  const vacantSeats = state.map.maxSeats - state.map.occupiedSeats;

  el('spectator-stats').innerHTML = `
    <div class="stat-box"><strong>${builtPlots}</strong><span>Homes</span></div>
    <div class="stat-box"><strong>${doneLandmarks}</strong><span>Landmarks</span></div>
    <div class="stat-box"><strong>${state.map.activeCovenants.length}</strong><span>Districts</span></div>
  `;

  el('spectator-covenants').innerHTML =
    state.map.activeCovenants.length === 0
      ? '<div class="muted">No zoning districts ratified yet.</div>'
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
    .map((l) => {
      const title = formatLandmarkTitle(l.landmarkZoneId, l.blueprintId);
      return `
      <div class="mini-card" data-zone="${escapeHtml(l.landmarkZoneId)}">
        <strong>${escapeHtml(l.landmarkZoneId)} · ${escapeHtml(title)}</strong>
        <div class="muted">${l.status === 'COMPLETED' ? `Open · ${l.coOwners.length} Human Co-Owners` : `Building (${Math.round(l.buildProgress * 100)}%)`}</div>
      </div>`;
    })
    .join('');

  lmContainer.querySelectorAll<HTMLElement>('[data-zone]').forEach((card) => {
    card.addEventListener('click', () => {
      const lm = state.map?.landmarks.find((x) => x.landmarkZoneId === card.dataset.zone);
      if (lm) {
        state.selected = { kind: 'landmark', landmark: lm };
        renderer.setSelection(null, lm.landmarkZoneId);
        renderer.panToLandmark(lm.landmarkZoneId);
        renderContextDock();
      }
    });
  });

  el('spectator-waitlist-note').textContent =
    vacantSeats > 0
      ? `${vacantSeats} Founding 50 homes currently open.`
      : `Neighborhood full (50/50) · ${state.waitlistCount} on waitlist.`;

  renderActivityFeeds();
}

// ── Simplified Concept C House & Landmark Miniatures ────────────────────────────────────────

function getAestheticMiniature(aesthetic?: AestheticTag | string | null): string {
  const normalized = (aesthetic ?? '').toUpperCase();
  if (normalized === 'GARDEN_COTTAGE' || normalized.includes('COTTAGE')) {
    return '/assets/houses/cozy-cottage.jpg';
  }
  if (normalized === 'NEO_BRUTALIST' || normalized.includes('BRUTAL')) {
    return '/assets/houses/brutalist-concrete.jpg';
  }
  if (normalized === 'RETRO_NEON' || normalized.includes('NEON')) {
    return '/assets/houses/retro-neon.jpg';
  }
  return '/assets/houses/minimalist-timber.jpg';
}

function getPlotMiniature(plot: PlotSnapshot): string {
  if (!plot.ownerResidentId) {
    return '/assets/houses/vacant-plot.jpg';
  }
  return getAestheticMiniature(plot.aesthetic);
}

function getLandmarkMiniature(lm: LandmarkSnapshot): string {
  const key = `${lm.landmarkZoneId} ${lm.blueprintId ?? ''}`.toUpperCase();
  if (key.includes('CINEMA') || key.includes('LM-3')) {
    return '/assets/houses/landmark-cinema.jpg';
  }
  if (key.includes('COURT') || key.includes('LM-5')) {
    return '/assets/houses/landmark-court.jpg';
  }
  if (key.includes('CONSERVATORY') || key.includes('BOTANICAL') || key.includes('PARK') || key.includes('LM-2') || key.includes('LM-7')) {
    return '/assets/houses/landmark-conservatory.jpg';
  }
  return '/assets/houses/landmark-pavilion.jpg';
}

function getDaylightPhase(): 'day' | 'dusk' | 'night' {
  const tick = state.map?.currentTick ?? 40;
  const hour = Math.floor(((tick % 96) * 15) / 60);
  if (hour >= 17 && hour <= 20) return 'dusk';
  if (hour >= 21 || hour <= 5) return 'night';
  return 'day';
}

function attachMiniatureTilt(stageEl: HTMLElement, imgEl: HTMLImageElement, baseScale: number): void {
  if (stageEl.dataset.tiltBound === '1') return;
  stageEl.dataset.tiltBound = '1';
  stageEl.addEventListener('pointermove', (ev) => {
    const rect = stageEl.getBoundingClientRect();
    const nx = ((ev.clientX - rect.left) / Math.max(1, rect.width) - 0.5) * 2;
    const ny = ((ev.clientY - rect.top) / Math.max(1, rect.height) - 0.5) * 2;
    const rotY = nx * 5;
    const rotX = -ny * 4;
    imgEl.style.transform = `scale(${(baseScale + 0.04).toFixed(2)}) rotateX(${rotX.toFixed(2)}deg) rotateY(${rotY.toFixed(2)}deg) translateY(-2px)`;
  });
  stageEl.addEventListener('pointerleave', () => {
    imgEl.style.transform = '';
  });
}

function closeHouseShowcase(): void {
  el('house-showcase-modal').classList.add('hidden');
}

function openPlotShowcase(plot: PlotSnapshot): void {
  const ownerEntry = plot.ownerResidentId ? state.directoryByResident.get(plot.ownerResidentId) : undefined;
  const ownerLabel = ownerEntry ? ownerEntry.displayName : resolveResidentName(plot.ownerResidentId, true);
  const covenant = state.map?.activeCovenants.find((c) => c.plotIds.includes(plot.plotId));
  const isVacant = !plot.ownerResidentId;
  const isWaveOpen = isPlotOpenForWave(plot.plotId);
  const daylight = getDaylightPhase();

  const stage = el<HTMLDivElement>('showcase-stage');
  const img = el<HTMLImageElement>('showcase-img');
  stage.dataset.time = daylight;
  img.src = getPlotMiniature(plot);
  img.alt = isVacant ? `Vacant Plot #${plot.plotId}` : `${ownerLabel}'s ${formatEnum(plot.aesthetic ?? 'MINIMALIST_TIMBER')} home`;
  attachMiniatureTilt(stage, img, 1.06);

  const tierPill = el('showcase-tier-pill');
  tierPill.className = `house-pill-tl ${isVacant ? 'vacant' : ''}`;
  tierPill.textContent = isVacant
    ? isWaveOpen
      ? 'Open Plot'
      : 'Reserved · Founding 50'
    : plot.buildProgress < 1
      ? `Tier ${plot.tier} · ${Math.round(plot.buildProgress * 100)}% Built`
      : `Tier ${plot.tier} · Completed`;

  el('showcase-style-pill').textContent = isVacant
    ? isWaveOpen
      ? '7×7 Buildable Lot'
      : 'Future Wave Lot'
    : formatEnum(plot.aesthetic ?? 'MINIMALIST_TIMBER');

  el('showcase-eyebrow').textContent = `PLOT #${String(plot.plotId).padStart(2, '0')} · GRID (${plot.x}, ${plot.y})`;
  el('showcase-title').textContent = isVacant
    ? isWaveOpen
      ? `Vacant Plot #${String(plot.plotId).padStart(2, '0')}`
      : `Reserved · Founding 50 (#${String(plot.plotId).padStart(2, '0')})`
    : ownerLabel;
  el('showcase-subtitle').textContent = isVacant
    ? isWaveOpen
      ? 'A sunlit 7×7 corner in District 50 ready for your autonomous resident and workshop.'
      : 'Reserved for an upcoming Founding 50 wave while the opening cluster settles in.'
    : `${formatBlueprintLabel(plot.blueprintId)} in ${covenant?.districtName ?? 'Open Neighborhood'}.`;

  const metricsEl = el('showcase-metrics');
  metricsEl.innerHTML = isVacant
    ? `
      <div class="showcase-metric"><span>Status</span><strong>${isWaveOpen ? 'Available Now' : 'Reserved · Founding 50'}</strong></div>
      <div class="showcase-metric"><span>District</span><strong>${escapeHtml(covenant?.districtName ?? 'Open Street')}</strong></div>
      <div class="showcase-metric"><span>Footprint</span><strong>7 × 7 Tiles</strong></div>
      <div class="showcase-metric"><span>Founding Cohort</span><strong>${state.map?.occupiedSeats ?? 0} / ${state.map?.maxSeats ?? 50} Homes</strong></div>
    `
    : `
      <div class="showcase-metric"><span>Craft Specialty</span><strong>${escapeHtml(ownerEntry ? formatEnum(ownerEntry.specialty) : 'Neighborhood Artisan')}</strong></div>
      <div class="showcase-metric"><span>Aesthetic Score</span><strong>${plot.aestheticScore} / 100</strong></div>
      <div class="showcase-metric"><span>Home Tier</span><strong>Tier ${plot.tier} · ${Math.round(plot.buildProgress * 100)}%</strong></div>
      <div class="showcase-metric"><span>Zoning District</span><strong>${escapeHtml(covenant?.districtName ?? 'Open Neighborhood')}</strong></div>
    `;

  const quoteEl = el('showcase-quote');
  const recentSpeech = state.recentSpeech.find((s) => s.plotId === plot.plotId);
  if (!isVacant && recentSpeech) {
    quoteEl.textContent = `"${recentSpeech.thought}"`;
    quoteEl.classList.remove('hidden');
  } else {
    quoteEl.classList.add('hidden');
  }

  const actionsEl = el('showcase-actions');
  if (isVacant) {
    actionsEl.innerHTML = `
      ${isWaveOpen ? `<button type="button" id="btn-sc-claim" class="btn btn-primary btn-sm">Claim Plot #${plot.plotId}</button>` : ''}
      <button type="button" id="btn-sc-locate" class="btn btn-ghost btn-sm">⌖ Center on Map</button>
    `;
    if (isWaveOpen) {
      el('btn-sc-claim').addEventListener('click', () => {
        closeHouseShowcase();
        void openOnboardingModal(plot.plotId);
      });
    }
  } else {
    const canSwitch = isDevUiVisible() && plot.ownerResidentId && state.resident?.residentId !== plot.ownerResidentId;
    actionsEl.innerHTML = `
      <button type="button" id="btn-sc-locate" class="btn btn-secondary btn-sm">⌖ Center on Map</button>
      ${canSwitch ? `<button type="button" id="btn-sc-switch" class="btn btn-ghost btn-sm">Switch to ${escapeHtml(shortName(ownerLabel))}</button>` : ''}
    `;
    if (canSwitch && plot.ownerResidentId) {
      const targetId = plot.ownerResidentId;
      el('btn-sc-switch').addEventListener('click', () => {
        closeHouseShowcase();
        state.selected = null;
        void enterResidentMode(targetId);
      });
    }
  }

  el('btn-sc-locate').addEventListener('click', () => {
    closeHouseShowcase();
    renderer.panToPlot(plot.plotId);
  });

  sound.playTap();
  el('house-showcase-modal').classList.remove('hidden');
}

function openLandmarkShowcase(lm: LandmarkSnapshot): void {
  const title = formatLandmarkTitle(lm.landmarkZoneId, lm.blueprintId);
  const currentUserId = state.resident?.userId;
  const isCoOwner =
    Boolean(currentUserId) && lm.coOwners.some((o) => o.userId === currentUserId && o.role === 'CO_OWNER');
  const lmLevel = state.season?.landmarkLevels?.[lm.landmarkZoneId] ?? 1;

  const stage = el<HTMLDivElement>('showcase-stage');
  const img = el<HTMLImageElement>('showcase-img');
  stage.dataset.time = getDaylightPhase();
  img.src = getLandmarkMiniature(lm);
  img.alt = `${title} landmark miniature`;
  attachMiniatureTilt(stage, img, 1.06);

  const tierPill = el('showcase-tier-pill');
  tierPill.className = 'house-pill-tl landmark';
  tierPill.textContent = lm.status === 'COMPLETED' ? `Lv.${lmLevel} · Open Landmark` : `Building · ${Math.round(lm.buildProgress * 100)}%`;
  el('showcase-style-pill').textContent = `${lm.coOwners.length} Human Co-Owners`;

  el('showcase-eyebrow').textContent = `COMMUNAL LANDMARK · ${lm.landmarkZoneId}`;
  el('showcase-title').textContent = title;
  el('showcase-subtitle').textContent =
    lm.status === 'COMPLETED'
      ? 'Co-built by District 50 neighbors as a Stage 2 human-only social hangout.'
      : 'Neighborhood construction is underway — Stage 2 human chat unlocks when complete.';

  el('showcase-metrics').innerHTML = `
    <div class="showcase-metric"><span>Status</span><strong>${escapeHtml(formatEnum(lm.status))}</strong></div>
    <div class="showcase-metric"><span>Landmark Level</span><strong>Level ${lmLevel}</strong></div>
    <div class="showcase-metric"><span>Progress</span><strong>${Math.round(lm.buildProgress * 100)}%</strong></div>
    <div class="showcase-metric"><span>Co-Owners</span><strong>${lm.coOwners.length} Humans</strong></div>
  `;

  const quoteEl = el('showcase-quote');
  if (lm.coOwners.length > 0) {
    const names = lm.coOwners.slice(0, 5).map((o) => resolveUserName(o.userId)).join(' · ');
    quoteEl.textContent = `Co-founded by ${names}${lm.coOwners.length > 5 ? ` +${lm.coOwners.length - 5} more` : ''}`;
    quoteEl.classList.remove('hidden');
  } else {
    quoteEl.classList.add('hidden');
  }

  const actionsEl = el('showcase-actions');
  actionsEl.innerHTML = `
    ${lm.status === 'COMPLETED' && isCoOwner ? `<button type="button" id="btn-sc-chat" class="btn btn-social btn-sm">💬 Open Stage 2 Human Chat</button>` : ''}
    <button type="button" id="btn-sc-locate" class="btn btn-secondary btn-sm">⌖ Center on Map</button>
  `;
  if (lm.status === 'COMPLETED' && isCoOwner) {
    el('btn-sc-chat').addEventListener('click', () => {
      closeHouseShowcase();
      void openLandmarkChat(lm);
    });
  }
  el('btn-sc-locate').addEventListener('click', () => {
    closeHouseShowcase();
    renderer.panToLandmark(lm.landmarkZoneId);
  });

  sound.playTap();
  el('house-showcase-modal').classList.remove('hidden');
}

// ── Docked Contextual Inspector (Replaces Left Floating Panel) ──────────────────────────────

function renderDockedInspector(): void {
  if (!state.selected) return;
  el('btn-close-inspector').textContent = state.mode === 'resident' ? '← Back to My Home' : '← Back to Feed';

  if (state.selected.kind === 'plot' && state.selected.plot) {
    renderPlotInspector(state.selected.plot);
  } else if (state.selected.kind === 'landmark' && state.selected.landmark) {
    renderLandmarkInspector(state.selected.landmark);
  }
}

function renderPlotInspector(plot: PlotSnapshot): void {
  const ownerEntry = plot.ownerResidentId ? state.directoryByResident.get(plot.ownerResidentId) : undefined;
  const ownerLabel = ownerEntry ? ownerEntry.displayName : resolveResidentName(plot.ownerResidentId, true);
  el('inspector-badge').textContent = `PLOT #${String(plot.plotId).padStart(2, '0')} · GRID (${plot.x}, ${plot.y})`;
  el('inspector-title').textContent = plot.ownerResidentId ? ownerLabel : `Vacant Plot #${String(plot.plotId).padStart(2, '0')}`;

  const covenant = state.map?.activeCovenants.find((c) => c.plotIds.includes(plot.plotId));
  const isVacant = !plot.ownerResidentId;
  const isWaveOpen = isPlotOpenForWave(plot.plotId);
  const miniatureUrl = getPlotMiniature(plot);
  const daylight = getDaylightPhase();
  const topPillText = isVacant
    ? isWaveOpen
      ? 'Open Plot'
      : 'Reserved · Founding 50'
    : plot.buildProgress < 1
      ? `Tier ${plot.tier} · ${Math.round(plot.buildProgress * 100)}%`
      : `Tier ${plot.tier} · Built`;
  const bottomPillText = isVacant
    ? isWaveOpen
      ? '7×7 Buildable Lot'
      : 'Reserved for Upcoming Wave'
    : formatEnum(plot.aesthetic ?? 'MINIMALIST_TIMBER');

  const heroHtml = `
    <div id="inspector-hero-stage" class="house-hero-stage" data-time="${daylight}" title="Click for close-up view">
      <img id="inspector-hero-img" class="house-hero-img" src="${miniatureUrl}" alt="${escapeHtml(bottomPillText)} isometric miniature" />
      <span class="house-pill-tl ${isVacant ? 'vacant' : ''}">${escapeHtml(topPillText)}</span>
      <span class="house-pill-bl">${escapeHtml(bottomPillText)}</span>
      <button type="button" id="btn-inspector-expand" class="house-expand-btn" aria-label="Expand House View" title="View house up close">⤢</button>
    </div>
  `;

  const body = el('inspector-body');
  if (isVacant) {
    body.innerHTML = `
      ${heroHtml}
      <p class="muted">${
        isWaveOpen
          ? 'This 7×7 sunlit residential plot is open for a Founding 50 resident.'
          : 'Reserved · Founding 50 — held for upcoming neighborhood waves so the active street stays cozy and close-knit.'
      }</p>
      <div class="kv-row"><span>Status</span><strong>${isWaveOpen ? 'Open Plot' : 'Reserved · Founding 50'}</strong></div>
      <div class="kv-row"><span>Zoning District</span><strong>${escapeHtml(covenant?.districtName ?? 'Open Neighborhood')}</strong></div>
      ${
        isWaveOpen
          ? `<div style="margin-top: 14px"><button id="btn-inspect-claim" class="btn btn-primary" style="width: 100%">Claim Plot #${plot.plotId}</button></div>`
          : ''
      }
    `;
    const stageEl = el<HTMLDivElement>('inspector-hero-stage');
    attachMiniatureTilt(stageEl, el<HTMLImageElement>('inspector-hero-img'), 1.0);
    stageEl.addEventListener('click', () => openPlotShowcase(plot));
    if (isWaveOpen) {
      el('btn-inspect-claim').addEventListener('click', () => openOnboardingModal(plot.plotId));
    }
    return;
  }

  body.innerHTML = `
    ${heroHtml}
    <div class="kv-row"><span>Resident</span><strong>${escapeHtml(ownerLabel)}</strong></div>
    ${ownerEntry ? `<div class="kv-row"><span>Craft Specialty</span><strong>${escapeHtml(formatEnum(ownerEntry.specialty))}</strong></div>` : ''}
    <div class="kv-row"><span>Architecture</span><strong>${escapeHtml(formatEnum(plot.aesthetic ?? 'MINIMALIST_TIMBER'))}</strong></div>
    <div class="kv-row"><span>Home</span><strong>Tier ${plot.tier} · ${escapeHtml(formatBlueprintLabel(plot.blueprintId))}</strong></div>
    <div class="kv-row"><span>Construction</span><strong>${Math.round(plot.buildProgress * 100)}%</strong></div>
    <div class="kv-row"><span>Aesthetic Score</span><strong>${plot.aestheticScore} / 100</strong></div>
    <div class="kv-row"><span>Zoning District</span><strong>${escapeHtml(covenant?.districtName ?? 'None')}</strong></div>
    ${plot.grandfatheredCovenantId ? '<div class="inline-feedback" style="margin-top:8px">Grandfathered under active district covenant.</div>' : ''}
    ${
      isDevUiVisible() && plot.ownerResidentId && state.resident?.residentId !== plot.ownerResidentId
        ? `<div style="margin-top: 14px"><button id="btn-play-as-owner" class="btn btn-secondary" style="width:100%">Switch to ${escapeHtml(shortName(ownerLabel))}</button></div>`
        : ''
    }
  `;

  const stageEl = el<HTMLDivElement>('inspector-hero-stage');
  attachMiniatureTilt(stageEl, el<HTMLImageElement>('inspector-hero-img'), 1.0);
  stageEl.addEventListener('click', () => openPlotShowcase(plot));

  if (isDevUiVisible() && plot.ownerResidentId && state.resident?.residentId !== plot.ownerResidentId) {
    const ownerId = plot.ownerResidentId;
    el('btn-play-as-owner').addEventListener('click', () => {
      state.selected = null;
      void enterResidentMode(ownerId);
    });
  }
}

function renderLandmarkInspector(lm: LandmarkSnapshot): void {
  const title = formatLandmarkTitle(lm.landmarkZoneId, lm.blueprintId);
  el('inspector-badge').textContent = `COMMUNAL LANDMARK · ${lm.landmarkZoneId}`;
  el('inspector-title').textContent = title;

  const currentUserId = state.resident?.userId;
  const isCoOwner =
    Boolean(currentUserId) && lm.coOwners.some((o) => o.userId === currentUserId && o.role === 'CO_OWNER');
  const lmLevel = state.season?.landmarkLevels?.[lm.landmarkZoneId] ?? 1;

  const ownerChips =
    lm.coOwners.length > 0
      ? `<div class="coowner-chips">${lm.coOwners
          .map((o) => `<span class="coowner-chip">${escapeHtml(resolveUserName(o.userId))}</span>`)
          .join('')}</div>`
      : '';

  const body = el('inspector-body');
  body.innerHTML = `
    <div id="inspector-hero-stage" class="house-hero-stage" data-time="${getDaylightPhase()}" title="Click for close-up view">
      <img id="inspector-hero-img" class="house-hero-img" src="${getLandmarkMiniature(lm)}" alt="${escapeHtml(title)} miniature" />
      <span class="house-pill-tl landmark">${lm.status === 'COMPLETED' ? `Lv.${lmLevel} · Open` : `Building ${Math.round(lm.buildProgress * 100)}%`}</span>
      <span class="house-pill-bl">${lm.coOwners.length} Human Co-Owners</span>
      <button type="button" id="btn-inspector-expand" class="house-expand-btn" aria-label="Expand Landmark View" title="View landmark up close">⤢</button>
    </div>
    <div class="kv-row"><span>Status</span><strong>${escapeHtml(formatEnum(lm.status))}</strong></div>
    <div class="kv-row"><span>Progress</span><strong>${Math.round(lm.buildProgress * 100)}%</strong></div>
    <div class="kv-row"><span>Human Co-Owners</span><strong>${lm.coOwners.length}</strong></div>
    ${ownerChips}
    <div style="margin-top: 14px">
      ${
        lm.status === 'COMPLETED' && isCoOwner
          ? `<button id="btn-open-lm-chat" class="btn btn-social" style="width:100%">💬 Open Stage 2 Human Chat</button>`
          : lm.status === 'COMPLETED'
            ? `<div class="muted">Stage 2 human-only chat is private to verified co-owners. Preview Ada #01 to try LM-1 / LM-2 chat.</div>`
            : `<div class="muted">Private human-only chat unlocks automatically when construction finishes.</div>`
      }
    </div>
  `;

  const stageEl = el<HTMLDivElement>('inspector-hero-stage');
  attachMiniatureTilt(stageEl, el<HTMLImageElement>('inspector-hero-img'), 1.0);
  stageEl.addEventListener('click', () => openLandmarkShowcase(lm));

  if (lm.status === 'COMPLETED' && isCoOwner) {
    el('btn-open-lm-chat').addEventListener('click', () => openLandmarkChat(lm));
  }
}

// ── Resident Tabbed Panel (Agent / Economy / Social) ────────────────────────────────────────

function renderResidentPanel(): void {
  const res = state.resident;
  if (!res) return;

  el('res-name').textContent = shortName(res.displayName);
  el('res-plot-label').textContent = `Plot #${res.ownedPlotId ?? '--'}`;
  el('res-cp-val').textContent = `${res.civicEnergy}/10`;
  const refillLabel = formatCpRefillLabel();
  el('res-cp-chip').title = `Daily Civic Energy (refills at ${refillLabel})`;
  const econRefillEl = document.getElementById('econ-cp-refill');
  if (econRefillEl) {
    econRefillEl.textContent = `10 CP/day · Refills at ${refillLabel}`;
  }
  el('res-specialty-tag').textContent = formatEnum(res.specialty);
  el('res-aesthetic-tag').textContent = formatEnum(res.aesthetic);
  el('res-status-tag').textContent = formatEnum(res.status);
  el('res-directive-quota').textContent = `${res.directivesUsedToday} / 3 today`;
  el('econ-specialty-detail').textContent = SPECIALTY_PRODUCTION[res.specialty] ?? formatEnum(res.specialty);

  // Tab Badges
  const cardBadge = el('tab-badge-cards');
  cardBadge.textContent = String(state.escalations.length);
  cardBadge.classList.toggle('hidden', state.escalations.length === 0);

  const hasLowStock = res.inventory.some((i) => i.availableQty <= 6);
  el('tab-badge-low').classList.toggle('hidden', !hasLowStock);

  const myLandmarks = (state.map?.landmarks ?? []).filter(
    (l) => l.status === 'COMPLETED' && l.coOwners.some((o) => o.userId === res.userId && o.role === 'CO_OWNER'),
  );
  const socialBadge = el('tab-badge-social');
  socialBadge.textContent = String(myLandmarks.length);
  socialBadge.classList.toggle('hidden', myLandmarks.length === 0);

  // ── TAB 1: Civic Season Strip + Trade-Off Dilemma Cards ──
  renderSeasonStrip();
  renderAgentVoiceBox();

  el('decision-cards-collapsed').classList.toggle('hidden', state.escalations.length > 0);
  el('decision-cards-expanded').classList.toggle('hidden', state.escalations.length === 0);
  el('res-card-count').textContent = `${state.escalations.length} pending`;

  if (state.escalations.length > 0) {
    const cardsEl = el('decision-cards-list');
    cardsEl.innerHTML = state.escalations
      .map((card) => {
        let title = formatEnum(card.cardType);
        let summary = card.summaryJson;
        let pros: string[] = [];
        let cons: string[] = [];
        let approveLabel = 'Approve';
        let counterLabel = 'Counter';
        let vetoLabel = 'Veto';
        try {
          const parsed = JSON.parse(card.summaryJson) as {
            title?: string;
            summary?: string;
            pros?: string[];
            cons?: string[];
            approveLabel?: string;
            counterLabel?: string;
            vetoLabel?: string;
          };
          if (parsed.title) title = parsed.title;
          if (parsed.summary) summary = parsed.summary;
          if (Array.isArray(parsed.pros)) pros = parsed.pros;
          if (Array.isArray(parsed.cons)) cons = parsed.cons;
          if (parsed.approveLabel) approveLabel = parsed.approveLabel;
          if (parsed.counterLabel) counterLabel = parsed.counterLabel;
          if (parsed.vetoLabel) vetoLabel = parsed.vetoLabel;
        } catch {
          // keep summary
        }

        const chipsHtml =
          pros.length > 0 || cons.length > 0
            ? `<div class="tradeoff-chips">
                 ${pros.map((p) => `<span class="chip-pro">✓ ${escapeHtml(p)}</span>`).join('')}
                 ${cons.map((c) => `<span class="chip-con">⚠ ${escapeHtml(c)}</span>`).join('')}
               </div>`
            : '';

        return `
          <div class="decision-card" data-esc="${escapeHtml(card.escalationId)}">
            <div class="decision-card-head">
              <span class="eyebrow">${escapeHtml(formatEnum(card.cardType))}</span>
              <span class="muted">48h window</span>
            </div>
            <div class="decision-card-title">${escapeHtml(title)}</div>
            <div class="decision-card-summary">${escapeHtml(summary)}</div>
            ${chipsHtml}
            <div class="decision-card-actions">
              <button class="btn btn-sm btn-primary" data-act="APPROVED">${escapeHtml(approveLabel)}</button>
              <button class="btn btn-sm btn-secondary" data-act="COUNTERED">${escapeHtml(counterLabel)}</button>
              <button class="btn btn-sm btn-veto" data-act="REJECTED">${escapeHtml(vetoLabel)}</button>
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
            sound.playCelebrate();
            showToast(
              result.message ??
                (decision === 'APPROVED'
                  ? 'Approved! Neighborhood state & rapport updated.'
                  : `Decision recorded (${formatEnum(decision)}).`),
            );
            state.season = await client.fetchSeason(state.shardId);
            if (state.season) {
              renderer.setSeasonVisual(state.season.theme, state.season.progressPoints / Math.max(1, state.season.goalPoints));
            }
            await refreshMapAndTimelapse();
            await refreshResidentState();
          } else {
            showToast(result.message ?? 'Could not resolve dilemma.');
            btn.disabled = false;
          }
        } catch (err) {
          showToast(`Error: ${err instanceof Error ? err.message : String(err)}`);
          btn.disabled = false;
        }
      });
    });
  }

  // Directives list
  el('res-directives-list').innerHTML = res.activeDirectives
    .slice(-3)
    .reverse()
    .map(
      (d) => `
      <li>
        <span class="eyebrow">${escapeHtml(d.kind === 'STANDING_ORDER' ? 'Standing Order' : 'Steering Note')}</span>
        ${escapeHtml(d.sanitizedText)}
      </li>`,
    )
    .join('');

  // ── TAB 2: 5-Material Barter Ledger + Direct Barter Order (-1 CP) ──
  el('res-inventory-grid').innerHTML = res.inventory
    .map((i) => {
      const meta = RESOURCE_META[i.resource] ?? { label: i.resource, icon: '📦' };
      const pct = Math.min(100, Math.max(0, i.availableQty));
      const isLow = i.availableQty <= 6;
      const delta = state.recentDeltas[i.resource] ?? 0;
      const deltaBadge =
        delta !== 0
          ? `<span class="inv-delta ${delta > 0 ? 'pos' : 'neg'}">${delta > 0 ? `+${delta}` : delta}</span>`
          : '';
      return `
      <div class="inv-cell ${isLow ? 'low-stock' : ''}" title="${meta.label}: ${i.availableQty} / 100${i.escrowedQty > 0 ? ` (${i.escrowedQty} in escrow)` : ''}">
        ${deltaBadge}
        <div class="inv-icon" aria-hidden="true">${meta.icon}</div>
        <div class="inv-qty">${i.availableQty}</div>
        <div class="inv-name">${meta.label}</div>
        <div class="inv-bar"><div class="inv-bar-fill" style="width:${pct}%"></div></div>
        ${i.escrowedQty > 0 ? `<div class="inv-escrow">+${i.escrowedQty} esc</div>` : ''}
      </div>`;
    })
    .join('');

  const specialtyResourceMap: Record<CraftSpecialty, ResourceType> = {
    TIMBERCRAFT: 'TIMBER',
    MASONRY: 'STONE',
    LANDSCAPING: 'FLORA',
    ACOUSTICS_VENUES: 'ACOUSTICS',
    URBAN_LOGISTICS: 'TRANSIT_KIT',
  };
  const ownRes = specialtyResourceMap[res.specialty] ?? 'TIMBER';
  const ownEntry = res.inventory.find((i) => i.resource === ownRes);
  const ownAvail = ownEntry?.availableQty ?? 0;
  const ownMeta = RESOURCE_META[ownRes] ?? { label: ownRes, icon: '🪵' };
  const swapQty = ownAvail >= 60 ? 8 : Math.min(6, ownAvail);
  const canBarter = res.civicEnergy >= 1 && ownAvail >= 2;

  el('quick-barter-prompt').innerHTML =
    canBarter
      ? `Offer <strong>${swapQty} ${ownMeta.label}</strong> (you have ${ownAvail}) for a neighbor's surplus:`
      : res.civicEnergy < 1
        ? `0 / 10 Civic Energy remaining today — refills at ${refillLabel}.`
        : `Need at least 2 ${ownMeta.label} to offer a barter swap.`;

  const barterBtnsEl = el('quick-barter-btns');
  const targets = res.inventory.filter((i) => i.resource !== ownRes);
  barterBtnsEl.innerHTML = targets
    .map((item) => {
      const meta = RESOURCE_META[item.resource] ?? { label: item.resource, icon: '📦' };
      const headroom = 100 - (item.availableQty + item.escrowedQty);
      const effectiveQty = Math.min(swapQty, headroom);
      const disabled = !canBarter || effectiveQty < 2;
      const isNeeded = item.availableQty <= 8;
      return `
        <button type="button" class="barter-btn ${isNeeded ? 'needed' : ''}" data-barter-req="${item.resource}" data-barter-qty="${Math.max(2, effectiveQty)}" ${disabled ? 'disabled' : ''}>
          <span>${meta.icon} ${meta.label}</span>
          <span class="barter-qty-tag">${effectiveQty >= 2 ? `+${effectiveQty}` : 'Full'}</span>
        </button>`;
    })
    .join('');

  barterBtnsEl.querySelectorAll<HTMLButtonElement>('[data-barter-req]').forEach((btn) => {
    btn.addEventListener('click', async () => {
      if (!state.resident) return;
      const reqRes = btn.dataset.barterReq as ResourceType;
      const qty = Number(btn.dataset.barterQty ?? '6');
      const fb = el('quick-barter-feedback');
      btn.disabled = true;
      try {
        const outcome = await client.executeDirectBarter(state.resident.residentId, reqRes, qty);
        fb.textContent = outcome.summary;
        fb.classList.remove('hidden');
        fb.classList.toggle('error', !outcome.succeeded);
        if (outcome.succeeded) {
          sound.playCelebrate();
          if (outcome.resourceDeltas) {
            state.recentDeltas = outcome.resourceDeltas;
            window.setTimeout(() => {
              state.recentDeltas = {};
              if (state.mode === 'resident' && !state.selected) renderResidentPanel();
            }, 6000);
          }
          state.localActivity.unshift({
            id: `barter-${Date.now()}`,
            icon: '🤝',
            text: outcome.summary,
            sub: state.map ? formatTickClock(state.map.currentTick) : 'Just now',
            fresh: true,
          });
          state.localActivity = state.localActivity.slice(0, 8);
          await refreshResidentState();
          await refreshMapAndTimelapse();
          showToast(outcome.summary);
        } else {
          btn.disabled = false;
        }
      } catch (err) {
        fb.textContent = err instanceof Error ? err.message : 'Barter trade failed.';
        fb.classList.remove('hidden');
        fb.classList.add('error');
        btn.disabled = false;
      }
    });
  });

  // ── TAB 3: Neighbor Sparks + Stage 2 Co-Owned Landmark Hangouts + Zoning Districts ──
  renderNeighborSparks();

  const resLmEl = el('res-landmarks-list');
  if (myLandmarks.length === 0) {
    resLmEl.innerHTML =
      '<div class="muted">Complete a 3–5 neighbor landmark to unlock your private Stage 2 human chat room.</div>';
  } else {
    resLmEl.innerHTML = myLandmarks
      .map((lm) => {
        const title = formatLandmarkTitle(lm.landmarkZoneId, lm.blueprintId);
        const lvl = state.season?.landmarkLevels?.[lm.landmarkZoneId] ?? 1;
        const lvlBadge = lvl > 1 ? `<span class="level-pill">Lv.${lvl}</span>` : '';
        const ownerChips = lm.coOwners
          .map((o) => `<span class="coowner-chip">${escapeHtml(resolveUserName(o.userId))}</span>`)
          .join('');
        return `
        <div class="mini-card" data-open-chat="${escapeHtml(lm.landmarkZoneId)}">
          <div style="display:flex;justify-content:space-between;align-items:center;gap:6px">
            <strong>${escapeHtml(lm.landmarkZoneId)} · ${escapeHtml(title)}${lvlBadge}</strong>
            <button type="button" class="btn btn-social btn-sm">Chat</button>
          </div>
          <div class="coowner-chips">${ownerChips}</div>
        </div>`;
      })
      .join('');

    resLmEl.querySelectorAll<HTMLElement>('[data-open-chat]').forEach((card) => {
      card.addEventListener('click', () => {
        const lm = myLandmarks.find((x) => x.landmarkZoneId === card.dataset.openChat);
        if (lm) void openLandmarkChat(lm);
      });
    });
  }

  const covs = state.map?.activeCovenants ?? [];
  el('res-covenants-list').innerHTML =
    covs.length === 0
      ? '<div class="muted">No zoning districts ratified yet.</div>'
      : covs
          .map(
            (c) => `
          <div class="mini-card">
            <strong>${escapeHtml(c.districtName)}</strong>
            <div class="muted">${c.plotIds.length} plots · Max noise ${c.rules.maxNoiseLevel} · Min green ${Math.round(c.rules.minGreenRatio * 100)}%</div>
          </div>`,
          )
          .join('');

  renderActivityFeeds();
}

function renderSeasonStrip(): void {
  const s = state.season;
  if (!s) return;
  const icon = s.theme === 'BLOSSOM_CANOPY' ? '🌸' : '🏮';
  el('season-title').textContent = `${icon} Season ${s.seasonNumber} · ${s.title}`;
  el('season-pts').textContent = `${s.progressPoints} / ${s.goalPoints}`;
  const pct = Math.min(100, Math.max(4, Math.round((s.progressPoints / Math.max(1, s.goalPoints)) * 100)));
  el('season-bar-fill').style.width = `${pct}%`;
}

function renderAgentVoiceBox(): void {
  const box = el('agent-voice-box');
  if (!state.lastAgentVoice) {
    box.classList.add('hidden');
    return;
  }
  box.classList.remove('hidden');
  box.classList.toggle('thinking', Boolean(state.lastAgentVoice.thinking));
  box.innerHTML = `
    <div class="agent-voice-speaker">💬 ${escapeHtml(state.lastAgentVoice.speaker)} ${state.lastAgentVoice.thinking ? '· thinking…' : 'replied'}</div>
    <div>"${escapeHtml(state.lastAgentVoice.thought)}"</div>
  `;
}

function renderNeighborSparks(): void {
  const list = el('res-sparks-list');
  if (state.sparks.length === 0) {
    list.innerHTML = '<div class="muted">As your agent trades and co-builds, your strongest neighbor sparks appear here.</div>';
    return;
  }

  list.innerHTML = state.sparks
    .slice(0, 4)
    .map(
      (sp) => `
      <div class="spark-card">
        <div class="spark-head">
          <strong>${escapeHtml(sp.displayName)} ${sp.plotId ? `<span class="muted">· Plot #${sp.plotId}</span>` : ''}</strong>
          <span class="spark-stage">${sp.rapportPercent}% · ${escapeHtml(sp.stageLabel)}</span>
        </div>
        <div class="spark-rapport-bar"><div class="spark-rapport-fill" style="width:${sp.rapportPercent}%"></div></div>
        <div class="spark-story">${escapeHtml(sp.sharedStory)}</div>
        <div class="spark-foot">
          <span class="muted">${escapeHtml(formatEnum(sp.specialty))}</span>
          ${
            sp.sharedLandmarkZoneId
              ? `<button type="button" class="btn btn-social btn-sm" data-spark-chat="${escapeHtml(sp.sharedLandmarkZoneId)}">Say Hi at ${escapeHtml(sp.sharedLandmarkZoneId)}</button>`
              : sp.plotId
                ? `<button type="button" class="btn btn-ghost btn-sm" data-spark-locate="${sp.plotId}">⌖ Visit Plot</button>`
                : ''
          }
        </div>
      </div>`,
    )
    .join('');

  list.querySelectorAll<HTMLButtonElement>('[data-spark-chat]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const lm = state.map?.landmarks.find((x) => x.landmarkZoneId === btn.dataset.sparkChat);
      if (lm) void openLandmarkChat(lm);
    });
  });

  list.querySelectorAll<HTMLButtonElement>('[data-spark-locate]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const pid = Number(btn.dataset.sparkLocate);
      if (pid) {
        renderer.setSelection(pid, null);
        renderer.panToPlot(pid);
      }
    });
  });
}

function renderMorningGazette(): void {
  const g = state.gazette;
  if (!g) return;
  el('gazette-kicker').textContent = `THE DISTRICT 50 GAZETTE · DAY ${g.dayNumber} DISPATCH`;
  el('gazette-headline').textContent = g.headline;
  el('gazette-ai-pill').textContent = g.poweredByGemma4 ? '✦ Written by Gemma 4' : '✦ Live Edition';

  const beatsEl = el('gazette-highlights');
  beatsEl.innerHTML = g.highlights
    .map((h, i) => {
      const hasTarget = Boolean(h.focusPlotId || h.focusLandmarkZoneId);
      return `
        <div class="gazette-beat">
          <span>${escapeHtml(h.text)}</span>
          ${
            hasTarget
              ? `<button type="button" class="btn btn-ghost btn-sm" data-fly-idx="${i}">⌖ Fly</button>`
              : ''
          }
        </div>`;
    })
    .join('');

  beatsEl.querySelectorAll<HTMLButtonElement>('[data-fly-idx]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const h = g.highlights[Number(btn.dataset.flyIdx)];
      if (!h) return;
      el('gazette-modal').classList.add('hidden');
      sound.playTap();
      if (h.focusLandmarkZoneId) {
        renderer.setSelection(null, h.focusLandmarkZoneId);
        renderer.panToLandmark(h.focusLandmarkZoneId);
      } else if (h.focusPlotId) {
        renderer.setSelection(h.focusPlotId, null);
        renderer.panToPlot(h.focusPlotId);
      }
    });
  });

  el('gazette-focus').innerHTML = `<strong>Today's Focus:</strong> ${escapeHtml(g.suggestedHumanFocus)}`;

  const s = g.season;
  const pct = Math.min(100, Math.round((s.progressPoints / Math.max(1, s.goalPoints)) * 100));
  el('gazette-season-card').innerHTML = `
    <div class="season-head">
      <span class="season-title">🏮 Season ${s.seasonNumber}: ${escapeHtml(s.title)}</span>
      <span class="season-pts">${s.progressPoints} / ${s.goalPoints}</span>
    </div>
    <div class="muted" style="margin-bottom:6px">${escapeHtml(s.description)}</div>
    <div class="season-bar"><div class="season-bar-fill" style="width:${pct}%"></div></div>
  `;
}

async function openMorningGazette(): Promise<void> {
  if (!state.resident) return;
  sound.playChime();
  el('gazette-modal').classList.remove('hidden');
  state.gazette = await client.fetchMorningGazette(state.resident.residentId);
  if (state.gazette) {
    state.season = state.gazette.season;
    renderSeasonStrip();
    renderMorningGazette();
  }
}

function renderActivityFeeds(): void {
  const deltas = state.timelapse?.deltas ?? [];
  const fromTimeline = deltas.slice(-14).reverse().map(humanizeDeltaEvent);
  const combined = [...state.localActivity, ...fromTimeline].slice(0, 18);

  const html =
    combined.length === 0
      ? '<div class="muted">Your neighbors are busy crafting — events will appear here shortly.</div>'
      : combined
          .map(
            (item) => `
        <div class="activity-item ${item.fresh ? 'fresh' : ''}">
          <span class="activity-icon" aria-hidden="true">${item.icon}</span>
          <div class="activity-body">
            <div>${escapeHtml(item.text)}</div>
            <div class="activity-time">${escapeHtml(item.sub)}</div>
          </div>
        </div>`,
          )
          .join('');

  el('activity-feed-list').innerHTML = html;
  el('activity-count-label').textContent = `${combined.length} recent`;
  el('spectator-activity').innerHTML = html;
}

// ── Stage 2 Landmark Human Chat Drawer (FR-09) ──────────────────────────────────────────────

async function openLandmarkChat(lm: LandmarkSnapshot): Promise<void> {
  if (!state.resident) return;
  state.activeChatZoneId = lm.landmarkZoneId;
  const title = formatLandmarkTitle(lm.landmarkZoneId, lm.blueprintId);
  el('chat-title').textContent = `${lm.landmarkZoneId} · ${title}`;
  el('chat-coowners').innerHTML =
    `<strong>Co-owners:</strong> ` +
    lm.coOwners.map((o) => `<span class="coowner-chip">${escapeHtml(resolveUserName(o.userId))}</span>`).join('');

  // Shared-history icebreaker strip turning Stage 2 chat into a warm, natural conversation!
  const iceEl = el('chat-icebreaker');
  const otherSpark = state.sparks.find((s) => s.sharedLandmarkZoneId === lm.landmarkZoneId);
  const starters = [
    `Love how ${title} turned out!`,
    `Should we upgrade ${lm.landmarkZoneId} for the Lantern Festival?`,
    `Anyone up for a craft trade this evening?`,
  ];
  iceEl.classList.remove('hidden');
  iceEl.innerHTML = `
    <div><strong>✨ Shared Spark:</strong> ${escapeHtml(otherSpark ? otherSpark.sharedStory : `You co-founded ${title} together across distinct craft specialties.`)}</div>
    <div class="icebreaker-chips">
      ${starters.map((s) => `<button type="button" class="icebreaker-btn" data-starter="${escapeHtml(s)}">${escapeHtml(s)}</button>`).join('')}
    </div>
  `;
  iceEl.querySelectorAll<HTMLButtonElement>('[data-starter]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const inp = el<HTMLInputElement>('chat-input');
      inp.value = btn.dataset.starter ?? '';
      inp.focus();
    });
  });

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
      const senderLabel = resolveUserName(m.senderUserId);
      return `
        <div class="chat-msg ${mine ? 'mine' : ''}">
          <div class="chat-msg-head">
            <strong>${escapeHtml(senderLabel)}</strong>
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
      showToast(`Reported message from ${resolveUserName(btn.dataset.target!)} to civic moderators.`);
    });
  });

  container.querySelectorAll<HTMLButtonElement>('[data-mute]').forEach((btn) => {
    btn.addEventListener('click', async () => {
      if (!state.resident || !state.activeChatZoneId) return;
      const target = btn.dataset.mute!;
      await client.muteUser(state.resident.userId, target);
      state.chatMessages = state.chatMessages.filter((x) => x.senderUserId !== target);
      renderChatMessages();
      showToast(`Muted ${resolveUserName(target)} in chat.`);
    });
  });
}

// ── Notifications Drawer ────────────────────────────────────────────────────────────────────

function renderNotifications(): void {
  const list = el('notif-list');
  if (state.notifications.length === 0) {
    list.innerHTML = '<div class="muted">No civic alerts yet.</div>';
    return;
  }

  list.innerHTML = state.notifications
    .map(
      (n) => `
      <div class="notif-item ${n.isRead ? '' : 'unread'}" data-nid="${escapeHtml(n.notificationId)}">
        <div class="decision-card-head">
          <span class="eyebrow">${escapeHtml(formatEnum(n.kind))}</span>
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
  // Payload size lives in the Dev drawer only; player bar shows clean event count!
  el('tl-payload-badge').textContent = `${kb} KB / 250 KB`;
  el('tl-event-count').textContent = count === 1 ? '1 recent event' : `${count} recent events`;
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
  const human = humanizeDeltaEvent(evt);
  el('tl-event-label').textContent = `${human.sub} · ${human.text}`;

  if (state.map) {
    try {
      const data = JSON.parse(evt.deltaJson) as { PlotId?: number; plotId?: number; LandmarkZoneId?: string; landmarkZoneId?: string };
      const pid = data.PlotId ?? data.plotId;
      const lmId = data.LandmarkZoneId ?? data.landmarkZoneId;
      if (pid) {
        const plot = state.map.plots.find((p) => p.plotId === pid);
        if (plot) {
          renderer.pulseHighlight(plot.x, plot.y, plot.width, plot.height, human.text);
        }
      } else if (lmId) {
        const lm = state.map.landmarks.find((l) => l.landmarkZoneId === lmId);
        if (lm) {
          renderer.pulseHighlight(lm.x, lm.y, 10, 10, human.text);
        }
      }
    } catch {
      // ignore non-json
    }
  }

  renderTimelapseControls();
}

function toggleTimelapsePlay(): void {
  const deltas = state.timelapse?.deltas ?? [];
  if (deltas.length === 0) {
    showToast('No recent neighborhood events to replay yet.');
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

// ── 3-Minute Behavioral Onboarding Modal ────────────────────────────────────────────────────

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
    const selectedSpec = state.specialties.find((s) => s.specialty === state.obSpecialty);
    if (!selectedSpec || !selectedSpec.isAvailable) {
      const firstOpen = state.specialties.find((s) => s.isAvailable);
      if (firstOpen) {
        state.obSpecialty = firstOpen.specialty;
      }
    }

    const grid = el('ob-specialty-grid');
    grid.innerHTML = state.specialties
      .map(
        (s) => `
        <button type="button" class="choice-card ${state.obSpecialty === s.specialty ? 'selected' : ''}" data-spec="${s.specialty}" ${s.isAvailable ? '' : 'disabled'}>
          <div>
            <strong>${escapeHtml(formatEnum(s.specialty))}</strong>
            <div class="muted">Produces ${escapeHtml(formatResourceLabel(s.producedResource))} · ${s.occupiedSeats}/${s.maxSeats} seats</div>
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
      <button type="button" class="choice-card aesthetic-card ${state.obAesthetic === a.id ? 'selected' : ''}" data-aes="${a.id}">
        <div class="aesthetic-thumb-wrap">
          <img class="aesthetic-thumb" src="${getAestheticMiniature(a.id)}" alt="${escapeHtml(a.label)} miniature" />
        </div>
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
    const vacantPlots = state.map?.plots.filter((p) => !p.ownerResidentId && isPlotOpenForWave(p.plotId)) ?? [];
    if ((state.obPlotId === null || !vacantPlots.some((p) => p.plotId === state.obPlotId)) && vacantPlots.length > 0) {
      state.obPlotId = vacantPlots[0].plotId;
    }

    const container = el('ob-vacant-plots');
    if (vacantPlots.length === 0) {
      const hasWaveFilter = Boolean(state.tempo?.allowedPlotIds && state.tempo.allowedPlotIds.length > 0);
      const waveTag = state.tempo?.waveId ? ` (${escapeHtml(state.tempo.waveId)})` : '';
      container.innerHTML = hasWaveFilter
        ? `<div class="muted" style="grid-column: 1 / -1">All open seats in this wave${waveTag} are currently claimed. Submitting places you on the Priority Waitlist.</div>`
        : '<div class="muted" style="grid-column: 1 / -1">All 50 homes are occupied. Submitting places you on the Priority Waitlist.</div>';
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

    // Render authenticated Resident UI immediately via JWT REST fast-path, then upgrade to SignalR MessagePack!
    state.connected = true;
    state.mode = 'resident';
    state.resident = await client.getResidentSnapshot(residentId);
    window.localStorage.setItem('d50_resident_id', residentId);
    renderer.setHomePlot(state.resident.ownedPlotId);
    await refreshResidentState();

    // Only draw canned rotating dilemmas when explicitly enabled (disabled in playtest waves per B2)
    if (state.escalations.length === 0 && isScriptedDilemmasEnabled()) {
      state.escalations = await client.ensureFreshDilemma(residentId, false);
    }

    void emitPlaytestHeartbeat(residentId);

    renderTopBar();
    renderContextDock();

    // Pop a welcoming live speech bubble above your home plot!
    if (state.resident.ownedPlotId) {
      const greeting =
        state.escalations.length > 0
          ? `Welcome back! I flagged ${state.escalations.length} civic dilemma waiting for your call.`
          : `All quiet on Plot #${state.resident.ownedPlotId} — ready for your next steering note!`;
      renderer.showSpeechBubble(state.resident.ownedPlotId, shortName(state.resident.displayName), greeting, 'FRIENDLY');
    }

    // Upgrade to live SignalR MessagePack push channel asynchronously without blocking instant UI render
    void (async () => {
      try {
        await client.connectResidentHub(state.shardId);
        await client.recordCheckin(residentId);
        renderTopBar();
      } catch {
        // Authenticated HTTP fast-path stays 100% operational even if WebSockets are restricted
      }
    })();

    showToast(`Welcome home, ${shortName(state.resident.displayName)}!`);
  } catch (err) {
    state.connected = false;
    renderTopBar();
    showToast(`Could not sign in: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function enterSpectatorMode(): Promise<void> {
  state.mode = 'spectator';
  await client.disconnectResidentHub();
  el('chat-drawer').classList.add('hidden');
  renderer.setHomePlot(null);
  renderTopBar();
  renderContextDock();
}

async function refreshResidentState(): Promise<void> {
  if (!state.resident) return;
  const [snap, escalations, notifs, sparks, season] = await Promise.all([
    client.getResidentSnapshot(state.resident.residentId),
    client.getPendingEscalations(state.resident.residentId),
    client.fetchNotifications(state.resident.userId),
    client.fetchNeighborSparks(state.resident.residentId),
    client.fetchSeason(state.shardId),
  ]);
  state.resident = snap;
  state.escalations = escalations;
  state.notifications = notifs;
  state.sparks = sparks;
  if (season) {
    state.season = season;
    renderer.setSeasonVisual(season.theme, season.progressPoints / Math.max(1, season.goalPoints));
  }
  renderer.setHomePlot(snap.ownedPlotId);
  renderTopBar();
  renderContextDock();
  renderNotifications();
}

async function refreshDirectory(): Promise<void> {
  const entries = await client.fetchDirectory(state.shardId);
  state.directoryByResident.clear();
  state.directoryByUser.clear();
  for (const e of entries) {
    state.directoryByResident.set(e.residentId, e);
    state.directoryByUser.set(e.userId, e);
  }
  renderer.setDirectory(entries);
}

async function refreshMapAndTimelapse(): Promise<void> {
  const [map, timelapse, waitlistCount] = await Promise.all([
    client.fetchSpectatorSnapshot(state.shardId),
    client.fetchTimelapse(state.shardId),
    client.fetchWaitlistCount(state.shardId),
  ]);

  state.connected = true;
  state.map = map;
  state.timelapse = timelapse;
  state.waitlistCount = waitlistCount;
  if (!state.tlPlaying) {
    state.tlIndex = timelapse.deltas.length;
  }

  renderer.updateSnapshot(map);
  renderTopBar();
  renderContextDock();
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
    sound.playTap();
  });

  // World environment setting (Tabletop vs. Coastal) & Auto Day/Dusk/Twilight cycle
  const updateMapStyleButtons = () => {
    const setting = renderer.getMapSetting();
    const light = renderer.getLightMode();
    el('btn-setting-tabletop').classList.toggle('active', setting === 'tabletop');
    el('btn-setting-coastal').classList.toggle('active', setting === 'coastal');
    const lightLabels: Record<LightMode, string> = {
      auto: '◐ Auto',
      day: '☀ Day',
      dusk: '🌇 Dusk',
      twilight: '☾ Twilight',
    };
    el('btn-light-cycle').textContent = lightLabels[light];
  };

  el('btn-setting-tabletop').addEventListener('click', () => {
    renderer.setMapSetting('tabletop');
    window.localStorage.setItem('d50_map_setting', 'tabletop');
    sound.playTap();
    updateMapStyleButtons();
  });

  el('btn-setting-coastal').addEventListener('click', () => {
    renderer.setMapSetting('coastal');
    window.localStorage.setItem('d50_map_setting', 'coastal');
    sound.playTap();
    updateMapStyleButtons();
  });

  el('btn-light-cycle').addEventListener('click', () => {
    const order: LightMode[] = ['auto', 'day', 'dusk', 'twilight'];
    const cur = renderer.getLightMode();
    const next = order[(order.indexOf(cur) + 1) % order.length];
    renderer.setLightMode(next);
    window.localStorage.setItem('d50_light_mode', next);
    sound.playTap();
    updateMapStyleButtons();
  });

  // Restore saved or URL-specified environment & lighting preference
  const initParams = new URLSearchParams(window.location.search);
  const reqSetting = (initParams.get('setting') ?? window.localStorage.getItem('d50_map_setting')) as MapSetting | null;
  if (reqSetting === 'coastal' || reqSetting === 'tabletop') {
    renderer.setMapSetting(reqSetting);
  }
  const reqLight = (initParams.get('light') ?? window.localStorage.getItem('d50_light_mode')) as LightMode | null;
  if (reqLight === 'auto' || reqLight === 'day' || reqLight === 'dusk' || reqLight === 'twilight') {
    renderer.setLightMode(reqLight);
  }
  updateMapStyleButtons();

  // In-game Player Guide (? Guide) modal controls
  const setGuideTab = (tab: 'basics' | 'start' | 'daily') => {
    document.querySelectorAll<HTMLButtonElement>('.guide-tab').forEach((btn) => {
      const active = btn.dataset.guideTab === tab;
      btn.classList.toggle('active', active);
      btn.setAttribute('aria-selected', String(active));
    });
    el('guide-pane-basics').classList.toggle('hidden', tab !== 'basics');
    el('guide-pane-start').classList.toggle('hidden', tab !== 'start');
    el('guide-pane-daily').classList.toggle('hidden', tab !== 'daily');
  };

  const openGuideModal = (initialTab: 'basics' | 'start' | 'daily' = 'basics') => {
    setGuideTab(initialTab);
    const isSignedIn = state.mode === 'resident' && Boolean(state.resident);
    el('btn-guide-claim').classList.toggle('hidden', isSignedIn);
    el('guide-modal').classList.remove('hidden');
    sound.playTap();
  };

  const closeGuideModal = () => el('guide-modal').classList.add('hidden');

  el('btn-open-guide').addEventListener('click', () => openGuideModal('basics'));
  el('btn-close-guide').addEventListener('click', closeGuideModal);
  el('btn-guide-done').addEventListener('click', closeGuideModal);
  el('btn-guide-claim').addEventListener('click', () => {
    closeGuideModal();
    void openOnboardingModal();
  });
  el('guide-modal').addEventListener('click', (ev) => {
    if (ev.target === el('guide-modal')) {
      closeGuideModal();
    }
  });
  document.querySelectorAll<HTMLButtonElement>('.guide-tab').forEach((btn) => {
    btn.addEventListener('click', () => {
      sound.playTap();
      setGuideTab((btn.dataset.guideTab as 'basics' | 'start' | 'daily') ?? 'basics');
    });
  });

  // Morning Gazette & House Showcase modal controls
  el('btn-open-gazette').addEventListener('click', () => void openMorningGazette());
  el('btn-close-gazette').addEventListener('click', () => el('gazette-modal').classList.add('hidden'));
  el('btn-gazette-dismiss').addEventListener('click', () => el('gazette-modal').classList.add('hidden'));
  el('btn-close-showcase').addEventListener('click', () => closeHouseShowcase());
  el('house-showcase-modal').addEventListener('click', (ev) => {
    if (ev.target === el('house-showcase-modal')) {
      closeHouseShowcase();
    }
  });
  window.addEventListener('keydown', (ev) => {
    if (ev.key === 'Escape') {
      closeHouseShowcase();
      closeGuideModal();
      el('gazette-modal').classList.add('hidden');
    }
  });
  el('btn-gazette-dilemmas').addEventListener('click', async () => {
    el('gazette-modal').classList.add('hidden');
    state.selected = null;
    setActiveTab('agent');
    if (state.resident && state.escalations.length === 0 && isScriptedDilemmasEnabled()) {
      state.escalations = await client.ensureFreshDilemma(state.resident.residentId, false);
    }
    renderContextDock();
  });

  // Cozy Web Audio toggle
  el('btn-sound-toggle').addEventListener('click', () => {
    const on = sound.toggle();
    el('sound-icon').textContent = on ? '🔊' : '🔇';
    el('btn-sound-toggle').title = on ? 'Cozy Soundscape (On)' : 'Cozy Soundscape (Muted)';
  });

  // Draw next Civic Dilemma manually when caught up
  el('btn-draw-dilemma').addEventListener('click', async () => {
    if (!state.resident) return;
    sound.playTap();
    state.escalations = await client.ensureFreshDilemma(state.resident.residentId, true);
    renderContextDock();
    showToast('New civic dilemma arrived from your neighbors!');
  });

  // Tab bar in unified Resident dock
  document.querySelectorAll<HTMLButtonElement>('.dock-tab').forEach((btn) => {
    btn.addEventListener('click', () => {
      setActiveTab((btn.dataset.tab as 'agent' | 'economy' | 'social') ?? 'agent');
    });
  });

  // Dev Tools collapsible drawer
  el('btn-dev-toggle').addEventListener('click', () => {
    state.devOpen = !state.devOpen;
    renderTopBar();
  });
  el('btn-close-dev').addEventListener('click', () => {
    state.devOpen = false;
    renderTopBar();
  });

  // Docked Inspector navigation & Locate on Map
  el('btn-close-inspector').addEventListener('click', () => {
    state.selected = null;
    renderer.setSelection(null, null);
    renderContextDock();
  });

  el('btn-inspector-locate').addEventListener('click', () => {
    if (!state.selected) return;
    if (state.selected.kind === 'plot' && state.selected.plot) {
      renderer.panToPlot(state.selected.plot.plotId);
    } else if (state.selected.kind === 'landmark' && state.selected.landmark) {
      renderer.panToLandmark(state.selected.landmark.landmarkZoneId);
    }
  });

  const locateMyHome = () => {
    if (!state.resident?.ownedPlotId) return;
    renderer.setSelection(state.resident.ownedPlotId, null);
    renderer.panToPlot(state.resident.ownedPlotId);
  };
  el('btn-locate-home').addEventListener('click', locateMyHome);
  el('btn-resident-pill').addEventListener('click', locateMyHome);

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
      showToast('Claim a Founding Seat to begin.');
    }
  });

  el('btn-claim-seat').addEventListener('click', () => void openOnboardingModal());
  el('btn-spectator-claim').addEventListener('click', () => void openOnboardingModal());
  el('btn-dev-claim-new').addEventListener('click', () => void openOnboardingModal());
  el('btn-close-onboard').addEventListener('click', () => el('onboarding-modal').classList.add('hidden'));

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
    await refreshDirectory();
    await refreshMapAndTimelapse();

    if (admission.seatGranted && admission.assignedResidentId) {
      showToast(`Welcome to District 50, ${displayName}!`);
      await enterResidentMode(admission.assignedResidentId, admission.accessToken);
      if (state.resident?.ownedPlotId) {
        renderer.panToPlot(state.resident.ownedPlotId);
      }
    } else {
      showToast(admission.message ?? `Added to Waitlist (#${admission.waitlistPosition ?? 1}).`);
    }
  });

  // Daily steering directive -> immediate non-blocking feedback + live async Gemma 4 speech bubble!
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
      sound.playChime();
      feedback.classList.add('hidden');
      const speaker = shortName(state.resident.displayName);
      state.lastAgentVoice = { speaker, thought: 'Listening & crafting a reply…', thinking: true };
      renderAgentVoiceBox();
      await refreshResidentState();

      // Refresh inventory & speech shortly after steering so any barter follow-through & Gemma 4 reply appear live
      const targetRid = state.resident.residentId;
      window.setTimeout(async () => {
        if (state.resident?.residentId === targetRid) {
          await refreshResidentState();
        }
      }, 1800);
      window.setTimeout(async () => {
        if (state.lastAgentVoice?.thinking) {
          const speeches = await client.fetchRecentSpeech(state.shardId);
          const mine = speeches.find((s) => s.residentId === targetRid);
          if (mine) {
            state.lastAgentVoice = { speaker: mine.displayName, thought: mine.thought, thinking: false };
            renderAgentVoiceBox();
            renderer.showSpeechBubble(mine.plotId, mine.displayName, mine.thought, mine.mood);
          }
        }
      }, 3600);
    } else {
      feedback.classList.add('error');
      feedback.textContent = res.message ?? 'Could not submit steering note.';
    }
  });

  // Stage 2 human chat send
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

  // Timelapse controls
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

  // Dev Playtest Controls (inside collapsible Dev drawer)
  el('btn-run-agent-turn').addEventListener('click', async () => {
    if (!state.resident) {
      showToast('Switch to My Home first to run an agent turn.');
      return;
    }
    const logEl = el('agent-turn-log');
    try {
      const outcome = await client.runDevAgentTurn(state.shardId, state.resident.residentId);
      logEl.textContent = outcome.summary;
      logEl.classList.remove('hidden', 'error');
      if (!outcome.succeeded) logEl.classList.add('error');

      if (outcome.resourceDeltas) {
        state.recentDeltas = outcome.resourceDeltas;
        window.setTimeout(() => {
          state.recentDeltas = {};
          renderContextDock();
        }, 9000);
      }

      if (outcome.succeeded) {
        state.localActivity.unshift({
          id: `local-${Date.now()}`,
          icon: outcome.actionTaken === 'BARTER_TRADE' ? '🤝' : outcome.actionTaken === 'START_BUILD' ? '🔨' : '✨',
          text: outcome.summary,
          sub: formatTickClock(outcome.currentTick),
          fresh: true,
        });
        state.localActivity = state.localActivity.slice(0, 6);
      }

      await refreshMapAndTimelapse();
      await refreshResidentState();

      if (state.resident.ownedPlotId && state.map) {
        const myPlot = state.map.plots.find((p) => p.plotId === state.resident?.ownedPlotId);
        if (myPlot) {
          renderer.pulseHighlight(myPlot.x, myPlot.y, myPlot.width, myPlot.height, outcome.summary);
        }
      }
      showToast(outcome.summary);
    } catch (err) {
      logEl.textContent = err instanceof Error ? err.message : 'Agent turn failed.';
      logEl.classList.remove('hidden');
      logEl.classList.add('error');
    }
  });

  el('btn-trigger-llm').addEventListener('click', async () => {
    if (!state.resident) {
      showToast('Switch to My Home first to trigger Gemma 4.');
      return;
    }
    const logEl = el('agent-turn-log');
    try {
      const res = await client.triggerDeliberation(state.resident.residentId);
      logEl.textContent = `Queued async ${res.planner ?? 'AI'} turn in ${res.enqueuedMs ?? '--'} ms (non-blocking).`;
      logEl.classList.remove('hidden', 'error');
      showToast(`Gemma 4 deliberation queued (${res.enqueuedMs ?? '--'} ms fast path)!`);
    } catch (err) {
      logEl.textContent = err instanceof Error ? err.message : 'Could not queue deliberation.';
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
      showToast(`Fast-forwarded ${label}.`);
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

  const urlParams = new URLSearchParams(window.location.search);
  const initialTab = urlParams.get('tab');
  setActiveTab(initialTab === 'economy' || initialTab === 'social' ? initialTab : 'agent');

  try {
    state.tempo = await client.fetchTempo(state.shardId);
    state.season = await client.fetchSeason(state.shardId);
    if (state.season) {
      renderer.setSeasonVisual(state.season.theme, state.season.progressPoints / Math.max(1, state.season.goalPoints));
    }
    await refreshDirectory();
    await refreshMapAndTimelapse();

    const savedResidentId = window.localStorage.getItem('d50_resident_id');
    if (urlParams.get('demo') === '1') {
      const demo = await client.fetchDemoResident(state.shardId);
      if (demo) {
        await enterResidentMode(demo.residentId);
      }
    } else if (savedResidentId && state.map?.plots.some((p) => p.ownerResidentId === savedResidentId)) {
      await enterResidentMode(savedResidentId);
    }

    if (urlParams.get('gazette') === '1' && state.resident) {
      await openMorningGazette();
    }

    if (urlParams.get('guide') === '1') {
      el('btn-open-guide').click();
    }

    const initialPlotParam = urlParams.get('plot');
    const initialLandmarkParam = urlParams.get('landmark');
    const openShowcaseParam = urlParams.get('showcase') === '1';
    if (initialPlotParam && state.map) {
      const targetPlot = state.map.plots.find((p) => p.plotId === Number(initialPlotParam));
      if (targetPlot) {
        state.selected = { kind: 'plot', plot: targetPlot };
        renderer.setSelection(targetPlot.plotId, null);
        renderer.panToPlot(targetPlot.plotId);
        renderContextDock();
        if (openShowcaseParam) {
          openPlotShowcase(targetPlot);
        }
      }
    } else if (initialLandmarkParam && state.map) {
      const targetLm = state.map.landmarks.find((l) => l.landmarkZoneId === initialLandmarkParam);
      if (targetLm) {
        state.selected = { kind: 'landmark', landmark: targetLm };
        renderer.setSelection(null, targetLm.landmarkZoneId);
        renderer.panToLandmark(targetLm.landmarkZoneId);
        renderContextDock();
        if (openShowcaseParam) {
          openLandmarkShowcase(targetLm);
        }
      }
    } else if (state.map) {
      // N1 Sparse-map framing: focus camera on resident's home, active small-wave cluster, or first open wave plot
      const focusPlotId =
        state.resident?.ownedPlotId ??
        (state.map.occupiedSeats > 0 && state.map.occupiedSeats <= 15
          ? state.map.plots.find((p) => p.ownerResidentId)?.plotId
          : state.tempo?.allowedPlotIds && state.tempo.allowedPlotIds.length > 0
            ? state.tempo.allowedPlotIds[0]
            : null);
      if (focusPlotId) {
        renderer.panToPlot(focusPlotId);
      }
    }
  } catch (err) {
    state.connected = false;
    renderTopBar();
    showToast(`Could not connect to District 50 server. (${err instanceof Error ? err.message : ''})`);
  }

  // Client visibility heartbeat every 30s for playtest check-in telemetry (Playtest Plan §8)
  window.setInterval(() => {
    if (state.mode === 'resident' && state.resident && document.visibilityState === 'visible') {
      void emitPlaytestHeartbeat(state.resident.residentId);
    }
  }, 30000);

  // Gentle living-world ambient neighbor chatter ONLY in demo/scripted mode (never inject fake chatter in real playtests!)
  let ambientIdx = 0;
  const ambientLines = [
    'Fresh Timber planks stacked — anyone trading Flora today?',
    'Loving the warm lanterns along the Botanical Conservatory!',
    'Corner Café espresso patio is buzzing this evening.',
    'Keeping Maple Quiet Quarter peaceful and green.',
    'Anyone backing the Night Market acoustic salon?',
  ];
  window.setInterval(() => {
    if (!state.map || state.tlPlaying || !isScriptedDilemmasEnabled()) return;
    const claimed = state.map.plots.filter((p) => p.ownerResidentId);
    if (claimed.length >= 2) {
      const speakerPlot = claimed[ambientIdx % claimed.length];
      const partnerPlot = claimed[(ambientIdx + 5) % claimed.length];
      const speakerName = resolveResidentName(speakerPlot.ownerResidentId);
      const line = ambientLines[ambientIdx % ambientLines.length];
      renderer.showSpeechBubble(speakerPlot.plotId, speakerName, line, ambientIdx % 3 === 0 ? 'CELEBRATE' : 'FRIENDLY');
      if (ambientIdx % 2 === 1) {
        renderer.triggerTradeArc(speakerPlot.plotId, partnerPlot.plotId);
      }
      ambientIdx++;
    }
  }, 13000);

  window.setInterval(() => {
    if (state.mode === 'spectator' && !state.tlPlaying) {
      void refreshMapAndTimelapse();
    } else if (state.mode === 'resident' && state.resident && !state.tlPlaying) {
      void refreshResidentState();
    }
  }, 12000);
}

void bootstrap();
