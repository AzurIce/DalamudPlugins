# DalamudPlugins

Monorepo for AzurIce's Dalamud plugins.

## Plugins

- [Gil Tracker](plugins/GilTracker)
- [EorzeaShot](plugins/EorzeaShot)
- [TouchPad](plugins/TouchPad)
- [API Bridge](plugins/ApiBridge)

## Building

The repository targets .NET 10 and Dalamud API 15. On Windows, builds prefer
the XIVLauncherCN dev installation when present. Set `DALAMUD_HOME` to override
the Dalamud reference directory in CI or custom environments.

```text
dotnet restore DalamudPlugins.sln
dotnet build DalamudPlugins.sln --configuration Release --no-restore
```

Release builds use DalamudPackager and place each installable `latest.zip`
under the corresponding project's `bin/x64/Release/<InternalName>/` directory.
