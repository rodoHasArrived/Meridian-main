import importlib.util
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("check_token_parity", ROOT / "scripts/check_token_parity.py")
parity = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(parity)


class TokenParityGraphTests(unittest.TestCase):
    def files(self):
        return {name: (ROOT / "tokens" / name).read_text(encoding="utf-8") for name in parity.CLOSURE}

    def test_current_values_and_theme_inputs_resolve_in_all_four_appearances(self):
        import json
        files = self.files()
        manifest = json.loads((ROOT / "tokens/parity-manifest.json").read_text(encoding="utf-8"))
        self.assertEqual([], parity.token_value_findings(manifest, files))
        self.assertEqual([], parity.theme_findings(files))

    def test_unguarded_os_dark_alias_recreates_the_forced_light_cycle(self):
        files = self.files()
        guarded = ':root:not([data-theme="light"])'
        self.assertIn(guarded, files["colors-dark.css"])
        files["colors-dark.css"] = files["colors-dark.css"].replace(guarded, ":root")
        envs = parity.mode_envs([files[name] for name in parity.CLOSURE])
        self.assertIsNone(parity.resolve_token("--accent", envs["forced-light"]))
        self.assertIsNone(parity.resolve_token("--theme-accent", envs["forced-light"]))
        self.assertTrue(any("forced-light --theme-accent" in finding for finding in parity.theme_findings(files)))
        findings = parity.token_value_findings({"tokens": {"--accent": {"light": "#C56343", "dark": "#D88466"}}}, files)
        self.assertTrue(any("--accent forced-light" in finding and "cyclic" in finding for finding in findings))

    def test_a_forced_light_alias_can_reference_an_independent_theme_input(self):
        envs = parity.mode_envs([
            ':root { --theme-accent:#C56343; --accent:var(--theme-accent); }',
            '@media (prefers-color-scheme:dark) { :root:not([data-theme="light"]) { --theme-accent:var(--accent); --accent:#D88466; } }',
            ':root[data-theme="light"] { --accent:var(--theme-accent, #C56343); }',
        ])
        self.assertEqual("#c56343", parity.resolve_token("--accent", envs["forced-light"]))
        self.assertEqual("#d88466", parity.resolve_token("--accent", envs["auto"]))

    def test_split_automatic_rules_aggregate_mirrors_without_affecting_forced_light(self):
        css = """
            @media (prefers-color-scheme:dark) {
                :root { --accent:#D88466; }
                :root:not([data-theme="light"]) { --theme-accent:var(--accent); }
            }
            :root[data-theme="dark"] { --accent:#D88466; --theme-accent:var(--accent); }
            :root[data-theme="light"] { --accent:var(--theme-accent); }
        """
        envs = parity.mode_envs([':root {--theme-accent:#C56343; --accent:var(--theme-accent);}', css])
        self.assertEqual("var(--accent)", parity.dark_blocks(css)["auto"]["--theme-accent"])
        self.assertEqual("#c56343", parity.resolve_token("--accent", envs["forced-light"]))
        self.assertEqual("#d88466", parity.resolve_token("--accent", envs["auto"]))

    def test_bare_automatic_root_theme_mirror_is_rejected_even_if_current_value_is_safe(self):
        files = self.files()
        files["colors-dark.css"] += """
            @media (prefers-color-scheme:dark) { :root { --theme-bg-canvas:var(--bg); } }
        """
        findings = parity.theme_findings(files)
        self.assertTrue(any("--theme-bg-canvas is re-pointed under a bare :root" in finding for finding in findings))

    def test_os_dark_still_applies_to_forced_light_without_an_exclusion(self):
        envs = parity.mode_envs([
            ':root { --ink:#FFFFFF; }',
            '@media (prefers-color-scheme:dark) { :root { --ink:#000000; } }',
        ])
        self.assertEqual("#000000", parity.resolve_token("--ink", envs["forced-light"]))

    def test_a_dark_value_in_explicit_light_is_rejected(self):
        files = {"colors.css": ':root {--ink:#FFFFFF;}', "colors-dark.css": ':root[data-theme="light"] {--ink:#000000;}'}
        findings = parity.token_value_findings({"tokens": {"--ink": {"light": "#FFFFFF", "dark": "#FFFFFF"}}}, files)
        self.assertTrue(any("--ink forced-light" in finding for finding in findings))

    def test_specificity_beats_later_plain_root_and_print_is_separate(self):
        envs = parity.mode_envs([
            ':root[data-theme="light"] {--ink:#FFFFFF;}',
            ':root {--ink:#000000;} @media print { :root {--ink:#EEEEEE;} }',
        ])
        self.assertEqual("#ffffff", parity.resolve_token("--ink", envs["forced-light"]))
        self.assertEqual("#000000", parity.resolve_token("--ink", envs["light"]))

    def test_a_fallback_inside_a_cycle_does_not_make_the_cycle_valid(self):
        env = {"--a": "var(--b, #FFFFFF)", "--b": "var(--a)", "--outside": "var(--a, #123456)"}
        self.assertIsNone(parity.resolve_token("--a", env))
        self.assertIsNone(parity.resolve_token("--b", env))
        self.assertEqual("#123456", parity.resolve_token("--outside", env))

    def test_fallback_dependencies_participate_in_cycle_detection(self):
        env = {"--a": "var(--present, var(--b))", "--present": "#FFFFFF", "--b": "var(--a)"}
        self.assertEqual({"--a", "--b"}, parity.cyclic_tokens(env))
        self.assertIsNone(parity.resolve_token("--a", env))


    def test_function_fallback_does_not_hide_the_live_color_alias(self):
        env = {"--ink": "rgba(1,2,3,.4)", "--alias": "var(--ink, rgba(9,8,7,.6))"}
        self.assertEqual("rgba(1,2,3,.4)", parity.resolve_token("--alias", env))
        env["--ink"] = "rgba(20,30,40,.7)"
        self.assertEqual("rgba(20,30,40,.7)", parity.resolve_token("--alias", env))

    def test_nested_function_fallback_and_its_aliases_resolve(self):
        env = {"--ink": "#000000", "--alias": "var(--missing, color-mix(in srgb, var(--ink) 10%, transparent))"}
        self.assertEqual("color-mix(in srgb, #000000 10%, transparent)", parity.resolve_token("--alias", env))


