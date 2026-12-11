// The trajectory view: a step-by-step ledger of what the agents did, built
// from the same transcript events the conversation view reads. It follows
// the DeepSeek Harness Trajectory tab (packages/client/ui-trajectory):
// records grouped by turn and step, one record per model answer (its
// reasoning and its reply together) and one per tool call (the call and its
// result together), nested calls under their parent, each with its real
// start and duration so an overview can draw them on a time axis.
//
// Forge's shape maps onto it like this:
//   turn    = one gen↔eval iteration (task.iteration.started … scored)
//   group   = one agent run inside it (task.started … task.finished, with
//             the run's token use and cost), or a stretch of Forge's own
//             events between runs (gates, verdicts, worktree ticks)
//   step    = one model answer and the tool calls it made
//   record  = one row of the ledger
//
// This module is pure: the same events always give the same trajectory, so
// the live view can rebuild it on every new event.

import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';

export type TrajKind = 'prompt' | 'context' | 'assistant' | 'tool' | 'gate' | 'bookkeeping' | 'verdict' | 'event' | 'worktree';
export type TrajStatus = 'ok' | 'error' | 'running' | 'skipped';

export interface TrajRecord {
  /** Stable across rebuilds: derived from the first event or the tool call id. */
  id: string;
  /** 1-based position in the whole trajectory, shown as #N. */
  index: number;
  kind: TrajKind;
  title: string;
  /** One line of content for the ledger. */
  preview: string;
  status: TrajStatus | null;
  /** Epoch ms. For an answer this is when the model was asked (the end of the step before). */
  startedAt: number | null;
  /** Answers only: the first streamed fragment, so start → firstOutputAt is the wait for the model. */
  firstOutputAt?: number | null;
  /** Answers only: when the reply began after the reasoning. */
  replyAt?: number | null;
  endedAt: number | null;
  durationMs: number | null;
  role: string | null;
  agentId: string | null;
  toolName?: string;
  toolCallId?: string;
  /**
   * Tool calls only: when the model began writing this call, i.e. the run's
   * last streamed output or tool result before it. A call is recorded only
   * once its arguments are complete, so writing a long one (a whole file for
   * `create`) is otherwise a silent gap. Calls that arrive together share it.
   */
  writingFrom?: number | null;
  /** The first call of a batch written in one go: how many, which tools, and when the last arrived. */
  writingBatch?: { calls: number; tools: string[]; to: number } | null;
  input?: string;
  output?: string;
  thinking?: string;
  logUrl?: string;
  /** Tool calls and gates: a test or build run, from the command or the gate's stage. */
  activity?: ToolActivity | null;
  /**
   * Tool calls only: why the call never returned. Its run ended (the time
   * limit, a failure, a cancel) while the call was still running, so it was
   * closed at the run's end instead of being left open forever.
   */
  cutOff?: string;
  /** A shell read/stop call: the id of the call whose shell it waits on. */
  waitsOn?: string;
  /** Nested tool calls (a call whose parentToolCallId is this call). */
  children: TrajRecord[];
  /** Source events, oldest first, for the inspector's Raw tab. */
  events: TaskTranscriptEvent[];
}

export interface TrajStep {
  /** 0 holds what came before the first answer (prompt, resumed memory). */
  index: number;
  records: TrajRecord[];
}

export interface TrajUsage {
  input: number | null;
  output: number | null;
  cacheRead: number | null;
  cacheWrite: number | null;
  reasoning: number | null;
  costUsd: number | null;
}

/** Where a generator turn spent its time (Forge's task.turn-summary). */
export interface TrajTiming {
  durationMs: number;
  toolCalls: number;
  /** Time inside at least one tool call (shell commands, builds, test runs, reads). */
  toolMs: number;
  /** The rest: the model reading, reasoning and writing. */
  modelMs: number;
  longest: Array<{ tool: string; ms: number; input: string }>;
}

export interface TrajGroup {
  id: string;
  kind: 'agent' | 'forge';
  role: string | null;
  agentId: string | null;
  model: string | null;
  invocationId: string | null;
  startedAt: number | null;
  endedAt: number | null;
  /** A run started (task.started or any event of its invocation); a prompt alone does not start one. */
  started: boolean;
  finished: boolean;
  /**
   * The run was cut off by Forge.Api stopping (task.interrupted, written at
   * the next start): when Forge noticed, the run's last event before the
   * stop, and why.
   */
  interrupted: { at: number | null; lastEventAt: number | null; reason: string } | null;
  usage: TrajUsage | null;
  /** The run's time summary, when Forge recorded one. */
  timing: TrajTiming | null;
  steps: TrajStep[];
}

export interface TrajTurn {
  id: string;
  /** Id of the event that opened the turn (its iteration marker); its steps are loaded once the window starts at or before it. */
  startId: number;
  iter: number | null;
  label: string;
  score: number | null;
  verdict: string | null;
  costUsd: number | null;
  startedAt: number | null;
  endedAt: number | null;
  groups: TrajGroup[];
}

export interface Trajectory {
  turns: TrajTurn[];
  /** Every record (nested calls included) in ledger order. */
  records: TrajRecord[];
  startedAt: number | null;
  endedAt: number | null;
}

const GATE_KINDS = /^task\.(build-gate|test-gate|build-failed|build|test)[.-]/;
const VERDICT_KINDS = new Set([
  'task.iteration.scored', 'task.iteration.passed', 'task.iteration.rejected',
  'task.iteration.iterated', 'task.iteration.stalled',
]);
const VERDICT_FROM_KIND: Record<string, string> = {
  'task.iteration.passed': 'pass', 'task.iteration.rejected': 'reject',
  'task.iteration.stalled': 'stalled', 'task.iteration.iterated': 'iterate',
};
/** Who ran: the payload's role, else the review phase or the crew's team. */
function roleOf(p: Record<string, unknown>): string | null {
  const role = str(p.role);
  if (role) return role;
  const phase = str(p.phase) ?? '';
  if (phase.startsWith('review-fix:')) return 'review fix';
  if (phase.startsWith('review:')) return 'reviewer';
  const team = str(p.team);
  return team ? team.toLowerCase() : null;
}

