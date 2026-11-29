// -----------------------------------------------------------------------
// <copyright file="deliveryStripLayout.ts" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

// Pure layout for the story delivery strip (StoryDeliveryStrip.tsx): one
// small square per task, one column per dependency depth, and the lines
// between them.
//
// Two rules keep the lines honest:
//
// 1. Only direct dependencies are drawn. When B already waits on A and C
//    waits on both, the C <- A line says nothing the C <- B <- A path does
//    not, and on a wide story such implied lines are most of them (DSH-M3:
//    211 of 372). Dropping them changes no order: every task still waits
//    on exactly what it did.
// 2. No line passes behind a square. A line to the very next column is a
//    short curve inside the gap between the two columns. A longer line
//    drops down the gap after its parent, runs along its own track below
//    the squares, and climbs the gap before its child. A line drawn straight
//    across several columns would run behind every square in its row and
//    read as a chain through tasks it has nothing to do with.

export interface StripGeometry {
  /** Square size (px). */
  cell: number;
  /** Gap between columns (px); every vertical line segment lives here. */
  colGap: number;
  /** Gap between rows (px). */
  rowGap: number;
  /** Padding around the grid (px). */
  pad: number;
  /** Distance between the tracks long lines run along (px). */
  trackGap: number;
}

export const STRIP_GEOMETRY: StripGeometry = { cell: 10, colGap: 18, rowGap: 4, pad: 2, trackGap: 4 };

export interface StripEdge {
  /** The task waited on. */
  from: string;
  /** The task that waits. */
  to: string;
  /** SVG path. */
  d: string;
  /** True when the line runs along a track below the squares. */
  long: boolean;
}

export interface StripLayout {
  /** Column of each task. */
  column: Map<string, number>;
  /** Row of each task within its column. */
  lane: Map<string, number>;
  /** Direct dependencies of each task, in the input order. */
  direct: Map<string, string[]>;
  edges: StripEdge[];
  width: number;
  height: number;
}

/**
 * Keeps only the dependencies no other dependency already implies: `p` is
 * dropped from `k`'s list when another of `k`'s dependencies waits on `p`,
 * directly or further back. A cycle (which the server refuses) is cut
 * where it is found rather than looping.
 */
export function directDependencies(keys: string[], deps: Map<string, string[]>): Map<string, string[]> {
  const ancestors = new Map<string, Set<string>>();
  const visiting = new Set<string>();
  function ancestorsOf(k: string): Set<string> {
    const known = ancestors.get(k);
    if (known) return known;
    const out = new Set<string>();
    if (visiting.has(k)) return out;
    visiting.add(k);
    for (const p of deps.get(k) ?? []) {
      out.add(p);
      for (const a of ancestorsOf(p)) out.add(a);
    }
    visiting.delete(k);
    ancestors.set(k, out);
    return out;
  }
  const direct = new Map<string, string[]>();
  for (const k of keys) {
    const parents = [...new Set(deps.get(k) ?? [])].filter((p) => p !== k);
    direct.set(k, parents.filter((p) => !parents.some((q) => q !== p && ancestorsOf(q).has(p))));
  }
  return direct;
}

/** Longest-path column: roots at 0, every task one right of its latest dependency. */
export function computeColumns(keys: string[], deps: Map<string, string[]>): Map<string, number> {
  const out = new Map<string, number>();
  const visiting = new Set<string>();
  function columnOf(k: string): number {
    const known = out.get(k);
    if (known !== undefined) return known;
    if (visiting.has(k)) return 0;
    visiting.add(k);
    let latest = -1;
    for (const p of deps.get(k) ?? []) latest = Math.max(latest, columnOf(p));
    visiting.delete(k);
    out.set(k, latest + 1);
    return latest + 1;
  }
  for (const k of keys) columnOf(k);
  return out;
}

/**
 * Orders each column by the mean row of the task's direct dependencies so
 * lines stay short and cross little; the first column keeps input order.
 */
export function assignLanes(columns: string[][], deps: Map<string, string[]>): Map<string, number> {
  const laneOf = new Map<string, number>();
  columns.forEach((col, ci) => {
    const order = new Map(col.map((k, i) => [k, i] as const));
    const ranked = col.map((k) => {
      const lanes = ci === 0 ? [] : (deps.get(k) ?? []).map((p) => laneOf.get(p) ?? 0);
      return { k, bary: lanes.length > 0 ? lanes.reduce((s, l) => s + l, 0) / lanes.length : 0 };
    });
    if (ci > 0) {
      ranked.sort((a, b) => a.bary - b.bary || (order.get(a.k) ?? 0) - (order.get(b.k) ?? 0));
    }
    ranked.forEach((x, li) => laneOf.set(x.k, li));
  });
  return laneOf;
}

