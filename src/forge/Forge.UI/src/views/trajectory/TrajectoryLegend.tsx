// The timeline's legend: what each row, colour, hatch and gap means. A
// native modal <dialog>, so the browser centres it on both axes, traps
// focus and closes it on Escape; it stays inside the trajectory view in the
// DOM so it inherits the view's theme tokens. Each swatch draws with the
// same classes as the timeline's marks, so the legend cannot drift from them.
import { useEffect, useRef } from 'react';

interface Item { swatch: JSX.Element; label: string; detail: string }

const SW = 30;
const SH = 12;

function Swatch({ children }: { children: React.ReactNode }): JSX.Element {
  return <svg className="traj-legend__swatch" width={SW} height={SH} viewBox={`0 0 ${SW} ${SH}`} aria-hidden="true">{children}</svg>;
}

const bar = (className: string, thin = false) => (
  <Swatch><rect className={className} x={1} y={thin ? 4 : 1} width={SW - 2} height={thin ? 4 : SH - 2} /></Swatch>
);
const tick = (className: string) => (
  <Swatch><rect className={className} x={SW / 2 - 1} y={0} width={2} height={SH} /></Swatch>
);

const SECTIONS: Array<{ title: string; note?: string; items: Item[] }> = [
  {
    title: 'Model — the thin top row of an agent lane',
    items: [
      { swatch: bar('traj-seg traj-seg--wait', true), label: 'Waiting', detail: 'The model was asked and has not streamed anything yet.' },
      { swatch: bar('traj-seg traj-seg--think', true), label: 'Reasoning', detail: 'Streamed thinking.' },
      { swatch: bar('traj-seg traj-seg--reply', true), label: 'Reply', detail: 'Streamed answer text.' },
    ],
  },
  {
    title: 'Tool calls — the main row',
    note: 'Calls are coloured by what they do; the ledger\'s TOOL tags use the same colours.',
    items: [
      { swatch: bar('traj-bar--tool traj-tool--shell'), label: 'Shell', detail: 'powershell, bash: builds, tests, git and other commands.' },
      { swatch: bar('traj-bar--tool traj-tool--read'), label: 'Read & search', detail: 'view, grep, glob, rg.' },
      { swatch: bar('traj-bar--tool traj-tool--edit'), label: 'Edit & write', detail: 'edit, create, write, apply_patch.' },
      { swatch: bar('traj-bar--tool traj-tool--other'), label: 'Other tools', detail: 'Subagents, web fetches, MCP tools.' },
      { swatch: bar('traj-seg traj-seg--writing traj-seg--writing-edit'), label: 'Writing a call', detail: 'The model writing a call\'s arguments (a whole file for create). Nothing streams until the call is complete, so this would otherwise be blank. Hatched in the call\'s colour.' },
      { swatch: bar('traj-bar traj-bar--tool traj-tool--shell is-error'), label: 'Failed call', detail: 'A red outline over the call\'s own colour; the ledger marks it "failed".' },
      { swatch: <Swatch><rect className="traj-bar traj-bar--tool traj-tool--shell is-error is-cutoff" x={1} y={1} width={SW - 4} height={SH - 2} /><line className="traj-cutoff-mark" x1={SW - 2} x2={SW - 2} y1={0} y2={SH} /></Swatch>, label: 'Cut off', detail: 'The call never returned: its run ended first (the time limit, a failure or a cancel). Dashed red outline, a red line where the run ended, and "cut off" in the ledger.' },
      { swatch: <Swatch><line className="traj-interrupt-mark__line" x1={SW / 2} x2={SW / 2} y1={0} y2={SH} /></Swatch>, label: 'Interrupted', detail: 'Forge.Api stopped while the run was working (a restart). When it starts again, Forge closes the run: a dashed red line through every lane where it noticed, "interrupted" in the run\'s lane and in the ledger. Nothing is recorded until the scheduler dispatches the next run, so the stretch after the line is empty.' },
      { swatch: bar('traj-bar traj-bar--tool traj-tool--shell is-running'), label: 'Still running', detail: 'No result yet; drawn up to the latest event.' },
      { swatch: <Swatch><rect className="traj-bar traj-bar--tool traj-tool--shell" x={1} y={1} width={SW - 2} height={SH - 2} /></Swatch>, label: 'Labelled bar', detail: 'Test and build runs, gates, and any call of a minute or more carry a label: "tests · 7m 36s · cut off". The ledger tags them TEST or BUILD and underlines durations of a minute or more. A read_powershell that waits on an earlier command\'s shell takes that command\'s tag.' },
    ],
  },
  {
    title: 'Forge and context',
    items: [
      { swatch: bar('traj-bar--gate is-ok'), label: 'Gate passed ✓', detail: 'Build, test or pre-merge gate.' },
      { swatch: bar('traj-bar--gate is-error'), label: 'Gate failed ✕', detail: 'Its log is linked from the record.' },
      { swatch: bar('traj-bar--gate is-skipped'), label: 'Gate skipped', detail: 'Not run for this change.' },
      { swatch: bar('traj-bar--bookkeeping'), label: 'Forge bookkeeping', detail: 'Forge\'s own work between a verdict and the next iteration of a plan doc: committing the doc (including any wait for the repository\'s git lock) and reconciling the plan. The ledger tags it FORGE.' },
      { swatch: tick('traj-bar--verdict'), label: 'Verdict', detail: 'The evaluator\'s score and decision for the iteration.' },
      { swatch: tick('traj-bar--event'), label: 'Other step', detail: 'Prompt, memory, worktree tick or another Forge event.' },
      { swatch: <Swatch><rect className="traj-run" x={1} y={0} width={SW - 2} height={SH} /></Swatch>, label: 'Agent run', detail: 'From the run\'s start to its finish; hover it for the time split between tools and the model.' },
      { swatch: <Swatch><rect className="traj-select-mark__lane" x={1} y={0} width={SW - 2} height={SH} /><line className="traj-select-mark__edge" x1={1} x2={1} y1={0} y2={SH} /><line className="traj-select-mark__edge" x1={SW - 1} x2={SW - 1} y1={0} y2={SH} /></Swatch>, label: 'Selected', detail: 'The record open in the inspector, across every lane.' },
    ],
  },
];

