from __future__ import annotations

import io
import json
import tempfile
import unittest
import zipfile
from pathlib import Path

import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from plugin_repo import (  # noqa: E402
    GitHubClient,
    RepoError,
    generate_repository,
    load_catalog,
    parse_version,
    read_packaged_manifest,
    select_latest_dev_release,
    select_latest_release,
    write_repository,
)


def package(internal_name: str, version: str = "1.2.3.4") -> bytes:
    manifest = {
        "Author": "AzurIce",
        "Name": "Example Plugin",
        "InternalName": internal_name,
        "AssemblyVersion": version,
        "DalamudApiLevel": 15,
        "ApplicableVersion": "any",
    }
    output = io.BytesIO()
    with zipfile.ZipFile(output, "w") as archive:
        archive.writestr(f"{internal_name}.json", json.dumps(manifest))
    return output.getvalue()


CATALOG = {
    "repository": "AzurIce/DalamudPlugins",
    "defaultBranch": "main",
    "plugins": [
        {
            "internalName": "Example",
            "project": "plugins/Example/Example.csproj",
            "repoPath": "plugins/Example",
            "categoryTags": ["utility"],
        }
    ],
}


class FakeClient(GitHubClient):
    def __init__(self, releases: list[dict], packages: dict[int, bytes]) -> None:
        super().__init__()
        self.releases = releases
        self.packages = packages

    def list_releases(self, repository: str) -> list[dict]:
        return self.releases

    def download_asset(self, asset: dict) -> bytes:
        return self.packages[asset["id"]]


