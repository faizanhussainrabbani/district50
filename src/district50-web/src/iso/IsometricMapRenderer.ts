import { Application, Container, Graphics, Text, TextStyle } from 'pixi.js';
import {
  AestheticTag,
  CraftSpecialty,
  LandmarkSnapshot,
  MapSnapshot,
  PlotSnapshot,
  ResidentDirectoryEntry,
  RoadSegment,
} from '../types';

export interface SelectionEvent {
  kind: 'plot' | 'landmark';
  plot?: PlotSnapshot;
  landmark?: LandmarkSnapshot;
}

export interface HoverEvent {
  clientX: number;
  clientY: number;
  text: string | null;
}

const TILE_W = 14;
const TILE_H = 7;

interface StylePalette {
  top: number;
  left: number;
  right: number;
  roof: number;
  roofDark: number;
  accent: number;
  windowLit: number;
  windowDay: number;
  lot: number;
}

const AESTHETIC_PALETTES: Record<AestheticTag, StylePalette> = {
  MINIMALIST_TIMBER: {
    top: 0xebd0a8,
    left: 0xc99a62,
    right: 0xa27441,
    roof: 0x7c542c,
    roofDark: 0x5c3c1d,
    accent: 0xfbf4e4,
    windowLit: 0xffe09c,
    windowDay: 0x6f8b96,
    lot: 0xd9e2c8,
  },
  GARDEN_COTTAGE: {
    top: 0xf6efe3,
    left: 0xdfd0bc,
    right: 0xc0aa90,
    roof: 0xcf6644,
    roofDark: 0x9f4a2e,
    accent: 0x4b8f60,
    windowLit: 0xffe49e,
    windowDay: 0x6d8c8e,
    lot: 0xcbe0bd,
  },
  NEO_BRUTALIST: {
    top: 0xdddad3,
    left: 0xb7b2a8,
    right: 0x8e8980,
    roof: 0x69655d,
    roofDark: 0x4d4a44,
    accent: 0x3b6e52,
    windowLit: 0xffd78c,
    windowDay: 0x45535c,
    lot: 0xd6d7d0,
  },
  RETRO_NEON: {
    top: 0x343760,
    left: 0x242648,
    right: 0x171834,
    roof: 0x433b72,
    roofDark: 0x2b254f,
    accent: 0xff4d8d,
    windowLit: 0x4df2ff,
    windowDay: 0x4df2ff,
    lot: 0xc7cbd7,
  },
};

const SPECIALTY_AGENT_COLORS: Record<CraftSpecialty, number> = {
  TIMBERCRAFT: 0xc87d32,
  MASONRY: 0x63707a,
  LANDSCAPING: 0x3c8c58,
  ACOUSTICS_VENUES: 0xd94b7a,
  URBAN_LOGISTICS: 0x3b78b8,
};

interface WalkingAgent {
  residentId: string;
  name: string;
  color: number;
  waypoints: Array<{ x: number; y: number }>;
  segIdx: number;
  t: number;
  speed: number;
  phase: number;
}

interface FloatingLabelSpec {
  id: string;
  gx: number;
  gy: number;
  gz: number;
  text: string;
  priority: number;
  minZoom: number;
  bgColor: number;
  borderColor: number;
  textColor: number;
  isSelected?: boolean;
}

function isoProject(gx: number, gy: number, gz = 0): { x: number; y: number } {
  return {
    x: (gx - gy) * (TILE_W / 2),
    y: (gx + gy) * (TILE_H / 2) - gz,
  };
}

function drawIsoQuad(
  g: Graphics,
  gx: number,
  gy: number,
  w: number,
  h: number,
  gz: number,
  fill: number,
  alpha = 1,
  stroke?: { color: number; width: number; alpha?: number },
): void {
  const p0 = isoProject(gx, gy, gz);
  const p1 = isoProject(gx + w, gy, gz);
  const p2 = isoProject(gx + w, gy + h, gz);
  const p3 = isoProject(gx, gy + h, gz);
  g.poly([p0.x, p0.y, p1.x, p1.y, p2.x, p2.y, p3.x, p3.y]);
  g.fill({ color: fill, alpha });
  if (stroke) {
    g.stroke({ color: stroke.color, width: stroke.width, alpha: stroke.alpha ?? 1 });
  }
}

function drawIsoBox(
  g: Graphics,
  gx: number,
  gy: number,
  w: number,
  h: number,
  baseZ: number,
  height: number,
  topColor: number,
  leftColor: number,
  rightColor: number,
  outlineColor?: number,
): void {
  const b1 = isoProject(gx + w, gy, baseZ);
  const b2 = isoProject(gx + w, gy + h, baseZ);
  const b3 = isoProject(gx, gy + h, baseZ);

  const t0 = isoProject(gx, gy, baseZ + height);
  const t1 = isoProject(gx + w, gy, baseZ + height);
  const t2 = isoProject(gx + w, gy + h, baseZ + height);
  const t3 = isoProject(gx, gy + h, baseZ + height);

  // Left (south-west) face
  g.poly([t3.x, t3.y, t2.x, t2.y, b2.x, b2.y, b3.x, b3.y]);
  g.fill({ color: leftColor });
  if (outlineColor !== undefined) {
    g.stroke({ color: outlineColor, width: 0.6, alpha: 0.35 });
  }

  // Right (south-east) face
  g.poly([t2.x, t2.y, t1.x, t1.y, b1.x, b1.y, b2.x, b2.y]);
  g.fill({ color: rightColor });
  if (outlineColor !== undefined) {
    g.stroke({ color: outlineColor, width: 0.6, alpha: 0.35 });
  }

  // Top roof/slab face
  g.poly([t0.x, t0.y, t1.x, t1.y, t2.x, t2.y, t3.x, t3.y]);
  g.fill({ color: topColor });
  if (outlineColor !== undefined) {
    g.stroke({ color: outlineColor, width: 0.65, alpha: 0.45 });
  }
}

function drawIsoPitchedRoof(
  g: Graphics,
  gx: number,
  gy: number,
  w: number,
  h: number,
  baseZ: number,
  ridgeHeight: number,
  roofFront: number,
  roofSide: number,
): void {
  const c0 = isoProject(gx, gy, baseZ);
  const c1 = isoProject(gx + w, gy, baseZ);
  const c2 = isoProject(gx + w, gy + h, baseZ);
  const c3 = isoProject(gx, gy + h, baseZ);
  const rA = isoProject(gx + w * 0.5, gy + h * 0.12, baseZ + ridgeHeight);
  const rB = isoProject(gx + w * 0.5, gy + h * 0.88, baseZ + ridgeHeight);

  g.poly([c3.x, c3.y, c2.x, c2.y, rB.x, rB.y]);
  g.fill({ color: roofFront });
  g.poly([c2.x, c2.y, c1.x, c1.y, rA.x, rA.y, rB.x, rB.y]);
  g.fill({ color: roofSide });
  g.poly([c0.x, c0.y, c3.x, c3.y, rB.x, rB.y, rA.x, rA.y]);
  g.fill({ color: roofFront });
  // Crisp ridge highlight line
  g.moveTo(rA.x, rA.y).lineTo(rB.x, rB.y).stroke({ color: 0xffffff, width: 0.8, alpha: 0.25 });
}

function drawFacadeWindows(
  g: Graphics,
  gx: number,
  gy: number,
  w: number,
  h: number,
  baseZ: number,
  floors: number,
  floorH: number,
  windowColor: number,
): void {
  for (let f = 0; f < floors; f++) {
    const wz = baseZ + 3 + f * floorH;
    // Left-facing windows along south-west edge
    for (let i = 0; i < 2; i++) {
      const u = gx + 0.8 + i * (w * 0.45);
      const p0 = isoProject(u, gy + h + 0.04, wz);
      const p1 = isoProject(u + w * 0.26, gy + h + 0.04, wz);
      const p2 = isoProject(u + w * 0.26, gy + h + 0.04, wz + 3.4);
      const p3 = isoProject(u, gy + h + 0.04, wz + 3.4);
      g.poly([p0.x, p0.y, p1.x, p1.y, p2.x, p2.y, p3.x, p3.y]).fill({ color: windowColor, alpha: 0.88 });
    }
    // Right-facing windows along south-east edge
    for (let i = 0; i < 2; i++) {
      const v = gy + 0.8 + i * (h * 0.45);
      const p0 = isoProject(gx + w + 0.04, v, wz);
      const p1 = isoProject(gx + w + 0.04, v + h * 0.26, wz);
      const p2 = isoProject(gx + w + 0.04, v + h * 0.26, wz + 3.4);
      const p3 = isoProject(gx + w + 0.04, v, wz + 3.4);
      g.poly([p0.x, p0.y, p1.x, p1.y, p2.x, p2.y, p3.x, p3.y]).fill({ color: windowColor, alpha: 0.72 });
    }
  }
}

export function formatLandmarkTitle(zoneId: string, blueprintId: string | null): string {
  if (zoneId === 'LM-7') return 'North Park Pavilion';
  if (zoneId === 'LM-8') return 'South Waterfront Pier';
  switch (blueprintId) {
    case 'LM_CORNER_CAFE':
      return 'Corner Café';
    case 'LM_BOTANICAL_CONSERVATORY':
      return 'Botanical Conservatory';
    case 'LM_ROOFTOP_CINEMA':
      return 'Rooftop Cinema';
    case 'LM_MUSIC_PAVILION':
      return 'Music Pavilion';
    case 'LM_NEIGHBORHOOD_COURT':
      return 'Neighborhood Court';
    case 'LM_NIGHT_MARKET_HALL':
      return 'Night Market Hall';
    default:
      return zoneId;
  }
}

