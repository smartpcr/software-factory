/**
 * Data read for a finished story (phase `done`) does not change: its plan docs passed,
 * its stages are complete or cancelled, and its run cap no longer applies. The story
 * index reads that data for every story every 15 s and on each SignalR spawn event, so
 * a few finished stories cost dozens of requests per load, all queued behind the
 * browser's six connections per host.
 *
 * This cache keeps each piece of a finished story's data in memory and in IndexedDB
 * (so a reload draws from it too), stamped with the story's phase and `updatedAt`. A
 * read whose stamp matches is served from the cache without a request; any change to
 * the story (reopened, deleted and spawned again) changes the stamp and the next read
 * fetches. Data of a story that is not finished always goes to the server.
 */
import type { StorySpawn } from '@/api/forgeApi';

type SpawnStampSource = Pick<StorySpawn, 'storyId' | 'phase' | 'updatedAt'>;

interface Entry {
  stamp: string;
  value: unknown;
}

const DB_NAME = 'forge-finished-spawns';
const STORE = 'entries';

const memory = new Map<string, Entry>();
const inflight = new Map<string, Promise<unknown>>();
let dbPromise: Promise<IDBDatabase | null> | null = null;

/** True when the story's data no longer changes. */
export function isFinishedSpawn(spawn: Pick<StorySpawn, 'phase'>): boolean {
  return spawn.phase === 'done';
}

/** Changes whenever the story does; a cached entry is served only under the stamp it was read at. */
export function spawnStamp(spawn: SpawnStampSource): string {
  return `${spawn.phase}|${spawn.updatedAt}`;
}

function openDb(): Promise<IDBDatabase | null> {
  if (dbPromise) return dbPromise;
  dbPromise = new Promise((resolve) => {
    if (typeof indexedDB === 'undefined') {
      resolve(null);
      return;
    }
    try {
      const req = indexedDB.open(DB_NAME, 1);
      req.onupgradeneeded = () => req.result.createObjectStore(STORE);
      req.onsuccess = () => resolve(req.result);
      // Private windows and blocked storage fall back to the memory cache.
      req.onerror = () => resolve(null);
      req.onblocked = () => resolve(null);
    } catch {
      resolve(null);
    }
  });
  return dbPromise;
}

async function readStored(key: string): Promise<Entry | undefined> {
  const db = await openDb();
  if (!db) return undefined;
  return new Promise((resolve) => {
    try {
      const req = db.transaction(STORE, 'readonly').objectStore(STORE).get(key);
      req.onsuccess = () => resolve(req.result as Entry | undefined);
      req.onerror = () => resolve(undefined);
    } catch {
      resolve(undefined);
    }
  });
}

async function writeStored(key: string, entry: Entry): Promise<void> {
  const db = await openDb();
  if (!db) return;
  try {
    db.transaction(STORE, 'readwrite').objectStore(STORE).put(entry, key);
  } catch {
    // A full or closed store only costs the next reload a request.
  }
}

/**
 * `part` of `spawn`'s data: from the cache when the story is finished and the cached
 * entry was read under the same stamp, otherwise from `fetcher` (and cached when the
 * story is finished). Concurrent reads of one finished part share a request.
 */
export async function readThroughFinished<T>(
  spawn: SpawnStampSource,
  part: string,
  fetcher: () => Promise<T>,
): Promise<T> {
  if (!isFinishedSpawn(spawn)) return fetcher();

  const key = `${spawn.storyId}|${part}`;
  const stamp = spawnStamp(spawn);
  const held = memory.get(key);
  if (held?.stamp === stamp) return held.value as T;

  const flightKey = `${key}|${stamp}`;
  const pending = inflight.get(flightKey);
  if (pending) return pending as Promise<T>;

  const read = (async () => {
    const stored = await readStored(key);
    if (stored?.stamp === stamp) {
      memory.set(key, stored);
      return stored.value as T;
    }
    const value = await fetcher();
    const entry: Entry = { stamp, value };
    memory.set(key, entry);
    void writeStored(key, entry);
    return value;
  })();
  inflight.set(flightKey, read);
  try {
    return await read;
  } finally {
    inflight.delete(flightKey);
  }
}

/**
 * Replace the cached `part` of a finished `spawn` with `value` the caller just read or
 * wrote (an operator edit the stamp may not reflect). No-op for a story not finished.
 */
export function storeFinished<T>(spawn: SpawnStampSource, part: string, value: T): void {
  if (!isFinishedSpawn(spawn)) return;
  const key = `${spawn.storyId}|${part}`;
  const entry: Entry = { stamp: spawnStamp(spawn), value };
  memory.set(key, entry);
  void writeStored(key, entry);
}

/** The cached `part` of a finished `spawn`, already in memory, for a first render without waiting. */
export function peekFinished<T>(spawn: SpawnStampSource, part: string): T | undefined {
  if (!isFinishedSpawn(spawn)) return undefined;
  const held = memory.get(`${spawn.storyId}|${part}`);
  return held?.stamp === spawnStamp(spawn) ? (held.value as T) : undefined;
}

/** Test hook: forget every entry held in memory (IndexedDB is left alone). */
export function resetFinishedSpawnMemory(): void {
  memory.clear();
  inflight.clear();
}