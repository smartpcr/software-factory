import { operatorCsrfHeaders } from '@/api/operatorSession';
import { useEffect } from 'react';
import { create } from 'zustand';
import { HubConnectionBuilder, LogLevel, HubConnectionState, type HubConnection } from '@microsoft/signalr';
import { forgeApi } from '@/api/forgeApi';

// Phase 56 follow-up — synthetic id generator for SignalR-pushed events when
// the server payload is missing the persisted row id (legacy server build,
// or the persistence step inside TaskChannel.EmitAsync threw). Negative
// monotonically-decreasing integers so:
//   1. The value parses as int64 — `/transcript/{eventId:long}` route still
//      matches at the constraint layer (we get a clean 404 from the handler
//      instead of a 404 from no-route-matched, which keeps client error
//      diagnostics readable).
//   2. The value is distinguishable from real DB ids (which are always
//      positive AUTOINCREMENT). PromptView's auto-fetch checks `id > 0`
//      and skips negative ids — they're not addressable, so the per-event
//      refetch would always 404. The "! truncated" hint stays visible so
//      the operator knows the live event hasn't been persisted yet.
let syntheticEventIdCounter = 0;
export function nextSyntheticEventId(): number {
  syntheticEventIdCounter -= 1;
  return syntheticEventIdCounter;
}

// 2026-05-28 — debounced per-work-item snapshot refetcher. Iteration-
// boundary SignalR events (task.iteration.scored / iterated / passed)
// patch scalar fields on snap (currentIteration, currentScore, …) but
// never extend `snap.deliverables`. That leaves the per-iter chip strips
// (top KpiStrip + bottom pager) frozen at fetch-time length while the
// "iter N of M" badge advances — the user-visible 3-way iter-count
// disagreement reported 2026-05-28 on AST 9.3.
//
// We can't synthesize a DeliverableShape from the scored payload alone
// (missing id, notes, judge fields, pairAttempt, generatorSummary, …),
// so the only correct fix is a full snapshot re-fetch. We debounce so a
// burst of events for the same WI collapses to one HTTP. Iterations are
// minutes apart in practice, so the debounce window is dominated by
// burst smoothing rather than latency.
const SNAPSHOT_REFETCH_DEBOUNCE_MS = 400;
const pendingSnapshotRefetches = new Map<string, ReturnType<typeof setTimeout>>();

// Lazy indirection so tests can swap forgeApi at import time without
// having to dynamically import this module.
let refetchSnapshotImpl: (workItemId: string) => Promise<void> = async (workItemId) => {
  try {
    const snap = await forgeApi.getWorkItemExecution(workItemId) as TaskExecutionSnapshot;
    mergeRefetchedSnapshot(workItemId, snap);
  } catch {
    // Swallow — the next scored event will retry. Failing here would
    // pollute the console on transient network blips and we have no
    // user-visible error surface for "the chip strip is a few seconds
    // stale".
  }
};

function mergeRefetchedSnapshot(workItemId: string, fetched: TaskExecutionSnapshot): void {
  const store = useTaskLiveStore.getState();
  const cur = store.entries[workItemId];
  if (!cur || !cur.snapshot) return; // pane unmounted or never attached
  // Merge only collection-shaped fields. Scalar fields stay event-patched
  // because the live event stream is usually a step ahead of the REST
  // snapshot (the snapshot read can race against another iter starting).
  const merged: TaskExecutionSnapshot = {
    ...cur.snapshot,
    deliverables: fetched.deliverables ?? cur.snapshot.deliverables,
    promptGrowth: fetched.promptGrowth ?? cur.snapshot.promptGrowth,
    // currentIteration: prefer max(event-patched, fetched) so we never
    // appear to regress on the badge even if the REST read raced.
    currentIteration: Math.max(
      cur.snapshot.currentIteration ?? 0,
      fetched.currentIteration ?? 0,
    ),
  };
  useTaskLiveStore.setState({
    entries: {
      ...useTaskLiveStore.getState().entries,
      [workItemId]: { ...cur, snapshot: merged },
    },
  });
}

function scheduleSnapshotRefetch(workItemId: string): void {
  const prior = pendingSnapshotRefetches.get(workItemId);
  if (prior) clearTimeout(prior);
  const timer = setTimeout(() => {
    pendingSnapshotRefetches.delete(workItemId);
    void refetchSnapshotImpl(workItemId);
  }, SNAPSHOT_REFETCH_DEBOUNCE_MS);
  pendingSnapshotRefetches.set(workItemId, timer);
}

/**
 * Test-only seam — replace the snapshot refetch implementation with a
 * spyable function. Tests should restore it in afterEach.
 */
export function __setRefetchSnapshotImplForTest(
  impl: (workItemId: string) => Promise<void>,
): () => void {
  const prior = refetchSnapshotImpl;
  refetchSnapshotImpl = impl;
  return () => { refetchSnapshotImpl = prior; };
}

/**
 * Test-only seam — cancel any pending debounced refetches so tests don't
 * leak timers across cases.
 */
export function __resetPendingSnapshotRefetchesForTest(): void {
  for (const t of pendingSnapshotRefetches.values()) clearTimeout(t);
  pendingSnapshotRefetches.clear();
}

// ─── Types (mirrors Forge.Api/Contracts/TaskExecutionSnapshot) ────────────

export interface TaskTranscriptEvent {
  id: number;
  workItemId: string;
  kind: string;
  agentId?: string | null;
  crewId?: string | null;
  payload: unknown;
  at: string;
}