/**
 * PixiJS v8 Isometric 2.5D Neighborhood Renderer for District 50's 100x100 tile grid.
 * Features rich architectural silhouettes, top-level collision-avoidant pill labels,
 * right-dock-aware camera framing, pulsing selection rings, and animated walking agents.
 */
export class IsometricMapRenderer {
  private app: Application;
  private world = new Container();
  private terrainLayer = new Container();
  private roadsLayer = new Container();
  private covenantLayer = new Container();
  private structuresLayer = new Container();
  private agentsLayer = new Container();
  private festivalLayer = new Container();
  private selectionLayer = new Container();
  private labelLayer = new Container();
  private tradeArcLayer = new Container();
  private speechLayer = new Container();
  private fxLayer = new Container();

  private hostEl: HTMLElement;
  private snapshot: MapSnapshot | null = null;
  private directory = new Map<string, ResidentDirectoryEntry>();
  private showCovenants = true;
  private selectedPlotId: number | null = null;
  private selectedLandmarkId: string | null = null;
  private homePlotId: number | null = null;
  private isEveningLight = false;
  private seasonTheme = 'LANTERN_FESTIVAL';
  private seasonProgress = 0.32;

  private highlightTarget: { x: number; y: number; w: number; h: number; label: string } | null = null;
  private highlightAlpha = 0;

  // Smooth camera fly-to target
  private camTarget: { x: number; y: number; scale: number } | null = null;

  // Animated neighborhood walking agents
  private walkingAgents: WalkingAgent[] = [];
  private agentsGraphics = new Graphics();
  private festivalGraphics = new Graphics();
  private tradeArcGraphics = new Graphics();
  private lanterns: Array<{ gx: number; gy: number; gz: number; speed: number; sway: number; phase: number }> = [];
  private activeArcs: Array<{
    p0: { x: number; y: number };
    p1: { x: number; y: number };
    ctrl: { x: number; y: number };
    t: number;
    color: number;
  }> = [];
  private activeBubbles: Array<{
    holder: Container;
    age: number;
    duration: number;
    baseY: number;
  }> = [];

  // Top-level label cache for zoom/collision updates
  private labelSpecs: FloatingLabelSpec[] = [];
  private lastLabelZoomBucket = -1;

  private isDragging = false;
  private dragMoved = false;
  private dragStart = { x: 0, y: 0 };
  private worldStart = { x: 0, y: 0 };
  private animPhase = 0;

  private onSelect: (sel: SelectionEvent | null) => void;
  private onHover: (hover: HoverEvent) => void;

  constructor(
    hostEl: HTMLElement,
    callbacks: {
      onSelect: (sel: SelectionEvent | null) => void;
      onHover: (hover: HoverEvent) => void;
    },
  ) {
    this.hostEl = hostEl;
    this.onSelect = callbacks.onSelect;
    this.onHover = callbacks.onHover;
    this.app = new Application();
  }

  async init(): Promise<void> {
    await this.app.init({
      resizeTo: this.hostEl,
      backgroundColor: 0xe5e2d7,
      antialias: true,
      autoDensity: true,
      resolution: Math.min(window.devicePixelRatio || 1, 2),
    });

    this.hostEl.appendChild(this.app.canvas);
    this.world.sortableChildren = false;
    this.agentsLayer.addChild(this.agentsGraphics);
    this.festivalLayer.addChild(this.festivalGraphics);
    this.tradeArcLayer.addChild(this.tradeArcGraphics);

    // Strictly ordered Z-stack: speech bubbles, trade arcs, labels & selection rings sit above every roof
    this.world.addChild(
      this.terrainLayer,
      this.roadsLayer,
      this.covenantLayer,
      this.structuresLayer,
      this.agentsLayer,
      this.festivalLayer,
      this.selectionLayer,
      this.labelLayer,
      this.tradeArcLayer,
      this.speechLayer,
      this.fxLayer,
    );
    this.app.stage.addChild(this.world);

    this.drawBaseTerrain();
    this.resetCamera();
    this.bindInput();

    this.app.ticker.add((ticker) => {
      const dt = Math.min(ticker.deltaTime, 3);
      this.animPhase += dt * 0.055;

      // Smooth camera fly-to animation
      if (this.camTarget) {
        const ease = 0.14 * dt;
        const curS = this.world.scale.x;
        const nextS = curS + (this.camTarget.scale - curS) * ease;
        this.world.scale.set(nextS);
        this.world.x += (this.camTarget.x - this.world.x) * ease;
        this.world.y += (this.camTarget.y - this.world.y) * ease;

        if (
          Math.abs(this.world.x - this.camTarget.x) < 0.8 &&
          Math.abs(this.world.y - this.camTarget.y) < 0.8 &&
          Math.abs(nextS - this.camTarget.scale) < 0.005
        ) {
          this.world.scale.set(this.camTarget.scale);
          this.world.x = this.camTarget.x;
          this.world.y = this.camTarget.y;
          this.camTarget = null;
          this.renderTopLevelLabels();
        }
      }

      // Animate walking agents along street corridors
      if (this.walkingAgents.length > 0) {
        this.stepWalkingAgents(dt);
      }

      // Animate floating seasonal lanterns / spring blossoms
      if (this.lanterns.length > 0) {
        this.stepFestivalAtmosphere(dt);
      }

      // Animate barter trade arcs soaring between plots
      if (this.activeArcs.length > 0) {
        this.stepTradeArcs(dt);
      }

      // Animate comic speech bubbles (pop-in, float, smooth fade)
      if (this.activeBubbles.length > 0) {
        this.stepSpeechBubbles(dt);
      }

      // Animate pulsing selection ring / home marker
      if (this.snapshot && (this.selectedPlotId !== null || this.selectedLandmarkId !== null || this.homePlotId !== null)) {
        this.renderSelectionOverlay();
      }

      // Fade timelapse highlight pulse
      if (this.highlightTarget && this.highlightAlpha > 0) {
        this.highlightAlpha = Math.max(0, this.highlightAlpha - dt * 0.014);
        this.renderFxLayer();
      }
    });
  }

  setDirectory(entries: ResidentDirectoryEntry[]): void {
    this.directory.clear();
    for (const e of entries) {
      this.directory.set(e.residentId, e);
    }
    if (this.snapshot) {
      this.seedWalkingAgents(this.snapshot);
    }
  }

  setHomePlot(plotId: number | null): void {
    this.homePlotId = plotId;
    if (this.snapshot) {
      this.renderSelectionOverlay();
      this.rebuildLabels();
    }
  }

  setSeasonVisual(theme: string, progressRatio: number): void {
    this.seasonTheme = theme;
    this.seasonProgress = Math.max(0.15, Math.min(1, progressRatio));
    if (this.snapshot) {
      this.seedFestivalLanterns(this.snapshot);
    }
  }

  triggerTradeArc(fromPlotId: number, toPlotId: number): void {
    if (!this.snapshot) return;
    const a = this.snapshot.plots.find((p) => p.plotId === fromPlotId);
    const b = this.snapshot.plots.find((p) => p.plotId === toPlotId);
    if (!a || !b) return;
    const p0 = isoProject(a.x + a.width / 2, a.y + a.height / 2, 28);
    const p1 = isoProject(b.x + b.width / 2, b.y + b.height / 2, 28);
    const midX = (p0.x + p1.x) / 2;
    const midY = Math.min(p0.y, p1.y) - 68;
    // Outbound golden resource orb + return emerald orb
    this.activeArcs.push({ p0, p1, ctrl: { x: midX, y: midY }, t: 0, color: 0xf59e0b });
    this.activeArcs.push({ p0: p1, p1: p0, ctrl: { x: midX, y: midY - 14 }, t: -0.18, color: 0x2d8c5a });
  }

