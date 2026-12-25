# Repository instructions

## Scope

This repository is the source and release monorepo for all AzurIce Dalamud
plugins. Keep plugin source under `plugins/<InternalName>/` and use PascalCase
for directories, projects, assemblies, namespaces, and `InternalName` values.
Place the primary plugin `.csproj`, source manifest, lock file, and source files
directly in `plugins/<InternalName>/`; do not add a redundant nested
`plugins/<InternalName>/<InternalName>/` project directory. Organize larger
source sets with purpose-named subdirectories such as `Windows/` or `Services/`.

Current publication identities are:

- `GilTracker` / Gil Tracker
- `EorzeaShot` / EorzeaShot
- `TouchPad` / TouchPad
- `ApiBridge` / API Bridge
- `IcexivMarketReport` / icexiv-market-report
- `IcexivMarketUploader` / icexiv-market-uploader

Do not add an `Xiv` prefix merely for consistency. Display names may contain
spaces while `InternalName`, assembly name, project name, and namespace must
remain identical.

## Build conventions

- Use the root `DalamudPlugins.sln`.
- Target the .NET SDK selected by `global.json`.
- Use the shared `Dalamud.NET.Sdk` version and properties from the root build
  files; do not add user-specific Dalamud paths to project files.
- Use `DALAMUD_HOME` for CI or nonstandard installations. On Windows, the root
  targets may detect the XIVLauncherCN development directory automatically.
- Keep NuGet lock files committed and use locked restore in CI.
- Keep each plugin's version and license in its own `.csproj`.
- Keep generated `bin/`, `obj/`, `_site/`, and release packages out of Git.
- For local Dalamud development, build the selected plugin with the `Debug`
  configuration and configure Dalamud's developer plugin entry to load the DLL
  produced by that Debug build. Use `Release` builds for repository verification
  and release packaging, not as the normal in-game development target.

Build a plugin for local Dalamud development with:

```text
dotnet build plugins/<InternalName>/<InternalName>.csproj --configuration Debug
```

Build and verify the complete repository with:

```text
dotnet restore DalamudPlugins.sln
dotnet build DalamudPlugins.sln --configuration Release --no-restore
python -m unittest discover -s scripts/tests -v
```

## Plugin manifests

The source manifest belongs next to its plugin project. DalamudPackager adds
`InternalName`, `AssemblyVersion`, and `DalamudApiLevel`; do not duplicate those
generated fields in source manifests.

Before a release:

1. Increment the four-part `<Version>` in the plugin `.csproj`.
2. Update user-facing manifest text when behavior changes.
3. Add or update `Changelog` in the source manifest when release notes are
   useful.
4. Build Release and inspect the packaged manifest and `latest.zip`.

API Bridge has additional instructions in `plugins/ApiBridge/AGENTS.md`.
Protocol-visible changes must update its protocol documentation in the same
change.

## Release tags

Stable releases are tag-driven. After the release commit is on `main`, create
and push exactly one tag using:

```text
<InternalName>-v<major.minor.build.revision>
```

Example:

```text
git tag -a ApiBridge-v0.2.0.1 -m "ApiBridge 0.2.0.1"
git push origin ApiBridge-v0.2.0.1
```

The tag version must exactly match the packaged `AssemblyVersion`, and the tag
must point to a commit contained in `main`. Never move or reuse a published tag
or version. If a release needs another fix, increment the project version and
create a new tag. Because dev builds count commits since the latest stable tag,
a stable release must increment the build component rather than the revision,
so that it stays newer than the newest dev build; the release workflow rejects
stable versions that are not newer.

Pushing a valid release tag runs `.github/workflows/release.yml`, which:

1. restores and builds the full solution;
2. validates the selected package against the pushed tag;
3. rejects versions that are not newer than the latest stable release;
4. creates the plugin's GitHub Release with `latest.zip`;
5. rebuilds and deploys the third-party repository JSON.

The manual `Release Plugins` workflow is a recovery and bootstrap path. Use a
single plugin for recovery. Use `All` only when every selected version is new,
such as the first publication of the repository.

Development builds are published separately by `.github/workflows/dev-builds.yml`
on every push to `main`. They use the tag
`<InternalName>-dev-v<major.minor.build.revision>` where the revision is the
number of commits since the plugin's latest stable release tag plus one, are
always marked prerelease, and are never candidates for stable releases. Plugins
without a stable release are skipped. `scripts/dev_releases.py` builds each
plugin with `-p:Version`, so the packaged `AssemblyVersion` always matches the
dev tag, and keeps only the two newest dev builds per plugin. A plugin is only
rebuilt when its own project directory, a referenced project directory, or a
shared build input changed since its newest dev build; pass `--force` to
rebuild every selected plugin.

## Third-party repository

Dalamud users install plugins from:

```text
https://azurice.github.io/DalamudPlugins/repo.json
```

`repo/plugins.json` is the explicit publication allowlist. Adding source under
`plugins/` does not publish it until it is added to that catalog. The generator
downloads each GitHub Release's actual `latest.zip`, reads the packaged
manifest, and adds release-only fields such as `LastUpdate`, download counts,
and download URLs.

Do not hand-edit generated `repo.json`. The `Publish Plugin Repository`
workflow regenerates it after releases and on manual request.

When adding a new publishable plugin, update all of the following:

- `DalamudPlugins.sln`;
- `repo/plugins.json`;
- the manual choices in `.github/workflows/release.yml`;
- the root README plugin list;
- build/package verification expectations when the directory convention cannot
  be followed.
