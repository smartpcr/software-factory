import { useEffect, useState } from 'react';
import { useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { forgeApi, type StorySpawnArtifacts, type StorySpawnDetail, type StorySpawnPhase } from '@/api/forgeApi';
import { useSpawnStore } from '@/state/useSpawnStore';
import { useProductsStore } from '@/state/useProductsStore';
import { useToastStore } from '@/state/useToastStore';
import { useConfirmStore } from '@/state/useConfirmStore';
import { useChromeCollapseStore } from '@/state/useChromeCollapseStore';
import { SwarmNavBar } from './SwarmNavBar';
import { type SwarmMode } from './SwarmPipelineStrip';
import { SwarmMasterPanel, type Selection } from './SwarmMasterPanel';
import { SwarmDetailPanel, type DetailTab } from './SwarmDetailPanel';
import { ChromeCollapseButton } from '@/shell/ChromeCollapseButton';
import { Toaster } from '@/board/Toaster';
import { ChatRowControl } from './plugins/ChatRowControl';
import { StoryRulesButton } from './StoryRulesButton';
import { StoryPoliciesButton } from './StoryPoliciesButton';
import { StoryRunsButton } from './StoryRunsButton';

/** Map the StorySpawn lifecycle phase to one of the three swarm-control modes. */
function modeForPhase(p: StorySpawnPhase): SwarmMode {
  if (p === 'plan' || p === 'decompose') return 'design';
  if (p === 'done') return 'release';
  if (p === 'paused') return 'impl';
  return 'impl';
}

/** Format an elapsed/duration in ms as "Xh Ym" / "Xm Ys" / "Xs". */
function formatElapsed(ms: number): string {
  if (!Number.isFinite(ms) || ms < 0) return '—';
  const sec = Math.floor(ms / 1000);
  const min = Math.floor(sec / 60);
  const hr = Math.floor(min / 60);
  return hr > 0 ? `${hr}h ${min % 60}m` : min > 0 ? `${min}m ${sec % 60}s` : `${sec}s`;
}

/** Inline label + value cell for the header's one-line meta row. Renders
 *  nothing when `text` is null so an absent stat collapses out of the line. */
function HeaderStat({ label, text, hint }: { label: string; text: string | null; hint?: string }) {
  if (!text) return null;
  return (
    <span title={hint} style={{ display: 'inline-flex', gap: 4, alignItems: 'baseline' }}>
      <span style={{ color: 'var(--sc-muted)' }}>{label}</span>
      <span style={{ color: 'var(--sc-text)', fontSize: 12 }}>{text}</span>
    </span>
  );
}

/**
 * Elapsed readout between two ISO timestamps. While `end` is null the value is
 * LIVE — it ticks every second from `start` to now (an "uptime", for ongoing
 * work). Once `end` is set it freezes to the start→end SPAN (for finished
 * work). Only this node re-renders on tick, not the whole story view. Renders
 * nothing for a null/unparseable `start`.
 */
function LiveElapsed({ start, end, label, hint }: { start?: string | null; end?: string | null; label: string; hint?: string }) {
  const live = !end;
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!live) return;
    const id = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(id);
  }, [live]);
  if (!start) return null;
  const s = Date.parse(start);
  if (Number.isNaN(s)) return null;
  const e = end ? Date.parse(end) : now;
  if (Number.isNaN(e)) return null;
  return <HeaderStat label={label} text={formatElapsed(e - s)} hint={hint} />;
}