  showSpeechBubble(plotId: number | null, speakerName: string, thought: string, mood = 'FRIENDLY'): void {
    if (!this.snapshot) return;
    const targetPlot =
      (plotId !== null ? this.snapshot.plots.find((p) => p.plotId === plotId) : null) ??
      this.snapshot.plots.find((p) => p.plotId === this.homePlotId) ??
      this.snapshot.plots.find((p) => p.ownerResidentId);
    if (!targetPlot) return;

    // Keep at most 2 concurrent bubbles so the map stays crisp and uncluttered
    while (this.activeBubbles.length >= 2) {
      const oldest = this.activeBubbles.shift();
      if (oldest) this.speechLayer.removeChild(oldest.holder);
    }

    const pt = isoProject(
      targetPlot.x + targetPlot.width / 2,
      targetPlot.y + targetPlot.height / 2,
      (targetPlot.tier > 0 ? 22 + targetPlot.tier * 11 : 20) + 38,
    );

    const accentColor =
      mood === 'RIVALRY' ? 0x8b4cb8 : mood === 'CELEBRATE' || mood === 'FRIENDLY' ? 0x2d6241 : 0xc85a30;

    const cleanThought = thought.length > 92 ? `${thought.slice(0, 89)}…` : thought;
    const scale = this.world.scale.x || 1;
    const invScale = Math.max(0.78, Math.min(1.38, 1 / Math.sqrt(scale)));

    const holder = new Container();
    holder.x = pt.x;
    holder.y = pt.y;
    holder.scale.set(invScale * 0.85);

    const speakerTxt = new Text({
      text: speakerName.toUpperCase(),
      style: new TextStyle({
        fontFamily: 'Space Grotesk, sans-serif',
        fontSize: 9.5,
        fontWeight: '700',
        fill: accentColor,
        letterSpacing: 0.6,
      }),
    });

    const bodyTxt = new Text({
      text: cleanThought,
      style: new TextStyle({
        fontFamily: 'DM Sans, sans-serif',
        fontSize: 11.5,
        fontWeight: '600',
        fill: 0x1a211c,
        wordWrap: true,
        wordWrapWidth: 196,
        lineHeight: 15,
      }),
    });

    const boxW = Math.max(120, Math.min(216, Math.max(speakerTxt.width, bodyTxt.width) + 22));
    const boxH = speakerTxt.height + bodyTxt.height + 16;

    const bg = new Graphics();
    // Soft bubble shadow
    bg.roundRect(-boxW / 2 + 2, -boxH + 3, boxW, boxH, 10).fill({ color: 0x1a211c, alpha: 0.16 });
    // Main cream comic bubble
    bg.roundRect(-boxW / 2, -boxH, boxW, boxH, 10).fill({ color: 0xfffdf8, alpha: 0.98 });
    bg.roundRect(-boxW / 2, -boxH, boxW, boxH, 10).stroke({ color: accentColor, width: 1.7 });
    // Left mood accent stripe
    bg.roundRect(-boxW / 2 + 2, -boxH + 4, 3.5, boxH - 8, 2).fill({ color: accentColor });
    // Pointer tail pointing down toward the house roof
    bg.poly([-6, -1, 6, -1, 0, 8]).fill({ color: 0xfffdf8 });
    bg.moveTo(-6, 0).lineTo(0, 8).lineTo(6, 0).stroke({ color: accentColor, width: 1.5 });

    speakerTxt.x = -boxW / 2 + 12;
    speakerTxt.y = -boxH + 6;
    bodyTxt.x = -boxW / 2 + 12;
    bodyTxt.y = -boxH + 6 + speakerTxt.height + 2;

    holder.addChild(bg, speakerTxt, bodyTxt);
    this.speechLayer.addChild(holder);
    this.activeBubbles.push({ holder, age: 0, duration: 480, baseY: pt.y });
  }

  setShowCovenants(visible: boolean): void {
    this.showCovenants = visible;
    this.covenantLayer.visible = visible;
    this.rebuildLabels();
  }

  setSelection(plotId: number | null, landmarkId: string | null): void {
    this.selectedPlotId = plotId;
    this.selectedLandmarkId = landmarkId;
    if (this.snapshot) {
      this.renderStructures(this.snapshot);
      this.renderSelectionOverlay();
      this.rebuildLabels();
    }
  }

  panToPlot(plotId: number): void {
    if (!this.snapshot) return;
    const plot = this.snapshot.plots.find((p) => p.plotId === plotId);
    if (!plot) return;
    this.flyToGrid(plot.x + plot.width / 2, plot.y + plot.height / 2, 16, Math.max(this.world.scale.x, 1.28));
  }

  panToLandmark(zoneId: string): void {
    if (!this.snapshot) return;
    const lm = this.snapshot.landmarks.find((l) => l.landmarkZoneId === zoneId);
    if (!lm) return;
    this.flyToGrid(lm.x + 5, lm.y + 5, 22, Math.max(this.world.scale.x, 1.25));
  }

  private flyToGrid(gx: number, gy: number, gz: number, targetScale: number): void {
    const vp = this.getVisibleViewportCenter();
    const pt = isoProject(gx, gy, gz);
    this.camTarget = {
      scale: Math.max(0.55, Math.min(2.2, targetScale)),
      x: vp.cx - pt.x * Math.max(0.55, Math.min(2.2, targetScale)),
      y: vp.cy - pt.y * Math.max(0.55, Math.min(2.2, targetScale)),
    };
  }

  updateSnapshot(snapshot: MapSnapshot): void {
    this.snapshot = snapshot;
    this.updateSkyForTick(snapshot.currentTick);
    this.renderRoads(snapshot);
    this.renderCovenants(snapshot);
    this.renderStructures(snapshot);
    this.renderSelectionOverlay();
    this.rebuildLabels();

    if (this.walkingAgents.length === 0) {
      this.seedWalkingAgents(snapshot);
    }
    if (this.lanterns.length === 0) {
      this.seedFestivalLanterns(snapshot);
    }
  }

  private updateSkyForTick(currentTick: number): void {
    const hour = ((currentTick % 96) * 15) / 60;
    let sky = 0xe5e2d7; // Warm sunlit architectural parchment
    this.isEveningLight = false;
    if (hour >= 5 && hour < 7.5) {
      sky = 0xefe1ce; // Warm golden sunrise
    } else if (hour >= 17.5 && hour < 20.5) {
      sky = 0xe8d5c2; // Golden hour dusk
      this.isEveningLight = true;
    } else if (hour >= 20.5 || hour < 5) {
      sky = 0xd2d8df; // Soft twilight evening
      this.isEveningLight = true;
    }
    this.app.renderer.background.color = sky;
  }

  pulseHighlight(gx: number, gy: number, w: number, h: number, label: string): void {
    this.highlightTarget = { x: gx, y: gy, w, h, label };
    this.highlightAlpha = 1;
    this.renderFxLayer();
  }

  zoomBy(factor: number, screenX?: number, screenY?: number): void {
    this.camTarget = null;
    const vp = this.getVisibleViewportCenter();
    const cx = screenX ?? vp.cx;
    const cy = screenY ?? vp.cy;
    const prevScale = this.world.scale.x;
    const nextScale = Math.max(0.45, Math.min(2.6, prevScale * factor));
    const ratio = nextScale / prevScale;

    this.world.x = cx - (cx - this.world.x) * ratio;
    this.world.y = cy - (cy - this.world.y) * ratio;
    this.world.scale.set(nextScale);

    const bucket = Math.round(nextScale * 6);
    if (bucket !== this.lastLabelZoomBucket) {
      this.lastLabelZoomBucket = bucket;
      this.renderTopLevelLabels();
    }
  }

  private getVisibleViewportCenter(): { cx: number; cy: number; availW: number; availH: number } {
    const sw = this.app.screen.width;
    const sh = this.app.screen.height;
    // Account cleanly for right dock (368px + margins), top bar (74px), and bottom timelapse bar (94px)
    const rightDockInset = sw > 960 ? 392 : 0;
    const leftMargin = 20;
    const topInset = 76;
    const bottomInset = 104;
    const availW = Math.max(320, sw - rightDockInset - leftMargin);
    const availH = Math.max(260, sh - topInset - bottomInset);
    return {
      cx: leftMargin + availW * 0.5,
      cy: topInset + availH * 0.5,
      availW,
      availH,
    };
  }

  resetCamera(): void {
    this.camTarget = null;
    const vp = this.getVisibleViewportCenter();
    // Full 100x100 diamond spans ~1400px wide x 730px tall at scale 1.0
    const fitScale = Math.min(vp.availW / 1440, vp.availH / 790) * 0.94;
    const scale = Math.max(0.48, Math.min(1.18, fitScale));
    this.world.scale.set(scale);

    const center = isoProject(50, 50, 6);
    this.world.x = vp.cx - center.x * scale;
    this.world.y = vp.cy - center.y * scale;
    this.lastLabelZoomBucket = Math.round(scale * 6);
    this.renderTopLevelLabels();
  }

