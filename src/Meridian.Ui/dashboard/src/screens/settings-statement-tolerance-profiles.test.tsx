import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  approveStatementToleranceRevision,
  createStatementToleranceProfile,
  getStatementToleranceProfileCatalog,
  previewStatementToleranceProfile,
  reviseStatementToleranceProfile,
  withdrawStatementToleranceRevision
} from "@/lib/api/statement-tolerance-profiles.api";
import { SettingsStatementToleranceProfilesSection } from "@/screens/settings-statement-tolerance-profiles";
import type {
  StatementToleranceImpactPreview,
  StatementToleranceProfile,
  StatementToleranceProfileCatalog,
  StatementTolerancePendingRevision,
  StatementToleranceRules
} from "@/types/statement-tolerance-profiles";

vi.mock("@/lib/api/statement-tolerance-profiles.api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api/statement-tolerance-profiles.api")>();
  return {
    ...actual,
    getStatementToleranceProfileCatalog: vi.fn(),
    createStatementToleranceProfile: vi.fn(),
    reviseStatementToleranceProfile: vi.fn(),
    previewStatementToleranceProfile: vi.fn(),
    approveStatementToleranceRevision: vi.fn(),
    withdrawStatementToleranceRevision: vi.fn()
  };
});

function rules(cash: number): StatementToleranceRules {
  return {
    cashRules: [{ ruleId: "cash", absoluteCashTolerance: cash, basisPointCashTolerance: null, settlementDateToleranceDays: 1 }],
    positionRules: [{ ruleId: "position", quantityTolerance: 0, marketValueTolerance: 0, priceTolerance: 0 }],
    transactionRules: [{ ruleId: "transaction", absoluteCashTolerance: 0.01, settlementDateToleranceDays: 0, priceTolerance: 0 }]
  };
}

function profile(id: string, versions: Array<[number, number, string, string]>, isBuiltIn = false): StatementToleranceProfile {
  const history = versions.map(([version, cash, reason, origin]) => ({
    version, rules: rules(cash), changedBy: "controller@example.test", changedAtUtc: `2026-12-0${version}T09:00:00Z`, reason, origin
  }));
  return { profileId: id, isBuiltIn, current: history[0]!, history };
}

function pendingRevision(): StatementTolerancePendingRevision {
  return {
    proposedVersion: 3, proposalId: "proposal-a", baseVersion: 2, rules: { ...rules(5), candidateDateWindowDays: 5 },
    proposedBy: "analyst@example.test", proposedAtUtc: "2026-12-04T10:00:00Z", reason: "Custodian rounds cash",
    changes: [
      { category: "Cash", ruleId: "cash", setting: "absoluteCashTolerance", unit: "base currency", before: 1, after: 5, direction: "Looser" },
      { category: "Matching", ruleId: "profile", setting: "candidateDateWindowDays", unit: "business days", before: null, after: 5, direction: "Looser" }
    ]
  };
}

function custodyCash(pending: StatementTolerancePendingRevision | null = null): StatementToleranceProfile {
  return {
    ...profile("custody-cash", [[2, 1, "Tighten after review", "Edited"], [1, 5, "Imported from reconciliation/tolerance-profiles.json.", "ImportedFromLegacyFile"]]),
    pending
  };
}

function catalog(notes: string[] = [], pending: StatementTolerancePendingRevision | null = null): StatementToleranceProfileCatalog {
  return {
    schemaVersion: 1,
    defaultProfileId: "statement-default",
    profiles: [
      profile("statement-default", [[1, 0.01, "Built-in statement matching thresholds.", "BuiltIn"]], true),
      custodyCash(pending)
    ],
    compatibilityNotes: notes
  };
}

function refusal(status: number, code: string) {
  return new ApiError({ path: "/api/reconciliation/tolerance-profiles/custody-cash/pending/approve", status,
    responseBody: JSON.stringify({ code, error: code }) });
}

function isoDate(offsetDays: number) {
  return new Date(Date.now() + offsetDays * 86_400_000).toISOString().slice(0, 10);
}

