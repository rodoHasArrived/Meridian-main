import { useCallback, useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { useOverlayStackEntry } from "@/components/ui/overlay-stack";
import { cn } from "@/lib/utils";

export interface ContextMenuItem {
  danger?: boolean;
  /** A second line under the label. For a disabled item, say why it is unavailable. */
  description?: ReactNode;
  disabled?: boolean;
  icon?: ReactNode;
  id: string;
  label: ReactNode;
  onSelect?: () => void;
  type?: "item";
}

export interface ContextMenuDivider {
  id: string;
  type: "divider";
}

export type ContextMenuEntry = ContextMenuItem | ContextMenuDivider;

export interface ContextMenuPosition {
  x: number;
  y: number;
}

export interface ContextMenuProps {
  className?: string;
  items: ContextMenuEntry[];
  label?: string;
  onClose: () => void;
  open: boolean;
  position: ContextMenuPosition | null;
}

export function ContextMenu({ className, items, label = "Context menu", onClose, open, position }: ContextMenuProps) {
  const menuRef = useRef<HTMLDivElement>(null);
  // Registered (non-modal) so a Dialog or Sheet that opened this menu leaves its Escape to the menu.
  useOverlayStackEntry(open && position !== null, "context-menu", false);

  useLayoutEffect(() => {
    if (!open || !position || !menuRef.current || typeof window === "undefined") {
      return;
    }

    const rect = menuRef.current.getBoundingClientRect();
    const left = Math.min(position.x, window.innerWidth - rect.width - 8);
    const top = Math.min(position.y, window.innerHeight - rect.height - 8);
    menuRef.current.style.left = `${Math.max(8, left)}px`;
    menuRef.current.style.top = `${Math.max(8, top)}px`;
  }, [open, position]);

  useEffect(() => {
    if (!open) {
      return;
    }

    const timeout = window.setTimeout(() => {
      getEnabledMenuItems(menuRef.current)[0]?.focus();
    }, 0);

    return () => window.clearTimeout(timeout);
  }, [open]);

  const handleMenuKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key === "Escape") {
      event.preventDefault();
      onClose();
      return;
    }

    const targetButton = resolveKeyboardMenuTarget(event, menuRef.current);
    if (!targetButton) {
      return;
    }

    event.preventDefault();
    targetButton.focus();
  };

  if (!open || !position) {
    return null;
  }

  return (
    <>
      <div className="fixed inset-0 z-50" aria-hidden="true" onMouseDown={onClose} />
      <div
        ref={menuRef}
        role="menu"
        aria-label={label}
        className={cn(
          "fixed z-[60] min-w-44 overflow-hidden rounded-[var(--radius-overlay)] border border-border bg-popover py-1 text-sm text-popover-foreground shadow-[0_2px_6px_rgba(0,0,0,0.18)]",
          className
        )}
        onKeyDown={handleMenuKeyDown}
        style={{ left: position.x, top: position.y }}
      >
        {items.map((item) => item.type === "divider" ? (
          <div key={item.id} role="separator" className="my-1 h-px bg-border" />
        ) : (
          <button
            key={item.id}
            type="button"
            role="menuitem"
            disabled={item.disabled}
            className={cn(
              "flex w-full items-center gap-2 px-3 py-2 text-left transition-colors [outline-offset:-2px]",
              "focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]",
              item.disabled
                ? "cursor-not-allowed text-muted-foreground"
                : item.danger ? "text-danger hover:bg-danger/10" : "hover:bg-[var(--ws-row-hover)]"
            )}
            onClick={() => {
              if (item.disabled) {
                return;
              }

              item.onSelect?.();
              onClose();
            }}
          >
            {item.icon ? <span className="inline-flex h-4 w-4 items-center justify-center text-muted-foreground">{item.icon}</span> : null}
            <span className="min-w-0 flex-1">
              <span className="block truncate">{item.label}</span>
              {item.description ? (
                <span className="block whitespace-normal text-xs leading-4 text-muted-foreground">{item.description}</span>
              ) : null}
            </span>
          </button>
        ))}
      </div>
    </>
  );
}

export function useContextMenu() {
  const [position, setPosition] = useState<ContextMenuPosition | null>(null);

  const onContextMenu = useCallback((event: React.MouseEvent<HTMLElement>) => {
    event.preventDefault();
    setPosition({ x: event.clientX, y: event.clientY });
  }, []);

  const openAt = useCallback((next: ContextMenuPosition) => setPosition(next), []);

  const onKeyDown = useCallback((event: React.KeyboardEvent<HTMLElement>) => {
    if (event.key !== "ContextMenu" && !(event.shiftKey && event.key === "F10")) {
      return;
    }

    event.preventDefault();
    const rect = event.currentTarget.getBoundingClientRect();
    setPosition({ x: rect.left + 12, y: rect.bottom + 4 });
  }, []);

  const closeMenu = useCallback(() => setPosition(null), []);

  return {
    closeMenu,
    onContextMenu,
    onKeyDown,
    openAt,
    open: position !== null,
    position
  };
}

function resolveKeyboardMenuTarget(
  event: KeyboardEvent<HTMLDivElement>,
  menu: HTMLDivElement | null
): HTMLButtonElement | null {
  const menuItems = getEnabledMenuItems(menu);
  if (menuItems.length === 0) {
    return null;
  }

  const activeIndex = menuItems.findIndex((item) => item === document.activeElement);
  switch (event.key) {
    case "ArrowDown":
      return menuItems[(Math.max(activeIndex, 0) + 1) % menuItems.length] ?? null;
    case "ArrowUp":
      return menuItems[(activeIndex - 1 + menuItems.length) % menuItems.length] ?? null;
    case "Home":
      return menuItems[0] ?? null;
    case "End":
      return menuItems[menuItems.length - 1] ?? null;
    default:
      return null;
  }
}

function getEnabledMenuItems(menu: HTMLDivElement | null): HTMLButtonElement[] {
  return Array.from(menu?.querySelectorAll<HTMLButtonElement>("button[role='menuitem']:not(:disabled)") ?? []);
}
