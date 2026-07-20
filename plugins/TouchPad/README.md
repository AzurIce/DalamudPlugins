# TouchPad

Adds smooth, native-like touchpad gestures for camera control in Final Fantasy
XIV. Two-finger scrolling controls yaw and pitch with configurable sensitivity
and independent axis inversion.

Use `/touchpad` to open the status window. Settings are available from the
Dalamud plugin installer.

## Building

From the monorepo root:

```text
dotnet build plugins/TouchPad/TouchPad/TouchPad.csproj --configuration Release
```
