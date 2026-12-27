import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson } from "@/lib/api";
import { getSecurityFactorDrift } from "./security-factor-drift.api";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn() }));
beforeEach(() => vi.resetAllMocks());

describe("factor-drift report", () => {
  it("reads the report with development fallback disabled", async () => {
    vi.mocked(apiGetJson).mockResolvedValue({ rows: [] });
    await getSecurityFactorDrift();
    expect(apiGetJson).toHaveBeenCalledWith("/api/security-master/factor-drift", expect.objectContaining({ allowDevelopmentFallback: false }));
  });
  it("rejects an incomplete report", async () => {
    vi.mocked(apiGetJson).mockResolvedValue({});
    await expect(getSecurityFactorDrift()).rejects.toThrow("incomplete");
  });
});
