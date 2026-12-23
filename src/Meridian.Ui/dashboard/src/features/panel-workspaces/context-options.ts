// Records a user may choose as context. Each list is what the host lets this user read; a list that
// cannot be read says so instead of offering a free-text identity.
import type { ApiRequestOptions } from "@/lib/api";
import { getRetainedRuns } from "@/lib/api/panel-workspace.api";
import { getResearchWorkingSets } from "@/lib/api/research-working-sets.api";
import { searchSecurities } from "@/lib/api/security-master.api";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { collectScopeStructureOptions, loadScopeStructure } from "@/lib/operating-scope/structure-options";
import type { ContextDimension, ContextValues } from "./model";

export interface ContextOption {
  key: string;
  label: string;
  value: ContextValues[ContextDimension];
}

/** Dimensions chosen from a list of records rather than typed as dates. */
export type RecordDimension = Exclude<ContextDimension, "asOf" | "dateRange">;

export async function loadContextOptions(dimension: RecordDimension, query: string, options: ApiRequestOptions): Promise<ContextOption[]> {
  const read: ApiRequestOptions = { ...options, allowDevelopmentFallback: false };
  switch (dimension) {
    case "instrument": {
      if (query.trim().length < 2) return [];
      const results = await searchSecurities(query.trim(), 25, true, read);
      return results.map((entry) => {
        const { primaryIdentifierKind: kind, primaryIdentifierValue: identifier } = entry.classification;
        const id = entry.securityId.toLowerCase();
        return option(id, identifier ? `${entry.displayName} (${identifier})` : entry.displayName, {
          id, label: entry.displayName, ...(kind?.toLowerCase() === "ticker" && identifier ? { symbol: identifier } : {})
        });
      });
    }
    case "account": {
      const structure = collectScopeStructureOptions(await loadScopeStructure(read));
      return structure.accounts.map((account) => option(account.id.toLowerCase(), account.label, { id: account.id.toLowerCase(), label: account.label }));
    }
    case "portfolio": {
      const books = await getLedgerBooks(read);
      const names = new Map<string, string>();
      for (const book of books) {
        if (book.fundProfileId && !names.has(book.fundProfileId)) names.set(book.fundProfileId, `${book.fundProfileId} (${book.displayName})`);
      }
      return [...names].map(([id, label]) => option(id, label, { id, label: id }));
    }
    case "strategy": {
      const runs = await getRetainedRuns(100, read);
      return runs.map((run) => {
        const label = `${run.strategyName}, started ${run.startedAt.slice(0, 10)}`;
        return option(run.runId, label, { id: run.strategyId, label, runId: run.runId });
      });
    }
    case "dataset": {
      const listing = await getResearchWorkingSets(read);
      return listing.workingSets.map((set) => option(set.workingSetId, set.name, { id: set.workingSetId, label: set.name, identity: set.datasetIdentity }));
    }
  }
}

function option(key: string, label: string, value: ContextValues[ContextDimension]): ContextOption {
  return { key, label, value };
}