export function TrajectoryLegend({ onClose }: { onClose: () => void }): JSX.Element {
  const ref = useRef<HTMLDialogElement | null>(null);
  useEffect(() => {
    const d = ref.current;
    if (d && !d.open) d.showModal();
  }, []);
  return (
    <dialog
      ref={ref}
      className="traj-legend"
      aria-labelledby="traj-legend-title"
      onClose={onClose}
      onClick={(ev) => { if (ev.target === ev.currentTarget) ref.current?.close(); }}
    >
      <div className="traj-legend__body">
        <header className="traj-legend__head">
          <h2 id="traj-legend-title">Timeline legend</h2>
          <button type="button" className="traj-btn" onClick={() => ref.current?.close()} aria-label="Close the legend">✕</button>
        </header>
        {SECTIONS.map((s) => (
          <section key={s.title} className="traj-legend__section">
            <h3>{s.title}</h3>
            {s.note && <p>{s.note}</p>}
            <dl>
              {s.items.map((i) => (
                <div key={i.label} className="traj-legend__item">
                  <dt>{i.swatch}<span>{i.label}</span></dt>
                  <dd>{i.detail}</dd>
                </div>
              ))}
            </dl>
          </section>
        ))}
        <section className="traj-legend__section">
          <h3>Empty stretches</h3>
          <dl>
            <div className="traj-legend__item">
              <dt><span>One lane empty</span></dt>
              <dd>That agent is not running; another lane is busy.</dd>
            </div>
            <div className="traj-legend__item">
              <dt><span>Every lane empty</span></dt>
              <dd>
                Forge is working but records no step yet: preparing the worktree and branch before the first
                prompt; committing, pushing, merging the base branch and opening the PR after a pass; or waiting
                for the next scheduler tick to start a review.
              </dd>
            </div>
          </dl>
        </section>
      </div>
    </dialog>
  );
}