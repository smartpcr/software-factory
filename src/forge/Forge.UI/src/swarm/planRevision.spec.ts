// -----------------------------------------------------------------------
// <copyright file="planRevision.spec.ts" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

import { describe, expect, it } from 'vitest';
import type { PlanRevisionImpact, PlanRevisionPreview } from '@/api/forgeApi';
import {
  cancelReasonLabel,
  defaultPlanRevisionSelection,
  planRevisionGroups,
  summarizePlanRevision,
  unselectedCount,
} from './planRevision';

const impact = (id: string, kind: PlanRevisionImpact['kind'], defaultSelected: boolean): PlanRevisionImpact => ({
  workstreamId: id, name: id, category: 'impl', status: 'active', planAnchor: `phase-a/${id}`,
  kind, action: kind, defaultSelected, stallReason: null, diff: [{ op: '+', text: '- new step' }],
});

const preview: PlanRevisionPreview = {
  storyId: 'hci:HUB-E2E',
  baseBranch: 'main',
  planPath: 'docs/stories/hci-HUB-E2E/implementation-plan.md',
  planHash: 'abc',
  readAt: '2026-12-08T23:30:00Z',
  impacted: [
    impact('running', 'notify', true),
    impact('shipped', 'amend', false),
    impact('stalled', 'resume', true),
    impact('dropped', 'cancel', true),
  ],
  automatic: [{ workstreamId: null, name: 'Fresh', change: 'New stage: a workstream is added for it.' }],
};

describe('plan revision review', () => {
  it('groups stalled first, then running, finished and removed, and drops empty groups', () => {
    expect(planRevisionGroups(preview).map((g) => [g.kind, g.rows.map((r) => r.workstreamId)])).toEqual([
      ['resume', ['stalled']],
      ['notify', ['running']],
      ['amend', ['shipped']],
      ['cancel', ['dropped']],
    ]);
    expect(planRevisionGroups({ ...preview, impacted: [impact('running', 'notify', true)] }).map((g) => g.kind)).toEqual(['notify']);
    expect(planRevisionGroups(null)).toEqual([]);
  });

  it('ticks the server defaults, leaving finished stages for the operator to pick', () => {
    const selected = defaultPlanRevisionSelection(preview);
    expect([...selected].sort()).toEqual(['dropped', 'running', 'stalled']);
    expect(unselectedCount(preview, selected)).toBe(1);
    expect(unselectedCount(preview, new Set(['running', 'not-listed']))).toBe(3);
  });

  it('summarizes what applying did', () => {
    expect(summarizePlanRevision({
      notified: ['running', 'stalled'], resumed: ['stalled'], amendWorkstreams: ['shipped-amend-1'], cancelled: ['dropped'], markedReviewed: [],
    })).toBe('Plan revision applied: 2 given the revised brief, 1 resumed, 1 amend workstream added, 1 cancelled.');
    expect(summarizePlanRevision({ notified: [], resumed: [], amendWorkstreams: [], cancelled: [], markedReviewed: [] }))
      .toBe('Plan revision applied: new and not-started stages follow the plan.');
  });

  it('labels a cancel reason for the badge', () => {
    expect(cancelReasonLabel('Its stage is no longer in implementation-plan.md (as read from main on 2026-12-08 23:30 UTC).')).toBe('stage removed');
    expect(cancelReasonLabel('Cancelled by the operator.')).toBe('reason');
  });
});
