import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { renderWithRouter } from "@/test/render";
import type { SetupGeneratedPricesDto } from "@/types";
import { GeneratedPricesSection, type GeneratedPricesApi } from "./generated-prices-section";

const off: SetupGeneratedPricesDto = {
  savedEnabled: false,
  runningEnabled: false,
  setOutsideFile: false,
  summary: "Generated prices are off.",
  realSources: ["Stooq"],
  enableConsequences: ["Generated prices are made up for demonstration.", "Real sources are also active (Stooq)."]
};
const on: SetupGeneratedPricesDto = { ...off, savedEnabled: true, runningEnabled: true, summary: "Generated prices are on." };

function api(overrides: Partial<GeneratedPricesApi> = {}): GeneratedPricesApi {
  return {
    load: vi.fn().mockResolvedValue(off),
    update: vi.fn().mockResolvedValue({ applied: true, message: on.summary, state: on }),
    ...overrides
  };
}

describe("GeneratedPricesSection", () => {
  it("shows the consequences and needs an acknowledgement before turning on", async () => {
    const user = userEvent.setup();
    const client = api();
    const onChanged = vi.fn();
    renderWithRouter(<GeneratedPricesSection api={client} onChanged={onChanged} />);

    const enable = await screen.findByRole("button", { name: "Turn on generated prices" });
    expect(screen.getByText("Off")).toBeInTheDocument();
    expect(screen.getByText(/Real sources are also active/)).toBeInTheDocument();
    expect(enable).toBeDisabled();

    await user.click(screen.getByLabelText("I understand these are not real prices"));
    await user.click(enable);

    expect(client.update).toHaveBeenCalledWith({ enabled: true, expectedCurrent: false, acknowledgeConsequences: true });
    expect(await screen.findByRole("status")).toHaveTextContent("Generated prices are on.");
    expect(screen.getByText("On")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Turn off generated prices" })).toBeEnabled();
    expect(onChanged).toHaveBeenCalledOnce();
  });

  it("does not show a saved change as on while the running host has not taken it", async () => {
    renderWithRouter(<GeneratedPricesSection onChanged={vi.fn()} api={api({
      load: vi.fn().mockResolvedValue({ ...on, runningEnabled: false, summary: "Restart the host." })
    })} />);

    expect(await screen.findByText("Restart needed")).toBeInTheDocument();
    expect(screen.queryByText("On")).not.toBeInTheDocument();
  });

  it("shows a source turned on by the environment as on, with no switch that could not work", async () => {
    renderWithRouter(<GeneratedPricesSection onChanged={vi.fn()} api={api({
      load: vi.fn().mockResolvedValue({ ...off, runningEnabled: true, setOutsideFile: true, summary: "Turned on by the environment." })
    })} />);

    expect(await screen.findByText("On")).toBeInTheDocument();
    expect(screen.getByText("Turned on by the environment.")).toBeInTheDocument();
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
  });

  it("offers no switch when the configuration could not be read", async () => {
    renderWithRouter(<GeneratedPricesSection onChanged={vi.fn()} api={api({
      load: vi.fn().mockResolvedValue({ ...off, savedEnabled: null, runningEnabled: null, summary: "The host configuration could not be read." })
    })} />);

    expect(await screen.findByText("Not reported")).toBeInTheDocument();
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
  });

  it.each([
    [403, /requires the ManageProviders and ModifyConfig permissions/],
    [422, /host refused the change/],
    [undefined, /could not be confirmed/]
  ])("reads the setting again after a failed change (%s)", async (status, text) => {
    const user = userEvent.setup();
    const onChanged = vi.fn();
    const client = api({ update: vi.fn().mockRejectedValue(Object.assign(new Error("failed"), { status })) });
    renderWithRouter(<GeneratedPricesSection api={client} onChanged={onChanged} />);

    await user.click(await screen.findByLabelText("I understand these are not real prices"));
    await user.click(screen.getByRole("button", { name: "Turn on generated prices" }));

    expect(await screen.findByRole("alert")).toHaveTextContent(text);
    await waitFor(() => expect(client.load).toHaveBeenCalledTimes(2));
    expect(await screen.findByRole("button", { name: "Turn on generated prices" })).toBeDisabled();
    expect(onChanged).not.toHaveBeenCalled();
  });
});
