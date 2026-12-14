import { useEffect, useMemo, useState } from 'react';
import { forgeApi } from '@/api/forgeApi';
import type { E2eFeature, E2eScenario, E2eStatus, E2eStep, WorkstreamE2eView } from '@/api/forgeApi';

/**
 * The QA / E2E tab for a stage: its Gherkin feature as written, every scenario and
 * step carrying the result the stage's E2E runs printed. A step's badge is its own
 * result when the runner printed one (Reqnroll, cucumber); otherwise it shows the
 * scenario's result with a dashed outline ("from scenario"), since most runners
 * (cargo, Pester, Go) report a scenario as one test.
 */

const REFRESH_MS = 30_000;

const STATUS_ORDER: E2eStatus[] = ['failed', 'undefined', 'pending', 'running', 'skipped', 'passed', 'not-run'];

const STATUS_LABEL: Record<E2eStatus, string> = {
  passed: 'passed',
  failed: 'failed',
  skipped: 'skipped',
  pending: 'pending',
  undefined: 'undefined',
  running: 'running',
  'not-run': 'not run',
};

const STATUS_MARK: Record<E2eStatus, string> = {
  passed: '✓',
  failed: '✗',
  skipped: '↷',
  pending: '…',
  undefined: '?',
  running: '◌',
  'not-run': '·',
};

const STATUS_HELP: Record<E2eStatus, string> = {
  passed: 'The latest run passed it.',
  failed: 'The latest run failed it.',
  skipped: 'The latest run skipped or ignored it.',
  pending: 'The step is marked pending.',
  undefined: 'No step definition matches this step.',
  running: 'A run started it and has not reported a result yet.',
  'not-run': 'No recorded run reported this scenario.',
};

function countKey(s: E2eStatus): keyof WorkstreamE2eView['scenarios'] {
  return s === 'not-run' ? 'notRun' : s;
}

function fmtTime(iso: string | null | undefined): string {
  if (!iso) return '';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
}

/** 355 ms · 1.2 s · 2 m 03 s; "≥ " for a lower bound. */
export function fmtDuration(ms: number, atLeast = false): string {
  const pre = atLeast ? '≥ ' : '';
  if (ms < 1000) return `${pre}${Math.round(ms)} ms`;
  if (ms < 60_000) return `${pre}${(ms / 1000).toFixed(ms < 10_000 ? 2 : 1)} s`;
  const m = Math.floor(ms / 60_000);
  const s = Math.round((ms % 60_000) / 1000);
  return `${pre}${m} m ${String(s).padStart(2, '0')} s`;
}

function runnerTimes(runner: string | null): string {
  return runner?.includes('cargo')
    ? "cargo's test runner prints no time per test (only with the unstable --report-time)"
    : 'the runner printed no time for this test';
}

export function E2eStatusBadge({ status, inherited, title }: { status: E2eStatus; inherited?: boolean; title?: string }) {
  const help = inherited
    ? `${STATUS_HELP[status]} No per-step result was printed: this is the scenario's result.`
    : STATUS_HELP[status];
  return (
    <span className={`e2e-badge s-${status}${inherited ? ' inherited' : ''}`} title={title ?? help}>
      <span aria-hidden="true">{STATUS_MARK[status]}</span> {STATUS_LABEL[status]}
    </span>
  );
}