export interface WorktreeSnapshot {
  workstreamId: string;
  worktreePath?: string | null;
  added: number;
  modified: number;
  deleted: number;
  ahead: number;
  behind: number;
  dirty: number;
  headSha?: string | null;
  headMessage?: string | null;
  headAuthor?: string | null;
  headAt?: string | null;
  truncated: boolean;
  at: string;
  branchDiff?: { added: string[]; modified: string[]; deleted: string[] } | null;
}

export interface DeliverableShape {
  id: number;
  iter: number;
  score: number;
  verdict: string;
  notes?: string;
  generatorSummary?: string;
  /** 2026-05-30 — the generator model's reasoning ("thinking") text for this
   *  iteration (Copilot AssistantReasoningDeltaEvent). Null/absent when the
   *  model emitted no reasoning. Rendered in the Conversation Summary tab. */
  reasoningText?: string | null;
  dims: Record<string, number>;
  genCostUsd: number;
  evalCostUsd: number;
  judgeAgentId?: string | null;
  judgeScore?: number | null;
  judgeNotes?: string | null;
  createdAt: string;
}

export interface TaskExecutionSnapshot {
  workItemId: string;
  generatorCrewId?: string | null;
  generatorCrewName?: string | null;
  evaluatorCrewId?: string | null;
  evaluatorCrewName?: string | null;
  generatorAgentId?: string | null;
  generatorAgentName?: string | null;
  evaluatorAgentId?: string | null;
  evaluatorAgentName?: string | null;
  // Resolved at snapshot-load time (agent override → crew default). The
  // generator and evaluator are required to use different models per the
  // pair-diversity rule enforced on crew/agent edit.
  generatorModel?: string | null;
  evaluatorModel?: string | null;
  currentIteration: number;
  currentScore?: number | null;
  currentVerdict?: string | null;
  generatorCostUsd: number;
  evaluatorCostUsd: number;
  totalCostUsd: number;
  generatorInputTokens: number;
  generatorOutputTokens: number;
  evaluatorInputTokens: number;
  evaluatorOutputTokens: number;
  crewDailyBudgetUsd?: number | null;
  crewSpendTodayUsd?: number | null;
  maxTaskBudgetUsd?: number | null;
  autoDispatchedAt?: string | null;
  expectedFileChanges?: number | null;
  deliverables: DeliverableShape[];
  recentTranscript: TaskTranscriptEvent[];
  worktree?: WorktreeSnapshot | null;
  executionStatus?: string;
  trialCount?: number;
  maxIterations?: number;
  budgetSeconds?: number;
  transcriptTotalCount?: number;
  /** Oldest event id of `recentTranscript`'s contiguous window (pinned prompts are older); page back from it. */
  transcriptWindowStartId?: number | null;
  /** The work item's first event id; older events exist while the window starts after it. */
  transcriptFirstId?: number | null;
  /** Phase 52 — current pair attempt (1 = original pair, 2 = first
   *  reassignment, 3 = second). UI badges the doc/workstream when > 1. */
  pairAttemptCount?: number;
  /** Phase 52 — max attempts before terminal failure (mirrors
   *  `ScoringConstants.MaxPairAttempts`, currently 3). */
  maxPairAttempts?: number;
  /** Phase 52 — generator tokens since `BudgetWindowStartUtc`. This is the
   *  EXACT meter the sloppy detector gates against; surfaced so the
   *  operator can see how close the run is to a sloppy reassignment. */
  generatorTokensSinceWindow?: number;
  /** Phase 52 — generator token cap (`ScoringConstants.SloppyGeneratorTokenCap`). */
  generatorTokenCap?: number;
  /**
   * Phase 54 — per-iteration prompt-size samples used by the Tokens-tab
   * sparkline and the workstream-card pill. Indexed by iter (1-based).
   * Populated from the agent_usage ledger on snapshot fetch and updated
   * in-place when `task.iteration.prompt-growth` events arrive.
   */
  promptGrowth?: IterationPromptGrowth[];
  /** Phase 54 — mirror of `ScoringConstants.PromptBloatGrowthThreshold`. */
  promptBloatGrowthThreshold?: number;
}

/** Phase 54 — one entry in `TaskExecutionSnapshot.promptGrowth`. */
export interface IterationPromptGrowth {
  iter: number;
  generatorInputTokens: number;
  generatorOutputTokens: number;
  evaluatorInputTokens: number;
  evaluatorOutputTokens: number;
  /** Raw JSON array of per-AssistantUsageEvent samples; null when not captured. */
  generatorTurnSamplesJson?: string | null;
  evaluatorTurnSamplesJson?: string | null;
  /** Context size each role ended the run with; null when the backend does not report it. */
  generatorContextTokens?: number | null;
  evaluatorContextTokens?: number | null;
  /** Set when a `task.prompt-bloat` warning fires for this iteration. */
  promptBloatRole?: 'generator' | 'evaluator';
  promptBloatDelta?: number;
}

/**
 * True when the latest iteration's context grew by at least `threshold`
 * over the previous iteration's. Unknown sizes (null / 0) never warn.
 */
export function contextGrewPastThreshold(
  series: IterationPromptGrowth[],
  contextAccessor: (g: IterationPromptGrowth) => number | null | undefined,
  threshold: number,
): boolean {
  if (series.length < 2) return false;
  const latest = contextAccessor(series[series.length - 1]);
  const prev = contextAccessor(series[series.length - 2]);
  if (!latest || !prev) return false;
  return latest - prev >= threshold;
}

// ─── Store (one entry per work-item) ──────────────────────────────────────

