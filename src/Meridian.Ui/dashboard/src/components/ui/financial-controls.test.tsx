import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, it } from "vitest";
import { clearSessionDensity, DENSITY_STORAGE_KEY, readEffectiveDensity } from "@/lib/density";
import { DensityPreference } from "./density-toggle";
import { FormRow } from "./form";
import { Input } from "./input";
import { DatePicker } from "./date-picker";
import { TextArea } from "./text-area";
import { Select } from "./select";
import { NumberInput } from "./number-input";

afterEach(() => {
  clearSessionDensity();
  document.body.removeAttribute("data-theme-density");
  localStorage.removeItem(DENSITY_STORAGE_KEY);
});

it("connects labels and feedback while preserving an existing description", () => {
  render(<>
    <span id="units">USD</span>
    <FormRow label="Cash" error="Check value"><Input required aria-describedby="units" /></FormRow>
    <FormRow label="Book" hint="Reporting basis"><Select /></FormRow>
    <FormRow label="Quantity" disabledReason="Period closed"><NumberInput disabled /></FormRow>
    <FormRow label="As of" hint="Use trade date"><DatePicker /></FormRow>
    <TextArea label="Explanation" error="Enter a reason" />
  </>);
  expect(screen.getByLabelText("Cash")).toBeRequired();
  expect(screen.getByLabelText("Cash")).toHaveAccessibleDescription("USD Check value");
  expect(screen.getByLabelText("Cash")).toHaveAttribute("aria-invalid", "true");
  expect(screen.getByLabelText("Book")).toHaveAccessibleDescription("Reporting basis");
  expect(screen.getByLabelText("Quantity")).toHaveAccessibleDescription("Period closed");
  expect(screen.getByLabelText("As of")).toHaveAccessibleDescription(/Use trade date/);
  expect(screen.getByLabelText("Explanation")).toHaveAccessibleDescription("Enter a reason");
});

it("previews a density for this session and restores the saved preference", async () => {
  const user = userEvent.setup();
  localStorage.setItem(DENSITY_STORAGE_KEY, "spacious");
  render(<DensityPreference />);
  const session = screen.getByRole("checkbox", { name: "Use for this session only" });
  await user.click(session);
  await user.click(screen.getByRole("radio", { name: "Compact" }));
  expect(readEffectiveDensity()).toBe("compact");
  expect(localStorage.getItem(DENSITY_STORAGE_KEY)).toBe("spacious");
  await user.click(session);
  expect(document.body).toHaveAttribute("data-theme-density", "spacious");
});
