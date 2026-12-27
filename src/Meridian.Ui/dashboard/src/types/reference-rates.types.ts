/** Wire shapes for `/api/reference-rates/*` and `/api/loans/index-fixings/published*`. */

export interface ReferenceRateSeries {
  seriesId: string;
  description: string;
  unit: string;
  currency: string | null;
}

export interface ReferenceRateSource {
  name: string;
  displayName: string;
  kind: "InterestRateFixings" | "ExchangeRateFixings";
  requiresCredential: boolean;
  baseCurrency: string | null;
  series: ReferenceRateSeries[];
  notes: string;
}

export interface ReferenceFxFixing {
  publisher: string;
  baseCurrency: string;
  quoteCurrency: string;
  fixingDate: string;
  rate: number;
  originalValue: string;
  seriesKey: string;
  fixingDescription: string | null;
  /** Units of the base currency `originalValue` is quoted for; `rate` is always for one. */
  quotedUnits: number;
}

export type ReferenceFxResolutionStatus = "Resolved" | "NoFixingOnDate" | "CurrencyNotPublished" | "SameCurrency";

export interface ReferenceFxResolution {
  publisher: string;
  fromCurrency: string;
  toCurrency: string;
  requestedDate: string;
  status: ReferenceFxResolutionStatus;
  method: "Direct" | "Inverse" | "Cross" | null;
  rate: number | null;
  /** The exact rate as text; use this, not `rate`, wherever the value is retained. */
  rateText: string | null;
  roundedToDecimals: number | null;
  fixingDate: string | null;
  legs: ReferenceFxFixing[];
  evidence: string | null;
  message: string;
  nearestEarlierFixingDate: string | null;
  retrievedAt: string;
  responseSha256: string | null;
}

export type PublishedIndexFixingStatus = "NotRecorded" | "Agrees" | "Differs" | "RecordedNotPublished" | "PublishedAmbiguous";

export interface PublishedIndexFixingRow {
  observationDate: string;
  status: PublishedIndexFixingStatus;
  publishedOriginalValue: string | null;
  publishedUnit: string | null;
  publishedRateFraction: number | null;
  publishedNote: string | null;
  recordedRateFraction: number | null;
  recordedRevision: number | null;
  recordedSourceRef: string | null;
  recordedBy: string | null;
  differenceBasisPoints: number | null;
}

export interface PublishedIndexFixingReview {
  indexName: string;
  provider: string;
  seriesId: string;
  seriesDiffersFromIndexName: boolean;
  from: string;
  to: string;
  rows: PublishedIndexFixingRow[];
  notRecordedCount: number;
  agreesCount: number;
  differsCount: number;
  recordedNotPublishedCount: number;
  publishedAmbiguousCount: number;
  retrievedAt: string;
  notes: string[];
}

export interface RecordPublishedIndexFixingsRequest {
  indexName: string;
  provider: string;
  seriesId: string | null;
  dates: string[];
  supersedeDates?: string[];
}

export type RecordPublishedIndexFixingOutcome = "Recorded" | "Superseded" | "AlreadyAgrees" | "RefusedDiffers" | "NotPublished" | "Rejected";

export interface RecordPublishedIndexFixingsResult {
  indexName: string;
  provider: string;
  seriesId: string;
  outcomes: Array<{ observationDate: string; outcome: RecordPublishedIndexFixingOutcome; message: string }>;
  writtenCount: number;
  unchangedCount: number;
}
