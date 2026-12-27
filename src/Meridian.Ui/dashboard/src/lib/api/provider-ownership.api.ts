import { apiGetJson, apiPostJson, apiPutJson, deleteJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { ProviderRoutingConnection } from "@/types";
import type {
  ApplyProviderRuntimeCredentialRequest,
  BrokerAccountChangeLog,
  BrokerFinancingCapacity,
  BrokerReportedAccountState,
  BindProviderRuntimeCredentialRequest,
  CreateOwnedProviderConnectionRequest,
  ProviderAccountLookupRequest,
  ProviderAccountLookupResult,
  ProviderConnectionAccountDiscovery,
  ProviderCredentialMigrationReceipt,
  ProviderCredentialMigrationRequest,
  ProviderConnectionCapabilityReport,
  ProviderConnectionEntitlementReport,
  ProviderInstitutionRelationship,
  ManifestConnectionLink,
  SetManifestConnectionLinkRequest,
  SetProviderConnectionAccountsRequest,
  SetProviderConnectionInstitutionRequest,
  ProviderCredentialStoreStatus,
  ProviderRuntimeCredentialApplicationStatus,
  ProviderRuntimeCredentialBinding
} from "@/types/provider-ownership.types";

function connectionRoute(template: string, connectionId: string): string {
  if (!connectionId.trim()) throw new Error("An owned connection must be selected.");
  return template.replace("{connectionId}", encodeURIComponent(connectionId.trim()));
}

const strict = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });

/** The authenticated tenant owns the new connection; the request never names an owner or actor. */
export function createOwnedProviderConnection(request: CreateOwnedProviderConnectionRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<ProviderRoutingConnection>(UI_API_ROUTES.ProviderRoutingConnections, request, strict(options));
}

export function bindProviderRuntimeCredential(connectionId: string, request: BindProviderRuntimeCredentialRequest, options: ApiRequestOptions = {}) {
  return apiPutJson<ProviderRuntimeCredentialBinding>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionRuntimeCredentials, connectionId), request, strict(options));
}

/** Non-secret preview; its auditMetadata.credentialGeneration is the token a migrate command must echo. */
export function previewProviderCredentialMigration(connectionId: string, providerId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<ProviderCredentialStoreStatus>(
    `${connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionCredentialMigrationPreview, connectionId)}?providerId=${encodeURIComponent(providerId)}`,
    strict(options));
}

export function migrateProviderCredential(connectionId: string, request: ProviderCredentialMigrationRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<ProviderCredentialMigrationReceipt>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionCredentialMigrate, connectionId), request, strict(options));
}

export function rollbackProviderCredential(connectionId: string, request: ProviderCredentialMigrationRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<ProviderCredentialMigrationReceipt>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionCredentialRollback, connectionId), request, strict(options));
}

/** Whether the retained binding for this connection has reached running instances of the host. */
export function getProviderRuntimeCredentialStatus(connectionId: string, providerId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<ProviderRuntimeCredentialApplicationStatus>(
    `${connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionRuntimeCredentialStatus, connectionId)}?providerId=${encodeURIComponent(providerId)}`, strict(options));
}

/** Opt-in, never hot: asks the host to recycle running instances under the retained binding; the default host reports pending restart. */
export function applyProviderRuntimeCredential(connectionId: string, request: ApplyProviderRuntimeCredentialRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<ProviderRuntimeCredentialApplicationStatus>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionRuntimeCredentialApply, connectionId), request, strict(options));
}

/** Retires a verified migration: rollback ends and the provider-wide record is released; the receipt stays in audit. */
export function finalizeProviderCredentialMigration(connectionId: string, request: ProviderCredentialMigrationRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<ProviderCredentialMigrationReceipt>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionCredentialFinalize, connectionId), request, strict(options));
}

/** Per-capability configuration for every connection the authenticated tenant owns. Read-only. */
export function getProviderConnectionCapabilities(options: ApiRequestOptions = {}) {
  return apiGetJson<ProviderConnectionCapabilityReport[]>(UI_API_ROUTES.ProviderRoutingConnectionCapabilities, strict(options));
}

