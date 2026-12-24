import { act, renderHook, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import type { SecurityMasterEntry } from "@/types";
import { buildSecuritySearchState, SECURITY_PAGE_SIZE, useSecurityMasterViewModel, type SecurityMasterServices } from "./accounting-screen.security-master";

const entry = (index: number) => ({
  securityId: `sec-${index}`, displayName: `Bond ${index}`, status: "Active",
  classification: { assetClass: "Bond", subType: null, primaryIdentifierKind: "Isin", primaryIdentifierValue: `US${index}` },
  economicDefinition: { currency: "USD", version: 1 }
}) as unknown as SecurityMasterEntry;
const page = (from: number, count: number) => Array.from({ length: count }, (_, index) => entry(from + index));

function services(search: SecurityMasterServices["search"]): SecurityMasterServices {
  return { search, getIdentity: vi.fn(), getConflicts: vi.fn().mockResolvedValue([]), resolveConflict: vi.fn() };
}

describe("browsing the Security Master", () => {
  it("browses a class without a query and reads later pages", async () => {
    // Row 24 is served again on the second page, as when a record is added between the two reads.
    const search = vi.fn()
      .mockResolvedValueOnce(page(0, SECURITY_PAGE_SIZE + 1))
      .mockResolvedValueOnce(page(24, 6));
    const master = services(search);
    const { result } = renderHook(() => useSecurityMasterViewModel(true, master, undefined, 0));
    expect(result.current.searchStatusText).toBe("Enter a ticker, ISIN, CUSIP, FIGI, or display name.");

    act(() => result.current.browse("Bond"));
    await waitFor(() => expect(result.current.results).toHaveLength(SECURITY_PAGE_SIZE));
    expect(search).toHaveBeenLastCalledWith("", { assetClass: "Bond" });
    expect(result.current.searchStatusText).toBe("Showing the first 25 securities in Bond. There are more.");
    expect(result.current.hasMoreResults).toBe(true);

    await act(() => result.current.loadMoreResults());
    expect(search).toHaveBeenLastCalledWith("", { assetClass: "Bond", skip: 25 });
    expect(result.current.results).toHaveLength(30);
    expect(result.current.searchStatusText).toBe("Showing all 30 active securities in Bond.");
  });

  it("keeps the loaded rows and says so when a later page fails", async () => {
    const search = vi.fn().mockResolvedValueOnce(page(0, SECURITY_PAGE_SIZE + 1)).mockRejectedValueOnce(new Error("offline"));
    const master = services(search);
    const { result } = renderHook(() => useSecurityMasterViewModel(true, master, undefined, 0));
    act(() => result.current.browse(""));
    await waitFor(() => expect(result.current.hasMoreResults).toBe(true));
    await act(() => result.current.loadMoreResults());
    expect(result.current.results).toHaveLength(SECURITY_PAGE_SIZE);
    expect(result.current.searchErrorText).toContain("offline");
  });

  it("lists every security again when the query is cleared, and never calls a full page a total", async () => {
    const search = vi.fn().mockImplementation((query: string) => Promise.resolve(query ? page(0, 1) : page(0, 3)));
    const master = services(search);
    const { result } = renderHook(() => useSecurityMasterViewModel(true, master, undefined, 0));
    act(() => result.current.updateQuery("US0"));
    await waitFor(() => expect(result.current.results).toHaveLength(1));
    act(() => result.current.updateQuery(""));
    await waitFor(() => expect(result.current.results).toHaveLength(3));
    expect(result.current.searchStatusText).toBe("Showing all 3 active securities.");

    expect(buildSecuritySearchState({ query: "acme", searching: false, results: page(0, 25), hasMore: true, searchError: null, identityLoading: false, identityError: null }).searchStatusText)
      .toBe('Showing the first 25 securities for "acme". There are more.');
  });
});