  private drawBaseTerrain(): void {
    this.terrainLayer.removeChildren();
    const g = new Graphics();

    // Soft architectural drop shadow beneath miniature diorama plinth
    drawIsoQuad(g, -2.2, -2.2, 104.4, 104.4, -22, 0xb6b2a3, 0.5);

    // 3D plinth cutaway
    drawIsoBox(g, 0, 0, 100, 100, -16, 16, 0xcfdcc0, 0xa89f8b, 0x8b8372);

    // Sunlit North & South Civic Promenade park strips
    drawIsoQuad(g, 2, 1.5, 96, 13.5, 0.25, 0xd8e2cc, 1);
    drawIsoQuad(g, 2, 85, 96, 13.5, 0.25, 0xd8e2cc, 1);

    // Reflecting garden pond near Museum Park (SE corner) & North Park grove
    drawIsoQuad(g, 74, 88, 7.5, 5.5, 0.45, 0x8cc3c9, 0.9, { color: 0x6aa3aa, width: 1 });
    drawIsoQuad(g, 75, 89, 5.5, 3.5, 0.5, 0xa7d7dc, 0.55);

    // Subtle architectural drafting grid lines every 10 tiles
    for (let i = 10; i < 100; i += 10) {
      const a = isoProject(i, 0, 0.4);
      const b = isoProject(i, 100, 0.4);
      g.moveTo(a.x, a.y).lineTo(b.x, b.y).stroke({ color: 0xb6c5a7, width: 0.75, alpha: 0.42 });

      const c = isoProject(0, i, 0.4);
      const d = isoProject(100, i, 0.4);
      g.moveTo(c.x, c.y).lineTo(d.x, d.y).stroke({ color: 0xb6c5a7, width: 0.75, alpha: 0.42 });
    }

    // Lush perimeter cypress & blossom trees framing the island
    const treeSpots: Array<[number, number, boolean]> = [
      [4, 5, false], [8, 4, true], [94, 5, false], [90, 4, true],
      [4, 94, false], [94, 94, true], [72, 91, true],
      [4, 22, false], [4, 40, true], [4, 58, false], [4, 76, false],
      [95, 22, false], [95, 40, false], [95, 58, true], [95, 76, false],
    ];
    for (const [tx, ty, blossom] of treeSpots) {
      this.drawMiniTree(g, tx, ty, 0.5, blossom);
    }

    // Neighborhood Museum Park pavilion on South-East green
    drawIsoQuad(g, 84, 86, 9, 8, 0.7, 0xe9e1cb, 1, { color: 0x9c9178, width: 1 });
    drawIsoBox(g, 85.8, 87.8, 5.4, 4.4, 1.0, 9.5, 0xf8f3e6, 0xdad0bc, 0xbdb29d);
    drawIsoPitchedRoof(g, 85.5, 87.5, 6, 5, 10.5, 5.5, 0x8f7e65, 0x70624d);

    this.terrainLayer.addChild(g);
  }

  private drawMiniTree(g: Graphics, gx: number, gy: number, gz: number, blossom = false): void {
    const base = isoProject(gx, gy, gz);
    g.ellipse(base.x + 2, base.y + 1, 5.5, 2.6).fill({ color: 0x859a72, alpha: 0.48 });
    g.rect(base.x - 1, base.y - 6.5, 2, 6.5).fill({ color: 0x7b5b3d });
    const leafMain = blossom ? 0xe5989b : 0x588b56;
    const leafHi = blossom ? 0xf7bfc1 : 0x79b071;
    g.circle(base.x, base.y - 9.5, 4.8).fill({ color: leafMain });
    g.circle(base.x - 1.5, base.y - 11, 2.6).fill({ color: leafHi });
  }

  private renderRoads(snapshot: MapSnapshot): void {
    this.roadsLayer.removeChildren();
    const g = new Graphics();

    const plotById = new Map<number, PlotSnapshot>(snapshot.plots.map((p) => [p.plotId, p]));

    // Connecting North-South avenues at West & East flanks + Center cross-walk
    drawIsoQuad(g, 8, 14, 3.2, 72.5, 0.5, 0xd1c9ba, 1);
    drawIsoQuad(g, 88.8, 14, 3.2, 72.5, 0.5, 0xd1c9ba, 1);

    for (const road of snapshot.roads) {
      this.drawRoadSegment(g, road, plotById);
    }

    this.roadsLayer.addChild(g);
  }

  private drawRoadSegment(g: Graphics, road: RoadSegment, plotById: Map<number, PlotSnapshot>): void {
    const plots = road.borderingPlotIds
      .map((id) => plotById.get(id))
      .filter((p): p is PlotSnapshot => Boolean(p));

    if (plots.length === 0) return;

    const minX = Math.min(...plots.map((p) => p.x));
    const maxX = Math.max(...plots.map((p) => p.x + p.width));
    const minY = Math.min(...plots.map((p) => p.y));
    const maxY = Math.max(...plots.map((p) => p.y + p.height));

    const roadY = plots.some((p) => p.y > minY) ? minY + 7.2 : maxY + 0.4;
    const roadH = 2.7;

    const fill =
      road.blueprintId === 'ROAD_T2_GARDEN_WALK'
        ? 0xc4ae92
        : road.blueprintId === 'ROAD_T2_NIGHT_PROMENADE'
          ? 0x454868
          : road.blueprintId === 'ROAD_T1_COBBLESTONE'
            ? 0xaeb3ba
            : 0xd6c8ae;

    drawIsoQuad(g, minX - 0.5, roadY, maxX - minX + 1, roadH, 0.6, fill, 1, {
      color: 0x8f8878,
      width: 0.6,
      alpha: 0.45,
    });

    // Subtle crosswalk pavers on upgraded roads
    if (road.blueprintId === 'ROAD_T1_COBBLESTONE') {
      for (let x = minX + 1.5; x < maxX; x += 4.5) {
        drawIsoQuad(g, x, roadY + 0.5, 1.4, roadH - 1, 0.7, 0xc7cbd1, 0.65);
      }
    } else if (road.blueprintId === 'ROAD_T2_GARDEN_WALK') {
      for (let x = minX + 2; x < maxX; x += 7.5) {
        this.drawMiniTree(g, x, roadY + 0.25, 0.85, x % 15 < 7);
      }
    } else if (road.blueprintId === 'ROAD_T2_NIGHT_PROMENADE') {
      for (let x = minX + 3; x < maxX; x += 6.5) {
        const pt = isoProject(x, roadY + 1.35, 5.5);
        g.circle(pt.x, pt.y, 5.5).fill({ color: 0xffb347, alpha: 0.26 });
        g.circle(pt.x, pt.y, 2).fill({ color: 0xffe6a3, alpha: 0.96 });
      }
    }
  }

  private renderCovenants(snapshot: MapSnapshot): void {
    this.covenantLayer.removeChildren();
    this.covenantLayer.visible = this.showCovenants;
    if (snapshot.activeCovenants.length === 0) return;

    const plotById = new Map<number, PlotSnapshot>(snapshot.plots.map((p) => [p.plotId, p]));
    const colors = [0x3d8257, 0xb54b84, 0x3b72a6, 0xc28036];

    snapshot.activeCovenants.forEach((cov, idx) => {
      const tint = colors[idx % colors.length];
      const g = new Graphics();
      const covPlots = cov.plotIds
        .map((id) => plotById.get(id))
        .filter((p): p is PlotSnapshot => Boolean(p));

      for (const p of covPlots) {
        drawIsoQuad(g, p.x - 0.55, p.y - 0.55, p.width + 1.1, p.height + 1.1, 1.0, tint, 0.14, {
          color: tint,
          width: 1.5,
          alpha: 0.72,
        });
      }

      this.covenantLayer.addChild(g);
    });
  }

  private renderStructures(snapshot: MapSnapshot): void {
    this.structuresLayer.removeChildren();

    type DrawItem =
      | { depth: number; kind: 'plot'; data: PlotSnapshot }
      | { depth: number; kind: 'landmark'; data: LandmarkSnapshot };

    const items: DrawItem[] = [
      ...snapshot.plots.map((p) => ({ depth: p.x + p.y + p.width * 0.5, kind: 'plot' as const, data: p })),
      ...snapshot.landmarks.map((l) => ({ depth: l.x + l.y + 5, kind: 'landmark' as const, data: l })),
    ];

    items.sort((a, b) => a.depth - b.depth);

    for (const item of items) {
      if (item.kind === 'plot') {
        this.structuresLayer.addChild(this.createPlotNode(item.data));
      } else {
        this.structuresLayer.addChild(this.createLandmarkNode(item.data));
      }
    }
  }

