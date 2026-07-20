# Gil Tracker

Records gil changes with timestamps and source attribution, including changes
that occurred while the plugin was not running.

Use `/gil` to open the history window and export records as CSV.

## Building

From the monorepo root:

```text
dotnet build plugins/GilTracker/GilTracker/GilTracker.csproj --configuration Release
```
