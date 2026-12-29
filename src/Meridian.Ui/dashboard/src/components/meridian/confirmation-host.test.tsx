import { act, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useNavigate } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import { ConfirmationHost } from "@/components/meridian/confirmation-host";
import { requestConfirmation } from "@/lib/request-confirmation";

const question = { title: "Delete the saved scan \"Pair\"?", consequence: "This cannot be undone.", confirmLabel: "Delete scan", destructive: true };

function Page({ onAnswer }: { onAnswer: (confirmed: boolean) => void }) {
  const navigate = useNavigate();
  return (
    <>
      <button type="button" onClick={() => void requestConfirmation(question).then(onAnswer)}>Delete</button>
      <button type="button" onClick={() => navigate("/other")}>Leave</button>
      <ConfirmationHost />
    </>
  );
}

function open() {
  const onAnswer = vi.fn();
  render(<MemoryRouter><Page onAnswer={onAnswer} /></MemoryRouter>);
  return onAnswer;
}

describe("ConfirmationHost", () => {
  it("names the subject and consequence, starts on Cancel, and returns focus after confirming", async () => {
    const user = userEvent.setup();
    const onAnswer = open();
    await user.click(screen.getByRole("button", { name: "Delete" }));

    const dialog = await screen.findByRole("dialog", { name: question.title });
    expect(dialog).toHaveAccessibleDescription(question.consequence);
    await waitFor(() => expect(screen.getByRole("button", { name: "Cancel" })).toHaveFocus());
    expect(onAnswer).not.toHaveBeenCalled();

    await user.tab();
    await user.keyboard("{Enter}");
    await waitFor(() => expect(onAnswer).toHaveBeenCalledExactlyOnceWith(true));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Delete" })).toHaveFocus();
  });

  it("treats Escape and Cancel as no", async () => {
    const user = userEvent.setup();
    const onAnswer = open();
    await user.click(screen.getByRole("button", { name: "Delete" }));
    await screen.findByRole("dialog");
    await user.keyboard("{Escape}");
    await waitFor(() => expect(onAnswer).toHaveBeenCalledExactlyOnceWith(false));

    await user.click(screen.getByRole("button", { name: "Delete" }));
    await user.click(await screen.findByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(onAnswer).toHaveBeenCalledTimes(2));
    expect(onAnswer).toHaveBeenLastCalledWith(false);
  });

  it("withdraws the question when the page changes", async () => {
    const user = userEvent.setup();
    const onAnswer = open();
    const leave = screen.getByRole("button", { name: "Leave" });
    await user.click(screen.getByRole("button", { name: "Delete" }));
    await screen.findByRole("dialog");
    act(() => leave.click());
    await waitFor(() => expect(onAnswer).toHaveBeenCalledExactlyOnceWith(false));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("answers no to an older question replaced by a newer one, and when nothing can ask", async () => {
    await expect(requestConfirmation(question)).resolves.toBe(false);
    open();
    let first!: Promise<boolean>;
    act(() => { first = requestConfirmation(question); void requestConfirmation({ ...question, title: "Second?" }); });
    await expect(first).resolves.toBe(false);
    expect(await screen.findByRole("dialog", { name: "Second?" })).toBeInTheDocument();
  });
});