class WpfTokenMapTests(unittest.TestCase):
    SHEETS = {name: "" for name in parity.CLOSURE}
    SHEETS["colors.css"] = (
        ":root { --dim-mix:#000000; --green:#2E7655; --focus:#2D6FB3; "
        "--green-dim:color-mix(in srgb, var(--green) 75%, var(--dim-mix)); "
        "--green-a10:color-mix(in srgb, var(--green) 10%, transparent); "
        "--scrim:rgba(17, 23, 29, 0.52); }")

    def findings(self, mapping, colours):
        xaml = "".join(f'<Color x:Key="{key}">{value}</Color>' for key, value in colours.items())
        return parity.wpf_findings(mapping, xaml, self.SHEETS)[1]

    def test_mapped_opaque_tinted_and_desktop_opacity_colours_pass(self):
        mapping = {"map": {"Green": "--green", "GreenTint": "--green-a10",
                           "FocusTint": {"token": "--focus", "alpha": 0.2}},
                   "divergences": {"GreenDim": {"token": "--green-dim", "reason": "80% shade"}},
                   "wpfOnly": {"Ticker": "desktop only"}}
        colours = {"Green": "#2E7655", "GreenTint": "#1A2E7655", "FocusTint": "#332D6FB3",
                   "GreenDim": "#255E44", "Ticker": "#0A0A12"}
        self.assertEqual([], self.findings(mapping, colours))

    def test_a_mapped_colour_that_differs_in_colour_or_opacity_fails(self):
        mapping = {"map": {"Green": "--green", "GreenTint": "--green-a10"}}
        found = self.findings(mapping, {"Green": "#2E7755", "GreenTint": "#332E7655"})
        self.assertTrue(any("Green is #2E7755 but --green is #2E7655" in line for line in found))
        self.assertTrue(any(line.startswith("WPF      GreenTint is") for line in found))
        self.assertEqual(2, len(found))

    def test_an_unlisted_or_doubly_listed_or_vanished_colour_fails(self):
        mapping = {"map": {"Green": "--green", "Gone": "--green"}, "wpfOnly": {"Green": "also here"}}
        found = self.findings(mapping, {"Green": "#2E7655", "New": "#123456"})
        self.assertTrue(any("New (#123456) is in ThemeTokens.xaml but not in" in line for line in found))
        self.assertTrue(any("Green is listed under map and wpfOnly" in line for line in found))
        self.assertTrue(any("Gone is listed under map but ThemeTokens.xaml has no such colour" in line for line in found))

    def test_a_divergence_cannot_outlive_the_difference_or_lack_a_reason(self):
        mapping = {"divergences": {"GreenDim": {"token": "--green-dim", "reason": "80% shade"},
                                   "Scrim": {"token": "--scrim", "reason": " "}}}
        found = self.findings(mapping, {"GreenDim": "#235940", "Scrim": "#80000000"})
        self.assertTrue(any("GreenDim is recorded as diverging from --green-dim but now equals it" in line for line in found))
        self.assertTrue(any("Scrim is a recorded divergence without a reason" in line for line in found))

    def test_an_unknown_token_or_an_empty_wpf_only_reason_fails(self):
        mapping = {"map": {"Green": "--no-such-token"}, "wpfOnly": {"Ticker": ""}}
        found = self.findings(mapping, {"Green": "#2E7655", "Ticker": "#0A0A12"})
        self.assertTrue(any("Green names --no-such-token" in line for line in found))
        self.assertTrue(any("Ticker is declared wpfOnly without a reason" in line for line in found))

    def test_the_pass_is_skipped_when_the_desktop_is_not_present(self):
        original = parity.WPF_TOKENS
        parity.WPF_TOKENS = Path("no/such/ThemeTokens.xaml")
        try:
            self.assertEqual((None, []), parity.wpf_pass(self.SHEETS))
        finally:
            parity.WPF_TOKENS = original

    def test_the_committed_map_accounts_for_the_desktop_palette(self):
        if not (ROOT.parent / parity.WPF_TOKENS).exists():
            self.skipTest("package used standalone")
        files = {name: (ROOT / "tokens" / name).read_text(encoding="utf-8") for name in parity.CLOSURE}
        count, found = parity.wpf_pass(files)
        self.assertEqual([], found)
        self.assertGreater(count, 100)


if __name__ == "__main__":
    unittest.main()
