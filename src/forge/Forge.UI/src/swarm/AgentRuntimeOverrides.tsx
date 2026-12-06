import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  forgeApi,
  type AgentOverride,
  type AgentOverrideInput,
  type AgentOverrideRole,
} from '@/api/forgeApi';
import { useTaskLive } from '@/realtime/useTaskLiveStore';
import { selectableModels, useModelCatalog } from '@/state/useModelCatalogStore';
import type { ModelInfo } from '@/types';

interface Props {
  /** Workstream (or plan-doc work item) whose generator / evaluator settings to edit. */
  workItemId: string;
}

const ROLES: AgentOverrideRole[] = ['generator', 'evaluator'];
const PROVIDERS = ['copilot', 'claude'] as const;
const EFFORTS = ['low', 'medium', 'high', 'xhigh', 'max'] as const;
const EMPTY: AgentOverrideInput = { backend: null, model: null, reasoningEffort: null };

/** Transcript events that mean the overrides (or what the loop ran with) changed. */
const OVERRIDE_EVENT_KINDS = new Set([
  'task.operator.agent-override',
  'task.operator.agent-runtime',
  'task.operator.agent-override-rejected',
]);

const ROLE_SHORT: Record<AgentOverrideRole, string> = { generator: 'Gen', evaluator: 'Eval' };

/** Catalog vendor that serves each provider's model ids. */
function vendorFor(provider: string): string {
  return provider === 'claude' ? 'anthropic' : 'copilot';
}

function toInput(row: AgentOverride | undefined): AgentOverrideInput {
  return { backend: row?.backend ?? null, model: row?.model ?? null, reasoningEffort: row?.reasoningEffort ?? null };
}

function sameInput(a: AgentOverrideInput, b: AgentOverrideInput): boolean {
  return a.backend === b.backend && a.model === b.model && a.reasoningEffort === b.reasoningEffort;
}

function isOverride(i: AgentOverrideInput): boolean {
  return i.backend !== null || i.model !== null || i.reasoningEffort !== null;
}

/** What one role will run with once the draft is applied, plus anything that blocks or qualifies it. */
interface RoleView {
  role: AgentOverrideRole;
  row: AgentOverride | undefined;
  draft: AgentOverrideInput;
  provider: string;
  switchesProvider: boolean;
  modelId: string | null;
  model: ModelInfo | undefined;
  invokeMode: string | null;
}

function viewOf(role: AgentOverrideRole, row: AgentOverride | undefined, draft: AgentOverrideInput, models: ModelInfo[]): RoleView {
  const defaultProvider = row?.defaultBackend ?? null;
  const provider = draft.backend ?? defaultProvider ?? 'copilot';
  const switchesProvider = draft.backend !== null && draft.backend !== defaultProvider;
  const modelId = draft.model ?? row?.defaultModel ?? null;
  return {
    role, row, draft, provider, switchesProvider, modelId,
    model: modelId ? models.find((m) => m.id === modelId) : undefined,
    invokeMode: switchesProvider ? (provider === 'claude' ? 'cli' : 'sdk') : (row?.defaultInvokeMode ?? null),
  };
}

/**
 * Overview tab — the provider, model and reasoning effort the generator and
 * the evaluator run with. Each dropdown starts on the crew default; changes
 * are applied together and take effect from the loop's next turn.
 *
 * Data source: GET/PUT /api/workstreams/{id}/agent-overrides. Re-fetched on
 * mount and whenever an override or runtime-change transcript event lands.
 */
