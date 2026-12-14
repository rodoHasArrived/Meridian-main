import type { AppShellOperatingScopeInput } from "@/app-shell.operating-scope";

export const OPERATING_CONTEXT_STORAGE_KEY = "meridian.workstation.operatingContext.v1";

const OPERATING_SCOPE_STORAGE_FIELDS = [
  "entityId",
  "fundId",
  "symbol",
  "fundAccountId",
  "runId",
  "provider",
  "from",
  "to",
  "date",
  "asOf"
] as const satisfies readonly (keyof AppShellOperatingScopeInput)[];

type OperatingScopeStorageField = typeof OPERATING_SCOPE_STORAGE_FIELDS[number];

/** A cleared tab is a deliberate choice, even when an operator default also exists. */
export function hasExplicitlyClearedOperatingScope(): boolean {
  return typeof window !== "undefined" && readStorageItem(() => window.sessionStorage) === "{}";
}

/** Replace the entire period when a link specifies any part of a window. */
export function hasOperatingScopeWindow(scope: AppShellOperatingScopeInput): boolean {
  return Boolean(scope.from || scope.to || scope.date || scope.asOf);
}

/**
 * The operating scope is per tab (Phase 1, P2 step 1). Each tab keeps its own scope in
 * sessionStorage, so two tabs on different funds no longer overwrite each other. localStorage keeps
 * the last scope used in any tab, which is the starting scope for a new tab.
 *
 * A tab that cleared its scope stores an empty object rather than nothing, so a reload keeps it
 * unscoped instead of picking up another tab's last-used scope.
 */
export function readStoredOperatingScope(): AppShellOperatingScopeInput {
  if (typeof window === "undefined") {
    return {};
  }

  const tabScope = readStorageItem(() => window.sessionStorage);
  if (tabScope !== null) {
    return parseStoredOperatingScope(tabScope);
  }

  return parseStoredOperatingScope(readStorageItem(() => window.localStorage));
}

function readStorageItem(store: () => Storage): string | null {
  try {
    return store().getItem(OPERATING_CONTEXT_STORAGE_KEY);
  } catch {
    // Browser storage can be unavailable in private or locked-down contexts.
    return null;
  }
}

export function parseStoredOperatingScope(raw: string | null): AppShellOperatingScopeInput {
  if (!raw) {
    return {};
  }

  let parsed: unknown;
  try {
    parsed = raw.trim().startsWith("{") ? JSON.parse(raw) : raw;
  } catch {
    return {};
  }

  if (typeof parsed === "string") {
    const symbol = readStoredScopeString(parsed);
    return symbol ? { symbol } : {};
  }

  if (!isRecord(parsed)) {
    return {};
  }

  return compactOperatingScope(Object.fromEntries(
    OPERATING_SCOPE_STORAGE_FIELDS.map((field) => [field, readStoredScopeString(parsed[field])])
  ) as Record<OperatingScopeStorageField, string | null>);
}

export function writeStoredOperatingScope(scope: AppShellOperatingScopeInput) {
  if (typeof window === "undefined") {
    return;
  }

  const nextScope = compactOperatingScope(scope);
  const hasValues = hasOperatingScopeValues(nextScope);
  try {
    window.sessionStorage.setItem(OPERATING_CONTEXT_STORAGE_KEY, JSON.stringify(hasValues ? nextScope : {}));
  } catch {
    // Browser storage can be unavailable in private or locked-down contexts.
  }

  try {
    if (!hasValues) {
      window.localStorage.removeItem(OPERATING_CONTEXT_STORAGE_KEY);
      return;
    }

    window.localStorage.setItem(OPERATING_CONTEXT_STORAGE_KEY, JSON.stringify(nextScope));
  } catch {
    // Browser storage can be unavailable in private or locked-down contexts.
  }
}

export function mergeOperatingScopes(
  storedScope: AppShellOperatingScopeInput,
  routeScope: AppShellOperatingScopeInput
): AppShellOperatingScopeInput {
  const period = hasOperatingScopeWindow(routeScope) ? routeScope : storedScope;
  return compactOperatingScope({
    entityId: routeScope.entityId ?? storedScope.entityId ?? null,
    fundId: routeScope.fundId ?? storedScope.fundId ?? null,
    symbol: routeScope.symbol ?? storedScope.symbol ?? null,
    fundAccountId: routeScope.fundAccountId ?? storedScope.fundAccountId ?? null,
    runId: routeScope.runId ?? storedScope.runId ?? null,
    provider: routeScope.provider ?? storedScope.provider ?? null,
    from: period.from,
    to: period.to,
    date: period.date,
    asOf: period.asOf
  });
}

export function compactOperatingScope(scope: AppShellOperatingScopeInput): AppShellOperatingScopeInput {
  return {
    ...(scope.entityId ? { entityId: scope.entityId } : {}),
    ...(scope.fundId ? { fundId: scope.fundId } : {}),
    ...(scope.symbol ? { symbol: scope.symbol } : {}),
    ...(scope.fundAccountId ? { fundAccountId: scope.fundAccountId } : {}),
    ...(scope.runId ? { runId: scope.runId } : {}),
    ...(scope.provider ? { provider: scope.provider } : {}),
    ...(scope.from ? { from: scope.from } : {}),
    ...(scope.to ? { to: scope.to } : {}),
    ...(scope.date ? { date: scope.date } : {}),
    ...(scope.asOf ? { asOf: scope.asOf } : {})
  };
}

export function hasOperatingScopeValues(scope: AppShellOperatingScopeInput): boolean {
  return Boolean(
    scope.entityId
    || scope.fundId
    || scope.symbol
    || scope.fundAccountId
    || scope.runId
    || scope.provider
    || scope.from
    || scope.to
    || scope.date
    || scope.asOf
  );
}

export function operatingScopesEqual(left: AppShellOperatingScopeInput, right: AppShellOperatingScopeInput): boolean {
  const compactLeft = compactOperatingScope(left);
  const compactRight = compactOperatingScope(right);
  return JSON.stringify(compactLeft) === JSON.stringify(compactRight);
}

function readStoredScopeString(value: unknown): string | null {
  return typeof value === "string" && value.trim().length > 0 ? value : null;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === "object" && !Array.isArray(value);
}
