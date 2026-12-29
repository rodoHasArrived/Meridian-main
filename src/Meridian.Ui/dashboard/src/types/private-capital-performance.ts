/** One labeled return figure from the shared return kernel (W10-PERF-001). */
export interface PerformanceReturnFigure {
  convention: string;
  status: string;
  currency: string;
  periodStart: string;
  periodEnd: string;
  value?: number | null;
  xirrStatus?: string | null;
  annualizedValue?: number | null;
  subPeriodCount: number;
  candidateRates: number[];
  source: string;
  reasons: string[];
}

export interface PrivateCapitalPerformanceFlow {
  date: string;
  kind: "PaidIn" | "Distribution" | string;
  amount: number;
  fundEventType: string;
  subledgerEntryId: string;
  capitalAccountId: string;
  isPosted: boolean;
}

export interface PrivateCapitalPerformanceExclusion {
  subledgerEntryId: string;
  fundEventType: string;
  effectiveDate: string;
  grossAmount: number;
  reason: string;
}

/** Since-inception private-capital performance for one investor account or the fund's LPs in one currency. */
export interface PrivateCapitalPerformance {
  scope: "Investor" | "Fund" | string;
  capitalAccountId?: string | null;
  investorId?: string | null;
  currency: string;
  inceptionDate?: string | null;
  asOf?: string | null;
  paidIn: number;
  distributed: number;
  /** Null when no released certified closing capital exists: missing, never zero. */
  residualValue?: number | null;
  residualValueSource?: string | null;
  dpi?: number | null;
  rvpi?: number | null;
  tvpi?: number | null;
  netReturn?: PerformanceReturnFigure | null;
  status: "Reported" | "ProForma" | "ReviewRequired" | string;
  reasons: string[];
  flows: PrivateCapitalPerformanceFlow[];
  excludedEntries: PrivateCapitalPerformanceExclusion[];
}

/** Performance fields the server adds to each capital-account workbench investor account. */
export interface CapitalAccountPerformanceFields {
  /** Since-inception paid-in, DPI/RVPI/TVPI and net money-weighted return; residual only from the certified closing row. */
  performance?: PrivateCapitalPerformance | null;
}

/** Performance fields the server adds to the capital-account workbench. */
export interface CapitalAccountWorkbenchPerformanceFields {
  /** Cutoff date of the certified run; the date residual values describe. */
  certifiedCapitalAsOf?: string | null;
  /** LP-level performance per currency across the investor accounts shown. */
  fundPerformance?: PrivateCapitalPerformance[] | null;
}
