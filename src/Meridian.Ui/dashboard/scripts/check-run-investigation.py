"""Playwright check against the loopback Meridian investigation test and backend-connected Vite."""
import os
import re
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from playwright.sync_api import expect, sync_playwright

base = os.environ.get("MERIDIAN_WEB_TEST_URL", "http://127.0.0.1:5182/workstation")
assert urlparse(base).hostname in ("127.0.0.1", "localhost")
out = Path(os.environ.get("MERIDIAN_BROWSER_EVIDENCE", "/tmp/meridian-run-evidence"))
out.mkdir(parents=True, exist_ok=True)
expect.set_options(timeout=30000)

with sync_playwright() as automation:
    browser = automation.chromium.launch(executable_path=os.environ.get("CHROMIUM", "/usr/bin/chromium"))
    page = browser.new_page(viewport={"width": 1440, "height": 940})
    page.set_default_timeout(45000)
    errors = []
    requests = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    page.on("response", lambda res: requests.append((res.status, res.url)))
    # Only shell identity, activation and environment controls are outside this test host.
    page.route("**/api/workstation/first-run/", lambda route: route.fulfill(json={"isComplete": True, "workspace": {"isSample": True, "badge": "Synthetic"}}))
    page.route("**/api/demo/mode", lambda route: route.fulfill(json={"enabled": True, "provenance": "seeded"}))
    page.route("**/api/auth/me", lambda route: route.fulfill(json={"username": "ops-user", "permissionNames": ["ViewStrategies", "ViewTrades"]}))

    def snapshot(name):
        page.screenshot(path=out / (name + ".png"), full_page=True)
        assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), name
        print(name, page.url, flush=True)

    def query():
        return parse_qs(urlparse(page.url).query)

    try:
        page.goto(base + "/strategy", wait_until="domcontentloaded")
        search = page.get_by_role("searchbox", name=re.compile("Search retained strategy runs", re.I))
        search.fill("result-01")
        row = page.get_by_role("row").filter(has_text="result-01").filter(has=page.get_by_role("link", name=re.compile("Investigate result")))
        expect(row).to_have_count(1)
        snapshot("history")
        row.get_by_role("link", name=re.compile("Investigate result")).press("Enter")
        evidence = page.get_by_role("region", name="Run investigation")
        expect(evidence.get_by_text("SPY", exact=True).first).to_be_visible()
        assert query()["runId"] == ["result-01"]
        evidence.get_by_role("button", name="SPY", exact=True).press("Enter")
        evidence.get_by_role("button", name=re.compile("Inspect fill")).first.click()
        selected = query()["fillId"]
        fills = evidence.get_by_label("Search fills")
        fills.fill("no-matching-order")
        expect(evidence.get_by_text("No matching fills.")).to_be_visible()
        fills.fill("SPY")
        snapshot("attribution")
        with page.expect_response("**/result-01/ledger/trial-balance*") as trial, \
                page.expect_response("**/result-01/ledger/journal*") as journal:
            evidence.get_by_role("link", name="Open run ledger").click()
        assert trial.value.ok and journal.value.ok
        page.get_by_role("link", name="Return to investigation").click()
        expect(evidence.get_by_text(re.compile("^Fill .*Order"))).to_be_visible()
        assert query()["fillId"] == selected and query()["symbol"] == ["SPY"]
        expect(fills).to_have_value("SPY")
        evidence.get_by_role("button", name="Cash flows").click()
        expect(evidence.get_by_text(re.compile("assumed currency|Cash-flow evidence unavailable"))).to_be_visible()
        evidence.get_by_role("button", name="Equity & drawdown").click()
        expect(evidence.get_by_role("img", name="Equity and drawdown curve for Metric transport strategy")).to_be_visible()
        page.set_viewport_size({"width": 1280, "height": 800})
        snapshot("curve")
        page.reload(wait_until="domcontentloaded")
        expect(evidence.get_by_role("img", name="Equity and drawdown curve for Metric transport strategy")).to_be_visible()
        evidence.get_by_role("button", name="Review evidence").click()
        expect(evidence.get_by_text(re.compile("^Generated "))).to_be_visible()
        evidence.get_by_role("link", name="Return to runs").click()
        expect(search).to_have_value("result-01")
        page.get_by_role("link", name=re.compile("Compare runs and review promotions")).click()
        for run in ("result-01", "result-02"):
            library_row = page.get_by_role("row").filter(
                has=page.get_by_role("link", name="Investigate result " + run, exact=True))
            expect(library_row).to_contain_text("1.20")
            box = library_row.get_by_role("checkbox")
            box.click()
            expect(box).to_be_checked()
        page.get_by_role("button", name=re.compile("^Compare 2 runs", re.I)).click()
        page.get_by_role("button", name=re.compile("^Inspect differences", re.I)).click()
        expect(page.get_by_label(re.compile("Strategy run diff for")).first).to_be_visible()
        snapshot("comparison")
        page.get_by_role("link", name="Investigate result result-01").last.click()
        evidence.get_by_role("link", name="Return to comparison").click()
        expect(page.get_by_label(re.compile("Strategy run diff for")).first).to_be_visible()
        assert query()["compare"] == ["result-01,result-02"]
        page.goto(base + "/portfolio/attribution?runId=result-01&symbol=SPY&fillId=unknown")
        expect(evidence.get_by_text("Selected fill unavailable for this scope.")).to_be_visible()
        page.goto(base + "/portfolio/attribution?runId=result-09")
        expect(evidence.get_by_text("Attribution unavailable.")).to_be_visible()
        expect(evidence.get_by_text("Fill evidence unavailable.")).to_be_visible()
        snapshot("partial")
        page.goto(base + "/portfolio/attribution?runId=missing")
        expect(evidence.get_by_text("Run unavailable in this operating scope.")).to_be_visible()
        expect(evidence.get_by_role("table")).to_have_count(0)
        snapshot("missing")
        page.go_back()
        expect(evidence.get_by_text("Attribution unavailable.")).to_be_visible()
        page.go_forward()
        expect(evidence.get_by_text("Run unavailable in this operating scope.")).to_be_visible()
        page.goto(base + "/portfolio/attribution?runId=foreign")
        expect(evidence.get_by_text("Run unavailable in this operating scope.")).to_be_visible()
        assert any(s == 404 and "foreign/portfolio-drill-in" in url for s, url in requests)
        page.goto(base + "/trading?runId=paper-01&promotionId=promotion-01#promotion-gate-panel")
        record = page.get_by_role("region", name="Promotion evidence")
        expect(record).to_contain_text("audit-01")
        snapshot("promotion")
        record.get_by_role("link", name="Investigate source result").click()
        expect(evidence.get_by_text("SPY", exact=True).first).to_be_visible()
        assert query()["runId"] == ["result-01"]
        page.goto(base + "/trading?runId=wrong&promotionId=promotion-01#promotion-gate-panel")
        expect(page.get_by_text("No unique retained decision matches this link.")).to_be_visible()
        assert not errors, errors
        for route in ["runs/history", "result-01/portfolio-drill-in", "runs/compare", "runs/diff", "review-packet"]:
            assert any(status == 200 and route in url for status, url in requests), route
    except Exception:
        print(page.locator("body").inner_text()[-2200:], errors, flush=True)
        page.screenshot(path=out / "failure.png")
        raise
    finally:
        (out / "requests.txt").write_text("\n".join(f"{status} {url}" for status, url in requests))
        browser.close()
