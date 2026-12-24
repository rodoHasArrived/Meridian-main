import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as noticeApi from "@/lib/api/exercise-notices.api";
import type { CashFlowExerciseEligibility, ContractualExerciseEntry } from "@/types/contractual-cash-flow.types";
import type { ExerciseNotice, ExerciseNoticeWatch } from "@/types/exercise-notices.types";
import { ExerciseNoticesPanel } from "./exercise-notices-panel";
import { checkNoticeAgainstTerms, cutoffCovering, sameDecimal } from "./exercise-notices.view-model";

vi.mock("@/lib/api/exercise-notices.api", () => ({
  listExerciseNotices: vi.fn(), getExerciseNoticeWindows: vi.fn(), recordExerciseNotice: vi.fn(), decideExerciseNotice: vi.fn()
}));

const api = vi.mocked(noticeApi);
const eligibility: CashFlowExerciseEligibility[] = [{ side: "Call", entryStartDate: "2027-01-15", streamId: "main", windowEnd: "2027-01-15", style: "European", dates: ["2027-01-15"], businessDayCalendarId: null }];
const entries: ContractualExerciseEntry[] = [{ side: "Call", startDate: "2027-01-15", streamId: "main", cleanPrice: 101 }];
const notice: ExerciseNotice = {
  noticeId: "n-1", securityId: "sec-1", streamId: "main", side: "Call", noticeDate: "2026-12-01", exerciseDate: "2027-01-15", price: 101, amount: null,
  sourceDocumentSha256: "a".repeat(64), receivedDate: "2026-12-02", sourceReference: "Trustee notice 14", recordedBy: "maker", recordedAtUtc: "2026-12-02T09:00:00Z",
  approvalState: "Recorded", decidedBy: null, decidedAtUtc: null, decisionReason: null
};
const watch: ExerciseNoticeWatch = {
  securityId: "sec-1", asOf: "2026-12-20", horizonDays: 366, blockers: [],
  windows: [{ kind: "Call", exerciseDate: "2027-01-15", redemptionPrice: 101, earliestNoticeDate: "2026-11-16", latestNoticeDate: "2026-12-16", status: "DeadlineElapsed", daysToDeadline: -4 }]
};
const refusal = (status: number, detail?: string) => new ApiError({ path: "/notices", status, detail });

const panel = (props: Partial<Parameters<typeof ExerciseNoticesPanel>[0]> = {}) =>
  <ExerciseNoticesPanel securityId="sec-1" subjectLabel="ACME 5 2030" eligibility={eligibility} entries={entries} onUse={vi.fn()} {...props} />;

beforeEach(() => {
  api.listExerciseNotices.mockResolvedValue([]);
  api.getExerciseNoticeWindows.mockResolvedValue(watch);
});
afterEach(() => vi.resetAllMocks());

function fillForm() {
  fireEvent.change(screen.getByLabelText("Notice date stated"), { target: { value: "2026-12-01" } });
  fireEvent.change(screen.getByLabelText("Date received"), { target: { value: "2026-12-02" } });
  fireEvent.change(screen.getByLabelText("Price stated (per 100)"), { target: { value: "101" } });
}

