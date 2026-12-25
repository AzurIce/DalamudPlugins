"""Ring buffer SHM ABI, supervisor lifecycle, and handle parsing tests."""
import json
import os
import signal
import socket
import stat
import struct
import subprocess
import sys
import tempfile
import threading
import time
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
        self.assertEqual(run.DEFAULT_UE_SAVED_DIR, Path("/home/azurice/Files/_ffxiv/.xiv-ue-cache/ue-saved"))
        self.assertTrue(str(run.DEFAULT_CACHE_DIR).startswith("/home/azurice/Files/"))
        self.assertTrue(str(run.DEFAULT_UE_SAVED_DIR).startswith("/home/azurice/Files/"))
        ue_sh = (Path(__file__).resolve().parent / "ue.sh").read_text()
        self.assertIn("-XivCacheDir=", ue_sh)
        self.assertIn("/home/azurice/Files/_ffxiv/.xiv-ue-cache", ue_sh)
        self.assertIn("XIV_UE_SAVED_DIR=", ue_sh)
        self.assertIn("-UserDir=$XIV_UE_SAVED_DIR", ue_sh)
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


class BridgeReadyWarmupTests(unittest.TestCase):
    def test_event_driven_warmup_returns_early_on_bridge_ready(self):
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "ue.log"
            log.write_text("[2026.12.25-15.10.00:001][ 1]LogXivBridge: Scene snapshot committed revision=1\n")

            def emit_ready():
                time.sleep(0.2)
                with log.open("a", encoding="utf-8") as stream:
                    stream.write(
                        "[2026.12.25-15.10.00:201][ 5]LogXivBridge: BridgeReady "
                        "territory=641 pending=0 published_frames=4 elapsed_ms=1850\n"
                    )
                    stream.flush()

            writer = threading.Thread(target=emit_ready, daemon=True)
            writer.start()
            messages = []
            started = time.monotonic()
            result = run.wait_for_scene_and_bridge_ready(
                log,
                max_warmup=20.0,
                settle=0.25,
                poll_interval=0.05,
                log_fn=lambda msg, flush=False: messages.append(msg),
            )
            elapsed = time.monotonic() - started
            writer.join(timeout=2.0)

            self.assertLess(elapsed, 1.0)
            self.assertTrue(result["ready"])
            self.assertEqual(result["source"], "bridge_ready")
            self.assertGreater(result["saved_s"], 18.0)
            self.assertEqual(
                result["fields"],
                {
                    "territory": "641",
                    "pending": "0",
                    "published_frames": "4",
                    "elapsed_ms": "1850",
                },
            )
            self.assertTrue(any("BridgeReady observed after" in msg and "saved" in msg for msg in messages))

    def test_bridge_ready_parser_handles_variants_and_rejects_non_matches(self):
        self.assertEqual(
            run.parse_bridge_ready_line(
                "  LogXivBridge: BridgeReady territory=641 pending=0 published_frames=4 elapsed_ms=1850 extra=ok  "
            ),
            {
                "territory": "641",
                "pending": "0",
                "published_frames": "4",
                "elapsed_ms": "1850",
                "extra": "ok",
            },
        )
        self.assertEqual(
            run.parse_bridge_ready_line(
                "[2026.12.25-15.10.00:201][ 12]LogXivBridge: Display: BridgeReady territory=129 pso_warm=1"
            ),
            {"territory": "129", "pso_warm": "1"},
        )
        self.assertEqual(run.parse_bridge_ready_line("LogXivBridge: BridgeReady"), {})
        self.assertIsNone(run.parse_bridge_ready_line("LogXivBridge: BridgeReadyPending pending=3"))
        self.assertIsNone(run.parse_bridge_ready_line("LogXivBridge: Waiting for BridgeReady"))

    def test_scene_commit_and_bridge_ready_written_together(self):
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "ue.log"
            log.write_text(
                "LogXivBridge: Scene snapshot committed\n"
                "LogXivBridge: BridgeReady territory=129 pending=0 published_frames=2 elapsed_ms=420\n"
            )
            started = time.monotonic()
            result = run.wait_for_scene_and_bridge_ready(
                log,
                max_warmup=20.0,
                settle=0.05,
                poll_interval=0.05,
                log_fn=lambda msg, flush=False: None,
            )
            elapsed = time.monotonic() - started
            self.assertLess(elapsed, 0.5)
            self.assertTrue(result["ready"])
            self.assertEqual(result["fields"]["territory"], "129")

    def test_legacy_ue_without_bridge_ready_falls_back_to_max_warmup(self):
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "ue.log"
            log.write_text("LogXivBridge: Scene snapshot committed revision=1\n")
            messages = []
            started = time.monotonic()
            result = run.wait_for_scene_and_bridge_ready(
                log,
                max_warmup=0.4,
                settle=0.05,
                poll_interval=0.05,
                log_fn=lambda msg, flush=False: messages.append(msg),
            )
            elapsed = time.monotonic() - started
            self.assertGreaterEqual(elapsed, 0.35)
            self.assertLess(elapsed, 1.0)
            self.assertFalse(result["ready"])
            self.assertEqual(result["source"], "timeout_fallback")
            self.assertEqual(result["saved_s"], 0.0)
            self.assertTrue(any("legacy UE fallback" in msg for msg in messages))

    def test_cli_parser_keeps_warmup_compat_and_warmup_settle(self):
        parser = run.build_arg_parser()
        defaults = parser.parse_args([])
        self.assertEqual(defaults.warmup, 20.0)
        self.assertEqual(defaults.warmup_settle, 0.25)
        self.assertEqual(defaults.fps, 120)
        custom = parser.parse_args(["--warmup", "12.5", "--warmup-settle", "0.1", "--fps", "90"])
        self.assertEqual(custom.warmup, 12.5)
        self.assertEqual(custom.warmup_settle, 0.1)
        self.assertEqual(custom.fps, 90)


