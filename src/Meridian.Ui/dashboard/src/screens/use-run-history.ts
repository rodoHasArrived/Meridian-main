import { useEffect, useMemo, useState } from "react";
import { getRunHistory } from "@/lib/api";
import type { StrategyRunRecord, StrategyRunSummary, StrategyWorkspaceResponse } from "@/types";

function runRow(row: StrategyRunSummary): StrategyRunRecord {
  return {
    id: row.runId, strategyName: row.strategyName, engine: row.engine,
    mode: row.mode.toLowerCase() as StrategyRunRecord["mode"], status: row.status,
    dataset: row.datasetReference ?? row.feedReference ?? "Unavailable",
    window: [row.startedAt, row.completedAt].filter(Boolean).join(" – "),
    pnl: row.netPnl == null ? "Unavailable" : row.netPnl.toLocaleString("en-US", { maximumFractionDigits: 8 }),
    sharpe: row.sharpeRatio == null ? "Unavailable" : row.sharpeRatio.toFixed(2), lastUpdated: row.lastUpdatedAt,
    notes: row.portfolioId ?? "", netPnl: row.netPnl, totalReturn: row.totalReturn, finalEquity: row.finalEquity
  };
}

export function useRunHistory(recent: StrategyWorkspaceResponse | null) {
  const [rows, setRows] = useState<StrategyRunSummary[]>();
  const [failed, setFailed] = useState(false);
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    let current = true;
    setFailed(false);
    getRunHistory({ limit: 500 }).then(history => {
      if (!Array.isArray(history)) throw new Error();
      if (current) setRows(history);
    }).catch(() => { if (current) { setRows(undefined); setFailed(true); } });
    return () => { current = false; };
  }, [revision, recent]);
  const data = useMemo(() => {
    if (!rows) return recent;
    const cards = new Map(recent?.runs.map(run => [run.id, run]));
    return { ...recent, metrics: recent?.metrics ?? [], runs: rows.map(row => {
      const card = cards.get(row.runId);
      return { ...runRow(row), biasDisclosure: card?.biasDisclosure };
    }) };
  }, [rows, recent]);
  return { data, failed, retry: () => setRevision(revision + 1) };
}
