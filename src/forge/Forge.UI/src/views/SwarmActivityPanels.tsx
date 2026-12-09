import { Fragment, useMemo, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { avatarFor } from '@/agentAvatar';
import {
  fmtDuration, fmtTokens, fmtUsd, gradeTone, sinceText, storyLink,
  type SwarmActiveWork, type SwarmAgentStats, type SwarmRubric,
} from './swarmActivity';
import '@/styles/swarm-activity.css';

const KIND_LABEL: Record<string, string> = { stage: 'Stage', 'plan-doc': 'Plan doc', 'work-item': 'Work item' };

/** Crews at work right now: one card per piece of work, with who holds it and where it belongs. */
export function ActiveWorkLane({ active, now }: { active: SwarmActiveWork[]; now: number }) {
  const navigate = useNavigate();
  return (
    <div className="swarm-role-section">
      <div className="swarm-role-head">
        <span className="name">Working now</span>
        <span className="meta">· crews holding a stage, plan document or work item</span>
        <span className="swarm-role-pill arch">{active.length}</span>
      </div>
      {active.length === 0 ? (
        <div className="sa-empty">No crew is holding any work right now.</div>
      ) : (
        <div className="sa-active-grid">
          {active.map((w) => {
            const link = storyLink(w.context);
            return (
              <button
                key={w.workItemId}
                type="button"
                className="sa-active-card"
                disabled={!link}
                onClick={() => link && navigate(link)}
                title={link ? 'Open in the story view' : w.workItemId}
              >
                <div className="sa-active-top">
                  <span className="sa-kind">{KIND_LABEL[w.context.kind] ?? w.context.kind}</span>
                  <span className="sa-elapsed" title={`since ${new Date(w.since).toLocaleString()}`}>{sinceText(w.since, now)}</span>
                </div>
                <div className="sa-active-title">{w.context.title}</div>
                <div className="sa-active-where">
                  {w.context.storyTitle && <span>{w.context.storyTitle}</span>}
                  {w.context.repoId && <span className="sa-chip">{w.context.repoId}</span>}
                  <span className="sa-chip">{w.context.productName}</span>
                </div>
                <div className="sa-crew">
                  {w.agents.map((a) => {
                    const img = avatarFor(a.agentId, a.name);
                    return (
                      <span key={`${a.agentId}-${a.role}`} className="sa-crew-member" title={`${a.name} · ${a.role}${a.crewName ? ` · ${a.crewName}` : ''}`}>
                        {img ? <img src={img} alt="" /> : <span className="sa-mono">{a.agentId}</span>}
                        <span className="sa-crew-name">{a.name}</span>
                        <span className={`sa-role sa-role-${a.role}`}>{a.role === 'generator' ? 'gen' : a.role === 'evaluator' ? 'eval' : a.role}</span>
                      </span>
                    );
                  })}
                </div>
                <div className="sa-active-foot">
                  <span>{w.iter != null ? `iter ${w.iter}` : 'iter —'}</span>
                  <span>{w.lastScore != null ? `last score ${w.lastScore}` : 'not scored yet'}</span>
                  <span>{fmtTokens(w.inputTokens + w.outputTokens)} tok</span>
                  <span>{fmtUsd(w.costUsd)}</span>
                </div>
              </button>
            );
          })}
        </div>
      )}
    </div>
  );
}

export function RubricBadge({ rubric }: { rubric: SwarmRubric }) {
  const tone = gradeTone(rubric.grade);
  return (
    <span className={`sa-grade sa-grade-${tone}`} title={rubric.score == null ? 'Not enough scored iterations in this period' : `Rubric ${rubric.score}/100 (${rubric.basis})`}>
      {rubric.score == null ? '—' : <>{rubric.grade}<span className="sa-grade-num">{rubric.score}</span></>}
    </span>
  );
}

function RubricBreakdown({ rubric }: { rubric: SwarmRubric }) {
  const sides = (['generator', 'evaluator'] as const).filter((s) => rubric.parts.some((p) => p.side === s));
  return (
    <div className="sa-rubric">
      {rubric.score == null && (
        <div className="sa-rubric-note">Not graded: fewer than 3 scored iterations on either side in this period. The evidence so far:</div>
      )}
      {sides.map((side) => (
        <div key={side} className="sa-rubric-side">
          <div className="sa-rubric-side-head">As {side}</div>
          {rubric.parts.filter((p) => p.side === side).map((p) => (
            <div key={`${side}-${p.key}`} className="sa-rubric-row">
              <span className="sa-rubric-label">{p.label}<span className="sa-rubric-weight">{Math.round(p.weight * 100)}%</span></span>
              <span className="sa-rubric-bar"><span style={{ width: `${p.score ?? 0}%` }} data-empty={p.score == null || undefined} /></span>
              <span className="sa-rubric-score">{p.score ?? '—'}</span>
              <span className="sa-rubric-detail">{p.detail}</span>
            </div>
          ))}
        </div>
      ))}
    </div>
  );
}

type SortKey = 'rubric' | 'time' | 'tokens' | 'cost' | 'score' | 'runs';

/** Every agent that did anything in the period: time on task, tokens, spend, scores and the generated rubric. */
export function AgentLeaderboard({ agents, periodLabel }: { agents: SwarmAgentStats[]; periodLabel: string }) {
  const [sort, setSort] = useState<SortKey>('rubric');
  const [open, setOpen] = useState<string | null>(null);
  const rows = useMemo(() => {
    const key = (a: SwarmAgentStats): number => {
      switch (sort) {
        case 'time': return a.activeSeconds;
        case 'tokens': return a.inputTokens + a.outputTokens;
        case 'cost': return a.costUsd;
        case 'score': return a.avgScore ?? -1;
        case 'runs': return a.runs;
        default: return a.rubric.score ?? -1;
      }
    };
    return agents
      .filter((a) => a.runs > 0 || a.invocations > 0 || a.iterations > 0)
      .sort((x, y) => key(y) - key(x) || y.activeSeconds - x.activeSeconds);
  }, [agents, sort]);
  const totals = useMemo(() => rows.reduce(
    (t, a) => ({ seconds: t.seconds + a.activeSeconds, tokens: t.tokens + a.inputTokens + a.outputTokens, cost: t.cost + a.costUsd }),
    { seconds: 0, tokens: 0, cost: 0 },
  ), [rows]);

  const Th = ({ k, children, num }: { k: SortKey; children: string; num?: boolean }) => (
    <th className={num ? 'num' : undefined}>
      <button type="button" className={sort === k ? 'active' : undefined} onClick={() => setSort(k)}>{children}{sort === k ? ' ▾' : ''}</button>
    </th>
  );

  return (
    <div className="swarm-role-section">
      <div className="swarm-role-head">
        <span className="name">Who worked</span>
        <span className="meta">· {periodLabel.toLowerCase()} · {rows.length} agent(s) · {fmtDuration(totals.seconds)} on task · {fmtTokens(totals.tokens)} tokens · {fmtUsd(totals.cost)}</span>
      </div>
      {rows.length === 0 ? (
        <div className="sa-empty">No agent worked in this period.</div>
      ) : (
        <div className="sa-table-wrap">
          <table className="sa-table">
            <thead>
              <tr>
                <th>Agent</th>
                <th>Crew</th>
                <Th k="runs" num>Runs</Th>
                <th className="num">Stories</th>
                <th>Products</th>
                <Th k="time" num>Time</Th>
                <Th k="tokens" num>Tokens in / out</Th>
                <Th k="cost" num>Cost</Th>
                <Th k="score" num>Avg score</Th>
                <th className="num">Pass</th>
                <Th k="rubric">Rubric</Th>
              </tr>
            </thead>
            <tbody>
              {rows.map((a) => {
                const img = avatarFor(a.agentId, a.name);
                const expanded = open === a.agentId;
                return (
                  <Fragment key={a.agentId}>
                    <tr className={expanded ? 'open' : undefined} onClick={() => setOpen(expanded ? null : a.agentId)}>
                      <td>
                        <span className="sa-agent">
                          {img ? <img src={img} alt="" /> : <span className="sa-mono">{a.agentId}</span>}
                          <span>
                            <span className="sa-agent-name">{a.name}</span>
                            <span className="sa-agent-sub">{a.agentId} · {a.role}{a.currentWorkItemIds.length > 0 ? ' · working' : ''}</span>
                          </span>
                        </span>
                      </td>
                      <td>{a.crewName ?? '—'}</td>
                      <td className="num">{a.runs}</td>
                      <td className="num">{a.stories}</td>
                      <td>{a.products.join(', ') || '—'}</td>
                      <td className="num">{fmtDuration(a.activeSeconds)}</td>
                      <td className="num">{fmtTokens(a.inputTokens)} / {fmtTokens(a.outputTokens)}</td>
                      <td className="num">{fmtUsd(a.costUsd)}</td>
                      <td className="num">{a.avgScore ?? '—'}</td>
                      <td className="num">{a.passRate == null ? '—' : `${Math.round(a.passRate * 100)}%`}</td>
                      <td><RubricBadge rubric={a.rubric} /></td>
                    </tr>
                    {expanded && (
                      <tr className="sa-detail-row">
                        <td colSpan={11}>
                          <RubricBreakdown rubric={a.rubric} />
                          <div className="sa-detail-facts">
                            {a.invocations} model call(s) · {a.iterations} scored iteration(s) · {a.workItems} item(s) · {fmtTokens(a.cacheReadTokens)} cache-read tokens
                            {a.lastActiveAt ? ` · last active ${new Date(a.lastActiveAt).toLocaleString()}` : ''}
                          </div>
                        </td>
                      </tr>
                    )}
                  </Fragment>
                );
              })}
            </tbody>
          </table>
        </div>
      )}
    </div>
  );
}
