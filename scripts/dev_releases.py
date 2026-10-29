#!/usr/bin/env python3

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ElementTree
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from plugin_repo import (
    RepoError,
    dev_release_tag,
    list_dev_releases,
    load_catalog,
    parse_version,
    read_packaged_manifest,
    select_latest_dev_release,
    select_latest_release,
)
from release_plugins import (
    ReleaseClient,
    package_path,
    selected_plugins,
)


MAX_VERSION_COMPONENT = 65535
DEFAULT_KEEP = 2
GLOBAL_BUILD_INPUTS = (
    "Directory.Build.props",
    "Directory.Build.targets",
    "global.json",
    ".editorconfig",
)
COMMIT_PATTERN = re.compile(r"^[0-9a-f]{40}$")


@dataclass
class DevPlan:
    plugin: dict[str, Any]
    base_version: tuple[int, int, int, int]
    version: str
    tag: str
    package_path: Path
    package: bytes
    manifest: dict[str, Any]


def select_stable_tag(internal_name: str, tags: list[str]) -> str | None:
    prefix = f"{internal_name}-v"
    best: tuple[tuple[int, int, int, int], str] | None = None
    for tag in tags:
        if not tag.startswith(prefix):
            continue
        try:
            version = parse_version(tag[len(prefix) :])
        except RepoError:
            continue
        if best is None or version > best[0]:
            best = (version, tag)
    return best[1] if best else None


