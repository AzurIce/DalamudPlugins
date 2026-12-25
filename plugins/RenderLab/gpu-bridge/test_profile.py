"""Ring buffer SHM ABI, supervisor lifecycle, and handle parsing tests."""
import struct
import tempfile
from pathlib import Path
import unittest
import run


class RingBufferAbiTests(unittest.TestCase):
    def test_ring_header_layout_and_activation(self):
        page = bytearray(4096)
        # Seed legacy single-slot session to ensure ring v2 clears it.
        struct.pack_into("<Q", page, run.LEGACY_CONTROL, 0xDEADBEEF)

        handles = [0x1110, 0x2220, 0x3330]
        run.init_ring_header(page, 1920, 1080, 28, generation=4, handles=handles, slot_count=3)
        self.assertEqual(struct.unpack_from("<Q", page, run.LEGACY_CONTROL)[0], 0)

        tel = run.read_ring_telemetry(page)
        self.assertEqual(tel["magic"], run.RING_MAGIC)
        self.assertEqual(tel["version"], run.RING_VERSION)
        self.assertEqual(tel["slot_count"], 3)
        self.assertEqual((tel["width"], tel["height"], tel["dxgi_format"]), (1920, 1080, 28))
        self.assertEqual(tel["generation"], 4)
        self.assertEqual(tel["session_id"], 0)
        self.assertEqual(tel["flags"], 0)
        self.assertEqual(tel["latest_ready_slot"], run.RING_INVALID_SLOT)

        for idx, expected_handle in enumerate(handles):
            off = run.RING_SLOTS_OFFSET + idx * run.RING_SLOT_SIZE
            state, gen, handle = struct.unpack_from("<IIQ", page, off)
            self.assertEqual((state, gen, handle), (run.SLOT_FREE, 4, expected_handle))

        run.activate_ring(page, 0xCAFEBABE1234)
        tel = run.read_ring_telemetry(page)
        self.assertEqual(tel["session_id"], 0xCAFEBABE1234)
        self.assertEqual(tel["flags"], run.RING_FLAG_ACTIVE)

        run.deactivate_ring(page)
        tel = run.read_ring_telemetry(page)
        self.assertEqual(tel["session_id"], 0)
        self.assertEqual(tel["flags"], run.RING_FLAG_SHUTTING_DOWN)
        # Generation remains readable for monotonic increment on resize/reconnect.
        self.assertEqual(tel["generation"], 4)

    def test_parse_ready_handles_multiple_generations(self):
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "owner.log"
            log.write_text(
                "[RenderLab] device NVIDIA\n"
                "ready 3 40000100 40000200 40000300\n"
                "ready 3 50000100 50000200 50000300\n"
            )
            handles = run.parse_ready_handles(log, 3)
            self.assertEqual(handles, [0x50000100, 0x50000200, 0x50000300])
            self.assertIsNone(run.parse_ready_handles(log, 2))

    def test_default_cache_dir_on_project_disk(self):
        self.assertEqual(run.DEFAULT_CACHE_DIR, Path("/home/azurice/Files/_ffxiv/.xiv-ue-cache"))
        self.assertTrue(str(run.DEFAULT_CACHE_DIR).startswith("/home/azurice/Files/"))
        ue_sh = (Path(__file__).resolve().parent / "ue.sh").read_text()
        self.assertIn("-XivCacheDir=", ue_sh)
        self.assertIn("/home/azurice/Files/_ffxiv/.xiv-ue-cache", ue_sh)
        self.assertNotIn("-norhithread", ue_sh)
        self.assertNotIn("r.MeshCardRepresentation=0", ue_sh)
        self.assertNotIn("r.GenerateMeshDistanceFields=False", ue_sh)
        self.assertIn('VK_PSO_DIR="${CACHE_DIR}/vk-pso"', ue_sh)
        self.assertIn("__GL_SHADER_DISK_CACHE=1", ue_sh)
        self.assertIn("__GL_SHADER_DISK_CACHE_SKIP_CLEANUP=1", ue_sh)
        self.assertIn('__GL_SHADER_DISK_CACHE_PATH="$VK_PSO_DIR"', ue_sh)
        self.assertIn('MESA_SHADER_CACHE_DIR="$VK_PSO_DIR"', ue_sh)

    def test_narrowed_vulkan_barriers_and_camera_fastpath_header(self):
        here = Path(__file__).resolve().parent
        consumer = (here / "consumer.inc").read_text()
        self.assertNotIn("VK_PIPELINE_STAGE_ALL_COMMANDS_BIT", consumer)
        self.assertIn("VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT", consumer)
        self.assertIn("VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT", consumer)
        self.assertIn("VK_PIPELINE_STAGE_TRANSFER_BIT", consumer)

        hdr = (here / "ring_protocol.h").read_text()
        self.assertIn("#define RL_CAMERA_SHM_OFFSET 0x980u", hdr)
        self.assertIn("RlCameraFastPath", hdr)
        self.assertIn("rl_camera_fastpath_try_read", hdr)

    def test_run_py_default_fps_120_and_accepts_up_to_240(self):
        self.assertEqual(run.DEFAULT_FPS, 120)
        run_src = (Path(__file__).resolve().parent / "run.py").read_text()
        self.assertIn("range(1, 241)", run_src)
        self.assertIn("default=DEFAULT_FPS", run_src)
        self.assertIn('metavar="1..240"', run_src)
        ue_sh = (Path(__file__).resolve().parent / "ue.sh").read_text()
        self.assertIn("-XivInitialFPS=${RL_FPS:-120}", ue_sh)


if __name__ == "__main__":
    unittest.main()
