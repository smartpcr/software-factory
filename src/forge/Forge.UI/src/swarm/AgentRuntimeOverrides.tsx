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

const PROVIDERS = ['copilot', 'claude'] as const;
const EFFORTS = ['low', 'medium', 'high', 'xhigh', 'max'] as const;

/** Transcript events that mean the overrides (or what the loop ran with) changed. */
const OVERRIDE_EVENT_KINDS = new Set([
  'task.operator.agent-override',
  'task.operator.agent-runtime',
  'task.operator.agent-override-rejected',
]);

const ROLE_LABEL: Record<AgentOverrideRole, string> = {
  generator: 'Generator',
  evaluator: 'Evaluator',
};

/** Catalog vendor that serves each provider's model ids. */
function vendorFor(provider: string): string {
  return provider === 'claude' ? 'anthropic' : 'copilot';
}

function toInput(row: AgentOverride | undefined): AgentOverrideInput {
  return {
    backend: row?.backend ?? null,
    model: row?.model ?? null,
    reasoningEffort: row?.reasoningEffort ?? null,
  };
}

function sameInput(a: AgentOverrideInput, b: AgentOverrideInput): boolean {
  return a.backend === b.backend && a.model === b.model && a.reasoningEffort === b.reasoningEffort;
}

/**
 * Operator tab — choose the agent provider, model and reasoning effort the
 * generator and the evaluator run with, or keep the crew's defaults. Saved
 * settings apply from the next turn of a running workstream; no restart.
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

  const onSaved = useCallback((saved: AgentOverride) => {
    setRows((prev) => {
      const next = prev.filter((r) => r.role !== saved.role);
      next.push(saved);
      return next.sort((a, b) => (a.role === 'generator' ? -1 : b.role === 'generator' ? 1 : 0));
    });
  }, []);

  const byRole = (role: AgentOverrideRole) => rows.find((r) => r.role === role);

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
      <div style={sectionLabelStyle}>Agent runtime</div>
      <div style={helpTextStyle}>
        Choose the provider, model and reasoning effort for each role, or keep the crew&apos;s default.
        A change applies from the next turn; the running turn finishes on its current settings.
      </div>

      {error && <div style={errorStyle}>⚠ {error}</div>}
      {rejection && (
        <div style={warnStyle}>⚠ The last turn ignored an override: {rejection}</div>
      )}

      {(['generator', 'evaluator'] as const).map((role) => (
        <RoleRow
          key={role}
          workItemId={workItemId}
          role={role}
          row={byRole(role)}
          other={byRole(role === 'generator' ? 'evaluator' : 'generator')}
          models={models}
          loaded={loaded}
          onSaved={onSaved}
        />
      ))}
    </div>
  );
}

function RoleRow({ workItemId, role, row, other, models, loaded, onSaved }: {
  workItemId: string;
  role: AgentOverrideRole;
  row: AgentOverride | undefined;
  other: AgentOverride | undefined;
  models: ModelInfo[];
  loaded: boolean;
  onSaved: (saved: AgentOverride) => void;
}) {
  const saved = useMemo(() => toInput(row), [row]);
  const [draft, setDraft] = useState<AgentOverrideInput>(saved);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  // Adopt the server copy whenever it changes (save here, or in another session).
  useEffect(() => { setDraft(saved); }, [saved]);

  const defaultProvider = row?.defaultBackend ?? null;
  const provider = draft.backend ?? defaultProvider ?? 'copilot';
  const switchesProvider = draft.backend !== null && draft.backend !== defaultProvider;
  const effectiveModelId = draft.model ?? row?.defaultModel ?? null;
  const effectiveModel = effectiveModelId ? models.find((m) => m.id === effectiveModelId) : undefined;
  const otherModel = other?.model ?? other?.defaultModel ?? null;
  const invokeMode = switchesProvider
    ? (provider === 'claude' ? 'cli' : 'sdk')
    : (row?.defaultInvokeMode ?? null);

  const modelOptions = useMemo(
    () => selectableModels(models, draft.model).filter((m) => m.vendor === vendorFor(provider)),
    [models, draft.model, provider],
  );

  const dirty = !sameInput(draft, saved);
  const hasOverride = saved.backend !== null || saved.model !== null || saved.reasoningEffort !== null;
  const needsModel = switchesProvider && draft.model === null;
  const clashesWithOther = !!effectiveModelId && !!otherModel && effectiveModelId.toLowerCase() === otherModel.toLowerCase();
  const effortIgnored = provider === 'claude' && invokeMode === 'sdk' && draft.reasoningEffort !== null;

  const setProvider = (value: string) => {
    const backend = value === '' ? null : value;
    const nextProvider = backend ?? defaultProvider ?? 'copilot';
    setDraft((d) => {
      // Model ids belong to one provider: drop a model the new provider does not serve.
      const current = d.model ? models.find((m) => m.id === d.model) : undefined;
      const keepModel = !!current && current.vendor === vendorFor(nextProvider);
      return { ...d, backend, model: keepModel ? d.model : null };
    });
  };

  const save = async (input: AgentOverrideInput) => {
    setBusy(true);
    setError(null);
    try {
      onSaved(await forgeApi.setAgentOverride(workItemId, role, input));
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  const defaultModelLabel = row?.defaultModel ?? (loaded ? 'set when the loop starts' : '…');
  const catalogEffort = effectiveModel?.defaultReasoningEffort ?? null;

  return (
    <div style={{
      border: '1px solid var(--sc-border)',
      borderLeft: hasOverride ? '3px solid var(--sc-amber, #d99a2b)' : '3px solid var(--sc-border)',
      borderRadius: 4,
      padding: '8px 10px',
      background: 'var(--sc-surface)',
      display: 'flex',
      flexDirection: 'column',
      gap: 8,
    }}>
      <div style={{ display: 'flex', alignItems: 'baseline', gap: 10, flexWrap: 'wrap' }}>
        <span style={roleLabelStyle}>{ROLE_LABEL[role]}</span>
        <span style={metaStyle}>
          {row?.defaultAgentId ? `agent ${row.defaultAgentId} · ` : ''}
          default {row?.defaultBackend ?? '—'} · {row?.defaultModel ?? '—'}
          {row?.defaultInvokeMode ? ` · ${row.defaultInvokeMode}` : ''}
        </span>
        {hasOverride && <span style={overrideBadgeStyle}>Override</span>}
      </div>

      <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', alignItems: 'flex-end' }}>
        <Field label="Provider">
          <select
            value={draft.backend ?? ''}
            onChange={(e) => setProvider(e.target.value)}
            disabled={busy}
            style={selectStyle}
            aria-label={`${ROLE_LABEL[role]} provider`}
          >
            <option value="">Default ({defaultProvider ?? 'crew'})</option>
            {PROVIDERS.map((p) => <option key={p} value={p}>{p}</option>)}
          </select>
        </Field>

        <Field label="Model">
          <select
            value={draft.model ?? ''}
            onChange={(e) => setDraft((d) => ({ ...d, model: e.target.value === '' ? null : e.target.value }))}
            disabled={busy}
            style={{ ...selectStyle, minWidth: 220 }}
            aria-label={`${ROLE_LABEL[role]} model`}
          >
            {switchesProvider
              ? <option value="">Choose a {provider} model…</option>
              : <option value="">Default ({defaultModelLabel})</option>}
            {modelOptions.map((m) => {
              const isOther = !!otherModel && m.id.toLowerCase() === otherModel.toLowerCase();
              return (
                <option key={m.id} value={m.id} disabled={isOther}>
                  {m.displayName || m.id}{isOther ? ` — ${role === 'generator' ? 'evaluator' : 'generator'}'s model` : ''}
                </option>
              );
            })}
          </select>
        </Field>

        <Field label="Effort">
          <select
            value={draft.reasoningEffort ?? ''}
            onChange={(e) => setDraft((d) => ({ ...d, reasoningEffort: e.target.value === '' ? null : e.target.value }))}
            disabled={busy}
            style={selectStyle}
            aria-label={`${ROLE_LABEL[role]} reasoning effort`}
          >
            <option value="">Default ({catalogEffort ?? 'model default'})</option>
            {EFFORTS.map((x) => <option key={x} value={x}>{x}</option>)}
          </select>
        </Field>

        <div style={{ display: 'flex', gap: 6 }}>
          <button
            type="button"
            onClick={() => void save(draft)}
            disabled={busy || !dirty || needsModel || clashesWithOther}
            style={primaryButtonStyle(busy || !dirty || needsModel || clashesWithOther)}
          >
            {busy ? 'Saving…' : 'Save'}
          </button>
          <button
            type="button"
            onClick={() => void save({ backend: null, model: null, reasoningEffort: null })}
            disabled={busy || !hasOverride}
            style={secondaryButtonStyle(busy || !hasOverride)}
            title="Run this role on the crew's defaults again"
          >
            Use defaults
          </button>
        </div>
      </div>

      {needsModel && <div style={warnStyle}>Model ids differ between providers: choose a {provider} model.</div>}
      {clashesWithOther && (
        <div style={warnStyle}>
          The generator and evaluator must run on different models; {effectiveModelId} is the other role&apos;s model.
        </div>
      )}
      {effectiveModel && effectiveModel.supportsReasoning === false && draft.reasoningEffort !== null && (
        <div style={warnStyle}>{effectiveModel.id} does not report reasoning support; the effort may be refused.</div>
      )}
      {effortIgnored && <div style={warnStyle}>Effort is not sent on the Claude SDK runtime.</div>}
      {switchesProvider && (
        <div style={metaStyle}>
          Runs on the {provider} {invokeMode?.toUpperCase()} without the role&apos;s cross-turn memory, which belongs to the default provider.
        </div>
      )}
      {hasOverride && !dirty && (
        <div style={metaStyle}>
          Saved{row?.updatedBy ? ` by ${row.updatedBy}` : ''}{row?.updatedAt ? ` · ${new Date(row.updatedAt).toLocaleString()}` : ''} · applies from the next turn.
        </div>
      )}
      {error && <div style={errorStyle}>⚠ {error}</div>}
    </div>
  );
}

function Field({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <label style={{ display: 'flex', flexDirection: 'column', gap: 3 }}>
      <span style={fieldLabelStyle}>{label}</span>
      {children}
    </label>
  );
}

const sectionLabelStyle: React.CSSProperties = {
  fontFamily: 'var(--sc-font-display, monospace)',
  fontSize: 10,
  letterSpacing: '0.18em',
  textTransform: 'uppercase',
  color: 'var(--sc-text)',
};

const helpTextStyle: React.CSSProperties = {
  fontSize: 11,
  color: 'var(--sc-text)',
  fontFamily: 'var(--sc-font-mono, monospace)',
  lineHeight: 1.5,
};

const roleLabelStyle: React.CSSProperties = {
  fontFamily: 'var(--sc-font-display, monospace)',
  fontSize: 11,
  letterSpacing: '0.14em',
  textTransform: 'uppercase',
  color: 'var(--sc-text)',
  fontWeight: 600,
};

const metaStyle: React.CSSProperties = {
  fontSize: 11,
  color: 'var(--sc-text)',
  fontFamily: 'var(--sc-font-mono, monospace)',
};

const fieldLabelStyle: React.CSSProperties = {
  fontFamily: 'var(--sc-font-display, monospace)',
  fontSize: 9,
  letterSpacing: '0.14em',
  textTransform: 'uppercase',
  color: 'var(--sc-text)',
};

const overrideBadgeStyle: React.CSSProperties = {
  fontFamily: 'var(--sc-font-display, monospace)',
  fontSize: 9,
  letterSpacing: '0.12em',
  textTransform: 'uppercase',
  padding: '1px 6px',
  borderRadius: 3,
  border: '1px solid var(--sc-amber, #d99a2b)',
  color: 'var(--sc-amber, #d99a2b)',
};

const selectStyle: React.CSSProperties = {
  fontFamily: 'var(--sc-font-mono, monospace)',
  fontSize: 12,
  padding: '5px 8px',
  borderRadius: 4,
  border: '1px solid var(--sc-border)',
  background: 'var(--sc-bg, var(--sc-surface))',
  color: 'var(--sc-text)',
  minWidth: 140,
};

const errorStyle: React.CSSProperties = {
  fontSize: 11,
  color: 'var(--sc-red, rgb(220, 38, 38))',
  background: 'rgba(255, 107, 128, 0.06)',
  border: '1px solid var(--sc-red-d, rgb(220, 38, 38))',
  padding: '6px 10px',
  borderRadius: 4,
  fontFamily: 'var(--sc-font-mono, monospace)',
};

const warnStyle: React.CSSProperties = {
  fontSize: 11,
  color: 'var(--sc-text)',
  borderLeft: '3px solid var(--sc-amber, #d99a2b)',
  padding: '4px 8px',
  fontFamily: 'var(--sc-font-mono, monospace)',
};

function primaryButtonStyle(disabled: boolean): React.CSSProperties {
  return {
    fontFamily: 'var(--sc-font-display, monospace)',
    fontSize: 10,
    letterSpacing: '0.14em',
    textTransform: 'uppercase',
    padding: '7px 14px',
    borderRadius: 4,
    border: '1px solid var(--sc-amber, #d99a2b)',
    background: 'var(--sc-amber, #d99a2b)',
    color: '#1a1a1a',
    cursor: disabled ? 'default' : 'pointer',
    opacity: disabled ? 0.5 : 1,
  };
}

function secondaryButtonStyle(disabled: boolean): React.CSSProperties {
  return {
    fontFamily: 'var(--sc-font-display, monospace)',
    fontSize: 10,
    letterSpacing: '0.14em',
    textTransform: 'uppercase',
    padding: '7px 14px',
    borderRadius: 4,
    border: '1px solid var(--sc-border)',
    background: 'transparent',
    color: 'var(--sc-text)',
    cursor: disabled ? 'default' : 'pointer',
    opacity: disabled ? 0.5 : 1,
  };
}