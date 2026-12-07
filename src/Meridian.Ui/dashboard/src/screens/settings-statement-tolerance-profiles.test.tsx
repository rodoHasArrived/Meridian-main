import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import {
  createStatementToleranceProfile,
  getStatementToleranceProfileCatalog,
  previewStatementToleranceProfile,
  reviseStatementToleranceProfile
} from "@/lib/api/statement-tolerance-profiles.api";
import { SettingsStatementToleranceProfilesSection } from "@/screens/settings-statement-tolerance-profiles";
import type {
  StatementToleranceImpactPreview,
  StatementToleranceProfile,
  StatementToleranceProfileCatalog,
  StatementToleranceRules
} from "@/types/statement-tolerance-profiles";

vi.mock("@/lib/api/statement-tolerance-profiles.api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/lib/api/statement-tolerance-profiles.api")>();
  return {
    ...actual,
    getStatementToleranceProfileCatalog: vi.fn(),
    createStatementToleranceProfile: vi.fn(),
    reviseStatementToleranceProfile: vi.fn(),
    previewStatementToleranceProfile: vi.fn()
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

function catalog(notes: string[] = []): StatementToleranceProfileCatalog {
  return {
    schemaVersion: 1,
    defaultProfileId: "statement-default",
    profiles: [
      profile("statement-default", [[1, 0.01, "Built-in statement matching thresholds.", "BuiltIn"]], true),
      profile("custody-cash", [[2, 1, "Tighten after review", "Edited"], [1, 5, "Imported from reconciliation/tolerance-profiles.json.", "ImportedFromLegacyFile"]])
    ],
    compatibilityNotes: notes
  };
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

async function renderLoaded(notes: string[] = []) {
  vi.mocked(getStatementToleranceProfileCatalog).mockResolvedValue(catalog(notes));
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

  it("requires a preview and an explicit confirmation before saving a loosening", async () => {
    await renderLoaded();
    vi.mocked(previewStatementToleranceProfile).mockResolvedValue(loosePreview());
    vi.mocked(reviseStatementToleranceProfile).mockResolvedValue(profile("custody-cash", [[3, 5, "Wider", "Edited"]]));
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

    fireEvent.click(within(form).getByRole("button", { name: "Save new version" }));
    expect(await screen.findByRole("alert", { name: "Fix before saving" })).toHaveTextContent("Confirm that this change widens");
    expect(reviseStatementToleranceProfile).not.toHaveBeenCalled();

    fireEvent.click(within(form).getByRole("checkbox"));
    fireEvent.click(within(form).getByRole("button", { name: "Save new version" }));
    await waitFor(() => expect(reviseStatementToleranceProfile).toHaveBeenCalledWith("custody-cash", expect.objectContaining({
      expectedVersion: 2, reason: "Custodian rounds cash", acknowledgeLoosening: true
    })));
    expect(await screen.findByText(/earlier runs keep the version they recorded/)).toBeInTheDocument();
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
