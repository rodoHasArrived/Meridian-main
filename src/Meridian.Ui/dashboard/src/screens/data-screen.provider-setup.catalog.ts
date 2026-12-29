import type { ProviderKindMeta } from "@/types";
import type { ProviderSetupFormState } from "./data-screen.provider-setup.types";

/**
 * Only kinds the host can finish setting up. A setup handler alone is not enough: a data provider
 * also needs a data-source kind (`ProviderSetupHandlers.cs`), or the submit is refused.
 */
export const PROVIDER_KIND_CATALOG: ProviderKindMeta[] = [
  {
    kind: "polygon",
    label: "Polygon.io",
    description: "Real-time and historical US equities, options, forex, and crypto.",
    needsApiKey: true,
    needsApiSecret: false,
    needsEndpoint: false,
    defaultCapabilities: ["streaming", "backfill", "reference"]
  },
  {
    kind: "alpaca",
    label: "Alpaca",
    description: "Commission-free US equities broker with market data and paper trading.",
    needsApiKey: true,
    needsApiSecret: true,
    needsEndpoint: false,
    defaultCapabilities: ["streaming", "backfill", "brokerage"]
  },
  {
    kind: "plaid",
    label: "Plaid",
    description: "Bank, balance, transaction, identity, and investment account evidence for treasury and reconciliation workflows.",
    needsApiKey: true,
    needsApiSecret: true,
    needsEndpoint: false,
    defaultCapabilities: ["banking", "identity", "investments"],
    apiKeyLabel: "Client ID",
    apiKeyAriaLabel: "Plaid client ID",
    apiSecretLabel: "Secret",
    apiSecretAriaLabel: "Plaid secret"
  },
  {
    kind: "yahoo",
    label: "Yahoo Finance",
    description: "Free end-of-day historical prices. No API key required.",
    needsApiKey: false,
    needsApiSecret: false,
    needsEndpoint: false,
    defaultCapabilities: ["backfill"]
  },
  {
    kind: "synthetic",
    label: "Synthetic sample data",
    description: "Generated sample prices for trying Meridian. These are not market data.",
    needsApiKey: false,
    needsApiSecret: false,
    needsEndpoint: false,
    defaultCapabilities: ["streaming", "backfill"]
  }
];

/** Where to set up sources this form cannot configure. */
export const PROVIDER_SETUP_ELSEWHERE: ReadonlyArray<{ id: string; label: string; detail: string }> = [
  {
    id: "interactive-brokers",
    label: "Interactive Brokers",
    detail: "Uses the host's IB settings and a running TWS or IB Gateway. Follow docs/operators/provider-onboarding-interactive-brokers.md."
  },
  {
    id: "other-vendor",
    label: "Another vendor",
    detail: "Open Declarative source resolution on this page to define and test a daily-bar connector. See docs/development/declarative-connectors.md."
  }
];

export const ALL_CAPABILITIES: Array<{ id: string; label: string; description: string }> = [
  { id: "streaming", label: "Live streaming", description: "Real-time price ticks and quote updates" },
  { id: "backfill", label: "Historical backfill", description: "OHLCV bars and tick history" },
  { id: "reference", label: "Reference data", description: "Security master, identifiers, corporate actions" },
  { id: "brokerage", label: "Brokerage / order routing", description: "Order submission and fill feed" },
  { id: "banking", label: "Bank account evidence", description: "Balances, transactions, and bank-link evidence" },
  { id: "identity", label: "Identity verification", description: "Account-owner identity and verification evidence" },
  { id: "investments", label: "Investment holdings", description: "Review holdings for one account. Confirm each read to retain the latest snapshot." },
  { id: "transfers", label: "Sandbox transfers", description: "Sandbox transfer authorization and payment evidence" }
];

export const defaultProviderSetupForm: ProviderSetupFormState = {
  kind: "yahoo",
  displayName: "Yahoo Finance",
  environment: "paper",
  liveAcknowledged: false,
  apiKey: "",
  apiSecret: "",
  endpoint: "",
  capabilities: ["backfill"]
};

export function resolveProviderKindMeta(kind: ProviderSetupFormState["kind"]): ProviderKindMeta | undefined {
  return PROVIDER_KIND_CATALOG.find((provider) => provider.kind === kind);
}

export function formatProviderCapabilityLabel(capabilityId: string): string {
  return ALL_CAPABILITIES.find((capability) => capability.id === capabilityId)?.label ?? capabilityId;
}

export function resolveProviderSetupNextStep(capabilities: string[]): string {
  if (capabilities.includes("banking") || capabilities.includes("identity") || capabilities.includes("investments")) {
    return "Link account evidence";
  }

  if (capabilities.includes("transfers")) {
    return "Review sandbox transfers";
  }

  if (capabilities.includes("backfill")) {
    return "Preview a historical backfill";
  }

  if (capabilities.includes("streaming")) {
    return "Validate live quotes";
  }

  if (capabilities.includes("brokerage")) {
    return "Check Trading readiness";
  }

  if (capabilities.includes("reference")) {
    return "Review Security Master";
  }

  return "Select a capability";
}
