import { HubConnection, HubConnectionBuilder, HubConnectionState, LogLevel } from '@microsoft/signalr';
import { MessagePackHubProtocol } from '@microsoft/signalr-protocol-msgpack';
import {
  AestheticTag,
  AgentSpeechEvent,
  AgentTurnOutcome,
  AuthSessionResponse,
  CivicSeasonState,
  CommandResult,
  CraftSpecialty,
  DemoResidentInfo,
  EscalationStatus,
  HumanEscalation,
  LandmarkChatMessage,
  MapSnapshot,
  MorningGazette,
  NeighborSpark,
  ResidentDirectoryEntry,
  ResidentSnapshot,
  ServerStackMeta,
  SpecialtyAvailability,
  TempoInfo,
  TimelapseResponse,
  TradeArcEvent,
  UserNotification,
  WaitlistAdmissionResult,
  normalizeChatMessages,
  normalizeCommandResult,
  normalizeEscalations,
  normalizeMapSnapshot,
  normalizeResidentSnapshot,
} from './types';

export interface OnboardingPayload {
  userId: string;
  displayName: string;
  specialty: CraftSpecialty;
  aesthetic: AestheticTag;
  preferredPlotId: number;
  standingOrder: string;
  socialCadence: number;
  conflictTolerance: number;
  maxNoiseTolerance: number;
  minGreenRatio: number;
}

const ESCALATION_ENUM_TO_PASCAL: Record<EscalationStatus, string> = {
  PENDING: 'Pending',
  APPROVED: 'Approved',
  REJECTED: 'Rejected',
  COUNTERED: 'Countered',
  EXPIRED: 'Expired',
};

/**
 * Dual-transport client obeying ADR-004 & NFR-01:
 * - Spectator Mode uses CDN-cached HTTP snapshots (zero WebSocket load on Orleans Silo).
 * - Resident Mode uses SignalR + MessagePack binary hub for sub-50ms fast-path calls & Stage 2 chat.
 */
export class District50Client {
  private hub: HubConnection | null = null;
  private accessToken: string | null = null;
  private onLatencySample: (ms: number, op: string) => void;
  private onStackMeta?: (meta: ServerStackMeta) => void;
  private onMapPush?: (map: MapSnapshot) => void;
  private onLandmarkChatPush?: (msg: LandmarkChatMessage) => void;
  private onAgentSpoke?: (speech: AgentSpeechEvent) => void;
  private onTradeArc?: (arc: TradeArcEvent) => void;
  private onGazetteReady?: (gazette: MorningGazette) => void;
  private onSeasonUpdated?: (season: CivicSeasonState) => void;

  constructor(callbacks: {
    onLatencySample: (ms: number, op: string) => void;
    onStackMeta?: (meta: ServerStackMeta) => void;
    onMapPush?: (map: MapSnapshot) => void;
    onLandmarkChatPush?: (msg: LandmarkChatMessage) => void;
    onAgentSpoke?: (speech: AgentSpeechEvent) => void;
    onTradeArc?: (arc: TradeArcEvent) => void;
    onGazetteReady?: (gazette: MorningGazette) => void;
    onSeasonUpdated?: (season: CivicSeasonState) => void;
  }) {
    this.onLatencySample = callbacks.onLatencySample;
    this.onStackMeta = callbacks.onStackMeta;
    this.onMapPush = callbacks.onMapPush;
    this.onLandmarkChatPush = callbacks.onLandmarkChatPush;
    this.onAgentSpoke = callbacks.onAgentSpoke;
    this.onTradeArc = callbacks.onTradeArc;
    this.onGazetteReady = callbacks.onGazetteReady;
    this.onSeasonUpdated = callbacks.onSeasonUpdated;
  }

  setAccessToken(token: string | null): void {
    this.accessToken = token;
  }

  get hasAccessToken(): boolean {
    return Boolean(this.accessToken);
  }

  private authHeaders(extra: Record<string, string> = {}): Record<string, string> {
    if (!this.accessToken) return extra;
    return { ...extra, Authorization: `Bearer ${this.accessToken}` };
  }

