// The record inspector of the trajectory view: Summary, Input, Output,
// Thinking, Timing and Raw for the selected record. The live transcript
// stream clips long prompt and tool fields to 320 characters, so when a
// record's events carry that marker the inspector fetches the full events
// and rebuilds the record from them.
import { Fragment, useEffect, useMemo, useState } from 'react';
import { forgeApi } from '@/api/forgeApi';
import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import { LogAttachmentChip } from '@/views/conversation/TranscriptLine';
import { buildTrajectory, formatDuration, prettyJson, toolFamily, toolTally, type TrajRecord } from './trajectoryModel';

type Tab = 'summary' | 'input' | 'output' | 'thinking' | 'timing' | 'raw';

const TRUNCATION_MARK = '…[truncated ';

export function isClipped(r: TrajRecord): boolean {
  return r.kind !== 'assistant' && r.events.some((e) => JSON.stringify(e.payload ?? '').includes(TRUNCATION_MARK));
}

function clock(ms: number | null | undefined): string {
  return ms === null || ms === undefined ? '—' : new Date(ms).toLocaleTimeString(undefined, { hour12: false }) + `.${String(ms % 1000).padStart(3, '0')}`;
}

const KIND_LABEL: Record<TrajRecord['kind'], string> = {
  prompt: 'Prompt', context: 'Context', assistant: 'Answer', tool: 'Tool call', gate: 'Gate', bookkeeping: 'Forge bookkeeping', verdict: 'Verdict', event: 'Event', worktree: 'Worktree tick',
};

