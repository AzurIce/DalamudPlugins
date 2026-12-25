"""Print a lineLights replacement from the last complete RenderLab layout diagnostic."""
import argparse
import json
import math
import re
from pathlib import Path


def vector(value):
    x, y, z = map(float, value.split(","))
    return [x, y, z]


def parse_light(record):
    fields = re.fullmatch(
        r"id=(\d+) type=Line active=True pos=<([^>]+)> "
        r"rot=\{X:(\S+) Y:(\S+) Z:(\S+) W:([^}]+)\} scale=<([^>]+)> "
        r"visible=True render=True rgb=<([^>]+)> intensity=(\S+) range=(\S+)", record)
    if not fields:
        if record.startswith("id=") and " type=Line active=True " in record and not any(
                s in record for s in ("graphics=false", "visible=False", "render=False")):
            raise ValueError("Malformed active Line diagnostic")
        return None
    key, pos, x, y, z, w, scale, color, intensity, radius = fields.groups()
    position, rgb = vector(pos), vector(color)
    length = abs(vector(scale)[0])
    intensity, radius = float(intensity), float(radius)
    q = list(map(float, [x, y, z, w]))
    norm = math.hypot(*q)
    if not (0 < int(key) <= 2147483647 and 0 < length <= 10000 and 0 < radius <= 10000
            and 0 < intensity <= 100000 and all(abs(v) <= 10000 for v in position)
            and all(0 <= v <= 3.4028235e38 for v in rgb) and any(rgb)
            and 0.99 <= norm <= 1.01):
        return None
    x, y, z, w = [v / norm for v in q]
    axis = [1 - 2*(y*y + z*z), 2*(x*y + z*w), 2*(x*z - y*w)]
    return dict(id=int(key), position=position, axis=axis, lengthMeters=length,
                rgb=rgb, renderLightIntensity=intensity, rangeMeters=radius)


def extract(lines):
    last = None
    for line in lines:
        if "UE layout diagnostic territory=" in line and " otherLights=[" in line:
            last = line.split(" otherLights=[", 1)[1].strip()
    if last is None or not last.endswith("]"):
        raise ValueError("Missing or truncated RenderLab layout diagnostic")
    lights = {}
    for record in last[:-1].split(" | "):
        light = parse_light(record)
        if light:
            if light["id"] in lights:
                raise ValueError("Ambiguous diagnostic instance key")
            lights[light["id"]] = light
    return {"lineLights": [lights[k] for k in sorted(lights)[:128]]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    with parser.parse_args().log.open(encoding="utf-8") as source:
        print(json.dumps(extract(source), allow_nan=False, indent=2))