describe("ExerciseNoticesPanel", () => {
  it("records a notice from its document, resends the same identity after a lost response, and says who acts next", async () => {
    api.recordExerciseNotice.mockRejectedValueOnce(new TypeError("Failed to fetch")).mockResolvedValue(notice);
    const { container } = render(panel());
    expect(await screen.findByText(/Deadline passed, notice due by 2026-12-16\. No notice recorded/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Record a notice" }));
    fillForm();
    fireEvent.click(screen.getByRole("button", { name: "Record notice" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("enter its 64-character SHA-256");
    expect(api.recordExerciseNotice).not.toHaveBeenCalled();

    const file = new File(["notice"], "notice.pdf");
    Object.defineProperty(file, "arrayBuffer", { value: async () => new TextEncoder().encode("notice").buffer });
    fireEvent.change(screen.getByLabelText("Source document"), { target: { files: [file] } });
    await waitFor(() => expect((screen.getByLabelText("Document SHA-256") as HTMLInputElement).value).toMatch(/^[0-9a-f]{64}$/));
    expect(screen.getByLabelText("Document reference")).toHaveValue("notice.pdf");
    expect((await axe(container)).violations).toEqual([]);

    fireEvent.click(screen.getByRole("button", { name: "Record notice" }));
    expect(await screen.findByText(/The outcome is unknown/)).toBeInTheDocument();
    expect(screen.getByLabelText("Price stated (per 100)")).toHaveValue("101");
    api.listExerciseNotices.mockResolvedValue([notice]);
    fireEvent.click(screen.getByRole("button", { name: "Record notice" }));
    expect(await screen.findByText(/Another operator must now approve or reject it/)).toBeInTheDocument();
    const [first, second] = api.recordExerciseNotice.mock.calls;
    expect(first[1]).toEqual(second[1]);
    expect(first[1]).toMatchObject({ side: "Call", streamId: "main", exerciseDate: "2027-01-15", price: "101", amount: null, sourceReference: "notice.pdf" });
    expect(screen.getByText("Waiting. Recorded by maker")).toBeInTheDocument();
  });

  it("needs a reason to reject, shows the server's refusal and keeps the reason written", async () => {
    api.listExerciseNotices.mockResolvedValue([notice]);
    api.decideExerciseNotice.mockRejectedValueOnce(refusal(409, "The recording actor cannot approve or reject their own notice."))
      .mockResolvedValue({ ...notice, approvalState: "Rejected", decidedBy: "checker", decidedAtUtc: "2026-12-03T09:00:00Z", decisionReason: "Wrong bond" });
    render(panel());
    fireEvent.click(await screen.findByRole("button", { name: "Decide call notice for 2027-01-15" }));
    const form = screen.getByRole("region", { name: "Decide call notice for 2027-01-15" });
    fireEvent.click(within(form).getByRole("button", { name: "Reject notice" }));
    expect(within(form).getByRole("alert")).toHaveTextContent("Give a reason");
    expect(api.decideExerciseNotice).not.toHaveBeenCalled();
    fireEvent.change(within(form).getByLabelText("Reason (required to reject)"), { target: { value: "Wrong bond" } });
    fireEvent.click(within(form).getByRole("button", { name: "Reject notice" }));
    await waitFor(() => expect(within(form).getByRole("alert")).toHaveTextContent("cannot approve or reject their own notice"));
    expect(within(form).getByLabelText("Reason (required to reject)")).toHaveValue("Wrong bond");
    fireEvent.click(within(form).getByRole("button", { name: "Reject notice" }));
    expect(await screen.findByText(/rejected\. The decision is final/)).toBeInTheDocument();
    expect(api.decideExerciseNotice).toHaveBeenLastCalledWith("sec-1", "n-1", { approve: false, reason: "Wrong bond" });
  });

  it("offers an approved notice to the scenario only when it matches the retained terms", async () => {
    const approved: ExerciseNotice = { ...notice, approvalState: "Approved", decidedBy: "checker", decidedAtUtc: "2026-12-03T09:00:00Z" };
    api.listExerciseNotices.mockResolvedValue([approved]);
    const onUse = vi.fn();
    const { rerender } = render(panel({ onUse, eligibility: [], entries: [] }));
    expect(await screen.findByText("Preview a scenario to compare")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Record a notice" })).toBeDisabled();
    rerender(panel({ onUse, entries: [{ ...entries[0], cleanPrice: 100 }] }));
    expect(screen.getByText(/The notice states 101; the retained terms state 100/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Use call notice/ })).not.toBeInTheDocument();
    rerender(panel({ onUse }));
    fireEvent.click(screen.getByRole("button", { name: "Use call notice for 2027-01-15 in the scenario" }));
    expect(onUse).toHaveBeenCalledWith(approved, eligibility[0]);
  });

  it("keeps a typed notice when a later preview has no exercise dates, and a written decision when a refresh fails", async () => {
    api.listExerciseNotices.mockResolvedValueOnce([notice]).mockRejectedValue(refusal(503));
    api.decideExerciseNotice.mockRejectedValue(refusal(503));
    const { rerender } = render(panel());
    await screen.findByText("Waiting. Recorded by maker");
    fireEvent.click(screen.getByRole("button", { name: "Record a notice" }));
    fillForm();
    rerender(panel({ eligibility: [], entries: [] }));
    expect(screen.getByLabelText("Price stated (per 100)")).toHaveValue("101");
    fireEvent.click(screen.getByRole("button", { name: "Decide call notice for 2027-01-15" }));
    const form = screen.getByRole("region", { name: "Decide call notice for 2027-01-15" });
    fireEvent.change(within(form).getByLabelText("Reason (required to reject)"), { target: { value: "Wrong bond" } });
    fireEvent.click(within(form).getByRole("button", { name: "Reject notice" }));
    fireEvent.click(await within(form).findByRole("button", { name: "Refresh notices" }));
    expect(await screen.findByText(/This list may be out of date/)).toBeInTheDocument();
    expect(within(form).getByLabelText("Reason (required to reject)")).toHaveValue("Wrong bond");
  });

  it("reports an unreadable list instead of an empty one, and stays out of the way of securities without exercise rights", async () => {
    api.listExerciseNotices.mockRejectedValueOnce(refusal(503));
    const { unmount } = render(panel());
    expect(await screen.findByText("Exercise notices unavailable")).toBeInTheDocument();
    expect(screen.queryByText("No exercise notice is recorded for this security.")).not.toBeInTheDocument();
    expect(await screen.findByText(/Notices not read/)).toBeInTheDocument();
    unmount();

    api.getExerciseNoticeWindows.mockResolvedValue({ ...watch, windows: [], blockers: [{ code: "UnsupportedAssetClass", reason: "No schedule." }] });
    const { container } = render(panel({ eligibility: [], entries: [] }));
    await waitFor(() => expect(container).toBeEmptyDOMElement());
  });
});

describe("exercise notice checks", () => {
  it("compares decimals exactly and rounds a cutoff up to cover the approval", () => {
    expect(sameDecimal("101.00", 101)).toBe(true);
    expect(sameDecimal("101.0000000000000000001", "101")).toBe(false);
    expect(cutoffCovering("2026-12-03T09:00:00Z")).toBe("2026-12-03T09:00:00");
    expect(cutoffCovering("2026-12-03T09:00:00.2500000+00:00")).toBe("2026-12-03T09:00:01");
    expect(cutoffCovering("2026-12-03T09:00:00.0000001+00:00")).toBe("2026-12-03T09:00:01");
  });

  it("explains a date outside the terms and a make-whole price", () => {
    expect(checkNoticeAgainstTerms({ ...notice, exerciseDate: "2027-02-01" }, eligibility, entries)).toMatchObject({ status: "differs", reason: expect.stringContaining("no call on 2027-02-01") });
    expect(checkNoticeAgainstTerms(notice, eligibility, [{ ...entries[0], makeWhole: {} }])).toMatchObject({ status: "differs", reason: expect.stringContaining("make-whole") });
    expect(checkNoticeAgainstTerms(notice, eligibility, [{ ...entries[0], partialRedemption: "ByLot" }])).toMatchObject({ status: "differs", reason: expect.stringContaining("selected lots") });
  });

  it("explains a notice given outside the contract's notice period", () => {
    const calendar = [{ ...entries[0], minimumNoticeDays: 30, maximumNoticeDays: 60, noticeDayType: "Calendar" }];
    expect(checkNoticeAgainstTerms(notice, eligibility, calendar).status).toBe("matches");
    expect(checkNoticeAgainstTerms({ ...notice, noticeDate: "2026-12-17" }, eligibility, calendar)).toMatchObject({ reason: expect.stringContaining("by 2026-12-16") });
    expect(checkNoticeAgainstTerms({ ...notice, noticeDate: "2026-11-15" }, eligibility, calendar)).toMatchObject({ reason: expect.stringContaining("from 2026-11-16") });
    expect(checkNoticeAgainstTerms({ ...notice, noticeDate: "2026-12-20" }, eligibility, entries, watch.windows)).toMatchObject({ reason: expect.stringContaining("by 2026-12-16") });
  });
});
