import { beforeEach, describe, expect, it, vi } from 'vitest';
import { peekFinished, readThroughFinished, resetFinishedSpawnMemory, storeFinished } from './finishedSpawnCache';

const done = { storyId: 'harness:DSH-M4', phase: 'done' as const, updatedAt: '2026-12-09T10:00:00Z' };
const running = { storyId: 'harness:DSH-M5', phase: 'implement' as const, updatedAt: '2026-12-10T10:00:00Z' };

describe('finished-story cache', () => {
  beforeEach(() => resetFinishedSpawnMemory());

  it('reads a finished story once and serves later reads from the cache', async () => {
    const fetcher = vi.fn().mockResolvedValue({ n: 1 });
    const first = await readThroughFinished(done, 'detail', fetcher);
    const second = await readThroughFinished(done, 'detail', fetcher);
    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(second).toBe(first);
    expect(peekFinished(done, 'detail')).toBe(first);
  });

  it('always reads a story that is not finished from the server, and keeps nothing', async () => {
    const fetcher = vi.fn().mockResolvedValue({ n: 1 });
    await readThroughFinished(running, 'detail', fetcher);
    await readThroughFinished(running, 'detail', fetcher);
    expect(fetcher).toHaveBeenCalledTimes(2);
    expect(peekFinished(running, 'detail')).toBeUndefined();
  });

  it('reads again once the story changes (a new updatedAt, or no longer done)', async () => {
    const fetcher = vi.fn().mockResolvedValueOnce({ n: 1 }).mockResolvedValueOnce({ n: 2 });
    await readThroughFinished(done, 'detail', fetcher);
    const changed = { ...done, updatedAt: '2026-12-10T11:00:00Z' };
    expect(await readThroughFinished(changed, 'detail', fetcher)).toEqual({ n: 2 });
    expect(peekFinished(done, 'detail')).toBeUndefined();
    expect(peekFinished({ ...changed, phase: 'implement' }, 'detail')).toBeUndefined();
  });

  it('shares one request between concurrent reads of the same part', async () => {
    let resolve!: (v: unknown) => void;
    const fetcher = vi.fn(() => new Promise((r) => { resolve = r; }));
    const a = readThroughFinished(done, 'detail', fetcher);
    const b = readThroughFinished(done, 'detail', fetcher);
    await vi.waitFor(() => expect(fetcher).toHaveBeenCalledTimes(1));
    resolve({ n: 1 });
    expect(await a).toBe(await b);
  });

  it('does not cache a failed read', async () => {
    const fetcher = vi.fn().mockRejectedValueOnce(new Error('503')).mockResolvedValueOnce({ n: 1 });
    await expect(readThroughFinished(done, 'detail', fetcher)).rejects.toThrow('503');
    expect(await readThroughFinished(done, 'detail', fetcher)).toEqual({ n: 1 });
  });

  it('keeps parts apart and takes an operator edit through storeFinished', async () => {
    await readThroughFinished(done, 'impl-runs', () => Promise.resolve({ cap: 8 }));
    await readThroughFinished(done, 'detail', () => Promise.resolve({ n: 1 }));
    storeFinished(done, 'impl-runs', { cap: 2 });
    expect(peekFinished(done, 'impl-runs')).toEqual({ cap: 2 });
    expect(peekFinished(done, 'detail')).toEqual({ n: 1 });
  });
});