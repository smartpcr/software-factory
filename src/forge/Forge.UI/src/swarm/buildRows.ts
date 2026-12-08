import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import { isBuildEvent } from '@/views/conversation/filters';

export const TOOL_CALL_KINDS = new Set(['task.tool-call', 'task.toolcall']);
export const TOOL_RESULT_KINDS = new Set(['task.tool-result', 'task.toolresult']);

/** One build row: a Forge gate event, OR an agent build tool-call paired with
 *  its matching tool-result (by invocationId) so the command and its output
 *  render together. */
export interface BuildRow {
  event: TaskTranscriptEvent;
  result?: TaskTranscriptEvent | null;
}

/**
 * Pair agent build tool-calls with their tool-results (matched on
 * invocationId) so the Build tab shows each command's OUTPUT inline. The
 * result is looked up from ALL tool-results in the transcript — not just
 * build-matched ones — because a `dotnet build` result whose stdout is
 * "Build succeeded" doesn't itself match the build-command regex and would
 * otherwise be dropped by isBuildEvent, leaving the command with no output.
 *
 * Rows come back newest first: the latest gate run is what the operator
 * opens the tab to see.
 */
export function pairBuildEvents(transcript: TaskTranscriptEvent[]): BuildRow[] {
  const resultByInv = new Map<string, TaskTranscriptEvent>();
  for (const e of transcript) {
    if (!TOOL_RESULT_KINDS.has(e.kind)) continue;
    const inv = (e.payload as Record<string, unknown> | null)?.invocationId;
    if (typeof inv === 'string') resultByInv.set(inv, e);
  }

  const foldedInv = new Set<string>();
  const rows: BuildRow[] = [];
  for (const e of transcript) {
    if (!isBuildEvent(e)) continue;
    if (TOOL_CALL_KINDS.has(e.kind)) {
      const inv = (e.payload as Record<string, unknown> | null)?.invocationId;
      const result = typeof inv === 'string' ? resultByInv.get(inv) ?? null : null;
      if (typeof inv === 'string' && result) foldedInv.add(inv);
      rows.push({ event: e, result });
    } else if (TOOL_RESULT_KINDS.has(e.kind)) {
      const inv = (e.payload as Record<string, unknown> | null)?.invocationId;
      // Skip a result already folded into its call card above.
      if (typeof inv === 'string' && foldedInv.has(inv)) continue;
      rows.push({ event: e });
    } else {
      rows.push({ event: e }); // Forge gate event
    }
  }

  return rows.sort((a, b) => {
    const byTime = Date.parse(b.event.at) - Date.parse(a.event.at);
    return byTime !== 0 && !Number.isNaN(byTime) ? byTime : b.event.id - a.event.id;
  });
}

/** Stable React key and expand/collapse key for a row. */
export function rowKey(row: BuildRow): string {
  return `${row.event.id}-${row.event.kind}`;
}
