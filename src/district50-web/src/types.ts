export type CraftSpecialty =
  | 'TIMBERCRAFT'
  | 'MASONRY'
  | 'LANDSCAPING'
  | 'ACOUSTICS_VENUES'
  | 'URBAN_LOGISTICS';

export type ResourceType = 'TIMBER' | 'STONE' | 'FLORA' | 'ACOUSTICS' | 'TRANSIT_KIT';

export type AestheticTag =
  | 'MINIMALIST_TIMBER'
  | 'GARDEN_COTTAGE'
  | 'NEO_BRUTALIST'
  | 'RETRO_NEON';

export type LandmarkStatus = 'LOCKED' | 'VACANT' | 'BUILDING' | 'COMPLETED';
export type ResidentStatus = 'ACTIVE' | 'VACATION_MODE' | 'ARCHIVED';
export type AgentActivityStatus = 'IDLE' | 'DELIBERATING' | 'BUILDING' | 'VACATION';
export type EscalationCardType = 'LANDMARK_RATIFY' | 'ZONING_VOTE' | 'PLOT_SWAP' | 'HIGH_VALUE_TRADE';
export type EscalationStatus = 'PENDING' | 'APPROVED' | 'REJECTED' | 'COUNTERED' | 'EXPIRED';

export interface InventoryBalance {
  resource: ResourceType;
  availableQty: number;
  escrowedQty: number;
}

export interface PlotSnapshot {
  shardId: string;
  plotId: number;
  ownerResidentId: string | null;
  x: number;
  y: number;
  width: number;
  height: number;
  blueprintId: string | null;
  aesthetic: AestheticTag | null;
  tier: number;
  buildProgress: number;
  aestheticScore: number;
  grandfatheredCovenantId: string | null;
}

export interface RoadSegment {
  shardId: string;
  roadSegmentId: string;
  blueprintId: string;
  tier: number;
  buildProgress: number;
  borderingPlotIds: number[];
}

export interface LandmarkCoOwner {
  residentId: string;
  userId: string;
  role: 'CO_OWNER' | 'EMERITUS';
  ratifiedAt: string;
}

export interface LandmarkSnapshot {
  shardId: string;
  landmarkZoneId: string;
  x: number;
  y: number;
  blueprintId: string | null;
  status: LandmarkStatus;
  buildProgress: number;
  coOwners: LandmarkCoOwner[];
  completedAt: string | null;
}

export interface ZoningCovenantRules {
  allowedAesthetics: AestheticTag[] | null;
  maxNoiseLevel: number;
  minGreenRatio: number;
  nightPromenadeAllowed: boolean;
}

export interface ZoningCovenant {
  covenantId: string;
  shardId: string;
  districtName: string;
  plotIds: number[];
  rules: ZoningCovenantRules;
  ratifiedAt: string;
}

export interface MapSnapshot {
  shardId: string;
  name: string;
  visibility: string;
  currentTick: number;
  occupiedSeats: number;
  maxSeats: number;
  plots: PlotSnapshot[];
  roads: RoadSegment[];
  landmarks: LandmarkSnapshot[];
  activeCovenants: ZoningCovenant[];
  generatedAt: string;
}

export interface HumanDirective {
  directiveId: string;
  kind: 'STANDING_ORDER' | 'DAILY_STEERING';
  sanitizedText: string;
  createdAt: string;
}

export interface ResidentSnapshot {
  residentId: string;
  userId: string;
  shardId: string;
  ownedPlotId: number | null;
  displayName: string;
  specialty: CraftSpecialty;
  aesthetic: AestheticTag;
  civicEnergy: number;
  directivesUsedToday: number;
  status: ResidentStatus;
  activityStatus: AgentActivityStatus;
  stateVersion: number;
  lastHumanCheckinAt: string;
  inventory: InventoryBalance[];
  activeDirectives: HumanDirective[];
}

export interface HumanEscalation {
  escalationId: string;
  shardId: string;
  residentId: string;
  proposalId: string | null;
  cardType: EscalationCardType;
  summaryJson: string;
  status: EscalationStatus;
  expiresAt: string;
  createdAt: string;
}

export interface TimelapseDelta {
  eventSeq: number;
  tickNumber: number;
  eventType: string;
  actorId: string | null;
  deltaJson: string;
  createdAt: string;
}

