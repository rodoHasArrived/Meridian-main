import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { resumeBankComparison } from "./statement-run-detail.api";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn(), apiPostJson: vi.fn() }));

const workflow = { workflowId: "report-1", statementRunId: "old", status: "AwaitingReconciliation" };
const next = { ...workflow, statementRunId: "new" };

describe("bank comparison recovery", () => {
  beforeEach(() => vi.resetAllMocks());

  it("reads the retained authority before posting a resume with development fallbacks disabled", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(workflow);
    vi.mocked(apiPostJson).mockResolvedValue(next);
    expect(await resumeBankComparison("report-1", "old")).toEqual(next);
    const path = "/api/workstation/reconciliation/statement-reconciliation-report/report-1";
    expect(apiGetJson).toHaveBeenCalledWith(path, { allowDevelopmentFallback: false });
    expect(apiPostJson).toHaveBeenCalledWith(path + "/resume", {}, { allowDevelopmentFallback: false });
  });

  it("follows an existing successor without advancing it", async () => {
    vi.mocked(apiGetJson).mockResolvedValue(next);
    expect(await resumeBankComparison("report-1", "old")).toEqual(next);
    expect(apiPostJson).not.toHaveBeenCalled();
  });

  it("rejects a mismatched workflow before requesting any change", async () => {
    vi.mocked(apiGetJson).mockResolvedValue({ ...workflow, workflowId: "elsewhere" });
    await expect(resumeBankComparison("report-1", "old")).rejects.toThrow(/different statement/);
    expect(apiPostJson).not.toHaveBeenCalled();
  });
});
