// The Trajectory view of a work item's agent activity, the alternative to the
// Conversation view. Modelled on the DeepSeek Harness Trajectory tab: a
// toolbar (fold iterations and calls, filter by kind, search), a timing
// overview, a ledger of records grouped by iteration → agent run → step, and
// an inspector for the selected record. It follows the tail while you stay
// at the bottom; scrolling up stops the following.
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { forgeApi } from '@/api/forgeApi';
import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import {
  LONG_CALL_MS, buildTrajectory, findLedgerRecord, firstEventId, formatDuration, formatTokens, mergeEvents, recordMatches, recordOverlaps, toolFamily,
  type TrajGroup, type TrajKind, type TrajRecord, type TrajStep, type TrajTurn,
} from './trajectoryModel';
import { TrajectoryOverview, interruptTitle, runTitle, type OverviewLane, type OverviewRun } from './TrajectoryOverview';
import { TrajectoryInspector } from './TrajectoryInspector';

interface Props {
  events: readonly TaskTranscriptEvent[];
  workItemId: string;
  hasOlder?: boolean;
  loadingOlder?: boolean;
  onLoadOlder?: () => void;
  /** Pages back until the loaded window starts at or before this event id. */
  onLoadThrough?: (eventId: number) => void;
  totalCount?: number;
  /**
   * Oldest event id of the loaded contiguous window. Events before it in
   * `events` are pinned ones (prompts, iteration markers); the ledger marks
   * the unloaded stretch after them instead of folding it into the next row.
   */
  windowStartId?: number | null;
}

const KINDS: Array<{ kind: TrajKind; label: string }> = [
  { kind: 'assistant', label: 'Answers' },
  { kind: 'tool', label: 'Tools' },
  { kind: 'prompt', label: 'Prompts' },
  { kind: 'context', label: 'Context' },
  { kind: 'gate', label: 'Gates' },
  { kind: 'bookkeeping', label: 'Bookkeeping' },
  { kind: 'verdict', label: 'Verdicts' },
  { kind: 'event', label: 'Events' },
  { kind: 'worktree', label: 'Worktree ticks' },
];

/** Kinds left out until the reader asks for them: worktree ticks are once-a-second status samples, not steps. */
export const DEFAULT_HIDDEN_KINDS: readonly TrajKind[] = ['worktree'];

const KIND_TAG: Record<TrajKind, string> = {
  prompt: 'PROMPT', context: 'CONTEXT', assistant: 'ANSWER', tool: 'TOOL', gate: 'GATE', bookkeeping: 'FORGE', verdict: 'VERDICT', event: 'EVENT', worktree: 'WORKTREE',
};

function laneKey(g: TrajGroup): string {
  return g.kind === 'forge' ? 'forge' : (g.role ?? 'agent');
}
function laneLabel(key: string): string {
  return key === 'forge' ? 'Forge' : key.charAt(0).toUpperCase() + key.slice(1);
}

function flatten(records: TrajRecord[]): TrajRecord[] {
  return records.flatMap((r) => [r, ...flatten(r.children)]);
}

function toolMix(records: TrajRecord[]): string {
  const counts = new Map<string, number>();
  for (const r of records) counts.set(r.title, (counts.get(r.title) ?? 0) + 1);
  return [...counts.entries()].sort((a, b) => b[1] - a[1]).map(([n, c]) => (c > 1 ? `${n} ×${c}` : n)).join(', ');
}

function usageLine(g: TrajGroup): string {
  const u = g.usage;
  const parts: string[] = [];
  if (g.model) parts.push(g.model);
  if (u) {
    if (u.input !== null) parts.push(`in ${formatTokens(u.input)}${u.cacheRead ? ` (cache ${formatTokens(u.cacheRead)})` : ''}`);
    if (u.output !== null) parts.push(`out ${formatTokens(u.output)}`);
    if (u.reasoning) parts.push(`think ${formatTokens(u.reasoning)}`);
    if (u.costUsd !== null) parts.push(`$${u.costUsd.toFixed(2)}`);
  }
  if (g.startedAt !== null && g.endedAt !== null && g.endedAt > g.startedAt) parts.push(formatDuration(g.endedAt - g.startedAt));
  return parts.join(' · ');
}