export interface TimelapseResponse {
  shardId: string;
  fromTick: number;
  toTick: number;
  deltas: TimelapseDelta[];
  rawBytes: number;
}

export interface LandmarkChatMessage {
  messageId: string;
  shardId: string;
  landmarkZoneId: string;
  senderUserId: string;
  body: string;
  createdAt: string;
}

export interface UserNotification {
  notificationId: string;
  userId: string;
  shardId: string;
  kind: string;
  title: string;
  body: string;
  isRead: boolean;
  createdAt: string;
}

export interface SpecialtyAvailability {
  specialty: CraftSpecialty;
  producedResource: ResourceType;
  occupiedSeats: number;
  maxSeats: number;
  isAvailable: boolean;
  showScarcityBadge: boolean;
}

export interface CommandResult {
  succeeded: boolean;
  errorCode?: string | null;
  message?: string | null;
}

export interface WaitlistAdmissionResult {
  seatGranted: boolean;
  assignedResidentId: string | null;
  waitlistPosition: number | null;
  message: string | null;
  accessToken?: string | null;
  expiresAt?: string | null;
}

export interface AuthSessionResponse {
  accessToken: string;
  userId: string;
  residentId: string;
  shardId: string;
  displayName: string;
  expiresAt: string;
}

export interface DemoResidentInfo {
  shardId: string;
  residentId: string;
  userId: string;
  displayName: string;
  plotId: number;
  coOwnedLandmarkIds: string[];
}

export interface TempoInfo {
  shardId: string;
  tempoPreset: 'LIVE_24_MIN_DAY' | 'COZY_24_HOUR_DAY';
  tickIntervalSeconds: number;
  inGameDayRealMinutes: number;
  devPlaytestEnabled: boolean;
  hideDevControlsInUi?: boolean;
  scriptedDilemmasEnabled?: boolean;
  waveId?: string;
  allowedPlotIds?: number[] | null;
  maxSeatsPerSpecialty?: number;
  cpRefillUtcHour?: number;
}

export interface ResidentDirectoryEntry {
  residentId: string;
  userId: string;
  displayName: string;
  plotId: number;
  specialty: CraftSpecialty;
  aesthetic: AestheticTag;
}

export interface ServerStackMeta {
  storage: string;
  embeddings: string;
  planner: string;
}

export interface AgentTurnOutcome {
  succeeded: boolean;
  actionTaken: string;
  summary: string;
  remainingCivicEnergy: number;
  currentTick: number;
  resourceDeltas?: Partial<Record<ResourceType, number>> | null;
}

export interface AgentSpeechEvent {
  eventId: string;
  shardId: string;
  residentId: string;
  displayName: string;
  plotId: number | null;
  thought: string;
  mood: string;
  actionType: string;
  targetPlotId: number | null;
  createdAt: string;
}

export interface TradeArcEvent {
  fromPlotId: number;
  toPlotId: number;
  fromName: string;
  toName: string;
  offerLabel: string;
  requestLabel: string;
}

export interface GazetteHighlight {
  text: string;
  focusPlotId: number | null;
  focusLandmarkZoneId: string | null;
}

export interface CivicSeasonState {
  shardId: string;
  seasonNumber: number;
  title: string;
  theme: string;
  description: string;
  progressPoints: number;
  goalPoints: number;
  landmarksUpgraded: number;
  landmarkLevels: Record<string, number>;
  activeVisualEffect: string;
}

export interface MorningGazette {
  shardId: string;
  residentId: string;
  dayNumber: number;
  headline: string;
  highlights: GazetteHighlight[];
  suggestedHumanFocus: string;
  poweredByGemma4: boolean;
  season: CivicSeasonState;
  generatedAt: string;
}

export interface NeighborSpark {
  neighborResidentId: string;
  neighborUserId: string;
  displayName: string;
  plotId: number | null;
  specialty: CraftSpecialty;
  aesthetic: AestheticTag;
  rapportPercent: number;
  stageLabel: string;
  sharedStory: string;
  icebreakerPrompt: string;
  sharedLandmarkZoneId: string | null;
  sharedLandmarkTitle: string | null;
}

