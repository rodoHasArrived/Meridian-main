import { screen, within, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { ToastProvider } from "@/components/ui/toast";
import { apiGetJson, getJson, postJson } from "@/lib/api";
import { renderWithRouter } from "@/test/render";
import type { SourceAgreementResponse } from "@/types/source-agreement.types";
import { getRetainedDiscrepancies } from "@/lib/api/retained-discrepancies.api";
import { DataQualityRegion } from "./data-screen.data-regions";
import type { DataQualityPanelModel } from "./data-screen.data-quality.view-model";

vi.mock("@/lib/api", async () => ({ ...await vi.importActual("@/lib/api"), apiGetJson: vi.fn(), getJson: vi.fn(), postJson: vi.fn() }));
// The persisted-agreement ribbon reads its own endpoint; these tests pin the live source-agreement read.
vi.mock("@/lib/api/retained-discrepancies.api", async () => ({
  ...await vi.importActual("@/lib/api/retained-discrepancies.api"),
  getRetainedDiscrepancies: vi.fn()
}));

const from = "2026-07-02T00:02:00+02:00";
const gap = { symbol: "ABC", gapId: "g1", eventType: "Quote", from, to: "2026-07-02T00:03:00+02:00", provider: "North",
  severity: "Warning", estimatedMissingEvents: 5, status: "Open" as const, canBackfill: true, disabledReason: null };
const difference = { observedAt: "2026-07-01T22:02:01Z", field: "BidPrice", provider1: "North", provider2: "South",
  value1: "98.0000", value2: "100.0000", absoluteDifference: 2, relativeDifferencePercent: 2, tolerancePercent: 0.5,
  informational: false, severity: "Warning" };
const answer: SourceAgreementResponse = {
  symbol: "ABC", utcDate: "2026-07-01", eventType: "Quote", status: "disagreement-recorded", statusExplanation: "Three recorded alerts.",
  comparisonsPerformed: 30, alertingDisagreementCount: 3, informationalDifferenceCount: 0, disagreementsReturned: 3,
  providers: ["North", "South", "West"].map(provider => ({ provider, observationCount: 10, firstObservedAt: from,
    lastObservedAt: gap.to, observedSpanSeconds: 60, intervalsOverGapThreshold: 0 })),
  disagreements: [difference, { ...difference, provider1: "South", provider2: "North", field: "AskPrice", tolerancePercent: null },
    { ...difference, provider2: "West" }],
  method: { comparisonWindowSeconds: 5, gapThresholdSeconds: 60, retentionDays: 7, priceTolerancePercent: 1, quoteTolerancePercent: 1,
    volumeTolerancePercent: 10, volumeMode: "Alert", retention: "Cleared on restart." },
  comparedAt: "2026-07-02T00:00:00Z"
};

async function open(kind: "gap" | "anomaly") {
  const model = { scoreCards: [], symbols: [{ symbol: "ABC", components: [], providerFreshness: [], issues: [], openGaps: [gap] }],
    unacknowledgedAnomalies: [{ symbol: "ABC", id: "a1", timestamp: from, type: 1, description: "Unusual price" }] } as unknown as DataQualityPanelModel;
  const mutate = vi.fn();
  renderWithRouter(<ToastProvider><DataQualityRegion panel={{ model, error: null, loading: false, refresh: vi.fn() }}
    onBackfillSymbol={mutate} actionApi={{ remediateQualityGap: mutate, acknowledgeAnomaly: mutate }} /></ToastProvider>);
  const user = userEvent.setup();
  if (kind === "gap") await user.click(screen.getByText("ABC", { selector: "summary span" }));
  const trigger = screen.getByRole("button", { name: kind === "gap" ? /ABC quality gap/ : /ABC anomaly/ });
  trigger.focus();
  await user.keyboard("{Enter}");
  await user.click(await screen.findByRole("menuitem", { name: "Compare across providers" }));
  const dialog = await screen.findByRole("dialog", { name: "Compare providers · ABC" });
  return { dialog, user, trigger, mutate };
}

describe("Data quality comparison", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(apiGetJson).mockReset();
    vi.mocked(getJson).mockResolvedValue([]);
    vi.mocked(getRetainedDiscrepancies).mockImplementation(async (symbol, utcDate) => ({
      symbol, utcDate, records: [], truncated: false, limit: 2000, retentionDays: 7, retentionEnabled: true
    }));
  });

  const inputs = {
    triggerProvider: "West", firstAt: "2026-07-01T22:01:59.9999999Z", secondAt: "2026-07-01T22:02:00Z",
    firstValue: "98.000000000000000001", secondValue: "100", absoluteDifference: "1.999999999999999999", separationMilliseconds: "0.0001"
  };

  it("separates third-source checks, same times and legacy evidence and returns focus without another read", async () => {
    vi.mocked(apiGetJson).mockResolvedValue({ ...answer, disagreements: [
      { ...difference, inputs }, { ...difference, inputs: { ...inputs, firstAt: inputs.secondAt, triggerProvider: "South", separationMilliseconds: "0" } },
      difference
    ] });
    const { dialog, user, mutate } = await open("gap");
    const filter = await screen.findByRole("combobox", { name: "Observation inputs" });
    await user.selectOptions(filter, "third");
    expect(screen.getByText(/1 of 3 returned/)).toBeVisible();
    const button = screen.getByRole("button", { name: /Inspect 0.0001 ms/ });
    button.focus();
    await user.keyboard("{Enter}");
    const panel = screen.getByRole("region", { name: "Observation inputs" });
    expect(within(panel).getByRole("heading")).toHaveFocus();
    expect(panel).toHaveTextContent("Triggered by West");
    expect(panel).toHaveTextContent("98.000000000000000001");
    expect(panel).toHaveTextContent("1.999999999999999999");
    expect(panel).toHaveTextContent("22:01:59.9999999 UTC");
    expect((await axe(dialog)).violations).toEqual([]);
    await user.click(within(panel).getByRole("button", { name: "Back to difference" }));
    expect(button).toHaveFocus();
    await user.selectOptions(filter, "same");
    await user.click(screen.getByRole("button", { name: /Inspect 0 ms/ }));
    expect(screen.getByText(/Triggered by South/)).toBeVisible();
    await user.selectOptions(filter, "missing");
    expect(screen.queryByRole("region", { name: "Observation inputs" })).toBeNull();
    expect(screen.getByText(/1 of 3 returned/)).toBeVisible();
    expect(screen.queryByRole("button", { name: /^Inspect / })).toBeNull();
    await user.click(screen.getByText("Clear filters"));
    expect(screen.getByText(/3 of 3 returned/)).toBeVisible();
    expect(apiGetJson).toHaveBeenCalledTimes(1);
    expect(mutate).not.toHaveBeenCalled();
  });

  it.each(["invalid", "2026-06-30T23:59:59Z", "2026-07-01T12:00:00"])("rejects a bad trigger %s without hourly metadata", async observedAt => {
    vi.mocked(apiGetJson).mockResolvedValue({ ...answer, disagreements: answer.disagreements.map(row => ({ ...row, inputs, observedAt })) });
    await open("gap");
    expect(await screen.findByRole("alert")).toHaveTextContent("incomplete observation inputs");
    expect(screen.queryByRole("button", { name: /^Inspect / })).toBeNull();
  });

  it("rejects partial input evidence and retries without falling back to rounded values", async () => {
    vi.mocked(apiGetJson).mockResolvedValueOnce({ ...answer, disagreements: answer.disagreements.map(row =>
      ({ ...row, inputs: { ...inputs, firstAt: null } })) }).mockResolvedValue(answer);
    const { user } = await open("gap");
    expect(await screen.findByRole("alert")).toHaveTextContent("incomplete observation inputs");
    expect(screen.queryByText(/North 98/)).toBeNull();
    await user.click(screen.getByRole("button", { name: "Retry" }));
    expect(await screen.findByText(/rounded to four places/)).toBeVisible();
  });

  it("queries the UTC gap day, groups both directions, preserves recorded thresholds and returns without mutation", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(answer);
    const { dialog, user, trigger, mutate } = await open("gap");
    await screen.findByText("Disagreement recorded");
    expect(apiGetJson).toHaveBeenCalledWith("/api/quality/source-agreement/ABC?date=2026-07-01&eventType=Quote",
      expect.objectContaining({ allowDevelopmentFallback: false, signal: expect.any(AbortSignal) }));
    const pair = screen.getByRole("combobox", { name: "Provider pair" });
    await user.selectOptions(pair, "North ↔ South (2)");
    const table = screen.getByRole("table", { name: "Differences recorded between providers" });
    expect(table).not.toHaveTextContent("West");
    expect(within(table).getByRole("row", { name: /Bid/ })).toHaveTextContent("4.0×");
    await user.selectOptions(screen.getByRole("combobox", { name: "Observation field" }), "AskPrice");
    expect(table).not.toHaveTextContent("4.0×");
    expect(screen.getByText(/1 of 3 returned/)).toBeVisible();
    await user.click(screen.getByText("Clear filters"));
    expect(table).toHaveTextContent("West");
    expect((await axe(dialog)).violations).toEqual([]);
    await user.keyboard("{Escape}");
    await waitFor(() => expect(trigger).toHaveFocus());
    expect(mutate).not.toHaveBeenCalled();
    expect(apiGetJson).toHaveBeenCalledTimes(1);
  });

  it("requires an anomaly event choice, rejects a wrong scope and retries the same read", async () => {
    vi.mocked(apiGetJson).mockResolvedValueOnce({ ...answer, symbol: "OTHER" }).mockResolvedValue(answer);
    const { user } = await open("anomaly");
    expect(apiGetJson).not.toHaveBeenCalled();
    await user.selectOptions(screen.getByRole("combobox", { name: "Event type" }), "Quote");
    expect(await screen.findByRole("alert")).toHaveTextContent("different symbol");
    await user.click(screen.getByRole("button", { name: "Retry" }));
    await screen.findByText("Cleared on restart.", { exact: false });
    expect(apiGetJson).toHaveBeenCalledTimes(2);
  });

  it("aborts a superseded read and keeps no observations distinct from agreement", async () => {
    vi.mocked(apiGetJson).mockImplementationOnce(() => new Promise(() => {})).mockResolvedValue({
      ...answer, status: "no-observations", eventType: "Trade", providers: [], comparisonsPerformed: 0,
      disagreementsReturned: 0, alertingDisagreementCount: 0, disagreements: [], statusExplanation: "No trades retained."
    });
    const { user } = await open("gap");
    await user.selectOptions(screen.getByRole("combobox", { name: "Event type" }), "Trade");
    expect(vi.mocked(apiGetJson).mock.calls[0][1]?.signal?.aborted).toBe(true);
    expect(await screen.findByText("No trades retained.")).toBeVisible();
    expect(screen.queryByText("Within tolerance")).toBeNull();
  });

  it("restores personal filters without widening an unavailable pair or reloading the source", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(answer);
    const filters = { pair: '["Missing","North"]', field: "BidPrice", alertsOnly: "true" };
    const view = { viewId: "v1", label: "Bids", columnIds: ["time", "first", "second"], searchText: "", density: "compact", filters };
    vi.mocked(getJson).mockResolvedValue([view]);
    vi.mocked(postJson).mockResolvedValue({ ...view, label: "New bids", viewId: "v2" });
    const { user } = await open("gap");
    const actions = await screen.findByLabelText("Differences recorded between providers more table actions");
    await user.click(actions);
    await user.selectOptions(screen.getAllByLabelText("Saved views").at(-1)!, "v1");
    expect(screen.getByText(/0 of 3 returned/)).toBeVisible();
    expect(screen.getByText("Saved pair unavailable")).toBeInTheDocument();
    await user.clear(screen.getAllByLabelText("View name").at(-1)!);
    await user.type(screen.getAllByLabelText("View name").at(-1)!, "New bids");
    await user.click(screen.getAllByText("Save to my account").at(-1)!);
    expect(postJson).toHaveBeenCalledWith(expect.stringContaining("instrument-dossier-source-disagreements/views"),
      expect.objectContaining({ filters }), expect.anything());
    expect(getJson).toHaveBeenCalledTimes(2);
    expect(apiGetJson).toHaveBeenCalledTimes(1);
  });

  it("preserves a capped set of simultaneous informational differences without declaring agreement", async () => {
    vi.mocked(apiGetJson).mockResolvedValue({ ...answer, eventType: "Trade", status: "within-tolerance",
      statusExplanation: "No difference above tolerance.", alertingDisagreementCount: 0, informationalDifferenceCount: 300,
      comparisonsPerformed: 500, disagreementsReturned: 250,
      disagreements: Array.from({ length: 250 }, () => ({ ...difference, field: "Volume", informational: true })) });
    const { user } = await open("anomaly");
    await user.selectOptions(screen.getByRole("combobox", { name: "Event type" }), "Trade");
    expect(await screen.findByText("No alerting differences")).toBeInTheDocument();
    expect(screen.queryByText("No difference above tolerance.")).toBeNull();
    expect(screen.getByText(/Showing 250 of 300/)).toBeVisible();
    expect(screen.getByText(/250 of 250 returned/)).toBeVisible();
    await user.click(screen.getByLabelText("Alerts only"));
    expect(screen.getByText(/0 of 250 returned/)).toBeVisible();
    expect(screen.getByText("No alerting differences")).toBeVisible();
  });

  it("finds an earlier trigger outside the day sample, keeps filters and returns without mutation", async () => {
    const hours = [{ utcHour: 22, alertCount: 0, informationalCount: 1 }, { utcHour: 23, alertCount: 250, informationalCount: 0 }];
    const late = { ...difference, observedAt: "2026-07-01T23:02:01Z" };
    const day = { ...answer, hours, alertingDisagreementCount: 250, informationalDifferenceCount: 1,
      comparisonsPerformed: 300, disagreementsReturned: 250, disagreements: Array(250).fill(late) };
    const early = { ...difference, informational: true, observedAt: "2026-07-02T00:02:01.1234567+02:00" };
    vi.mocked(apiGetJson).mockResolvedValueOnce(day).mockResolvedValueOnce({ ...day, utcHour: 22,
      disagreementsReturned: 1, disagreements: [early] }).mockResolvedValue(day);
    const { user, dialog, mutate } = await open("gap");
    const button = await screen.findByRole("button", { name: /22:00 UTC · Exception start.*Alerts 0.*Info 1/ });
    expect(screen.getByText(/Showing 250 of 251/)).toBeVisible();
    await user.click(screen.getByLabelText("Alerts only"));
    button.focus();
    await user.keyboard("{Enter}");
    await screen.findByRole("button", { name: "Return to full day" });
    expect(apiGetJson).toHaveBeenLastCalledWith("/api/quality/source-agreement/ABC?date=2026-07-01&eventType=Quote&utcHour=22", expect.anything());
    expect(screen.getByText(/0 of 1 returned/)).toBeVisible();
    expect(screen.getByLabelText("Alerts only")).toBeChecked();
    await user.click(screen.getByText("Clear filters"));
    expect(screen.getByText("22:02:01.1234567 UTC")).toBeVisible();
    expect(screen.queryByText(/Showing 1 of 251/)).toBeNull();
    expect((await axe(dialog)).violations).toEqual([]);
    await user.click(screen.getByRole("button", { name: "Return to full day" }));
    expect(await screen.findByText(/Showing 250 of 251/)).toBeVisible();
    expect(mutate).not.toHaveBeenCalled();
  });

  it("rejects a silently ignored hour, retries the same scope and distinguishes absence from agreement", async () => {
    const day = { ...answer, hours: [{ utcHour: 23, alertCount: 3, informationalCount: 0 }],
      disagreements: answer.disagreements.map(row => ({ ...row, observedAt: "2026-07-01T23:01:00Z" })) };
    vi.mocked(apiGetJson).mockResolvedValueOnce(day).mockResolvedValueOnce(day)
      .mockResolvedValue({ ...day, utcHour: 22, disagreements: [], disagreementsReturned: 0 });
    const { user } = await open("gap");
    await user.click(await screen.findByRole("button", { name: /Exception start/ }));
    expect(await screen.findByRole("alert")).toHaveTextContent("did not confirm");
    expect(screen.queryByRole("table")).toBeNull();
    await user.click(screen.getByText("Retry"));
    expect(await screen.findByText(/No retained differences in the hour/)).toBeVisible();
    expect(screen.getByText("Disagreement recorded")).toBeVisible();
    expect(apiGetJson).toHaveBeenLastCalledWith(expect.stringContaining("utcHour=22"), expect.anything());
  });

  it("does not infer agreement when comparisons outlive the retained detail", async () => {
    vi.mocked(apiGetJson).mockResolvedValue({ ...answer, status: "within-tolerance",
      statusExplanation: "No alerting differences remain in memory.", hours: [], disagreements: [],
      disagreementsReturned: 0, alertingDisagreementCount: 0 });
    await open("gap");
    expect(await screen.findByText("No retained alerts")).toBeVisible();
    expect(screen.queryByText("Within tolerance")).toBeNull();
    expect(screen.queryByRole("button", { name: /Exception start/ })).toBeNull();
  });

  it.each([
    { hours: [{ utcHour: 22, alertCount: 2, informationalCount: 0 }] },
    { hours: [{ utcHour: 21, alertCount: 3, informationalCount: 0 }] },
    { hours: [{ utcHour: 22, alertCount: 3, informationalCount: 0 }], utcHour: 22 },
    { disagreementsReturned: 4 },
    { alertingDisagreementCount: 0 },
    { disagreements: [{ ...difference, informational: undefined }], disagreementsReturned: 1 }
  ])("refuses incomplete or contradictory host evidence %j", async patch => {
    vi.mocked(apiGetJson).mockResolvedValue({ ...answer, ...patch });
    await open("gap");
    expect(await screen.findByRole("alert")).toHaveTextContent("Nothing is inferred");
    expect(screen.queryByRole("table")).toBeNull();
  });
});

