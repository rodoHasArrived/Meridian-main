import { Link, useLocation } from "react-router-dom";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { workspaceSearch } from "./navigation";

export function StrategyReturn() {
  const { search, pathname } = useLocation();
  const params = new URLSearchParams(search);
  if (params.get("returnStrategy") !== "1" || !params.has("strategyId") || pathname === routes.strategyLibrary) return null;
  return <nav aria-label="Strategy investigation" className="mb-2 flex flex-wrap gap-3 text-sm">
    <Link className="font-semibold text-primary underline" to={routes.strategyLibrary + "?" + workspaceSearch(params)}>
      Return to strategy · {params.get("strategyId")}
    </Link>
    <span>Origin revision · {params.get("revision")?.slice(0, 12) ?? "Unknown"}</span>
  </nav>;
}
