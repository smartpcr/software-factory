// -----------------------------------------------------------------------
// <copyright file="PlanRevisionDialog.tsx" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

// Phase 114 — apply an operator's own revision of implementation-plan.md.
// Loads the plan from the remote base branch, lists the workstreams the
// revision affects with what applying does to each, and applies the picks:
// running stages take the revised brief and a notice, stalled ones also
// Retry, finished ones stay as shipped and get an amend workstream, and
// started work whose stage was removed is cancelled with the reason.
// Nothing is deleted.

import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import {
  forgeApi,
  ForgeApiError,
  type PlanRevisionPreview,
} from '@/api/forgeApi';
import { useSpawnStore } from '@/state/useSpawnStore';
import { useToastStore } from '@/state/useToastStore';
import { defaultPlanRevisionSelection, planRevisionGroups, summarizePlanRevision, unselectedCount } from './planRevision';

export function PlanRevisionDialog({ storyId, onClose }: { storyId: string; onClose: () => void }) {
  const titleId = useId();
  const closeButton = useRef<HTMLButtonElement>(null);
  const [preview, setPreview] = useState<PlanRevisionPreview | null>(null);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [markOthersReviewed, setMarkOthersReviewed] = useState(false);
  const [loading, setLoading] = useState(true);
  const [applying, setApplying] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function load() {
    setLoading(true);
    setError(null);
    try {
      const p = await forgeApi.getPlanRevision(storyId);
      setPreview(p);
      setSelected(defaultPlanRevisionSelection(p));
    } catch (e) {
      setPreview(null);
      setError(e instanceof Error ? e.message : 'Loading the plan failed');
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => { void load(); }, [storyId]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    closeButton.current?.focus();
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape' && !applying) onClose(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onClose, applying]);

  const groups = useMemo(() => planRevisionGroups(preview), [preview]);

  function toggle(id: string, on: boolean) {
    setSelected((prev) => {
      const next = new Set(prev);
      if (on) next.add(id); else next.delete(id);
      return next;
    });
  }

  async function apply() {
    if (!preview) return;
    setApplying(true);
    setError(null);
    try {
      const result = await forgeApi.applyPlanRevision(storyId, {
        planHash: preview.planHash,
        selected: [...selected],
        markOthersReviewed,
      });
      useSpawnStore.getState().bump(storyId);
      useToastStore.getState().show(summarizePlanRevision(result), result.problems.length > 0 ? 'info' : 'success');
      if (result.problems.length > 0) {
        setError(result.problems.join(' '));
        await load();
      } else {
        onClose();
      }
    } catch (e) {
      if (e instanceof ForgeApiError && e.status === 409) {
        setError(`${e.message} The list below was reloaded.`);
        await load();
      } else {
        setError(e instanceof Error ? e.message : 'Applying failed');
      }
    } finally {
      setApplying(false);
    }
  }

  const impactedCount = preview?.impacted.length ?? 0;
  const unselected = unselectedCount(preview, selected);

  return createPortal(
    <div
      className="swarm-ctrl sc-rules-layer"
      onClick={(e) => e.stopPropagation()}
      onMouseDown={(e) => { if (e.target === e.currentTarget && !applying) onClose(); }}
    >
      <div className="sc-rules sc-planrev" role="dialog" aria-modal="true" aria-labelledby={titleId} aria-busy={loading || applying}>
        <div className="sc-rules__head">
          <h2 id={titleId} className="sc-rules__title">Revised plan · {storyId}</h2>
          <button ref={closeButton} type="button" className="sc-rules__close" aria-label="Close" disabled={applying} onClick={onClose}>✕</button>
        </div>
        <p className="sc-rules__help">
          {preview
            ? <>Read <code>{preview.planPath}</code> from <code>origin/{preview.baseBranch}</code> at {new Date(preview.readAt).toLocaleTimeString()}. </>
            : 'Reading implementation-plan.md from the remote base branch… '}
          Tick the workstreams to act on. Finished workstreams are never reopened: an amend workstream does only what
          changed. Nothing is deleted.
        </p>
        <div className="sc-rules__body">
          {loading && <p className="sc-rules__empty">Loading the revised plan…</p>}
          {!loading && preview && impactedCount === 0 && (
            <p className="sc-rules__empty">No started or finished workstream is affected: every one already has the plan as it reads now.</p>
          )}
          {!loading && groups.map((g) => (
            <section key={g.kind} aria-label={g.title}>
              <h3 className="sc-rules__group">{g.title} · {g.rows.length}</h3>
              <ul className="sc-rules__list">
                {g.rows.map((row) => {
                  const descId = `${titleId}-${row.workstreamId}`;
                  return (
                    <li key={row.workstreamId} className={`sc-rules__pin sc-planrev__row kind-${row.kind}${selected.has(row.workstreamId) ? ' on' : ''}`}>
                      <label className="sc-policy__pick">
                        <input
                          type="checkbox"
                          checked={selected.has(row.workstreamId)}
                          disabled={applying}
                          aria-describedby={descId}
                          onChange={(e) => toggle(row.workstreamId, e.target.checked)}
                        />
                        <span className="sc-policy__name">
                          {row.name}
                          <span className="sc-planrev__status"> · {row.status}{row.category === 'qa-e2e' ? ' · E2E' : ''}</span>
                        </span>
                      </label>
                      <div className="sc-rules__pin-meta" id={descId}>
                        <span>{row.action}</span>
                      </div>
                      {row.stallReason && <div className="sc-planrev__stall">Stalled because: {row.stallReason}</div>}
                      {row.diff.length > 0 && (
                        <details className="sc-planrev__diff" open={row.diff.length <= 6 || undefined}>
                          <summary>What changed in its stage · {row.diff.length} line{row.diff.length === 1 ? '' : 's'}</summary>
                          <ul aria-label={`Changes to ${row.name}`}>
                            {row.diff.map((d, i) => (
                              <li key={i} className={d.op === '+' ? 'add' : 'del'}>
                                <span className="sc-planrev__op" aria-label={d.op === '+' ? 'added' : 'removed'}>{d.op === '+' ? '+' : '−'}</span>
                                {d.text}
                              </li>
                            ))}
                          </ul>
                        </details>
                      )}
                    </li>
                  );
                })}
              </ul>
            </section>
          ))}
          {!loading && preview && preview.automatic.length > 0 && (
            <section aria-label="Applied on its own">
              <h3 className="sc-rules__group">Applied on its own · {preview.automatic.length}</h3>
              <ul className="sc-planrev__auto">
                {preview.automatic.map((a, i) => (
                  <li key={a.workstreamId ?? `new-${i}`}><strong>{a.name}</strong> — {a.change}</li>
                ))}
              </ul>
            </section>
          )}
          {error && <p className="sc-rules__error" role="alert">{error}</p>}
        </div>
        <div className="sc-rules__add">
          {impactedCount > 0 && (
            <label className="sc-policy__pick sc-planrev__reviewed">
              <input
                type="checkbox"
                checked={markOthersReviewed}
                disabled={applying || unselected === 0}
                onChange={(e) => setMarkOthersReviewed(e.target.checked)}
              />
              <span>
                Mark the {unselected} unticked one{unselected === 1 ? '' : 's'} as reviewed: no amend, no notice. A running
                one then takes the revised brief silently.
              </span>
            </label>
          )}
          <div className="sc-rules__actions">
            <button type="button" disabled={applying || loading} onClick={() => void load()}>Reload</button>
            <button type="button" disabled={applying} onClick={onClose}>Close</button>
            <button type="button" className="primary" disabled={applying || loading || !preview} onClick={() => void apply()}>
              {applying ? 'Applying…' : `Apply to ${selected.size} workstream${selected.size === 1 ? '' : 's'}`}
            </button>
          </div>
        </div>
      </div>
    </div>,
    document.body,
  );
}