// ── Normalizers for HTTP JSON (camelCase + string enums) & SignalR MessagePack (PascalCase + numeric enums) ──

const SPECIALTIES: CraftSpecialty[] = [
  'TIMBERCRAFT',
  'MASONRY',
  'LANDSCAPING',
  'ACOUSTICS_VENUES',
  'URBAN_LOGISTICS',
];
const RESOURCES: ResourceType[] = ['TIMBER', 'STONE', 'FLORA', 'ACOUSTICS', 'TRANSIT_KIT'];
const AESTHETICS: AestheticTag[] = ['MINIMALIST_TIMBER', 'GARDEN_COTTAGE', 'NEO_BRUTALIST', 'RETRO_NEON'];
const LANDMARK_STATUSES: LandmarkStatus[] = ['LOCKED', 'VACANT', 'BUILDING', 'COMPLETED'];
const RESIDENT_STATUSES: ResidentStatus[] = ['ACTIVE', 'VACATION_MODE', 'ARCHIVED'];
const ACTIVITY_STATUSES: AgentActivityStatus[] = ['IDLE', 'DELIBERATING', 'BUILDING', 'VACATION'];
const CARD_TYPES: EscalationCardType[] = ['LANDMARK_RATIFY', 'ZONING_VOTE', 'PLOT_SWAP', 'HIGH_VALUE_TRADE'];
const ESC_STATUSES: EscalationStatus[] = ['PENDING', 'APPROVED', 'REJECTED', 'COUNTERED', 'EXPIRED'];

// eslint-disable-next-line @typescript-eslint/no-explicit-any
function pick<T>(obj: any, camel: string, pascal: string, fallback: T): T {
  if (!obj) return fallback;
  if (obj[camel] !== undefined) return obj[camel] as T;
  if (obj[pascal] !== undefined) return obj[pascal] as T;
  return fallback;
}

