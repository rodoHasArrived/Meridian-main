import { useEffect, useState } from "react";
import { StatusBanner } from "@/components/ui/status-banner";
import { getPortfolioSymbolExposure } from "@/lib/api";
import { describeApiError, isApiError } from "@/lib/api-errors";
import type { NetSymbolPosition } from "@/types";
import { buildHeldExposureView, parseTicketQuantity } from "./trading-screen.held-exposure.view-model";

type LoadExposure = (symbol: string) => Promise<NetSymbolPosition>;

const DEBOUNCE_MS = 350;

/**
 * Shows, before submit, how much of the ticket's symbol the operator's visible accounts already hold
 * (GET /api/portfolio/symbols/{symbol}/exposure) and how this order would move the visible net. Reading
 * it changes nothing and never gates submission; pre-trade risk stays authoritative on the server.
 */
export function HeldExposurePanel({ symbol, side, quantity, loadExposure = getPortfolioSymbolExposure }: {
  symbol: string;
  side: string;
  quantity: string;
  loadExposure?: LoadExposure;
}) {
  const trimmed = symbol.trim();
  const [state, setState] = useState<
    { kind: "idle" } | { kind: "loading" } | { kind: "loaded"; exposure: NetSymbolPosition } | { kind: "refused" } | { kind: "failed"; detail: string }
  >({ kind: "idle" });

  useEffect(() => {
    if (!trimmed) {
      setState({ kind: "idle" });
      return;
    }
    let cancelled = false;
    setState({ kind: "loading" });
    const timer = setTimeout(() => {
      loadExposure(trimmed)
        .then((exposure) => {
          if (cancelled) return;
          // A response for a symbol the operator has since retyped is never shown against this ticket.
          if (exposure?.symbol?.toUpperCase() !== trimmed.toUpperCase()) throw new Error("The holding read returned another symbol.");
          setState({ kind: "loaded", exposure });
        })
        .catch((failure: unknown) => {
          if (cancelled) return;
          if (isApiError(failure) && (failure.status === 401 || failure.status === 403)) setState({ kind: "refused" });
          else setState({ kind: "failed", detail: describeApiError(failure, "Existing holdings could not be read.").summary });
        });
    }, DEBOUNCE_MS);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [trimmed, loadExposure]);

  if (state.kind === "idle") return null;
  return <section aria-label="Existing holdings of this symbol" className="space-y-2">
    {state.kind === "loading" ? <p role="status" className="text-xs text-muted-foreground">Checking existing holdings of {trimmed}…</p> : null}
    {state.kind === "refused"
      ? <p role="status" className="text-xs text-muted-foreground">Existing holdings are not shown: your session cannot read portfolio positions. Pre-trade risk still applies on submit.</p>
      : null}
    {state.kind === "failed"
      ? <StatusBanner tone="warning" title="Existing holdings unavailable" detail={`${state.detail} This is not evidence that nothing is held.`} />
      : null}
    {state.kind === "loaded" ? <HeldExposureSummary exposure={state.exposure} side={side} quantity={quantity} /> : null}
  </section>;
}

function HeldExposureSummary({ exposure, side, quantity }: { exposure: NetSymbolPosition; side: string; quantity: string }) {
  const view = buildHeldExposureView(exposure, side, parseTicketQuantity(quantity));
  return <StatusBanner tone={view.tone} title={view.title} detail={<>
    <dl className="mt-1 grid gap-2 text-sm sm:grid-cols-3">
      {view.rows.map((row) => <div key={row.label}>
        <dt className="text-xs text-muted-foreground">{row.label}</dt>
        <dd className="font-mono text-foreground">{row.value}</dd>
      </div>)}
    </dl>
    {view.effectText ? <p className="mt-2 text-sm text-foreground">{view.effectText}</p> : null}
    <p className="mt-1 text-xs text-muted-foreground">{view.scopeText}</p>
  </>} />;
}
