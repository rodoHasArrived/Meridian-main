import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { CloseReturnLink } from "@/components/meridian/close-return-link";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import type { CloseReadinessProjection } from "@/types";
import { ClosePreparationLinks, PeriodCloseWorkspace, selectCloseWorkflow } from "./period-close-workspace";

const scope = { fundProfileId: "fund A", ledgerBookId: "primary", fundAccountId: "account A", entityId: "entity", periodId: "June" };
const workflow = {
  ...scope, workflowId: "workflow", version: 4, closePackage: null, reconciliationState: "Cleared" as const,
  closeSubject: { scope, accountName: "Prime", bookName: "Primary", periodLabel: "Jun 2026", asOfDate: "2026-06-30",
    ledgerStatus: "SoftClosed" as const, canonicalPeriodId: "retained-period-id", certification: null }
};
const query = new URLSearchParams({ ...scope, workflowId: workflow.workflowId, workflowVersion: "4",
  asOfDate: "2026-06-30", recordScope: "1" });
const readiness: CloseReadinessProjection = {
  scope, status: "Blocked", isComplete: true, isReadyToClose: false, evaluatedAtUtc: "2026-07-01T00:00:00Z",
  contributors: [{ contributorId: "journal-population", status: "Blocked", owner: "Controller", recordIds: ["draft:a", "draft:b"], evaluatedAtUtc: null }],
  blockers: [{ code: "close.journal-population.blocked", type: "Blocked", severity: "Critical", contributorId: "journal-population",
    count: 2, message: "Two outstanding adjustments", owner: "Controller", recordIds: ["draft:a", "draft:b"] }]
};
function link(name: string) {
  return new URL(screen.getByRole("link", { name }).getAttribute("href")!, "https://example.test");
}
function open(search: string, current = readiness, refresh = vi.fn()) {
  return render(<MemoryRouter initialEntries={[routes.accountingClose + "?" + search]}>
    <PeriodCloseWorkspace workflow={workflow} readiness={current} refresh={refresh} />
  </MemoryRouter>);
}

