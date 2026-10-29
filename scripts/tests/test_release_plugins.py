from __future__ import annotations

import io
import json
import tempfile
import unittest
import zipfile
from pathlib import Path

import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from plugin_repo import RepoError  # noqa: E402
from release_plugins import plugin_from_tag, prepare_plans, selected_plugins  # noqa: E402


def write_package(root: Path, version: str) -> None:
    package_path = root / "plugins/Example/bin/x64/Release/Example/latest.zip"
    package_path.parent.mkdir(parents=True)
    manifest = {
        "Name": "Example",
        "InternalName": "Example",
        "AssemblyVersion": version,
        "DalamudApiLevel": 15,
    }
    output = io.BytesIO()
    with zipfile.ZipFile(output, "w") as archive:
        archive.writestr("Example.json", json.dumps(manifest))
    package_path.write_bytes(output.getvalue())


def catalog() -> dict:
    return {
        "repository": "AzurIce/DalamudPlugins",
        "defaultBranch": "main",
        "plugins": [
            {
                "internalName": "Example",
                "project": "plugins/Example/Example.csproj",
                "repoPath": "plugins/Example",
            }
        ],
    }


class ReleasePluginTests(unittest.TestCase):
    def test_all_selects_catalog_plugins(self) -> None:
        self.assertEqual("Example", selected_plugins(catalog(), "All")[0]["internalName"])

    def test_plugin_from_tag_selects_catalog_plugin(self) -> None:
        plugin = plugin_from_tag(catalog(), "Example-v1.2.3.4")
        self.assertEqual("Example", plugin["internalName"])

    def test_plugin_from_tag_rejects_invalid_version(self) -> None:
        with self.assertRaises(RepoError):
            plugin_from_tag(catalog(), "Example-v1.2.3")

    def test_prepare_plans_reads_built_package(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_package(root, "1.2.3.4")
            plans = prepare_plans(root, catalog(), "Example", [])
            self.assertEqual("Example-v1.2.3.4", plans[0].tag)

    def test_prepare_plans_rejects_older_version(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_package(root, "1.2.3.4")
            releases = [
                {
                    "tag_name": "Example-v2.0.0.0",
                    "draft": False,
                    "prerelease": False,
                }
            ]
            with self.assertRaises(RepoError):
                prepare_plans(root, catalog(), "Example", releases)

    def test_prepare_plans_rejects_version_below_dev_build(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_package(root, "1.2.3.4")
            releases = [
                {
                    "tag_name": "Example-dev-v1.2.3.9",
                    "draft": False,
                    "prerelease": True,
                }
            ]
            with self.assertRaises(RepoError):
                prepare_plans(root, catalog(), "Example", releases)

    def test_prepare_plans_allows_replacing_draft(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_package(root, "1.2.3.4")
            draft = {
                "tag_name": "Example-v1.2.3.4",
                "draft": True,
                "prerelease": False,
            }
            plans = prepare_plans(root, catalog(), "Example", [draft])
            self.assertIs(draft, plans[0].existing_draft)


if __name__ == "__main__":
    unittest.main()
