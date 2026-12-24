import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import { ConfirmationHost } from "@/components/meridian/confirmation-host";
import { SymbolUniverseManager } from "@/components/data/symbol-universe-manager";

describe("SymbolUniverseManager", () => {
  it("removes a symbol only after the named confirmation", async () => {
    const user = userEvent.setup();
    const onDelete = vi.fn().mockResolvedValue(undefined);
    render(
      <MemoryRouter>
        <SymbolUniverseManager
          symbols={[{ symbol: "QQQ", exchange: "SMART", currency: "USD", subscribeTrades: true, subscribeDepth: false, status: "configured", dataFilesCount: 0 }]}
          onAdd={vi.fn()} onUpdate={vi.fn()} onDelete={onDelete} />
        <ConfirmationHost />
      </MemoryRouter>
    );
    const remove = screen.getAllByRole("button").at(-1)!;
    await user.click(remove);
    await user.click(await screen.findByRole("button", { name: "Cancel" }));
    expect(onDelete).not.toHaveBeenCalled();
    await user.click(remove);
    await screen.findByRole("dialog", { name: "Remove QQQ from the trading universe?" });
    await user.click(screen.getByRole("button", { name: "Remove QQQ" }));
    await waitFor(() => expect(onDelete).toHaveBeenCalledExactlyOnceWith("QQQ"));
  });

  it("names the add-symbol dialog from its title and description", async () => {
    const user = userEvent.setup();
    render(
      <SymbolUniverseManager
        symbols={[]}
        onAdd={vi.fn().mockResolvedValue(undefined)}
        onUpdate={vi.fn().mockResolvedValue(undefined)}
        onDelete={vi.fn().mockResolvedValue(undefined)}
      />
    );

    await user.click(screen.getByRole("button", { name: /add symbol/i }));

    const dialog = screen.getByRole("dialog", { name: /add symbol/i });
    expect(dialog).toHaveAccessibleDescription("Configure a symbol for market data collection and trading.");
  });
});
