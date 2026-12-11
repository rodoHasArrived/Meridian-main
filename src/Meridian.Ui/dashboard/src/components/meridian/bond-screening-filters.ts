const FILTER_FIELDS = ["asOf", "knownAt", "issuer", "currency", "coupon", "from", "through", "callProtection", "agency", "ratings"] as const;

export type BondScreeningFilters = Record<typeof FILTER_FIELDS[number], string>;

export function defaultBondScreeningFilters(asOf: string, knownAtUtc?: string): BondScreeningFilters {
  const end = new Date(`${asOf}T00:00:00Z`);
  if (Number.isFinite(end.getTime())) end.setUTCFullYear(end.getUTCFullYear() + 30);
  return {
    asOf, knownAt: knownAtUtc?.replace(/Z$/, "") ?? "", issuer: "", currency: "", coupon: "", from: asOf,
    through: Number.isFinite(end.getTime()) ? end.toISOString().slice(0, 10) : "",
    callProtection: "", agency: "", ratings: ""
  };
}

function storageKey(scope: string) {
  return `meridian.workstation.bond-screen.v1:${scope}`;
}

export function readBondScreeningFilters(scope: string): BondScreeningFilters | null {
  const value: unknown = JSON.parse(window.localStorage.getItem(storageKey(scope)) ?? "null");
  if (value === null) return null;
  if (typeof value !== "object" || !FILTER_FIELDS.every((field) => typeof Reflect.get(value, field) === "string")) {
    throw new Error("Saved bond screening filters are invalid.");
  }
  return value as BondScreeningFilters;
}

export function saveBondScreeningFilters(scope: string, filters: BondScreeningFilters) {
  window.localStorage.setItem(storageKey(scope), JSON.stringify(filters));
}