describe("Persisted provider agreement ribbon", () => {
  const record = { symbol: "ABC", eventType: "Quote", field: "BidPrice", discrepancyType: "BidPriceDifference", provider1: "North",
    provider2: "South", value1: "98", value2: "100", relativeDifferencePercent: 2, tolerancePercent: 0.5, assetClass: null,
    isInformational: false, severity: "High", observedAt: "2026-07-01T22:02:01Z" };

  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(apiGetJson).mockResolvedValue(answer);
    vi.mocked(getJson).mockResolvedValue([]);
  });

  it("marks hours with retained disagreement and never calls the rest agreement", async () => {
    vi.mocked(getRetainedDiscrepancies).mockResolvedValue({ symbol: "ABC", utcDate: "2026-07-01", truncated: false, limit: 2000,
      retentionDays: 7, retentionEnabled: true,
      records: [record, { ...record, observedAt: "2026-07-01T22:40:00Z" }, { ...record, isInformational: true, observedAt: "2026-07-01T03:00:00Z" }] });
    const { dialog } = await open("gap");
    const ribbon = await within(dialog).findByRole("region", { name: "Retained provider agreement by UTC hour" });
    await waitFor(() => expect(ribbon).toHaveAttribute("aria-busy", "false"));
    expect(getRetainedDiscrepancies).toHaveBeenCalledWith("ABC", "2026-07-01", expect.objectContaining({ signal: expect.any(AbortSignal) }));
    const hours = within(ribbon).getAllByRole("listitem");
    expect(hours).toHaveLength(24);
    expect(hours[22]).toHaveAttribute("data-state", "disagreement");
    expect(hours[22]).toHaveAccessibleName("22:00 UTC: 2 beyond tolerance, 0 informational");
    expect(hours[3]).toHaveAttribute("data-state", "informational");
    expect(hours[0]).toHaveAccessibleName("00:00 UTC: no retained disagreement");
    expect(ribbon).toHaveTextContent("2 retained disagreements beyond tolerance across 1 hour.");
    expect(ribbon).toHaveTextContent("they do not prove agreement");
    expect((await axe(dialog)).violations).toEqual([]);
  });

  it("draws hours the host never covered as not covered and says what it lost", async () => {
    vi.mocked(getRetainedDiscrepancies).mockResolvedValue({ symbol: "ABC", utcDate: "2026-07-01", truncated: false, limit: 2000,
      retentionDays: 7, retentionEnabled: true, records: [record],
      coverage: { known: true, firstCoveredAt: "2026-07-01T21:30:00Z", lastCoveredAt: "2026-07-01T23:00:00Z",
        intervals: [{ from: "2026-07-01T21:30:00Z", to: "2026-07-01T23:00:00Z" }], droppedCount: 2, droppedHoursUtc: [22],
        dayCapReached: false, dayCapReachedAt: null } });
    const { dialog } = await open("gap");
    const ribbon = await within(dialog).findByRole("region", { name: "Retained provider agreement by UTC hour" });
    await waitFor(() => expect(ribbon).toHaveAttribute("aria-busy", "false"));
    const hours = within(ribbon).getAllByRole("listitem");
    expect(hours[0]).toHaveAttribute("data-state", "uncovered");
    expect(hours[0]).toHaveAccessibleName("00:00 UTC: not covered");
    expect(hours[21]).toHaveAccessibleName("21:00 UTC: partly covered, no retained disagreement while covered");
    expect(hours[22]).toHaveAccessibleName("22:00 UTC: 1 beyond tolerance, 0 informational; discrepancies were also dropped");
    expect(hours[23]).toHaveAttribute("data-state", "uncovered");
    expect(ribbon).toHaveTextContent("Retained from 21:30 UTC to 23:00 UTC; 22 hours were not covered.");
    expect(ribbon).toHaveTextContent("2 discrepancies were dropped");
    expect((await axe(dialog)).violations).toEqual([]);
  });

  it("draws hours after a truncated response as not shown instead of clean", async () => {
    vi.mocked(getRetainedDiscrepancies).mockResolvedValue({ symbol: "ABC", utcDate: "2026-07-01", truncated: true, limit: 2,
      retentionDays: 7, retentionEnabled: true,
      records: [{ ...record, observedAt: "2026-07-01T13:40:00Z" }, { ...record, observedAt: "2026-07-01T14:05:00Z" }],
      coverage: { known: true, firstCoveredAt: "2026-07-01T00:00:00Z", lastCoveredAt: "2026-07-02T00:00:00Z",
        intervals: [{ from: "2026-07-01T00:00:00Z", to: "2026-07-02T00:00:00Z" }], droppedCount: 0, droppedHoursUtc: [],
        dayCapReached: false, dayCapReachedAt: null } });
    const { dialog } = await open("gap");
    const ribbon = await within(dialog).findByRole("region", { name: "Retained provider agreement by UTC hour" });
    await waitFor(() => expect(ribbon).toHaveAttribute("aria-busy", "false"));
    const hours = within(ribbon).getAllByRole("listitem");
    expect(hours[12]).toHaveAccessibleName("12:00 UTC: no retained disagreement");
    expect(hours[14]).toHaveAccessibleName("14:00 UTC: 1 beyond tolerance, 0 informational shown; more were retained but not returned");
    expect(hours[15]).toHaveAttribute("data-state", "truncated");
    expect(hours[15]).toHaveAccessibleName("15:00 UTC: records not shown (the response was truncated before this hour)");
    expect(ribbon).toHaveTextContent("Only the first 2 records were returned; 9 later hours are not shown, not clean.");
    expect((await axe(dialog)).violations).toEqual([]);
  });

  it("says when the host keeps no history and when the day was truncated", async () => {
    vi.mocked(getRetainedDiscrepancies).mockResolvedValueOnce({ symbol: "ABC", utcDate: "2026-07-01", records: [], truncated: false,
      limit: 2000, retentionDays: 0, retentionEnabled: false });
    const { dialog } = await open("gap");
    expect(await within(dialog).findByText(/does not retain provider discrepancies/)).toBeVisible();
    expect(within(dialog).queryByRole("listitem", { name: /UTC/ })).toBeNull();
  });

  it("keeps a failed history read inside the ribbon without hiding live comparison evidence", async () => {
    vi.mocked(getRetainedDiscrepancies).mockRejectedValueOnce(new Error("The host answered for a different symbol or day."));
    const { dialog } = await open("gap");
    const ribbon = await within(dialog).findByRole("region", { name: "Retained provider agreement by UTC hour" });
    expect(await within(ribbon).findByText("The host answered for a different symbol or day.")).toBeVisible();
    expect(await within(dialog).findByRole("combobox", { name: "Observation inputs" })).toBeVisible();
  });
});
