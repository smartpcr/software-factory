// The timing overview above the trajectory ledger: every record drawn at its
// real start and duration on one time axis, one lane per agent role. An
// answer is split into the wait for the model, its reasoning and its reply
// (DeepSeek's TTFT / decoding split). As in DeepSeek Harness: drag across the
// strip to focus the ledger on what was active in that interval (the strip
// zooms onto it too), right-click to clear the focus and zoom back out, wheel
// to zoom around the pointer; Shift+wheel pans and Fit shows the whole run again.
import { useEffect, useRef, useState } from 'react';
import { TrajectoryLegend } from './TrajectoryLegend';
import {
  barLabel, batchFamily, formatDuration, toolFamily, toolTally, type ToolFamily, type TrajGroup, type Trajectory, type TrajRecord,
} from './trajectoryModel';

/**
 * One agent run drawn as a band across its lane, under its records. A run
 * Forge.Api's stop cut off carries where Forge noticed it and why.
 */
export interface OverviewRun {
  id: string;
  from: number;
  to: number;
  title: string;
  interruptedAt?: number | null;
  interruptedTitle?: string;
}

/** The hover text of an interrupted run's marker: what stopped it and when it last did anything. */
export function interruptTitle(i: NonNullable<TrajGroup['interrupted']>): string {
  const lines = [`Interrupted: ${i.reason}.`];
  if (i.lastEventAt !== null) lines.push(`Last activity at ${clock(i.lastEventAt)}.`);
  if (i.at !== null) lines.push(`Forge.Api was back at ${clock(i.at)} and closed the run; the scheduler dispatches a new one.`);
  lines.push('Nothing was recorded between the stop and the next run, so that stretch is empty.');
  return lines.join('\n');
}

export interface OverviewLane { key: string; label: string; records: TrajRecord[]; runs?: OverviewRun[] }

/**
 * The hover text of a run's band: how long it ran and, from Forge's turn
 * summary, how much of that was tool calls (with the longest ones) and how
 * much the model, then how many of its records are loaded here. Without a
 * summary it says the split is unknown rather than leaving the span silent.
 */
export function runTitle(label: string, g: TrajGroup, loaded: TrajRecord[]): string {
  const from = g.startedAt ?? 0;
  const to = g.endedAt ?? from;
  const lines = [`${label} run · ${formatDuration(to - from)}`];
  const t = g.timing;
  if (t) {
    const pct = (ms: number) => (t.durationMs > 0 ? ` (${Math.round((100 * ms) / t.durationMs)}%)` : '');
    lines.push(`${t.toolCalls} tool calls: ${formatDuration(t.toolMs)} inside them${pct(t.toolMs)}`);
    lines.push(`model reading, reasoning and writing: ${formatDuration(t.modelMs)}${pct(t.modelMs)}`);
    for (const c of t.longest) lines.push(`  ${formatDuration(c.ms)} ${c.tool}: ${c.input.slice(0, 100)}`);
  } else {
    lines.push('no time summary for this run (Forge records one per generator turn)');
  }
  const tools = loaded.filter((r) => r.kind === 'tool').length;
  const known = t?.toolCalls ?? null;
  if (known !== null && tools < known) {
    lines.push(`${tools} of its ${known} tool calls are loaded here; the rest are not loaded or were evicted`);
  } else {
    lines.push(`${loaded.length} of its records are loaded here`);
  }
  return lines.join('\n');
}

interface Props {
  traj: Trajectory;
  lanes: OverviewLane[];
  focus: { from: number; to: number } | null;
  selectedId: string | null;
  onFocus: (focus: { from: number; to: number } | null) => void;
  onSelect: (id: string) => void;
}

type Range = { from: number; to: number };

// Each lane has two rows: a thin one for the model's own time (waiting,
// reasoning, reply) above the main one for tool calls and Forge's steps.
// Splitting them means a model colour never has to be told apart from a
// tool colour by hue alone.
const LANE_H = 26;
const MODEL_Y = 2;
const MODEL_H = 5;
const MAIN_Y = 9;
const MAIN_H = 15;
/** A bar narrower than this share of the strip is too narrow to carry its label. */
const LABEL_MIN_FRACTION = 0.035;
const W = 1000;
const FAMILIES: ToolFamily[] = ['shell', 'read', 'edit', 'other'];
const MIN_BAR = 1.2;
const MIN_SPAN = 1000;

