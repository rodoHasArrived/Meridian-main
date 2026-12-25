// @vitest-environment node
import { apiGetJson } from "@/lib/api";
import {
  agreementHours, getRetainedDiscrepancies, receivedAt, truncationHour, type RetainedDiscrepancyCoverage, type RetainedProviderDiscrepancy
} from "./retained-discrepancies.api";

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
  expect(hours[15]).toEqual({ utcHour: 15, state: "disagreement", alerts: 2, informational: 0, coverage: "unreported", dropped: false, truncation: "complete" });
  expect(hours[3]).toEqual({ utcHour: 3, state: "informational", alerts: 0, informational: 1, coverage: "unreported", dropped: false, truncation: "complete" });
  expect(hours.filter(hour => hour.state === "none")).toHaveLength(22);
});

it("files records by receipt time, falling back to event time for records retained before it was stamped", async () => {
  // Provider clock a day behind; the host received it on the requested day.
  const skewed = { ...record, observedAt: "2026-11-30T23:58:00Z", recordedAt: "2026-12-01T00:01:00Z" };
  vi.mocked(apiGetJson).mockResolvedValue({ ...day, records: [skewed, record] });
  await expect(getRetainedDiscrepancies("SPY", "2026-12-01")).resolves.toMatchObject({ records: [skewed, record] });
  expect(agreementHours([skewed, record])[0].alerts).toBe(1);
  expect(receivedAt(record)).toBe(record.observedAt);

  vi.mocked(apiGetJson).mockResolvedValue({ ...day, records: [{ ...record, recordedAt: "2026-12-02T00:00:01Z" }] });
  await expect(getRetainedDiscrepancies("SPY", "2026-12-01")).rejects.toThrow("conflict with the requested day");
});

it.each([
  ["unparseable intervals", { intervals: [{ from: "soon", to: "later" }] }],
  ["an empty day-cap instant", { dayCapReachedAt: "" }],
  ["an unparseable first covered instant", { firstCoveredAt: "yesterday" }],
  ["a non-string last covered instant", { lastCoveredAt: 5 }],
  ["a missing dropped count", { droppedCount: undefined }],
  ["a negative dropped count", { droppedCount: -1 }],
  ["an hour outside the day", { droppedHoursUtc: [24] }]
])("refuses coverage with %s", async (_case, change) => {
  vi.mocked(apiGetJson).mockResolvedValue({ ...day, coverage: { ...coverage, ...change } });
  await expect(getRetainedDiscrepancies("SPY", "2026-12-01")).rejects.toThrow("incomplete coverage");
});

it("accepts coverage whose optional instants are absent", async () => {
  const sparse = { ...coverage, firstCoveredAt: null, lastCoveredAt: undefined, dayCapReached: false, dayCapReachedAt: null };
  vi.mocked(apiGetJson).mockResolvedValue({ ...day, coverage: sparse });
  await expect(getRetainedDiscrepancies("SPY", "2026-12-01")).resolves.toMatchObject({ coverage: sparse });
});

const coverage: RetainedDiscrepancyCoverage = {
  known: true, firstCoveredAt: "2026-12-01T15:30:00Z", lastCoveredAt: "2026-12-01T21:00:00Z",
  intervals: [{ from: "2026-12-01T15:30:00Z", to: "2026-12-01T21:00:00Z" }],
  droppedCount: 4, droppedHoursUtc: [18], dayCapReached: true, dayCapReachedAt: "2026-12-01T20:30:00Z"
};

it("draws hours the store never covered as uncovered, and part-covered or lossy hours as partial", () => {
  const hours = agreementHours([{ ...record, observedAt: "2026-12-01T16:10:00Z" }], coverage, "2026-12-01");
  expect(hours.slice(0, 15).every(hour => hour.state === "uncovered" && hour.coverage === "uncovered")).toBe(true);
  expect(hours[15]).toMatchObject({ state: "partial", coverage: "partial" });
  expect(hours[16]).toMatchObject({ state: "disagreement", coverage: "full", alerts: 1 });
  expect(hours[17]).toMatchObject({ state: "none", coverage: "full" });
  expect(hours[18]).toMatchObject({ state: "partial", coverage: "partial" });
  expect(hours[19]).toMatchObject({ state: "none", coverage: "full" });
  // The day cap stopped retention at 20:30, so coverage ends there rather than at 21:00.
  expect(hours[20]).toMatchObject({ state: "partial", coverage: "partial" });
  expect(hours.slice(21).every(hour => hour.state === "uncovered")).toBe(true);
});

it("treats a day with no coverage record as uncovered, and an older host without coverage as before", () => {
  const unknown = { ...coverage, known: false, firstCoveredAt: null, lastCoveredAt: null, intervals: [], droppedHoursUtc: [] };
  const hours = agreementHours([record], unknown, "2026-12-01");
  expect(hours[15].state).toBe("disagreement");
  expect(hours.filter(hour => hour.state === "uncovered")).toHaveLength(23);
  expect(agreementHours([record]).filter(hour => hour.state === "none")).toHaveLength(23);
});

it("marks a dropped hour, so it is never read as clean even when nothing was retained in it", () => {
  const hours = agreementHours([], { ...coverage, dayCapReached: false, dayCapReachedAt: null }, "2026-12-01");
  expect(hours[18]).toMatchObject({ state: "partial", coverage: "partial", dropped: true });
  expect(hours[17]).toMatchObject({ state: "none", dropped: false });
});

it("marks hours after a truncated response as not shown, not as clean, even when they were fully covered", () => {
  const fullDay = { ...coverage, firstCoveredAt: "2026-12-01T00:00:00Z", lastCoveredAt: "2026-12-02T00:00:00Z",
    intervals: [{ from: "2026-12-01T00:00:00Z", to: "2026-12-02T00:00:00Z" }], droppedCount: 0, droppedHoursUtc: [],
    dayCapReached: false, dayCapReachedAt: null };
  const returned = [{ ...record, observedAt: "2026-12-01T13:40:00Z" }, { ...record, recordedAt: "2026-12-01T14:05:00Z" }];
  expect(truncationHour(returned)).toBe(14);

  const hours = agreementHours(returned, fullDay, "2026-12-01", true);
  expect(hours[12]).toMatchObject({ state: "none", truncation: "complete" });
  expect(hours[13]).toMatchObject({ state: "disagreement", truncation: "complete", alerts: 1 });
  expect(hours[14]).toMatchObject({ state: "disagreement", truncation: "cut", alerts: 1 });
  expect(hours.slice(15).every(hour => hour.state === "truncated" && hour.truncation === "hidden" && hour.coverage === "full")).toBe(true);
  // Not truncated: the same hours are clean.
  expect(agreementHours(returned, fullDay, "2026-12-01", false)[15].state).toBe("none");
  // Truncated before any record matched: nothing is shown for any hour.
  expect(agreementHours([], fullDay, "2026-12-01", true).every(hour => hour.state === "truncated")).toBe(true);
});