  private createPlotNode(plot: PlotSnapshot): Container {
    const node = new Container();
    const g = new Graphics();
    const isSelected = this.selectedPlotId === plot.plotId;
    const isHome = this.homePlotId === plot.plotId;
    const isVacant = !plot.ownerResidentId;
    const isBuilding = plot.buildProgress > 0 && plot.buildProgress < 1;

    const palette = plot.aesthetic ? AESTHETIC_PALETTES[plot.aesthetic] : null;
    const lotColor = isVacant ? 0xdce8c5 : (palette?.lot ?? 0xd8dfd0);
    const borderColor = isSelected ? 0xc85a30 : isHome ? 0xd98a1c : isVacant ? 0x628f47 : 0x9aa38e;
    const borderW = isSelected || isHome ? 2.4 : isVacant ? 1.3 : 0.75;

    // Parcel ground pad
    drawIsoQuad(g, plot.x, plot.y, plot.width, plot.height, 1.2, lotColor, 1, {
      color: borderColor,
      width: borderW,
      alpha: isSelected || isHome ? 1 : 0.85,
    });

    if (isVacant) {
      // Friendly golden "+" medallion inviting plot claim
      const center = isoProject(plot.x + plot.width / 2, plot.y + plot.height / 2, 2.2);
      g.circle(center.x, center.y, 5.2).fill({ color: 0xf4b942, alpha: 0.95 });
      g.circle(center.x, center.y, 5.2).stroke({ color: 0x9a640b, width: 0.9 });
      g.moveTo(center.x - 2.6, center.y).lineTo(center.x + 2.6, center.y).stroke({ color: 0x3b2f12, width: 1.4 });
      g.moveTo(center.x, center.y - 2.6).lineTo(center.x, center.y + 2.6).stroke({ color: 0x3b2f12, width: 1.4 });
    } else if (palette) {
      const effectiveTier = Math.max(1, plot.tier);
      const pad = 1.05;
      const bw = plot.width - pad * 2;
      const bh = plot.height - pad * 2;
      const bx = plot.x + pad;
      const by = plot.y + pad;
      const winColor = this.isEveningLight ? palette.windowLit : palette.windowDay;

      // Ground soft contact shadow
      drawIsoQuad(g, bx + 0.55, by + 0.55, bw, bh, 1.3, 0x383d33, 0.22);

      const baseH = effectiveTier === 1 ? 13 : effectiveTier === 2 ? 22 : 32;

      if (plot.aesthetic === 'MINIMALIST_TIMBER') {
        // Warm cedar cabin/pavilion with recessed windows, timber deck & peaked gable
        drawIsoBox(g, bx, by, bw, bh, 1.5, baseH, palette.top, palette.left, palette.right, 0x6e4a27);
        drawFacadeWindows(g, bx, by, bw, bh, 1.5, effectiveTier, 9.5, winColor);
        drawIsoPitchedRoof(g, bx - 0.3, by - 0.3, bw + 0.6, bh + 0.6, 1.5 + baseH, 8.5, palette.roof, palette.roofDark);
        if (effectiveTier >= 2) {
          // Sunlit courtyard deck + cedar pergola beams
          drawIsoBox(g, bx + 0.4, by + bh - 1.3, bw - 0.8, 1.3, 1.5, 4.5, palette.accent, palette.top, palette.left);
        }
        if (effectiveTier >= 3) {
          // Clerestory timber skylight loft
          drawIsoBox(g, bx + 1.2, by + 1.2, bw - 2.4, bh - 2.4, 1.5 + baseH + 4, 5.5, 0xfcf6e8, 0xd9b382, 0xb58a58);
        }
      } else if (plot.aesthetic === 'GARDEN_COTTAGE') {
        // Plaster cottage, terracotta gable, stone chimney & blooming hedges
        drawIsoBox(g, bx, by, bw, bh, 1.5, baseH, palette.top, palette.left, palette.right, 0x99846c);
        drawFacadeWindows(g, bx, by, bw, bh, 1.5, effectiveTier, 9.5, winColor);
        drawIsoPitchedRoof(g, bx - 0.35, by - 0.35, bw + 0.7, bh + 0.7, 1.5 + baseH, 10.5, palette.roof, palette.roofDark);
        // Brick chimney accent
        drawIsoBox(g, bx + 0.8, by + 0.9, 1.0, 1.0, 1.5 + baseH + 4, 8, 0xb55336, 0x913f27, 0x732f1b);
        // Corner garden foliage & blossoms
        this.drawMiniTree(g, plot.x + 1.0, plot.y + plot.height - 0.9, 1.5, effectiveTier >= 2);
        if (effectiveTier >= 2) {
          this.drawMiniTree(g, plot.x + plot.width - 1.0, plot.y + 1.0, 1.5, true);
        }
      } else if (plot.aesthetic === 'NEO_BRUTALIST') {
        // Stepped raw-concrete monolith with ribbon glass & green rooftop terrace
        drawIsoBox(g, bx, by, bw, bh, 1.5, baseH * 0.62, palette.top, palette.left, palette.right, 0x5c5953);
        drawFacadeWindows(g, bx, by, bw, bh, 1.5, 1, 9, winColor);
        drawIsoBox(
          g,
          bx + 0.75,
          by + 0.75,
          bw - 1.5,
          bh - 1.5,
          1.5 + baseH * 0.62,
          baseH * 0.56,
          palette.top,
          palette.left,
          palette.roof,
          0x4c4943,
        );
        if (effectiveTier >= 2) {
          // Rooftop sunken green terrace planter
          drawIsoQuad(g, bx + 1.3, by + 1.3, bw - 2.6, bh - 2.6, 1.5 + baseH * 1.18 + 0.3, palette.accent, 0.9);
        }
      } else {
        // RETRO_NEON midnight tower with glowing neon-pink rim & cyan windows
        drawIsoBox(g, bx, by, bw, bh, 1.5, baseH + 4, palette.top, palette.left, palette.right, 0x101124);
        drawFacadeWindows(g, bx, by, bw, bh, 1.5, effectiveTier, 9.5, palette.windowLit);
        drawIsoQuad(g, bx + 0.25, by + 0.25, bw - 0.5, bh - 0.5, 1.5 + baseH + 4.3, palette.roof, 1, {
          color: palette.accent,
          width: 2.0,
          alpha: 0.98,
        });
        if (effectiveTier >= 2) {
          const spireBase = isoProject(bx + bw / 2, by + bh / 2, 1.5 + baseH + 4.5);
          const spireTop = isoProject(bx + bw / 2, by + bh / 2, 1.5 + baseH + 14);
          g.moveTo(spireBase.x, spireBase.y).lineTo(spireTop.x, spireTop.y).stroke({ color: 0xff6da3, width: 1.4 });
          g.circle(spireTop.x, spireTop.y, 4.2).fill({ color: 0x4df2ff, alpha: 0.32 });
          g.circle(spireTop.x, spireTop.y, 2.0).fill({ color: 0x4df2ff, alpha: 0.95 });
        }
      }

      if (isBuilding) {
        drawIsoQuad(g, bx - 0.25, by - 0.25, bw + 0.5, bh + 0.5, baseH + 10, 0xf59e0b, 0.16, {
          color: 0xd97706,
          width: 1.5,
          alpha: 0.95,
        });
        const barCenter = isoProject(plot.x + plot.width / 2, plot.y + plot.height / 2, baseH + 18);
        g.roundRect(barCenter.x - 16, barCenter.y - 3, 32, 6, 3).fill({ color: 0x1a211c, alpha: 0.88 });
        g.roundRect(barCenter.x - 15, barCenter.y - 2, Math.max(3, 30 * plot.buildProgress), 4, 2).fill({
          color: 0xfbbf24,
        });
      }
    }

    node.addChild(g);
    node.eventMode = 'static';
    node.cursor = 'pointer';

    const ownerInfo = plot.ownerResidentId ? this.directory.get(plot.ownerResidentId) : undefined;
    const ownerShort = ownerInfo ? shortDisplayName(ownerInfo.displayName) : null;

    const getHoverText = () =>
      isVacant
        ? `Plot #${plot.plotId} · Open Founding Seat (Click to Inspect / Claim)`
        : `Plot #${plot.plotId}${ownerShort ? ` · ${ownerShort}` : ''} · Tier ${plot.tier} ${formatEnum(plot.aesthetic ?? 'MINIMALIST_TIMBER')}`;

    node.on('pointerover', (e) => this.onHover({ clientX: e.clientX, clientY: e.clientY, text: getHoverText() }));
    node.on('pointermove', (e) => this.onHover({ clientX: e.clientX, clientY: e.clientY, text: getHoverText() }));
    node.on('pointerout', () => this.onHover({ clientX: 0, clientY: 0, text: null }));

    node.on('pointertap', () => {
      if (this.dragMoved) return;
      this.selectedPlotId = plot.plotId;
      this.selectedLandmarkId = null;
      if (this.snapshot) {
        this.renderStructures(this.snapshot);
        this.renderSelectionOverlay();
        this.rebuildLabels();
      }
      this.onSelect({ kind: 'plot', plot });
    });

    return node;
  }

