// -----------------------------------------------------------------------
// <copyright file="storyRuns.spec.ts" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

import { describe, expect, it } from 'vitest';
import { storyRunsLabel, storyRunsStatus } from './StoryRunsButton';
import { storyRowCounts, waitingTitle } from './SwarmStoryRow';

const base = { storyId: 'harness:DSH-M5', maxParallelImplRuns: null, defaultCap: 8, maxCap: 32, cap: 8, running: 8, waiting: 3, waitingResumed: 1 };

describe('story run slots', () => {
  it('labels running of cap, or the cap alone before any run', () => {
    expect(storyRunsLabel(null)).toBe('RUNS');
    expect(storyRunsLabel(base)).toBe('RUNS 8/8');
    expect(storyRunsLabel({ ...base, running: null, waiting: null, waitingResumed: null })).toBe('RUNS ≤8');
  });

  it('says what runs, what waits, and that resumed stages go first', () => {
    expect(storyRunsStatus(base)).toBe(
      'Up to 8 stages run at once (the default). Now 8 running, 3 waiting, 1 of them resumed and served first.');
    expect(storyRunsStatus({ ...base, maxParallelImplRuns: 12, cap: 12, running: 5, waiting: 0, waitingResumed: 0 })).toBe(
      'Up to 12 stages run at once (set for this story; the default is 8). Now 5 running, none waiting.');
  });
});

describe('story row counts', () => {
  it('counts not-started stages instead of calling them blocked', () => {
    const counts = storyRowCounts([
      { status: 'active' }, { status: 'review' }, { status: 'merging' },
      { status: 'stalled' }, { status: 'paused' },
      { status: 'planning' }, { status: 'blocked' },
      { status: 'complete' }, { status: 'cancelled' }, { status: 'historic' },
    ]);
    expect(counts).toEqual({ active: 3, waiting: 0, stalled: 1, paused: 1, notStarted: 2, complete: 1, cancelled: 1 });
  });

  it('counts an active stage held behind another stage as waiting, and names what holds it', () => {
    const m5 = { name: 'M5 Architecture Rules', status: 'active' };
    const ws = [{ status: 'active' }, { status: 'active', waitingOn: [m5] }, { status: 'active', waitingOn: [m5] }];
    expect(storyRowCounts(ws)).toMatchObject({ active: 1, waiting: 2 });
    expect(waitingTitle(ws)).toBe('Started, but held until other stages finish: 2 waiting for M5 Architecture Rules');
  });
});
