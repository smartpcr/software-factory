// -----------------------------------------------------------------------
// <copyright file="dagOrder.ts" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

// Column placement and in-column order for the decomposition DAG
// (`layoutPhase` in SwarmDetailPanel), as pure functions with a vitest
// lock-in.
//
// 1. Depth. A stage usually depends on the previous stage's E2E card
//    (`2.3-e2e`), which is stacked under its impl card and shares its slot.
//    Depth used to count only impl-to-impl edges, so those stages sat in
//    column 0 beside what they depend on, and their connectors detoured as
//    rails around other cards. A dependency on an E2E card now counts as a
//    dependency on its impl sibling.
// 2. Order within a column: barycenter crossing reduction. Each column is
//    sorted by the mean position of the cards it connects to in the
//    neighbouring columns, sweeping right then left a few times. Fewer edge
//    crossings means fewer connectors passing over other stages.
// 3. An amend card (a plan revision's follow-up to a finished stage) sits
//    right after the stage it amends when both land in the same column.

export interface DagNode {
  id: string;
  deps: readonly string[];
  /** For an amend workstream, the id of the finished workstream it amends. */
  amendsId?: string | null;
}

/**
 * Longest-path depth of each node over intra-set dependencies. `aliasOf`
 * maps an id outside the set (an E2E card) to the node that stands for it
 * (its impl sibling). Cycles are cut (a node on the current path counts 0).
 */
export function computeDepths(
  nodes: readonly DagNode[],
  aliasOf: ReadonlyMap<string, string> = new Map(),
): Map<string, number> {
  const byId = new Map(nodes.map((n) => [n.id, n]));
  const depths = new Map<string, number>();

  const upstreamOf = (n: DagNode): string[] => {
    const out: string[] = [];
    for (const d of n.deps) {
      const id = byId.has(d) ? d : aliasOf.get(d);
      if (id && id !== n.id && byId.has(id) && !out.includes(id)) out.push(id);
    }
    return out;
  };

  const visit = (id: string, path: Set<string>): number => {
    const cached = depths.get(id);
    if (cached !== undefined) return cached;
    if (path.has(id)) return 0;
    const node = byId.get(id);
    if (!node) return 0;
    path.add(id);
    const ups = upstreamOf(node);
    const d = ups.length === 0 ? 0 : 1 + Math.max(...ups.map((u) => visit(u, path)));
    path.delete(id);
    depths.set(id, d);
    return d;
  };

  for (const n of nodes) visit(n.id, new Set());
  return depths;
}

/**
 * Group nodes into depth columns and order each column to reduce edge
 * crossings (barycenter heuristic, `sweeps` down-and-up passes). The
 * starting order is the input order, which also breaks ties, so a graph
 * with no edges keeps plan order. Amends follow their original.
 */
export function orderColumns(
  nodes: readonly DagNode[],
  aliasOf: ReadonlyMap<string, string> = new Map(),
  sweeps = 4,
): string[][] {
  const depths = computeDepths(nodes, aliasOf);
  const byId = new Map(nodes.map((n) => [n.id, n]));
  const planIndex = new Map(nodes.map((n, i) => [n.id, i]));
  const maxDepth = Math.max(0, ...Array.from(depths.values()));
  const cols: string[][] = Array.from({ length: maxDepth + 1 }, () => []);
  for (const n of nodes) cols[depths.get(n.id) ?? 0].push(n.id);

  // Undirected adjacency between nodes in different columns.
  const neighbours = new Map<string, Set<string>>();
  const link = (a: string, b: string) => {
    if (!neighbours.has(a)) neighbours.set(a, new Set());
    neighbours.get(a)!.add(b);
  };
  for (const n of nodes) {
    for (const d of n.deps) {
      const up = byId.has(d) ? d : aliasOf.get(d);
      if (!up || up === n.id || !byId.has(up)) continue;
      link(n.id, up);
      link(up, n.id);
    }
  }

  const positionOf = () => {
    const pos = new Map<string, number>();
    for (const col of cols) {
      col.forEach((id, i) => pos.set(id, col.length > 1 ? i / (col.length - 1) : 0.5));
    }
    return pos;
  };

  const sortColumn = (d: number, side: 'left' | 'right') => {
    const pos = positionOf();
    const current = new Map(cols[d].map((id, i) => [id, i]));
    const score = (id: string): number => {
      const ns = Array.from(neighbours.get(id) ?? []).filter((nb) => {
        const nd = depths.get(nb) ?? 0;
        return side === 'left' ? nd < d : nd > d;
      });
      if (ns.length === 0) {
        // No neighbour on that side: keep its current relative slot.
        return cols[d].length > 1 ? current.get(id)! / (cols[d].length - 1) : 0.5;
      }
      return ns.reduce((sum, nb) => sum + (pos.get(nb) ?? 0.5), 0) / ns.length;
    };
    const scored = cols[d].map((id) => ({ id, s: score(id) }));
    scored.sort((a, b) => a.s - b.s || (planIndex.get(a.id)! - planIndex.get(b.id)!));
    cols[d] = scored.map((x) => x.id);
  };

  for (let s = 0; s < sweeps; s++) {
    for (let d = 1; d <= maxDepth; d++) sortColumn(d, 'left');
    for (let d = maxDepth - 1; d >= 0; d--) sortColumn(d, 'right');
  }

  // Keep each amend right after its original when they share a column.
  return cols.map((col) => {
    const amends = col.filter((id) => {
      const orig = byId.get(id)?.amendsId;
      return !!orig && col.includes(orig);
    });
    if (amends.length === 0) return col;
    const rest = col.filter((id) => !amends.includes(id));
    for (const a of amends) {
      const orig = byId.get(a)!.amendsId!;
      let at = rest.indexOf(orig) + 1;
      while (at < rest.length && byId.get(rest[at])?.amendsId === orig) at++;
      rest.splice(at, 0, a);
    }
    return rest;
  });
}

/** Count edge crossings between adjacent columns (for tests and diagnostics). */
export function countCrossings(cols: readonly string[][], nodes: readonly DagNode[], aliasOf: ReadonlyMap<string, string> = new Map()): number {
  const byId = new Map(nodes.map((n) => [n.id, n]));
  const col = new Map<string, number>();
  const idx = new Map<string, number>();
  cols.forEach((c, d) => c.forEach((id, i) => { col.set(id, d); idx.set(id, i); }));
  const edges: Array<[string, string]> = [];
  for (const n of nodes) {
    for (const dep of n.deps) {
      const up = byId.has(dep) ? dep : aliasOf.get(dep);
      if (up && up !== n.id && col.get(up)! + 1 === col.get(n.id)) edges.push([up, n.id]);
    }
  }
  let crossings = 0;
  for (let i = 0; i < edges.length; i++) {
    for (let j = i + 1; j < edges.length; j++) {
      const [a1, b1] = edges[i];
      const [a2, b2] = edges[j];
      if (col.get(a1) !== col.get(a2)) continue;
      const da = idx.get(a1)! - idx.get(a2)!;
      const db = idx.get(b1)! - idx.get(b2)!;
      if (da * db < 0) crossings++;
    }
  }
  return crossings;
}
