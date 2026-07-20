# EorzeaShot

Dalamud API 15 plugin that hooks the native FFXIV screenshot request, associates the exact completed file with request-time game state, and embeds EXIF/XMP without re-encoding image pixels.

Supported native output formats: PNG and JPEG.

Commands:

```text
/eorzeashot status
/eorzeashot on
/eorzeashot off
/eorzeashot fallback <on|off>
/eorzeashot path <screenshot directory>
/eorzeashot scan
/eorzeashot probe
```

Native screenshots use the game's `ScheduleScreenShot` request and completion callback, including the exact completed path. Filesystem fallback is disabled by default and exists only for external tools such as ReShade.

EXIF contains the local capture time, UTC offset, software name, location description, and verified GPose aperture. The embedded XMP packet uses the `eorzea` namespace and contains correlation quality, normal/GPose mode, territory and map data, player position, camera state, GPose lighting, portrait state, depth-of-field state, semantic Camera Settings fields, all scalar Camera Settings values, and a versioned raw GroupPoseModule snapshot.

`/eorzeashot probe reset` clears the diagnostic baseline. `/eorzeashot probe` then compares the full GPose module scalar region and the Camera Settings addon's AtkValues/text nodes. The verified GPose aperture is written to XMP and EXIF `FNumber`; the manual-focus toggle and native focus-distance value are written to XMP. The focus-distance unit is deliberately recorded as `FFXIVNative` rather than being presented as metres.

The plugin deliberately does not write GPS or fabricated aperture, focal length, exposure, or ISO values.

Design notes:

- [Native screenshot pipeline](docs/screenshot-pipeline.md)
- [EXIF and XMP schema](docs/metadata-schema.md)
- [GPose CameraSetting field map](docs/camera-setting-map.md)
