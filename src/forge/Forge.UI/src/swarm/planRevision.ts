// -----------------------------------------------------------------------
// <copyright file="planRevision.ts" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

// Phase 114 — pure helpers for the plan-revision review dialog, the phase
// card's cancel-reason badge and the detail view banner.

import type { PlanRevisionApplyResult, PlanRevisionImpact, PlanRevisionPreview } from '@/api/forgeApi';

export const PLAN_REVISION_GROUPS: { kind: PlanRevisionImpact['kind']; title: string }[] = [
  { kind: 'resume', title: 'Stalled — give the revised brief and resume' },
  { kind: 'notify', title: 'Running — give the revised brief and a notice' },
  { kind: 'amend', title: 'Finished — keep as shipped, add an amend workstream' },
  { kind: 'cancel', title: 'Stage removed — cancel the started work' },
];

/** The preview's impacted workstreams in display groups, empty groups dropped. */
export function planRevisionGroups(preview: PlanRevisionPreview | null) {
  return PLAN_REVISION_GROUPS
    .map((g) => ({ ...g, rows: (preview?.impacted ?? []).filter((i) => i.kind === g.kind) }))
    .filter((g) => g.rows.length > 0);
}

/** The ids ticked when the list loads: the server's defaults (finished stages are not). */
export function defaultPlanRevisionSelection(preview: PlanRevisionPreview): Set<string> {
  return new Set(preview.impacted.filter((i) => i.defaultSelected).map((i) => i.workstreamId));
}

/** How many listed workstreams are not ticked. */
export function unselectedCount(preview: PlanRevisionPreview | null, selected: ReadonlySet<string>): number {
  const impacted = preview?.impacted ?? [];
  return impacted.filter((i) => !selected.has(i.workstreamId)).length;
}

/** One-line summary of what applying did, for the toast. */
export function summarizePlanRevision(
  r: Pick<PlanRevisionApplyResult, 'notified' | 'resumed' | 'amendWorkstreams' | 'cancelled' | 'markedReviewed'>,
): string {
  const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;
  const parts = [
    r.notified.length > 0 && `${r.notified.length} given the revised brief`,
    r.resumed.length > 0 && `${r.resumed.length} resumed`,
    r.amendWorkstreams.length > 0 && `${plural(r.amendWorkstreams.length, 'amend workstream', 'amend workstreams')} added`,
    r.cancelled.length > 0 && `${r.cancelled.length} cancelled`,
    r.markedReviewed.length > 0 && `${r.markedReviewed.length} marked reviewed`,
  ].filter(Boolean);
  return parts.length > 0
    ? `Plan revision applied: ${parts.join(', ')}.`
    : 'Plan revision applied: new and not-started stages follow the plan.';
}

/** Short badge label for a cancel reason; the full reason is shown beside it. */
export function cancelReasonLabel(reason: string): string {
  return /no longer in implementation-plan/i.test(reason) ? 'stage removed' : 'reason';
}