export function AgentRuntimeOverrides({ workItemId }: Props) {
  const live = useTaskLive(workItemId);
  const transcript = live?.transcript ?? [];
  const models = useModelCatalog();

  const [rows, setRows] = useState<AgentOverride[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [drafts, setDrafts] = useState<Record<AgentOverrideRole, AgentOverrideInput>>({ generator: EMPTY, evaluator: EMPTY });
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  // Latest override-related event: drives refetch, and carries the most
  // recent reason the loop had to ignore an override.
  const { signature, rejection } = useMemo(() => {
    let count = 0;
    let last = '';
    let lastRejection: string | null = null;
    for (const e of transcript) {
      if (!OVERRIDE_EVENT_KINDS.has(e.kind)) continue;
      count++;
      last = String(e.id ?? e.kind);
      if (e.kind === 'task.operator.agent-override-rejected') {
        const reason = (e.payload as { reason?: unknown } | null)?.reason;
        lastRejection = typeof reason === 'string' ? reason : null;
      } else if (e.kind === 'task.operator.agent-override') {
        lastRejection = null;
      }
    }
    return { signature: `${count}:${last}`, rejection: lastRejection };
  }, [transcript]);

  useEffect(() => {
    let cancelled = false;
    forgeApi.fetchAgentOverrides(workItemId)
      .then((r) => { if (!cancelled) { setRows(r); setError(null); } })
      .catch((e: unknown) => { if (!cancelled) setError(e instanceof Error ? e.message : String(e)); })
      .finally(() => { if (!cancelled) setLoaded(true); });
    return () => { cancelled = true; };
  }, [workItemId, signature]);

  const rowOf = useCallback((role: AgentOverrideRole) => rows.find((r) => r.role === role), [rows]);
  // Keyed on the saved VALUES so a refetch that changes nothing (the loop
  // emits a runtime event every turn) does not wipe an edit in progress.
  const savedKey = JSON.stringify(ROLES.map((r) => toInput(rowOf(r))));
  const saved = useMemo(() => {
    const [g, e] = JSON.parse(savedKey) as AgentOverrideInput[];
    return { generator: g, evaluator: e };
  }, [savedKey]);

  // Adopt the server copy whenever it changes (applied here, or in another session).
  useEffect(() => { setDrafts(saved); }, [saved]);

  const views = useMemo(
    () => ROLES.map((role) => viewOf(role, rowOf(role), drafts[role], models)),
    [rowOf, drafts, models],
  );
  const [gen, ev] = views;
  const dirtyRoles = ROLES.filter((r) => !sameInput(drafts[r], saved[r]));

  // Blocking problems stop Apply; notes only qualify what will happen.
  const blockers: string[] = [];
  const notes: string[] = [];
  for (const v of views) {
    if (v.switchesProvider && v.draft.model === null) blockers.push(`${ROLE_SHORT[v.role]}: pick a ${v.provider} model — model ids differ between providers.`);
    if (v.switchesProvider) notes.push(`${ROLE_SHORT[v.role]} runs on ${v.provider} ${v.invokeMode?.toUpperCase()} without its cross-turn memory.`);
    if (v.draft.reasoningEffort !== null && v.provider === 'claude' && v.invokeMode === 'sdk') notes.push(`${ROLE_SHORT[v.role]}: effort is not sent on the Claude SDK runtime.`);
    if (v.draft.reasoningEffort !== null && v.model?.supportsReasoning === false) notes.push(`${ROLE_SHORT[v.role]}: ${v.model.id} does not report reasoning support.`);
  }
  if (gen.modelId && ev.modelId && gen.modelId.toLowerCase() === ev.modelId.toLowerCase()) {
    blockers.push('Generator and evaluator must run on different models.');
  }

  const setDraft = (role: AgentOverrideRole, patch: Partial<AgentOverrideInput>) =>
    setDrafts((d) => ({ ...d, [role]: { ...d[role], ...patch } }));

  const setProvider = (v: RoleView, value: string) => {
    const backend = value === '' ? null : value;
    const nextProvider = backend ?? v.row?.defaultBackend ?? 'copilot';
    // Model ids belong to one provider: drop a model the new provider does not serve.
    const current = v.draft.model ? models.find((m) => m.id === v.draft.model) : undefined;
    const keepModel = !!current && current.vendor === vendorFor(nextProvider);
    setDraft(v.role, { backend, model: keepModel ? v.draft.model : null });
  };

  const apply = async () => {
    setBusy(true);
    setError(null);
    // The server checks each role against the other's SAVED model, so when
    // both change, save first the role whose new model is free right now.
    const effective = (role: AgentOverrideRole, input: AgentOverrideInput) =>
      (input.model ?? rowOf(role)?.defaultModel ?? '').toLowerCase();
    const takesOthersSavedModel = (role: AgentOverrideRole) => {
      const other = role === 'generator' ? 'evaluator' : 'generator';
      return effective(role, drafts[role]) === effective(other, saved[other]);
    };
    const order = dirtyRoles.length === 2 && takesOthersSavedModel(dirtyRoles[0])
      ? [dirtyRoles[1], dirtyRoles[0]]
      : dirtyRoles;
    try {
      const next = [...rows];
      for (const role of order) {
        const r = await forgeApi.setAgentOverride(workItemId, role, drafts[role]);
        const i = next.findIndex((x) => x.role === role);
        if (i >= 0) next[i] = r; else next.push(r);
      }
      setRows(next);
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  const savedBy = views
    .filter((v) => isOverride(saved[v.role]) && v.row?.updatedAt)
    .map((v) => `${ROLE_SHORT[v.role]} set${v.row?.updatedBy ? ` by ${v.row.updatedBy}` : ''} ${new Date(v.row!.updatedAt!).toLocaleString()}`)
    .join(' · ');

  return (
    <section style={cardStyle} aria-label="Agent runtime">
      <header style={headerStyle}>
        <span style={titleStyle}>Runtime</span>
        <span style={hintStyle} title={savedBy || undefined}>
          {dirtyRoles.length > 0 ? 'unsaved changes' : 'changes apply from the next turn'}
        </span>
      </header>

      <div style={gridStyle}>
        {views.map((v) => {
          const other = v.role === 'generator' ? ev : gen;
          const overridden = isOverride(drafts[v.role]);
          const options = selectableModels(models, v.draft.model).filter((m) => m.vendor === vendorFor(v.provider));
          const defaultModel = v.row?.defaultModel ?? (loaded ? 'crew' : '…');
          return (
            <div key={v.role} style={{ display: 'contents' }}>
              <span style={roleStyle}>
                <span style={dotStyle(overridden)} aria-hidden />
                {ROLE_SHORT[v.role]}
              </span>
              <select
                value={v.draft.backend ?? ''}
                onChange={(e) => setProvider(v, e.target.value)}
                disabled={busy}
                style={selectStyle(v.draft.backend !== null)}
                aria-label={`${v.role} provider`}
              >
                <option value="">{v.row?.defaultBackend ?? 'crew'} · default</option>
                {PROVIDERS.map((p) => <option key={p} value={p}>{p}</option>)}
              </select>
              <select
                value={v.draft.model ?? ''}
                onChange={(e) => setDraft(v.role, { model: e.target.value === '' ? null : e.target.value })}
                disabled={busy}
                style={selectStyle(v.draft.model !== null)}
                aria-label={`${v.role} model`}
              >
                <option value="">{v.switchesProvider ? `choose a ${v.provider} model…` : `${defaultModel} · default`}</option>
                {options.map((m) => {
                  const taken = !!other.modelId && m.id.toLowerCase() === other.modelId.toLowerCase();
                  return (
                    <option key={m.id} value={m.id} disabled={taken}>
                      {m.displayName || m.id}{taken ? ` (${other.role})` : ''}
                    </option>
                  );
                })}
              </select>
              <select
                value={v.draft.reasoningEffort ?? ''}
                onChange={(e) => setDraft(v.role, { reasoningEffort: e.target.value === '' ? null : e.target.value })}
                disabled={busy}
                style={selectStyle(v.draft.reasoningEffort !== null)}
                aria-label={`${v.role} reasoning effort`}
              >
                <option value="">{v.row?.defaultReasoningEffort ?? v.model?.defaultReasoningEffort ?? 'auto'} · default</option>
                {EFFORTS.map((x) => <option key={x} value={x}>{x}</option>)}
              </select>
              <button
                type="button"
                onClick={() => setDrafts((d) => ({ ...d, [v.role]: EMPTY }))}
                disabled={busy || !overridden}
                style={iconButtonStyle(overridden)}
                title={overridden ? `Revert ${v.role} to the crew default` : 'Using the crew default'}
                aria-label={`Revert ${v.role} to the crew default`}
              >
                ↺
              </button>
            </div>
          );
        })}
      </div>

      {(blockers.length > 0 || notes.length > 0 || rejection || error) && (
        <ul style={notesStyle}>
          {error && <li style={noteStyle('var(--sc-red)')}>{error}</li>}
          {rejection && <li style={noteStyle('var(--sc-red)')}>Last turn ignored an override: {rejection}</li>}
          {blockers.map((b) => <li key={b} style={noteStyle('var(--sc-red)')}>{b}</li>)}
          {notes.map((n) => <li key={n} style={noteStyle('var(--sc-amber)')}>{n}</li>)}
        </ul>
      )}

      {dirtyRoles.length > 0 && (
        <footer style={footerStyle}>
          <button type="button" onClick={() => setDrafts(saved)} disabled={busy} style={ghostButtonStyle}>
            Discard
          </button>
          <button
            type="button"
            onClick={() => void apply()}
            disabled={busy || blockers.length > 0}
            style={applyButtonStyle(busy || blockers.length > 0)}
          >
            {busy ? 'Applying…' : 'Apply'}
          </button>
        </footer>
      )}
    </section>
  );
}

const cardStyle: React.CSSProperties = {
  maxWidth: 760,
  margin: '0 auto',
  border: '1px solid var(--sc-border-2)',
  borderRadius: 6,
  background: 'var(--sc-surface)',
  padding: '10px 12px',
  display: 'flex',
  flexDirection: 'column',
  gap: 8,
};

const headerStyle: React.CSSProperties = {
  display: 'flex',
  alignItems: 'baseline',
  justifyContent: 'space-between',
  gap: 12,
};

const titleStyle: React.CSSProperties = {
  fontFamily: 'var(--sc-font-display, monospace)',
  fontSize: 10,
  letterSpacing: '0.18em',
  textTransform: 'uppercase',
  color: 'var(--sc-text)',
};

const hintStyle: React.CSSProperties = {
  fontFamily: 'var(--sc-font-mono, monospace)',
  fontSize: 11,
  color: 'var(--sc-text)',
};

const gridStyle: React.CSSProperties = {
  display: 'grid',
  gridTemplateColumns: 'auto 160px minmax(180px, 1fr) 160px auto',
  alignItems: 'center',
  gap: '6px 8px',
};

const roleStyle: React.CSSProperties = {
  display: 'inline-flex',
  alignItems: 'center',
  gap: 6,
  minWidth: 44,
  fontFamily: 'var(--sc-font-display, monospace)',
  fontSize: 10,
  letterSpacing: '0.14em',
  textTransform: 'uppercase',
  color: 'var(--sc-text)',
};

function dotStyle(on: boolean): React.CSSProperties {
  return {
    width: 6,
    height: 6,
    borderRadius: '50%',
    background: on ? 'var(--sc-amber)' : 'transparent',
    border: `1px solid ${on ? 'var(--sc-amber)' : 'var(--sc-border-2)'}`,
    flex: 'none',
  };
}

function selectStyle(overridden: boolean): React.CSSProperties {
  return {
    width: '100%',
    height: 28,
    padding: '0 6px',
    fontFamily: 'var(--sc-font-mono, monospace)',
    fontSize: 12,
    color: 'var(--sc-text)',
    background: 'var(--sc-bg-2)',
    border: `1px solid ${overridden ? 'var(--sc-amber-d)' : 'var(--sc-border-2)'}`,
    borderRadius: 4,
    cursor: 'pointer',
  };
}

function iconButtonStyle(active: boolean): React.CSSProperties {
  return {
    width: 28,
    height: 28,
    display: 'inline-flex',
    alignItems: 'center',
    justifyContent: 'center',
    fontSize: 14,
    lineHeight: 1,
    color: 'var(--sc-text)',
    background: 'transparent',
    border: `1px solid ${active ? 'var(--sc-border-2)' : 'transparent'}`,
    borderRadius: 4,
    cursor: active ? 'pointer' : 'default',
    visibility: active ? 'visible' : 'hidden',
  };
}

const notesStyle: React.CSSProperties = {
  listStyle: 'none',
  margin: 0,
  padding: 0,
  display: 'flex',
  flexDirection: 'column',
  gap: 3,
};

function noteStyle(accent: string): React.CSSProperties {
  return {
    fontFamily: 'var(--sc-font-mono, monospace)',
    fontSize: 11,
    lineHeight: 1.45,
    color: 'var(--sc-text)',
    borderLeft: `2px solid ${accent}`,
    paddingLeft: 8,
  };
}

const footerStyle: React.CSSProperties = {
  display: 'flex',
  justifyContent: 'flex-end',
  gap: 8,
  paddingTop: 8,
  borderTop: '1px solid var(--sc-border)',
};

const buttonBase: React.CSSProperties = {
  height: 28,
  padding: '0 14px',
  fontFamily: 'var(--sc-font-display, monospace)',
  fontSize: 10,
  letterSpacing: '0.14em',
  textTransform: 'uppercase',
  color: 'var(--sc-text)',
  borderRadius: 4,
};

const ghostButtonStyle: React.CSSProperties = {
  ...buttonBase,
  background: 'transparent',
  border: '1px solid var(--sc-border-2)',
  cursor: 'pointer',
};

function applyButtonStyle(disabled: boolean): React.CSSProperties {
  return {
    ...buttonBase,
    background: disabled ? 'transparent' : 'var(--sc-surface-3)',
    border: `1px solid ${disabled ? 'var(--sc-border-2)' : 'var(--sc-amber)'}`,
    cursor: disabled ? 'not-allowed' : 'pointer',
  };
}