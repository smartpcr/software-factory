import { Fragment, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { useStateStore } from '@/state/useStateStore';
import { sampleState } from '@/sampleData';
import { forgeApi } from '@/api/forgeApi';
import type { AgentBurn, Card, CostBucket, CostDailyPoint, CostSlice, CostSummary, Epic } from '@/types';

// Per Phase 11 of forge_implementation.md the agent_usage ledger is the
// source of truth for cost; these constants are kept as offline-only
// fallback fixtures matching the prototype so the page still renders if
// the API is unreachable. Replaced at runtime by /api/cost/summary.
const FALLBACK_DAY_LABELS = ['Wed', 'Thu', 'Fri', 'Sat', 'Sun', 'Mon', 'Tue'];
const FALLBACK_DAILY_BY_EPIC: Array<Record<string, number>> = [
  { 'EPIC-024': 1.10, 'EPIC-021': 0.62, 'EPIC-022': 0.31, 'EPIC-026': 0.18, 'EPIC-018': 0.42 },
  { 'EPIC-024': 1.42, 'EPIC-021': 0.71, 'EPIC-022': 0.28, 'EPIC-026': 0.14, 'EPIC-018': 0.31 },
  { 'EPIC-024': 1.88, 'EPIC-021': 0.84, 'EPIC-022': 0.36, 'EPIC-026': 0.21, 'EPIC-018': 0.18 },
  { 'EPIC-024': 1.65, 'EPIC-021': 0.92, 'EPIC-022': 0.42, 'EPIC-026': 0.26, 'EPIC-018': 0.12 },
  { 'EPIC-024': 2.04, 'EPIC-021': 1.18, 'EPIC-022': 0.51, 'EPIC-026': 0.32, 'EPIC-018': 0.09 },
  { 'EPIC-024': 1.78, 'EPIC-021': 1.06, 'EPIC-022': 0.44, 'EPIC-026': 0.36, 'EPIC-018': 0.05 },
  { 'EPIC-024': 2.18, 'EPIC-021': 1.84, 'EPIC-022': 0.41, 'EPIC-026': 0.41, 'EPIC-018': 0.02 },
];
const FALLBACK_DAILY_CAP = 7.5;

const FALLBACK_AGENT_BURN: AgentBurn[] = [
  { id: 'NZ', name: 'Ne Zha',          role: 'eng',  cost24hUsd: 0.42, cost7dUsd: 2.18, tokens: 184_000, spark: [0.18, 0.22, 0.31, 0.28, 0.34, 0.43, 0.42] },
  { id: 'AB', name: 'Ao Bing',         role: 'eng',  cost24hUsd: 0.38, cost7dUsd: 1.92, tokens: 162_000, spark: [0.21, 0.18, 0.24, 0.32, 0.30, 0.29, 0.38] },
  { id: 'ZR', name: 'Zhu Rong',        role: 'eng',  cost24hUsd: 0.31, cost7dUsd: 1.74, tokens: 148_000, spark: [0.18, 0.22, 0.26, 0.30, 0.28, 0.19, 0.31] },
  { id: 'SG', name: 'Shen Gongbao',    role: 'rev',  cost24hUsd: 0.21, cost7dUsd: 1.38, tokens: 102_000, spark: [0.22, 0.19, 0.18, 0.20, 0.18, 0.20, 0.21] },
  { id: 'TY', name: 'Taiji Zhenren',   role: 'arch', cost24hUsd: 0.42, cost7dUsd: 1.32, tokens:  88_000, spark: [0.10, 0.14, 0.18, 0.22, 0.18, 0.08, 0.42] },
  { id: 'GG', name: 'Gong Gong',       role: 'eng',  cost24hUsd: 0.14, cost7dUsd: 1.08, tokens:  92_000, spark: [0.18, 0.20, 0.16, 0.14, 0.12, 0.14, 0.14] },
  { id: 'WZ', name: 'Wen Zhong',       role: 'arch', cost24hUsd: 0.27, cost7dUsd: 0.94, tokens:  74_000, spark: [0.08, 0.12, 0.14, 0.18, 0.16, 0.10, 0.27] },
  { id: 'SF', name: "Shun Feng'er",    role: 'qa',   cost24hUsd: 0.09, cost7dUsd: 0.72, tokens:  68_000, spark: [0.10, 0.12, 0.10, 0.11, 0.10, 0.10, 0.09] },
  { id: 'YX', name: 'Yun Xiao',        role: 'rev',  cost24hUsd: 0.12, cost7dUsd: 0.68, tokens:  54_000, spark: [0.06, 0.08, 0.10, 0.12, 0.14, 0.12, 0.12] },
  { id: 'MB', name: 'Mu Bao',          role: 'eng',  cost24hUsd: 0.18, cost7dUsd: 0.61, tokens:  48_000, spark: [0.04, 0.06, 0.08, 0.10, 0.12, 0.18, 0.18] },
  { id: 'ZZ', name: 'Zhi Zhi',         role: 'qa',   cost24hUsd: 0.06, cost7dUsd: 0.42, tokens:  41_000, spark: [0.06, 0.06, 0.06, 0.06, 0.06, 0.06, 0.06] },
];

function buildFallback(): CostSummary {
  const days = FALLBACK_DAILY_BY_EPIC.map((byEpic, i) => {
    const total = Object.values(byEpic).reduce((a, b) => a + b, 0);
    return {
      date: `fixture-${i}`,
      label: FALLBACK_DAY_LABELS[i],
      totalUsd: total,
      byEpic,
    };
  });
  const epicTotals = new Map<string, number>();
  for (const d of days) {
    for (const [k, v] of Object.entries(d.byEpic)) {
      epicTotals.set(k, (epicTotals.get(k) ?? 0) + v);
    }
  }
  const week = days.reduce((s, d) => s + d.totalUsd, 0);
  return {
    todayUsd: days[days.length - 1].totalUsd,
    week7dUsd: week,
    dailyCapUsd: FALLBACK_DAILY_CAP,
    todayIndex: days.length - 1,
    days,
    epics: [...epicTotals.entries()]
      .map(([epicId, totalUsd]) => ({ epicId, totalUsd }))
      .sort((a, b) => b.totalUsd - a.totalUsd),
    agents: FALLBACK_AGENT_BURN,
    rangeUsd: week,
  };
}

// ── Date range ────────────────────────────────────────────────────────────
// The server buckets spend by UTC day, so every date here is a UTC
// calendar date (yyyy-MM-dd) — "today" must match the server's today.

type RangePreset = 'day' | 'week' | 'month' | 'year' | 'custom';

const RANGE_PRESETS: Array<{ key: RangePreset; label: string }> = [
  { key: 'day',    label: 'Day' },
  { key: 'week',   label: 'Week' },
  { key: 'month',  label: 'Month' },
  { key: 'year',   label: 'Year' },
  { key: 'custom', label: 'Custom' },
];

/** Server limit (CostEndpoints.MaxRangeDays). */
const MAX_RANGE_DAYS = 1096;

function utcToday(): string {
  return new Date().toISOString().slice(0, 10);
}

function addUtcDays(iso: string, delta: number): string {
  const d = new Date(`${iso}T00:00:00Z`);
  d.setUTCDate(d.getUTCDate() + delta);
  return d.toISOString().slice(0, 10);
}

function daysBetween(fromIso: string, toIso: string): number {
  return Math.round((Date.parse(`${toIso}T00:00:00Z`) - Date.parse(`${fromIso}T00:00:00Z`)) / 86_400_000) + 1;
}

function fmtDate(iso: string, withYear: boolean): string {
  return new Date(`${iso}T00:00:00Z`).toLocaleDateString('en-US', {
    timeZone: 'UTC',
    month: 'short',
    day: 'numeric',
    ...(withYear ? { year: 'numeric' } : {}),
  });
}

// Day is today, by UTC hour; Week / Month are rolling day windows; Year is
// the last 12 calendar months (this month included) so the chart shows 12
// whole-month bars.
function presetRange(preset: Exclude<RangePreset, 'custom'>): { from: string; to: string } {
  const to = utcToday();
  if (preset === 'day') return { from: to, to };
  if (preset === 'week') return { from: addUtcDays(to, -6), to };
  if (preset === 'month') return { from: addUtcDays(to, -29), to };
  const d = new Date(`${to}T00:00:00Z`);
  const from = new Date(Date.UTC(d.getUTCFullYear(), d.getUTCMonth() - 11, 1));
  return { from: from.toISOString().slice(0, 10), to };
}

function rangeLabels(preset: RangePreset, from: string, to: string): { long: string; short: string } {
  if (preset === 'day') return { long: 'Today', short: '24h' };
  if (preset === 'week') return { long: 'Past 7 days', short: '7d' };
  if (preset === 'month') return { long: 'Past 30 days', short: '30d' };
  if (preset === 'year') return { long: 'Past 12 months', short: '12m' };
  const sameYear = from.slice(0, 4) === to.slice(0, 4);
  const long = from === to
    ? fmtDate(from, true)
    : `${fmtDate(from, !sameYear)} – ${fmtDate(to, true)}`;
  return { long, short: 'Range' };
}

// Clicking a bar drills into it one bucket finer: a month into its weeks, a
// week into its days, a day into its hours. An hour is the finest bucket.
const FINER_BUCKET: Partial<Record<CostBucket, CostBucket>> = { month: 'week', week: 'day', day: 'hour' };

interface DrillLevel {
  from: string;
  to: string;
  bucket: CostBucket;
  /** Breadcrumb text, e.g. "Nov 2026" or "Nov 3 – Nov 9, 2026". */
  label: string;
}

function hourSpan(label: string): string {
  const h = Number.parseInt(label, 10);
  return Number.isNaN(h) ? label : `${label}–${String((h + 1) % 24).padStart(2, '0')}:00 UTC`;
}

/** What a bar covers, for its tooltip and the breadcrumb. */
function barSpan(day: CostDailyPoint, bucket: CostBucket | undefined): string {
  if (bucket === 'hour') return `${fmtDate(day.date, true)} ${hourSpan(day.label)}`;
  if (bucket === 'month' && day.endDate) {
    const d = new Date(`${day.date}T00:00:00Z`);
    return d.toLocaleDateString('en-US', { timeZone: 'UTC', month: 'short', year: 'numeric' });
  }
  return day.endDate && day.endDate !== day.date
    ? `${fmtDate(day.date, false)} – ${fmtDate(day.endDate, true)}`
    : fmtDate(day.date, true);
}

function epicVar(color: string): string {
  return `var(--${color.replace('epic', 'epic-')})`;
}

function fmt(v: number): string {
  return v >= 10 ? `$${v.toFixed(0)}` : `$${v.toFixed(2)}`;
}

// Y-axis tick formatter — collapses thousands/millions so labels stay
// short ("$1.2k" not "$1200") and the axis column doesn't fight the bars
// for horizontal space.
function fmtAxis(v: number): string {
  if (v === 0) return '$0';
  if (v >= 1_000_000) return `$${(v / 1_000_000).toFixed(1).replace(/\.0$/, '')}M`;
  if (v >= 1_000) return `$${(v / 1_000).toFixed(1).replace(/\.0$/, '')}k`;
  if (v >= 10) return `$${v.toFixed(0)}`;
  return `$${v.toFixed(2)}`;
}

// Pick a "nice" Y-axis scale for the spend chart. Targets `segments`
// equal divisions with a step that's a 1/1.5/2/2.5/3/4/5/7.5/10 × 10ⁿ
// number, and bumps the step until the ceiling sits at least 5% above
// the tallest bar so the data resolves visually.
function niceTicks(maxVal: number, segments: number): { max: number; ticks: number[] } {
  if (maxVal <= 0) return { max: 1, ticks: [0, 1 / 3, 2 / 3, 1] };
  const choices = [1, 1.5, 2, 2.5, 3, 4, 5, 7.5, 10];
  const rawStep = maxVal / segments;
  const exp = Math.floor(Math.log10(rawStep));
  const base = Math.pow(10, exp);
  let idx = choices.findIndex((c) => c >= rawStep / base);
  if (idx < 0) idx = choices.length - 1;
  let step = choices[idx] * base;
  while (step * segments < maxVal * 1.05) {
    idx++;
    if (idx >= choices.length) { idx = 0; step = base * 10; break; }
    step = choices[idx] * base;
  }
  // Prefer a tighter ceiling by trying one step down — accept it when
  // the max still covers the data (>= maxVal) and wastes less headroom.
  if (idx > 0) {
    const tighterStep = choices[idx - 1] * base;
    if (tighterStep * segments >= maxVal) step = tighterStep;
  }
  const max = step * segments;
  const ticks: number[] = [];
  for (let i = 0; i <= segments; i++) ticks.push(step * i);
  return { max, ticks };
}

const TEAM_CHIPS: Array<{ key: string; label: string }> = [
  { key: 'all',  label: 'All' },
  { key: 'arch', label: 'Architect' },
  { key: 'eng',  label: 'Engineer' },
  { key: 'rev',  label: 'Review' },
  { key: 'qa',   label: 'QA' },
];

// ── Burn breakdown ────────────────────────────────────────────────────────
// The server returns spend as slices (agent × model × provider × crew ×
// epic × category × repo); the table sums them along one dimension.

type BurnDimension = 'agent' | 'model' | 'provider' | 'product' | 'repo' | 'crew' | 'epic' | 'category';

const BURN_DIMENSIONS: Array<{ key: BurnDimension; label: string; one: string; many: string }> = [
  { key: 'agent',    label: 'Agent',    one: 'agent',    many: 'agents' },
  { key: 'model',    label: 'Model',    one: 'model',    many: 'models' },
  { key: 'provider', label: 'Provider', one: 'provider', many: 'providers' },
  { key: 'product',  label: 'Product',  one: 'product',  many: 'products' },
  { key: 'repo',     label: 'Repo',     one: 'repo',     many: 'repos' },
  { key: 'crew',     label: 'Crew',     one: 'crew',     many: 'crews' },
  { key: 'epic',     label: 'Epic',     one: 'epic',     many: 'epics' },
  { key: 'category', label: 'Gen / Eval', one: 'side',   many: 'sides' },
];

interface BurnRow {
  key: string;
  label: string;
  /** Short mono prefix, e.g. the agent or epic id. */
  tag?: string;
  /** Agent role (agent dimension only). */
  detail?: string;
  cost24hUsd: number;
  costRangeUsd: number;
  tokens: number;
  spark: number[];
  /** Distinct agents contributing to the row. */
  agents: number;
  /** True for the "not recorded" / "no product" style catch-all rows. */
  missing: boolean;
}

function describeSlice(
  s: CostSlice,
  dim: BurnDimension,
  epicName: (id: string) => string | undefined,
): Pick<BurnRow, 'key' | 'label' | 'tag' | 'detail' | 'missing'> {
  switch (dim) {
    case 'agent':
      return { key: s.agentId, label: s.agentName || s.agentId, tag: s.agentId, detail: s.role, missing: false };
    case 'model':
      return { key: s.model, label: s.model || 'Not recorded', missing: !s.model };
    case 'provider':
      return { key: s.provider, label: s.provider || 'Not recorded', missing: !s.provider };
    case 'product':
      return { key: s.productId, label: s.productName || s.productId || 'No product', missing: !s.productId };
    case 'repo':
      return { key: s.repoId, label: s.repoId || 'No repo', missing: !s.repoId };
    case 'crew':
      return { key: s.crewId, label: s.crewName || s.crewId || 'No crew', missing: !s.crewId };
    case 'epic':
      return s.epicId === 'unassigned'
        ? { key: s.epicId, label: 'Unassigned', missing: true }
        : { key: s.epicId, label: epicName(s.epicId) ?? s.epicId, tag: s.epicId, missing: false };
    case 'category':
      return { key: s.category, label: s.category.charAt(0).toUpperCase() + s.category.slice(1), missing: false };
  }
}

function groupSlices(
  slices: CostSlice[],
  dim: BurnDimension,
  epicName: (id: string) => string | undefined,
): BurnRow[] {
  const rows = new Map<string, BurnRow & { agentIds: Set<string> }>();
  for (const s of slices) {
    const d = describeSlice(s, dim, epicName);
    let row = rows.get(d.key);
    if (!row) {
      row = { ...d, cost24hUsd: 0, costRangeUsd: 0, tokens: 0, spark: s.spark.map(() => 0), agents: 0, agentIds: new Set() };
      rows.set(d.key, row);
    }
    row.cost24hUsd += s.cost24hUsd;
    row.costRangeUsd += s.costRangeUsd;
    row.tokens += s.tokens;
    s.spark.forEach((v, i) => { row!.spark[i] = (row!.spark[i] ?? 0) + v; });
    row.agentIds.add(s.agentId);
  }
  return [...rows.values()]
    .map(({ agentIds, ...r }) => ({ ...r, key: r.key || '__none', agents: agentIds.size }))
    .sort((a, b) => b.costRangeUsd - a.costRangeUsd);
}

function fmtTokens(n: number): string {
  if (n >= 1e9) return `${(n / 1e9).toFixed(1)}B`;
  if (n >= 1e6) return `${(n / 1e6).toFixed(1)}M`;
  return `${(n / 1000).toFixed(0)}k`;
}

export function CostView() {
  const apiState = useStateStore((s) => s.state);
  const epics: Epic[] = apiState?.epics ?? sampleState.epics;
  const cards: Card[] = apiState?.cards ?? sampleState.cards;

  // Live cost rollup from /api/cost/summary; keep the prototype fixtures as
  // the offline fallback (Phase 11: "hard-coded values stay as fallback
  // fixtures only when the runner is offline").
  const [summary, setSummary] = useState<CostSummary>(() => buildFallback());

  // Filter state
  const [teamFilter, setTeamFilter] = useState('all');
  const [productFilter, setProductFilter] = useState<string[]>([]);
  const [repoFilter, setRepoFilter] = useState<string[]>([]);

  // Range state. `customRange` is the applied custom range; the draft
  // inputs only take effect on Apply so typing a date doesn't refetch on
  // every keystroke.
  const [preset, setPresetState] = useState<RangePreset>('week');
  // Bars clicked into, outermost first. Picking a range starts over.
  const [drill, setDrill] = useState<DrillLevel[]>([]);
  const setPreset = (p: RangePreset) => { setPresetState(p); setDrill([]); };
  const drilled = drill.length > 0 ? drill[drill.length - 1] : null;
  const [customRange, setCustomRange] = useState(() => presetRange('month'));
  const [draftFrom, setDraftFrom] = useState(customRange.from);
  const [draftTo, setDraftTo] = useState(customRange.to);
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  // True once a live response arrives without range fields: an older API
  // build that ignores from/to and always returns the last 7 days.
  const [apiIgnoresRange, setApiIgnoresRange] = useState(false);

  const range: { from: string; to: string; bucket?: CostBucket } = drilled
    ?? (preset === 'custom' ? customRange : presetRange(preset));
  const today = utcToday();
  const draftError = !draftFrom || !draftTo
    ? 'Pick both dates'
    : draftFrom > draftTo
      ? 'Start date is after end date'
      : draftFrom > today
        ? 'Start date is in the future'
        : daysBetween(draftFrom, draftTo) > MAX_RANGE_DAYS
          ? 'Range is longer than 3 years'
          : null;

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    void (async () => {
      try {
        const live = await forgeApi.getCostSummary({ from: range.from, to: range.to, bucket: range.bucket });
        if (cancelled) return;
        setSummary(live);
        setApiIgnoresRange(!live.rangeStart);
        setLoadError(null);
      } catch (err) {
        if (cancelled) return;
        console.warn('[forge] /api/cost/summary failed', err);
        setLoadError(err instanceof Error ? err.message : String(err));
      } finally {
        if (!cancelled) setLoading(false);
      }
    })();
    return () => { cancelled = true; };
  }, [range.from, range.to, range.bucket]);

  // Describe the range the server actually used (it trims a future end
  // date to today); fall back to the requested range for the fixtures.
  const shownFrom = summary.rangeStart || (apiIgnoresRange ? addUtcDays(utcToday(), -6) : range.from);
  const shownTo = summary.rangeEnd || (apiIgnoresRange ? utcToday() : range.to);
  // An older API always returns 7 days; label what is shown, not what was asked.
  const labels = apiIgnoresRange
    ? { long: 'Past 7 days', short: '7d' }
    : rangeLabels(drilled ? 'custom' : preset, shownFrom, shownTo);
  const rangeDays = daysBetween(shownFrom, shownTo);
  const bucketWord = summary.bucket ?? 'day';
  // A bar can be drilled into when a finer bucket exists and the server
  // honours ranges (an older build always returns the last 7 days).
  const finer = apiIgnoresRange || loading ? undefined : FINER_BUCKET[summary.bucket ?? 'day'];
  const drillInto = (day: CostDailyPoint) => {
    if (!finer) return;
    setDrill((d) => [...d, { from: day.date, to: day.endDate || day.date, bucket: finer, label: barSpan(day, summary.bucket) }]);
  };
  const baseLabel = preset === 'custom'
    ? rangeLabels('custom', customRange.from, customRange.to).long
    : RANGE_PRESETS.find((p) => p.key === preset)!.label;

  // Breakdown dimension for the burn table. Anything other than "agent"
  // needs slices, which older API builds and the offline fixtures lack.
  const [dimension, setDimension] = useState<BurnDimension>('agent');
  const slices = summary.slices;
  const activeDimension: BurnDimension = slices ? dimension : 'agent';

  const hasFilter = teamFilter !== 'all' || productFilter.length > 0 || repoFilter.length > 0;

  // Filters apply per slice when slices exist, so a product/repo filter
  // counts only that product's spend. Without slices they fall back to the
  // agent-level match (any agent that touched the product).
  const filteredSlices = useMemo(() => {
    if (!slices) return [];
    return slices.filter((s) =>
      (teamFilter === 'all' || s.role === teamFilter)
      && (productFilter.length === 0 || productFilter.includes(s.productId))
      && (repoFilter.length === 0 || repoFilter.includes(s.repoId)));
  }, [slices, teamFilter, productFilter, repoFilter]);

  const filteredAgents = useMemo(() => {
    let result = summary.agents;
    if (teamFilter !== 'all') result = result.filter((a) => a.role === teamFilter);
    if (productFilter.length > 0) result = result.filter((a) => a.products?.some((p) => productFilter.includes(p)));
    if (repoFilter.length > 0) result = result.filter((a) => a.repos?.some((r) => repoFilter.includes(r)));
    return result;
  }, [summary.agents, teamFilter, productFilter, repoFilter]);

  // Derive filter options from the data actually in range.
  const teamCounts = useMemo(() => {
    const roleOf = new Map<string, string>();
    if (slices) for (const s of slices) roleOf.set(s.agentId, s.role);
    else for (const a of summary.agents) roleOf.set(a.id, a.role);
    const counts: Record<string, number> = { all: roleOf.size };
    for (const role of roleOf.values()) counts[role] = (counts[role] ?? 0) + 1;
    return counts;
  }, [slices, summary.agents]);

  const productOptions = useMemo(() => {
    const map = new Map<string, string>();
    if (slices) {
      for (const s of slices) if (s.productId) map.set(s.productId, s.productName || s.productId);
    } else {
      for (const a of summary.agents) for (const p of a.products ?? []) map.set(p, p);
    }
    return [...map.entries()].map(([value, label]) => ({ value, label })).sort((a, b) => a.label.localeCompare(b.label));
  }, [slices, summary.agents]);

  const repoOptions = useMemo(() => {
    const set = new Set<string>();
    if (slices) {
      for (const s of slices) if (s.repoId) set.add(s.repoId);
    } else {
      for (const a of summary.agents) for (const r of a.repos ?? []) set.add(r);
    }
    return [...set].sort().map((r) => ({ value: r, label: r }));
  }, [slices, summary.agents]);

  const todayTotal = summary.todayUsd;
  const week7d = summary.week7dUsd;
  const dailyCap = summary.dailyCapUsd;
  const rangeTotal = summary.rangeUsd ?? summary.days.reduce((s, d) => s + d.totalUsd, 0);
  const burnRate = rangeDays > 0 ? rangeTotal / rangeDays : 0;
  const forecast7d = burnRate * 7;
  const prior = summary.priorRangeUsd;
  const priorDeltaPct = prior !== undefined && prior > 0 ? ((rangeTotal - prior) / prior) * 100 : null;

  // Scale Y-axis to the actual spend distribution, not the daily cap. The
  // cap is shown by the right-rail gauge ("Today vs cap") and the Today
  // stat cell — including it here flattens every bar to a hairline when
  // realised spend is well below the cap (the common case during ramp-up).
  const yScale = useMemo(
    () => niceTicks(Math.max(0, ...summary.days.map((d) => d.totalUsd)), 4),
    [summary],
  );
  const dayMax = yScale.max;

  const epicById = useMemo(() => new Map(epics.map((e) => [e.id, e])), [epics]);

  const epicLegend = useMemo(() => {
    return summary.epics.map((row) => {
      const meta = epicById.get(row.epicId);
      return {
        id: row.epicId,
        name: meta?.name ?? row.epicId,
        color: meta ? epicVar(meta.color) : 'var(--text-tertiary)',
        total: row.totalUsd ?? row.total7dUsd ?? 0,
      };
    });
  }, [summary, epicById]);

  const ranked = useMemo(() => {
    return cards
      .filter((c) => c.cost > 0)
      .sort((a, b) => b.cost - a.cost)
      .slice(0, 8);
  }, [cards]);

  // Burn table rows for the chosen dimension.
  const burnRows: BurnRow[] = useMemo(() => {
    if (!slices) {
      return filteredAgents.map((a) => ({
        key: a.id,
        label: a.name,
        tag: a.id,
        detail: a.role,
        cost24hUsd: a.cost24hUsd,
        costRangeUsd: a.costRangeUsd ?? a.cost7dUsd,
        tokens: a.tokens,
        spark: a.spark,
        agents: 1,
        missing: false,
      }));
    }
    return groupSlices(filteredSlices, activeDimension, (id) => epicById.get(id)?.name);
  }, [slices, filteredAgents, filteredSlices, activeDimension, epicById]);
  const totalBurn = burnRows.reduce((s, r) => s + r.costRangeUsd, 0);
  const dimMeta = BURN_DIMENSIONS.find((d) => d.key === activeDimension)!;
  const hasMissingRow = burnRows.some((r) => r.missing && r.costRangeUsd > 0);

  // Dense charts (a month of days, a year of weeks) drop the per-bar totals
  // and show every Nth axis label so text doesn't collide; hover tooltips
  // still carry every bar's value.
  const barCount = summary.days.length;
  const denseChart = barCount > 14;
  const labelEvery = barCount > 14 ? Math.ceil(barCount / 10) : 1;
  const budgetPct = dailyCap > 0
    ? Math.min(100, Math.round((todayTotal / dailyCap) * 100))
    : 0;

  return (
    <section className="view active" id="view-cost">
      <div className="page-head">
        <div className="page-head-left">
          <div className="page-eyebrow">
            <span><span className="num">09</span>&nbsp;Cost</span>
            <span className="sep">/</span>
            <span>${todayTotal.toFixed(2)} today · ${week7d.toFixed(2)} week</span>
            <span className="sep">/</span>
            <span><span className="live-dot" />{budgetPct}% of daily cap</span>
          </div>
          <h1 className="page-title">
            <span className="mark" />
            Where the tokens went
          </h1>
        </div>
        <div className="page-head-right">
          <button className="btn btn-secondary">Export CSV</button>
          <button className="btn btn-primary">Adjust caps</button>
        </div>
      </div>

      {/* ── Date range ─────────────────────────────────────────────── */}
      <div className="filter-bar cost-range-bar">
        <div className="filter-chips" role="group" aria-label="Date range">
          {RANGE_PRESETS.map((p) => (
            <button
              key={p.key}
              className={`filter-chip${preset === p.key ? ' active' : ''}`}
              aria-pressed={preset === p.key}
              onClick={() => setPreset(p.key)}
            >
              {p.label}
            </button>
          ))}
        </div>

        {preset === 'custom' && (
          <form
            className="cost-range-custom"
            onSubmit={(e) => {
              e.preventDefault();
              if (!draftError) setCustomRange({ from: draftFrom, to: draftTo });
            }}
          >
            <label className="filter-select">
              <span className="label">From</span>
              <input type="date" value={draftFrom} max={today} onChange={(e) => setDraftFrom(e.target.value)} />
            </label>
            <label className="filter-select">
              <span className="label">To</span>
              <input type="date" value={draftTo} max={today} onChange={(e) => setDraftTo(e.target.value)} />
            </label>
            <button
              type="submit"
              className="btn btn-secondary"
              style={{ fontSize: 11, padding: '4px 10px' }}
              disabled={!!draftError || (draftFrom === customRange.from && draftTo === customRange.to)}
            >
              Apply
            </button>
            {draftError && <span className="cost-range-error">{draftError}</span>}
          </form>
        )}

        {drill.length > 0 && (
          <nav className="cost-drill" aria-label="Drill-down">
            <button type="button" className="cost-drill-step" onClick={() => setDrill([])}>{baseLabel}</button>
            {drill.map((lvl, i) => (
              <Fragment key={`${lvl.from}:${lvl.bucket}`}>
                <span className="cost-drill-sep" aria-hidden="true">›</span>
                {i === drill.length - 1
                  ? <span className="cost-drill-step is-current" aria-current="page">{lvl.label}</span>
                  : <button type="button" className="cost-drill-step" onClick={() => setDrill((d) => d.slice(0, i + 1))}>{lvl.label}</button>}
              </Fragment>
            ))}
          </nav>
        )}

        <span className="cost-range-summary">
          {labels.long}
          {preset !== 'custom' && !drilled && <> · {fmtDate(shownFrom, shownFrom.slice(0, 4) !== shownTo.slice(0, 4))} – {fmtDate(shownTo, true)}</>}
          {' '}· by {bucketWord}
          {loading && <> · loading…</>}
          {apiIgnoresRange && !loading && (
            <span className="cost-range-error"> · this Forge.Api build predates date ranges — restart it to apply the selected range</span>
          )}
          {loadError && !loading && <span className="cost-range-error"> · couldn’t load ({loadError})</span>}
        </span>
      </div>

      {/* ── Filter bar ─────────────────────────────────────────────── */}
      <div className="filter-bar" style={{ paddingBottom: 14 }}>
        <div className="filter-chips">
          {TEAM_CHIPS.map((chip) => (
            <button
              key={chip.key}
              className={`filter-chip${teamFilter === chip.key ? ' active' : ''}`}
              onClick={() => setTeamFilter(chip.key)}
            >
              {chip.label}
              <span className="count">{teamCounts[chip.key] ?? 0}</span>
            </button>
          ))}
        </div>

        {productOptions.length > 0 && (
          <CostMultiSelect
            label="Product"
            options={productOptions}
            selected={productFilter}
            onChange={setProductFilter}
          />
        )}

        {repoOptions.length > 0 && (
          <CostMultiSelect
            label="Repo"
            options={repoOptions}
            selected={repoFilter}
            onChange={setRepoFilter}
          />
        )}

        {hasFilter && (
          <button
            className="btn btn-secondary"
            style={{ fontSize: 11, padding: '4px 10px' }}
            onClick={() => { setTeamFilter('all'); setProductFilter([]); setRepoFilter([]); }}
          >
            Clear filters
          </button>
        )}
      </div>

      <div className="workstreams-stats" style={{ margin: '0 28px 16px' }}>
        <div className="stat-cell">
          <div className="stat-cell-label">Today</div>
          <div className="stat-cell-val">${todayTotal.toFixed(2)}<span className="unit">/ ${dailyCap.toFixed(2)} cap</span></div>
          <div className="stat-cell-trend">{budgetPct}% used · {Math.round(((1 - budgetPct / 100) * 24))}h headroom</div>
        </div>
        <div className="stat-cell">
          <div className="stat-cell-label">{labels.long}</div>
          <div className="stat-cell-val">${rangeTotal.toFixed(2)}</div>
          <div className="stat-cell-trend">
            {priorDeltaPct !== null ? (
              <>
                {/* Spend rising is the bad direction, so it takes the danger colour. */}
                <span style={{ color: priorDeltaPct > 0 ? 'var(--danger)' : 'var(--success)' }}>
                  {priorDeltaPct > 0 ? '+' : ''}{priorDeltaPct.toFixed(0)}%
                </span>{' '}
                vs prior {rangeDays}d
              </>
            ) : prior !== undefined ? (
              <>no spend in prior {rangeDays}d</>
            ) : (
              <>prior period unavailable</>
            )}
          </div>
        </div>
        <div className="stat-cell">
          <div className="stat-cell-label">Burn rate</div>
          <div className="stat-cell-val">${burnRate.toFixed(2)}<span className="unit">/ day avg</span></div>
          <div className="stat-cell-trend">over {rangeDays} day{rangeDays === 1 ? '' : 's'}</div>
        </div>
        <div className="stat-cell">
          <div className="stat-cell-label">7d forecast</div>
          <div className="stat-cell-val">${forecast7d.toFixed(0)}</div>
          <div className="stat-cell-trend">at current burn</div>
        </div>
      </div>

      <div className="cost-wrap">
        <div className="cost-main">
          <div className="cost-card">
            <div className="cost-card-head">
              <span className="cost-card-title">Spend by epic — {preset === 'custom' || drilled ? labels.long : labels.long.toLowerCase()}</span>
              <span className="cost-card-eyebrow">
                stacked by {bucketWord} · ${rangeTotal.toFixed(2)} total
                {finer && <> · click a bar for its {finer === 'day' ? 'days' : `${finer}s`}</>}
              </span>
            </div>
            <div className="cost-chart">
              <div className="cost-chart-yaxis">
                {[...yScale.ticks].reverse().map((t) => (
                  <span key={t}>{fmtAxis(t)}</span>
                ))}
              </div>
              <div
                className={`cost-chart-bars${denseChart ? ' dense' : ''}`}
                style={{
                  gridTemplateColumns: `repeat(${Math.max(1, barCount)}, 1fr)`,
                  gap: barCount <= 14 ? 10 : barCount <= 31 ? 4 : 2,
                }}
              >
                <div className="cost-chart-grid">
                  {yScale.ticks.map((_, i) => <div key={i} />)}
                </div>
                {summary.days.map((day, i) => {
                  const dayTotal = day.totalUsd;
                  const heightPct = dayMax > 0 ? (dayTotal / dayMax) * 100 : 0;
                  const span = barSpan(day, summary.bucket);
                  // Always label the last bar; otherwise every Nth counting back from it.
                  const showLabel = (barCount - 1 - i) % labelEvery === 0;
                  return (
                    <div
                      className={`cost-chart-col${finer ? ' drillable' : ''}`}
                      key={`${day.date}:${i}`}
                      data-today={i === summary.todayIndex || undefined}
                      title={`${span} · ${fmt(dayTotal)}`}
                      {...(finer ? {
                        role: 'button',
                        tabIndex: 0,
                        'aria-label': `${span}, ${fmt(dayTotal)}. Show its ${finer === 'day' ? 'days' : `${finer}s`}`,
                        onClick: () => drillInto(day),
                        onKeyDown: (e: KeyboardEvent) => {
                          if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); drillInto(day); }
                        },
                      } : {})}
                    >
                      <div className="cost-chart-stack" style={{ height: `${heightPct}%` }}>
                        {Object.entries(day.byEpic).map(([epicId, v]) => {
                          if (v === 0) return null;
                          const segPct = dayTotal > 0 ? (v / dayTotal) * 100 : 0;
                          const meta = epicById.get(epicId);
                          const color = meta ? epicVar(meta.color) : 'var(--text-tertiary)';
                          return (
                            <div
                              key={epicId}
                              className="seg"
                              style={{ height: `${segPct}%`, background: color }}
                              title={`${span} · ${epicId} · ${fmt(v)}`}
                            />
                          );
                        })}
                      </div>
                      {!denseChart && <span className="cost-total">{fmt(dayTotal)}</span>}
                      {showLabel && <span className="label">{day.label}</span>}
                    </div>
                  );
                })}
              </div>
            </div>
            <div className="cost-legend">
              {epicLegend.map((e) => (
                <span className="cost-legend-item" key={e.id} title={e.name}>
                  <span className="swatch" style={{ background: e.color }} />
                  {e.id}
                  <span className="num">${e.total.toFixed(2)}</span>
                </span>
              ))}
            </div>
          </div>

          <div className="cost-card">
            <div className="cost-card-head">
              <span className="cost-card-title">Burn by {dimMeta.label.toLowerCase()}</span>
              <span className="cost-card-eyebrow">{labels.short} · ${totalBurn.toFixed(2)} across {burnRows.length} {burnRows.length === 1 ? dimMeta.one : dimMeta.many}{hasFilter ? ' (filtered)' : ''}</span>
            </div>
            <div className="filter-chips cost-dim-chips" role="tablist" aria-label="Break spend down by">
              {BURN_DIMENSIONS.map((d) => {
                const disabled = !slices && d.key !== 'agent';
                return (
                  <button
                    key={d.key}
                    role="tab"
                    aria-selected={activeDimension === d.key}
                    className={`filter-chip${activeDimension === d.key ? ' active' : ''}`}
                    disabled={disabled}
                    title={disabled ? 'Needs the current Forge.Api build' : undefined}
                    onClick={() => setDimension(d.key)}
                  >
                    {d.label}
                  </button>
                );
              })}
            </div>
            <table className="burn-table">
              <thead>
                <tr>
                  <th>{dimMeta.label}</th>
                  <th>{activeDimension === 'agent' ? 'Role' : 'Agents'}</th>
                  <th className="num">24h</th>
                  <th className="num">{labels.short}</th>
                  <th className="num">Tokens</th>
                  <th>Trend</th>
                  <th>Share</th>
                </tr>
              </thead>
              <tbody>
                {burnRows.map((r) => {
                  const share = totalBurn > 0 ? (r.costRangeUsd / totalBurn) * 100 : 0;
                  return (
                    <tr key={r.key}>
                      <td className="name" title={r.key}>
                        {r.tag && (
                          <span style={{ fontFamily: 'var(--font-mono)', fontSize: 10, color: 'var(--text-tertiary)' }}>
                            {r.tag}
                          </span>
                        )}
                        <span style={r.missing ? { color: 'var(--text-tertiary)', fontStyle: 'italic' } : undefined}>{r.label}</span>
                      </td>
                      <td>
                        {activeDimension === 'agent'
                          ? <span className="role-tag">{r.detail}</span>
                          : <span style={{ fontFamily: 'var(--font-mono)', fontSize: 11, color: 'var(--text-tertiary)' }}>{r.agents}</span>}
                      </td>
                      <td className="num cost">${r.cost24hUsd.toFixed(2)}</td>
                      <td className="num">${r.costRangeUsd.toFixed(2)}</td>
                      <td className="num" style={{ color: 'var(--text-tertiary)' }}>{fmtTokens(r.tokens)}</td>
                      <td className="spark"><Sparkline values={r.spark} /></td>
                      <td className="share">
                        <span className="bar"><span className="bar-fill" style={{ width: `${share}%` }} /></span>
                        {share.toFixed(0)}%
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
            {hasMissingRow && (activeDimension === 'model' || activeDimension === 'provider') && (
              <div className="cost-dim-note">
                “Not recorded” is spend from runs before Forge started saving each run’s model and provider.
              </div>
            )}
          </div>
        </div>

        <aside className="cost-rail">
          <div className="cost-card">
            <div className="cost-card-head">
              <span className="cost-card-title">Today vs cap</span>
              <span className="cost-card-eyebrow">live</span>
            </div>
            <div className="budget-gauge">
              <BudgetArc pct={budgetPct} />
              <div className="val">{budgetPct}%</div>
              <div className="sub">${todayTotal.toFixed(2)} of ${dailyCap.toFixed(2)}</div>
            </div>
          </div>

          <div className="cost-card">
            <div className="cost-card-head">
              <span className="cost-card-title">Alerts</span>
              <span className="cost-card-eyebrow">24h</span>
            </div>
            <div className="budget-alerts">
              <div className="budget-alert warn">
                <span className="dot" />
                <span className="body">
                  <strong>EPIC-024</strong> consuming 49% of weekly burn. Watch the OIDC + IdP failover branches.
                </span>
              </div>
              <div className="budget-alert info">
                <span className="dot" />
                <span className="body">
                  <strong>EPIC-018</strong> tapering to zero — BITS epic is winding down as expected.
                </span>
              </div>
              <div className="budget-alert danger">
                <span className="dot" />
                <span className="body">
                  At current rate, daily cap will be hit at <strong>~16:40</strong>. Consider pausing low-priority agents.
                </span>
              </div>
            </div>
          </div>

          <div className="cost-card">
            <div className="cost-card-head">
              <span className="cost-card-title">Most expensive cards</span>
              <span className="cost-card-eyebrow">all time</span>
            </div>
            <div className="cost-rank-list">
              {ranked.map((c, i) => (
                <div className="cost-rank-row" key={c.id}>
                  <span className="pos">{i + 1}</span>
                  <span className="body">
                    <span className="id">{c.id}</span>
                    <span className="title" title={c.title}>{c.title}</span>
                  </span>
                  <span className="cost">${c.cost.toFixed(2)}</span>
                </div>
              ))}
            </div>
          </div>
        </aside>
      </div>
    </section>
  );
}

// 270-degree arc gauge for the today/cap dial. Drawn as a single track
// arc; the fill is the same arc clipped via stroke-dasharray.
function BudgetArc({ pct }: { pct: number }) {
  const r = 56;
  const cx = 70, cy = 70;
  // Sweep from 135° (lower-left) clockwise 270° to 45° (lower-right).
  const startRad = (135 * Math.PI) / 180;
  const endRad = (135 + 270) * Math.PI / 180;
  const start = { x: cx + r * Math.cos(startRad), y: cy + r * Math.sin(startRad) };
  const end = { x: cx + r * Math.cos(endRad), y: cy + r * Math.sin(endRad) };
  // Track path: large-arc=1 because sweep > 180°, sweep-flag=1 (clockwise).
  const trackPath = `M ${start.x.toFixed(2)} ${start.y.toFixed(2)} A ${r} ${r} 0 1 1 ${end.x.toFixed(2)} ${end.y.toFixed(2)}`;
  const arcLen = (270 / 360) * 2 * Math.PI * r;
  const filled = arcLen * (Math.min(100, Math.max(0, pct)) / 100);
  const color = pct < 60 ? 'var(--success)' : pct < 85 ? 'var(--warning)' : 'var(--danger)';

  return (
    <svg width="140" height="120" viewBox="0 0 140 130">
      <path d={trackPath} stroke="var(--bg-sunken)" strokeWidth="10" fill="none" strokeLinecap="round" />
      <path
        d={trackPath}
        stroke={color}
        strokeWidth="10"
        fill="none"
        strokeLinecap="round"
        strokeDasharray={`${filled.toFixed(2)} ${arcLen.toFixed(2)}`}
      />
    </svg>
  );
}

// Tiny inline sparkline for the per-agent burn table. Path is a simple
// linear interpolation across the 7-day series, normalised to 24×40.
function Sparkline({ values: raw }: { values: number[] }) {
  if (raw.length === 0) return null;
  // A one-bucket range has no line to draw; repeat the point so it renders flat.
  const values = raw.length === 1 ? [raw[0], raw[0]] : raw;
  const w = 64, h = 18;
  const min = Math.min(...values);
  const max = Math.max(...values);
  const span = Math.max(0.001, max - min);
  const points = values.map((v, i) => {
    const x = (i / (values.length - 1)) * w;
    const y = h - ((v - min) / span) * h;
    return `${x.toFixed(1)},${y.toFixed(1)}`;
  }).join(' ');
  const lastVal = values[values.length - 1];
  const firstVal = values[0];
  const trendUp = lastVal >= firstVal;
  return (
    <svg width={w} height={h} viewBox={`0 0 ${w} ${h}`} aria-hidden>
      <polyline
        points={points}
        fill="none"
        stroke={trendUp ? 'var(--success)' : 'var(--danger)'}
        strokeWidth="1.4"
        strokeLinecap="round"
        strokeLinejoin="round"
      />
      <circle
        cx={w}
        cy={h - ((lastVal - min) / span) * h}
        r={1.6}
        fill={trendUp ? 'var(--success)' : 'var(--danger)'}
      />
    </svg>
  );
}

function CostMultiSelect({ label, options, selected, onChange }: {
  label: string;
  options: Array<{ value: string; label: string }>;
  selected: string[];
  onChange: (v: string[]) => void;
}) {
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLDivElement>(null);

  useEffect(() => {
    function handleClick(e: MouseEvent) {
      if (ref.current && !ref.current.contains(e.target as Node)) setOpen(false);
    }
    if (open) document.addEventListener('mousedown', handleClick);
    return () => document.removeEventListener('mousedown', handleClick);
  }, [open]);

  const toggle = (value: string) => {
    onChange(
      selected.includes(value)
        ? selected.filter((v) => v !== value)
        : [...selected, value],
    );
  };

  const displayLabel = selected.length === 0
    ? `${label}: All`
    : `${label}: ${selected.length} selected`;

  return (
    <div ref={ref} style={{ position: 'relative' }}>
      <button
        type="button"
        className="filter-select"
        onClick={() => setOpen(!open)}
        style={{
          cursor: 'pointer',
          background: selected.length > 0 ? 'var(--accent-bg, rgba(79,140,255,0.12))' : undefined,
          borderColor: selected.length > 0 ? 'var(--accent)' : undefined,
          minWidth: 120,
        }}
      >
        {displayLabel} ▾
      </button>
      {open && (
        <div style={{
          position: 'absolute',
          top: '100%',
          left: 0,
          zIndex: 100,
          background: 'var(--bg-elevated)',
          border: '1px solid var(--border)',
          borderRadius: 'var(--radius-md)',
          padding: '6px 0',
          minWidth: 180,
          maxHeight: 240,
          overflow: 'auto',
          boxShadow: '0 4px 16px rgba(0,0,0,0.2)',
        }}>
          {options.map((opt) => (
            <label
              key={opt.value}
              style={{
                display: 'flex',
                alignItems: 'center',
                gap: 8,
                padding: '5px 12px',
                cursor: 'pointer',
                fontSize: 12,
                color: 'var(--text-primary)',
              }}
              onMouseDown={(e) => e.preventDefault()}
            >
              <input
                type="checkbox"
                checked={selected.includes(opt.value)}
                onChange={() => toggle(opt.value)}
                style={{ accentColor: 'var(--accent)' }}
              />
              {opt.label}
            </label>
          ))}
        </div>
      )}
    </div>
  );
}