interface TaskLiveEntry {
  snapshot: TaskExecutionSnapshot | null;
  transcript: TaskTranscriptEvent[];
  worktree: WorktreeSnapshot | null;
  loading: boolean;
  error?: string;
  lastEventId: number;
  refCount: number;
  transcriptTotalCount: number;
  loadingOlder: boolean;
  /**
   * Oldest event id of the loaded contiguous window. The transcript also holds
   * pinned events older than it (prompts, iteration markers), so paging back
   * from the oldest loaded id would skip everything between them and the window.
   */
  windowStartId?: number | null;
  /** The work item's first event id, when the server reported it. */
  firstEventId?: number | null;
  /** Open runs of streamed fragments at the end of the transcript, per agent. */
  runs?: FragmentRuns;
  /** Set once the reader pages back: the cap then leaves the loaded events alone. */
  keepLoaded?: boolean;
}

/**
 * Kinds the server pins in every snapshot and never evicts
 * (TaskChannel.NeverEvictKinds): the live cap keeps them too, so the
 * iterations and their prompts stay listed however long a run streams.
 */
const PINNED_KINDS: ReadonlySet<string> = new Set([
  'task.prompt', 'task.delegated',
  'task.iteration.started', 'task.iteration.scored', 'task.iteration.passed', 'task.iteration.rejected',
  'task.iteration.iterated', 'task.iteration.stalled',
  'task.build-gate.passed', 'task.build-gate.failed', 'task.build-gate.skipped',
  'task.build-failed.detected', 'task.build-failed.aborted',
  'task.test-gate.passed', 'task.test-gate.failed', 'task.test-gate.skipped',
  'task.started', 'task.finished', 'task.turn-summary', 'task.review-fix.committed',
  'task.pre-merge-gate.passed', 'task.pre-merge-gate.failed',
]);

interface FragmentRun { kind: string; firstId: number; lastId: number; text: string }
export type FragmentRuns = Readonly<Record<string, FragmentRun>>;

/** The streamed model output kinds (TranscriptTimeline.IsFragment). */
function isFragmentKind(kind: string): boolean {
  return kind === 'task.reasoning' || kind === 'task.token' || kind === 'story.agent-reasoning' || kind === 'story.agent-token';
}

function fragmentText(e: TaskTranscriptEvent): string {
  const p = e.payload as Record<string, unknown> | null;
  if (p && typeof p === 'object') {
    if (typeof p.text === 'string') return p.text;
    if (typeof p.delta === 'string') return p.delta;
  }
  return '';
}

/**
 * Steps the open runs over `e` as TranscriptTimeline.MergeFragmentRuns does.
 * `fold` is the run `e` extends when that run already holds two events, whose
 * last one must then fold into its first.
 */
function stepRuns(runs: FragmentRuns, e: TaskTranscriptEvent): { runs: FragmentRuns; fold: FragmentRun | null } {
  const key = e.agentId ?? '';
  const next: Record<string, FragmentRun> = { ...runs };
  if (!isFragmentKind(e.kind)) {
    delete next[key];
    return { runs: next, fold: null };
  }
  const text = fragmentText(e);
  const run = runs[key];
  if (run && run.kind === e.kind) {
    // A reply's closing event repeats the whole reply: it ends the run and
    // stands alone, and fragments after it start another run.
    const repeatsWhole = (e.kind === 'task.token' || e.kind === 'story.agent-token')
      && run.text.length > 0 && text.length >= run.text.length && text.startsWith(run.text);
    if (repeatsWhole) {
      delete next[key];
      return { runs: next, fold: null };
    }
    next[key] = { ...run, lastId: e.id, text: run.text + text };
    return { runs: next, fold: run.firstId === run.lastId ? null : run };
  }
  next[key] = { kind: e.kind, firstId: e.id, lastId: e.id, text };
  return { runs: next, fold: null };
}

/** The runs still open at the end of `events`, for appending live events after them. */
export function openFragmentRuns(events: readonly TaskTranscriptEvent[]): FragmentRuns {
  let runs: FragmentRuns = {};
  for (const e of events) runs = stepRuns(runs, e).runs;
  return runs;
}

/**
 * Appends a live event in the form the server pages the transcript in: a run
 * of streamed fragments from one agent is held as its first event, carrying
 * the text of all but the last fragment, and its latest fragment. A live run
 * writes several fragments a second (4,171 of the 4,392 events of DSH-M4 9.2's
 * first 13 minutes); kept raw, they pushed the iteration markers, the prompts
 * and every page loaded with "Load earlier events" out of the cap in minutes.
 */
export function appendMerged(
  transcript: readonly TaskTranscriptEvent[],
  runs: FragmentRuns,
  evt: TaskTranscriptEvent,
): { transcript: TaskTranscriptEvent[]; runs: FragmentRuns } {
  const stepped = stepRuns(runs, evt);
  const run = stepped.fold;
  if (run) {
    let firstIdx = -1;
    let lastIdx = -1;
    for (let i = transcript.length - 1; i >= 0 && (firstIdx < 0 || lastIdx < 0); i--) {
      if (transcript[i].id === run.lastId) lastIdx = i;
      if (transcript[i].id === run.firstId) firstIdx = i;
    }
    if (firstIdx >= 0 && lastIdx > firstIdx) {
      const first = transcript[firstIdx];
      const payload = first.payload && typeof first.payload === 'object' ? first.payload as Record<string, unknown> : {};
      const next = transcript.slice();
      next[firstIdx] = { ...first, payload: { ...payload, text: fragmentText(first) + fragmentText(transcript[lastIdx]) } };
      next.splice(lastIdx, 1);
      next.push(evt);
      return { transcript: next, runs: stepped.runs };
    }
    // The run's start is no longer loaded: the event starts a new run.
    return { transcript: [...transcript, evt], runs: { ...stepped.runs, [evt.agentId ?? '']: { kind: evt.kind, firstId: evt.id, lastId: evt.id, text: fragmentText(evt) } } };
  }
  return { transcript: [...transcript, evt], runs: stepped.runs };
}

