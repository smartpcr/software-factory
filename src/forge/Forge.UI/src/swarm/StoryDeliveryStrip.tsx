// -----------------------------------------------------------------------
// <copyright file="StoryDeliveryStrip.tsx" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

import { useCallback, useEffect, useState, type MouseEvent as ReactMouseEvent } from 'react';
import { useNavigate } from 'react-router-dom';
import {
  forgeApi,
  spawnHasDecomposition,
  type StorySpawn,
  type StorySpawnDetail,
  type StorySpawnWorkstreamSummary,
} from '@/api/forgeApi';
import { agentInfo } from '@/agentAvatar';
import { ScFloatingTooltip, type ScTip } from './ScFloatingTooltip';
import { peekFinished, readThroughFinished } from './finishedSpawnCache';
import { layoutStrip, STRIP_GEOMETRY } from './deliveryStripLayout';

interface Props {
  detail: StorySpawnDetail;
}

/* ─── Plan-doc lifecycle polling ───────────────────────────────────────
 * The four MD plan-docs (architecture, tech-spec, implementation-plan,
 * e2e-scenarios) live in their own gen↔eval loops under
 * `plan-doc:{spawn.Id}:{key}.md`. Stats are surfaced through
 * `getStoryArtifactIterations`. The 5th plan-stage task — `decomposition`
 * (workstreams.yaml) — has no per-iteration loop; its status is
 * synthesised from spawn fields and so does not poll.
 *
 * 15 s cadence is intentionally slower than the master panel's 6 s
 * because this strip is rendered on the story-index list (N rows × M
 * polls = chatty). Operators get a snappier view by drilling into the
 * spawn detail.
 */
const PLAN_DOC_KEYS = [
  'architecture',
  'tech-spec',
  'implementation-plan',
  'e2e-scenarios',
] as const;
type PlanDocKey = (typeof PLAN_DOC_KEYS)[number];

interface DocAgent {
  agentId: string;
  name: string;
  model: string | null;
}

interface DocStats {
  status: 'live' | 'iterating' | 'stalled' | 'awaiting-pr-review' | 'completed' | 'pending';
  iter: number;
  score: number | null;
  verdict: string;
  unansweredQuestions: number;
  generator: DocAgent | null;
  evaluator: DocAgent | null;
}

type DocIterations = Awaited<ReturnType<typeof forgeApi.getStoryArtifactIterations>>;

function docStatsOf(r: DocIterations): DocStats {
  const last = r.iterations[r.iterations.length - 1];
  return {
    status: r.status,
    iter: r.iterations.length,
    score: last?.score ?? null,
    verdict: last?.verdict ?? '',
    unansweredQuestions: r.unansweredQuestions ?? 0,
    generator: r.generator,
    evaluator: r.evaluator,
  };
}

/** Cache part name of one plan doc's stats in {@link readThroughFinished}. */
const docStatsPart = (k: PlanDocKey) => `doc-stats:${k}`;

/**
 * The plan docs' stats, read every 15 s. A finished story's come from the
 * finished-story cache (its docs no longer change), so its strip draws at once
 * and costs no request.
 */
function useDocStats(spawn: Pick<StorySpawn, 'storyId' | 'phase' | 'updatedAt'>): Record<PlanDocKey, DocStats | null> {
  const { storyId, phase, updatedAt } = spawn;
  const [stats, setStats] = useState<Record<PlanDocKey, DocStats | null>>(() => ({
    'architecture': peekFinished<DocStats>(spawn, docStatsPart('architecture')) ?? null,
    'tech-spec': peekFinished<DocStats>(spawn, docStatsPart('tech-spec')) ?? null,
    'implementation-plan': peekFinished<DocStats>(spawn, docStatsPart('implementation-plan')) ?? null,
    'e2e-scenarios': peekFinished<DocStats>(spawn, docStatsPart('e2e-scenarios')) ?? null,
  }));
  useEffect(() => {
    let cancelled = false;
    const stamp = { storyId, phase, updatedAt };
    async function load() {
      // allSettled so one slow / failing doc endpoint doesn't blank the
      // entire strip — fall back to the previous value per-key on reject.
      // Only the stats are cached, not the iteration lists they come from.
      const results = await Promise.allSettled(
        PLAN_DOC_KEYS.map((k) => readThroughFinished(stamp, docStatsPart(k),
          async () => docStatsOf(await forgeApi.getStoryArtifactIterations(storyId, k)))),
      );
      if (cancelled) return;
      setStats((prev) => {
        let changed = false;
        const next = { ...prev };
        results.forEach((r, i) => {
          if (r.status !== 'fulfilled' || prev[PLAN_DOC_KEYS[i]] === r.value) return;
          next[PLAN_DOC_KEYS[i]] = r.value;
          changed = true;
        });
        return changed ? next : prev;
      });
    }
    void load();
    const id = setInterval(() => { void load(); }, 15_000);
    return () => { cancelled = true; clearInterval(id); };
  }, [storyId, phase, updatedAt]);
  return stats;
}

