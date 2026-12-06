import { useEffect, useState } from 'react';
import { forgeApi } from '@/api/forgeApi';
import type { AgentProviderSettings } from '@/types';

// Settings → Agent providers. Picks which signed-in GitHub account the shared
// Copilot server runs as (host-wide, host admins only). Independent of the
// GitHub repository provider's account, so agents can use a different Copilot
// seat than issues/PRs. Claude's credentials are shown read-only: the CLI
// runtime's sign-in (from `claude auth status`) and the SDK runtime's API key.

const DEFAULT_CHOICE = '';

export function AgentProvidersPanel() {
  const [data, setData] = useState<AgentProviderSettings | null>(null);
  const [choice, setChoice] = useState<string>(DEFAULT_CHOICE);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [savedAt, setSavedAt] = useState<Date | null>(null);

  async function load(refresh = false) {
    try {
      const next = await forgeApi.getAgentProviders(refresh);
      setData(next);
      setChoice(next.copilot.selectedAccount ?? DEFAULT_CHOICE);
      setError(null);
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    }
  }

  useEffect(() => { void load(); }, []);

  async function save() {
    setSaving(true);
    setError(null);
    try {
      const next = await forgeApi.setCopilotAccount(choice === DEFAULT_CHOICE ? null : choice);
      setData(next);
      setChoice(next.copilot.selectedAccount ?? DEFAULT_CHOICE);
      setSavedAt(new Date());
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setSaving(false);
    }
  }

  if (!data) {
    return <div style={{ fontSize: 12, color: error ? 'var(--danger)' : 'var(--text-tertiary)' }}>{error ?? 'Loading agent providers…'}</div>;
  }

  const copilot = data.copilot;
  const dirty = choice !== (copilot.selectedAccount ?? DEFAULT_CHOICE);
  const failed = !copilot.server.running && !!copilot.server.lastStartError;
  const statusColor = copilot.server.running ? 'var(--success)' : failed ? 'var(--danger)' : 'var(--text-tertiary)';
  const statusText = copilot.server.running
    ? `running as ${copilot.server.account ?? 'unknown'}`
    : failed ? 'start failed' : 'not started';

  return (
    <div className="workstream-grid">
      <div className="ws-card" data-agent-provider="copilot" style={{ display: 'grid', gap: 10, '--ws-color': statusColor } as React.CSSProperties}>
        <div className="ws-card-head">
          <div className="ws-card-head-left">
            <div className="ws-card-eyebrow">
              <span className="epic-badge">COPILOT</span>
              <span style={{ opacity: 0.4 }}>·</span>
              <span>GitHub.Copilot.SDK · shared server for every Copilot agent</span>
            </div>
            <div className="ws-card-name">GitHub Copilot</div>
          </div>
          <span className="ws-card-status-pill" style={{ color: statusColor, borderColor: statusColor }}>
            <span className="dot" style={{ background: statusColor }} />
            {statusText}
          </span>
        </div>

        {failed && (
          <div role="alert" style={{ padding: 10, borderRadius: 'var(--radius-sm)', background: 'var(--danger-bg)', color: 'var(--danger)', fontSize: 11.5, lineHeight: 1.5 }}>
            Last start failed{copilot.server.lastStartErrorAt ? ` at ${new Date(copilot.server.lastStartErrorAt).toLocaleTimeString()}` : ''}: {copilot.server.lastStartError}
          </div>
        )}

        <fieldset className="ws-card-section" style={{ border: 0, padding: 0, margin: 0, display: 'grid', gap: 6 }}>
          <legend className="ws-card-section-title" style={{ marginBottom: 6 }}>Account</legend>
          <AccountOption
            value={DEFAULT_CHOICE}
            checked={choice === DEFAULT_CHOICE}
            onChange={setChoice}
            title="Same as GitHub provider"
            detail={copilot.defaultAccount
              ? <>currently <span style={{ fontFamily: 'var(--font-mono)' }}>{copilot.defaultAccount}</span> (Repository providers → GitHub → Preferred account, else gh&apos;s active account)</>
              : 'no GitHub account signed in'}
          />
          {copilot.accounts.map((a) => (
            <AccountOption
              key={a.login}
              value={a.login}
              checked={choice === a.login}
              onChange={setChoice}
              disabled={a.state !== 'success'}
              title={<span style={{ fontFamily: 'var(--font-mono)' }}>{a.login}</span>}
              badges={[a.activeInGh ? 'gh active' : null, a.state !== 'success' ? a.state : null]}
              detail={a.scopes ? `scopes: ${a.scopes}` : undefined}
            />
          ))}
          {copilot.accounts.length === 0 && (
            <div style={{ fontSize: 11.5, color: 'var(--text-tertiary)' }}>
              No GitHub accounts found in gh. Run <code>gh auth login</code> on the host for each account you want to offer.
            </div>
          )}
        </fieldset>

        <div style={{ fontSize: 10.5, color: 'var(--text-tertiary)', lineHeight: 1.5 }}>
          Applies to every Copilot agent on this host. Saving a different account restarts the shared Copilot server,
          so Copilot turns already running lose their connection. gh&apos;s active account (used by git and the GitHub
          provider) is not changed. To add an account, run <code>gh auth login</code> on the host, then reopen this tab.
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
          <button className="ws-action primary" onClick={() => void save()} disabled={!dirty || saving}>
            {saving ? 'Saving…' : 'Use this account'}
          </button>
          <button className="ws-action" onClick={() => void load()} disabled={saving}>Refresh</button>
          {savedAt && !dirty && (
            <span style={{ fontSize: 11, color: 'var(--text-tertiary)' }}>Saved · {savedAt.toLocaleTimeString()}</span>
          )}
          {!savedAt && copilot.updatedBy && copilot.updatedAt && (
            <span style={{ fontSize: 11, color: 'var(--text-tertiary)' }}>
              Last changed {new Date(copilot.updatedAt).toLocaleString()} by {copilot.updatedBy}
            </span>
          )}
        </div>
        {error && <div role="alert" style={{ fontSize: 11.5, color: 'var(--danger)' }}>{error}</div>}
      </div>

      <ClaudeCard claude={data.claude} onRefresh={() => void load(true)} />
    </div>
  );
}