function clock(ms: number): string {
  return new Date(ms).toLocaleTimeString();
}

function barTitle(r: TrajRecord): string {
  const parts = [`#${r.index} ${r.title}`, r.startedAt !== null ? `started ${clock(r.startedAt)}` : '', `took ${formatDuration(r.durationMs)}`];
  if (r.kind === 'assistant' && r.startedAt !== null && r.firstOutputAt != null) {
    parts.push(`waited ${formatDuration(r.firstOutputAt - r.startedAt)} for the model`);
  }
  if (r.activity) parts.push(r.kind === 'gate' ? `${r.activity} gate` : `${r.activity} run`);
  if (r.status === 'running') parts.push('still running, no result yet');
  if (r.cutOff) parts.push(`cut off, never returned: ${r.cutOff}`);
  if (r.preview) parts.push(r.preview.slice(0, 120));
  return parts.filter(Boolean).join(' · ');
}

/** Hover text of the span the model spent writing a batch of tool calls. */
export function writingTitle(r: TrajRecord): string {
  const b = r.writingBatch!;
  const calls = b.calls === 1 ? '1 tool call' : `${b.calls} tool calls`;
  return [
    `Writing ${calls} (${toolTally(b.tools)}) · ${formatDuration(b.to - r.writingFrom!)}`,
    `from ${clock(r.writingFrom!)} to ${clock(b.to)}`,
    'The model streams no output while it writes a call\'s arguments; the call is recorded only when they are complete.',
  ].join('\n');
}

/** Zoom by `factor` around the fraction `fx` of the visible range, kept inside the full range. */
export function zoomRange(view: Range, full: Range, fx: number, factor: number): Range | null {
  const span = view.to - view.from;
  const next = Math.max(span * factor, MIN_SPAN);
  if (next >= full.to - full.from) return null;
  const anchor = view.from + fx * span;
  return panRange({ from: anchor - fx * next, to: anchor - fx * next + next }, full, 0);
}

/** Share of the focused span shown on each side of it, so the band's edges stay in view. */
const FOCUS_MARGIN = 0.05;

/**
 * The visible range that zooms onto a focused interval: the interval plus a
 * small margin each side, at least one second, kept inside the full range.
 * Null when that would show the whole run anyway.
 */
export function focusView(focus: Range, full: Range): Range | null {
  const width = focus.to - focus.from;
  const next = Math.max(width + 2 * width * FOCUS_MARGIN, MIN_SPAN);
  if (next >= full.to - full.from) return null;
  const mid = (focus.from + focus.to) / 2;
  return panRange({ from: mid - next / 2, to: mid + next / 2 }, full, 0);
}

/** Shift the visible range by `shift` ms, kept inside the full range. */
export function panRange(view: Range, full: Range, shift: number): Range {
  const span = view.to - view.from;
  const from = Math.min(Math.max(view.from + shift, full.from), full.to - span);
  return { from, to: from + span };
}

