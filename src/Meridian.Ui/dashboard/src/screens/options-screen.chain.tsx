import { useEffect, useRef, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { describeApiError, isApiError } from "@/lib/api-errors";
import {
  getOptionChain, getOptionExpirations, getOptionsSummary, getTrackedOptionUnderlyings, refreshOptionChain
} from "@/lib/api/options-chain.api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { OptionQuoteDto, OptionsChainResponse, OptionsDecimal, OptionsSummaryResponse } from "@/types/options-chain.types";
import { OptionObservationDetails, optionComponentTime } from "./options-screen.chain-observation";

/** Values are shown exactly as the provider snapshot reported them; missing values stay explicit. */
export function chainValue(value: OptionsDecimal | null | undefined): string {
  return value === null || value === undefined ? VALUE_STATE_LABELS.unavailable : String(value);
}

/** A generic 404 does not establish that provider acquisition completed successfully. */
function isCompletedEmptyChain(failure: unknown, symbol: string, expiration: string, strikeRange: number): boolean {
  if (!isApiError(failure) || failure.status !== 404 || !failure.responseBody) return false;
  try {
    const body: unknown = JSON.parse(failure.responseBody);
    if (body === null || typeof body !== "object" || !("type" in body)
      || body.type !== "https://meridian.io/errors/options-acquisition" || !("extensions" in body)) return false;
    const extensions = body.extensions;
    if (extensions === null || typeof extensions !== "object") return false;
    const receipt = extensions as Record<string, unknown>;
    return receipt.outcome === "Empty" && typeof receipt.underlyingSymbol === "string"
      && receipt.underlyingSymbol.toUpperCase() === symbol.toUpperCase()
      && receipt.expiration === expiration && receipt.strikeRange === strikeRange;
  } catch {
    return false;
  }
}

const chainColumns: DenseDataTableColumn<OptionQuoteDto>[] = [
  { id: "strike", label: "Strike", render: row => chainValue(row.strike), align: "right" },
  { id: "contract", label: "Contract", render: row => `${row.symbol}${row.isInTheMoney ? " · ITM" : ""}` },
  { id: "quote", label: "Bid / Ask", render: row => `${chainValue(row.bidPrice)} / ${chainValue(row.askPrice)}`, align: "right" },
  { id: "last", label: "Last", render: row => chainValue(row.lastPrice), align: "right" },
  { id: "iv", label: "Implied vol", render: row => chainValue(row.impliedVolatility), align: "right" },
  { id: "delta", label: "Delta", render: row => chainValue(row.delta), align: "right" },
  { id: "gamma", label: "Gamma", render: row => chainValue(row.gamma), align: "right" },
  { id: "theta", label: "Theta", render: row => chainValue(row.theta), align: "right" },
  { id: "vega", label: "Vega", render: row => chainValue(row.vega), align: "right" },
  { id: "oi", label: "OI / Volume", render: row => `${chainValue(row.openInterest)} / ${chainValue(row.volume)}`, align: "right" },
  { id: "source", label: "Source / evidence", render: row => <div className="grid gap-1"><span>{row.source}</span><OptionObservationDetails quote={row} /></div> }
];

type SummaryState = { status: "loading" } | { status: "ready"; summary: OptionsSummaryResponse; underlyings: string[] } | { status: "unavailable"; detail: string };

export interface OptionsChainPanelProps {
  symbol: string;
  expiration: string;
  /** Records the chain selection in the route so it survives navigation and reload. Never triggers a load. */
  onSelectionChange: (selection: { symbol: string; expiration: string }) => void;
  /** Hands the inspected underlying to the screening form. */
  onScreenUnderlying: (symbol: string, strikeRange: number) => void;
}

export function OptionsChainPanel({ symbol: initialSymbol, expiration: initialExpiration, onSelectionChange, onScreenUnderlying }: OptionsChainPanelProps) {
  const [summary, setSummary] = useState<SummaryState>({ status: "loading" });
  const [symbol, setSymbol] = useState(initialSymbol);
  const [expirations, setExpirations] = useState<string[] | null>(null);
  const [expiration, setExpiration] = useState(initialExpiration);
  const [strikeRange, setStrikeRange] = useState(10);
  const [chain, setChain] = useState<OptionsChainResponse | null>(null);
  const [chainOrigin, setChainOrigin] = useState<"cache-or-provider" | "provider-refresh" | null>(null);
  const [emptyChain, setEmptyChain] = useState<{ symbol: string; expiration: string; strikeRange: number } | null>(null);
  const [pending, setPending] = useState<"expirations" | "chain" | "refresh" | null>(null);
  const [error, setError] = useState<{ title: string; detail: string } | null>(null);
  const controller = useRef<AbortController | null>(null);

  useEffect(() => {
    const abort = new AbortController();
    Promise.all([getOptionsSummary({ signal: abort.signal }), getTrackedOptionUnderlyings({ signal: abort.signal })])
      .then(([loadedSummary, tracked]) => { if (!abort.signal.aborted) setSummary({ status: "ready", summary: loadedSummary, underlyings: tracked.underlyings }); })
      .catch(failure => { if (!abort.signal.aborted) setSummary({ status: "unavailable", detail: describeApiError(failure, "Options data service is not available on this host.").summary }); });
    return () => { abort.abort(); controller.current?.abort(); };
  }, []);

  function begin(kind: "expirations" | "chain" | "refresh") {
    controller.current?.abort();
    const abort = new AbortController(); controller.current = abort;
    setPending(kind); setError(null); setEmptyChain(null);
    return abort;
  }

  async function loadExpirations(event: FormEvent) {
    event.preventDefault();
    const requested = symbol.trim().toUpperCase();
    if (!requested) return;
    setSymbol(requested); setChain(null); setChainOrigin(null); setExpirations(null);
    const abort = begin("expirations");
    try {
      const response = await getOptionExpirations(requested, { signal: abort.signal });
      if (abort.signal.aborted) return;
      setExpirations(response.expirations);
      const keep = response.expirations.includes(expiration) ? expiration : response.expirations[0] ?? "";
      setExpiration(keep);
      onSelectionChange({ symbol: requested, expiration: keep });
    } catch (failure) {
      if (!abort.signal.aborted) setError({ title: "Expirations unavailable", detail: describeApiError(failure, "Option expirations could not be loaded.").summary });
    } finally { if (!abort.signal.aborted) setPending(null); }
  }

  async function loadChain(kind: "chain" | "refresh") {
    if (!symbol || !expiration) return;
    const abort = begin(kind);
    onSelectionChange({ symbol, expiration });
    try {
      const response = kind === "refresh"
        ? await refreshOptionChain(symbol, expiration, strikeRange, { signal: abort.signal })
        : await getOptionChain(symbol, expiration, strikeRange, { signal: abort.signal });
      if (abort.signal.aborted) return;
      if (response.underlyingSymbol.toUpperCase() !== symbol || response.expiration !== expiration) {
        throw new Error("Options chain response did not match the requested underlying and expiration.");
      }
      // A failed refresh keeps the previously loaded chain visible; only success replaces it.
      setChain(response); setChainOrigin(kind === "refresh" ? "provider-refresh" : "cache-or-provider");
    } catch (failure) {
      if (abort.signal.aborted) return;
      if (isCompletedEmptyChain(failure, symbol, expiration, strikeRange)) {
        setChain(null); setChainOrigin(null); setEmptyChain({ symbol, expiration, strikeRange });
        return;
      }
      const notFound = isApiError(failure) && failure.status === 404;
      setError({
        title: kind === "refresh" ? "Refresh failed" : "Chain unavailable",
        detail: notFound
          ? `No chain is available for ${symbol} expiring ${expiration}. No completed provider result was reported.`
          : describeApiError(failure, "The option chain could not be loaded.").summary
      });
    } finally { if (!abort.signal.aborted) setPending(null); }
  }

  const providerReady = summary.status === "ready" && summary.summary.providerAvailable;
  const disabled = pending !== null || summary.status === "unavailable";

  return <Card>
    <CardHeader>
      <CardTitle>Option chain explorer</CardTitle>
      <CardDescription>Inspect one expiration's calls and puts with greeks, open interest and quote source from the configured options provider. Read-only: nothing here places or stages an order.</CardDescription>
    </CardHeader>
    <CardContent className="grid gap-3">
      <ProviderStatus state={summary} />
      <form onSubmit={loadExpirations} className="grid gap-3 md:grid-cols-4" aria-label="Option chain selection">
        <label className="grid gap-1 text-xs">Chain underlying
          <Input required value={symbol} list="options-tracked-underlyings" onChange={event => { setSymbol(event.target.value); setExpirations(null); }} />
        </label>
        <datalist id="options-tracked-underlyings">{summary.status === "ready" ? summary.underlyings.map(item => <option key={item} value={item} />) : null}</datalist>
        <Button type="submit" variant="outline" className="w-fit self-end" disabled={disabled} aria-busy={pending === "expirations"}>{pending === "expirations" ? "Loading expirations…" : "Load expirations"}</Button>
      </form>
      {expirations && expirations.length === 0 ? <StatusBanner tone="info" title="No expirations reported" detail={`The provider completed the expiration listing for ${symbol} and returned no expirations. This describes the provider's returned population and does not prove the underlying has no listed options.`} /> : null}
      {expirations && expirations.length > 0 ? <div className="grid gap-3 md:grid-cols-4">
        <label className="grid gap-1 text-xs">Expiration
          <Select aria-label="Expiration" value={expiration} onChange={event => { setExpiration(event.target.value); setChain(null); setChainOrigin(null); setEmptyChain(null); onSelectionChange({ symbol, expiration: event.target.value }); }}>
            {expirations.map(item => <option key={item} value={item}>{item}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 text-xs">Strikes each side of ATM
          <Input type="number" min="0" max="100" step="1" value={strikeRange} onChange={event => setStrikeRange(Math.max(0, Math.trunc(Number(event.target.value) || 0)))} />
        </label>
        <Button className="w-fit self-end" disabled={disabled || !expiration} aria-busy={pending === "chain"} onClick={() => void loadChain("chain")}>{pending === "chain" ? "Loading chain…" : "Load chain"}</Button>
        <Button variant="outline" className="w-fit self-end" disabled={disabled || !expiration || !providerReady} aria-busy={pending === "refresh"} onClick={() => void loadChain("refresh")}
          title={providerReady ? "Request a new provider snapshot" : "No options provider is configured"}>{pending === "refresh" ? "Refreshing…" : "Refresh from provider"}</Button>
      </div> : null}
      <p role="status" className="text-xs">{pending ? "Waiting for the options service…" : chain ? `${chain.totalContracts} contracts loaded for ${chain.underlyingSymbol} ${chain.expiration}.` : emptyChain ? `Completed acquisition returned no contracts for ${emptyChain.symbol} ${emptyChain.expiration}.` : "Choose an underlying and load its expirations. No chain is loaded automatically."}</p>
      {emptyChain ? <StatusBanner tone="info" title="No contracts returned" detail={`The provider completed the requested chain acquisition for ${emptyChain.symbol} expiring ${emptyChain.expiration}, with ${emptyChain.strikeRange} strikes each side of ATM requested. This describes the provider's returned population.`} /> : null}
      {error ? <StatusBanner role="alert" tone="danger" title={error.title} detail={error.detail} /> : null}
      {chain ? <ChainResult chain={chain} origin={chainOrigin} onScreen={() => onScreenUnderlying(chain.underlyingSymbol, strikeRange)} /> : null}
    </CardContent>
  </Card>;
}

function ProviderStatus({ state }: { state: SummaryState }) {
  if (state.status === "loading") return <p className="text-xs">Checking options provider…</p>;
  if (state.status === "unavailable") return <StatusBanner tone="warning" title="Options data unavailable" detail={`${state.detail} Configure an options-capable data provider to enable chains.`} />;
  const { summary } = state;
  if (!summary.providerAvailable) return <StatusBanner tone="warning" title="No options provider configured" detail={`${summary.providerStatusMessage ?? "No options provider configured."} Cached chains can still be read; refresh is disabled.`} />;
  const counts = `${summary.trackedUnderlyings} underlyings, ${summary.trackedChains} chains, ${summary.trackedContracts} contracts tracked (${summary.contractsWithGreeks} with greeks).`;
  return summary.isFallbackProvider
    ? <StatusBanner tone="warning" title={`Fallback provider: ${summary.providerDisplayName ?? summary.providerId ?? "unknown"}`} detail={`${summary.providerStatusMessage ?? ""} Quotes from a fallback provider are not market observations. ${counts}`} />
    : <p className="text-xs">Provider: {summary.providerDisplayName ?? summary.providerId} ({summary.providerMode}). {counts}</p>;
}

function ChainResult({ chain, origin, onScreen }: { chain: OptionsChainResponse; origin: "cache-or-provider" | "provider-refresh" | null; onScreen: () => void }) {
  const sources = Array.from(new Set([...chain.calls, ...chain.puts].map(row => row.source)));
  return <section aria-label="Loaded option chain" className="grid gap-3">
    <dl className="grid gap-2 text-xs md:grid-cols-4">
      {Object.entries({
        "Underlying / price": `${chain.underlyingSymbol} / ${chainValue(chain.underlyingPrice)}`,
        "Expiration / DTE": `${chain.expiration} / ${chain.daysToExpiration}`,
        "At-the-money strike": chainValue(chain.atTheMoneyStrike),
        "Put/call ratio (volume / OI)": `${chainValue(chain.putCallVolumeRatio)} / ${chainValue(chain.putCallOpenInterestRatio)}`,
        ...(chain.observation ? { "Earliest quote observed": chain.timestamp }
          : { "Reported timestamp (source time unverified)": chain.timestamp }),
        "Collection received": chain.observation?.receiptTimestamp ?? VALUE_STATE_LABELS.unavailable,
        "Underlying observed": optionComponentTime(chain.observation?.underlying),
        "Feed": chain.observation?.provenance.feedLabel ?? "Not reported",
        "Entitlement": chain.observation?.provenance.entitlementLabel ?? "Not reported",
        "Requested strike range": chain.observation?.requestedStrikeRange === undefined
          ? VALUE_STATE_LABELS.unavailable : chain.observation.requestedStrikeRange === null ? "All available strikes" : String(chain.observation.requestedStrikeRange),
        "Retrieved by": origin === "provider-refresh" ? "Provider refresh" : "Chain cache, or provider when not cached",
        "Quote sources": sources.join(", ") || VALUE_STATE_LABELS.unavailable,
        "Instrument type": chain.instrumentType
      }).map(([label, value]) => <div key={label}><dt className="text-muted-foreground">{label}</dt><dd className="break-words font-mono">{value}</dd></div>)}
    </dl>
    <p className="text-xs text-muted-foreground">The chain contains independently timed observations. Collection receipt time does not establish current quotes, trades, underlying prices or open interest.</p>
    <Button variant="outline" className="w-fit" onClick={onScreen}>Screen {chain.underlyingSymbol} contracts</Button>
    <DenseDataTable rows={chain.calls} columns={chainColumns} getRowId={row => row.symbol} ariaLabel={`${chain.underlyingSymbol} ${chain.expiration} calls`} caption="Calls" emptyText="The snapshot contained no calls in this strike range." />
    <DenseDataTable rows={chain.puts} columns={chainColumns} getRowId={row => row.symbol} ariaLabel={`${chain.underlyingSymbol} ${chain.expiration} puts`} caption="Puts" emptyText="The snapshot contained no puts in this strike range." />
  </section>;
}
