import { operatorFetch } from '@/api/operatorSession';
import { buildScopeHeaders, getActiveProductId } from '@/api/forgeApi';

/** GET /api/swarm/activity — who is working on what now, and per-agent activity + rubric for a window. */

export type SwarmWindow = 'day' | 'week' | 'month' | 'year' | 'all';

export const SWARM_WINDOW_LABEL: Record<SwarmWindow, string> = {
  day: 'Past day',
  week: 'Past week',
  month: 'Past month',
  year: 'Past year',
  all: 'All time',
};

export interface SwarmContext {
  kind: 'stage' | 'plan-doc' | 'work-item';
  title: string;
  storyId: string | null;
  storyTitle: string | null;
  workstreamId: string | null;
  repoId: string | null;
  productId: string;
  productName: string;
}

export interface SwarmActiveAgent {
  agentId: string;
  name: string;
  role: 'generator' | 'evaluator' | string;
  crewId: string | null;
  crewName: string | null;
  claimedAt: string;
}

export interface SwarmActiveWork {
  workItemId: string;
  context: SwarmContext;
  agents: SwarmActiveAgent[];
  since: string;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  iter: number | null;
  lastScore: number | null;
  lastVerdict: string | null;
}

export interface SwarmRubricPart {
  key: string;
  label: string;
  side: 'generator' | 'evaluator';
  weight: number;
  score: number | null;
  detail: string;
}

export interface SwarmRubric {
  score: number | null;
  grade: string;
  basis: 'generator' | 'evaluator' | 'both' | 'insufficient-data';
  parts: SwarmRubricPart[];
}

export interface SwarmAgentStats {
  agentId: string;
  name: string;
  role: string;
  crewId: string | null;
  crewName: string | null;
  state: string;
  runs: number;
  workItems: number;
  stories: number;
  products: string[];
  activeSeconds: number;
  inputTokens: number;
  outputTokens: number;
  cacheReadTokens: number;
  costUsd: number;
  invocations: number;
  iterations: number;
  avgScore: number | null;
  passRate: number | null;
  rubric: SwarmRubric;
  lastActiveAt: string | null;
  currentWorkItemIds: string[];
}

export interface SwarmActivitySnapshot {
  window: SwarmWindow;
  since: string | null;
  generatedAt: string;
  spend24hUsd: number;
  active: SwarmActiveWork[];
  agents: SwarmAgentStats[];
}

export async function fetchSwarmActivity(window: SwarmWindow, products: string[], repos: string[]): Promise<SwarmActivitySnapshot> {
  const qs = new URLSearchParams({ window });
  if (products.length > 0) qs.set('product', products.join(','));
  if (repos.length > 0) qs.set('repo', repos.join(','));
  const base = import.meta.env.VITE_FORGE_API_URL ?? '';
  const res = await operatorFetch(`${base}/api/swarm/activity?${qs}`, {
    headers: { Accept: 'application/json', ...buildScopeHeaders(getActiveProductId(), null) },
  });
  if (!res.ok) throw new Error(`swarm activity ${res.status}`);
  return await res.json() as SwarmActivitySnapshot;
}

/** Link to the story view with the stage selected, or to the story for a plan document. */
export function storyLink(ctx: SwarmContext): string | null {
  if (!ctx.storyId) return null;
  const base = `/workstreams/${encodeURIComponent(ctx.storyId)}`;
  return ctx.kind === 'stage' && ctx.workstreamId
    ? `${base}?mode=impl&master=open&sel=phase&selId=${encodeURIComponent(ctx.workstreamId)}`
    : base;
}

export function fmtTokens(n: number): string {
  if (n >= 1_000_000_000) return `${(n / 1_000_000_000).toFixed(1)}B`;
  if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(1)}M`;
  if (n >= 1_000) return `${(n / 1_000).toFixed(1)}k`;
  return String(n);
}

export function fmtDuration(seconds: number): string {
  if (seconds < 60) return `${Math.round(seconds)}s`;
  const m = Math.floor(seconds / 60);
  if (m < 60) return `${m}m`;
  const h = Math.floor(m / 60);
  if (h < 48) return `${h}h ${m % 60}m`;
  return `${Math.floor(h / 24)}d ${h % 24}h`;
}

export function fmtUsd(n: number): string {
  return n >= 100 ? `$${n.toFixed(0)}` : `$${n.toFixed(2)}`;
}

export function sinceText(iso: string, now = Date.now()): string {
  return fmtDuration(Math.max(0, (now - new Date(iso).getTime()) / 1000));
}

export function gradeTone(grade: string): 'good' | 'ok' | 'warn' | 'bad' | 'none' {
  switch (grade) {
    case 'A': return 'good';
    case 'B': return 'ok';
    case 'C': return 'warn';
    case 'D':
    case 'F': return 'bad';
    default: return 'none';
  }
}