function mapEnum<T extends string>(val: unknown, table: T[], fallback: T): T {
  if (typeof val === 'number' && val >= 0 && val < table.length) return table[val];
  if (typeof val === 'string') {
    const upper = val.toUpperCase();
    const match = table.find((x) => x === upper || x.replace(/_/g, '') === upper.replace(/_/g, ''));
    if (match) return match;
  }
  return fallback;
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export function normalizeCommandResult(raw: any): CommandResult {
  return {
    succeeded: Boolean(pick(raw, 'succeeded', 'Succeeded', false)),
    errorCode: pick<string | null>(raw, 'errorCode', 'ErrorCode', null),
    message: pick<string | null>(raw, 'message', 'Message', null),
  };
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export function normalizeMapSnapshot(raw: any): MapSnapshot {
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const plotsRaw = pick<any[]>(raw, 'plots', 'Plots', []);
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const roadsRaw = pick<any[]>(raw, 'roads', 'Roads', []);
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const landmarksRaw = pick<any[]>(raw, 'landmarks', 'Landmarks', []);
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const covenantsRaw = pick<any[]>(raw, 'activeCovenants', 'ActiveCovenants', []);

  return {
    shardId: pick(raw, 'shardId', 'ShardId', 'district-01'),
    name: pick(raw, 'name', 'Name', 'District 01'),
    visibility: String(pick(raw, 'visibility', 'Visibility', 'PUBLIC')),
    currentTick: Number(pick(raw, 'currentTick', 'CurrentTick', 0)),
    occupiedSeats: Number(pick(raw, 'occupiedSeats', 'OccupiedSeats', 0)),
    maxSeats: Number(pick(raw, 'maxSeats', 'MaxSeats', 50)),
    plots: plotsRaw.map((p) => {
      const aesRaw = pick<unknown>(p, 'aesthetic', 'Aesthetic', null);
      return {
        shardId: pick(p, 'shardId', 'ShardId', 'district-01'),
        plotId: Number(pick(p, 'plotId', 'PlotId', 0)),
        ownerResidentId: pick<string | null>(p, 'ownerResidentId', 'OwnerResidentId', null),
        x: Number(pick(p, 'x', 'X', 0)),
        y: Number(pick(p, 'y', 'Y', 0)),
        width: Number(pick(p, 'width', 'Width', 7)),
        height: Number(pick(p, 'height', 'Height', 7)),
        blueprintId: pick<string | null>(p, 'blueprintId', 'BlueprintId', null),
        aesthetic: aesRaw === null || aesRaw === undefined ? null : mapEnum(aesRaw, AESTHETICS, 'MINIMALIST_TIMBER'),
        tier: Number(pick(p, 'tier', 'Tier', 0)),
        buildProgress: Number(pick(p, 'buildProgress', 'BuildProgress', 0)),
        aestheticScore: Number(pick(p, 'aestheticScore', 'AestheticScore', 0)),
        grandfatheredCovenantId: pick<string | null>(p, 'grandfatheredCovenantId', 'GrandfatheredCovenantId', null),
      };
    }),
    roads: roadsRaw.map((r) => ({
      shardId: pick(r, 'shardId', 'ShardId', 'district-01'),
      roadSegmentId: pick(r, 'roadSegmentId', 'RoadSegmentId', ''),
      blueprintId: pick(r, 'blueprintId', 'BlueprintId', 'ROAD_T0_DIRT'),
      tier: Number(pick(r, 'tier', 'Tier', 0)),
      buildProgress: Number(pick(r, 'buildProgress', 'BuildProgress', 1)),
      borderingPlotIds: pick<number[]>(r, 'borderingPlotIds', 'BorderingPlotIds', []),
    })),
    landmarks: landmarksRaw.map((l) => {
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      const ownersRaw = pick<any[]>(l, 'coOwners', 'CoOwners', []);
      return {
        shardId: pick(l, 'shardId', 'ShardId', 'district-01'),
        landmarkZoneId: pick(l, 'landmarkZoneId', 'LandmarkZoneId', ''),
        x: Number(pick(l, 'x', 'X', 0)),
        y: Number(pick(l, 'y', 'Y', 0)),
        blueprintId: pick<string | null>(l, 'blueprintId', 'BlueprintId', null),
        status: mapEnum(pick(l, 'status', 'Status', 'VACANT'), LANDMARK_STATUSES, 'VACANT'),
        buildProgress: Number(pick(l, 'buildProgress', 'BuildProgress', 0)),
        coOwners: ownersRaw.map((o) => {
          const roleRaw = pick<unknown>(o, 'role', 'Role', 0);
          return {
            residentId: pick(o, 'residentId', 'ResidentId', ''),
            userId: pick(o, 'userId', 'UserId', ''),
            role: roleRaw === 1 || roleRaw === 'EMERITUS' ? 'EMERITUS' : 'CO_OWNER',
            ratifiedAt: String(pick(o, 'ratifiedAt', 'RatifiedAt', '')),
          };
        }),
        completedAt: pick<string | null>(l, 'completedAt', 'CompletedAt', null),
      };
    }),
    activeCovenants: covenantsRaw.map((c) => {
      const rulesRaw = pick<Record<string, unknown>>(c, 'rules', 'Rules', {});
      const allowedRaw = pick<unknown[] | null>(rulesRaw, 'allowedAesthetics', 'AllowedAesthetics', null);
      return {
        covenantId: String(pick(c, 'covenantId', 'CovenantId', '')),
        shardId: pick(c, 'shardId', 'ShardId', 'district-01'),
        districtName: pick(c, 'districtName', 'DistrictName', ''),
        plotIds: pick<number[]>(c, 'plotIds', 'PlotIds', []),
        rules: {
          allowedAesthetics: allowedRaw
            ? allowedRaw.map((a) => mapEnum(a, AESTHETICS, 'MINIMALIST_TIMBER'))
            : null,
          maxNoiseLevel: Number(pick(rulesRaw, 'maxNoiseLevel', 'MaxNoiseLevel', 5)),
          minGreenRatio: Number(pick(rulesRaw, 'minGreenRatio', 'MinGreenRatio', 0.2)),
          nightPromenadeAllowed: Boolean(pick(rulesRaw, 'nightPromenadeAllowed', 'NightPromenadeAllowed', true)),
        },
        ratifiedAt: String(pick(c, 'ratifiedAt', 'RatifiedAt', '')),
      };
    }),
    generatedAt: String(pick(raw, 'generatedAt', 'GeneratedAt', new Date().toISOString())),
  };
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export function normalizeResidentSnapshot(raw: any): ResidentSnapshot {
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const invRaw = pick<any[]>(raw, 'inventory', 'Inventory', []);
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const dirRaw = pick<any[]>(raw, 'activeDirectives', 'ActiveDirectives', []);

  return {
    residentId: pick(raw, 'residentId', 'ResidentId', ''),
    userId: pick(raw, 'userId', 'UserId', ''),
    shardId: pick(raw, 'shardId', 'ShardId', 'district-01'),
    ownedPlotId: pick<number | null>(raw, 'ownedPlotId', 'OwnedPlotId', null),
    displayName: pick(raw, 'displayName', 'DisplayName', 'Resident'),
    specialty: mapEnum(pick(raw, 'specialty', 'Specialty', 0), SPECIALTIES, 'TIMBERCRAFT'),
    aesthetic: mapEnum(pick(raw, 'aesthetic', 'Aesthetic', 0), AESTHETICS, 'MINIMALIST_TIMBER'),
    civicEnergy: Number(pick(raw, 'civicEnergy', 'CivicEnergy', 10)),
    directivesUsedToday: Number(pick(raw, 'directivesUsedToday', 'DirectivesUsedToday', 0)),
    status: mapEnum(pick(raw, 'status', 'Status', 0), RESIDENT_STATUSES, 'ACTIVE'),
    activityStatus: mapEnum(pick(raw, 'activityStatus', 'ActivityStatus', 0), ACTIVITY_STATUSES, 'IDLE'),
    stateVersion: Number(pick(raw, 'stateVersion', 'StateVersion', 1)),
    lastHumanCheckinAt: String(pick(raw, 'lastHumanCheckinAt', 'LastHumanCheckinAt', '')),
    inventory: invRaw.map((i) => ({
      resource: mapEnum(pick(i, 'resource', 'Resource', 0), RESOURCES, 'TIMBER'),
      availableQty: Number(pick(i, 'availableQty', 'AvailableQty', 0)),
      escrowedQty: Number(pick(i, 'escrowedQty', 'EscrowedQty', 0)),
    })),
    activeDirectives: dirRaw.map((d) => {
      const kindRaw = pick<unknown>(d, 'kind', 'Kind', 0);
      return {
        directiveId: String(pick(d, 'directiveId', 'DirectiveId', '')),
        kind: kindRaw === 1 || kindRaw === 'DAILY_STEERING' ? 'DAILY_STEERING' : 'STANDING_ORDER',
        sanitizedText: pick(d, 'sanitizedText', 'SanitizedText', ''),
        createdAt: String(pick(d, 'createdAt', 'CreatedAt', '')),
      };
    }),
  };
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export function normalizeEscalations(raw: any[]): HumanEscalation[] {
  return (raw ?? []).map((e) => ({
    escalationId: String(pick(e, 'escalationId', 'EscalationId', '')),
    shardId: pick(e, 'shardId', 'ShardId', 'district-01'),
    residentId: pick(e, 'residentId', 'ResidentId', ''),
    proposalId: pick<string | null>(e, 'proposalId', 'ProposalId', null),
    cardType: mapEnum(pick(e, 'cardType', 'CardType', 0), CARD_TYPES, 'LANDMARK_RATIFY'),
    summaryJson: pick(e, 'summaryJson', 'SummaryJson', '{}'),
    status: mapEnum(pick(e, 'status', 'Status', 0), ESC_STATUSES, 'PENDING'),
    expiresAt: String(pick(e, 'expiresAt', 'ExpiresAt', '')),
    createdAt: String(pick(e, 'createdAt', 'CreatedAt', '')),
  }));
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export function normalizeChatMessages(raw: any[]): LandmarkChatMessage[] {
  return (raw ?? []).map((m) => ({
    messageId: String(pick(m, 'messageId', 'MessageId', '')),
    shardId: pick(m, 'shardId', 'ShardId', 'district-01'),
    landmarkZoneId: pick(m, 'landmarkZoneId', 'LandmarkZoneId', ''),
    senderUserId: pick(m, 'senderUserId', 'SenderUserId', ''),
    body: pick(m, 'body', 'Body', ''),
    createdAt: String(pick(m, 'createdAt', 'CreatedAt', new Date().toISOString())),
  }));
}
