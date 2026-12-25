import path from "node:path";
import { readFileSync } from "node:fs";
import type { IncomingMessage, ServerResponse } from "node:http";
import react from "@vitejs/plugin-react";
import { defineConfig } from "vitest/config";
import type { Plugin, ProxyOptions } from "vite";
import { resolveDevFixture } from "./src/lib/dev-fixtures";
import { getScenario, resolveScenarioResponse, scenarioHeader, unexpectedScenarioRequest } from "./src/scenarios";
import { COVERED_CALL_API_ENDPOINTS, QUANT_API_ENDPOINTS, WORKSTATION_API_ENDPOINTS } from "./src/lib/workstation-endpoints";
import { UI_API_ROUTES } from "./src/lib/ui-api-routes.generated";
import { synchronizeDesignSystemAssets } from "./scripts/sync-design-system-assets.mjs";

/** Includes direct Vite launches from scripts/dev/web-dev.mjs, beyond npm hooks. */
export function createMeridianDesignSystemAssetsPlugin(): Plugin {
  return {
    name: "meridian-design-system-assets",
    buildStart() { synchronizeDesignSystemAssets(); }
  };
}

export const defaultMeridianApiBaseUrl = "http://localhost:8080";
export const meridianDevFixtureHeader = "x-meridian-dev-fixture";
export const meridianApiAvailabilityCacheMs = 2_000;
export const meridianApiAvailabilityTimeoutMs = 200;
export const meridianScreenshotCaptureEnv = "MERIDIAN_SCREENSHOT_CAPTURE";
export const meridianDevSessionHeader = "x-meridian-dev-session";
export type MeridianDevMode = "fixture-only" | "backend-connected";

/** The page URL selects a scenario per request; parallel previews never share mutable state. */
export function createMeridianScenarioPlugin(): Plugin {
  const middleware = async (req: IncomingMessage, res: ServerResponse, next: () => void) => {
    try {
      const requestUrl = new URL(req.url ?? "/", "http://meridian.local");
      if (!requestUrl.pathname.startsWith("/api/")) return next();
      const referer = req.headers.referer;
      const selected = typeof req.headers[scenarioHeader] === "string"
        ? req.headers[scenarioHeader] as string
        : referer ? new URL(referer, "http://meridian.local").searchParams.get("scenario") : null;
      if (selected === null || selected === undefined) return next();

      res.setHeader("Content-Type", "application/json; charset=utf-8");
      res.setHeader("Cache-Control", "no-store");
      res.setHeader(scenarioHeader, selected);
      const scenario = getScenario(selected);
      const response = resolveScenarioResponse(scenario, req.url ?? "/", req.method);
      if (!response) {
        res.statusCode = 501;
        res.end(JSON.stringify({
          status: 501,
          title: "Scenario response unavailable",
          detail: unexpectedScenarioRequest(scenario, req.url ?? "/", req.method ?? "GET")
        }));
        return;
      }
      if (response.delayMs) {
        // A disconnected preview must release its pending delay.
        await new Promise<void>((resolve) => {
          const finish = () => { clearTimeout(timer); res.off("close", finish); resolve(); };
          const timer = setTimeout(finish, response.delayMs);
          res.once("close", finish);
        });
      }
      if (res.destroyed) return;
      res.statusCode = response.status;
      for (const [name, value] of Object.entries(response.headers ?? {})) res.setHeader(name, value);
      res.end(req.method === "HEAD" || response.status === 204 ? "" : JSON.stringify(response.body));
    } catch (error) {
      res.statusCode = 400;
      res.setHeader("Content-Type", "application/json; charset=utf-8");
      res.setHeader("Cache-Control", "no-store");
      res.setHeader(scenarioHeader, "invalid");
      res.end(JSON.stringify({ status: 400, title: "Invalid preview scenario", detail: String(error) }));
    }
  };
  return {
    name: "meridian-api-scenarios",
    configureServer(server) { server.middlewares.use(middleware); },
    configurePreviewServer(server) { server.middlewares.use(middleware); }
  };
}

export interface MeridianApiAvailabilityProbe {
  isAvailable: () => Promise<boolean>;
}

export function resolveMeridianApiBaseUrl(env: NodeJS.ProcessEnv = process.env): string {
  const configured = env.MERIDIAN_API_BASE_URL ?? env.VITE_MERIDIAN_API_BASE_URL;
  return (configured?.trim() || defaultMeridianApiBaseUrl).replace(/\/+$/, "");
}

