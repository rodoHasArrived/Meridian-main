// @vitest-environment node
import { apiGetJson } from "@/lib/api";
import { agreementHours, getRetainedDiscrepancies, type RetainedProviderDiscrepancy } from "./retained-discrepancies.api";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn() }));
beforeEach(() => vi.resetAllMocks());

const record: RetainedProviderDiscrepancy = {
  symbol: "SPY", eventType: "Trade", field: "Price", discrepancyType: "PriceDifference", provider1: "alpaca", provider2: "polygon",
  value1: "100.0000", value2: "101.5000", relativeDifferencePercent: 1.48, tolerancePercent: 0.5, assetClass: null,
  isInformational: false, severity: "High", observedAt: "2026-12-01T15:29:57Z"
};
const day = { symbol: "SPY", utcDate: "2026-12-01", records: [record], truncated: false, limit: 2000, retentionDays: 7, retentionEnabled: true };

it("reads one symbol and UTC day without development fallback", async () => {
  vi.mocked(apiGetJson).mockResolvedValue(day);
  await expect(getRetainedDiscrepancies(" spy ", "2026-12-01")).resolves.toEqual(day);
  expect(apiGetJson).toHaveBeenCalledWith("/api/quality/comparison/retained/spy?date=2026-12-01",
    expect.objectContaining({ allowDevelopmentFallback: false }));
});

it.each([
  ["a different symbol", { ...day, symbol: "QQQ" }, "different symbol"],
  ["a different day", { ...day, utcDate: "2026-12-02" }, "different symbol or day"],
  ["records outside the day", { ...day, records: [{ ...record, observedAt: "2026-12-02T00:00:01Z" }] }, "conflict with the requested day"],
  ["a malformed record", { ...day, records: [{ ...record, isInformational: undefined }] }, "conflict with the requested day"],
  ["missing records", { ...day, records: undefined }, "incomplete"]
])("refuses %s", async (_case, response, message) => {
  vi.mocked(apiGetJson).mockResolvedValue(response);
  await expect(getRetainedDiscrepancies("SPY", "2026-12-01")).rejects.toThrow(message);
});

it("rejects a blank symbol or malformed day before asking the host", async () => {
  await expect(getRetainedDiscrepancies("  ", "2026-12-01")).rejects.toThrow("symbol is required");
  await expect(getRetainedDiscrepancies("SPY", "12/01/2026")).rejects.toThrow("yyyy-MM-dd");
  expect(apiGetJson).not.toHaveBeenCalled();
});

it("bins records into 24 UTC hours and leaves unretained hours as none, not agreement", () => {
  const hours = agreementHours([record, { ...record, observedAt: "2026-12-01T15:59:59Z" },
    { ...record, isInformational: true, observedAt: "2026-12-01T03:00:00Z" }]);
  expect(hours).toHaveLength(24);
  expect(hours[15]).toEqual({ utcHour: 15, state: "disagreement", alerts: 2, informational: 0 });
  expect(hours[3]).toEqual({ utcHour: 3, state: "informational", alerts: 0, informational: 1 });
  expect(hours.filter(hour => hour.state === "none")).toHaveLength(22);
});
