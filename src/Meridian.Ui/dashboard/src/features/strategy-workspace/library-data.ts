import { getStrategyBuilderDefinitions, getStrategyBuilderResearch } from "@/lib/api/strategy-builder.api";
import { getStrategyDesignerDraft, getStrategyDesignerDrafts } from "@/lib/api/strategy-designer-quant.api";
import { experiments, history, newest, projects, registry, type RetainedRun } from "./catalog";
import { builderRow, designerRow, engineRow, runRow, type Row } from "./library-model";
import { activity, latestActivity, observed } from "./activity";
import { authoritative, message, verify } from "./resource";

// Limit fan-out on large libraries. Each source fails independently. Never replace refused
// research with fixture rows, or attach a design to a run by its display name.
async function limited<T, U>(items: T[], signal: AbortSignal, read: (item: T) => Promise<U>) {
  const results: U[] = [];
  let index = 0;
  await Promise.all(Array.from({ length: Math.min(4, items.length) }, async () => {
    while (index < items.length) {
      signal.throwIfAborted();
      const slot = index++;
      results[slot] = await read(items[slot]!);
    }
  }));
  return results;
}

export type LibraryResult = { rows: Row[]; issues: string[] };

export async function libraryData(signal: AbortSignal, account?: string | null, publish?: (snapshot: LibraryResult) => void): Promise<LibraryResult> {
  const options = authoritative(signal);
  const issues = new Set<string>();
  async function attempt<T>(source: string, read: () => Promise<T>) {
    try { return await read(); }
    catch (error) { issues.add(source + " · " + message(error)); return undefined; }
  }
  const [definitions, designs, engines, runs, allProjects] = await Promise.all([
    attempt("Builder", () => getStrategyBuilderDefinitions(options)),
    attempt("Designer", () => getStrategyDesignerDrafts(options)),
    attempt("Registry", () => registry(signal)),
    attempt("History", () => history(signal, account)),
    attempt("Projects", () => projects(signal))
  ]);
  const rows: Row[] = (engines ?? []).map(engineRow);
  const byStrategy = new Map<string, RetainedRun[]>();
  for (const run of runs ?? []) {
    const group = byStrategy.get(run.strategyId) ?? [];
    group.push(run);
    byStrategy.set(run.strategyId, group);
  }
  for (const group of byStrategy.values()) rows.push(runRow(group));
  publish?.({ rows: [...rows, ...(definitions ?? []).map(definition =>
    builderRow(definition, allProjects?.filter(project => project.definitionIds.includes(definition.definitionId)) ?? [])),
    ...(designs ?? []).map(draft => designerRow(draft))], issues: [...issues] });
  const snapshots = (await limited(allProjects ?? [], signal, async project =>
    await attempt("Experiments", () => experiments(project.projectId, signal)) ?? [])).flat();
  const builders = await limited(definitions ?? [], signal, async definition => {
    const id = definition.definitionId;
    const file = await attempt("Research", async () => {
      const value = await getStrategyBuilderResearch(id, undefined, options);
      verify(value.definitionId === id && value.currentRevision === definition.revision && value.evidence.every(item => item.record.definitionId === id));
      return value;
    });
    const row = builderRow(definition, allProjects?.filter(p => p.definitionIds.includes(id)) ?? [], file,
      newest(snapshots.filter(e => e.definitionId === id), e => e.createdAt));
    if (!allProjects) row.archive = "Unknown";
    return row;
  });
  publish?.({ rows: [...rows, ...builders, ...(designs ?? []).map(draft => designerRow(draft))], issues: [...issues] });
  const receipts = (await limited(snapshots, signal, experiment =>
    attempt("Experiment activity", () => activity(experiment, signal)))).flatMap(item => item ?? []);
  const enriched = await limited(builders, signal, async builder => {
    const { row, selected, selectedLink } = latestActivity(builder, receipts);
    const result = selected && await attempt("Experiment result", () => observed(selected, signal));
    if (result) {
      row.freshness = result.freshness;
      if (result.warnings.length && !row.review) row.review = selectedLink;
      row.blockers = [row.blockers, ...result.warnings].filter(Boolean).join(" · ");
    }
    return row;
  });
  rows.push(...enriched);
  // A project can outlive its definition. Only a matching, readable research file
  // with no current revision establishes retirement, never an empty or denied list.
  const active = new Set(definitions?.map(item => item.definitionId));
  const retired = definitions ? [...new Set(allProjects?.flatMap(item => item.definitionIds))].filter(id => !active.has(id)) : [];
  const retained = await limited(retired, signal, async id => {
    const file = await attempt("Retained research", async () => {
      const value = await getStrategyBuilderResearch(id, undefined, options);
      verify(value.definitionId === id && value.currentRevision == null && value.evidence.every(item => item.record.definitionId === id));
      return value;
    });
    if (!file) return;
    const experiments = newest(snapshots.filter(item => item.definitionId === id), item => item.createdAt);
    const record = file.evidence[0]?.record;
    const revision = record?.definitionRevision ?? experiments[0]?.definitionRevision;
    const activity = record?.recordedAt ?? experiments[0]?.createdAt;
    if (!revision || !activity) return;
    const row = builderRow({ definitionId: id, revision, updatedAt: activity, name: record?.definition?.name || id,
      description: "Retained research for a deleted definition", symbols: experiments[0]?.universe ?? [] },
    allProjects?.filter(item => item.definitionIds.includes(id)) ?? [], file, experiments);
    return { ...latestActivity(row, receipts).row, lifecycle: "Retired", research: "Retained evidence" };
  });
  for (const row of retained) if (row) rows.push(row);
  const drafts = await limited(designs ?? [], signal, async draft => designerRow(draft, await attempt("Design detail", async () => {
    const doc = await getStrategyDesignerDraft(draft.documentId, options);
    verify(doc.documentId === draft.documentId && doc.revision === draft.revision);
    return doc;
  })));
  rows.push(...drafts);
  return { rows, issues: [...issues] };
}
