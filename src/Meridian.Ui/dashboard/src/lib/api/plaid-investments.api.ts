import { getJson, postJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

interface Observation {
  securityId: string;
  symbol?: string | null;
  name?: string | null;
  quantity: string;
  currency?: string | null;
  marketValue?: string | null;
  priceDate?: string | null;
  isin?: string | null;
  cusip?: string | null;
}

interface ComparisonRow {
  classification: string;
  plaid?: Observation | null;
  brokerSymbol?: string | null;
  brokerQuantity?: string | null;
  brokerCurrency?: string | null;
  brokerSecurityId?: string | null;
}

export interface InvestmentReview {
  itemId: string;
  connectionId: string;
  institution: string;
  plaidAccountId: string;
  fundAccountId: string;
  accountName: string;
  version: string;
  canRead: boolean;
  hasCapture: boolean;
  consentExpiresAt?: string | null;
  readAt?: string | null;
  requestId?: string | null;
  broker?: string | null;
  brokerReadAt?: string | null;
  brokerStatus: string;
  rows: ComparisonRow[];
}

export function listInvestmentReviews(signal: AbortSignal) {
  return getJson<InvestmentReview[]>(UI_API_ROUTES.PlaidInvestmentReviews,
    { signal, requireCompleteResponse: true, allowDevelopmentFallback: false });
}

export function confirmInvestmentAction(review: InvestmentReview, action: "capture" | "forget") {
  const path = action === "forget" ? UI_API_ROUTES.PlaidForgetInvestmentReview : UI_API_ROUTES.PlaidInvestmentReview;
  return postJson<void>(routeWithParam(path, "itemId", review.itemId), { version: review.version, confirm: true });
}
