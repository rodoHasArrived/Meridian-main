import { Link, useLocation } from "react-router-dom";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";

/** Return only to Close. No path or arbitrary redirect URL comes from query parameters. */
export function CloseReturnLink() {
  const { pathname, search } = useLocation();
  const source = new URLSearchParams(search);
  if (source.get("closeReturn") !== "1" || pathname === routes.accountingClose) return null;
  const query = new URLSearchParams({ recordScope: "1" });
  for (const key of ["fundProfileId", "ledgerBookId", "fundAccountId", "entityId", "periodId", "workflowId", "asOfDate", "workflowVersion"]) {
    const values = source.getAll(key);
    if (key === "periodId" && pathname === routes.accountingJournalEntryDetail) values.push(...source.getAll("closePeriodId"));
    if (values.length !== 1 || !values[0]?.trim()) return null;
    query.set(key, values[0]);
  }
  // Legacy workflows retain a period label. Remediation works with the canonical ledger ID.
  const workflowPeriod = source.getAll("workflowPeriodId");
  if (workflowPeriod.length > 1 || (workflowPeriod.length && !workflowPeriod[0]?.trim())) return null;
  if (workflowPeriod.length) query.set("periodId", workflowPeriod[0]);
  return <Link to={routes.accountingClose + "?" + query} className="text-sm underline">Return to period close and refresh evidence</Link>;
}