const RUN_META_KINDS = new Set(['task.started', 'task.sessioninfo', 'task.finished']);
/** A run's end that is not task.finished: a failure, the time limit, a cancel, Forge.Api stopping. */
const RUN_END_KINDS = new Set(['task.failed', 'task.generator.ended-at-budget', 'task.cancelled', 'task.aborted', 'task.interrupted']);

/** A task.turn-summary payload as TrajTiming; null when it has no duration. */
export function timingOf(p: Record<string, unknown>): TrajTiming | null {
  const durationMs = num(p.durationMs);
  if (durationMs === null) return null;
  const longest = Array.isArray(p.longest)
    ? (p.longest as unknown[]).flatMap((c) => {
      const o = (c ?? {}) as Record<string, unknown>;
      const ms = num(o.ms);
      return ms === null ? [] : [{ tool: str(o.tool) ?? 'tool', ms, input: str(o.input) ?? '' }];
    })
    : [];
  return { durationMs, toolCalls: num(p.toolCalls) ?? 0, toolMs: num(p.toolMs) ?? 0, modelMs: num(p.modelMs) ?? 0, longest };
}
const CONTEXT_KINDS = new Set(['task.memory.resumed', 'task.memory.upserted']);

/** story.agent-* and hyphenated tool kinds name the same things as task.*. */
export function normalizeKind(kind: string): string {
  let k = kind.startsWith('story.agent-') ? `task.${kind.slice('story.agent-'.length)}` : kind;
  if (k === 'task.tool-call') k = 'task.toolcall';
  if (k === 'task.tool-result') k = 'task.toolresult';
  return k;
}

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const time = (e: TaskTranscriptEvent): number | null => {
  const t = Date.parse(e.at);
  return Number.isFinite(t) ? t : null;
};
const payloadOf = (e: TaskTranscriptEvent): Record<string, unknown> =>
  (e.payload && typeof e.payload === 'object' ? e.payload as Record<string, unknown> : {});

function oneLine(s: string, max = 240): string {
  const flat = s.replace(/\s+/g, ' ').trim();
  return flat.length > max ? `${flat.slice(0, max)}…` : flat;
}

function tryJson(s: string | null): unknown {
  if (!s) return null;
  try { return JSON.parse(s); } catch { return null; }
}

/** Pretty-print JSON text; anything else comes back as it was. */
export function prettyJson(s: string | undefined): string | undefined {
  if (!s) return s;
  const v = tryJson(s);
  return v !== null && typeof v === 'object' ? JSON.stringify(v, null, 2) : s;
}

/** A tool result payload is usually {"content": "...", "detailedContent": "..."}; show the content. */
export function toolResultText(payload: string | null): string {
  if (!payload) return '';
  const v = tryJson(payload) as Record<string, unknown> | null;
  if (v && typeof v === 'object' && !Array.isArray(v)) {
    const c = str(v.content) ?? str(v.detailedContent);
    if (c) return c;
  }
  return payload;
}

/** The one argument that best says what a call does: its description, command, path or pattern. */
export function toolCallSummary(args: string | null): string {
  const v = tryJson(args) as Record<string, unknown> | null;
  if (v && typeof v === 'object' && !Array.isArray(v)) {
    for (const key of ['description', 'command', 'path', 'pattern', 'query', 'url', 'prompt']) {
      const s = str(v[key]);
      if (s) return oneLine(s);
    }
  }
  return args ? oneLine(args) : '';
}

// A hold on background work the agent declared (a harness-gate lane, say):
// Forge's events from its start, through its heartbeats and progress, to its
// end fold into one timed row, so the stretch where no agent runs shows what
// the job was doing instead of a column of identical "still running" rows.
const WAIT_TITLES: Record<string, string> = {
  'task.waiting.background': 'waiting on background work',
  'task.gate.waiting-for-own-lanes': 'gates wait for own lanes',
  'task.gate.waiting-for-lanes': 'gates wait for other stages\' lanes',
};
const WAIT_BEAT_KINDS = new Set(['task.waiting.heartbeat', 'task.waiting.progress']);
const WAIT_END_KINDS = new Set(['task.waiting.finished', 'task.gate.own-lanes-wait-finished', 'task.gate.lanes-wait-finished']);

/**
 * One line on what a wait's jobs are doing, from a wait event's payload: each
 * job's current step and last log line when Forge read them, else the names of
 * the jobs still running, else the declared reason.
 */
export function waitSummary(p: Record<string, unknown>): string {
  if (Array.isArray(p.jobs) && p.jobs.length > 0) {
    return (p.jobs as unknown[]).map((j) => {
      const o = (j ?? {}) as Record<string, unknown>;
      const name = str(o.name) ?? 'job';
      const step = str(o.step);
      const last = str(o.lastLine);
      const what = [step, last !== step ? last : null].filter(Boolean).join(' · ');
      return what ? `${name}: ${what}` : name;
    }).join(' | ');
  }
  const running = Array.isArray(p.running) ? (p.running as unknown[]).map(str).filter(Boolean) : [];
  if (running.length > 0) return `running: ${running.join(', ')}`;
  if (Array.isArray(p.holders) && p.holders.length > 0) {
    return `held by ${(p.holders as unknown[]).map((h) => str(((h ?? {}) as Record<string, unknown>).workItemId) ?? '?').join(', ')}`;
  }
  return str(p.reason) ?? '';
}

function gateStatus(kind: string): TrajStatus {
  if (kind.endsWith('.passed') || kind.endsWith('-passed') || kind.endsWith('.resolved') || kind.endsWith('.flake-recovered') || kind.endsWith('.flake-tolerated')) return 'ok';
  if (kind.endsWith('.skipped')) return 'skipped';
  if (kind.endsWith('-started')) return 'running';
  return 'error';
}

function fallbackText(e: TaskTranscriptEvent): string {
  const p = payloadOf(e);
  for (const key of ['text', 'reason', 'error', 'message', 'notes']) {
    const s = str(p[key]);
    if (s) return s;
  }
  try { return JSON.stringify(p); } catch { return ''; }
}

/**
 * A worktree tick is Forge's once-a-second sample of the work item's git
 * worktree (WorktreeChangeFeed), recorded only when something changed:
 * uncommitted files, commits ahead of the base branch and the head commit.
 */
