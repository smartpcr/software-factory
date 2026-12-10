import { useCallback, useMemo, useState } from 'react';
import { useTaskLive, type TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import { LogAttachmentChip } from '@/views/conversation/TranscriptLine';
import { pairBuildEvents, rowKey, TOOL_CALL_KINDS, TOOL_RESULT_KINDS } from './buildRows';

interface Props {
  /**
   * Work-item id whose build / test stream to render. For workstreams
   * this is the workstream id; for plan-doc work it's the synthetic
   * `plan-doc:{spawn}:{filename}` id (which today rarely produces
   * build events but is supported for symmetry with the other panes).
   */
  workItemId: string | null;
}

/**
 * Phase 49 follow-up — Build tab content for the workstream
 * Conversation pane. Aggregates two streams in one chronological
 * timeline so the operator never has to context-switch to figure out
 * "why did this workstream stall":
 *
 *   1. **Forge gate events** — every <c>task.build-gate.passed</c> /
 *      <c>.failed</c> / <c>.skipped</c> and <c>task.test-gate.*</c>
 *      that <c>CrewStoryArtifactStrategy</c> emits at the
 *      build / quality / test gate trip points before opening a PR.
 *      These are the gates that block PR creation when the engineer's
 *      diff doesn't compile or breaks tests.
 *
 *   2. **Agent-issued build commands** — every tool-call / tool-result
 *      whose payload matches a known build/test command pattern
 *      (cargo build, cargo test, dotnet build, dotnet test, npm test,
 *      go test, pytest, etc.). These let the operator see the
 *      engineer agent's own verification attempts mid-iteration, not
 *      just the post-pass gate result.
 *
 * Both streams use the same status card layout: kind + command tag,
 * exit-code + warning-count badges, a duration pill, and an
 * expandable <pre> block for the error summary on failures.
 *
 * Mirrors <see cref="WorktreePane"/>'s "render-special" pattern: the
 * conversation panes branch when <c>filter === 'build'</c> and render
 * this component inline instead of the regular transcript list.
 */

/** Which cards show their detail body. `all` / `none` come from the
 *  Expand all / Collapse all buttons; `default` opens failures only. A
 *  card the operator toggles by hand keeps that choice until the next
 *  Expand all / Collapse all. */
type OpenMode = 'default' | 'all' | 'none';

const toolbarBtn: React.CSSProperties = {
  font: 'inherit',
  fontSize: 11,
  color: 'var(--sc-text, currentColor)',
  background: 'transparent',
  border: '1px solid var(--sc-hairline, rgba(255, 255, 255, 0.16))',
  borderRadius: 3,
  padding: '2px 8px',
  cursor: 'pointer',
};

export function BuildPane({ workItemId }: Props) {
  const live = useTaskLive(workItemId);
  const transcript = live?.transcript ?? [];

  const rows = useMemo(() => pairBuildEvents(transcript), [transcript]);
  const [openMode, setOpenMode] = useState<OpenMode>('default');
  const [openOverrides, setOpenOverrides] = useState<Record<string, boolean>>({});
  const setAll = useCallback((mode: OpenMode) => {
    setOpenMode(mode);
    setOpenOverrides({});
  }, []);
  const setOne = useCallback((key: string, open: boolean) => {
    setOpenOverrides((prev) => (prev[key] === open ? prev : { ...prev, [key]: open }));
  }, []);

  if (!workItemId) {
    return (
      <div className="tab-placeholder">
        <div className="lbl">▌ BUILD</div>
        <div className="sub">Select a workstream to see its build and test gate runs.</div>
      </div>
    );
  }

  if (rows.length === 0) {
    return (
      <div className="tab-placeholder">
        <div className="lbl">▌ NO BUILD ACTIVITY YET</div>
        <div className="sub">
          Build, quality, and test gate runs appear here once the engineer agent
          starts producing changes. Each row is one gate or one agent-issued
          {' '}<code>cargo build</code> / <code>cargo test</code> /
          {' '}<code>dotnet build</code> / <code>dotnet test</code> /
          {' '}<code>pytest</code> / etc. Forge refuses to open a PR if any
          post-pass gate is red.
        </div>
      </div>
    );
  }

  return (
    <div className="build-pane" style={{ padding: 6, overflow: 'auto' }}>
      <div
        role="toolbar"
        aria-label="Build runs"
        style={{
          display: 'flex',
          alignItems: 'center',
          gap: 6,
          marginBottom: 6,
          fontFamily: 'var(--sc-font-mono, monospace)',
          fontSize: 11,
          color: 'var(--sc-text, currentColor)',
        }}
      >
        <button type="button" style={toolbarBtn} onClick={() => setAll('all')}>Expand all</button>
        <button type="button" style={toolbarBtn} onClick={() => setAll('none')}>Collapse all</button>
        <span style={{ marginLeft: 'auto' }}>{rows.length} run{rows.length === 1 ? '' : 's'} · newest first</span>
      </div>
      {rows.map((row) => {
        const key = rowKey(row);
        return (
          <BuildEventCard
            key={key}
            event={row.event}
            result={row.result ?? null}
            openOverride={openOverrides[key] ?? (openMode === 'all' ? true : openMode === 'none' ? false : null)}
            onOpenChange={(open) => setOne(key, open)}
          />
        );
      })}
    </div>
  );
}

interface EventCardProps {
  event: TaskTranscriptEvent;
  /** For an agent build tool-call, the matching tool-result (by invocationId).
   *  Supplies the exit code + output the call event itself doesn't carry. */
  result?: TaskTranscriptEvent | null;
  /** Whether the detail body is open; null keeps the default (failures open). */
  openOverride?: boolean | null;
  /** Called when the operator opens or closes this card's detail body. */
  onOpenChange?: (open: boolean) => void;
}

/**
 * Render one build/test event as a status card. Layout:
 * <pre>
 *   ┌─────────────────────────────────────────────────────────────────┐
 *   │ [STATUS] kind · stage · command           ⏱ 4.36s · ⚠ 22       │
 *   │ → optional one-line summary                                      │
 *   │ ┌─────────────────────────────────────────────────────────────┐ │
 *   │ │ error summary (only when failed)                            │ │
 *   │ │ ...                                                          │ │
 *   │ └─────────────────────────────────────────────────────────────┘ │
 *   └─────────────────────────────────────────────────────────────────┘
 * </pre>
 *
 * Status is derived from the event kind:
 *   - <c>*-gate.passed</c> / agent tool-result with exit 0  → green
 *   - <c>*-gate.failed</c> / <c>build-failed.aborted</c> / agent
 *     tool-result with non-zero exit → red
 *   - <c>*-gate.skipped</c> / agent tool-call (in-flight)    → gray
 *   - <c>build-failed.detected</c>                            → amber
 *     (per-iter warning, hasn't aborted yet)
 */
function BuildEventCard({ event, result = null, openOverride = null, onOpenChange }: EventCardProps) {
  const p = (event.payload as Record<string, unknown> | null) ?? {};
  const rp = (result?.payload as Record<string, unknown> | null) ?? null;
  const isAgentCall = TOOL_CALL_KINDS.has(event.kind);
  const isAgentResult = TOOL_RESULT_KINDS.has(event.kind);

  // For an agent build call the status + exit code live on the paired RESULT
  // (the call itself hasn't finished when emitted), so classify off the result.
  let classification = classify(event, p);
  if (isAgentCall && rp) {
    const exit = pickExitCode(rp);
    classification = exit == null
      ? { tone: 'gray', statusText: 'done' }
      : exit === 0
        ? { tone: 'green', statusText: 'pass' }
        : { tone: 'red', statusText: 'fail' };
  }

  // Phase 59 — prefer effectiveTestCommand (the narrowed command after
  // impacted-test selection) over the configured testCommand when
  // available. The effective command is what actually ran; the original
  // is the repo-configured fallback. For build/quality gates the
  // existing buildCommand / qualityCommand fields are already the
  // effective ones.
  const effectiveCmd = (p.effectiveTestCommand as string) ?? null;
  const configuredCmd = (p.testCommand as string) ?? null;
  const cmd = effectiveCmd
    ?? (p.buildCommand as string)
    ?? configuredCmd
    ?? (p.qualityCommand as string)
    ?? extractAgentCommand(p);
  const showConfiguredFallback = effectiveCmd && configuredCmd && effectiveCmd !== configuredCmd;
  const stage = (p.stage as string) ?? null;
  const exitCode = pickExitCode(rp ?? p);
  const errorCount = typeof p.errorCount === 'number' ? (p.errorCount as number) : null;
  const warningCount = typeof p.warningCount === 'number' ? (p.warningCount as number) : null;
  const duration = typeof p.durationSec === 'number' ? (p.durationSec as number) : null;
  const errorSummary = (p.errorSummary as string) ?? null;
  const reason = (p.reason as string) ?? null;

  // Agent build OUTPUT — from the paired result (for a tool-call) or this
  // event itself (a standalone tool-result). This is the stdout/stderr the
  // agent's `dotnet build` / `cargo build` / etc. produced; Forge gate events
  // keep using errorSummary. Without this the Build tab showed the command
  // but never what it printed.
  const agentOutput = (isAgentCall || isAgentResult) ? extractAgentOutput(rp ?? p) : null;
  const detailBody = errorSummary ?? agentOutput;

  // Phase 59 — impacted-test metadata from the resolver chain
  const impactedRewritten = p.impactedRewritten === true;
  const wholeSuiteFallback = p.wholeSuiteFallback === true;
  const impactedMode = typeof p.impactedMode === 'string' ? (p.impactedMode as string) : '';
  const impactedProjects = Array.isArray(p.impactedProjects) ? (p.impactedProjects as string[]) : [];
  const allTestProjectCount = typeof p.allTestProjectCount === 'number' ? (p.allTestProjectCount as number) : 0;
  // Why the resolver kept or narrowed the command, e.g. "command has explicit project / --filter override".
  const impactedReason = typeof p.impactedReason === 'string' ? (p.impactedReason as string) : '';
  const isTestGate = event.kind.startsWith('task.test-gate.');

  // Friendly label for the kind. Shortens the full event kind to what
  // operators actually scan for: BUILD, BUILD (quality), TEST, etc.
  const label = labelOf(event, stage);

  // Color tokens — match the swarm-control theme variables so the card
  // looks right in both light and dark themes. Falls back to literal
  // hex codes for any environment that doesn't define the variables.
  const tone = classification.tone;
  const toneStyles: React.CSSProperties = {
    'green': { borderColor: 'var(--sc-green, #34d399)', color: 'var(--sc-green, #34d399)' },
    'red': { borderColor: 'var(--sc-red, #f87171)', color: 'var(--sc-red, #f87171)' },
    'amber': { borderColor: 'var(--sc-amber, #fbbf24)', color: 'var(--sc-amber, #fbbf24)' },
    'gray': { borderColor: 'var(--sc-text-dim, #6b7280)', color: 'var(--sc-text-dim, #6b7280)' },
  }[tone];

  return (
    <div
      className="build-pane__card"
      style={{
        display: 'flex',
        flexDirection: 'column',
        gap: 4,
        padding: '8px 10px',
        marginBottom: 6,
        border: '1px solid var(--sc-hairline, rgba(255, 255, 255, 0.08))',
        borderLeft: `3px solid ${toneStyles?.borderColor ?? 'transparent'}`,
        borderRadius: 3,
        background: 'var(--sc-surface, rgba(255, 255, 255, 0.02))',
        fontFamily: 'var(--sc-font-mono, monospace)',
      }}
    >
      <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
        <span
          className="build-pane__status"
          style={{
            fontSize: 10,
            letterSpacing: '0.18em',
            textTransform: 'uppercase',
            padding: '2px 6px',
            border: `1px solid ${toneStyles?.borderColor ?? 'transparent'}`,
            color: toneStyles?.color,
            borderRadius: 2,
          }}
        >
          {classification.statusText}
        </span>
        <span style={{ fontSize: 11, color: 'var(--sc-text, currentColor)' }}>{label}</span>
        {cmd && (
          <code
            style={{
              fontSize: 11,
              color: 'var(--sc-text-dim, #9ca3af)',
              background: 'var(--sc-surface-2, rgba(255, 255, 255, 0.04))',
              padding: '1px 5px',
              borderRadius: 2,
            }}
            title={cmd}
          >
            {truncate(cmd, 80)}
          </code>
        )}
        <span style={{ flex: 1 }} />
        {duration != null && (
          <span style={{ fontSize: 10, color: 'var(--sc-text-dim, #9ca3af)' }}>
            ⏱ {duration.toFixed(2)}s
          </span>
        )}
        {exitCode != null && exitCode !== 0 && (
          <span
            style={{ fontSize: 10, color: 'var(--sc-red, #f87171)' }}
            title="process exit code"
          >
            exit {exitCode}
          </span>
        )}
        {errorCount != null && errorCount > 0 && (
          <span style={{ fontSize: 10, color: 'var(--sc-red, #f87171)' }}>
            ✗ {errorCount}
          </span>
        )}
        {warningCount != null && warningCount > 0 && (
          <span style={{ fontSize: 10, color: 'var(--sc-amber, #fbbf24)' }}>
            ⚠ {warningCount}
          </span>
        )}
        <span style={{ fontSize: 10, color: 'var(--sc-text-dim, #9ca3af)' }}>
          {new Date(event.at).toLocaleTimeString()}
        </span>
      </div>

      {reason && (
        <div style={{ fontSize: 11, color: 'var(--sc-text-dim, #9ca3af)', paddingLeft: 2 }}>
          {reason}
        </div>
      )}

      {detailBody && (
        <details
          style={{ marginTop: 2 }}
          open={openOverride ?? classification.tone === 'red'}
          onToggle={(e) => {
            const open = e.currentTarget.open;
            if (open !== (openOverride ?? classification.tone === 'red')) onOpenChange?.(open);
          }}
        >
          <summary
            style={{
              cursor: 'pointer',
              fontSize: 10,
              color: 'var(--sc-text-dim, #9ca3af)',
              letterSpacing: '0.06em',
            }}
          >
            {errorSummary ? 'error summary' : 'build output'} ({detailBody.split('\n').length} line{detailBody.split('\n').length === 1 ? '' : 's'})
          </summary>
          <pre
            style={{
              marginTop: 6,
              padding: '6px 8px',
              background: 'var(--sc-surface-2, rgba(0, 0, 0, 0.18))',
              border: '1px solid var(--sc-hairline, rgba(255, 255, 255, 0.06))',
              borderRadius: 2,
              fontSize: 10,
              lineHeight: 1.4,
              maxHeight: 320,
              overflow: 'auto',
              whiteSpace: 'pre-wrap',
              wordBreak: 'break-word',
              color: 'var(--sc-text, currentColor)',
            }}
          >
            {truncate(detailBody, 20000)}
          </pre>
        </details>
      )}

      {/* Phase 59 — impacted-test metadata for test gate events */}
      {isTestGate && impactedMode && (
        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            gap: 8,
            fontSize: 10,
            color: 'var(--sc-text-dim, #9ca3af)',
            paddingLeft: 2,
            marginTop: 2,
          }}
        >
          <span
            style={{
              padding: '1px 5px',
              border: '1px solid var(--sc-hairline, rgba(255, 255, 255, 0.12))',
              borderRadius: 2,
            }}
            title={`Impacted-test provider: ${impactedMode}`}
          >
            mode: {impactedMode}
          </span>
          {impactedRewritten && (
            <span title={`Narrowed to ${impactedProjects.length} of ${allTestProjectCount} test projects`}>
              impacted: {impactedProjects.length} / {allTestProjectCount} projects
            </span>
          )}
          {wholeSuiteFallback && (
            <span title={impactedReason || 'Impacted set ≥ 80% of all test projects — whole-suite fallback'}>
              whole-suite fallback
            </span>
          )}
          {!impactedRewritten && !wholeSuiteFallback && (
            <span>not rewritten</span>
          )}
          {impactedReason && (
            <span data-testid="build-impacted-reason">why: {impactedReason}</span>
          )}
        </div>
      )}

      {/* Phase 59 — configured vs effective command when narrowing changed the command */}
      {showConfiguredFallback && (
        <div
          style={{
            fontSize: 10,
            color: 'var(--sc-text-dim, #9ca3af)',
            paddingLeft: 2,
            marginTop: 2,
          }}
          title={`Configured: ${configuredCmd}`}
        >
          configured: <code style={{ fontSize: 10 }}>{truncate(configuredCmd!, 100)}</code>
        </div>
      )}

      {/* Phase 59 Stage B — full gate log link */}
      <LogAttachmentChip evt={event} />
    </div>
  );
}