def latest_stable_tag(root: Path, internal_name: str) -> str | None:
    try:
        result = subprocess.run(
            ["git", "tag", "--list", f"{internal_name}-v*"],
            cwd=root,
            check=True,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
    except (OSError, subprocess.CalledProcessError):
        return None
    return select_stable_tag(internal_name, result.stdout.split())


def commits_since(root: Path, ref: str) -> int | None:
    try:
        result = subprocess.run(
            ["git", "rev-list", "--count", f"{ref}..HEAD"],
            cwd=root,
            check=True,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
    except (OSError, subprocess.CalledProcessError):
        return None
    output = result.stdout.strip()
    if not output.isdigit():
        return None
    return int(output)


def repository_subject(root: Path) -> str:
    try:
        result = subprocess.run(
            ["git", "log", "-1", "--pretty=%s"],
            cwd=root,
            check=True,
            capture_output=True,
            text=True,
        )
    except (OSError, subprocess.CalledProcessError):
        return "Development build"
    return result.stdout.strip() or "Development build"


def repository_head(root: Path) -> str:
    try:
        result = subprocess.run(
            ["git", "rev-parse", "HEAD"],
            cwd=root,
            check=True,
            capture_output=True,
            text=True,
        )
    except (OSError, subprocess.CalledProcessError):
        return "main"
    return result.stdout.strip() or "main"


def read_project_version(project: Path) -> tuple[int, int, int, int]:
    try:
        root = ElementTree.parse(project).getroot()
    except (OSError, ElementTree.ParseError) as error:
        raise RepoError(f"Could not read project '{project}': {error}") from error
    for element in root.iter("Version"):
        text = (element.text or "").strip()
        if text:
            return parse_version(text)
    raise RepoError(f"Project '{project}' has no four-part Version.")


def dev_version(base: tuple[int, int, int, int], revision: int) -> str:
    major, minor, build, stable_revision = base
    if revision < 1:
        raise RepoError("The dev build revision must be positive.")
    component = max(revision, stable_revision + 1)
    if component > MAX_VERSION_COMPONENT:
        raise RepoError(
            f"Dev build revision {component} exceeds the version component limit "
            f"of {MAX_VERSION_COMPONENT}."
        )
    return f"{major}.{minor}.{build}.{component}"


def plan_plugin(root: Path, plugin: dict[str, Any], revision: int) -> DevPlan:
    internal_name = plugin["internalName"]
    base = read_project_version(root / plugin["project"])
    version = dev_version(base, revision)
    return DevPlan(
        plugin=plugin,
        base_version=base,
        version=version,
        tag=dev_release_tag(internal_name, version),
        package_path=package_path(root, plugin),
        package=b"",
        manifest={},
    )


def relative_prefix(root: Path, directory: Path) -> str:
    try:
        relative = directory.resolve().relative_to(root.resolve()).as_posix()
    except ValueError as error:
        raise RepoError(f"Directory '{directory}' is outside the repository.") from error
    return "" if relative == "." else f"{relative.rstrip('/')}/"


def project_reference_directories(project: Path) -> list[Path]:
    try:
        root = ElementTree.parse(project).getroot()
    except (OSError, ElementTree.ParseError) as error:
        raise RepoError(f"Could not read project '{project}': {error}") from error
    directories: list[Path] = []
    for element in root.iter("ProjectReference"):
        include = element.get("Include")
        if include:
            directories.append((project.parent / include).resolve().parent)
    return directories


def plugin_source_prefixes(root: Path, plugin: dict[str, Any]) -> list[str]:
    project = root / plugin["project"]
    prefixes = {relative_prefix(root, project.parent)}
    for directory in project_reference_directories(project):
        prefixes.add(relative_prefix(root, directory))
    return sorted(prefix for prefix in prefixes if prefix)


def changed_files_since(root: Path, commit: str) -> set[str] | None:
    try:
        result = subprocess.run(
            ["git", "diff", "--name-only", f"{commit}..HEAD"],
            cwd=root,
            check=True,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
    except (OSError, subprocess.CalledProcessError):
        return None
    return {line.strip() for line in result.stdout.splitlines() if line.strip()}


def touches_plugin(files: set[str], prefixes: list[str]) -> bool:
    if any(path in files for path in GLOBAL_BUILD_INPUTS):
        return True
    return any(
        changed.startswith(prefix) for changed in files for prefix in prefixes
    )


def skip_reason(
    root: Path,
    plugin: dict[str, Any],
    releases: list[dict[str, Any]],
    force: bool,
    cache: dict[str, set[str] | None],
) -> str | None:
    if force:
        return None
    latest = select_latest_dev_release(plugin["internalName"], releases)
    if latest is None:
        return None
    commit = latest.get("target_commitish")
    if not isinstance(commit, str) or COMMIT_PATTERN.fullmatch(commit) is None:
        return None
    if commit not in cache:
        cache[commit] = changed_files_since(root, commit)
    files = cache[commit]
    if files is None:
        return None
    if touches_plugin(files, plugin_source_prefixes(root, plugin)):
        return None
    return f"no changes since {commit[:7]}"


def build_plugin(root: Path, plan: DevPlan) -> DevPlan:
    internal_name = plan.plugin["internalName"]
    project = root / plan.plugin["project"]
    command = [
        "dotnet",
        "build",
        str(project),
        "--configuration",
        "Release",
        "--no-restore",
        "--no-incremental",
        "-p:Platform=x64",
        f"-p:Version={plan.version}",
    ]
    result = subprocess.run(
        command, cwd=root, capture_output=True, text=True, encoding="utf-8", errors="replace"
    )
    if result.returncode != 0:
        raise RepoError(
            f"dotnet build failed for {internal_name}:\n{result.stdout}\n{result.stderr}"
        )
    if not plan.package_path.is_file():
        raise RepoError(f"Dev package does not exist: {plan.package_path}")
    plan.package = plan.package_path.read_bytes()
    plan.manifest = read_packaged_manifest(plan.package, internal_name)
    if plan.manifest.get("InternalName") != internal_name:
        raise RepoError(f"Dev package {plan.package_path} has the wrong InternalName.")
    if plan.manifest.get("AssemblyVersion") != plan.version:
        raise RepoError(
            f"Dev package {plan.package_path} reports version "
            f"{plan.manifest.get('AssemblyVersion')} instead of {plan.version}."
        )
    if not isinstance(plan.manifest.get("DalamudApiLevel"), int):
        raise RepoError(f"Dev package {plan.package_path} has no DalamudApiLevel.")
    return plan


def assert_newer_than_stable(
    internal_name: str, version: str, releases: list[dict[str, Any]]
) -> None:
    stable = select_latest_release(internal_name, releases)
    if stable is None:
        return
    stable_version = stable["tag_name"].removeprefix(f"{internal_name}-v")
    if parse_version(version) <= parse_version(stable_version):
        raise RepoError(
            f"Dev version {version} must be newer than stable version {stable_version} "
            f"for {internal_name}."
        )


def publish_plan(
    client: ReleaseClient,
    repository: str,
    plan: DevPlan,
    releases: list[dict[str, Any]],
    target: str,
    commit_subject: str,
) -> None:
    internal_name = plan.plugin["internalName"]
    existing = next(
        (release for release in releases if release.get("tag_name") == plan.tag), None
    )
    if existing is None:
        release = client.create_release(
            repository,
            plan.tag,
            target,
            f"{internal_name} dev {plan.version}",
            f"{commit_subject} ({plan.version})",
            prerelease=True,
        )
    else:
        release = existing
        for asset in list(release.get("assets", [])):
            if asset.get("name") == "latest.zip":
                client.delete_asset(repository, int(asset["id"]))
    client.upload_asset(release, plan.package)
    client.publish_release(repository, int(release["id"]), prerelease=True)
    print(f"Published dev build {plan.tag}.")


def prune_dev_releases(
    client: ReleaseClient,
    repository: str,
    internal_name: str,
    releases: list[dict[str, Any]],
    keep: int,
) -> None:
    for _, release in list_dev_releases(internal_name, releases)[keep:]:
        tag = release.get("tag_name")
        client.delete_release(repository, int(release["id"]))
        if isinstance(tag, str):
            try:
                client.delete_tag(repository, tag)
            except RepoError:
                print(f"Tag {tag} was already removed.", file=sys.stderr)
        print(f"Removed old dev build {tag}.")


def write_github_output(changed: int) -> None:
    path = os.environ.get("GITHUB_OUTPUT")
    if not path:
        return
    with open(path, "a", encoding="utf-8") as handle:
        handle.write(f"changed={changed}\n")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Publish development builds of Dalamud plugins.")
    parser.add_argument("--catalog", type=Path, default=Path("repo/plugins.json"))
    parser.add_argument("--root", type=Path, default=Path.cwd())
    selection = parser.add_mutually_exclusive_group(required=True)
    selection.add_argument("--all", action="store_true", help="Build every catalog plugin.")
    selection.add_argument("--plugin", help="InternalName of a single plugin.")
    parser.add_argument("--target", default=os.environ.get("GITHUB_SHA", ""))
    parser.add_argument("--keep", type=int, default=DEFAULT_KEEP)
    parser.add_argument("--force", action="store_true", help="Build every selected plugin.")
    parser.add_argument("--dry-run", action="store_true", help="Print the plan without building.")
    parser.add_argument("--build-only", action="store_true", help="Build and verify without publishing.")
    return parser


def plan_selection(
    root: Path, plugins: list[dict[str, Any]]
) -> list[DevPlan]:
    plans: list[DevPlan] = []
    for plugin in plugins:
        internal_name = plugin["internalName"]
        tag = latest_stable_tag(root, internal_name)
        if tag is None:
            print(f"Skipping {internal_name}: no stable release yet.")
            continue
        count = commits_since(root, tag)
        if count is None:
            raise RepoError(f"Could not count commits since {tag} for {internal_name}.")
        plans.append(plan_plugin(root, plugin, count + 1))
    return plans


def main() -> int:
    args = build_parser().parse_args()
    try:
        root = args.root.resolve()
        catalog = load_catalog(args.catalog)
        selection = "All" if args.all else args.plugin
        plugins = selected_plugins(catalog, selection)
        plans = plan_selection(root, plugins)
        for plan in plans:
            print(
                f"{plan.plugin['internalName']}: {plan.base_version[0]}."
                f"{plan.base_version[1]}.{plan.base_version[2]}.{plan.base_version[3]}"
                f" -> {plan.version} ({plan.tag})"
            )
        if args.dry_run:
            return 0
        if not plans:
            print("No plugin has a stable release yet; nothing to publish.")
            write_github_output(0)
            return 0

        token = os.environ.get("GITHUB_TOKEN")
        if not token and not args.build_only:
            raise RepoError("GITHUB_TOKEN is required to publish dev builds.")
        client = ReleaseClient(token)
        releases = client.list_releases(catalog["repository"])
        cache: dict[str, set[str] | None] = {}
        pending: list[DevPlan] = []
        for plan in plans:
            reason = skip_reason(root, plan.plugin, releases, args.force, cache)
            if reason is not None:
                print(f"Skipping {plan.plugin['internalName']}: {reason}.")
                continue
            pending.append(plan)
        if not pending:
            print("No plugin changes; nothing to publish.")
            write_github_output(0)
            return 0

        for plan in pending:
            assert_newer_than_stable(plan.plugin["internalName"], plan.version, releases)
            build_plugin(root, plan)
            print(f"Built {plan.plugin['internalName']} {plan.version}: {plan.package_path}")
        if args.build_only:
            write_github_output(len(pending))
            return 0

        commit_subject = repository_subject(root)
        target = args.target or repository_head(root)
        for plan in pending:
            publish_plan(
                client,
                catalog["repository"],
                plan,
                releases,
                target,
                commit_subject,
            )
        if args.keep > 0:
            released = client.list_releases(catalog["repository"])
            for plan in pending:
                prune_dev_releases(
                    client,
                    catalog["repository"],
                    plan.plugin["internalName"],
                    released,
                    args.keep,
                )
        write_github_output(len(pending))
        return 0
    except (OSError, RepoError, json.JSONDecodeError) as error:
        print(f"error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
