from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from dev_releases import dev_version, read_project_version  # noqa: E402
from plugin_repo import RepoError  # noqa: E402


class DevVersionTests(unittest.TestCase):
    def test_dev_version_uses_commit_count(self) -> None:
        self.assertEqual("1.2.3.42", dev_version((1, 2, 3, 0), 42))

    def test_dev_version_stays_above_a_high_stable_revision(self) -> None:
        self.assertEqual("1.2.3.8", dev_version((1, 2, 3, 7), 3))

    def test_dev_version_rejects_overflow(self) -> None:
        with self.assertRaises(RepoError):
            dev_version((1, 2, 3, 0), 65536)

    def test_read_project_version(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = Path(directory) / "Example.csproj"
            project.write_text(
                "<Project Sdk=\"Dalamud.NET.Sdk/15.0.0\">\n"
                "  <PropertyGroup>\n"
                "    <Version>0.2.0.1</Version>\n"
                "  </PropertyGroup>\n"
                "</Project>\n",
                encoding="utf-8",
            )
            self.assertEqual((0, 2, 0, 1), read_project_version(project))

    def test_read_project_version_requires_four_parts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = Path(directory) / "Example.csproj"
            project.write_text(
                "<Project><PropertyGroup><Version>1.2.3</Version></PropertyGroup></Project>",
                encoding="utf-8",
            )
            with self.assertRaises(RepoError):
                read_project_version(project)


if __name__ == "__main__":
    unittest.main()
