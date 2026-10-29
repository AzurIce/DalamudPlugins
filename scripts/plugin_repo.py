#!/usr/bin/env python3

from __future__ import annotations

import argparse
import io
import json
import os
import re
import sys
import urllib.error
import urllib.request
import zipfile
from datetime import datetime
from pathlib import Path, PurePosixPath
from typing import Any


VERSION_PATTERN = re.compile(r"^(\d+)\.(\d+)\.(\d+)\.(\d+)$")
DEV_TAG_MARKER = "-dev-v"
REMOTE_MANIFEST_KEYS = (
    "Author",
    "Name",
    "Punchline",
    "Description",
    "Changelog",
    "Tags",
    "CategoryTags",
    "InternalName",
    "AssemblyVersion",
    "RepoUrl",
    "ApplicableVersion",
    "MinimumDalamudVersion",
    "DalamudApiLevel",
    "LoadRequiredState",
    "LoadSync",
    "LoadPriority",
    "CanUnloadAsync",
    "SupportsProfiles",
    "ImageUrls",
    "IconUrl",
    "AcceptsFeedback",
    "FeedbackMessage",
    "_Dip17Channel",
)


class RepoError(RuntimeError):
    pass


def parse_version(value: str) -> tuple[int, int, int, int]:
    match = VERSION_PATTERN.fullmatch(value)
    if match is None:
        raise RepoError(f"Version '{value}' must contain exactly four numeric components.")
    return tuple(int(component) for component in match.groups())  # type: ignore[return-value]


def release_tag(internal_name: str, version: str) -> str:
    parse_version(version)
    return f"{internal_name}-v{version}"


def dev_release_tag(internal_name: str, version: str) -> str:
    parse_version(version)
    return f"{internal_name}{DEV_TAG_MARKER}{version}"


def list_dev_releases(
    internal_name: str, releases: list[dict[str, Any]]
) -> list[tuple[tuple[int, int, int, int], dict[str, Any]]]:
    prefix = f"{internal_name}{DEV_TAG_MARKER}"
    candidates: list[tuple[tuple[int, int, int, int], dict[str, Any]]] = []
    for release in releases:
        if release.get("draft"):
            continue
        tag = release.get("tag_name")
        if not isinstance(tag, str) or not tag.startswith(prefix):
            continue
        try:
            version = parse_version(tag[len(prefix) :])
        except RepoError:
            continue
        candidates.append((version, release))
    return sorted(candidates, key=lambda candidate: candidate[0], reverse=True)


def select_latest_dev_release(
    internal_name: str, releases: list[dict[str, Any]]
) -> dict[str, Any] | None:
    candidates = list_dev_releases(internal_name, releases)
    return candidates[0][1] if candidates else None


def load_catalog(path: Path) -> dict[str, Any]:
    try:
        catalog = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise RepoError(f"Could not read catalog '{path}': {error}") from error

    repository = catalog.get("repository")
    default_branch = catalog.get("defaultBranch")
    plugins = catalog.get("plugins")
    if not isinstance(repository, str) or repository.count("/") != 1:
        raise RepoError("Catalog repository must use the 'owner/name' format.")
    if not isinstance(default_branch, str) or not default_branch:
        raise RepoError("Catalog defaultBranch must be a non-empty string.")
    if not isinstance(plugins, list) or not plugins:
        raise RepoError("Catalog plugins must be a non-empty array.")

    names: set[str] = set()
    projects: set[str] = set()
    for plugin in plugins:
        if not isinstance(plugin, dict):
            raise RepoError("Every catalog plugin must be an object.")
        internal_name = plugin.get("internalName")
        project = plugin.get("project")
        repo_path = plugin.get("repoPath")
        if not isinstance(internal_name, str) or not internal_name:
            raise RepoError("Every catalog plugin requires an internalName.")
        if not isinstance(project, str) or not project.endswith(".csproj"):
            raise RepoError(f"Plugin {internal_name} requires a .csproj project path.")
        if not isinstance(repo_path, str) or not repo_path:
            raise RepoError(f"Plugin {internal_name} requires a repoPath.")
        category_tags = plugin.get("categoryTags", [])
        if not isinstance(category_tags, list) or not all(
            isinstance(tag, str) and tag for tag in category_tags
        ):
            raise RepoError(f"Plugin {internal_name} categoryTags must be strings.")
        if internal_name in names:
            raise RepoError(f"Duplicate plugin internalName: {internal_name}")
        if project in projects:
            raise RepoError(f"Duplicate plugin project path: {project}")
        names.add(internal_name)
        projects.add(project)

    return catalog


