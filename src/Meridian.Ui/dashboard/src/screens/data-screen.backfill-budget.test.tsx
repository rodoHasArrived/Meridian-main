import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { getJson, postJson, putJson } from "@/lib/api/http-client";
import { BackfillBudgetEditor } from "./data-screen.backfill-budget";

vi.mock("@/lib/api/http-client", () => ({ getJson: vi.fn(), postJson: vi.fn(), putJson: vi.fn() }));

const defaults = { reserveHeadroomPercent: 0, maxConcurrentRequests: null, enforceDailyAllowance: false };
const provider = { id: "test", displayName: "Synthetic", active: defaults, saved: defaults };
const snapshot = { providers: [provider], defaults, canEdit: true };
const example = { provider: "test", symbols: "SPY, DIA", from: "2024-01-16", to: "2024-01-16", resumeFromCheckpoint: true };

it("previews the example without saving, retains active values on deferred apply and resets the draft", async () => {
  const user = userEvent.setup();
  vi.mocked(getJson).mockResolvedValue(snapshot);
  const draft = { reserveHeadroomPercent: 50, maxConcurrentRequests: 1, enforceDailyAllowance: true };
  vi.mocked(postJson).mockResolvedValue({
    active: { dailyBackfillAllowance: 3, queuedCommitment: { wouldBeRefused: false } },
    draft: { dailyBackfillAllowance: 1, queuedCommitment: { wouldBeRefused: true } }
  });
  vi.mocked(putJson).mockResolvedValue({ snapshot: { ...snapshot, providers: [{ ...provider, saved: draft }] } });
  render(<BackfillBudgetEditor example={example} />);
  await user.click(screen.getByText("Operational backfill budget"));
  const reserve = await screen.findByLabelText("Reserved headroom (%)");
  const cap = screen.getByLabelText("Backfill concurrency cap");
  const save = screen.getByText("Save budget");
  await user.clear(reserve);
  await user.type(reserve, "100");
  expect(save).toBeDisabled();
  await user.clear(reserve);
  await user.type(reserve, "50");
  await user.type(cap, "1.5");
  expect(save).toBeDisabled();
  await user.clear(cap);
  await user.type(cap, "1");
  await user.click(screen.getByLabelText("Enforce daily allowance"));
  await user.click(screen.getByText("Preview allowance"));
  expect(await screen.findByText("Queue would refuse")).toBeVisible();
  expect(postJson).toHaveBeenCalledWith("/api/backfill/providers/budgets/preview",
    { draft, job: { ...example, symbols: ["SPY", "DIA"] } }, expect.anything());
  expect(putJson).not.toHaveBeenCalled();
  await user.click(save);
  expect(await screen.findByText(/Saved but not applied/)).toBeVisible();
  expect(screen.getByText(/Active for new jobs · 0%/)).toBeVisible();
  await user.click(screen.getByText("Reset to defaults"));
  expect(reserve).toHaveValue("0");
  expect(cap).toHaveValue("");
  expect(screen.getByLabelText("Enforce daily allowance")).not.toBeChecked();
  expect(putJson).toHaveBeenCalledTimes(1);
});

it("disables edits without both permissions", async () => {
  vi.mocked(getJson).mockResolvedValue({ ...snapshot, canEdit: false });
  render(<BackfillBudgetEditor example={example} />);
  await userEvent.click(screen.getByText("Operational backfill budget"));
  expect(await screen.findByLabelText("Reserved headroom (%)")).toBeDisabled();
  expect(screen.getByText("Save budget")).toBeDisabled();
});