/* ─── Rectangle descriptor ──────────────────────────────────────────── */

type Stage = 1 | 2 | 3;
type RectStatus =
  | 'pending'
  | 'live'
  | 'iterating'
  | 'active'
  | 'review'
  | 'awaiting-pr-review'
  | 'merging'
  | 'complete'
  | 'completed'
  | 'blocked'
  | 'stalled'
  | 'failed'
  | 'paused'
  | 'historic'
  | 'cancelled';

interface Rect {
  key: string;
  stage: Stage;
  status: RectStatus;
  /** First line of the tooltip — the task's display name. */
  title: string;
  /** Optional second line — phase/anchor or sub-label. */
  subtitle?: string;
  /** Git branch this task lives on (null when the branch isn't created). */
  branch: string | null;
  /** Worktree leaf folder under `{cloneRoot}/.worktree/` (null when no worktree). */
  worktreeFolder: string | null;
  /** Latest generator pair member (id · name · model). Null when not yet claimed. */
  generator: { id: string; name: string; model: string | null } | null;
  /** Latest evaluator pair member. Null when not yet claimed. */
  evaluator: { id: string; name: string; model: string | null } | null;
  /** Free-form extra tooltip lines (iter / score / stallReason / …). */
  extras?: string[];
  /** Unanswered operator questions; > 0 draws the "?" dot on the chip. */
  openQuestions?: number;
}

/* ─── Plan-anchored worktree slug for plan-docs ──────────────────────
 * Mirrors `RealStoryGitOps.WorktreePath` + `SanitizeBranchSlug` so the
 * client can derive the folder name for branches that the spawn contract
 * doesn't already expose a `worktreeFolder` for. Returns null when the
 * branch is null/empty (orchestrator hasn't created it yet).
 */
function legacyWorktreeFolder(branch: string | null | undefined): string | null {
  if (!branch) return null;
  let buf = '';
  for (const ch of branch) {
    const isWord = /[a-zA-Z0-9\-_.]/.test(ch);
    buf += isWord ? ch : '-';
  }
  const trimmed = buf.replace(/^-+|-+$/g, '');
  if (trimmed.length === 0) return null;
  return `spawn-${trimmed}`;
}

/* ─── Build rectangles per stage ───────────────────────────────────── */

const DOC_LABELS: Record<string, string> = {
  'architecture':         'architecture.md',
  'tech-spec':            'tech-spec.md',
  'implementation-plan':  'implementation-plan.md',
  'e2e-scenarios':        'e2e-scenarios.md',
  'decomposition':        'workstreams.yaml',
};

function docRectFromStats(
  key: string,
  stats: DocStats | null,
  planBranch: string | null,
): Rect {
  const status: RectStatus = stats?.status ?? 'pending';
  const extras: string[] = [];
  if (stats && stats.iter > 0) extras.push(`iter: ${stats.iter}`);
  if (stats?.score != null) extras.push(`score: ${stats.score}`);
  if (stats?.verdict) extras.push(`verdict: ${stats.verdict}`);
  if (stats && stats.unansweredQuestions > 0) extras.push(`open Qs: ${stats.unansweredQuestions}`);
  return {
    openQuestions: stats?.unansweredQuestions ?? 0,
    key: `plan:${key}`,
    stage: 1,
    status,
    title: DOC_LABELS[key] ?? key,
    subtitle: 'Architect crew · design & plan',
    branch: planBranch,
    worktreeFolder: legacyWorktreeFolder(planBranch),
    generator: stats?.generator
      ? { id: stats.generator.agentId, name: stats.generator.name, model: stats.generator.model }
      : null,
    evaluator: stats?.evaluator
      ? { id: stats.evaluator.agentId, name: stats.evaluator.name, model: stats.evaluator.model }
      : null,
    extras,
  };
}

