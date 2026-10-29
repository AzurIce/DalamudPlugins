from __future__ import annotations

import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from dev_releases import (  # noqa: E402
    dev_version,
    plan_selection,
    plugin_source_prefixes,
    read_project_version,
    select_stable_tag,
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

    def test_select_stable_tag_picks_the_newest_stable_version(self) -> None:
        tags = [
            "Example-dev-v1.0.0.9",
            "Example-v1.0.0.2",
            "Example-v1.0.0.10",
            "Example-v1.0.0.1",
            "Other-v9.9.9.9",
        ]
        self.assertEqual("Example-v1.0.0.10", select_stable_tag("Example", tags))

    def test_select_stable_tag_ignores_malformed_and_dev_tags(self) -> None:
        self.assertIsNone(select_stable_tag("Example", ["Example-dev-v1.0.0.1"]))
        self.assertIsNone(select_stable_tag("Example", ["Example-v1.0.0"]))
        self.assertIsNone(select_stable_tag("Example", []))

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


class PlanSelectionTests(unittest.TestCase):
    def make_repo(self, directory: str) -> Path:
        root = Path(directory)
        project = root / "plugins/Example/Example.csproj"
        project.parent.mkdir(parents=True)
        project.write_text(
            "<Project><PropertyGroup><Version>1.2.3.0</Version></PropertyGroup></Project>",
            encoding="utf-8",
        )
        for command in (
            ["git", "init", "-q"],
            ["git", "config", "user.email", "test@example.com"],
            ["git", "config", "user.name", "Test"],
            ["git", "add", "-A"],
            ["git", "commit", "-q", "-m", "first"],
            ["git", "tag", "Example-v1.2.3.0"],
        ):
            subprocess.run(command, cwd=root, check=True, capture_output=True)
        return root

    def add_commit(self, root: Path) -> None:
        (root / "plugins/Example/Example.cs").write_text("// change\n", encoding="utf-8")
        subprocess.run(["git", "add", "-A"], cwd=root, check=True, capture_output=True)
        subprocess.run(
            ["git", "commit", "-q", "-m", "change"],
            cwd=root,
            check=True,
            capture_output=True,
        )

    def plugin(self) -> dict:
        return {
            "internalName": "Example",
            "project": "plugins/Example/Example.csproj",
        }

    def test_plan_selection_skips_plugins_without_a_stable_release(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            project = root / "plugins/Example/Example.csproj"
            project.parent.mkdir(parents=True)
            project.write_text(
                "<Project><PropertyGroup><Version>1.2.3.0</Version></PropertyGroup></Project>",
                encoding="utf-8",
            )
            self.assertEqual([], plan_selection(root, [self.plugin()]))

    def test_plan_selection_counts_commits_since_the_stable_tag(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = self.make_repo(directory)
            plans = plan_selection(root, [self.plugin()])
            self.assertEqual(1, len(plans))
            self.assertEqual("1.2.3.1", plans[0].version)
            self.add_commit(root)
            plans = plan_selection(root, [self.plugin()])
            self.assertEqual("1.2.3.2", plans[0].version)


if __name__ == "__main__":
    unittest.main()