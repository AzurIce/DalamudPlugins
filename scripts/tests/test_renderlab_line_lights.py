import math
import runpy
import unittest
from pathlib import Path

extract = runpy.run_path(str(Path(__file__).resolve().parents[1] / "renderlab_line_lights.py"))["extract"]
LINE = ("id=4056795 type=Line active=True pos=<168, 21.80698, -96> "
        "rot={X:0 Y:0.7069847 Z:0 W:0.70722884} scale=<8, 1, 1> visible=True render=True "
        "rgb=<80.788376, 51.840004, 19.986158> intensity=1 range=16.03146")


def diagnostic(*rows):
    return "UE layout diagnostic territory=133 activeEnvSpace/bound=[] otherLights=[" + " | ".join(rows) + "]"


class LineLights(unittest.TestCase):
    def test_last_sample_only(self):
        self.assertEqual(extract([diagnostic(LINE), diagnostic()]), {"lineLights": []})
        payload = extract([diagnostic(LINE, LINE.replace("4056795", "2"))])
        first, light = payload["lineLights"]
        self.assertEqual(first["id"], 2)
        self.assertEqual(light["lengthMeters"], 8)
        self.assertEqual(light["position"], [168, 21.80698, -96])
        self.assertAlmostEqual(light["axis"][0], .00034529, places=6)
        self.assertAlmostEqual(light["axis"][2], -1, places=6)
        self.assertAlmostEqual(math.hypot(*light["axis"]), 1)
        self.assertEqual(set(light), {"id", "axis", "position", "lengthMeters", "renderLightIntensity",
                                     "rgb", "rangeMeters"})

    def test_rejects(self):
        for field, value in [("type=Line", "type=Plane"), ("active=True", "active=False"),
                             ("visible=True", "visible=False"), ("render=True", "render=False"),
                             ("<8,", "<0,"), ("<8,", "<10001,"), ("intensity=1", "intensity=NaN"),
                             ("range=16.03146", "range=inf"), ("80.788376", "-1")]:
            self.assertEqual(extract([diagnostic(LINE.replace(field, value))]), {"lineLights": []})
        for record in (diagnostic(LINE, LINE), diagnostic(LINE)[:-1], "unrelated"):
            with self.assertRaises(ValueError):
                extract([record])

    def test_independent_limit(self):
        rows = [LINE.replace("4056795", str(i)) for i in range(130, 0, -1)]
        self.assertEqual([x["id"] for x in extract([diagnostic(*rows)])["lineLights"]], list(range(1,129)))
