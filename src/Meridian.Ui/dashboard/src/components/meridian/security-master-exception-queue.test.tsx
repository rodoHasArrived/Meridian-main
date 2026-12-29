import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { renderWithRouter } from "@/test/render";
import type { SecurityMasterExceptionCaseQueueItem } from "@/lib/api/security-master-review-queues.api";
import { SecurityMasterExceptionQueuePanel } from "./security-master-exception-queue";

function item(caseId: string, title: string, slaBreached: boolean, securityId: string | null): SecurityMasterExceptionCaseQueueItem {
  return {
    row: {
      caseId,
      caseKey: `k-${caseId}`,
      category: "Conflict",
      ruleCode: "SM-CONFLICT",
      securityId,
      severity: "High",
      title,
      detail: "vendor-a and vendor-b disagree on the coupon.",
      status: "Open",
      assignee: null,
      openedAt: "2026-11-23T06:00:00Z",
      lastSeenAt: "2026-11-24T06:00:00Z",
      slaDueAt: "2026-11-24T12:00:00Z",
      closedAt: null,
      closedReason: null
    },
    slaBreached,
    ageHours: 30
  };
}

const breached = item("c1111111-1111-1111-1111-111111111111", "Conflicting coupon", true, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
const onTime = item("c2222222-2222-2222-2222-222222222222", "Ambiguous ticker", false, null);
const noSignedInUser = () => Promise.resolve(null);

describe("SecurityMasterExceptionQueuePanel", () => {
  it("links a missing-coupon finding (MA002) to the passport editor on the coupon field", async () => {
    const missingCoupon = item("c3333333-3333-3333-3333-333333333333", "Missing coupon", false, "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    missingCoupon.row.ruleCode = "MA002";
    renderWithRouter(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([missingCoupon, breached])} loadSignedInUser={noSignedInUser} />);

    const link = await screen.findByRole("link", { name: "Fix MA002 in the passport editor" });
    expect(link.getAttribute("href")).toBe(
      "/portfolio/asset-detail?securityId=bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb&tab=passport&field=assetSpecificTerms.couponRate");
    expect(screen.queryByRole("link", { name: "Fix SM-CONFLICT in the passport editor" })).toBeNull();
  });

  it("shows the server's SLA verdict, the breach count and an open-security action", async () => {
    const onOpenSecurity = vi.fn();
    render(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([breached, onTime])} onOpenSecurity={onOpenSecurity} loadSignedInUser={noSignedInUser} />);

    expect(await screen.findByText("2 open case(s); 1 past SLA.")).toBeInTheDocument();
    expect(screen.getByText("Breached (due 2026-11-24 12:00 UTC)")).toBeInTheDocument();
    expect(screen.getByText("Due 2026-11-24 12:00 UTC")).toBeInTheDocument();
    expect(screen.getAllByText("Unassigned")).toHaveLength(2);
    expect(screen.getAllByText("30h")).toHaveLength(2);

    const open = screen.getAllByRole("button", { name: "Open security" });
    expect(open).toHaveLength(1);
    await userEvent.click(open[0]);
    expect(onOpenSecurity).toHaveBeenCalledWith(breached.row.securityId);
  });

  it("syncs, reports the counts and reloads", async () => {
    const load = vi.fn().mockResolvedValue([]);
    const sync = vi.fn().mockResolvedValue({ opened: 3, refreshed: 4, closed: 1 });
    render(<SecurityMasterExceptionQueuePanel load={load} sync={sync} loadSignedInUser={noSignedInUser} />);
    expect(await screen.findByText("No open cases.")).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Sync cases" }));

    expect(await screen.findByText("Sync opened 3, refreshed 4 and closed 1 case(s).")).toBeInTheDocument();
    await waitFor(() => expect(load).toHaveBeenCalledTimes(2));
  });

  it("assigns the selected open case to the named operator", async () => {
    const assign = vi.fn().mockResolvedValue(undefined);
    render(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([breached])} assign={assign} defaultAssignee=" carol.ops " />);

    const assignButton = await screen.findByRole("button", { name: "Assign" });
    expect(assignButton).toBeDisabled();
    await userEvent.click(screen.getByRole("radio", { name: "Select Conflicting coupon" }));
    expect(assignButton).toBeEnabled();

    await userEvent.click(assignButton);

    expect(assign).toHaveBeenCalledWith(breached.row.caseId, "carol.ops");
    expect(await screen.findByText('Assigned "Conflicting coupon" to carol.ops.')).toBeInTheDocument();
  });

  it("names the server's reason when the case closed meanwhile", async () => {
    const assign = vi.fn().mockRejectedValue(new ApiError({ path: "/x", status: 409, responseBody: `{"error":"Case '${breached.row.caseId}' is not open."}` }));
    render(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([breached])} assign={assign} defaultAssignee="carol.ops" />);

    await userEvent.click(await screen.findByRole("radio", { name: "Select Conflicting coupon" }));
    await userEvent.click(screen.getByRole("button", { name: "Assign" }));

    expect(await screen.findByRole("alert")).toHaveTextContent(`Case '${breached.row.caseId}' is not open.`);
  });

  it("explains a forbidden queue", async () => {
    render(<SecurityMasterExceptionQueuePanel load={() => Promise.reject(new ApiError({ path: "/x", status: 403 }))} loadSignedInUser={noSignedInUser} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("You don't have permission to view the Security Master exception queue.");
  });

  it("pre-fills the assignee with the signed-in operator", async () => {
    const loadSignedInUser = vi.fn().mockResolvedValue("dana.ops");
    render(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([breached])} loadSignedInUser={loadSignedInUser} />);

    await waitFor(() => expect(screen.getByLabelText("Assign selected case to")).toHaveValue("dana.ops"));
    expect(loadSignedInUser).toHaveBeenCalledTimes(1);
  });

  it("never overwrites a name the operator already typed", async () => {
    let resolveUser: (name: string | null) => void = () => {};
    const loadSignedInUser = vi.fn().mockReturnValue(new Promise<string | null>((resolve) => { resolveUser = resolve; }));
    render(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([breached])} loadSignedInUser={loadSignedInUser} />);

    await userEvent.type(screen.getByLabelText("Assign selected case to"), "erin.ops");
    resolveUser("dana.ops");

    await waitFor(() => expect(loadSignedInUser).toHaveBeenCalled());
    expect(screen.getByLabelText("Assign selected case to")).toHaveValue("erin.ops");
  });

  it("uses an explicit default without asking who is signed in, and leaves the field empty without a session", async () => {
    const loadSignedInUser = vi.fn().mockResolvedValue("dana.ops");
    const { unmount } = render(
      <SecurityMasterExceptionQueuePanel load={() => Promise.resolve([])} defaultAssignee="carol.ops" loadSignedInUser={loadSignedInUser} />
    );
    expect(await screen.findByText("No open cases.")).toBeInTheDocument();
    expect(screen.getByLabelText("Assign selected case to")).toHaveValue("carol.ops");
    expect(loadSignedInUser).not.toHaveBeenCalled();
    unmount();

    render(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([])} loadSignedInUser={noSignedInUser} />);
    expect(await screen.findByText("No open cases.")).toBeInTheDocument();
    expect(screen.getByLabelText("Assign selected case to")).toHaveValue("");
  });

  it("runs the quality scan and says what it found", async () => {
    const scan = vi.fn().mockResolvedValue({ runAt: "2026-12-23T15:00:00Z", securitiesScanned: 412, violationCount: 7 });
    render(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([])} scan={scan} loadSignedInUser={noSignedInUser} />);

    await userEvent.click(await screen.findByRole("button", { name: "Run quality scan" }));

    expect(await screen.findByText("Scan checked 412 active securities and found 7 violation(s). Sync cases to update the queue.")).toBeInTheDocument();
    expect(scan).toHaveBeenCalledTimes(1);
  });

  it("shows Info findings after a scan, since they open no case", async () => {
    const finding = {
      ruleId: "IC001", ruleName: "Day Count Unlike Issuer's Others", category: "ValueConsistency", securityId: "sec-1", fieldPath: "assetSpecificTerms.dayCount",
      message: "6 of this issuer's 6 other active USD Bond securities use day count 30/360; this one uses ACT/360.", severity: "Info", detectedAt: "2026-12-24T00:00:00Z"
    };
    const scan = vi.fn().mockResolvedValue({
      runAt: "2026-12-24T00:00:00Z", securitiesScanned: 7, violationCount: 2,
      violations: [finding, { ...finding, ruleId: "MA001", severity: "Error", message: "Bond securities require a maturity date." }]
    });
    renderWithRouter(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([])} scan={scan} loadSignedInUser={noSignedInUser} />);

    await userEvent.click(await screen.findByRole("button", { name: "Run quality scan" }));

    const suggestions = await screen.findByRole("region", { name: "Worth a look" });
    expect(suggestions).toHaveTextContent("use day count 30/360; this one uses ACT/360");
    expect(suggestions).not.toHaveTextContent("maturity date");
    expect(screen.getByRole("link", { name: /Check Day Count Unlike/ }))
      .toHaveAttribute("href", "/portfolio/asset-detail?securityId=sec-1&tab=passport&field=assetSpecificTerms.dayCount");
  });

  it("says when the operator may not run the scan", async () => {
    const scan = vi.fn().mockRejectedValue(new ApiError({ path: "/x", status: 403 }));
    render(<SecurityMasterExceptionQueuePanel load={() => Promise.resolve([])} scan={scan} loadSignedInUser={noSignedInUser} />);

    await userEvent.click(await screen.findByRole("button", { name: "Run quality scan" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("You don't have permission to run the Security Master quality scan.");
  });
});

it("reports delivery age and closes only the selected restatement prompt with a reason", async () => {
  const user = userEvent.setup();
  const review = vi.fn().mockResolvedValue(undefined);
  const delivery = vi.fn().mockResolvedValue({ unprocessed: 8, pendingPublication: 2, undecided: 5, oldestUndecidedAgeSeconds: 90000 });
  const prompt = item("change-1", "Review version 2", false, "security-1");
  prompt.row.category = "TermRestatement";
  prompt.row.ruleCode = "SM_RESTATEMENT_REQUIRED";
  const load = vi.fn().mockResolvedValueOnce([breached, prompt]).mockResolvedValue([breached]);
  render(<SecurityMasterExceptionQueuePanel load={load} review={review} delivery={delivery} defaultAssignee="reviewer" />);
  await user.click(await screen.findByRole("radio", { name: "Select Conflicting coupon" }));
  expect(screen.queryByText("Record review and close")).toBeNull();
  expect(delivery).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "Check change delivery" }));
  expect(await screen.findByText(/8 undelivered/)).toHaveTextContent("5 awaiting a decision");
  expect(screen.getByText(/oldest/)).toHaveClass("text-danger");
  await user.click(screen.getByRole("radio", { name: "Select Review version 2" }));
  expect(screen.getByRole("button", { name: "Record review and close" })).toBeDisabled();
  await user.type(screen.getByLabelText("Review outcome for Review version 2"), "  Reviewed case 42  ");
  await user.click(screen.getByRole("button", { name: "Record review and close" }));
  await waitFor(() => expect(review).toHaveBeenCalledWith("change-1", "Reviewed case 42"));
  expect(await screen.findByText(/Review recorded/)).toBeInTheDocument();
  expect(screen.queryByText("Record review and close")).toBeNull();
});
