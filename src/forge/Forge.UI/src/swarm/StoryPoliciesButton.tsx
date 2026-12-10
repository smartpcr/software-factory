// -----------------------------------------------------------------------
// <copyright file="StoryPoliciesButton.tsx" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

// Phase 109 — policies applied to a whole story spawn. A policy applied to
// the story goes into the prompt of every workstream in it, from each one's
// next iteration; a choice made on one workstream (its Policies tab) still
// wins. The popup lists every policy of the product, ticks the ones applied
// to this story, and says how each other one already reaches it.

import { useCallback, useEffect, useId, useRef, useState, type MouseEvent as ReactMouseEvent } from 'react';
import { createPortal } from 'react-dom';
import { Link } from 'react-router-dom';
import { forgeApi, type RuleCatalog, type RulePolicy, type RuleReach } from '@/api/forgeApi';
import { useToastStore } from '@/state/useToastStore';

export interface StoryPolicyRow {
  id: string;
  name: string;
  description: string;
  ruleCount: number;
  enabled: boolean;
  /** Applied to this whole story. */
  onStory: boolean;
  /** Applied to the whole product, so every story already has it. */
  onProduct: boolean;
  /** Workstreams of this story whose prompt carries it now; null before the reach loads. */
  reached: number | null;
}

/** One row per policy, the ones applied to this story first. Pure for tests. */
export function storyPolicyRows(catalog: RuleCatalog, spawnId: string, reach: RuleReach | null): StoryPolicyRow[] {
  const rows = catalog.policies.map((p) => {
    const scopes = catalog.policyScopes[p.id] ?? [];
    return {
      id: p.id,
      name: p.name,
      description: p.description,
      ruleCount: p.ruleIds.length,
      enabled: p.enabled,
      onStory: scopes.some((s) => s.kind === 'story' && s.scopeId === spawnId),
      onProduct: scopes.some((s) => s.kind === 'product'),
      reached: reach ? reach.policies[p.id] ?? 0 : null,
    };
  });
  return rows.sort((a, b) => Number(b.onStory) - Number(a.onStory));
}

/** How the policy reaches this story, in words. */
export function storyPolicyStatus(row: StoryPolicyRow, workstreams: number | null): string {
  const parts: string[] = [];
  if (!row.enabled) parts.push('turned off, so it reaches nothing');
  else if (row.onStory) parts.push('applied to this story');
  if (row.enabled && row.onProduct) parts.push('applied to the whole product');
  if (row.enabled && row.reached !== null && workstreams !== null) {
    parts.push(workstreams === 0
      ? 'no workstreams yet'
      : `in the prompt of ${row.reached} of ${workstreams} workstream${workstreams === 1 ? '' : 's'}`);
  }
  return parts.join(' · ');
}

export interface StoryRuleRow {
  id: string;
  title: string;
  enabled: boolean;
  /** The operator's choice for this story: picked, kept out, or none. */
  choice: 'on' | 'off' | null;
  /** A policy containing the rule is applied to this story or the whole product. */
  fromPolicy: boolean;
  /** Goes to every workstream of the story that has no choice of its own. */
  on: boolean;
  /** Workstreams of this story whose prompt carries it now; null before the reach loads. */
  reached: number | null;
}

/** Phase 111 — the rules of one policy as they stand on one story. Pure for tests. */
export function storyRuleRows(catalog: RuleCatalog, policy: RulePolicy, spawnId: string, reach: RuleReach | null): StoryRuleRow[] {
  const appliedHere = new Set(catalog.policies
    .filter((p) => p.enabled && (catalog.policyScopes[p.id] ?? []).some((s) => s.kind === 'product' || (s.kind === 'story' && s.scopeId === spawnId)))
    .map((p) => p.id));
  return policy.ruleIds.flatMap((id) => {
    const rule = catalog.rules.find((r) => r.id === id);
    if (!rule) return [];
    const picked = (catalog.ruleStoryChoices[id] ?? []).find((c) => c.spawnId === spawnId);
    const fromPolicy = catalog.policies.some((p) => appliedHere.has(p.id) && p.ruleIds.includes(id));
    const choice: StoryRuleRow['choice'] = picked ? (picked.on ? 'on' : 'off') : null;
    return [{
      id,
      title: rule.title,
      enabled: rule.enabled,
      choice,
      fromPolicy,
      on: rule.enabled && (choice === null ? fromPolicy : choice === 'on'),
      reached: reach ? reach.rules[id] ?? 0 : null,
    }];
  });
}