describe("Period close workspace", () => {
  afterEach(cleanup);

  it("uses the verified detail to resolve incomplete or stale links without claiming readiness", () => {
    for (const search of ["workflowId=workflow", query.toString().replace("workflowVersion=4", "workflowVersion=3")]) {
      const view = open(search);
      expect(screen.queryByText("Two outstanding adjustments")).toBeNull();
      expect(Object.fromEntries(link("Use verified account and period").searchParams)).toEqual(Object.fromEntries(query));
      view.unmount();
    }
  });

  it("keeps journal, ledger lock and certification separate and returns to the exact workflow", () => {
    const refresh = vi.fn();
    const view = open(query.toString(), readiness, refresh);
    expect(screen.getByText("Soft closed")).toBeInTheDocument();
    expect(screen.getByText("Unverified")).toBeInTheDocument();
    expect(screen.getByText("Operations package pending")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Refresh controls" }));
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(link("Review journal 1").searchParams.get("journalEntryId")).toBe("a");
    const draft = link("Review journal 2");
    expect(draft.pathname).toBe(routes.accountingJournalEntryDetail);
    expect(draft.searchParams.has("periodId")).toBe(false);
    expect(draft.searchParams.get("closePeriodId")).toBe("retained-period-id");
    expect(draft.searchParams.get("journalEntryId")).toBe("b");
    view.unmount();
    render(<MemoryRouter initialEntries={[draft.pathname + draft.search + "&redirect=https://example.org"]}><CloseReturnLink /></MemoryRouter>);
    const back = link("Return to period close and refresh evidence");
    expect(back.pathname).toBe(routes.accountingClose);
    expect(Object.fromEntries(back.searchParams)).toEqual(Object.fromEntries(query));
  });

  it("ignores out-of-scope evidence and clears all pins when switching workflows", () => {
    open(query.toString(), { ...readiness, scope: { ...scope, fundAccountId: "other" } });
    expect(screen.getByText("Close evidence unavailable")).toBeInTheDocument();
    expect(screen.queryByText("Two outstanding adjustments")).toBeNull();
    expect(selectCloseWorkflow(query + "&closeTasks=1&reconciliationBreak=other", "next")).toBe("workflowId=next");
  });

  it("resolves a legacy period label for scoped remediation without changing the workflow key", () => {
    open(query.toString(), { ...readiness, blockers: [{ ...readiness.blockers[0], contributorId: "classification" }] });
    const action = link("Review classifications");
    expect(action.searchParams.get("periodId")).toBe("retained-period-id");
    expect(action.searchParams.get("workflowPeriodId")).toBe(scope.periodId);
  });

  it("distinguishes missing controls from completed checks", () => {
    open(query.toString(), { ...readiness, contributors: [] });
    expect(screen.getByText("Sources").nextElementSibling).toHaveTextContent(VALUE_STATE_LABELS.unavailable);
    expect(screen.getByText("Journals").nextElementSibling).toHaveTextContent(VALUE_STATE_LABELS.unavailable);
  });

  it("reports statements whose balance continuity could not be verified without adding a blocker", () => {
    const control = { contributorId: "statement-continuity", status: "Ready", owner: "Statement operations", evaluatedAtUtc: null,
      recordIds: ["account:a:statement/run/unverified/hash", "account:a:unverified/run/hash", "unverified/other/hash"] };
    open(query.toString(), { ...readiness, blockers: [], contributors: [control] });
    expect(screen.getByRole("note")).toHaveTextContent("not verified for 2 statements. This does not block close.");
    expect(link("Open statement imports").pathname).toBe(routes.accountingStatementImport);
    expect(screen.getByText("Sources").nextElementSibling).toHaveTextContent("Ready");
    cleanup();
    open(query.toString(), { ...readiness, contributors: [{ ...control, recordIds: ["statement/run/hash"] }] });
    expect(screen.queryByRole("note")).toBeNull();
  });

  it("rejects duplicate parameters in return links", () => {
    render(<MemoryRouter initialEntries={["/elsewhere?" + query + "&closeReturn=1&entityId=other"]}><CloseReturnLink /></MemoryRouter>);
    expect(screen.queryByRole("link")).toBeNull();
  });
});

it("opens the locked ledger month and returns to the original account and workflow label", () => {
  const locked = { ...workflow, closeSubject: { ...workflow.closeSubject, ledgerStatus: "HardClosed" as const } };
  const view = render(<MemoryRouter initialEntries={[routes.accountingClose + "?" + query]}>
    <PeriodCloseWorkspace workflow={locked} readiness={readiness} refresh={vi.fn()} />
  </MemoryRouter>);
  const evidence = link("Inspect whole-book lock evidence");
  expect(evidence.pathname).toBe("/accounting/workflow");
  expect(evidence.hash).toBe("#month-lock");
  expect(evidence.searchParams.get("periodId")).toBe(workflow.closeSubject.canonicalPeriodId);
  expect(evidence.searchParams.get("ledgerBookId")).toBe(scope.ledgerBookId);
  view.unmount();
  render(<MemoryRouter initialEntries={[evidence.pathname + evidence.search + evidence.hash]}><CloseReturnLink /></MemoryRouter>);
  expect(Object.fromEntries(link("Return to period close and refresh evidence").searchParams)).toEqual(Object.fromEntries(query));
});


it("offers month selection before a close workflow exists", () => {
  render(<MemoryRouter><ClosePreparationLinks search="?ledgerBookId=book" /></MemoryRouter>);
  expect(link("Check the month").href).toBe("https://example.test/accounting/workflow?ledgerBookId=book#month-close");
});

it("uses the verified canonical period for the month selector and preserves a legacy return label", () => {
  render(<MemoryRouter><ClosePreparationLinks search={query.toString()} workflow={workflow} /></MemoryRouter>);
  const month = link("Check the month");
  expect(month.searchParams.get("periodId")).toBe(workflow.closeSubject.canonicalPeriodId);
  expect(month.searchParams.get("workflowPeriodId")).toBe(scope.periodId);
  expect(month.searchParams.get("closeReturn")).toBe("1");
  expect(month.hash).toBe("#month-close");
});

it("never constructs a verified lock link from duplicate account or period parameters", () => {
  const locked = { ...workflow, closeSubject: { ...workflow.closeSubject, ledgerStatus: "HardClosed" as const } };
  render(<MemoryRouter initialEntries={[routes.accountingClose + "?" + query + "&periodId=other"]}>
    <PeriodCloseWorkspace workflow={locked} readiness={readiness} refresh={vi.fn()} />
  </MemoryRouter>);
  expect(screen.queryByRole("link", { name: "Inspect whole-book lock evidence" })).toBeNull();
  expect(link("Use verified account and period").searchParams.getAll("periodId")).toEqual([scope.periodId]);
});
