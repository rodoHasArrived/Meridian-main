import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { focusRouteTargetWhenReady } from "./app-shell.route-target";

let root: HTMLElement;
let cancel: () => void;

function mountWorkbench() {
  const main = document.createElement("main");
  main.id = "workbench-content";
  main.tabIndex = -1;
  document.body.append(main);
  return main;
}

function mountLock(main: HTMLElement) {
  const target = document.createElement("section");
  target.id = "month-lock";
  main.append(target);
  return target;
}

function openPicker() {
  const dialog = document.createElement("div");
  dialog.setAttribute("role", "dialog");
  dialog.setAttribute("aria-modal", "true");
  const subject = document.createElement("input");
  dialog.append(subject);
  document.body.append(dialog);
  subject.focus();
  return subject;
}

beforeEach(() => {
  vi.useFakeTimers();
  root = mountWorkbench();
});

afterEach(() => {
  cancel?.();
  document.body.replaceChildren();
  vi.useRealTimers();
});

it("finds the lock after the signed-in shell replaces the original workbench", async () => {
  cancel = focusRouteTargetWhenReady(root, "month-lock", root.id);
  root.remove();
  const live = mountWorkbench();
  const target = mountLock(live);
  await Promise.resolve();
  expect(target).toHaveFocus();
  const subject = openPicker();
  vi.advanceTimersByTime(4_000);
  expect(subject).toHaveFocus();
});

it("keeps focus in the scope picker when the fallback deadline expires", () => {
  cancel = focusRouteTargetWhenReady(root, "month-lock", root.id);
  const subject = openPicker();
  vi.advanceTimersByTime(4_000);
  expect(subject).toHaveFocus();
});

it("keeps the dialog in control when the destination mounts during input", async () => {
  cancel = focusRouteTargetWhenReady(root, "month-lock", root.id);
  const subject = openPicker();
  const target = mountLock(root);
  await Promise.resolve();
  expect(subject).toHaveFocus();
  expect(target).not.toHaveAttribute("tabindex");
});

it("still focuses a late destination after falling back to the workbench", async () => {
  cancel = focusRouteTargetWhenReady(root, "month-lock", root.id);
  vi.advanceTimersByTime(4_000);
  expect(root).toHaveFocus();
  const target = mountLock(root);
  await Promise.resolve();
  expect(target).toHaveFocus();
  root.focus();
  expect(target).not.toHaveAttribute("tabindex");
});

it("stops watching on navigation or after the final deadline", async () => {
  cancel = focusRouteTargetWhenReady(root, "month-lock", root.id);
  cancel();
  vi.advanceTimersByTime(4_000);
  expect(root).not.toHaveFocus();
  cancel = focusRouteTargetWhenReady(root, "month-lock", root.id);
  vi.advanceTimersByTime(15_000);
  const target = mountLock(root);
  await Promise.resolve();
  expect(target).not.toHaveFocus();
});

it("protects an already active dialog even for a ready anchor", () => {
  mountLock(root);
  const subject = openPicker();
  cancel = focusRouteTargetWhenReady(root, "month-lock", root.id);
  expect(subject).toHaveFocus();
});

it("still focuses an existing destination and an ordinary navigation without a hash", () => {
  const target = mountLock(root);
  cancel = focusRouteTargetWhenReady(root, "month-lock", root.id);
  expect(target).toHaveFocus();
  cancel();
  cancel = focusRouteTargetWhenReady(root, null, root.id);
  expect(root).toHaveFocus();
});