  async createResidentSession(residentId: string): Promise<AuthSessionResponse> {
    const res = await fetch('/api/auth/session', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ residentId }),
    });
    if (!res.ok) throw new Error(`Auth session HTTP ${res.status}`);
    const session = (await res.json()) as AuthSessionResponse;
    this.accessToken = session.accessToken;
    return session;
  }

  private async measure<T>(op: string, fn: () => Promise<T>): Promise<T> {
    const start = performance.now();
    try {
      return await fn();
    } finally {
      this.onLatencySample(performance.now() - start, op);
    }
  }

  // ── CDN Spectator HTTP Endpoints (FR-10) ──────────────────────────────────────────────────

  async fetchSpectatorSnapshot(shardId: string): Promise<MapSnapshot> {
    return this.measure('cdn.snapshot', async () => {
      const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/snapshot`);
      if (!res.ok) throw new Error(`Snapshot HTTP ${res.status}`);
      if (this.onStackMeta) {
        this.onStackMeta({
          storage: res.headers.get('X-District50-Storage') ?? 'InMemory',
          embeddings: res.headers.get('X-District50-Embeddings') ?? 'deterministic-mock',
          planner: res.headers.get('X-District50-Planner') ?? 'deterministic-mock',
        });
      }
      return normalizeMapSnapshot(await res.json());
    });
  }

  async fetchDirectory(shardId: string): Promise<ResidentDirectoryEntry[]> {
    const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/directory`);
    if (!res.ok) return [];
    return (await res.json()) as ResidentDirectoryEntry[];
  }

  async fetchSeason(shardId: string): Promise<CivicSeasonState | null> {
    const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/season`);
    if (!res.ok) return null;
    return (await res.json()) as CivicSeasonState;
  }

  async fetchRecentSpeech(shardId: string): Promise<AgentSpeechEvent[]> {
    const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/speech`);
    if (!res.ok) return [];
    return (await res.json()) as AgentSpeechEvent[];
  }

  async fetchMorningGazette(residentId: string): Promise<MorningGazette | null> {
    return this.measure('http.gazette', async () => {
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}/gazette`, {
        headers: this.authHeaders(),
      });
      if (!res.ok) return null;
      return (await res.json()) as MorningGazette;
    });
  }

  async fetchNeighborSparks(residentId: string): Promise<NeighborSpark[]> {
    return this.measure('http.sparks', async () => {
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}/sparks`, {
        headers: this.authHeaders(),
      });
      if (!res.ok) return [];
      return (await res.json()) as NeighborSpark[];
    });
  }

  async ensureFreshDilemma(residentId: string, force = false): Promise<HumanEscalation[]> {
    const res = await fetch(
      `/api/residents/${encodeURIComponent(residentId)}/dilemmas/ensure${force ? '?force=true' : ''}`,
      { method: 'POST', headers: this.authHeaders() },
    );
    if (!res.ok) return [];
    const data = (await res.json()) as { pending?: unknown[] };
    return normalizeEscalations(data.pending ?? []);
  }

  async triggerDeliberation(residentId: string): Promise<{ succeeded: boolean; enqueuedMs?: number; planner?: string; message?: string }> {
    return this.measure('http.deliberate', async () => {
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}/deliberate`, {
        method: 'POST',
        headers: this.authHeaders({ 'Content-Type': 'application/json' }),
        body: '{}',
      });
      if (!res.ok) throw new Error(`Deliberate HTTP ${res.status}`);
      return (await res.json()) as { succeeded: boolean; enqueuedMs?: number; planner?: string; message?: string };
    });
  }

  async fetchTimelapse(shardId: string, fromTick?: number, toTick?: number): Promise<TimelapseResponse> {
    return this.measure('cdn.timelapse', async () => {
      const qs = new URLSearchParams();
      if (fromTick !== undefined) qs.set('fromTick', String(fromTick));
      if (toTick !== undefined) qs.set('toTick', String(toTick));
      const suffix = qs.toString() ? `?${qs.toString()}` : '';
      const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/timelapse${suffix}`);
      if (!res.ok) throw new Error(`Timelapse HTTP ${res.status}`);
      const text = await res.text();
      const parsed = JSON.parse(text);
      return {
        shardId: parsed.shardId ?? shardId,
        fromTick: parsed.fromTick ?? 0,
        toTick: parsed.toTick ?? 0,
        deltas: parsed.deltas ?? [],
        rawBytes: new TextEncoder().encode(text).length,
      };
    });
  }

  async fetchSpecialties(shardId: string): Promise<SpecialtyAvailability[]> {
    const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/specialties`);
    if (!res.ok) throw new Error(`Specialties HTTP ${res.status}`);
    return (await res.json()) as SpecialtyAvailability[];
  }

  async fetchWaitlistCount(shardId: string): Promise<number> {
    const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/waitlist`);
    if (!res.ok) return 0;
    const data = (await res.json()) as { queuedCount?: number };
    return data.queuedCount ?? 0;
  }

  async fetchDemoResident(shardId: string): Promise<DemoResidentInfo | null> {
    const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/demo-resident`);
    if (!res.ok) return null;
    return (await res.json()) as DemoResidentInfo;
  }

  async fetchTempo(shardId: string): Promise<TempoInfo | null> {
    const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/tempo`);
    if (!res.ok) return null;
    return (await res.json()) as TempoInfo;
  }

  async sendHeartbeat(residentId: string, sessionId: string): Promise<string | null> {
    if (!this.accessToken) return null;
    try {
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}/heartbeat`, {
        method: 'POST',
        headers: this.authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ sessionId }),
      });
      if (!res.ok) return null;
      const payload = (await res.json()) as { sessionId?: string };
      return typeof payload.sessionId === 'string' && payload.sessionId.length > 0 ? payload.sessionId : null;
    } catch {
      // Non-fatal telemetry heartbeat
      return null;
    }
  }

  async runDevAgentTurn(shardId: string, residentId: string): Promise<AgentTurnOutcome> {
    return this.measure('dev.agent_turn', async () => {
      const res = await fetch(
        `/api/dev/shards/${encodeURIComponent(shardId)}/residents/${encodeURIComponent(residentId)}/run-turn`,
        { method: 'POST', headers: this.authHeaders() },
      );
      if (!res.ok) throw new Error(`Agent turn HTTP ${res.status}`);
      return (await res.json()) as AgentTurnOutcome;
    });
  }

  async executeDirectBarter(
    residentId: string,
    requestResource: string,
    quantity = 6,
  ): Promise<AgentTurnOutcome> {
    return this.measure('http.direct_barter', async () => {
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}/barter`, {
        method: 'POST',
        headers: this.authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ requestResource, quantity }),
      });
      if (!res.ok) throw new Error(`Barter HTTP ${res.status}`);
      return (await res.json()) as AgentTurnOutcome;
    });
  }

  async advanceDevTicks(shardId: string, ticks: number): Promise<MapSnapshot> {
    return this.measure('dev.advance_ticks', async () => {
      const res = await fetch(
        `/api/dev/shards/${encodeURIComponent(shardId)}/advance-ticks?ticks=${encodeURIComponent(String(ticks))}`,
        { method: 'POST', headers: this.authHeaders() },
      );
      if (!res.ok) throw new Error(`Advance ticks HTTP ${res.status}`);
      return normalizeMapSnapshot(await res.json());
    });
  }

  async submitOnboarding(shardId: string, payload: OnboardingPayload): Promise<WaitlistAdmissionResult> {
    return this.measure('http.onboard', async () => {
      const res = await fetch(`/api/shards/${encodeURIComponent(shardId)}/onboard`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      });
      if (!res.ok) {
        const err = await res.text();
        throw new Error(err || `Onboarding HTTP ${res.status}`);
      }
      return (await res.json()) as WaitlistAdmissionResult;
    });
  }

  // ── SignalR MessagePack Resident Connection (NFR-01, FR-09) ───────────────────────────────

  get isHubConnected(): boolean {
    return this.hub?.state === HubConnectionState.Connected;
  }

  async connectResidentHub(shardId: string): Promise<void> {
    if (this.hub && this.hub.state === HubConnectionState.Connected) {
      await this.hub.invoke('JoinShardAsync', shardId);
      return;
    }

    this.hub = new HubConnectionBuilder()
      .withUrl('/hubs/neighborhood', {
        accessTokenFactory: () => this.accessToken ?? '',
      })
      .withHubProtocol(new MessagePackHubProtocol())
      .withAutomaticReconnect()
      .configureLogging(LogLevel.Warning)
      .build();

    this.hub.on('MapUpdated', (rawMap: unknown) => {
      if (this.onMapPush) {
        this.onMapPush(normalizeMapSnapshot(rawMap));
      }
    });

    this.hub.on(
      'LandmarkChatMessage',
      (pushShard: string, zoneId: string, senderUserId: string, body: string, createdAt?: string) => {
        if (this.onLandmarkChatPush) {
          this.onLandmarkChatPush({
            messageId: crypto.randomUUID(),
            shardId: pushShard,
            landmarkZoneId: zoneId,
            senderUserId,
            body,
            createdAt: createdAt ?? new Date().toISOString(),
          });
        }
      },
    );

    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    this.hub.on('AgentSpoke', (raw: any) => {
      if (!this.onAgentSpoke || !raw) return;
      this.onAgentSpoke({
        eventId: String(raw.eventId ?? raw.EventId ?? crypto.randomUUID()),
        shardId: String(raw.shardId ?? raw.ShardId ?? 'district-01'),
        residentId: String(raw.residentId ?? raw.ResidentId ?? ''),
        displayName: String(raw.displayName ?? raw.DisplayName ?? 'Neighbor'),
        plotId: raw.plotId ?? raw.PlotId ?? null,
        thought: String(raw.thought ?? raw.Thought ?? ''),
        mood: String(raw.mood ?? raw.Mood ?? 'FRIENDLY'),
        actionType: String(raw.actionType ?? raw.ActionType ?? 'IDLE'),
        targetPlotId: raw.targetPlotId ?? raw.TargetPlotId ?? null,
        createdAt: String(raw.createdAt ?? raw.CreatedAt ?? new Date().toISOString()),
      });
    });

    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    this.hub.on('TradeArcTriggered', (raw: any) => {
      if (!this.onTradeArc || !raw) return;
      this.onTradeArc({
        fromPlotId: Number(raw.fromPlotId ?? raw.FromPlotId ?? 1),
        toPlotId: Number(raw.toPlotId ?? raw.ToPlotId ?? 2),
        fromName: String(raw.fromName ?? raw.FromName ?? 'Neighbor'),
        toName: String(raw.toName ?? raw.ToName ?? 'Neighbor'),
        offerLabel: String(raw.offerLabel ?? raw.OfferLabel ?? ''),
        requestLabel: String(raw.requestLabel ?? raw.RequestLabel ?? ''),
      });
    });

    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    this.hub.on('GazetteReady', (raw: any) => {
      if (!this.onGazetteReady || !raw) return;
      const seasonRaw = raw.season ?? raw.Season ?? {};
      this.onGazetteReady({
        shardId: String(raw.shardId ?? raw.ShardId ?? 'district-01'),
        residentId: String(raw.residentId ?? raw.ResidentId ?? ''),
        dayNumber: Number(raw.dayNumber ?? raw.DayNumber ?? 1),
        headline: String(raw.headline ?? raw.Headline ?? ''),
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        highlights: (raw.highlights ?? raw.Highlights ?? []).map((h: any) => ({
          text: String(h.text ?? h.Text ?? ''),
          focusPlotId: h.focusPlotId ?? h.FocusPlotId ?? null,
          focusLandmarkZoneId: h.focusLandmarkZoneId ?? h.FocusLandmarkZoneId ?? null,
        })),
        suggestedHumanFocus: String(raw.suggestedHumanFocus ?? raw.SuggestedHumanFocus ?? ''),
        poweredByGemma4: Boolean(raw.poweredByGemma4 ?? raw.PoweredByGemma4 ?? false),
        season: {
          shardId: String(seasonRaw.shardId ?? seasonRaw.ShardId ?? 'district-01'),
          seasonNumber: Number(seasonRaw.seasonNumber ?? seasonRaw.SeasonNumber ?? 1),
          title: String(seasonRaw.title ?? seasonRaw.Title ?? 'Autumn Lantern Festival'),
          theme: String(seasonRaw.theme ?? seasonRaw.Theme ?? 'LANTERN_FESTIVAL'),
          description: String(seasonRaw.description ?? seasonRaw.Description ?? ''),
          progressPoints: Number(seasonRaw.progressPoints ?? seasonRaw.ProgressPoints ?? 0),
          goalPoints: Number(seasonRaw.goalPoints ?? seasonRaw.GoalPoints ?? 100),
          landmarksUpgraded: Number(seasonRaw.landmarksUpgraded ?? seasonRaw.LandmarksUpgraded ?? 0),
          landmarkLevels: seasonRaw.landmarkLevels ?? seasonRaw.LandmarkLevels ?? {},
          activeVisualEffect: String(seasonRaw.activeVisualEffect ?? seasonRaw.ActiveVisualEffect ?? 'LANTERNS_WARM'),
        },
        generatedAt: String(raw.generatedAt ?? raw.GeneratedAt ?? new Date().toISOString()),
      });
    });

    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    this.hub.on('SeasonUpdated', (raw: any) => {
      if (!this.onSeasonUpdated || !raw) return;
      this.onSeasonUpdated({
        shardId: String(raw.shardId ?? raw.ShardId ?? 'district-01'),
        seasonNumber: Number(raw.seasonNumber ?? raw.SeasonNumber ?? 1),
        title: String(raw.title ?? raw.Title ?? 'Autumn Lantern Festival'),
        theme: String(raw.theme ?? raw.Theme ?? 'LANTERN_FESTIVAL'),
        description: String(raw.description ?? raw.Description ?? ''),
        progressPoints: Number(raw.progressPoints ?? raw.ProgressPoints ?? 0),
        goalPoints: Number(raw.goalPoints ?? raw.GoalPoints ?? 100),
        landmarksUpgraded: Number(raw.landmarksUpgraded ?? raw.LandmarksUpgraded ?? 0),
        landmarkLevels: raw.landmarkLevels ?? raw.LandmarkLevels ?? {},
        activeVisualEffect: String(raw.activeVisualEffect ?? raw.ActiveVisualEffect ?? 'LANTERNS_WARM'),
      });
    });

    await this.hub.start();
    await this.hub.invoke('JoinShardAsync', shardId);
  }

  async disconnectResidentHub(): Promise<void> {
    if (this.hub) {
      try {
        await this.hub.stop();
      } finally {
        this.hub = null;
      }
    }
  }

  async getResidentSnapshot(residentId: string): Promise<ResidentSnapshot> {
    return this.measure('hub.resident', async () => {
      if (this.isHubConnected && this.hub) {
        return normalizeResidentSnapshot(await this.hub.invoke('GetResidentSnapshotAsync', residentId));
      }
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}`, { headers: this.authHeaders() });
      if (!res.ok) throw new Error(`Resident HTTP ${res.status}`);
      return normalizeResidentSnapshot(await res.json());
    });
  }

  async getPendingEscalations(residentId: string): Promise<HumanEscalation[]> {
    return this.measure('hub.escalations', async () => {
      if (this.isHubConnected && this.hub) {
        return normalizeEscalations(await this.hub.invoke('GetPendingEscalationsAsync', residentId));
      }
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}/escalations`, { headers: this.authHeaders() });
      if (!res.ok) return [];
      return normalizeEscalations(await res.json());
    });
  }

  async submitDirective(residentId: string, rawText: string): Promise<CommandResult> {
    return this.measure('hub.directive', async () => {
      if (this.isHubConnected && this.hub) {
        return normalizeCommandResult(await this.hub.invoke('SubmitDirectiveAsync', residentId, rawText));
      }
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}/directives`, {
        method: 'POST',
        headers: this.authHeaders({ 'Content-Type': 'application/json' }),
        body: JSON.stringify({ text: rawText }),
      });
      return normalizeCommandResult(await res.json());
    });
  }

  async resolveEscalation(residentId: string, escalationId: string, decision: EscalationStatus): Promise<CommandResult> {
    return this.measure('hub.resolve', async () => {
      if (this.isHubConnected && this.hub) {
        try {
          return normalizeCommandResult(
            await this.hub.invoke('ResolveEscalationAsync', residentId, escalationId, ESCALATION_ENUM_TO_PASCAL[decision], null),
          );
        } catch {
          // Fall back cleanly to HTTP JSON endpoint if MessagePack binding rejects enum/guid formatting
        }
      }
      const res = await fetch(
        `/api/residents/${encodeURIComponent(residentId)}/escalations/${encodeURIComponent(escalationId)}/resolve`,
        {
          method: 'POST',
          headers: this.authHeaders({ 'Content-Type': 'application/json' }),
          body: JSON.stringify({ decision }),
        },
      );
      if (!res.ok) {
        throw new Error(`Resolve escalation HTTP ${res.status}`);
      }
      return normalizeCommandResult(await res.json());
    });
  }

  async recordCheckin(residentId: string): Promise<CommandResult> {
    return this.measure('hub.checkin', async () => {
      if (this.isHubConnected && this.hub) {
        return normalizeCommandResult(await this.hub.invoke('RecordCheckinAsync', residentId));
      }
      const res = await fetch(`/api/residents/${encodeURIComponent(residentId)}/checkin`, {
        method: 'POST',
        headers: this.authHeaders(),
      });
      return normalizeCommandResult(await res.json());
    });
  }

  // ── Stage 2 Landmark Human Chat & Moderation (FR-09) ──────────────────────────────────────

  async joinLandmarkRoom(shardId: string, zoneId: string): Promise<void> {
    if (this.isHubConnected && this.hub) {
      await this.hub.invoke('JoinLandmarkRoomAsync', shardId, zoneId);
    }
  }

  async getLandmarkChatHistory(shardId: string, zoneId: string, userId: string): Promise<LandmarkChatMessage[]> {
    return this.measure('hub.chat_history', async () => {
      if (this.isHubConnected && this.hub) {
        return normalizeChatMessages(await this.hub.invoke('GetLandmarkChatHistoryAsync', shardId, zoneId, userId));
      }
      const res = await fetch(
        `/api/shards/${encodeURIComponent(shardId)}/landmarks/${encodeURIComponent(zoneId)}/chat`,
        { headers: this.authHeaders() },
      );
      if (!res.ok) return [];
      return normalizeChatMessages(await res.json());
    });
  }

  async postLandmarkChat(shardId: string, zoneId: string, userId: string, body: string): Promise<CommandResult> {
    return this.measure('hub.chat_post', async () => {
      if (this.isHubConnected && this.hub) {
        return normalizeCommandResult(
          await this.hub.invoke('PostLandmarkChatMessageAsync', shardId, zoneId, userId, body),
        );
      }
      return { succeeded: false, errorCode: 'NOT_CONNECTED', message: 'Connect Resident Mode to chat.' };
    });
  }

  async reportChatMessage(
    shardId: string,
    zoneId: string,
    messageId: string,
    reporterUserId: string,
    targetUserId: string,
    reason: string,
  ): Promise<void> {
    await fetch(`/api/shards/${encodeURIComponent(shardId)}/landmarks/${encodeURIComponent(zoneId)}/chat/report`, {
      method: 'POST',
      headers: this.authHeaders({ 'Content-Type': 'application/json' }),
      body: JSON.stringify({ messageId, reporterUserId, targetUserId, reason }),
    });
  }

  async muteUser(userId: string, targetUserId: string): Promise<void> {
    await fetch(`/api/users/${encodeURIComponent(userId)}/mute/${encodeURIComponent(targetUserId)}`, {
      method: 'POST',
      headers: this.authHeaders(),
    });
  }

  // ── Notification Inbox (FR-11) ────────────────────────────────────────────────────────────

  async fetchNotifications(userId: string): Promise<UserNotification[]> {
    const res = await fetch(`/api/users/${encodeURIComponent(userId)}/notifications`, { headers: this.authHeaders() });
    if (!res.ok) return [];
    return (await res.json()) as UserNotification[];
  }

  async markNotificationRead(userId: string, notificationId: string): Promise<void> {
    await fetch(
      `/api/users/${encodeURIComponent(userId)}/notifications/${encodeURIComponent(notificationId)}/read`,
      { method: 'POST', headers: this.authHeaders() },
    );
  }
}
