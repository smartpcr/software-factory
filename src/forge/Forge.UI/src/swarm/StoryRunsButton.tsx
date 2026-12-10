// -----------------------------------------------------------------------
// <copyright file="StoryRunsButton.tsx" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

// Phase 115 — how many of a story's implementation stages run at once. The
// header button shows running/cap; its dialog sets the story's own cap or puts
// it back to the default. Stages resumed after a stop (Retry, a merged plan
// revision) take the next free slot ahead of the others.

import { useCallback, useEffect, useId, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { forgeApi, type StorySpawn, type StoryImplRuns } from '@/api/forgeApi';
import { useToastStore } from '@/state/useToastStore';
import { readThroughFinished, storeFinished } from './finishedSpawnCache';

const RUNS_PART = 'impl-runs';

/** The button's text: running of cap, or the cap alone before live counts exist. Pure for tests. */
export function storyRunsLabel(runs: StoryImplRuns | null): string {
  if (!runs) return 'RUNS';
  return runs.running === null ? `RUNS ≤${runs.cap}` : `RUNS ${runs.running}/${runs.cap}`;
}

/** The story index row's compact text: running of cap, or the cap alone. Pure for tests. */
export function storyRunsRowLabel(runs: StoryImplRuns | null): string {
  if (!runs) return 'runs';
  return runs.running === null ? `≤${runs.cap}` : `${runs.running}/${runs.cap}`;
}

/** One sentence on what is running and waiting. Pure for tests. */
export function storyRunsStatus(runs: StoryImplRuns): string {
  const cap = runs.maxParallelImplRuns === null
    ? `Up to ${runs.cap} stages run at once (the default).`
    : `Up to ${runs.cap} stages run at once (set for this story; the default is ${runs.defaultCap}).`;
  if (runs.running === null) return `${cap} No stage has started since Forge last started.`;
  const waiting = runs.waiting ?? 0;
  const resumed = runs.waitingResumed ?? 0;
  const queue = waiting === 0
    ? 'none waiting'
    : `${waiting} waiting${resumed > 0 ? `, ${resumed} of them resumed and served first` : ''}`;
  return `${cap} Now ${runs.running} running, ${queue}.`;
}

/**
 * `header` is the labelled button in the story view; `row` the compact one on the story
 * index row. With `spawn`, a finished story's runs come from the finished-story cache
 * instead of a request every 15 s; opening the dialog still reads them fresh.
 */
export function StoryRunsButton({ storyId, variant = 'header', spawn }: {
  storyId: string;
  variant?: 'header' | 'row';
  spawn?: Pick<StorySpawn, 'storyId' | 'phase' | 'updatedAt'>;
}) {
  const [runs, setRuns] = useState<StoryImplRuns | null>(null);
  const [open, setOpen] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const stampPhase = spawn?.phase;
  const stampUpdatedAt = spawn?.updatedAt;

  const load = useCallback(async (fresh: boolean) => {
    const stamp = stampPhase && stampUpdatedAt ? { storyId, phase: stampPhase, updatedAt: stampUpdatedAt } : null;
    try {
      if (stamp && !fresh) {
        setRuns(await readThroughFinished(stamp, RUNS_PART, () => forgeApi.getStoryImplRuns(storyId)));
        return;
      }
      const read = await forgeApi.getStoryImplRuns(storyId);
      if (stamp) storeFinished(stamp, RUNS_PART, read);
      setRuns(read);
    } catch {
      setRuns(null);
    }
  }, [storyId, stampPhase, stampUpdatedAt]);

  useEffect(() => {
    void load(false);
    const timer = window.setInterval(() => { void load(false); }, 15000);
    return () => window.clearInterval(timer);
  }, [load]);

  const onSaved = useCallback((saved: StoryImplRuns) => {
    if (stampPhase && stampUpdatedAt) {
      storeFinished({ storyId, phase: stampPhase, updatedAt: stampUpdatedAt }, RUNS_PART, saved);
    }
    setRuns(saved);
  }, [storyId, stampPhase, stampUpdatedAt]);

  const title = runs ? storyRunsStatus(runs) : 'How many implementation stages of this story run at once';
  return (
    <>
      <button
        ref={trigger}
        type="button"
        className={variant === 'row' ? 'sr-delete sr-runs' : 'sc-rules-btn'}
        title={title}
        aria-label={`Stages running at once: ${title}`}
        onClick={(e) => {
          // The story row navigates on click; this button must not.
          e.stopPropagation();
          setOpen(true);
          void load(true);
        }}
      >
        {variant === 'row' ? storyRunsRowLabel(runs) : storyRunsLabel(runs)}
      </button>
      {open && runs && (
        <StoryRunsPanel
          storyId={storyId}
          runs={runs}
          onSaved={onSaved}
          onClose={() => { setOpen(false); trigger.current?.focus(); }}
        />
      )}
    </>
  );
}

function StoryRunsPanel({ storyId, runs, onSaved, onClose }: {
  storyId: string;
  runs: StoryImplRuns;
  onSaved: (runs: StoryImplRuns) => void;
  onClose: () => void;
}) {
  const titleId = useId();
  const inputId = useId();
  const [value, setValue] = useState(String(runs.cap));
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const closeButton = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    closeButton.current?.focus();
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') onClose(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onClose]);

  const parsed = Number(value);
  const valid = Number.isInteger(parsed) && parsed >= 1 && parsed <= runs.maxCap;

  async function save(cap: number | null) {
    setBusy(true);
    setError(null);
    try {
      const saved = await forgeApi.setStoryImplRunCap(storyId, cap);
      onSaved(saved);
      useToastStore.getState().show(
        cap === null
          ? `${storyId}: back to the default of ${saved.defaultCap} stages at once.`
          : `${storyId}: up to ${saved.cap} stages at once, from the next scheduler pass.`,
        'success',
      );
      onClose();
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Saving failed');
    } finally {
      setBusy(false);
    }
  }

  return createPortal(
    <div
      className="swarm-ctrl sc-rules-layer"
      onClick={(e) => e.stopPropagation()}
      onMouseDown={(e) => { if (e.target === e.currentTarget) onClose(); }}
    >
      <div className="sc-rules" role="dialog" aria-modal="true" aria-labelledby={titleId}>
        <div className="sc-rules__head">
          <h2 id={titleId} className="sc-rules__title">Stages running at once · {storyId}</h2>
          <button ref={closeButton} type="button" className="sc-rules__close" aria-label="Close" onClick={onClose}>✕</button>
        </div>
        <p className="sc-rules__help">
          {storyRunsStatus(runs)} A stage resumed after it stopped (you clicked Retry, or a merged plan revision resumed
          it) takes the next free slot ahead of the others. A higher cap starts waiting stages at the next scheduler
          pass; a lower one takes effect as running stages finish.
        </p>
        <div className="sc-rules__body">
          <label htmlFor={inputId}>Stages at once (1 to {runs.maxCap})</label>{' '}
          <input
            id={inputId}
            type="number"
            min={1}
            max={runs.maxCap}
            value={value}
            onChange={(e) => setValue(e.target.value)}
            disabled={busy}
          />{' '}
          <button type="button" className="sc-rules-btn" disabled={busy || !valid} onClick={() => void save(parsed)}>
            SAVE
          </button>{' '}
          <button type="button" className="sc-rules-btn" disabled={busy || runs.maxParallelImplRuns === null} onClick={() => void save(null)}>
            USE DEFAULT ({runs.defaultCap})
          </button>
          {!valid && <p role="alert">Enter a whole number from 1 to {runs.maxCap}.</p>}
          {error && <p role="alert">{error}</p>}
        </div>
      </div>
    </div>,
    document.body,
  );
}
