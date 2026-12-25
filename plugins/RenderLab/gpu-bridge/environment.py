"""Request a RenderLab capture, or preview an existing capture. No game input."""
import argparse
import json
import os
from pathlib import Path
import sys
import time
import uuid


def request(root, timeout=15):
    root.mkdir(parents=True, exist_ok=True)
    token = uuid.uuid4().hex
    marker = root / "environment.request"
    staging = root / (token + ".tmp")
    result = root / ("environment-" + token) / "capture.json"
    # Publish an already complete request without replacing a competing one.
    staging.write_text(token, encoding="ascii")
    try:
        os.link(staging, marker)
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            time.sleep(.1)
            if result.is_file():
                meta = json.loads(result.read_text(encoding="utf-8"))
                if meta["requestId"] != token:
                    raise ValueError("Mismatched capture")
                if meta.get("nativeStatus") == "unavailable":
                    print("ToneAdjustSource unavailable (all-zero)", file=sys.stderr)
                    if not meta.get("ue"):
                        raise ValueError(f"No usable textures. Metadata in {result}")
                return result.parent
        raise TimeoutError("No capture. Check RenderLab version, config directory and Dalamud log.")
    finally:
        try:
            if marker.samefile(staging):
                marker.unlink()
        except FileNotFoundError:
            pass
        finally:
            staging.unlink()


def preview(root):
    import numpy as np
    from PIL import Image

    meta = json.loads((root / "capture.json").read_text(encoding="utf-8"))
    if meta.get("ue"):
        stamp = meta["stamp"]
        cam = meta["Camera"]
        if not (meta.get("pairing") in ("nearby-unverified", "ue-only") and stamp
                and stamp["Epoch"] == cam["sceneEpoch"] > 0 and stamp["Camera"] > 0
                and cam["seq"] > 0 and stamp["Sequence"] > 0 and stamp["Session"] > 0
                and 0 <= meta["readMs"] - stamp["PublishedMs"] <= 250
                and all(0 <= meta["readUs"] - us <= 250000
                        for us in (stamp["CaptureUs"], cam["captureUs"]))):
            raise ValueError("Stale or unverifiable UE texture")
    saved = []
    for key, name in (("native", "ToneAdjustSource"), ("ue", "ue")):
        desc = meta[key]
        if not desc:
            continue
        w, h, fmt = (desc[k] for k in ("Width", "Height", "Format"))
        path = root / (name + ".raw")
        row = w * (8 if fmt in (9, 10) else 4)
        if not (w > 0 and h > 0 and desc["row"] == row
                and path.stat().st_size == row*h <= 68*1024**2):
            raise ValueError("Invalid texture dimensions, stride or size")
        raw = path.read_bytes()
        if key == "native" and not np.frombuffer(raw, "u1").any():
            print("ToneAdjustSource unavailable (all-zero)", file=sys.stderr)
            continue
        if fmt in (27, 28, 29, 87, 91):
            rgb = np.frombuffer(raw, "u1").reshape(h, w, 4)[:, :, :3]
            if fmt in (87, 91):
                rgb = rgb[:, :, ::-1]
        else:
            if fmt in (9, 10):
                linear = np.frombuffer(raw, "<f2").reshape(h, w, 4)[:, :, :3].astype("f4")
            elif fmt in (23, 24, 26):
                word = np.frombuffer(raw, "<u4").reshape(h, w)
                if fmt == 26:
                    # Unsigned 5-bit exponent, mantissas of 6/6/5 bits. Align to half.
                    linear = np.stack([(((word >> bit) & mask) << shift).astype("<u2").view("<f2")
                                       for bit, mask, shift in [(0, 2047, 4), (11, 2047, 4), (22, 1023, 5)]], -1)
                else:
                    linear = np.stack([(word >> bit) & 1023 for bit in (0, 10, 20)], -1) / 1023.
            else:
                raise ValueError(f"Unsupported DXGI {fmt}")
            # A diagnostic preview only. Typeless resources use the assumed view above.
            rgb = (np.nan_to_num(linear).clip(0, 1) ** (1/2.2) * 255).round().astype("u1")
        Image.fromarray(rgb).save(root / (name + "-preview.png"))
        saved.append(key)
    if not saved:
        raise ValueError("No usable textures")
    return saved


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    actions = parser.add_mutually_exclusive_group(required=True)
    actions.add_argument("--request", type=Path, help="Request a temporary native render in the plugin config directory")
    actions.add_argument("--preview", type=Path, help="Existing capture directory (requires numpy, Pillow)")
    args = parser.parse_args()
    if args.request:
        print(request(args.request))
    else:
        preview(args.preview)
