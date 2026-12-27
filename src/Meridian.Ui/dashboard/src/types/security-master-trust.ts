export interface SecurityMasterTrustSnapshotEconomicDefinition {
  version: number;
  assetClass: string;
  currency: string;
}

/** The fields the browser reads from `SecurityMasterTrustPostureDto`. */
export interface SecurityMasterTrustPosture {
  tone: "Unknown" | "Blocked" | "Review" | "Trusted" | string;
  trustScore: number;
  summary: string;
  openConflictCount: number;
}