/**
 * Drops the oldest events once the transcript passes `cap`, down to `cap`
 * less a margin so it does not trim on every event, keeping pinned kinds.
 * Returns null when nothing is dropped; else the kept events, the new start
 * of the contiguous window and the oldest dropped id.
 */
export function trimToCap(
  transcript: readonly TaskTranscriptEvent[],
  cap: number,
): { transcript: TaskTranscriptEvent[]; windowStartId: number | null; droppedMinId: number } | null {
  if (transcript.length <= cap) return null;
  let excess = transcript.length - Math.floor(cap * 0.8);
  const kept: TaskTranscriptEvent[] = [];
  let droppedMinId = Infinity;
  let windowStartId: number | null = null;
  for (const e of transcript) {
    if (excess > 0 && !PINNED_KINDS.has(e.kind)) {
      excess--;
      if (e.id < droppedMinId) droppedMinId = e.id;
      continue;
    }
    if (windowStartId === null && !PINNED_KINDS.has(e.kind) && excess === 0) windowStartId = e.id;
    kept.push(e);
  }
  if (!Number.isFinite(droppedMinId)) return null;
  return { transcript: kept, windowStartId, droppedMinId };
}

/**
 * Whether events older than the loaded window exist. The server merges each
 * run of streamed fragments into two events, so the loaded count no longer
 * compares with the raw total; the window's start and the first id do.
 */
export function transcriptHasOlder(entry: {
  transcript: readonly TaskTranscriptEvent[];
  transcriptTotalCount: number;
  windowStartId?: number | null;
  firstEventId?: number | null;
} | null | undefined): boolean {
  if (!entry) return false;
  if (entry.windowStartId != null && entry.firstEventId != null) return entry.windowStartId > entry.firstEventId;
  return entry.transcript.length < entry.transcriptTotalCount;
}

interface TaskLiveStore {
  entries: Record<string, TaskLiveEntry>;
  ensureLoaded: (workItemId: string) => Promise<void>;
  appendEvent: (workItemId: string, evt: TaskTranscriptEvent) => void;
  applyWorktree: (workItemId: string, snap: WorktreeSnapshot) => void;
  resetEntry: (workItemId: string) => void;
  attach: (workItemId: string) => void;
  detach: (workItemId: string) => void;
  /** Pages back one page, or with `untilId` until the loaded window starts at or before that event. */
  loadOlderEvents: (workItemId: string, untilId?: number) => Promise<void>;
}

const TRANSCRIPT_CAP = 1000;

const baseUrl = (typeof import.meta !== 'undefined' && import.meta.env?.VITE_FORGE_API_URL) || '';
const hubUrl = `${baseUrl}/hubs/forge`;

let taskConnection: HubConnection | null = null;
let taskStarting: Promise<void> | null = null;