class GracefulUeShutdownTests(unittest.TestCase):
    def _start_mock_rl1_server(self, on_payload=None):
        server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        server.bind(("127.0.0.1", 0))
        server.listen(2)
        server.settimeout(3.0)
        port = server.getsockname()[1]
        received = []

        def serve():
            try:
                conn, _ = server.accept()
                with conn:
                    conn.settimeout(1.0)
                    data = conn.recv(4096)
                    received.append(data)
                    if on_payload is not None:
                        on_payload(data)
            except OSError:
                pass
            finally:
                server.close()

        thread = threading.Thread(target=serve, daemon=True)
        thread.start()
        return port, received, thread

    def _spawn_python_child(self, code):
        return subprocess.Popen(
            [sys.executable, "-c", code],
            start_new_session=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )

    def _wait_file(self, path, timeout=2.0):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if path.exists():
                return
            time.sleep(0.02)
        self.fail(f"Timed out waiting for {path}")

    def test_stop_ue_gracefully_exits_via_rl1_quit_without_signals(self):
        with tempfile.TemporaryDirectory() as tmp:
            ready = Path(tmp) / "ready"
            quit_flag = Path(tmp) / "quit"
            port, received, thread = self._start_mock_rl1_server(
                on_payload=lambda data: quit_flag.write_bytes(data)
            )
            proc = self._spawn_python_child(
                "import pathlib, time\n"
                f"pathlib.Path({str(ready)!r}).write_text('ok')\n"
                f"q = pathlib.Path({str(quit_flag)!r})\n"
                "while not q.exists():\n"
                "    time.sleep(0.02)\n"
            )
            try:
                self._wait_file(ready)
                res = run.stop_ue_gracefully(proc, rl1_port=port, timeout=3.0)
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait()
                thread.join(timeout=2.0)

            self.assertEqual(received, [b'{"cmd":"quit"}\n'])
            self.assertEqual(res["method"], "rl1_quit")
            self.assertTrue(res["quit_sent"])
            self.assertFalse(res["sigterm_sent"])
            self.assertFalse(res["sigkill_sent"])
            self.assertEqual(proc.poll(), 0)

    def test_stop_ue_gracefully_falls_back_to_sigterm_when_rl1_ignored(self):
        with tempfile.TemporaryDirectory() as tmp:
            ready = Path(tmp) / "ready"
            marker = Path(tmp) / "sigterm"
            port, received, thread = self._start_mock_rl1_server()
            proc = self._spawn_python_child(
                "import pathlib, signal, sys, time\n"
                "def handler(signum, frame):\n"
                f"    pathlib.Path({str(marker)!r}).write_text('sigterm_handled')\n"
                "    sys.exit(0)\n"
                "signal.signal(signal.SIGTERM, handler)\n"
                f"pathlib.Path({str(ready)!r}).write_text('ok')\n"
                "while True:\n"
                "    time.sleep(0.05)\n"
            )
            try:
                self._wait_file(ready)
                res = run.stop_ue_gracefully(proc, rl1_port=port, timeout=1.2)
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait()
                thread.join(timeout=2.0)

            self.assertEqual(received, [b'{"cmd":"quit"}\n'])
            self.assertEqual(marker.read_text(), "sigterm_handled")
            self.assertEqual(res["method"], "sigterm")
            self.assertTrue(res["quit_sent"])
            self.assertTrue(res["sigterm_sent"])
            self.assertFalse(res["sigkill_sent"])
            self.assertEqual(proc.poll(), 0)

    def test_stop_ue_gracefully_escalates_to_sigkill_only_on_timeout(self):
        with tempfile.TemporaryDirectory() as tmp:
            ready = Path(tmp) / "ready"
            port, received, thread = self._start_mock_rl1_server()
            proc = self._spawn_python_child(
                "import pathlib, signal, time\n"
                "signal.signal(signal.SIGTERM, signal.SIG_IGN)\n"
                f"pathlib.Path({str(ready)!r}).write_text('ok')\n"
                "while True:\n"
                "    time.sleep(0.1)\n"
            )
            try:
                self._wait_file(ready)
                started = time.monotonic()
                res = run.stop_ue_gracefully(proc, rl1_port=port, timeout=0.45)
                elapsed = time.monotonic() - started
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait()
                thread.join(timeout=2.0)

            self.assertGreaterEqual(elapsed, 0.35)
            self.assertEqual(received, [b'{"cmd":"quit"}\n'])
            self.assertEqual(res["method"], "sigkill")
            self.assertTrue(res["quit_sent"])
            self.assertTrue(res["sigterm_sent"])
            self.assertTrue(res["sigkill_sent"])
            self.assertEqual(proc.poll(), -signal.SIGKILL)

    def test_stop_ue_gracefully_handles_unreachable_rl1_port(self):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
            probe.bind(("127.0.0.1", 0))
            closed_port = probe.getsockname()[1]

        with tempfile.TemporaryDirectory() as tmp:
            ready = Path(tmp) / "ready"
            proc = self._spawn_python_child(
                "import pathlib, signal, sys, time\n"
                "signal.signal(signal.SIGTERM, lambda s, f: sys.exit(0))\n"
                f"pathlib.Path({str(ready)!r}).write_text('ok')\n"
                "while True:\n"
                "    time.sleep(0.05)\n"
            )
            try:
                self._wait_file(ready)
                res = run.stop_ue_gracefully(proc, rl1_port=closed_port, timeout=1.5)
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait()

            self.assertEqual(res["method"], "sigterm")
            self.assertFalse(res["quit_sent"])
            self.assertTrue(res["sigterm_sent"])
            self.assertFalse(res["sigkill_sent"])
            self.assertEqual(proc.poll(), 0)

    def test_stop_ue_gracefully_waits_for_slow_pso_flush_before_sigterm(self):
        self.assertGreaterEqual(run.DEFAULT_UE_QUIT_TIMEOUT, 8.0)
        self.assertGreaterEqual(run.DEFAULT_UE_STOP_TIMEOUT, 10.0)
        with tempfile.TemporaryDirectory() as tmp:
            ready = Path(tmp) / "ready"
            quit_flag = Path(tmp) / "quit"
            sigterm_flag = Path(tmp) / "sigterm"
            port, received, thread = self._start_mock_rl1_server(
                on_payload=lambda data: quit_flag.write_bytes(data)
            )
            proc = self._spawn_python_child(
                "import pathlib, signal, sys, time\n"
                "def on_term(signum, frame):\n"
                f"    pathlib.Path({str(sigterm_flag)!r}).write_text('premature_sigterm')\n"
                "    sys.exit(143)\n"
                "signal.signal(signal.SIGTERM, on_term)\n"
                f"pathlib.Path({str(ready)!r}).write_text('ok')\n"
                f"q = pathlib.Path({str(quit_flag)!r})\n"
                "while not q.exists():\n"
                "    time.sleep(0.02)\n"
                "# Simulate ~1.3s VulkanPSO.cache flush (> old 1.0s cap) inside bwrap\n"
                "time.sleep(1.3)\n"
                "sys.exit(0)\n"
            )
            try:
                self._wait_file(ready)
                res = run.stop_ue_gracefully(proc, rl1_port=port)
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait()
                thread.join(timeout=2.0)

            self.assertEqual(received, [b'{"cmd":"quit"}\n'])
            self.assertFalse(sigterm_flag.exists())
            self.assertEqual(res["method"], "rl1_quit")
            self.assertTrue(res["quit_sent"])
            self.assertFalse(res["sigterm_sent"])
            self.assertFalse(res["sigkill_sent"])
            self.assertEqual(proc.poll(), 0)


