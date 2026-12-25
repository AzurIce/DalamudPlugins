import hashlib
import hmac
import json
from pathlib import Path
import runpy
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
deploy = runpy.run_path(str(ROOT / "scripts/deploy_renderlab.py"))
host = runpy.run_path(str(ROOT / "plugins/RenderLab/gpu-bridge/host.py"))


class DeploymentTests(unittest.TestCase):
    def test_debug_paths(self):
        dll = ROOT / "plugins/RenderLab/bin/Debug/RenderLab.dll"
        self.assertEqual(deploy["DLL"], dll)
        self.assertEqual(host["KEY"], dll.with_suffix(".key"))
        self.assertEqual(host["PORTS"], (47162, 47163, 47164, 47166, 47167))
        self.assertEqual(host["DEFAULT_CACHE_DIR"], Path("/home/azurice/Files/_ffxiv/.xiv-ue-cache"))
        self.assertEqual(host["DEFAULT_UE_SAVED_DIR"], Path("/home/azurice/Files/_ffxiv/.xiv-ue-cache/ue-saved"))

    def test_migration_is_idempotent(self):
        with tempfile.TemporaryDirectory() as directory:
            dll = Path(directory, "RenderLab.dll")
            dll.touch()
            dll.with_suffix(".json").write_text('{"InternalName":"RenderLab"}')
            config = Path(directory, "config.json")
            paths = ["old/RenderLab.dll", "old/UnrealSceneBridge.dll", "copy/RenderLab.dll", "Other.dll"]
            data = {
                "DevPluginSettings": {path: {"WorkingPluginId": str(i)} for i, path in enumerate(paths)},
                "DevPluginLoadLocations": {"$values": [{"Path": path} for path in paths]},
                "DefaultProfile": {"Plugins": {"$values": [{"InternalName": Path(path).stem} for path in paths]}},
                "unrelated": {"setting": 42},
            }
            original = json.dumps(data).encode()
            config.write_bytes(original)
            save = deploy["save"]
            save(config, dll)
            save(config, dll)
            backups = list(Path(directory).glob("*.bak"))
            self.assertEqual(len(backups), 1)
            self.assertEqual(backups[0].read_bytes(), original)
            migrated = json.loads(config.read_bytes())
            locations = migrated["DevPluginLoadLocations"]["$values"]
            self.assertEqual(len(locations), 2)
            self.assertTrue(locations[0]["IsEnabled"])
            settings = migrated["DevPluginSettings"]
            self.assertEqual(settings["Other.dll"], {"WorkingPluginId": "3"})
            self.assertEqual(settings[locations[0]["Path"]]["WorkingPluginId"], "0")
            self.assertEqual(len(migrated["DefaultProfile"]["Plugins"]["$values"]), 2)
            self.assertEqual(migrated["unrelated"], data["unrelated"])
            self.assertEqual(len(settings), 2)
            self.assertTrue(settings[locations[0]["Path"]]["AutomaticReloading"])
            self.assertTrue(settings[locations[0]["Path"]]["StartOnBoot"])

    def test_only_signed_fps_is_accepted(self):
        key = bytes(range(32))
        for fps, valid in [(0, False), (1, True), (60, True), (120, True), (144, True), (240, True), (241, False), (30, False)]:
            class Client:
                def sendall(self, nonce):
                    secret = key if fps != 30 else b"wrong"
                    self.reply = bytes([fps]) + hmac.digest(secret, nonce + bytes([fps]), hashlib.sha256)

                def settimeout(self, timeout):
                    pass

                def recv(self, size):
                    part, self.reply = self.reply[:5], self.reply[5:]
                    return part

            self.assertEqual(host["authenticate"](Client(), key), fps if valid else None)

    def test_ue_launch_script_rhithread_and_pso_cache(self):
        ue_sh = (ROOT / "plugins/RenderLab/gpu-bridge/ue.sh").read_text()
        self.assertNotIn("-norhithread", ue_sh)
        self.assertNotIn("r.MeshCardRepresentation=0", ue_sh)
        self.assertNotIn("r.GenerateMeshDistanceFields=False", ue_sh)
        self.assertIn("${CACHE_DIR}/vk-pso", ue_sh)
        self.assertIn("__GL_SHADER_DISK_CACHE_PATH", ue_sh)
        self.assertIn("MESA_SHADER_CACHE_DIR", ue_sh)
        self.assertIn("XIV_UE_SAVED_DIR", ue_sh)
        self.assertIn("-UserDir=$XIV_UE_SAVED_DIR", ue_sh)