function decompositionRect(spawn: StorySpawn): Rect {
  // Decomposition doesn't run a gen↔eval loop the way the four MD docs do.
  // Its status is synthesised:
  //   - pending  → no decomposition JSON yet
  //   - review   → JSON present but the operator hasn't approved it
  //   - complete → operator approved → workstreams reconciled
  const hasJson = spawnHasDecomposition(spawn);
  const approved = spawn.decompositionApproved;
  const status: RectStatus = approved ? 'complete' : hasJson ? 'review' : 'pending';
  return {
    key: 'plan:decomposition',
    stage: 1,
    status,
    title: DOC_LABELS['decomposition'],
    subtitle: 'Architect crew · workstream breakdown',
    branch: spawn.planBranch,
    worktreeFolder: legacyWorktreeFolder(spawn.planBranch),
    generator: null,
    evaluator: null,
    extras: hasJson ? (approved ? ['approved'] : ['awaiting operator approval']) : ['no decomposition yet'],
  };
}

/** Agent name from the local roster; model from the server, never guessed. */
function pairMember(id: string | null | undefined, model: string | null | undefined): Rect['generator'] {
  if (!id) return null;
  return { id, name: agentInfo(id)?.name ?? id, model: model ?? null };
}

function workstreamRect(w: StorySpawnWorkstreamSummary): Rect {
  // The assigned pair shows before its first iteration; the server's models
  // belong to the latest deliverable's pair, so drop them for a new pair.
  const genId = w.currentGenAgentId ?? w.latestGenAgentId;
  const evalId = w.currentEvalAgentId ?? w.latestEvalAgentId;
  const gen = pairMember(genId, genId === w.latestGenAgentId ? w.latestGenModel : null);
  const evl = pairMember(evalId, evalId === w.latestEvalAgentId ? w.latestEvalModel : null);
  const extras: string[] = [];
  if (typeof w.iter === 'number' && w.iter > 0) extras.push(`iter: ${w.iter}`);
  if (typeof w.latestScore === 'number') extras.push(`score: ${w.latestScore}`);
  if (w.latestVerdict) extras.push(`verdict: ${w.latestVerdict}`);
  if (w.unansweredQuestionCount && w.unansweredQuestionCount > 0) {
    extras.push(`open Qs: ${w.unansweredQuestionCount}`);
  }
  if (w.status === 'stalled' && w.stallReason) extras.push(`reason: ${w.stallReason}`);
  if (w.waitingOn && w.waitingOn.length > 0) {
    extras.push(`waiting for: ${w.waitingOn.map((d) => `${d.name} (${d.status})`).join(', ')}`);
  }
  return {
    // Same rule as the story row's "open questions" count: cancelled and
    // historic workstreams will never act on an answer.
    openQuestions: w.status === 'cancelled' || w.status === 'historic' ? 0 : w.unansweredQuestionCount ?? 0,
    key: `impl:${w.id}`,
    stage: 2,
    status: (w.status as RectStatus) ?? 'pending',
    title: w.name || w.id,
    subtitle: w.planAnchor ?? w.phaseAnchor ?? undefined,
    branch: w.branch ?? null,
    worktreeFolder: w.worktreeFolder ?? legacyWorktreeFolder(w.branch),
    generator: gen,
    evaluator: evl,
    extras,
  };
}

/* ─── Tooltip builder ──────────────────────────────────────────────── */

function buildTooltip(r: Rect): string[] {
  // Rendered by ScFloatingTooltip (themed, portalled); the first line is the heading.
  const lines: string[] = [];
  lines.push(r.title);
  if (r.subtitle) lines.push(r.subtitle);
  lines.push(`status: ${r.status}`);
  if (r.branch) lines.push(`branch: ${r.branch}`);
  if (r.worktreeFolder) lines.push(`worktree: ${r.worktreeFolder}`);
  if (r.generator) {
    lines.push(`gen: ${r.generator.id} · ${r.generator.name} (${r.generator.model ?? 'unknown'})`);
  }
  if (r.evaluator) {
    lines.push(`eval: ${r.evaluator.id} · ${r.evaluator.name} (${r.evaluator.model ?? 'unknown'})`);
  }
  if (r.extras && r.extras.length > 0) {
    for (const x of r.extras) lines.push(x);
  }
  return lines;
}

/* ─── Component ────────────────────────────────────────────────────── */

/**
 * Layout (columns, rows, direct-dependency lines routed around the
 * squares) lives in `deliveryStripLayout.ts`.
 *
 * docs/forge/e2e.md Phase 58 — the pre-Phase-58 "batched QA + per-ws
 * step-defs" Stage-3 column was removed; real qa-e2e tasks now exist as
 * `Category='qa-e2e'` workstream rows in `detail.workstreams` and flow
 * through `workstreamRect` like any other workstream, gated on real PR
 * existence rather than synthesised from spawn.phase.
 */

