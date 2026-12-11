export interface SecurityMasterScheduleEvent {
  eventId: string;
  eventType: string;
  effectiveDate: string;
  payDate: string | null;
  accrualStartDate: string | null;
  accrualEndDate: string | null;
  expectedAmount: number | null;
  actualAmount: number | null;
  varianceAmount: number | null;
  factorStart: number | null;
  factorEnd: number | null;
  currency: string;
  postingStatus: string;
  sourceSystem: string;
  sourceRecordId: string | null;
  sourceAsOfUtc: string | null;
  sourceUpdatedBy: string | null;
  sourceReason: string | null;
  isDerivedFromEconomicTerms: boolean;
  isCurrentProjection: boolean;
}

export interface SecurityMasterFactorPoint {
  pointId: string;
  effectiveDate: string;
  factor: number;
  previousFactor: number | null;
  sourceSystem: string;
  sourceRecordId: string | null;
  sourceAsOfUtc: string | null;
  sourceUpdatedBy: string | null;
  sourceReason: string | null;
  isCurrentFactor: boolean;
}

export interface SecurityMasterScheduleProvenance {
  provenanceId: string;
  category: string;
  summary: string;
  effectiveDate: string | null;
  sourceSystem: string;
  sourceRecordId: string | null;
  sourceAsOfUtc: string | null;
  sourceUpdatedBy: string | null;
  sourceReason: string | null;
  streamVersion: number | null;
  eventType: string | null;
}
