import { act, fireEvent, render, renderHook, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import type { AccountingConfigurationWorkspace } from "@/types";
import { AccountingChartEditor } from "./accounting-chart-editor";
import { useAccountingConfigurationViewModel } from "./accounting-screen.governance.view-model";
import { useAccountingChartEditor } from "./use-accounting-chart-editor";
import type { AccountingConfigurationServices } from "./accounting-screen.view-model";

const workspace: AccountingConfigurationWorkspace = {
  tenantId: "tenant", companyId: "company", fundProfileId: "fund", ledgerBookId: "book",
  status: "Draft", configurationVersion: "1", updatedAtUtc: "2026-08-04T12:00:00Z",
  ledgerBooks: [], journalTemplates: [], postingRules: [], validationIssues: [], auditTrail: [],
  chartOfAccounts: [{
    nodeId: "assets-cash-operating", path: "Assets:Cash:Operating", accountName: "Cash",
    accountCode: "1001", accountType: "Asset", isArchived: false
  }]
};

function harness() {
  const save = vi.fn<AccountingConfigurationServices["upsertChartNode"]>();
  const applied = vi.fn();
  function Editor({ book = workspace, loading = false, session = "operator-a" }:
    { book?: AccountingConfigurationWorkspace; loading?: boolean; session?: string }) {
    const editor = useAccountingChartEditor(book, loading, save, applied, session);
    return <AccountingChartEditor editor={editor} />;
  }
  return { Editor, save, applied };
}

const saveButton = () => screen.getByRole("button", { name: "Save chart account" });

describe("Ledger-book chart editor", () => {
  it("removes the prior operator's book and blocks saves after a denied reload", async () => {
    const save = vi.fn();
    const services = {
      getConfiguration: vi.fn().mockResolvedValueOnce(workspace).mockRejectedValue(new Error("denied")),
      upsertChartNode: save,
      assessProductionReadiness: vi.fn().mockRejectedValue(new Error("unavailable"))
    } as unknown as AccountingConfigurationServices;
    const { result, rerender } = renderHook(({ who }) => useAccountingConfigurationViewModel(services, true, who),
      { initialProps: { who: "operator-a" } });
    await waitFor(() => expect(result.current.chartAccountEditor.canSave).toBe(true));
    expect(result.current.scope?.fundProfileId).toBe("fund");
    rerender({ who: "operator-b" });
    expect(result.current.scope).toBeNull();
    await waitFor(() => expect(result.current.loading).toBe(false));
    expect(result.current.chartAccountEditor.canSave).toBe(false);
    expect(result.current.metricRows.find(row => row.id === "chart")?.value).not.toBe("1");
    await act(async () => result.current.chartAccountEditor.save());
    expect(save).not.toHaveBeenCalled();
  });

  it("preserves the retained code, requires evidence and submits once", async () => {
    const { Editor, save, applied } = harness();
    save.mockResolvedValue(workspace);
    render(<Editor />);
    expect(screen.getByLabelText("Account code")).toHaveValue("1001");
    expect(screen.getByLabelText("Account code")).toHaveAttribute("readonly");
    fireEvent.click(screen.getByText("Chart account identifiers and evidence"));
    fireEvent.change(screen.getByLabelText("Retained evidence"), { target: { value: " " } });
    expect(saveButton()).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Retained evidence"), { target: { value: " evidence://review " } });
    const button = saveButton();
    fireEvent.click(button);
    fireEvent.click(button);
    await waitFor(() => expect(applied).toHaveBeenCalledWith(workspace));
    expect(save).toHaveBeenCalledTimes(1);
    expect(save.mock.calls[0][0]).toMatchObject({
      fundProfileId: "fund", ledgerBookId: "book", evidenceLinks: ["evidence://review"], node: { accountCode: "1001" }
    });
  });

  it.each(["fund", "session", "refresh"])("ignores a late success after a %s change", async change => {
    const { Editor, save, applied } = harness();
    let complete!: (value: AccountingConfigurationWorkspace) => void;
    save.mockReturnValue(new Promise(resolve => { complete = resolve; }));
    const view = render(<Editor />);
    fireEvent.change(screen.getByLabelText("Account name"), { target: { value: "Previous draft" } });
    fireEvent.change(screen.getByLabelText("New chart path segment"), { target: { value: "Previous segment" } });
    fireEvent.click(saveButton());
    expect(screen.getByLabelText("New chart path segment")).toBeDisabled();
    const book = change === "fund" ? { ...workspace, fundProfileId: "fund-b" } : workspace;
    view.rerender(<Editor book={book} session={change === "session" ? "operator-b" : "operator-a"} loading={change === "refresh"} />);
    expect(save.mock.calls[0][1]?.signal.aborted).toBe(true);
    await act(async () => complete(workspace));
    expect(applied).not.toHaveBeenCalled();
    if (change !== "refresh") {
      expect(screen.getByLabelText("Account name")).not.toHaveValue("Previous draft");
      expect(screen.getByLabelText("New chart path segment")).toHaveValue("");
    }
  });

  it("refuses a different company and preserves the draft on denial", async () => {
    const { Editor, save, applied } = harness();
    save.mockResolvedValueOnce({ ...workspace, companyId: "foreign" }).mockRejectedValue(new Error("private detail"));
    render(<Editor />);
    fireEvent.click(saveButton());
    expect(await screen.findByText(/did not match the active fund/)).toBeVisible();
    fireEvent.click(saveButton());
    expect(await screen.findByText(/Check your permissions/)).toBeVisible();
    expect(screen.queryByText(/private detail/)).toBeNull();
    expect(screen.getByLabelText("Account name")).toHaveValue("Operating Cash");
    expect(applied).not.toHaveBeenCalled();
  });
});