def find_plugin(catalog: dict[str, Any], internal_name: str) -> dict[str, Any]:
    for plugin in catalog["plugins"]:
        if plugin["internalName"].casefold() == internal_name.casefold():
            return plugin
    raise RepoError(f"Plugin '{internal_name}' is not in the publication catalog.")


def select_latest_release(
    internal_name: str, releases: list[dict[str, Any]]
) -> dict[str, Any] | None:
    prefix = f"{internal_name}-v"
    candidates: list[tuple[tuple[int, int, int, int], dict[str, Any]]] = []
    for release in releases:
        if release.get("draft") or release.get("prerelease"):
            continue
        tag = release.get("tag_name")
        if not isinstance(tag, str) or not tag.startswith(prefix):
            continue
        try:
            version = parse_version(tag[len(prefix) :])
        except RepoError:
            continue
        candidates.append((version, release))

    return max(candidates, key=lambda candidate: candidate[0])[1] if candidates else None


def find_asset(release: dict[str, Any], name: str) -> dict[str, Any]:
    matches = [asset for asset in release.get("assets", []) if asset.get("name") == name]
    if len(matches) != 1:
        tag = release.get("tag_name", "<unknown>")
        raise RepoError(f"Release {tag} must contain exactly one asset named '{name}'.")
    return matches[0]


def read_packaged_manifest(package: bytes, internal_name: str) -> dict[str, Any]:
    manifest_name = f"{internal_name}.json"
    try:
        with zipfile.ZipFile(io.BytesIO(package)) as archive:
            candidates = [
                name
                for name in archive.namelist()
                if PurePosixPath(name).name == manifest_name
            ]
            if len(candidates) != 1:
                raise RepoError(
                    f"Package must contain exactly one manifest named '{manifest_name}'."
                )
            with archive.open(candidates[0]) as manifest_file:
                manifest = json.load(manifest_file)
    except (zipfile.BadZipFile, json.JSONDecodeError, UnicodeDecodeError) as error:
        raise RepoError(f"Could not read manifest from package: {error}") from error

    if not isinstance(manifest, dict):
        raise RepoError("Packaged manifest must be a JSON object.")
    return manifest


def release_timestamp(release: dict[str, Any]) -> int:
    timestamp = release.get("published_at") or release.get("created_at")
    if not isinstance(timestamp, str):
        raise RepoError(f"Release {release.get('tag_name')} has no timestamp.")
    try:
        return int(datetime.fromisoformat(timestamp.replace("Z", "+00:00")).timestamp())
    except ValueError as error:
        raise RepoError(f"Release timestamp '{timestamp}' is invalid.") from error


