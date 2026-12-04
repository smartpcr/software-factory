// The Summary pager lists stored results only, so 7.4-e2e (harness:DSH-M4,
// 2026-12-04) showed "7" as the latest while iteration 8 ran.

import { describe, expect, it } from 'vitest';
import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import { unfinishedIteration } from './filters';

let id = 1;
const ev = (kind: string, at: string, payload: Record<string, unknown> = {}): TaskTranscriptEvent => ({
  id: id++, workItemId: 'ws-7-4-e2e', kind, at, payload,
});

describe('unfinishedIteration', () => {
  it('finds the iteration that started after the last stored result', () => {
    const events = [
      ev('task.iteration.started', '2026-12-04T08:00:16Z', { iter: 7 }),
      ev('task.iteration.iterated', '2026-12-04T08:39:35Z', { iter: 7, score: 0 }),
      ev('task.iteration.started', '2026-12-04T08:39:35Z', { iter: 8 }),
      ev('task.token', '2026-12-04T08:43:39Z', { text: 'Reverting the debug changes now.' }),
    ];

    expect(unfinishedIteration(events, 7)).toEqual({ iter: 8, startedAt: '2026-12-04T08:39:35Z' });
  });

  it('finds nothing once the iteration has a stored result', () => {
    const events = [ev('task.iteration.started', '2026-12-04T08:39:35Z', { iter: 8 })];

    expect(unfinishedIteration(events, 8)).toBeNull();
  });

  it('keeps the first start of a retried iteration', () => {
    const events = [
      ev('task.iteration.started', '2026-12-04T04:00:00Z', { iter: 6 }),
      ev('task.iteration.started', '2026-12-04T05:00:17Z', { iter: 6 }),
    ];

    expect(unfinishedIteration(events, 5)).toEqual({ iter: 6, startedAt: '2026-12-04T04:00:00Z' });
  });

  it('finds nothing before any iteration starts', () => {
    expect(unfinishedIteration([ev('task.started', '2026-12-04T04:44:14Z')], 0)).toBeNull();
  });
});