// Claude has two runtimes with different credentials and billing: the CLI
// runs as the host user's `claude` sign-in (a claude.ai subscription or a
// Console sign-in); the SDK calls the API with the host's API key, billed per
// token to the Console organization that owns it.
function ClaudeCard({ claude, onRefresh }: { claude: AgentProviderSettings['claude']; onRefresh: () => void }) {
  // A server from before the sign-in probe sends no `cli`; show it as unknown.
  const cli = claude.cli ?? {
    resolvedPath: claude.cliPath ?? 'claude on PATH', available: false, loggedIn: false, authMethod: null,
    subscriptionType: null, account: null, orgName: null, loginExpiresAt: null,
    error: 'This server does not report the CLI sign-in yet; it needs a restart onto the current build.',
  };
  const cliReady = cli.available && cli.loggedIn;
  const statusColor = cliReady || claude.apiKeyConfigured ? 'var(--success)' : 'var(--danger)';
  const statusText = cliReady && claude.apiKeyConfigured
    ? 'CLI and SDK ready'
    : cliReady ? 'CLI ready · SDK needs a key'
      : claude.apiKeyConfigured ? 'SDK ready · CLI not signed in' : 'not set up';
  const subscription = cli.authMethod === 'claude.ai';
  const plan = cli.subscriptionType ? cli.subscriptionType.charAt(0).toUpperCase() + cli.subscriptionType.slice(1) : null;

  return (
    <div
      className="ws-card"
      data-agent-provider="claude"
      style={{ display: 'grid', gap: 12, alignContent: 'start', cursor: 'default', '--ws-color': statusColor } as React.CSSProperties}
    >
      <div className="ws-card-head" style={{ marginBottom: 0 }}>
        <div className="ws-card-head-left">
          <div className="ws-card-eyebrow">
            <span className="epic-badge">CLAUDE</span>
            <span style={{ opacity: 0.4 }}>·</span>
            <span>Anthropic · chosen per crew or agent</span>
          </div>
          <div className="ws-card-name">Claude</div>
        </div>
        <span className="ws-card-status-pill" style={{ color: statusColor, borderColor: statusColor }}>
          <span className="dot" style={{ background: statusColor }} />
          {statusText}
        </span>
      </div>

      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(min(100%, 240px), 1fr))', gap: 10 }}>
        <RuntimePanel
          title="CLI runtime"
          subtitle={<>runs <code>claude --print</code> as the Forge host user</>}
          ok={cliReady}
          rows={[
            ['Sign-in', !cli.available ? 'unavailable' : cli.loggedIn
              ? `${subscription ? 'claude.ai subscription' : cli.authMethod ?? 'signed in'}${plan ? ` · ${plan}` : ''}`
              : 'not signed in'],
            ['Account', cli.account ? `${cli.account}${cli.orgName ? ` (${cli.orgName})` : ''}` : '—'],
            ['Login expires', cli.loginExpiresAt ? new Date(cli.loginExpiresAt).toLocaleString() : '—'],
            ['Billed to', !cli.loggedIn ? '—' : subscription ? 'your subscription' : 'that sign-in’s organization'],
            ['CLI', <span key="cli" style={{ fontFamily: 'var(--font-mono)', wordBreak: 'break-all' }}>{cli.resolvedPath}</span>],
          ]}
          note={cli.error
            ? <span role="alert" style={{ color: 'var(--danger)' }}>{cli.error}</span>
            : <>To change it, run <code>claude auth login</code> on the host as the user Forge.Api runs as.</>}
        />
        <RuntimePanel
          title="SDK runtime"
          subtitle={<>calls the Claude API (<code>/v1/messages</code>) directly</>}
          ok={claude.apiKeyConfigured}
          rows={[
            ['API key', !claude.apiKeyConfigured ? 'not set'
              : claude.apiKeySource === 'file' ? 'loaded from the key file' : 'set in host configuration'],
            ...(claude.apiKeyFile
              ? [['Key file', <span key="kf" style={{ fontFamily: 'var(--font-mono)', wordBreak: 'break-all' }}>{claude.apiKeyFile}</span>] as [string, React.ReactNode]]
              : []),
            ['Transport', claude.sdkTransport === 'sdk' ? 'Anthropic C# SDK' : 'hand-written HTTP'],
            ['Billed to', 'per token, to the key’s Console organization'],
          ]}
          note={claude.apiKeyFileError
            ? <span role="alert" style={{ color: 'var(--danger)' }}>{claude.apiKeyFileError}</span>
            : <>Your claude.ai subscription does not cover API calls. Forge reads the key at startup from the file named
              by <code>Forge:Agents:AnthropicApiKeyFile</code>, unless <code>Forge:Agents:AnthropicApiKey</code> is set;
              a change takes effect after a Forge.Api restart.</>}
        />
      </div>

      <div style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
        <button className="ws-action" onClick={onRefresh}>Check again</button>
        <span style={{ fontSize: 11, color: 'var(--text-primary)' }}>
          The sign-in is re-read every 30 seconds; Check again reads it now.
        </span>
      </div>
    </div>
  );
}