def build_repo_entry(
    catalog: dict[str, Any],
    plugin: dict[str, Any],
    release: dict[str, Any],
    asset: dict[str, Any],
    manifest: dict[str, Any],
) -> dict[str, Any]:
    internal_name = plugin["internalName"]
    version = manifest.get("AssemblyVersion")
    if manifest.get("InternalName") != internal_name:
        raise RepoError(
            f"Package InternalName '{manifest.get('InternalName')}' does not match {internal_name}."
        )
    if not isinstance(version, str):
        raise RepoError(f"Package {internal_name} has no AssemblyVersion.")
    if release.get("tag_name") != release_tag(internal_name, version):
        raise RepoError(
            f"Release tag '{release.get('tag_name')}' does not match packaged version {version}."
        )
    if not isinstance(manifest.get("DalamudApiLevel"), int):
        raise RepoError(f"Package {internal_name} has no numeric DalamudApiLevel.")
    if not isinstance(manifest.get("Name"), str) or not manifest["Name"].strip():
        raise RepoError(f"Package {internal_name} has no display Name.")

    entry = {key: manifest[key] for key in REMOTE_MANIFEST_KEYS if key in manifest}
    if plugin.get("categoryTags"):
        entry["CategoryTags"] = plugin["categoryTags"]
    if plugin.get("iconUrl"):
        entry["IconUrl"] = plugin["iconUrl"]
    if plugin.get("imageUrls"):
        entry["ImageUrls"] = plugin["imageUrls"]

    repository = catalog["repository"]
    default_branch = catalog["defaultBranch"]
    entry["RepoUrl"] = (
        f"https://github.com/{repository}/tree/{default_branch}/{plugin['repoPath']}"
    )
    entry["IsHide"] = False
    entry["IsTestingExclusive"] = False
    entry["LastUpdate"] = release_timestamp(release)
    entry["DownloadCount"] = int(asset.get("download_count", 0))

    download_url = asset.get("browser_download_url")
    if not isinstance(download_url, str) or not download_url:
        raise RepoError(f"Release asset for {internal_name} has no download URL.")
    entry["DownloadLinkInstall"] = download_url
    entry["DownloadLinkUpdate"] = download_url
    entry["DownloadLinkTesting"] = download_url
    return entry


def apply_stable_testing_channel(entry: dict[str, Any]) -> dict[str, Any]:
    entry["TestingAssemblyVersion"] = entry["AssemblyVersion"]
    entry["TestingDalamudApiLevel"] = entry["DalamudApiLevel"]
    # DownloadLinkTesting already points at the stable package.
    return entry


def apply_testing_channel(
    entry: dict[str, Any],
    releases: list[dict[str, Any]],
    client: GitHubClient,
) -> dict[str, Any]:
    internal_name = entry["InternalName"]
    release = select_latest_dev_release(internal_name, releases)
    if release is None:
        return apply_stable_testing_channel(entry)
    asset = find_asset(release, "latest.zip")
    manifest = read_packaged_manifest(client.download_asset(asset), internal_name)
    version = manifest.get("AssemblyVersion")
    if not isinstance(version, str):
        raise RepoError(f"Dev package {internal_name} has no AssemblyVersion.")
    if release.get("tag_name") != dev_release_tag(internal_name, version):
        raise RepoError(
            f"Dev release tag '{release.get('tag_name')}' does not match "
            f"packaged version {version}."
        )
    if parse_version(version) <= parse_version(entry["AssemblyVersion"]):
        print(
            f"Testing channel for {internal_name} stays on stable "
            f"{entry['AssemblyVersion']}; dev build {version} is not newer.",
            file=sys.stderr,
        )
        return apply_stable_testing_channel(entry)
    api_level = manifest.get("DalamudApiLevel")
    if not isinstance(api_level, int):
        raise RepoError(f"Dev package {internal_name} has no numeric DalamudApiLevel.")
    download_url = asset.get("browser_download_url")
    if not isinstance(download_url, str) or not download_url:
        raise RepoError(f"Dev release asset for {internal_name} has no download URL.")
    entry["TestingAssemblyVersion"] = version
    entry["TestingDalamudApiLevel"] = api_level
    entry["DownloadLinkTesting"] = download_url
    return entry


