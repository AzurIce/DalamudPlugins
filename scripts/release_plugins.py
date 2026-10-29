#!/usr/bin/env python3

from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from plugin_repo import (
    GitHubClient,
    RepoError,
    find_plugin,
    list_dev_releases,
    load_catalog,
    parse_version,
    read_packaged_manifest,
    release_tag,
    select_latest_release,
)


@dataclass
class ReleasePlan:
    plugin: dict[str, Any]
    package_path: Path
    package: bytes
    manifest: dict[str, Any]
    tag: str
    existing_draft: dict[str, Any] | None


class ReleaseClient(GitHubClient):
    def create_release(
        self,
        repository: str,
        tag: str,
        target: str,
        title: str,
        body: str,
        prerelease: bool = False,
    ) -> dict[str, Any]:
        release = self.request_json(
            "POST",
            f"https://api.github.com/repos/{repository}/releases",
            {
                "tag_name": tag,
                "target_commitish": target,
                "name": title,
                "body": body,
                "draft": True,
                "prerelease": prerelease,
                "make_latest": "false",
            },
        )
        if not isinstance(release, dict):
            raise RepoError(f"GitHub did not return a release for {tag}.")
        return release

    def delete_asset(self, repository: str, asset_id: int) -> None:
        self.request_json(
            "DELETE",
            f"https://api.github.com/repos/{repository}/releases/assets/{asset_id}",
        )

    def upload_asset(self, release: dict[str, Any], package: bytes) -> None:
        uploads_url = release.get("upload_url")
        if not isinstance(uploads_url, str):
            raise RepoError("Draft release has no upload URL.")
        uploads_url = uploads_url.split("{", 1)[0]
        url = f"{uploads_url}?{urllib.parse.urlencode({'name': 'latest.zip'})}"
        request = urllib.request.Request(
            url,
            data=package,
            method="POST",
            headers=self._headers("application/vnd.github+json"),
        )
        request.add_header("Content-Type", "application/zip")
        try:
            with urllib.request.urlopen(request) as response:
                response.read()
        except urllib.error.HTTPError as error:
            detail = error.read().decode("utf-8", errors="replace")
            raise RepoError(f"Could not upload latest.zip: {error.code} {detail}") from error

    def publish_release(
        self, repository: str, release_id: int, prerelease: bool = False
    ) -> None:
        self.request_json(
            "PATCH",
            f"https://api.github.com/repos/{repository}/releases/{release_id}",
            {"draft": False, "prerelease": prerelease, "make_latest": "false"},
        )

    def delete_release(self, repository: str, release_id: int) -> None:
        self.request_json(
            "DELETE",
            f"https://api.github.com/repos/{repository}/releases/{release_id}",
        )

    def delete_tag(self, repository: str, tag: str) -> None:
        self.request_json(
            "DELETE",
            f"https://api.github.com/repos/{repository}/git/refs/tags/"
            f"{urllib.parse.quote(tag, safe='')}",
        )


def package_path(root: Path, plugin: dict[str, Any]) -> Path:
    project_directory = (root / plugin["project"]).parent
    internal_name = plugin["internalName"]
    return project_directory / "bin" / "x64" / "Release" / internal_name / "latest.zip"


def selected_plugins(catalog: dict[str, Any], selection: str) -> list[dict[str, Any]]:
    if selection.casefold() == "all":
        return catalog["plugins"]
    return [find_plugin(catalog, selection)]


def plugin_from_tag(catalog: dict[str, Any], tag: str) -> dict[str, Any]:
    matches: list[dict[str, Any]] = []
    for plugin in catalog["plugins"]:
        prefix = f"{plugin['internalName']}-v"
        if not tag.startswith(prefix):
            continue
        try:
            parse_version(tag[len(prefix) :])
        except RepoError:
            continue
        matches.append(plugin)
    if len(matches) != 1:
        raise RepoError(
            f"Tag '{tag}' must match exactly one catalog plugin using "
            "<InternalName>-v<major.minor.build.revision>."
        )
    return matches[0]


