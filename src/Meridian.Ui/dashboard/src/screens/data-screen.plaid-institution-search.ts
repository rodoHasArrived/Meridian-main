import type { ApiErrorDisplay } from "@/lib/api-errors";
import type {
  PlaidInstitution,
  PlaidLinkTokenResponse,
  PlaidPublicTokenExchangeResult,
} from "@/types";
import type {
  ProviderSetupFormState,
  ProviderSetupInstitutionSearchPhase,
  ProviderSetupInstitutionSearchState,
  ProviderSetupPlaidLinkTokenPhase,
} from "./data-screen.view-model";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { plaidEnvironment, plaidExchangeSnapshot, plaidTimestamp } from "./data-screen.plaid-snapshot";

/** The host chooses credentials independently of the local provider draft. */
export function plaidLinkAccess(form: ProviderSetupFormState, savedEnvironment?: string) {
  if (savedEnvironment !== undefined) {
    const expected = plaidEnvironment(savedEnvironment);
    if (expected === "Sandbox") return { expected, blocked: null };
    if (expected !== "Production") return { expected: null, blocked: "Check the saved Plaid connection environment." };
    return form.liveAcknowledged
      ? { expected, blocked: null }
      : { expected: null, blocked: "Acknowledge live Plaid access for this connection." };
  }
  if (form.kind === "plaid" && form.environment === "sandbox") {
    return { expected: "Sandbox", blocked: null };
  }
  if (form.kind === "plaid" && form.environment === "live") {
    return form.liveAcknowledged
      ? { expected: "Production", blocked: null }
      : { expected: null, blocked: "Acknowledge live provider access before opening Plaid Link." };
  }
  return { expected: null, blocked: "Choose Sandbox or Live to open Plaid Link." };
}

