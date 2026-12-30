/** Exact wire values from PrivateAssetValuationDtos. Never parse the amounts as JS numbers. */
export interface PrivateAssetValuation {
  valuationId: string;
  privateAssetId: string;
  valuationDate: string;
  currency: string;
  value: string;
  method: string;
  documentName: string;
  documentContentType: string;
  documentBytes: number;
  note?: string | null;
  recordedBy: string;
  recordedAtUtc: string;
  supersedesValuationId?: string | null;
  supersededByValuationId?: string | null;
}

export interface PrivateAsset {
  privateAssetId: string;
  displayName: string;
  ownerId: string;
  ownerName: string;
  /** Current, Stale, NoValuation or DocumentUnavailable. */
  state: string;
  isInTotal: boolean;
  ageDays?: number | null;
  current?: PrivateAssetValuation | null;
  history: PrivateAssetValuation[];
}

export interface PrivateAssetRegister {
  familyOfficeId: string;
  baseCurrency: string;
  asOfDate: string;
  staleAfterDays: number;
  maxDocumentBytes: number;
  assets: PrivateAsset[];
  owners: { ownerId: string; displayName: string }[];
  withheldCount: number;
  canRecord: boolean;
  canAddAsset: boolean;
  attestation: string;
}

export interface RecordPrivateAssetValuationRequest {
  valuationId: string;
  valuationDate: string;
  currency: string;
  value: string;
  method: string;
  documentName: string;
  documentBase64: string;
  note?: string | null;
  supersedesValuationId?: string | null;
}