def prepare_plans(
    root: Path,
    catalog: dict[str, Any],
    selection: str,
    releases: list[dict[str, Any]],
) -> list[ReleasePlan]:
    plans: list[ReleasePlan] = []
    for plugin in selected_plugins(catalog, selection):
        internal_name = plugin["internalName"]
        path = package_path(root, plugin)
        if not path.is_file():
            raise RepoError(f"Release package does not exist: {path}")
        package = path.read_bytes()
        manifest = read_packaged_manifest(package, internal_name)
        if manifest.get("InternalName") != internal_name:
            raise RepoError(f"Package {path} has the wrong InternalName.")
        version = manifest.get("AssemblyVersion")
        if not isinstance(version, str):
            raise RepoError(f"Package {path} has no AssemblyVersion.")
        if not isinstance(manifest.get("DalamudApiLevel"), int):
            raise RepoError(f"Package {path} has no DalamudApiLevel.")

        tag = release_tag(internal_name, version)
        existing = next((release for release in releases if release.get("tag_name") == tag), None)
        if existing is not None and not existing.get("draft"):
            raise RepoError(f"Release {tag} already exists and is published.")

        latest = select_latest_release(internal_name, releases)
        if latest is not None:
            latest_version = latest["tag_name"].removeprefix(f"{internal_name}-v")
            if parse_version(version) <= parse_version(latest_version):
                raise RepoError(
                    f"Version {version} must be newer than published version {latest_version} "
                    f"for {internal_name}."
                )

        dev_builds = list_dev_releases(internal_name, releases)
        if dev_builds:
            newest_dev = ".".join(str(component) for component in dev_builds[0][0])
            if parse_version(version) <= dev_builds[0][0]:
                raise RepoError(
                    f"Version {version} must be newer than dev build {newest_dev} "
                    f"for {internal_name}; increment the build component."
                )

        plans.append(ReleasePlan(plugin, path, package, manifest, tag, existing))
    return plans


def execute_plans(
    client: ReleaseClient,
    catalog: dict[str, Any],
    plans: list[ReleasePlan],
    target: str,
) -> None:
    repository = catalog["repository"]
    drafts: list[dict[str, Any]] = []
    for plan in plans:
        internal_name = plan.plugin["internalName"]
        version = plan.manifest["AssemblyVersion"]
        changelog = plan.manifest.get("Changelog")
        body = changelog if isinstance(changelog, str) and changelog.strip() else f"Release {internal_name} {version}."

        draft = plan.existing_draft
        if draft is None:
            draft = client.create_release(
                repository,
                plan.tag,
                target,
                f"{internal_name} {version}",
                body,
            )
        else:
            for asset in list(draft.get("assets", [])):
                if asset.get("name") == "latest.zip":
                    client.delete_asset(repository, int(asset["id"]))

        client.upload_asset(draft, plan.package)
        drafts.append(draft)
        print(f"Prepared draft release {plan.tag}.")

    for draft in drafts:
        client.publish_release(repository, int(draft["id"]))
        print(f"Published {draft['tag_name']}.")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Publish one or more Dalamud plugins.")
    parser.add_argument("--catalog", type=Path, default=Path("repo/plugins.json"))
    parser.add_argument("--root", type=Path, default=Path.cwd())
    selection = parser.add_mutually_exclusive_group(required=True)
    selection.add_argument("--plugin", help="InternalName or 'All'.")
    selection.add_argument("--tag", help="Release tag in <InternalName>-v<version> format.")
    parser.add_argument("--target", default=os.environ.get("GITHUB_SHA", "main"))
    parser.add_argument("--dry-run", action="store_true")
    return parser


def main() -> int:
    args = build_parser().parse_args()
    try:
        catalog = load_catalog(args.catalog)
        token = os.environ.get("GITHUB_TOKEN")
        if not token and not args.dry_run:
            raise RepoError("GITHUB_TOKEN is required to publish releases.")
        client = ReleaseClient(token)
        releases = client.list_releases(catalog["repository"])
        selection = args.plugin
        if args.tag:
            selection = plugin_from_tag(catalog, args.tag)["internalName"]
        plans = prepare_plans(args.root.resolve(), catalog, selection, releases)
        if args.tag and (len(plans) != 1 or plans[0].tag != args.tag):
            packaged_tag = plans[0].tag if plans else "<none>"
            raise RepoError(
                f"Pushed tag '{args.tag}' does not match packaged release '{packaged_tag}'."
            )
        for plan in plans:
            print(f"{plan.tag}: {plan.package_path}")
        if not args.dry_run:
            execute_plans(client, catalog, plans, args.target)
        return 0
    except (OSError, RepoError, json.JSONDecodeError) as error:
        print(f"error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