export function buildPlaidInstitutionSearchState({
  form,
  connectionEnvironment,
  investmentOnly = false,
  query,
  phase,
  results,
  selectedInstitutionId,
  error,
  linkTokenPhase = "idle",
  linkTokenResult = null,
  exchangeResult = null,
  linkTokenError = null
}: {
  form: ProviderSetupFormState;
  connectionEnvironment?: string;
  investmentOnly?: boolean;
  query: string;
  phase: ProviderSetupInstitutionSearchPhase;
  results: PlaidInstitution[];
  selectedInstitutionId: string | null;
  error: ApiErrorDisplay | null;
  linkTokenPhase?: ProviderSetupPlaidLinkTokenPhase;
  linkTokenResult?: PlaidLinkTokenResponse | null;
  exchangeResult?: PlaidPublicTokenExchangeResult | null;
  linkTokenError?: ApiErrorDisplay | null;
}): ProviderSetupInstitutionSearchState | null {
  if (form.kind !== "plaid") {
    return null;
  }

  const connectionKind = investmentOnly ? "investment" : "bank";
  const openLabel = `Open secure ${connectionKind} connection`;
  const trimmedQuery = query.trim();
  const linking = linkTokenPhase === "creating" || linkTokenPhase === "opening" || linkTokenPhase === "exchanging";
  const disabledReason = linking ? "Finish or exit Plaid Link before changing the institution." : null;
  const searchDisabledReason = disabledReason ?? (trimmedQuery.length < 2
    ? "Type at least two characters to search for a financial institution."
    : null);
  const selectedInstitution = results.find((institution) => institution.institutionId === selectedInstitutionId);
  const linkTokenDisabledReason = selectedInstitution
    ? plaidLinkAccess(form, connectionEnvironment).blocked
    : "Select a supported financial institution before opening Plaid Link.";
  const linkInstitutionName = exchangeResult?.item.institutionName ?? linkTokenResult?.institutionName ?? selectedInstitution?.name ?? "the selected institution";
  const statusName = exchangeResult?.item.statusName ?? String(exchangeResult?.item.status);
  const pendingMapping = statusName === "PendingMapping" || statusName === "4";
  const linkedEvidence = exchangeResult ? plaidExchangeSnapshot(exchangeResult) : null;
  const environment = exchangeResult?.item?.environment ?? (linkTokenResult ? linkTokenResult.environment : connectionEnvironment ?? form.environment);
  const sandbox = linkTokenPhase !== "error" && plaidEnvironment(environment) === "Sandbox";
  const linked = linkedEvidence?.item.status === "Linked";
  const linkTokenStatusLabel = linkTokenPhase === "creating"
    ? "Preparing Plaid Link."
    : linkTokenPhase === "opening"
      ? `Plaid Link is open for ${linkInstitutionName}. Sign in with your institution in that window.`
      : linkTokenPhase === "exchanging"
        ? "Plaid Link returned a public token. Meridian is exchanging it on the server."
        : linkTokenPhase === "linked"
          ? pendingMapping
            ? `${linkInstitutionName} is waiting for account mapping. Sync and transfers are blocked.`
            : linked
              ? `${linkInstitutionName} account evidence was linked and stored by Meridian.`
              : "Link status could not be confirmed. Review saved Plaid connections before trying again."
          : linkTokenPhase === "ready"
            ? `Plaid Link is ready for ${linkInstitutionName}.`
            : linkTokenPhase === "error"
              ? linkTokenError?.summary ?? "Plaid Link could not be prepared."
              : selectedInstitution
                ? `Open Plaid Link for ${selectedInstitution.name} to review consent in the secure connection window.`
                : "Select a supported institution to prepare Plaid Link.";
  const statusLabel = phase === "searching"
    ? "Searching supported financial institutions."
    : phase === "error"
      ? error?.summary ?? "Institution search failed."
      : phase === "success"
        ? results.length === 0
          ? `No supported institutions matched "${trimmedQuery}".`
          : `${results.length} supported institution${results.length === 1 ? "" : "s"} found for "${trimmedQuery}".`
        : "Find a supported institution before opening Plaid Link.";

  return {
    connectionKind,
    id: "provider-setup-plaid-institution",
    label: "Financial institution",
    ariaLabel: "Search supported financial institutions",
    placeholder: investmentOnly ? "Search for your institution" : "Search for your bank",
    description: "The listed products describe institution support. Review requested access and give consent in Plaid Link.",
    value: query,
    disabled: Boolean(disabledReason),
    disabledReason,
    phase,
    statusLabel,
    searchAction: {
      label: phase === "searching" ? "Searching..." : "Search",
      ariaLabel: searchDisabledReason
        ? `Search supported financial institutions unavailable: ${searchDisabledReason}`
        : `Search supported financial institutions for ${trimmedQuery}`,
      disabled: phase === "searching" || searchDisabledReason !== null,
      disabledReason: phase === "searching" ? "Institution search is already running." : searchDisabledReason,
      busy: phase === "searching"
    },
    results: linking ? [] : results.map((institution) => ({
      institutionId: institution.institutionId,
      name: institution.name,
      detail: [
        institution.institutionId,
        institution.countryCodes.join(", "),
        institution.products.length > 0 ? institution.products.join(", ") : null
      ].filter(Boolean).join(" | "),
      selected: institution.institutionId === selectedInstitutionId
    })),
    selectedInstitutionLabel: linking ? null : selectedInstitution?.name ?? null,
    linkTokenPhase,
    linkTokenStatusLabel,
    linkTokenAction: {
      label: linkTokenPhase === "creating"
        ? "Preparing..."
        : linkTokenPhase === "opening"
          ? "Plaid Link open"
          : linkTokenPhase === "exchanging"
            ? "Linking..."
            : linkTokenPhase === "linked"
              ? pendingMapping ? "Awaiting mapping" : linked ? "Linked" : "Review required"
              : openLabel,
      ariaLabel: linkTokenDisabledReason
        ? `${openLabel} unavailable: ${linkTokenDisabledReason}`
        : `${openLabel} for ${selectedInstitution?.name}`,
      disabled: linking || linkTokenPhase === "linked" || linkTokenDisabledReason !== null,
      disabledReason: linking
        ? "Plaid Link is already in progress."
        : linkTokenPhase === "linked"
          ? pendingMapping ? "Ask the host administrator to review the account mapping." : "Account evidence is already linked."
          : linkTokenDisabledReason,
      busy: linking
    },
    linkTokenResult: linkTokenResult
      ? {
          linkTokenPreview: maskLinkToken(linkTokenResult.linkToken),
          requestId: linkTokenResult.requestId ?? null,
          expirationLabel: plaidTimestamp(linkTokenResult.expiration),
          requestedProducts: linkTokenResult.products?.join(", ") || VALUE_STATE_LABELS.unavailable,
          institutionLabel: linkTokenResult.institutionName ?? selectedInstitution?.name ?? null,
          environmentLabel: plaidEnvironment(linkTokenResult.environment) ?? VALUE_STATE_LABELS.unavailable
        }
      : null,
    connectionEvidence: pendingMapping ? null : linkedEvidence,
    linkedEvidence: pendingMapping && exchangeResult
      ? {
          itemId: exchangeResult.item.itemId,
          institutionName: exchangeResult.item.institutionName,
          pendingMapping,
          status: pendingMapping ? "Pending mapping" : statusName,
          accountCountLabel: `${exchangeResult.accounts.length} account${exchangeResult.accounts.length === 1 ? "" : "s"} ${pendingMapping ? "awaiting mapping" : "linked"}`,
          accounts: exchangeResult.accounts.map((account) => ({
            id: account.plaidAccountId,
            name: account.name,
            detail: [
              account.mask ? `mask ${account.mask}` : null,
              account.type,
              account.subtype
            ].filter(Boolean).join(" | ")
          })),
          requestId: exchangeResult.requestId ?? null
        }
      : null,
    sandboxGuide: sandbox
      ? {
          title: "Sandbox login",
          detail: "Use these Plaid Sandbox credentials when Plaid Link opens.",
          username: "user_good",
          password: "pass_good"
        }
      : null,
    errorText: error?.summary ?? null
  };
}

function maskLinkToken(linkToken: string): string {
  return linkToken?.match(/^link-(sandbox|development|production)(?=-)/i)?.[0] ?? "Link token ready";
}