  private createLandmarkNode(lm: LandmarkSnapshot): Container {
    const node = new Container();
    const g = new Graphics();
    const isSelected = this.selectedLandmarkId === lm.landmarkZoneId;
    const size = 10;

    const padColor =
      lm.status === 'COMPLETED'
        ? 0xf5ecd6
        : lm.status === 'BUILDING'
          ? 0xf6e6c5
          : lm.status === 'LOCKED'
            ? 0xc4d4b6
            : 0xe3e4d8;

    drawIsoQuad(g, lm.x, lm.y, size, size, 1.4, padColor, 1, {
      color: isSelected ? 0xc85a30 : lm.status === 'COMPLETED' ? 0xc7892b : 0x9aa38e,
      width: isSelected ? 2.6 : 1.5,
    });

    if (lm.status === 'COMPLETED' || lm.status === 'BUILDING') {
      const h = lm.status === 'COMPLETED' ? 28 : 16;

      if (lm.blueprintId === 'LM_BOTANICAL_CONSERVATORY') {
        drawIsoBox(g, lm.x + 1.5, lm.y + 1.5, 7, 7, 1.6, h * 0.52, 0x9bd6c6, 0x77b8a8, 0x579888);
        const dome = isoProject(lm.x + 5, lm.y + 5, h * 0.52 + 4);
        g.ellipse(dome.x, dome.y - 6, 26, 16).fill({ color: 0xc2f2e5, alpha: 0.88 });
        g.ellipse(dome.x, dome.y - 6, 26, 16).stroke({ color: 0x357564, width: 1.6 });
        g.ellipse(dome.x, dome.y - 6, 14, 15).stroke({ color: 0x357564, width: 0.9, alpha: 0.5 });
      } else if (lm.blueprintId === 'LM_ROOFTOP_CINEMA') {
        drawIsoBox(g, lm.x + 1.3, lm.y + 1.3, 7.4, 7.4, 1.6, h, 0x3b3f61, 0x2a2d4a, 0x1d1f36);
        drawIsoBox(g, lm.x + 2, lm.y + 2, 5.8, 0.9, 1.6 + h, 14, 0xfdfcf5, 0xdfe8f6, 0xff4d8d);
      } else if (lm.blueprintId === 'LM_MUSIC_PAVILION') {
        drawIsoBox(g, lm.x + 1.4, lm.y + 1.4, 7.2, 7.2, 1.6, h * 0.58, 0xebd1b0, 0xc7a379, 0xa37e55);
        drawIsoPitchedRoof(g, lm.x + 0.9, lm.y + 0.9, 8.2, 8.2, 1.6 + h * 0.58, 16, 0xd46348, 0xa6442d);
      } else if (lm.blueprintId === 'LM_NEIGHBORHOOD_COURT') {
        // Painted neighborhood sports court with lines & bleachers
        drawIsoQuad(g, lm.x + 1.1, lm.y + 1.1, 7.8, 7.8, 2.0, 0x4b8761, 1, { color: 0xfdfaf2, width: 1.2 });
        drawIsoQuad(g, lm.x + 2.3, lm.y + 2.3, 5.4, 5.4, 2.2, 0xc96b45, 0.9, { color: 0xfdfaf2, width: 1.0 });
        drawIsoBox(g, lm.x + 1.1, lm.y + 0.4, 7.8, 1.1, 1.6, 8, 0xdfd5c3, 0xbeb39f, 0x9d927e);
      } else if (lm.blueprintId === 'LM_NIGHT_MARKET_HALL') {
        // Grand festival market hall with glowing hanging lanterns
        drawIsoBox(g, lm.x + 1.3, lm.y + 1.3, 7.4, 7.4, 1.6, h * 0.65, 0x52455c, 0x3b3145, 0x2b2333);
        drawIsoPitchedRoof(g, lm.x + 0.9, lm.y + 0.9, 8.2, 8.2, 1.6 + h * 0.65, 11, 0xd9603b, 0xa64123);
        for (let i = 0; i < 4; i++) {
          const lp = isoProject(lm.x + 2.2 + i * 1.9, lm.y + 9.0, 11);
          g.circle(lp.x, lp.y, 2.5).fill({ color: 0xffd166, alpha: 0.95 });
        }
      } else {
        // Corner Café & South Waterfront Pier pavilion with terracotta awning
        drawIsoBox(g, lm.x + 1.3, lm.y + 1.3, 7.4, 7.4, 1.6, h * 0.68, 0xf3e1c7, 0xd4b28a, 0xb58d63);
        drawFacadeWindows(g, lm.x + 1.3, lm.y + 1.3, 7.4, 7.4, 1.6, 2, 8, 0xffe49e);
        drawIsoPitchedRoof(g, lm.x + 1.0, lm.y + 1.0, 8.0, 8.0, 1.6 + h * 0.68, 10.5, 0xc85a30, 0x964022);
      }

      if (lm.status === 'BUILDING') {
        const bar = isoProject(lm.x + 5, lm.y + 5, h + 18);
        g.roundRect(bar.x - 22, bar.y - 3, 44, 7, 3.5).fill({ color: 0x1a211c, alpha: 0.88 });
        g.roundRect(bar.x - 21, bar.y - 2, Math.max(4, 42 * lm.buildProgress), 5, 2.5).fill({ color: 0xf59e0b });
      } else {
        const badgePt = isoProject(lm.x + 5, lm.y + 5, h + 17);
        g.circle(badgePt.x, badgePt.y, 7.5).fill({ color: 0xd97706, alpha: 0.25 });
        g.circle(badgePt.x, badgePt.y, 4.2).fill({ color: 0xf59e0b });
      }
    } else if (lm.status === 'LOCKED') {
      this.drawMiniTree(g, lm.x + 3, lm.y + 3, 1.5, true);
      this.drawMiniTree(g, lm.x + 7, lm.y + 6, 1.5, false);
    }

    node.addChild(g);
    node.eventMode = 'static';
    node.cursor = 'pointer';

    const title = formatLandmarkTitle(lm.landmarkZoneId, lm.blueprintId);
    const hoverLabel =
      lm.status === 'COMPLETED'
        ? `${lm.landmarkZoneId} · ${title} (${lm.coOwners.length} Co-Owners · Stage 2 Human Chat)`
        : lm.status === 'BUILDING'
          ? `${lm.landmarkZoneId} · ${title} (Building ${Math.round(lm.buildProgress * 100)}%)`
          : `${lm.landmarkZoneId} · Open Landmark Zone`;

    node.on('pointerover', (e) => this.onHover({ clientX: e.clientX, clientY: e.clientY, text: hoverLabel }));
    node.on('pointermove', (e) => this.onHover({ clientX: e.clientX, clientY: e.clientY, text: hoverLabel }));
    node.on('pointerout', () => this.onHover({ clientX: 0, clientY: 0, text: null }));

    node.on('pointertap', () => {
      if (this.dragMoved) return;
      this.selectedPlotId = null;
      this.selectedLandmarkId = lm.landmarkZoneId;
      if (this.snapshot) {
        this.renderStructures(this.snapshot);
        this.renderSelectionOverlay();
        this.rebuildLabels();
      }
      this.onSelect({ kind: 'landmark', landmark: lm });
    });

    return node;
  }

  // ── Animated Walking Agents along the Street Grid ────────────────────────

  private seedWalkingAgents(snapshot: MapSnapshot): void {
    const claimedPlots = snapshot.plots.filter((p) => p.ownerResidentId);
    if (claimedPlots.length === 0) return;

    const landmarks = snapshot.landmarks.filter((l) => l.status === 'COMPLETED');
    const maxAgents = Math.min(18, claimedPlots.length);
    const agents: WalkingAgent[] = [];

    for (let i = 0; i < maxAgents; i++) {
      const plot = claimedPlots[Math.floor((i * claimedPlots.length) / maxAgents)];
      const dir = plot.ownerResidentId ? this.directory.get(plot.ownerResidentId) : undefined;
      const specialty = dir?.specialty ?? 'TIMBERCRAFT';
      const color = SPECIALTY_AGENT_COLORS[specialty] ?? 0xc85a30;

      // Build street-aligned L-shaped loop from home street -> avenue -> landmark/neighbor street
      const homeStreetY = plot.y + plot.height + 1.2;
      const avenueX = plot.x < 50 ? 9.6 : 90.4;
      const targetLm = landmarks.length > 0 ? landmarks[i % landmarks.length] : null;
      const destX = targetLm ? targetLm.x + 5 : plot.x + 18;
      const destY = targetLm ? (targetLm.y < 50 ? 15.2 : 84.5) : homeStreetY;

      const waypoints = [
        { x: plot.x + 3.5, y: homeStreetY },
        { x: avenueX, y: homeStreetY },
        { x: avenueX, y: destY },
        { x: Math.max(12, Math.min(88, destX)), y: destY },
        { x: avenueX, y: destY },
        { x: avenueX, y: homeStreetY },
      ];

      agents.push({
        residentId: plot.ownerResidentId!,
        name: dir ? shortDisplayName(dir.displayName) : `Neighbor #${plot.plotId}`,
        color,
        waypoints,
        segIdx: i % waypoints.length,
        t: (i * 0.37) % 1,
        speed: 0.045 + (i % 4) * 0.012,
        phase: i * 1.1,
      });
    }

    this.walkingAgents = agents;
  }

  private stepWalkingAgents(dt: number): void {
    const g = this.agentsGraphics;
    g.clear();

    for (const a of this.walkingAgents) {
      const from = a.waypoints[a.segIdx];
      const to = a.waypoints[(a.segIdx + 1) % a.waypoints.length];
      const segLen = Math.max(1, Math.hypot(to.x - from.x, to.y - from.y));
      a.t += (a.speed * dt) / segLen;
      if (a.t >= 1) {
        a.t -= 1;
        a.segIdx = (a.segIdx + 1) % a.waypoints.length;
      }

      const curFrom = a.waypoints[a.segIdx];
      const curTo = a.waypoints[(a.segIdx + 1) % a.waypoints.length];
      const gx = curFrom.x + (curTo.x - curFrom.x) * a.t;
      const gy = curFrom.y + (curTo.y - curFrom.y) * a.t;
      const bob = Math.abs(Math.sin(this.animPhase * 4.5 + a.phase)) * 1.6;
      const pt = isoProject(gx, gy, 1.2);

      // Ground contact shadow
      g.ellipse(pt.x, pt.y + 0.8, 3.2, 1.6).fill({ color: 0x222923, alpha: 0.32 });
      // Stylized miniature coat torso
      g.roundRect(pt.x - 2.1, pt.y - 6.2 - bob, 4.2, 5.2, 2).fill({ color: a.color });
      g.roundRect(pt.x - 2.1, pt.y - 6.2 - bob, 4.2, 5.2, 2).stroke({ color: 0xffffff, width: 0.6, alpha: 0.6 });
      // Warm head dot
      g.circle(pt.x, pt.y - 8.2 - bob, 2.0).fill({ color: 0xfbe5cc });
      g.circle(pt.x, pt.y - 8.2 - bob, 2.0).stroke({ color: 0x453528, width: 0.5 });
    }
  }

  // ── Always-Visible Selection Ring & Home Pin Overlay ─────────────────────

