import { act, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, describe, expect, it, vi } from "vitest";
import { formatTimestamp, getDisplayTimeZone, setDisplayTimeZone, VALUE_STATE_LABELS } from "@/lib/format";
import { renderWithRouter } from "@/test/render";
import { PlaidConnections } from "./data-screen.plaid-evidence";
import { buildPlaidInstitutionSearchState } from "./data-screen.plaid-institution-search";

const item = {
  itemId: "sample+1&x", institutionId: "ins_1", institutionName: "Sample Bank",
  status: 0, environment: "Sandbox", linkedAt: "2025-06-01T08:00:00Z",
  lastSyncedAt: "2025-06-02T12:30:00-04:00", transactionsSyncIncomplete: true,
  consentExpiresAt: "2025-06-03T18:00:00Z",
  accessTokenKey: "private-key-ref", transactionsCursor: "private-cursor", lastError: "private-error-body"
};
const account = {
  itemId: item.itemId, plaidAccountId: "private-account-id", name: "Operating account",
  type: "depository", subtype: "checking", mask: "12345678",
  meridianAccountId: "11111111-1111-1111-1111-111111111111", ownerName: "private-owner"
};

function setup(...responses: Response[]) {
  const request = vi.fn<typeof fetch>();
  for (const response of responses) request.mockResolvedValueOnce(response);
  vi.stubGlobal("fetch", request);
  const user = userEvent.setup();
  const view = renderWithRouter(<PlaidConnections />);
  const open = () => user.click(screen.getByRole("button", { name: "Review Plaid connections" }));
  const select = async (id = item.itemId) =>
    user.selectOptions(await screen.findByRole("combobox", { name: "Saved Plaid connection" }), id);
  return { request, user, view, open, select };
}

afterEach(() => vi.unstubAllGlobals());

