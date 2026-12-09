import { Application, Container, Graphics, Text, TextStyle } from 'pixi.js';
import { AestheticTag, LandmarkSnapshot, MapSnapshot, PlotSnapshot, RoadSegment } from '../types';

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
  accent: number;
  lot: number;
}

const AESTHETIC_PALETTES: Record<AestheticTag, StylePalette> = {
  MINIMALIST_TIMBER: {
    top: 0xe6c89e,
    left: 0xc2935b,
    right: 0x9b6f3d,
    roof: 0x74502b,
    accent: 0xfbf4e4,
    lot: 0xd9e1c7,
  },
  GARDEN_COTTAGE: {
    top: 0xf4ece0,
    left: 0xdccbb5,
    right: 0xbda78e,
    roof: 0xc96442,
    accent: 0x4b8f60,
    lot: 0xcce0be,
  },
  NEO_BRUTALIST: {
    top: 0xdad7d0,
    left: 0xb5b0a6,
    right: 0x8d887f,
    roof: 0x625e57,
    accent: 0x2f3b45,
    lot: 0xd6d6cf,
  },
  RETRO_NEON: {
    top: 0x3b3d63,
    left: 0x2a2c4a,
    right: 0x1d1e36,
    roof: 0x4b3f72,
    accent: 0xff5e8a,
    lot: 0xc9cdd8,
  },
};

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

  // Right (south-east) face
  g.poly([t2.x, t2.y, t1.x, t1.y, b1.x, b1.y, b2.x, b2.y]);
  g.fill({ color: rightColor });

  // Top roof/slab face
  g.poly([t0.x, t0.y, t1.x, t1.y, t2.x, t2.y, t3.x, t3.y]);
  g.fill({ color: topColor });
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
}

/**
 * Thin PixiJS v8 Isometric 2.5D Neighborhood Renderer for District 50's 100x100 tile grid.
 */
export class IsometricMapRenderer {
  private app: Application;
  private world = new Container();
  private terrainLayer = new Container();
  private roadsLayer = new Container();
  private covenantLayer = new Container();
  private structuresLayer = new Container();
  private fxLayer = new Container();

