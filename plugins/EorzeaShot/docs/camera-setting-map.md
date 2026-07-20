# Camera Setting Map

This document tracks the live `AddonCameraSetting.AtkValues` mapping used by EorzeaShot. A field is semantic only after changing one control at a time and observing an independent value change.

## Capture policy

Every GPose native screenshot stores:

- All scalar AtkValues (`Bool`, signed/unsigned integers, and floats).
- Managed strings shorter than the configured safety limit.
- The `GroupPoseModule` state region as base64.
- Semantic XMP fields for mappings marked Confirmed below.

The raw snapshot is versioned and stored as JSON in XMP. This allows old screenshots to be interpreted after new mappings are discovered.

## Confirmed mappings

| Index | Type | Semantic field | Evidence |
| --- | --- | --- | --- |
| `6` | `Bool` | `ManualFocusEnabled` | Changed from false to true only when manual focus was enabled. |
| `44` | `UInt` | `ApertureIndex` | Index 9 displayed F1.4; index 33 displayed F22. Follows the conventional one-third-stop sequence beginning at F0.5. |
| `45` | `UInt` | `ManualFocusDistanceNative` | Changed independently from 144 to 400 when only the manual-focus distance slider moved. Unit is unknown. |
| `41` | `Int` | `ChromaticAberrationIntensityNative` | Changed from 100 to 50 when only chromatic-aberration intensity moved; zero is the disabled state. |
| `8` | `Bool` | `ManualBrightnessEnabled` | Changed from false to true when manual brightness was enabled. |
| `42` | `UInt` | `ManualBrightnessNative` | Changed from the observed baseline 100 to 198 when only manual brightness moved. Unit is unknown. |

## Confirmed native structures

These values do not depend on the AtkValue mapping:

| Source | Fields |
| --- | --- |
| Active game camera | Distance, base FOV, added GPose FOV, yaw, pitch, pan, tilt, roll |
| Scene/render camera | Position, look-at vector, render FOV, aspect ratio, near/far planes |
| `GraphicsConfig` | Depth of field, portrait preview, portrait mode |
| `GroupPoseModule` | Three lights, RGB/type/position, manual brightness, character lighting |

## Candidate ranges

The following ranges contain live state but are not yet semantically mapped:

| Range | Observed shape | Candidate controls |
| --- | --- | --- |
| `2..26` | Mostly booleans | Camera toggles, screen effects, lighting and character controls |
| `27..38` | Small integers | Selected filter/effect/frame indexes and mode values |
| `39..40`, `43` | Percent-like integers | Effect intensity and related sliders |
| `46..50` | Small unsigned integers | Additional camera/effect settings |
| `51..59` | RGB-like unsigned integers | Three light color triplets |
| `60..71` | Mixed bounded integers | Character lighting, brightness, camera/UI slider ranges |

Candidate ranges must not be promoted based only on their value shape.

## Rejected mappings

The `GroupPoseModule` values at `0x48`, `0x49`, `0x4C`, and `0x50` remained unchanged while aperture and manual-focus controls changed. They are not live aperture/focus sources in the current client.

## Probe procedure

1. Open GPose settings and select the relevant tab.
2. Run `/eorzeashot probe reset`.
3. Run `/eorzeashot probe` to establish a baseline.
4. Change exactly one control.
5. Run `/eorzeashot probe` again.
6. Record only values that changed consistently across at least two control positions.

For sliders, record the displayed setting if available, the minimum and maximum positions, and at least one intermediate position.