function loosePreview(): StatementToleranceImpactPreview {
  return {
    profileId: "custody-cash", isNewProfile: false, currentVersion: 2, proposedVersion: 3,
    changes: [{ category: "Cash", ruleId: "cash", setting: "absoluteCashTolerance", unit: "base currency", before: 1, after: 5, direction: "Looser" }],
    loosens: true, problems: [], retainedImportCount: 4, affectedScheduleIds: ["sched-1"],
    consequences: ["Saving adds version 3. Version 2 and earlier stay unchanged."],
    notEstablished: ["Whether retained breaks would match under the proposed thresholds: retained runs are not re-matched."]
  };
}

async function renderLoaded(notes: string[] = [], pending: StatementTolerancePendingRevision | null = null) {
  vi.mocked(getStatementToleranceProfileCatalog).mockResolvedValue(catalog(notes, pending));
  const view = render(<SettingsStatementToleranceProfilesSection />);
  await screen.findByRole("row", { name: /custody-cash/ });
  return view;
}

async function openRevise() {
  fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
  fireEvent.click(within(screen.getByRole("region", { name: "custody-cash details" })).getByRole("button", { name: "Revise profile" }));
  return screen.getByRole("form", { name: "Revise custody-cash" });
}

beforeEach(() => {
  vi.resetAllMocks();
});

