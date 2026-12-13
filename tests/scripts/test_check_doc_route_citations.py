"""Include the canonical-doc route citation regressions in the canonical script lane."""
import importlib.util
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "canonical_doc_route_citation_cases", ROOT / "build/scripts/docs/tests/test_check_doc_route_citations.py")
cases = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = cases
SPEC.loader.exec_module(cases)


class CheckDocRouteCitationsTests(cases.CheckDocRouteCitationsTests):
    """Keep the canonical runner module identity while reusing the regressions."""

    def test_repository_canonical_docs_have_no_new_unresolved_routes(self) -> None:
        new, _, _, _ = cases.check.evaluate(ROOT)
        self.assertEqual([finding.render() for finding in new], [])

    def test_repository_canonical_docs_have_no_new_method_mismatches(self) -> None:
        new, _, _, _ = cases.check.evaluate_methods(ROOT)
        self.assertEqual([finding.render() for finding in new], [])