class PluginRepoTests(unittest.TestCase):
    def test_parse_version_requires_four_components(self) -> None:
        self.assertEqual((1, 2, 3, 4), parse_version("1.2.3.4"))
        with self.assertRaises(RepoError):
            parse_version("1.2.3")
        with self.assertRaises(RepoError):
            parse_version("1.2.3-beta")

    def test_select_latest_release_ignores_drafts_and_prereleases(self) -> None:
        releases = [
            {"tag_name": "Example-v1.0.0.0", "draft": False, "prerelease": False},
            {"tag_name": "Example-v2.0.0.0", "draft": True, "prerelease": False},
            {"tag_name": "Example-v3.0.0.0", "draft": False, "prerelease": True},
            {"tag_name": "Other-v9.0.0.0", "draft": False, "prerelease": False},
        ]
        selected = select_latest_release("Example", releases)
        self.assertIsNotNone(selected)
        self.assertEqual("Example-v1.0.0.0", selected["tag_name"])

    def test_select_latest_dev_release_ignores_stable_tags(self) -> None:
        releases = [
            {"tag_name": "Example-v2.0.0.0", "draft": False, "prerelease": False},
            {"tag_name": "Example-dev-v1.2.3.9", "draft": False, "prerelease": True},
            {"tag_name": "Example-dev-v1.2.3.10", "draft": False, "prerelease": True},
            {"tag_name": "Other-dev-v9.0.0.0", "draft": False, "prerelease": True},
        ]
        selected = select_latest_dev_release("Example", releases)
        self.assertIsNotNone(selected)
        self.assertEqual("Example-dev-v1.2.3.10", selected["tag_name"])
        self.assertIsNone(select_latest_dev_release("Missing", releases))

    def test_read_packaged_manifest_rejects_duplicates(self) -> None:
        output = io.BytesIO()
        with zipfile.ZipFile(output, "w") as archive:
            archive.writestr("Example.json", "{}")
            archive.writestr("nested/Example.json", "{}")
        with self.assertRaises(RepoError):
            read_packaged_manifest(output.getvalue(), "Example")

    def test_generate_repository_uses_packaged_manifest(self) -> None:
        catalog = {
            "repository": "AzurIce/DalamudPlugins",
            "defaultBranch": "main",
            "plugins": [
                {
                    "internalName": "Example",
                    "project": "plugins/Example/Example.csproj",
                    "repoPath": "plugins/Example",
                    "categoryTags": ["utility"],
                }
            ],
        }
        release = {
            "tag_name": "Example-v1.2.3.4",
            "draft": False,
            "prerelease": False,
            "published_at": "2026-07-20T12:00:00Z",
            "assets": [
                {
                    "id": 42,
                    "name": "latest.zip",
                    "download_count": 7,
                    "browser_download_url": "https://example.invalid/latest.zip",
                    "url": "https://api.example.invalid/assets/42",
                }
            ],
        }
        entries = generate_repository(catalog, FakeClient([release], {42: package("Example")}))
        self.assertEqual(1, len(entries))
        entry = entries[0]
        self.assertEqual("1.2.3.4", entry["AssemblyVersion"])
        self.assertEqual(15, entry["DalamudApiLevel"])
        self.assertEqual(7, entry["DownloadCount"])
        self.assertEqual(["utility"], entry["CategoryTags"])
        self.assertEqual(False, entry["IsHide"])
        self.assertEqual("https://example.invalid/latest.zip", entry["DownloadLinkInstall"])

    def test_generate_repository_exposes_testing_channel(self) -> None:
        stable = {
            "tag_name": "Example-v1.2.3.4",
            "draft": False,
            "prerelease": False,
            "published_at": "2026-07-20T12:00:00Z",
            "assets": [
                {
                    "id": 42,
                    "name": "latest.zip",
                    "download_count": 7,
                    "browser_download_url": "https://example.invalid/latest.zip",
                }
            ],
        }
        dev = {
            "tag_name": "Example-dev-v1.2.3.9",
            "draft": False,
            "prerelease": True,
            "published_at": "2026-07-25T12:00:00Z",
            "assets": [
                {
                    "id": 43,
                    "name": "latest.zip",
                    "download_count": 1,
                    "browser_download_url": "https://example.invalid/dev-latest.zip",
                }
            ],
        }
        entries = generate_repository(
            CATALOG,
            FakeClient(
                [stable, dev],
                {42: package("Example", "1.2.3.4"), 43: package("Example", "1.2.3.9")},
            ),
        )
        entry = entries[0]
        self.assertEqual("1.2.3.4", entry["AssemblyVersion"])
        self.assertEqual("https://example.invalid/latest.zip", entry["DownloadLinkInstall"])
        self.assertEqual("1.2.3.9", entry["TestingAssemblyVersion"])
        self.assertEqual(15, entry["TestingDalamudApiLevel"])
        self.assertEqual("https://example.invalid/dev-latest.zip", entry["DownloadLinkTesting"])

    def test_generate_repository_stays_on_stable_for_old_dev_build(self) -> None:
        stable = {
            "tag_name": "Example-v1.2.3.4",
            "draft": False,
            "prerelease": False,
            "published_at": "2026-07-20T12:00:00Z",
            "assets": [
                {
                    "id": 42,
                    "name": "latest.zip",
                    "download_count": 7,
                    "browser_download_url": "https://example.invalid/latest.zip",
                }
            ],
        }
        dev = {
            "tag_name": "Example-dev-v1.2.3.2",
            "draft": False,
            "prerelease": True,
            "published_at": "2026-07-19T12:00:00Z",
            "assets": [
                {
                    "id": 43,
                    "name": "latest.zip",
                    "download_count": 1,
                    "browser_download_url": "https://example.invalid/dev-latest.zip",
                }
            ],
        }
        entries = generate_repository(
            CATALOG,
            FakeClient(
                [stable, dev],
                {42: package("Example", "1.2.3.4"), 43: package("Example", "1.2.3.2")},
            ),
        )
        entry = entries[0]
        self.assertEqual("1.2.3.4", entry["AssemblyVersion"])
        self.assertEqual("1.2.3.4", entry["TestingAssemblyVersion"])
        self.assertEqual(15, entry["TestingDalamudApiLevel"])
        self.assertEqual("https://example.invalid/latest.zip", entry["DownloadLinkTesting"])

    def test_generate_repository_mirrors_stable_without_dev_build(self) -> None:
        stable = {
            "tag_name": "Example-v1.2.3.4",
            "draft": False,
            "prerelease": False,
            "published_at": "2026-07-20T12:00:00Z",
            "assets": [
                {
                    "id": 42,
                    "name": "latest.zip",
                    "download_count": 7,
                    "browser_download_url": "https://example.invalid/latest.zip",
                }
            ],
        }
        entries = generate_repository(
            CATALOG, FakeClient([stable], {42: package("Example")})
        )
        entry = entries[0]
        self.assertEqual("1.2.3.4", entry["AssemblyVersion"])
        self.assertEqual("1.2.3.4", entry["TestingAssemblyVersion"])
        self.assertEqual(15, entry["TestingDalamudApiLevel"])
        self.assertEqual("https://example.invalid/latest.zip", entry["DownloadLinkTesting"])

    def test_catalog_and_output_are_utf8_json(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            catalog_path = root / "plugins.json"
            catalog_path.write_text(
                json.dumps(
                    {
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
                ),
                encoding="utf-8",
            )
            catalog = load_catalog(catalog_path)
            self.assertEqual("Example", catalog["plugins"][0]["internalName"])

            output_path = root / "repo.json"
            write_repository([{"Name": "艾欧泽亚"}], output_path)
            self.assertIn("艾欧泽亚", output_path.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