export function worktreeTickSummary(p: Record<string, unknown>): string {
  const count = (v: unknown) => (Array.isArray(v) ? v.length : num(v) ?? 0);
  const parts = [`uncommitted +${count(p.added)} ~${count(p.modified)} -${count(p.deleted)}`];
  const diff = p.branchDiff && typeof p.branchDiff === 'object' ? p.branchDiff as Record<string, unknown> : null;
  const base = str(p.baseBranch) ?? 'base';
  if (diff) parts.push(`branch +${count(diff.added)} ~${count(diff.modified)} -${count(diff.deleted)} vs ${base}`);
  const ahead = num(p.ahead);
  const behind = num(p.behind);
  if (ahead !== null || behind !== null) parts.push(`${ahead ?? 0} ahead, ${behind ?? 0} behind`);
  const head = p.head && typeof p.head === 'object' ? p.head as Record<string, unknown> : null;
  const sha = head ? str(head.sha) : null;
  if (sha) parts.push(`HEAD ${sha.slice(0, 7)}${str(head!.message) ? ` ${str(head!.message)}` : ''}`);
  return oneLine(parts.join(' · '));
}

interface OpenAnswer { record: TrajRecord; reasoning: string; reply: string; replyClosed: boolean }

/** A shorter wait before a call is ordinary latency, not worth a bar of its own. */
export const WRITING_MIN_MS = 2000;

/**
 * What a tool call does, for colour: running commands (builds, tests, git),
 * reading or searching files, changing files, or anything else (subagents,
 * web fetches, MCP tools). Three families plus "other" is as many hues as
 * stay distinguishable when any two can sit side by side on the timeline.
 */
export type ToolFamily = 'shell' | 'read' | 'edit' | 'other';

const SHELL_TOOL = /^(powershell|pwsh|bash|sh|zsh|cmd|shell|terminal|exec|execute|run|run_command|run_in_terminal|command)$|_(powershell|bash|shell|terminal)$|^(read|write|stop|list)_(powershell|bash|shell)$/;
const READ_TOOL = /^(view|read|read_file|cat|glob|grep|rg|ripgrep|ls|list|list_dir|list_directory|find|find_files|search|search_code|search_files|codebase_search|semantic_search|show|open)$/;
const EDIT_TOOL = /^(edit|create|write|write_file|create_file|str_replace|str_replace_editor|str_replace_based_edit_tool|apply_patch|patch|multi_edit|multiedit|insert|delete|delete_file|remove|rename|move|notebook_edit)$/;

export function toolFamily(name: string | null | undefined): ToolFamily {
  const n = (name ?? '').toLowerCase();
  if (SHELL_TOOL.test(n)) return 'shell';
  if (READ_TOOL.test(n)) return 'read';
  if (EDIT_TOOL.test(n)) return 'edit';
  return 'other';
}

/** What a shell command or gate runs, when it is a test or build run. */
export type ToolActivity = 'test' | 'build';

const TEST_CMD = /\b(go(\s+-C\s+\S+)?\s+test|dotnet\s+test|vstest\.console|cargo\s+(test|nextest)|pytest|py\.test|jest|vitest|mocha|playwright\s+test|ctest|invoke-pester|(npm|pnpm|yarn)\s+(run\s+)?test|mvn\b[^|;&\n]*\b(test|verify)|gradlew?\s+test)\b/i;
const BUILD_CMD = /\b(go(\s+-C\s+\S+)?\s+(build|vet|install)|dotnet\s+build|msbuild|cargo\s+(build|check|clippy)|(npm|pnpm|yarn)\s+(run\s+)?build|tsc|mvn\b[^|;&\n]*\b(compile|package|install)|gradlew?\s+(build|assemble)|cmake\s+--build|make|staticcheck|golangci-lint)\b/i;

/** Test when the command runs tests (even alongside a build), build when it only builds. */
export function commandActivity(command: string | null | undefined): ToolActivity | null {
  if (!command) return null;
  if (TEST_CMD.test(command)) return 'test';
  if (BUILD_CMD.test(command)) return 'build';
  return null;
}

/** A shell call's command text, from its arguments. */
function shellCommand(args: string | null): string | null {
  const v = tryJson(args) as Record<string, unknown> | null;
  if (v && typeof v === 'object' && !Array.isArray(v)) return str(v.command) ?? str(v.cmd) ?? str(v.script);
  return null;
}

/** The shell a read/stop/write call addresses (Copilot's read_powershell {shellId}). */
function shellIdArg(args: string | null): string | null {
  const v = tryJson(args) as Record<string, unknown> | null;
  if (!v || typeof v !== 'object' || Array.isArray(v)) return null;
  const id = v.shellId ?? v.shell_id;
  return typeof id === 'number' ? String(id) : str(id);
}

/** The shell a result reports on ("<command with shellId: 1172 is still running…>"). */
const SHELL_ID_IN_RESULT = /shellId:\s*([^\s>]+)/;

/** A call at least this long is labelled on the timeline even when it is not a test or build run. */
export const LONG_CALL_MS = 60_000;

/**
 * The words drawn on a call's or gate's bar: what ran, for how long, and
 * whether it was cut off. Null for short calls that are neither a test nor a
 * build run, which stay unlabelled.
 */
export function barLabel(r: TrajRecord, now?: number | null): string | null {
  if (r.kind === 'bookkeeping') {
    return r.durationMs !== null && r.durationMs >= LONG_CALL_MS ? `${r.title} · ${formatDuration(r.durationMs)}` : null;
  }
  if (r.kind !== 'tool' && r.kind !== 'gate') return null;
  const ms = r.durationMs ?? (r.status === 'running' && r.startedAt !== null && now != null ? now - r.startedAt : null);
  if (!r.activity && !r.cutOff && (ms === null || ms < LONG_CALL_MS)) return null;
  const what = r.kind === 'gate'
    ? `${r.activity ?? 'build'} gate`
    : r.activity === 'test' ? 'tests' : r.activity === 'build' ? 'build' : r.toolName ?? r.title;
  const waits = r.waitsOn ? ' (waiting)' : '';
  const state = r.cutOff ? ' · cut off' : r.status === 'running' ? ' · running' : r.status === 'error' ? ' · failed' : '';
  return `${what}${waits}${ms !== null ? ` · ${formatDuration(ms)}` : ''}${state}`;
}