export function resolveMeridianDevMode(env: NodeJS.ProcessEnv = process.env): MeridianDevMode | undefined {
  const serverMode = env.MERIDIAN_DEV_MODE?.trim() || undefined;
  const clientMode = env.VITE_MERIDIAN_DEV_MODE?.trim() || undefined;
  for (const mode of [serverMode, clientMode]) {
    if (mode !== undefined && mode !== "fixture-only" && mode !== "backend-connected") {
      throw new Error(`Invalid Meridian development mode "${mode}". Use fixture-only or backend-connected.`);
    }
  }
  if (serverMode && clientMode && serverMode !== clientMode) {
    throw new Error("MERIDIAN_DEV_MODE and VITE_MERIDIAN_DEV_MODE must select the same development mode.");
  }
  return (serverMode ?? clientMode) as MeridianDevMode | undefined;
}

export function resolveViteHmrConfig(env: NodeJS.ProcessEnv = process.env): false | undefined {
  const value = env[meridianScreenshotCaptureEnv]?.trim().toLowerCase();
  return value === "1" || value === "true" || value === "yes" ? false : undefined;
}

export function createMeridianDevSessionPlugin(env: NodeJS.ProcessEnv = process.env): Plugin {
  const session = env.MERIDIAN_DEV_SESSION?.trim();
  return {
    name: "meridian-dev-session",
    apply: "serve",
    configureServer(server) {
      if (session) {
        server.middlewares.use((_req, res, next) => {
          res.setHeader(meridianDevSessionHeader, session);
          next();
        });
      }
    }
  };
}

export function createMeridianApiAvailabilityProbe(
  target = resolveMeridianApiBaseUrl(),
  {
    cacheMs = meridianApiAvailabilityCacheMs,
    timeoutMs = meridianApiAvailabilityTimeoutMs,
    fetchImpl = globalThis.fetch,
    now = () => Date.now()
  }: {
    cacheMs?: number;
    timeoutMs?: number;
    fetchImpl?: typeof fetch;
    now?: () => number;
  } = {}
): MeridianApiAvailabilityProbe {
  let cached: { checkedAt: number; available: boolean } | null = null;
  let pending: Promise<boolean> | null = null;

  return {
    async isAvailable() {
      const currentTime = now();
      if (cached && currentTime - cached.checkedAt < cacheMs) {
        return cached.available;
      }

      if (pending) {
        return pending;
      }

      pending = probeMeridianApiTarget(target, timeoutMs, fetchImpl)
        .then((available) => {
          cached = { checkedAt: now(), available };
          return available;
        })
        .finally(() => {
          pending = null;
        });

      return pending;
    }
  };
}

/**
 * Who is operating when there is no host at all. The shell verifies the caller before it opens, so
 * fixture-only mode must answer. It is not a shared fixture: a session with a host never falls back to it.
 */
const fixtureOnlyOperator = {
  username: "fixture-operator", role: "Admin", companyId: null, permissions: "None", permissionNames: [], isLocalOperator: true
};

export function createMeridianApiFallbackBypass(
  target = resolveMeridianApiBaseUrl(),
  availabilityProbe: MeridianApiAvailabilityProbe = createMeridianApiAvailabilityProbe(target),
  mode = resolveMeridianDevMode()
): NonNullable<ProxyOptions["bypass"]> {
  return async (req, res) => {
    if (!res || mode === "backend-connected") {
      return undefined;
    }

    const fixture = isDevelopmentFixtureRequest(req) ? resolveDevFixture<unknown>(req.url ?? "") : undefined;
    if (mode === "fixture-only") {
      if (req.method === "GET" && req.url?.split("?")[0] === UI_API_ROUTES.AuthApiMe) {
        writeDevelopmentFixtureResponse(req, res, fixtureOnlyOperator);
      } else if (fixture === undefined) {
        writeUnsupportedFixtureResponse(req, res);
      } else {
        writeDevelopmentFixtureResponse(req, res, fixture);
      }
      return req.url ?? "";
    }

    if (fixture === undefined || await availabilityProbe.isAvailable()) {
      return undefined;
    }

    writeDevelopmentFixtureResponse(req, res, fixture);
    return req.url ?? "";
  };
}

export function createMeridianApiProxy(
  target = resolveMeridianApiBaseUrl(),
  mode = resolveMeridianDevMode()
): Record<string, ProxyOptions> {
  return {
    "/api": {
      target,
      changeOrigin: true,
      secure: false,
      bypass: createMeridianApiFallbackBypass(target, undefined, mode)
    }
  };
}

async function probeMeridianApiTarget(target: string, timeoutMs: number, fetchImpl: typeof fetch): Promise<boolean> {
  if (!fetchImpl) {
    return false;
  }

  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), timeoutMs);

  try {
    const response = await fetchImpl(new URL("/healthz", `${target}/`).toString(), {
      method: "GET",
      signal: controller.signal,
      headers: {
        Accept: "application/json,text/plain,*/*"
      }
    });
    return response.ok;
  } catch {
    return false;
  } finally {
    clearTimeout(timeout);
  }
}

