from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from dev_releases import (  # noqa: E402
    dev_version,
    plugin_source_prefixes,
    read_project_version,
    skip_reason,
    touches_plugin,
)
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


class ChangeDetectionTests(unittest.TestCase):
    def plugin(self) -> dict:
        return {
            "internalName": "Example",
            "project": "plugins/Example/Example.csproj",
        }

    def make_root(self, directory: str) -> Path:
        root = Path(directory)
        project = root / "plugins/Example/Example.csproj"
        project.parent.mkdir(parents=True)
        project.write_text("<Project />", encoding="utf-8")
        return root

    def test_touches_plugin_matches_plugin_sources(self) -> None:
        self.assertTrue(
            touches_plugin({"plugins/Example/Example.cs"}, ["plugins/Example/"])
        )
        self.assertFalse(
            touches_plugin({"plugins/Other/Other.cs"}, ["plugins/Example/"])
        )

    def test_touches_plugin_matches_shared_build_inputs(self) -> None:
        self.assertTrue(touches_plugin({"Directory.Build.targets"}, ["plugins/Example/"]))

    def test_plugin_source_prefixes_includes_referenced_libraries(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            project = root / "plugins/Example/Example.csproj"
            project.parent.mkdir(parents=True)
            (root / "libraries/Lib").mkdir(parents=True)
            project.write_text(
                "<Project><ItemGroup>"
                '<ProjectReference Include="../../libraries/Lib/Lib.csproj" />'
                "</ItemGroup></Project>",
                encoding="utf-8",
            )
            self.assertEqual(
                ["libraries/Lib/", "plugins/Example/"],
                plugin_source_prefixes(root, self.plugin()),
            )

    def test_skip_reason_builds_without_dev_release(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = self.make_root(directory)
            self.assertIsNone(skip_reason(root, self.plugin(), [], False, {}))

    def test_skip_reason_skips_unchanged_plugin(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = self.make_root(directory)
            commit = "a" * 40
            releases = [
                {
                    "tag_name": "Example-dev-v1.0.0.5",
                    "draft": False,
                    "prerelease": True,
                    "target_commitish": commit,
                }
            ]
            reason = skip_reason(root, self.plugin(), releases, False, {commit: {"plugins/Other/Other.cs"}})
            self.assertEqual(f"no changes since {commit[:7]}", reason)

    def test_skip_reason_builds_when_sources_changed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = self.make_root(directory)
            commit = "b" * 40
            releases = [
                {
                    "tag_name": "Example-dev-v1.0.0.5",
                    "draft": False,
                    "prerelease": True,
                    "target_commitish": commit,
                }
            ]
            cache = {commit: {"plugins/Example/Example.cs"}}
            self.assertIsNone(skip_reason(root, self.plugin(), releases, False, cache))

    def test_skip_reason_force_builds_everything(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = self.make_root(directory)
            commit = "c" * 40
            releases = [
                {
                    "tag_name": "Example-dev-v1.0.0.5",
                    "draft": False,
                    "prerelease": True,
                    "target_commitish": commit,
                }
            ]
            cache = {commit: {"plugins/Other/Other.cs"}}
            self.assertIsNone(skip_reason(root, self.plugin(), releases, True, cache))


if __name__ == "__main__":
    unittest.main()