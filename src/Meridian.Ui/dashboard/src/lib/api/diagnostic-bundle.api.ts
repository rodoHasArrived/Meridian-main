/**
 * Diagnostic bundle workflow: generate a redacted bundle on the host, list retained bundles,
 * and download an archive. Development fixtures are never substituted: a bundle either exists
 * on the host or the operator is told why it does not.
 */
import { apiGetBlob, getJson, postJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { DIAGNOSTICS_API_ENDPOINTS, diagnosticsBundleDownloadEndpoint } from "@/lib/workstation-endpoints";
import type { DiagnosticBundleListing, DiagnosticBundleReceipt, DiagnosticBundleRequest } from "@/types/diagnostic-bundle.types";

export function generateDiagnosticBundle(request: DiagnosticBundleRequest, options: ApiRequestOptions = {}): Promise<DiagnosticBundleReceipt> {
  return postJson<DiagnosticBundleReceipt>(DIAGNOSTICS_API_ENDPOINTS.bundle, request, options);
}

export function listDiagnosticBundles(options: ApiRequestOptions = {}): Promise<DiagnosticBundleListing> {
  return getJson<DiagnosticBundleListing>(DIAGNOSTICS_API_ENDPOINTS.bundles, { ...options, allowDevelopmentFallback: false });
}

export function downloadDiagnosticBundle(bundleId: string, options: ApiRequestOptions = {}): Promise<Blob> {
  return apiGetBlob(diagnosticsBundleDownloadEndpoint(bundleId), options);
}