export function TrajectoryOverview({ traj, lanes, focus, selectedId, onFocus, onSelect }: Props): JSX.Element {
  const svgRef = useRef<SVGSVGElement | null>(null);
  const [drag, setDrag] = useState<{ x0: number; x1: number; moved: boolean } | null>(null);
  const [view, setView] = useState<Range | null>(null);
  const [legendOpen, setLegendOpen] = useState(false);
  const hasData = traj.startedAt !== null && traj.endedAt !== null && lanes.length > 0;
  const full: Range = hasData
    ? { from: traj.startedAt!, to: Math.max(traj.endedAt!, traj.startedAt! + MIN_SPAN) }
    : { from: 0, to: MIN_SPAN };
  const fullRef = useRef(full);
  fullRef.current = full;

  // React's onWheel is passive, so the page would scroll; zoom needs a native listener.
  useEffect(() => {
    const el = svgRef.current;
    if (!el) return undefined;
    const onWheel = (ev: WheelEvent) => {
      ev.preventDefault();
      const box = el.getBoundingClientRect();
      if (box.width === 0) return;
      const fx = Math.min(Math.max((ev.clientX - box.left) / box.width, 0), 1);
      setView((cur) => {
        const f = fullRef.current;
        const v = cur ?? f;
        if (ev.shiftKey || Math.abs(ev.deltaX) > Math.abs(ev.deltaY)) {
          if (!cur) return null;
          const delta = ev.deltaX !== 0 ? ev.deltaX : ev.deltaY;
          return panRange(v, f, (delta / box.width) * (v.to - v.from));
        }
        return zoomRange(v, f, fx, ev.deltaY > 0 ? 1.25 : 0.8);
      });
    };
    el.addEventListener('wheel', onWheel, { passive: false });
    return () => el.removeEventListener('wheel', onWheel);
  }, [hasData]);

  // A focus zooms the strip onto its interval; clearing it (right-click or the
  // focus chip) shows the whole run again. Wheel and pan still work after.
  const hadFocus = useRef(focus !== null);
  useEffect(() => {
    if (focus) setView(focusView(focus, fullRef.current));
    else if (hadFocus.current) setView(null);
    hadFocus.current = focus !== null;
  }, [focus?.from, focus?.to]);

  if (!hasData) {
    return <div className="traj-overview traj-overview--empty">No timing data yet.</div>;
  }
  const dom = view ?? full;
  const span = dom.to - dom.from;
  const x = (t: number) => ((t - dom.from) / span) * W;
  const tAt = (fx: number) => dom.from + (Math.min(Math.max(fx, 0), W) / W) * span;
  const height = lanes.length * LANE_H + 4;

  const toViewX = (clientX: number): number => {
    const box = svgRef.current?.getBoundingClientRect();
    if (!box || box.width === 0) return 0;
    return ((clientX - box.left) / box.width) * W;
  };

  const runs: JSX.Element[] = [];
  const bars: JSX.Element[] = [];
  // Words on long calls, test and build runs and gates. HTML over the plot:
  // the SVG stretches to the strip's width, which would distort SVG text.
  const labels: Array<{ id: string; left: number; width: number; top: number; text: string; cls: string }> = [];
  // A call with no result yet is drawn up to the latest event, not as a tick.
  const now = traj.endedAt;
  // The selected record's span, highlighted across every lane so it is easy to find.
  const sel: { mark: { from: number; to: number; lane: number } | null } = { mark: null };
  lanes.forEach((lane, li) => {
    const y = li * LANE_H + MAIN_Y;
    const h = MAIN_H;
    const my = li * LANE_H + MODEL_Y;
    for (const run of lane.runs ?? []) {
      if (run.to < dom.from || run.from > dom.to) continue;
      runs.push(
        <rect key={run.id} className="traj-run" x={x(run.from)} y={li * LANE_H + 1} width={Math.max(x(run.to) - x(run.from), MIN_BAR)} height={LANE_H - 2}>
          <title>{run.title}</title>
        </rect>,
      );
      // Forge.Api stopped under this run: a dashed stop line through every
      // lane (the stop halted them all) and a word in the run's own lane.
      const ia = run.interruptedAt;
      if (ia != null && ia >= dom.from && ia <= dom.to) {
        const ix = x(ia);
        runs.push(
          <g key={`${run.id}:interrupt`} className="traj-interrupt-mark">
            <title>{run.interruptedTitle}</title>
            <line className="traj-interrupt-mark__line" x1={ix} x2={ix} y1={0} y2={height} />
            <rect className="traj-interrupt-mark__hit" x={ix - 4} y={li * LANE_H} width={8} height={LANE_H} />
          </g>,
        );
        labels.push({
          id: `${run.id}:interrupt`, left: Math.min(ix, W * 0.9) / W, width: 0.1, top: li * LANE_H + MAIN_Y,
          text: 'interrupted', cls: ' is-interrupt',
        });
      }
    }
    for (const r of lane.records) {
      const start = r.startedAt ?? r.endedAt;
      if (start === null) continue;
      const end = r.endedAt ?? (r.kind === 'tool' && r.status === 'running' && now !== null ? Math.max(now, start) : start);
      const selected = r.id === selectedId;
      if (selected) sel.mark = { from: r.writingBatch ? r.writingFrom! : start, to: end, lane: li };
      if (r.writingBatch && r.writingFrom != null && r.writingBatch.to >= dom.from && r.writingFrom <= dom.to) {
        bars.push(
          <rect
            key={`${r.id}:writing`}
            className={`traj-bar traj-seg traj-seg--writing traj-seg--writing-${batchFamily(r.writingBatch.tools)}${selected ? ' is-selected' : ''}`}
            x={x(r.writingFrom)} y={y} width={Math.max(x(r.writingBatch.to) - x(r.writingFrom), MIN_BAR)} height={h}
            onClick={(ev) => { ev.stopPropagation(); onSelect(r.id); }}
          >
            <title>{writingTitle(r)}</title>
          </rect>,
        );
      }
      if (end < dom.from || start > dom.to) continue;
      const family = r.kind === 'tool' ? ` traj-tool--${toolFamily(r.toolName)}` : '';
      const common = {
        className: `traj-bar traj-bar--${r.kind}${family}${r.status ? ` is-${r.status}` : ''}${r.cutOff ? ' is-cutoff' : ''}${selected ? ' is-selected' : ''}`,
        onClick: (ev: React.MouseEvent) => { ev.stopPropagation(); onSelect(r.id); },
      };
      if (r.kind === 'assistant') {
        const first = r.firstOutputAt ?? start;
        const reply = r.replyAt ?? end;
        const segs: Array<[number, number, string]> = [
          [start, first, 'wait'], [first, reply, 'think'], [reply, end, 'reply'],
        ];
        bars.push(
          <g key={r.id} {...common}>
            <title>{barTitle(r)}</title>
            {segs.filter(([a, b]) => b > a).map(([a, b, part]) => (
              <rect key={part} className={`traj-seg traj-seg--${part}`} x={x(a)} y={my} width={Math.max(x(b) - x(a), MIN_BAR)} height={MODEL_H} />
            ))}
            {segs.every(([a, b]) => b <= a) && <rect className="traj-seg traj-seg--reply" x={x(start)} y={my} width={MIN_BAR} height={MODEL_H} />}
          </g>,
        );
        continue;
      }
      const instant = end <= start;
      bars.push(
        <rect key={r.id} {...common} x={x(start)} y={instant ? y - 1 : y} width={Math.max(x(end) - x(start), instant ? MIN_BAR : MIN_BAR * 1.5)} height={instant ? h + 2 : h}>
          <title>{barTitle(r)}</title>
        </rect>,
      );
      // Where the run ended under a call that never returned: a red stop line across the lane.
      if (r.cutOff) {
        bars.push(<line key={`${r.id}:cut`} className="traj-cutoff-mark" x1={x(end)} x2={x(end)} y1={li * LANE_H + 1} y2={li * LANE_H + LANE_H - 1} />);
      }
      const text = barLabel(r, now);
      const left = Math.max(x(start), 0);
      const right = Math.min(x(end), W);
      if (text && right - left >= W * LABEL_MIN_FRACTION) {
        labels.push({
          id: r.id, left: left / W, width: (right - left) / W, top: y, text,
          cls: `${r.cutOff ? ' is-cutoff' : ''}${r.status === 'running' ? ' is-running' : ''}`,
        });
      }
    }
  });

  const band = drag && drag.moved
    ? { a: Math.min(drag.x0, drag.x1), b: Math.max(drag.x0, drag.x1) }
    : focus ? { a: x(focus.from), b: x(focus.to) } : null;

  return (
    <div className="traj-overview">
      <div className="traj-overview__lanes">
        {lanes.map((l) => <div key={l.key} className="traj-overview__lane-label" style={{ height: LANE_H }} aria-hidden="true">{l.label}</div>)}
        <div className="traj-overview__actions">
          <button type="button" className="traj-btn" onClick={() => setLegendOpen(true)} aria-haspopup="dialog"
            title="What each colour, row and gap on the timeline means">Legend</button>
          {view && (
            <button type="button" className="traj-btn" onClick={() => setView(null)}>Fit</button>
          )}
        </div>
      </div>
      {legendOpen && <TrajectoryLegend onClose={() => setLegendOpen(false)} />}
      <div className="traj-overview__plot">
        <svg
          ref={svgRef}
          role="img"
          aria-label={`Timing overview from ${clock(dom.from)} to ${clock(dom.to)}, ${formatDuration(span)}. Drag to focus the ledger on an interval, right-click to clear it, wheel to zoom.`}
          viewBox={`0 0 ${W} ${height}`}
          preserveAspectRatio="none"
          height={height}
          onPointerDown={(ev) => {
            if (ev.button !== 0) return;
            const vx = toViewX(ev.clientX);
            setDrag({ x0: vx, x1: vx, moved: false });
          }}
          onPointerMove={(ev) => {
            if (!drag) return;
            const vx = toViewX(ev.clientX);
            const moved = drag.moved || Math.abs(vx - drag.x0) > 4;
            if (moved && !drag.moved) svgRef.current?.setPointerCapture(ev.pointerId);
            setDrag({ ...drag, x1: vx, moved });
          }}
          onPointerUp={() => {
            if (drag?.moved) onFocus({ from: tAt(Math.min(drag.x0, drag.x1)), to: tAt(Math.max(drag.x0, drag.x1)) });
            setDrag(null);
          }}
          onPointerCancel={() => setDrag(null)}
          onContextMenu={(ev) => { ev.preventDefault(); onFocus(null); }}
        >
          {lanes.map((l, li) => (
            <rect key={l.key} className="traj-lane" x={0} y={li * LANE_H} width={W} height={LANE_H} />
          ))}
          {traj.turns.filter((t) => t.startedAt !== null && t.startedAt >= dom.from && t.startedAt <= dom.to).map((t) => (
            <line key={t.id} className="traj-turn-line" x1={x(t.startedAt!)} x2={x(t.startedAt!)} y1={0} y2={height} />
          ))}
          <defs>
            {FAMILIES.map((f) => (
              <pattern key={f} id={`traj-hatch-${f}`} patternUnits="userSpaceOnUse" width="6" height="6" patternTransform="rotate(45)">
                <rect width="6" height="6" className="traj-hatch-bg" />
                <rect width="2.5" height="6" className={`traj-hatch-line traj-tool--${f}`} />
              </pattern>
            ))}
          </defs>
          {runs}
          {sel.mark && (() => {
            const m = sel.mark;
            if (m.to < dom.from || m.from > dom.to) return null;
            const mx = x(m.from);
            const mw = Math.max(x(m.to) - mx, 2);
            return (
              <g className="traj-select-mark" aria-hidden="true">
                <rect className="traj-select-mark__band" x={mx} y={0} width={mw} height={height} />
                <rect className="traj-select-mark__lane" x={mx} y={m.lane * LANE_H} width={mw} height={LANE_H} />
                <line className="traj-select-mark__edge" x1={mx} x2={mx} y1={0} y2={height} />
                <line className="traj-select-mark__edge" x1={mx + mw} x2={mx + mw} y1={0} y2={height} />
              </g>
            );
          })()}
          {bars}
          {band &&<rect className="traj-focus-band" x={band.a} y={0} width={Math.max(band.b - band.a, MIN_BAR)} height={height} />}
        </svg>
        <div className="traj-overview__labels" style={{ height }} aria-hidden="true">
          {labels.map((l) => (
            <span key={l.id} className={`traj-bar-label${l.cls}`}
              style={{ left: `${l.left * 100}%`, maxWidth: `${l.width * 100}%`, top: l.top, height: MAIN_H }}>
              {l.text}
            </span>
          ))}
        </div>
        <div className="traj-overview__axis" aria-hidden="true">
          <span>{clock(dom.from)}</span>
          {/* A turn label near either end would sit on the clock labels there. */}
          {traj.turns.filter((t) => t.startedAt !== null && t.iter !== null && x(t.startedAt) > W * 0.08 && x(t.startedAt) < W * 0.92).map((t) => (
            <span key={t.id} className="traj-overview__turn" style={{ left: `${(x(t.startedAt!) / W) * 100}%` }}>it {t.iter}</span>
          ))}
          <span>{clock(dom.to)}</span>
        </div>
      </div>
    </div>
  );
}