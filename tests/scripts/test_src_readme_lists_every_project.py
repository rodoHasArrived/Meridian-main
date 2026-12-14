"""`src/README.md` is the front door to the source tree, so it names every project.

It listed 23 of 45 projects before this check existed: a project was added to `src/` and
nothing asked for a row here.
"""

from __future__ import annotations

import re
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
SRC_ROOT = REPO_ROOT / "src"
README = SRC_ROOT / "README.md"
PROJECT_SUFFIXES = (".csproj", ".fsproj")


def project_names(src_root: Path) -> list[str]:
    """Directories directly under `src/` that hold a project file."""
    return sorted(
        directory.name
        for directory in src_root.iterdir()
        if directory.is_dir()
        and any(child.suffix in PROJECT_SUFFIXES for child in directory.iterdir() if child.is_file())
    )


def unlisted_projects(readme_text: str, names: list[str]) -> list[str]:
    """Project names the README never mentions as a whole word (so `Meridian.Ui` does not
    count as a mention of `Meridian.Ui.Shared`, nor the reverse)."""
    return [
        name
        for name in names
        if not re.search(r"(?<![\w.])" + re.escape(name) + r"(?![\w]|\.\w)", readme_text)
    ]


class SrcReadmeListsEveryProjectTests(unittest.TestCase):
    def test_every_project_is_named(self) -> None:
        names = project_names(SRC_ROOT)
        self.assertGreater(len(names), 0, "found no projects under src/; the check is not looking at the tree")

        missing = unlisted_projects(README.read_text(encoding="utf-8"), names)

        self.assertEqual(
            missing,
            [],
            "src/README.md does not name these projects. Add each to the table under "
            "'Key folders and files', linking its README when it has one.",
        )

    def test_every_linked_readme_exists(self) -> None:
        links = re.findall(r"\]\((Meridian[^)#]*README\.md)\)", README.read_text(encoding="utf-8"))
        self.assertGreater(len(links), 0)

        broken = sorted({link for link in links if not (SRC_ROOT / link).is_file()})

        self.assertEqual(broken, [], "src/README.md links to READMEs that do not exist.")

    def test_a_prefix_of_a_longer_name_is_not_a_mention(self) -> None:
        text = "[Meridian.Ui.Shared](Meridian.Ui.Shared/README.md) and `Meridian.Storage.Accounting`."

        self.assertEqual(
            unlisted_projects(text, ["Meridian.Storage", "Meridian.Storage.Accounting", "Meridian.Ui", "Meridian.Ui.Shared"]),
            ["Meridian.Storage", "Meridian.Ui"],
        )

    def test_a_name_at_the_end_of_a_sentence_is_a_mention(self) -> None:
        self.assertEqual(unlisted_projects("The host is Meridian.Storage.", ["Meridian.Storage"]), [])


if __name__ == "__main__":
    unittest.main()