describe("SettingsStatementToleranceProfilesSection", () => {
  it("shows profiles, which one runs use by default, history with origins, and compatibility notes", async () => {
    const { container } = await renderLoaded(["Imported 'custody-cash' version 1 from reconciliation/tolerance-profiles.json."]);

    expect(screen.getByRole("region", { name: "Compatibility notes" })).toHaveTextContent("Imported 'custody-cash' version 1");
    expect(screen.getByRole("row", { name: /statement-default/ })).toHaveTextContent("Used when a run names none");

    fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
    const detail = screen.getByRole("region", { name: "custody-cash details" });
    const history = within(detail).getByRole("list", { name: "custody-cash version history" });
    expect(within(history).getAllByRole("listitem")[1]).toHaveTextContent("imported from tolerance-profiles.json");

    fireEvent.click(within(history).getAllByRole("button", { name: "Show thresholds" })[1]!);
    expect(within(detail).getByLabelText("custody-cash version 1 thresholds")).toHaveTextContent("±5");
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("requires a preview and an explicit confirmation before sending a loosening for approval", async () => {
    await renderLoaded();
    vi.mocked(previewStatementToleranceProfile).mockResolvedValue(loosePreview());
    vi.mocked(reviseStatementToleranceProfile).mockResolvedValue(custodyCash(pendingRevision()));
    const form = await openRevise();

    fireEvent.change(within(form).getAllByLabelText("Amount")[0]!, { target: { value: "5" } });
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Custodian rounds cash" } });
    expect(within(form).getByRole("button", { name: "Save new version" })).toBeDisabled();

    fireEvent.click(within(form).getByRole("button", { name: "Preview impact" }));
    const preview = await within(form).findByRole("region", { name: "Impact preview" });
    expect(preview).toHaveTextContent('Cash rule "cash" amount: 1 → 5 (looser).');
    expect(preview).toHaveTextContent("retained runs are not re-matched");
    expect(previewStatementToleranceProfile).toHaveBeenCalledWith("custody-cash",
      { rules: expect.objectContaining({ cashRules: [expect.objectContaining({ absoluteCashTolerance: 5 })] }) });

    fireEvent.click(within(form).getByRole("button", { name: "Send for approval" }));
    expect(await screen.findByRole("alert", { name: "Fix before saving" })).toHaveTextContent("Confirm that this change widens");
    expect(reviseStatementToleranceProfile).not.toHaveBeenCalled();

    fireEvent.click(within(form).getByRole("checkbox"));
    fireEvent.click(within(form).getByRole("button", { name: "Send for approval" }));
    await waitFor(() => expect(reviseStatementToleranceProfile).toHaveBeenCalledWith("custody-cash", expect.objectContaining({
      expectedVersion: 2, reason: "Custodian rounds cash", acknowledgeLoosening: true
    })));
    expect(await screen.findByText(/Version 3 of custody-cash is waiting for approval; it is not saved as a version yet/)).toHaveTextContent(
      "runs keep using version 2 until then");
  });

  it("says when a tightening starts later because the version it narrows does", async () => {
    await renderLoaded();
    const future = isoDate(40);
    vi.mocked(previewStatementToleranceProfile).mockResolvedValue({
      ...loosePreview(), loosens: false,
      changes: [{ category: "Cash", ruleId: "cash", setting: "absoluteCashTolerance", unit: "base currency", before: 1, after: 0.5, direction: "Tighter" }]
    });
    const saved = profile("custody-cash", [[3, 0.5, "Narrower", "Edited"]]);
    vi.mocked(reviseStatementToleranceProfile).mockResolvedValue({ ...saved, current: { ...saved.current, effectiveFrom: future } });
    const form = await openRevise();

    fireEvent.change(within(form).getAllByLabelText("Amount")[0]!, { target: { value: "0.5" } });
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Narrower" } });
    fireEvent.click(within(form).getByRole("button", { name: "Preview impact" }));
    await within(form).findByRole("region", { name: "Impact preview" });
    fireEvent.click(within(form).getByRole("button", { name: "Save new version" }));

    expect(await screen.findByText(new RegExp(`applies to statement periods ending on or after ${future}`))).toHaveTextContent(
      "earlier periods keep the version in force for them");
    expect(screen.queryByText(/The next statement run uses it/)).not.toBeInTheDocument();
  });

  it("shows what today's limits would become when a later version is not yet in force", async () => {
    await renderLoaded([], {
      ...pendingRevision(),
      inForceVersion: 1,
      changesFromInForce: [{ category: "Cash", ruleId: "cash", setting: "absoluteCashTolerance", unit: "base currency", before: 1, after: 51, direction: "Looser" }]
    });

    fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
    const panel = screen.getByRole("region", { name: "custody-cash loosening waiting for approval" });
    expect(panel).toHaveTextContent("Version 1 is in force today");
    expect(within(panel).getByRole("list", { name: "Changes from the version in force today" })).toHaveTextContent(
      'Cash rule "cash" amount: 1 → 51 (looser).');
  });

  it("drops a stale preview when the thresholds are edited again", async () => {
    await renderLoaded();
    vi.mocked(previewStatementToleranceProfile).mockResolvedValue(loosePreview());
    const form = await openRevise();

    fireEvent.click(within(form).getByRole("button", { name: "Preview impact" }));
    await within(form).findByRole("region", { name: "Impact preview" });
    fireEvent.change(within(form).getAllByLabelText("Amount")[0]!, { target: { value: "7" } });

    expect(within(form).queryByRole("region", { name: "Impact preview" })).not.toBeInTheDocument();
    expect(within(form).getByRole("button", { name: "Save new version" })).toBeDisabled();
  });

  it("explains a concurrent edit and reloads", async () => {
    await renderLoaded();
    vi.mocked(previewStatementToleranceProfile).mockResolvedValue({ ...loosePreview(), loosens: false,
      changes: [{ ...loosePreview().changes[0]!, after: 0.5, direction: "Tighter" }] });
    vi.mocked(reviseStatementToleranceProfile).mockRejectedValue(
      new ApiError({ path: "/api/reconciliation/tolerance-profiles/custody-cash", status: 409,
        responseBody: JSON.stringify({ code: "stale_version", error: "changed" }) }));
    const form = await openRevise();

    fireEvent.change(within(form).getAllByLabelText("Amount")[0]!, { target: { value: "0.5" } });
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Tighten" } });
    fireEvent.click(within(form).getByRole("button", { name: "Preview impact" }));
    await within(form).findByRole("region", { name: "Impact preview" });
    fireEvent.click(within(form).getByRole("button", { name: "Save new version" }));

    expect(await screen.findByText(/Someone saved a newer version of this profile first/)).toBeInTheDocument();
    expect(getStatementToleranceProfileCatalog).toHaveBeenCalledTimes(2);
  });

  it("edits and sends the profile-wide settings, and rejects an out-of-range window before a round trip", async () => {
    await renderLoaded();
    vi.mocked(previewStatementToleranceProfile).mockResolvedValue(loosePreview());
    const form = await openRevise();

    fireEvent.change(within(form).getByLabelText(/Candidate date window/), { target: { value: "40" } });
    fireEvent.click(within(form).getByRole("button", { name: "Preview impact" }));
    expect(await screen.findByRole("alert", { name: "Fix before saving" })).toHaveTextContent("from 0 to 31");
    expect(previewStatementToleranceProfile).not.toHaveBeenCalled();

    fireEvent.change(within(form).getByLabelText(/Candidate date window/), { target: { value: "5" } });
    fireEvent.change(within(form).getByLabelText(/Absorbed variance cap/), { target: { value: "250" } });
    fireEvent.click(within(form).getByRole("button", { name: "Preview impact" }));
    await within(form).findByRole("region", { name: "Impact preview" });
    expect(previewStatementToleranceProfile).toHaveBeenCalledWith("custody-cash",
      { rules: expect.objectContaining({ candidateDateWindowDays: 5, absorbedVarianceCap: 250 }) });
  });

  it("shows a pending loosening, blocks a new revision, and approves it with a reason", async () => {
    const { container } = await renderLoaded([], pendingRevision());
    vi.mocked(approveStatementToleranceRevision).mockResolvedValue({
      ...profile("custody-cash", [[3, 5, "Custodian rounds cash", "Edited"]]),
      current: { ...profile("custody-cash", [[3, 5, "Custodian rounds cash", "Edited"]]).current, effectiveFrom: "2026-12-31" }
    });

    expect(screen.getByRole("row", { name: /custody-cash/ })).toHaveTextContent("Loosening waiting for approval");
    fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
    const detail = screen.getByRole("region", { name: "custody-cash details" });
    expect(within(detail).getByRole("button", { name: "Revise profile" })).toBeDisabled();
    const panel = within(detail).getByRole("region", { name: "custody-cash loosening waiting for approval" });
    expect(panel).toHaveTextContent("Version 3 is waiting for approval");
    expect(panel).toHaveTextContent("Proposed by analyst@example.test on 2026-12-04 10:00 UTC, from version 2: Custodian rounds cash");
    expect(within(panel).getByRole("list", { name: "Proposed changes" })).toHaveTextContent(
      "Candidate date window: default (2 business days) → 5 business days (looser).");
    expect((await axe(container)).violations).toHaveLength(0);

    fireEvent.click(within(panel).getByRole("button", { name: "Approve loosening" }));
    expect(within(panel).getByRole("alert")).toHaveTextContent("Give a reason");
    expect(approveStatementToleranceRevision).not.toHaveBeenCalled();

    fireEvent.change(within(panel).getByLabelText("Reason for approving or withdrawing"), { target: { value: "Checked with custodian" } });
    fireEvent.click(within(panel).getByRole("button", { name: "Approve loosening" }));
    await waitFor(() => expect(approveStatementToleranceRevision).toHaveBeenCalledWith("custody-cash", {
      proposedVersion: 3, proposalId: "proposal-a", reason: "Checked with custodian", effectiveFrom: null, acknowledgeEarlierPeriods: false
    }));
    expect(await screen.findByText(/Approved custody-cash version 3. It applies to statement periods ending on or after 2026-12-31/)).toBeInTheDocument();
    expect(getStatementToleranceProfileCatalog).toHaveBeenCalledTimes(2);
  });

  it("requires confirmation before an approval reaches periods that have already ended", async () => {
    await renderLoaded([], pendingRevision());
    vi.mocked(approveStatementToleranceRevision).mockResolvedValue(custodyCash());
    fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
    const panel = screen.getByRole("region", { name: "custody-cash loosening waiting for approval" });
    fireEvent.change(within(panel).getByLabelText("Reason for approving or withdrawing"), { target: { value: "Backdate" } });

    fireEvent.change(within(panel).getByLabelText(/Effective for periods ending on or after/), { target: { value: isoDate(7) } });
    expect(within(panel).queryByRole("checkbox")).not.toBeInTheDocument();
    expect(within(panel).getByRole("button", { name: "Approve loosening" })).toBeEnabled();

    const earlier = isoDate(-7);
    fireEvent.change(within(panel).getByLabelText(/Effective for periods ending on or after/), { target: { value: earlier } });
    expect(within(panel).getByRole("button", { name: "Approve loosening" })).toBeDisabled();
    fireEvent.click(within(panel).getByRole("checkbox", { name: "Apply to statement periods that have already ended" }));
    fireEvent.click(within(panel).getByRole("button", { name: "Approve loosening" }));

    await waitFor(() => expect(approveStatementToleranceRevision).toHaveBeenCalledWith("custody-cash", {
      proposedVersion: 3, proposalId: "proposal-a", reason: "Backdate", effectiveFrom: earlier, acknowledgeEarlierPeriods: true
    }));
  });

  it("keeps the later start of the current version by default, and shows every change an earlier date makes", async () => {
    const baseStart = isoDate(60);
    const midStart = isoDate(20);
    const change = (before: number) => ({ category: "Cash", ruleId: "cash", setting: "absoluteCashTolerance", unit: "base currency", before, after: 51, direction: "Looser" });
    await renderLoaded([], {
      ...pendingRevision(), proposedVersion: 4, baseVersion: 3, changes: [change(50)],
      inForceVersion: 1, changesFromInForce: [change(1)], defaultEffectiveFrom: baseStart,
      inForcePeriods: [
        { version: 1, from: null, changes: [change(1)] },
        { version: 2, from: midStart, changes: [change(10)] },
        { version: 3, from: baseStart, changes: [change(50)] }
      ]
    });
    vi.mocked(approveStatementToleranceRevision).mockResolvedValue(custodyCash());
    fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
    const panel = screen.getByRole("region", { name: "custody-cash loosening waiting for approval" });
    const date = within(panel).getByLabelText(new RegExp(`blank for ${baseStart}, when version 3 starts`));
    fireEvent.change(within(panel).getByLabelText("Reason for approving or withdrawing"), { target: { value: "Needed sooner" } });

    // After version 2 starts only versions 2 and 3 are replaced; from today version 1 is as well.
    fireEvent.change(date, { target: { value: isoDate(30) } });
    expect(within(panel).queryByRole("list", { name: "Changes from version 1" })).not.toBeInTheDocument();
    expect(within(panel).getByRole("list", { name: "Changes from version 2" })).toHaveTextContent("10 → 51");
    const earlier = isoDate(5);
    fireEvent.change(date, { target: { value: earlier } });
    expect(within(panel).getByRole("list", { name: "Changes from version 1" })).toHaveTextContent('amount: 1 → 51 (looser)');
    expect(within(panel).getByRole("list", { name: "Changes from version 2" })).toHaveTextContent("10 → 51");
    expect(within(panel).getByRole("list", { name: "Changes from version 3" })).toHaveTextContent("50 → 51");

    expect(within(panel).getByRole("button", { name: "Approve loosening" })).toBeDisabled();
    fireEvent.click(within(panel).getByRole("checkbox", { name: `Apply these limits before ${baseStart}, when version 3 starts` }));
    fireEvent.click(within(panel).getByRole("button", { name: "Approve loosening" }));
    await waitFor(() => expect(approveStatementToleranceRevision).toHaveBeenCalledWith("custody-cash", {
      proposedVersion: 4, proposalId: "proposal-a", reason: "Needed sooner", effectiveFrom: earlier, acknowledgeEarlierPeriods: true
    }));
  });

  it.each([
    [403, "self_approval", "You proposed this loosening, so someone else must approve it."],
    [400, "effective_date_in_past", "This date reaches statement periods that have already ended."],
    [400, "effective_date_before_current_version", "This date is before the current version starts"],
    [409, "stale_pending_revision", "changed after you opened it"]
  ])("explains a %s %s refusal", async (status, code, text) => {
    await renderLoaded([], pendingRevision());
    vi.mocked(approveStatementToleranceRevision).mockRejectedValue(refusal(status, code));
    fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
    const panel = screen.getByRole("region", { name: "custody-cash loosening waiting for approval" });
    fireEvent.change(within(panel).getByLabelText("Reason for approving or withdrawing"), { target: { value: "Looks right" } });
    fireEvent.click(within(panel).getByRole("button", { name: "Approve loosening" }));

    expect(await screen.findByText(text, { exact: false })).toBeInTheDocument();
  });

  it("clears a half-written decision when another proposal replaces the one on screen", async () => {
    await renderLoaded([], pendingRevision());
    vi.mocked(approveStatementToleranceRevision).mockRejectedValue(refusal(409, "stale_pending_revision"));
    const replaced = { ...pendingRevision(), proposalId: "proposal-b", rules: rules(500), reason: "Much wider" };
    vi.mocked(getStatementToleranceProfileCatalog).mockResolvedValue({
      ...catalog(), profiles: [catalog().profiles[0]!, { ...custodyCash(), pending: replaced }]
    });
    fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
    const panel = screen.getByRole("region", { name: "custody-cash loosening waiting for approval" });
    fireEvent.change(within(panel).getByLabelText("Reason for approving or withdrawing"), { target: { value: "Looks right" } });
    fireEvent.click(within(panel).getByRole("button", { name: "Approve loosening" }));

    expect(await screen.findByText(/Much wider/)).toBeInTheDocument();
    expect(screen.getByLabelText("Reason for approving or withdrawing")).toHaveValue("");
    expect(approveStatementToleranceRevision).toHaveBeenCalledTimes(1);
  });

  it("withdraws a pending loosening with a reason", async () => {
    await renderLoaded([], pendingRevision());
    vi.mocked(withdrawStatementToleranceRevision).mockResolvedValue(custodyCash());
    fireEvent.click(screen.getByRole("row", { name: /custody-cash/ }));
    const panel = screen.getByRole("region", { name: "custody-cash loosening waiting for approval" });
    fireEvent.change(within(panel).getByLabelText("Reason for approving or withdrawing"), { target: { value: "Not needed" } });
    fireEvent.click(within(panel).getByRole("button", { name: "Withdraw loosening" }));

    await waitFor(() => expect(withdrawStatementToleranceRevision).toHaveBeenCalledWith("custody-cash", { proposedVersion: 3, proposalId: "proposal-a", reason: "Not needed" }));
    expect(await screen.findByText("Withdrew proposed version 3 of custody-cash. Version 2 stays in use.")).toBeInTheDocument();
  });

  it("shows who approved a version and from which period it applies", async () => {
    const approved = custodyCash();
    approved.history[0] = { ...approved.history[0]!, approvedBy: "head-of-ops@example.test", approvedAtUtc: "2026-12-03T12:00:00Z", effectiveFrom: "2026-12-31" };
    approved.current = approved.history[0]!;
    vi.mocked(getStatementToleranceProfileCatalog).mockResolvedValue({ ...catalog(), profiles: [catalog().profiles[0]!, approved] });
    render(<SettingsStatementToleranceProfilesSection />);
    fireEvent.click(await screen.findByRole("row", { name: /custody-cash/ }));

    const history = screen.getByRole("list", { name: "custody-cash version history" });
    expect(within(history).getAllByRole("listitem")[0]).toHaveTextContent(
      "Approved by head-of-ops@example.test on 2026-12-03 12:00 UTC, effective for periods ending on or after 2026-12-31.");
    expect(screen.getByLabelText("custody-cash current thresholds")).toHaveTextContent("Absorbed variance cap per run (base currency): no limit");
  });

  it("creates a new profile from the selected one's thresholds", async () => {
    await renderLoaded();
    vi.mocked(previewStatementToleranceProfile).mockResolvedValue({ ...loosePreview(), profileId: "prime-cash", isNewProfile: true,
      currentVersion: null, proposedVersion: 1, loosens: false, changes: [], consequences: ["Saving creates 'prime-cash' at version 1."] });
    vi.mocked(createStatementToleranceProfile).mockResolvedValue(profile("prime-cash", [[1, 0.01, "Prime broker", "Edited"]]));

    fireEvent.click(screen.getByRole("button", { name: "New profile" }));
    const form = screen.getByRole("form", { name: "New tolerance profile" });
    fireEvent.change(within(form).getByLabelText(/Profile id/), { target: { value: "prime-cash" } });
    fireEvent.change(within(form).getByLabelText("Reason for this change"), { target: { value: "Prime broker" } });
    fireEvent.click(within(form).getByRole("button", { name: "Preview impact" }));
    await within(form).findByRole("region", { name: "Impact preview" });
    fireEvent.click(within(form).getByRole("button", { name: "Create profile" }));

    await waitFor(() => expect(createStatementToleranceProfile).toHaveBeenCalledWith(expect.objectContaining({ profileId: "prime-cash", reason: "Prime broker" })));
  });
});
