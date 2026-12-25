import json
from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch

from PIL import Image

import environment


class CaptureTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.marker = self.root / "environment.request"

    def test_request_ignores_unrelated_result_and_leaves_next_request(self):
        def consume(_):
            token = self.marker.read_text()
            self.marker.unlink()
            self.marker.write_text("next")
            for value in ("unrelated", token):
                out = self.root / ("environment-" + value)
                out.mkdir()
                (out / "capture.json").write_text(json.dumps({"requestId": value}))
            self.expected = out
        with patch.object(environment.time, "sleep", consume):
            result = environment.request(self.root)
        self.assertEqual(result, self.expected)
        self.assertEqual(self.marker.read_text(), "next")

    def test_busy_and_timeout(self):
        self.marker.write_text("busy")
        with self.assertRaises(FileExistsError):
            environment.request(self.root)
        self.assertEqual(self.marker.read_text(), "busy")
        self.marker.unlink()
        with self.assertRaises(TimeoutError):
            environment.request(self.root, timeout=0)
        self.assertEqual(list(self.root.iterdir()), [])

    def test_pixels(self):
        for fmt in [9, 10, 23, 24, 26, 27, 28, 29, 87, 91]:
            with self.subTest(fmt=fmt):
                raw = (struct.pack("<4e", 1, 0, 0, 1) if fmt in (9, 10)
                       else struct.pack("<I", 1023) if fmt in (23, 24)
                       else struct.pack("<I", 15 << 6) if fmt == 26
                       else bytes.fromhex("0000ffff" if fmt in (87, 91) else "ff0000ff"))
                (self.root / "ToneAdjustSource.raw").write_bytes(raw)
                desc = dict(Width=1, Height=1, Format=fmt, row=len(raw))
                (self.root / "capture.json").write_text(json.dumps(dict(native=desc, ue=None)))
                environment.preview(self.root)
                with Image.open(self.root / "ToneAdjustSource-preview.png") as image:
                    self.assertEqual(image.getpixel((0, 0)), (255, 0, 0))

    def test_invalid_stride_and_stale_stamp(self):
        desc = dict(Width=1, Height=1, Format=28, row=4)
        (self.root / "ue.raw").write_bytes(b"\0"*4)
        meta = dict(native=None, ue=desc, readMs=500, readUs=500000, pairing="nearby-unverified",
                    Camera=dict(sceneEpoch=1, seq=5, captureUs=480000))
        stamp = dict(Epoch=1, Camera=4, CaptureUs=400000, PublishedMs=410, Sequence=10, Session=1)

        def preview(**changes):
            meta["stamp"] = dict(stamp, **changes)
            (self.root / "capture.json").write_text(json.dumps(meta))
            environment.preview(self.root)
        for change in (dict(Epoch=0), dict(Epoch=2), dict(CaptureUs=20000),
                       dict(PublishedMs=0), dict(PublishedMs=501), dict(Sequence=0)):
            with self.assertRaisesRegex(ValueError, "Stale"):
                preview(**change)
        preview()
        desc["row"] = 1
        with self.assertRaisesRegex(ValueError, "stride"):
            preview()

    def test_zero_native_does_not_discard_ue_or_opaque_black(self):
        desc = dict(Width=1, Height=1, Format=87, row=4)
        path = self.root / "capture.json"
        raw = self.root / "ToneAdjustSource.raw"
        raw.write_bytes(bytes(4))
        path.write_text(json.dumps(dict(native=desc, ue=None)))
        with self.assertRaisesRegex(ValueError, "No usable"):
            environment.preview(self.root)
        self.assertFalse((self.root / "ToneAdjustSource-preview.png").exists())
        raw.write_bytes(bytes([0, 0, 0, 255]))
        self.assertEqual(environment.preview(self.root), ["native"])
        raw.unlink()
        (self.root / "ue.raw").write_bytes(bytes([0, 0, 255, 255]))
        meta = dict(native=None, nativeStatus="unavailable", ue=desc, pairing="ue-only",
                    readUs=500000, readMs=500, Camera=dict(sceneEpoch=1, seq=5, captureUs=480000),
                    stamp=dict(Epoch=1, Camera=4, CaptureUs=400000, PublishedMs=410, Sequence=10, Session=1))
        path.write_text(json.dumps(meta))
        self.assertEqual(environment.preview(self.root), ["ue"])
        with Image.open(self.root / "ue-preview.png") as image:
            self.assertEqual(image.getpixel((0, 0)), (255, 0, 0))


if __name__ == "__main__":
    unittest.main()