// `offLedger` says why a record picked from the swimlanes has no row in the
// steps list. Its number then counts from the start of the run, not from the
// loaded window the list numbers, so it is not shown.
export function TrajectoryInspector(props: { record: TrajRecord; workItemId: string; onClose: () => void; offLedger?: string | null }): JSX.Element {
  const { workItemId, onClose, offLedger } = props;
  const [full, setFull] = useState<{ id: string; record: TrajRecord; events: TaskTranscriptEvent[] } | null>(null);
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  const clipped = isClipped(props.record);

  useEffect(() => {
    setLoadError(null);
    if (!clipped || full?.id === props.record.id) return;
    let cancelled = false;
    setLoading(true);
    void Promise.all(props.record.events.map((e) => forgeApi.getWorkItemTranscriptEvent(workItemId, e.id)))
      .then((rows) => {
        if (cancelled) return;
        const events = rows.map((r) => ({ ...r, payload: r.payload as unknown })) as TaskTranscriptEvent[];
        const rebuilt = buildTrajectory(events).records.find((r) => r.id === props.record.id);
        if (rebuilt) setFull({ id: props.record.id, record: rebuilt, events });
      })
      .catch((e: unknown) => { if (!cancelled) setLoadError(e instanceof Error ? e.message : 'could not load the full record'); })
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [props.record.id, clipped, workItemId]); // eslint-disable-line react-hooks/exhaustive-deps

  const fullMatches = full?.id === props.record.id;
  const record: TrajRecord = fullMatches
    ? { ...props.record, input: full!.record.input, output: full!.record.output, thinking: full!.record.thinking }
    : props.record;
  const rawEvents = fullMatches ? full!.events : props.record.events;

  const tabs = useMemo(() => {
    const t: Array<{ key: Tab; label: string }> = [{ key: 'summary', label: 'Summary' }];
    if (record.input) t.push({ key: 'input', label: 'Input' });
    if (record.output) t.push({ key: 'output', label: 'Output' });
    if (record.thinking) t.push({ key: 'thinking', label: 'Thinking' });
    t.push({ key: 'timing', label: 'Timing' }, { key: 'raw', label: 'Raw' });
    return t;
  }, [record.input, record.output, record.thinking]);
  const [tab, setTab] = useState<Tab>('summary');
  const active = tabs.some((t) => t.key === tab) ? tab : 'summary';

  const timing: Array<[string, string]> = [['Started', clock(record.startedAt)]];
  if (record.kind === 'assistant') {
    if (record.firstOutputAt != null && record.startedAt !== null) {
      timing.push(['First output', `${clock(record.firstOutputAt)} (waited ${formatDuration(record.firstOutputAt - record.startedAt)} for the model)`]);
    }
    if (record.replyAt != null && record.firstOutputAt != null) {
      timing.push(['Reply began', `${clock(record.replyAt)} (after ${formatDuration(record.replyAt - record.firstOutputAt)} of reasoning)`]);
    }
  }
  // A call is recorded only when the model has written all its arguments.
  const writtenMs = record.writingFrom != null && record.startedAt !== null ? record.startedAt - record.writingFrom : null;
  const writtenText = writtenMs === null ? null
    : `${formatDuration(writtenMs)}${record.writingBatch && record.writingBatch.calls > 1
      ? ` · ${record.writingBatch.calls} calls written together (${toolTally(record.writingBatch.tools)})` : ''}`;
  if (writtenText) timing.unshift(['Writing began', `${clock(record.writingFrom)} (the model wrote the call for ${writtenText})`]);
  timing.push(['Ended', clock(record.endedAt)], ['Duration', formatDuration(record.durationMs)]);

  const body = (() => {
    switch (active) {
      case 'input': return prettyJson(record.input) ?? '';
      case 'output': return prettyJson(record.output) ?? '';
      case 'thinking': return record.thinking ?? '';
      case 'raw': return rawEvents.map((e) => JSON.stringify(e, null, 2)).join('\n\n');
      default: return '';
    }
  })();

  return (
    <section className="traj-inspector" aria-label={offLedger ? `Record: ${record.title}` : `Record #${record.index}`}>
      <div className="traj-inspector__head">
        <span className={`traj-kind traj-kind--${record.kind}${record.kind === 'tool' ? ` traj-tool--${toolFamily(record.toolName)}` : ''}`}>{KIND_LABEL[record.kind]}</span>
        <span className="traj-inspector__title">{offLedger ? record.title : `#${record.index} ${record.title}`}</span>
        {record.status && <span className={`traj-status traj-status--${record.status}`} title={record.cutOff ? `Never returned: ${record.cutOff}` : undefined}>{record.cutOff ? 'cut off' : record.status}</span>}
        <span className="traj-inspector__dur">{formatDuration(record.durationMs)}</span>
        <button type="button" className="traj-btn" onClick={onClose} aria-label="Close the inspector">✕</button>
      </div>
      {offLedger && <div className="traj-inspector__note" role="status">{offLedger}</div>}
      {(loading || loadError || (clipped && !fullMatches)) && (
        <div className="traj-inspector__note" role="status">
          {loading ? 'Loading the full record…' : loadError ? `Showing the clipped record: ${loadError}` : 'Showing the clipped record.'}
        </div>
      )}
      <div className="traj-inspector__tabs">
        <div role="tablist" aria-label="Record details" className="traj-inspector__tablist">
          {tabs.map((t) => (
            <button key={t.key} type="button" role="tab" aria-selected={active === t.key}
              className={`traj-tab${active === t.key ? ' is-active' : ''}`} onClick={() => setTab(t.key)}>
              {t.label}
            </button>
          ))}
        </div>
        {body && (
          <button type="button" className="traj-btn traj-inspector__copy"
            onClick={() => { void navigator.clipboard?.writeText(body); }}>Copy</button>
        )}
      </div>
      <div className="traj-inspector__body" role="tabpanel" tabIndex={0} aria-label={tabs.find((t) => t.key === active)?.label}>
        {active === 'summary' && (
          <>
            <dl className="traj-facts">
              <dt>Kind</dt><dd>{KIND_LABEL[record.kind]}{record.toolName ? ` · ${record.toolName}` : ''}</dd>
              {record.agentId && <><dt>Agent</dt><dd>{record.agentId}{record.role ? ` (${record.role})` : ''}</dd></>}
              <dt>Started</dt><dd>{clock(record.startedAt)}</dd>
              <dt>Duration</dt><dd>{formatDuration(record.durationMs)}</dd>
              {writtenText && <><dt>Writing</dt><dd>{writtenText}</dd></>}
              {record.kind === 'tool' && record.input && (!clipped || fullMatches) && (
                <><dt>Arguments</dt><dd>{record.input.length.toLocaleString()} chars</dd></>
              )}
              {record.children.length > 0 && <><dt>Nested calls</dt><dd>{record.children.length}</dd></>}
            </dl>
            {record.logUrl && record.events[0] && <div className="traj-inspector__log"><LogAttachmentChip evt={record.events[record.events.length - 1]} /></div>}
            {record.kind === 'tool' && record.input && <><h3>Call</h3><pre className="traj-pre">{record.preview || prettyJson(record.input)}</pre></>}
            {(record.output || record.thinking || record.input) && (
              <>
                <h3>{record.output ? (record.kind === 'tool' ? 'Result' : 'Output') : record.thinking ? 'Thinking' : 'Input'}</h3>
                <pre className="traj-pre">{clip(record.output ?? record.thinking ?? record.input ?? '')}</pre>
              </>
            )}
          </>
        )}
        {active === 'timing' && (
          <dl className="traj-facts">
            {timing.map(([k, v]) => <Fragment key={k}><dt>{k}</dt><dd>{v}</dd></Fragment>)}
          </dl>
        )}
        {active !== 'summary' && active !== 'timing' && <pre className="traj-pre">{body}</pre>}
      </div>
    </section>
  );
}

function clip(s: string, max = 4000): string {
  return s.length > max ? `${s.slice(0, max)}\n… (${(s.length - max).toLocaleString()} more characters in the tab above)` : s;
}