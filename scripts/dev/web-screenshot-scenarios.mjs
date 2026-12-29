import { createRequire } from "node:module";
import path from "node:path";
import { pathToFileURL } from "node:url";

/** Load the same TypeScript registry used by Vite previews and Vitest. */
export async function loadScreenshotScenarioModule(dashboardDir) {
  const dashboardRequire = createRequire(path.join(dashboardDir, "package.json"));
  let server;
  try {
    const { createServer } = await import(pathToFileURL(dashboardRequire.resolve("vite")).href);
    server = await createServer({
      root: dashboardDir,
      configFile: false,
      server: { middlewareMode: true, hmr: false, ws: false },
      optimizeDeps: { noDiscovery: true, include: [] },
      resolve: { alias: { "@": path.join(dashboardDir, "src") } },
      appType: "custom"
    });
    const module = await server.ssrLoadModule("/src/scenarios/index.ts");
    return { module, close: () => server.close() };
  } catch (cause) {
    await server?.close();
    throw new Error(`Could not load screenshot scenarios from ${dashboardDir}/src/scenarios/index.ts: ${cause.message}`, { cause });
  }
}

/**
 * Scenario overrides win over JSON fixtures. Legacy fixture lookups are exact
 * GET paths: a fixture for an index must never hide an unregistered child or write.
 */
export function createScreenshotApiResolver(module, fixtureRoutes, { scenarioId, strict = false } = {}) {
  const scenario = module.getScenario(scenarioId ?? "accounting.normal");
  const runtime = module.createScenarioRuntime(scenario, { strict, explicitOnly: false });
  return {
    scenario,
    resolve(url, method = "GET") {
      const pathname = new URL(url, "http://meridian.local").pathname;
      const hasScenarioOverride = scenario.responses.some((route) =>
        new URL(route.path, "http://meridian.local").pathname === pathname
      );
      // Precedence: the scenario's own routes, then the screenshot fixture for this exact path,
      // then (for a selected scenario) its generic dev-fixture fallback. Consulting the generic
      // fallback first made every route outside the scenario render the bare dev fixtures instead
      // of the screenshot fixtures its readiness texts are written against, so a scenario capture
      // of such a route (e.g. Journal Entries) could never become ready.
      if (hasScenarioOverride) {
        const response = module.resolveScenarioResponse(scenario, url, method);
        if (response) return response;
      }
      if (!hasScenarioOverride && method.toUpperCase() === "GET" && Object.hasOwn(fixtureRoutes, pathname)) {
        return { status: 200, body: fixtureRoutes[pathname] };
      }
      if (scenarioId) {
        const response = module.resolveScenarioResponse(scenario, url, method);
        if (response) return response;
      }
      // This also resolves explicitly registered shared supporting fixtures.
      // Strict runtimes retain unexpected requests even when the UI catches them.
      const response = runtime.resolve(url, method);
      if (!response) runtime.assertNoUnexpectedRequests();
      return response ?? { status: 404, body: {} };
    },
    assertNoUnexpectedRequests: () => runtime.assertNoUnexpectedRequests(),
    unexpectedRequests: runtime.unexpectedRequests
  };
}

/** Add the URL selector and readiness contract for the requested scenario. */
export function scenarioCapture(capture, scenario, module) {
  const url = new URL(capture.path, "http://meridian.local");
  const preview = new URL(scenario.previewPath, "http://meridian.local");
  const isPreviewRoute = url.pathname === preview.pathname;
  if (isPreviewRoute) {
    for (const [key, value] of preview.searchParams) url.searchParams.set(key, value);
  }
  url.searchParams.set("scenario", scenario.id);
  // Authentication can precede the workspace request in an accounting scenario.
  const sharedResponse = scenario.responses.find((route) => route.path === "/api/workstation/accounting")?.response
    ?? scenario.responses[0]?.response;
  const payload = sharedResponse?.body;
  const fallbackTexts = sharedResponse?.status >= 400
    ? [payload?.detail ?? payload?.title]
    : scenario.id.endsWith(".empty")
      ? ["Reconciliation break queue", "No reconciliation breaks in the current queue."]
      : ["Reconciliation run", "Reconciliation break queue", payload?.breakQueue?.[0]?.strategyName, payload?.breakQueue?.[0]?.reason];
  // Scenario readiness describes its preview route. Other routes (for example the
  // close plan approvals) have their own headings, payload rows and selector checks.
  const populated = sharedResponse?.status < 400 && !scenario.id.endsWith(".empty");
  const captureTexts = isPreviewRoute && (!populated || scenario.replaceCaptureTexts) ? [] : capture.waitForTexts ?? [];
  const previewTexts = scenario.waitForTexts ?? fallbackTexts.filter(Boolean);
  return {
    ...capture,
    path: `${url.pathname}${url.search}${url.hash}`,
    name: `${capture.name}-${scenario.id.replaceAll(".", "-")}`,
    scenario: scenario.id,
    // Empty/error previews must prove their own state instead of waiting for the
    // populated capture's selected row and inspector, which should not exist.
    waitForText: isPreviewRoute && !populated ? previewTexts[0] : capture.waitForText,
    waitForSelectors: isPreviewRoute && !populated ? [] : capture.waitForSelectors,
    previewUrl: module.scenarioPreviewUrl(scenario),
    waitForTexts: [...new Set([
      ...captureTexts,
      ...(isPreviewRoute ? previewTexts : [])
    ])],
    waitForAbsentTexts: [...new Set([
      ...(capture.waitForAbsentTexts ?? []),
      ...(isPreviewRoute ? scenario.waitForAbsentTexts ?? [] : [])
    ])]
  };
}

/** Install the response adapter before navigation, reporting failures to capture. */
export async function setupScenarioApiMocking(page, resolver, onError) {
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    // Vite source imports such as /workstation/src/lib/api/*.ts are not APIs.
    if (!url.pathname.startsWith("/api/")) return route.continue();
    try {
      const response = resolver.resolve(request.url(), request.method());
      if (response.delayMs) await new Promise((resolve) => setTimeout(resolve, response.delayMs));
      await route.fulfill({
        status: response.status,
        contentType: "application/json",
        headers: response.headers,
        body: JSON.stringify(response.body)
      });
    } catch (error) {
      onError(`API scenario failure for ${request.method()} ${url.pathname}${url.search}: ${error.message}`);
      await route.fulfill({
        status: 500,
        contentType: "application/json",
        headers: { "x-meridian-scenario": resolver.scenario.id },
        body: JSON.stringify({ title: "Screenshot scenario request failed", detail: error.message, status: 500 })
      }).catch(() => undefined);
    }
  });
}
