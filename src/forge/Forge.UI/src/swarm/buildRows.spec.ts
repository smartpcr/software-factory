import { describe, expect, it } from 'vitest';
import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import { pairBuildEvents } from './buildRows';

const ev = (id: number, kind: string, at: string, payload: unknown = {}): TaskTranscriptEvent => ({
  id,
  workItemId: 'ws-1',
  kind,
  at,
  payload,
});

describe('Build tab rows', () => {
  it('lists gate runs newest first', () => {
    const rows = pairBuildEvents([
      ev(1, 'task.build-gate.failed', '2026-12-08T01:13:17Z', { stage: 'per-iter' }),
      ev(2, 'task.test-gate.failed', '2026-12-08T10:34:27Z', { stage: 'pre-merge' }),
      ev(3, 'task.build-gate.passed', '2026-12-08T09:55:36Z', { stage: 'pre-merge' }),
    ]);

    expect(rows.map((r) => r.event.id)).toEqual([2, 3, 1]);
  });

  it('orders runs logged in the same instant by newest id first', () => {
    const at = '2026-12-08T10:34:27Z';
    const rows = pairBuildEvents([
      ev(10, 'task.test-gate.failed', at),
      ev(11, 'task.test-gate.passed', at),
    ]);

    expect(rows.map((r) => r.event.id)).toEqual([11, 10]);
  });
});
