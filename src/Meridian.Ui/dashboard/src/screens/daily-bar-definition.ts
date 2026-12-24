import { HISTORICAL_PRICE_BASES, type DailyBarRequest } from "@/lib/api/declarative-connectors.api";
import { statedCurrencyCode } from "@/lib/stated-currency";

export const barFields = ["date", "symbol", "currency", "open", "high", "low", "close", "volume"] as const;
export const maxPages = 10;

export function buildDailyBarDraft(data: FormData) {
  const read = (name: string) => String(data.get(name) ?? "").trim();
  const priceBasis = read("priceBasis");
  if (!HISTORICAL_PRICE_BASES.some(basis => basis === priceBasis)) {
    throw new Error("Choose the raw or adjusted price basis documented by the vendor.");
  }
  const symbol = read("symbol");
  const from = read("from");
  const to = read("to");
  const samplePages = data.getAll("page").map(String);
  if (!symbol || !from || !to || from > to) throw new Error("Enter a symbol and an ordered session range.");
  if (!samplePages.length || samplePages.length > maxPages || samplePages.some(page => !page.trim())) {
    throw new Error("Supply one to ten non-empty response pages.");
  }
  const connectorId = read("connectorId");
  const connectorVersion = read("version");
  const symbolCase = read("case");
  const unix = read("meaning") === "unixSeconds";
  const zone = read("zone");
  const cursorPath = read("cursor");
  const path = read("path");
  if (!path.includes("{{symbol}}")) throw new Error("Include {{symbol}} in the request path.");
  if (samplePages.length > 1 && !cursorPath) throw new Error("Enter a next cursor path for multiple pages.");
  const bearer = read("auth") === "bearer";
  const definition = {
    schemaVersion: 1, connectorId, connectorVersion, displayName: read("displayName"),
    transport: "rest", baseUrl: "https://" + read("host"),
    authentication: bearer ? { type: "bearer", secretReference: connectorId } : { type: "none" },
    symbol: { case: symbolCase },
    historicalBars: {
      method: "GET", path, query: { start: "{{startDate}}", end: "{{endDate}}" },
      rowsPath: read("rowsPath"),
      fields: Object.fromEntries(barFields.map(field => [field, read("field-" + field) || undefined])),
      pagination: cursorPath ? { type: "cursor", cursorPath, cursorParameter: "cursor", maxPages } : undefined,
      semantics: {
        interval: "daily", priceBasis, currency: statedCurrencyCode(read("currency")),
        timestampMeaning: read("meaning"),
        ...(unix ? { exchangeTimeZone: zone } : { dateFormat: "yyyy-MM-dd" })
      }
    }
  };
  const request: DailyBarRequest = { definition: JSON.stringify(definition), symbol, from, to, samplePages };
  return {
    request, bearer, connectorId, connectorVersion,
    mappedSymbol: symbolCase === "upper" ? symbol.toUpperCase() : symbolCase === "lower" ? symbol.toLowerCase() : symbol,
    session: unix ? `Unix seconds converted to session date in ${zone}` : "Session date (yyyy-MM-dd)"
  };
}