/**
 * The work item's thinned timeline (GET …/transcript/timeline). It is fetched
 * once, then again from its newest event whenever the oldest event loaded
 * here is newer than that, which is how a live run's window (the newest 1,000
 * events) moves past it: the lanes then never lose a stretch of the run.
 */
function useTimeline(workItemId: string, events: readonly TaskTranscriptEvent[]): TaskTranscriptEvent[] | null {
  const [state, setState] = useState<{ workItemId: string; events: TaskTranscriptEvent[]; failed: boolean } | null>(null);
  const current = useRef(workItemId);
  current.current = workItemId;
  const inFlight = useRef<string | null>(null);
  const mine = state?.workItemId === workItemId ? state : null;
  const timeline = mine?.events ?? null;
  const newest = timeline && timeline.length > 0 ? timeline[timeline.length - 1].id : 0;
  const oldestLoaded = events.reduce((min, e) => (e.id < min ? e.id : min), Infinity);
  const behind = !mine?.failed && (timeline === null || (Number.isFinite(oldestLoaded) && oldestLoaded > newest));
  useEffect(() => {
    // One request at a time: live events arrive faster than it returns, and
    // cancelling on each would starve it.
    if (!behind || inFlight.current === workItemId) return;
    inFlight.current = workItemId;
    const wid = workItemId;
    forgeApi.getWorkItemTranscriptTimeline(wid, timeline === null ? undefined : newest).then(
      (r) => {
        inFlight.current = null;
        if (current.current !== wid) return;
        const fetched = (r.events ?? []) as TaskTranscriptEvent[];
        setState((cur) => ({
          workItemId: wid,
          events: cur?.workItemId === wid ? mergeEvents(cur.events, fetched) : fetched,
          failed: false,
        }));
      },
      () => {
        // The lanes fall back to the loaded events; no retry loop.
        inFlight.current = null;
        if (current.current !== wid) return;
        setState((cur) => ({ workItemId: wid, events: cur?.workItemId === wid ? cur.events : [], failed: true }));
      },
    );
  }, [workItemId, behind, newest, behind ? oldestLoaded : 0]); // eslint-disable-line react-hooks/exhaustive-deps
  return timeline;
}