/**
 * Phase 49 follow-up — derive (tone, statusText) from the event kind
 * + payload. Tone drives the card color (green / red / amber / gray);
 * statusText is the short label rendered inside the colored pill.
 */
function classify(
  event: TaskTranscriptEvent,
  p: Record<string, unknown>,
): { tone: 'green' | 'red' | 'amber' | 'gray'; statusText: string } {
  switch (event.kind) {
    case 'task.build-gate.passed':
    case 'task.test-gate.passed':
      return { tone: 'green', statusText: 'pass' };
    case 'task.build-gate.failed':
    case 'task.test-gate.failed':
    case 'task.build-failed.aborted':
      return { tone: 'red', statusText: 'fail' };
    case 'task.build-failed.detected':
      return { tone: 'amber', statusText: 'warn' };
    case 'task.build-gate.skipped':
    case 'task.test-gate.skipped':
      return { tone: 'gray', statusText: 'skip' };
    case 'task.tool-call':
    case 'task.toolcall':
      return { tone: 'gray', statusText: 'run' };
    case 'task.tool-result':
    case 'task.toolresult': {
      // Agent-issued build/test result. The tool framework stores the
      // exit code under different keys depending on backend; check a
      // few common places.
      const exit = pickExitCode(p);
      if (exit == null) return { tone: 'gray', statusText: 'done' };
      return exit === 0
        ? { tone: 'green', statusText: 'pass' }
        : { tone: 'red', statusText: 'fail' };
    }
    default:
      return { tone: 'gray', statusText: 'info' };
  }
}

