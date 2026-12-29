import { getRunAttribution, getRunCashFlows, getRunEquityCurve, getRunFills } from "@/lib/api";
import type { PortfolioRunDrillInData } from "./portfolio-screen.view-model";

/** A successful HTTP response can still describe a different run. Check each source
 * before any of its amounts can reach a card, chart, comparison or evidence row. */
export async function readPortfolioRunEvidence(runId: string, signal: AbortSignal): Promise<PortfolioRunDrillInData> {
  const [attribution, equity, cash, fills] = await Promise.allSettled([
    getRunAttribution(runId, signal),
    getRunEquityCurve(runId, signal),
    getRunCashFlows(runId, signal),
    getRunFills(runId, undefined, signal)
  ]);

  const failures: string[] = [];
  const mismatches: string[] = [];
  function matching<T extends { runId: string }>(
    label: string,
    result: PromiseSettledResult<T>
  ): T | null {
    if (result.status === "rejected") {
      failures.push(label);
      return null;
    }
    if (result.value?.runId !== runId) {
      mismatches.push(label);
      return null;
    }
    return result.value;
  }

  const evidence = {
    attribution: matching("attribution", attribution),
    drawdownProfile: matching("equity curve", equity),
    cashFlow: matching("cash flow", cash),
    trades: matching("fills", fills)
  };
  const issues = [];
  if (failures.length) issues.push(`${sourceNames(failures)} could not be loaded.`);
  if (mismatches.length) issues.push(`${sourceNames(mismatches)} did not match the selected run.`);
  return { runId, ...evidence, isLoading: false, error: issues.join(" ") || null };
}

function sourceNames(sources: string[]) {
  const names = new Intl.ListFormat("en-GB").format(sources);
  return names[0].toUpperCase() + names.slice(1);
}