/**
 * Build the dependency map keyed on rect keys. The contract:
 *
 * - Plan-doc rects (`plan:{key}`) are roots — they kick off in parallel
 *   as soon as the spawn lands. No deps.
 * - The decomposition rect depends on every plan-doc — the architect
 *   crew writes `workstreams.yaml` only after the four MD docs reach
 *   pass-verdict and the plan PR merges. (`ProducePlanArtifactsAsync`
 *   in CrewStoryArtifactStrategy.cs.)
 * - Each workstream (impl or qa-e2e) carries its server-resolved
 *   `deps[]` (impl PR ids it must wait on). When a workstream has NO
 *   deps it still depends on the decomposition implicitly — it can't
 *   claim until the plan-derived workstream rows exist. qa-e2e rows
 *   carry their impl sibling's id in `deps[]` (set by
 *   `PersistDecompositionAsync` via the `/e2e` planAnchor suffix), so
 *   they naturally render to the right of their impl sibling here.
 *
 * docs/forge/e2e.md Phase 58 — the legacy `release:qa-pr` +
 * `release:steps:{ws.Id}` synthesised stubs were removed once
 * trailing per-stage qa-e2e workstreams replaced the batched QA pass.
 */
function buildDeps(
  detail: StorySpawnDetail,
): Map<string, string[]> {
  const deps = new Map<string, string[]>();
  for (const k of PLAN_DOC_KEYS) deps.set(`plan:${k}`, []);
  deps.set('plan:decomposition', PLAN_DOC_KEYS.map((k) => `plan:${k}`));

  const wsIds = new Set(detail.workstreams.map((w) => w.id));
  for (const w of detail.workstreams) {
    const wsDeps = (w.deps ?? [])
      .filter((id) => wsIds.has(id))
      .map((id) => `impl:${id}`);
    if (wsDeps.length === 0) wsDeps.push('plan:decomposition');
    deps.set(`impl:${w.id}`, wsDeps);
  }

  return deps;
}

/**
 * Map a rect key to the (mode, selection-kind, selection-id) tuple that
 * SwarmStoryView consumes via URL search params. Centralised so the rect
 * click handler stays declarative.
 *
 * - `plan:{docKey}` → design mode, doc:doc:{docKey} (the master panel
 *   keys doc cards with the `doc:` prefix; the strip's rect keys use
 *   `plan:` so we re-prefix here).
 * - `impl:{wsId}` → impl mode, phase:{wsId} (matches PhaseCard's
 *   selection contract). Applies to both impl and qa-e2e workstream
 *   rows — qa-e2e cards live inside the same phase board, stacked
 *   beneath their impl sibling per docs/forge/e2e.md Stage 8.1.
 */
function rectTarget(rect: Rect): { mode: 'design' | 'impl' | 'release'; selKind: string; selId: string } | null {
  if (rect.key.startsWith('plan:')) {
    const docKey = rect.key.slice('plan:'.length);
    return { mode: 'design', selKind: 'doc', selId: `doc:${docKey}` };
  }
  if (rect.key.startsWith('impl:')) {
    return { mode: 'impl', selKind: 'phase', selId: rect.key.slice('impl:'.length) };
  }
  return null;
}

