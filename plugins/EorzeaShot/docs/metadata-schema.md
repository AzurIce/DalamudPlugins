# Metadata Schema

## Principles

- EXIF contains fields with a defensible photographic or temporal meaning.
- FFXIV-specific state belongs in embedded XMP.
- No GPS data is written.
- ISO, exposure time, focal length, and lens model are not fabricated.
- Existing pixel data is preserved byte-for-byte.

## EXIF

Always written for a new native screenshot when no EXIF block already exists:

| EXIF field | Source |
| --- | --- |
| `ImageDescription` | Territory and map IDs |
| `Software` | FFXIV, Dalamud, and EorzeaShot version |
| `DateTime` | Native screenshot request time |
| `DateTimeOriginal` | Native screenshot request time |
| `DateTimeDigitized` | Native screenshot request time |
| `OffsetTimeOriginal` | Local UTC offset |
| `SubSecTimeOriginal` | Request-time milliseconds |

Conditionally written:

| EXIF field | Condition | Source |
| --- | --- | --- |
| `FNumber` | GPose, depth of field enabled, Camera Settings data available | GPose aperture value |

EXIF `Orientation` is not used for GPose portrait mode because the game writes the final rotated pixel dimensions. Adding an orientation transform could rotate the image a second time.

## XMP namespace

Namespace URI:

```text
urn:eorzea-shot:metadata:1.0
```

Core fields:

| Field | Meaning |
| --- | --- |
| `SchemaVersion` | Metadata schema version |
| `Correlation` | `NativeScreenshotCallback`, `FilesystemEstimated`, or `ManualScan` |
| `CaptureMode` | `Normal` or `GroupPose` |
| `NativeTimestamp` | Screenshot timestamp reported by the client, when available |
| `TerritoryId`, `TerritoryName` | Current territory |
| `MapId`, `MapName` | Current map |
| `WorldX`, `WorldY`, `WorldZ` | Raw world position |
| `MapX`, `MapY` | Display map coordinates |
| `EorzeaTime` | Eorzea clock at request time |

Camera fields:

| Field | Meaning |
| --- | --- |
| `CameraPositionX/Y/Z` | Active scene/render camera origin |
| `CameraLookAtX/Y/Z` | Active scene camera look-at vector |
| `CameraDistance` | Game camera distance |
| `CameraBaseFov` | Base camera FOV value |
| `CameraAddedFov` | GPose-added FOV value |
| `CameraRenderFov` | Render camera FOV |
| `CameraYaw`, `CameraPitch` | Camera orbit angles |
| `CameraPanX`, `CameraPanY` | GPose camera pan |
| `CameraRoll` | GPose camera roll |
| `AspectRatio`, `NearPlane`, `FarPlane` | Render projection values |

GPose fields:

| Field | Meaning |
| --- | --- |
| `DepthOfFieldEnabled` | Render depth-of-field state |
| `Aperture`, `ApertureIndex` | GPose f-number and its native one-third-stop index |
| `ManualFocusEnabled` | GPose manual-focus toggle |
| `ManualFocusDistanceNative` | Raw GPose manual-focus distance value |
| `ManualFocusDistanceUnit` | `FFXIVNative`; no physical distance conversion is claimed |
| `ChromaticAberrationEnabled` | Derived from the verified native intensity being greater than zero |
| `ChromaticAberrationIntensityNative` | Raw GPose chromatic-aberration intensity |
| `PortraitPreview` | GPose portrait preview enabled |
| `PortraitMode` | GPose portrait mode enabled |
| `ManualBrightnessEnabled`, `ManualBrightnessNative` | GPose manual brightness state and raw value |
| `ManualBrightnessUnit` | `FFXIVNative`; no physical exposure conversion is claimed |
| `ManualBrightnessModuleRaw` | Non-authoritative legacy module value retained for diagnostics |
| `CharacterLighting` | GPose character-lighting value |
| `LightNEnabled`, `LightNType` | GPose light state and type |
| `LightNRed/Green/Blue` | GPose light color/intensity channels |
| `LightNPositionX/Y/Z` | GPose light position |

Diagnostic fields pending live verification:

```text
GroupPoseRawFlag48
GroupPoseRawFlag49
GroupPoseRawFloat4C
GroupPoseRawFloat50
```

These raw fields must not be renamed to aperture or focus distance until their relationship to the corresponding GPose controls has been observed in the running client.

## Raw state snapshot

Every GPose screenshot stores two versioned raw payloads:

| Field | Format |
| --- | --- |
| `CameraSettingsRawJson` | JSON list of scalar AtkValues and bounded managed strings |
| `CameraSettingsRawFormat` | `EorzeaShot.CameraSetting.v1+json` |
| `GroupPoseModuleRawBase64` | Bytes from `GroupPoseModule + 0x48` through `+0x13F` |
| `GroupPoseModuleRawFormat` | `offset-0x48-length-0xF8+base64` |

The raw payload is archival data. Consumers should prefer semantic fields when a mapping is documented, and use raw values only with the matching schema and game/plugin version.