export function E2eGherkinPane({ workstreamId }: { workstreamId: string }) {
  const [view, setView] = useState<WorkstreamE2eView | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [filter, setFilter] = useState<E2eStatus | null>(null);

  useEffect(() => {
    let cancelled = false;
    setView(null);
    setError(null);
    setLoading(true);
    setFilter(null);
    // A refresh waits for the previous load: overlapping loads queue their git reads on
    // the same clone, so each makes the other slower.
    let inFlight = false;
    const load = () => {
      if (inFlight) return;
      inFlight = true;
      forgeApi.getWorkstreamE2e(workstreamId)
        .then((v) => { if (!cancelled) { setView(v); setError(null); } })
        .catch((e: unknown) => { if (!cancelled) setError(e instanceof Error ? e.message : String(e)); })
        .finally(() => { inFlight = false; if (!cancelled) setLoading(false); });
    };
    load();
    const t = window.setInterval(load, REFRESH_MS);
    return () => { cancelled = true; window.clearInterval(t); };
  }, [workstreamId]);

  if (loading && !view) {
    return <div className="e2e-pane"><div className="e2e-note">Loading the stage's E2E scenarios…</div></div>;
  }
  if (error && !view) {
    return <div className="e2e-pane"><div className="e2e-note e2e-note--error">Could not load the E2E view: {error}</div></div>;
  }
  if (!view) return null;

  const total = STATUS_ORDER.reduce((n, s) => n + view.scenarios[countKey(s)], 0);

  return (
    <div className="e2e-pane">
      <div className="e2e-head">
        <div className="e2e-head__title">
          <span className="lbl">▌ E2E ACCEPTANCE</span>
          {view.e2eName && <span className="e2e-head__name">{view.e2eName}</span>}
          {view.e2eStatus && <span className="e2e-chip">{view.e2eStatus}</span>}
        </div>
        <div className="e2e-head__meta">
          {view.e2eWorkstreamId && view.e2eWorkstreamId !== view.workstreamId && (
            <span title={view.e2eWorkstreamId}>from the stage's E2E workstream</span>
          )}
          {view.sourceRef && <span>feature read from <code>{view.sourceRef}</code></span>}
          {error && <span className="e2e-note--error">refresh failed: {error}</span>}
        </div>
      </div>

      {total > 0 && (
        <div className="e2e-counts" role="group" aria-label="Filter scenarios by result">
          <button type="button" className={`e2e-count${filter === null ? ' on' : ''}`} onClick={() => setFilter(null)}>
            all <b>{total}</b>
          </button>
          {STATUS_ORDER.filter((s) => view.scenarios[countKey(s)] > 0).map((s) => (
            <button
              key={s}
              type="button"
              className={`e2e-count s-${s}${filter === s ? ' on' : ''}`}
              onClick={() => setFilter(filter === s ? null : s)}
              title={`Show only ${STATUS_LABEL[s]} scenarios`}
            >
              {STATUS_MARK[s]} {STATUS_LABEL[s]} <b>{view.scenarios[countKey(s)]}</b>
            </button>
          ))}
        </div>
      )}

      {view.features.some((f) => f.scenarios.some((s) => s.steps.some((st) => st.inherited))) && (
        <div className="e2e-legend">
          <E2eStatusBadge status="passed" inherited title="Example of a step badge with a dashed border" />
          <span>
            a dashed step badge repeats its scenario's result: the runner reports the scenario as one test,
            not step by step. A solid step badge is that step's own result, and only a step the runner
            timed shows a time.
          </span>
        </div>
      )}

      {view.note && <div className="e2e-note">{view.note}</div>}

      {view.features.map((f) => <FeatureBlock key={f.path} feature={f} filter={filter} />)}

      {view.otherTests.length > 0 && (
        <section className="e2e-section">
          <div className="e2e-section__title">Other tests in these runs</div>
          <div className="e2e-section__help">Reported by the runs but not bound to a scenario (the driver's own checks).</div>
          {view.otherTests.map((o) => (
            <div key={o.name} className="e2e-other">
              <E2eStatusBadge status={o.status} />
              <code>{o.name}</code>
              {o.detail && <span className="e2e-other__detail">{o.detail}</span>}
            </div>
          ))}
        </section>
      )}

      {view.runs.length > 0 && (
        <section className="e2e-section">
          <div className="e2e-section__title">Test runs ({view.runs.length}, newest first)</div>
          {view.runs.map((r) => (
            <details key={r.eventId} className="e2e-run">
              <summary>
                <span className="e2e-run__at">{fmtTime(r.at)}</span>
                {r.role && <span className="e2e-chip">{r.role}</span>}
                <span className="e2e-chip">{r.runner}</span>
                <span className="e2e-run__n s-passed">{r.passed} passed</span>
                {r.failed > 0 && <span className="e2e-run__n s-failed">{r.failed} failed</span>}
                {r.skipped > 0 && <span className="e2e-run__n s-skipped">{r.skipped} skipped</span>}
                {r.other > 0 && <span className="e2e-run__n">{r.other} other</span>}
                {r.durationMs != null && <span className="e2e-dur" title="The runner's own total for this run">{fmtDuration(r.durationMs)}</span>}
              </summary>
              {r.command && <pre className="e2e-pre"><span className="e2e-pre__lbl">command</span>{'\n'}{r.command}</pre>}
              {r.summary && <pre className="e2e-pre"><span className="e2e-pre__lbl">summary</span>{'\n'}{r.summary}</pre>}
            </details>
          ))}
        </section>
      )}
    </div>
  );
}

function FeatureBlock({ feature, filter }: { feature: E2eFeature; filter: E2eStatus | null }) {
  const scenarios = useMemo(
    () => (filter ? feature.scenarios.filter((s) => s.status === filter) : feature.scenarios),
    [feature.scenarios, filter],
  );
  let lastRule: string | null = null;

  return (
    <section className="e2e-feature">
      <Tags tags={feature.tags} />
      <div className="e2e-feature__title">
        <span className="e2e-kw">Feature:</span> {feature.title}
      </div>
      <div className="e2e-feature__path"><code>{feature.path}</code></div>
      {feature.description && (
        <details className="e2e-about">
          <summary>About this feature</summary>
          <div className="e2e-desc">{feature.description}</div>
        </details>
      )}

      {feature.background.length > 0 && (
        <div className="e2e-scenario e2e-scenario--background">
          <div className="e2e-scenario__head">
            <span className="e2e-kw">Background:</span>
          </div>
          <Steps steps={feature.background} />
        </div>
      )}

      {scenarios.length === 0 && <div className="e2e-note">No scenario in this feature has that result.</div>}

      {scenarios.map((s) => {
        const ruleHead = s.rule && s.rule !== lastRule ? s.rule : null;
        lastRule = s.rule;
        return (
          <div key={`${s.line}-${s.title}`}>
            {ruleHead && <div className="e2e-rule"><span className="e2e-kw">Rule:</span> {ruleHead}</div>}
            <ScenarioBlock scenario={s} />
          </div>
        );
      })}
    </section>
  );
}

function ScenarioBlock({ scenario: s }: { scenario: E2eScenario }) {
  return (
    <div className={`e2e-scenario s-${s.status}`}>
      <Tags tags={s.tags} />
      <div className="e2e-scenario__head">
        <E2eStatusBadge status={s.status} />
        <span className="e2e-kw">{s.keyword}:</span>
        <span className="e2e-scenario__title">{s.title}</span>
        <ScenarioDuration scenario={s} />
      </div>
      {(s.testName || s.runAt) && (
        <div className="e2e-scenario__bind">
          {s.testName && <>test <code>{s.testName}</code></>}
          {s.runner && <> · {s.runner}</>}
          {s.runRole && <> · {s.runRole}</>}
          {s.runAt && <> · {fmtTime(s.runAt)}</>}
        </div>
      )}
      {s.history.length > 1 && (
        <div className="e2e-history" aria-label="Earlier results, newest first">
          <span>results, newest first:</span>
          {s.history.map((h, i) => (
            <span
              key={i}
              className={`e2e-history__dot s-${h.status}`}
              title={`${STATUS_LABEL[h.status]}${h.durationMs != null ? ` in ${fmtDuration(h.durationMs, h.durationAtLeast)}` : ''} · ${fmtTime(h.at)}${h.role ? ` · ${h.role}` : ''}${h.runner ? ` · ${h.runner}` : ''}`}
            >
              {STATUS_MARK[h.status]}
            </span>
          ))}
        </div>
      )}
      {s.detail && <pre className={`e2e-pre e2e-detail s-${s.status}`}>{s.detail}</pre>}
      {s.description && <div className="e2e-desc">{s.description}</div>}
      <Steps steps={s.steps} runner={s.runner} />
      {/* `?.`: a server older than this UI sends no `checks`; show nothing rather than crash the tab. */}
      {s.checks?.length > 0 && (
        <details className="e2e-checks">
          <summary>
            {s.checks.length} {s.checks.length === 1 ? 'check' : 'checks'} the runner timed
            {s.duration && !s.duration.sameRun ? ` (${s.duration.runner ?? 'earlier'} run, ${fmtTime(s.duration.at)})` : ''}
          </summary>
          <ol className="e2e-steps">
            {s.checks.map((c, i) => (
              <li key={i} className="e2e-step__line">
                <E2eStatusBadge status={c.status} />
                <span className="e2e-step__text">{c.name}</span>
                {c.durationMs != null && <span className="e2e-dur">{fmtDuration(c.durationMs)}</span>}
              </li>
            ))}
          </ol>
        </details>
      )}
      {s.examples.map((ex, i) => (
        <div key={i} className="e2e-examples">
          <Tags tags={ex.tags} />
          <div><span className="e2e-kw">Examples:</span> {ex.name}</div>
          <Table rows={[ex.header, ...ex.rows]} header />
        </div>
      ))}
    </div>
  );
}

function ScenarioDuration({ scenario: s }: { scenario: E2eScenario }) {
  const d = s.duration;
  if (!d) {
    if (s.status === 'not-run') return null;
    return <span className="e2e-dur e2e-dur--none" title={`No time recorded: ${runnerTimes(s.runner)}.`}>time not printed</span>;
  }
  const text = fmtDuration(d.ms, d.atLeast);
  const source = `${d.runner ?? 'a'} run${d.role ? ` by the ${d.role}` : ''}, ${fmtTime(d.at)}`;
  const title = d.sameRun
    ? d.atLeast
      ? `At least this long: the runner reported it still running after ${text.slice(2)} and printed no final time.`
      : `Time the runner printed for this result (${source}).`
    : `The result shown is from a run that printed no time (${runnerTimes(s.runner)}); this is the time from the latest run that timed it: the ${source}.`;
  return (
    <span className={`e2e-dur${d.sameRun ? '' : ' e2e-dur--earlier'}`} title={title}>
      {text}{d.sameRun ? '' : ` · ${d.runner ?? 'earlier'} run`}
    </span>
  );
}

function Steps({ steps, runner }: { steps: E2eStep[]; runner?: string | null }) {
  return (
    <ol className="e2e-steps">
      {steps.map((st, i) => (
        <li key={`${st.line}-${i}`} className={`e2e-step s-${st.status}`}>
          <div className="e2e-step__line">
            <E2eStatusBadge status={st.status} inherited={st.inherited} />
            <span className="e2e-kw e2e-step__kw">{st.keyword}</span>
            <span className="e2e-step__text">{st.text}</span>
            {st.durationMs != null
              ? <span className="e2e-dur" title="Time the runner printed for this step">{fmtDuration(st.durationMs)}</span>
              : <span className="e2e-dur e2e-dur--none" title={`No step time: ${runner ? `the ${runner} runner times the scenario as one test, not each step` : 'the runner printed none'}.`}>—</span>}
          </div>
          {st.docString != null && <pre className="e2e-pre e2e-step__doc">{st.docString}</pre>}
          {st.table && <Table rows={st.table} header />}
          {st.detail && <pre className={`e2e-pre e2e-detail s-${st.status}`}>{st.detail}</pre>}
        </li>
      ))}
    </ol>
  );
}

function Table({ rows, header }: { rows: string[][]; header?: boolean }) {
  if (rows.length === 0) return null;
  const [head, ...body] = header ? rows : [null, ...rows];
  return (
    <table className="e2e-table">
      {head && (
        <thead><tr>{head.map((c, i) => <th key={i}>{c}</th>)}</tr></thead>
      )}
      <tbody>
        {body.map((r, i) => <tr key={i}>{(r ?? []).map((c, j) => <td key={j}>{c}</td>)}</tr>)}
      </tbody>
    </table>
  );
}

function Tags({ tags }: { tags: string[] }) {
  if (tags.length === 0) return null;
  return (
    <div className="e2e-tags">
      {tags.map((t) => <span key={t} className="e2e-tag">{t}</span>)}
    </div>
  );
}
