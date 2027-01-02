import { act, cleanup, fireEvent, render, renderHook, screen, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { ScopePicker } from "./scope-picker";
import { useCommandPaletteEntitySearch } from "./command-palette.entity-search";
import { searchSymbolsQuery } from "@/lib/api/market-data.api";

const response = (body: unknown, status = 200) => new Response(JSON.stringify(body),
  { status, headers: { "Content-Type": "application/json" } });
const match = { symbol: "BRK/B", exchange: "NYSE", currency: "USD", instrumentType: "Equity" };
const result = { query: "brk/", results: [match] };

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function picker(value: string) {
  const onApply = vi.fn();
  const onSaveDefault = vi.fn();
  render(<ScopePicker open scope={{ fundAccountId: "fund-a", provider: "retained", date: "2026-06-30" }}
    onOpenChange={vi.fn()} fundAccounts={[{ id: "fund-a", label: "Fund A" }]} onApply={onApply} onSaveDefault={onSaveDefault} />);
  const field = screen.getByRole("combobox", { name: "Subject symbol" });
  act(() => field.focus());
  fireEvent.change(field, { target: { value } });
  return { field, onApply, onSaveDefault };
}

it("uses the configured-symbol service from the picker and applies a draft without replacing other dimensions", async () => {
  const fetcher = vi.fn(async () => response(result));
  vi.stubGlobal("fetch", fetcher);
  const { field, onApply, onSaveDefault } = picker(" brk/ ");
  const option = await screen.findByRole("option", { name: /BRK\/B.*NYSE.*USD/ });
  expect(screen.getByText("1 symbol suggestion available.")).toBeInTheDocument();
  expect(fetcher).toHaveBeenCalledWith("/api/symbols/search?q=brk%2F", expect.objectContaining({ signal: expect.any(AbortSignal) }));
  fireEvent.keyDown(field, { key: "ArrowDown" });
  expect(field).toHaveAttribute("aria-activedescendant", option.id);
  fireEvent.keyDown(field, { key: "Enter" });
  expect(field).toHaveValue("BRK/B");
  expect(onApply).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "Apply scope" }));
  expect(onApply).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
    symbol: "BRK/B", provider: "retained", fundAccountId: "fund-a", date: "2026-06-30"
  }));
  expect(onSaveDefault).not.toHaveBeenCalled();
});

it("uses the same search contract in the command palette and offers the quote route", async () => {
  const fetcher = vi.fn(async (url: string) => response(url.includes("/search/records") ? { items: [], isPartial: false } : result));
  vi.stubGlobal("fetch", fetcher);
  const { result: view } = renderHook(() => useCommandPaletteEntitySearch({ open: true, query: "brk/" }));
  await waitFor(() => expect(view.current.status).toBe("ready"));
  expect(fetcher).toHaveBeenCalledWith("/api/symbols/search?q=brk%2F", expect.anything());
  expect(view.current.items).toEqual([expect.objectContaining({ label: "BRK/B", route: "/data/quotes?symbol=BRK%2FB" })]);
});

it.each([401, 403])("explains missing access (%s), keeps the query and retries without any automatic scope change", async status => {
  const fetcher = vi.fn().mockResolvedValueOnce(response({ detail: "Private scope" }, status))
    .mockResolvedValueOnce(response(result));
  vi.stubGlobal("fetch", fetcher);
  const { field, onApply } = picker("brk/");
  expect(await screen.findByText(/market data access/i)).toBeInTheDocument();
  expect(screen.queryByText(/Private scope/)).not.toBeInTheDocument();
  expect(field).toHaveValue("brk/");
  const retry = screen.getByRole("button", { name: "Retry symbol search" });
  act(() => retry.focus());
  fireEvent.click(retry);
  expect(field).toHaveFocus();
  expect(await screen.findByRole("option", { name: /BRK\/B/ })).toBeInTheDocument();
  expect(fetcher).toHaveBeenCalledTimes(2);
  expect(onApply).not.toHaveBeenCalled();
});

it("distinguishes no matches from a failed search and keeps legacy list responses usable", async () => {
  vi.stubGlobal("fetch", vi.fn().mockResolvedValueOnce(response({ ...result, results: [] }))
    .mockResolvedValueOnce(response([{ symbol: "BRK/B", provider: "test" }])));
  const { field } = picker("brk/");
  expect(await screen.findByText(/No matching symbols/)).toBeInTheDocument();
  fireEvent.change(field, { target: { value: "brk/b" } });
  expect(await screen.findByRole("option", { name: /BRK\/B.*test/ })).toBeInTheDocument();
});

it.each([null, { ...result, query: "other" }, { results: {} }, { results: [null] },
  { results: [{ symbol: " " }] }, { results: [{ symbol: "MSFT", exchange: {} }] }])(
  "rejects a malformed or mismatched answer (%#)", async body => {
    vi.stubGlobal("fetch", vi.fn(async () => response(body)));
    await expect(searchSymbolsQuery("brk/")).rejects.toThrow();
  });

it("prevents a shortened or different subject from being applied or saved", async () => {
  vi.stubGlobal("fetch", vi.fn(async () => response([])));
  const { field, onApply, onSaveDefault } = picker("SYNTHETIC123456789");
  expect(field).toHaveAttribute("aria-invalid", "true");
  const apply = screen.getByRole("button", { name: "Apply scope" });
  const save = screen.getByRole("button", { name: "Save as my default" });
  expect(apply).toBeDisabled();
  expect(save).toBeDisabled();
  fireEvent.click(apply);
  fireEvent.click(save);
  expect(onApply).not.toHaveBeenCalled();
  expect(onSaveDefault).not.toHaveBeenCalled();
  fireEvent.change(field, { target: { value: "SYNTH" } });
  expect(apply).toBeEnabled();
  expect(save).toBeEnabled();
});
