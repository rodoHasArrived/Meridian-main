import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { normalizePeriodAdjustmentIntakeResult, normalizePeriodEndMarkReversalSchedule } from "@/lib/api";
import {
  AccountingPeriodAdjustmentsPanel,
  createPeriodAdjustmentDraft,
  validatePeriodAdjustmentDraft,
  type PeriodAdjustmentServices
} from "./accounting-screen.period-adjustments";

const BOOK = "0f8fad5b-d9cb-469f-a165-70867728950e";
const SOURCE = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
const PERIOD = "e4eaaaf2-d142-11e1-b3e4-080027620cdd";

async function fillForm(user: ReturnType<typeof userEvent.setup>) {
  await user.type(screen.getByLabelText("Source journal entry ID"), SOURCE);
  await user.type(screen.getByLabelText("Target period ID"), PERIOD);
  await user.type(screen.getByLabelText("Intent ID"), "intent-1");
  await user.type(screen.getByLabelText("Accounting date"), "2026-07-01");
  await user.type(screen.getByLabelText("Reason"), "Custodian price restated");
}

describe("period adjustments panel", () => {
  it("validates GUID ids, the accounting date and required text", () => {
    expect(validatePeriodAdjustmentDraft(createPeriodAdjustmentDraft())).toBe(
      "Enter a ledger book ID; enter a source journal entry ID; enter a target period ID; enter an accounting date (YYYY-MM-DD); enter an intent ID; enter a reason."
    );
    expect(validatePeriodAdjustmentDraft({
      ...createPeriodAdjustmentDraft(BOOK), sourceJournalEntryId: "je-1", targetPeriodId: PERIOD,
      accountingDate: "2026-07-01", intentId: "i", reason: "r"
    })).toBe("The source journal entry ID must be a GUID.");
  });

  it("reads PascalCase and camelCase responses", () => {
    expect(normalizePeriodAdjustmentIntakeResult({
      Created: [{ JournalEntryId: SOURCE, Status: "NeedsFix", AccountingDate: "2026-07-01", Memo: "Inverse" }],
      Skipped: [{ JournalEntryId: PERIOD, IdempotencyKey: "k", Reason: "Already drafted", Disposition: 1, ExistingStatus: "Draft" }]
    })).toEqual({
      created: [{ journalEntryId: SOURCE, status: "NeedsFix", accountingDate: "2026-07-01", periodId: null, currency: null, memo: "Inverse" }],
      skipped: [{ journalEntryId: PERIOD, idempotencyKey: "k", reason: "Already drafted", disposition: 1, existingStatus: "Draft" }]
    });
    expect(normalizePeriodEndMarkReversalSchedule({ scheduleId: "s-1", periodId: "p", dueDate: "2026-07-02", state: "Scheduled", blockers: ["b"] }))
      .toMatchObject({ scheduleId: "s-1", state: "Scheduled", blockers: ["b"], journalEntryIds: [] });
  });

  it("prepares a delta adjustment and lists created and skipped drafts", async () => {
    const services: PeriodAdjustmentServices = {
      prepare: vi.fn(async () => ({
        created: [{ journalEntryId: "draft-1", status: "Draft" as const, accountingDate: "2026-07-01", memo: "Inverse of source" }],
        skipped: [{ journalEntryId: "draft-0", idempotencyKey: "k", reason: "An existing draft is ready." }]
      })),
      scheduleMarkReversal: vi.fn()
    };
    const user = userEvent.setup();
    render(<AccountingPeriodAdjustmentsPanel ledgerBookId={BOOK} services={services} />);

    const submit = screen.getByRole("button", { name: /Prepare adjustment/ });
    expect(submit).toBeDisabled();
    expect(screen.getByLabelText("Ledger book ID")).toHaveValue(BOOK);
    await fillForm(user);
    expect(submit).toBeEnabled();
    await user.click(submit);

    expect(services.prepare).toHaveBeenCalledWith({
      ledgerBookId: BOOK, sourceJournalEntryId: SOURCE, targetPeriodId: PERIOD, accountingDate: "2026-07-01",
      intentId: "intent-1", reason: "Custodian price restated", reversePeriodEndMark: false
    });
    expect(services.scheduleMarkReversal).not.toHaveBeenCalled();
    expect(await screen.findByRole("status")).toHaveTextContent("Prepared 1 adjustment draft; 1 source skipped.");
    expect(screen.getByRole("list", { name: "Prepared adjustment drafts" })).toHaveTextContent("draft-1");
    expect(screen.getByRole("list", { name: "Skipped adjustment sources" })).toHaveTextContent("An existing draft is ready.");
  });

  it("schedules a period-end mark reversal when the toggle is on and shows conflicts", async () => {
    const services: PeriodAdjustmentServices = {
      prepare: vi.fn(),
      scheduleMarkReversal: vi.fn()
        .mockRejectedValueOnce(new Error("This mark reversal schedule already retains different source, target, scope or policy terms."))
        .mockResolvedValueOnce({ scheduleId: "period-mark-reversal:abc", periodId: PERIOD, dueDate: "2026-07-02", state: "Scheduled", blockers: [], journalEntryIds: [] })
    };
    const user = userEvent.setup();
    render(<AccountingPeriodAdjustmentsPanel ledgerBookId={BOOK} services={services} />);
    await fillForm(user);
    await user.click(screen.getByLabelText(/Reverse period-end mark/));

    await user.click(screen.getByRole("button", { name: /Schedule mark reversal/ }));
    expect(await screen.findByRole("alert")).toHaveTextContent("already retains different source");

    await user.click(screen.getByRole("button", { name: /Schedule mark reversal/ }));
    expect(services.scheduleMarkReversal).toHaveBeenLastCalledWith(expect.objectContaining({ reversePeriodEndMark: true, sourceJournalEntryId: SOURCE }));
    expect(services.prepare).not.toHaveBeenCalled();
    expect(await screen.findByRole("status")).toHaveTextContent(`Scheduled the period-end mark reversal for period ${PERIOD}.`);
    expect(screen.getByLabelText("Scheduled mark reversal")).toHaveTextContent("period-mark-reversal:abc");
  });
});