describe("Plaid connection review", () => {
  it("reads only the chosen connection and separates mapped cash, missing mappings, expired consent and incomplete imports", async () => {
    const { request, user, view, open, select } = setup(Response.json([item]), Response.json([
      account,
      { ...account, plaidAccountId: "b", name: "Savings", meridianAccountId: null },
      { ...account, plaidAccountId: "c", name: "Brokerage", meridianAccountId: undefined }
    ]));
    expect(request).not.toHaveBeenCalled();
    await open();
    expect(request).toHaveBeenCalledTimes(1);
    expect(screen.getByText(/Connections read/)).toBeVisible();
    await select();

    expect(await screen.findByText("Operating account")).toBeVisible();
    expect(request.mock.calls.map(([path]) => path)).toEqual([
      "/api/plaid/items", "/api/plaid/accounts?itemId=sample%2B1%26x"
    ]);
    for (const [, options] of request.mock.calls) {
      expect(options?.method ?? "GET").toBe("GET");
      expect(options).toMatchObject({ cache: "no-store", signal: expect.any(AbortSignal) });
    }
    expect(screen.getByText("Linked")).toBeVisible();
    expect(screen.getByText("Incomplete")).toBeVisible();
    expect(screen.getByText(/Review Bank activity sync before reconciling/)).toBeVisible();
    expect(screen.getByText(/Consent had expired/)).toBeVisible();
    expect(screen.getByText(formatTimestamp(item.lastSyncedAt))).toBeVisible();
    expect(screen.getByText(/Granted products and transfer permissions are not reported/)).toBeVisible();
    expect(screen.getByText("3 accounts · 1 mapped · 1 unmapped · 1 unresolved")).toBeVisible();
    expect(screen.getByText("Mapped")).toBeVisible();
    expect(screen.getByText("Unmapped")).toBeVisible();
    expect(screen.getByText("Mapping unverified")).toBeVisible();
    expect(screen.getByText("mask 5678 | depository | checking", { selector: "li:first-child div" })).toBeVisible();
    expect(screen.getByRole("link", { name: /Open bank balance review for Operating account/ }))
      .toHaveAttribute("href", `/portfolio/cash-ladder?fundAccountId=${account.meridianAccountId}&recordScope=1`);
    expect(screen.getAllByRole("link")).toHaveLength(1);
    expect(view.container.innerHTML).not.toMatch(/private-|12345678/);
    expect((await axe(view.container)).violations).toEqual([]);

    await user.click(screen.getByRole("button", { name: "Close Plaid review" }));
    expect(view.container).not.toHaveTextContent("Operating account");
    expect(request).toHaveBeenCalledTimes(2);
  });

  it("updates the saved connection and consent times when the display zone changes without reading the accounts again", async () => {
    const originalZone = getDisplayTimeZone();
    const { request, open, select } = setup(Response.json([item]), Response.json([account]));
    try {
      act(() => { setDisplayTimeZone("UTC"); });
      await open();
      await select();
      await screen.findByText("Operating account");
      const picker = screen.getByRole("option", { name: /Sample Bank/ });
      expect(picker).toHaveTextContent(formatTimestamp(item.linkedAt));
      act(() => { setDisplayTimeZone("America/New_York"); });
      expect(picker).toHaveTextContent(formatTimestamp(item.linkedAt));
      for (const instant of [item.linkedAt, item.lastSyncedAt, item.consentExpiresAt]) {
        expect(screen.getByText(formatTimestamp(instant))).toHaveAttribute("datetime", new Date(instant).toISOString());
      }
      expect(screen.getByText(/Consent had expired/)).toBeVisible();
      expect(request).toHaveBeenCalledTimes(2);
    } finally {
      act(() => { setDisplayTimeZone(originalZone); });
    }
  });

  it("does not turn missing metadata, invalid mappings or repeated fund targets into verified balances", async () => {
    const { open, select } = setup(Response.json([{
      ...item, status: "RequiresUpdate", environment: undefined, lastSyncedAt: null,
      transactionsSyncIncomplete: undefined, consentExpiresAt: "invalid", linkedAt: "2026-06-01T12:00:00"
    }]), Response.json([
      account,
      { ...account, plaidAccountId: "other" },
      { ...account, plaidAccountId: "invalid", meridianAccountId: "00000000-0000-0000-0000-000000000000" }
    ]));
    await open();
    await select();
    expect(await screen.findByText("Update required")).toBeVisible();
    for (const label of ["Environment", "Linked on", "Consent expiry", "Last connection sync", "Transaction sync"]) {
      expect(screen.getByText(label).nextElementSibling).toHaveTextContent(VALUE_STATE_LABELS.unavailable);
    }
    expect(screen.getAllByText("Mapping conflict")).toHaveLength(2);
    expect(screen.getByText("Mapping unverified")).toBeVisible();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
  });

  it.each([
    ["a foreign account", [{ ...account, itemId: "different" }], {}],
    ["a missing item reference", [{ ...account, itemId: undefined }], {}],
    ["a duplicate account", [account, account], {}],
    ["a partial page", [account], { status: 206 }],
    ["a substituted fixture", [account], { headers: { "x-meridian-dev-fixture": "true" } }]
  ] as const)("rejects %s and offers a clean refresh", async (_reason, body, init) => {
    const { user, open, select } = setup(Response.json([item]), Response.json(body, init),
      Response.json([item]), Response.json([]));
    await open();
    await select();
    expect(await screen.findByRole("alert")).toHaveTextContent(/incomplete or could not be verified/);
    expect(screen.queryByText(account.name)).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Refresh connections" }));
    expect(await screen.findByText(/No accounts were returned/)).toBeVisible();
    expect(screen.getByRole("combobox")).toHaveValue(item.itemId);
  });

  it("clears stale account evidence and private diagnostics on permission loss", async () => {
    const { user, view, open, select } = setup(Response.json([item]), Response.json([account]),
      Response.json([item]), Response.json({ detail: "private-server-diagnostic" }, { status: 403 }));
    await open();
    await select();
    expect(await screen.findByText(account.name)).toBeVisible();
    await user.click(screen.getByRole("button", { name: "Refresh connections" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(/do not have permission/);
    expect(view.container.innerHTML).not.toMatch(/private-|Operating account|Sample Bank/);
  });

  it("ignores late responses after switching institutions and never reuses a missing selection", async () => {
    const other = { ...item, itemId: "second", institutionName: "Different Bank", status: 2 };
    const { user, request, open, select } = setup(Response.json([item, other]));
    let settle!: (response: Response) => void;
    request.mockReturnValueOnce(new Promise<Response>(resolve => { settle = resolve; }))
      .mockResolvedValueOnce(Response.json([])).mockResolvedValueOnce(Response.json([item]));
    await open();
    await select();
    expect(screen.getByText(/Reading account mappings/)).toBeVisible();
    await select(other.itemId);
    expect(request.mock.calls[1]?.[1]?.signal?.aborted).toBe(true);
    await act(async () => settle(Response.json([account])));
    expect(screen.queryByText(account.name)).not.toBeInTheDocument();
    expect(screen.getByText("Revoked")).toBeVisible();
    await user.click(screen.getByRole("button", { name: "Refresh connections" }));
    expect(await screen.findByText(/no longer in the saved list/)).toBeVisible();
    expect(screen.getByRole("combobox")).toHaveValue("");
    expect(request).toHaveBeenCalledTimes(4);
  });

  it("distinguishes an empty list from malformed or ambiguous item identity", async () => {
    const { user, open } = setup(Response.json([item, { ...item, itemId: item.itemId.toUpperCase() }]), Response.json([]));
    await open();
    expect(await screen.findByRole("alert")).toHaveTextContent(/could not be verified/);
    await user.click(screen.getByRole("button", { name: "Refresh connections" }));
    expect(await screen.findByText(/No saved Plaid connections/)).toBeVisible();
    expect(within(screen.getByRole("region")).queryByRole("combobox")).not.toBeInTheDocument();
  });

  it("uses the reported environment and refuses to label an unknown exchange result linked", () => {
    const state = buildPlaidInstitutionSearchState({
      form: { kind: "plaid", displayName: "Plaid", environment: "sandbox", apiKey: "", apiSecret: "", endpoint: "", capabilities: [] },
      query: "Sample", phase: "success", results: [], selectedInstitutionId: null, error: null,
      linkTokenPhase: "linked",
      linkTokenResult: { linkToken: "link-production-private-token", environment: "Production", products: ["Transactions"] },
      exchangeResult: { item: { ...item, environment: "Production", status: 99 }, accounts: [account] }
    });
    expect(state?.sandboxGuide).toBeNull();
    expect(state?.linkTokenResult?.requestedProducts).toBe("Transactions");
    expect(state?.linkTokenStatusLabel).toMatch(/could not be confirmed/);
    expect(JSON.stringify(state)).not.toContain("private-");
  });
});
