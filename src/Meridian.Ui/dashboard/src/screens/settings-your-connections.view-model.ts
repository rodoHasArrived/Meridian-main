// "Your connections": one row for each connection an operator set up, composed from reads that already
// exist. A value nobody reported stays "Not reported"; it is never read as "none" or "allowed".
import { isApiError } from "@/lib/api-errors";
import { formatCount, formatUtcDate } from "@/lib/format";
import { maskAccountRef } from "@/lib/position-source";
import { canonicalCredentialProviderFamily } from "@/lib/provider-credential-scope";
import { settingsProviderAdvancedRoute, settingsProviderSetupRoute, WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import type {
  AccountingSystemImportDetail,
  AccountingSystemProvider,
  BankConnectionAccount,
  BankConnectionItem,
  BrokerageConnectionStatus,
  ProviderConnectionRow,
  StatementFetchSchedule
} from "@/types";
import type {
  ProviderConnectionCapabilityReport,
  ProviderConnectionEntitlementReport
} from "@/types/provider-ownership.types";
import { BANK_SETUP_ROUTE } from "./data-screen.bank-setup-link";
import { capabilityLabel } from "@/lib/provider-capability-label";

export type ConnectionKind = "Broker" | "Custodian" | "Bank" | "Market data" | "Accounting system" | "Scheduled statements" | "Other";
export type ConnectionTone = "success" | "warning" | "danger" | "outline";

/** What the connection can do, kept apart from what it is allowed to do here. */
export interface ConnectionPermission { can: string; allowed: string }

export interface ConnectionExpiry {
  label: string;
  at: string;
  state: "ok" | "soon" | "past";
  text: string;
}

export interface YourConnection {
  id: string;
  name: string;
  kind: ConnectionKind;
  accounts: string;
  read: ConnectionPermission;
  trade: ConnectionPermission;
  lastGoodSync: string | null;
  syncNote: string | null;
  /** Null when no end date was reported, which does not mean the access never ends. */
  expiry: ConnectionExpiry | null;
  ifItLapses: string;
  status: string;
  tone: ConnectionTone;
  editHref: string;
  editLabel: string;
  /** Set on a linked bank whose access has ended or is about to, so that same bank can be renewed. */
  renewItemId?: string;
}

export interface SourceResult<T> { value: T | null; failure: "refused" | "failed" | null }

export interface ConnectionSources {
  capabilities: SourceResult<ProviderConnectionCapabilityReport[]>;
  entitlements: SourceResult<ProviderConnectionEntitlementReport[]>;
  credentials: SourceResult<ProviderConnectionRow[]>;
  /** Status of each routed connection's own credentials, by connection id. A missing entry was not read. */
  connectionCredentials: ReadonlyMap<string, SourceResult<ProviderConnectionRow[]>>;
  robinhood: SourceResult<BrokerageConnectionStatus>;
  bankItems: SourceResult<BankConnectionItem[]>;
  bankAccounts: SourceResult<BankConnectionAccount[]>;
  accountingSystems: SourceResult<AccountingSystemProvider[]>;
  accountingImport: SourceResult<AccountingSystemImportDetail | null>;
  schedules: SourceResult<StatementFetchSchedule[]>;
}

const SOURCE_LABELS: Record<Exclude<keyof ConnectionSources, "connectionCredentials">, string> = {
  capabilities: "Broker and market data connections",
  entitlements: "Broker account reports",
  credentials: "Saved credentials",
  robinhood: "Robinhood sign-in",
  bankItems: "Bank connections",
  bankAccounts: "Bank accounts",
  accountingSystems: "Accounting systems",
  accountingImport: "Last accounting import",
  schedules: "Scheduled statements"
};

/** Reads one source without letting its failure hide the others. */
export async function readSource<T>(read: () => Promise<T>): Promise<SourceResult<T>> {
  try {
    return { value: await read(), failure: null };
  } catch (error) {
    return { value: null, failure: isApiError(error) && (error.status === 401 || error.status === 403) ? "refused" : "failed" };
  }
}

/** Every source that did not load, by name, so a short list is never mistaken for a complete one. */
export function sourceGaps(sources: ConnectionSources): string[] {
  const gaps = (Object.keys(SOURCE_LABELS) as Array<keyof typeof SOURCE_LABELS>)
    .filter(key => sources[key].failure)
    .map(key => `${SOURCE_LABELS[key]}: ${sources[key].failure === "refused" ? "you do not have access" : "could not be loaded"}`);
  for (const report of sources.capabilities.value ?? []) {
    if (sources.connectionCredentials.get(report.connectionId)?.failure) gaps.push(`Credentials for ${report.displayName}: could not be loaded`);
    if (!report.source && report.notes.some(note => note.includes("integration manifests could not be read"))) {
      gaps.push("Connections set up through an integration manifest: could not be loaded");
    }
  }
  return [...new Set(gaps)];
}

const EXPIRY_WARNING_DAYS = 14;
/** Bank rows carry no freshness from the host. A week also covers banks that are synced by hand. */
const BANK_SYNC_STALE_DAYS = 7;
const DAY_MS = 86_400_000;
const NOT_REPORTED = "Not reported";
// Robinhood account reads use their own sign-in. Orders use the saved access token, which it does not affect.
const READ_SIGN_IN = "Read-only sign-in ends";
const READ_SIGN_IN_LAPSE = "Stops: account, holding and transaction sync. Orders use a separate access token.";
const NO_TRADING: ConnectionPermission = { can: "Does not trade", allowed: "Not applicable" };

function expiryOf(label: string, at: string | null | undefined, now: Date): ConnectionExpiry | null {
  const time = at ? Date.parse(at) : Number.NaN;
  if (!at || Number.isNaN(time)) return null;
  const left = time - now.getTime();
  const state = left <= 0 ? "past" : left <= EXPIRY_WARNING_DAYS * DAY_MS ? "soon" : "ok";
  const days = Math.ceil(left / DAY_MS);
  const suffix = state === "past" ? "passed" : state === "soon" ? `in ${formatCount(days)} ${days === 1 ? "day" : "days"}` : null;
  return { label, at, state, text: `${label} ${formatUtcDate(new Date(time))}${suffix ? `, ${suffix}` : ""}` };
}

function maskedAccounts(ids: Array<string | null | undefined>): string {
  const masked = [...new Set(ids.map(maskAccountRef).filter((ref): ref is string => ref !== null))];
  return masked.length ? masked.join(", ") : NOT_REPORTED;
}

const stops = (workflows: string[] | null | undefined) => workflows?.length ? `Stops: ${workflows.join(", ")}` : "What would stop is not listed";

interface Condition { status: string; tone: ConnectionTone }

function credentialCondition(row: ProviderConnectionRow | null | undefined): Condition | null {
  if (!row) return null;
  if (row.credentialState === "Missing") return { status: "Credentials missing", tone: "danger" };
  if (row.credentialState === "Partial") return { status: "Credentials incomplete", tone: "danger" };
  if (row.credentialState === "Invalid" || row.verificationState === "Failed") return { status: "Credentials did not work when last checked", tone: "danger" };
  return null;
}

function expiryCondition(expiry: ConnectionExpiry | null): Condition | null {
  if (!expiry || expiry.state === "ok") return null;
  // A rotation date is a reminder. Passing it does not end access.
  if (expiry.label === "Rotation due") return { status: expiry.state === "past" ? "Credential rotation overdue" : "Credential rotation due soon", tone: "warning" };
  if (expiry.label === READ_SIGN_IN) return expiry.state === "past" ? { status: "Read-only sign-in has ended", tone: "danger" } : { status: "Read-only sign-in ends soon", tone: "warning" };
  return expiry.state === "past" ? { status: "Access has ended", tone: "danger" } : { status: "Access ends soon", tone: "warning" };
}

/** A passed end of access outranks everything else; a passed rotation reminder does not. */
const accessEnded = (expiry: ConnectionExpiry | null): Condition | null =>
  expiry?.state === "past" && expiry.label !== "Rotation due" ? expiryCondition(expiry) : null;

function credentialsChecked(row: ProviderConnectionRow | null | undefined): Condition {
  if (!row) return { status: "Status not reported", tone: "outline" };
  if (row.credentialState === "NotRequired") return { status: "No credentials needed", tone: "outline" };
  if (row.verificationState === "Verified") return { status: "Credentials worked when last checked", tone: "success" };
  if (row.verificationState === "Stale") return { status: "Credentials not checked recently", tone: "warning" };
  return { status: "Credentials saved, not checked yet", tone: "warning" };
}

const first = (...conditions: Array<Condition | null | undefined>): Condition =>
  conditions.find((condition): condition is Condition => Boolean(condition)) ?? { status: "Status not reported", tone: "outline" };

function kindOf(connectionType: string): ConnectionKind {
  switch (connectionType) {
    case "Brokerage": return "Broker";
    case "Custodian": return "Custodian";
    case "Bank": return "Bank";
    case "DataVendor":
    case "Exchange": return "Market data";
    default: return "Other";
  }
}

function readPermission(report: ProviderConnectionCapabilityReport, signInEnded: boolean): ConnectionPermission {
  const offered = report.capabilities.filter(row => !row.sendsInstructions && row.support !== "NotSupported" && row.state !== "NotOffered");
  const names = (rows: typeof offered) => rows.map(row => capabilityLabel(row.capability).toLowerCase()).join(", ");
  if (!offered.length) return { can: NOT_REPORTED, allowed: NOT_REPORTED };
  // Manifest connections import without being routed, so an active one is allowed to read what it declares.
  const allowed = offered.filter(row => row.state === "Configured" || row.state === "ReportedOnly" || (row.state === "NotRouted" && report.enabled));
  return {
    can: `Can read ${names(offered)}`,
    allowed: !report.enabled ? "No, turned off" : signInEnded ? "No, sign in again first" : !allowed.length ? "Nothing set up yet" : allowed.length === offered.length ? "Yes, all of these" : `Only ${names(allowed)}`
  };
}

function tradePermission(report: ProviderConnectionCapabilityReport, entitlements: ProviderConnectionEntitlementReport | undefined,
  readSignInEnded: boolean, credential: ProviderConnectionRow | null): ConnectionPermission {
  const kind = kindOf(report.connectionType);
  if (kind === "Bank" || kind === "Market data") return NO_TRADING;
  const orders = report.capabilities.find(row => row.capability === "OrderExecution");
  if (!orders || orders.support === "NotSupported") return { can: "Placing orders is not available on this connection", allowed: "No" };
  const can = "Can place orders";
  if (!report.enabled) return { can, allowed: "No, turned off" };
  if (orders.state === "BlockedByConnectionMode") return { can, allowed: "No, read only" };
  if (orders.state !== "Configured") return { can, allowed: "No, orders are not set up" };
  const said = entitlements?.capabilities.find(row => row.capability === "OrderExecution")?.entitlement;
  const broker = said === "ReportedBlocked" ? "The broker reports trading blocked."
    : said === "ReportedMixed" ? "The broker reports trading blocked on some accounts."
      : said === "ReportedAllowed" ? "The broker reports no block."
        : "The broker has not reported whether trading is allowed.";
  const refused = credentialCondition(credential);
  // Never "No" for either of these: orders may still go out, so the operator must not read them as off.
  const notes = [refused ? `${refused.status}.` : null, readSignInEnded ? "The read-only sign-in has ended, so this broker status may be out of date." : null];
  return { can, allowed: [`Set up for ${report.connectionMode.toLowerCase()} orders.`, broker, ...notes].filter(Boolean).join(" ") };
}

/** The oldest answer across the connection's accounts, so one fresh account cannot cover a silent one. */
function brokerSync(entitlements: ProviderConnectionEntitlementReport | undefined, unread: boolean): Pick<YourConnection, "lastGoodSync" | "syncNote"> & { condition: Condition } {
  if (!entitlements) {
    return { lastGoodSync: null, syncNote: unread ? "Could not be loaded" : NOT_REPORTED, condition: { status: "Sync status not loaded", tone: "outline" } };
  }
  const unmatched = entitlements.unmatchedAccounts.length;
  const unmatchedNote = unmatched ? `${formatCount(unmatched)} synced ${unmatched === 1 ? "account does" : "accounts do"} not match this connection` : null;
  // The report leaves out a link saved before connections were recorded, so an empty list is unknown, not "never".
  if (!entitlements.accounts.length) {
    return {
      lastGoodSync: null, syncNote: `${NOT_REPORTED}. ${unmatchedNote ?? "No synced account is tied to this connection"}`,
      condition: { status: "Sync not reported", tone: "outline" }
    };
  }
  const note = (text: string | null) => [text, unmatchedNote].filter(Boolean).join(". ") || null;
  const answered = entitlements.accounts.map(account => account.reportedAt).filter((at): at is string => Boolean(at)).sort((a, b) => Date.parse(a) - Date.parse(b));
  const silent = entitlements.accounts.length - answered.length;
  if (!answered.length) return { lastGoodSync: null, syncNote: note("None recorded"), condition: { status: "Not synced yet", tone: "warning" } };
  if (silent) {
    return {
      lastGoodSync: answered[0], syncNote: note(`${formatCount(silent)} of ${formatCount(entitlements.accounts.length)} accounts have no good sync`),
      condition: { status: "Some accounts not synced", tone: "warning" }
    };
  }
  return {
    lastGoodSync: answered[0], syncNote: note(answered.length > 1 ? "Oldest of its accounts" : null),
    condition: entitlements.accounts.some(account => account.freshness === "Stale")
      ? { status: "Last sync is old", tone: "warning" }
      : { status: "Synced", tone: "success" }
  };
}

function routedConnection(report: ProviderConnectionCapabilityReport, sources: ConnectionSources, robinhood: BrokerageConnectionStatus | null, now: Date): YourConnection {
  const kind = kindOf(report.connectionType);
  const manifest = Boolean(report.source);
  const credential = sources.connectionCredentials.get(report.connectionId)?.value?.[0] ?? null;
  const entitlements = sources.entitlements.value?.find(row => !row.source === !manifest && row.connectionId.toLowerCase() === report.connectionId.toLowerCase());
  const expiry = expiryOf(READ_SIGN_IN, robinhood?.expiresAt, now) ?? expiryOf("Rotation due", credential?.rotationDueAt, now);
  const signInEnded = accessEnded(expiry) !== null;
  const syncs = !manifest && (kind === "Broker" || kind === "Custodian");
  const sync = syncs ? brokerSync(entitlements, sources.entitlements.failure !== null) : null;
  const condition = !report.enabled ? { status: "Turned off", tone: "outline" as const }
    : first(accessEnded(expiry), credentialCondition(credential), expiryCondition(expiry),
      sync?.condition ?? (manifest ? { status: "Active", tone: "outline" } : credentialsChecked(credential)));
  const scope = !manifest && report.externalAccountId && report.enabled ? `?connectionId=${encodeURIComponent(report.connectionId)}` : "";
  return {
    id: `${manifest ? "manifest" : "connection"}:${report.connectionId}`,
    name: report.displayName, kind,
    accounts: maskedAccounts([report.externalAccountId, ...(report.accounts ?? []).map(account => account.externalAccountId)]),
    read: readPermission(report, signInEnded), trade: tradePermission(report, entitlements, signInEnded, credential),
    lastGoodSync: sync?.lastGoodSync ?? null, syncNote: sync ? sync.syncNote : NOT_REPORTED,
    expiry, ifItLapses: expiry?.label === READ_SIGN_IN ? READ_SIGN_IN_LAPSE : stops(credential?.affectedWorkflows), ...condition,
    editHref: manifest ? settingsProviderAdvancedRoute(report.providerFamilyId) : settingsProviderSetupRoute(canonicalCredentialProviderFamily(report.providerFamilyId)) + scope,
    editLabel: "Edit"
  };
}

const BANK_STATUS = ["Linked", "RequiresUpdate", "Revoked", "Error", "PendingMapping", "ExchangeIncomplete", "RemovalUncertain", "RemovedAtProvider"];

function bankConnection(item: BankConnectionItem, accounts: BankConnectionAccount[] | null, now: Date): YourConnection {
  const status = item.statusName ?? (typeof item.status === "number" ? BANK_STATUS[item.status] : item.status);
  const pending = item.mappingPending || ["PendingMapping", "ExchangeIncomplete", "RemovalUncertain", "RemovedAtProvider"].includes(status);
  const pendingText = status === "PendingMapping" ? "Review account mapping" : status === "RemovalUncertain"
    ? "Removal unconfirmed" : status === "RemovedAtProvider" ? "Finish local cleanup" : "Check pending link";
  const expiry = expiryOf("Consent ends", item.consentExpiresAt, now);
  const linked = !pending && status === "Linked";
  const usable = linked && expiry?.state !== "past";
  const syncedAt = item.lastSyncedAt ? Date.parse(item.lastSyncedAt) : null;
  const own = accounts?.filter(account => account.itemId === item.itemId);
  const condition = first(
    pending ? { status: pendingText, tone: status === "PendingMapping" ? "warning" : "danger" } : null,
    accessEnded(expiry),
    status === "Revoked" ? { status: "The bank withdrew access", tone: "danger" } : null,
    status === "RequiresUpdate" ? { status: "The bank needs you to sign in again", tone: "danger" } : null,
    !linked ? { status: "The bank connection reported an error", tone: "danger" } : null,
    expiryCondition(expiry),
    syncedAt === null ? { status: "Not synced yet", tone: "warning" } : null,
    item.transactionsSyncIncomplete ? { status: "Latest sync not finished", tone: "warning" } : null,
    syncedAt !== null && !(now.getTime() - syncedAt <= BANK_SYNC_STALE_DAYS * DAY_MS) ? { status: "Last sync is old", tone: "warning" } : null,
    { status: "Synced", tone: "success" });
  return {
    id: `bank:${item.itemId}`, name: item.institutionName, kind: "Bank",
    accounts: own?.length ? own.map(account => account.mask ? `${account.name} …${account.mask.slice(-4)}` : account.name).join(", ") : NOT_REPORTED,
    read: { can: "Can read bank balances, transactions", allowed: pending ? "Blocked pending review" : usable ? "Yes, with the bank's consent" : "No, access must be restored" },
    trade: NO_TRADING,
    lastGoodSync: item.lastSyncedAt, syncNote: !item.lastSyncedAt ? "None recorded" : item.transactionsSyncIncomplete ? "The latest sync has not finished" : null,
    expiry, ifItLapses: "Stops: new bank balances and transactions. Saved records stay.", ...condition,
    editHref: WORKSTATION_ROUTE_CATALOG.dataProviders, editLabel: "Edit",
    renewItemId: pending || (usable && expiry?.state !== "soon") ? undefined : item.itemId
  };
}

function accountingConnection(system: AccountingSystemProvider, credential: ProviderConnectionRow | undefined, imported: AccountingSystemImportDetail | null, now: Date): YourConnection {
  const reads = [system.supportsChartOfAccounts && "chart of accounts", system.supportsJournalEntries && "journal entries", system.supportsTrialBalance && "trial balance"].filter(Boolean);
  const missing = system.connection?.missingFields ?? [];
  const lastGood = imported?.summary.state === "Imported" && canonicalCredentialProviderFamily(imported.summary.providerId) === canonicalCredentialProviderFamily(system.providerId)
    ? imported.summary.importedAtUtc : null;
  const expiry = expiryOf("Rotation due", credential?.rotationDueAt, now);
  return {
    id: `accounting:${system.providerId}`, name: system.connection?.companyName ? `${system.displayName}, ${system.connection.companyName}` : system.displayName,
    kind: "Accounting system", accounts: "Whole company",
    read: { can: reads.length ? `Can read ${reads.join(", ")}` : NOT_REPORTED, allowed: missing.length || system.state === "Disabled" ? "No, setup is not finished" : "Yes" },
    trade: NO_TRADING,
    lastGoodSync: lastGood, syncNote: lastGood ? null : NOT_REPORTED,
    expiry, ifItLapses: stops(credential?.affectedWorkflows),
    ...first(missing.length ? { status: "Setup is not finished", tone: "danger" } : null, credentialCondition(credential), expiryCondition(expiry),
      lastGood ? { status: "Imported", tone: "success" } : credentialsChecked(credential)),
    editHref: settingsProviderSetupRoute(system.providerId), editLabel: "Edit"
  };
}

function savedCredentials(row: ProviderConnectionRow, robinhood: BrokerageConnectionStatus | null, now: Date): YourConnection {
  const plaid = row.providerId === "plaid";
  const kind: ConnectionKind = plaid ? "Bank" : row.capability === "AccountingSystem" ? "Accounting system" : row.capability === "Data" ? "Market data" : "Broker";
  const expiry = expiryOf(READ_SIGN_IN, robinhood?.expiresAt, now) ?? expiryOf("Rotation due", row.rotationDueAt, now);
  const unknown = "Not known from saved credentials";
  return {
    id: `credentials:${row.providerId}`, name: row.displayName, kind,
    accounts: plaid ? "No bank linked yet" : maskedAccounts([row.externalAccountId]),
    read: { can: NOT_REPORTED, allowed: unknown },
    trade: kind === "Broker" ? { can: NOT_REPORTED, allowed: unknown } : NO_TRADING,
    lastGoodSync: null, syncNote: NOT_REPORTED,
    expiry, ifItLapses: expiry?.label === READ_SIGN_IN ? READ_SIGN_IN_LAPSE : stops(row.affectedWorkflows),
    ...first(accessEnded(expiry), credentialCondition(row), expiryCondition(expiry), credentialsChecked(row)),
    editHref: plaid ? BANK_SETUP_ROUTE : settingsProviderSetupRoute(row.providerId), editLabel: plaid ? "Link a bank" : "Edit"
  };
}

// StatementFetchScheduleRunner writes the status text, and the host adds a note about earlier periods to
// it. Neither the note nor waiting for a ledger period is a failure; text it does not write counts as one.
const EARLIER_PERIOD_NOTE = /(The periods? ending|\d+ earlier period).*closed before a settled fetch/;

function scheduledStatement(schedule: StatementFetchSchedule): YourConnection {
  const result = schedule.lastRunStatus ?? "";
  const earlier = EARLIER_PERIOD_NOTE.exec(result);
  const waiting = result.startsWith("Waiting:");
  const failed = Boolean(result) && !waiting && earlier?.index !== 0 && !/^(Imported run|Duplicate:)/.test(result);
  const notes = [schedule.lastRunAtUtc ? null : "None recorded", earlier ? "An earlier period closed without a final statement. Review it" : null];
  const condition: Condition = !schedule.enabled ? { status: "Turned off", tone: "outline" }
    : failed ? { status: "Last attempt failed", tone: "danger" }
      : waiting ? { status: "Waiting for an open ledger period", tone: "warning" }
      : schedule.lastRunAtUtc ? { status: "Statement received", tone: "success" } : { status: "Not run yet", tone: "warning" };
  return {
    id: `schedule:${schedule.scheduleId}`, name: `${schedule.sourceInstitution} statements`, kind: "Scheduled statements",
    accounts: maskedAccounts([schedule.externalAccountId]),
    read: { can: "Can fetch statements", allowed: schedule.enabled ? `Yes, every ${formatCount(schedule.cadenceHours)} hours` : "No, turned off" },
    trade: NO_TRADING,
    // The host moves lastRunAtUtc only when a statement was accepted; a failed attempt leaves it.
    lastGoodSync: schedule.lastRunAtUtc, syncNote: notes.filter(Boolean).join(". ") || null,
    expiry: null, ifItLapses: "Stops: new statements for this account. You can still import a file.", ...condition,
    editHref: WORKSTATION_ROUTE_CATALOG.accountingStatementImport, editLabel: "Edit"
  };
}

const TONE_ORDER: Record<ConnectionTone, number> = { danger: 0, warning: 1, outline: 2, success: 3 };

/**
 * One row for each configured connection, those needing attention first. Providers nobody set up, and
 * free sources that need no setup, are left to the catalogue.
 */
export function buildYourConnections(sources: ConnectionSources, now: Date): YourConnection[] {
  const reports = sources.capabilities.value ?? [];
  const items = sources.bankItems.value ?? [];
  const families = new Set<string>();
  const robinhoodInUse = sources.robinhood.value && !["NotConfigured", "Disconnected"].includes(sources.robinhood.value.state) ? sources.robinhood.value : null;
  const robinhoodReports = reports.filter(report => !report.source && canonicalCredentialProviderFamily(report.providerFamilyId) === "robinhood");

  const routed = reports.filter(report => {
    const family = canonicalCredentialProviderFamily(report.providerFamilyId);
    // A linked manifest connection is the same relationship as the routed one it names.
    if (report.source && report.routingConnectionId && !report.linkTargetUnavailable) return false;
    if (!report.source) families.add(family);
    // The bank rows below are these logins, one per bank.
    return !(family === "plaid" && items.length > 0);
  }).map(report => routedConnection(report, sources, robinhoodReports.length === 1 && robinhoodReports[0] === report ? robinhoodInUse : null, now));

  const credentials = sources.credentials.value ?? [];
  const systems = (sources.accountingSystems.value ?? []).filter(system => system.connection?.hasLocalConfig || system.connection?.hasRefreshToken);
  for (const system of systems) families.add(canonicalCredentialProviderFamily(system.providerId));
  if (items.length) families.add("plaid");

  const saved = credentials
    .filter(row => !families.has(canonicalCredentialProviderFamily(row.providerId)) &&
      (!["NotRequired", "Missing"].includes(row.credentialState) || (row.providerId === "robinhood" && robinhoodInUse)))
    .map(row => savedCredentials(row, row.providerId === "robinhood" ? robinhoodInUse : null, now));

  return [
    ...routed,
    ...items.map(item => bankConnection(item, sources.bankAccounts.value, now)),
    ...systems.map(system => accountingConnection(system,
      credentials.find(row => canonicalCredentialProviderFamily(row.providerId) === canonicalCredentialProviderFamily(system.providerId)),
      sources.accountingImport.value, now)),
    ...saved,
    ...(sources.schedules.value ?? []).map(scheduledStatement)
  ].sort((left, right) => TONE_ORDER[left.tone] - TONE_ORDER[right.tone] || left.name.localeCompare(right.name));
}