/** The family most of a batch's calls belong to (the first call's on a tie). */
export function batchFamily(tools: readonly string[]): ToolFamily {
  const counts = new Map<ToolFamily, number>();
  for (const t of tools) counts.set(toolFamily(t), (counts.get(toolFamily(t)) ?? 0) + 1);
  let best: ToolFamily = toolFamily(tools[0]);
  for (const [f, n] of counts) if (n > (counts.get(best) ?? 0)) best = f;
  return best;
}

/** "create ×3, view" for a batch's tools. */
export function toolTally(tools: readonly string[]): string {
  const counts = new Map<string, number>();
  for (const t of tools) counts.set(t, (counts.get(t) ?? 0) + 1);
  return [...counts.entries()].map(([t, n]) => (n > 1 ? `${t} ×${n}` : t)).join(', ');
}

export interface BuildOptions {
  /**
   * Oldest id of the loaded contiguous window when older events exist that are
   * not loaded. Events below it are pinned ones (prompts, iteration markers).
   * The ledger marks the stretch after them as not loaded; otherwise the first
   * loaded answer would be timed from the pinned prompt and look like it took
   * the whole unloaded stretch.
   */
  windowStartId?: number | null;
}

export function buildTrajectory(events: readonly TaskTranscriptEvent[], options?: BuildOptions): Trajectory {
  const windowStart = options?.windowStartId ?? null;
  let sawPinned = false;
  let gapMarked = false;
  const turns: TrajTurn[] = [];
  const records: TrajRecord[] = [];
  const tools = new Map<string, TrajRecord>();
  const groupByInvocation = new Map<string, TrajGroup>();
  const openAnswer = new Map<TrajGroup, OpenAnswer>();
  const lastEnd = new Map<TrajGroup, number>();
  // Calls that carry no toolCallId (the story crew's): results pair with them in order.
  const pendingCalls = new Map<TrajGroup, TrajRecord[]>();
  // The first call of the batch the model is writing; any other event of the run ends the batch.
  const writingBatch = new Map<TrajGroup, TrajRecord>();
  // The call that started each shell, by run and shell id, so a later
  // read_powershell on that shell is known to be waiting on the same run.
  const shells = new Map<string, TrajRecord>();
  let verdictRecord: TrajRecord | null = null;
  // The background wait whose end has not arrived yet.
  let openWait: TrajRecord | null = null;

  /** Close every call of a run still open when the run ended: it never returned. */
  const cutOffCalls = (group: TrajGroup, at: number | null, reason: string) => {
    if (at === null) return;
    const visit = (rs: TrajRecord[]) => {
      for (const r of rs) {
        if (r.kind === 'tool' && r.status === 'running' && r.startedAt !== null && r.startedAt <= at) {
          r.status = 'error';
          r.cutOff = reason;
          r.endedAt = at;
          r.durationMs = at - r.startedAt;
          r.output = `Cut off: the run ended (${reason}) before this call returned a result.`;
        }
        visit(r.children);
      }
    };
    for (const s of group.steps) visit(s.records);
  };

  const newTurn = (iter: number | null, at: number | null, firstId: number): TrajTurn => {
    const t: TrajTurn = {
      id: `turn:${firstId}`, startId: firstId, iter, label: iter === null ? 'Before the first iteration' : `Iteration ${iter}`,
      score: null, verdict: null, costUsd: null, startedAt: at, endedAt: at, groups: [],
    };
    turns.push(t);
    verdictRecord = null;
    openWait = null;
    return t;
  };
  const currentTurn = (e: TaskTranscriptEvent): TrajTurn => turns[turns.length - 1] ?? newTurn(null, time(e), e.id);
  const newGroup = (turn: TrajTurn, kind: TrajGroup['kind'], e: TaskTranscriptEvent): TrajGroup => {
    const p = payloadOf(e);
    const g: TrajGroup = {
      id: `${kind}:${e.id}`, kind,
      role: kind === 'agent' ? roleOf(p) : null,
      agentId: kind === 'agent' ? (e.agentId || str(p.agentId)) : null,
      model: null, invocationId: null, startedAt: time(e), endedAt: time(e), started: false, finished: false, interrupted: null, usage: null,
      timing: null, steps: [{ index: 0, records: [] }],
    };
    turn.groups.push(g);
    return g;
  };
  const lastGroup = (turn: TrajTurn) => turn.groups[turn.groups.length - 1] ?? null;
  const forgeGroup = (turn: TrajTurn, e: TaskTranscriptEvent) => {
    const g = lastGroup(turn);
    return g && g.kind === 'forge' ? g : newGroup(turn, 'forge', e);
  };
  const agentOf = (e: TaskTranscriptEvent) => e.agentId || str(payloadOf(e).agentId);

  /** The agent run an event belongs to: by invocation id, else the open run of the same agent. */
  const agentGroup = (turn: TrajTurn, e: TaskTranscriptEvent): TrajGroup => {
    const inv = str(payloadOf(e).invocationId);
    if (inv) {
      const known = groupByInvocation.get(inv);
      if (known) return known;
    }
    const g = lastGroup(turn);
    const agent = agentOf(e);
    const adopt = g && g.kind === 'agent' && !g.finished && (!g.agentId || !agent || g.agentId === agent)
      && (!inv || g.invocationId === null);
    const group = adopt ? g! : newGroup(turn, 'agent', e);
    if (inv) { group.invocationId = inv; group.started = true; groupByInvocation.set(inv, group); }
    if (!group.agentId) group.agentId = agent;
    if (!group.role) group.role = roleOf(payloadOf(e));
    return group;
  };

  const addRecord = (group: TrajGroup, r: Omit<TrajRecord, 'index' | 'children'>, newStep = false): TrajRecord => {
    const rec: TrajRecord = { ...r, index: records.length + 1, children: [] };
    records.push(rec);
    if (newStep) group.steps.push({ index: group.steps.length, records: [] });
    group.steps[group.steps.length - 1].records.push(rec);
    return rec;
  };

  const touch = (turn: TrajTurn, group: TrajGroup | null, at: number | null) => {
    if (at === null) return;
    if (turn.startedAt === null || at < turn.startedAt) turn.startedAt = at;
    if (turn.endedAt === null || at > turn.endedAt) turn.endedAt = at;
    if (group) {
      if (group.startedAt === null || at < group.startedAt) group.startedAt = at;
      if (group.endedAt === null || at > group.endedAt) group.endedAt = at;
    }
  };

  /** A row where the unloaded stretch is, and a fresh start for every run's timing after it. */
  const markGap = (e: TaskTranscriptEvent) => {
    const turn = turns[turns.length - 1];
    if (!turn) return;
    const group = lastGroup(turn) ?? forgeGroup(turn, e);
    addRecord(group, {
      id: `gap:${e.id}`, kind: 'event', title: 'Not loaded',
      preview: 'Earlier events are not loaded here. Use "Load earlier events" above to read them.',
      status: 'skipped', startedAt: null, endedAt: null, durationMs: null,
      role: group.role, agentId: group.agentId, events: [],
    });
    const at = time(e);
    for (const t of turns) {
      for (const g of t.groups) {
        openAnswer.delete(g);
        writingBatch.delete(g);
        if (at !== null) lastEnd.set(g, at);
      }
    }
  };

  for (const e of events) {
    if (windowStart !== null && !gapMarked) {
      if (e.id < windowStart) {
        sawPinned = true;
      } else {
        gapMarked = true;
        if (sawPinned) markGap(e);
      }
    }
    const kind = normalizeKind(e.kind);
    const p = payloadOf(e);
    const at = time(e);

    if (kind === 'task.iteration.started') {
      // A retried or resumed iteration logs "started" again with the same
      // number; it continues the same turn rather than opening a second one.
      const iter = num(p.iter);
      const last = turns[turns.length - 1];
      if (!(last && iter !== null && last.iter === iter)) newTurn(iter, at, e.id);
      continue;
    }
    const turn = currentTurn(e);
    if (turn.iter === null && num(p.iter) !== null && turn.groups.length === 0) {
      turn.iter = num(p.iter);
      turn.label = `Iteration ${turn.iter}`;
    }

    // ── model output: reasoning and reply fragments ─────────────────────
    if (kind === 'task.reasoning' || kind === 'task.token') {
      const group = agentGroup(turn, e);
      writingBatch.delete(group);
      const text = str(p.text) ?? str(p.delta) ?? '';
      let open = openAnswer.get(group) ?? null;
      const isReasoning = kind === 'task.reasoning';
      // Reasoning after a reply, or a reply after a finished reply, is the next answer.
      if (open && ((isReasoning && open.reply.length > 0) || (!isReasoning && open.replyClosed))) open = null;
      if (!open) {
        const asked = lastEnd.get(group) ?? group.startedAt ?? at;
        const rec = addRecord(group, {
          id: `assistant:${e.id}`, kind: 'assistant', title: 'Answer', preview: '', status: 'ok',
          startedAt: asked, firstOutputAt: at, replyAt: null, endedAt: at, durationMs: null,
          role: group.role, agentId: group.agentId, events: [],
        }, true);
        open = { record: rec, reasoning: '', reply: '', replyClosed: false };
        openAnswer.set(group, open);
      }
      const rec = open.record;
      rec.events.push(e);
      if (isReasoning) {
        open.reasoning += text;
      } else {
        if (rec.replyAt == null) rec.replyAt = at;
        // The closing event repeats the whole reply; it replaces the fragments.
        const whole = open.reply.length > 0 && text.length >= open.reply.length && text.startsWith(open.reply);
        open.reply = whole ? text : open.reply + text;
        open.replyClosed = whole;
      }
      rec.endedAt = at;
      rec.durationMs = rec.startedAt !== null && at !== null ? at - rec.startedAt : null;
      rec.thinking = open.reasoning.trim() || undefined;
      rec.output = open.reply.trim() || undefined;
      rec.title = rec.output ? 'Answer' : 'Reasoning';
      rec.preview = oneLine(rec.output ?? rec.thinking ?? '');
      if (at !== null) lastEnd.set(group, at);
      touch(turn, group, at);
      continue;
    }

    // ── tool calls and their results ────────────────────────────────────
    if (kind === 'task.toolcall' || kind === 'task.toolresult') {
      const group = agentGroup(turn, e);
      openAnswer.delete(group);
      const callId = str(p.toolCallId);
      const pending = pendingCalls.get(group) ?? [];
      pendingCalls.set(group, pending);
      let rec: TrajRecord | undefined = callId ? tools.get(callId) : undefined;
      if (kind === 'task.toolresult' && !callId) rec = pending.shift();
      if (kind === 'task.toolcall' || !rec) {
        const args = kind === 'task.toolcall' ? str(p.toolPayload) : null;
        const name = str(p.toolName) ?? (kind === 'task.toolresult' ? 'result' : 'tool');
        const created: TrajRecord = {
          id: callId ? `tool:${callId}` : `tool:${e.id}`, index: records.length + 1, kind: 'tool',
          title: name, preview: toolCallSummary(args), status: 'running', startedAt: at, endedAt: null,
          durationMs: null, role: group.role, agentId: group.agentId, toolName: name, toolCallId: callId ?? undefined,
          input: args ?? undefined, children: [], events: [],
        };
        if (toolFamily(name) === 'shell') {
          created.activity = commandActivity(shellCommand(args));
          const shellId = shellIdArg(args);
          const target = shellId ? shells.get(`${group.id}:${shellId}`) : undefined;
          if (target && !shellCommand(args)) {
            created.waitsOn = target.id;
            created.activity = target.activity ?? null;
            created.preview = oneLine(`waiting on #${target.index}: ${target.preview}`);
          }
        }
        records.push(created);
        const parent = str(p.parentToolCallId);
        const parentRec = parent ? tools.get(parent) : undefined;
        if (parentRec) parentRec.children.push(created);
        else group.steps[group.steps.length - 1].records.push(created);
        if (kind === 'task.toolcall') {
          if (callId) tools.set(callId, created);
          else pending.push(created);
          created.events.push(e);
          // A top-level call: the model wrote it since the run's last output or result.
          if (!parent && at !== null) {
            const batch = writingBatch.get(group);
            if (batch?.writingBatch) {
              created.writingFrom = batch.writingFrom;
              batch.writingBatch.calls++;
              batch.writingBatch.tools.push(name);
              batch.writingBatch.to = Math.max(batch.writingBatch.to, at);
            } else {
              const from = lastEnd.get(group);
              if (from !== undefined && at - from >= WRITING_MIN_MS) {
                created.writingFrom = from;
                created.writingBatch = { calls: 1, tools: [name], to: at };
                writingBatch.set(group, created);
              }
            }
          }
          touch(turn, group, at);
          continue;
        }
        // A result whose call is outside the loaded window fills this record.
        created.startedAt = null;
        rec = created;
      }
      // A call its run's end already closed stays closed. A resumed session
      // reports its dead call again when it starts (the SDK's
      // ToolExecutionCompleteError), which stretched the call over the whole
      // outage to the new run (harness:DSH-M4 10.4-e2e, 2026-12-06).
      if (rec.cutOff) {
        rec.events.push(e);
        continue;
      }
      writingBatch.delete(group);
      rec.events.push(e);
      const out = toolResultText(str(p.toolPayload) ?? str(p.result));
      const err = str(p.error);
      rec.output = err ? (out ? `${err}\n\n${out}` : err) : out || undefined;
      rec.status = err ? 'error' : 'ok';
      const dur = num(p.durationMs);
      rec.endedAt = at;
      rec.durationMs = dur ?? (rec.startedAt !== null && at !== null ? at - rec.startedAt : null);
      if (rec.startedAt === null && at !== null && dur !== null) rec.startedAt = at - dur;
      if (!rec.preview) rec.preview = oneLine(out);
      const shellId = !rec.waitsOn ? SHELL_ID_IN_RESULT.exec(out)?.[1] : undefined;
      if (shellId && !shells.has(`${group.id}:${shellId}`)) shells.set(`${group.id}:${shellId}`, rec);
      if (at !== null) lastEnd.set(group, at);
      touch(turn, group, at);
      continue;
    }

    // ── a turn's time summary: no row; it fills the run's header and its
    //    span, which reaches back to the run's start even when the run's
    //    other events were evicted ───────────────────────────────────────
    if (kind === 'task.turn-summary') {
      const group = agentGroup(turn, e);
      group.timing = timingOf(p);
      touch(turn, group, at);
      if (at !== null && group.timing) touch(turn, group, at - group.timing.durationMs);
      continue;
    }

    // ── run boundaries: no row, they fill the run's header ──────────────
    if (RUN_META_KINDS.has(kind)) {
      const group = agentGroup(turn, e);
      openAnswer.delete(group);
      writingBatch.delete(group);
      if (kind === 'task.started') {
        group.started = true;
        if (at !== null) lastEnd.set(group, at);
      }
      if (kind === 'task.finished') {
        cutOffCalls(group, at, 'the run finished');
        group.finished = true;
        group.usage = {
          input: num(p.inputTokens), output: num(p.outputTokens), cacheRead: num(p.cacheReadTokens),
          cacheWrite: num(p.cacheWriteTokens), reasoning: num(p.reasoningTokens), costUsd: num(p.costUsd),
        };
      }
      touch(turn, group, at);
      continue;
    }

    // ── what the agent was given ────────────────────────────────────────
    if (kind === 'task.prompt' && !agentOf(e)) {
      // The story spawn's prompt (both agents' previews): Forge's, not one run's.
      const group = forgeGroup(turn, e);
      const previews = Object.entries(p).filter(([k, v]) => /prompt/i.test(k) && typeof v === 'string' && v.length > 0);
      addRecord(group, {
        id: `event:${e.id}`, kind: 'event', title: 'spawn prompt', preview: oneLine(String(p.phase ?? p.team ?? '')),
        status: null, startedAt: at, endedAt: at, durationMs: null, role: null, agentId: null,
        input: previews.map(([k, v]) => `── ${k} ──\n${v as string}`).join('\n\n') || undefined, events: [e],
      });
      touch(turn, group, at);
      continue;
    }
    if (kind === 'task.prompt') {
      const prev = lastGroup(turn);
      const agent = agentOf(e);
      const reuse = prev && prev.kind === 'agent' && !prev.finished && prev.invocationId === null
        && prev.steps.every((s) => s.records.every((r) => r.kind !== 'prompt'))
        && (!prev.agentId || prev.agentId === agent);
      const group = reuse ? prev! : newGroup(turn, 'agent', e);
      group.model = str(p.model) ?? group.model;
      group.role = group.role ?? roleOf(p);
      group.agentId = group.agentId ?? agent;
      const sys = str(p.systemPrompt);
      const user = str(p.userPrompt) ?? str(p.promptPreview);
      addRecord(group, {
        id: `prompt:${e.id}`, kind: 'prompt', title: 'Prompt',
        preview: oneLine(user ?? sys ?? ''), status: null, startedAt: at, endedAt: at, durationMs: null,
        role: group.role, agentId: group.agentId,
        input: [sys ? `── System prompt ──\n${sys}` : '', user ? `── User prompt ──\n${user}` : ''].filter(Boolean).join('\n\n') || undefined,
        events: [e],
      });
      touch(turn, group, at);
      continue;
    }
    if (CONTEXT_KINDS.has(kind)) {
      const prev = lastGroup(turn);
      const agent = agentOf(e);
      const group = prev && prev.kind === 'agent' && (!agent || prev.agentId === agent) ? prev : agentGroup(turn, e);
      const resumed = kind === 'task.memory.resumed';
      const turnsBefore = num(p.priorTurns);
      addRecord(group, {
        id: `context:${e.id}`, kind: 'context', title: resumed ? 'Memory resumed' : 'Memory saved',
        preview: resumed
          ? `${p.resumeSession ? 'resumed session' : 'new session'}${turnsBefore !== null ? ` · ${turnsBefore} earlier turn${turnsBefore === 1 ? '' : 's'}` : ''}`
          : 'the run\'s working memory was saved for the next iteration',
        status: null, startedAt: at, endedAt: at, durationMs: null, role: group.role, agentId: group.agentId,
        output: JSON.stringify(p, null, 2), events: [e],
      });
      touch(turn, group, at);
      continue;
    }

    // ── a run that failed or was ended (the time limit): its open calls
    //    never returned. The event itself still gets its Forge row below. ─
    if (RUN_END_KINDS.has(kind)) {
      const inv = str(p.invocationId);
      const agent = agentOf(e);
      const run = (inv ? groupByInvocation.get(inv) : undefined)
        ?? [...turn.groups].reverse().find((g) => g.kind === 'agent' && !g.finished && (!agent || g.agentId === agent));
      if (run) {
        cutOffCalls(run, at, str(p.error) ?? str(p.reason) ?? kind.replace(/^task\./, ''));
        openAnswer.delete(run);
        writingBatch.delete(run);
      }
      // Forge.Api stopped under the run: the run ends here, and its row goes
      // in the run's own iteration, wherever the marker landed in the log.
      if (kind === 'task.interrupted') {
        const reason = str(p.reason) ?? 'Forge.Api stopped while this run was in progress';
        const lastRaw = str(p.lastEventAt);
        const last = lastRaw !== null && Number.isFinite(Date.parse(lastRaw)) ? Date.parse(lastRaw) : null;
        const home = (run && turns.find((t) => t.groups.includes(run))) ?? turn;
        if (run) {
          run.interrupted = { at, lastEventAt: last, reason };
          run.finished = true;
          touch(home, run, at);
        }
        const group = forgeGroup(home, e);
        addRecord(group, {
          id: `event:${e.id}`, kind: 'event', title: 'interrupted',
          preview: oneLine(`${reason}${last !== null ? `; last activity ${new Date(last).toLocaleTimeString()}` : ''}`),
          status: 'error', startedAt: at, endedAt: at, durationMs: null, role: run?.role ?? null, agentId: run?.agentId ?? null,
          output: JSON.stringify(p, null, 2), events: [e],
        });
        touch(home, group, at);
        continue;
      }
    }

    // ── Forge's own events: verdicts, gates, everything else ────────────
    const group = forgeGroup(turn, e);
    if (VERDICT_KINDS.has(kind)) {
      const score = num(p.score);
      // The evaluator's own word wins; a verdict read from the event name
      // only fills a gap, except the terminal ones.
      const fromKind = VERDICT_FROM_KIND[kind] ?? null;
      const explicit = str(p.verdict);
      if (explicit) turn.verdict = explicit;
      else if (fromKind && (fromKind !== 'iterate' || !turn.verdict)) turn.verdict = fromKind;
      const verdict = turn.verdict ?? 'scored';
      if (score !== null) turn.score = score;
      turn.costUsd = num(p.totalCostUsd) ?? turn.costUsd;
      const notes = str(p.notes);
      if (verdictRecord && verdictRecord.events.length > 0) {
        verdictRecord.events.push(e);
        verdictRecord.title = `Verdict: ${turn.verdict ?? verdict}`;
        if (notes) { verdictRecord.output = notes; verdictRecord.preview = oneLine(notes); }
        verdictRecord.preview = verdictRecord.preview || `score ${turn.score ?? '?'}`;
      } else {
        verdictRecord = addRecord(group, {
          id: `verdict:${e.id}`, kind: 'verdict', title: `Verdict: ${turn.verdict ?? verdict}`,
          preview: notes ? oneLine(notes) : `score ${score ?? '?'}`, status: verdict === 'passed' || verdict === 'pass' ? 'ok' : null,
          startedAt: at, endedAt: at, durationMs: null, role: null, agentId: null, output: notes ?? undefined, events: [e],
        });
      }
      touch(turn, group, at);
      continue;
    }
    if (GATE_KINDS.test(kind)) {
      // A flake retry reports the failed first attempt it is retrying; its
      // time is attempt1DurationSec, so that attempt keeps its span too.
      const durSec = num(p.durationSec) ?? num(p.attempt1DurationSec);
      const durMs = num(p.durationMs) ?? (durSec !== null ? durSec * 1000 : null);
      const stage = str(p.gateStage) ?? str(p.stage);
      const cmd = str(p.effectiveTestCommand) ?? str(p.testCommand) ?? str(p.buildCommand) ?? str(p.command);
      addRecord(group, {
        id: `gate:${e.id}`, kind: 'gate', title: kind.replace('task.', ''),
        preview: oneLine([stage, cmd, str(p.reason)].filter(Boolean).join(' · ')),
        status: gateStatus(kind), startedAt: at !== null && durMs !== null ? at - durMs : at, endedAt: at,
        durationMs: durMs, role: null, agentId: null, input: cmd ?? undefined,
        activity: /test/.test(`${stage ?? ''} ${kind}`) ? 'test' : 'build',
        output: str(p.stderr) ?? str(p.attempt1ErrorSummary) ?? str(p.reason) ?? undefined, logUrl: str(p.logUrl) ?? undefined, events: [e],
      });
      touch(turn, group, at);
      continue;
    }
    if (kind === 'task.plan-doc.committed' || kind === 'task.plan-doc.reconciled') {
      // Forge's own work between a verdict and the next iteration (the
      // per-iteration commit, behind the repo-wide git lock, and the plan
      // reconcile): drawn as a timed span so the gap it fills is explained.
      const durMs = num(p.durationMs);
      const what = kind === 'task.plan-doc.committed' ? 'commit' : 'reconcile';
      addRecord(group, {
        id: `bookkeeping:${e.id}`, kind: 'bookkeeping', title: `plan-doc ${what}`,
        preview: oneLine(str(p.note) ?? ''),
        status: null, startedAt: at !== null && durMs !== null ? at - durMs : at, endedAt: at,
        durationMs: durMs, role: null, agentId: null, output: str(p.note) ?? undefined, events: [e],
      });
      touch(turn, group, at);
      continue;
    }
    if (kind === 'task.worktree-tick') {
      addRecord(group, {
        id: `worktree:${e.id}`, kind: 'worktree', title: 'worktree', preview: worktreeTickSummary(p),
        status: null, startedAt: at, endedAt: at, durationMs: null, role: null, agentId: null,
        output: JSON.stringify(p, null, 2), events: [e],
      });
      touch(turn, group, at);
      continue;
    }
    if (kind in WAIT_TITLES || WAIT_BEAT_KINDS.has(kind) || WAIT_END_KINDS.has(kind)) {
      // A beat or end whose start is not loaded opens the row itself, dated
      // back by how long Forge says it had waited.
      const waited = num(p.waitedSeconds);
      if (kind in WAIT_TITLES || !openWait) {
        const from = at !== null && waited !== null && !(kind in WAIT_TITLES) ? at - waited * 1000 : at;
        openWait = addRecord(group, {
          id: `wait:${e.id}`, kind: 'event', title: WAIT_TITLES[kind] ?? 'waiting on background work',
          preview: '', status: 'running', startedAt: from, endedAt: at, durationMs: 0,
          role: null, agentId: null, input: str(p.reason) ?? undefined, output: '', events: [],
        });
        touch(turn, group, from);
      }
      const wait = openWait;
      wait.events.push(e);
      const summary = waitSummary(p);
      const ended = WAIT_END_KINDS.has(kind);
      const timedOut = p.timedOut === true;
      if (summary && !(ended && !Array.isArray(p.jobs) && wait.preview)) wait.preview = oneLine(summary);
      if (at !== null) {
        wait.endedAt = at;
        wait.durationMs = wait.startedAt !== null ? at - wait.startedAt : null;
        const label = kind.replace(/^task\.(gate\.)?/, '');
        wait.output = `${wait.output ? `${wait.output}\n` : ''}${new Date(at).toLocaleTimeString()}  ${label}${summary ? `  ${summary}` : ''}`;
      }
      if (ended) {
        wait.status = timedOut ? 'error' : 'ok';
        if (timedOut) wait.preview = oneLine(`timed out · ${wait.preview}`);
        openWait = null;
      }
      touch(turn, group, at);
      continue;
    }
    addRecord(group, {
      id: `event:${e.id}`, kind: 'event', title: kind.replace(/^task\./, ''), preview: oneLine(fallbackText(e)),
      status: kind.endsWith('failed') || kind.endsWith('error') ? 'error' : null,
      startedAt: at, endedAt: at, durationMs: null, role: null, agentId: null, events: [e],
    });
    touch(turn, group, at);
  }

  // Drop the empty setup step of runs whose first record is an answer.
  for (const t of turns) {
    for (const g of t.groups) {
      if (g.steps.length > 1 && g.steps[0].records.length === 0) g.steps = g.steps.slice(1);
    }
    t.groups = t.groups.filter((g) => g.steps.some((s) => s.records.length > 0) || g.kind === 'agent');
  }

  const starts = turns.map((t) => t.startedAt).filter((v): v is number => v !== null);
  const ends = turns.map((t) => t.endedAt).filter((v): v is number => v !== null);
  return {
    turns,
    records,
    startedAt: starts.length ? Math.min(...starts) : null,
    endedAt: ends.length ? Math.max(...ends) : null,
  };
}

