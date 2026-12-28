import { apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

// Preserve financial decimals and packet bytes as supplied. Only the server computes the schedule.
export interface RepaymentDesignCash {
  paymentDate: string;
  available: string;
  downsideAvailable: string;
}

export interface RepaymentDesignDraft {
  name: string;
  forecastSource: string;
  forecastRevision: string;
  forecastAsOf: string;
  currency: string;
  startDate: string;
  maturityDate: string;
  paymentMonths: string;
  principal: string;
  annualRatePercent: string;
  feePerPayment: string;
  targetCoverage: string;
  forecast: RepaymentDesignCash[];
}

export interface RepaymentDesignResponse {
  draft?: RepaymentDesignDraft | null;
  packet?: string | null;
  definitionJson?: string | null;
  fingerprint?: string | null;
  totalPayments?: string | null;
  interestDelta?: string | null;
  periods: {
    paymentDate: string;
    openingBalance: string;
    interest: string;
    fee: string;
    principal: string;
    closingBalance: string;
    debtService: string;
    coverage?: string | null;
    downsideCoverage?: string | null;
    downsideHeadroom: string;
    downsideShortfall: string;
  }[];
  errors: string[];
}

export function repaymentDesign(request: { draft: RepaymentDesignDraft } | { packet: string }, options: ApiRequestOptions = {}) {
  return apiPostJson<RepaymentDesignResponse>(UI_API_ROUTES.FinancialArrangementRepaymentDesign, request,
    { ...options, allowDevelopmentFallback: false });
}
