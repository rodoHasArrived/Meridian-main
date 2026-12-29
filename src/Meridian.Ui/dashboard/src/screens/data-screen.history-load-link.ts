import { useEffect } from "react";
import { useLocation, useNavigate } from "react-router-dom";

export interface HistoryLoadLink {
  symbols: string;
  provider: string | null;
  /** The query without this link's parameters, so consuming it keeps any other page state. */
  remainingSearch: string;
}

const SYMBOL = /^[A-Z0-9][A-Z0-9.\-/]{0,19}$/i;
const PROVIDER = /^[a-z0-9][a-z0-9._-]{0,63}$/i;
const MAX_SYMBOLS = 20;

/**
 * Reads a `?load=history&provider=&symbols=` link that asks the Backfills page to open its form
 * filled in. Values that are not symbols or a provider id are dropped, never passed through.
 */
export function readHistoryLoadLink(search: string): HistoryLoadLink | null {
  const params = new URLSearchParams(search);
  if (params.get("load") !== "history") return null;

  const symbols = (params.get("symbols") ?? "")
    .split(",")
    .map((symbol) => symbol.trim().toUpperCase())
    .filter((symbol) => SYMBOL.test(symbol))
    .slice(0, MAX_SYMBOLS);
  const provider = params.get("provider")?.trim() ?? "";
  for (const key of ["load", "symbols", "provider"]) params.delete(key);
  const remaining = params.toString();

  return {
    symbols: symbols.join(", "),
    provider: PROVIDER.test(provider) ? provider : null,
    remainingSearch: remaining ? `?${remaining}` : ""
  };
}

/**
 * Opens the backfill form filled in when setup links to it, and returns the view model unchanged.
 * Nothing is fetched or stored until the operator previews and submits the form. The parameters are
 * dropped so a reload does not reopen it.
 */
export function useHistoryLoadLink<T extends {
  workstream: string;
  openSymbolBackfill: (symbol: string, provider?: string | null) => void;
}>(vm: T, loaded: boolean): T {
  const { pathname, search } = useLocation();
  const navigate = useNavigate();
  const { openSymbolBackfill, workstream } = vm;
  const ready = loaded && workstream === "backfills";
  useEffect(() => {
    const link = ready ? readHistoryLoadLink(search) : null;
    if (!link) return;
    openSymbolBackfill(link.symbols, link.provider);
    navigate({ pathname, search: link.remainingSearch }, { replace: true });
  }, [navigate, openSymbolBackfill, pathname, ready, search]);
  return vm;
}
