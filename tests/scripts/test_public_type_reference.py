"""The C# lexer and the parallel type reference give the results of a plain serial scan."""
from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT))

from tools.schema_control import contracts  # noqa: E402
from tools.source_reference import public_types  # noqa: E402


def lex(source: str) -> list[tuple[str, str, int]]:
    return [(token.kind, token.text, token.line) for token in contracts._tokenize(source)]


class LexerTests(unittest.TestCase):
    def test_strings_hide_comments_quotes_and_newlines(self):
        self.assertEqual(lex('a "//x \\" y" @"c:\\"/* z\n*/ $@"q""r" \'"\' """raw "" \n""" b'), [
            ("identifier", "a", 1), ("string", '"//x \\" y"', 1), ("string", '@"c:\\"', 1), ("string", '$@"q""r"', 2),
            ("string", "'\"'", 2), ("string", '"""raw "" \n"""', 2), ("identifier", "b", 3)])

    def test_operators_numbers_and_lone_prefixes(self):
        self.assertEqual([text for _, text, _ in lex("x=>y??z?.w<=1.5e3m @id $ \\u")],
                         ["x", "=>", "y", "??", "z", "?.", "w", "<=", "1.5e3m", "@", "id", "$", "\\", "u"])

    def test_unterminated_forms_end_at_the_end_of_the_source(self):
        self.assertEqual(lex("a /* b"), [("identifier", "a", 1)])
        self.assertEqual(lex("a // b"), [("identifier", "a", 1)])
        self.assertEqual(lex('a "b'), [("identifier", "a", 1), ("string", '"b', 1)])

    def test_characters_outside_ascii_keep_their_python_classification(self):
        self.assertEqual(lex("é1 ²x ½ a\u2028b"), [("identifier", "é1", 1), ("number", "²x", 1), ("symbol", "½", 1),
                                                    ("identifier", "a", 1), ("identifier", "b", 1)])


class ParallelCollectTests(unittest.TestCase):
    def test_worker_processes_return_the_serial_result_in_order(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            for index in range(12):
                path = root / f"src/Synthetic.M{index % 3}/Type{index}.cs"
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(f"namespace S;\n/// <summary>Number {index}.</summary>\npublic sealed class Type{index}\n"
                                f"{{\n    public string Name(string value = \"{index}\") => value;\n}}\n", encoding="utf-8")
            serial = public_types.collect(root)
            with patch.object(public_types, "PARALLEL_FILES", 1), patch.object(public_types.os, "cpu_count", return_value=2):
                parallel = public_types.collect(root)
        self.assertEqual(len(serial), 12)
        self.assertEqual(serial, parallel)


if __name__ == "__main__":
    unittest.main()
