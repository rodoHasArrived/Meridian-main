import { VALUE_STATE_LABELS } from "@/lib/format";
import type { OptionObservationComponent, OptionQuoteDto } from "@/types/options-chain.types";

const missing = VALUE_STATE_LABELS.unavailable;

/** Exact source text/nanoseconds are evidence; the browser never converts them through a number. */
export function optionComponentTime(component: OptionObservationComponent | null | undefined): string {
  return component?.sourceTimestampText ?? component?.sourceTimestamp ?? missing;
}

function componentLabel(component: OptionObservationComponent | null | undefined): string {
  return [component?.feed, component?.timeframe].filter(Boolean).join(" · ") || "Not reported";
}

function ageAtReceipt(component: OptionObservationComponent | null | undefined, receipt: string): string {
  if (!component?.sourceTimestamp) return missing;
  const elapsed = Date.parse(component.receiptTimestamp ?? receipt) - Date.parse(component.sourceTimestamp);
  return Number.isFinite(elapsed) && elapsed >= 0 ? `${Math.floor(elapsed / 1000)} seconds` : missing;
}

export function OptionObservationDetails({ quote }: { quote: OptionQuoteDto }) {
  const evidence = quote.observation;
  if (!evidence) return <span className="text-muted-foreground">Observation evidence not retained</span>;
  const posture = evidence.isIndicative ? "Indicative" : evidence.isDelayed ? "Delayed" : "Source observations";
  return <details className="max-w-md text-xs">
    <summary className="cursor-pointer" aria-label={`Observation evidence for ${quote.symbol}`}>{posture} · Evidence</summary>
    <dl className="mt-2 grid gap-2">
      {Object.entries({
        "Feed": evidence.provenance.feedLabel,
        "Entitlement": evidence.provenance.entitlementLabel,
        "Quote observed": optionComponentTime(evidence.quote),
        "Quote received": evidence.quote.receiptTimestamp ?? evidence.receiptTimestamp,
        "Quote age at receipt (whole seconds)": ageAtReceipt(evidence.quote, evidence.receiptTimestamp),
        "Quote feed": componentLabel(evidence.quote),
        "Quote timestamp (nanoseconds)": evidence.quote.timestampNanoseconds ?? missing,
        "Trade observed": optionComponentTime(evidence.trade),
        "Trade age at receipt (whole seconds)": ageAtReceipt(evidence.trade, evidence.receiptTimestamp),
        "Trade feed": componentLabel(evidence.trade),
        "Underlying observed": optionComponentTime(evidence.underlying),
        "Underlying received": evidence.underlying.receiptTimestamp ?? missing,
        "Underlying age at receipt (whole seconds)": ageAtReceipt(evidence.underlying, evidence.receiptTimestamp),
        "Underlying feed": componentLabel(evidence.underlying),
        "Open interest as of": evidence.openInterestSourceDate ?? missing,
        "Market data received": evidence.receiptTimestamp,
        "Contract metadata received": evidence.contractReceiptTimestamp ?? missing,
        "Native contract ID": evidence.contractNativeId ?? missing,
        "Native underlying ID": evidence.underlyingNativeId ?? missing,
        "Deliverables": evidence.deliverables?.map(item => `${item.amount} ${item.symbol} (${item.type}; ${item.allocationPercentage}% allocation; ${item.settlementType} / ${item.settlementMethod}; delayed settlement: ${String(item.delayedSettlement)})`).join("; ") || missing,
        "Exercise style": quote.style,
        "Price multiplier": quote.multiplier === null || quote.multiplier === undefined ? missing : String(quote.multiplier),
        "Currency": quote.currency ?? missing,
        "Instrument type": quote.instrumentType ?? missing
      }).map(([label, value]) => <div key={label}><dt className="text-muted-foreground">{label}</dt><dd className="break-words font-mono">{value}</dd></div>)}
    </dl>
  </details>;
}
