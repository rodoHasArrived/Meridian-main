import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { buildShareableLink, CopyLinkButton } from "@/components/meridian/copy-link-button";
import { ToastProvider } from "@/components/ui/toast";

describe("CopyLinkButton", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("copies the current URL and confirms with a toast", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    vi.stubGlobal("navigator", { ...navigator, clipboard: { writeText } });

    render(
      <ToastProvider>
        <CopyLinkButton />
      </ToastProvider>
    );

    fireEvent.click(screen.getByRole("button", { name: "Copy link to this view" }));

    expect(await screen.findByText("Link copied")).toBeInTheDocument();
    expect(writeText).toHaveBeenCalledWith(window.location.href);
  });

  it("falls back to a danger toast when the clipboard is unavailable", async () => {
    vi.stubGlobal("navigator", { ...navigator, clipboard: undefined });

    render(
      <ToastProvider>
        <CopyLinkButton />
      </ToastProvider>
    );

    fireEvent.click(screen.getByRole("button", { name: "Copy link to this view" }));

    expect(await screen.findByText("Copy failed")).toBeInTheDocument();
  });

  it("carries every operating-scope dimension the route did not write into its URL (C1)", () => {
    const link = buildShareableLink("https://host/workstation/settings?view=abc", {
      symbol: "AAPL",
      fundAccountId: "fund-a",
      from: "2026-06-01"
    });
    const url = new URL(link);
    expect(url.pathname).toBe("/workstation/settings");
    expect(url.searchParams.get("view")).toBe("abc");
    expect(url.searchParams.get("symbol")).toBe("AAPL");
    expect(url.searchParams.get("fundAccountId")).toBe("fund-a");
    expect(url.searchParams.get("from")).toBe("2026-06-01");
  });

  it("respects a record handoff, an account alias and an explicit replacement period", () => {
    const stored = { fundAccountId: "A", from: "2026-01-01", to: "2026-01-31" };
    const record = "https://host/workstation/trading/orders?recordScope=1&runId=R#proof";
    expect(buildShareableLink(record, stored)).toBe(record);
    const link = "https://host/workstation/portfolio?accountId=B&asOf=2026-04-28#proof";
    expect(buildShareableLink(link, stored)).toBe(link.replace("#proof", "&scopeMode=complete#proof"));
  });

  it("marks an empty scope as complete", () => {
    expect(buildShareableLink("https://host/workstation/portfolio", {})).toBe("https://host/workstation/portfolio?scopeMode=complete");
  });

  it.each(["?draft=private", "?access_token=secret", "?symbol=A&symbol=B", "#token=value", "?view=" + "x".repeat(2001)])(
    "rejects unsafe or oversized view %#", suffix => {
      expect(() => buildShareableLink("https://host/workstation/portfolio" + suffix, {})).toThrow();
    }
  );

  it("never overrides a scope value the URL already carries", () => {
    const link = buildShareableLink("https://host/workstation/trading?symbol=MSFT", { symbol: "AAPL" });
    expect(new URL(link).searchParams.getAll("symbol")).toEqual(["MSFT"]);
  });
});