/** The request that makes a rule's box read `checked` for the story: pick, keep out, or drop the choice. */
export function storyRuleAction(row: StoryRuleRow, checked: boolean): 'on' | 'off' | 'clear' {
  if (checked === row.fromPolicy) return 'clear';
  return checked ? 'on' : 'off';
}

/** How a rule stands on the story, in words. */
export function storyRuleStatus(row: StoryRuleRow, workstreams: number | null): string {
  if (!row.enabled) return 'turned off on the Policies page';
  const parts = [
    row.choice === 'on' ? 'picked for this story'
      : row.choice === 'off' ? (row.fromPolicy ? 'left out of this story (an applied policy has it)' : 'left out of this story')
        : row.fromPolicy ? 'from an applied policy' : 'not picked for the whole story',
  ];
  if (row.reached !== null && workstreams !== null && workstreams > 0) {
    parts.push(`in the prompt of ${row.reached} of ${workstreams} workstream${workstreams === 1 ? '' : 's'}`);
  }
  return parts.join(' · ');
}

/** The rule list's toggle: how many rules, and the story-wide picks among them. */
export function storyRuleSummary(rules: number, picked: number, leftOut: number): string {
  const head = `${rules} rule${rules === 1 ? '' : 's'}: pick for the whole story`;
  const made = [picked > 0 ? `${picked} picked` : '', leftOut > 0 ? `${leftOut} left out` : ''].filter(Boolean);
  return made.length > 0 ? `${head} · ${made.join(', ')}` : head;
}

interface Props {
  productId: string;
  spawnId: string;
  storyId: string;
  title: string;
  /** `row` is the icon button on the story index; `header` the labelled one in the story view. */
  variant: 'row' | 'header';
}

/** How long a fetched catalog serves other buttons' first draw. */
const SHARED_CATALOG_MS = 10_000;
const sharedCatalogs = new Map<string, { at: number; catalog: Promise<RuleCatalog> }>();

/**
 * The product's rule catalog for a button's first draw. Every story row on
 * the index mounts this button, and each one fetching the same catalog at
 * once queued a dozen identical requests behind the browser's six
 * connections per host, delaying the story details the page waits for.
 * `fresh` (opening the panel, or reloading after an edit) always fetches,
 * and its result serves the next first draws.
 */
function ruleCatalogFor(productId: string, fresh: boolean): Promise<RuleCatalog> {
  const hit = sharedCatalogs.get(productId);
  if (!fresh && hit && Date.now() - hit.at < SHARED_CATALOG_MS) return hit.catalog;
  const catalog = forgeApi.getRuleCatalog(productId);
  sharedCatalogs.set(productId, { at: Date.now(), catalog });
  catalog.catch(() => {
    if (sharedCatalogs.get(productId)?.catalog === catalog) sharedCatalogs.delete(productId);
  });
  return catalog;
}

