import { beforeEach, describe, expect, it, vi } from 'vitest';
import { forgeApi } from '@/api/forgeApi';
import {
  appendMerged,
  openFragmentRuns,
  trimToCap,
  useTaskLiveStore,
  type FragmentRuns,
  type TaskTranscriptEvent,
} from './useTaskLiveStore';

const wi = 'ws-merge';
const ev = (id: number, kind: string, agentId: string | null, payload: Record<string, unknown> = {}): TaskTranscriptEvent => ({
  id, workItemId: wi, kind, agentId, crewId: null, payload, at: new Date(Date.UTC(2026, 11, 6, 9, 0, id)).toISOString(),
});
const frag = (id: number, text: string, agent = 'DC', kind = 'task.reasoning') => ev(id, kind, agent, { text, invocationId: 'inv-1' });

function appendAll(events: TaskTranscriptEvent[]): { transcript: TaskTranscriptEvent[]; runs: FragmentRuns } {
  let state: { transcript: TaskTranscriptEvent[]; runs: FragmentRuns } = { transcript: [], runs: {} };
  for (const e of events) state = appendMerged(state.transcript, state.runs, e);
  return state;
}
const textOf = (e: TaskTranscriptEvent) => (e.payload as { text?: string }).text;

describe('live transcript merging (DSH-M4 9.2-e2e, 2026-12-06)', () => {
  it('holds a run of fragments as its first event, carrying all but the last text, and its latest fragment', () => {
    const { transcript } = appendAll([ev(1, 'task.iteration.started', null, { iter: 1 }), frag(2, 'a'), frag(3, 'b'), frag(4, 'c'), frag(5, 'd')]);

    expect(transcript.map((e) => e.id)).toEqual([1, 2, 5]);
    expect(textOf(transcript[1])).toBe('abc');
    expect(textOf(transcript[2])).toBe('d');
  });

  it('ends a run at any other event of the same agent, and keeps agents apart', () => {
    const { transcript } = appendAll([
      frag(1, 'a'), frag(2, 'x', 'Q2'), frag(3, 'b'), frag(4, 'c'),
      ev(5, 'task.toolcall', 'DC', { toolName: 'view' }), frag(6, 'd'), frag(7, 'y', 'Q2'),
    ]);

    expect(transcript.map((e) => e.id)).toEqual([1, 2, 4, 5, 6, 7]);
    expect(textOf(transcript[0])).toBe('ab');
    expect(textOf(transcript[2])).toBe('c');
    expect(textOf(transcript[5])).toBe('y');
  });

  it('keeps a reply\'s closing event, which repeats the whole reply, apart from the run', () => {
    const { transcript } = appendAll([frag(1, 'He', 'DC', 'task.token'), frag(2, 'll', 'DC', 'task.token'), frag(3, 'o', 'DC', 'task.token'), frag(4, 'Hello', 'DC', 'task.token')]);

    expect(transcript.map((e) => e.id)).toEqual([1, 3, 4]);
    expect(textOf(transcript[0])).toBe('Hell');
    expect(textOf(transcript[2])).toBe('Hello');
  });

  it('continues a run the server already merged', () => {
    // The snapshot's tail run: first event holds "abc", last holds "d".
    const fetched = [frag(10, 'abc'), frag(13, 'd')];
    const state = appendMerged(fetched, openFragmentRuns(fetched), frag(14, 'e'));

    expect(state.transcript.map((e) => e.id)).toEqual([10, 14]);
    expect(textOf(state.transcript[0])).toBe('abcd');
  });

  it('drops the oldest events past the cap but keeps pinned ones, and reports the new window start', () => {
    const events = [ev(1, 'task.prompt', 'DC'), ev(2, 'task.iteration.started', null, { iter: 1 })];
    for (let id = 3; id <= 12; id++) events.push(ev(id, 'task.toolcall', 'DC'));

    const trimmed = trimToCap(events, 10)!;

    expect(trimmed.transcript.map((e) => e.id)).toEqual([1, 2, 7, 8, 9, 10, 11, 12]);
    expect(trimmed.windowStartId).toBe(7);
    expect(trimmed.droppedMinId).toBe(3);
    expect(trimToCap(trimmed.transcript, 10)).toBeNull();
  });
});

describe('loading an iteration\'s steps', () => {
  beforeEach(() => {
    useTaskLiveStore.setState({ entries: {} });
    vi.restoreAllMocks();
  });

  it('pages back until the window starts at the iteration, and the cap no longer drops the pages', async () => {
    const pinned = ev(100, 'task.iteration.started', null, { iter: 1 });
    useTaskLiveStore.setState({
      entries: {
        [wi]: {
          snapshot: null, transcript: [pinned, ev(500, 'task.toolcall', 'DC')], worktree: null, loading: false,
          lastEventId: 500, refCount: 1, transcriptTotalCount: 600, loadingOlder: false,
          windowStartId: 500, firstEventId: 1, runs: {},
        },
      },
    });
    const pages: Record<number, { events: TaskTranscriptEvent[]; windowStartId: number }> = {
      500: { events: [ev(300, 'task.toolcall', 'DC'), ev(400, 'task.toolcall', 'DC')], windowStartId: 300 },
      300: { events: [ev(150, 'task.toolcall', 'DC'), ev(200, 'task.toolcall', 'DC')], windowStartId: 90 },
    };
    const spy = vi.spyOn(forgeApi, 'getWorkItemTranscript').mockImplementation(async (_id, opts) => {
      const page = pages[opts!.before!];
      return { events: page.events, totalCount: 600, windowStartId: page.windowStartId, firstId: 1 };
    });

    await useTaskLiveStore.getState().loadOlderEvents(wi, 100);

    expect(spy).toHaveBeenCalledTimes(2);
    const entry = useTaskLiveStore.getState().entries[wi];
    expect(entry.transcript.map((e) => e.id)).toEqual([100, 150, 200, 300, 400, 500]);
    expect(entry.windowStartId).toBe(90);
    expect(entry.loadingOlder).toBe(false);

    for (let id = 501; id <= 1600; id++) useTaskLiveStore.getState().appendEvent(wi, ev(id, 'task.toolcall', 'DC'));
    expect(useTaskLiveStore.getState().entries[wi].transcript[1].id).toBe(150);
  });
});