  private renderSelectionOverlay(): void {
    this.selectionLayer.removeChildren();
    if (!this.snapshot) return;

    const g = new Graphics();
    const pulse = 0.55 + 0.45 * Math.sin(this.animPhase * 2.2);

    // Subtle home indicator pin on signed-in player's plot
    if (this.homePlotId !== null && this.homePlotId !== this.selectedPlotId) {
      const homePlot = this.snapshot.plots.find((p) => p.plotId === this.homePlotId);
      if (homePlot) {
        drawIsoQuad(g, homePlot.x - 0.5, homePlot.y - 0.5, homePlot.width + 1, homePlot.height + 1, 1.8, 0xd98a1c, 0.14, {
          color: 0xd98a1c,
          width: 2.0,
          alpha: 0.85,
        });
        const pin = isoProject(homePlot.x + homePlot.width / 2, homePlot.y + homePlot.height / 2, 46 + pulse * 3);
        this.drawPinMarker(g, pin.x, pin.y, 0xd98a1c, 0xfffaf0);
      }
    }

    // Prominent pulsing selection halo + floating marker on active selected Plot or Landmark
    if (this.selectedPlotId !== null) {
      const plot = this.snapshot.plots.find((p) => p.plotId === this.selectedPlotId);
      if (plot) {
        drawIsoQuad(g, plot.x - 0.9, plot.y - 0.9, plot.width + 1.8, plot.height + 1.8, 2.0, 0xc85a30, 0.18 * pulse, {
          color: 0xc85a30,
          width: 3.0,
          alpha: 0.95,
        });
        const pinZ = plot.tier > 0 ? 18 + plot.tier * 11 : 18;
        const pin = isoProject(plot.x + plot.width / 2, plot.y + plot.height / 2, pinZ + 12 + pulse * 4);
        this.drawPinMarker(g, pin.x, pin.y, 0xc85a30, 0xffffff);
      }
    } else if (this.selectedLandmarkId !== null) {
      const lm = this.snapshot.landmarks.find((l) => l.landmarkZoneId === this.selectedLandmarkId);
      if (lm) {
        drawIsoQuad(g, lm.x - 0.9, lm.y - 0.9, 11.8, 11.8, 2.2, 0xc85a30, 0.2 * pulse, {
          color: 0xc85a30,
          width: 3.0,
          alpha: 0.95,
        });
        const pin = isoProject(lm.x + 5, lm.y + 5, 56 + pulse * 4);
        this.drawPinMarker(g, pin.x, pin.y, 0xc85a30, 0xffffff);
      }
    }

    this.selectionLayer.addChild(g);
  }

  private drawPinMarker(g: Graphics, x: number, y: number, fill: number, dot: number): void {
    g.circle(x, y - 8, 8).fill({ color: fill });
    g.circle(x, y - 8, 8).stroke({ color: 0xffffff, width: 1.8 });
    g.poly([x - 5.5, y - 4, x + 5.5, y - 4, x, y + 4]).fill({ color: fill });
    g.circle(x, y - 8, 3).fill({ color: dot });
  }

  // ── Top-Level Pill Labels with Z-Priority & Bounding-Box Collision Avoidance ──

  private rebuildLabels(): void {
    if (!this.snapshot) return;
    const specs: FloatingLabelSpec[] = [];

    // 1. Selected plot or home plot label (highest priority!)
    if (this.selectedPlotId !== null) {
      const p = this.snapshot.plots.find((pl) => pl.plotId === this.selectedPlotId);
      if (p) {
        const owner = p.ownerResidentId ? this.directory.get(p.ownerResidentId) : undefined;
        const text = owner ? `Plot #${p.plotId} · ${shortDisplayName(owner.displayName)}` : `Plot #${p.plotId} · Vacant`;
        specs.push({
          id: `sel-plot-${p.plotId}`,
          gx: p.x + p.width / 2,
          gy: p.y + p.height / 2,
          gz: (p.tier > 0 ? 18 + p.tier * 11 : 18) + 30,
          text,
          priority: 100,
          minZoom: 0.3,
          bgColor: 0xc85a30,
          borderColor: 0xffffff,
          textColor: 0xffffff,
          isSelected: true,
        });
      }
    }

    if (this.homePlotId !== null && this.homePlotId !== this.selectedPlotId) {
      const hp = this.snapshot.plots.find((pl) => pl.plotId === this.homePlotId);
      if (hp) {
        specs.push({
          id: `home-plot-${hp.plotId}`,
          gx: hp.x + hp.width / 2,
          gy: hp.y + hp.height / 2,
          gz: 64,
          text: `My Home · #${hp.plotId}`,
          priority: 90,
          minZoom: 0.4,
          bgColor: 0xfff8e6,
          borderColor: 0xd98a1c,
          textColor: 0x7a4b06,
        });
      }
    }

    // 2. Landmarks (pill labels strictly above all roofs, unique zone-aware names)
    for (const lm of this.snapshot.landmarks) {
      const isSelected = this.selectedLandmarkId === lm.landmarkZoneId;
      const title = lm.blueprintId ? formatLandmarkTitle(lm.landmarkZoneId, lm.blueprintId) : lm.landmarkZoneId;
      specs.push({
        id: `lm-${lm.landmarkZoneId}`,
        gx: lm.x + 5,
        gy: lm.y + 5,
        gz: lm.status === 'COMPLETED' ? 54 : 30,
        text: `${lm.landmarkZoneId} · ${title}`,
        priority: isSelected ? 98 : lm.status === 'COMPLETED' ? 60 : 40,
        minZoom: isSelected ? 0.3 : 0.62,
        bgColor: isSelected ? 0xc85a30 : 0xfdfaf2,
        borderColor: isSelected ? 0xffffff : lm.status === 'COMPLETED' ? 0xd98a1c : 0x9aa38e,
        textColor: isSelected ? 0xffffff : 0x262118,
        isSelected,
      });
    }

    // 3. Active Zoning Covenant labels (when toggled on)
    if (this.showCovenants) {
      const plotById = new Map<number, PlotSnapshot>(this.snapshot.plots.map((p) => [p.plotId, p]));
      const colors = [0x3d8257, 0xb54b84, 0x3b72a6, 0xc28036];
      this.snapshot.activeCovenants.forEach((cov, idx) => {
        const covPlots = cov.plotIds.map((id) => plotById.get(id)).filter((p): p is PlotSnapshot => Boolean(p));
        if (covPlots.length === 0) return;
        const cx = covPlots.reduce((s, p) => s + p.x + p.width / 2, 0) / covPlots.length;
        const cy = covPlots.reduce((s, p) => s + p.y + p.height / 2, 0) / covPlots.length;
        specs.push({
          id: `cov-${cov.covenantId}`,
          gx: cx,
          gy: cy,
          gz: 48,
          text: cov.districtName.toUpperCase(),
          priority: 52,
          minZoom: 0.55,
          bgColor: 0xfdfcf7,
          borderColor: colors[idx % colors.length],
          textColor: 0x1a211c,
        });
      });
    }

    // 4. Museum Park (low priority, shown when zoomed in enough without colliding)
    specs.push({
      id: 'museum-park',
      gx: 88.5,
      gy: 90,
      gz: 24,
      text: 'MUSEUM PARK',
      priority: 25,
      minZoom: 0.78,
      bgColor: 0xf6f1e4,
      borderColor: 0x9c9178,
      textColor: 0x4b4337,
    });

    specs.sort((a, b) => b.priority - a.priority);
    this.labelSpecs = specs;
    this.renderTopLevelLabels();
  }

  private renderTopLevelLabels(): void {
    this.labelLayer.removeChildren();
    const scale = this.world.scale.x || 1;
    const invScale = Math.max(0.75, Math.min(1.45, 1 / Math.sqrt(scale)));

    // 2D bounding-box collision table in world space so pills NEVER overlap each other
    const placed: Array<{ x1: number; y1: number; x2: number; y2: number }> = [];

    for (const spec of this.labelSpecs) {
      if (scale < spec.minZoom && !spec.isSelected) continue;

      const pt = isoProject(spec.gx, spec.gy, spec.gz);
      const txt = new Text({
        text: spec.text,
        style: new TextStyle({
          fontFamily: 'Space Grotesk, sans-serif',
          fontSize: 10.5,
          fontWeight: '700',
          fill: spec.textColor,
          letterSpacing: 0.35,
        }),
      });
      txt.anchor.set(0.5);

      const padX = 8;
      const pillW = (txt.width + padX * 2) * invScale;
      const pillH = 20 * invScale;
      const margin = 4;

      const box = {
        x1: pt.x - pillW / 2 - margin,
        y1: pt.y - pillH / 2 - margin,
        x2: pt.x + pillW / 2 + margin,
        y2: pt.y + pillH / 2 + margin,
      };

      const collides = placed.some(
        (b) => !(box.x2 < b.x1 || box.x1 > b.x2 || box.y2 < b.y1 || box.y1 > b.y2),
      );
      if (collides && !spec.isSelected) continue;
      placed.push(box);

      const holder = new Container();
      holder.x = pt.x;
      holder.y = pt.y;
      holder.scale.set(invScale);

      const pill = new Graphics();
      const w = txt.width + padX * 2;
      const h = 20;
      pill.roundRect(-w / 2, -h / 2, w, h, 10);
      pill.fill({ color: spec.bgColor, alpha: 0.95 });
      pill.stroke({ color: spec.borderColor, width: spec.isSelected ? 1.8 : 1.3, alpha: 0.95 });

      holder.addChild(pill, txt);
      this.labelLayer.addChild(holder);
    }
  }