/**
 * The union of two event lists by id, in id order. The swimlanes draw the
 * server's thinned timeline of the whole run merged with the events loaded
 * in full, so a long turn whose events are not loaded still shows its work.
 */
export function mergeEvents(a: readonly TaskTranscriptEvent[], b: readonly TaskTranscriptEvent[]): TaskTranscriptEvent[] {
  if (a.length === 0) return [...b];
  if (b.length === 0) return [...a];
  const byId = new Map<number, TaskTranscriptEvent>();
  for (const e of a) byId.set(e.id, e);
  for (const e of b) byId.set(e.id, e);
  return [...byId.values()].sort((x, y) => x.id - y.id);
}

/** The id of the oldest event a record was built from, or null when it has none. */
export function firstEventId(r: TrajRecord): number | null {
  return r.events.reduce<number | null>((min, e) => (min === null || e.id < min ? e.id : min), null);
}

/**
 * The ledger's record for a record of the lanes. The lanes are built from the
 * server's thinned timeline, so the same answer can start at a different
 * event there; a call is matched by its call id, anything else by an event
 * the two share (the timeline's events are transcript events, so their ids
 * are the ledger's), then by its kind, agent and start time.
 */
export function findLedgerRecord(lane: TrajRecord, ledger: readonly TrajRecord[]): TrajRecord | null {
  const byId = ledger.find((r) => r.id === lane.id);
  if (byId) return byId;
  if (lane.toolCallId) return ledger.find((r) => r.toolCallId === lane.toolCallId) ?? null;
  const ids = new Set(lane.events.map((e) => e.id));
  const shared = ledger.find((r) => r.kind === lane.kind && r.events.some((e) => ids.has(e.id)));
  if (shared) return shared;
  const near = (a: number | null | undefined, b: number | null | undefined) =>
    a != null && b != null && Math.abs(a - b) <= 1000;
  return ledger.find((r) => r.kind === lane.kind && r.agentId === lane.agentId
    && (near(r.startedAt, lane.startedAt) || near(r.firstOutputAt, lane.firstOutputAt))) ?? null;
}