/**
 * Phase 49 follow-up — pull an exit code out of an agent tool-result
 * payload. SDK and CLI backends vary in how they expose the code:
 *   - SDK (claude-code TS): payload.toolPayload.exit_code
 *   - CLI (claude-code Python): payload.text contains "exit 1" lines
 *   - Generic: payload.exitCode (set by some wrapper layers)
 */
function pickExitCode(p: Record<string, unknown>): number | null {
  if (typeof p.exitCode === 'number') return p.exitCode as number;
  const tp = p.toolPayload;
  if (tp && typeof tp === 'object' && !Array.isArray(tp)) {
    const inner = tp as Record<string, unknown>;
    if (typeof inner.exit_code === 'number') return inner.exit_code as number;
    if (typeof inner.exitCode === 'number') return inner.exitCode as number;
  }
  const text = typeof p.text === 'string' ? (p.text as string) : '';
  const m = /exit\s+(\d+)/i.exec(text);
  if (m) return parseInt(m[1], 10);
  return null;
}

/**
 * Phase 49 follow-up — short human label for an event kind. We don't
 * just dump the raw `task.test-gate.passed` string because the
 * operator's eye is mostly scanning for "is this build, test, or
 * quality" — keep the noise low.
 */
function labelOf(event: TaskTranscriptEvent, stage: string | null): string {
  switch (event.kind) {
    case 'task.build-gate.passed':
    case 'task.build-gate.failed':
    case 'task.build-gate.skipped': {
      // Phase 49 follow-up² — per-iter ticks vs post-pass / quality
      // ticks come through the same kind; the `stage` payload field
      // tells them apart. Show the operator which one they're looking
      // at so a green per-iter dot isn't confused with the single
      // post-pass green dot at end-of-loop.
      if (stage === 'per-iter') return 'per-iter build';
      if (stage === 'post-pass') return 'build gate';
      if (stage === 'post-pass-quality') return 'quality gate';
      return 'build gate';
    }
    case 'task.build-failed.detected':
      return stage === 'per-iter' ? 'per-iter build (warning)' : 'per-iter build (warning)';
    case 'task.build-failed.aborted':
      return stage === 'per-iter' ? 'per-iter build (aborted)' : 'per-iter build (aborted)';
    case 'task.test-gate.passed':
    case 'task.test-gate.failed':
    case 'task.test-gate.skipped':
      return 'test gate';
    case 'task.tool-call':
    case 'task.toolcall':
      return 'agent → build';
    case 'task.tool-result':
    case 'task.toolresult':
      return 'agent ← result';
    default:
      return event.kind.replace(/^task\./, '');
  }
}

