import { fireEvent, render, screen, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { axe } from "jest-axe";
import { describe, expect, it } from "vitest";
import type { ConfigurationChangeStatus } from "@/screens/settings-change-impact";
import { effectiveConfigurationHref } from "@/screens/settings-change-impact";
import {
  SettingsEffectiveConfigurationSection,
  describeEffectiveSource,
  filterEffectiveEntries,
  isPendingPath,
  type EffectiveConfigurationResponse
} from "@/screens/settings-effective-configuration";

const response: EffectiveConfigurationResponse = {
  timestamp: "2026-11-30T05:00:00Z",
  overlayFile: "appsettings.Staging.json",
  entries: [
    { key: "alpaca.feed", value: "sip", source: "env:MDC_ALPACA_FEED", impact: "ReconnectProvider", overriddenValue: "iex" },
    { key: "alpaca.secretKey", value: "[set]", source: "env:MDC_ALPACA_SECRET_KEY", impact: "ReconnectProvider", overriddenValue: null },
    { key: "pipeline.finalFlushTimeoutSeconds", value: "90", source: "overlay:appsettings.Staging.json", impact: "RestartHost", overriddenValue: "30" },
    { key: "storage.namingConvention", value: "BySymbol", source: "default", impact: "RestartHost" },
    { key: "dataRoot", value: "data", source: "config", impact: "RestartHost" }
  ],
  environmentOverrides: []
};

const noPending: ConfigurationChangeStatus = {
  impact: "Live",
  changes: [],
  pendingChanges: [],
  savedAtUtc: null,
  requiresRestart: false,
  requiresReconnect: false
};

const findRow = (key: string) => screen.findByRole("row", { name: key });

function renderSection(options: {
  path?: string;
  load?: () => Promise<EffectiveConfigurationResponse>;
  changes?: ConfigurationChangeStatus;
} = {}) {
  return render(
    <MemoryRouter initialEntries={[options.path ?? "/settings/diagnostics/advanced"]}>
      <SettingsEffectiveConfigurationSection
        loadConfiguration={options.load ?? (() => Promise.resolve(response))}
        loadChanges={() => Promise.resolve(options.changes ?? noPending)}
      />
    </MemoryRouter>
  );
}

describe("SettingsEffectiveConfigurationSection", () => {
  it("shows the running value, its environment source, and the file value it replaced", async () => {
    renderSection();

    const row = await findRow("alpaca.feed");
    expect(row).toHaveTextContent("sip");
    expect(row).toHaveTextContent("Replaces iex");
    expect(row).toHaveTextContent("Environment variable");
    expect(row).toHaveTextContent("MDC_ALPACA_FEED");
    expect(row).toHaveTextContent("don’t take effect while this variable is set");
    expect(row).toHaveTextContent("Provider reconnect");
  });

  it("never shows a replaced value for a secret", async () => {
    renderSection();

    const row = await findRow("alpaca.secretKey");
    expect(row).toHaveTextContent("[set]");
    expect(row).not.toHaveTextContent("Replaces");
  });

  it("labels overlay-file values and reports the overlay in the summary", async () => {
    renderSection();

    const row = await findRow("pipeline.finalFlushTimeoutSeconds");
    expect(row).toHaveTextContent("Overlay file");
    expect(row).toHaveTextContent("Replaces 30");
    expect(screen.getByText(/overlay appsettings\.Staging\.json/)).toBeInTheDocument();
    expect(screen.getByText(/3 overridden outside the saved file/)).toBeInTheDocument();
  });

  it("filters by search text and reports when nothing matches", async () => {
    renderSection();
    await findRow("alpaca.feed");

    fireEvent.change(screen.getByRole("searchbox", { name: /Search settings/ }), { target: { value: "storage" } });
    expect(screen.queryByRole("row", { name: "alpaca.feed" })).toBeNull();
    expect(screen.getByRole("row", { name: "storage.namingConvention" })).toBeInTheDocument();

    fireEvent.change(screen.getByRole("searchbox", { name: /Search settings/ }), { target: { value: "no-such-setting" } });
    expect(screen.getByText(/No settings match/)).toBeInTheDocument();
  });

  it("opens filtered to the setting named in a banner link and marks pending changes", async () => {
    const link = effectiveConfigurationHref("alpaca.feed");
    renderSection({
      path: link.replace("#effective-configuration", ""),
      changes: { ...noPending, pendingChanges: [{ path: "alpaca", impact: "ReconnectProvider" }] }
    });

    const row = await findRow("alpaca.feed");
    expect(screen.getByRole("searchbox", { name: /Search settings/ })).toHaveValue("alpaca.feed");
    expect(screen.queryByRole("row", { name: "dataRoot" })).toBeNull();
    expect(within(row).getByText("Saved change pending")).toBeInTheDocument();
  });

  it("has no axe violations with overrides, pending changes, and an overlay", async () => {
    const { container } = renderSection({
      changes: { ...noPending, pendingChanges: [{ path: "alpaca", impact: "ReconnectProvider" }] }
    });
    await findRow("alpaca.feed");

    const results = await axe(container);
    expect(results.violations).toHaveLength(0);
  });

  it("explains a permission denial instead of showing an error", async () => {
    renderSection({ load: () => Promise.reject(Object.assign(new Error("denied"), { status: 403 })) });

    expect(await screen.findByText(/requires the ViewConfig permission/)).toBeInTheDocument();
  });

  it("offers a retry when the endpoint fails", async () => {
    renderSection({ load: () => Promise.reject(new Error("unavailable")) });

    expect(await screen.findByText(/Effective configuration is unavailable/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retry" })).toBeInTheDocument();
  });
});

describe("effective configuration helpers", () => {
  it("describes each source kind", () => {
    expect(describeEffectiveSource("env:MDC_X")).toEqual({ kind: "environment", label: "Environment variable", origin: "MDC_X" });
    expect(describeEffectiveSource("overlay:a.json")).toEqual({ kind: "overlay", label: "Overlay file", origin: "a.json" });
    expect(describeEffectiveSource("config").label).toBe("Config file");
    expect(describeEffectiveSource("default").label).toBe("Default");
  });

  it("matches pending paths by section prefix in either direction", () => {
    expect(isPendingPath("alpaca.feed", [{ path: "alpaca" }])).toBe(true);
    expect(isPendingPath("alpaca", [{ path: "alpaca.feed" }])).toBe(true);
    expect(isPendingPath("alpacaExtra.feed", [{ path: "alpaca" }])).toBe(false);
  });

  it("filters by key, value, or source and orders by key", () => {
    expect(filterEffectiveEntries(response.entries, "").map(entry => entry.key))
      .toEqual(["alpaca.feed", "alpaca.secretKey", "dataRoot", "pipeline.finalFlushTimeoutSeconds", "storage.namingConvention"]);
    expect(filterEffectiveEntries(response.entries, "env:").map(entry => entry.key))
      .toEqual(["alpaca.feed", "alpaca.secretKey"]);
  });

  it("links banner paths to the filtered advanced diagnostics view", () => {
    expect(effectiveConfigurationHref("alpaca.feed"))
      .toBe("/settings/diagnostics/advanced?setting=alpaca.feed#effective-configuration");
  });
});