export function StoryDeliveryStrip({ detail }: Props) {
  const docStats = useDocStats(detail.spawn);
  const navigate = useNavigate();
  const [tip, setTip] = useState<ScTip | null>(null);
  // The task under the pointer or focus: its own lines are drawn bright and
  // the rest dimmed, so its dependencies can be read one task at a time.
  const [hot, setHot] = useState<string | null>(null);
  const hideTip = useCallback(() => { setTip(null); setHot(null); }, []);

  // Stage 1 — 4 design MD docs + 1 decomposition.
  const stage1: Rect[] = [
    ...PLAN_DOC_KEYS.map((k) => docRectFromStats(k, docStats[k], detail.spawn.planBranch)),
    decompositionRect(detail.spawn),
  ];
  // Stage 2 — one rect per workstream (impl + qa-e2e). qa-e2e rows
  // carry `Category='qa-e2e'` and their impl sibling's id in `deps[]`,
  // so `buildDeps` naturally places them to the right of their impl
  // sibling. docs/forge/e2e.md Phase 58 — the pre-58 synthesised QA
  // feature-file PR + per-workstream step-defs Stage-3 column was
  // removed; trailing qa-e2e workstreams replaced that batched flow.
  const stage2: Rect[] = detail.workstreams.map(workstreamRect);

  const allRects = [...stage1, ...stage2];
  if (allRects.length === 0) return null;

  const deps = buildDeps(detail);
  const layout = layoutStrip(allRects.map((r) => r.key), deps);
  const widthPx = layout.width;
  const heightPx = layout.height;
  const titleOf = new Map(allRects.map((r) => [r.key, r.title] as const));
  const stageOf = new Map(allRects.map((r) => [r.key, r.stage] as const));

  function pos(key: string): { x: number; y: number } {
    const g = STRIP_GEOMETRY;
    return {
      x: g.pad + (layout.column.get(key) ?? 0) * (g.cell + g.colGap),
      y: g.pad + (layout.lane.get(key) ?? 0) * (g.cell + g.rowGap),
    };
  }

  /** "waits on" line: the direct dependencies, the ones the lines show. */
  function waitsOn(key: string): string | null {
    const names = (layout.direct.get(key) ?? []).map((k) => titleOf.get(k) ?? k);
    if (names.length === 0) return null;
    const shown = names.slice(0, 3).join(', ');
    return `waits on: ${shown}${names.length > 3 ? ` (+${names.length - 3} more)` : ''}`;
  }

  function handleRectClick(r: Rect, e: ReactMouseEvent) {
    // The strip lives inside SwarmStoryRow which has its own onClick that
    // navigates without query params. Stop propagation so the more
    // specific rect click wins.
    e.stopPropagation();
    const t = rectTarget(r);
    if (!t) return;
    const params = new URLSearchParams();
    params.set('mode', t.mode);
    params.set('sel', t.selKind);
    params.set('selId', t.selId);
    // Open the master panel by default — operator just chose a specific
    // task and almost certainly wants to see its card. Mirrors the
    // existing "auto-open on selection" behaviour inside SwarmStoryView.
    params.set('master', 'open');
    navigate(`/workstreams/${encodeURIComponent(detail.spawn.storyId)}?${params.toString()}`);
  }

  // The strip's width grows with the DAG depth (80 workstreams is ~2,400px),
  // so it sits in a horizontal scroller that shows a scrollbar only when the
  // strip is wider than the row. A click whose target is the scroller itself
  // is a scrollbar drag, not a click on the row, so it must not bubble to
  // SwarmStoryRow's navigate-on-click.
  return (
    <div
      className="ws-strip-scroll"
      onClick={(e) => { if (e.target === e.currentTarget) e.stopPropagation(); }}
    >
      <div
        className="ws-strip"
        role="group"
        aria-label="Story delivery progress tree"
        style={{ width: widthPx, height: heightPx }}
      >
        <svg
          className="ws-strip-edges"
          width={widthPx}
          height={heightPx}
          aria-hidden="true"
        >
          {layout.edges.map((e) => {
            const lit = hot !== null && (e.from === hot || e.to === hot);
            const tone = lit ? ' hot' : hot !== null ? ' dim' : '';
            return (
              <path
                key={`${e.from}→${e.to}`}
                className={`ws-edge stage-${stageOf.get(e.to) ?? 2}${e.long ? ' long' : ''}${tone}`}
                d={e.d}
              />
            );
          })}
        </svg>
        {allRects.map((r) => {
          const p = pos(r.key);
          const waits = waitsOn(r.key);
          const lines = waits ? [...buildTooltip(r), waits] : buildTooltip(r);
          const showTip = (el: HTMLElement) => {
            setTip({ lines, anchor: el.getBoundingClientRect() });
            setHot(r.key);
          };
          return (
            <span
              key={r.key}
              className={`ws-chip stage-${r.stage} ${r.status}`}
              style={{ left: p.x, top: p.y, cursor: 'pointer' }}
              aria-label={lines.join(', ')}
              role="button"
              tabIndex={0}
              onMouseEnter={(e) => showTip(e.currentTarget)}
              onMouseLeave={hideTip}
              onFocus={(e) => showTip(e.currentTarget)}
              onBlur={hideTip}
              onClick={(e) => handleRectClick(r, e)}
              onKeyDown={(e) => {
                if (e.key === 'Enter' || e.key === ' ') {
                  e.preventDefault();
                  handleRectClick(r, e as unknown as ReactMouseEvent);
                }
              }}
            >
              {(r.openQuestions ?? 0) > 0 && (
                <span className="ws-chip-q" data-testid="ws-chip-open-questions" aria-label={`${r.openQuestions} unanswered questions`}>?</span>
              )}
            </span>
          );
        })}
      </div>
      <ScFloatingTooltip tip={tip} onDismiss={hideTip} />
    </div>
  );
}