async function ensureTaskConnection(): Promise<HubConnection> {
  if (taskConnection && taskConnection.state === HubConnectionState.Connected) return taskConnection;
  if (taskStarting) {
    await taskStarting;
    return taskConnection!;
  }
  if (!taskConnection) {
    taskConnection = new HubConnectionBuilder()
      .withUrl(hubUrl, { withCredentials: true, headers: await operatorCsrfHeaders() })
      .withAutomaticReconnect()
      .configureLogging(LogLevel.Warning)
      .build();
    // Phase 16.7 — single SignalR method routes per-work-item events. The
    // payload's `workItemId` discriminator picks which entry the event
    // updates; the `kind` field picks the renderer in the UI.
    taskConnection.on('task.event', (msg: { id?: number; workItemId?: string; kind?: string; agentId?: string; crewId?: string; payload?: unknown; at?: string }) => {
      if (!msg?.workItemId || !msg.kind) return;
      // Phase 56 follow-up (2026-05-13) — TaskChannel.EmitAsync now ships the
      // persisted row id on every broadcast. Use it when present so the
      // PromptView's per-event refetch
      // (GET /api/work-items/{wi}/transcript/{eventId:long}) can resolve the
      // full untruncated payload. Fallback below is for events from older
      // server builds OR from an EmitAsync invocation whose persistence step
      // threw (the SignalR push still happens with id=0 in that case): use a
      // monotonically decreasing NEGATIVE integer so the value still parses
      // as :long (route match, not 400/404 from constraint), then PromptView
      // suppresses the per-event refetch for negative ids since they are
      // not addressable in the DB.
      const rawId = typeof msg.id === 'number' && Number.isFinite(msg.id) && msg.id > 0
        ? msg.id
        : nextSyntheticEventId();
      const evt: TaskTranscriptEvent = {
        id: rawId,
        workItemId: msg.workItemId,
        kind: msg.kind,
        agentId: msg.agentId ?? null,
        crewId: msg.crewId ?? null,
        payload: msg.payload ?? {},
        at: msg.at ?? new Date().toISOString(),
      };
      useTaskLiveStore.getState().appendEvent(msg.workItemId, evt);
      if (msg.kind === 'task.worktree-tick' && msg.payload && typeof msg.payload === 'object') {
        const p = msg.payload as Record<string, unknown>;
        const head = (p.head ?? null) as { sha?: string; message?: string; author?: string; at?: string } | null;
        const snap: WorktreeSnapshot = {
          workstreamId: typeof p.workstreamId === 'string' ? p.workstreamId : '',
          worktreePath: typeof p.worktreePath === 'string' ? p.worktreePath : null,
          added:    typeof p.added    === 'number' ? p.added    : 0,
          modified: typeof p.modified === 'number' ? p.modified : 0,
          deleted:  typeof p.deleted  === 'number' ? p.deleted  : 0,
          ahead:  typeof p.ahead  === 'number' ? p.ahead  : 0,
          behind: typeof p.behind === 'number' ? p.behind : 0,
          dirty:  typeof p.dirty  === 'number' ? p.dirty  : 0,
          headSha:     head?.sha ?? null,
          headMessage: head?.message ?? null,
          headAuthor:  head?.author ?? null,
          headAt:      head?.at ?? null,
          truncated: p.truncated === true,
          at: msg.at ?? new Date().toISOString(),
          branchDiff: (() => {
            const bd = p.branchDiff as { added?: string[]; modified?: string[]; deleted?: string[] } | null;
            if (!bd) return null;
            return { added: bd.added ?? [], modified: bd.modified ?? [], deleted: bd.deleted ?? [] };
          })(),
        };
        useTaskLiveStore.getState().applyWorktree(msg.workItemId, snap);
      }
    });
    // Server-side SignalR group membership is keyed by ConnectionId and is
    // wiped on every reconnect. withAutomaticReconnect re-establishes the
    // transport but does NOT replay invocations, so without this handler the
    // conversation tab silently stops receiving task.event after the first
    // network blip — events then only re-appear when the user toggles the
    // tab (which forces detach + re-attach + Subscribe).
    taskConnection.onreconnected(async () => {
      const conn = taskConnection;
      if (!conn) return;
      const entries = useTaskLiveStore.getState().entries;
      for (const [workItemId, entry] of Object.entries(entries)) {
        if (entry.refCount > 0) {
          try { await conn.invoke('Subscribe', `task.${workItemId}`); } catch { /* ignore */ }
        }
      }
    });
  }
  taskStarting = taskConnection.start().catch((err) => {
    if (typeof import.meta !== 'undefined' && import.meta.env?.DEV) {
      console.warn('[forge] task SignalR connect failed', err);
    }
  }).finally(() => {
    taskStarting = null;
  });
  await taskStarting;
  return taskConnection;
}

