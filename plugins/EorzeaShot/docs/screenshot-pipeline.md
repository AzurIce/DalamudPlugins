# Screenshot Pipeline

## Goal

EorzeaShot adds metadata to screenshots produced by the FFXIV client without replacing the game's screenshot implementation or re-encoding image pixels.

The native screenshot request and completion callback are the authoritative correlation mechanism. Filesystem observation is only a fallback for screenshots produced outside the game's native screenshot system.

## Native structures

`FFXIVClientStructs.FFXIV.Client.System.Photo.ScreenShot` exposes the native screenshot lifecycle:

- `ScheduleScreenShot`: queues a screenshot request.
- `ScreenShotRequested`: indicates an in-flight request.
- `ScreenShotResult`: reports success or failure.
- `ScreenShotTimestamp`: timestamp assigned by the game.
- `ScreenShotFileFormat`: requested output format.
- `ScreenShotLocation`: final output path.
- `ScreenShotCallbackFunc`: callback invoked after completion.

The generated `ScheduleScreenShot` address from FFXIVClientStructs must be used instead of a plugin-owned signature.

Upstream reference:

<https://github.com/aers/FFXIVClientStructs/blob/main/FFXIVClientStructs/FFXIV/Client/System/Photo/ScreenShot.cs>

## Native flow

1. Detour `ScheduleScreenShot`.
2. Capture a `ShotContext` immediately before calling the original function.
3. Preserve the game's callback and callback parameter.
4. Pass a plugin trampoline and a per-request native context to the original function.
5. If scheduling fails, release the context immediately.
6. When the trampoline runs, read the result, timestamp, file format, and exact output path from the `ScreenShot` instance.
7. Invoke the game's original callback.
8. Queue metadata writing outside the callback. Never perform file I/O in the native callback.

The detour does not suppress, replace, or duplicate the native screenshot. It only observes request state and wraps the completion notification.

## Correlation quality

Native screenshots use:

```text
NativeScreenshotCallback
```

The state is captured at the shutter request, and the completed path comes from the same native screenshot request.

External screenshots, including ReShade, Steam, Xbox Game Bar, and other capture tools, do not pass through `ScheduleScreenShot`. Optional filesystem fallback may process them with:

```text
FilesystemEstimated
```

Fallback correlation must never be represented as exact.

## Capture modes

`IClientState.IsGPosing` is sampled at the native screenshot request and stored as either:

```text
Normal
GroupPose
```

Mode detection is not inferred from UI visibility or the output filename.

## GPose data

Confirmed sources include:

- Active game and render camera: position, view direction, distance, base FOV, added GPose FOV, yaw, pitch, pan, tilt, and roll.
- `GraphicsConfig`: depth-of-field enabled, portrait preview, and portrait mode.
- `GroupPoseModule`: camera orientation, manual brightness, character lighting, and three GPose lights with enabled state, type, RGB, and position.

The official Group Pose UI describes its depth-of-field softness value as an aperture between examples `f/1.4` and `f/22`. Once the native value is verified, it is valid to map it to EXIF `FNumber`.

Official reference:

<https://na.finalfantasyxiv.com/uiguide/photo/gpose/gpose_dof.html>

Initial live probes showed that the unnamed values at `0x48`, `0x49`, `0x4C`, and `0x50` do not change with the aperture control in the current client. They are therefore rejected as aperture/focus sources. The diagnostic probe compares the complete scalar region of `GroupPoseModule` and the live `AddonCameraSetting` AtkValues/text nodes. Until a changing native value is identified, aperture and focus distance must not be emitted under semantic field names.

Live differential probing confirmed `AddonCameraSetting.AtkValues[44]` as the aperture index: index `9` displays `F1.4`, and index `33` displays `F22`. The values follow the conventional one-third-stop aperture sequence beginning at `F0.5`. `AtkValues[6]` is the manual-focus enabled flag. `AtkValues[45]` is the manual-focus distance control and changed independently from `144` to `400`; its physical unit is unknown. These values may be emitted as `Aperture`, `ApertureIndex`, `ManualFocusEnabled`, `ManualFocusDistanceNative`, and EXIF `FNumber`. The native distance value must not be mapped to EXIF `SubjectDistance` without a verified unit conversion.

Further differential probing confirmed `AtkValues[41]` as chromatic-aberration intensity, `AtkValues[8]` as the manual-brightness toggle, and `AtkValues[42]` as the manual-brightness native value. The live Agent/Addon values are authoritative for these settings; the old `GroupPoseModule.ManualBrightness` value did not change with the control and is retained only as a diagnostic raw field.

The last valid Camera Settings values are cached while GPose remains active so hiding or closing the settings addon immediately before a screenshot does not discard the lens metadata.

## Failure behavior

- Hook initialization failure disables native capture and logs the failure.
- Metadata failure must not affect the original screenshot.
- Unsupported formats are left untouched.
- The original game callback must be invoked exactly once.
- Context allocations must be released on success, failure, plugin disposal, and schedule rejection.
- Plugin disposal disables the hook before releasing managed state.

## Threading

The native detour captures only memory-resident state and IDs. It must not perform file I/O.

The completion trampoline copies the exact output path, invokes the original callback, and enqueues work.

Metadata injection waits for the file to become readable, writes a sibling temporary file, and atomically replaces the screenshot.