export function StoryPoliciesButton({ productId, spawnId, storyId, title, variant }: Props) {
  const [catalog, setCatalog] = useState<RuleCatalog | null>(null);
  const [open, setOpen] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);

  const load = useCallback(async (fresh = true) => {
    try {
      setCatalog(await ruleCatalogFor(productId, fresh));
    } catch {
      setCatalog(null);
    }
  }, [productId]);

  useEffect(() => { void load(false); }, [load]);

  const count = catalog
    ? catalog.policies.filter((p) => (catalog.policyScopes[p.id] ?? []).some((s) => s.kind === 'story' && s.scopeId === spawnId)).length
    : 0;
  const label = `Policies for the whole story ${title}${count > 0 ? ` (${count} applied)` : ''}`;
  const onClick = (e: ReactMouseEvent) => {
    // The story row navigates on click; this button must not.
    e.stopPropagation();
    setOpen(true);
    void load();
  };
  return (
    <>
      {variant === 'row' ? (
        <button ref={trigger} type="button" className="sr-delete sr-policies" title={label} aria-label={label} onClick={onClick}>
          <svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" aria-hidden="true">
            <path d="M8 1.5 13 3.5v4c0 3.2-2.1 5.6-5 7-2.9-1.4-5-3.8-5-7v-4z" />
            <path d="M5.8 8.1 7.4 9.7 10.4 6.4" strokeLinecap="round" />
          </svg>
          {count > 0 && <span className="sr-policies__n">{count}</span>}
        </button>
      ) : (
        <button ref={trigger} type="button" className="sc-rules-btn" title={label} onClick={onClick}>
          POLICIES{count > 0 ? ` ${count}` : ''}
        </button>
      )}
      {open && catalog && (
        <StoryPoliciesPanel
          productId={productId}
          spawnId={spawnId}
          storyId={storyId}
          catalog={catalog}
          reload={load}
          onClose={() => { setOpen(false); trigger.current?.focus(); }}
        />
      )}
    </>
  );
}