/**
 * Phase 49 follow-up — pull the command an agent invoked out of its
 * tool-call / tool-result payload. The format varies by backend:
 *   - Some shells stringify the args; we use `text` as the canonical
 *     source.
 *   - SDK style nests it under `toolPayload.command`.
 */
function extractAgentCommand(p: Record<string, unknown>): string | null {
  const text = typeof p.text === 'string' ? (p.text as string) : '';
  if (text) {
    // For tool-call events the text usually IS the command. Take the
    // first line so multi-line stdout from tool-result doesn't dominate.
    const firstLine = text.split('\n')[0].trim();
    if (firstLine) return firstLine;
  }
  const tp = p.toolPayload;
  if (tp && typeof tp === 'object' && !Array.isArray(tp)) {
    const inner = tp as Record<string, unknown>;
    if (typeof inner.command === 'string') return inner.command as string;
    if (typeof inner.cmd === 'string') return inner.cmd as string;
  }
  return null;
}

/**
 * Pull the human-readable OUTPUT (stdout/stderr) out of an agent tool-result
 * payload so the Build tab can show what `dotnet build` / `cargo build` / etc.
 * actually printed. Backends vary: some put it on `text`, others stringify a
 * JSON envelope under `toolPayload` ({ content | output | stdout | stderr }).
 */
function extractAgentOutput(p: Record<string, unknown> | null): string | null {
  if (!p) return null;
  if (typeof p.text === 'string' && p.text.trim()) return p.text;
  const tp = p.toolPayload;
  if (typeof tp === 'string' && tp.trim()) {
    try {
      const parsed = JSON.parse(tp) as Record<string, unknown>;
      const cand = parsed?.content ?? parsed?.output ?? parsed?.stdout ?? parsed?.stderr ?? parsed?.result;
      if (typeof cand === 'string' && cand.trim()) return cand;
    } catch {
      /* not JSON — fall through to the raw string */
    }
    return tp;
  }
  if (tp && typeof tp === 'object' && !Array.isArray(tp)) {
    const o = tp as Record<string, unknown>;
    const cand = o.content ?? o.output ?? o.stdout ?? o.stderr ?? o.result;
    if (typeof cand === 'string' && cand.trim()) return cand;
    return JSON.stringify(tp, null, 2);
  }
  return null;
}

function truncate(s: string, max: number): string {
  if (s.length <= max) return s;
  return s.slice(0, max - 1) + '…';
}
