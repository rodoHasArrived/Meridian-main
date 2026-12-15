import { useState } from "react";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Dialog, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Sheet, SheetBody, SheetContent, SheetHeader, SheetTitle } from "@/components/ui/sheet";
import { Popover } from "@/components/ui/popover";
import { ContextMenu } from "@/components/ui/context-menu";
import { isTopModalOverlay, isTopOverlay, openOverlayCount, pushOverlay, removeOverlay } from "@/components/ui/overlay-stack";

describe("overlay stack", () => {
  it("tracks the innermost overlay and the innermost modal", () => {
    const sheet = Symbol("sheet");
    const dialog = Symbol("dialog");
    const popover = Symbol("popover");
    pushOverlay(sheet);
    pushOverlay(dialog);
    pushOverlay(popover, false);

    expect(isTopOverlay(popover)).toBe(true);
    expect(isTopOverlay(dialog)).toBe(false);
    expect(isTopModalOverlay(dialog)).toBe(true);
    expect(isTopModalOverlay(sheet)).toBe(false);

    removeOverlay(popover);
    removeOverlay(dialog);
    expect(isTopOverlay(sheet)).toBe(true);
    removeOverlay(sheet);
    expect(openOverlayCount()).toBe(0);
    expect(isTopOverlay(sheet)).toBe(false);
  });

  it("closes only the nested dialog on Escape and returns focus to its trigger", async () => {
    const user = userEvent.setup();
    const sheetChange = vi.fn();

    function Harness() {
      const [dialogOpen, setDialogOpen] = useState(false);
      return (
        <Sheet open onOpenChange={sheetChange}>
          <SheetContent aria-labelledby="sheet-title">
            <SheetHeader><SheetTitle id="sheet-title">Views</SheetTitle></SheetHeader>
            <SheetBody>
              <button type="button" onClick={() => setDialogOpen(true)}>Save view</button>
              <Dialog open={dialogOpen} onOpenChange={setDialogOpen}>
                <DialogContent>
                  <DialogHeader><DialogTitle>Save view</DialogTitle></DialogHeader>
                  <input aria-label="View name" />
                </DialogContent>
              </Dialog>
            </SheetBody>
          </SheetContent>
        </Sheet>
      );
    }

    render(<Harness />);
    const trigger = screen.getByRole("button", { name: "Save view" });
    await user.click(trigger);
    await waitFor(() => expect(screen.getByRole("textbox", { name: "View name" })).toHaveFocus());

    await user.keyboard("{Escape}");

    expect(screen.queryByRole("textbox", { name: "View name" })).not.toBeInTheDocument();
    expect(sheetChange).not.toHaveBeenCalled();
    await waitFor(() => expect(trigger).toHaveFocus());

    await user.keyboard("{Escape}");
    expect(sheetChange).toHaveBeenCalledWith(false);
    expect(openOverlayCount()).toBe(1);
  });

  it("closes a popover opened inside a dialog before the dialog", async () => {
    const user = userEvent.setup();
    const dialogChange = vi.fn();
    const popoverClose = vi.fn();

    function Harness() {
      const [anchor, setAnchor] = useState<HTMLButtonElement | null>(null);
      const [popoverOpen, setPopoverOpen] = useState(false);
      return (
        <Dialog open onOpenChange={dialogChange}>
          <DialogContent>
            <DialogHeader><DialogTitle>Scope</DialogTitle></DialogHeader>
            <button ref={setAnchor} type="button" onClick={() => setPopoverOpen(true)}>Details</button>
            <Popover open={popoverOpen} anchorEl={anchor} ariaLabel="Details" onClose={() => { popoverClose(); setPopoverOpen(false); }}>
              <p>Detail text</p>
            </Popover>
          </DialogContent>
        </Dialog>
      );
    }

    render(<Harness />);
    await user.click(screen.getByRole("button", { name: "Details" }));
    expect(screen.getByRole("dialog", { name: "Details" })).toBeInTheDocument();

    await user.keyboard("{Escape}");

    expect(popoverClose).toHaveBeenCalledTimes(1);
    expect(dialogChange).not.toHaveBeenCalled();

    await user.keyboard("{Escape}");
    expect(dialogChange).toHaveBeenCalledWith(false);
  });

  it("closes a context menu opened inside a dialog before the dialog", async () => {
    const user = userEvent.setup();
    const dialogChange = vi.fn();
    const menuClose = vi.fn();

    function Harness() {
      const [menuOpen, setMenuOpen] = useState(false);
      return (
        <Dialog open onOpenChange={dialogChange}>
          <DialogContent>
            <DialogHeader><DialogTitle>Orders</DialogTitle></DialogHeader>
            <button type="button" onClick={() => setMenuOpen(true)}>More</button>
            <ContextMenu
              open={menuOpen}
              position={{ x: 10, y: 10 }}
              label="Order actions"
              items={[{ id: "cancel", label: "Cancel order" }]}
              onClose={() => { menuClose(); setMenuOpen(false); }}
            />
          </DialogContent>
        </Dialog>
      );
    }

    render(<Harness />);
    await user.click(screen.getByRole("button", { name: "More" }));
    await waitFor(() => expect(screen.getByRole("menuitem", { name: "Cancel order" })).toHaveFocus());
    expect(openOverlayCount()).toBe(2);

    await user.keyboard("{Escape}");

    expect(menuClose).toHaveBeenCalledTimes(1);
    expect(dialogChange).not.toHaveBeenCalled();
    expect(screen.queryByRole("menu", { name: "Order actions" })).not.toBeInTheDocument();
    expect(openOverlayCount()).toBe(1);
  });
});
