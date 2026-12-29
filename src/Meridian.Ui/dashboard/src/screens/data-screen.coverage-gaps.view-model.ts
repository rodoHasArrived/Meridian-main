import { useCallback, useEffect, useRef, useState } from "react";
import { getSecurityMasterCoverageDraft, getSecurityMasterQualityReport } from "@/lib/api";
import { describeApiError } from "@/lib/api-errors";
import type { SecurityMasterDraftProposal, SecurityMasterQualityReport } from "@/types";
import { fromISO } from "@/lib/local-date";
import { formatTimestamp } from "@/lib/format";

export type CoverageReportFetcher = typeof getSecurityMasterQualityReport;
export type CoverageDraftFetcher = typeof getSecurityMasterCoverageDraft;

export interface CoverageGapRowModel {
  symbol: string;
  /** The surfaces that reported the symbol active, parsed from the RC001 message. */
  sourcesLabel: string;
  message: string;
}

export interface CoverageGapsModel {
  runAtLabel: string;
  rows: CoverageGapRowModel[];
  summary: string;
}

const COVERAGE_RULE_ID = "RC001";
const SYMBOL_FIELD_PREFIX = "symbol.";

function parseSources(message: string): string {
  const start = message.indexOf("active in ");
  const end = message.indexOf(" but has", start);
  return start >= 0 && end > start ? message.slice(start + "active in ".length, end) : "unknown source";
}

/**
 * Pure projection of the security-master quality report onto the coverage-gap queue: RC001
 * violations only, one row per unmastered symbol with the surfaces that flagged it.
 */
export function buildCoverageGapsModel(report: SecurityMasterQualityReport): CoverageGapsModel {
  // A retained snapshot can prove which gaps it listed, never the current state of monitoring.
  const runAt = report?.runAt;
  if (typeof runAt !== "string" || !fromISO(runAt.slice(0, 10))
    || !/^.{10}T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d{1,7})?(?:Z|[+-](?:(?:0\d|1[0-3]):[0-5]\d|14:00))$/.test(runAt)
    || !Number.isFinite(Date.parse(runAt)) || !Number.isSafeInteger(report.securitiesScanned) || report.securitiesScanned < 0
    || !Array.isArray(report.violations) || report.violationCount !== report.violations.length
    || report.violations.some((row) => typeof row?.ruleId !== "string" || !row.ruleId.trim() || row.ruleId !== row.ruleId.trim()
      || (row.ruleId.toUpperCase() === COVERAGE_RULE_ID && row.ruleId !== COVERAGE_RULE_ID))) {
    throw new Error("The coverage report is incomplete. Reload the report.");
  }

  const symbols = new Set<string>();
  const rows = report.violations
    .filter((violation) => violation.ruleId === COVERAGE_RULE_ID)
    .map(({ fieldPath, message }) => {
      const symbol = fieldPath?.startsWith(SYMBOL_FIELD_PREFIX) ? fieldPath.slice(SYMBOL_FIELD_PREFIX.length) : "";
      if (!symbol || symbol.trim() !== symbol || symbols.has(symbol.toUpperCase()) || typeof message !== "string" || !message.trim()) {
        throw new Error("A coverage gap has no unique symbol or description. Reload the report.");
      }
      symbols.add(symbol.toUpperCase());
      return { symbol, sourcesLabel: parseSources(message), message };
    })
    .sort((a, b) => a.symbol.localeCompare(b.symbol));

  return {
    runAtLabel: formatTimestamp(new Date(report.runAt)),
    rows,
    summary:
      rows.length === 0
        ? "No active symbol gaps were listed in this report."
        : `${rows.length} active symbol${rows.length === 1 ? "" : "s"} without a security-master record in this report.`
  };
}

export interface CoverageGapsViewModel {
  loading: boolean;
  error: string | null;
  model: CoverageGapsModel | null;
  refresh: () => Promise<void>;
  /** Drafts keyed by symbol once requested via requestDraft. */
  drafts: Record<string, SecurityMasterDraftProposal>;
  draftErrors: Record<string, string>;
  draftingSymbol: string | null;
  requestDraft: (symbol: string) => Promise<void>;
}

/**
 * View-model for the coverage-gaps panel: RC001 rows from the latest security-master quality
 * report, plus the machine-proposed draft flow behind each row's "Master this" action.
 */
export function useCoverageGapsPanel(
  fetchReport: CoverageReportFetcher = getSecurityMasterQualityReport,
  fetchDraft: CoverageDraftFetcher = getSecurityMasterCoverageDraft
): CoverageGapsViewModel {
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [model, setModel] = useState<CoverageGapsModel | null>(null);
  const [drafts, setDrafts] = useState<Record<string, SecurityMasterDraftProposal>>({});
  const [draftErrors, setDraftErrors] = useState<Record<string, string>>({});
  const [draftingSymbol, setDraftingSymbol] = useState<string | null>(null);

  const reportRequest = useRef(0);
  const refresh = useCallback(async () => {
    const request = ++reportRequest.current;
    setLoading(true);
    setError(null);
    try {
      const report = await fetchReport();
      if (request === reportRequest.current) setModel(buildCoverageGapsModel(report));
    } catch (fetchError) {
      if (request !== reportRequest.current) return;
      setError(describeApiError(fetchError, "Security-master coverage report is unavailable.").summary);
      setModel(null);
    } finally {
      if (request === reportRequest.current) setLoading(false);
    }
  }, [fetchReport]);

  const requestDraft = useCallback(
    async (symbol: string) => {
      setDraftingSymbol(symbol);
      setDraftErrors((current) => ({ ...current, [symbol]: "" }));
      try {
        const draft = await fetchDraft(symbol);
        setDrafts((current) => ({ ...current, [symbol]: draft }));
      } catch (fetchError) {
        setDraftErrors((current) => ({
          ...current,
          [symbol]: describeApiError(fetchError, "Draft could not be built.").summary
        }));
      } finally {
        setDraftingSymbol(null);
      }
    },
    [fetchDraft]
  );

  useEffect(() => {
    void refresh();
    return () => { reportRequest.current += 1; };
  }, [refresh]);

  return { loading, error, model, refresh, drafts, draftErrors, draftingSymbol, requestDraft };
}