function StoryPoliciesPanel({ productId, spawnId, storyId, catalog, reload, onClose }: {
  productId: string;
  spawnId: string;
  storyId: string;
  catalog: RuleCatalog;
  reload: () => Promise<void>;
  onClose: () => void;
}) {
  const titleId = useId();
  const [reach, setReach] = useState<RuleReach | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const closeButton = useRef<HTMLButtonElement>(null);

  const loadReach = useCallback(async () => {
    try {
      setReach(await forgeApi.getRuleReach(productId, [spawnId]));
    } catch {
      setReach(null);
    }
  }, [productId, spawnId]);

  useEffect(() => { void loadReach(); }, [loadReach]);

  useEffect(() => {
    closeButton.current?.focus();
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') onClose(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onClose]);

  async function toggle(row: StoryPolicyRow) {
    setBusy(row.id);
    setError(null);
    try {
      if (row.onStory) {
        await forgeApi.clearPolicyScope(productId, row.id, 'story', spawnId);
      } else {
        await forgeApi.setPolicyScope(productId, row.id, 'story', spawnId);
      }
      await Promise.all([reload(), loadReach()]);
      useToastStore.getState().show(
        row.onStory
          ? `"${row.name}" no longer applies to the whole story.`
          : `"${row.name}" applies to every workstream in the story from its next iteration.`,
        'success',
      );
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Saving failed');
    } finally {
      setBusy(null);
    }
  }

  async function toggleRule(rule: StoryRuleRow, checked: boolean) {
    const action = storyRuleAction(rule, checked);
    setBusy(`rule:${rule.id}`);
    setError(null);
    try {
      if (action === 'clear') await forgeApi.clearRuleStoryChoice(productId, rule.id, spawnId);
      else await forgeApi.setRuleStoryChoice(productId, rule.id, spawnId, action === 'on');
      await Promise.all([reload(), loadReach()]);
      useToastStore.getState().show(
        checked
          ? `"${rule.title}" applies to every workstream in the story from its next iteration.`
          : `"${rule.title}" is left out of the story from each workstream's next iteration.`,
        'success',
      );
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Saving failed');
    } finally {
      setBusy(null);
    }
  }

  const rows = storyPolicyRows(catalog, spawnId, reach);
  const workstreams = reach?.workstreams ?? null;
  const policyById = new Map(catalog.policies.map((p) => [p.id, p]));

  // The layer carries `swarm-ctrl` for the theme tokens. React events bubble
  // through the portal to the story row, so stop them here.
  return createPortal(
    <div
      className="swarm-ctrl sc-rules-layer"
      onClick={(e) => e.stopPropagation()}
      onMouseDown={(e) => { if (e.target === e.currentTarget) onClose(); }}
    >
      <div className="sc-rules" role="dialog" aria-modal="true" aria-labelledby={titleId}>
        <div className="sc-rules__head">
          <h2 id={titleId} className="sc-rules__title">Story policies · {storyId}</h2>
          <button ref={closeButton} type="button" className="sc-rules__close" aria-label="Close" onClick={onClose}>✕</button>
        </div>
        <p className="sc-rules__help">
          Tick a policy to apply it to every workstream in this story, from each one&apos;s next iteration. A choice made
          on one workstream, on its Policies tab, still wins. Policies and their rules are edited on the{' '}
          <Link to="/policies" onClick={onClose}>Policies page</Link>.
        </p>
        <div className="sc-rules__body">
          {rows.length === 0 ? (
            <p className="sc-rules__empty">This product has no policies yet.</p>
          ) : (
            <ul className="sc-rules__list">
              {rows.map((row) => {
                const policy = policyById.get(row.id);
                const ruleRows = policy ? storyRuleRows(catalog, policy, spawnId, reach) : [];
                const picked = ruleRows.filter((r) => r.choice === 'on').length;
                const leftOut = ruleRows.filter((r) => r.choice === 'off').length;
                const statusId = `${titleId}-p-${row.id}`;
                return (
                  <li key={row.id} className={`sc-rules__pin sc-policy${row.onStory ? ' on' : ''}`}>
                    <label className="sc-policy__pick">
                      <input
                        type="checkbox"
                        checked={row.onStory}
                        disabled={busy !== null}
                        aria-describedby={statusId}
                        onChange={() => void toggle(row)}
                      />
                      <span className="sc-policy__name">
                        {row.name}
                        <span className="sc-policy__count"> · {row.ruleCount} rule{row.ruleCount === 1 ? '' : 's'}</span>
                      </span>
                    </label>
                    {row.description && <div className="sc-policy__desc">{row.description}</div>}
                    <div className="sc-rules__pin-meta" id={statusId}>
                      <span>{busy === row.id ? 'Saving…' : storyPolicyStatus(row, workstreams)}</span>
                    </div>
                    {ruleRows.length > 0 && (
                      <details className="sc-policy__rules" open={ruleRows.some((r) => r.choice !== null) || undefined}>
                        <summary>{storyRuleSummary(ruleRows.length, picked, leftOut)}</summary>
                        <ul className="sc-policy__rule-list" aria-label={`Rules in ${row.name}`}>
                          {ruleRows.map((rule) => {
                            const ruleStatusId = `${titleId}-r-${row.id}-${rule.id}`;
                            return (
                              <li key={rule.id} className={`sc-policy__rule${rule.on ? ' on' : ''}`}>
                                <label className="sc-policy__pick">
                                  <input
                                    type="checkbox"
                                    checked={rule.on}
                                    disabled={busy !== null || !rule.enabled}
                                    aria-describedby={ruleStatusId}
                                    onChange={(e) => void toggleRule(rule, e.target.checked)}
                                  />
                                  <span className="sc-policy__rule-name">{rule.title}</span>
                                </label>
                                <div className="sc-rules__pin-meta" id={ruleStatusId}>
                                  <span>{busy === `rule:${rule.id}` ? 'Saving…' : storyRuleStatus(rule, workstreams)}</span>
                                </div>
                              </li>
                            );
                          })}
                        </ul>
                      </details>
                    )}
                  </li>
                );
              })}
            </ul>
          )}
          {error && <p className="sc-rules__error" role="alert">{error}</p>}
        </div>
        <div className="sc-rules__add">
          <div className="sc-rules__actions">
            <button type="button" onClick={onClose}>Close</button>
          </div>
        </div>
      </div>
    </div>,
    document.body,
  );
}