export const useTaskLiveStore = create<TaskLiveStore>((set, get) => ({
  entries: {},

  ensureLoaded: async (workItemId) => {
    const cur = get().entries[workItemId];
    // A cached snapshot is kept current only by the SignalR events of a live
    // subscription. detach() keeps the entry but leaves the group when the
    // last viewer goes, so an entry with refCount 0 has missed every event
    // since then: a pane that remounts on it (selection changed away and
    // back, card scrolled off and on) showed the stale transcript — empty,
    // for a workstream first viewed before it started — until a full page
    // reload. Reuse the cache only while another viewer is still attached;
    // otherwise refetch. The stale content stays on screen while the
    // refetch runs, so a remount does not flash an empty pane.
    if (cur?.snapshot && cur.refCount > 0) return;
    // One load at a time per work item: StrictMode's double mount and a
    // parent and child pane mounting together would otherwise each fetch.
    if (cur?.loading) return;
    const idsBeforeFetch = new Set((cur?.transcript ?? []).map((e) => e.id));
    set({ entries: { ...get().entries, [workItemId]: cur ? { ...cur, loading: true, error: undefined } : { snapshot: null, transcript: [], worktree: null, loading: true, lastEventId: 0, refCount: 0, transcriptTotalCount: 0, loadingOlder: false } } });
    try {
      const snap: TaskExecutionSnapshot = await forgeApi.getWorkItemExecution(workItemId) as TaskExecutionSnapshot;
      const fetched = snap.recentTranscript ?? [];
      // Keep live events pushed while the fetch was in flight (the caller
      // subscribes right after calling this) unless the fetch already
      // returned them; events cached from before the fetch are replaced.
      const fetchedIds = new Set(fetched.map((e) => e.id));
      const arrivedDuringFetch = (get().entries[workItemId]?.transcript ?? [])
        .filter((e) => !idsBeforeFetch.has(e.id) && !fetchedIds.has(e.id));
      set({
        entries: {
          ...get().entries,
          [workItemId]: {
            snapshot: snap,
            transcript: [...fetched, ...arrivedDuringFetch],
            worktree: snap.worktree ?? null,
            loading: false,
            lastEventId: 0,
            refCount: get().entries[workItemId]?.refCount ?? 0,
            transcriptTotalCount: (snap.transcriptTotalCount ?? fetched.length) + arrivedDuringFetch.length,
            loadingOlder: false,
            windowStartId: snap.transcriptWindowStartId ?? null,
            firstEventId: snap.transcriptFirstId ?? null,
            runs: openFragmentRuns([...fetched, ...arrivedDuringFetch]),
            keepLoaded: false,
          },
        },
      });
    } catch (err) {
      set({
        entries: {
          ...get().entries,
          [workItemId]: {
            snapshot: get().entries[workItemId]?.snapshot ?? null,
            transcript: get().entries[workItemId]?.transcript ?? [],
            worktree: get().entries[workItemId]?.worktree ?? null,
            loading: false,
            error: err instanceof Error ? err.message : String(err),
            lastEventId: 0,
            refCount: get().entries[workItemId]?.refCount ?? 0,
            transcriptTotalCount: get().entries[workItemId]?.transcriptTotalCount ?? 0,
            loadingOlder: false,
          },
        },
      });
    }
  },

  appendEvent: (workItemId, evt) => {
    const cur = get().entries[workItemId] ?? { snapshot: null, transcript: [], worktree: null, loading: false, lastEventId: 0, refCount: 0, transcriptTotalCount: 0, loadingOlder: false };
    const appended = appendMerged(cur.transcript, cur.runs ?? {}, evt);
    let next = appended.transcript;
    let windowStartId = cur.windowStartId;
    let firstEventId = cur.firstEventId;
    // The cap moves the window's start forward so the views mark the
    // dropped stretch and can page it back; once the reader has paged back,
    // what they loaded stays.
    const trimmed = cur.keepLoaded ? null : trimToCap(next, TRANSCRIPT_CAP);
    if (trimmed) {
      next = trimmed.transcript;
      windowStartId = trimmed.windowStartId ?? windowStartId;
      firstEventId = firstEventId ?? trimmed.droppedMinId;
    }
    // Patch snapshot agent/crew fields from lifecycle events that carry
    // authoritative identifiers. Fixes the "—" generator glitch after
    // restart: the initial snapshot is fetched before the agent picks up,
    // so generatorAgentId is null. When the claim emits task.delegated or
    // task.iteration.started, we patch the snapshot in-place so the header
    // updates without a full re-fetch.
    let snap = cur.snapshot;
    if (snap && evt.payload && typeof evt.payload === 'object') {
      const p = evt.payload as Record<string, unknown>;
      if (evt.kind === 'task.delegated' || evt.kind === 'task.iteration.started') {
        const patched = { ...snap };
        let changed = false;
        if (typeof p.generatorCrewId === 'string' && p.generatorCrewId) { patched.generatorCrewId = p.generatorCrewId; changed = true; }
        if (typeof p.evaluatorCrewId === 'string' && p.evaluatorCrewId) { patched.evaluatorCrewId = p.evaluatorCrewId; changed = true; }
        if (typeof p.generatorAgentId === 'string' && p.generatorAgentId) { patched.generatorAgentId = p.generatorAgentId; changed = true; }
        if (typeof p.evaluatorAgentId === 'string' && p.evaluatorAgentId) { patched.evaluatorAgentId = p.evaluatorAgentId; changed = true; }
        // Resolve display names from crewName/agentName if provided.
        if (typeof p.generatorCrewName === 'string') { patched.generatorCrewName = p.generatorCrewName; changed = true; }
        if (typeof p.evaluatorCrewName === 'string') { patched.evaluatorCrewName = p.evaluatorCrewName; changed = true; }
        if (typeof p.generatorAgentName === 'string') { patched.generatorAgentName = p.generatorAgentName; changed = true; }
        if (typeof p.evaluatorAgentName === 'string') { patched.evaluatorAgentName = p.evaluatorAgentName; changed = true; }
        if (changed) snap = patched;
      }
      if (evt.kind === 'task.iteration.scored') {
        const patched = { ...snap };
        if (typeof p.score === 'number') patched.currentScore = p.score;
        if (typeof p.verdict === 'string') patched.currentVerdict = p.verdict;
        if (typeof p.iter === 'number') patched.currentIteration = p.iter;
        // Cost: server emits totalCostUsd as the cumulative figure and
        // generatorCostUsd / evaluatorCostUsd as per-iter deltas. Replace
        // total with the cumulative value (authoritative); accumulate the
        // role-split deltas onto the snapshot's role buckets so the
        // workstream/doc Conversation pane's TOTAL COST + pair-side
        // tokens refresh during live runs without needing a snapshot
        // re-fetch.
        if (typeof p.totalCostUsd === 'number') patched.totalCostUsd = p.totalCostUsd;
        if (typeof p.generatorCostUsd === 'number') {
          patched.generatorCostUsd = (patched.generatorCostUsd ?? 0) + p.generatorCostUsd;
        }
        if (typeof p.evaluatorCostUsd === 'number') {
          patched.evaluatorCostUsd = (patched.evaluatorCostUsd ?? 0) + p.evaluatorCostUsd;
        }
        snap = patched;
      }
      // Per-event token deltas — the runner emits them on task.token /
      // task.tool-result with role and inputTokens/outputTokens. Accumulate
      // onto the right side of the snapshot so the live pair tokens render
      // even between iteration boundaries.
      if (evt.kind === 'task.token' || evt.kind === 'task.tool-result' || evt.kind === 'task.toolresult') {
        const role = (p.role as string) ?? '';
        const inTok = typeof p.inputTokens === 'number' ? p.inputTokens : 0;
        const outTok = typeof p.outputTokens === 'number' ? p.outputTokens : 0;
        if (snap && (inTok > 0 || outTok > 0)) {
          const patched = { ...snap };
          if (role === 'evaluator') {
            patched.evaluatorInputTokens = (patched.evaluatorInputTokens ?? 0) + inTok;
            patched.evaluatorOutputTokens = (patched.evaluatorOutputTokens ?? 0) + outTok;
          } else {
            patched.generatorInputTokens = (patched.generatorInputTokens ?? 0) + inTok;
            patched.generatorOutputTokens = (patched.generatorOutputTokens ?? 0) + outTok;
          }
          // Per-event cost is also commonly attached.
          if (typeof p.costUsd === 'number' && p.costUsd > 0) {
            patched.totalCostUsd = (patched.totalCostUsd ?? 0) + p.costUsd;
            if (role === 'evaluator') {
              patched.evaluatorCostUsd = (patched.evaluatorCostUsd ?? 0) + p.costUsd;
            } else {
              patched.generatorCostUsd = (patched.generatorCostUsd ?? 0) + p.costUsd;
            }
          }
          snap = patched;
        }
      }
      // task.prompt carries the actual model the runner just dispatched
      // with — patch the snapshot so the header reflects runtime overrides
      // (agent.GeneratorModel / agent.EvaluatorModel) without a full refetch.
      if (evt.kind === 'task.prompt' && typeof p.model === 'string' && p.model) {
        const patched = { ...snap };
        if (p.role === 'evaluator') {
          if (patched.evaluatorModel !== p.model) { patched.evaluatorModel = p.model; snap = patched; }
        } else {
          if (patched.generatorModel !== p.model) { patched.generatorModel = p.model; snap = patched; }
        }
      }
      // Phase 54 — per-iteration prompt-size growth + bloat warnings.
      if (evt.kind === 'task.iteration.prompt-growth' && typeof p.iter === 'number' && snap) {
        const iter = p.iter as number;
        const gen = (p.generator ?? {}) as Record<string, unknown>;
        const ev  = (p.evaluator ?? {}) as Record<string, unknown>;
        const sample: IterationPromptGrowth = {
          iter,
          generatorInputTokens:  typeof gen.inputTokens === 'number'  ? gen.inputTokens  : 0,
          generatorOutputTokens: typeof gen.outputTokens === 'number' ? gen.outputTokens : 0,
          evaluatorInputTokens:  typeof ev.inputTokens === 'number'   ? ev.inputTokens   : 0,
          evaluatorOutputTokens: typeof ev.outputTokens === 'number'  ? ev.outputTokens  : 0,
          generatorTurnSamplesJson: typeof gen.turnSamplesJson === 'string' ? (gen.turnSamplesJson as string) : null,
          evaluatorTurnSamplesJson: typeof ev.turnSamplesJson === 'string'  ? (ev.turnSamplesJson as string)  : null,
          generatorContextTokens: typeof gen.contextTokens === 'number' ? gen.contextTokens : null,
          evaluatorContextTokens: typeof ev.contextTokens === 'number'  ? ev.contextTokens  : null,
        };
        const cur = snap.promptGrowth ?? [];
        const existingIdx = cur.findIndex((g) => g.iter === iter);
        const next = existingIdx >= 0
          ? cur.map((g, i) => i === existingIdx ? { ...g, ...sample } : g)
          : [...cur, sample].sort((a, b) => a.iter - b.iter);
        snap = { ...snap, promptGrowth: next };
      }
      if (evt.kind === 'task.prompt-bloat' && typeof p.iter === 'number' && snap) {
        const iter = p.iter as number;
        const role = p.role === 'evaluator' ? 'evaluator' : 'generator';
        const delta = typeof p.delta === 'number' ? p.delta : 0;
        const cur = snap.promptGrowth ?? [];
        const existingIdx = cur.findIndex((g) => g.iter === iter);
        if (existingIdx >= 0) {
          const next = cur.map((g, i) => i === existingIdx
            ? { ...g, promptBloatRole: role as 'generator' | 'evaluator', promptBloatDelta: delta }
            : g);
          snap = { ...snap, promptGrowth: next };
        }
      }
    }
    // Patch executionStatus from lifecycle events. The snapshot is fetched
    // once on attach, so post-fetch transitions (failed → restart → live,
    // or live → completed) would otherwise leave the badge stuck on the
    // stale status — any event arriving for this work item proves the run
    // is in motion; the terminal kinds flip to their respective end states.
    if (snap) {
      let nextStatus: string | undefined;
      if (evt.kind === 'task.failed' || evt.kind === 'task.delivery-failed') {
        nextStatus = 'failed';
      } else if (evt.kind === 'task.completed') {
        nextStatus = 'completed';
      } else if (evt.kind === 'task.impl.spawn-finished') {
        // task.impl.spawn-finished is a per-cycle marker, not a terminal
        // lifecycle event — but when success === false the orchestrator
        // backed off and the work item is NOT currently in motion, so we
        // must NOT fall through to the catch-all 'live' branch (that
        // would keep the Retry button disabled because canRetry requires
        // !isLive when the latest verdict is not terminal-bad). Surface
        // a "failed" badge so operators can act. When success === true
        // leave executionStatus alone: the next event (spawn-started,
        // iteration.started, or the snapshot refresh on pr-opened) will
        // drive the correct next state.
        const p = evt.payload as Record<string, unknown> | null | undefined;
        if (p && p.success === false) {
          nextStatus = 'failed';
        }
      } else if (evt.kind.startsWith('task.')) {
        nextStatus = 'live';
      }
      if (nextStatus && snap.executionStatus !== nextStatus) {
        snap = { ...snap, executionStatus: nextStatus };
      }
    }
      // 2026-05-28 — schedule a debounced snapshot refetch on any iter-
      // boundary event. This appends the new deliverable row(s) to
      // `snap.deliverables` (and refreshes promptGrowth) so the per-iter
      // chip strips stay in lock-step with the "iter N of M" badge.
      // Without this the chip strip is frozen at attach-time length.
      if (
        evt.kind === 'task.iteration.scored'
        || evt.kind === 'task.iteration.passed'
        || evt.kind === 'task.iteration.iterated'
        || evt.kind === 'task.iteration.stalled'
      ) {
        scheduleSnapshotRefetch(workItemId);
      }
      set({ entries: { ...get().entries, [workItemId]: { ...cur, snapshot: snap, transcript: next, runs: appended.runs, windowStartId, firstEventId, lastEventId: Math.max(cur.lastEventId, evt.id), transcriptTotalCount: cur.transcriptTotalCount + 1 } } });
  },

  applyWorktree: (workItemId, snap) => {
    const cur = get().entries[workItemId] ?? { snapshot: null, transcript: [], worktree: null, loading: false, lastEventId: 0, refCount: 0, transcriptTotalCount: 0, loadingOlder: false };
    set({ entries: { ...get().entries, [workItemId]: { ...cur, worktree: snap } } });
  },

  resetEntry: (workItemId) => {
    const cur = get().entries[workItemId];
    set({
      entries: {
        ...get().entries,
        [workItemId]: {
          snapshot: null,
          transcript: [],
          worktree: null,
          loading: false,
          error: undefined,
          lastEventId: 0,
          refCount: cur?.refCount ?? 0,
          transcriptTotalCount: 0,
          loadingOlder: false,
        },
      },
    });
  },

  attach: (workItemId) => {
    const cur = get().entries[workItemId] ?? { snapshot: null, transcript: [], worktree: null, loading: false, lastEventId: 0, refCount: 0, transcriptTotalCount: 0, loadingOlder: false };
    const next = { ...cur, refCount: cur.refCount + 1 };
    set({ entries: { ...get().entries, [workItemId]: next } });
    if (cur.refCount === 0) {
      // First subscriber — wire SignalR group on the shared connection.
      void (async () => {
        // Connecting fails too when the API is offline (the CSRF request rejects).
        try {
          const conn = await ensureTaskConnection();
          await conn.invoke('Subscribe', `task.${workItemId}`);
        } catch { /* ignore */ }
      })();
    }
  },

  detach: (workItemId) => {
    const cur = get().entries[workItemId];
    if (!cur) return;
    const next = { ...cur, refCount: Math.max(0, cur.refCount - 1) };
    set({ entries: { ...get().entries, [workItemId]: next } });
    if (next.refCount === 0 && taskConnection?.state === HubConnectionState.Connected) {
      void taskConnection.invoke('Unsubscribe', `task.${workItemId}`).catch(() => { /* ignore */ });
    }
  },

  loadOlderEvents: async (workItemId, untilId) => {
    const cur = get().entries[workItemId];
    if (!cur || cur.loadingOlder) return;
    // From here on the cap leaves the loaded events alone, or the page would
    // be dropped again by the next streamed fragment.
    set({ entries: { ...get().entries, [workItemId]: { ...cur, loadingOlder: true, keepLoaded: true } } });
    try {
      // One page, or with `untilId` (an iteration opened in the trajectory)
      // pages until the window starts at or before it.
      for (let page = 0; page < 50; page++) {
        const at = get().entries[workItemId]!;
        // Page back from the start of the loaded window. The oldest loaded id
        // is only a fallback: pinned prompts older than the window would make
        // the page skip everything between them and the window.
        const oldestId = at.transcript.reduce((min, e) => (typeof e.id === 'number' && e.id < min ? e.id : min), Infinity);
        const before = at.windowStartId ?? (isFinite(oldestId) ? oldestId : null);
        if (before === null || (untilId !== undefined && before <= untilId)) break;
        if (at.windowStartId != null && at.firstEventId != null && at.windowStartId <= at.firstEventId) break;
        const result = await forgeApi.getWorkItemTranscript(workItemId, { before, limit: untilId === undefined ? 500 : 2000, order: 'desc' });
        const events = (result.events ?? []) as TaskTranscriptEvent[];
        const existing = get().entries[workItemId]!;
        if (events.length === 0) {
          // Nothing before the window: it starts at the first event.
          set({ entries: { ...get().entries, [workItemId]: { ...existing, windowStartId: result.firstId ?? existing.firstEventId ?? existing.windowStartId, firstEventId: result.firstId ?? existing.firstEventId } } });
          break;
        }
        const existingIds = new Set(existing.transcript.map((e) => e.id));
        const newEvents = events.filter((e) => !existingIds.has(e.id));
        // In id order: the page lands between the pinned events and the window.
        const merged = [...newEvents, ...existing.transcript].sort((a, b) => a.id - b.id);
        set({
          entries: {
            ...get().entries,
            [workItemId]: {
              ...existing,
              transcript: merged,
              transcriptTotalCount: result.totalCount ?? existing.transcriptTotalCount,
              windowStartId: result.windowStartId ?? events.reduce((min, e) => (e.id < min ? e.id : min), Infinity),
              firstEventId: result.firstId ?? existing.firstEventId,
            },
          },
        });
        if (untilId === undefined) break;
      }
    } catch {
      // The button stays for another try.
    } finally {
      set({ entries: { ...get().entries, [workItemId]: { ...get().entries[workItemId]!, loadingOlder: false } } });
    }
  },
}));

/**
 * Phase 16.13 — subscribe to a work item's live channel.
 * Hydrates the snapshot via the REST endpoint, joins the SignalR group, and
 * leaves on unmount. Multiple components viewing the same work item share
 * one server-side subscription via the ref-counted attach/detach.
 */
export function useTaskLive(workItemId: string | null | undefined): TaskLiveEntry | null {
  const entry = useTaskLiveStore((s) => (workItemId ? s.entries[workItemId] : null)) ?? null;

  useEffect(() => {
    if (!workItemId) return;
    void useTaskLiveStore.getState().ensureLoaded(workItemId);
    useTaskLiveStore.getState().attach(workItemId);
    return () => {
      useTaskLiveStore.getState().detach(workItemId);
    };
  }, [workItemId]);

  return entry;
}
