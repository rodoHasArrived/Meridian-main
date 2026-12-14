/**
 * Diagnostic bundle read models. Mirrors the `/api/diagnostics/bundle(s)` responses in
 * `src/Meridian.Ui.Shared/Endpoints/DiagnosticsEndpoints.cs`.
 */

/** Operator-selected contents. The host always redacts secrets; there is no client toggle for it. */
export interface DiagnosticBundleRequest {
  includeLogs: boolean;
  includeConfiguration: boolean;
  includeMetrics: boolean;
  includeEnvironmentVariables: boolean;
  logDays: number;
}

export interface DiagnosticBundleReceipt {
  success: boolean;
  bundleId: string;
  fileName: string;
  sizeBytes: number;
  generatedAtUtc: string | null;
  filesIncluded: string[];
  redactionApplied: boolean;
  downloadUrl: string;
  message?: string | null;
}

export interface RetainedDiagnosticBundle {
  bundleId: string;
  fileName: string;
  sizeBytes: number;
  generatedAtUtc: string;
  downloadUrl: string;
}

export interface DiagnosticBundleListing {
  bundles: RetainedDiagnosticBundle[];
}

export const DIAGNOSTIC_BUNDLE_MIN_LOG_DAYS = 1;
export const DIAGNOSTIC_BUNDLE_MAX_LOG_DAYS = 30;