/** Adds a routing binding for each named capability of one owned connection, and returns its updated report. */
export function bindProviderConnectionCapabilities(connectionId: string, capabilities: string[], options: ApiRequestOptions = {}) {
  return apiPostJson<ProviderConnectionCapabilityReport>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionBindings, connectionId), { capabilities }, strict(options));
}

/** Removes one retained routing binding of one owned connection, and returns its updated report. */
export function unbindProviderConnectionCapability(connectionId: string, bindingId: string, options: ApiRequestOptions = {}) {
  return deleteJson<ProviderConnectionCapabilityReport>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionBinding, connectionId).replace("{bindingId}", encodeURIComponent(bindingId)), strict(options));
}

/**
 * Each owned connection's configuration beside what the institution last reported for its linked
 * accounts. Needs both credential administration and trade viewing. Read-only.
 */
export function getProviderConnectionEntitlements(options: ApiRequestOptions = {}) {
  return apiGetJson<ProviderConnectionEntitlementReport[]>(UI_API_ROUTES.ProviderRoutingConnectionEntitlements, strict(options));
}

/** What each linked broker last reported about its account, from retained sync views. Read-only. */
export function getBrokerReportedAccountStates(options: ApiRequestOptions = {}) {
  return apiGetJson<BrokerReportedAccountState[]>(UI_API_ROUTES.PortfolioBrokerReportedAccounts, strict(options));
}

/**
 * Borrowing and margin room each linked broker last reported, totalled per environment and
 * currency. Retained sync views only; nothing is converted. Read-only.
 */
export function getBrokerFinancingCapacity(options: ApiRequestOptions = {}) {
  return apiGetJson<BrokerFinancingCapacity>(UI_API_ROUTES.PortfolioBrokerFinancingCapacity, strict(options));
}

/**
 * What changed in each linked broker account's reported permissions, restrictions and margin
 * condition between retained syncs. Retained evidence only; nothing is authorized. Read-only.
 */
export function getBrokerAccountChanges(options: ApiRequestOptions = {}) {
  return apiGetJson<BrokerAccountChangeLog>(UI_API_ROUTES.PortfolioBrokerAccountChanges, strict(options));
}

/** The tenant's connections grouped by the institution each one states. Read-only. */
export function getProviderInstitutionRelationships(options: ApiRequestOptions = {}) {
  return apiGetJson<ProviderInstitutionRelationship[]>(UI_API_ROUTES.ProviderRoutingInstitutions, strict(options));
}

/** States, corrects or clears the institution label on one owned connection. Nothing else changes. */
export function setProviderConnectionInstitution(connectionId: string, request: SetProviderConnectionInstitutionRequest, options: ApiRequestOptions = {}) {
  return apiPutJson<ProviderRoutingConnection>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionInstitution, connectionId), request, strict(options));
}

/** Asks the provider, with this connection's own login, which accounts it reaches. Saves no account. */
export function discoverProviderConnectionAccounts(connectionId: string, options: ApiRequestOptions = {}) {
  return apiPostJson<ProviderConnectionAccountDiscovery>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionAccountDiscovery, connectionId), {}, strict(options));
}

/** Saves which of the login's accounts one owned connection lists, and whether each one syncs. Nothing else changes. */
export function setProviderConnectionAccounts(connectionId: string, request: SetProviderConnectionAccountsRequest, options: ApiRequestOptions = {}) {
  return apiPutJson<ProviderRoutingConnection>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingConnectionAccounts, connectionId), request, strict(options));
}

/** Which account the submitted credentials belong to. Read-only; the server does not save the credentials. */
export function lookUpProviderAccount(request: ProviderAccountLookupRequest, options: ApiRequestOptions = {}) {
  return apiPostJson<ProviderAccountLookupResult>(UI_API_ROUTES.ProviderRoutingAccountLookup, request, strict(options));
}

/** Links a manifest connection to a routed connection, or removes the link. It changes no import state, credential or route. */
export function setManifestConnectionLink(connectionId: string, request: SetManifestConnectionLinkRequest, options: ApiRequestOptions = {}) {
  return apiPutJson<ManifestConnectionLink>(
    connectionRoute(UI_API_ROUTES.ProviderRoutingManifestConnectionLink, connectionId), request, strict(options));
}
