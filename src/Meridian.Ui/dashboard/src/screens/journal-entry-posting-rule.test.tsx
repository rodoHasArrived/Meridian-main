import { render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson } from "@/lib/api";
import { JournalEntryPostingRule } from "./journal-entry-posting-rule";
import type { PostedJournalRuleLineage, PostingRuleEvidence } from "@/types/posting-rule-evidence";

vi.mock("@/lib/api", async (original) => ({ ...await original<typeof import("@/lib/api")>(), apiGetJson: vi.fn() }));

const scope = { ledgerBookId: "book-1", periodId: "period-1", journalEntryId: "journal-1" };
const evidence: PostingRuleEvidence = {
  schemaVersion: 1, ruleId: "posting.loan-payment", ruleVersion: "v2", ruleDefinitionDigest: "d".repeat(64),
  configurationVersion: "v-active", configurationStatus: "Draft", configurationUpdatedAtUtc: "2026-05-31T10:00:00Z",
  standing: "DiffersFromActivated", activatedConfigurationVersion: "v-active",
  differencesFromActivated: ["The activated version of this rule is v1."]
};
const lineage = (overrides: Partial<PostedJournalRuleLineage> = {}): PostedJournalRuleLineage => ({
  ...scope, postedAtUtc: "2026-05-31T12:00:00Z", state: "DefinitionRetained", summary: "Server summary.",
  ruleId: evidence.ruleId, ruleVersion: "v2", evidence,
  rule: {
    ruleId: evidence.ruleId, displayName: "Loan payment received", sourceEventType: "LoanPaymentReceived", templateId: "generated", ruleVersion: "v2", isArchived: false,
    generatedPostings: [{ lineId: "interest", accountPath: "income/loan-interest", side: "Credit", amountFormulaId: "component.interest", amount: 0, currency: "USD" }]
  },
  ruleConfigurationVersion: null, currentComparison: "Changed", currentRuleVersion: "v3", ...overrides
});

describe("JournalEntryPostingRule", () => {
  beforeEach(() => vi.mocked(apiGetJson).mockReset());

  it("shows an unactivated rule, what differed, and that later changes leave the journal alone", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(lineage());
    render(<JournalEntryPostingRule {...scope} />);

    expect(await screen.findByText("Loan payment received")).toBeInTheDocument();
    expect(screen.getByText("This journal uses rule edits that were not activated")).toBeInTheDocument();
    expect(screen.getByText("The activated version of this rule is v1.")).toBeInTheDocument();
    expect(screen.getByText("Credit income/loan-interest")).toBeInTheDocument();
    expect(screen.getByText(/today's version is v3\. This journal is not affected/)).toBeInTheDocument();
    expect(vi.mocked(apiGetJson)).toHaveBeenCalledWith(
      "/api/ledger/periods/period-1/journal-entries/journal-1/posting-rule",
      expect.objectContaining({ allowDevelopmentFallback: false }));
  });

  it("does not present a name-and-version match as proof", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(lineage({ state: "LabelOnly", evidence: null, summary: "The journal does not prove it was the one used.", currentComparison: "Unchanged" }));
    render(<JournalEntryPostingRule {...scope} />);

    expect(await screen.findByText("Name and version only")).toBeInTheDocument();
    expect(screen.getByText("The journal does not prove it was the one used.")).toBeInTheDocument();
    expect(screen.queryByText("Definition confirmed")).not.toBeInTheDocument();
  });

  it("shows nothing for a journal without a rule", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(lineage({ state: "RuleNotRecorded", ruleId: null, ruleVersion: null, evidence: null, rule: null }));
    const { container } = render(<JournalEntryPostingRule {...scope} />);

    await waitFor(() => expect(container).toBeEmptyDOMElement());
  });

  it("refuses another journal's evidence", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(lineage({ journalEntryId: "journal-2" }));
    render(<JournalEntryPostingRule {...scope} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("Posting rule unavailable");
    expect(screen.queryByText("Loan payment received")).not.toBeInTheDocument();
  });
});