/** Case-insensitive search over everything a record shows or holds. */
export function recordMatches(r: TrajRecord, q: string): boolean {
  if (!q) return true;
  const needle = q.toLowerCase();
  return [r.title, r.preview, r.input, r.output, r.thinking, r.toolName]
    .some((s) => typeof s === 'string' && s.toLowerCase().includes(needle))
    || r.children.some((c) => recordMatches(c, q));
}

/** True when the record was active at any moment of [from, to]. */
export function recordOverlaps(r: TrajRecord, from: number, to: number): boolean {
  const s = r.startedAt ?? r.endedAt;
  const e = r.endedAt ?? r.startedAt;
  if (s === null || e === null) return false;
  return s <= to && e >= from;
}

export function formatDuration(ms: number | null | undefined): string {
  if (ms === null || ms === undefined || !Number.isFinite(ms)) return '—';
  if (ms < 1000) return `${Math.round(ms)} ms`;
  const s = ms / 1000;
  if (s < 60) return `${s.toFixed(s < 10 ? 1 : 0)} s`;
  const m = Math.floor(s / 60);
  const rem = Math.round(s % 60);
  if (m < 60) return `${m}m ${rem}s`;
  return `${Math.floor(m / 60)}h ${m % 60}m`;
}

export function formatTokens(n: number | null | undefined): string {
  if (n === null || n === undefined) return '—';
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(1)}M`;
  if (n >= 1_000) return `${(n / 1_000).toFixed(n >= 10_000 ? 0 : 1)}k`;
  return String(n);
}