function isDevelopmentFixtureRequest(req: IncomingMessage): boolean {
  if (req.method === "GET" || req.method === "HEAD") {
    return req.url?.startsWith("/api/") === true;
  }

  const cleanPath = req.url?.split("?")[0];
  return req.method === "POST" && (
    cleanPath === QUANT_API_ENDPOINTS.parameters ||
    cleanPath === COVERED_CALL_API_ENDPOINTS.chainPreview ||
    cleanPath === WORKSTATION_API_ENDPOINTS.evidenceVaultSearch ||
    isEvidenceWorkbenchDemoPost(cleanPath)
  );
}

function isEvidenceWorkbenchDemoPost(cleanPath?: string): boolean {
  return cleanPath?.startsWith(`${WORKSTATION_API_ENDPOINTS.evidenceSubjects}/`) === true &&
    (cleanPath.endsWith("/validate") || cleanPath.endsWith("/export-manifest"));
}

function writeDevelopmentFixtureResponse(req: IncomingMessage, res: ServerResponse, fixture: unknown) {
  const body = req.method === "HEAD" ? "" : JSON.stringify(fixture);

  res.statusCode = 200;
  res.setHeader("Content-Type", "application/json; charset=utf-8");
  res.setHeader("Cache-Control", "no-store");
  res.setHeader(meridianDevFixtureHeader, "true");
  res.end(body);
}

function writeUnsupportedFixtureResponse(req: IncomingMessage, res: ServerResponse) {
  res.statusCode = 501;
  res.setHeader("Content-Type", "application/json; charset=utf-8");
  res.setHeader("Cache-Control", "no-store");
  res.end(req.method === "HEAD" ? "" : JSON.stringify({
    title: "Development fixture unavailable",
    detail: `No fixture supports ${req.method ?? "GET"} ${req.url ?? "/api"}. Start backend-connected mode to use the Meridian host.`,
    mode: "fixture-only"
  }));
}

const apiBaseUrl = resolveMeridianApiBaseUrl();
const devMode = resolveMeridianDevMode();
const appRoot = path.resolve(__dirname);

// Read at config time, in Node, so package.json never enters the client module graph. A
// default `import packageJson from "../package.json"` in application code inlines the whole
// manifest into the emitted chunk -- every dependency name and pinned version, and every npm
// script body -- to render one version string (#2684). Injecting the single field keeps the
// manifest out of the bundle by construction rather than relying on JSON tree-shaking, and
// stops a dependency bump or script rename from rewriting the committed bundle.
const { version: appVersion } = JSON.parse(
  readFileSync(path.resolve(__dirname, "package.json"), "utf8")
) as { version: string };

// HTML-linked assets are emitted as files. Keep imports of the same asset on that URL too,
// regardless of whether the HTML or JavaScript pipeline processes the asset first.
const htmlLinkedAssets = new Set(
  Array.from(
    readFileSync(path.resolve(__dirname, "index.html"), "utf8").matchAll(/\shref="\/(src\/[^"?#]+)"/g),
    (match) => path.resolve(appRoot, match[1])
  )
);

/** Defers to Vite's size limit except for assets already linked by the entry HTML. */
export function meridianAssetsInlineLimit(filePath: string): boolean | undefined {
  return htmlLinkedAssets.has(path.resolve(filePath)) ? false : undefined;
}

export default defineConfig({
  root: appRoot,
  base: "/workstation/",
  plugins: [createMeridianDesignSystemAssetsPlugin(), react(), createMeridianDevSessionPlugin(), createMeridianScenarioPlugin()],
  define: {
    __APP_VERSION__: JSON.stringify(appVersion),
    "import.meta.env.VITE_MERIDIAN_DEV_MODE": JSON.stringify(devMode ?? "")
  },
  server: {
    hmr: resolveViteHmrConfig(),
    proxy: createMeridianApiProxy(apiBaseUrl, devMode)
  },
  preview: {
    proxy: createMeridianApiProxy(apiBaseUrl, devMode)
  },
  resolve: {
    alias: {
      "@": path.resolve(__dirname, "src")
    }
  },
  build: {
    outDir: "../wwwroot/workstation",
    emptyOutDir: true,
    assetsInlineLimit: meridianAssetsInlineLimit
  },
  test: {
    globals: true,
    environment: "jsdom",
    setupFiles: "./src/test/setup.ts",
    css: true,
    pool: "forks",
    maxWorkers: 2,
    testTimeout: 15000,
    teardownTimeout: 5000
  }
});
