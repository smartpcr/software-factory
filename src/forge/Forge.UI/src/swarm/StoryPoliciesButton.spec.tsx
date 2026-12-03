// -----------------------------------------------------------------------
// <copyright file="StoryPoliciesButton.spec.tsx" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

import { describe, expect, it } from 'vitest';
import type { CatalogRule, RuleCatalog, RulePolicy } from '@/api/forgeApi';
import { storyPolicyRows, storyPolicyStatus, storyRuleAction, storyRuleRows, storyRuleStatus, storyRuleSummary } from './StoryPoliciesButton';

const policy = (id: string, name: string, extra: Partial<RulePolicy> = {}): RulePolicy => ({
  id, name, description: '', ruleIds: ['r1', 'r2'], tagIds: [], enabled: true,
  createdAt: '2026-12-01T00:00:00Z', createdBy: null, updatedAt: '2026-12-01T00:00:00Z', ...extra,
});

const catalog: RuleCatalog = {
  productId: 'harness',
  policies: [policy('gate', 'Full harness gate'), policy('go', 'Go test workflow'), policy('old', 'Old', { enabled: false })],
  rules: [],
  tags: [],
  ruleUsage: {},
  policyUsage: {},
  policyScopes: {
    gate: [{ kind: 'story', scopeId: 'spawn-m3', label: 'story harness:DSH-M3' }],
    go: [
      { kind: 'product', scopeId: 'harness', label: 'the whole product' },
      { kind: 'story', scopeId: 'spawn-m4', label: 'story harness:DSH-M4' },
    ],
  },
  ruleStoryChoices: {},
};

const rule = (id: string, title: string, enabled = true): CatalogRule => ({
  id, title, text: `${title} text`, enabled, tagIds: [],
  createdAt: '2026-12-01T00:00:00Z', createdBy: null, updatedAt: '2026-12-01T00:00:00Z',
});

describe('StoryPoliciesButton', () => {
  it('ticks only the policies applied to this story, and lists them first', () => {
    const rows = storyPolicyRows(catalog, 'spawn-m4', null);
    expect(rows.map((r) => [r.id, r.onStory, r.onProduct])).toEqual([
      ['go', true, true],
      ['gate', false, false],
      ['old', false, false],
    ]);
    expect(rows[0].ruleCount).toBe(2);
    expect(rows[0].reached).toBeNull();
  });

  it('says how each policy reaches the story', () => {
    const reach = { workstreams: 122, policies: { gate: 40, go: 122 }, rules: {} };
    const rows = storyPolicyRows(catalog, 'spawn-m4', reach);
    const status = Object.fromEntries(rows.map((r) => [r.id, storyPolicyStatus(r, reach.workstreams)]));
    expect(status.go).toBe('applied to this story · applied to the whole product · in the prompt of 122 of 122 workstreams');
    expect(status.gate).toBe('in the prompt of 40 of 122 workstreams');
    expect(status.old).toBe('turned off, so it reaches nothing');
    expect(storyPolicyStatus(rows[1], 0)).toBe('no workstreams yet');
  });

  it('lists a policy\'s rules with their story choice: picked, left out, or from an applied policy', () => {
    const withRules: RuleCatalog = {
      ...catalog,
      rules: [rule('r1', 'Run lanes detached'), rule('r2', 'Read lanes back'), rule('r3', 'Old rule', false)],
      policies: [policy('gate', 'Full harness gate', { ruleIds: ['r1', 'r2', 'r3', 'gone'] }), policy('go', 'Go test workflow', { ruleIds: ['r2'] })],
      // gate is applied to DSH-M3, go to the whole product; r1 is picked for DSH-M4, r2 left out of it.
      ruleStoryChoices: { r1: [{ spawnId: 'spawn-m4', on: true }], r2: [{ spawnId: 'spawn-m4', on: false }, { spawnId: 'spawn-m3', on: true }] },
    };
    const reach = { workstreams: 10, policies: {}, rules: { r1: 10, r2: 3 } };
    const gate = withRules.policies[0];

    const m4 = storyRuleRows(withRules, gate, 'spawn-m4', reach);
    expect(m4.map((r) => [r.id, r.choice, r.fromPolicy, r.on])).toEqual([
      ['r1', 'on', false, true],
      ['r2', 'off', true, false],
      ['r3', null, false, false],
    ]);
    expect(m4.map((r) => storyRuleStatus(r, reach.workstreams))).toEqual([
      'picked for this story · in the prompt of 10 of 10 workstreams',
      'left out of this story (an applied policy has it) · in the prompt of 3 of 10 workstreams',
      'turned off on the Policies page',
    ]);

    const m3 = storyRuleRows(withRules, gate, 'spawn-m3', null);
    expect(m3.map((r) => [r.id, r.choice, r.fromPolicy, r.on])).toEqual([
      ['r1', null, true, true],
      ['r2', 'on', true, true],
      ['r3', null, true, false],
    ]);
    expect(storyRuleStatus(m3[0], null)).toBe('from an applied policy');
  });

  it('sums up the story-wide picks on the rule list toggle', () => {
    expect(storyRuleSummary(4, 0, 0)).toBe('4 rules: pick for the whole story');
    expect(storyRuleSummary(1, 1, 0)).toBe('1 rule: pick for the whole story · 1 picked');
    expect(storyRuleSummary(4, 1, 2)).toBe('4 rules: pick for the whole story · 1 picked, 2 left out');
  });

  it('drops the story choice when the box goes back to what the policies give', () => {
    const base = { id: 'r', title: 'r', enabled: true, on: false, reached: null };
    expect(storyRuleAction({ ...base, choice: null, fromPolicy: false }, true)).toBe('on');
    expect(storyRuleAction({ ...base, choice: 'on', fromPolicy: false }, false)).toBe('clear');
    expect(storyRuleAction({ ...base, choice: null, fromPolicy: true }, false)).toBe('off');
    expect(storyRuleAction({ ...base, choice: 'off', fromPolicy: true }, true)).toBe('clear');
  });
});
