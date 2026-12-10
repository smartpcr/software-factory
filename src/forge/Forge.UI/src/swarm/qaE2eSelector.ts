// docs/forge/e2e.md Stage 8.1 — pair an impl workstream with its trailing
// qa-e2e companion. The reconciler-side contract:
//
//   • Impl workstream's `planAnchor` is `phase-{phaseSlug}/stage-{stageSlug}`.
//   • qa-e2e workstream's `planAnchor` is the same plus the
//     `/e2e` suffix (see `CrewStoryArtifactStrategy.QaE2eAnchorSuffix`
//     on the backend).
//   • qa-e2e workstreams carry `category === 'qa-e2e'` (set by
//     `WorkstreamCategories.QaE2e` server-side; added by Stage 1.1
//     via Phase79Migration).
//
// The selector returns a Map keyed on the IMPL workstream's id so the
// phase-board render can call `qaE2eByImplId.get(impl.id)` per impl row
// to discover its qa-e2e sibling (or undefined when there is none —
// the impl renders standalone in that case, with NO empty placeholder
// per the Stage 8.1 empty-state rule).
//
// Pure function so a vitest unit lock-in covers the pairing contract
// without standing up a DOM; exported as a module-scope function
// (instead of inside `useSpawnStore`) because the workstream data
// flows through props from `<StoryCard>` — `useSpawnStore` only owns
// the realtime tick.

import type { StorySpawnWorkstreamSummary } from '@/api/forgeApi';

/** docs/forge/e2e.md Stage 8.1 — anchor suffix the backend appends to
 *  pair a qa-e2e workstream with its impl sibling. Mirrors
 *  `CrewStoryArtifactStrategy.QaE2eAnchorSuffix` on the server. */
export const QA_E2E_ANCHOR_SUFFIX = '/e2e';

/** docs/forge/e2e.md Stage 8.1 — discriminator value for qa-e2e rows. */
export const QA_E2E_CATEGORY = 'qa-e2e';

/**
 * docs/forge/e2e.md Stage 8.1 — pair every qa-e2e workstream with its
 * impl sibling by stripping the `/e2e` suffix from the qa-e2e row's
 * `planAnchor` and looking up an impl row whose `planAnchor` matches.
 *
 * Returns a `Map<implWorkstreamId, qaE2eWorkstream>`. Impl workstreams
 * without a qa-e2e sibling are absent from the map (the phase-board
 * skips the stacked row in that case — no empty placeholder).
 *
 * Edge cases:
 *   • qa-e2e row without `planAnchor` → skipped (no anchor to pair).
 *   • qa-e2e row whose stripped anchor doesn't match any impl row →
 *     skipped (orphan; reconciler should have caught this).
 *   • Multiple qa-e2e rows pointing at the same impl anchor → last
 *     one wins (impossible in practice — reconciler enforces 1:1).
 */
export function qaE2eByImplId(
  workstreams: ReadonlyArray<StorySpawnWorkstreamSummary>,
): Map<string, StorySpawnWorkstreamSummary> {
  const result = new Map<string, StorySpawnWorkstreamSummary>();
  const implByAnchor = new Map<string, StorySpawnWorkstreamSummary>();

  for (const w of workstreams) {
    if (isQaE2e(w)) continue;
    if (w.planAnchor) implByAnchor.set(baseAnchor(w.planAnchor), w);
  }

  for (const w of workstreams) {
    if (!isQaE2e(w)) continue;
    if (!w.planAnchor || !w.planAnchor.endsWith(QA_E2E_ANCHOR_SUFFIX)) continue;
    const implAnchor = baseAnchor(w.planAnchor.slice(0, -QA_E2E_ANCHOR_SUFFIX.length));
    const impl = implByAnchor.get(implAnchor);
    if (impl) result.set(impl.id, w);
  }
  return result;
}

/**
 * Re-runs of finished E2E stages, keyed on the original E2E workstream's id.
 * A re-run (`POST /api/workstreams/{id}/rerun-e2e`) is a qa-e2e amend of the
 * original, anchored `{stage}@amend-{n}/e2e`. No impl row carries
 * `{stage}@amend-{n}`, so `qaE2eByImplId` cannot pair it, and the top-level
 * board drops every qa-e2e row: without this map a re-run is invisible. The
 * board stacks each re-run beneath its original E2E card.
 *
 * A qa-e2e amend that does pair with an impl amend (a plan revision's
 * `{stage}@amend-{n}` + `/e2e`) is that amend's own E2E card and is left out.
 * Each list is in input order.
 */
export function e2eRerunsByOriginalId(
  workstreams: ReadonlyArray<StorySpawnWorkstreamSummary>,
): Map<string, StorySpawnWorkstreamSummary[]> {
  const paired = new Set(Array.from(qaE2eByImplId(workstreams).values(), (w) => w.id));
  const result = new Map<string, StorySpawnWorkstreamSummary[]>();
  for (const w of workstreams) {
    if (!isQaE2e(w) || !w.amendsWorkstreamId || paired.has(w.id)) continue;
    const list = result.get(w.amendsWorkstreamId);
    if (list) list.push(w);
    else result.set(w.amendsWorkstreamId, [w]);
  }
  return result;
}

/**
 * Strip a trailing reconciler delta-suffix (`@{contentHash}`) from an
 * impl anchor before pairing. When a SHIPPED stage's plan content changes,
 * `PlanReconciler` "splits for delta": it re-anchors the merged impl row to
 * `{stage.Anchor}@{hash}` (see `PlanReconciler.cs` split-for-delta). Its
 * qa-e2e companion keeps the bare `{stage.Anchor}/e2e`, so an exact-equality
 * match would orphan the e2e (it then renders neither standalone nor stacked
 * → invisible in the phase board). Matching on the base anchor keeps the pair
 * intact across a delta-split. Anchors carry no literal `@` otherwise, so the
 * last-`@` split is safe.
 */
function baseAnchor(anchor: string): string {
  // Only the split suffix (`@{8-hex hash}` or `@shipped`) is stripped. An
  // amend workstream's `@amend-{n}` is kept: it is its own stage card, and
  // stripping it made the amend collide with the original and steal the
  // original's E2E card (Phase 114, hci:HUB-E2E 2026-12-08).
  return anchor.replace(/@(?:[0-9a-f]{6,64}|shipped)$/i, '');
}

/** docs/forge/e2e.md Stage 8.1 — predicate. Treats `null` /
 *  `undefined` as "impl" so legacy rows without the Category column
 *  populated default to the impl bucket. */
export function isQaE2e(w: StorySpawnWorkstreamSummary): boolean {
  return w.category === QA_E2E_CATEGORY;
}
