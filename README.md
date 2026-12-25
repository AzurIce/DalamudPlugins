# DalamudPlugins

Monorepo for AzurIce's Dalamud plugins.

## Plugins

- [Gil Tracker](plugins/GilTracker)
- [EorzeaShot](plugins/EorzeaShot)
- [TouchPad](plugins/TouchPad)
- [API Bridge](plugins/ApiBridge)
- [Dazed Recorder](plugins/DazedRecorder) — local developer plugin for recording `/dazed`.
- [icexiv-market-report](plugins/IcexivMarketReport) — local market-event and
  prepared-report logs; no uploads.
- [icexiv-market-uploader](plugins/IcexivMarketUploader) — uploads complete
  market-item observations to the icexiv market server.
- [RenderLab](plugins/RenderLab) — local scene sync, UE rendering controls and GPU frame replacement.

## Libraries

- [AzurIce.Dalamud.Networking](libraries/AzurIce.Dalamud.Networking) provides
  reusable, read-only decoded Zone packet observation for Dalamud plugins. It
  is built and packaged as a separate DLL; consumers keep version-specific
  opcodes and game-feature parsing in their own projects.

## Building

The repository targets .NET 10 and Dalamud API 15. On Windows, builds prefer
the XIVLauncherCN dev installation when present. Set `DALAMUD_HOME` to override
the Dalamud reference directory in CI or custom environments.

```text
dotnet restore DalamudPlugins.sln
dotnet build DalamudPlugins.sln --configuration Release --no-restore
```

Market report assembly and JSON contract regression tests run without a game
process or native hooks:

```text
dotnet run --project tests/IcexivMarketReport.Tests --configuration Release --property:Platform=x64
```

Release builds use DalamudPackager and place each installable `latest.zip`
under the corresponding project's `bin/x64/Release/<InternalName>/` directory.

## Releases

Each plugin is published independently by pushing a release tag. Before
publishing, increment the four-part `<Version>` in the plugin project and
optionally add a `Changelog` field to its plugin manifest. Tags use the
following format and must point to a commit contained in `main`:

```text
GilTracker-v0.0.0.1
EorzeaShot-v0.1.0.0
TouchPad-v0.0.0.1
ApiBridge-v0.2.0.0
```

For example:

```text
git tag -a ApiBridge-v0.2.0.1 -m "ApiBridge 0.2.0.1"
git push origin ApiBridge-v0.2.0.1
```

The `Release Plugins` workflow builds the repository, verifies that the pushed
tag matches the packaged manifest, creates the GitHub Release, and updates the
custom repository. Its manual trigger remains available for recovery and for
bootstrapping all plugins with `All`. Existing published versions cannot be
overwritten.

## Development builds

Every push to `main` runs `Dev Builds`, which publishes a prerelease for each
catalog plugin that changed since its last dev build, using the tag
`<InternalName>-dev-v<major.minor.build.revision>`. A plugin counts as changed
when its project directory, a project it references, or a shared build input
such as `Directory.Build.targets` changed. The revision is the number of
commits since the plugin's latest stable release tag, plus one, so the first
dev build after a stable release is `.1` and every dev build stays above that
stable version. A plugin with no stable release yet is skipped. Only the two
newest dev builds per plugin are kept; older ones are deleted together with
their tags.

Dev builds never become stable releases. `repo.json` lists the newest dev build
of a plugin as its testing channel (`TestingAssemblyVersion`,
`TestingDalamudApiLevel`, `DownloadLinkTesting`), so users who enable testing
builds for that plugin in the Dalamud installer receive dev builds, while
everyone else stays on the stable release. When no dev build is newer than the
stable release, the testing channel carries the stable version itself.

## Custom Repository

Published releases are converted into a Dalamud third-party repository at:

```text
https://azurice.github.io/DalamudPlugins/repo.json
```

The publication allowlist is maintained in `repo/plugins.json`. The repository
generator downloads each release's real `latest.zip`, reads its packaged
manifest, and adds the release URLs, timestamp, and download count. Generated
files are deployed directly to GitHub Pages and are not committed to `main`.

Before the first deployment, configure the repository's Pages build source as
`GitHub Actions` under **Settings > Pages**. The `Publish Plugin Repository`
workflow is then called after every release and can also be run manually to
refresh the download counts.