class UeLaunchScriptTests(unittest.TestCase):
    def _run_ue_sh_stub(self, tmp_dir, env_overrides=None, extra_args=()):
        tmp = Path(tmp_dir)
        bin_dir = tmp / "bin"
        bin_dir.mkdir(exist_ok=True)
        out_json = tmp / "captured.json"
        stub = bin_dir / "ue-runtime"
        stub.write_text(
            f"#!{sys.executable}\n"
            "import json, os, sys\n"
            f"with open({str(out_json)!r}, 'w', encoding='utf-8') as f:\n"
            "    json.dump({'argv': sys.argv[1:], 'env': dict(os.environ)}, f)\n"
        )
        stub.chmod(stub.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)

        env = {
            "PATH": f"{bin_dir}:{os.environ.get('PATH', '/usr/bin:/bin')}",
            "RL_UE_EXE": str(tmp / "Fiendwater"),
            "RL_PROFILE": "/dev/shm/ffxiv_renderlab.shm",
            "GAME": str(tmp / "game"),
            "RUN": str(tmp / "run"),
            "RL_WIDTH": "1920",
            "RL_HEIGHT": "1080",
            "XIV_ASSET_CACHE_DIR": str(tmp / "cache"),
        }
        if env_overrides:
            env.update(env_overrides)

        ue_sh = Path(__file__).resolve().parent / "ue.sh"
        subprocess.run(["bash", str(ue_sh), *extra_args], env=env, check=True)
        return json.loads(out_json.read_text(encoding="utf-8"))

    def test_ue_sh_constructs_default_saved_dir_and_userdir(self):
        with tempfile.TemporaryDirectory() as tmp:
            captured = self._run_ue_sh_stub(tmp)
            expected_saved = str(Path(tmp) / "cache" / "ue-saved")
            self.assertEqual(captured["env"]["XIV_UE_SAVED_DIR"], expected_saved)
            self.assertTrue(Path(expected_saved).is_dir())
            user_dir_args = [a for a in captured["argv"] if a.lower().startswith("-userdir")]
            self.assertEqual(user_dir_args, [f"-UserDir={expected_saved}"])

    def test_ue_sh_respects_custom_saved_dir_env(self):
        with tempfile.TemporaryDirectory() as tmp:
            custom_saved = str(Path(tmp) / "custom-ue-saved")
            captured = self._run_ue_sh_stub(tmp, env_overrides={"XIV_UE_SAVED_DIR": custom_saved})
            self.assertEqual(captured["env"]["XIV_UE_SAVED_DIR"], custom_saved)
            self.assertTrue(Path(custom_saved).is_dir())
            user_dir_args = [a for a in captured["argv"] if a.lower().startswith("-userdir")]
            self.assertEqual(user_dir_args, [f"-UserDir={custom_saved}"])

    def test_ue_sh_does_not_duplicate_explicit_userdir_arg(self):
        with tempfile.TemporaryDirectory() as tmp:
            for explicit in ("-UserDir=/tmp/manual-saved", "-userdir=/tmp/manual-lower"):
                with self.subTest(explicit=explicit):
                    captured = self._run_ue_sh_stub(tmp, extra_args=[explicit, "-ExtraFlag"])
                    user_dir_args = [a for a in captured["argv"] if a.lower().startswith("-userdir")]
                    self.assertEqual(user_dir_args, [explicit])
                    self.assertIn("-ExtraFlag", captured["argv"])


if __name__ == "__main__":
    unittest.main()