class GitHubClient:
    def __init__(self, token: str | None = None) -> None:
        self.token = token

    def _headers(self, accept: str = "application/vnd.github+json") -> dict[str, str]:
        headers = {
            "Accept": accept,
            "User-Agent": "AzurIce-DalamudPlugins-RepoBuilder",
            "X-GitHub-Api-Version": "2022-11-28",
        }
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        return headers

    def request_json(
        self, method: str, url: str, payload: dict[str, Any] | None = None
    ) -> Any:
        data = json.dumps(payload).encode("utf-8") if payload is not None else None
        request = urllib.request.Request(
            url,
            data=data,
            method=method,
            headers=self._headers(),
        )
        if data is not None:
            request.add_header("Content-Type", "application/json")
        try:
            with urllib.request.urlopen(request) as response:
                body = response.read()
        except urllib.error.HTTPError as error:
            detail = error.read().decode("utf-8", errors="replace")
            raise RepoError(f"GitHub API {method} {url} failed: {error.code} {detail}") from error
        return json.loads(body) if body else None

    def request_bytes(self, url: str) -> bytes:
        request = urllib.request.Request(
            url,
            headers=self._headers("application/octet-stream"),
        )
        try:
            with urllib.request.urlopen(request) as response:
                return response.read()
        except urllib.error.HTTPError as error:
            detail = error.read().decode("utf-8", errors="replace")
            raise RepoError(f"GitHub download failed: {error.code} {detail}") from error

    def list_releases(self, repository: str) -> list[dict[str, Any]]:
        releases: list[dict[str, Any]] = []
        page = 1
        while True:
            batch = self.request_json(
                "GET",
                f"https://api.github.com/repos/{repository}/releases?per_page=100&page={page}",
            )
            if not isinstance(batch, list):
                raise RepoError("GitHub releases response was not an array.")
            releases.extend(batch)
            if len(batch) < 100:
                return releases
            page += 1

    def download_asset(self, asset: dict[str, Any]) -> bytes:
        url = asset.get("url")
        if not isinstance(url, str):
            raise RepoError("Release asset has no API URL.")
        return self.request_bytes(url)


def generate_repository(
    catalog: dict[str, Any], client: GitHubClient
) -> list[dict[str, Any]]:
    releases = client.list_releases(catalog["repository"])
    entries: list[dict[str, Any]] = []
    for plugin in catalog["plugins"]:
        internal_name = plugin["internalName"]
        release = select_latest_release(internal_name, releases)
        if release is None:
            print(f"Skipping {internal_name}: no stable release found.", file=sys.stderr)
            continue
        asset = find_asset(release, "latest.zip")
        manifest = read_packaged_manifest(client.download_asset(asset), internal_name)
        entry = build_repo_entry(catalog, plugin, release, asset, manifest)
        entries.append(apply_testing_channel(entry, releases, client))
    return sorted(entries, key=lambda entry: entry["Name"].casefold())


def write_repository(entries: list[dict[str, Any]], output: Path) -> None:
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(
        json.dumps(entries, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Build the Dalamud third-party repository JSON.")
    subparsers = parser.add_subparsers(dest="command", required=True)

    generate_parser = subparsers.add_parser("generate", help="Generate repo.json from releases.")
    generate_parser.add_argument("--catalog", type=Path, default=Path("repo/plugins.json"))
    generate_parser.add_argument("--output", type=Path, default=Path("_site/repo.json"))

    validate_parser = subparsers.add_parser("validate", help="Validate the publication catalog.")
    validate_parser.add_argument("--catalog", type=Path, default=Path("repo/plugins.json"))
    return parser


def main() -> int:
    args = build_parser().parse_args()
    try:
        catalog = load_catalog(args.catalog)
        if args.command == "validate":
            print(f"Validated {len(catalog['plugins'])} publication entries.")
            return 0

        client = GitHubClient(os.environ.get("GITHUB_TOKEN"))
        entries = generate_repository(catalog, client)
        write_repository(entries, args.output)
        print(f"Wrote {len(entries)} plugins to {args.output}.")
        return 0
    except RepoError as error:
        print(f"error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
