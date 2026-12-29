import { canonicalCredentialProviderFamily, credentialOwnershipKey, ownedCredentialConnections } from "@/lib/provider-credential-scope";
import type { ProviderRoutingConnection } from "@/types";
import { canonicalSettingsRouteForState, resolveLegacySettingsHash } from "./settings-route-state";
import type { DataOperationsProviderCenterRecord, DataOperationsProviderEvidence } from "./data-screen.view-model";

export interface VerificationTarget {
  providerId: string;
  connectionId: string;
  externalAccountId: string;
  environment: string;
  key: string;
}

// The provider-wide readiness row is a rollup. It cannot identify one member of a family.
export function uniqueProviderRoute(providerId: string, routes: ProviderRoutingConnection[]) {
  const family = canonicalCredentialProviderFamily(providerId);
  const matches = routes.filter(route => canonicalCredentialProviderFamily(route.providerFamilyId) === family);
  return matches.length === 1 ? matches[0] : null;
}

export function providerActions(record: DataOperationsProviderCenterRecord | null, evidence: DataOperationsProviderEvidence) {
  const unavailable = (reason: string) => ({ href: null, target: null, verification: null, settingsReason: reason, verifyReason: reason });
  if (!record) return unavailable("Select a current provider.");
  const routeOnly = !record.workspaceProvider && !record.connection && !record.readiness;
  const family = canonicalCredentialProviderFamily(routeOnly ? record.routingConnection?.providerFamilyId : record.providerId);
  if (!family || family === "." || family === "..") return unavailable("Provider identity is unavailable.");
  const routes = evidence.providerRoutingConnections ?? [];
  const owned = ownedCredentialConnections(routes, family);
  const route = record.routingConnection;
  if (!route && routes.filter(row => canonicalCredentialProviderFamily(row.providerFamilyId) === family).length > 1) {
    return unavailable("Select a specific connection from Configured Provider.");
  }
  const choice = owned.find(row => row.connectionId === route?.connectionId);
  if (routeOnly && !choice) return unavailable("No authorized credential connection matches this row.");
  const catalog = evidence.providerConnections?.filter(row => canonicalCredentialProviderFamily(row.providerId) === family) ?? [];
  if (catalog.length > 1) return unavailable("Provider identity is ambiguous. Refresh the provider inventory.");
  const providerId = catalog[0]?.providerId ?? family;
  const action = catalog[0]?.actionHref ?? record.readiness?.actionHref;
  // Accept only a known provider setup anchor, never an arbitrary server-supplied URL.
  const legacy = action?.startsWith("/settings#") ? resolveLegacySettingsHash(action.slice("/settings".length)) : null;
  const href = action && !choice && legacy?.view === "provider-setup" && legacy.providerId === providerId.toLowerCase()
    ? action
    : canonicalSettingsRouteForState({ view: "provider-setup", providerId, ...(choice && { connectionId: choice.connectionId }) });
  const verifyReason = !catalog.length ? "This provider row does not have a credential connection record yet."
    : !evidence.canManageCredentials ? "Credential verification requires permission to manage credentials."
    : !choice ? "Select an authorized owned connection in Settings before verification." : null;
  const target: VerificationTarget | null = choice?.externalAccountId && choice.credentialEnvironment ? {
    providerId, connectionId: choice.connectionId, externalAccountId: choice.externalAccountId,
    environment: choice.credentialEnvironment, key: credentialOwnershipKey(choice)
  } : null;
  return { href, target, verification: verifyReason ? null : target, settingsReason: null, verifyReason };
}