  // ── Festival Lanterns, Animated Trade Arcs & Floating Speech Bubbles ─────

  private seedFestivalLanterns(snapshot: MapSnapshot): void {
    const done = snapshot.landmarks.filter((l) => l.status === 'COMPLETED');
    const count = Math.max(8, Math.min(28, Math.round(10 + this.seasonProgress * 18)));
    const items: Array<{ gx: number; gy: number; gz: number; speed: number; sway: number; phase: number }> = [];
    for (let i = 0; i < count; i++) {
      const anchor = done.length > 0 ? done[i % done.length] : { x: 20 + (i * 11) % 60, y: 20 + (i * 17) % 60 };
      items.push({
        gx: anchor.x + 2 + ((i * 3.7) % 7),
        gy: anchor.y + 2 + ((i * 5.3) % 7),
        gz: 12 + ((i * 19) % 44),
        speed: 0.14 + (i % 4) * 0.04,
        sway: 1.8 + (i % 3) * 0.9,
        phase: i * 1.4,
      });
    }
    this.lanterns = items;
  }

  private stepFestivalAtmosphere(dt: number): void {
    const g = this.festivalGraphics;
    g.clear();
    const isBlossom = this.seasonTheme === 'BLOSSOM_CANOPY';
    const outerColor = isBlossom ? 0xf9a8d4 : 0xffb347;
    const coreColor = isBlossom ? 0xfff0f6 : 0xfff1b8;

    for (const l of this.lanterns) {
      l.gz += l.speed * dt;
      if (l.gz > 66) l.gz = 10;
      const alpha = l.gz < 16 ? (l.gz - 10) / 6 : l.gz > 56 ? (66 - l.gz) / 10 : 0.85;
      const pt = isoProject(l.gx, l.gy, l.gz);
      const sx = pt.x + Math.sin(this.animPhase * 1.6 + l.phase) * l.sway;
      const sy = pt.y;
      g.circle(sx, sy, 4.4).fill({ color: outerColor, alpha: 0.24 * alpha });
      g.circle(sx, sy, 2.0).fill({ color: coreColor, alpha: 0.92 * alpha });
    }
  }

  private stepTradeArcs(dt: number): void {
    const g = this.tradeArcGraphics;
    g.clear();

    for (let i = this.activeArcs.length - 1; i >= 0; i--) {
      const arc = this.activeArcs[i];
      arc.t += 0.022 * dt;
      if (arc.t >= 1.25) {
        this.activeArcs.splice(i, 1);
        continue;
      }
      if (arc.t < 0) continue;

      // Soft trajectory arc trail
      const trailAlpha = Math.max(0, 1 - Math.max(0, arc.t - 0.8) * 2.4) * 0.45;
      g.moveTo(arc.p0.x, arc.p0.y);
      for (let s = 1; s <= 14; s++) {
        const u = s / 14;
        const x = (1 - u) * (1 - u) * arc.p0.x + 2 * (1 - u) * u * arc.ctrl.x + u * u * arc.p1.x;
        const y = (1 - u) * (1 - u) * arc.p0.y + 2 * (1 - u) * u * arc.ctrl.y + u * u * arc.p1.y;
        g.lineTo(x, y);
      }
      g.stroke({ color: arc.color, width: 1.8, alpha: trailAlpha });

      // Animated flying parcel orb
      if (arc.t <= 1) {
        const u = arc.t;
        const px = (1 - u) * (1 - u) * arc.p0.x + 2 * (1 - u) * u * arc.ctrl.x + u * u * arc.p1.x;
        const py = (1 - u) * (1 - u) * arc.p0.y + 2 * (1 - u) * u * arc.ctrl.y + u * u * arc.p1.y;
        g.circle(px, py, 7.5).fill({ color: arc.color, alpha: 0.28 });
        g.circle(px, py, 3.8).fill({ color: arc.color, alpha: 0.98 });
        g.circle(px, py, 1.8).fill({ color: 0xffffff, alpha: 0.95 });
      } else {
        // Gentle landing ripple ring
        const burst = (arc.t - 1) / 0.25;
        g.circle(arc.p1.x, arc.p1.y, 4 + burst * 16).stroke({
          color: arc.color,
          width: 2.0,
          alpha: Math.max(0, 1 - burst),
        });
      }
    }
  }

  private stepSpeechBubbles(dt: number): void {
    const scale = this.world.scale.x || 1;
    const baseInv = Math.max(0.78, Math.min(1.38, 1 / Math.sqrt(scale)));

    for (let i = this.activeBubbles.length - 1; i >= 0; i--) {
      const b = this.activeBubbles[i];
      b.age += dt;
      if (b.age >= b.duration) {
        this.speechLayer.removeChild(b.holder);
        this.activeBubbles.splice(i, 1);
        continue;
      }

      // Snappy pop-in over first 14 frames, gentle float, soft fade-out over final 40 frames
      const pop = b.age < 14 ? 0.72 + 0.28 * Math.min(1, b.age / 14) : 1;
      const fadeOut = b.age > b.duration - 40 ? Math.max(0, (b.duration - b.age) / 40) : 1;
      b.holder.scale.set(baseInv * pop);
      b.holder.y = b.baseY - Math.sin(b.age * 0.05) * 2.5 - (1 - fadeOut) * 8;
      b.holder.alpha = Math.min(1, b.age / 10) * fadeOut;
    }
  }

  private renderFxLayer(): void {
    this.fxLayer.removeChildren();
    if (!this.highlightTarget || this.highlightAlpha <= 0.02) return;

    const { x, y, w, h, label } = this.highlightTarget;
    const g = new Graphics();
    drawIsoQuad(g, x - 0.8, y - 0.8, w + 1.6, h + 1.6, 2.5, 0xf59e0b, 0.25 * this.highlightAlpha, {
      color: 0xd97706,
      width: 2.8,
      alpha: this.highlightAlpha,
    });

    const top = isoProject(x + w / 2, y + h / 2, 58 + (1 - this.highlightAlpha) * 16);
    const txt = new Text({
      text: label,
      style: new TextStyle({
        fontFamily: 'DM Sans, sans-serif',
        fontSize: 11,
        fontWeight: '700',
        fill: 0x1a211c,
      }),
    });
    txt.anchor.set(0.5);
    txt.x = top.x;
    txt.y = top.y;
    txt.alpha = this.highlightAlpha;

    const pill = new Graphics();
    pill.roundRect(top.x - txt.width / 2 - 9, top.y - 10, txt.width + 18, 20, 10);
    pill.fill({ color: 0xfff8e1, alpha: 0.96 * this.highlightAlpha });
    pill.stroke({ color: 0xd97706, width: 1.5, alpha: this.highlightAlpha });

    this.fxLayer.addChild(g, pill, txt);
  }

  private bindInput(): void {
    const canvas = this.app.canvas;
    canvas.style.cursor = 'grab';

    canvas.addEventListener('pointerdown', (e) => {
      this.camTarget = null;
      this.isDragging = true;
      this.dragMoved = false;
      this.dragStart = { x: e.clientX, y: e.clientY };
      this.worldStart = { x: this.world.x, y: this.world.y };
      canvas.style.cursor = 'grabbing';
    });

    window.addEventListener('pointermove', (e) => {
      if (!this.isDragging) return;
      const dx = e.clientX - this.dragStart.x;
      const dy = e.clientY - this.dragStart.y;
      if (Math.hypot(dx, dy) > 5) {
        this.dragMoved = true;
      }
      this.world.x = this.worldStart.x + dx;
      this.world.y = this.worldStart.y + dy;
    });

    window.addEventListener('pointerup', () => {
      this.isDragging = false;
      canvas.style.cursor = 'grab';
    });

    canvas.addEventListener(
      'wheel',
      (e) => {
        e.preventDefault();
        const factor = e.deltaY < 0 ? 1.12 : 0.89;
        const rect = canvas.getBoundingClientRect();
        this.zoomBy(factor, e.clientX - rect.left, e.clientY - rect.top);
      },
      { passive: false },
    );

    window.addEventListener('keydown', (e) => {
      const tag = (e.target as HTMLElement | null)?.tagName;
      if (tag === 'INPUT' || tag === 'TEXTAREA') return;
      const step = 36;
      if (e.key === 'ArrowUp' || e.key === 'w') {
        this.camTarget = null;
        this.world.y += step;
      } else if (e.key === 'ArrowDown' || e.key === 's') {
        this.camTarget = null;
        this.world.y -= step;
      } else if (e.key === 'ArrowLeft' || e.key === 'a') {
        this.camTarget = null;
        this.world.x += step;
      } else if (e.key === 'ArrowRight' || e.key === 'd') {
        this.camTarget = null;
        this.world.x -= step;
      }
    });

    window.addEventListener('resize', () => {
      this.resetCamera();
    });
  }
}

function shortDisplayName(name: string): string {
  const idx = name.indexOf('#');
  return idx > 1 ? name.slice(0, idx).trim() : name.trim();
}

function formatEnum(val: string): string {
  return val
    .toLowerCase()
    .split('_')
    .map((w) => w.charAt(0).toUpperCase() + w.slice(1))
    .join(' ');
}
