// -----------------------------------------------------------------------
// <copyright file="deliveryStripLayout.spec.ts" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

import { describe, expect, it } from 'vitest';
import { directDependencies, layoutStrip, STRIP_GEOMETRY as G } from './deliveryStripLayout';

const deps = (o: Record<string, string[]>) => new Map(Object.entries(o));
const colX = (c: number) => G.pad + c * (G.cell + G.colGap);

/** Every point of a path, control points included. */
function points(d: string): Array<[number, number]> {
  const nums = d.match(/-?\d+(\.\d+)?/g)!.map(Number);
  const out: Array<[number, number]> = [];
  for (let i = 0; i < nums.length; i += 2) out.push([nums[i], nums[i + 1]]);
  return out;
}

describe('deliveryStripLayout', () => {
  it('keeps only direct dependencies, so an implied one draws no line', () => {
    const d = deps({ a: [], b: ['a'], c: ['a', 'b'], e: ['a', 'c', 'b'] });
    const direct = directDependencies(['a', 'b', 'c', 'e'], d);
    expect(direct.get('c')).toEqual(['b']);
    expect(direct.get('e')).toEqual(['c']);
    const layout = layoutStrip(['a', 'b', 'c', 'e'], d);
    expect(layout.edges.map((e) => `${e.from}>${e.to}`)).toEqual(['a>b', 'b>c', 'c>e']);
    // Columns are the same as with every dependency counted.
    expect(['a', 'b', 'c', 'e'].map((k) => layout.column.get(k))).toEqual([0, 1, 2, 3]);
  });

  it('routes a line that skips columns below the squares, never behind one', () => {
    // x is a root; d waits on x and on c, which sits two columns after x.
    const keys = ['a', 'x', 'b', 'c', 'd'];
    const layout = layoutStrip(keys, deps({ a: [], x: [], b: ['a'], c: ['b'], d: ['c', 'x'] }));
    const long = layout.edges.find((e) => e.from === 'x' && e.to === 'd')!;
    expect(long.long).toBe(true);
    const maxLane = Math.max(...layout.lane.values());
    const gridBottom = G.pad + maxLane * (G.cell + G.rowGap) + G.cell;
    const pts = points(long.d);
    expect(Math.max(...pts.map(([, y]) => y))).toBeGreaterThan(gridBottom);
    // Between its two ends the line never enters a column of squares.
    for (const [x] of pts.slice(1, -1)) {
      for (let c = 0; c <= 3; c++) {
        expect(x <= colX(c) || x >= colX(c) + G.cell).toBe(true);
      }
    }
    expect(layout.height).toBeGreaterThan(gridBottom + G.pad);
    // Next-column lines stay short curves.
    expect(layout.edges.filter((e) => !e.long).map((e) => `${e.from}>${e.to}`)).toEqual(['a>b', 'b>c', 'c>d']);
  });

  it('gives overlapping long lines their own tracks', () => {
    const keys = ['a', 'r1', 'r2', 'b', 'c', 'd'];
    const layout = layoutStrip(keys, deps({ a: [], r1: [], r2: [], b: ['a'], c: ['b', 'r1'], d: ['c', 'r2'] }));
    const longs = layout.edges.filter((e) => e.long);
    expect(longs.map((e) => `${e.from}>${e.to}`).sort()).toEqual(['r1>c', 'r2>d']);
    const trackY = longs.map((e) => Math.max(...points(e.d).map(([, y]) => y)));
    expect(trackY[0]).not.toBe(trackY[1]);
  });

  it('survives a cycle and dependencies on unknown tasks', () => {
    const layout = layoutStrip(['a', 'b'], deps({ a: ['b'], b: ['a', 'ghost'] }));
    expect(layout.column.size).toBe(2);
    expect(layout.edges.every((e) => e.from !== 'ghost')).toBe(true);
  });
});