/** Orthogonal polyline with small rounded corners. */
function roundedPath(points: Array<[number, number]>, radius: number): string {
  const pts = points.filter((p, i) => i === 0 || p[0] !== points[i - 1][0] || p[1] !== points[i - 1][1]);
  let d = `M ${pts[0][0]} ${pts[0][1]}`;
  for (let i = 1; i < pts.length; i++) {
    const [x, y] = pts[i];
    if (i === pts.length - 1) {
      d += ` L ${x} ${y}`;
      break;
    }
    const [px, py] = pts[i - 1];
    const [nx, ny] = pts[i + 1];
    const inLen = Math.abs(x - px) + Math.abs(y - py);
    const outLen = Math.abs(nx - x) + Math.abs(ny - y);
    const r = Math.min(radius, inLen / 2, outLen / 2);
    const ax = x - Math.sign(x - px) * r;
    const ay = y - Math.sign(y - py) * r;
    const bx = x + Math.sign(nx - x) * r;
    const by = y + Math.sign(ny - y) * r;
    d += ` L ${ax} ${ay} Q ${x} ${y} ${bx} ${by}`;
  }
  return d;
}

/**
 * Lays out the strip. `keys` is the display order (it decides the first
 * column's rows and breaks ties elsewhere); `deps` maps each task to the
 * tasks it waits on, implied ones included.
 */
export function layoutStrip(
  keys: string[],
  deps: Map<string, string[]>,
  g: StripGeometry = STRIP_GEOMETRY,
): StripLayout {
  const known = new Set(keys);
  const filtered = new Map(keys.map((k) => [k, (deps.get(k) ?? []).filter((p) => known.has(p))] as const));
  const direct = directDependencies(keys, filtered);
  // Same columns either way: an implied dependency is never the latest one.
  const column = computeColumns(keys, direct);
  const maxColumn = Math.max(0, ...column.values());
  const columns: string[][] = Array.from({ length: maxColumn + 1 }, () => []);
  for (const k of keys) columns[column.get(k) ?? 0].push(k);
  const lane = assignLanes(columns, direct);
  const maxLane = Math.max(0, ...lane.values());

  const x = (c: number) => g.pad + c * (g.cell + g.colGap);
  const y = (l: number) => g.pad + l * (g.cell + g.rowGap);
  const gridBottom = y(maxLane) + g.cell;

  // Long lines: give each a track so two whose runs overlap never share one.
  // A run covers the gaps from just after the parent to just before the child.
  type Long = { from: string; to: string; start: number; end: number; track: number };
  const longs: Long[] = [];
  for (const k of keys) {
    for (const p of direct.get(k) ?? []) {
      const cp = column.get(p) ?? 0;
      const cc = column.get(k) ?? 0;
      if (cc - cp > 1) longs.push({ from: p, to: k, start: cp, end: cc - 1, track: 0 });
    }
  }
  longs.sort((a, b) => a.start - b.start || a.end - b.end);
  const trackEnds: number[] = [];
  for (const e of longs) {
    let t = trackEnds.findIndex((end) => end < e.start);
    if (t < 0) {
      t = trackEnds.length;
      trackEnds.push(e.end);
    } else {
      trackEnds[t] = e.end;
    }
    e.track = t;
  }
  const trackOf = new Map(longs.map((e) => [`${e.from}\u0000${e.to}`, e.track] as const));
  const trackY = (t: number) => gridBottom + g.trackGap * (t + 1);
  // Vertical legs in the same gap are spread across it by track so they
  // stay apart; the curve of a next-column line uses the whole gap.
  const legSlots = Math.max(1, Math.floor((g.colGap - 4) / 3));
  const legX = (gapAfterColumn: number, t: number) => x(gapAfterColumn) + g.cell + 2 + (t % legSlots) * 3 + 1;

  const edges: StripEdge[] = [];
  for (const k of keys) {
    for (const p of direct.get(k) ?? []) {
      const cp = column.get(p) ?? 0;
      const cc = column.get(k) ?? 0;
      const x1 = x(cp) + g.cell;
      const y1 = y(lane.get(p) ?? 0) + g.cell / 2;
      const x2 = x(cc);
      const y2 = y(lane.get(k) ?? 0) + g.cell / 2;
      const t = trackOf.get(`${p}\u0000${k}`);
      if (t === undefined) {
        const dx = (x2 - x1) * 0.55;
        edges.push({ from: p, to: k, long: false, d: `M ${x1} ${y1} C ${x1 + dx} ${y1}, ${x2 - dx} ${y2}, ${x2} ${y2}` });
        continue;
      }
      const out = legX(cp, t);
      const back = legX(cc - 1, t);
      const ty = trackY(t);
      edges.push({
        from: p,
        to: k,
        long: true,
        d: roundedPath([[x1, y1], [out, y1], [out, ty], [back, ty], [back, y2], [x2, y2]], 2),
      });
    }
  }

  const width = g.pad * 2 + (maxColumn + 1) * g.cell + maxColumn * g.colGap;
  const height = (trackEnds.length > 0 ? trackY(trackEnds.length - 1) + 1 : gridBottom) + g.pad;
  return { column, lane, direct, edges, width, height };
}
