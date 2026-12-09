// -----------------------------------------------------------------------
// <copyright file="dagOrder.spec.ts" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

// Locks in the decomposition DAG's column placement and order, plus the
// Phase 114 amend pairing and numbering (hci:HUB-E2E 2026-12-08: an amend
// stole its original's E2E card and took the original's number slot, and
// connectors crossed over other stages).

import { describe, expect, it } from 'vitest';
import type { StorySpawnWorkstreamSummary } from '../api/forgeApi';
import { computeDepths, countCrossings, orderColumns, type DagNode } from './dagOrder';
import { qaE2eByImplId } from './qaE2eSelector';
import { computeStageNumbers } from './stageNumbering';

const node = (id: string, deps: string[] = [], amendsId?: string): DagNode => ({ id, deps, amendsId });

function ws(id: string, overrides: Partial<StorySpawnWorkstreamSummary> = {}): StorySpawnWorkstreamSummary {
  return { id, name: id, branch: `ws/${id}`, status: 'planning', cards: [], prs: [], deps: [], ...overrides };
}

describe('computeDepths', () => {
  it('places a stage after the stage whose E2E card it depends on', () => {
    // b depends on a's E2E card (the prior-stage gate), c on b's.
    const nodes = [node('a'), node('b', ['a-e2e']), node('c', ['b-e2e'])];
    const alias = new Map([['a-e2e', 'a'], ['b-e2e', 'b']]);
    const depths = computeDepths(nodes, alias);
    expect([depths.get('a'), depths.get('b'), depths.get('c')]).toEqual([0, 1, 2]);
    // Without the alias the E2E deps were ignored and every stage sat in column 0.
    expect(Array.from(computeDepths(nodes).values())).toEqual([0, 0, 0]);
  });

  it('cuts a cycle instead of recursing forever', () => {
    const depths = computeDepths([node('a', ['b']), node('b', ['a'])]);
    expect(depths.size).toBe(2);
  });
});

describe('orderColumns', () => {
  it('keeps plan order when there are no edges', () => {
    expect(orderColumns([node('a'), node('b'), node('c')])).toEqual([['a', 'b', 'c']]);
  });

  it('reorders a column to remove crossings', () => {
    // Column 0: a, b. Column 1 in plan order: x (depends on b), y (depends on a).
    const nodes = [node('a'), node('b'), node('x', ['b']), node('y', ['a'])];
    const planOrder = [['a', 'b'], ['x', 'y']];
    expect(countCrossings(planOrder, nodes)).toBe(1);
    const ordered = orderColumns(nodes);
    expect(countCrossings(ordered, nodes)).toBe(0);
  });

  it('never adds crossings on a wider graph', () => {
    const nodes = [
      node('a'), node('b'), node('c'),
      node('p', ['c']), node('q', ['a', 'c']), node('r', ['a']), node('s', ['b']),
      node('z', ['s', 'p']),
    ];
    const naive = [['a', 'b', 'c'], ['p', 'q', 'r', 's'], ['z']];
    const ordered = orderColumns(nodes);
    expect(countCrossings(ordered, nodes)).toBeLessThanOrEqual(countCrossings(naive, nodes));
  });

  it('puts an amend right after the stage it amends', () => {
    // The amend follows its original's deps, so it lands in the same column.
    const nodes = [node('root'), node('x', ['root']), node('y', ['root']), node('x-amend', ['root'], 'x')];
    const cols = orderColumns(nodes);
    const col1 = cols[1];
    expect(col1.indexOf('x-amend')).toBe(col1.indexOf('x') + 1);
  });
});

describe('amend workstreams on the board', () => {
  const list = [
    ws('x', { phaseAnchor: 'phase-p', planAnchor: 'phase-p/stage-x', category: 'impl', status: 'complete' }),
    ws('x-e2e', { phaseAnchor: 'phase-p', planAnchor: 'phase-p/stage-x/e2e', category: 'qa-e2e', status: 'complete' }),
    ws('y', { phaseAnchor: 'phase-p', planAnchor: 'phase-p/stage-y', category: 'impl' }),
    ws('x-a1', { phaseAnchor: 'phase-p', planAnchor: 'phase-p/stage-x@amend-1', category: 'impl', amendsWorkstreamId: 'x' }),
  ];

  it("keeps the original's E2E card under the original", () => {
    const pairs = qaE2eByImplId(list);
    expect(pairs.get('x')?.id).toBe('x-e2e');
    expect(pairs.has('x-a1')).toBe(false);
  });

  it('pairs an E2E amend with its impl amend, and a split row still pairs', () => {
    const withQaAmend = [
      ...list,
      ws('x-e2e-a1', { phaseAnchor: 'phase-p', planAnchor: 'phase-p/stage-x@amend-1/e2e', category: 'qa-e2e', amendsWorkstreamId: 'x-e2e' }),
      ws('z', { phaseAnchor: 'phase-p', planAnchor: 'phase-p/stage-z@1a2b3c4d', category: 'impl' }),
      ws('z-e2e', { phaseAnchor: 'phase-p', planAnchor: 'phase-p/stage-z/e2e', category: 'qa-e2e' }),
    ];
    const pairs = qaE2eByImplId(withQaAmend);
    expect(pairs.get('x-a1')?.id).toBe('x-e2e-a1');
    expect(pairs.get('z')?.id).toBe('z-e2e');
  });

  it('labels an amend from the stage it amends without taking a slot', () => {
    const labels = computeStageNumbers(list);
    expect(labels.get('x')).toBe('1.1');
    expect(labels.get('x-e2e')).toBe('1.1-e2e');
    expect(labels.get('y')).toBe('1.2');
    expect(labels.get('x-a1')).toBe('1.1a1');
  });
});