export function TrajectoryView({ events, workItemId, hasOlder, loadingOlder, onLoadOlder, onLoadThrough, totalCount, windowStartId }: Props): JSX.Element {
  const traj = useMemo(
    () => buildTrajectory(events, { windowStartId: hasOlder ? windowStartId ?? null : null }),
    [events, windowStartId, hasOlder],
  );
  const timeline = useTimeline(workItemId, events);
  // The swimlanes draw the whole run: the server's thinned timeline merged
  // with the events loaded here. The ledger shows only the loaded events.
  const laneTraj = useMemo(
    () => (timeline && timeline.length > 0 ? buildTrajectory(mergeEvents(timeline, events)) : traj),
    [timeline, events, traj],
  );
  const [query, setQuery] = useState('');
  const [hidden, setHidden] = useState<Set<TrajKind>>(() => new Set(DEFAULT_HIDDEN_KINDS));
  const [focus, setFocus] = useState<{ from: number; to: number } | null>(null);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [turnOpen, setTurnOpen] = useState<Record<string, boolean>>({});
  const [callsFolded, setCallsFolded] = useState(false);
  const [stepOpen, setStepOpen] = useState<Record<string, boolean>>({});
  const ledgerRef = useRef<HTMLDivElement | null>(null);
  const following = useRef(true);

  const lastTurnId = traj.turns[traj.turns.length - 1]?.id ?? null;
  const isTurnOpen = (t: TrajTurn) => turnOpen[t.id] ?? (t.id === lastTurnId || traj.turns.length <= 2);
  // Searching or focusing opens every iteration and shows every call; hiding
  // kinds (worktree ticks are hidden from the start) only drops rows.
  const searching = query.trim().length > 0 || focus !== null;
  const filtering = searching || hidden.size > 0;

  // An open iteration shows all its steps: when it starts before the loaded
  // window (only its pinned marker is here), page back to its start. Not
  // while searching, which opens every iteration.
  const windowFrom = hasOlder ? windowStartId ?? null : null;
  const needFrom = windowFrom === null || searching ? null : traj.turns
    .filter((t) => t.startId < windowFrom && isTurnOpen(t))
    .reduce<number | null>((min, t) => (min === null || t.startId < min ? t.startId : min), null);
  useEffect(() => {
    if (needFrom !== null && onLoadThrough) onLoadThrough(needFrom);
  }, [needFrom, windowFrom]); // eslint-disable-line react-hooks/exhaustive-deps

  const visible = (r: TrajRecord): boolean =>
    !hidden.has(r.kind)
    && recordMatches(r, query.trim())
    && (focus === null || recordOverlaps(r, focus.from, focus.to) || r.children.some((c) => recordOverlaps(c, focus.from, focus.to)));

  const lanes = useMemo<OverviewLane[]>(() => {
    const byKey = new Map<string, { records: TrajRecord[]; runs: OverviewRun[] }>();
    for (const t of laneTraj.turns) {
      for (const g of t.groups) {
        const k = laneKey(g);
        const lane = byKey.get(k) ?? { records: [], runs: [] };
        const loaded: TrajRecord[] = [];
        for (const s of g.steps) loaded.push(...flatten(s.records));
        lane.records.push(...loaded.filter((r) => !hidden.has(r.kind)));
        // An agent run is drawn as a band from its start to its end, so a
        // turn whose tool calls and tokens are not loaded (or were evicted)
        // still shows as one run of work with its time split, not a gap.
        if (g.kind === 'agent' && g.startedAt !== null && g.endedAt !== null && g.endedAt > g.startedAt) {
          lane.runs.push({
            id: g.id, from: g.startedAt, to: g.endedAt, title: runTitle(laneLabel(k), g, loaded),
            interruptedAt: g.interrupted?.at ?? null,
            interruptedTitle: g.interrupted ? interruptTitle(g.interrupted) : undefined,
          });
        }
        byKey.set(k, lane);
      }
    }
    const order = ['generator', 'evaluator', 'forge'];
    return [...byKey.entries()]
      .filter(([, l]) => l.records.length > 0 || l.runs.length > 0)
      .sort(([a], [b]) => (order.indexOf(a) + 1 || 9) - (order.indexOf(b) + 1 || 9))
      .map(([key, l]) => ({ key, label: laneLabel(key), records: l.records, runs: l.runs }));
  }, [laneTraj, hidden]);

  // A bar from a part of the run not loaded in the ledger still opens in the inspector.
  const selected = selectedId
    ? traj.records.find((r) => r.id === selectedId) ?? laneTraj.records.find((r) => r.id === selectedId) ?? null
    : null;
  // Why a record picked from the swimlanes has no row in the steps list.
  const offLedger = selected && !traj.records.some((r) => r.id === selected.id)
    ? loadingOlder ? 'Loading its part of the run into the steps list…'
      : hasOlder ? 'Not in the loaded steps list. Load earlier events to see its row.'
        : 'The steps list has no row for this record.'
    : null;

  // Follow the tail while the reader is at the bottom of the ledger.
  useLayoutEffect(() => {
    const el = ledgerRef.current;
    if (el && following.current) el.scrollTop = el.scrollHeight;
  }, [traj]);
  const onScroll = () => {
    const el = ledgerRef.current;
    if (el) following.current = el.scrollHeight - el.scrollTop - el.clientHeight < 40;
  };

  // Selecting a bar in the overview opens its iteration and scrolls its row
  // into view. The lanes draw the whole run but the ledger holds only the
  // loaded window, so a bar from earlier pages back to its first event and is
  // revealed when it arrives; its row is matched by id, else by what it is.
  const revealed = useRef<string | null>(null);
  const pagedFor = useRef<string | null>(null);
  useEffect(() => {
    if (!selectedId) { revealed.current = null; return; }
    if (revealed.current === selectedId) return;
    const inLedger = traj.records.find((r) => r.id === selectedId);
    const laneRec = inLedger ? null : laneTraj.records.find((r) => r.id === selectedId) ?? null;
    const match = inLedger ?? (laneRec ? findLedgerRecord(laneRec, traj.records) : null);
    if (!match) {
      const first = laneRec ? firstEventId(laneRec) : null;
      if (first !== null && hasOlder && onLoadThrough && pagedFor.current !== selectedId) {
        pagedFor.current = selectedId;
        onLoadThrough(first);
      }
      return;
    }
    if (match.id !== selectedId) { setSelectedId(match.id); return; }
    revealed.current = selectedId;
    following.current = false;
    const turn = traj.turns.find((t) => t.groups.some((g) => g.steps.some((s) => flatten(s.records).some((r) => r.id === selectedId))));
    if (turn && !isTurnOpen(turn)) setTurnOpen((m) => ({ ...m, [turn.id]: true }));
    // The row exists once the opened iteration has rendered.
    let tries = 0;
    const scroll = () => {
      const row = ledgerRef.current?.querySelector(`[data-record-id="${CSS.escape(selectedId)}"]`);
      if (row) row.scrollIntoView({ block: 'nearest' });
      else if (tries++ < 20) requestAnimationFrame(scroll);
    };
    requestAnimationFrame(scroll);
  }, [selectedId, traj]); // eslint-disable-line react-hooks/exhaustive-deps

  const kindCounts = useMemo(() => {
    const m = new Map<TrajKind, number>();
    for (const r of traj.records) m.set(r.kind, (m.get(r.kind) ?? 0) + 1);
    return m;
  }, [traj]);

  const setAllTurns = (open: boolean) => setTurnOpen(Object.fromEntries(traj.turns.map((t) => [t.id, open])));

  const renderRecord = (r: TrajRecord, depth: number): JSX.Element => (
    <div key={r.id} role="listitem">
      <button
        type="button"
        data-record-id={r.id}
        className={`traj-row${r.id === selectedId ? ' is-selected' : ''}${r.status === 'error' ? ' is-error' : ''}`}
        aria-pressed={r.id === selectedId}
        onClick={() => setSelectedId(r.id === selectedId ? null : r.id)}
        style={depth > 0 ? { paddingLeft: 8 + depth * 18 } : undefined}
      >
        <span className="traj-row__idx">#{r.index}</span>
        <span className={`traj-kind traj-kind--${r.kind}${r.kind === 'tool' ? ` traj-tool--${toolFamily(r.toolName)}` : ''}`}>{depth > 0 ? 'SUBCALL' : KIND_TAG[r.kind]}</span>
        <span className="traj-row__text">
          {r.activity && <span className="traj-activity">{r.activity.toUpperCase()}</span>}
          <span className="traj-row__title">{r.title}</span>
          {r.preview && <span className="traj-row__preview">{r.preview}</span>}
        </span>
        <span className="traj-row__status" title={r.cutOff ? `Never returned: ${r.cutOff}` : undefined}>
          {r.cutOff ? 'cut off' : r.status === 'running' ? 'running' : r.status === 'error' ? 'failed' : r.status === 'skipped' ? 'skipped' : ''}
        </span>
        <span className="traj-row__time">{r.startedAt !== null ? new Date(r.startedAt).toLocaleTimeString() : ''}</span>
        <span className={`traj-row__dur${r.durationMs !== null && r.durationMs >= LONG_CALL_MS && (r.kind === 'tool' || r.kind === 'gate') ? ' is-long' : ''}`}>
          {r.durationMs !== null ? formatDuration(r.durationMs) : ''}
        </span>
      </button>
      {r.children.filter(visible).map((c) => renderRecord(c, depth + 1))}
    </div>
  );

  const renderStep = (g: TrajGroup, s: TrajStep): JSX.Element | null => {
    const rows = s.records.filter(visible);
    if (rows.length === 0) return null;
    const key = `${g.id}:${s.index}`;
    const calls = rows.filter((r) => r.kind === 'tool');
    const fold = callsFolded && !searching && calls.length > 1 && !(stepOpen[key] ?? false)
      && !calls.some((c) => c.id === selectedId);
    const callTime = calls.reduce((sum, c) => sum + (c.durationMs ?? 0), 0);
    return (
      <div key={key} className="traj-step" role="list" aria-label={g.kind === 'agent' ? (s.index === 0 ? 'Setup' : `Step ${s.index}`) : 'Forge events'}>
        {g.kind === 'agent' && <div className="traj-step__label">{s.index === 0 ? 'Setup' : `Step ${s.index}`}</div>}
        {rows.filter((r) => !fold || r.kind !== 'tool').map((r) => renderRecord(r, 0))}
        {fold && (
          <div role="listitem">
            <button type="button" className="traj-row traj-row--folded" aria-expanded={false}
              onClick={() => setStepOpen((m) => ({ ...m, [key]: true }))}>
              <span className="traj-row__idx" />
              <span className="traj-kind traj-kind--tool">{calls.length} CALLS</span>
              <span className="traj-row__text"><span className="traj-row__preview">{toolMix(calls)}</span></span>
              <span className="traj-row__status">show</span>
              <span className="traj-row__time" />
              <span className="traj-row__dur">{formatDuration(callTime)}</span>
            </button>
          </div>
        )}
      </div>
    );
  };

  const renderGroup = (g: TrajGroup): JSX.Element | null => {
    const steps = g.steps.map((s) => renderStep(g, s)).filter(Boolean);
    if (steps.length === 0 && (filtering || g.kind === 'forge')) return null;
    return (
      <div key={g.id} className={`traj-group traj-group--${g.kind}`} data-role={g.role ?? undefined}>
        <div className="traj-group__head">
          <span className="traj-group__who">{g.kind === 'forge' ? 'FORGE' : `${(g.role ?? 'agent').toUpperCase()}${g.agentId ? ` · ${g.agentId}` : ''}`}</span>
          <span className="traj-group__usage">{usageLine(g)}</span>
          {g.interrupted && (
            <span className="traj-status traj-status--interrupted" title={interruptTitle(g.interrupted)}>interrupted</span>
          )}
          {g.kind === 'agent' && !g.finished && (g.started
            ? <span className="traj-status traj-status--running">running</span>
            : <span className="traj-status" title="Forge wrote this prompt, but no agent run started from it">no run started</span>)}
        </div>
        {steps}
      </div>
    );
  };

  const turnsShown = traj.turns.map((t) => ({ t, groups: t.groups.map(renderGroup).filter(Boolean) }))
    .filter(({ groups }) => groups.length > 0 || !filtering);
  const shownCount = filtering ? traj.records.filter(visible).length : traj.records.length;

  return (
    <div className="traj">
      <div className="traj-toolbar" role="toolbar" aria-label="Trajectory toolbar">
        <span className="traj-toolbar__grp">
          <span className="traj-toolbar__lbl">Iterations</span>
          <button type="button" className="traj-btn" onClick={() => setAllTurns(true)}>Expand</button>
          <button type="button" className="traj-btn" onClick={() => setAllTurns(false)}>Collapse</button>
        </span>
        <span className="traj-toolbar__grp">
          <span className="traj-toolbar__lbl">Calls</span>
          <button type="button" className="traj-btn" aria-pressed={!callsFolded} onClick={() => { setCallsFolded(false); setStepOpen({}); }}>Show</button>
          <button type="button" className="traj-btn" aria-pressed={callsFolded} onClick={() => { setCallsFolded(true); setStepOpen({}); }}>Fold</button>
        </span>
        <span className="traj-toolbar__grp" role="group" aria-label="Record kinds">
          {KINDS.filter((k) => (kindCounts.get(k.kind) ?? 0) > 0).map((k) => (
            <button key={k.kind} type="button" className={`traj-chip traj-chip--${k.kind}`} aria-pressed={!hidden.has(k.kind)}
              onClick={() => setHidden((h) => { const n = new Set(h); if (n.has(k.kind)) n.delete(k.kind); else n.add(k.kind); return n; })}>
              {k.label} {kindCounts.get(k.kind)}
            </button>
          ))}
        </span>
        <input className="traj-search" type="search" placeholder="Search" aria-label="Search the trajectory"
          value={query} onChange={(e) => setQuery(e.target.value)} />
        {focus && (
          <button type="button" className="traj-btn traj-focus-chip" onClick={() => setFocus(null)}>
            Focused {new Date(focus.from).toLocaleTimeString()}–{new Date(focus.to).toLocaleTimeString()} ✕
          </button>
        )}
        <span className="traj-toolbar__count">{filtering ? `${shownCount} of ${traj.records.length}` : traj.records.length} records</span>
      </div>

      <TrajectoryOverview traj={laneTraj} lanes={lanes} focus={focus} selectedId={selectedId} onFocus={setFocus} onSelect={setSelectedId} />

      <div className={`traj-body${selected ? ' has-inspector' : ''}`}>
        <div className="traj-ledger" ref={ledgerRef} onScroll={onScroll}>
          {hasOlder && onLoadOlder && (
            <div className="traj-older">
              <button type="button" className="traj-btn" disabled={loadingOlder} onClick={onLoadOlder}>
                {loadingOlder ? 'Loading…' : `↑ Load earlier events (${(totalCount ?? 0).toLocaleString()} recorded in all)`}
              </button>
            </div>
          )}
          {turnsShown.length === 0 && <div className="traj-empty">{searching ? 'No records match.' : traj.records.length > 0 ? 'Every record here is of a hidden kind.' : 'No activity yet.'}</div>}
          {turnsShown.map(({ t, groups }) => {
            const open = searching || isTurnOpen(t);
            const n = t.groups.reduce((sum, g) => sum + g.steps.reduce((a, s) => a + flatten(s.records).length, 0), 0);
            return (
              <section key={t.id} className="traj-turn">
                <h2 className="traj-turn__head">
                  <button type="button" aria-expanded={open} onClick={() => setTurnOpen((m) => ({ ...m, [t.id]: !open }))}>
                    <span className="traj-turn__caret" aria-hidden="true">{open ? '▾' : '▸'}</span>
                    <span className="traj-turn__label">{t.label}</span>
                    {t.score !== null && <span className={`traj-turn__score v-${t.verdict ?? ''}`}>{t.score}{t.verdict ? ` · ${t.verdict}` : ''}</span>}
                    <span className="traj-turn__meta">
                      {n} record{n === 1 ? '' : 's'}
                      {t.startedAt !== null && t.endedAt !== null ? ` · ${formatDuration(t.endedAt - t.startedAt)}` : ''}
                      {t.costUsd !== null ? ` · $${t.costUsd.toFixed(2)}` : ''}
                    </span>
                  </button>
                </h2>
                {open && groups}
              </section>
            );
          })}
        </div>
        {selected && <TrajectoryInspector record={selected} workItemId={workItemId} offLedger={offLedger} onClose={() => setSelectedId(null)} />}
      </div>
    </div>
  );
}