function RuntimePanel({ title, subtitle, ok, rows, note }: {
  title: string;
  subtitle: React.ReactNode;
  ok: boolean;
  rows: [string, React.ReactNode][];
  note: React.ReactNode;
}) {
  const color = ok ? 'var(--success)' : 'var(--danger)';
  return (
    <section
      aria-label={`Claude ${title}`}
      style={{ display: 'grid', gap: 8, alignContent: 'start', padding: 12, border: '1px solid var(--border)', borderRadius: 'var(--radius-md)' }}
    >
      <div style={{ display: 'flex', alignItems: 'baseline', justifyContent: 'space-between', gap: 8, flexWrap: 'wrap' }}>
        <span style={{ fontSize: 13, fontWeight: 600, color: 'var(--text-primary)' }}>{title}</span>
        <span style={{ display: 'inline-flex', alignItems: 'center', gap: 5, fontSize: 11, fontWeight: 600, color }}>
          <span aria-hidden style={{ width: 7, height: 7, borderRadius: '50%', background: color }} />
          {ok ? 'ready' : 'not ready'}
        </span>
      </div>
      <div style={{ fontSize: 11, color: 'var(--text-primary)' }}>{subtitle}</div>
      <dl style={{ display: 'grid', gridTemplateColumns: 'auto 1fr', gap: '4px 12px', margin: 0, fontSize: 12 }}>
        {rows.map(([label, value]) => (
          <div key={label} style={{ display: 'contents' }}>
            <dt style={{ color: 'var(--text-primary)', fontWeight: 600 }}>{label}</dt>
            <dd style={{ margin: 0, color: 'var(--text-primary)', minWidth: 0, overflowWrap: 'anywhere' }}>{value}</dd>
          </div>
        ))}
      </dl>
      <div style={{ fontSize: 11, color: 'var(--text-primary)', lineHeight: 1.5 }}>{note}</div>
    </section>
  );
}

function AccountOption({ value, checked, onChange, title, detail, badges = [], disabled = false }: {
  value: string;
  checked: boolean;
  onChange: (value: string) => void;
  title: React.ReactNode;
  detail?: React.ReactNode;
  badges?: (string | null)[];
  disabled?: boolean;
}) {
  return (
    <label
      style={{
        display: 'grid', gridTemplateColumns: 'auto 1fr', gap: '2px 10px', alignItems: 'start',
        padding: '8px 10px', borderRadius: 'var(--radius-sm)',
        border: `1px solid ${checked ? 'var(--accent)' : 'var(--border)'}`,
        background: checked ? 'var(--bg-surface)' : 'transparent',
        opacity: disabled ? 0.55 : 1, cursor: disabled ? 'not-allowed' : 'pointer',
      }}
    >
      <input type="radio" name="copilot-account" value={value} checked={checked} disabled={disabled}
        onChange={() => onChange(value)} style={{ marginTop: 2 }} />
      <span style={{ display: 'flex', alignItems: 'center', gap: 6, flexWrap: 'wrap', fontSize: 12.5, color: 'var(--text-primary)', fontWeight: 500 }}>
        {title}
        {badges.filter((b): b is string => !!b).map((b) => (
          <span key={b} className="epic-badge" style={{ fontSize: 9 }}>{b}</span>
        ))}
      </span>
      {detail && <span style={{ gridColumn: 2, fontSize: 10.5, color: 'var(--text-tertiary)' }}>{detail}</span>}
    </label>
  );
}