export function SwarmStoryView() {
  const { storyId: rawId = '' } = useParams<{ storyId: string }>();
  const storyId = decodeURIComponent(rawId);
  const navigate = useNavigate();
  const [searchParams, setSearchParams] = useSearchParams();
  const tick = useSpawnStore((s) => s.ticks[storyId] ?? 0);
  // Vertical-real-estate save: lets the operator collapse the whole
  // story header band (slim title + phase + nav breadcrumb) down to a
  // single thin strip. Persisted across reloads.
  const spawnHeaderCollapsed = useChromeCollapseStore((s) => s.spawnHeader);
  const toggleChrome = useChromeCollapseStore((s) => s.toggle);

  // Story ids are product-prefixed ("{slug}:{KEY}"), so the route's story id
  // fully determines its product. The slug is the part before the first ':'.
  const activeProductId = useProductsStore((s) => s.activeProductId);
  const setActiveProduct = useProductsStore((s) => s.setActive);
  const storyProductSlug = storyId.includes(':') ? storyId.slice(0, storyId.indexOf(':')) : '';

  const [detail, setDetail] = useState<StorySpawnDetail | null>(null);
  const [artifacts, setArtifacts] = useState<StorySpawnArtifacts | null>(null);
  const [err, setErr] = useState<string | null>(null);
  // Selected-workstream timing (Insight I.3, same source as the Conversation
  // iter-strip). lastIterMs = the most recent finished iteration's duration
  // (scored−started, frozen) — the fallback for the ITER stat when the
  // workstream isn't currently iterating.
  // startedAt = when the agent pair was assigned/began this task (durable,
  // from the earliest agent_usage row). currentIterStartedAt = the running
  // iteration's start (null when not iterating). Both drive LIVE header
  // uptimes; lastIterMs stays the frozen fallback for ITER when idle.
  const [wsTiming, setWsTiming] = useState<{
    lastIterMs: number | null;
    startedAt: string | null;
    currentIterStartedAt: string | null;
  }>({ lastIterMs: null, startedAt: null, currentIterStartedAt: null });

  // Restore state from URL search params on mount so page reload preserves
  // the selected pipeline stage, master-panel item, and detail tab.
  const [mode, setModeState] = useState<SwarmMode | null>(
    () => (searchParams.get('mode') as SwarmMode | null) ?? null,
  );
  const [selection, setSelectionState] = useState<Selection>(() => {
    const kind = searchParams.get('sel') as Selection['kind'] | null;
    const id = searchParams.get('selId');
    return kind ? { kind, id: id ?? null } : { kind: 'overview', id: null };
  });
  const [tab, setTabState] = useState<DetailTab>(
    () => (searchParams.get('tab') as DetailTab) || 'overview',
  );
  const [masterCollapsed, setMasterCollapsed] = useState(
    () => searchParams.get('master') !== 'open',
  );

  // Sync state changes back to URL params (replaceState — no history push).
  function setMode(m: SwarmMode | null) {
    // A user-driven mode flip (via the nav-bar dropdown — the only caller
    // of setMode) drops selection back to overview so the master panel
    // renders cleanly in the new mode. Mode changes that come from URL
    // restore (useState initializer) or from the load() effect's
    // phase-derived fallback bypass setMode and use setModeState directly,
    // which preserves selection — that's intentional and is what enables
    // rect clicks in StoryDeliveryStrip to land with sel/selId intact.
    //
    // Guard on `m !== mode` so re-selecting the currently active mode in
    // the dropdown does NOT clear the active workstream/doc.
    const changed = m !== mode;
    setModeState(m);
    if (changed) {
      setSelectionState({ kind: 'overview', id: null });
      updateParams({ mode: m, sel: null, selId: null });
    } else {
      updateParams({ mode: m });
    }
  }
  function setSelection(sel: Selection) {
    setSelectionState(sel);
    updateParams({ sel: sel.kind, selId: sel.id });
  }
  function setTab(t: DetailTab) {
    setTabState(t);
    updateParams({ tab: t });
  }
  function updateParams(patch: Record<string, string | null | undefined>) {
    setSearchParams((prev) => {
      const next = new URLSearchParams(prev);
      for (const [k, v] of Object.entries(patch)) {
        if (v == null || v === '' || v === 'overview') next.delete(k);
        else next.set(k, v);
      }
      return next;
    }, { replace: true });
  }

  // Auto-switch the active product to the story's owning product. Without
  // this, landing on a story whose product isn't active (stale URL / bookmark
  // / a topbar product switch) fetches its spawn under the wrong
  // X-Forge-Product-Id header and 404s. Declared BEFORE the load effect so on
  // mount the localStorage product write (setActive -> setActiveProductId)
  // lands before the first spawn fetch reads it. The guard
  // (slug !== active) is self-stabilising, so there is no render loop.
  useEffect(() => {
    if (storyProductSlug && storyProductSlug !== activeProductId) {
      setActiveProduct(storyProductSlug);
    }
  }, [storyProductSlug, activeProductId, setActiveProduct]);

  useEffect(() => {
    let cancelled = false;
    async function load() {
      try {
        const [d, a] = await Promise.all([
          forgeApi.getStorySpawn(storyId),
          forgeApi.getStoryArtifacts(storyId),
        ]);
        if (!cancelled) {
          setErr(null);
          setDetail(d);
          setArtifacts(a);
          setModeState((curr) => {
            const next = curr ?? modeForPhase(d.spawn.phase);
            if (next !== curr) updateParams({ mode: next });
            return next;
          });
        }
      } catch (e) {
        if (!cancelled) setErr(e instanceof Error ? e.message : 'Failed to load story');
      }
    }
    void load();
    const id = setInterval(() => { void load(); }, 15_000);
    return () => { cancelled = true; clearInterval(id); };
    // activeProductId in deps: after the auto-switch above changes it, re-run
    // load so the spawn fetch uses the corrected product header.
  }, [storyId, tick, activeProductId]);

  // Fetch the selected workstream's iter-kpis to derive the header uptimes:
  // UPTIME (since the pair was assigned → startedAt) + ITER (running-iter
  // uptime → currentIterStartedAt, else last finished iter's duration). Only
  // runs when a workstream (phase) is selected; clears otherwise. Polls on the
  // same 30s cadence as the Conversation tab's iter-strip; the LiveElapsed
  // nodes tick every 1s locally between polls.
  const selectedWsId = selection.kind === 'phase' ? selection.id : null;
  // A selected plan doc gets the same UPTIME + ITER readouts as a workstream:
  // its KPIs come from the per-doc iter-kpis route (same query, keyed on the
  // plan-doc work item), and its live/completed state from the per-doc
  // iterations endpoint (a doc has no workstream row to read a status from).
  const selectedDocKey = selection.kind === 'doc' && selection.id && selection.id !== 'doc:decomposition'
    ? selection.id.replace('doc:', '')
    : null;
  const [docTiming, setDocTiming] = useState<{ status: string | null; lastAt: string | null }>({ status: null, lastAt: null });
  useEffect(() => {
    if (!selectedWsId && !selectedDocKey) {
      setWsTiming({ lastIterMs: null, startedAt: null, currentIterStartedAt: null });
      setDocTiming({ status: null, lastAt: null });
      return;
    }
    let cancelled = false;
    async function load() {
      try {
        const [res, docIters] = selectedWsId
          ? [await forgeApi.fetchWorkstreamIterKpis(selectedWsId), null]
          : await Promise.all([
              forgeApi.fetchStoryArtifactIterKpis(storyId, selectedDocKey!),
              forgeApi.getStoryArtifactIterations(storyId, selectedDocKey!),
            ]);
        if (cancelled) return;
        if (docIters) {
          const last = docIters.iterations[docIters.iterations.length - 1];
          setDocTiming({ status: docIters.status ?? null, lastAt: last?.createdAt ?? null });
        }
        // Per-iter active duration. Prefer the backend's durationMs
        // (task.iteration.started→scored run time), but those transcript
        // events get pruned for older iters — leaving only the most recent
        // iter, which made Σ collapse to "== LAST ITER". Fall back to the
        // wall-clock gap between consecutive deliverables (always durable)
        // for iters whose events were evicted. The newest iter (which carries
        // any post-idle resume) almost always still has its events, so a long
        // idle/queue wait before it is correctly EXCLUDED — we use its real
        // run duration, not the gap — while back-to-back middle iters get
        // gap ≈ run-time.
        const iters = [...(res.iters ?? [])].sort((a, b) => a.iter - b.iter);
        const durOf = (i: number): number | null => {
          const explicit = iters[i].durationMs;
          if (explicit != null && explicit > 0) return explicit;
          if (i > 0) {
            const prev = Date.parse(iters[i - 1].createdAt);
            const cur = Date.parse(iters[i].createdAt);
            if (!Number.isNaN(prev) && !Number.isNaN(cur) && cur > prev) return cur - prev;
          }
          return null;
        };
        const lastIterMs = iters.length > 0 ? durOf(iters.length - 1) : null;
        setWsTiming({
          lastIterMs,
          startedAt: res.startedAt ?? null,
          currentIterStartedAt: res.currentIterStartedAt ?? null,
        });
      } catch {
        if (!cancelled) setWsTiming({ lastIterMs: null, startedAt: null, currentIterStartedAt: null });
      }
    }
    void load();
    const id = setInterval(() => { void load(); }, 30_000);
    return () => { cancelled = true; clearInterval(id); };
  }, [selectedWsId, selectedDocKey, storyId, tick]);

  // When mode flips via the nav-bar dropdown, setMode resets selection
  // inline. We intentionally do NOT mirror that into a useEffect on
  // [mode] — under React 18 StrictMode dev, an effect that mutates a
  // module-level/useMemo "first-run" flag fires twice on mount and
  // ends up clearing sel/selId that arrived in the initial URL (the
  // exact symptom that broke StoryDeliveryStrip rect-click navigation).
  // Mode changes from useState init / load()'s phase fallback go through
  // setModeState directly and preserve selection.
  //
  // ── URL → local state sync ────────────────────────────────────────
  // The four pieces of local state above are initialised from
  // searchParams via `useState(() => …)` — initialisers only run on
  // mount. When the URL changes AFTER mount (e.g. operator clicks a
  // stage card in the DecompositionDiagram DAG and we navigate to the
  // same `/workstreams/:storyId` route with different query params),
  // React Router updates `searchParams` but local state does NOT
  // re-read the initialiser, so the page renders the OLD mode /
  // selection — symptom: "url change, page not loaded".
  //
  // This effect reconciles state ← URL on every searchParams change.
  // The diff guards (`if (urlMode !== mode)` etc.) are mandatory:
  // - They prevent feedback loops with the state → URL writers
  //   (setMode / setSelection / setTab call updateParams which calls
  //   setSearchParams, which re-fires this effect; without the guard
  //   we'd setModeState(currentMode) → re-render → no-op cycle, but
  //   it still wastes work).
  // - They keep StrictMode-safe: the dev double-mount fires this
  //   effect twice with the same searchParams; first run sets state
  //   if needed, second run sees state already matches and no-ops.
  //
  // Depending on [searchParams] (not [mode]) is also intentional —
  // this avoids the StrictMode trap that broke rect-click navigation
  // (the warning above), because searchParams is a stable React
  // Router ref that only ticks when the URL actually changes.
  useEffect(() => {
    const urlMode = (searchParams.get('mode') as SwarmMode | null) ?? null;
    const urlSelKind = searchParams.get('sel') as Selection['kind'] | null;
    const urlSelId = searchParams.get('selId');
    const urlTab = (searchParams.get('tab') as DetailTab) || 'overview';
    const urlMasterCollapsed = searchParams.get('master') !== 'open';

    if (urlMode !== mode) setModeState(urlMode);

    const wantSel: Selection = urlSelKind
      ? { kind: urlSelKind, id: urlSelId ?? null }
      : { kind: 'overview', id: null };
    if (wantSel.kind !== selection.kind || wantSel.id !== selection.id) {
      setSelectionState(wantSel);
    }

    if (urlTab !== tab) setTabState(urlTab);
    if (urlMasterCollapsed !== masterCollapsed) setMasterCollapsed(urlMasterCollapsed);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [searchParams]);

  if (err) {
    return (
      <div className="swarm-ctrl">
        <div className="shell">
          <SwarmNavBar
            crumbs={[{ pre: 'ROOT', label: 'Workstreams', href: '/workstreams' }, { label: storyId, active: true }]}
            onBack={() => navigate('/workstreams')}
          />
          <div className="empty">
            <div className="lbl">▌ {storyId}</div>
            <div className="sub" style={{ color: 'var(--sc-red)' }}>{err}</div>
          </div>
        </div>
      </div>
    );
  }

  if (!detail) {
    return (
      <div className="swarm-ctrl">
        <div className="shell">
          <SwarmNavBar
            crumbs={[{ pre: 'ROOT', label: 'Workstreams', href: '/workstreams' }, { label: storyId, active: true }]}
            onBack={() => navigate('/workstreams')}
          />
          <div className="empty">
            <div className="lbl">▌ LOADING {storyId}…</div>
          </div>
        </div>
      </div>
    );
  }

  return (
    <div className="swarm-ctrl">
      <div className="shell">
        {detail.spawn.productId && <div className="chat-detail-control"><ChatRowControl productId={detail.spawn.productId} spawnId={detail.spawn.id} title={detail.spawn.storyTitle} summary={detail.spawn.chatSummary} /></div>}
        {spawnHeaderCollapsed ? (
          <div className="swarm-header-collapsed">
            <div className="swarm-header-collapsed-eyebrow">SWARM // {detail.spawn.storyId}</div>
            <div className="swarm-header-collapsed-title">{detail.spawn.storyTitle.toUpperCase()}</div>
            <div className="swarm-header-collapsed-meta">
              {detail.spawn.phase.toUpperCase()} · {detail.workstreams.length} ws
            </div>
            <div className="swarm-header-collapsed-spacer" />
            <ChromeCollapseButton
              collapsed
              title="Expand spawn header"
              ariaLabel="Expand spawn header"
              onClick={() => toggleChrome('spawnHeader')}
            />
          </div>
        ) : (
        <div className="swarm-header-expanded">
        {/* Simplified header — title + phase, no metrics */}
        <div className="swarm-header-slim">
          <div className="swarm-header-slim-left" style={{ flex: 1, minWidth: 0 }}>
            <div className="swarm-header-slim-eyebrow">SWARM CONTROL // {detail.spawn.storyId}</div>
            <h1 className="swarm-header-slim-title">{detail.spawn.storyTitle.toUpperCase()}</h1>
            <div className="swarm-header-slim-sub">
              phase · {detail.spawn.phase.toUpperCase()}
              {detail.spawn.phase === 'paused' && detail.spawn.pausedFromPhase
                ? ` (from ${detail.spawn.pausedFromPhase})`
                : ''}
              {' '}· {detail.workstreams.length} workstreams · repo {detail.spawn.repoId ?? '—'}
              {detail.spawn.phase !== 'done' && (
                <button
                  type="button"
                  style={{
                    marginLeft: 12,
                    padding: '2px 10px',
                    fontSize: 10,
                    fontFamily: 'var(--sc-font-display)',
                    letterSpacing: '0.12em',
                    background: detail.spawn.phase === 'paused' ? 'rgba(80,200,120,0.15)' : 'rgba(255,180,0,0.12)',
                    color: detail.spawn.phase === 'paused' ? '#50c878' : '#ffb400',
                    border: `1px solid ${detail.spawn.phase === 'paused' ? 'rgba(80,200,120,0.3)' : 'rgba(255,180,0,0.25)'}`,
                    borderRadius: 3,
                    cursor: 'pointer',
                    verticalAlign: 'middle',
                  }}
                  title={detail.spawn.phase === 'paused'
                    ? `Resume spawn (restore to ${detail.spawn.pausedFromPhase ?? 'prior'} phase)`
                    : 'Pause spawn — stop all agents and workstreams'}
                  onClick={async () => {
                    const action = detail.spawn.phase === 'paused' ? 'resume' : 'pause';
                    const ask = useConfirmStore.getState().ask;
                    const ok = await ask({
                      title: `${action === 'pause' ? '⏸ PAUSE' : '▶ RESUME'} SPAWN "${detail.spawn.storyTitle}"?`,
                      body: action === 'pause'
                        ? 'This will kill all running agents and pause every workstream.'
                        : 'This will restore the prior phase and resume all paused workstreams.',
                      tone: action === 'pause' ? 'warn' : 'info',
                      confirmLabel: action === 'pause' ? 'Pause' : 'Resume',
                      cancelLabel: 'Cancel',
                    });
                    if (!ok) return;
                    try {
                      if (action === 'pause') {
                        await forgeApi.pauseStorySpawn(storyId);
                      } else {
                        await forgeApi.resumeStorySpawn(storyId);
                      }
                      useSpawnStore.getState().bump(storyId);
                    } catch (e: any) {
                      useToastStore.getState().show(`${action} failed: ${e?.message ?? e}`, 'danger');
                    }
                  }}
                >
                  {detail.spawn.phase === 'paused' ? '▶ RESUME' : '⏸ PAUSE'}
                </button>
              )}
              <StoryRulesButton storyId={storyId} />
              <StoryRunsButton storyId={storyId} />
              {(detail.spawn.productId || activeProductId) && (
                <StoryPoliciesButton
                  productId={(detail.spawn.productId || activeProductId)!}
                  spawnId={detail.spawn.id}
                  storyId={storyId}
                  title={detail.spawn.storyTitle}
                  variant="header"
                />
              )}
            </div>
          </div>
          {(() => {
            const selectedWs = selection.kind === 'phase' && selection.id
              ? detail.workstreams.find((w) => w.id === selection.id)
              : undefined;
            const spawnDone = detail.spawn.phase === 'done';
            return (
              <div
                style={{
                  fontFamily: 'var(--sc-font-display)',
                  fontSize: 10,
                  letterSpacing: '0.12em',
                  color: 'var(--sc-text-dim)',
                  // One right-aligned line of readouts, pinned into the right
                  // corner adjacent to (not overlapping) the collapse button.
                  marginLeft: 'auto',
                  alignSelf: 'flex-start',
                  display: 'flex',
                  flexDirection: 'row',
                  alignItems: 'baseline',
                  flexWrap: 'nowrap',
                  whiteSpace: 'nowrap',
                  gap: 14,
                }}
              >
                {selectedWs && selection.id && (
                  <a
                    href={`/work-items?focus=${encodeURIComponent(selection.id)}`}
                    style={{
                      fontSize: 10,
                      color: '#569cd6',
                      textDecoration: 'none',
                      letterSpacing: '0.12em',
                    }}
                    title="Open this work item in the Work Items view"
                  >
                    ↗ VIEW WORK ITEM
                  </a>
                )}
                <LiveElapsed
                  start={detail.spawn.createdAt}
                  end={spawnDone ? detail.spawn.updatedAt : null}
                  label="SPAWN"
                  hint={spawnDone ? 'Total spawn span (created → done)' : 'Elapsed since this spawn was created'}
                />
                {(selectedWs || selectedDocKey) && (() => {
                  // A workstream reads its lifecycle from its row; a plan doc
                  // from the per-doc iterations status (live / iterating while
                  // the architect loop runs; completed / awaiting-pr-review once
                  // it passed). The doc's frozen end is its last verdict.
                  const status = selectedWs ? (selectedWs.status ?? '') : (docTiming.status ?? '');
                  // Terminal states freeze the uptime to its final span; every
                  // other state (active / review / merging / stalled) is still
                  // "up" and keeps ticking.
                  const wsDone = selectedWs
                    ? status === 'complete' || status === 'cancelled' || status === 'historic'
                    : status === 'completed' || status === 'awaiting-pr-review';
                  const doneAt = selectedWs ? (selectedWs.lastActiveAt ?? null) : docTiming.lastAt;
                  // Only an actively-iterating workstream has a live current
                  // iteration — gate the ITER live tick on it so a crashed /
                  // stalled run (which can leave a dangling currentIterStartedAt)
                  // doesn't tick forever.
                  const isIterating = selectedWs ? status === 'active' : status === 'live' || status === 'iterating';
                  const assignedLocal = wsTiming.startedAt
                    ? new Date(wsTiming.startedAt).toLocaleString(undefined, {
                        month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit',
                      })
                    : null;
                  return (
                    <>
                      {/* WORKSTREAM UPTIME — wall-clock since the agent pair was
                          assigned (live while working, frozen span once done).
                          The exact assignment time is in the tooltip. */}
                      <LiveElapsed
                        start={wsTiming.startedAt}
                        end={wsDone ? doneAt : null}
                        label="UPTIME"
                        hint={assignedLocal
                          ? `Uptime since the agent pair was assigned (${assignedLocal})`
                          : 'Uptime since the agent pair was assigned'}
                      />
                      {/* ITER — live uptime of the running iteration while the
                          workstream is iterating; otherwise the most recent
                          finished iteration's duration (frozen). */}
                      {isIterating && wsTiming.currentIterStartedAt ? (
                        <LiveElapsed
                          start={wsTiming.currentIterStartedAt}
                          end={null}
                          label="ITER"
                          hint="Current iteration uptime (live)"
                        />
                      ) : (
                        <HeaderStat
                          label="ITER"
                          text={wsTiming.lastIterMs != null ? formatElapsed(wsTiming.lastIterMs) : null}
                          hint={selectedWs
                            ? "Duration of this workstream's most recent iteration"
                            : "Duration of this doc's most recent iteration"}
                        />
                      )}
                    </>
                  );
                })()}
              </div>
            );
          })()}
          <ChromeCollapseButton
            collapsed={false}
            title="Collapse spawn header"
            ariaLabel="Collapse spawn header"
            onClick={() => toggleChrome('spawnHeader')}
            style={{ marginLeft: 12, alignSelf: 'flex-start' }}
          />
        </div>
        <SwarmNavBar
          crumbs={[
            { pre: 'ROOT', label: 'Workstreams', href: '/workstreams' },
            { pre: 'STORY', label: detail.spawn.storyId, active: true },
            ...(mode ? [{
              pre: 'MODE',
              label: mode === 'design' ? 'Design & Plan' : mode === 'impl' ? 'Impl ⇄ Review' : 'Release',
              active: true,
              dropdown: (['design', 'impl', 'release'] as SwarmMode[]).map((m) => ({
                label: m === 'design' ? 'Design & Plan' : m === 'impl' ? 'Impl ⇄ Review' : 'Release',
                value: m,
                active: m === mode,
              })),
              onDropdownSelect: (v: string) => setMode(v as SwarmMode),
            }] : []),
            ...(selection.kind === 'doc' && selection.id ? [{
              pre: 'DOC',
              label: selection.id.replace('doc:', ''),
              active: true,
              dropdown: [
                { label: 'architecture', value: 'doc:architecture', active: selection.id === 'doc:architecture' },
                { label: 'tech-spec', value: 'doc:tech-spec', active: selection.id === 'doc:tech-spec' },
                { label: 'implementation-plan', value: 'doc:implementation-plan', active: selection.id === 'doc:implementation-plan' },
                { label: 'e2e-scenarios', value: 'doc:e2e-scenarios', active: selection.id === 'doc:e2e-scenarios' },
                { label: 'decomposition', value: 'doc:decomposition', active: selection.id === 'doc:decomposition' },
              ],
              onDropdownSelect: (v: string) => setSelection({ kind: 'doc', id: v }),
            }] : selection.kind !== 'overview' && selection.id ? [
              { pre: selection.kind.toUpperCase(), label: selection.id, active: true },
            ] : []),
          ]}
          onBack={() => navigate('/workstreams')}
        />
        </div>
        )}
        {(() => {
          // Phase 78 — surface workstream-level merge-conflict stalls as
          // a dedicated banner above the spawn-level banner. Without this,
          // the operator only sees the spawn.LastError (orchestrator-halted
          // banner) which can mask the real cause when, e.g., a parallel
          // PR has merge conflicts that the orchestrator correctly stalled
          // the workstream for. The backend-side change in this phase
          // also stops the Phase 74 dispatch-race throw from overwriting
          // spawn.LastError, but the merge-conflict stall could still be
          // invisible if the operator dismisses the dispatch-race banner
          // without scrolling down to the workstream chips.
          const mergeConflicts = detail.workstreams.filter(
            (w) => w.status === 'stalled'
              && (w.stallReason ?? '').toLowerCase().includes('merge failed for pr')
          );
          if (mergeConflicts.length === 0) return null;
          return <MergeConflictBanner workstreams={mergeConflicts} />;
        })()}
        {detail.spawn.lastError && (
          <SpawnErrorBanner
            storyId={storyId}
            error={detail.spawn.lastError}
            errorAt={detail.spawn.lastErrorAt ?? null}
            onRetried={() => useSpawnStore.getState().bump(storyId)}
          />
        )}

        <div className="grid-main">
          <div className={`mode-pane${mode ? ' active' : ''}${masterCollapsed ? ' master-collapsed' : ''}`}>
            {mode && (
              <>
                <SwarmMasterPanel
                  mode={mode}
                  detail={detail}
                  artifacts={artifacts}
                  selection={selection}
                  onSelect={(sel) => {
                    setSelection(sel);
                    if (masterCollapsed && sel.kind !== 'overview') {
                      setMasterCollapsed(false);
                      updateParams({ master: 'open' });
                    }
                  }}
                  collapsed={masterCollapsed}
                  onToggleCollapsed={() => {
                    const next = !masterCollapsed;
                    setMasterCollapsed(next);
                    updateParams({ master: next ? null : 'open' });
                  }}
                />
                <SwarmDetailPanel
                  mode={mode}
                  detail={detail}
                  artifacts={artifacts}
                  selection={selection}
                  tab={tab}
                  onTab={setTab}
                />
              </>
            )}
          </div>
        </div>
      </div>
      <Toaster />
    </div>
  );
}

/** Phase 37 — surfaces the spawn's persisted LastError above the pipeline
 *  strip so the operator sees why the orchestrator halted (e.g. the plan
 *  loop fell short of pass, or the plan PR has merge conflicts). The Retry
 *  button POSTs to /api/stories/{storyId}/spawn/retry which clears the
 *  error and re-drives the orchestrator. */
function SpawnErrorBanner(props: {
  storyId: string;
  error: string;
  errorAt: string | null;
  onRetried: () => void;
}) {
  const { storyId, error, errorAt, onRetried } = props;
  const [busy, setBusy] = useState(false);
  const [dismissing, setDismissing] = useState(false);
  const showToast = useToastStore((s) => s.show);
  const when = errorAt
    ? new Date(errorAt).toLocaleString(undefined, { hour: '2-digit', minute: '2-digit', second: '2-digit', month: 'short', day: 'numeric' })
    : null;

  // Phase 66 — when the spawn is parked awaiting operator answers (NOT a
  // hard halt), surface a blue informational banner instead of the red
  // orchestrator-halted banner. The backend writes the sentinel prefix
  // "Awaiting operator answers" on spawn.LastError; the answer endpoint
  // clears it once the operator answers (or dismisses) the questions.
  const isAwaitingAnswers = error.startsWith('Awaiting operator answers');

  // Phase 48 — `Plan docs not all passed; phase advance blocked: <keys>`
  // is also a soft-block (the orchestrator regressed `Phase=Plan` and
  // is actively re-iterating on the non-passed doc). It is NOT a
  // human-action-required halt — once the doc converges or is accepted,
  // the orchestrator advances on its own. Surface as blue
  // "auto-recovering" banner with no retry button.
  const isPhaseAdvanceBlocked = error.startsWith('Plan docs not all passed');

  // Implementation found a gap the plan does not settle (PlanGaps.RecordAsync):
  // only that workstream waits while implementation-plan.md is revised; the
  // others keep going. It clears itself once the revision merges. Any
  // question goes to the operator from the plan doc.
  const isPlanReopened = error.startsWith('Plan reopened');

  // Umbrella: any soft-block flips the banner from red→blue and hides
  // the (irrelevant) Retry button. Dismiss remains for operator override.
  const isSoftBlock = isAwaitingAnswers || isPhaseAdvanceBlocked || isPlanReopened;

  async function handleRetry() {
    setBusy(true);
    try {
      await forgeApi.retryStorySpawn(storyId);
      showToast('Retry kicked off; orchestrator re-driving the spawn.', 'success');
      onRetried();
    } catch (e) {
      const msg = e instanceof Error ? e.message : 'Retry failed';
      showToast(msg, 'danger');
    } finally {
      setBusy(false);
    }
  }

  async function handleDismiss() {
    setDismissing(true);
    try {
      await forgeApi.dismissStorySpawnError(storyId);
      showToast('Error dismissed.', 'info');
      onRetried();
    } catch (e) {
      showToast(e instanceof Error ? e.message : 'Dismiss failed', 'danger');
    } finally {
      setDismissing(false);
    }
  }

  const bannerTitle = isAwaitingAnswers
    ? '▌ AWAITING ANSWERS'
    : isPhaseAdvanceBlocked
      ? '▌ AUTO-RECOVERING'
      : isPlanReopened
        ? '▌ PLAN REOPENED'
        : '▌ ORCHESTRATOR HALTED';

  const dismissTitle = isAwaitingAnswers
    ? 'Dismiss this note (answers still required to resume the loop)'
    : isPhaseAdvanceBlocked || isPlanReopened
      ? 'Dismiss this note (orchestrator continues auto-recovery regardless)'
      : 'Dismiss this error without retrying';

  return (
    <div
      className={`spawn-error-banner${isSoftBlock ? ' spawn-error-banner--awaiting-answers' : ''}`}
      role={isSoftBlock ? 'status' : 'alert'}
    >
      <div className="spawn-error-banner__icon" aria-hidden>{isSoftBlock ? '?' : '!'}</div>
      <div className="spawn-error-banner__body">
        <div className="spawn-error-banner__title">
          {bannerTitle}
          {when && <span className="spawn-error-banner__when"> · {when}</span>}
        </div>
        <div className="spawn-error-banner__msg">{error}</div>
      </div>
      <div style={{ display: 'flex', gap: 6, flexShrink: 0 }}>
        <button
          type="button"
          className="spawn-error-banner__retry"
          disabled={busy || dismissing}
          onClick={() => void handleDismiss()}
          title={dismissTitle}
          style={{ borderColor: 'var(--sc-text-dim, #8d94a3)', color: 'var(--sc-text-dim, #8d94a3)' }}
        >
          {dismissing ? '⏳…' : '✕ dismiss'}
        </button>
        {!isSoftBlock && (
          <button
            type="button"
            className="spawn-error-banner__retry"
            disabled={busy || dismissing}
            onClick={() => void handleRetry()}
          >
            {busy ? '⏳ retrying…' : '↻ retry'}
          </button>
        )}
      </div>
    </div>
  );
}

/** Phase 78 — surfaces workstream-level merge conflicts as a dedicated
 *  amber banner above the spawn-level error banner. Triggered by any
 *  workstream whose `status === 'stalled'` and whose `stallReason`
 *  contains "Merge failed for PR" (set by
 *  StorySpawnOrchestrator.StallWorkstreamForMergeFailureAsync when
 *  ApproveAndMergeAsync throws on a GitHub 405 / dirty / blocked PR).
 *
 *  The banner branches on the stall reason: an auth failure (401/403 —
 *  Forge's provider token expired) shows a red "PROVIDER AUTH EXPIRED"
 *  remedy (re-authenticate, then Restart); everything else shows the amber
 *  "PR MERGE BLOCKED" remedy.
 *
 *  Note: real merge conflicts ARE auto-resolved by the agent
 *  (StorySpawnOrchestrator.TryResolveConflictsAndRetryMergeAsync / Phase
 *  79c — merge base in, agent resolves, retry, up to 3 attempts). A row
 *  only reaches this banner after the resolver EXHAUSTS those attempts or
 *  the failure isn't agent-resolvable (auth, failing required check,
 *  branch protection). No Retry button: the operator re-authenticates /
 *  resolves the residual conflict / fixes the check, then Restarts. */
function MergeConflictBanner(props: {
  workstreams: Array<{ id: string; name: string; prs: string[]; stallReason?: string | null }>;
}) {
  const { workstreams } = props;
  // The backend (StallWorkstreamForMergeFailureAsync) writes a distinct
  // stall reason for auth failures (401/403) vs real conflicts. A 401 is
  // NOT a merge conflict and the agent can't fix it — show the operator the
  // right remedy (re-authenticate) instead of "rebase the branch".
  const isAuthStall = (r?: string | null) => {
    const s = (r ?? '').toLowerCase();
    return s.includes('authentication failed')
      || s.includes('re-authenticate')
      || s.includes('not a merge conflict')
      // Match an HTTP status rendered as "(401)"/"(403)" — NOT a bare "401",
      // which also appears inside unrelated ADO error codes like TF401398
      // ("PR cannot be activated — source/target branch gone"), a 400 that is
      // not an auth failure. Mirrors the backend IsAuthError fix (2026-06-24).
      || /\(40[13]\)/.test(s)
      || s.includes('unauthorized');
  };
  const allAuth = workstreams.length > 0 && workstreams.every((w) => isAuthStall(w.stallReason));
  const anyAuth = workstreams.some((w) => isAuthStall(w.stallReason));
  const accent = allAuth ? 'var(--sc-error, #e5484d)' : 'var(--sc-warn, #d4a017)';
  return (
    <div
      className="spawn-error-banner spawn-error-banner--merge-conflict"
      role="alert"
      style={{
        borderColor: accent,
        background: allAuth ? 'rgba(229, 72, 77, 0.12)' : 'rgba(212, 160, 23, 0.12)',
      }}
    >
      <div className="spawn-error-banner__icon" aria-hidden style={{ color: accent }}>⚠</div>
      <div className="spawn-error-banner__body">
        <div className="spawn-error-banner__title" style={{ color: accent }}>
          ▌ {allAuth ? 'PROVIDER AUTH EXPIRED' : 'PR MERGE BLOCKED'}
          {' · '}
          <span style={{ opacity: 0.85, fontWeight: 'normal' }}>
            {workstreams.length} workstream{workstreams.length === 1 ? '' : 's'} blocked
          </span>
        </div>
        <div className="spawn-error-banner__msg">
          {workstreams.slice(0, 4).map((w, i) => (
            <div key={w.id} style={{ marginTop: i === 0 ? 0 : 4 }}>
              <strong>{w.name}</strong>
              {w.prs.length > 0 ? <span style={{ opacity: 0.75 }}> · {w.prs[0]}</span> : null}
            </div>
          ))}
          {workstreams.length > 4 && (
            <div style={{ marginTop: 4, opacity: 0.7 }}>+ {workstreams.length - 4} more</div>
          )}
          <div style={{ marginTop: 8, opacity: 0.85 }}>
            {allAuth ? (
              <>
                Forge&apos;s provider token (GitHub OAuth / ADO) is expired or unauthorized — this
                is <strong>not</strong> a merge conflict. Re-authenticate the provider in Forge, then
                Restart these workstreams. Your git-CLI credential may still be valid, so
                clone/fetch/push can keep working while API merges return 401.
              </>
            ) : (
              <>
                Forge&apos;s agent auto-resolves real merge conflicts (merges base in, resolves, and
                retries — up to 3 attempts). These exhausted that, or hit a non-resolvable gate
                (failing required check / branch protection): resolve in the provider UI (rebase the
                ws branch onto base + push) or fix the failing check, then Restart from the
                workstream chip menu.
                {anyAuth ? ' Some rows above are auth failures — re-authenticate the provider too.' : ''}
              </>
            )}
          </div>
        </div>
      </div>
    </div>
  );
}