  private hostEl: HTMLElement;
  private snapshot: MapSnapshot | null = null;
  private showCovenants = true;
  private selectedPlotId: number | null = null;
  private selectedLandmarkId: string | null = null;
  private highlightTarget: { x: number; y: number; w: number; h: number; label: string } | null = null;
  private highlightAlpha = 0;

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
      backgroundColor: 0xe6e4da,
      antialias: true,
      autoDensity: true,
      resolution: Math.min(window.devicePixelRatio || 1, 2),
    });

    this.hostEl.appendChild(this.app.canvas);
    this.world.sortableChildren = false;
    this.world.addChild(
      this.terrainLayer,
      this.roadsLayer,
      this.covenantLayer,
      this.structuresLayer,
      this.fxLayer,
    );
    this.app.stage.addChild(this.world);

    this.drawBaseTerrain();
    this.resetCamera();
    this.bindInput();

    this.app.ticker.add((ticker) => {
      this.animPhase += ticker.deltaTime * 0.05;
      if (this.highlightTarget && this.highlightAlpha > 0) {
        this.highlightAlpha = Math.max(0, this.highlightAlpha - ticker.deltaTime * 0.012);
        this.renderFxLayer();
      }
    });
  }

  setShowCovenants(visible: boolean): void {
    this.showCovenants = visible;
    this.covenantLayer.visible = visible;
  }

  setSelection(plotId: number | null, landmarkId: string | null): void {
    this.selectedPlotId = plotId;
    this.selectedLandmarkId = landmarkId;
    if (this.snapshot) {
      this.renderStructures(this.snapshot);
    }
  }

  updateSnapshot(snapshot: MapSnapshot): void {
    this.snapshot = snapshot;
    this.updateSkyForTick(snapshot.currentTick);
    this.renderRoads(snapshot);
    this.renderCovenants(snapshot);
    this.renderStructures(snapshot);
  }

  private updateSkyForTick(currentTick: number): void {
    // 96 ticks = 24 in-game hours (4 ticks = 1 hour). Shift backdrop gently across sunrise, day, dusk, and twilight!
    const hour = ((currentTick % 96) * 15) / 60;
    let sky = 0xe6e4da; // Sunlit architectural parchment day
    if (hour >= 5 && hour < 7.5) {
      sky = 0xefe2d0; // Warm golden sunrise
    } else if (hour >= 17.5 && hour < 20.5) {
      sky = 0xe9d8c7; // Golden hour dusk
    } else if (hour >= 20.5 || hour < 5) {
      sky = 0xcfd6de; // Soft twilight evening
    }
    this.app.renderer.background.color = sky;
  }

  pulseHighlight(gx: number, gy: number, w: number, h: number, label: string): void {
    this.highlightTarget = { x: gx, y: gy, w, h, label };
    this.highlightAlpha = 1;
    this.renderFxLayer();
  }

  zoomBy(factor: number, screenX?: number, screenY?: number): void {
    const cx = screenX ?? this.app.screen.width / 2;
    const cy = screenY ?? this.app.screen.height / 2;
    const prevScale = this.world.scale.x;
    const nextScale = Math.max(0.45, Math.min(2.8, prevScale * factor));
    const ratio = nextScale / prevScale;

    this.world.x = cx - (cx - this.world.x) * ratio;
    this.world.y = cy - (cy - this.world.y) * ratio;
    this.world.scale.set(nextScale);
  }

  resetCamera(): void {
    const sw = this.app.screen.width;
    const sh = this.app.screen.height;
    const fitScale = Math.min(sw / 1480, sh / 820) * 0.92;
    const scale = Math.max(0.55, Math.min(1.25, fitScale));
    this.world.scale.set(scale);

    // Center grid tile (50, 50)
    const center = isoProject(50, 50, 0);
    this.world.x = sw * 0.48 - center.x * scale;
    this.world.y = sh * 0.50 - center.y * scale;
  }

  private drawBaseTerrain(): void {
    this.terrainLayer.removeChildren();
    const g = new Graphics();

    // Soft drop shadow beneath miniature diorama island
    drawIsoQuad(g, -2, -2, 104, 104, -22, 0xbab7a9, 0.55);

    // 3D plinth thickness (stone/earth cutaway edges)
    drawIsoBox(g, 0, 0, 100, 100, -16, 16, 0xcfdcc0, 0xa89f8b, 0x8b8372);

    // Subtle sunlit civic lawns & promenade aprons
    drawIsoQuad(g, 2, 2, 96, 14, 0.2, 0xd8e0cb, 1); // North Civic Promenade park strip
    drawIsoQuad(g, 2, 85, 96, 13, 0.2, 0xd8e0cb, 1); // South Civic Promenade park strip

    // Subtle architectural drafting grid lines every 10 tiles
    for (let i = 10; i < 100; i += 10) {
      const a = isoProject(i, 0, 0.4);
      const b = isoProject(i, 100, 0.4);
      g.moveTo(a.x, a.y).lineTo(b.x, b.y).stroke({ color: 0xb8c7a9, width: 0.8, alpha: 0.45 });

      const c = isoProject(0, i, 0.4);
      const d = isoProject(100, i, 0.4);
      g.moveTo(c.x, c.y).lineTo(d.x, d.y).stroke({ color: 0xb8c7a9, width: 0.8, alpha: 0.45 });
    }

    // Perimeter promenade rings & decorative miniature cypress trees along outer corners
    const treeSpots = [
      [5, 5], [94, 5], [5, 94], [94, 94],
      [4, 24], [4, 48], [4, 72], [95, 24], [95, 48], [95, 72],
    ];
    for (const [tx, ty] of treeSpots) {
      this.drawMiniTree(g, tx, ty, 0.5);
    }

    // Neighborhood Museum Park pavilion on South-East green (FR-11 archive memorial)
    drawIsoQuad(g, 84, 86, 9, 8, 0.7, 0xe7dfc9, 1, { color: 0x9c9178, width: 1 });
    drawIsoBox(g, 86, 88, 5, 4, 1.0, 9, 0xf6f0e2, 0xd8cdb8, 0xbab09c);
    const museumPt = isoProject(88.5, 90, 18);
    const museumLabel = new Text({
      text: 'MUSEUM PARK',
      style: new TextStyle({
        fontFamily: 'Space Grotesk, sans-serif',
        fontSize: 8.5,
        fontWeight: '700',
        fill: 0x5c5344,
        letterSpacing: 0.6,
      }),
    });
    museumLabel.anchor.set(0.5);
    museumLabel.x = museumPt.x;
    museumLabel.y = museumPt.y;

    this.terrainLayer.addChild(g, museumLabel);
  }

  private drawMiniTree(g: Graphics, gx: number, gy: number, gz: number): void {
    const base = isoProject(gx, gy, gz);
    g.ellipse(base.x + 2, base.y + 1, 5, 2.5).fill({ color: 0x8ca078, alpha: 0.5 });
    g.rect(base.x - 1, base.y - 6, 2, 6).fill({ color: 0x7d5d3f });
    g.circle(base.x, base.y - 9, 4.5).fill({ color: 0x5f8f5c });
    g.circle(base.x - 1.5, base.y - 10.5, 2.4).fill({ color: 0x7cb073 });
  }

  private renderRoads(snapshot: MapSnapshot): void {
    this.roadsLayer.removeChildren();
    const g = new Graphics();

    const plotById = new Map<number, PlotSnapshot>();
    for (const p of snapshot.plots) {
      plotById.set(p.plotId, p);
    }

    // Draw connecting North-South avenues at left, middle, right
    drawIsoQuad(g, 8, 14, 3, 73, 0.5, 0xcfc7b8, 1);
    drawIsoQuad(g, 89, 14, 3, 73, 0.5, 0xcfc7b8, 1);

    // Draw each horizontal road segment directly between its bordering plot rows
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

    // Street corridor runs between upper and lower plots, or along bottom edge
    const roadY = plots.some((p) => p.y > minY) ? minY + 7.2 : maxY + 0.4;
    const roadH = 2.6;

    const fill =
      road.blueprintId === 'ROAD_T2_GARDEN_WALK'
        ? 0xbfa98f
        : road.blueprintId === 'ROAD_T2_NIGHT_PROMENADE'
          ? 0x4b4e6d
          : road.blueprintId === 'ROAD_T1_COBBLESTONE'
            ? 0xa9aeb5
            : 0xd4c6ab;

    drawIsoQuad(g, minX - 0.5, roadY, maxX - minX + 1, roadH, 0.6, fill, 1, {
      color: 0x8f8878,
      width: 0.6,
      alpha: 0.5,
    });

    // Subtle visual upgrades for Tier-2 streets
    if (road.blueprintId === 'ROAD_T2_GARDEN_WALK') {
      for (let x = minX + 2; x < maxX; x += 8) {
        this.drawMiniTree(g, x, roadY + 0.3, 0.8);
      }
    } else if (road.blueprintId === 'ROAD_T2_NIGHT_PROMENADE') {
      for (let x = minX + 3; x < maxX; x += 7) {
        const pt = isoProject(x, roadY + 1.3, 4);
        g.circle(pt.x, pt.y, 4.5).fill({ color: 0xffb347, alpha: 0.28 });
        g.circle(pt.x, pt.y, 1.8).fill({ color: 0xffe29a, alpha: 0.95 });
      }
    }
  }

  private renderCovenants(snapshot: MapSnapshot): void {
    this.covenantLayer.removeChildren();
    this.covenantLayer.visible = this.showCovenants;
    if (snapshot.activeCovenants.length === 0) return;

    const plotById = new Map<number, PlotSnapshot>(snapshot.plots.map((p) => [p.plotId, p]));
    const colors = [0x4c8c62, 0xb85086, 0x3b72a6, 0xc28036];

    snapshot.activeCovenants.forEach((cov, idx) => {
      const tint = colors[idx % colors.length];
      const g = new Graphics();
      const covPlots = cov.plotIds
        .map((id) => plotById.get(id))
        .filter((p): p is PlotSnapshot => Boolean(p));

      for (const p of covPlots) {
        drawIsoQuad(g, p.x - 0.5, p.y - 0.5, p.width + 1, p.height + 1, 1.0, tint, 0.16, {
          color: tint,
          width: 1.5,
          alpha: 0.75,
        });
      }

      this.covenantLayer.addChild(g);

      if (covPlots.length > 0) {
        const cx = covPlots.reduce((s, p) => s + p.x + p.width / 2, 0) / covPlots.length;
        const cy = covPlots.reduce((s, p) => s + p.y + p.height / 2, 0) / covPlots.length;
        const pt = isoProject(cx, cy, 42);
        const label = new Text({
          text: cov.districtName.toUpperCase(),
          style: new TextStyle({
            fontFamily: 'Space Grotesk, sans-serif',
            fontSize: 10,
            fontWeight: '700',
            fill: 0x1e2421,
            letterSpacing: 0.8,
          }),
        });
        label.anchor.set(0.5);
        label.x = pt.x;
        label.y = pt.y;

        const pill = new Graphics();
        pill.roundRect(pt.x - label.width / 2 - 7, pt.y - 9, label.width + 14, 18, 9);
        pill.fill({ color: 0xfdfcf7, alpha: 0.92 });
        pill.stroke({ color: tint, width: 1.4, alpha: 0.9 });

        this.covenantLayer.addChild(pill, label);
      }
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
    const isVacant = !plot.ownerResidentId;
    const isBuilding = plot.buildProgress > 0 && plot.buildProgress < 1;

    const palette = plot.aesthetic ? AESTHETIC_PALETTES[plot.aesthetic] : null;
    const lotColor = isVacant ? 0xdde8c8 : (palette?.lot ?? 0xd8dfd0);
    const borderColor = isSelected ? 0xd96b27 : isVacant ? 0x6f9954 : 0x9aa38e;
    const borderW = isSelected ? 2.4 : isVacant ? 1.2 : 0.75;

    // Plot parcel pad
    drawIsoQuad(g, plot.x, plot.y, plot.width, plot.height, 1.2, lotColor, 1, {
      color: borderColor,
      width: borderW,
      alpha: isSelected ? 1 : 0.85,
    });

    if (isVacant) {
      // Corner survey stakes + small "+" marker for open Founding 50 seat
      const center = isoProject(plot.x + plot.width / 2, plot.y + plot.height / 2, 2);
      g.circle(center.x, center.y, 4.5).fill({ color: 0xf4b942, alpha: 0.9 });
      g.moveTo(center.x - 2.5, center.y).lineTo(center.x + 2.5, center.y).stroke({ color: 0x3b2f12, width: 1.2 });
      g.moveTo(center.x, center.y - 2.5).lineTo(center.x, center.y + 2.5).stroke({ color: 0x3b2f12, width: 1.2 });
    } else if (palette) {
      const effectiveTier = Math.max(1, plot.tier);
      const pad = 1.1;
      const bw = plot.width - pad * 2;
      const bh = plot.height - pad * 2;
      const bx = plot.x + pad;
      const by = plot.y + pad;

      // Ground ambient shadow
      drawIsoQuad(g, bx + 0.5, by + 0.5, bw, bh, 1.3, 0x3e4238, 0.22);

      const baseH = effectiveTier === 1 ? 13 : effectiveTier === 2 ? 22 : 33;

      if (plot.aesthetic === 'MINIMALIST_TIMBER') {
        drawIsoBox(g, bx, by, bw, bh, 1.5, baseH, palette.top, palette.left, palette.right);
        drawIsoPitchedRoof(g, bx - 0.2, by - 0.2, bw + 0.4, bh + 0.4, 1.5 + baseH, 8, palette.roof, 0x5c3e1f);
        if (effectiveTier >= 2) {
          // Sunlit courtyard deck wing
          drawIsoBox(g, bx + 0.5, by + bh - 1.4, bw - 1, 1.2, 1.5, 4, palette.accent, palette.top, palette.left);
        }
      } else if (plot.aesthetic === 'GARDEN_COTTAGE') {
        drawIsoBox(g, bx, by, bw, bh, 1.5, baseH, palette.top, palette.left, palette.right);
        drawIsoPitchedRoof(g, bx - 0.3, by - 0.3, bw + 0.6, bh + 0.6, 1.5 + baseH, 10, palette.roof, 0x9f4b30);
        // Lush garden bush accent
        this.drawMiniTree(g, plot.x + 1, plot.y + plot.height - 1, 1.5);
        if (effectiveTier >= 2) {
          this.drawMiniTree(g, plot.x + plot.width - 1, plot.y + 1, 1.5);
        }
      } else if (plot.aesthetic === 'NEO_BRUTALIST') {
        // Stepped architectural monolith
        drawIsoBox(g, bx, by, bw, bh, 1.5, baseH * 0.65, palette.top, palette.left, palette.right);
        drawIsoBox(
          g,
          bx + 0.7,
          by + 0.7,
          bw - 1.4,
          bh - 1.4,
          1.5 + baseH * 0.65,
          baseH * 0.55,
          palette.top,
          palette.left,
          palette.accent,
        );
      } else {
        // RETRO_NEON tower with glowing rooftop cornice
        drawIsoBox(g, bx, by, bw, bh, 1.5, baseH + 4, palette.top, palette.left, palette.right);
        drawIsoQuad(g, bx + 0.3, by + 0.3, bw - 0.6, bh - 0.6, 1.5 + baseH + 4.3, palette.roof, 1, {
          color: palette.accent,
          width: 1.8,
          alpha: 0.95,
        });
        if (effectiveTier >= 2) {
          const glow = isoProject(bx + bw / 2, by + bh / 2, baseH + 9);
          g.circle(glow.x, glow.y, 4).fill({ color: 0x4df2ff, alpha: 0.75 });
        }
      }

      if (isBuilding) {
        // Amber architectural scaffolding & progress bar
        drawIsoQuad(g, bx - 0.2, by - 0.2, bw + 0.4, bh + 0.4, baseH + 10, 0xf59e0b, 0.14, {
          color: 0xd97706,
          width: 1.4,
          alpha: 0.95,
        });
        const barCenter = isoProject(plot.x + plot.width / 2, plot.y + plot.height / 2, baseH + 18);
        g.roundRect(barCenter.x - 16, barCenter.y - 3, 32, 6, 3).fill({ color: 0x1f2421, alpha: 0.85 });
        g.roundRect(barCenter.x - 15, barCenter.y - 2, Math.max(3, 30 * plot.buildProgress), 4, 2).fill({
          color: 0xfbbf24,
        });
      }
    }

    node.addChild(g);
    node.eventMode = 'static';
    node.cursor = 'pointer';

    node.on('pointerover', (e) => {
      const statusText = isVacant
        ? `Plot #${plot.plotId} · VACANT (Click to Claim)`
        : `Plot #${plot.plotId} · Tier ${plot.tier} ${formatEnum(plot.aesthetic ?? 'MINIMALIST_TIMBER')} · Aesthetic ${plot.aestheticScore}/100`;
      this.onHover({ clientX: e.clientX, clientY: e.clientY, text: statusText });
    });

    node.on('pointermove', (e) => {
      const statusText = isVacant
        ? `Plot #${plot.plotId} · VACANT (Click to Claim)`
        : `Plot #${plot.plotId} · Tier ${plot.tier} ${formatEnum(plot.aesthetic ?? 'MINIMALIST_TIMBER')} · Aesthetic ${plot.aestheticScore}/100`;
      this.onHover({ clientX: e.clientX, clientY: e.clientY, text: statusText });
    });

    node.on('pointerout', () => this.onHover({ clientX: 0, clientY: 0, text: null }));

    node.on('pointertap', () => {
      if (this.dragMoved) return;
      this.selectedPlotId = plot.plotId;
      this.selectedLandmarkId = null;
      if (this.snapshot) this.renderStructures(this.snapshot);
      this.onSelect({ kind: 'plot', plot });
    });

    return node;
  }

  private createLandmarkNode(lm: LandmarkSnapshot): Container {
    const node = new Container();
    const g = new Graphics();
    const isSelected = this.selectedLandmarkId === lm.landmarkZoneId;
    const size = 10;

    // Plaza foundation
    const padColor =
      lm.status === 'COMPLETED'
        ? 0xf4ebd6
        : lm.status === 'BUILDING'
          ? 0xf5e5c4
          : lm.status === 'LOCKED'
            ? 0xc4d4b6
            : 0xe3e4d8;

    drawIsoQuad(g, lm.x, lm.y, size, size, 1.4, padColor, 1, {
      color: isSelected ? 0xd96b27 : lm.status === 'COMPLETED' ? 0xc7892b : 0x9aa38e,
      width: isSelected ? 2.6 : 1.4,
    });

    if (lm.status === 'COMPLETED' || lm.status === 'BUILDING') {
      const h = lm.status === 'COMPLETED' ? 30 : 18;
      // Grand civic structure
      if (lm.blueprintId === 'LM_BOTANICAL_CONSERVATORY') {
        drawIsoBox(g, lm.x + 1.5, lm.y + 1.5, 7, 7, 1.6, h * 0.55, 0x9bd3c4, 0x7ab8a8, 0x5c9c8c);
        const dome = isoProject(lm.x + 5, lm.y + 5, h * 0.55 + 4);
        g.ellipse(dome.x, dome.y - 6, 26, 16).fill({ color: 0xbef0e2, alpha: 0.85 });
        g.ellipse(dome.x, dome.y - 6, 26, 16).stroke({ color: 0x3b7a69, width: 1.5 });
      } else if (lm.blueprintId === 'LM_ROOFTOP_CINEMA') {
        drawIsoBox(g, lm.x + 1.3, lm.y + 1.3, 7.4, 7.4, 1.6, h, 0x3f4363, 0x2e314d, 0x202238);
        // Cinema rooftop screen
        drawIsoBox(g, lm.x + 2, lm.y + 2, 5.5, 0.8, 1.6 + h, 14, 0xfdfcf5, 0xdfe6f2, 0xff6b8b);
      } else if (lm.blueprintId === 'LM_MUSIC_PAVILION') {
        drawIsoBox(g, lm.x + 1.4, lm.y + 1.4, 7.2, 7.2, 1.6, h * 0.6, 0xe8cfb0, 0xc7a379, 0xa37e55);
        drawIsoPitchedRoof(g, lm.x + 1, lm.y + 1, 8, 8, 1.6 + h * 0.6, 16, 0xd46348, 0xa84730);
      } else {
        // Corner Café & civic default pavilion
        drawIsoBox(g, lm.x + 1.3, lm.y + 1.3, 7.4, 7.4, 1.6, h * 0.72, 0xf2dfc4, 0xd4b28a, 0xb58d63);
        drawIsoPitchedRoof(g, lm.x + 1, lm.y + 1, 8, 8, 1.6 + h * 0.72, 11, 0xc45a3d, 0x964029);
      }

      if (lm.status === 'BUILDING') {
        const bar = isoProject(lm.x + 5, lm.y + 5, h + 18);
        g.roundRect(bar.x - 22, bar.y - 3, 44, 7, 3.5).fill({ color: 0x1f2421, alpha: 0.88 });
        g.roundRect(bar.x - 21, bar.y - 2, Math.max(4, 42 * lm.buildProgress), 5, 2.5).fill({ color: 0xf59e0b });
      } else {
        // Glowing Stage 2 human badge floating cleanly over completed landmark
        const badgePt = isoProject(lm.x + 5, lm.y + 5, h + 20);
        g.circle(badgePt.x, badgePt.y, 8).fill({ color: 0xd97706, alpha: 0.25 });
        g.circle(badgePt.x, badgePt.y, 4.5).fill({ color: 0xf59e0b });
      }
    } else if (lm.status === 'LOCKED') {
      this.drawMiniTree(g, lm.x + 3, lm.y + 3, 1.5);
      this.drawMiniTree(g, lm.x + 7, lm.y + 6, 1.5);
    }

    node.addChild(g);

    const lblPt = isoProject(lm.x + 5, lm.y + 5, lm.status === 'COMPLETED' ? 58 : 26);
    const caption = new Text({
      text: lm.blueprintId ? `${lm.landmarkZoneId} · ${shortLandmarkName(lm.blueprintId)}` : `${lm.landmarkZoneId} (${lm.status})`,
      style: new TextStyle({
        fontFamily: 'Space Grotesk, sans-serif',
        fontSize: 9.5,
        fontWeight: '700',
        fill: lm.status === 'COMPLETED' ? 0x6b3d0a : 0x4a5248,
      }),
    });
    caption.anchor.set(0.5);
    caption.x = lblPt.x;
    caption.y = lblPt.y;
    node.addChild(caption);

    node.eventMode = 'static';
    node.cursor = 'pointer';

    const hoverLabel =
      lm.status === 'COMPLETED'
        ? `${lm.landmarkZoneId}: ${shortLandmarkName(lm.blueprintId)} · COMPLETED (${lm.coOwners.length} Co-Owners · Stage 2 Chat)`
        : lm.status === 'BUILDING'
          ? `${lm.landmarkZoneId}: ${shortLandmarkName(lm.blueprintId)} · Building ${Math.round(lm.buildProgress * 100)}%`
          : `${lm.landmarkZoneId} · ${lm.status} Civic Landmark Zone`;

    node.on('pointerover', (e) => this.onHover({ clientX: e.clientX, clientY: e.clientY, text: hoverLabel }));
    node.on('pointermove', (e) => this.onHover({ clientX: e.clientX, clientY: e.clientY, text: hoverLabel }));
    node.on('pointerout', () => this.onHover({ clientX: 0, clientY: 0, text: null }));

    node.on('pointertap', () => {
      if (this.dragMoved) return;
      this.selectedPlotId = null;
      this.selectedLandmarkId = lm.landmarkZoneId;
      if (this.snapshot) this.renderStructures(this.snapshot);
      this.onSelect({ kind: 'landmark', landmark: lm });
    });

    return node;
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

    const top = isoProject(x + w / 2, y + h / 2, 54 + (1 - this.highlightAlpha) * 16);
    const txt = new Text({
      text: label,
      style: new TextStyle({
        fontFamily: 'DM Sans, sans-serif',
        fontSize: 11,
        fontWeight: '700',
        fill: 0x1c211e,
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

    canvas.addEventListener('pointerdown', (e) => {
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

    // Smooth WASD / Arrow camera pan (disabled when typing inside inputs/textareas)
    window.addEventListener('keydown', (e) => {
      const tag = (e.target as HTMLElement | null)?.tagName;
      if (tag === 'INPUT' || tag === 'TEXTAREA') return;
      const step = 36;
      if (e.key === 'ArrowUp' || e.key === 'w' || e.key === 'W') this.world.y += step;
      else if (e.key === 'ArrowDown' || e.key === 's' || e.key === 'S') this.world.y -= step;
      else if (e.key === 'ArrowLeft' || e.key === 'a' || e.key === 'A') this.world.x += step;
      else if (e.key === 'ArrowRight' || e.key === 'd' || e.key === 'D') this.world.x -= step;
    });

    canvas.style.cursor = 'grab';
  }
}

export function formatEnum(value: string): string {
  return value
    .split('_')
    .map((part) => part.charAt(0).toUpperCase() + part.slice(1).toLowerCase())
    .join(' ');
}

export function shortLandmarkName(blueprintId: string | null): string {
  if (!blueprintId) return 'Civic Zone';
  return formatEnum(blueprintId.replace(/^LM_/, ''));
}
